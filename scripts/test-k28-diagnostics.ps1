$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'kubernetes-qualification-diagnostics.ps1')
$snapshot = 'Q243 kernel k28 Uncertain dispatch-uncertain Confirmed observation-confirmed 2 1 1 2 0 0 true true'
$unknown = 'Q243 kernel k28 unknown unknown unknown unknown u u u u u u false false'
$longest = 'Q243 kernel k28 ObservationUnavailable observation-unavailable ObservationUnavailable observation-unavailable u u u u u u false false'
foreach ($line in @($snapshot, $unknown, $longest)) {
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
    ($snapshot + "`n" + $snapshot),
    ('Q243 kernel k28 ' + ('x' * 161)))
foreach ($line in $bad) {
    $parsed = Read-QualificationWorkloadEvidence kernel ("Q243 kernel entry start`n" + $line) ''
    if ($parsed.Status -cne 'invalid' -or @($parsed.Records).Count) { throw 'Hostile, duplicate or unbounded K28 snapshot was retained.' }
}
$wrongMode = Read-QualificationWorkloadEvidence configured ("Q243 configured entry start`n" + $snapshot.Replace('kernel', 'configured')) ''
if ($wrongMode.Status -cne 'invalid' -or @($wrongMode.Records).Count) { throw 'K28 snapshot admitted outside the kernel channel.' }
'PASS fixed K28 snapshot: sanitized failure retention, unknown fallback, privacy, duplicate/mode/count/length rejection.'
