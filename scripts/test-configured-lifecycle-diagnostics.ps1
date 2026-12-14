$ErrorActionPreference='Stop'
. "$PSScriptRoot/kubernetes-qualification-diagnostics.ps1"
foreach($phase in @('Overall','Functional','Delivery','Drain','NamespaceCleanup','ReleaseCleanup','NativeCli')){
    foreach($state in @('Start','Complete','Failed')){
        $record="Q243 configured budget $phase $state 30000 15000 70000 Phase"
        $parsed=Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n"+$record) 'protected-unknown-output'
        if($parsed.Status -cne 'valid' -or $parsed.HasFailure -ne ($state -ceq 'Failed') -or
            ($parsed.Records -join "`n") -match 'protected-'){throw 'Configured budget reporting lost finite state or leaked output.'}
    }
}
foreach($record in @('Q243 configured budget Drain Failed -1 0 0 Phase',
    'Q243 configured budget Drain Failed 3600001 0 0 Phase',
    'Q243 configured budget Drain Failed 1 240001 0 Phase',
    'Q243 configured budget Drain Failed 1 0 0 protected-secret',
    'Q243 configured budget protected-secret Failed 1 0 0 Phase')){
    if((Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n"+$record) '').Status -cne 'invalid'){throw 'Invalid budget record accepted.'}
}
if((Read-QualificationWorkloadEvidence kernel "Q243 kernel entry start`nQ243 kernel budget Drain Start 0 45000 240000 None" '').Status -cne 'invalid'){throw 'Configured budget accepted in another contour.'}
foreach($reason in @('Output','Termination')){
    $parsed=Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`nQ243 configured cli-tail "+$reason) ''
    if($parsed.Status -cne 'valid' -or !$parsed.HasFailure){throw 'CLI tail failure was not separate from primary deadline.'}
}
if((Read-QualificationWorkloadEvidence configured "Q243 configured entry start`nQ243 configured cli-tail protected-secret" '').Status -cne 'invalid'){throw 'Open CLI tail category accepted.'}
'PASS configured lifecycle finite phase/remaining/cancellation reporting and redaction'

$entry="Q243 configured entry start`n"
$timing='Q243 configured handoffs 90000 100000 120000 130000 145000 149000 unknown'
$parsed=Read-QualificationWorkloadEvidence configured ($entry+$timing) 'protected-unknown-output'
if($parsed.Status -cne 'valid' -or ($parsed.Records -join "`n") -match 'protected-'){throw 'Fixed handoffs lost or unsafe.'}
foreach($record in @('Q243 configured handoffs protected-secret 1 2 3 4 5 6',
    'Q243 configured handoffs 1 2 3 4 5 6 240001',
    'Q243 configured handoffs 1 unknown 3 4 5 6 7',
    'Q243 configured handoffs 1 2 3 4 5 6 4',
    "$timing`n$timing")){
    if((Read-QualificationWorkloadEvidence configured ($entry+$record) '').Status -cne 'invalid'){throw 'Unsafe or repeated handoffs accepted.'}
}
foreach($stage in @('NamespaceOwnership','NamespaceDelete','NamespaceAbsence')){
    $parsed=Read-QualificationWorkloadEvidence configured ($entry+"Q243 configured retirement $stage Canceled") ''
    if($parsed.Status -cne 'valid' -or !$parsed.HasFailure){throw 'Namespace failure site lost.'}
}
$focusedHandoff='Q243 configured handoffs 69000 unknown unknown unknown unknown 90000 91300'
foreach($vector in @($focusedHandoff,
    'Q243 configured handoffs 69000 unknown unknown unknown unknown 90000 unknown',
    'Q243 configured handoffs 69000 unknown unknown unknown unknown unknown unknown')){
    $result=Read-QualificationWorkloadEvidence configured ($entry+$vector) '' -FocusedConfiguredUpdate
    if($result.Status -cne 'valid' -or ('Diagnostic workload: '+$vector.Substring(5)) -cnotin $result.Records){
        throw 'Focused UPDATE handoff record lost.'
    }
}
foreach($vector in @('Q243 configured handoffs unknown unknown unknown unknown unknown 90000 91300',
    'Q243 configured handoffs 69000 70100 unknown unknown unknown 90000 91300',
    'Q243 configured handoffs 69000 unknown unknown unknown unknown unknown 91300',
    'Q243 configured handoffs 69000 unknown unknown unknown unknown 67000 91300',
    'Q243 configured handoffs 69000 unknown unknown unknown unknown 90000 240001',
    'Q243 configured handoffs 69000 unknown unknown unknown unknown protected-secret 91300',
    ($focusedHandoff+"`n"+$focusedHandoff))){
    $result=Read-QualificationWorkloadEvidence configured ($entry+$vector) '' -FocusedConfiguredUpdate
    if($result.Status -cne 'invalid' -or $result.Records.Count){throw 'Unsafe or repeated focused UPDATE handoff accepted.'}
}
if((Read-QualificationWorkloadEvidence configured ($entry+$focusedHandoff) '').Status -cne 'invalid'){
    throw 'Ordinary configured parser accepted a focused UPDATE handoff gap.'
}
'PASS configured fixed monotonic handoffs and namespace failure sites'

$bounded=$entry+("$timing`n")+("Q243 configured cleanup-namespace start`n"*254)
$exact=Read-QualificationWorkloadEvidence configured $bounded ''
if($exact.Status -cne 'valid' -or $exact.Records.Count -ne 256){throw 'Fixed handoffs changed the record cap.'}
if((Read-QualificationWorkloadEvidence configured ($bounded+"Q243 configured retirement NamespaceAbsence Canceled") '').Status -cne 'oversized'){throw 'New failure site bypassed the record cap.'}

foreach($suffix in @('Execute OpenCategory','Other ExitCode','Submit StandardError protected-value',
    'Execute ExitCode SubmitStopped Deployment ApiConflict','Submit StandardError SubmitStopped Deployment ApiConflict',
    'Submit ExitCode NoBody Deployment None','Submit ExitCode OtherEnvelope Unavailable Other',
    'Submit ExitCode SubmitStopped Deployment protected-value')){
    if((Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`nQ243 configured corrective-cli "+$suffix) '').Status -cne 'invalid'){
        throw 'Open corrective CLI evidence accepted.'
    }
}

$submitFailure="Q243 configured entry start`nQ243 configured corrective-cli Submit ExitCode Stderr Unavailable None Transport RpcInternal`n"
foreach($suffix in @('Complete Confirmed Confirmed','Complete Missing Missing','Complete Unconfirmed Missing',
    'Complete Ambiguous Ambiguous','Canceled Unknown Unknown','Unavailable Unknown Unknown','Insufficient Unknown Unknown')){
    if((Read-QualificationWorkloadEvidence configured ($submitFailure+'Q243 configured corrective-submit-proof '+$suffix) '').Status -cne 'valid'){
        throw 'Closed corrective Submit proof was refused.'
    }
}
foreach($suffix in @('Complete Missing Confirmed','Complete private Missing','Canceled Missing Missing','Unavailable Unknown Confirmed')){
    if((Read-QualificationWorkloadEvidence configured ($submitFailure+'Q243 configured corrective-submit-proof '+$suffix) '').Status -cne 'invalid'){
        throw 'Ambiguous or open corrective Submit proof accepted.'
    }
}
if((Read-QualificationWorkloadEvidence configured "Q243 configured entry start`nQ243 configured corrective-submit-proof Complete Missing Missing" '').Status -cne 'invalid'){
    throw 'Corrective Submit proof missing prior failure binding.'
}

foreach($vector in @('355000 355000','355000 0','0 355000','0 0')){
    $budget="Overall Start 0 $vector None"
    $record=$entry+"Q243 configured budget $budget"
    $parsed=Read-QualificationWorkloadEvidence configured $record '' -ConfiguredDocument
    if($parsed.Status -cne 'valid' -or "Diagnostic workload: configured budget $budget" -cnotin $parsed.Records){
        throw 'Document cooperative budget receipt lost.'
    }
}
foreach($vector in @('355001 0','0 355001')){
    if((Read-QualificationWorkloadEvidence configured ($entry+"Q243 configured budget Overall Start 0 $vector None") '' -ConfiguredDocument).Status -cne 'invalid'){
        throw 'Over-cap Document budget accepted.'
    }
}
foreach($vector in @('240001 0','0 240001','355000 0','0 355000')){
    if((Read-QualificationWorkloadEvidence configured ($entry+"Q243 configured budget Overall Start 0 $vector None") '').Status -cne 'invalid'){
        throw 'Document budget accepted without Document routing.'
    }
}

# Evaluate only the launcher's pure budget selection, without starting a harness.
$launcher=[System.Management.Automation.Language.Parser]::ParseFile("$PSScriptRoot/run-kubernetes-qualification.ps1",[ref]$null,[ref]$null)
$assignment=$launcher.Find({
    param($node)
    $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left.Extent.Text -ceq '$harnessSeconds'
},$true)
if($null -eq $assignment){throw 'Launcher budget selection missing.'}
$select=[scriptblock]::Create('param($ConfiguredDeployment,$ConfiguredDocument,$AdoptionMigration,$StagedAcquisition,$previousMigrationHarnessSeconds,$stagedHarnessSeconds)'+
    [Environment]::NewLine+$assignment.Right.Extent.Text)
if((& $select $true $true '' $false 500 320) -ne 365 -or
    (& $select $true $false '' $false 500 320) -ne 240 -or
    (& $select $true $false 'direct' $false 500 320) -ne 240 -or
    (& $select $true $false 'previous' $false 500 320) -ne 500 -or
    (& $select $true $false '' $true 500 320) -ne 320 -or
    (& $select $false $false '' $false 500 320) -ne 180){
    throw 'Launcher budget selection escaped Document scope.'
}
'PASS Document-only remaining bounds and launcher routing'
