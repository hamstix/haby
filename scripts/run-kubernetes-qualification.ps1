param(
    [ValidateSet('wslc','docker')][string]$Runtime='wslc',
    [string]$EvidencePath='',
    [string]$EvidenceId=([Guid]::NewGuid().ToString('N')),
    [switch]$ProbeStockTls,
    [switch]$DeploymentKernel,
    [switch]$DurableActions,
    [switch]$ConfiguredDeployment,
    [ValidateSet('direct')][string]$AdoptionMigration,
    [switch]$ConfiguredUpdateDiagnostic,
    [switch]$ConfiguredHistory,
    [switch]$ConfiguredDocument,
    [switch]$StagedAcquisition,
    [ValidateRange(1,120)][int]$CommandTimeoutSeconds=20,
    [ValidateRange(1,300)][int]$ReadinessTimeoutSeconds=120,
    [scriptblock]$CommandRunner
)
$ErrorActionPreference='Stop'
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
    $timingPattern='^(Boundary|Preflight|Recipients|Origin|RequestLock|OwnerLock|Write|Commit) ([0-9]{1,6} ){10}[0-9]{1,5} [0-3] (CommitUnknown|NoAmbiguousCommit)( [0-9]{1,6}){6} (NotEntered|Entered|Prepare|Execute|ProviderAwait|ProviderUnwound|BindingRead) (Inspection|Recovery|Documents|Identity|Publication|Deployment) (Cancelled|Stopped|Unavailable|UnsupportedShape|NotFound)( [0-9]{1,6}){6} (None|CallerAndLinked|LinkedOnly|CallerOnly|Unknown)$'
    $frontier='None RequireSelect|RequireSelect Accept|Accept Handler|Handler Confirmation|(?:RequireSelect|Accept|Handler|Confirmation) None'
    $timingPattern=$timingPattern.TrimEnd('$')+"(?: Frontier (?:$frontier))?$"
    if($line.Length -gt 320 -or $line -cnotmatch $timingPattern){return}
    $timingFields=$line -csplit ' '
    if($timingFields.Count -eq 33 -and $timingFields[21] -cne 'Deployment'){return}
    $validTiming=@($timingFields[1..10 + 14..19] | Where-Object { [int]$_ -gt 360000 }).Count -eq 0 -and
        [int]$timingFields[11] -le 65535 -and
        [int]$timingFields[19] -le [int]$timingFields[18] -and
        [int]$timingFields[23] -le 511 -and [int]$timingFields[24] -le 511 -and
        [int]$timingFields[25] -le 63 -and [int]$timingFields[26] -le 63 -and
        ([int]$timingFields[24] -band (-bnot [int]$timingFields[23])) -eq 0 -and
        ([int]$timingFields[26] -band (-bnot [int]$timingFields[25])) -eq 0 -and
        [int]$timingFields[27] -le 360000 -and [int]$timingFields[28] -le [int]$timingFields[27] -and
        (($timingFields[22] -ceq 'Cancelled') -eq ($timingFields[29] -cne 'None'))
    if($validTiming){return $timingFields}
}

