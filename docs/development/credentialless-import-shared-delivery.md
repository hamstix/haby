# Credentialless import and shared delivery: code and review cards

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

Call `StageResourceImport` with `credentialless: true`, a new `request_id`, the target
`environment_record_id` and manifest `reference`, and the registered adapter's exact
`input_format` and nonsecret `input_json`. Omit `credential_material`, `credential_slot`
and `correction`. The stage returns a durable request. A format without the explicit
adapter capability refuses this variant.

Create the complete ChangeSet explicitly. For each member of this import group use
`IMPORT_USE_AND_RETAIN` and the staged `import_request_id`; leave the member's prepared
payload absent. Use the same Plan, Check, Commit and Execute operations as for the
credential-bearing flow. Lookup with `GetResourceImportRequest` returns the explicit
credentialless flag and no credential Resource ID. To replay staged preparation, keep
the same request ID, exact scope and nonsecret typed input. A credentialless request
does not participate in credential replacement or correction.

The catalog migration adds a mode discriminator and constrains completion to link a
credential stage only for credential-bearing requests. Existing requests preserve
their credential-bearing state. Downgrade refuses once any credentialless request has
been persisted, preserving request and linkage evidence.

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

A downstream Provider can keep one portable Resource and a Component binding.
Its renderer definition names the exact Resource, output contract/key and typed
producer action. For each supported Import or Provision action, override
`SharedApplicationDeliverySlot` to return the exact Provider ApplicationDelivery
slot. The default capability is absent. Reference keeps its existing behavior.

The renderer projects the confirmed identity and pinned settings/options into a
deferred node. Its resolution binding verifies the exact node against those
inputs and supplies the matching scope. Document acceptance records that scope
against the original attempt and management association. Static and runtime
delivery independently authorize document access and then revalidate current
shared use before resolving material. The formatter receives that material only
after authorization and builds the connection string without external I/O.

The canonical render pin records the optional slot for opted-in producers. Old
pins omit it and retain their original authority. A later registration cannot
retarget that slot or give an old pin shared-use authority. The output association
and shared-use rows retain provenance without a catalog migration, wire change or
reset.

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
