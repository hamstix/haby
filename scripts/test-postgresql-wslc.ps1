param([string]$ResultsDirectory = (Join-Path $PSScriptRoot ('../.artifacts/postgresql-' + [Guid]::NewGuid().ToString('N'))),
    [string]$TestCase = '', [string]$TestGroup = '', [string]$SelectionPath = '')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. "$PSScriptRoot/postgresql-wslc-receipts.ps1"
Assert-HabyWslcReceiptSerialization
$commandReceipts = [Collections.Generic.List[object]]::new()
function Invoke-OwnedWslc([string]$Kind, [string[]]$CommandArguments, [int]$TimeoutSeconds) {
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = [Diagnostics.ProcessStartInfo]::new((Get-Command wslc -ErrorAction Stop).Source)
    $process.StartInfo.UseShellExecute = $false
    $process.StartInfo.CreateNoWindow = $true
    $process.StartInfo.RedirectStandardOutput = $true
    $process.StartInfo.RedirectStandardError = $true
    foreach ($argument in $CommandArguments) { $process.StartInfo.ArgumentList.Add($argument) }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $entry = [ordered]@{ kind = $Kind; timeoutSeconds = $TimeoutSeconds; processId = $null
        state = 'start-failed'; exitCode = $null; terminated = $false; drained = $false; elapsedMilliseconds = 0 }
    $output = ''
    try {
        if (-not $process.Start()) { throw 'Helper start refused.' }
        $entry.processId = $process.Id
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if ($process.WaitForExit($TimeoutSeconds * 1000)) {
            $entry.terminated = $true
            $entry.exitCode = $process.ExitCode
            $entry.state = 'exited'
        } else {
            $entry.state = 'timed-out'
            try { $process.Kill($true) } catch { }
            $entry.terminated = $process.WaitForExit(5000)
        }
        $drain = [Threading.Tasks.Task]::WhenAll([Threading.Tasks.Task[]]@($stdout, $stderr))
        try { $entry.drained = $drain.Wait(5000) } catch { $entry.drained = $false }
        if ($entry.state -eq 'exited' -and $entry.drained) { $output = $stdout.Result }
    } catch { $entry.state = 'helper-failed' }
    finally {
        if ($null -ne $entry.processId -and -not $entry.terminated) {
            try { $process.Kill($true); $entry.terminated = $process.WaitForExit(5000) } catch { }
        }
        $entry.elapsedMilliseconds = $watch.ElapsedMilliseconds
        $commandReceipts.Add([pscustomobject]$entry)
        $process.Dispose()
    }
    return [pscustomobject]@{ success = ($entry.state -eq 'exited' -and $entry.exitCode -eq 0 -and $entry.drained)
        output = $output }
}
. "$PSScriptRoot/test-suite-plan.ps1"
$null = Test-HabyFocusedPostgreSqlArguments $TestCase $TestGroup $SelectionPath
Assert-HabyFocusedPostgreSqlPlan (Join-Path $PSScriptRoot '../tests/Haby.PostgreSql.IntegrationTests/suite-gate-map.json') $TestCase $TestGroup $SelectionPath

if ($SelectionPath) {
    $selection = Get-Content -LiteralPath $SelectionPath -Raw | ConvertFrom-Json
    $root = Split-Path $PSScriptRoot -Parent
    if ($selection.source -cne ((& git -C $root rev-parse HEAD | Out-String).Trim()) -or $selection.tree -cne ((& git -C $root rev-parse 'HEAD^{tree}' | Out-String).Trim())) { throw 'Stale union source/tree before WSLc startup.' }
}
if (-not (Get-Command wslc -ErrorAction SilentlyContinue)) { throw 'wslc is unavailable in this PowerShell process.' }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'dotnet is unavailable in this PowerShell process.' }
$help = Invoke-OwnedWslc 'help' @('run', '--help') 15
$helpText = $help.output
$missingOptions = @('--detach', '--rm', '--name', '--publish', '--env', '--tmpfs') |
    Where-Object { -not $helpText.Contains($_) }
if (-not $help.success -or $missingOptions.Count -gt 0) { throw 'Required wslc run options are unavailable.' }

