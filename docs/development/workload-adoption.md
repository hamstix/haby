# Workload adoption implementation and independent review cards

> Historical cards for #328–331. The commands and PreviousSource steps below
> describe the superseded workflow. Use [ADR-071](../adr/0071-direct-plans-and-workload-adoption.md)
> and the [operator guide](alpha-operator-local.md) for the current direct Plan.
> Supply the complete target manifest and set `workloads.mode` to `adopt-or-create`
> in the acquisition JSON. Run `plan create`, optionally `plan check`, then
> `plan commit` by Plan ID. The normal generation execution, submission and
> Wait operations apply the declared target and expose its result. Selected
> configuration documents use ordinary authorized delivery.

Authority: [ADR-066](../adr/0066-workload-adoption-and-explicit-resource-authority.md),
ADRs 026/033/035/049/050/051/053/061/062/064/065, current CONTRIBUTING and ROADMAP P3.
Tracking: [#327](https://github.com/hamstix/haby/issues/327). Slices: [A / #328](https://github.com/hamstix/haby/issues/328), [B / #329](https://github.com/hamstix/haby/issues/329), [C / #330](https://github.com/hamstix/haby/issues/330), [D / #331](https://github.com/hamstix/haby/issues/331). These are implementation tasks, not claims of completed behavior.

## Dependencies and boundaries

Keep current #319 execution and review unblocked. Full #319 completion and merge
precedes #325; completed #325 precedes adoption A-D, followed by #320 final CLI and
integrated rehearsal. Reuse the completed paths without expanding their criteria.
The coordinator owns issue deduplication, sequencing and execution-agent assignment.
Use one parent tracking issue and the four bounded slices below. Resource authority
is an explicit additional prerequisite, not a hidden consequence of Workload adoption.

Existing generated API and CLI remain Host-only clients, never direct Kubernetes or
database administration. No shared product Ingress, per-object names, workload
replacement, Resource rotation/ALTER/delete implementation, arbitrary YAML, expression
engine, new Provider, catalog reset or broad test-infrastructure campaign.

For every slice inventory actual source/contracts before editing. Reuse existing
typed capabilities, provider-neutral rows, asynchronous EF transactions, generated
serialization and durable effects. Record any fresh-catalog requirement explicitly
under ADR-033 without reset/backfill. Preserve production redaction and CRLF.

## A. Explicit Resource management authority

Goal: an operator can request capability-checked management authority for imported
Resources in the migration Plan, while import remains observational and deletion
stays separately restricted. Absent an explicit transition retains current behavior.

Implement exact typed intent, Plan representation, capability validation, durable
confirmation/audit and enforcement in existing consequential consumers. Preserve
original acquisition mode, import provenance and credential owner/purpose. Do not
implement new rotation, grants, ownership changes or deletion as part of this slice.
Unsupported capabilities refuse, and Reference cannot gain mutation rights through
generic plan participation. Same-Plan acceptance must not publish authority before
required attachment and exact current input validation.

Acceptance: supported transition and unchanged default through public application
services/API; unsupported transition, wrong scope, stale inputs and deletion refusal;
retry, concurrent conflict and restart; original import outputs/provenance remain
usable; no external database/role/password/ACL changes. Use a typed fixture capability
where real mutation capabilities do not yet exist; never advertise unsupported
production operations as enabled.

Review focus: every authority consumer, bypass through reuse/removal or ordinary
execution, forged capability, accidental provenance rewrite, default upgrade or
credential-purpose change. Inspect transaction boundaries and real persisted tests
with separate arrange/act/assert DbContexts.

### Resource management request and confirmation

In the generated operator API, set `acquisitions.resources[].management.capability`
on an explicit protected `ImportUseAndRetain` member. The member still references
its opaque protected intake request. The capability is an exact versioned contract
registered against the Resource type and its pinned Provider adapter. Each
registration validates the typed configuration and Resource metadata. Keep the
Resource deletion policy `retain`. Reference and Provision reject this intent.
The built-in Host currently registers no management capability.

Review `DurablePlanSummary.resource_management` before Commit. The original
import still verifies and attaches the existing Resource. Its provenance,
acquisition mode and credential owner/purpose remain unchanged. After the same
generation confirms the complete Resource stage, the ResourcesReady checkpoint
reports the capability, original management association, accepting Plan and
technical actor in `resource_management`. Repeat calls return the same historical
confirmation. Any later lifecycle execution still needs its own supported typed
operation and current authority. This slice performs no deletion, password
rotation, ownership change or grant update.

The catalog schema remains unchanged. The optional intent and confirmation live
in the existing frozen documents. Existing documents without these fields retain
their original meaning. Use the same build for planning and execution.

## B. Typed adoption intent and migration planning

Depends on A for authority integration. Goal: freeze an installation-specific typed
adopt/create inventory and managed baseline/target for a full portable Application.
Do not enable public accepting execution before its continuation is implemented.

Use baseName/nameOverride only, with standard runtime/headless suffixes. Resolve
exact Provider/namespace and server-observed UID; no UID or installation credentials
in the portable manifest. Validate existing Deployment, Service and optional
individual Ingress, new ServiceAccount and optional Headless Service. Inventory
current typed companion contracts and extend only required adoption fields.

Plan exposes supported managed diffs and rollout effects without raw secret-bearing
bodies. Freeze explicit old-source or Haby-delivery selection; old-source is not a
fallback on authorization failure. Preserve UID, immutable selector, containerName,
network identity, routing and unrelated supported fields. Name mismatch, foreign
Haby ownership, unsupported shape, missing adopt target and occupied create target
refuse without external mutation. Required existing objects cannot be silently
excluded as exceptions to obtain a successful Plan.

Acceptance: deterministic public planning/check and snapshot round-trip for both
modes; same full manifest/version and generation inputs; negative identity, names,
scope, secrets and shape cases. No Plan/Check mutation. Pure planning tests plus
focused real API observation where Kubernetes defaulting matters.

Review focus: identity versus names, portable/installation boundary, codec retention,
closed typed inventory, drift projections, no create/adopt fallback, no new parallel
planner, and unsupported runtime admission staying closed.

### Preview an adoption Plan

Call the generated operator `CreatePlan` API with the Environment, ExpectedAbsence
and the full stored Application revision. Put the installation request in
`acquisitions.workload_adoption`. Select `PreviousSource` or `HabyDelivery`
explicitly and give every Workload member its Component, Workload, exact Provider
instance and configuration revision, and the namespace from its selected Placement.
For Kubernetes, request Adopt for `deployment`, `service`, and `ingress` when
enabled. Request Create for `service-account` and `headless` when enabled.
The server derives names from existing naming rules. UID and observed state come
from the Kubernetes API. Choose supported protected Import and Reference entries
for Resources in the same request, including explicit #328 capability intent when
applicable. An initial Application whose Resources are all explicit supported
References can use this preview with typed Workload adoption. Each Reference
uses its exact registered acquisition contract and frozen inputs. The existing
ordinary executable #325 admission still requires a protected Import for
this staged initial Workload shape.

CreatePlan returns an adapter-tagged preview showing server-observed object
identity, preserved Service allocation and routes, the accepted configuration
source, and the managed change and rollout classification. CheckPlan re-reads
exact objects and refuses stale identity or supported projection drift. Changes
to resourceVersion or unrelated metadata alone leave the preview current. The
current planner requires existing ports, probes, resource quantities and managed
placement settings to match. It classifies supported image, ServiceAccount,
bootstrap and Deployment scalar changes separately. Unsupported topology and
reserved ownership or bootstrap fields refuse. No raw object bodies enter the Plan.
The PreviousSource preview requires the existing image and does not request Haby
bootstrap or configuration delivery.

A preview saves immutable Plan evidence. Executable adoption
requires the exact adapter actions and a fresh matching baseline at Commit.
The adoption fields and individual action receipts use existing Plan and journal
storage. No catalog migration or reset is required.

## C. Durable Workload adoption and dependency creation

Depends on B. Goal: adopt existing objects and create the declared missing
dependencies through the existing durable journal and Kubernetes adapter.

Require explicit old-manager handoff. Confirm adoption of all selected existing
objects before Deployment Pod-template changes. Use conditional JSON Patch with
UID/current resourceVersion and managed baseline checks. Persist intent before
effects, exact markers with writes, and imported/adopted evidence rather than CREATE
receipts for existing objects. Keep unrelated fields and all original UID/network
identities. Prepare stable ServiceAccount and Headless Service with normal create
safety; do not replace ordinary Service or change routing silently.

Acceptance: real Kubernetes success, same-UID preservation, baseline drift,
resourceVersion-only churn, replaced UID, foreign ownership, collision, controlled
lost response and restart at dispatch/confirmation boundaries. Partial adoption
resumes without repeat takeover, recreate, rollback or blind dependency cleanup.
Confirm which Resource continuation can execute before admitting Commit. The
Reference-only preview from slice B grants no executable Resource authority.
No template rollout from bookkeeping alone. Missing evidence refuses, not repairs.

Review focus: atomic markers/preconditions, observation evidence, stale executor
fencing, all-object dependency order, external field preservation, no blanket force
or delete/recreate, honest partial progress and correct inventory retention.

### Submit and recover an adoption generation

Commit the reviewed adoption Plan. For a nonempty Resource inventory, run its exact
Resource stage and wait for ResourcesReady on the same generation. The adoption
route accepts protected observation and explicitly registered References, including
an all-Reference inventory with current exact authority. Ordinary #325 admission
still requires protected Import for an initial staged Workload acquisition.

Stop the previous Workload manager. Then set adoption_manager_handoff to true in
the authenticated SubmitGeneration request for the exact accepted generation.
Repeat the acknowledgment when retrying the submission. In PreviousSource mode,
keep the existing configuration source available during this transition.

The journal records takeover for each existing object before creating dependencies
or attempting target changes. A lost response is resolved by reading the exact
UID, markers and projection. If the read cannot prove acceptance, the action
remains uncertain. The journal preserves already confirmed objects and will not
repeat their takeover. A new ServiceAccount in PreviousSource mode does not
publish configuration. HabyDelivery mode requires existing document preparation
and authorization before the target patch.

Target rollout and completion remain separate from submission. The integrated
previous-source to Haby-delivery successor and its qualification remain in #331.

## D. Public integrated Resource and Workload migration

Depends on A-C and completed #325. Goal: one full revision and one generation
import/reference Resources, explicitly pause at ResourcesReady, then adopt the
Workload and reach truthful completion. Provide the exact generated API sequence
and API-only CLI operator instructions without inventing undocumented endpoint names.
Qualify a supported Reference-only continuation separately before exposing its
Commit or advance. A readable Plan alone establishes neither Resource readiness
nor management authority.

Direct mode prepares exact configuration and authorized runtime access before new
Pods start. Two-stage mode first adopts the old image/source; explicitly planned
Pod-template changes, including serviceAccountName, may cause rollout and require
target readiness. Preserve the old source across that rollout, without implicitly
injecting Haby configuration bootstrap or granting delivery access. A subsequent
ordinary Application update changes
image and supported startup settings to Haby delivery. This explicitly extends the
necessary bounded update contract for that transition, not arbitrary PodSpec UPDATE.
Coordinate this work with #321's settings/configuration seam; implement/reuse the
needed bounded transition explicitly and leave broader #321 scope separate. Do not
claim that #319's image-only correction already implements this transition. #320's
final operator integration consumes the completed migration path.
The old configuration source remains operational until consumers move; Haby does
not administer it. Do not treat legacy-source readiness as Haby-delivery evidence.

Acceptance through actual public generated APIs: real PostgreSQL imported pair with
preserved data/credentials/authority, typed genuine Reference, existing Deployment,
Service and individual Ingress, new ServiceAccount/headless; stage pause without
Kubernetes effects; explicit advance; exact authorized delivery and target readiness.
Prove both modes and subsequent update, unchanged external UID/Service network
identity, failures/drift/revocation before advance, restart/replay/partial progress,
no premature Applied or delivery grant and ordinary create/update regressions.
Use a supported controlled old-source fixture without introducing a production
legacy-source integration. Document rollout strategy and no unconditional downtime
guarantee. Prove old-source adoption with a ServiceAccount-induced rollout as well
as no unnecessary rollout for operational metadata alone. Selecting that account
must not by itself publish documents or grant Haby configuration access. Preserve
existing source connectivity across the approved Pod-template change. Complete
required retirement before Applied; unsupported correction is
explicit rather than silently widening image-only correction.

Review focus: full public path rather than accepted-row seeding, actual standard
import and authority, exact pin/proof continuity, mode transitions, publication before
startup, readiness/retirement, no bypass via legacy mode and honest runtime evidence.

### Running the generated API sequence

1. Use the authenticated `ManifestOperator.Import` RPC for the complete
   Application envelope. Keep the existing database and login available.
2. Call `CreatePlan` with expected absence, the full revision reference,
   exact Resource acquisition groups and typed Workload adoption membership.
   Choose `HabyDelivery` or `PreviousSource` explicitly. The supported two-stage
   successor starts with no Haby documents selected on the PreviousSource
   Workload. Its component may already declare the documents it will select
   at transition. Reference uses its registered input contract. Management
   authority requires a separate typed selection for the relevant Import member.
3. Read the expected identities and rollout preview, then call `CheckPlan`.
   Create a new Plan if the relevant baseline has drifted before authorization.
   Call `CommitPlan` with the exact current Plan ID.
4. Call `ExecuteGeneration` for the committed deployment and generation. Verify
   `ResourcesReady` and that the generation is awaiting Workload advance. Stop the
   previous Workload manager and keep its configuration source serving existing
   clients. Call `SubmitGeneration` with `adoption_manager_handoff` true for that
   exact generation. Inspect persisted progress after an interrupted response.
5. Call `WaitGeneration` on the same deployment and generation to obtain readiness,
   retirement and Applied. Direct delivery prepares documents and publishes
   authorized access before startup. In PreviousSource mode, the existing
   configuration stays available across the planned ServiceAccount rollout and
   the account receives no Haby configuration permission.
6. For the PreviousSource successor, import the complete new revision with an
   updated image and selected startup documents. Keep the exact Resource,
   Placement, Workload and unrelated settings. Create a Plan with the exact
   current Applied generation, then Check and Commit by Plan ID.
   Submit and wait for the successor. The Host confirms the existing account
   and activates delivery for the selected documents before dispatching the
   same-UID target. Leave the old source available until all affected clients
   have moved and the target's retirement and Applied are confirmed.

The CLI can inspect a Plan with `habyctl plan get <plan-id>` and check it with
`habyctl plan check <plan-id>`. Use the generated API for typed acquisition
membership and the explicit handoff. The ordinary successor uses
`habyctl plan create <application-record-id> <revision-number> --expected-generation <generation>`,
then `plan check` and `plan commit` by Plan ID. The #320 operator rehearsal and CLI
integration remain separate.

Existing Deployment rollout strategy, readiness, scheduling capacity and
application behavior determine availability. A ServiceAccount or image
change can roll Pods under that strategy. Operational ownership metadata
does not require a rollout. The migration does not guarantee uninterrupted
availability.

The scoped real fixture runs on the existing configured Linux Docker contour.
Use `scripts/run-kubernetes-qualification.ps1 -Runtime docker -ConfiguredDeployment
-AdoptionMigration direct` or choose `previous` for the two-stage route. Both
modes use an isolated catalog and namespace and produce bounded evidence.
The isolated fixture Host uses `Haby:WorkloadSubmission:RequestMilliseconds`
at `75000` for Direct and `180000` for PreviousSource. The production Host
default is `30000`. Direct has a 150-second functional window and a 240-second
child cap. The PreviousSource fixture Host allows up to 55 seconds for a Wait
request. The initial Wait explicitly requests 30 seconds. Each successor Wait
uses a fresh request ID for the same deployment, generation and persisted
submission. After a typed Deadline, pending rollout, or an observed ready
target still waiting on old recipients, the fixture reads the exact current
submitted checkpoint and confirmed member before waiting again. A refusal,
unavailable result, mismatched proof or caller cancellation stops the scenario.
The first successor Wait requires at least 84 seconds remaining in the
monotonic functional window. The fixture reserves 35 seconds for delivery,
five for terminal verification and shutdown, and two for Wait transport. At
dispatch it rounds down the remaining request time and caps it at 55 seconds,
with a 42-second minimum for the first successor Wait and a 35-second minimum
for repeats. The cadence and checkpoint read may spend only the time above the
repeat minimum and both reserves. A useful repeat needs at least 77 seconds
after checking the checkpoint, while a full 55-second request needs 97 seconds.
The repeat minimum reflects local Wait measurements of roughly 31РІР‚вЂњ37 seconds
and does not predict hosted completion. The scenario requires readiness, retirement and
Applied before verifying authorized delivery. Direct and the production Host
default use the existing 30-second Wait limit.
PreviousSource shares one 445-second functional window across
initial adoption, successor activation and readiness observation in the same
namespace and catalog. Its cooperative lifetime is 495 seconds and its launcher
cap is 500 seconds. The extra functional time allows the unchanged 35-second
repeat and 40-second delivery reserves to remain in place while the checkpoint
read runs. The estimate is based on observed installed failures and does not
establish a completion bound. The allocation retains 50 seconds for shutdown
and catalog disposal, followed by five seconds of launcher grace.

Ordinary checks and installed Merge and Final qualification require the historical
configured, UPDATE, staged acquisition, Direct and PreviousSource proofs. Each runs
in an independent disposable Kubernetes node with a fresh namespace and catalog.
The PreviousSource baseline and successor share their namespace and catalog for the
entire migration. Each member proves catalog cleanup and disposal of its owned node,
volumes and private directory. The configured gate verifies the exact source,
invocation, distinct member transcripts and their digests before counting the 28
historical and 12 UPDATE cases. Kubernetes fixture teardown is handled by disposing
the node. Business retirement still requires exact old-recipient absence and
authorization checks before Applied.

For focused hosted diagnosis, dispatch the existing Kubernetes Deployment
kernel workflow at the candidate branch with `contour=previous-source` and
`expected_head` set to the full commit SHA. The admission job rejects absent
or stale identities and the diagnostic checks out that immutable event SHA.
The job publishes PreviousSource diagnostics under a separate check and artifact.

The separate [large-block workflow](../../.github/workflows/block-postgresql.yml)
runs the full PostgreSQL regression against exact main after the declared
`workload-adoption-328-331` block is merged under #337. The two focused
configured runs do not replace that block qualification.

## Common validation, deliverables and independent review instructions

Code agent delivers scoped draft PR, linked issue, full HEAD/tree, focused regression
RED/GREEN where applicable, tests and operator/contract documentation. State schema
impact, remaining limits and unperformed checks. Run applicable fast tests, focused
real PostgreSQL plus fixed smoke, relevant real Kubernetes tests, formatting,
diff-check and current mandatory CI/AOT/installed qualification. Follow actual routing;
do not manually bypass a full fallback or replace runtime evidence with green source
tests. Full PostgreSQL regression remains nightly and full release qualification.

Reviewer independently reviews exact full SHA against its issue, this card, ADR-066,
AGENTS, CONTRIBUTING and ROADMAP. Inspect actual diff/consumers/tests and current CI,
not only the author's narrative. Review acceptance/correctness first, then architecture,
negative/boundary/regression tests, secrets/errors/concurrency and unrelated scope.
Explicitly check Provider neutrality in Host, CLI, core and persistence; typed adapter
semantics must not become shared Kubernetes/PostgreSQL fields or special combinations.

Read-only repository/GitHub: no edits, commits, comments, push or merge. Create the
external report at review start and update incrementally at
`D:/Projects/hamstix/tmp/code-reviews/PR<number>_<slice-name>.md`. Findings P0-P3 need
exact file/line, violated requirement, concrete failure and smallest useful correction
or test. Separate confirmed defects, questions and unverified risks; no style blockers.
Bind final verdict to full SHA, list checks not performed and say explicitly whether
blockers remain. Do not duplicate coordinator-owned artifact downloads or runtime
campaigns. Architect exact-SHA approval and coordinator merge remain separate.
