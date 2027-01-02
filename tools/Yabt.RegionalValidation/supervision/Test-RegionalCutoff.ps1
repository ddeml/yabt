#requires -Version 7.2
# An in-memory model of the external system. No network, accounts, or files.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$cutoff = Join-Path $PSScriptRoot 'Invoke-RegionalCutoff.ps1'
$template = @{
    RunId = '11111111-2222-4333-8444-555555555555'
    Nonce = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee'
    Attempt = 1
    Stage = 'sample'
    Region = 'westeurope'
    StartUtc = [DateTimeOffset]'2027-01-03T10:00:00Z'
    StopUtc = [DateTimeOffset]'2027-01-03T10:20:00Z'
    ReleaseByUtc = [DateTimeOffset]'2027-01-03T10:25:00Z'
    ShutdownSeconds = 300
    ShutdownProof = 'Synthetic registration'
}
$subscription = '12345678-2222-4333-8444-555555555555'
$root = "/subscriptions/$subscription/resourceGroups/yabt-11111111222243338444555555555555-1-aaaaaaaabbbb4ccc8dddeeeeeeeeeeee"
$jobId = "$root/providers/Microsoft.App/jobs/yabt-aaaaaaaabbbb4ccc8dddeeee"
$envId = "$root/providers/Microsoft.App/managedEnvironments/yabt-aaaaaaaabbbb4ccc8dddeeee"
$imageId = "$root/providers/Microsoft.ContainerRegistry/registries/yabtaaaaaaaabbbb4ccc8dddeeeeeeeeeeee"

function Assert-Cutoff([bool] $ok, [string] $reason) {
    if (!$ok) { throw "Simulation failed ($scenario): $reason" }
}

