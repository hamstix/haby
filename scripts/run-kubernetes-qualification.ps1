param(
    [ValidateSet('wslc','docker')][string]$Runtime='wslc',
    [string]$EvidencePath='',
    [string]$EvidenceId=([Guid]::NewGuid().ToString('N')),
    [switch]$ProbeStockTls,
    [switch]$DeploymentKernel,
    [switch]$DurableActions,
    [switch]$ConfiguredDeployment,
    [ValidateSet('direct','previous')][string]$AdoptionMigration,
    [switch]$ConfiguredUpdateDiagnostic,
    [switch]$ConfiguredHistory,
    [switch]$ConfiguredDocument,
    [switch]$StagedAcquisition,
    [ValidateRange(1,120)][int]$CommandTimeoutSeconds=20,
    [ValidateRange(1,300)][int]$ReadinessTimeoutSeconds=120,
    [scriptblock]$CommandRunner
)
$ErrorActionPreference='Stop'
# One continuous PreviousSource child with 50s for shutdown and catalog disposal, then 5s launcher grace.
$previousMigrationFunctionalSeconds=445
$previousMigrationCooperativeSeconds=$previousMigrationFunctionalSeconds+50
$previousMigrationHarnessSeconds=$previousMigrationCooperativeSeconds+5
$stagedHarnessSeconds=320
$PSNativeCommandUseErrorActionPreference=$false
if((@($ProbeStockTls,$DeploymentKernel,$DurableActions,$ConfiguredDeployment) | Where-Object { $_ }).Count -gt 1){throw 'Select one harness mode.'}
if($ConfiguredUpdateDiagnostic -and (!$ConfiguredDeployment -or $AdoptionMigration)){throw 'Focused UPDATE requires the configured contour alone.'}
if($ConfiguredHistory -and (!$ConfiguredDeployment -or $AdoptionMigration -or $ConfiguredUpdateDiagnostic -or $StagedAcquisition)){throw 'Configured history requires the configured contour alone.'}
if($ConfiguredDocument -and (!$ConfiguredDeployment -or $AdoptionMigration -or $ConfiguredUpdateDiagnostic -or $ConfiguredHistory -or $StagedAcquisition)){throw 'Configured document requires the configured contour alone.'}
if($StagedAcquisition -and (!$ConfiguredDeployment -or $AdoptionMigration -or $ConfiguredUpdateDiagnostic)){throw 'Staged acquisition requires the configured contour alone.'}
if($AdoptionMigration -and !$ConfiguredDeployment){throw 'Adoption migration requires the configured contour.'}
. (Join-Path $PSScriptRoot 'kubernetes-qualification-process.ps1')
. (Join-Path $PSScriptRoot 'kubernetes-qualification-diagnostics.ps1')
. (Join-Path $PSScriptRoot 'runtime-consumer-image.ps1')
Set-Location (Split-Path $PSScriptRoot -Parent)
if(!$EvidencePath){$EvidencePath=Join-Path '.artifacts' ($EvidenceId+'.txt')}
if(Test-Path -LiteralPath $EvidencePath){throw 'Evidence path already exists; fresh report required.'}
$stage='setup'; $reason='command'
$run='haby179-'+[Guid]::NewGuid().ToString('N').Substring(0,12)
$tempRoot=[IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$private=[IO.Path]::GetFullPath((Join-Path $tempRoot $run))
$listCommand=if($Runtime -eq 'docker'){'ps'}else{'list'}
$image='rancher/k3s@sha256:10464930d9bad0c06aef9830e84cd4019c24ed44d5eab594efb7416119097248'
$record=[Collections.Generic.List[string]]::new()
$failed=$false; $launchAttempted=$false; $privateOwned=$false
$buildExitRecorded=$false; $harnessExitRecorded=$false
$copyOperation=$null; $copyNativeExit=$null
$record.Add('Evidence ID: '+$EvidenceId); $record.Add('Run ID: '+$run)
$record.Add('Source: '+(& git rev-parse HEAD))
$record.Add('Dirty: '+[bool](& git status --porcelain))
$record.Add('UTC: '+[DateTimeOffset]::UtcNow.ToString('O'))
$record.Add('OS: '+[Runtime.InteropServices.RuntimeInformation]::OSDescription)
$record.Add('Runtime: '+$Runtime); $record.Add('Image: '+$image)
function Call([string]$File,[string[]]$Arguments,[int]$Seconds=$CommandTimeoutSeconds) {
    if($CommandRunner){return & $CommandRunner $File $Arguments $Seconds}
    return Invoke-QualificationProcess -File (Resolve-QualificationExecutable $File) -Arguments $Arguments -TimeoutSeconds $Seconds -TestExecution:($stage -ceq 'harness' -and $File -ceq 'dotnet')
}
function RuntimeCall([string[]]$Arguments,[int]$Seconds=$CommandTimeoutSeconds) {
    $result=Call $Runtime $Arguments $Seconds
    if($result.ExitCode -ne 0){
        if($stage -ceq 'copy' -and $copyOperation -and $result.ExitCode -is [int]){$script:copyNativeExit=$result.ExitCode}
        throw 'Runtime command failed.'
    }
    return $result.Output
}
function Read-SubmitTimingFields([string]$line) {
    $timingPattern='^(Boundary|Preflight|Recipients|Origin|RequestLock|OwnerLock|Write|Commit) ([0-9]{1,6} ){10}[0-9]{1,5} [0-3] (CommitUnknown|NoAmbiguousCommit)( [0-9]{1,6}){7} (NotEntered|Entered|Prepare|Accept|Execute|ProviderAwait|ProviderUnwound|BindingRead) (Inspection|Recovery|Documents|Identity|Publication|Deployment) (Cancelled|Stopped|Unavailable|UnsupportedShape|NotFound)( [0-9]{1,6}){6} (None|CallerAndLinked|LinkedOnly|CallerOnly|Unknown)$'
    $boundary='None|RequireSelect|Accept|PendingProbe|ActionRead|LockedMarker|Handler|Confirmation'
    $confirmation='None|Setup|Lock|Load|Write|Capture|Commit'
    $timingPattern=$timingPattern.TrimEnd('$')+"(?: Frontier ($boundary) ($boundary)(?: Confirm ($confirmation) ($confirmation)(?: ([0-9]{1,6}) ([0-9]{1,6}))?)?)?$"
    if($line.Length -gt 320 -or $line -cnotmatch $timingPattern){return}
    $timingFields=$line -csplit ' '
    if($timingFields.Count -ge 34 -and ($timingFields[22] -cne 'Deployment' -or $timingFields[32] -ceq $timingFields[33])){return}
    if($timingFields.Count -ge 37){
        $ordered=$confirmation -csplit '\|'
        $last=[Array]::IndexOf($ordered,$timingFields[35])
        $active=[Array]::IndexOf($ordered,$timingFields[36])
        if($timingFields[32] -cne 'Handler' -or $timingFields[33] -cne 'Confirmation' -or
            ($active -ne ($last+1) -and !($active -eq 0 -and $last -gt 0))){return}
    }
    if($timingFields.Count -eq 39 -and ($timingFields[36] -cne 'Capture' -or
        [int]$timingFields[37] -gt 360000 -or [int]$timingFields[38] -gt [int]$timingFields[28])){return}
    $validTiming=@($timingFields[1..10 + 14..20] | Where-Object { [int]$_ -gt 360000 }).Count -eq 0 -and
        [int]$timingFields[11] -le 65535 -and [int]$timingFields[19] -le [int]$timingFields[17] -and
        [int]$timingFields[20] -le [int]$timingFields[18] -and
        [int]$timingFields[24] -le 511 -and [int]$timingFields[25] -le 511 -and
        [int]$timingFields[26] -le 127 -and [int]$timingFields[27] -le 127 -and
        ([int]$timingFields[25] -band (-bnot [int]$timingFields[24])) -eq 0 -and
        ([int]$timingFields[27] -band (-bnot [int]$timingFields[26])) -eq 0 -and
        [int]$timingFields[28] -le 360000 -and [int]$timingFields[29] -le [int]$timingFields[28] -and
        (($timingFields[23] -ceq 'Cancelled') -eq ($timingFields[30] -cne 'None'))
    if($validTiming){return $timingFields}
}

function Assert-StagedEvidence($staged) {
    if($staged.Output -isnot [string] -or [Text.Encoding]::UTF8.GetByteCount($staged.Output) -gt 1048576){
        throw 'Staged configured acquisition evidence unavailable or oversized.'
    }
    $expectedStaged=@('PASS staged protected observation, restart, exact Kubernetes submit, authenticated startup, retirement and Applied',
        'Q320 staged ordinary CLI image update applied and delivery verified',
        'PASS staged owned catalog cleanup')
    $stagedLines=@(($staged.Output+"`n") -split "`r?`n")
    if($staged.ExitCode -isnot [int]){throw 'Staged configured acquisition result unavailable.'}
    $profile='Q320 staged profile 75000 265 315 320'
    $profiles=@($stagedLines | Where-Object { $_ -clike 'Q320 staged profile*' })
    if($profiles.Count -gt 1 -or ($profiles.Count -eq 1 -and $profiles[0] -cne $profile) -or
        ($staged.ExitCode -eq 0 -and $profiles.Count -ne 1)){
        throw 'Staged configured acquisition profile differs.'
    }
    if($profiles.Count -eq 1){$record.Add($profiles[0])}
    $windows=@($stagedLines | Where-Object { $_ -clike 'Q320 staged submit-window*' })
    $windowPhases=@()
    foreach($window in $windows){
        if($window -cnotmatch '^Q320 staged submit-window (InitialSubmit|OrdinarySubmit) (Returned|Failed) ([0-9]{1,6}) ([0-9]{1,6})$' -or
            [int]$Matches[3] -gt 320000 -or [int]$Matches[4] -gt 265000 -or $Matches[1] -cin $windowPhases -or
            ($staged.ExitCode -eq 0 -and $Matches[2] -cne 'Returned')){
            throw 'Invalid staged Submit window evidence.'
        }
        $windowPhases+=@($Matches[1])
    }
    if(($windows.Count -gt 0 -and $profiles.Count -ne 1) -or
        ($staged.ExitCode -eq 0 -and ($windowPhases -join ' ') -cne 'InitialSubmit OrdinarySubmit')){
        throw 'Staged configured acquisition Submit windows are incomplete.'
    }
    foreach($window in $windows){$record.Add($window)}
    $failures=@($stagedLines | Where-Object { $_ -clike 'Q320 staged failure*' })
    if($failures.Count -gt 0){
        $phase='Setup|InitialChangeSet|InitialPlan|InitialResources|InitialSubmit|InitialWait|InitialDelivery|OrdinaryImport|OrdinaryChangeSet|OrdinaryPlan|OrdinaryCheck|OrdinaryCommit|OrdinaryExecute|OrdinarySubmit|OrdinaryWait|OrdinaryDelivery|Terminal'
        $failurePattern='^Q320 staged failure (?:('+$phase+') (?:CliRefused|Assertion|ReplyShape|Rpc|Canceled|Other|SubmitCanceled|SubmitUnavailable|SubmitStopped|SubmitUnsupported)|OrdinaryWait (?:WaitStderr|WaitEnvelope|WaitBareDeadline|WaitTypedRefusal))$'
        if($failures.Count -ne 1 -or $failures[0] -cnotmatch $failurePattern -or
            $staged.ExitCode -eq 0 -or $expectedStaged[0] -cin $stagedLines){
            throw 'Invalid staged failure evidence.'
        }
        $record.Add($failures[0])
    }
    $incomplete=@($stagedLines | Where-Object { $_ -clike 'Q320 staged wait-incomplete*' })
    if($incomplete.Count -gt 0){
        $shapes='BareDeadline|ObservedPending|ObservedReadyRetirement|ObservedOther|Other'
        $decisions='ReplyRejected|CadenceBudget|CheckpointBudgetBeforeInspect|CheckpointBudgetInspectInvoked|CheckpointBudgetInspectReturned|RepeatBudget|Unknown'
        if($incomplete.Count -ne 1 -or $staged.ExitCode -eq 0 -or
            $failures.Count -ne 1 -or $failures[0] -cne 'Q320 staged failure OrdinaryWait Assertion' -or
            ($windowPhases -join ' ') -cne 'InitialSubmit OrdinarySubmit' -or
            @($windows -cmatch '^Q320 staged submit-window (InitialSubmit|OrdinarySubmit) Returned ').Count -ne 2 -or
            $incomplete[0] -cnotmatch ('^Q320 staged wait-incomplete ('+$shapes+') ('+$decisions+') [01] ([01] [01] [01] [01])$') -or
            $Matches[3] -ceq '1 1 1 1' -or ($Matches[1] -ceq 'BareDeadline' -and $Matches[3] -cne '0 0 0 0') -or
            ($Matches[1] -ceq 'ObservedPending' -and $Matches[3] -cnotlike '1 0 *') -or
            ($Matches[1] -ceq 'ObservedReadyRetirement' -and $Matches[3] -cnotlike '1 1 0 *')){
            throw 'Invalid staged Wait completion evidence.'
        }
        $record.Add($incomplete[0])
    }
    $repeatTiming=@($stagedLines | Where-Object { $_ -clike 'Q320 staged repeat-wait-timing*' })
    if($repeatTiming.Count -gt 0){
        $bound='Q320 staged wait-incomplete BareDeadline ReplyRejected 1 0 0 0 0'
        $pattern='^Q320 staged repeat-wait-timing (Inspect|Gate|Prepare|Sample|SampleClosure|FinishClosure|UpdateCompletion) ([0-9]{1,6}) ([01]) ([01]) ([01]) ([01]) Deadline$'
        if($repeatTiming.Count -ne 1 -or $incomplete.Count -ne 1 -or $incomplete[0] -cne $bound -or
            [Array]::IndexOf($stagedLines,$bound) -ge [Array]::IndexOf($stagedLines,$repeatTiming[0]) -or
            $repeatTiming[0] -cnotmatch $pattern -or [int]$Matches[2] -gt 360000 -or
            ($Matches[5] -ceq '1' -and $Matches[1] -cnotin @('SampleClosure','FinishClosure')) -or
            ($Matches[6] -ceq '1' -and $Matches[1] -cne 'Inspect')){
            throw 'Invalid staged repeat Wait timing evidence.'
        }
        $record.Add($repeatTiming[0])
    }
    $stagePrefix='Q320 staged submit-stage '
    $timingPrefix='Q320 staged submit-timing '
    $stages=@($stagedLines | Where-Object { $_ -clike 'Q320 staged submit-stage*' })
    $timings=@($stagedLines | Where-Object { $_ -clike 'Q320 staged submit-timing*' })
    if($stages.Count -gt 0 -or $timings.Count -gt 0){
        $stage=$null
        $submitPhase=$null
        if($failures.Count -eq 1 -and $stages.Count -eq 1 -and
            $failures[0] -cmatch '^Q320 staged failure (InitialSubmit|OrdinarySubmit) (CliRefused|SubmitCanceled|SubmitUnavailable|SubmitStopped|SubmitUnsupported)$' -and
            $stages[0] -cmatch '^Q320 staged submit-stage (Inspection|Recovery|Documents|Identity|Publication|Deployment|Unavailable)$'){
            $submitPhase=($failures[0] -csplit ' ')[3]
            $stage=$stages[0].Substring($stagePrefix.Length)
            $record.Add($stages[0])
        }
        $fields=if($timings.Count -eq 1 -and $timings[0].StartsWith($timingPrefix,[StringComparison]::Ordinal)){
            @(Read-SubmitTimingFields $timings[0].Substring($timingPrefix.Length))
        }
        $category=if($fields.Count -in @(31,34,37,39)){
            switch -CaseSensitive ($fields[23]){
                'Cancelled' {'SubmitCanceled'}
                'Unavailable' {'SubmitUnavailable'}
                'Stopped' {'SubmitStopped'}
                'UnsupportedShape' {'SubmitUnsupported'}
            }
        }
        if($stage -and $category -and $fields[22] -ceq $stage -and
            ($fields.Count -lt 37 -or $submitPhase -ceq 'OrdinarySubmit') -and
            $failures[0] -ceq "Q320 staged failure $submitPhase $category"){
            $record.Add($timings[0])
        }elseif($timings.Count -gt 0 -or !$stage){
            $record.Add('Q320 staged submit-timing invalid')
        }else{
            $record.Add('Q320 staged submit-timing unavailable')
        }
    }
    foreach($line in $stagedLines){
        if($line -cin $expectedStaged -or $line -cmatch '^Q243 staged budget (Overall|Functional) (Start|Complete|Failed) [0-9]+ [0-9]+ [0-9]+ (None|Overall|Phase|User)$'){
            $record.Add($line)
        }
    }
    $record.Add('Staged harness exit code: '+$staged.ExitCode.ToString([Globalization.CultureInfo]::InvariantCulture))
    if($staged.ExitCode -ne 0 -or @($expectedStaged | Where-Object { $expected = $_; @($stagedLines | Where-Object { $_ -ceq $expected }).Count -ne 1 }).Count){
        throw 'Staged configured acquisition failed.'
    }
}

function Assert-MigrationEvidence([string]$Mode,$Result) {
    $expected=if($Mode -ceq 'direct'){'PASS mixed direct adoption stage, real delivery, unchanged identities and Applied'}else{'PASS mixed previous-source adoption, authenticated same-UID successor and Applied'}
    $exit=if($Result.ExitCode -is [int] -and $Result.ExitCode -ge 0 -and $Result.ExitCode -le 255){$Result.ExitCode}else{'unavailable'}
    $record.Add("Migration ${Mode} exit: $exit")
    if($Result.Output -isnot [string] -or [Text.Encoding]::UTF8.GetByteCount($Result.Output) -gt 1048576){
        $record.Add("Migration ${Mode} evidence: unavailable")
        throw 'Migration evidence unavailable or oversized.'
    }
    $lines=@($Result.Output -split "`r?`n")
    $hasWaitAdmission=$Mode -ceq 'previous' -and [bool]($lines -cmatch '^Q331 migration successor-failure WaitAdmission(?: |$)')
    $receipts=[ordered]@{
        'catalog-cleanup'='PASS staged owned catalog cleanup'
    }
    $complete=$true
    foreach($kind in $receipts.Keys){
        $count=@($lines | Where-Object { $_ -ceq $receipts[$kind] }).Count
        if($count -eq 1){$record.Add("PASS migration-$Mode-owned-$kind")}
        else{
            $complete=$false
            $state=if($count -eq 0){'missing'}else{'repeated'}
            $record.Add("Migration ${Mode} ${kind}: $state")
        }
    }
    foreach($phase in @('Functional','Overall')){
        $terminal=@($lines | Where-Object { $_ -cmatch ("^Q243 staged budget $phase (Complete|Failed) [0-9]{1,7} [0-9]{1,6} [0-9]{1,6} (None|Overall|Phase|User)$") })
        if($terminal.Count -eq 1){$record.Add($terminal[0].Replace('Q243 staged budget ', "Migration $Mode budget ", [StringComparison]::Ordinal))}
    }
    $steps=if($Mode -ceq 'direct'){@('initial','continuation')}else{@('initial','successor')}
    $successorSubmit=$null
    foreach($step in $steps){
        $prefix="Q331 migration submit $step "
        $submissions=@($lines | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) })
        if($submissions.Count -eq 1 -and $submissions[0] -cmatch ("^$prefix(submitted|stopped|cancelled|unavailable|unsupportedShape|notFound|no-reply|other) (Inspection|Recovery|Documents|Identity|Publication|Deployment|none|other) (cancelled|input-unavailable|storage-unavailable|resources-not-ready|submission-proof-unavailable|configuration-incomplete|adoption-baseline-refused|adoption-proof-unavailable|adoption-api-unavailable|resource-reuse-conflict|resource-reuse-connectivity|resource-reuse-unavailable|rpc-cancelled|rpc-deadline|rpc-failed|caller-cancelled|none|other)$")){
            if($step -ceq 'successor'){$successorSubmit=$submissions[0].Substring($prefix.Length) -csplit ' '}
            $record.Add($submissions[0].Replace('Q331 migration submit ', "Migration $Mode submit ", [StringComparison]::Ordinal))
        }else{
            $status=if($submissions.Count -eq 0){'missing'}elseif($submissions.Count -gt 1){'repeated'}else{'invalid'}
            $record.Add("Migration $Mode submit ${step}: $status")
        }
    }
    if($Mode -ceq 'direct'){
        $observed=@($lines | Where-Object { $_ -cin @('Q331 migration submitted observation confirmed','Q331 migration submitted observation refused') })
        if($observed.Count -eq 1){$record.Add($observed[0].Replace('Q331 migration submitted observation ', 'Migration direct submitted observation: ', [StringComparison]::Ordinal))}
    }
    $waitSteps=if($Mode -ceq 'direct' -or $hasWaitAdmission){@('initial')}else{@('initial','successor')}
    foreach($step in $waitSteps){
        $prefix="Q331 migration wait $step "
        $podPrefix="Q331 migration pod $step "
        $snapshots=@($lines | Where-Object { $_.StartsWith($podPrefix, [StringComparison]::Ordinal) })
        if($snapshots.Count -eq 1 -and $snapshots[0] -cmatch ("^$podPrefix(Unknown|Absent|Unscheduled|UnscheduledCpu|UnscheduledMemory|UnscheduledCpuMemory|Waiting|WaitingCreating|WaitingInitializing|WaitingConfiguration|WaitingStartError|WaitingCrashLoop|WaitingCrashLoopOom|WaitingCrashLoopSignal|WaitingCrashLoopExitZero|WaitingCrashLoopExitOne( Marker (PrimaryStarted|InvalidBootstrap|CredentialUnavailable|InvalidCredential|InvalidResponse|OutputLimit|IdentityRefused|AccessDenied|ConfigurationUnavailable|TransportFailure|CallerCancelled|StartupDeadlineExceeded|RefusedUnknown|RefusedArgs|RefusedEndpointPolicy|RefusedChannel|RefusedClient|RefusedFetch|RefusedPrimary))?|WaitingCrashLoopExitOther|ImagePull|RunningUnready|Ready|Exited|Terminating)$")){
            $record.Add($snapshots[0].Replace('Q331 migration pod ', "Migration $Mode pod ", [StringComparison]::Ordinal))
        }elseif($snapshots.Count -gt 0){$record.Add("Migration $Mode pod ${step}: invalid")}
        $entry=$prefix+'entry'
        $count=@($lines | Where-Object { $_ -ceq $entry }).Count
        $results=@($lines | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) -and $_ -cne $entry })
        if($count -eq 1){$record.Add("Migration $Mode wait $step entry")}
        elseif($count -gt 1){$record.Add("Migration $Mode wait ${step} entry: repeated")}
        if($count -eq 1 -and $results.Count -eq 1 -and $results[0] -cmatch ("^$prefix(return (observed|invalidRequest|notFound|unsupportedShape|unknown|conflict|refused|canceled|deadline|unavailable|other) (Complete|CallLimit|RequestDeadline|Canceled|Interrupted|none|other) [01] [01] [01] (match|different|missing) (Ready|Pending|Conflict|Unavailable|Refused|NotSubmitted|NotObserved|none|multiple|other) (ready|rollout-pending|status-invalid|progress-deadline|owned-state-conflict|input-invalid|object-absent|api-access-denied|api-rejected|observation-unavailable|none|other)|no-reply (rpc-cancelled|rpc-deadline|rpc-failed|caller-cancelled))$")){
            $record.Add($results[0].Replace('Q331 migration wait ', "Migration $Mode wait ", [StringComparison]::Ordinal))
        }else{
            $status=if($results.Count -eq 0){'missing'}elseif($results.Count -gt 1){'repeated'}else{'invalid'}
            $record.Add("Migration $Mode wait ${step}: $status")
        }
    }
    if($Mode -ceq 'previous' -and $exit -cne 0){
        $prefix='Q331 migration successor-failure '
        $failures=@($lines | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) })
        if($failures.Count -eq 1){
            $parts=$failures[0].Substring($prefix.Length) -csplit ' '
            $allowed=switch -CaseSensitive ($parts[0]){
                'Import' {@('None','Created','ExistingEquivalent','InvalidRequest','InvalidManifest','VersionContentConflict','Other')}
                {$_ -cin @('ChangeSet','Plan','Check')} {@('Unspecified','Created','Found','Planned','Current','Closed','AlreadyClosed','InvalidRequest','EnvironmentNotFound','RevisionNotFound','RevisionNotOwnedByApplication','UnsupportedPrecondition','ChangeSetNotFound','ChangeSetStale','AliasNotResolved','ProviderRevisionUnavailable','ProviderCapabilityMismatch','UnsupportedShape','PlanNotFound','Expired','PlanStale','PlanInputUnavailable','ConfigurationRefused','ImportNotSupported','ReferenceNotSupported','Other')}
                'Commit' {@('Unspecified','Committed','Found','InvalidRequest','ChangeSetNotFound','PlanNotFound','PlanDoesNotBelongToChangeSet','Closed','Expired','ChangeSetStale','PlanStale','PlanInputUnavailable','UnsupportedPrecondition','UnsupportedShape','CommitNotFound','GenerationNotFound','Other')}
                'Submit' {@('Submitted','Stopped','Cancelled','Unavailable','UnsupportedShape','NotFound','Other')}
            }
            $boundaryStage=$parts[0] -cin @('CommitDeployment','CommitGeneration','ExecuteResources')
            $valid=$parts.Count -eq 3 -and (($parts[1] -ceq 'response' -and $parts[2] -cin $allowed) -or
                ($boundaryStage -and $parts[1] -ceq 'boundary' -and $parts[2] -cin @('Missing','Different')) -or
                ($parts[0] -ceq 'WaitAdmission' -and $parts[1] -ceq 'boundary' -and $parts[2] -cin @('MissingClock','InsufficientTime','CallerCancelled')) -or
                (($allowed -or $boundaryStage) -and $parts[1] -ceq 'exception' -and $parts[2] -ceq 'Unexpected') -or
                (($allowed -or $parts[0] -ceq 'ExecuteResources') -and $parts[1] -ceq 'no-reply' -and $parts[2] -cin @('rpc-cancelled','rpc-deadline','rpc-failed','caller-cancelled')))
            if($parts[0] -ceq 'WaitAdmission'){
                $submitIndex=[Array]::IndexOf($lines,'Q331 migration submit successor submitted none none')
                $refusalIndex=[Array]::IndexOf($lines,$failures[0])
                $laterEvidence=$lines -cmatch '^Q331 migration (?:(?:wait|pod) successor(?: |$)|boundary (?:delivery-start|delivery-complete|terminal-checks-complete|composition-stopped)(?: |$))'
                $valid=$valid -and ($successorSubmit -join ' ') -ceq 'submitted none none' -and
                    $submitIndex -ge 0 -and $submitIndex -lt $refusalIndex -and !$laterEvidence
            }
            if($valid){$record.Add('Migration previous successor-failure '+($parts -join ' '))}
            else{$record.Add('Migration previous successor-failure: invalid')}
        }elseif($failures.Count -gt 1){$record.Add('Migration previous successor-failure: invalid')}

        $samplePrefix='Q331 migration successor-sample '
        $samples=@($lines | Where-Object { $_.StartsWith($samplePrefix, [StringComparison]::Ordinal) })
        if($samples.Count -gt 0){
            $samplePattern='^Q331 migration successor-sample ([0-9]{1,6}) ([0-9]{1,6}) ([0-9]{1,6}) (no-reply unknown unknown unknown|(absent|unbound) unknown unknown (inspection|no-inspection)|bound (present|absent|unknown) (not-attempted|pending|confirmed|uncertain|unknown) (inspection|no-inspection))$'
            $validSample=$samples.Count -eq 1 -and $samples[0] -cmatch $samplePattern -and
                [int]$Matches[1] -le ($previousMigrationCooperativeSeconds*1000) -and
                [int]$Matches[2] -le ($previousMigrationFunctionalSeconds*1000) -and [int]$Matches[3] -le [int]$Matches[2]
            $noReplySample=$validSample -and $Matches[4] -clike 'no-reply *'
            if($validSample -and $failures.Count -eq 1 -and (
                ($noReplySample -and $failures[0] -cmatch "^${prefix}Submit (no-reply (rpc-cancelled|rpc-deadline|rpc-failed|caller-cancelled)|exception Unexpected)$") -or
                (!$noReplySample -and $failures[0] -ceq "${prefix}Submit response Cancelled"))){
                $record.Add($samples[0].Replace($samplePrefix, 'Migration previous successor-sample ', [StringComparison]::Ordinal))
            }else{$record.Add('Migration previous successor-sample: invalid')}
        }
    }
    if($Mode -ceq 'previous' -and $exit -cne 0){
        $decisionPrefix='Q331 migration wait-decision '
        $decisions=@($lines | Where-Object { $_.StartsWith($decisionPrefix, [StringComparison]::Ordinal) })
        if($decisions.Count -gt 0){
            $entry='Q331 migration wait successor entry'
            $entryIndex=[Array]::IndexOf($lines,$entry)
            $submitIndex=[Array]::IndexOf($lines,'Q331 migration submit successor submitted none none')
            $result=@($record -cmatch '^Migration previous wait successor (return|no-reply) ')
            $returned=@($lines -cmatch '^Q331 migration wait successor (return|no-reply) ')
            $validDecision=$decisions.Count -eq 1 -and $decisions[0] -cmatch '^Q331 migration wait-decision (ReplyRejected|CadenceBudget|CheckpointBudget(?:BeforeInspect|InspectInvoked|InspectReturned)|CheckpointCanceled|CheckpointDeadline|CheckpointFailed|CheckpointMismatch|RepeatBudget|RepeatStarted) ([01])(?: Budget (Cadence|Inspect) ([0-9]{1,6}))?$'
            if($validDecision){
                $decision=$Matches[1]; $repeated=$Matches[2]
                $budgetValid=!$Matches.ContainsKey(3) -or ([int]$Matches[4] -le ($previousMigrationFunctionalSeconds*1000) -and
                    (($decision -ceq 'CadenceBudget' -and $Matches[3] -ceq 'Cadence' -and [int]$Matches[4] -le 1000) -or
                    ($decision -ceq 'CheckpointBudgetInspectInvoked' -and $Matches[3] -ceq 'Inspect')))
                $validDecision=$budgetValid -and ($successorSubmit -join ' ') -ceq 'submitted none none' -and
                    $submitIndex -ge 0 -and $submitIndex -lt $entryIndex -and $result.Count -eq 1 -and
                    $returned.Count -eq 1 -and $entryIndex -lt [Array]::IndexOf($lines,$returned[0]) -and
                    [Array]::IndexOf($lines,$returned[0]) -lt [Array]::IndexOf($lines,$decisions[0]) -and
                    ($decision -cne 'RepeatStarted' -or $repeated -ceq '1') -and
                    ($result[0] -clike 'Migration previous wait successor return *' -or $decision -ceq 'RepeatStarted') -and
                    !($lines -cmatch '^Q331 migration boundary (delivery-start|delivery-complete|terminal-checks-complete|composition-stopped)(?: |$)')
            }
            if($validDecision){$record.Add($decisions[0].Replace($decisionPrefix, 'Migration previous wait-decision ', [StringComparison]::Ordinal))}
            else{$record.Add('Migration previous wait-decision: invalid')}
        }

        $waitTimingPrefix='Q331 migration wait-timing '
        $waitTimings=@($lines | Where-Object { $_.StartsWith($waitTimingPrefix, [StringComparison]::Ordinal) })
        if($waitTimings.Count -gt 0){
            $waitPattern='^Q331 migration wait-timing (Inspect|Gate|Prepare|Sample|SampleClosure|FinishClosure|UpdateCompletion) ([0-9]{1,6}) ([01]) ([01]) ([01]) ([01]) (Deadline|Canceled)(?: (Promotion|Lock|Guards|Capture|Finish|Persist|Closed) ([0-9]{1,6}) ([0-9]{1,2}))?$'
            $parsedWait=if($waitTimings.Count -eq 1){$waitTimings[0]}else{''}
            $repeatPair=$true
            if($parsedWait -cmatch '^Q331 migration wait-timing Repeat ([1-9][0-9]{0,2}) '){
                $count=[int]$Matches[1]
                $parsedWait=$waitTimingPrefix+$parsedWait.Substring($Matches[0].Length)
                $repeatPair=$count -ge 2 -and $count -le $previousMigrationFunctionalSeconds -and $validDecision -and $repeated -ceq '1' -and
                    [Array]::IndexOf($lines,$waitTimings[0]) -lt [Array]::IndexOf($lines,$decisions[0])
            }
            $validWaitTiming=$repeatPair -and $parsedWait -cmatch $waitPattern
            if($validWaitTiming){
                $stage, $elapsed, $caller, $inner, $window, $outcome=$Matches[1], [int]$Matches[2], $Matches[3], $Matches[5], $Matches[6], $Matches[7]
                $validPhase=$true
                if($Matches.ContainsKey(8)){
                    $mask=@{Promotion=@('0');Lock=@('0','1');Guards=@('2','3');Capture=@('6','7');Finish=@('14','15');Persist=@('6','7','30','31');Closed=@('38','39','62','63')}
                    $validPhase=$stage -ceq 'SampleClosure' -and [int]$Matches[9] -le $elapsed -and $Matches[10] -cin $mask[$Matches[8]]
                }
                $submitIndex=[Array]::IndexOf($lines,'Q331 migration submit successor submitted none none')
                $waitEntry='Q331 migration wait successor entry'
                $waitIndex=[Array]::IndexOf($lines,$waitEntry)
                $waitResults=@($lines | Where-Object { $_ -clike 'Q331 migration wait successor *' -and $_ -cne $waitEntry })
                $expectedReply=if($outcome -ceq 'Deadline'){'^Q331 migration wait successor return deadline none 0 0 0 missing none none$'}
                    else{'^Q331 migration wait successor (return canceled none 0 0 0 missing none none|no-reply (rpc-cancelled|caller-cancelled))$'}
                $validWaitTiming=$validPhase -and ($parsedWait -ceq $waitTimings[0] -or $outcome -ceq 'Deadline') -and $elapsed -le 360000 -and ($inner -ceq '0' -or $stage -cin @('SampleClosure','FinishClosure')) -and
                    ($window -ceq '0' -or ($stage -ceq 'Inspect' -and $outcome -ceq 'Deadline')) -and
                    ($outcome -ceq 'Deadline' -or $caller -ceq '1') -and
                    ($successorSubmit -join ' ') -ceq 'submitted none none' -and
                    @($lines | Where-Object { $_ -ceq $waitEntry }).Count -eq 1 -and
                    $waitResults.Count -eq 1 -and $waitResults[0] -cmatch $expectedReply -and
                    $submitIndex -ge 0 -and $submitIndex -lt $waitIndex -and
                    $waitIndex -lt [Array]::IndexOf($lines,$waitResults[0]) -and
                    [Array]::IndexOf($lines,$waitResults[0]) -lt [Array]::IndexOf($lines,$waitTimings[0]) -and
                    !($lines -cmatch '^Q331 migration boundary (delivery-start|delivery-complete|terminal-checks-complete|composition-stopped)(?: |$)')
            }
            if($validWaitTiming){$record.Add($waitTimings[0].Replace($waitTimingPrefix, 'Migration previous wait-timing ', [StringComparison]::Ordinal))}
            else{$record.Add('Migration previous wait-timing: invalid')}
        }
        $timingPrefix='Q331 migration publication-timing '
        $timings=@($lines | Where-Object { $_.StartsWith($timingPrefix, [StringComparison]::Ordinal) })
        if($timings.Count -gt 0){
            $timingFields=if($timings.Count -eq 1){@(Read-SubmitTimingFields $timings[0].Substring($timingPrefix.Length))}
            $validTiming=$timingFields.Count -in @(31,34,37,39)
            $validFailure=$false
            if($validTiming){
                $wireOutcome=switch -CaseSensitive ($timingFields[23]){
                    'UnsupportedShape' {'unsupportedShape'}
                    'NotFound' {'notFound'}
                    default {$timingFields[23].ToLowerInvariant()}
                }
                $validFailure=$failures.Count -eq 1 -and $failures[0] -ceq "${prefix}Submit response $($timingFields[23])" -and
                    $successorSubmit.Count -eq 3 -and $successorSubmit[0] -ceq $wireOutcome -and $successorSubmit[1] -ceq $timingFields[22]
            }
            if($validTiming -and $validFailure){
                $record.Add($timings[0].Replace($timingPrefix, 'Migration previous publication-timing ', [StringComparison]::Ordinal))
            }else{$record.Add('Migration previous publication-timing: invalid')}
        }
    }
    $boundaries=@('delivery-start','delivery-complete','terminal-checks-complete','composition-stopped')
    if($Mode -ceq 'previous'){$boundaries=@('previous-proven')+$boundaries}
    $expectedBoundaries=@($boundaries | ForEach-Object { "Q331 migration boundary $_" })
    $observedBoundaries=@($lines | Where-Object { $_ -cin $expectedBoundaries })
    foreach($boundary in $boundaries){
        if($hasWaitAdmission -and $boundary -cne 'previous-proven'){continue}
        $count=@($observedBoundaries | Where-Object { $_ -ceq "Q331 migration boundary $boundary" }).Count
        if($count -eq 1){$record.Add("Migration $Mode boundary $boundary")}
        elseif($count -gt 1){$record.Add("Migration $Mode boundary ${boundary}: repeated")}
    }
    if($exit -cne 0){throw 'Scoped migration harness failed.'}
    if(!$complete -or $hasWaitAdmission -or ($observedBoundaries -join ',') -cne ($expectedBoundaries -join ',') -or
        @($lines | Where-Object { $_ -ceq $expected }).Count -ne 1){
        throw 'Required migration proof or cleanup is missing, repeated or out of order.'
    }
    $record.Add($expected)
}
function Start-CopyOperation([ValidateSet('copy-server-ca','copy-admin-certificate','copy-admin-key','inspect-bridge-gateway','validate-bridge-gateway','write-bridge-address')][string]$Id) {
    $script:copyOperation=$Id; $script:copyNativeExit=$null
    $record.Add('Copy operation: '+$Id+'; state=start')
}
function Complete-CopyOperation {
    $record.Add('Copy operation: '+$copyOperation+'; state=complete')
}
function Save-Evidence {
    try {
        New-Item -ItemType Directory -Force (Split-Path ([IO.Path]::GetFullPath($EvidencePath))) | Out-Null
        $stream=[IO.File]::Open([IO.Path]::GetFullPath($EvidencePath),[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try{$writer=[IO.StreamWriter]::new($stream); try{foreach($line in $record){$writer.WriteLine($line)}}finally{$writer.Dispose()}}finally{$stream.Dispose()}
    } catch { $script:failed=$true; $record.Add('Evidence write: FAIL') }
}
try {
    New-Item -ItemType Directory -Path $private | Out-Null
    $privateOwned=$true
    if($IsWindows){$acl=Call 'icacls' @($private,'/inheritance:r','/grant:r',"$($env:USERNAME):(OI)(CI)F")}
    else{$acl=Call 'chmod' @('700',$private)}
    if($acl.ExitCode -ne 0){throw 'Private directory permissions failed.'}
    if($DurableActions){Initialize-QualificationJournal $private}
    $record.Add('Runtime version: '+(RuntimeCall @('--version')).Trim())
    $sdk=Call 'dotnet' @('--version'); if($sdk.ExitCode -ne 0){throw 'SDK unavailable.'}; $record.Add('SDK: '+$sdk.Output.Trim())
    $stage='build'; $record.Add('Build: start')
    $record.Add('Build command elapsed origin: before-process-start-through-output-drain; pre-fixture')
    $build=Call 'dotnet' @('build','tools/Haby.Kubernetes.Qualification','--no-restore','-c','Debug') 180
    if($build.ExitCode -isnot [int]){throw 'Build result unavailable.'}
    $record.Add('Build exit code: '+$build.ExitCode.ToString([Globalization.CultureInfo]::InvariantCulture))
    $buildExitRecorded=$true
    $buildElapsed=$build.ElapsedMilliseconds
    if($buildElapsed -is [long] -and $buildElapsed -ge 0 -and $buildElapsed -le 3600000){
        $record.Add('Build command elapsed milliseconds: '+$buildElapsed.ToString([Globalization.CultureInfo]::InvariantCulture))
    }else{$record.Add('Build command elapsed milliseconds: unavailable')}
    if($build.ExitCode -ne 0){$reason='nonzero';throw 'Qualification build failed.'}
    $record.Add('Build: PASS')
    $stage='setup'
    if($ConfiguredDeployment){
        if($Runtime -cne 'docker' -or !$IsLinux){throw 'Configured consumer requires the existing hosted Linux Docker contour.'}
        $inputs=Get-HabyConsumerImageInputs (Split-Path $PSScriptRoot -Parent)
        $consumerImage=Read-HabyConsumerImageBinding $inputs (Join-Path (Split-Path $PSScriptRoot -Parent) ('tests/fixtures/runtime-consumer-images/'+$inputs.key+'.json'))
        $record.Add('Consumer input key: '+$inputs.key)
        $record.Add('Consumer image: '+$consumerImage)
        [IO.File]::WriteAllText((Join-Path $private 'consumer-image'),$consumerImage)
    }
    $stage='launch'; $record.Add('Stage: launch-start'); $launchAttempted=$true
    $launchArguments=@('run','-d')
    if($ConfiguredDeployment){$launchArguments+='--privileged'}
    $launchArguments+=@('--name',$run,'--label',"haby.qualification=$run",'-p','127.0.0.1:16443:6443',$image,'server')
    if(!$ConfiguredDeployment){$launchArguments+='--disable-agent'}
    $launchArguments+=@('--disable','traefik','--disable','servicelb','--disable','metrics-server','--disable','coredns','--disable','local-storage','--egress-selector-mode','disabled','--tls-san','127.0.0.1','--write-kubeconfig-mode','600')
    $launch=Call $Runtime $launchArguments 180
    if($launch.ExitCode -ne 0){$reason='nonzero';throw 'Launch refused.'}
    $record.Add('Stage: launch-complete'); $stage='readiness'; $record.Add('Stage: readiness-start'); $record.Add('Readiness budget seconds: '+$ReadinessTimeoutSeconds)
    $timer=[Diagnostics.Stopwatch]::StartNew(); $ready=$false; $readinessPredicate='not-started'
    while($timer.Elapsed.TotalSeconds -lt $ReadinessTimeoutSeconds){
        $remaining=[Math]::Max(1,[int][Math]::Ceiling($ReadinessTimeoutSeconds-$timer.Elapsed.TotalSeconds))
        $record.Add('Stage: readiness-probe')
        $readinessPredicate='api-ready-command'
        $probe=$null
        $probe=Call $Runtime @('exec',$run,'/bin/kubectl','--kubeconfig','/etc/rancher/k3s/k3s.yaml','--request-timeout=3s','get','--raw=/readyz') ([Math]::Min($CommandTimeoutSeconds,$remaining))
        if($probe.ExitCode -eq 0){
            if(!$ConfiguredDeployment){$ready=$true;break}
            $readinessPredicate='node-query'
            $nodes=Call $Runtime @('exec',$run,'/bin/kubectl','--kubeconfig','/etc/rancher/k3s/k3s.yaml','--request-timeout=3s','get','nodes','-o','json') ([Math]::Min($CommandTimeoutSeconds,$remaining))
            if($nodes.ExitCode -eq 0){
                $readinessPredicate='node-response-decode'
                $nodeList=$nodes.Output | ConvertFrom-Json
                $readinessPredicate='node-ready-condition'
                if(@($nodeList.items | Where-Object { @($_.status.conditions | Where-Object { $_.type -ceq 'Ready' -and $_.status -ceq 'True' }).Count -eq 1 }).Count -eq 1){$ready=$true;break}
            }
        }
        Start-Sleep -Milliseconds 200
    }
    if(!$ready){$reason='deadline';throw [TimeoutException]::new('Readiness deadline exceeded.')}
    $record.Add('Stage: readiness-complete'); $stage='copy'; $record.Add('Stage: copy-start')
    foreach($pair in @(@('server-ca.crt','ca.crt','copy-server-ca'),@('client-admin.crt','admin.crt','copy-admin-certificate'),@('client-admin.key','admin.key','copy-admin-key'))){
        Start-CopyOperation $pair[2]
        RuntimeCall @('cp',"${run}:/var/lib/rancher/k3s/server/tls/$($pair[0])",(Join-Path $private $pair[1])) | Out-Null
        Complete-CopyOperation
    }
    if($ConfiguredDeployment){
        Start-CopyOperation 'inspect-bridge-gateway'
        $network=(RuntimeCall @('inspect',$run) | ConvertFrom-Json)[0].NetworkSettings.Networks.bridge
        $gateway=$network.Gateway
        Complete-CopyOperation
        Start-CopyOperation 'validate-bridge-gateway'
        $parsedGateway=$null
        if(![Net.IPAddress]::TryParse($gateway,[ref]$parsedGateway) -or [Net.IPAddress]::IsLoopback($parsedGateway)){throw 'Explicit Pod-reachable fixture gateway unavailable.'}
        Complete-CopyOperation
        Start-CopyOperation 'write-bridge-address'
        [IO.File]::WriteAllText((Join-Path $private 'pod-host-address'),$gateway)
        Complete-CopyOperation
    }
    $record.Add('Stage: copy-complete'); $stage='harness'; $record.Add('Stage: harness-start')
    [string[]]$probeArgs=if($ProbeStockTls){@('--probe-stock-tls')}elseif($DeploymentKernel){@('--deployment-kernel')}elseif($DurableActions){@('--durable-actions')}elseif($AdoptionMigration){@('--mixed-adoption-'+$AdoptionMigration)}elseif($StagedAcquisition){@('--staged-acquisition')}elseif($ConfiguredHistory){@('--configured-history')}elseif($ConfiguredDocument){@('--configured-document')}elseif($ConfiguredUpdateDiagnostic){@('--configured-update-diagnostic')}elseif($ConfiguredDeployment){@('--configured-deployment')}else{@()}
    $record.Add('Harness command elapsed origin: before-process-start-through-output-drain; prebuilt-output')
    $harnessSeconds=if($AdoptionMigration -ceq 'previous'){$previousMigrationHarnessSeconds}elseif($StagedAcquisition){$stagedHarnessSeconds}elseif($ConfiguredDocument){270}elseif($ConfiguredDeployment){240}else{180}
    if($AdoptionMigration -or $StagedAcquisition){
        $reason=if($StagedAcquisition){'staged-composition-build'}else{'migration-composition-build'}
        $sample=Call 'dotnet' @('publish','tools/Haby.Operator.Composition.Sample','-c','Debug','-p:RestoreLockedMode=true','-o',(Join-Path $private 'composition-sample')) 90
        if($sample.ExitCode -ne 0){throw 'Migration composition sample build failed.'}
        if($AdoptionMigration){$reason="migration-$AdoptionMigration"}
    }
    $result=Call 'dotnet' (@('run','--project','tools/Haby.Kubernetes.Qualification','--no-build','--no-restore','-c','Debug','--','https://127.0.0.1:16443',$private)+$probeArgs) $harnessSeconds
    if($result.ExitCode -isnot [int]){throw 'Harness result unavailable.'}
    $record.Add('Harness exit code: '+$result.ExitCode.ToString([Globalization.CultureInfo]::InvariantCulture))
    $harnessExitRecorded=$true
    $elapsed=$result.ElapsedMilliseconds
    if($elapsed -is [long] -and $elapsed -ge 0 -and $elapsed -le 3600000){
        $record.Add('Harness command elapsed milliseconds: '+$elapsed.ToString([Globalization.CultureInfo]::InvariantCulture))
    }else{$record.Add('Harness command elapsed milliseconds: unavailable')}
    if($DeploymentKernel -or ($ConfiguredDeployment -and !$AdoptionMigration -and !$StagedAcquisition)){
        $mode=if($DeploymentKernel){'kernel'}else{'configured'}
        $workloadEvidence=Read-QualificationWorkloadEvidence $mode $result.Output $result.Error -FocusedConfiguredUpdate:$ConfiguredUpdateDiagnostic -ConfiguredDocument:$ConfiguredDocument
        foreach($line in $workloadEvidence.Records){$record.Add($line)}
        $record.Add('Diagnostic workload: '+$workloadEvidence.Status)
        if($workloadEvidence.Status -cne 'valid' -or $workloadEvidence.HasFailure){$failed=$true}
    }
    if($result.ExitCode -ne 0 -and !$AdoptionMigration -and !$StagedAcquisition){
        if($ProbeStockTls -and $result.ExitCode -eq 1 -and $result.Error.Trim() -ceq
            'FAIL stock SslCaCerts accepted mismatched server name; stock path is unqualified.'){
            $record.Add('FAIL stock SslCaCerts accepted mismatched server name; stock path is unqualified.')
        }
        $reason='nonzero';throw 'Harness failed.'
    }
    if($AdoptionMigration){
        Assert-MigrationEvidence $AdoptionMigration $result
    }elseif($StagedAcquisition){
        $reason='staged-acquisition'
        Assert-StagedEvidence $result
    }elseif($DeploymentKernel -or $ConfiguredDeployment){
        if($workloadEvidence.Status -cne 'valid'){$reason='diagnostic-invalid';throw 'Workload evidence invalid.'}
        if($workloadEvidence.HasFailure){$reason='diagnostic-failed';throw 'Workload failure record present.'}
    }else{
        foreach($line in (($result.Output+"`n"+$result.Error) -split "`r?`n")){if($line){$record.Add($line)}}
    }
    if($ConfiguredDocument -and (@($workloadEvidence.Records | Where-Object {$_ -ceq 'Diagnostic workload: configured corrective document verified'}).Count -ne 1 -or
        @($workloadEvidence.Records | Where-Object {$_ -ceq 'PASS configured-owned-catalog-cleanup'}).Count -ne 1 -or
        @($workloadEvidence.Records | Where-Object {$_ -cmatch '^PASS configured-[CRBAU][0-9]{2}-'}).Count)){
        $reason='configured-document-evidence';throw 'Configured document correction proof or owned cleanup is incomplete.'
    }
    if($ConfiguredUpdateDiagnostic){
        $reason='focused-update-evidence'
        $updates=@($workloadEvidence.Records | Where-Object {$_ -cmatch '^PASS configured-U[0-9]{2}-'})
        $ids=@($updates | ForEach-Object {$_.Substring(16,3)})
        $expected=@(1..12 | ForEach-Object {'U{0:d2}' -f $_})
        if(($ids -join ' ') -cne ($expected -join ' ') -or
            @($workloadEvidence.Records | Where-Object {$_ -cmatch '^Diagnostic workload: configured retirement FinalWaitRemaining '}).Count -ne 1 -or
            @($workloadEvidence.Records | Where-Object {$_ -ceq 'PASS configured-owned-catalog-cleanup'}).Count -ne 1){
            throw 'Focused UPDATE proof or owned cleanup is incomplete.'
        }
    }
    if($ConfiguredDeployment -and !$AdoptionMigration -and !$ConfiguredUpdateDiagnostic -and !$ConfiguredHistory -and !$ConfiguredDocument -and !$StagedAcquisition){
        $reason='staged-acquisition'
        $record.Add('Stage: staged-acquisition-start')
        $sample=Call 'dotnet' @('publish','tools/Haby.Operator.Composition.Sample','-c','Debug','-p:RestoreLockedMode=true','-o',(Join-Path $private 'composition-sample')) 90
        if($sample.ExitCode -ne 0){$reason='staged-composition-build';throw 'Staged composition sample build failed.'}
        $staged=Call 'dotnet' @('run','--project','tools/Haby.Kubernetes.Qualification','--no-build','--no-restore','-c','Debug','--','https://127.0.0.1:16443',$private,'--staged-acquisition') $stagedHarnessSeconds
        Assert-StagedEvidence $staged
        $record.Add('Stage: staged-acquisition-completed')
    }
    if($ConfiguredDeployment -and !$AdoptionMigration -and !$ConfiguredUpdateDiagnostic -and !$ConfiguredHistory -and !$ConfiguredDocument -and !$StagedAcquisition){
        $firstFailedMode=$null
        foreach($mode in @('direct','previous')){
            $reason="migration-$mode"
            $record.Add("Stage: migration-$mode-start")
            $migrationSeconds=if($mode -ceq 'previous'){$previousMigrationHarnessSeconds}else{240}
            $migration=Call 'dotnet' @('run','--project','tools/Haby.Kubernetes.Qualification','--no-build','--no-restore','-c','Debug','--',
                'https://127.0.0.1:16443',$private,("--mixed-adoption-"+$mode)) $migrationSeconds
            try {
                Assert-MigrationEvidence $mode $migration
                $record.Add("Stage: migration-$mode-completed")
            } catch {
                $record.Add("Stage: migration-$mode-failed")
                if(!$firstFailedMode){$firstFailedMode=$mode}
                # Continue only after a normal child exit and positive catalog cleanup.
                # A peer stop, timed-out child or missing catalog cleanup still stops the launcher.
                if($mode -ceq 'previous' -or $migration.ExitCode -isnot [int] -or $migration.ExitCode -notin 0,1 -or
                    "PASS migration-$mode-owned-catalog-cleanup" -cnotin $record){break}
            }
        }
        if($firstFailedMode){
            $reason="migration-$firstFailedMode"
            throw 'Configured migration proof incomplete.'
        }
    }
    $record.Add('Harness: PASS')
} catch {
    $failed=$true
    if($stage -ceq 'build'){
        if(!$buildExitRecorded){$record.Add('Build exit code: unavailable')}
        $record.Add('Build: FAIL')
    }
    if($stage -ceq 'harness'){
        if(!$harnessExitRecorded){$record.Add('Harness exit code: unavailable')}
        $record.Add('Harness: FAIL')
    }
    # Freeze the primary copy diagnostic before cleanup can issue its own runtime calls.
    if($stage -ceq 'copy' -and $copyOperation){
        $record.Add('Copy failure: operation='+$copyOperation)
        if($copyNativeExit -is [int]){$record.Add('Copy native exit: '+$copyNativeExit.ToString([Globalization.CultureInfo]::InvariantCulture))}
    }
    $diagnostic=Get-QualificationProcessDiagnostic $_.Exception
    if($diagnostic.Kind -cne 'unknown'){$record.Add('Diagnostic process: '+$diagnostic.Kind+'; elapsed-ms='+$diagnostic.ElapsedMilliseconds)}
    else{$record.Add('Diagnostic process: unknown')}
    if($stage -eq 'readiness'){
        $record.Add('Readiness elapsed milliseconds: '+$timer.ElapsedMilliseconds)
        $record.Add('Readiness failure: predicate='+$readinessPredicate)
        if($readinessPredicate -ceq 'api-ready-command'){
            $record.Add('Readiness API probe: '+(Get-QualificationApiReadyFailure $probe $diagnostic.Kind))
        }
        if($_.Exception -is [TimeoutException]){$reason=if($timer.Elapsed.TotalSeconds -ge $ReadinessTimeoutSeconds){'deadline'}else{'child-deadline'}}
    }
    $record.Add('Failure: stage='+$stage+'; reason='+$reason+'; category='+$_.Exception.GetType().Name)
}
finally {
    if($DurableActions){
        $journal=if($privateOwned){Read-QualificationJournal $private}else{[pscustomobject]@{Status='not-owned';Records=@()}}
        foreach($line in @(Format-QualificationJournal $journal)){$record.Add($line)}
        if($journal.Status -cne 'valid'){$failed=$true}
    }
    # Each cleanup stage is independent. No evidence/daemon failure suppresses private cleanup.
    if($launchAttempted){
        try {
            $inspection=Call $Runtime @('inspect',$run)
            if($inspection.ExitCode -ne 0){
                # A successful bounded full inventory distinguishes absence from an inaccessible daemon.
                $ids=(RuntimeCall @($listCommand,'--all','--quiet','--filter',"name=$run")).Trim()
                if($ids){throw 'Partial container inaccessible.'}
                $record.Add('Run-owned container absent after attempted launch.')
            } else {
                $object=($inspection.Output | ConvertFrom-Json)[0]
                if($object.Config.Labels.'haby.qualification' -ne $run -or !$object.Id){throw 'Container ownership mismatch.'}
                $id=$object.Id
                $volumes=@($object.Mounts | Where-Object Type -eq 'volume' | ForEach-Object Name)
                # No mount/volume arguments are supplied at creation; these are image-created anonymous volumes.
                if(@($object.Mounts | Where-Object Type -ne 'volume').Count){throw 'Unexpected mount type; cleanup refused.'}
                try { RuntimeCall @('stop',$id) | Out-Null } catch { $failed=$true; $record.Add('Container stop: FAIL') }
                RuntimeCall @('remove','--force','--volumes',$id) | Out-Null
                $remaining=(RuntimeCall @($listCommand,'--all','--quiet','--filter',"id=$id")).Trim()
                if($remaining){throw 'Container remains.'}
                foreach($volume in $volumes){
                    $present=(RuntimeCall @('volume','list','--quiet','--filter',"name=$volume")) -split "`r?`n" | Where-Object {$_ -eq $volume}
                    if($present){throw 'Owned anonymous volume remains.'}
                }
                $record.Add("Run-owned container and $($volumes.Count) anonymous volumes absent.")
            }
        } catch { $failed=$true; $record.Add('Container/storage cleanup: FAIL; category='+$_.Exception.GetType().Name) }
    }
    if($privateOwned){
        try {
            if([IO.Path]::GetDirectoryName($private) -ne $tempRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) -or (Split-Path $private -Leaf) -ne $run){throw 'Private cleanup ownership mismatch.'}
            Remove-Item -LiteralPath $private -Recurse -Force
            if(Test-Path -LiteralPath $private){throw 'Private directory remains.'}
            $record.Add('Run-owned private directory removed.')
        } catch { $failed=$true; $record.Add('Private cleanup: FAIL') }
    }
    Save-Evidence
    $record | ForEach-Object {Write-Output $_}
}
if($failed){throw 'Qualification failed; inspect sanitized stage outcomes.'}
