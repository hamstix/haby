param([Parameter(Mandatory)][string]$ResultsDirectory, [switch]$Docker, [AllowEmptyString()][string]$Suite = 'full', [switch]$AnonymousReflectionPrecheck,
    [string]$TestCase = '', [string]$TestGroup = '', [string]$SelectionPath = '', [ValidateRange(1,7200)][int]$ExecutionLimitSeconds = 7200,
    [scriptblock]$TestProcessInvoker)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path $PSScriptRoot -Parent
. "$PSScriptRoot/invoke-test-with-deadline.ps1"
. "$PSScriptRoot/test-suite-plan.ps1"
$selectedSuites = @(Get-HabyPostgreSqlSuites $Suite)
$focused = Test-HabyFocusedPostgreSqlArguments $TestCase $TestGroup $SelectionPath
Assert-HabyFocusedPostgreSqlPlan (Join-Path $PSScriptRoot '../tests/Haby.PostgreSql.IntegrationTests/suite-gate-map.json') $TestCase $TestGroup $SelectionPath
if ($focused -and ($Suite -cne 'full' -or $AnonymousReflectionPrecheck)) { throw 'Focused selection cannot be combined with suite selection or the full reflection precheck.' }
$gateSuites = if ($Suite -ceq 'full') { @('functional','infrastructure-qualification') } else { @($Suite) }
if (-not $Docker -and $Suite -cne 'full') { throw 'Explicit suite selection requires the Docker entrypoint.' }
if ($AnonymousReflectionPrecheck -and (-not $Docker -or $Suite -cne 'full')) { throw 'Named reflection precheck requires Docker full mode.' }
if ($SelectionPath) {
    $selection = Get-Content -LiteralPath $SelectionPath -Raw | ConvertFrom-Json
    $head = (& git -C $root rev-parse HEAD | Out-String).Trim()
    $tree = (& git -C $root rev-parse 'HEAD^{tree}' | Out-String).Trim()
    if ($selection.source -cne $head -or $selection.tree -cne $tree) { throw 'Stale union selection source/tree.' }
}
$destination = [IO.Path]::GetFullPath($ResultsDirectory)
if (Test-Path $destination) { throw 'Use a new results directory for each measurement.' }
New-Item -ItemType Directory -Force $destination | Out-Null
$private = Join-Path $destination 'private'
$safe = Join-Path $destination 'safe'
New-Item -ItemType Directory -Force $private, $safe | Out-Null
$project = Join-Path $root 'tests/Haby.PostgreSql.IntegrationTests/Haby.PostgreSql.IntegrationTests.csproj'
$artifacts = Join-Path $root '.artifacts'
$phases = [Collections.Generic.List[object]]::new()
$wall = [Diagnostics.Stopwatch]::StartNew()
$testExit = 1
$reportFailed = $false
$primaryPhase = 'not-started'
$preflight = $null
$coverage = @()
$cleanupExit = $null
$oldDockerHost = $env:DOCKER_HOST
$oldSourceRoot = $env:HABY_TEST_SOURCE_ROOT
$oldCompositionSample = $env:HABY_COMPOSITION_SAMPLE_PATH
$compositionHash = $null
$suiteExecution = $null; $executionTimeout = $null
$rawTrxPaths = @((Join-Path $private 'full.trx'))
$sha = (& git -C $root rev-parse HEAD | Out-String).Trim()
$diff = (& git -C $root diff --binary HEAD | Out-String)
$diffHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($diff))).ToLowerInvariant()
$untracked = @(& git -C $root ls-files --others --exclude-standard)
$assemblyHash = $null
$packages = [xml](Get-Content (Join-Path $root 'Directory.Packages.props') -Raw)
$runnerPackages = @($packages.Project.ItemGroup.PackageVersion | Where-Object Include -in @('xunit', 'xunit.runner.visualstudio', 'Microsoft.NET.Test.Sdk', 'Npgsql', 'Testcontainers.PostgreSql') |
    ForEach-Object { [pscustomobject]@{ name = $_.Include; version = $_.Version } })
