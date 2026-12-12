$ErrorActionPreference='Stop'
. "$PSScriptRoot/kubernetes-qualification-diagnostics.ps1"
$env:HABY_TEST_SOURCE_ROOT=Split-Path $PSScriptRoot -Parent
$lines=@(& dotnet run --project "$PSScriptRoot/../tools/Haby.Kubernetes.Qualification" --no-build --no-restore -- --configured-reporting-controls)
if($LASTEXITCODE -ne 0){throw 'Configured source-bound reporting controls failed.'}
$sections=@{};$name=''
foreach($line in $lines){
    if($line -cmatch '^CASE (full|negative)$'){$name=$Matches[1];$sections[$name]=[Collections.Generic.List[string]]::new()}
    elseif($name){$sections[$name].Add($line)}else{throw 'Unexpected reporting-control prefix.'}
}
if($sections.Count -ne 2){throw 'Missing full caller envelope.'}
foreach($name in @('full','negative')){
    $text=$sections[$name] -join "`n"
    $parsed=Read-QualificationWorkloadEvidence configured $text ''
    $count=@($sections[$name] | Where-Object {$_ -cmatch '^(Q243 |PASS configured-)'}).Count
    $bytes=[Text.Encoding]::UTF8.GetByteCount($text)
    Write-Output "Configured envelope $name`: producer-records=$count utf8-bytes=$bytes characters=$($text.Length) parser=$($parsed.Status)"
    if($parsed.Status -cne 'valid' -or $parsed.HasFailure -ne ($name -ceq 'negative')){throw 'Whole configured caller envelope exceeds diagnostic budget or loses failure.'}
    if($name -ceq 'negative'){
        $native=@($parsed.Records | Where-Object {$_ -cmatch '^Diagnostic workload: configured corrective-cli '})
        if($native.Count -ne 7 -or 'Diagnostic workload: configured corrective-cli Execute ExitCode' -cnotin $native -or
            'Diagnostic workload: configured corrective-cli Submit StandardError' -cnotin $native -or
            'Diagnostic workload: configured corrective-cli Submit ExitCode NoBody Unavailable None Rejected NoStderr' -cnotin $native -or
            'Diagnostic workload: configured corrective-cli Submit ExitCode SubmitStopped Deployment ApiConflict Rejected NoStderr' -cnotin $native -or
            @($native | Where-Object {$_ -ceq 'Diagnostic workload: configured corrective-cli Submit ExitCode OtherEnvelope Unavailable None'}).Count -ne 2 -or
            'Diagnostic workload: configured corrective-cli Submit ExitCode Stderr Unavailable None Transport RpcInternal' -cnotin $native -or
            'Diagnostic workload: configured corrective-submit-proof Unavailable Unknown Unknown' -cnotin $parsed.Records -or
            $text -cmatch 'protected-id|protected-unavailable|protected-output|protected-error|protected-subject|protected-stage|protected-reason|commit-secret-sentinel|never-connect'){throw 'Corrective CLI failure attribution differs or leaks process text.'}
    }
    if($parsed.Records.Count -gt 256 -or $bytes -gt 1048576){throw 'Configured envelope budget widened.'}
    foreach($proof in @('Diagnostic workload: configured corrective Submitted','Diagnostic workload: configured corrective Wait true true true applied Ready ready LastAdapter unknown')){
        if($proof -cnotin $parsed.Records){throw 'Whole envelope lost submitted/latest wait record.'}
    }
    if($name -ceq 'negative' -and 'Diagnostic workload: configured corrective Failure RpcResourceExhausted PollDelay PodSnapshot UnscheduledCpuMemory true true' -cnotin $parsed.Records){throw 'Whole negative envelope lost wait failure category or site.'}
    if($name -ceq 'negative' -and @($parsed.Records | Where-Object {$_ -cmatch '^Diagnostic workload: configured handoffs(?: [0-9]+){7}$'}).Count -ne 1){
        throw 'Whole negative envelope lost the compact elapsed handoffs.'
    }
    if(($parsed.Records -join "`n") -match 'protected-secret'){throw 'Protected text survived.'}
    $actual=@($parsed.Records | Where-Object {$_ -cmatch '^PASS configured-[CRABU][0-9]{2}-'})
    $ledger=Get-Content "$PSScriptRoot/../tests/Haby.PostgreSql.IntegrationTests/suite-gate-map.json" -Raw | ConvertFrom-Json
    $expected=@($ledger.entries | Where-Object { $_.gate -ceq 'kubernetes-configured-deployment' -and $_.suite -ceq 'api-consumer' })
    $cases=@(foreach($pass in $actual){[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("Haby.Kubernetes.Qualification.ConfiguredDeploymentCases.Run`n"+$pass.Substring(16)))).ToLowerInvariant()})
    if($cases.Count -ne 40 -or @($cases | Select-Object -Unique).Count -ne 40 -or
        @($expected | Where-Object {$_.case -cnotin $cases}).Count -or $expected.Count -ne 40){throw 'Source caller envelope lost or duplicated mandatory case coverage.'}
    foreach($proof in @('PASS configured-owned-catalog-cleanup')){
        if($proof -cnotin $parsed.Records){throw 'Whole configured envelope lost mandatory cleanup proof.'}
    }
    if($name -ceq 'negative'){
        foreach($proof in @('Diagnostic workload: configured retirement Closure PrerequisiteIncomplete UpdateInventoryMissing',
            'Diagnostic workload: configured retirement Recipients 1 1 1 Container Shape',
            'Diagnostic workload: configured retirement Primary Canceled','Diagnostic workload: configured retirement ReleaseCleanup Canceled',
            'Diagnostic workload: configured retirement NamespaceAbsence Canceled','Diagnostic workload: configured cli-tail Output',
            'Diagnostic workload: configured cli-tail Termination')){if($proof -cnotin $parsed.Records){throw 'Repeated success hid first failure or partial cleanup.'}}
    }
}
# Aggregate limit applies to BOTH streams together, neither independently.
foreach($streams in @(@(("Q243 configured entry start`n"*256),''),@(("Q243 configured entry start`n"*128),("Q243 configured entry start`n"*128)))){
    if((Read-QualificationWorkloadEvidence configured $streams[0] $streams[1]).Status -cne 'valid'){throw '256 record boundary changed.'}
    if((Read-QualificationWorkloadEvidence configured ($streams[0]+"Q243 configured entry start`n") $streams[1]).Status -cne 'oversized'){throw '257 combined record boundary changed.'}
}
$prefix="Q243 configured entry start`n"
$padding='x'*(1048576-$prefix.Length)
if((Read-QualificationWorkloadEvidence configured ($prefix+$padding) '').Status -cne 'valid' -or
    (Read-QualificationWorkloadEvidence configured $prefix ($padding+'x')).Status -cne 'oversized'){throw 'Combined character limit changed.'}