$name = 'haby-pg-test-' + [Guid]::NewGuid().ToString('N').Substring(0, 16)
$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
$listener.Stop()
$password = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
$receiptPath = [IO.Path]::GetFullPath($ResultsDirectory) + '.wslc.json'
if (Test-Path -LiteralPath $receiptPath) { throw 'Use a new isolation receipt path.' }
$receipt = [ordered]@{
    source = ((& git -C (Split-Path $PSScriptRoot -Parent) rev-parse HEAD | Out-String).Trim())
    invocation = [ordered]@{ script = $PSCommandPath; resultsDirectory = [IO.Path]::GetFullPath($ResultsDirectory)
        testCase = $TestCase; testGroup = $TestGroup; selectionPath = $SelectionPath }
    image = 'postgres:17.6-alpine'; container = $name; hostAddress = '127.0.0.1'; hostPort = $port
    storage = 'run-owned tmpfs /var/lib/postgresql/data'; actual = $null; cleanup = 'not-attempted'
    creation = 'not-attempted'; commands = $commandReceipts
}
$receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $receiptPath -Encoding utf8
$ownedId = $null
$testExitCode = 1
$primaryExitCode = 1
$cleanupState = 'not-attempted'
$oldMode = [Environment]::GetEnvironmentVariable('HABY_POSTGRESQL_EPHEMERAL_EXTERNAL')
$oldConnection = [Environment]::GetEnvironmentVariable('HABY_POSTGRESQL_EPHEMERAL_CONNECTION')
$oldContainer = [Environment]::GetEnvironmentVariable('HABY_POSTGRESQL_EPHEMERAL_CONTAINER')
try {
    $receipt.creation = 'started'
    $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $receiptPath -Encoding utf8
    $created = Invoke-OwnedWslc 'run' @('run', '--detach', '--rm', '--name', $name, '--publish', "127.0.0.1:${port}:5432",
        '--tmpfs', '/var/lib/postgresql/data', '--env', "POSTGRES_PASSWORD=$password", 'postgres:17.6-alpine') 60
    if (-not $created.success -or $created.output.Trim() -cnotmatch '^[0-9a-f]{64}$') {
        $receipt.creation = 'unconfirmed'
        throw 'Container creation ownership unconfirmed; no name-based cleanup is permitted.'
    }
    $ownedId = $created.output.Trim()
    $receipt.creation = 'confirmed'
    $receipt.createdId = $ownedId
    $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $receiptPath -Encoding utf8
    $created = $null
    # Inspect only immutable successful-creation ID. Never persist raw inspect/env.
    $inspection = Invoke-OwnedWslc 'inspect' @('inspect', '--type', 'container', $ownedId) 15
    if (-not $inspection.success) { throw 'Owned container identity receipt unavailable.' }
    try { $actual = @($inspection.output | ConvertFrom-Json)[0] }
    catch { throw 'Owned container inspect schema unavailable.' }
    $inspection = $null
    $receipt.actual = New-HabyWslcActualReceipt $actual $ownedId $name $port
    $actual = $null
    $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $receiptPath -Encoding utf8
    if (@($receipt.actual.matches.Values | Where-Object { -not $_ }).Count -ne 0) { throw 'Owned container isolation mismatch.' }
    $builder = [System.Data.Common.DbConnectionStringBuilder]::new()
    $builder['Host'] = '127.0.0.1'
    $builder['Port'] = $port
    $builder['Database'] = 'postgres'
    $builder['Username'] = 'postgres'
    $builder['Password'] = $password
    [Environment]::SetEnvironmentVariable('HABY_POSTGRESQL_EPHEMERAL_EXTERNAL', '1')
    [Environment]::SetEnvironmentVariable('HABY_POSTGRESQL_EPHEMERAL_CONNECTION', $builder.ConnectionString)
    [Environment]::SetEnvironmentVariable('HABY_POSTGRESQL_EPHEMERAL_CONTAINER', $name)
    & (Join-Path $PSScriptRoot 'test-postgresql-measured.ps1') -ResultsDirectory $ResultsDirectory -TestCase $TestCase -TestGroup $TestGroup -SelectionPath $SelectionPath
    $testExitCode = $LASTEXITCODE
    $primaryExitCode = $testExitCode
}
finally {
    [Environment]::SetEnvironmentVariable('HABY_POSTGRESQL_EPHEMERAL_EXTERNAL', $oldMode)
    [Environment]::SetEnvironmentVariable('HABY_POSTGRESQL_EPHEMERAL_CONNECTION', $oldConnection)
    [Environment]::SetEnvironmentVariable('HABY_POSTGRESQL_EPHEMERAL_CONTAINER', $oldContainer)
    if ($null -ne $ownedId) {
        $stopped = Invoke-OwnedWslc 'stop' @('stop', $ownedId) 20
        $cleanupState = if ($stopped.success) { 'owned-stop-confirmed' } else { 'not-confirmed' }
        if ($cleanupState -ne 'owned-stop-confirmed') {
            Write-Warning 'Cleanup failed for the run-owned PostgreSQL container.'
            if ($testExitCode -eq 0) { $testExitCode = 1 }
        }
    }
    if ($null -eq $ownedId -and $receipt.creation -ne 'not-attempted') { $cleanupState = 'ownership-unconfirmed' }
    $receipt.cleanup = $cleanupState
    $receipt.primaryExitCode = $primaryExitCode
    $receipt.finalExitCode = $testExitCode
    $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $receiptPath -Encoding utf8
    # Stop acknowledgement is separate from fixture SQL cleanup and from a
    # whole-runtime inventory proof. Hard process termination cannot attest it.
    $measurementPath = Join-Path $ResultsDirectory 'safe/measurement.json'
    if (Test-Path -LiteralPath $measurementPath) {
        try {
            $measurement = Get-Content -LiteralPath $measurementPath -Raw | ConvertFrom-Json
            $measurement | Add-Member -NotePropertyName wrapperCleanup -NotePropertyValue ([pscustomobject]@{
                primaryExitCode = $primaryExitCode; cleanup = $cleanupState; finalExitCode = $testExitCode
            }) -Force
            $measurement | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $measurementPath -Encoding utf8
        } catch {
            Write-Warning 'Wrapper cleanup report unavailable; primary exit preserved.'
            if ($testExitCode -eq 0) { $testExitCode = 1 }
        }
    }
}
exit $testExitCode
