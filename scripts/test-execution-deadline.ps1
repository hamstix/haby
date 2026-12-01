$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/test-execution-deadline-cleanup.ps1"
. "$PSScriptRoot/invoke-test-with-deadline.ps1"
function Require([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
$directory = Join-Path ([IO.Path]::GetTempPath()) ('haby-execution-deadline-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory | Out-Null
try {
    $pwsh = (Get-Process -Id $PID).Path
    $quickDeadline = New-HabyTestExecutionDeadline 10
    $quick = Invoke-HabyOwnedTestProcess -File $pwsh -Arguments @('-NoProfile','-Command','exit 7') `
        -StandardOutputPath (Join-Path $directory 'quick.out') -StandardErrorPath (Join-Path $directory 'quick.err') -Deadline $quickDeadline
    Require ($quick.ExitCode -eq 7 -and $quick.Outcome -eq 'failed') 'Ordinary child failure was not preserved.'
    Require ($quick.ForcedTermination -eq $false -and $quick.TerminationConfirmed) 'Normal process completion was mislabeled.'
    Require ($quick.Cleanup -eq 'not-applicable') 'Normal process completion claimed an unobserved cleanup result.'

    $deadline = New-HabyTestExecutionDeadline 3
    $first = Invoke-HabyOwnedTestProcess -File $pwsh -Arguments @('-NoProfile','-Command','Start-Sleep -Seconds 2') `
        -StandardOutputPath (Join-Path $directory 'first.out') -StandardErrorPath (Join-Path $directory 'first.err') -Deadline $deadline
    Require ($first.Outcome -eq 'passed') 'First process under the shared deadline failed.'
    $second = Invoke-HabyOwnedTestProcess -File $pwsh -Arguments @('-NoProfile','-Command','Start-Sleep -Seconds 10') `
        -StandardOutputPath (Join-Path $directory 'second.out') -StandardErrorPath (Join-Path $directory 'second.err') -Deadline $deadline -GraceSeconds 1 -TerminationWaitSeconds 2
    Require ($second.Outcome -eq 'SuspectedHang' -and $second.ExitCode -eq 124) 'Deadline expiry was not a distinct nonzero SuspectedHang.'
    Require ($second.ElapsedMilliseconds -le 4000 -and $second.TerminationConfirmed) 'Shared deadline or bounded owned termination was not enforced.'
    Require ($second.Cleanup -in @('unknown','unconfirmed')) 'Timeout cleanup state was incorrectly green.'
    Require ($second.Cleanup -eq 'unknown' -or -not $second.ForcedTermination) 'Forced termination failed to mark cleanup unknown.'
    $refused = $false; try { New-HabyTestExecutionDeadline 7201 | Out-Null } catch { $refused = $true }
    Require $refused 'Execution deadline accepted more than the policy maximum.'
    Write-Output 'Execution deadline controls: ordinary exit, one absolute monotonic deadline, bounded graceful/forced termination and SuspectedHang classification passed.'
} finally {
    $owned = [IO.Path]::GetFullPath($directory)
    if ($owned.StartsWith([IO.Path]::GetFullPath([IO.Path]::GetTempPath()), [StringComparison]::OrdinalIgnoreCase)) { Remove-Item -LiteralPath $owned -Recurse -Force }
}
