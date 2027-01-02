#requires -Version 7.4
# Local process isolation only. No account, external resource ID or network.
[CmdletBinding()]
param([switch] $Actor)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($Actor) {
    # Keep a real handle open until the host kills this disposable process.
    $name = [IO.Path]::Combine([IO.Path]::GetTempPath(), [IO.Path]::GetRandomFileName())
    $handle = [IO.FileStream]::new(
        $name, 'CreateNew', 'ReadWrite', 'None', 4096, [IO.FileOptions]::DeleteOnClose
    )
    try {
        [Console]::WriteLine($name)
        [Threading.Thread]::Sleep(45000)
    }
    finally { $handle.Dispose() }
    exit 1
}

$children = [Collections.Generic.List[Diagnostics.Process]]::new()
function Start-LocalActor {
    $info = [Diagnostics.ProcessStartInfo]::new([Environment]::ProcessPath)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    foreach ($arg in '-NoProfile', '-NonInteractive', '-File', $PSCommandPath, '-Actor') {
        $info.ArgumentList.Add($arg)
    }
    $child = [Diagnostics.Process]::Start($info)
    $children.Add($child)
    $path = $child.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
    if (!$path -or ![IO.File]::Exists($path) -or $child.HasExited) { throw 'Actor setup failed.' }
    return @{ Process = $child; HandlePath = $path }
}

try {
    $launcher = Start-LocalActor
    $worker = Start-LocalActor
    $orphan = Start-LocalActor
    $cutoff = Join-Path $PSScriptRoot 'Invoke-RegionalCutoff.ps1'
    $subscription = [guid]::NewGuid()
    $runId = [guid]::NewGuid()
    $nonceId = [guid]::NewGuid()
    $begin = [DateTimeOffset]::UtcNow
    $binding = @{
        RunId = $runId; Attempt = 1; Nonce = $nonceId; Stage = 'sample'
        Region = 'westeurope'; StartUtc = $begin; StopUtc = $begin.AddSeconds(1)
        ReleaseByUtc = $begin.AddSeconds(16); ShutdownSeconds = 15
        ShutdownProof = 'Synthetic local process test only'
    }
    $identity = "$runId/1/$nonceId/JobOnly"
    $baseId = "/subscriptions/$subscription/resourceGroups/yabt-$($runId.ToString('N'))-1-$($nonceId.ToString('N'))"
    $jobId = "$baseId/providers/Microsoft.App/jobs/yabt-$($nonceId.ToString('N').Substring(0, 24))"
    $lease = @{ Sealed = $false; Removed = $false; Verified = 0; Generation = [guid]::NewGuid().ToString() }
    $adapter = {
        param($call)
        $expectedId = if ($call.Operation -in 'Seal', 'Verify') { $baseId } else { $jobId }
        if ($call.Id -cne $expectedId -or $call.Owner -cne $identity) { throw 'Unowned actor.' }
        $reply = @{ Id = $expectedId; Owner = $identity; Generation = $lease.Generation; State = 'Refused' }
        if ($call.Operation -eq 'Seal') {
            $lease.Sealed = $launcher.Process.HasExited -and $worker.Process.HasExited
            if ($lease.Sealed) { $reply.State = 'Sealed' }
        }
        elseif ($lease.Sealed) {
            $gone = $orphan.Process.HasExited -and ![IO.File]::Exists($orphan.HandlePath)
            switch ($call.Operation) {
                Inspect {
                    $reply.State = if (!$orphan.Process.HasExited) { 'Active' }
                        elseif (!$gone) { 'Pending' }
                        elseif ($lease.Removed) { 'Absent' }
                        else { 'Idle' }
                }
                StopAll {
                    if ($call.Generation -ceq $lease.Generation -and !$orphan.Process.HasExited) {
                        $orphan.Process.Kill()
                        if ($orphan.Process.WaitForExit(3000)) { $reply.State = 'Accepted' }
                    }
                }
                Remove {
                    if ($gone -and $call.Generation -ceq $lease.Generation) {
                        $lease.Removed = $true
                        $reply.State = 'Accepted'
                    }
                }
                Verify {
                    if ($gone -and $lease.Removed) {
                        $lease.Verified++
                        $reply.State = 'Released'
                    }
                }
            }
        }
        return $reply
    }.GetNewClosure()

    # Drop both actors without a shutdown message. Only this test host and
    # the orphan survive. No simulated actor sends a cleanup acknowledgement.
    $launcher.Process.Kill()
    $worker.Process.Kill()
    if (!$launcher.Process.WaitForExit(3000) -or !$worker.Process.WaitForExit(3000) -or
        $orphan.Process.HasExited -or ![IO.File]::Exists($orphan.HandlePath)) { throw 'Loss setup failed.' }
    while ([DateTimeOffset]::UtcNow -lt $binding.StopUtc) { Start-Sleep -Milliseconds 25 }
    $receipt = & $cutoff -Permit $binding -SubscriptionId $subscription -Scope JobOnly -ControlPlane $adapter -Pause {
        Start-Sleep -Milliseconds 50
    }
    if (!$orphan.Process.HasExited -or [IO.File]::Exists($orphan.HandlePath) -or !$lease.Removed -or
        $lease.Verified -lt 2 -or $receipt.ReleasedNonce -ne $nonceId -or
        $receipt.ObservedUtc -ge $binding.ReleaseByUtc) { throw 'Local release unverified.' }
    'Local process test passed. Both actors lost, orphan exited and handle released. Azure untested.'
}
finally {
    foreach ($child in $children) {
        if (!$child.HasExited) { $child.Kill(); $null = $child.WaitForExit(3000) }
        $child.Dispose()
    }
}
