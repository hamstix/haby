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
$worst+=@('Q243 configured corrective Submitted','Q243 configured corrective Wait false false false recipient-evidence-incomplete Unavailable observation-unavailable LastAdapter fff','Q243 configured corrective Failure RpcResourceExhausted PollDelay PodSnapshot UnscheduledCpuMemory true true')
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
if($cases.Count -ne 32){throw 'Missing corrective diagnostic producer scenario.'}
foreach($key in $cases.Keys){
    $records=$cases[$key]
    $isDocument=$key.StartsWith('document',[StringComparison]::Ordinal)
    $parsed=Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n"+($records -join "`n")) 'protected-stderr' -ConfiguredDocument:$isDocument
    if($records.Count -gt 3 -or $parsed.Status -cne 'valid' -or $parsed.HasFailure -ne ($key -cnotin @('success','multiple','empty','adapter')) -or
        ($parsed.Records -join "`n").Contains('protected')){throw 'Corrective producer privacy/count/failure semantics changed.'}
}
$initialDocumentFailures=@{
    documentOid='DatabaseOid NoReply InvalidOperation'
    documentSubmit='Submit Stopped InvalidOperation'
    documentUnknown='Submit Other RpcUnavailable'
    documentRecipient='ReadyPod Submitted RecipientCanceled'
    documentOuter='PodToken Submitted OuterCanceled'
    documentDelivery='Delivery Submitted RpcPermissionDenied'
}
foreach($entry in $initialDocumentFailures.GetEnumerator()){
    $lines=$cases[$entry.Key]
    $expected=$entry.Value.Split(' ')
    $pattern='^Q243 configured corrective InitialFailure '+$expected[0]+' [0-9]+ [0-9]+ '+$expected[1]+' '+$expected[2]+'$'
    if($lines.Count -ne 2 -or $lines[0] -cnotmatch $pattern -or $lines[1] -cne 'Q243 configured corrective BadSubmitWait Failed'){throw 'Initial Document producer lost closed classification or phase order.'}
}
$initial='Q243 configured corrective InitialFailure PodToken 30001 1 Submitted RecipientCanceled'
$initialFailed='Q243 configured corrective BadSubmitWait Failed'
$initialEvidence="Q243 configured entry start`n$initial`n$initialFailed"
if((Read-QualificationWorkloadEvidence configured $initialEvidence '').Status -cne 'invalid' -or
    (Read-QualificationWorkloadEvidence configured $initialEvidence '' -ConfiguredDocument -FocusedConfiguredUpdate).Status -cne 'invalid'){throw 'Initial Document diagnostic accepted in another contour.'}
foreach($invalidInitial in @(
    $initial.Replace('PodToken','protected-step'),
    $initial.Replace('30001 1','30001 30002'),
    $initial.Replace('30001 1','3600001 1'),
    $initial.Replace('30001 1','30001 -1'),
    $initial.Replace('Submitted','NoReply'),
    $initial.Replace('Submitted','protected-reply'),
    $initial.Replace('RecipientCanceled','protected-failure'),
    $initial.Replace('PodToken','Delivery'),
    "$initial`n$initial")){
    if((Read-QualificationWorkloadEvidence configured "Q243 configured entry start`n$invalidInitial`n$initialFailed" '' -ConfiguredDocument).Status -cne 'invalid'){throw 'Invalid initial Document diagnostic accepted.'}
}
if((Read-QualificationWorkloadEvidence configured "Q243 configured entry start`n$initial`nQ243 configured corrective BadSubmitWait Complete" '' -ConfiguredDocument).Status -cne 'invalid'){throw 'Initial Document failure accepted without matching phase failure.'}
if(($cases['success'] -join "`n") -cne "Q243 configured corrective Submitted`nQ243 configured corrective Wait true true true applied Ready ready LastAdapter unknown"){throw 'Repeated updates were emitted or latest reply lost.'}
if('Q243 configured corrective Failure LinkedCanceled PollDelay' -cnotin $cases['local'] -or
    'Q243 configured corrective Wait false false false not-ready Pending rollout-pending LastAdapter unknown' -cnotin $cases['local'] -or
    'Q243 configured corrective Failure OuterCanceled WaitRpc' -cnotin $cases['outer'] -or
    'Q243 configured corrective Wait unknown unknown unknown unknown unknown unknown LastAdapter unknown' -cnotin $cases['outer'] -or
    'Q243 configured corrective Failure UnknownException Unknown' -cnotin $cases['unknown'] -or
    'Q243 configured corrective Wait false false false unknown unknown unknown LastAdapter unknown' -cnotin $cases['unknown'] -or
    'Q243 configured corrective Wait false false false not-ready multiple unknown LastAdapter unknown' -cnotin $cases['multiple'] -or
    'Q243 configured corrective Wait false false false not-ready unknown unknown LastAdapter unknown' -cnotin $cases['empty'] -or
    'Q243 configured corrective Wait unknown unknown unknown unknown unknown unknown LastAdapter 07c' -cnotin $cases['adapter'] -or
    'Q243 configured corrective Failure RpcOther WaitRpc' -cnotin $cases['rpcOther']){throw 'Closed failure site or latest member category lost.'}
