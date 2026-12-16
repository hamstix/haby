# ADR-071: Direct Application Plans and target-state Workload adoption

- Status: Accepted for P3.5 on 2026-12-13. Implementation is pending.
- Scope: one Environment and one Application per Plan.
- Changes ADR-010, 016, 045, 049, 054, 058 and 062вЂ“068 where specified below.
  ADR-033, 035, 050, 052, 053 and 069 still apply.

## Why simplify

A ChangeSet duplicates the proposal held by a Plan. Storing an import request
before planning also makes the operator repair that request just to try a new
manifest. A second adoption path models how an old application reads settings.
All three add state to recover, validate and test. Remove these responsibilities
before adding parameter resolution.

## 1вЂ“5. One proposal, one acceptance

An immutable ManifestRevision and installation inputs produce one immutable
Plan. Commit accepts that Plan. Execute advances the desired generation to
Applied. Plan, Commit and Execute remain distinct. Remove ChangeSet from domain,
catalog, locks, IDs, errors, RPCs, CLI, samples and fixtures. Retire the
multi-Application ChangeSet goal. A product batch composes independent operations
and reports each result. Retry failed Applications without undoing successful ones.

Each Plan pins its ID, Environment, Application, exact revision, ExpectedAbsence
or ExpectedGeneration, mode, typed acquisition and applicable Workload intents,
exact Provider revisions, naming, configuration and secret references, operation
graph, fingerprint, actor, creation time and expiry. Keep secret material outside
ordinary data. Resolve future parameter values here. There is no active draft,
limit on competing Plans, explicit close operation, close state or bulk invalidation.
A new proposal leaves earlier Plans untouched. Check is optional diagnostics.

Commit authenticates and authorizes the caller. For an accepted PlanId return
the original durable result first, even after expiry or supersession. Otherwise
validate expiry, exact inputs, authority, conflicts and the Deployment precondition
inside a short atomic acceptance. A stale proposal returns PlanStale with a safe
specific reason. Serialize against admission on the same Deployment, including
concurrent first creation. Enforce one result per PlanId. A no-op records acceptance
against the existing generation without creating another one. Changing the desired
generation makes competing proposals based on the old number stale.

Keep accepted Plans with Commit results and generation history, including no-ops.
Unaccepted Plans expire after the current 24 hours. Reject late acceptance even
before cleanup. Automatically remove expired unaccepted Plans and their candidates
in bounded batches synchronized with Commit. Never remove an accepted input or
live credential. Keep ordinary secret-free audit, without a separate history of
failed import preparation.

## 6вЂ“7. Direct acquisition and operator path

Remove ImportRequest, request identifiers, pre-Commit supersession, import stage
commands and dedicated import correction APIs. One call accepts typed non-secret
acquisitions plus protected inputs keyed by local names for this invocation.
Preserve the separate **execution** checkpoint at ResourcesReady and explicit
Workload advance where ADR-065 applies.

Target CLI after implementation:

```powershell
habyctl manifest import application.json
habyctl plan create orders --version 1.2.0 --environment production --acquisitions acquisitions.json
habyctl plan commit <plan-id>
habyctl deployment generation execute ...
```

Omit the file for ordinary deployment with no installation-specific inputs.
The CLI calls Haby only. A future server-side apply combines planning, freshness
validation and Commit. Automatic Execute remains outside that decision.

Illustrative acquisitions.json (logical names and Provider-defined input fields):

```json
{
  "imports": [
    {
      "resources": ["db", "login"],
      "input": {"database": "orders", "schema": "public", "username": "orders_user"},
      "credential": "orders-password"
    },
    {
      "resources": ["archive-db", "archive-login"],
      "input": {"database": "archive", "schema": "public", "username": "archive_user"},
      "credential": "archive-password"
    },
    {"resources": ["analytics"], "input": {"database": "analytics"}}
  ],
  "references": [{"resource": "cache"}],
  "provisions": [{"resource": "queue-user"}],
  "workloads": {"mode": "adopt-or-create"}
}
```

The example requires registered capabilities. Validate typed group membership,
external identity, slot, purpose and input with the exact selected adapter.
Reject conflicting claims and unsupported combinations. Never infer Provision
from an unsupported import. Credentialless groups require explicit support.
Previously confirmed unchanged Resources reuse their original evidence, acquisition
mode, authority and credentials with current required checks. Shared credentials
stay with the Provider. System access alone never authorizes application delivery.
Preserve explicit capability-bound Resource authority transfer independently of
Workload adoption. No implicit rotation, privilege change or deletion.

