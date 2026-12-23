# Staged Resource acquisition before explicit Workload advance

Authority: [ADR-065](../adr/0065-explicit-resource-stage-before-workload-advance.md),
[issue #325](https://github.com/hamstix/haby/issues/325), ADRs 033/035/052/062/063/064
and current CONTRIBUTING. Queue: verified completion and merge of the full #319 runtime activation (not an
internal prerequisite PR) -> completed #325 -> #320 CLI and integrated operator
rehearsal. The code and review cards below preserve the accepted scope.

## Pre-release catalog cutover (ADR-081)

Before upgrading, stop existing Host writers and preserve the original catalog
backup and installation secret-protection material. The new build rejects
superseded durable acquisition history before schema mutation. Initialize a
fresh empty catalog explicitly when the old format is refused; never clear or
reset the existing catalog in place. Re-register the intended declarations,
Provider configuration and actor authorization. Reestablish external identity
and access using explicit Reference or verified Adopt, according to the type.
Do not repeat creation merely because a catalog was replaced. Preserve data,
external users, privileges and original credentials. An older-format backup
requires its matching build; current-format recovery uses the ordinary backup
and restore procedure and stable protection material. Confirm the exact
physical target and desired deployment before accepting new work.

## Public operator sequence

Use the generated ManifestOperator client and existing operator-admin access.

1. Call `Import` with the complete original envelope, including its Workloads.
   Keep the returned exact application revision. Repeat registration with the
   same bytes only. Changing bytes under the same application version conflicts.
2. Before staging first-install credentials, call `LookupDesiredDeployment` using
   the exact `EnvironmentRecordId` from Environment administration and
   `ApplicationRecordId` from the imported revision. Only `Absent` permits
   continuing with first-install staging. `Present` returns the exact deployment
   ID and desired generation, including a pending installation; stop and inspect
   that installation. Unknown scope, invalid input, denial, unavailable storage
   or a canceled/incomplete reply must also stop staging. The lookup is authorized
   catalog metadata only and reserves nothing. It does not create a Plan or resolve
   Provider or credential material.
3. Call `CreatePlan` with `ExpectedAbsence` and the exact Environment and
   revision. Omit Provision selections or choose them explicitly. Declare an explicit
   Reference or Adopt group with exact members, typed adapter input and credential slot. Bind protected
   material to the named input in the request. Supply typed Reference inputs
   and any required sharing authority. No material belongs in the manifest
   or returned Plan.
4. Review the frozen Resource operations and Workload pins and call
   `CheckPlan`. The Plan identifies when Workload advance is required.
5. Call `CommitPlan` with that exact Plan ID.

6. Call `ExecuteGeneration` with the returned deployment and generation. A
   `ResourcesReady` result confirms the Resource stage. The progress contains
   its durable checkpoint, and this result leaves Applied unset. Use
   `GetGeneration` to inspect accepted progress and incomplete operations; use
   existing recovery when observation is uncertain.
7. Call `SubmitGeneration` as a separate operator action with the same deployment
   and generation IDs. The server resolves the checkpoint and validates current
   Resource authority. The submission response reports Workload progress and
   the submitted checkpoint when available. `WaitGeneration` reports readiness
   and Applied according to the existing readiness and retirement checks.

Keep staged inputs temporary and under the integration's ownership. A competing
installation may appear after the lookup. `ExpectedAbsence` is checked when
creating the Plan and atomically again at Commit. On a conflict or expiry, discard
only temporary caller-owned material for the unaccepted attempt and stop. The Host
collects expired uncommitted Plans and their Plan-owned candidates; do not treat a
failed or uncertain Commit as proof that no installation was accepted. Inspect the
exact durable receipt and desired deployment before any cleanup that might affect
accepted credentials. Do not retry staging automatically or delete existing physical
credentials as part of this lookup.

The pure configured Staged contour runs in its own owned cluster and catalog.
Its restarted fixture Host allows 75 seconds for each Submit. The initial
Wait still requests 30 seconds. The ordinary successor uses a single
60-second observation allocation, including any cadence and checkpoint read.
Its first Wait requests up to 55 seconds. One repeat is allowed only after
a fresh authenticated checkpoint confirms the same Submitted generation and
a full 30-second request fits. Admission reserves 40 seconds for delivery
and terminal checks, plus two seconds of transport headroom per Wait.
The production defaults stay at 30 seconds.

