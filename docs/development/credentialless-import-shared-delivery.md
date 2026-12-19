# Credentialless import and shared delivery: code and review cards

> The original #334 and #335 cards below describe historical implementation
> requirements. [ADR-081](../adr/0081-resource-acquisition.md) supersedes their
> Resource Import contracts. The public usage and registration sections describe
> the current model.

Authority: [ADR-067](../adr/0067-credentialless-import-and-shared-resource-delivery.md),
ADRs 026/033/035/042/062/063/064/066 and current CONTRIBUTING/ROADMAP P3.
The coordinator publishes/deduplicates two issues and schedules them without
interrupting #319 or silently expanding #325/adoption. B depends on A; no new queue
priority is asserted by these cards. Issues: [A / #334](https://github.com/hamstix/haby/issues/334) and [B / #335](https://github.com/hamstix/haby/issues/335).

A extends protected intake already used by #311, rather than duplicating its
credential-bearing mixed-baseline import or #325's stage composition. B reuses the
shared authority and Reference delivery delivered by #293/#294 under #275; it does
not replace that authority model or close the #275 umbrella by implication.

## A. Public durable credentialless import (#334)

Goal: a registered typed adapter imports a Resource with no owned credential through
the supported public durable flow, without dummy material or invented credential owner.

Inspect ResourceImportPreparation, OperatorImportRequestBinding, OperatorImportRequests,
CreatePreparedOperatorImport, Host RPCs, codecs, request catalog, correction/replay
and Plan/group acceptance. Introduce an explicit capability-validated credentialless
variant and retain all credential-bearing checks. Preparation/staging persists exact
request identity and inputs; no SecretMaterial, ProtectedCredentialReference or Secret
row is created for this variant. Required adapter SystemAccess remains separately
authorized. Use current orchestration, exact Provider inputs and output confirmation.

Acceptance: public prepare/stage/link/Plan/Commit/Execute/lookup/replay and restart;
same-request changed inputs conflict; wrong scope, unsupported variant, supplied
material for no-credential input and missing required material refuse. Existing
physical identity/data/permissions remain unchanged. Confirm no fabricated ownership,
CREATE evidence or credential receipts, and unchanged credential-bearing import,
mixed-group and correction behavior. Exercise actual typed adapter dispatch and
persisted request state, not preseeded accepted rows. Shared delivery is B, not A.

Reviewer: trace every dereference of CredentialResource/slot/material and every
request state transition; inspect null/absent versus typed-variant handling, durable
exact replay, group completeness, authority, correction and output provenance.
No path may reinterpret credentialless as permission to bypass external checks.

### Public RPC usage

Call `CreatePlan` with the exact Environment and manifest revision and the
appropriate generation precondition. Put the complete member list and the
registered adapter's exact typed `input` in one `acquisitions.reference_groups`
or `acquisitions.adopt_groups` group, selecting the mode explicitly. Adopt
requires the adapter's equivalent managed lifecycle and exact ownership proof.
Set that group's `credentialless` variant to true. A format without the
explicit adapter capability refuses this variant.

Review the saved Plan and optionally check it before committing its exact Plan ID.
Repeat Commit with the same Plan ID to recover its original acceptance. Execute
the accepted generation explicitly. The group has no credential binding and
accepts no protected input. See the [direct acquisition guide](staged-resource-acquisition.md#public-operator-sequence).

## B. Shared ApplicationDelivery for Import/Provision outputs (#335)

Goal: one database Resource produces a connection string from confirmed database
output, exact Provider configuration, allowed Binding.options and an explicitly
authorized shared application secret. Depends on A's public credentialless intake.

Inspect ConfigurationResolutionPlan, formatter registration/binding, confirmed-output
queries, ConfigurationSharedUses capture, PostgreSqlConfigurationApplicationAuthorization,
static/runtime delivery and revocation consumers. Add explicit exact per-type/mode
capability admission and prove the full producer/output/Provider/secret chain for
Import and Provision. Do not simply delete Reference guards or trust adapter-supplied
scope. Preserve Reference semantics, immutable pins and shared-use authorization.

Acceptance: via public generic dispatch, import one existing database and provision
another under frozen naming; use one shared account and a typed driver builder to
deliver distinct connection strings. Confirm imported identity/data/credentials and
Provision occupied-name refusal. Secret resolution occurs only after exact document
and current shared-use authorization. No database connection during delivery.
Exercise special-character escaping, two consumers/databases, secret slot/version,
Provider/producer/output substitution, unsupported capability, unconfirmed effects,
revocation for both static/runtime delivery, replay/restart and alias/default drift.
Preview redacts the whole confidential node; diagnostics and ordinary persistence
contain no material. Existing Reference and owned ApplicationLogin paths still pass.

### Registering a shared delivery producer

A downstream Provider can keep one portable Resource and a Component Binding.
Its renderer definition names the exact Resource, output contract/key and typed
producer action. For each explicitly supported Provision, Adopt or Reference
action, override `SharedApplicationDeliverySlots(producer, options)` to return
only the exact named Provider ApplicationDelivery slots selected by normalized
options. The default capability is empty. The selection may contain zero, one
or several names. When selection depends on the Provider configuration, declare
only the required non-secret facts with `SharedApplicationDeliveryFactNames`.
Project those facts from the exact selected revision with the Provider codec's
`SharedDeliveryFacts` method and implement the three-argument slot selector.
The canonical render pin freezes these facts and the selected names. Implement
the renderer overload receiving the exact selected slots to build only those
confidential fields. See [Provider authoring](provider-authoring.md).

The renderer projects confirmed output and selected pinned settings into a
structured fragment. Each confidential field is its own deferred node, with one
exact named scope and SecretRef version. The binding verifies every node against
those immutable inputs. Document acceptance records those scopes against the
original attempt and management association. Static and runtime delivery
independently authorize document access and the complete selected set before
resolving material. A formatter receives only its own authorized material and
performs no external I/O.

The canonical render pin freezes the selected names. Registration changes cannot
retarget a frozen pin or give an old document additional authority. Exports also
require separate typed eligibility, and consumers select only an eligible subset.
For the precise API and current catalog boundary see the
[Provider authoring guide](provider-authoring.md) and [ADR-081](../adr/0081-resource-acquisition.md).

Reviewer: examine materialization AND every delivery authorization path, current
revocation versus historical receipts, exact provider-input/output association,
capability registration ambiguity, formatter purity and complete confidential-node
validation before the first secret read. Reject false shared ownership, fallback to
CREATE, changing credentials during import or a special database branch in core.

## Common constraints, validation and deliverables

No production database Provider or private product conventions in upstream. Use a
minimal typed test adapter through real public generic registration and dispatch;
its relevant external behavior must be observed, not replaced by fake success. Reuse
existing fixtures. No multi-Resource string joins, expression engine, Resource
exports, rotation/grants/ownership mutation/delete or Workload redesign.

Use asynchronous EF, separate arrange/act/assert DbContexts, provider-neutral shared
rows and typed payloads, source-generated JSON and explicit AOT metadata. Analyze
wire/catalog impact, do not reuse protobuf tags or edit merged migrations, and
document any explicit catalog requirement without resets or fabricated backfills.

Code agent returns a scoped draft PR, issue link, full SHA/tree, exact tests and
limits, public usage example, contract/catalog impact and known unperformed checks.
For regressions capture focused RED then GREEN. Run applicable fast tests, real
PostgreSQL targeted tests and fixed smoke, formatting/diff-check, affected published
AOT and current mandatory CI. Respect conservative full fallback; full regression
remains nightly and release qualification remains full. No new infrastructure campaign.

Independent reviewer inspects actual full-SHA diff, consumers, tests and CI against
issue, ADR-067, AGENTS, CONTRIBUTING and ROADMAP, not just developer summaries.
Order: acceptance/correctness; architecture/Provider neutrality and compatibility;
negative/boundary/regression tests; secrets/errors/determinism; unrelated scope.
No source edits, commits, push, comments or merge. Create and incrementally update
`D:/Projects/hamstix/tmp/code-reviews/PR<number>_<slice-name>.md` from review start.
Each actionable P0-P3 finding needs file/line, violated rule, concrete failure and
minimal correction/test. Separate confirmed defects, questions and unverified risks.
Finish with exact-SHA merge-readiness verdict and checks not performed. No duplicate
coordinator artifact downloads or runtime campaigns. Architect approval and verified
coordinator merge remain separate; these cards do not authorize bypassing checks.

## Consume an Application export

Use [ADR-073](../adr/0073-declarative-resource-exports.md) to expose a confirmed
Import or Provision output from its owning Application. The owner declares
`spec.exports` and the consumer declares an `application-export` Binding with the
exact owner, export and output contract. Select an existing document projection
or bind a configuration slot to the registered renderer through a Profile. The
Binding creates no Resource or login in the consumer.

1. Import the manifests in either order. Commit and execute the owner first and
   complete any required Workload advance until the owner is Applied.
2. Create the consumer's ordinary Plan in the same Environment. The Plan review
   shows the owner, export, contract and shared access. Check is optional.
   Commit checks the frozen source, including pending owner changes and current
   shared authorization. Create a fresh Plan if a pin has gone stale.
3. Execute the consumer and use its usual document delivery mechanism. A
   Workload uses its configured runtime recipient. A resource-only consumer
   obtains a grant for its exact document. A valid document credential and
   live `ApplicationDelivery` eligibility are each required.
4. To retire an export, remove or move all consumer Bindings, then apply those
   consumer generations. An accepted removal alone leaves the old Applied
   dependency active. An owner Commit that returns `exportInUse` lists the
   affected Applications. An image-only owner update with the same exact
   connection and authority preserves existing delivery.

Publishing exposes the connection to deployable Applications in the same
Environment. A consumer inherits the login's actual external privileges.
Limit the shared login where the Resource is managed. `SystemAccess` permits
Provider work only. A changed output or secret version requires a new consumer
Plan.

For Provider authors, opt the exact output contract into exports with the pure
`ExportApplicationDelivery` method. Return the exact `ApplicationDelivery`
scope named by the confirmed output only when it satisfies the requested
`accessProfile`. Leave unsupported profiles unavailable. Use the existing
shared renderer slot and resolution binding with the same scope. The catalog
checks the producer, attempt, association, sealed revision, secret reference
and current use independently. This method receives metadata and performs no
Provider I/O or secret-material lookup.