Read values interactively or via protected stdin. Do not put secret material in
arguments, acquisition JSON, traces, errors, fingerprints, audit or Plan output.
Apply the [installation-wide SecretStore policy](0006-secret-storage-and-encryption.md)
to private candidate payloads. For #380 use the supported PostgreSQL Plaintext
mode, with no encryption key or candidate-specific mechanism. Protected intake
means restricted access, isolated storage and redaction. Plaintext provides no
application-level encryption at rest. The future MasterKey mode covers candidates
and permanent secrets together under [#386](https://github.com/hamstix/haby/issues/386).

Until acceptance, candidates belong to the Plan and intended group,
Resource and purpose. They confer no exclusive owner reservation or delivery.
Prefer saving candidates and Plan together after validation. Clean failed
preparations without deleting a successfully persisted Plan on response loss.
Commit binds all required owners atomically with the decision. Confirmation and
delivery authorization remain separate. Before Commit, correct inputs by creating
a fresh Plan and supplying protected values again (#296). Reimport only a changed
manifest under a new version.

## 8вЂ“12. Execution, cost and Provider development

Use the accepted Plan as the immutable input source. Generation holds execution
state and the Plan reference. Keep evidence needed for restart, attempts and
original producers. Remove redundant graph copies, repeated reconstruction and
whole-progress reads per node. Load bounded rows for the relevant generation,
operations, dependencies and attempts together. Decode once per logical step,
advance in memory and reconstruct on restart. Do not load entire tables.

The Workload Submit replacement ([#391](https://github.com/hamstix/haby/issues/391))
uses this model for one invocation. Observe each exact declared imported Resource
group once, and use direct typed receipts for completed dependencies. Retain the
cross-Workload adoption barrier, one short admission transaction for a new effect's
intent and dispatch, and conditional confirmation of the specific attempt. Current
authority, UID, ownership, restart, observation-only recovery and fresh delivery
checks follow ADR-068.
Keep the fresh checks at external actions and independent delivery authorization
from ADR-068. Preserve one active Execute per Deployment, cross-Application name
uniqueness and shared-resource rules. Independent Applications can proceed
concurrently. No global worker queue or transaction across network calls or Wait.

Haby owns persistence, durable attempts, concurrency, retry and audit. For pure
observations, validate a coherent group and publish complete evidence atomically.
Re-read uncertain catalog results before repeating observations. Preserve durable
dispatch and reconciliation for mutations. Missing proof never licenses a blind
retry. Do not build a generic compensation framework. Document progressively
richer Provider examples from ordinary Reference through shared credentials,
Import and Provision. The [Provider authoring guide](../development/provider-authoring.md)
shows the public registration and focused verification path. Keep
provider-specific semantics in typed adapters.

### Provider responsibility

**A Provider is responsible only for its own Resources and their direct
dependencies. Unrelated Resources and Bindings in the same Application must
not affect its decisions or behavior.**

Apply this rule to admission, planning, Import, Provision, reuse and execution.
A Provider validates the identities, inputs and relationships required by its
typed operation. It must not require every Binding in a Component to target
one of its Resources. Sharing a Component or document does not establish a
dependency.

Haby validates the complete graph, resolves each Binding against its actual
source and enforces ownership, name reservations and delivery authorization.
An invalid export can therefore block the Plan without changing a local
Provider's decision about an otherwise valid Resource.

## 13. Replacing unfinished desired state

An operator may propose a new target even while the previous generation is
unfinished. ExpectedGeneration pins the current **desired** number. Use
ExpectedAbsence only when the Deployment does not exist. Compute from the last
confirmed baseline plus proven results of the incomplete generation. Show the
replacement in Plan. No cancel, force, special Import repair or CorrectivePlan.

At Commit recheck all of the following against execution admission:

- No active Execute and no completed or uncertain external mutation in the
  generation being replaced. A failed operation alone does not prove absence.
- Confirmed Resource and Workload state is unambiguous. Failed authentication,
  read-only Import or Reference checks and confirmed observations alone do not
  block replacement. Account for changed evidence since planning.
- Preserve confirmed groups, credentials, provenance, authority and reservations.
  Replace only unconfirmed bindings. Clean unneeded candidates and release only
  unused reservations protecting no confirmed or uncertain effect.

Return a typed reason on refusal. In one transaction mark the old generation
Superseded, accept the Plan, transfer eligible bindings and advance the desired
number monotonically. AppliedGeneration stays unchanged or absent until success.
For example, Applied 5 and Pending 6 become Applied 5, Superseded 6 and Pending 7.
A corrected acquisition with the same manifest can require a new generation.

Retain the superseded Plan, Commit and history. Block Execute, Resume, advance,
late completion and new delivery permissions from the replaced generation.
Replaying its original Commit cannot reactivate it. Preserve ADR-052's bounded
Workload correction after external changes. Resolve uncertain writes first.
Further partial-effect replacement and rollback are outside this decision.

## 14вЂ“17. One installation file and deterministic object choices

The optional workloads section defaults to create. An operator explicitly
selects adopt-or-create for mixed installations. Derive the exact Provider,
Placement, namespace, names and selected objects from the target. Preserve
nameOverride or the base name, with -runtime and -headless suffixes. Explicit
Workload settings override Placement defaults. Omit Ingress overrides to let
Placement select it. A disabled object outside Haby management is left untouched,
even if it still routes traffic. This is no retirement policy for managed objects.

| Situation at planning | Frozen action |
| --- | --- |
| Already managed by this Workload, matching UID and authority | Update under supported lifecycle rules |
| Required new object absent | Create |
| Unmanaged compatible Deployment, Service, headless Service or individual Ingress in adopt-or-create | Adopt |
| Unexpected existing object in create mode, incompatible identity or foreign ownership | Refuse |
| Existing ServiceAccount outside this Workload's authority | Refuse even in adopt-or-create |

Keep a stable dedicated ServiceAccount. Never remap a missing or replaced managed
UID as a new object. A name match alone is insufficient. Shared product Ingress,
referenced Secrets, ConfigMaps, volumes and pull credentials are outside takeover.
Do not require operators to enumerate object actions, GUIDs or observed UIDs.

## 18вЂ“24. Apply the target directly

Use one desired-state builder for Create, Adopt and Update. Remove the adoption
source enum, PreviousSource, the adoption-specific HabyDelivery mode and the
transition between them, including storage, API, CLI and dependent tests.
The first generation may immediately change the image. Configuration documents
alone determine Haby delivery. Prepare Resources, runtime identity, exact documents,
publication and permissions before applying the configured Deployment. Without
documents Haby does not manage the application's configuration source. The operator
stops the old manager and keeps any old source available until old consumers exit.

Observe required objects once during planning outside catalog transactions.
Freeze action, exact identity, UID where present and relevant observations.
Show names, actions, image changes and configuration implications before Commit.
Commit makes no Kubernetes calls. At execution check current authority, ownership,
UID, immutable fields and concurrency preconditions. Never silently switch Create
and Adopt after planning. Apply ownership metadata and supported target changes
including image, ServiceAccount and delivery in one conditional Deployment write
where possible, aiming for one rollout. Never delete and recreate to adopt.
Confirm the exact attempt from a sufficient response. Reconcile ambiguous results
using durable evidence and targeted reads, without traversing the entire graph.

Allow mixed reuse, Import, Reference, Provision, Adopt and Create where typed
capabilities and dependencies allow. Remove blanket restrictions on supported
environment entries, mounts, volumes and service-less Workloads. Preserve validation
of selectors, Service identity, supported fields and routing dependencies. Apply
section 13 only before actual or uncertain external mutations.

## Transition and evidence

After direct Plans (#380), deliver direct target-state adoption (#382) before
execution simplification (#381). Deliver the Workload Submit replacement (#391)
before Provider authoring guidance (#383) and block qualification (#384). Preserve
the pre-adoption and equivalent post-adoption measurements for comparison, with
behavioral verification as the acceptance criterion for #391.

Use one alpha contract. No legacy facades or parallel catalog model. Document
any fresh catalog requirement before rollout. Never reset data automatically.
Removing Haby metadata cannot undo external effects.

Measure comparable fresh and migration paths before and after, from manifest
import to Applied. Include old intake steps, isolate operator and Kubernetes
waiting, and report SQL count, elapsed time, repeat spread and implementation changes
in the block evidence. #391 has no timing, command-count or benchmarking gate.

Keep one primary real Kubernetes adoption path: old Deployment and Service to
the new image with authorized delivery, Applied and preserved UIDs. Cover action
selection in unit tests, conflicts and lost writes in adapter/recovery tests,
restart in focused integration and revocation in delivery tests. Preserve unrelated
business coverage. Retire obsolete PreviousSource fixtures with their code.
Carry unresolved #327 evidence forward explicitly. Full PostgreSQL qualification
still applies at block completion, nightly and release under #337.
