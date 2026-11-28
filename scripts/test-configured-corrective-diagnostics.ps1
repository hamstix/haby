$ErrorActionPreference='Stop'
. "$PSScriptRoot/kubernetes-qualification-diagnostics.ps1"
$phases=@('Setup','Preflight','InitialPlanCommit','ExecuteResource','BadSubmitWait','CorrectivePlanCommit','SubmitWait','Retirement','OidProof')
$results=@('Preflight','InitialPlan','InitialCommit','ResourceProof','BadSubmit','BadWait','CorrectivePlan','CorrectiveCommit','CorrectiveSubmit','RetirementProof','OriginalEffects','CopiedProof')
foreach($phase in $phases){
    foreach($state in @('Complete','Failed')){
        $line="Q243 configured corrective $phase $state"
        $parsed=Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n"+$line) 'protected-secret-error'
        if($parsed.Status -cne 'valid' -or $parsed.HasFailure -ne ($state -ceq 'Failed')){throw 'Fixed corrective phase classification failed.'}
        if(($parsed.Records -join "`n") -match 'protected-secret'){throw 'Protected text survived.'}
    }
}
foreach($result in $results){
    $parsed=Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`nQ243 configured corrective OidProof Rejected "+$result) ''
    if($parsed.Status -cne 'valid' -or !$parsed.HasFailure){throw 'Fixed corrective result classification failed.'}
}
foreach($bad in @('Q243 configured corrective protected-secret Complete','Q243 configured corrective Setup protected-secret',
    'Q243 configured corrective Setup Rejected protected-secret','Q243 configured corrective Setup Complete extra',
    'Q243 configured corrective Setup Rejected','Q243 configured corrective Setup Failed protected-secret')){
    if((Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n"+$bad) '').Status -cne 'invalid'){throw 'Open corrective diagnostic accepted.'}
}
if((Read-QualificationWorkloadEvidence kernel "Q243 kernel entry start`nQ243 kernel corrective Setup Complete" '').Status -cne 'invalid'){throw 'Corrective evidence accepted in wrong contour.'}
$success=@($phases | ForEach-Object {"Q243 configured corrective $_ Complete"})
$worst=@($success)+@('Q243 configured corrective OidProof Rejected CopiedProof','Q243 configured corrective OidProof Failed')
$worst+=@('Q243 configured corrective Submitted','Q243 configured corrective Wait false false false prerequisite-incomplete','Q243 configured corrective Failure LinkedCanceled')
if($worst.Count -ne 14 -or 241+$worst.Count -gt 256){throw 'Corrective bounded suffix exceeds prior negative envelope.'}
$prefix=("Q243 configured entry start`n"*242)
if((Read-QualificationWorkloadEvidence configured ($prefix+($worst -join "`n")) '').Status -cne 'valid'){throw '256 record boundary changed.'}
if((Read-QualificationWorkloadEvidence configured ($prefix+($worst -join "`n")+"`nQ243 configured entry start") '').Status -cne 'oversized'){throw '257 record boundary changed.'}
'PASS fixed corrective phases/results, redaction, closed parser, wrong contour and unchanged256 bound'

$root=Split-Path $PSScriptRoot -Parent
$lines=@(& dotnet run --project "$root/tools/Haby.Kubernetes.Qualification" --no-build --no-restore -- --configured-corrective-wait-controls)
if($LASTEXITCODE -ne 0){throw 'Corrective wait producer controls failed.'}
$cases=@{};$name=''
foreach($line in $lines){
    if($line -cmatch '^CASE ([A-Za-z0-9]+)$'){$name=$Matches[1];$cases[$name]=[Collections.Generic.List[string]]::new()}
    elseif($name){$cases[$name].Add($line)}else{throw 'Unexpected corrective control output.'}
}
if($cases.Count -ne 22){throw 'Missing corrective wait producer scenario.'}
foreach($key in $cases.Keys){
    $records=$cases[$key];$parsed=Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n"+($records -join "`n")) 'protected-stderr'
    if($records.Count -gt 3 -or $parsed.Status -cne 'valid' -or $parsed.HasFailure -ne ($key -cne 'success') -or
        ($parsed.Records -join "`n").Contains('protected')){throw 'Corrective producer privacy/count/failure semantics changed.'}
}
if(($cases['success'] -join "`n") -cne "Q243 configured corrective Submitted`nQ243 configured corrective Wait true true true applied"){throw 'Repeated updates were emitted or latest reply lost.'}
if('Q243 configured corrective Failure LinkedCanceled' -cnotin $cases['local'] -or
    'Q243 configured corrective Wait true false false prerequisite-incomplete' -cnotin $cases['local'] -or
    'Q243 configured corrective Failure OuterCanceled' -cnotin $cases['outer'] -or
    'Q243 configured corrective Failure UnknownException' -cnotin $cases['unknown'] -or
    'Q243 configured corrective Failure RpcOther' -cnotin $cases['rpcOther']){throw 'Closed failure ownership/category lost.'}
$rpc=@('RpcOK','RpcCancelled','RpcUnknown','RpcInvalidArgument','RpcDeadlineExceeded','RpcNotFound','RpcAlreadyExists','RpcPermissionDenied','RpcResourceExhausted','RpcFailedPrecondition','RpcAborted','RpcOutOfRange','RpcUnimplemented','RpcInternal','RpcUnavailable','RpcDataLoss','RpcUnauthenticated')
for($i=0;$i -lt $rpc.Count;$i++){if(('Q243 configured corrective Failure '+$rpc[$i]) -cnotin $cases['rpc'+$i]){throw 'Fixed RPC status category changed.'}}
foreach($bad in @('Q243 configured corrective Submitted extra','Q243 configured corrective Wait True false false unknown',
    'Q243 configured corrective Wait true false unknown unknown','Q243 configured corrective Wait unknown unknown unknown applied',
    'Q243 configured corrective Wait true false false protected-secret','Q243 configured corrective Failure None',
    'Q243 configured corrective Failure protected-secret','Q243 configured corrective Failure RpcUnavailable extra')){
    if((Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n"+$bad) '').Status -cne 'invalid'){throw 'Open wait diagnostic shape accepted.'}
}
if((Read-QualificationWorkloadEvidence kernel "Q243 kernel entry start`nQ243 kernel corrective Submitted" '').Status -cne 'invalid'){throw 'Wait diagnostic accepted in wrong contour.'}
'PASS one-time submitted/latest-wait/failure producer, cancellation/RPC classes, privacy, predicates, record cap and unchanged256 boundary'