The contour uses 265 functional seconds, a 315-second cooperative limit
and a 320-second launcher limit, retaining 50 seconds for shutdown and
catalog disposal and five seconds for launcher grace. Both staged submissions
emit bounded elapsed and remaining functional time. These limits allocate
time for hosted verification. A staged failure prevents configured gate success.

## CLI rehearsal

Use an operator context selected for the target Environment. Keep manifest
registration, intent, review, Commit, Resource execution, Workload Submit and
Wait as separate operator actions.

```text
habyctl plan create <application-record-id> <revision> --expected-absence --acquisitions <acquisitions.json> --stdin
habyctl plan check <plan-id>
habyctl plan commit <plan-id>
habyctl deployment generation execute <deployment-id> <generation>
habyctl deployment generation get <deployment-id> <generation>
habyctl deployment generation submit <deployment-id> <generation>
habyctl deployment generation wait <deployment-id> <generation> --request-id <uuid>
```

Use `referenceGroups` or `adoptGroups` with each group's `resources`, typed `input` and
`credential` slot and input name. Use a `references` array with each
Resource's typed `input` and optional `sharingRequest`. The file carries
no credential material. With one protected input, supply its bytes on
standard input via `--stdin`. For example:

```json
{
  "referenceGroups": [{
    "resources": ["db", "app-login"],
    "input": {"format": "haby.postgresql.existing-pair-names/v1", "input": {"databaseName": "existing", "loginName": "app", "schema": "public"}},
    "credential": {"slot": "application-password", "inputName": "login-password"}
  }]
}
```

For an externally changed protected credential of an Applied Reference group,
reuse that group's nonsecret acquisition file with the same typed input and
credential slot:

```text
habyctl reconfigure <application> --acquisitions <acquisitions.json> --stdin
```

Only one existing protected Reference group can be selected for replacement.
The Host derives the exact Applied generation and validates the frozen group
identity before verifying the new material. No new acquisition runs, and a
concurrent generation change requires a fresh explicit request.

Expect `ResourcesReady` and no Applied generation during an initial admission.
A subsequent update can retain the earlier Applied generation through the
Resource stage. Submit the exact desired generation separately and check the
submitted identity, readiness, retirement and Applied generation in Wait.

