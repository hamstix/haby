$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/test-suite-plan.ps1"
function Refuses([scriptblock]$Action) { $refused=$false; try { & $Action | Out-Null } catch { $refused=$true }; if (-not $refused) { throw 'Invalid union accepted.' } }
$plan = Get-Content "$PSScriptRoot/../tests/Haby.PostgreSql.IntegrationTests/suite-gate-map.json" -Raw | ConvertFrom-Json
# Fixed regression identities from the observed #337 fast inventory; no theory values retained.
$issue337 = @(
    'Haby.Kubernetes.Tests.KernelAcceptedLossTests.Accepted_patch_loss_preserves_positive_RV_rejections_and_recovers_readonly#b0135df83aa68998e4edfe73f1de0ab59faba0e8ea1327e575e4b821005cc91e',
    'Haby.Kubernetes.Tests.KernelAcceptedLossTests.Accepted_patch_loss_preserves_positive_RV_rejections_and_recovers_readonly#dc92605f244ded69a075bb26fe31fa9e3c4ca1098e58057fa6779b72f5150ddf',
    'Haby.Kubernetes.Tests.KernelAcceptedLossTests.Accepted_patch_loss_preserves_positive_RV_rejections_and_recovers_readonly#fbaba2bfc9fcf2dee7d383201b85fb378c00e7436da62c08641daf05d3ec5d7c',
    'Haby.Kubernetes.Tests.KernelAcceptedLossTests.Nonaccepted_patch_preserves_outcome_and_does_not_invent_response_evidence#19805fc6c34f2747df1574446b8fad12594f1f52c028f42d877d25988b307d63',
    'Haby.Kubernetes.Tests.KernelAcceptedLossTests.Nonaccepted_patch_preserves_outcome_and_does_not_invent_response_evidence#54d7603a2f2c40415659cd4380c9a6e42340fb839e6eb3c5756bee41f84d6ae1',
    'Haby.Kubernetes.Tests.KernelK28DiagnosticTests.Longest_categories_and_unknown_counts_stay_inside_existing_channel_bound#a4fd3f2d5a982fcd3022d02951bceab1e90d9fef284bf15b5d54d1e1e72aac08',
    'Haby.Kubernetes.Tests.KernelK28DiagnosticTests.Snapshot_has_one_fixed_line_of_closed_categories_counts_and_matches#f0822b9e1e136d0099d96f8366484846361f45caa76fd5c8bbb0a2b3c7f91c11',
    'Haby.Kubernetes.Tests.KernelK28DiagnosticTests.Unknown_enums_and_out_of_bound_counts_have_closed_fallbacks#270af60fca294e8cb91a41825875526ba3c095b49707ce6fcf1e6db615a38b9d',
    'Haby.Kubernetes.Tests.KernelK28DiagnosticTests.Unknown_or_private_code_text_is_never_retained#0388aef27cce989342d040fe84934ba2e1952f500c528565241e6b89c246c760',
    'Haby.Kubernetes.Tests.KernelK28DiagnosticTests.Unknown_or_private_code_text_is_never_retained#45b54070296728aecf5f247cc89b83f88fa1fd93c42acee9fd20b5d9dba3b20d',
    'Haby.Kubernetes.Tests.KernelK28DiagnosticTests.Unknown_or_private_code_text_is_never_retained#79bb7a497ad144adf53f9605cd76d2a68cf66c2a561b37afe512e493e2add74f',
    'Haby.Kubernetes.Tests.KernelK28DiagnosticTests.Unknown_or_private_code_text_is_never_retained#a0b04a8e5d224a6b74df60936114a680d26271f3f48374cfa5e225b2629ec8c4',
    'Haby.Kubernetes.Tests.KernelK28DiagnosticTests.Unknown_or_private_code_text_is_never_retained#b5e6c607453e3b4adbb9d4ba8b74fa3f1aa284f49f2ed2ca645e178ba3f78f19',
    'Haby.Kubernetes.Tests.KernelK28DiagnosticTests.Unknown_or_private_code_text_is_never_retained#edf1a4c8d96e009f85983487d21d44f552fc022aeb1517cd34027d426a8e41ca')