$cases = @(
    'LostBoth', 'NoStart', 'Provisioning', 'LostResponse', 'StaleAbsence',
    'ReplayedCutoff', 'JobOnly', 'WrongOwner', 'ChangedGeneration',
    'RacingReplace', 'UnknownExecution', 'Orphan', 'NotFenced',
    'NotReleased', 'Late', 'NoAdapter', 'ShortMargin', 'BadNonce',
    'LateArrival', 'FrozenClock', 'LostLease', 'ForeignId', 'InvalidStage', 'RunAsNonce'
)
foreach ($scenario in $cases) {
    $inputPermit = $template.Clone()
    $mode = if ($scenario -eq 'JobOnly') { 'JobOnly' } else { 'Private' }
    $model = @{
        Now = $template.StopUtc
        Statuses = @{ $jobId = 'Active'; $envId = 'Idle'; $imageId = 'Idle' }
        Expected = "$($template.RunId)/1/$($template.Nonce)/$mode"
        Pass = 0
        Writes = [Collections.Generic.List[string]]::new()
        Invalid = $false
        Ready = $false
        Checks = 0
    }
    switch ($scenario) {
        NoStart { $model.Statuses[$jobId] = 'Idle' }
        Provisioning { $model.Statuses.Clear() }
        ReplayedCutoff { $model.Statuses.Clear() }
        UnknownExecution { $model.Statuses[$jobId] = 'Unknown' }
        Late { $model.Now = $template.ReleaseByUtc.AddSeconds(-1) }
        ShortMargin { $inputPermit.ShutdownSeconds++ }
        BadNonce { $inputPermit.Nonce = [guid]::Empty }
        RunAsNonce { $inputPermit.Nonce = $template.RunId }
        InvalidStage { $inputPermit.Stage = 'unknown' }
        LateArrival { $model.Now = $template.ReleaseByUtc.AddMinutes(1) }
    }

    $adapter = {
        param($call)
        $target = $call.Id
        $answer = @{ Id = $target; Owner = $model.Expected; State = 'Pending'; Generation = 'v1' }
        if ($call.Owner -cne $model.Expected -or $call.ShutdownProof -cne $template.ShutdownProof -or
            $call.StopUtc -ne $template.StopUtc -or $call.ReleaseByUtc -ne $template.ReleaseByUtc -or
            $call.TimeoutUtc -gt $model.Now.AddSeconds(5) -or
            ($model.Now -lt $template.ReleaseByUtc -and $call.TimeoutUtc -gt $template.ReleaseByUtc)) {
            $model.Invalid = $true
        }
        if ($call.Operation -in 'Seal', 'Verify') {
            if ($target -cne $root) { $model.Invalid = $true }
        }
        elseif ($target -cnotin $jobId, $envId, $imageId -or ($mode -eq 'JobOnly' -and $target -cne $jobId)) {
            $model.Invalid = $true
        }
        switch ($call.Operation) {
            Seal {
                $model.Pass++
                if ($scenario -eq 'NotFenced') { return $answer }
                if ($scenario -eq 'Provisioning') {
                    if ($model.Pass -eq 1) { $answer.State = 'Draining'; return $answer }
                    if ($model.Pass -eq 2) { $model.Statuses[$jobId] = 'Active' }
                }
                $model.Ready = $true
                $answer.State = 'Sealed'
            }
            Inspect {
                $answer.State = $model.Statuses[$target] ?? 'Absent'
                if ($scenario -eq 'WrongOwner') { $answer.Owner = 'another attempt' }
                if ($scenario -eq 'ForeignId') { $answer.Id = 'unregistered' }
                if ($scenario -eq 'ChangedGeneration' -and $model.Pass -gt 1) { $answer.Generation = 'v2' }
                if ($scenario -eq 'StaleAbsence' -and $model.Pass -eq 1) { $answer.State = 'Absent' }
                if ($target -eq $jobId -and $answer.State -eq 'Pending') {
                    $model.Statuses[$target] = 'Idle'
                }
            }
            StopAll {
                if ($target -cne $jobId -or !$model.Ready -or $call.Generation -cne 'v1') {
                    $model.Invalid = $true
                }
                $model.Writes.Add('stop')
                if ($scenario -ne 'NotReleased') { $model.Statuses[$target] = 'Pending' }
                if ($scenario -eq 'LostResponse') { throw 'Synthetic timeout after submission.' }
                if ($scenario -eq 'LostLease') { $answer.Generation = 'v2' }
                $answer.State = 'Accepted'
            }
            Remove {
                if (!$model.Ready -or $call.Generation -cne 'v1' -or
                    $model.Statuses[$target] -ne 'Idle' -or
                    ($target -ne $jobId -and $model.Statuses.ContainsKey($jobId))) {
                    $model.Invalid = $true
                }
                if ($scenario -eq 'RacingReplace') { $answer.State = 'Conflict'; return $answer }
                $model.Writes.Add($target)
                $model.Statuses.Remove($target)
                $answer.State = 'Accepted'
            }
            Verify {
                $model.Checks++
                if ($scenario -eq 'Orphan') { $answer.State = 'Foreign'; return $answer }
                if (($scenario -eq 'StaleAbsence' -and $model.Pass -eq 1) -or
                    $model.Statuses.Count -eq 0 -or
                    ($mode -eq 'JobOnly' -and !$model.Statuses.ContainsKey($jobId))) {
                    $answer.State = 'Released'
                }
            }
            default { $model.Invalid = $true }
        }
        return $answer
    }
    $params = @{
        Permit = $inputPermit
        SubscriptionId = $subscription
        Scope = $mode
        ControlPlane = $adapter
        Clock = { $model.Now }
        Pause = { $model.Now = $model.Now.AddSeconds(2) }
    }
    if ($scenario -eq 'NoAdapter') { $params.Remove('ControlPlane') }
    if ($scenario -eq 'FrozenClock') { $params.Pause = {} }

    $problem = ''
    $outcome = $null
    try { $outcome = & $cutoff @params }
    catch { $problem = $_.Exception.Message }
    $changes = $model.Writes -join ','
    Assert-Cutoff (!$model.Invalid) 'invalid scope, generation, timeout, or order'
    $expectedFailure = switch ($scenario) {
        WrongOwner { 'Invalid or foreign' }
        ChangedGeneration { 'Unverified resource generation' }
        RacingReplace { 'Conditional release refused' }
        UnknownExecution { 'Unverified resource state' }
        Orphan { 'Residual resources' }
        NotFenced { 'Release unconfirmed' }
        NotReleased { 'Release unconfirmed' }
        Late { 'Released after' }
        NoAdapter { 'No independent control plane' }
        ShortMargin { 'Invalid regional cutoff' }
        BadNonce { 'Invalid regional cutoff' }
        RunAsNonce { 'Invalid regional cutoff' }
        LateArrival { 'Released after' }
        FrozenClock { 'Release unconfirmed' }
        LostLease { 'Conditional release refused' }
        ForeignId { 'Invalid or foreign' }
        InvalidStage { 'Invalid regional cutoff' }
    }
    if ($expectedFailure) {
        Assert-Cutoff ($null -eq $outcome -and $problem.StartsWith($expectedFailure)) "unexpected result $problem"
        if ($scenario -in 'NotFenced', 'NotReleased', 'FrozenClock') { Assert-Cutoff ($model.Pass -eq 60) 'retry bound' }
        switch ($scenario) {
            { $_ -in 'ChangedGeneration', 'RacingReplace', 'LostLease' } {
                Assert-Cutoff ($changes -eq 'stop') 'foreign removal'
            }
            { $_ -in 'Late', 'Orphan', 'LateArrival', 'FrozenClock' } {
                Assert-Cutoff ($model.Statuses.Count -eq 0) 'owned equipment remained'
            }
            NotReleased { Assert-Cutoff ($model.Statuses[$jobId] -eq 'Active') 'unconfirmed stop' }
            default { Assert-Cutoff (!$changes) 'mutation without authority' }
        }
    }
    else {
        Assert-Cutoff (!$problem) $problem
        Assert-Cutoff ($model.Checks -ge 2 -and $outcome.ReleasedNonce -eq $template.Nonce) 'missing confirmation'
        $expectedChanges = switch ($scenario) {
            NoStart { "$jobId,$envId,$imageId" }
            ReplayedCutoff { '' }
            JobOnly { "stop,$jobId" }
            Provisioning { "stop,$jobId" }
            default { "stop,$jobId,$envId,$imageId" }
        }
        Assert-Cutoff ($changes -ceq $expectedChanges) 'wrong release order or ownership'
    }
}
"PASS $($cases.Count) offline regional cutoff scenarios. No Azure operations."