For an ordinary image-only update, register the complete new revision and use
`plan create <application-record-id> <revision> --expected-generation <applied-generation>`.
To replace an incomplete deployment, register the corrected revision and use
`plan create orders --version 1.0.3 --supersede` with the actual Application
name and version. Review the original Resource checkpoint and Workload
member evidence before committing the exact Plan. See the
[stateless operator workflow](alpha-operator-local.md#review-and-run-an-application-by-name)
for interactive approval and execution. A refused update never selects
supersession automatically. After an interrupted operation,
inspect the exact persisted generation and use the supported recovery action
for its observed state.

## Code-agent task

Start an isolated topic branch from verified main after verified completion and
merge of the full #319 runtime activation (not an internal prerequisite PR). Preserve
other agents' work and the existing exact-SHA evidence. Inventory public protected
acquisition intake, SupportsInitialObservationComposition, the PostgreSQL protected
preparer, InternalResourceStage.IsInitialCreate, initial shape admission, Commit,
durable journal, ResourceContinuity, ResourcesReady, public stage inspection and
Submit. The current Provision composition is not mixed Import/Reference support.
Change necessary adapters and shared mode-aware stage admission consistently;
simply removing the Workload guard is insufficient.

Implement one full immutable revision/version/authored-byte identity, one deployment
and generation and one full frozen Plan with deferred Workloads. Preserve exact
Environment/Application/Resource/Provider revision/implementation, acquisition
request membership, SecretVersion references, configuration and Workload pins.
Use real protected adapter intake groups and owner/purpose rules for imports,
explicit typed capability/authority for Reference, no implicit Provision. Preserve
original associations, operation identities, output receipts and credential material.
Do not strip Workloads from the registered declaration, seed accepted rows, invent
proof or copy secrets into a second installation manifest.

Expose explicit server execution limited to Resources. Complete all required group
confirmation before ResourcesReady; this is not Applied or full Application success
and must not automatically dispatch Workloads. A separate operator-admin advance
selects the exact same generation. Resolve proof server-side and validate current
authority, revocation and required observational verification before Workload effects.
Do not trust caller-provided internal handles or historical success as permission.
Use the existing projection/checkpoint/Submit/fence seams, not a parallel planner or
generic phase framework. Preserve current Resource-only and Workload-only paths.

Public Plan and inspection must distinguish pending Resources, ResourcesReady,
deferred Workloads, submitted Workloads, readiness and final Applied. Document the
exact request/response sequence from the implemented generated API, reusing current
names where possible. Do not document proposed endpoint names as existing runtime.

Partial groups, cancellation, controlled response loss, retry, replay and restart
must keep original requests, material, receipts and external identities. Reconfirm
only where existing recovery requires it; never reimport a completed group or repair
missing evidence. Absent proof/material and uncertainty fail closed through existing
recovery. Applied requires full readiness and existing retirement obligations;
delivery authentication/runtime bootstrap stay unchanged and use original outputs.

Keep Provider-neutral shared models, typed adapter semantics, asynchronous EF,
source-generated JSON/AOT and CRLF. Any required encoding change follows ADR-033
explicitly, with no silent schema reset, cleanup or Provider-specific tables.
Broader update/replacement, Resource mutation/lifecycle expansion, parameters,
expression engines, new runtime authentication, load and new infrastructure are out.

## Required acceptance and evidence

1. Through the actual generated authorized public API register the full manifest
   once. Repeating the same bytes is idempotent; different content under the same
   version conflicts. The full frozen Plan retains Resources and deferred Workloads.
2. Exercise a real protected standard PostgreSQL Reference pair, a typed
   fixture Reference with genuine authority and a real Kubernetes Workload. A relabeled
   mode, direct accepted-row/proof seed or internal accepting helper is not evidence.
3. Prove explicit Resource-only execution and partial group completion. No Workload
   or early delivery effects occur before all required proof and current authority;
   ResourcesReady leaves Applied unset and responses distinguish stage completion.
4. Control lost/uncertain response, cancellation, restart and replay. Original
   request IDs, material, receipts and external identities survive without Resource
   creation/mutation, reimport, generated passwords or loss of accepted evidence.
5. Reject foreign Environment/Application/Resource/Provider/request/proof, material
   or membership substitution, stale revision and incomplete proof without new effects.
   Historical receipts do not override revoked current authority.
6. Advance the exact same generation through actual Submit, fresh readiness and
   retirement to Applied. Authenticated delivery resolves original confirmed outputs;
   operator authorization and delivery-token refusal remain enforced.
7. Preserve Resource-only and Workload-only regressions and all existing assertions.
   Use existing fixtures/CI venues, focused real PostgreSQL plus fixed smokes and
   current mandatory checks; do not add load or infrastructure campaigns. Record
   full SHA/tree, selections, RED/GREEN where applicable, cleanup and unperformed
   real Kubernetes/AOT/hosted evidence separately.

## Independent review-agent task

Wait for a concrete complete exact-SHA packet. Review the full diff against issue
#325, ADR-065, ADRs 035/052/062/063/064 and current stage/auth documentation. Read all
admission, Commit, journal, completion, continuity, publication and Submit consumers;
look for accidental mode/authority expansion and incomplete gate updates.

Verify full-manifest identity cannot escape through projection; exact Plan/proof
links remain immutable; Resource-stage success cannot become final completion;
caller-supplied scope/material/request aliases cannot substitute frozen inputs;
aliases are not re-resolved after acceptance. Inspect adapter grouping, partial
confirmation, protected owner/purpose, retry/uncertainty, current authority versus
old receipts and absence of early Workload or delivery permission.

Tests must genuinely traverse public import plus Reference intake with real protected
material and authority. Inspect actual real Kubernetes evidence and absence of
external Resource mutations. Distinguish source findings, local tests, current-SHA
CI/installed evidence, limitations and unperformed checks. Report actionable findings
and exact-SHA verdict only; do not post comments, acquire duplicate coordinator
artifacts, run duplicate campaigns or merge. Architect exact-SHA acceptance remains
separate from source review, CI, installed qualification and coordinator merge.

## Follow-ups

#320 CLI and integrated operator rehearsal consume this completed stage contract;
they must not impose a copied-manifest workaround. Before P4, the user and architect
must separately decide Application manifest parameters and required implementation
scope as recorded in ROADMAP. That checkpoint grants no parameter code or expression
engine authorization and is not a runtime-completion claim for #325.
