$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/invoke-test-with-deadline.ps1"
function Require-Cleanup([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
$directory = Join-Path ([IO.Path]::GetTempPath()) ('haby-deadline-cleanup-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory | Out-Null
try {
    $node = @(Get-Command node -CommandType Application -ErrorAction Stop)[0].Source
    foreach ($code in @(0, 7)) {
        $ordinary = Invoke-HabyOwnedTestProcess -File $node -Arguments @('-e', "process.exit($code)") `
            -StandardOutputPath (Join-Path $directory "ordinary-$code.out") -StandardErrorPath (Join-Path $directory "ordinary-$code.err") -Deadline (New-HabyTestExecutionDeadline 10)
        $ordinary | ConvertTo-Json -Compress | Write-Output
        Require-Cleanup ($ordinary.ExitCode -eq $code -and $ordinary.TerminationConfirmed -and -not $ordinary.ForcedTermination) 'Ordinary child completion was not preserved.'
        Require-Cleanup ($ordinary.Cleanup -eq 'not-applicable') 'Ordinary child completion cleanup classification changed.'
    }
    if ($IsLinux) {
        # A real child accepts SIGINT and exits without claiming any cleanup evidence.
        $child = 'process.on("SIGINT",()=>process.exit(0));process.stdout.write("ready\n");setInterval(()=>{},1000);'
        $timed = Invoke-HabyOwnedTestProcess -File $node -Arguments @('-e', $child) `
            -StandardOutputPath (Join-Path $directory 'timed.out') -StandardErrorPath (Join-Path $directory 'timed.err') -Deadline (New-HabyTestExecutionDeadline 2) -GraceSeconds 1 -TerminationWaitSeconds 2
        $timed | ConvertTo-Json -Compress | Write-Output
        Require-Cleanup ($timed.Outcome -eq 'SuspectedHang' -and $timed.ExitCode -eq 124) 'Graceful deadline stop lost its timeout outcome.'
        Require-Cleanup ($timed.GracefulRequested -and -not $timed.ForcedTermination -and $timed.TerminationConfirmed) 'Control did not exercise a confirmed graceful deadline stop.'
        Require-Cleanup ((Get-Content -LiteralPath (Join-Path $directory 'timed.out') -Raw) -ceq "ready`n") 'Graceful child output was not captured.'
        Require-Cleanup ((Get-Item -LiteralPath (Join-Path $directory 'timed.err')).Length -eq 0) 'Graceful child reported an unexpected error.'
        Require-Cleanup ($timed.Cleanup -eq 'unknown') 'Graceful timeout without cleanup evidence was not unknown.'
        'PASS graceful timeout: nonzero SuspectedHang, confirmed unforced termination, captured output, cleanup unknown.'
    }
    'PASS ordinary completed children retain not-applicable cleanup.'
} finally {
    $owned = [IO.Path]::GetFullPath($directory)
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if ($owned.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase) -and [IO.Path]::GetFileName($owned) -match '^haby-deadline-cleanup-[a-f0-9]{32}$') { Remove-Item -LiteralPath $owned -Recurse -Force }
}