'PASS complete source-bound configured caller reporting envelope, ledger, partial cleanup and unchanged limits'

# Verify the installed workflow against both exact configured ledger variants.
$workflow=Get-Content "$env:HABY_TEST_SOURCE_ROOT/.github/workflows/kubernetes-deployment-kernel.yml" -Raw
$step=[regex]::Match($workflow,'(?ms)^      - name: Verify complete configured workload evidence\r?\n.*?^        run: \|\r?\n(.*?)^      - name:')
$body=$step.Groups[1].Value -replace '(?m)^ {10}',''
$inputLine='$lines = @(Get-Content .artifacts/configured-deployment/evidence.txt)'
$outputLine='$cases | ConvertTo-Json'
if(!$step.Success -or !$body.StartsWith($inputLine) -or !$body.Contains($outputLine)){throw 'Configured verifier test binding changed.'}
$body=$body.Substring($inputLine.Length,$body.IndexOf($outputLine)-$inputLine.Length)
$verify=[scriptblock]::Create('param([string[]]$lines,[string]$testLedger)' +
    $body.Replace('./tests/Haby.PostgreSql.IntegrationTests/suite-gate-map.json','$testLedger') + '$cases')
$full=(Read-QualificationWorkloadEvidence configured ($sections['full'] -join "`n") '').Records
$legacy=@($full | Where-Object {$_ -cnotmatch '^PASS configured-[RU][0-9]{2}-'})
$legacy+=@($full | Where-Object {$_ -cmatch '^PASS configured-R[0-9]{2}-' -and $_ -cnotmatch '^PASS configured-R08-'})
$r08='R08-real-Resources-first-install-correction-exact-UID-no-replay-retirement-Applied'
$r08Pass='PASS configured-'+$r08
$documentLine='Q243 configured corrective document verified'
$withDocument="$prefix$documentLine"
$document=Read-QualificationWorkloadEvidence configured $withDocument '' -ConfiguredDocument
if($document.Status -cne 'valid' -or
    @($document.Records | Where-Object {$_ -ceq 'Diagnostic workload: configured corrective document verified'}).Count -ne 1 -or
    (Read-QualificationWorkloadEvidence configured $withDocument '').Status -cne 'invalid' -or
    (Read-QualificationWorkloadEvidence configured "$withDocument`n$documentLine" '' -ConfiguredDocument).Status -cne 'invalid' -or
    (Read-QualificationWorkloadEvidence configured "$withDocument private-value" '' -ConfiguredDocument).Status -cne 'invalid' -or
    (Read-QualificationWorkloadEvidence configured $withDocument '' -FocusedConfiguredUpdate -ConfiguredDocument).Status -cne 'invalid'){
    throw 'Configured document evidence accepted an unsupported shape.'
}
'PASS configured document has its own closed proof without History R08'

