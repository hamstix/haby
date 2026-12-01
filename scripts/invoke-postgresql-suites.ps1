function Invoke-HabyPostgreSqlSuites {
    param([string]$Project, [string]$Artifacts, [string]$Private, [string]$Safe,
        [object[]]$Coverage, [string[]]$Suites, [string]$MapPath, [string]$PlanPath,
        [int]$ServerLimit, [int]$HostLimit, [switch]$AnonymousReflectionPrecheck, [string]$Source,
        [string]$TestCase = '', [string]$TestGroup = '', [switch]$ExternalFocused, [string]$SelectionPath = '',
        [ValidateRange(1,7200)][int]$ExecutionLimitSeconds = 7200, [scriptblock]$TestProcessInvoker)
    . "$PSScriptRoot/invoke-test-with-deadline.ps1"
    $focused = Get-HabyFocusedPostgreSqlSelection $Coverage $TestCase $TestGroup $SelectionPath
    if ($ExternalFocused -and -not $focused) { throw 'External focused accounting cannot waive full resource checks.' }
    if ($focused -and $AnonymousReflectionPrecheck) { throw 'Focused execution cannot run the full reflection precheck.' }
    if ($focused) { $Suites = @($focused.suites) }
    $firstExit = 0; $failedReport = $false
    $reports = [Collections.Generic.List[object]]::new()
    $trx = [Collections.Generic.List[string]]::new()
    $resourceGroups = [Collections.Generic.List[object]]::new()
    $oldTiming = $env:HABY_TEST_TIMING_DIRECTORY
    $precheck = $null; $executionDeadline = $null; $executionTimeout = $null
    try {
        if ($AnonymousReflectionPrecheck) {
            . "$PSScriptRoot/anonymous-reflection-precheck.ps1"
            $executionDeadline = New-HabyTestExecutionDeadline $ExecutionLimitSeconds
            $precheck = Invoke-HabyAnonymousReflectionPrecheck -Project $Project -Artifacts $Artifacts -Private $Private -Safe $Safe -Coverage $Coverage -Source $Source -ExecutionDeadline $executionDeadline -TestProcessInvoker $TestProcessInvoker
            if ($precheck.exitCode -ne 0) {
                return [pscustomobject]@{ exitCode = $precheck.exitCode; reportingFailed = $precheck.reportingFailed
                    precheck = $precheck; groups = @(); trxPaths = @() }
            }
        }
        foreach ($suite in $Suites) {
            $raw = Join-Path $Private $suite; $output = Join-Path $Safe $suite
            New-Item -ItemType Directory -Path $raw, $output | Out-Null
            if ($IsLinux) { [IO.File]::SetUnixFileMode($raw, [IO.UnixFileMode]448) }
            $expected = @($(if ($focused) { $focused.cases } else { $Coverage }) | Where-Object suite -CEQ $suite)
            $filter = if ($focused) { $focused.filter } else { Get-HabySuiteFilter $Coverage $suite }
            $watch = [Diagnostics.Stopwatch]::StartNew()
            $phase = 'discovery'; $exitCode = 0; $discoverySeconds = $null; $testSeconds = $null; $exportSeconds = $null
            try {
                & dotnet test $Project --no-build --no-restore --artifacts-path $Artifacts --list-tests --filter $filter *> (Join-Path $raw 'discovery.log')
                if ($LASTEXITCODE -ne 0) { $exitCode = $LASTEXITCODE; throw 'Filtered discovery failed.' }
                try { $discovered = @(Get-PostgreSqlCoverageCases (Join-Path $raw 'discovery.log') $MapPath) }
                catch {
                    if ($_.Exception.Message -ceq 'No discovered integration cases.') { $phase = 'discovery-empty' }
                    throw
                }
                Assert-HabyInventory $expected $discovered
                if ($null -eq $executionDeadline) { $executionDeadline = New-HabyTestExecutionDeadline $ExecutionLimitSeconds }
                $discoverySeconds = $watch.Elapsed.TotalSeconds; $watch.Restart(); $phase = 'test'
                $env:HABY_TEST_TIMING_DIRECTORY = $output
                $testArguments = @('test', $Project, '--no-build', '--no-restore', '--artifacts-path', $Artifacts, '--filter', $filter, '--logger', 'trx;LogFileName=full.trx', '--results-directory', $raw)
                $stdoutPath = Join-Path $raw 'test.stdout.log'; $stderrPath = Join-Path $raw 'test.stderr.log'
                if ($TestProcessInvoker) {
                    $testResult = & $TestProcessInvoker (Get-Command dotnet -ErrorAction Stop).Source $testArguments $stdoutPath $stderrPath $executionDeadline
                } else {
                    $dotnet = @(Get-Command dotnet -CommandType Application -ErrorAction Stop)[0].Source
                    $testResult = Invoke-HabyOwnedTestProcess -File $dotnet -Arguments $testArguments -StandardOutputPath $stdoutPath -StandardErrorPath $stderrPath -Deadline $executionDeadline
                }
                $exitCode = [int]$testResult.ExitCode; $testSeconds = $watch.Elapsed.TotalSeconds
                if ($testResult.Outcome -eq 'SuspectedHang') {
                    $primary = [pscustomobject]@{ suite = $suite; outcome = 'SuspectedHang'; elapsedMilliseconds = $testResult.ElapsedMilliseconds
                        limitSeconds = $ExecutionLimitSeconds; forcedTermination = $testResult.ForcedTermination; terminationConfirmed = $testResult.TerminationConfirmed; cleanup = $testResult.Cleanup }
                    $primary | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $Safe 'execution-deadline.json') -Encoding utf8
                    $executionTimeout = $primary
                }
                if ($firstExit -eq 0 -and $exitCode -ne 0) { $firstExit = $exitCode }
                $path = Join-Path $raw 'full.trx'; $trx.Add($path)
                $watch.Restart(); $phase = 'export'
                & "$PSScriptRoot/export-postgresql-timing.ps1" -TrxPath $path -OutputDirectory $output
                $executed = @(Get-Content (Join-Path $output 'cases.json') -Raw | ConvertFrom-Json)
                Assert-PostgreSqlCoverage $expected $executed
                if ($focused) { Assert-HabyFocusedGatePlan $executed $PlanPath $TestCase $TestGroup @($suite) $SelectionPath }
                else { Assert-HabyGatePlan $executed $PlanPath 'postgresql-integration' @($suite) }
                if (-not $ExternalFocused) {
                    $resources = Get-Content (Join-Path $output 'resources.json') -Raw | ConvertFrom-Json
                    Assert-HabyResourceCounts $resources $ServerLimit $HostLimit
                    $resourceGroups.Add($resources)
                }
                $exportSeconds = $watch.Elapsed.TotalSeconds; $phase = 'complete'
            } catch {
                $failedReport = $true
                if ($firstExit -eq 0) { $firstExit = $(if ($exitCode -ne 0) { $exitCode } else { 1 }) }
                Write-Warning 'Suite discovery/report/cleanup failed; protected output withheld. Remaining suites are unperformed when cleanup is unconfirmed.'
            }
            $outcome = if ($testResult -and $testResult.Outcome -eq 'SuspectedHang') { 'SuspectedHang' } elseif ($exitCode -in @(130, 143)) { 'canceled' } elseif ($phase -eq 'discovery-empty') { 'zero-discovery' } elseif ($phase -eq 'discovery') { 'discovery-failed' } elseif ($phase -ne 'complete') { 'reporting-failed' } elseif ($exitCode -ne 0) { 'failed' } else { 'passed' }
            $reports.Add([pscustomobject]@{ suite = $suite; expected = $expected.Count; phase = $phase; testExitCode = $exitCode; outcome = $outcome
                discoverySeconds = $discoverySeconds; testSeconds = $testSeconds; exportSeconds = $exportSeconds })
            if ($phase -ne 'complete') { break }
        }
    } catch {
        $failedReport = $true
        if ($firstExit -eq 0) { $firstExit = 1 }
        Write-Warning 'Suite orchestration failed; existing primary exit retained and protected output withheld.'
    } finally { $env:HABY_TEST_TIMING_DIRECTORY = $oldTiming }
    # Aggregate numeric counts only; peaks are maxima, not sums of parallel peaks.
    try { if ($resourceGroups.Count) {
        $combined = [ordered]@{ limit = $ServerLimit; hostGroupLimit = $HostLimit }
        foreach ($field in @('active','startupAttempts','ready','cleaned','startupFailed','cleanupFailed','catalogDatabasesCreated','catalogDatabasesDropped','capacityRefused','readyActive','hostGroupsActive','hostCapacityRefused')) {
            $combined[$field] = [int]($resourceGroups | Measure-Object -Property $field -Sum).Sum
        }
        foreach ($field in @('peakReservedServers','peakSuiteReservedServers','peakControlReservedServers','peakReadyServers','peakReadySuiteServers','peakReadyControlServers','peakHostGroups')) {
            $combined[$field] = [int]($resourceGroups | Measure-Object -Property $field -Maximum).Maximum
        }
        $combined | ConvertTo-Json | Set-Content (Join-Path $Safe 'resources.json') -Encoding utf8
    } } catch {
        $failedReport = $true
        if ($firstExit -eq 0) { $firstExit = 1 }
        Write-Warning 'Aggregate resource report unavailable; existing primary exit retained.'
    }
    if ($precheck -and $precheck.outcome -eq 'SuspectedHang') { $executionTimeout = Get-Content (Join-Path $Safe 'anonymous-reflection-precheck/execution-deadline.json') -Raw | ConvertFrom-Json }
    return [pscustomobject]@{ exitCode = $firstExit; reportingFailed = $failedReport; precheck = $precheck; executionDeadline = $executionDeadline; executionTimeout = $executionTimeout; groups = $reports.ToArray(); trxPaths = $trx.ToArray() }
}