$fast = @($plan.entries | Where-Object { $_.gate -ceq 'validate' -and $_.suite -ceq 'fast' })
foreach ($key in $issue337) {
    $matched = @($fast | Where-Object { ($_.method + '#' + $_.case) -ceq $key })
    if ($matched.Count -ne 1 -or $matched[0].trigger -cne 'every-change') { throw 'Required #337 fast regression identity is missing, duplicated or misclassified.' }
}
if ($plan.currentFast -ne $fast.Count) { throw 'Fast inventory metadata does not match registered cases.' }
$planPath = Join-Path $PSScriptRoot '../tests/Haby.PostgreSql.IntegrationTests/suite-gate-map.json'
Assert-HabyGatePlan $fast $planPath validate @('fast')
function Refuses-Inventory([object[]]$Actual, [string]$Message) {
    try { Assert-HabyGatePlan $Actual $planPath validate @('fast') }
    catch { if ($_.Exception.Message -ceq $Message) { return }; throw 'Unexpected inventory rejection category.' }
    throw 'Invalid fast inventory accepted.'
}
Refuses-Inventory @($fast | Select-Object -Skip 1) 'Suite inventory count mismatch.'
Refuses-Inventory @($fast + $fast[0]) 'Suite inventory count mismatch.'
$unknown = [pscustomobject]@{ method = 'Haby.Unknown.Unregistered_case'; case = $fast[0].case; outcome = 'Passed' }
Refuses-Inventory @(@($unknown) + @($fast | Select-Object -Skip 1)) 'Suite identity/parameter multiplicity mismatch.'
'Fast inventory controls passed: fixed #337 identities, metadata count, exact acceptance and missing/duplicate/unknown refusal.'
$rows = @($plan.entries | Where-Object gate -CEQ 'postgresql-integration')
$smoke = @($rows | Where-Object { $_.case -cin @('47a4427250a45570b86cc662504bee1709141be4c30be469aaafb3333f96a90f','4d3138b78192e0daf927d9bfac70b8669e7960c53f66fea13e7544293b6b9b4d') })
$path = Join-Path ([IO.Path]::GetTempPath()) ('haby-union-' + [Guid]::NewGuid().ToString('N') + '.json')
try {
    @{version=1;scope='targeted';cases=$smoke} | ConvertTo-Json -Depth 7 | Set-Content $path
    $result = Get-HabyFocusedPostgreSqlSelection $rows '' '' $path
    if ($result.cases.Count -ne 2) { throw 'Smoke union changed.' }
    Refuses { Get-HabyFocusedPostgreSqlSelection $rows 'Other' '' $path }
    @{version=1;scope='targeted';cases=@($smoke[0])} | ConvertTo-Json -Depth 7 | Set-Content $path
    Refuses { Get-HabyFocusedPostgreSqlSelection $rows '' '' $path }
    @{version=1;scope='targeted';cases=@($smoke + $smoke[0])} | ConvertTo-Json -Depth 7 | Set-Content $path
    Refuses { Get-HabyFocusedPostgreSqlSelection $rows '' '' $path }
    $infrastructure = @($rows | Where-Object suite -CEQ 'infrastructure-qualification')
    @{version=1;scope='targeted';cases=@($smoke + $infrastructure)} | ConvertTo-Json -Depth 7 | Set-Content $path
    Refuses { Get-HabyFocusedPostgreSqlSelection $rows '' '' $path }
    $theory = @($rows | Group-Object method | Where-Object Count -GT 1)[0].Group
    @{version=1;scope='targeted';cases=@($smoke + $theory[0])} | ConvertTo-Json -Depth 7 | Set-Content $path
    Refuses { Get-HabyFocusedPostgreSqlSelection $rows '' '' $path }
    @{version=1;scope='targeted';source=('0'*40);tree=('1'*40);cases=$smoke} | ConvertTo-Json -Depth 7 | Set-Content $path
    Refuses { & "$PSScriptRoot/test-postgresql-measured.ps1" -Docker -SelectionPath $path -ResultsDirectory (Join-Path ([IO.Path]::GetTempPath()) 'haby-stale-union-never-created') }
} finally { Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue }
'Current union controls passed: two smoke facts, duplicate/missing refusal, full theory multiplicity, stale pre-runtime source refusal.'