$oldTimingDirectory = $env:HABY_TEST_TIMING_DIRECTORY
$oldProgressSource = $env:HABY_TEST_PROGRESS_SOURCE
$env:HABY_TEST_PROGRESS_SOURCE = $sha
$env:HABY_TEST_TIMING_DIRECTORY = $safe
try {
    $env:HABY_TEST_SOURCE_ROOT = $root
    $blocked = $false
    if ($Docker) {
        Push-Location $root
        . (Join-Path $PSScriptRoot 'postgresql-docker-preflight.ps1')
        . (Join-Path $PSScriptRoot 'postgresql-coverage.ps1')
        . (Join-Path $PSScriptRoot 'invoke-postgresql-suites.ps1')
        $primaryPhase = 'preflight'; $timer = [Diagnostics.Stopwatch]::StartNew()
        if ($IsLinux) { [IO.File]::SetUnixFileMode($private, [IO.UnixFileMode]448) }
        $prerequisites = Invoke-PostgreSqlDockerPrerequisites $root $private
        $owned = $null
        $phases.Add([pscustomobject]@{ phase = 'preflight'; seconds = $timer.Elapsed.TotalSeconds; exitCode = $prerequisites.exitCode })
        $testExit = $prerequisites.exitCode; $cleanupExit = [int]($prerequisites.cleanup -ne 'ok')
        if ($testExit -eq 0) {
            $primaryPhase = 'owned-server-preflight'; $timer.Restart()
            $owned = Invoke-PostgreSqlOwnedServerCheck -LogDirectory $private
            $testExit = $owned.exitCode; $cleanupExit = [int]($owned.cleanup -ne 'ok')
            $phases.Add([pscustomobject]@{ phase = 'owned-server-preflight'; seconds = $timer.Elapsed.TotalSeconds; exitCode = $testExit })
        }
        $preflight = [pscustomobject]@{ prerequisites = $prerequisites; ownedServer = $owned }
        $preflight | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $safe 'preflight.json') -Encoding utf8
        $blocked = $testExit -ne 0
        if ($blocked) { Write-Warning 'PostgreSQL prerequisites/owned-server cleanup failed. See safe/preflight.json and the documented code/action table; raw driver output is private.' }
    }
    foreach ($phase in @('restore', 'build', 'test')) {
        if ($blocked) { break }
        $primaryPhase = $phase
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $arguments = @($phase, $project, '--artifacts-path', $artifacts)
        if ($phase -eq 'build') { $arguments += '--no-restore' }
        if ($phase -eq 'test') {
            if ('functional' -cin $selectedSuites) {
                $primaryPhase = 'composition-publication'
                $publication = Join-Path $destination 'composition-sample'
                & dotnet publish (Join-Path $root 'tools/Haby.Operator.Composition.Sample/Haby.Operator.Composition.Sample.csproj') -c Release --artifacts-path $artifacts -p:TreatWarningsAsErrors=true -o $publication *> (Join-Path $private 'composition-publication.log')
                $publishExit = $LASTEXITCODE
                $phases.Add([pscustomobject]@{ phase = 'composition-publication'; seconds = $timer.Elapsed.TotalSeconds; exitCode = $publishExit })
                if ($publishExit -ne 0) { $testExit = $publishExit; break }
                $env:HABY_COMPOSITION_SAMPLE_PATH = Join-Path $publication 'Haby.Operator.Composition.Sample.dll'
                $compositionHash = (Get-FileHash -LiteralPath $env:HABY_COMPOSITION_SAMPLE_PATH -Algorithm SHA256).Hash.ToLowerInvariant()
                $timer.Restart()
                $primaryPhase = 'test'
            }
            if ($Docker -or $focused) {
                . "$PSScriptRoot/postgresql-coverage.ps1"
                . "$PSScriptRoot/invoke-postgresql-suites.ps1"
                & dotnet test $project --no-build --no-restore --artifacts-path $artifacts --list-tests *> (Join-Path $private 'discovery.log')
                $discoveryExit = $LASTEXITCODE
                $phases.Add([pscustomobject]@{ phase = 'discovery'; seconds = $timer.Elapsed.TotalSeconds; exitCode = $discoveryExit })
                if ($discoveryExit -ne 0) { $testExit = $discoveryExit; $primaryPhase = 'discovery'; break }
                $primaryPhase = 'discovery-coverage'
                $coverage = @(Get-PostgreSqlCoverageCases (Join-Path $private 'discovery.log') (Join-Path $root 'tests/Haby.PostgreSql.IntegrationTests/coverage-map.json'))
                Assert-PostgreSqlBaselineCoverage $coverage (Join-Path $root 'tests/Haby.PostgreSql.IntegrationTests/baseline-cases.json')
                $planPath = Join-Path $root 'tests/Haby.PostgreSql.IntegrationTests/suite-gate-map.json'
                Assert-HabyGatePlan $coverage $planPath 'postgresql-integration' @('functional','infrastructure-qualification')
                $selectedCoverage = @($coverage | Where-Object { $_.suite -cin $selectedSuites })
                $allCoverage = $coverage
                if ($focused) {
                    $selection = Get-HabyFocusedPostgreSqlSelection $coverage $TestCase $TestGroup $SelectionPath
                    $selectedCoverage = @($selection.cases)
                    $selectedSuites = @($selection.suites)
                    $gateSuites = $selectedSuites
                }
                [pscustomobject]@{ status = 'discovered-not-executed'; cases = $coverage } | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $safe 'coverage.json') -Encoding utf8
                $timer.Restart()
                $primaryPhase = 'test'
                $assemblyPath = Join-Path $artifacts 'bin/Haby.PostgreSql.IntegrationTests/debug/Haby.PostgreSql.IntegrationTests.dll'
                if (Test-Path $assemblyPath) { $assemblyHash = (Get-FileHash $assemblyPath -Algorithm SHA256).Hash.ToLowerInvariant() }
                $suiteExecution = Invoke-HabyPostgreSqlSuites -Project $project -Artifacts $artifacts -Private $private -Safe $safe -Coverage $coverage -Suites $selectedSuites -MapPath (Join-Path $root 'tests/Haby.PostgreSql.IntegrationTests/coverage-map.json') -PlanPath $planPath -ServerLimit $prerequisites.serverLimit -HostLimit $prerequisites.hostGroupLimit -AnonymousReflectionPrecheck:$AnonymousReflectionPrecheck -Source $sha -TestCase $TestCase -TestGroup $TestGroup -ExternalFocused:($focused -and -not $Docker) -SelectionPath $SelectionPath -ExecutionLimitSeconds $ExecutionLimitSeconds -TestProcessInvoker $TestProcessInvoker
                $executionTimeout = $suiteExecution.executionTimeout
                if ($suiteExecution.precheck -and $suiteExecution.precheck.exitCode -ne 0) { $primaryPhase = 'anonymous-reflection-precheck' }
                $testExit = $suiteExecution.exitCode; $reportFailed = $suiteExecution.reportingFailed
                $rawTrxPaths = @($suiteExecution.trxPaths); $coverage = if ($Suite -ceq 'full' -and -not $focused) { $allCoverage } else { $selectedCoverage }
                $phases.Add([pscustomobject]@{ phase = 'test'; seconds = $timer.Elapsed.TotalSeconds; exitCode = $testExit })
                break
            }
            $assemblyPath = Join-Path $artifacts 'bin/Haby.PostgreSql.IntegrationTests/debug/Haby.PostgreSql.IntegrationTests.dll'
            if (Test-Path $assemblyPath) { $assemblyHash = (Get-FileHash $assemblyPath -Algorithm SHA256).Hash.ToLowerInvariant() }
            $arguments += @('--no-build', '--logger', 'trx;LogFileName=full.trx', '--results-directory', $private)
        }
        if ($phase -eq 'test') {
            $executionDeadline = New-HabyTestExecutionDeadline $ExecutionLimitSeconds
            $stdout = Join-Path $private 'test.stdout.log'; $stderr = Join-Path $private 'test.stderr.log'
            if ($TestProcessInvoker) {
                $testResult = & $TestProcessInvoker (Get-Command dotnet -ErrorAction Stop).Source $arguments $stdout $stderr $executionDeadline
            } else {
                $dotnet = @(Get-Command dotnet -CommandType Application -ErrorAction Stop)[0].Source
                $testResult = Invoke-HabyOwnedTestProcess -File $dotnet -Arguments $arguments -StandardOutputPath $stdout -StandardErrorPath $stderr -Deadline $executionDeadline
            }
            $code = [int]$testResult.ExitCode
            if ($testResult.Outcome -eq 'SuspectedHang') {
                $executionTimeout = [pscustomobject]@{ outcome = 'SuspectedHang'; elapsedMilliseconds = $testResult.ElapsedMilliseconds
                    limitSeconds = $ExecutionLimitSeconds; forcedTermination = $testResult.ForcedTermination; terminationConfirmed = $testResult.TerminationConfirmed; cleanup = $testResult.Cleanup }
                $executionTimeout | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $safe 'execution-deadline.json') -Encoding utf8
            }
        } else {
            & dotnet @arguments *> (Join-Path $private "$phase.log")
            $code = $LASTEXITCODE
        }
        $phases.Add([pscustomobject]@{ phase = $phase; seconds = $timer.Elapsed.TotalSeconds; exitCode = $code })
        if ($code -ne 0) { $testExit = $code; break }
        if ($phase -eq 'test') { $testExit = $code }
    }
} catch {
    if ($testExit -eq 0) { $testExit = 1 }
    Write-Warning 'PostgreSQL runner phase failed; protected exception output withheld. Consult the phase/preflight metadata.'
} finally {
    $env:HABY_TEST_TIMING_DIRECTORY = $oldTimingDirectory
    $env:HABY_TEST_PROGRESS_SOURCE = $oldProgressSource
    $env:HABY_TEST_SOURCE_ROOT = $oldSourceRoot
    $env:HABY_COMPOSITION_SAMPLE_PATH = $oldCompositionSample
    try {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        try {
            & (Join-Path $PSScriptRoot 'export-postgresql-timing.ps1') -TrxPath $rawTrxPaths -OutputDirectory $safe
            if ($Docker -or $focused) {
                $executed = @(Get-Content (Join-Path $safe 'cases.json') -Raw | ConvertFrom-Json)
                Assert-PostgreSqlCoverage $coverage $executed
                if ($Docker) {
                    $resources = Get-Content -LiteralPath (Join-Path $safe 'resources.json') -Raw | ConvertFrom-Json
                    Assert-HabyResourceCounts $resources $preflight.prerequisites.serverLimit $preflight.prerequisites.hostGroupLimit
                }
                if ($focused) { Assert-HabyFocusedGatePlan $executed $planPath $TestCase $TestGroup $gateSuites $SelectionPath }
                else { Assert-HabyGatePlan $executed $planPath 'postgresql-integration' $gateSuites }
                [pscustomobject]@{ status = $(if ($focused) { 'focused' } elseif ($Suite -ceq 'full') { 'complete' } else { 'selected-complete' }); selection = $(if ($focused) { 'focused' } else { $Suite }); selectedSuites = $selectedSuites
                    discovered = $coverage.Count; executed = $executed.Count; cases = $coverage } |
                    ConvertTo-Json -Depth 7 | Set-Content (Join-Path $safe 'coverage.json') -Encoding utf8
            }
        } catch {
            $reportFailed = $true
            # Do not surface parser exceptions containing raw diagnostic content.
            Write-Warning 'Timing export failed; raw results remain private.'
        }
        $phases.Add([pscustomobject]@{ phase = 'artifact-export'; seconds = $timer.Elapsed.TotalSeconds; exitCode = [int]$reportFailed })
        $buildWarningCodes = @()
        if (Test-Path (Join-Path $private 'build.log')) {
            [string]$buildText = Get-Content (Join-Path $private 'build.log') -Raw
            if (-not [string]::IsNullOrEmpty($buildText)) {
                $buildWarningCodes = @([regex]::Matches($buildText, '(?i)\bwarning\s+([A-Z]+[0-9]+)') | ForEach-Object { $_.Groups[1].Value.ToUpperInvariant() } | Sort-Object -Unique)
            }
        }
        $endSha = (& git -C $root rev-parse HEAD | Out-String).Trim()
        $endDiff = (& git -C $root diff --binary HEAD | Out-String)
        $endDiffHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($endDiff))).ToLowerInvariant()
        [pscustomobject]@{
            source = $sha; trackedDiffSha256 = $diffHash; sdk = (& dotnet --version | Out-String).Trim()
            testAssemblySha256 = $assemblyHash
            compositionSampleSha256 = $compositionHash
            untrackedFileCountAtStart = $untracked.Count
            sourceChangedDuringRun = $sha -ne $endSha -or $diffHash -ne $endDiffHash
            installedRuntimes = @(& dotnet --list-runtimes | ForEach-Object { ($_ -split ' ')[0..1] -join ' ' })
            os = [Runtime.InteropServices.RuntimeInformation]::OSDescription
            architecture = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString()
            processors = [Environment]::ProcessorCount; configuration = 'Debug'
            parallelism = $(if ($Docker) { 'Bounded xUnit collections; per-case product concurrency retained; see resources.json' } else { 'xUnit CPU-bound default; existing exclusive collections unchanged' })
            runnerPackages = $runnerPackages
            buildWarningCodes = $buildWarningCodes
            externalCluster = $env:HABY_POSTGRESQL_EPHEMERAL_EXTERNAL -eq '1'
            requiredAot = $env:HABY_AOT_CLI_REQUIRED -eq '1'
            wallSeconds = $wall.Elapsed.TotalSeconds; testExitCode = $testExit; phases = $phases
            entrypoint = $(if ($Docker) { 'hosted-linux-docker' } else { 'existing-measured' })
            primaryPhase = $primaryPhase; preflightCleanupExitCode = $cleanupExit; reportingFailed = $reportFailed; testExecutionTimeout = $executionTimeout
            selection = $(if ($focused) { 'focused' } else { $Suite }); selectedSuites = $selectedSuites; groups = $suiteExecution.groups; precheck = $suiteExecution.precheck
            qualification = $(if ($focused) { 'focused-only-not-final' } else { 'existing-suite' })
            fixtureCleanup = 'Owned by existing fixtures; failures remain xUnit failures. Preflight cleanup is reported separately.'
        } | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $safe 'measurement.json') -Encoding utf8
        Write-Output ('POSTGRESQL_MEASUREMENT ' + (Get-Content (Join-Path $safe 'measurement.json') -Raw | ConvertFrom-Json | ConvertTo-Json -Depth 5 -Compress))
        if (Test-Path (Join-Path $safe 'cases.json')) {
            foreach ($case in @(Get-Content (Join-Path $safe 'cases.json') -Raw | ConvertFrom-Json)) {
                Write-Output ('POSTGRESQL_CASE ' + ($case | Select-Object method, case, outcome, seconds | ConvertTo-Json -Compress))
            }
        }
    } catch {
        $reportFailed = $true
        Write-Warning 'Timing report unavailable; output withheld and test exit preserved.'
    }
    if ($Docker) { $env:DOCKER_HOST = $oldDockerHost; Pop-Location }
}
if ($testExit -ne 0) { exit $testExit }
if ($reportFailed) { exit 1 }
exit 0
