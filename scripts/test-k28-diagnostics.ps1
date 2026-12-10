$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'kubernetes-qualification-diagnostics.ps1')
$snapshot = 'Q243 kernel k28 Uncertain dispatch-uncertain Confirmed observation-confirmed 2 1 1 2 0 0 true true'
$unknown = 'Q243 kernel k28 unknown unknown unknown unknown u u u u u u false false'
$longest = 'Q243 kernel k28 ObservationUnavailable observation-unavailable ObservationUnavailable observation-unavailable u u u u u u false false'
$withStatus = @('S400','S401','S403','S404','S409','S422','unknown') | ForEach-Object { "$snapshot Reject $_ unknown" }
$withShape = @('rv-test','invalid-patch','invalid-other','other-422') | ForEach-Object { "$snapshot Reject S422 $_" }
foreach ($line in (@($snapshot, $unknown, $longest, "$longest Reject unknown unknown") + $withStatus + $withShape)) {
    $parsed = Read-QualificationWorkloadEvidence kernel ("Q243 kernel entry start`n" + $line + "`nQ243 kernel K28 failed") 'private-error-sentinel'
    if ($parsed.Status -cne 'valid' -or ('Diagnostic workload: ' + $line.Substring(5)) -cnotin $parsed.Records -or -not $parsed.HasFailure) { throw 'Fixed K28 snapshot did not survive sanitized failure export.' }
    if (($parsed.Records -join "`n").Contains('private-error-sentinel')) { throw 'K28 snapshot retained private error output.' }
}
$bad = @(
    $snapshot.Replace('Uncertain', 'private-outcome'),
    $snapshot.Replace('dispatch-uncertain', 'password=private'),
    $snapshot.Replace('observation-confirmed', 'https://private.invalid'),
    $snapshot.Replace('observation-confirmed', '403'),
    $snapshot.Replace(' 2 1 1 2 0 0 ', ' -1 1 1 2 0 0 '),
    $snapshot.Replace(' 2 1 1 2 0 0 ', ' 4 1 1 2 0 0 '),
    $snapshot.Replace(' 2 1 1 2 0 0 ', ' 02 1 1 2 0 0 '),
    $snapshot.Replace(' true true', ' True true'),
    $snapshot.Replace(' true true', ' true raw-uid'),
    ($snapshot + ' private-tail'),
    ($snapshot + ' Reject 422 unknown'),
    ($snapshot + ' Reject S500 unknown'),
    ($snapshot + ' Reject s422 unknown'),
    ($snapshot + ' Reject S409 rv-test'),
    ($snapshot + ' Reject S422 protected-reason'),
    ($snapshot + ' Reject S422 unknown protected-message'),
    ($snapshot.Replace(' 2 1 1 2 0 0 ', ' 2 1 0 2 0 0 ') + ' Reject S422 unknown'),
    ($snapshot.Replace(' 2 1 1 2 0 0 ', ' 2 1 u 2 0 0 ') + ' Reject S422 unknown'),
    ("$snapshot Reject S422 unknown" + "`n$snapshot"),
    ($snapshot + "`n" + $snapshot),
    ('Q243 kernel k28 ' + ('x' * 161)))
foreach ($line in $bad) {
    $parsed = Read-QualificationWorkloadEvidence kernel ("Q243 kernel entry start`n" + $line) ''
    if ($parsed.Status -cne 'invalid' -or @($parsed.Records).Count) { throw 'Hostile, duplicate or unbounded K28 snapshot was retained.' }
}
$wrongMode = Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n" + $snapshot.Replace('kernel', 'configured')) ''
if ($wrongMode.Status -cne 'invalid' -or @($wrongMode.Records).Count) { throw 'K28 snapshot admitted outside the kernel channel.' }
$full = ("Q243 kernel entry start`n" * 255) + "$snapshot Reject S422 unknown"
if ((Read-QualificationWorkloadEvidence kernel $full '').Status -cne 'valid' -or
    (Read-QualificationWorkloadEvidence kernel ($full + "`nQ243 kernel entry start") '').Status -cne 'oversized') {
    throw 'K28 snapshot record cap changed.'
}
'PASS fixed K28 snapshot: sanitized failure retention, closed last rejected status and response shape, privacy, duplicate/mode/count/length rejection and unchanged record cap.'

$k04Head = "Q243 kernel entry start`nQ243 kernel result Conflict api-conflict 1`n"
$k04Tail = "`nQ243 kernel K04 failed"
$k04 = 'Q243 kernel k04 Reject S409 unknown'
foreach ($valid in @($k04, $k04.Replace('S409 unknown', 'S422 invalid-patch'))) {
    $observed = Read-QualificationWorkloadEvidence kernel ($k04Head + $valid + $k04Tail) ''
    if ($observed.Status -cne 'valid' -or !$observed.HasFailure -or
        $observed.Records -cnotcontains $valid.Replace('Q243', 'Diagnostic workload:')) {
        throw 'Expected K04 rejection was not retained.'
    }
}
foreach ($invalid in @(
    ($k04Head + $k04.Replace('unknown', 'rv-test') + $k04Tail),
    ($k04Head + $k04.Replace('unknown', 'invalid-patch') + $k04Tail),
    ($k04Head + $k04.Replace('S409', 'S500') + $k04Tail),
    ($k04Head + $k04.Replace('unknown', 'private-sentinel') + $k04Tail),
    ($k04Head + $k04 + $k04Tail.Replace('K04', 'K05')),
    ($k04Head + $k04 + "`n" + $k04 + $k04Tail),
    ("Q243 kernel entry start`n" + $k04 + $k04Tail))) {
    $observed = Read-QualificationWorkloadEvidence kernel $invalid ''
    if ($observed.Status -cne 'invalid' -or @($observed.Records).Count) {
        throw 'Unbound or invalid K04 rejection was retained.'
    }
}
'PASS fixed K04 rejection status and failure binding.'
