function New-HabyTestExecutionDeadline {
    param([ValidateRange(1,7200)][int]$LimitSeconds = 7200)
    return [pscustomobject]@{ Clock = [Diagnostics.Stopwatch]::StartNew(); LimitSeconds = $LimitSeconds }
}

function Invoke-HabyOwnedTestProcess {
    param(
        [Parameter(Mandatory)][string]$File,
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$StandardOutputPath,
        [Parameter(Mandatory)][string]$StandardErrorPath,
        [Parameter(Mandatory)]$Deadline,
        [ValidateRange(1,300)][int]$GraceSeconds = 30,
        [ValidateRange(1,60)][int]$TerminationWaitSeconds = 10)

    if ($Deadline.LimitSeconds -isnot [int] -or $Deadline.Clock -isnot [Diagnostics.Stopwatch] -or
        $Deadline.LimitSeconds -lt 1 -or $Deadline.LimitSeconds -gt 7200) { throw 'Invalid test execution deadline.' }
    $remainingMilliseconds = [long][Math]::Floor(($Deadline.LimitSeconds - $Deadline.Clock.Elapsed.TotalSeconds) * 1000)
    if ($remainingMilliseconds -le 0) {
        return [pscustomobject]@{ ExitCode = 124; Outcome = 'SuspectedHang'; ElapsedMilliseconds = 0L; GracefulRequested = $false; ForcedTermination = $false; TerminationConfirmed = $true; Cleanup = 'unknown' }
    }

    $info = [Diagnostics.ProcessStartInfo]::new()
    if ($env:HABY_TEST_PEER_CONTROL -eq 'required' -and [IO.Path]::GetFileNameWithoutExtension($File) -ceq 'dotnet') {
        $Arguments = @((Join-Path $PSScriptRoot 'test-execution-control.mjs'), $File) + $Arguments
        $File = @(Get-Command node -CommandType Application -ErrorAction Stop)[0].Source
    }
    $info.WorkingDirectory = (Get-Location).ProviderPath
    $info.FileName = $File
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    $stdoutStream = $null; $stderrStream = $null; $stdoutCopy = $null; $stderrCopy = $null
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $timedOut = $false; $gracefulRequested = $false; $forced = $false; $terminated = $false
    try {
        $stdoutStream = [IO.File]::Open($StandardOutputPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
        $stderrStream = [IO.File]::Open($StandardErrorPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
        if (-not $process.Start()) { throw 'Test process did not start.' }
        $stdoutCopy = $process.StandardOutput.BaseStream.CopyToAsync($stdoutStream)
        $stderrCopy = $process.StandardError.BaseStream.CopyToAsync($stderrStream)
        if (-not $process.WaitForExit([int][Math]::Min([int]::MaxValue, $remainingMilliseconds))) {
            $timedOut = $true
            if ($IsLinux) {
                $kill = @(Get-Command kill -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1)
                if ($kill.Count -eq 1) {
                    & $kill[0].Source -INT $process.Id *> $null
                    $gracefulRequested = $LASTEXITCODE -eq 0
                }
            } elseif ($IsWindows) {
                try { $gracefulRequested = $process.CloseMainWindow() } catch { $gracefulRequested = $false }
            }
            if (-not $process.WaitForExit($GraceSeconds * 1000)) {
                $forced = $true
                try { $process.Kill($true) } catch { }
                $terminated = $process.WaitForExit($TerminationWaitSeconds * 1000)
            } else { $terminated = $true }
        } else { $terminated = $true }
        if ($terminated) {
            if (-not $stdoutCopy.Wait(5000) -or -not $stderrCopy.Wait(5000)) { $terminated = $false }
        }
        $exitCode = if ($timedOut) { 124 } elseif ($terminated) { $process.ExitCode } else { 125 }
        $outcome = if ($timedOut) { 'SuspectedHang' } elseif ($terminated -and $exitCode -eq 0) { 'passed' } elseif ($terminated) { 'failed' } else { 'termination-unconfirmed' }
        return [pscustomobject]@{
            ExitCode = $exitCode
            Outcome = $outcome
            ElapsedMilliseconds = $watch.ElapsedMilliseconds
            GracefulRequested = $gracefulRequested
            ForcedTermination = $forced
            TerminationConfirmed = $terminated
            Cleanup = $(if ($timedOut -or $forced -or -not $terminated) { 'unknown' } else { 'not-applicable' })
        }
    } finally {
        if ($stdoutStream) { $stdoutStream.Dispose() }
        if ($stderrStream) { $stderrStream.Dispose() }
        $process.Dispose()
    }
}
