#requires -Version 7.2
# Immediate, independent cutoff. Only a trusted external host can supply a
# control plane. Nothing here opens a connection or selects an Azure account.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] $Permit,
    [Parameter(Mandatory)] [guid] $SubscriptionId,
    [Parameter(Mandatory)] [ValidateSet('Private', 'JobOnly')] [string] $Scope,
    [scriptblock] $ControlPlane,
    [scriptblock] $Clock = { [DateTimeOffset]::UtcNow },
    [scriptblock] $Pause = { Start-Sleep -Seconds 2 }
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$ControlPlane) { throw 'No independent control plane was supplied.' }

# The host authenticates the permit and the independent registration. Paths
# and arbitrary resource types must never come from the worker or from ARM.
$run = [guid]$Permit.RunId
$nonce = [guid]$Permit.Nonce
$attempt = $Permit.Attempt
$start = [DateTimeOffset]$Permit.StartUtc
$stop = [DateTimeOffset]$Permit.StopUtc
$release = [DateTimeOffset]$Permit.ReleaseByUtc
$seconds = $Permit.ShutdownSeconds
$proof = $Permit.ShutdownProof
$maxSeconds = if ($Permit.Stage -ceq 'sample') { 1800 } else { 172800 }
if ($SubscriptionId -eq [guid]::Empty -or $run -eq [guid]::Empty -or
    $nonce -eq [guid]::Empty -or $nonce -eq $run -or
    ($attempt -isnot [int] -and $attempt -isnot [long]) -or $attempt -notin 1..4 -or
    !'westeurope'.Equals($Permit.Region) -or
    $Permit.Stage -isnot [string] -or $Permit.Stage -cnotin 'sample', 'full' -or
    $proof -isnot [string] -or [string]::IsNullOrWhiteSpace($proof) -or
    ($seconds -isnot [int] -and $seconds -isnot [long]) -or $seconds -lt 1 -or
    $start -ge $stop -or ($release - $stop).TotalSeconds -lt $seconds -or
    ($release - $start).TotalSeconds -gt $maxSeconds) {
    throw 'Invalid regional cutoff binding.'
}

$owner = "$run/$attempt/$nonce/$Scope"
$suffix = $nonce.ToString('N')
$group = "/subscriptions/$SubscriptionId/resourceGroups/yabt-$($run.ToString('N'))-$attempt-$suffix"
$job = "$group/providers/Microsoft.App/jobs/yabt-$($suffix.Substring(0, 24))"
$ids = @($job)
if ($Scope -eq 'Private') {
    $ids += "$group/providers/Microsoft.App/managedEnvironments/yabt-$($suffix.Substring(0, 24))"
    $ids += "$group/providers/Microsoft.ContainerRegistry/registries/yabt$suffix"
}

# Keep trying safe release after a delayed invocation, but never attest
# success if the deadline was missed. The host must enforce call timeouts.
$observed = @{ Last = [DateTimeOffset]::MinValue }
function Read-CutoffTime {
    $now = & $Clock
    if ($now -isnot [DateTimeOffset] -or $now -lt $observed.Last) {
        throw 'Invalid external clock.'
    }
    $observed.Last = $now
    return $now
}

function Invoke-CutoffRequest([string] $operation, [string] $resource, [string] $generation = '') {
    $now = Read-CutoffTime
    $timeout = $now.AddSeconds(5)
    if ($now -lt $release -and $timeout -gt $release) { $timeout = $release }
    $request = @{
        Operation = $operation
        Id = $resource
        Owner = $owner
        Generation = $generation
        Stage = $Permit.Stage
        StartUtc = $start
        ShutdownProof = $proof
        ShutdownSeconds = $seconds
        StopUtc = $stop
        ReleaseByUtc = $release
        TimeoutUtc = $timeout
    }
    try {
        $reply = & $ControlPlane $request
    }
    catch {
        # A lost response can conceal a successful operation. Reconcile from
        # the fence and authoritative resource state before any more work.
        return @{ State = 'Pending' }
    }
    if ($reply -isnot [System.Collections.IDictionary] -or
        !$owner.Equals($reply['Owner']) -or !$resource.Equals($reply['Id']) -or
        $reply['State'] -isnot [string]) {
        throw 'Invalid or foreign cutoff response.'
    }
    return $reply
}

$generations = @{}
function Test-CutoffRelease {
    # Reconciliation must also work after a supervisor restart. Sealing
    # closes creation and start privileges for this attempt permanently.
    $fence = Invoke-CutoffRequest Seal $group
    if ($fence.State -ceq 'Pending') { return $false }
    if ($fence.State -cnotin 'Sealed', 'Draining') { throw 'Dispatch fence unverified.' }
    foreach ($id in $ids) {
        $item = Invoke-CutoffRequest Inspect $id
        if ($item.State -ceq 'Pending') { return $false }
        if ($item.State -ceq 'Absent') {
            if ($fence.State -ceq 'Draining') { return $false }
            continue
        }

        $generation = $item['Generation']
        if ($generation -isnot [string] -or [string]::IsNullOrWhiteSpace($generation) -or
            ($generations.ContainsKey($id) -and !$generations[$id].Equals($generation))) {
            throw 'Unverified resource generation.'
        }
        $generations[$id] = $generation
        if ($id -ceq $job -and $item.State -ceq 'Active') {
            $operation = 'StopAll'
        }
        elseif ($item.State -ceq 'Idle') {
            if ($fence.State -ceq 'Draining') { return $false }
            $operation = 'Remove'
        }
        else { throw 'Unverified resource state.' }

        # The adapter compares the immutable generation at mutation time.
        # An acknowledgement alone cannot establish release.
        $change = Invoke-CutoffRequest $operation $id $generation
        if ($change.State -cne 'Pending' -and
            ($change.State -cne 'Accepted' -or !$generation.Equals($change['Generation']))) {
            throw 'Conditional release refused.'
        }
        return $false
    }

    $check = Invoke-CutoffRequest Verify $group
    if ($check.State -ceq 'Pending') { return $false }
    if ($check.State -cne 'Released') { throw 'Residual resources or unverified operations.' }
    return $true
}

# A single stale "all absent" snapshot must not acknowledge release. The
# adapter also has to prove closure independently of these observations.
$previous = $null
for ($round = 1; $round -le 60; $round++) {
    if (Test-CutoffRelease) {
        $finished = Read-CutoffTime
        if ($finished -ge $release) { throw 'Released after the reserved deadline.' }
        if ($null -ne $previous -and $finished -gt $previous) {
            return [pscustomobject]@{
                RunId = $run
                Attempt = $attempt
                ReleasedNonce = $nonce
                ObservedUtc = $finished
                Evidence = 'AdapterReport'
            }
        }
        $previous = $finished
    }
    else { $previous = $null }
    if ($round -lt 60) { $null = & $Pause }
}
throw 'Release unconfirmed. Escalate and retain the reservation.'