$legacyU01='U01-public-update-remains-closed'
$currentU01='U01-public-image-update-plan-and-current-check'
$legacy+=@($full | Where-Object {$_ -cmatch '^PASS configured-U[0-9]{2}-'} | Sort-Object -CaseSensitive |
    ForEach-Object {if($_ -ceq "PASS configured-$currentU01"){"PASS configured-$legacyU01"}else{$_}})
$legacy+=@('PASS configured-owned-namespace-absent','Diagnostic workload: configured retirement DrainComplete','Harness: PASS','Run-owned private directory removed.','Run-owned container and 4 anonymous volumes absent.')
$currentWithoutR08=@($legacy | ForEach-Object {if($_ -ceq "PASS configured-$legacyU01"){"PASS configured-$currentU01"}else{$_}})
$current=$currentWithoutR08+@($r08Pass)
$unexpectedR08=$legacy+@($r08Pass)
$reordered=@(foreach($line in $currentWithoutR08){if($line -cmatch '^PASS configured-R07-'){$r08Pass};$line})
$originalPlan=Get-Content -LiteralPath "$env:HABY_TEST_SOURCE_ROOT/tests/Haby.PostgreSql.IntegrationTests/suite-gate-map.json" -Raw
$method='Haby.Kubernetes.Qualification.ConfiguredDeploymentCases.Run'
function Get-ConfiguredFixtureCase([string]$scenario) {
    $identity=$method+"`n"+$scenario
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($identity))).ToLowerInvariant()
}
$legacyU01Case=Get-ConfiguredFixtureCase $legacyU01
$currentU01Case=Get-ConfiguredFixtureCase $currentU01
$r08Case=Get-ConfiguredFixtureCase $r08
function New-ConfiguredFixturePlan([bool]$includeR08) {
    $plan=$originalPlan | ConvertFrom-Json
    $plan.entries=@($plan.entries | Where-Object { $_.method -cne $method -or $_.case -cne $r08Case })
    $u01Rows=@($plan.entries | Where-Object { $_.method -ceq $method -and $_.case -cin @($legacyU01Case,$currentU01Case) })
    if($u01Rows.Count -ne 1){throw 'Exact U01 identity missing from configured ledger.'}
    $u01Rows[0].case=if($includeR08){$currentU01Case}else{$legacyU01Case}
    if($includeR08){
        $plan.entries+=@([pscustomobject]@{method=$method;case=$r08Case;suite='api-consumer';gate='kubernetes-configured-deployment';scenario=$r08;trigger='every-change'})
    }
    $plan
}
$legacyPlan=New-ConfiguredFixturePlan $false
$currentPlan=New-ConfiguredFixturePlan $true
$unrelated=New-ConfiguredFixturePlan $false
($unrelated.entries | Where-Object {$_.gate -ceq 'kubernetes-configured-deployment'} | Select-Object -First 1).case='0'*64
$legacyPath=[IO.Path]::GetTempFileName()
$currentPath=[IO.Path]::GetTempFileName()
$unrelatedPath=[IO.Path]::GetTempFileName()
try {
    $legacyPlan | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $legacyPath
    $currentPlan | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $currentPath
    $unrelated | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $unrelatedPath
    if(@(& $verify $legacy $legacyPath).Count -ne 39 -or @(& $verify $current $currentPath).Count -ne 40){
        throw 'Reusable verifier did not accept the exact legacy and R08 inventories.'
    }
    foreach($check in @(
        @{lines=$currentWithoutR08;path=$currentPath;message='Configured consumer evidence incomplete.'},
        @{lines=$unexpectedR08;path=$legacyPath;message='Configured consumer evidence incomplete.'},
        @{lines=$reordered;path=$currentPath;message='Configured consumer evidence incomplete.'}
        @{lines=$unexpectedR08;path=$currentPath;message='Suite identity/parameter multiplicity mismatch.'},
        @{lines=$legacy;path=$unrelatedPath;message='Unsupported configured workload ledger.'}
    )){
        try { & $verify $check.lines $check.path | Out-Null; throw 'Reusable verifier accepted unsupported evidence.' }
        catch {if($_.Exception.Message -cne $check.message){throw}}
    }
} finally {
    Remove-Item -LiteralPath $legacyPath,$currentPath,$unrelatedPath
}
'PASS reusable configured verifier accepts exact legacy and R08 ledgers and rejects unsupported evidence'