function Assert-ReplacementEvidence($result) {
    $expected=@(
        'Q459 fresh startup settings mounts and both routes verified'
        'Q459 replacement committed exact scoped approval'
        'Q459 interrupted after deletion and resumed without duplicate writes'
        'Q459 replacement startup settings mounts and both routes verified'
        'Q459 Deployment changed Services and storage retained'
        'Q459 namespaces claims and volumes absent'
        'Q459 owned catalog cleanup verified'
    )
    if($result.Output -isnot [string] -or [Text.Encoding]::UTF8.GetByteCount($result.Output) -gt 1048576){
        throw 'Replacement evidence unavailable.'
    }
    $lines=@($result.Output -split "\r?\n" | Where-Object { $_ -clike 'Q459*' })
    if($result.ExitCode -isnot [int] -or $result.ExitCode -ne 0 -or ($lines -join "`n") -cne ($expected -join "`n")){
        $phase=@($lines -cmatch '^Q459 failure (Fresh|Replacement) (Setup|Seed|Baseline|Plan|Commit|Execute|Recover|Delete|Resume|Submit|Replay|Journal|Startup|Wait|Delivery|Mounts|Headless|ClusterIP|Cleanup) (Cancelled|Rpc|Api|Transport|Proof|Other)$')
        if($phase.Count -eq 1){$record.Add($phase[0])}
        throw 'Replacement qualification incomplete.'
    }
    foreach($line in $expected){$record.Add($line)}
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
        $category=if($fields.Count -in @(30,33)){
            switch -CaseSensitive ($fields[22]){
                'Cancelled' {'SubmitCanceled'}
                'Unavailable' {'SubmitUnavailable'}
                'Stopped' {'SubmitStopped'}
                'UnsupportedShape' {'SubmitUnsupported'}
            }
        }
        if($stage -and $category -and $fields[21] -ceq $stage -and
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
    $expected='PASS mixed direct target adoption, old-to-new rollout, same Deployment UID, authorized delivery and persisted Applied'
    $exit=if($Result.ExitCode -is [int] -and $Result.ExitCode -ge 0 -and $Result.ExitCode -le 255){$Result.ExitCode}else{'unavailable'}
    $record.Add("Migration ${Mode} exit: $exit")
    if($Result.Output -isnot [string] -or [Text.Encoding]::UTF8.GetByteCount($Result.Output) -gt 1048576){
        $record.Add("Migration ${Mode} evidence: unavailable")
        throw 'Migration evidence unavailable or oversized.'
    }
    $lines=@($Result.Output -split "`r?`n")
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
    $steps=@('initial','continuation')
    foreach($step in $steps){
        $prefix="Q331 migration submit $step "
        $submissions=@($lines | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) })
        if($submissions.Count -eq 1 -and $submissions[0] -cmatch ("^$prefix(submitted|stopped|cancelled|unavailable|unsupportedShape|notFound|no-reply|other) (Inspection|Recovery|Documents|Identity|Publication|Deployment|none|other) (cancelled|input-unavailable|storage-unavailable|resources-not-ready|submission-proof-unavailable|configuration-incomplete|adoption-baseline-refused|adoption-proof-unavailable|adoption-api-unavailable|resource-reuse-conflict|resource-reuse-connectivity|resource-reuse-unavailable|rpc-cancelled|rpc-deadline|rpc-failed|caller-cancelled|none|other)$")){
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
    $oldPods=@($lines | Where-Object { $_.StartsWith('Q331 migration pod old ', [StringComparison]::Ordinal) })
    if($oldPods.Count -eq 1 -and $oldPods[0] -cmatch '^Q331 migration pod old (Unknown|Absent|Unscheduled|UnscheduledCpu|UnscheduledMemory|UnscheduledCpuMemory|Waiting|WaitingCreating|WaitingInitializing|WaitingConfiguration|WaitingStartError|WaitingCrashLoop(?:Oom|Signal|ExitZero|ExitOne|ExitOther)?|ImagePull|RunningUnready|Ready|Exited|Terminating)$'){
        $record.Add($oldPods[0].Replace('Q331 migration pod old ', "Migration $Mode pod old ", [StringComparison]::Ordinal))
    }elseif($oldPods.Count -gt 0){$record.Add("Migration $Mode pod old: invalid")}
    $waitSteps=@('initial')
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
            if($exit -cne 0 -and $results[0] -ceq 'Q331 migration wait initial return observed Complete 0 0 0 match Conflict owned-state-conflict'){
                $later=@($lines | Where-Object { $_.StartsWith('Q331 migration later ', [StringComparison]::Ordinal) })
                if($later.Count -eq 1 -and $later[0] -cmatch '^Q331 migration later ((Identity|Generation|Marker|Ownership|Projection|Unknown) Unknown|(Stable|Changed) (Unknown|Absent|Unscheduled|UnscheduledCpu|UnscheduledMemory|UnscheduledCpuMemory|Waiting|WaitingCreating|WaitingInitializing|WaitingConfiguration|WaitingStartError|WaitingCrashLoop(?:Oom|Signal|ExitZero|ExitOne|ExitOther)?|ImagePull|RunningUnready|Ready|Exited|Terminating))$'){
                    $record.Add($later[0].Replace('Q331 migration later ', "Migration $Mode later ", [StringComparison]::Ordinal))
                }
            }
        }else{
            $status=if($results.Count -eq 0){'missing'}elseif($results.Count -gt 1){'repeated'}else{'invalid'}
            $record.Add("Migration $Mode wait ${step}: $status")
        }
    }
    $boundaries=@('delivery-start','delivery-complete','terminal-checks-complete','composition-stopped')
    $expectedBoundaries=@($boundaries | ForEach-Object { "Q331 migration boundary $_" })
    $observedBoundaries=@($lines | Where-Object { $_ -cin $expectedBoundaries })
    foreach($boundary in $boundaries){
        $count=@($observedBoundaries | Where-Object { $_ -ceq "Q331 migration boundary $boundary" }).Count
        if($count -eq 1){$record.Add("Migration $Mode boundary $boundary")}
        elseif($count -gt 1){$record.Add("Migration $Mode boundary ${boundary}: repeated")}
    }
    if($exit -cne 0){throw 'Scoped migration harness failed.'}
    if(!$complete -or ($observedBoundaries -join ',') -cne ($expectedBoundaries -join ',') -or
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
    $timer=[Diagnostics.Stopwatch]::StartNew(); $ready=$false; $readinessPredicate='not-started'; $containerStateObserved=$false
    while($timer.Elapsed.TotalSeconds -lt $ReadinessTimeoutSeconds){
        $remaining=[Math]::Max(1,[int][Math]::Ceiling($ReadinessTimeoutSeconds-$timer.Elapsed.TotalSeconds))
        $record.Add('Stage: readiness-probe')
        $readinessPredicate='api-ready-command'
        $probe=$null
        $probe=Call $Runtime @('exec',$run,'/bin/kubectl','--kubeconfig','/etc/rancher/k3s/k3s.yaml','--request-timeout=3s','get','--raw=/readyz') ([Math]::Min($CommandTimeoutSeconds,$remaining))
        if($Runtime -ceq 'docker' -and !$containerStateObserved -and (Get-QualificationApiReadyFailure $probe 'unknown') -ceq 'container-unavailable'){
            $containerStateObserved=$true; $containerState='unavailable'
            # Reserve the existing five-second owned process termination/output drain allowance.
            $inspectSeconds=[Math]::Min($CommandTimeoutSeconds,[int][Math]::Floor($ReadinessTimeoutSeconds-$timer.Elapsed.TotalSeconds-5))
            if($inspectSeconds -ge 1){
                try{
                    $format='[{{json .Name}},{{json .Id}},{{json (index .Config.Labels "haby.qualification")}},{{json .State.Status}}]'
                    $inspection=Call $Runtime @('inspect','--format',$format,$run) $inspectSeconds
                    $containerState=Get-QualificationReadinessContainerState $inspection $run
                }catch{$containerState='unavailable'}
            }
            $record.Add('Readiness container state: '+$containerState)
        }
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
    $record.Add('Stage: copy-complete')
    $stage='harness'; $record.Add('Stage: harness-start')
    [string[]]$probeArgs=if($ProbeStockTls){@('--probe-stock-tls')}elseif($DeploymentKernel){@('--deployment-kernel')}elseif($DurableActions){@('--durable-actions')}elseif($AdoptionMigration){@('--mixed-adoption-'+$AdoptionMigration)}elseif($StagedAcquisition){@('--staged-acquisition')}elseif($ConfiguredHistory){@('--configured-history')}elseif($ConfiguredDocument){@('--configured-document')}elseif($ConfiguredUpdateDiagnostic){@('--configured-update-diagnostic')}elseif($ConfiguredDeployment){@('--configured-deployment')}else{@()}
    $record.Add('Harness command elapsed origin: before-process-start-through-output-drain; prebuilt-output')
    $harnessSeconds=if($StagedAcquisition){$stagedHarnessSeconds}elseif($ConfiguredDocument){365}elseif($ConfiguredDeployment){240}else{180}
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
        if($ProbeStockTls -and $result.ExitCode -eq 1 -and $result.Output -is [string] -and
            $result.Output.Length -eq 0 -and $result.Error.TrimEnd("`r","`n") -ceq
            'EXPECTED stock SslCaCerts rejected mismatched server name after trusted request.'){
            $record.Add('EXPECTED stock SslCaCerts rejected mismatched server name after trusted request.')
        }
        if(!$ProbeStockTls -and !$DeploymentKernel -and !$DurableActions -and !$ConfiguredDeployment -and
            $result.Output -is [string] -and [Text.Encoding]::UTF8.GetByteCount($result.Output) -le 1048576){
            # Only exact completed boundaries from the plain rehearsal. Never copy child output.
            $observed=[Collections.Generic.HashSet[string]]::new([string[]]($result.Output -split '\r?\n'),[StringComparer]::Ordinal)
            $boundaries=[ordered]@{
                'PASS F bearer authenticated identity'='bearer'
                'PASS F invalid bearer: HTTP 401'='invalid-bearer'
                'PASS provider-P01-exact-bearer-identity'='provider-P01'
                'PASS provider-P02-bearer-access-only-fixture-TLS'='provider-P02'
                'PASS provider-P03-exact-mtls-identity'='provider-P03'
                'PASS provider-P04-mtls-access-only-fixture-TLS'='provider-P04'
                'PASS provider-P05-invalid-bearer'='provider-P05'
                'PASS provider-P06-untrusted-server'='provider-P06'
                'PASS provider-P07-mismatched-client-key'='provider-P07'
                'PASS provider-P08-unavailable-endpoint'='provider-P08'
                'PASS provider-P09-caller-cancellation'='provider-P09'
                'PASS provider-P10-production-revocation-fails-closed'='provider-P10'
                'API completed adoption-target'='adoption-target'
                'API completed adoption-deployment'='adoption-deployment'
                'API completed adoption-service'='adoption-service'
                'API completed adoption-ingress'='adoption-ingress'
                'API completed adoption-observation'='adoption-observation'
                'API completed adoption-replay'='adoption-replay'
                'PASS adoption real API defaulting, exact identities and read-only replay'='adoption-defaulting'
                'PASS adoption metadata-only takeover, lost response observation, dependencies and same-UID target'='takeover'
                'PASS named network exact selector proof and competing scaled-zero refusal'='named-selector'
                'PASS named network mixed acquisition and exact assigned IP headless identity and route'='named-acquired'
                'PASS named network conditional update and adopted Service retirement retain Deployment template'='named-updated'
                'PASS D bound identity'='bound-identity'
                'PASS cleanup ownership'='cleanup-owner'
                'PASS namespace absence observed after UID DELETE'='namespace-absent'
            }
            foreach($key in $boundaries.Keys){
                if($observed.Contains($key)){$record.Add('Diagnostic rehearsal: '+$boundaries[$key])}
                if($key.StartsWith('PASS provider-') -and $observed.Contains('FAIL '+$key.Substring(5))){
                    $record.Add('Diagnostic rehearsal: '+$boundaries[$key]+'-refused')
                }
            }
            $categories=@('transport','cancelled','invalid-data','invalid-operation','other','http other',
                'http 400','http 401','http 403','http 404','http 409','http 410','http 422','http 429','http 500','http 502','http 503','http 504')
            $failure=@($categories | Where-Object {$observed.Contains('API failure '+$_)})
            if($failure.Count -eq 1){
                $record.Add('Diagnostic API failure: '+$failure[0])
            }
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
            $record.IndexOf($updates[-1]) -ge $record.IndexOf('PASS configured-owned-catalog-cleanup') -or
            @($workloadEvidence.Records | Where-Object {$_ -cmatch '^Diagnostic workload: configured retirement FinalWaitRemaining '}).Count -ne 1 -or
            @($workloadEvidence.Records | Where-Object {$_ -ceq 'PASS configured-owned-catalog-cleanup'}).Count -ne 1){
            throw 'Focused UPDATE proof or owned cleanup is incomplete.'
        }
        $reason='settings-acceptance'
        $settings=Call 'dotnet' @('run','--project','tools/Haby.Kubernetes.Qualification','--no-build','--no-restore','-c','Debug','--','https://127.0.0.1:16443',$private,'--update-settings') 240
        Assert-SettingsEvidence $settings $record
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
        $reason='migration-direct'
        $record.Add('Stage: migration-direct-start')
        $migration=Call 'dotnet' @('run','--project','tools/Haby.Kubernetes.Qualification','--no-build','--no-restore','-c','Debug','--',
            'https://127.0.0.1:16443',$private,'--mixed-adoption-direct') 240
        try {
            Assert-MigrationEvidence 'direct' $migration
            $record.Add('Stage: migration-direct-completed')
        } catch {
            $record.Add('Stage: migration-direct-failed')
            throw
        }
    }
    if($StagedAcquisition){
        $reason='staged-replacement'
        $replacement=Call 'dotnet' @('run','--project','tools/Haby.Kubernetes.Qualification','--no-build','--no-restore','-c','Debug','--',
            'https://127.0.0.1:16443',$private,'--staged-replacement') 240
        Assert-ReplacementEvidence $replacement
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
