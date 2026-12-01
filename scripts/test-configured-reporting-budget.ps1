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
    foreach($proof in @('PASS configured-owned-namespace-absent','PASS configured-owned-catalog-cleanup','Diagnostic workload: configured retirement DrainComplete')){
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
# Exercise the actual reusable-workflow guard and ledger against the source-bound caller envelope.
$workflow=Get-Content "$env:HABY_TEST_SOURCE_ROOT/.github/workflows/kubernetes-deployment-kernel.yml" -Raw
$step=[regex]::Match($workflow,'(?ms)^      - name: Verify complete configured workload evidence?
.*?^        run: \|?
(.*?)^      - name:')
$body=$step.Groups[1].Value -replace '(?m)^ {10}',''
$inputLine='$lines = @(Get-Content .artifacts/configured-deployment/evidence.txt)'
$outputLine='$cases | ConvertTo-Json'
if(!$step.Success -or !$body.StartsWith($inputLine) -or !$body.Contains($outputLine)){throw 'Configured verifier test binding changed.'}
$verify=[scriptblock]::Create('param([string[]]$lines)' + $body.Substring($inputLine.Length, $body.IndexOf($outputLine)-$inputLine.Length) + '$cases')
$full=(Read-QualificationWorkloadEvidence configured ($sections['full'] -join "`n") '').Records
# Source extraction enumerates lexical emission sites; UPDATE checks are emitted by nested local functions.
$evidence=@($full | Where-Object {$_ -cnotmatch '^PASS configured-U[0-9]{2}-'})
$evidence+=@($full | Where-Object {$_ -cmatch '^PASS configured-U[0-9]{2}-'} | Sort-Object -CaseSensitive)
$evidence+=@('Harness: PASS','Run-owned private directory removed.','Run-owned container and 4 anonymous volumes absent.')
$withoutR08=@($evidence | Where-Object {$_ -cnotmatch '^PASS configured-R08-'})
$reordered=$evidence.Clone()
$r07=@($evidence | Where-Object {$_ -cmatch '^PASS configured-R07-'})
$r08=@($evidence | Where-Object {$_ -cmatch '^PASS configured-R08-'})
if($r07.Count -ne 1 -or $r08.Count -ne 1){throw 'Source-bound readiness evidence is incomplete.'}
$reordered[[array]::IndexOf($evidence,$r07[0])]=$r08[0]
$reordered[[array]::IndexOf($evidence,$r08[0])]=$r07[0]
Push-Location $env:HABY_TEST_SOURCE_ROOT
try {
    if(@(& $verify $evidence).Count -ne 40){throw 'Reusable verifier did not accept the complete 40-case envelope.'}
    foreach($invalid in @($withoutR08,$reordered)){
        try { & $verify $invalid | Out-Null; throw 'Reusable verifier accepted invalid R08 evidence.' }
        catch {if($_.Exception.Message -cne 'Configured consumer evidence incomplete.'){throw}}
    }
} finally {Pop-Location}
'PASS reusable configured verifier accepts complete evidence and rejects missing or reordered R08'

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
