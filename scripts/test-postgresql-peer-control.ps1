$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/invoke-test-with-deadline.ps1"
$directory = Join-Path ([IO.Path]::GetTempPath()) ('haby-pg-peer-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $directory | Out-Null
$names = @('HABY_TEST_PEER_CONTROL','HABY_TEST_CANDIDATE','HABY_TEST_PURPOSE','GH_TOKEN','GITHUB_REPOSITORY','GITHUB_RUN_ID','GITHUB_RUN_ATTEMPT','GITHUB_JOB','GITHUB_ACTIONS','NODE_OPTIONS')
$previous = @{}
foreach ($name in $names) { $previous[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
    $dotnetExecutable = @(Get-Command dotnet -CommandType Application -ErrorAction Stop)[0].Source
    $mock = Join-Path $directory 'fetch.mjs'
    @'
const candidate='a'.repeat(40), repository={full_name:'example/project'};
const run={id:88,run_attempt:1,repository,path:'.github/workflows/final-qualification.yml',event:'workflow_dispatch',display_title:`Haby tests ${candidate} release`,run_started_at:'2026-12-01T10:00:00Z',updated_at:'2026-12-01T10:00:00Z'};
globalThis.fetch=async url=>new Response(JSON.stringify(url.includes('/jobs?')?{total_count:1,jobs:[{id:9,name:'build / Native AOT (linux-x64)',status:'completed',conclusion:'failure'}]}:url.includes('actions/runs?')?{total_count:1,workflow_runs:[run]}:run),{status:200,headers:{'content-type':'application/json'}});
'@ | Set-Content -LiteralPath $mock -Encoding utf8
    $env:HABY_TEST_PEER_CONTROL = 'required'
    $env:HABY_TEST_CANDIDATE = 'a' * 40
    $env:HABY_TEST_PURPOSE = 'release'
    $env:GH_TOKEN = 'synthetic-not-a-credential'
    $env:GITHUB_REPOSITORY = 'example/project'
    $env:GITHUB_RUN_ID = '88'
    $env:GITHUB_RUN_ATTEMPT = '1'
    $env:GITHUB_JOB = 'postgresql-integration'
    # Explicit workflow contract must work without hidden GITHUB_ACTIONS inference.
    Remove-Item Env:GITHUB_ACTIONS -ErrorAction SilentlyContinue
    $env:NODE_OPTIONS = '--import ' + [Uri]::new($mock, [UriKind]::Absolute).AbsoluteUri
    Push-Location $directory
    try {
        $result = Invoke-HabyOwnedTestProcess -File $dotnetExecutable -Arguments @('--version') `
            -StandardOutputPath (Join-Path $directory 'stdout.log') -StandardErrorPath (Join-Path $directory 'stderr.log') -Deadline (New-HabyTestExecutionDeadline 30)
        if ($result.ExitCode -ne 130) { throw 'Default PostgreSQL test child bypassed mandatory peer cancellation.' }
        $outcome = Get-Content '.artifacts/test-control/88-1-postgresql-integration/outcome.json' -Raw | ConvertFrom-Json
        if ($outcome.outcome -cne 'cancelled-peer' -or $outcome.candidate -cne $env:HABY_TEST_CANDIDATE -or $outcome.gate -cne 'Native AOT (linux-x64)') { throw 'Exact PostgreSQL peer cancellation evidence missing.' }
        foreach ($purpose in @('nightly','diagnostic')) {
            $env:HABY_TEST_PURPOSE = $purpose
            $env:GITHUB_JOB = $purpose
            $result = Invoke-HabyOwnedTestProcess -File $dotnetExecutable -Arguments @('--version') `
                -StandardOutputPath (Join-Path $directory ($purpose+'.out')) -StandardErrorPath (Join-Path $directory ($purpose+'.err')) -Deadline (New-HabyTestExecutionDeadline 30)
            if ($result.ExitCode -ne 0) { throw 'Independent nightly/diagnostic was canceled by a mandatory peer.' }
        }
        $env:HABY_TEST_PURPOSE = 'release'
        Remove-Item Env:GH_TOKEN
        $result = Invoke-HabyOwnedTestProcess -File $dotnetExecutable -Arguments @('--version') `
            -StandardOutputPath (Join-Path $directory 'missing-token.out') -StandardErrorPath (Join-Path $directory 'missing-token.err') -Deadline (New-HabyTestExecutionDeadline 30)
        if ($result.ExitCode -ne 125) { throw 'Required PostgreSQL peer control silently disabled without a token.' }

    } finally { Pop-Location }
    'Default PostgreSQL child peer-control wiring: exact failed mandatory peer, bounded cancellation evidence, no database or network passed.'
} finally {
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name,$previous[$name]) }
    $target = [IO.Path]::GetFullPath($directory)
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if ($target.StartsWith($temp,[StringComparison]::OrdinalIgnoreCase) -and [IO.Path]::GetFileName($target) -match '^haby-pg-peer-[a-f0-9]{32}$') { Remove-Item -LiteralPath $target -Recurse -Force }
}