if('Q243 configured corrective Failure RpcUnavailable WaitRpc PodSnapshot RunningUnready true true' -cnotin $cases['podSnapshot']){throw 'Closed Pod snapshot replaced or not emitted.'}
foreach($snapshot in @('Unknown unknown unknown','Absent false false','Unscheduled true false','UnscheduledCpu true false','UnscheduledMemory false false','UnscheduledCpuMemory true true','Waiting false true',
    'ImagePull true true','RunningUnready true true','Ready false false','Exited true false','Terminating false true')){
    $line="Q243 configured corrective Failure LinkedCanceled WaitRpc PodSnapshot $snapshot"
    if((Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n"+$line) '').Status -cne 'valid'){throw 'Closed Pod snapshot rejected.'}
}
foreach($snapshot in @('protected-id true false','UnscheduledProtected true false','unscheduledcpu true false','UnscheduledCpu true false protected-text','Unknown true true','Ready unknown false','Terminating false false','Exited false false protected-message')){
    $line="Q243 configured corrective Failure LinkedCanceled WaitRpc PodSnapshot $snapshot"
    if((Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n"+$line) '').Status -cne 'invalid'){throw 'Open or contradictory Pod snapshot accepted.'}
}
if((Read-QualificationWorkloadEvidence configured "Q243 configured entry start`nQ243 configured corrective Failure RpcUnavailable Unknown PodSnapshot Absent false false" '').Status -cne 'invalid'){throw 'Pod snapshot accepted outside the existing wait catch.'}
$rpc=@('RpcOK','RpcCancelled','RpcUnknown','RpcInvalidArgument','RpcDeadlineExceeded','RpcNotFound','RpcAlreadyExists','RpcPermissionDenied','RpcResourceExhausted','RpcFailedPrecondition','RpcAborted','RpcOutOfRange','RpcUnimplemented','RpcInternal','RpcUnavailable','RpcDataLoss','RpcUnauthenticated')
for($i=0;$i -lt $rpc.Count;$i++){if(('Q243 configured corrective Failure '+$rpc[$i]+' WaitRpc') -cnotin $cases['rpc'+$i]){throw 'Fixed RPC status category changed.'}}
foreach($mask in @('000','004','a00','fff','unknown')){
    $separate="Q243 configured corrective Wait unknown unknown unknown unknown unknown unknown LastAdapter $mask"
    $parsed=Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n"+$separate) 'protected-adapter'
    if($parsed.Status -cne 'valid' -or ($parsed.Records -join "`n").Contains('protected')){throw 'Closed adapter observation lost or disclosed protected input.'}
}
foreach($bad in @('Q243 configured corrective Submitted extra','Q243 configured corrective Wait True false false unknown unknown unknown LastAdapter unknown',
    'Q243 configured corrective Wait true false unknown unknown unknown unknown LastAdapter unknown','Q243 configured corrective Wait unknown unknown unknown applied unknown unknown LastAdapter unknown',
    'Q243 configured corrective Wait unknown unknown unknown unknown Pending rollout-pending LastAdapter unknown',
    'Q243 configured corrective Wait true false false protected-secret unknown unknown LastAdapter unknown',
    'Q243 configured corrective Wait true false false not-ready protected-secret unknown LastAdapter unknown',
    'Q243 configured corrective Wait true false false not-ready Pending protected-secret LastAdapter unknown',
    'Q243 configured corrective Wait true false false not-ready pending rollout-pending LastAdapter unknown',
    'Q243 configured corrective Wait true false false not-ready multiple rollout-pending LastAdapter unknown',
    'Q243 configured corrective Wait true false false not-ready',
    'Q243 configured corrective Wait false false false not-ready Pending rollout-pending LastAdapter protected-secret',
    'Q243 configured corrective Wait false false false not-ready Pending rollout-pending LastAdapter FFF',
    'Q243 configured corrective Wait false false false not-ready Pending rollout-pending LastAdapter ffff',
    'Q243 configured corrective Wait false false false not-ready Pending rollout-pending LastAdapter ff',
    'Q243 configured corrective Wait false false false not-ready Pending rollout-pending lastAdapter fff',
    'Q243 configured corrective Wait false false false not-ready Pending rollout-pending LastAdapter fff extra',
    'Q243 configured corrective Failure None Unknown','Q243 configured corrective Failure protected-secret Unknown',
    'Q243 configured corrective Failure RpcUnavailable','Q243 configured corrective Failure RpcUnavailable protected-secret',
    'Q243 configured corrective Failure RpcUnavailable waitRpc','Q243 configured corrective Failure RpcUnavailable WaitRpc extra')){
    if((Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n"+$bad) '').Status -cne 'invalid'){throw 'Open wait diagnostic shape accepted.'}
}
if((Read-QualificationWorkloadEvidence kernel "Q243 kernel entry start`nQ243 kernel corrective Submitted" '').Status -cne 'invalid'){throw 'Wait diagnostic accepted in wrong contour.'}
'PASS one-time submitted/latest-wait/failure producer, cancellation/RPC classes, privacy, predicates, record cap and unchanged256 boundary'
