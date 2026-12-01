# PostgreSQL scheduling and exact qualification (#297 / #337)

## Current December 1 policy and #337 transition

[#337](https://github.com/hamstix/haby/issues/337) supersedes #297's per-PR
PostgreSQL requirement. Individual-PR Build and installed Merge never execute or
require the PostgreSQL integration job, including smoke/targeted or shared, mixed,
sensitive and unknown-change full fallback. The Build caller declares `purpose`:
`merge` (default), `nightly`, `block` or `release`. Only the latter three, with an
immutable candidate and outside pull_request, admit the full PostgreSQL job.
There is no selection input on hosted Build/Merge; local selectors remain optional
diagnostic tools. Invalid candidate/classification still fails admission.

Merge keeps fast/native/API/workload job identities and complete non-PostgreSQL
artifact inventories. Its report says `merge-non-postgresql`,
`postgresqlScope: not-run-by-policy`, `merge-only-not-release`; it never marks
unexecuted PostgreSQL as passed. The PostgreSQL-owned composition artifact remains
required by full routes only. Final defaults to full validation; it cannot accept
Merge's seven non-PostgreSQL inventories as full release evidence.

Nightly uses captured immutable main and the existing full measured harness.
`block-postgresql.yml` provides the full end-of-block route on exact installed
main plus expected SHA. The versioned [block declaration](postgresql-blocks.json)
declares #328-331 together, before implementation; it is not one campaign per PR.
The declaration must precede the completion candidate. Both routes verify complete
functional/infrastructure case accounting, original failures and cleanup against
the exact source/tree. Missing, canceled, zero, incomplete or stale results fail.
Full Final remains mandatory before release/installation. No new live campaign
is needed merely to prove no PostgreSQL runs in an individual PR.

Actual PostgreSQL test execution shares one monotonic 7200-second deadline across
named precheck and both suites, beginning immediately before the first test process.
Fast/native test processes share a per-job monotonic journal; existing Kubernetes
180/240-second harness and 15-minute job limits remain tighter. New Build and
infrastructure jobs have a finite 165-minute outer preparation/test/report bound.
Preparation before the first test is excluded; suite intervals never reset the
execution deadline. Expiry is `SuspectedHang`/exit 124, not a cause or pass.

The read-only cooperative controller checks exact repository, candidate and
allowlisted workflow/job identity. Only terminal `failure`/`timed_out` mandatory
peers with overlapping runs trigger cancellation. Nightly and unrelated candidates,
reporting/cleanup jobs and optional focused contours are excluded. It writes bounded
identity/status evidence before stopping only its owned test child once, records
`cancelled-peer`/exit 130, and leaves enclosing cleanup/export/upload steps alive.
Restart reads live state before using a terminal journal; an uncertain prior kill
never targets a new process. Build and Kubernetes PR jobs use the same synthetic
merge SHA for checkout, run title and peer identity. PostgreSQL default children
receive explicit `HABY_TEST_PEER_CONTROL=required`; the hosted helper selects one
Node executable and preserves the caller working directory. Manual full
infrastructure qualification participates with read-only Actions permission;
focused diagnostics and scheduled infrastructure remain independent like nightly. No Actions cancel-run write or repository settings
mutation is used. Missing/failed monitoring is a closed outcome, never green.

Current public main branch rules expose only creation/deletion requirements;
no check-context settings transition is proposed. All existing non-PostgreSQL
context names remain. Until this reviewed implementation is installed, existing
trusted controls remain authoritative; no bypass or retry of #333 is authorized.
The [persistent architect follow-up](postgresql-block-qualification.md#coordinator-completion-and-architect-follow-up)
requires actual merged-code and executed PR/Merge evidence after completion.

## Historical #297 implementation

The following records the November 24 implementation and local diagnostic
selectors. Its per-PR smoke/targeted/fallback requirements are superseded by #337
at installation; case identities and historical evidence are retained.

This implementation separates targeted merge evidence from full release/install
qualification under [ADR-061](../adr/0061-focused-development-and-final-qualification.md).
Policy acceptance alone does not deploy it. Its own candidate must pass the old
full gates and exact independent review/architect approval before installation.
No repository settings change is included or necessary for the observed settings.

## Routes and exact identity

Ordinary PR Build keeps fast, dependency review, both published Native AOT targets
and current other required contours. PostgreSQL uses the complete immutable
base-to-tested-source diff and current case discovery. `Merge qualification`
uses the control installed on main, maintainer dispatch, current HEAD/base/ordered
test merge/tree admission, exact artifacts and a final freshness check. Its control
artifact says `merge-only-not-release`; no targeted pass can satisfy full Final.
Missing, failed, canceled, skipped, stale or unaccounted results fail closed.

`Final qualification` retains full release/real-installation scope and all existing
PostgreSQL, AOT and applicable API/Kubernetes obligations. Its default reducer does
not accept targeted evidence. New source requires new applicable exact evidence;
a green main or ancestor nightly never grants installation readiness.

Ordinary main pushes do not launch a duplicate full PostgreSQL regression. The
scheduled workflow captures main SHA once (01:17 UTC nightly), runs the existing
Build full PostgreSQL entrypoint and verifies both functional and infrastructure
inventories, original primary failure and cleanup. It retains existing AOT/fast
Build work rather than introducing a second harness. Main may advance while it
runs; its report keeps the captured SHA. Manual invocation uses the same route;
non-main execution requires explicit rehearsal and exact expected_head, and is
labeled non-release. Before the new workflow exists on main, the existing
Infrastructure qualification dispatch offers nightly_full_rehearsal=true with
expected_head and empty testcase/testgroup; it calls the SAME reusable nightly
workflow instead of its ordinary infrastructure-only job. Coordinator checks
run/ref/SHA deduplication before its one authorized dispatch; uncertain writes
are reconciled read-only, never automatically repeated.

## Fixed smoke and relevant scope

Smoke is exactly these two real PostgreSQL facts, versioned by method and case in
`scripts/postgresql-relevance.mjs`:

- ManifestCatalogPersistenceTests.Migration_and_fresh_provider_preserve_complete_typed_revision_and_original_history.
- OperatorHostIntegrationTests.Explicit_execution_uses_production_singleton_and_pinned_inputs_and_survives_restart.

The first proves catalog initialization/fresh-provider immutable history; the
second proves authenticated public durable execution/restart. Neither replaces
feature-specific, authority, concurrency or infrastructure coverage. Missing or
changed smoke identity requires reviewed renewal and fails admission.

Initial useful production narrowing covers only these exact CLI command files:
`Commands/Environments/EnvironmentCommands.cs`,
`Commands/Placements/PlacementCommands.cs`, and `Commands/Manifest/ValidateCommand.cs`
under `src/habyctl`. Only literal-only changes preserve the audited leaf boundary;
new calls, structural edits or shared/context/auth/contract/presenter/dependency
changes visibly broaden to full. This conservative limitation is deliberate,
not general fast coverage for arbitrary CLI changes.

The relevant native-consumer union comprises ApplicationConfigurationTests,
ApplicationGenerationTests, PostgreSqlApplicationLoginTests,
ApplicationLoginLoggingTests, DurableDeploymentPlanningTests,
OperatorHostIntegrationTests, OperatorProviderAccessTests and
PostgreSqlPairImportTests. These include partial/nested helpers and every concrete
ApplicationLoginScenario descendant. Current inventory is 852 rows plus catalog
smoke=853 of1381; this is relevant coverage, not an expanded smoke or a count cap.
New native consumers/subclasses force full until audited; new rows in existing
classes join current discovery automatically. No runtime speedup is promised.

Test-only changes select the actual sealed class including all partial/theory
rows plus smoke only when no ambiguous/shared/base/helper declaration is edited.
New classes/renames/helper/unknown paths conservatively use full. A targeted
union crossing suites (for example infrastructure test changes plus fixed
functional smoke) deterministically uses the existing full BOTH-suite route;
manual mixed-suite targeted records are refused before runtime. Migrations,
transactions, locks, secrets and shared persistence remain full. Narrowing more
production files is an incremental reviewed change, not a new platform prerequisite.

## Local commands and evidence

Existing full invocation remains:

```powershell
./scripts/test-postgresql-measured.ps1 -Docker -Suite full -AnonymousReflectionPrecheck -ResultsDirectory .artifacts/pg-full-new
```

The selector creates a source/tree-bound JSON record from complete Git objects;
there are no author-supplied filter inputs to trusted Merge control:

```powershell
node ./scripts/postgresql-relevance.mjs $PWD $base $candidate .artifacts/pg-selection.json
# Only a targeted record is passed to -SelectionPath; full uses the command above.
./scripts/test-postgresql-measured.ps1 -Docker -SelectionPath .artifacts/pg-selection.json -ResultsDirectory .artifacts/pg-targeted-new
```

Selection before owned setup and live discovery/execution reconciliation retain
full theory multiplicity, resource limits and primary/cleanup outcomes. Targeted
coverage reports `focused`, never `complete/full`. WSLc supports the same selection
for local focused-only evidence; it does not replace hosted qualification.

Cheap controls: node tests for routing/relevance/Merge/Final, plus
`test-postgresql-union.ps1`, existing focused/suite controls and solution checks.
Representative targeted and pinned nightly runtime evidence must identify source,
route, inventory, failures and cleanup separately; no Cartesian campaign or
repeated unchanged run until green. Artifacts are acquired once and shared.

## Failure ownership and transition

Missing/canceled/incomplete nightly is not green. Triage in the next development
cycle and prioritize reproduction/correction. Confirmed data-integrity or
authorization regressions block affected work and release/installation; unrelated
work is not automatically frozen. Record scope/disposition; unknown causes stay
unknown. Preserve failed originals and distinguish venue from code failure.

The authenticated preparation snapshot observed classic protection404, only
creation/deletion effective rules and a disabled main ruleset with no required
status checks. This is no waiver of coordinator mandatory checks. Remote settings
delta is NONE: do not activate a broad ruleset or alter bypass actors. Future
mechanical enforcement needs a fresh exact maintainer-approved proposal and valid
published context first. No protection/settings mutation is authorized here.

After verified merge/install of #297 control, coordinator acceptance switches to
Merge qualification for integration while Final remains release/install. Until
then, including the implementation candidate, previous full gates remain required.
Independent exact-SHA review and architect approval remain mandatory throughout.
#275 Reference retirement and #292 remain separate pending capabilities.
