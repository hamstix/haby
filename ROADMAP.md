# Haby delivery roadmap

This roadmap tracks usable outcomes. The initial manifest foundation has been
delivered; configuration and bounded update/naming outcomes are established in P2.
P3 now delivers bounded authenticated image updates, corrective continuation and
staged Resource acquisition. Bounded adoption is integrated. Its remaining
qualification moves into P3.5 before Application parameters.

The delivery stages below reorganize existing commitments. They do not change
accepted ADRs, stabilize alpha contracts or claim general production readiness.
There are no calendar estimates. Each stage is delivered through narrow issues
and independently reviewable PRs.

## Current position

| Delivery milestone | Status | Observable outcome |
| --- | --- | --- |
| P1 - Resource provisioning pilot | Delivered within the isolated PostgreSQL pilot | Prepare an Environment, import an Application, Plan/commit/execute, create its database and generated application login, and grant database-owner access. |
| P2 - Application configuration | Functionally delivered within the bounded PostgreSQL profile | Generate exact configuration documents from applied Resource outputs and shared Profiles; let an explicitly authorized application client retrieve and use them. |
| P3 - Workload lifecycle | In progress. Initial deployment, bounded image updates and correction, and staged Resource acquisition are delivered. | Deploy an Application to Kubernetes, deliver its configuration, update it and safely remove its managed workload objects. |
| P3.5 - Architecture simplification | Accepted, implementation pending | Plan one Application directly and adopt existing objects into the target state. |
| P4 - Standard Providers | Planned | Add admitted standard integrations and extend PostgreSQL through complete tested application scenarios; upstream Redis implementation is excluded. |

P1 is a working checkpoint, not a claim that configuration delivery, all
Providers, general recovery or a complete production release are finished.
P3 is the current implementation focus after the bounded P2 checkpoints. P3/P4 ordering is the main delivery sequence; needed
Providers and narrow extension seams can be pulled forward for concrete adoption
requirements. Do not wait for P3 completion or public SDK packaging before
implementing a necessary adapter behind accepted boundaries.

The original M0-M8 capability decomposition and M2.1 work package are retained in
the [historical roadmap](docs/history/roadmap-before-delivery-milestones.md).
Their identifiers in ADRs and old issues remain valid historical references.
They are no longer the primary measure of delivery progress.

## P1 - Resource provisioning pilot

Status: delivered for one Haby instance, one Application per ChangeSet and the
accepted generation-1 PostgreSQL pilot.

- [x] Independent Domain/Manifest/Application boundaries, typed IDs and strict source-generated Application manifest parsing.
- [x] Deterministic validation, normalized immutable revisions, equivalent retries and version-content conflicts.
- [x] PostgreSQL catalog persistence, automatic startup migrations and current-build restart/backup/restore evidence.
- [x] Name-based Environment, administrative Secret and Provider bootstrap.
- [x] Immutable Provider configuration revisions, checked alias switching and exact pinned planning inputs.
- [x] Durable ChangeSets, Plans, desired generations, operation graphs and sequential execution.
- [x] Dispatch markers, honest uncertainty, no blind post-dispatch replay and explicitly consented standalone database-create recovery.
- [x] Stable generated application credentials, common outputs and Provider-neutral name reservations.
- [x] Five-step PostgreSQL database-owner path: create database, restrict PUBLIC, generate material, create login, apply owner/schema access.
- [x] Real application-password authentication and EF Core migration/operation evidence.
- [x] gRPC operator Host and API-only Native AOT habyctl, YAML contexts and safe text/JSON output.
- [x] Full operator path and one-command durable generation execution.

Evidence anchors: [five-step path](docs/development/120-five-step-operator-path.md),
[generation execution](docs/development/122-generation-execute.md), and merged
PRs [#119](https://github.com/hamstix/haby/pull/119),
[#121](https://github.com/hamstix/haby/pull/121) and
[#123](https://github.com/hamstix/haby/pull/123). Test evidence and manual rehearsal
limits must remain distinguishable; this list does not claim every failure was
manually rehearsed.

P1 deliberately does not include multi-Application admission, generation updates,
additional production Providers, role/access recovery, rotation, deprovisioning,
configuration delivery, HA or a stable public API. Those limits remain explicit,
not hidden unfinished foundation work.

## P2 - Application configuration

Status: functionally delivered within the bounded PostgreSQL profile. The
[P2 milestone](https://github.com/hamstix/haby/milestone/3) remains open, including
the operational cleanup remainder in [#174](https://github.com/hamstix/haby/issues/174).
A supported Application retrieves configuration and connects with its generated
credentials without manual assembly of connection settings.

### Delivered

- [x] Immutable format-neutral configuration values and confidential references.
- [x] Typed deferred formatting nodes and exact formatter metadata validation.
- [x] Pure static-template/ready-fragment composition with deterministic collision refusal.
- [x] Deterministic exact-number JSON and separate whole-value redacted preview.
- [x] Ordinary serialization refuses unresolved confidential nodes.
- [x] Environment Profile defaults, Application/Component whole-Profile exceptions and pure in-process expansion: [issue #126](https://github.com/hamstix/haby/issues/126), [expansion contract](docs/architecture/configuration-profiles-v1.md).

Evidence: [issue #124](https://github.com/hamstix/haby/issues/124),
merged [PR #125](https://github.com/hamstix/haby/pull/125) and the
[composition contract](docs/architecture/configuration-composition-v1.md).
Stored operator preview is delivered by issue #146 below; scoped confidential
delivery is available in the closed pilot through issue #148. Operator-admin
authentication and explicit local issuance are implemented in issue #150 below.

### Next slices

- [x] Accept Profile/assignment JSON, explicit static secret projections and configurationSlot in the evolving current Application v1alpha1: [ADR-038](docs/adr/0038-profile-json-contracts-and-explicit-secret-projections.md).
- [x] Implement strict Profile/assignment JSON parsing and immutable mapping, retaining secret projection declarations without enabling secret delivery: [wire contract](docs/architecture/configuration-profile-json-v1alpha1.md).
- [x] Implement configurationSlot in the current Application schema/DTO/normalized snapshot model, with normalized Bindings as the single source for Profile slots: [issue #130 and reset requirements](docs/development/130-binding-configuration-slot.md).
- [x] Persist exact immutable Profile revisions with side-effect-free import/exact read, strict internal snapshots and PostgreSQL reload/concurrency/backup-restore evidence: [issue #132](docs/development/132-profile-revision-persistence.md).
- [x] Expose Profile validation/import/exact revision metadata through generated gRPC, the operator Host and Native AOT habyctl: [issue #134](docs/development/134-profile-operator-path.md).
- [x] Persist/administer scoped Profile assignments ([operator path and evidence](docs/development/136-scoped-profile-assignments.md)) under [ADR-039](docs/adr/0039-scoped-profile-assignment-administration.md), with exact Component validation versions and optimistic concurrency.
- [x] Return complete normalized portable Profile declarations for exact-read JSON, retaining original audit and declared secret references without resolution: [operator path](docs/development/134-profile-operator-path.md), issue #138 under ADR-039.
- [x] Integrate frozen structural layouts/options, exact scoped assignment inputs and provenance into durable Plans/generations, with coherent capture and atomic freshness checks: [operator path and catalog implications](docs/development/142-frozen-profile-planning.md). Renderer compatibility, defaults, materialization and delivery remain pending.
- [x] Accept the first PostgreSQL renderer/formatter and closed timeout/commandTimeout/sslMode contract under [ADR-040](docs/adr/0040-postgresql-connection-rendering-and-consumer-options.md).
- [x] Implement adapter-owned Resource-output rendering, frozen typed consumer settings and pure deferred formatting for the confirmed PostgreSQL application-login output; [implementation and catalog boundary](docs/development/144-postgresql-connection-rendering.md). Production material resolution/delivery remains separate.
- [x] Accept immutable document materialization and stored redacted preview with name-based operator selection and optional explicit generation under [ADR-041](docs/adr/0041-configuration-document-materialization-and-preview.md).
- [x] Implement atomic/idempotent unresolved ConfigurationDocumentRevisions, exact output provenance and strict bounded codecs; no secret material or completed connection strings: [issue #146](docs/development/146-configuration-materialization-preview.md).
- [x] Expose name-based configuration materialize/get/preview through the operator Host and habyctl, resolving current fully applied desired generation once and supporting explicit-generation automation: [operator runbook](docs/development/146-configuration-materialization-preview.md).
- [x] Accept exact-document static delivery grants (non-expiring unless explicitly limited), one shared configurable Host endpoint and transient bounded secret resolution/formatting under [ADR-042](docs/adr/0042-authorized-configuration-delivery.md).
- [x] Implement authorized exact-revision delivery, access grant administration and the real client connection rehearsal; ordinary operator get/preview stay redacted/metadata-only: [pilot boundary and runbook](docs/development/148-authorized-configuration-delivery.md).
- [x] Accept static operator-admin tokens, explicit Host issuance/recovery (including temporary tokens and policy-selected Kubernetes exec/Job), registry credentials and protected default-on reflection under [ADR-043](docs/adr/0043-operator-access-tokens-and-bootstrap.md).
- [x] Implement operator-admin authentication, explicit local issuance/recovery, selected registry credentials and protected reflection without OAuth or complex RBAC: [issue #150 runbook](docs/development/150-operator-access-tokens.md).
- [x] Complete the core manual operator-to-application rehearsal at main b03058e: bootstrap, five-step provisioning, exact document delivery, real DDL/DML, authorization/revocation and restart. Runtime timeout assertions remain unperformed; the full checklist was PARTIAL, not a production-readiness claim.
- [x] Accept ordered rehearsal follow-ups and explicit Application-wide materialization with per-document atomicity under [ADR-044](docs/adr/0044-p2-rehearsal-follow-ups-and-application-materialization.md).
- [x] Add safe receiving-client setting assertions and correct misleading supported-graph/Resource-use diagnostics: [issue #152](https://github.com/hamstix/haby/issues/152), merged PR #153. The earlier manual runtime assertion remains unperformed; subsequent implementation/test evidence is separate.
- [x] Add Profile discovery and exact Profile revision-history listing; preserve exact assignment/planning references: [issue #154](https://github.com/hamstix/haby/issues/154), [operator runbook](docs/development/134-profile-operator-path.md).
- [x] Add one-request materialization of all Component documents for one server-selected Application generation, preserving per-document atomicity, idempotency and a truthful committed prefix on failure: [issue #156 operator path and bounds](docs/development/146-configuration-materialization-preview.md#explicit-application-materialization). Invocation remains explicit; batch access issuance and automatic Workload credential distribution are deferred.

### Bounded adoption prerequisites before the next P3 slice

- [x] Support explicit PostgreSQL `public` for a newly managed database/login pair
  under the existing owner policy, preserving standard schema ownership and exact
  evidence ([issue #247](docs/development/247-postgresql-public-schema.md)). This
  requires a fresh development catalog; it does not adopt an existing installation.

### Limited Application updates before P3

After the current P2 runtime/diagnostic, Profile discovery and Application-wide
materialization slices, implement a bounded sequential update path between
Application generations before starting Workload implementation.
[ADR-045](docs/adr/0045-application-generation-updates-and-resource-continuity.md)
accepts the update/Resource-continuity contracts. The first unchanged-Resource
reuse slice is implemented in [issue #158](docs/development/158-resource-reuse-generation-updates.md);
the unsupported-mutation safety checkpoint is verified in [issue #172](docs/development/172-resource-mutation-refusal.md).
Issue #174 completed the required integrated operator-update checkpoints on main 8b8785a; its overall report remains PARTIAL solely because temporary private-file cleanup was blocked. That operational remainder is separate from functional acceptance. The separate naming adoption prerequisite is delivered below.

- [x] Support one Application per ChangeSet with ExpectedGeneration preconditions, exact new Plan inputs, atomic desired-state acceptance and explicit execution of a reuse-only next generation from a fully applied baseline. Deferred apply remains separate.
- [x] Preserve stable identities and confirmed management of unchanged database/login Resources with the exact same Provider configuration revision. Reuse the existing database, role and credential through original confirmed evidence, without repeating creation, generation or privilege work. Catalogs without management records are not backfilled.
- [x] Admit the bounded #160 mixed update: reuse the unchanged managed PostgreSQL pair and create one independent unused standalone database on the same exact Provider revision. Later reuse retains direct original sources (pair=1, added database=2), without replaying old work. [Runbook and completion boundary](docs/development/158-resource-reuse-generation-updates.md#mixed-reuse-and-create-160).
- [x] Admit one independent database/application-login pair per update, reusing every previous managed Resource with exact Resource-scoped producers, isolated credentials and direct original sources ([issue #168](docs/development/168-independent-database-login-pair.md)). General dependencies on reused outputs remain unsupported.
- [x] Support adding/removing Components and local Bindings in a new ManifestRevision with the unchanged managed Resource set and exact Provider revision ([issue #162](docs/development/162-component-binding-generation-updates.md)). New Components/Bindings receive configuration; removed ones do not participate in the new generation. Kubernetes object creation/removal remains P3 work.
- [x] Admit retained removal and compatible same-key reintroduction of the #160 independent standalone database while keeping the managed pair declared, with explicit immutable generation membership, stable management/original source, unchanged data/privileges and retained name ownership ([issue #164](docs/development/164-retained-resource-reintroduction.md)).
- [x] Extend retained removal and compatible same-key return to both Resources of one independent database-owner pair while another original pair remains declared, preserving original source/evidence, names, credentials and old exact grants ([issue #170](docs/development/170-retained-independent-pair.md)). Half-pair/last-pair/all-Resource removal, ownership transfer, destructive deprovisioning and retained-name release remain unsupported.
- [x] Admit application-version and supported configuration changes; materialize exact new-generation document revisions while previous documents and grants remain scoped to their original revisions until explicit revocation.
- [x] Support configuration-only generations for the same ManifestRevision when explicitly accepting changed supported Profile/default inputs through a new Plan and Commit. Assignment/default changes alone never mutate accepted generations. [Issue #166 operator path and bounded evidence](docs/development/166-configuration-only-generations.md). Do not couple logging-profile changes to an Application release or promise hot reload in a running process; configuration delivery and P3 restart/rollout are separate concerns.
- [x] Verify refusal of unsupported existing-Resource mutations, including database-name changes, Provider-instance changes and credential substitution, at their actual import, planning and original-evidence boundaries ([issue #172 evidence matrix](docs/development/172-resource-mutation-refusal.md)). Saved alias changes stale existing Plans; new planning cannot authorize rebinding. Only explicitly supported adapter changes are admitted; no automatic data migration, rotation, replacement or destructive deprovisioning.
- [x] Prove the bounded integrated operator-update path through published Native AOT CLI and production Host under issue #174 at main 8b8785a: six generations, actual consumer settings/data, pair addition/retention/return, same-revision configuration changes, repeats/no-op, refusal and restart. Required operator checkpoints passed; private-file teardown remains an explicit operational remainder. Standalone/fault/lock/restore evidence stays separately attributed to automated tests; those scenarios were not independently repeated in this operator run.

Implement the checkpoint sequentially: first reuse unchanged Resources across
generations, then Resource additions and Component/Binding changes with retained
removals, then configuration-only generations, and finally P3 image rollout and
credential/configuration transfer. Detailed contracts require accepted ADRs before
implementation. The current update profile admits unchanged managed pair
reuse plus one independent standalone database addition per update, and changed Component/local Binding sets over unchanged managed Resources,
with a new ManifestRevision, plus explicit same-revision acceptance of changed supported Profile/assignment/default inputs. Bounded standalone and complete independent-pair removal/reintroduction retain direct original provenance even through multiple absent generations. One new independent database/login pair per update is also supported; new logins on existing databases and general dependencies on reused outputs remain refused.

This checkpoint supplies the update foundation for P3 rollout; it does not claim
arbitrary Resource evolution, destructive Application/data deletion, automatic
credential rotation, multi-Application orchestration or production readiness.

Exit evidence:

- Two Components use the same application login/SecretRef with different permitted consumer settings.
- Environment Profiles provide shared layout, logging and telemetry without mandatory individual assignments.
- A scoped Profile revision replaces the inherited whole Profile; no implicit JSON overwrite or enumeration-order precedence.
- Saved document revisions use exact generation/output/Profile/renderer inputs and survive restart.
- Ordinary preview, diagnostics, logs and metadata contain no credential material or completed confidential connection string.
- An explicitly authorized client retrieves its exact configuration and connects to the real database.
- Rendering/retrieval does not provision, regenerate credentials, silently advance generations or change accepted inputs.
- Limited updates preserve existing data and credentials, create only admitted new Resources, retain external resources under explicit ownership when their declarations are removed, and accept configuration-only generations without changing ManifestRevision.

P2's first executable path remains static JSON/local Bindings. Profile parameters,
Liquid/parameter execution (subject to the mandatory pre-P4 architecture checkpoint below), YAML/text execution, selectors, broad rollout and
cross-Application exports are later slices unless a concrete pilot requirement
explicitly changes that scope. Kubernetes Runtime Identity is not required to
prove the initial separately scoped retrieval route. The authenticated
operator API must never become an unrestricted configuration-reveal endpoint.

Authority: ADR-017/018/034/035/036/037.

### Shared-system naming adoption prerequisite before P3

- [x] Accept [ADR-048](docs/adr/0048-environment-scoped-resource-naming.md): logical Resource declarations, immutable exact/prefixed naming policies selected on Environment-to-Provider bindings, adapter-owned physical names, frozen Plan inputs and no implicit renaming or cross-catalog adoption.
- [x] Implement [issue #175](https://github.com/hamstix/haby/issues/175): neutral immutable policy administration and exact conditional binding selection, frozen planning/freshness inputs and PostgreSQL database/generated-login resolution. Literal exact mode remains available; unsupported existing/retained name changes refuse. No Liquid/parameter engine or Provider-specific catalog fields. [Contract and alpha catalog boundary](docs/architecture/resource-naming-v1alpha1.md).
- [x] Prove two independently bootstrapped authenticated Hosts/catalogs importing identical Application bytes against one disposable PostgreSQL server with staging_ and staging_shard_, Native AOT CLI administration/execution, actual delivery/database access, unchanged update/retention/return and safe overlapping-prefix/external-name conflicts. Reservations remain catalog-local; prefixes are not access control. [Evidence inventory and remaining boundaries](docs/development/175-environment-resource-naming.md); final-HEAD validation is recorded in draft PR #176.

This is a concrete P2 adoption extension, scheduled before Workload implementation;
it does not reopen general Resource relocation, rotation or distributed coordination.
The previous operator rehearsal did not establish this capability; issue #175 adds
the separate naming and shared-system evidence without claiming P3 rollout.

## P3 - Workload lifecycle

### Accepted incremental Resource adoption sequence

[ADR-064](docs/adr/0064-composable-resource-acquisition-transitions.md) extends the
existing transition planner rather than adding Provider-combination exceptions.
The required sequence after #292 is delivered by merged PRs #309, #311 and #312:

- [x] [A / #303](https://github.com/hamstix/haby/issues/303): common Resource delta, per-Resource Provider resolution and unchanged
  imported reuse plus new Reference Resources in an Applied configuration-only Application.
- [x] [B / #304](https://github.com/hamstix/haby/issues/304): add ImportUseAndRetain through typed protected credential intake to the
  Applied mixed state, preserving existing provenance, credentials and authority.
- [x] [C / #305](https://github.com/hamstix/haby/issues/305): initial ImportUseAndRetain + Reference composition without a preliminary
  PostgreSQL-only revision, using the same public pipeline and group completion.

[Code and independent-review tasks](docs/development/resource-transition-composition.md)
define acceptance. A alone is not completion. No general UPDATE, existing Provider/
credential replacement, removal or Workloads are added by this sequence. Reference
retirement is scheduled separately in #301 after #386 and does not block #292 or this sequence.
Production additional Providers remain downstream. This bounded sequence does not complete P3.
This explicit order supersedes earlier conflicting adoption queue descriptions.


Status: in progress. Authenticated operator Plan/Check/Commit, explicit initial
submission, exact observation and bounded wait/batch are delivered for the two
supported initial shapes. [#319 / PR #333](https://github.com/hamstix/haby/pull/333)
delivers bounded image/ApplicationVersion UPDATE and fenced corrective continuation,
including retirement before Applied. [#325 / PR #342](https://github.com/hamstix/haby/pull/342)
delivers protected Import and Reference acquisition followed by a separate authorized
Workload advance of the same generation. Bounded settings and configuration
corrections are delivered. General lifecycle and full removal rehearsal remain open.

The checklist separates implemented bounded slices from remaining lifecycle work.
Earlier slice guides retain their original exclusions and evidence; later completed
items below supersede those exclusions only for their explicitly implemented scope.

- [x] Accept the first Workload foundation packet under [ADR-046](docs/adr/0046-kubernetes-workload-foundation-and-rollout-stages.md): unified deployment planning/execution, Kubernetes-specific contracts with neutral core/storage, exact inputs, staged readiness and mandatory retirement cleanup. This is design acceptance, not implementation.
- [x] Accept Workload declaration and Placement selection rules under [ADR-047](docs/adr/0047-kubernetes-workload-declarations-and-placement.md): immutable Placement revisions, Environment defaults, Application/Component selection, explicit placementRef, bounded overrides, named ports and capability refusal. This is architecture acceptance; implemented contract, administration and bounded runtime slices are listed below.
- [x] Accept [ADR-054](docs/adr/0054-p3-workload-contracts-and-typed-images.md): image.name with exact ApplicationVersion/static tag or full reference, Placement registry/prefix, independent containerName default app, explicit defaults/document selection and distinct exact Provider resolutions.
- [x] Accept [ADR-055](docs/adr/0055-p3-implementation-closure-and-coordination.md): Environment-scoped Providers and alias-scoped Placement selection, namespace authority, explicit credentials/preflight, durable publication/revoke, configurable load defaults, distinct wait/resume, 200-member batch bound, retirement marker and coordinator discretion. Design acceptance only.
- [x] Implement [issue #177](https://github.com/hamstix/haby/issues/177): closed current Workload/Placement contracts, placementRef normalization/snapshot preservation, typed immutable models and pure scoped/default/override/name/image resolution with exact Provider inputs. Merged [PR #178](https://github.com/hamstix/haby/pull/178) delivered pure planning; bounded operator admission is now implemented below.
- [x] Specify closed JSON and pure reusable placement inheritance/overrides ([contract matrix](docs/architecture/kubernetes-workload-placement-v1alpha1.md); no executor): existing namespace (normally shared per Environment), container/image/ports/env/resources, replicas/strategy/rollout, startup/liveness/readiness probes, nodeSelector, imagePullSecrets and existing ConfigMap/Secret/PVC mounts with optional/readOnly/subPath semantics. Explicit Development Recreate and Production RollingUpdate settings are configuration choices, not Environment-name inference.
- [x] Add authenticated exact Kubernetes Provider JSON preparation, access-only preflight and alias CAS through Host/habyctl ([issue #204 runbook](docs/development/204-kubernetes-provider-administration.md)). This checks authentication without a selected namespace; Placement/capability admission and executable Workloads remain separate.
- [x] Complete issue #179 API-only Kubernetes qualification with the strict factory, pinned client/API compatibility checks and isolated evidence under PR #180. Qualification is not a production SDK adapter or executable Workload support.
- [x] Persist/administer exact immutable Placement revisions through authenticated validate/import/get, with Environment + Provider-alias scope, complete portable JSON, retry/concurrency/restart/restore and Native AOT operator paths: [issue #181 runbook](docs/development/181-placement-revisions.md). Preparatory import changes no selections or desired state.
- [x] Implement exact named/scoped Placement selections with conditional updates and operator exact reads: [issue #183 runbook](docs/development/183-placement-selections.md). Selection metadata changes no accepted Plan or generation.
- [x] Persist authoritative declaration-keyed exact Provider input sets in Plans/generations ([issue #185 contract](docs/development/185-durable-provider-input-sets.md)), preserving the explicit Resource-pilot restrictions. This slice alone enabled no Workload admission or effects; subsequent slices are listed below.
- [x] Persist evidence-bearing ResourcesReady checkpoints for admitted Resource-only generations through one completion boundary ([issue #187 contract](docs/development/187-resources-ready-checkpoints.md)). Preserve original provenance, audited recovery and confirmed effects; subsequent Workload-stage extensions are listed below.
- [x] Complete the evidence maintenance sequence: [PR #194](https://github.com/hamstix/haby/pull/194) hosted entrypoint, [PR #196](https://github.com/hamstix/haby/pull/196) fixture isolation, [PR #198](https://github.com/hamstix/haby/pull/198) explicit suites and [PR #199](https://github.com/hamstix/haby/pull/199) bounded failure evidence. The earlier #191 proposal/PR #192 was superseded and is not implemented on main. These changes do not implement Workload runtime stages.
- [x] Implement the [issue #200 bounded Deployment kernel](docs/development/200-deployment-kernel.md): strict explicit transport, closed intent/receipts, one-shot create, conditional keyed update and separate read-only uncertain observation. The stateless kernel alone grants no durable authority. Internal durable CREATE intent/dispatch linkage is delivered by [PR #203](https://github.com/hamstix/haby/pull/203) ([issue #202 guide](docs/development/202-durable-workload-intents.md)).
- [x] Implement durable exact Placement capture, initial unchanged-Resource mixed CREATE and explicit empty ResourcesReady for initial Workload-only generations: merged [PR #203](https://github.com/hamstix/haby/pull/203) and [PR #207](https://github.com/hamstix/haby/pull/207) ([empty-stage guide](docs/development/206-workload-only-empty-resource-stage.md)). Internal Submitted/Ready checkpoints follow below.
- [x] Implement bounded initial Deployment CREATE, with and without selected runtime configuration: [PR #203](https://github.com/hamstix/haby/pull/203) and [PR #224](https://github.com/hamstix/haby/pull/224). This is an internal runtime boundary, not full supported-contract execution.
- [ ] Complete the accepted Deployment field contract and explicitly selected Service and headless Service (allowed together), plus individual Ingress controlled by placement. No compulsory bundle, arbitrary PodSpec/YAML or ownership of referenced objects; shared product routing remains separate.
- [x] Accept [ADR-049](docs/adr/0049-kubernetes-object-ownership-and-uncertain-writes.md): stable applicationId-componentId-workloadId names with optional nameOverride, exact UID/ownership, bounded managed fields, conditional JSON Patch, conflicts and evidence-based observation after uncertain writes. This is architecture acceptance, not implementation.
- [x] Implement bounded Deployment write/observation contracts and uncertain CREATE recovery, plus owned ServiceAccount/configured Deployment inventory: [PR #201](https://github.com/hamstix/haby/pull/201), [PR #203](https://github.com/hamstix/haby/pull/203), [PR #212](https://github.com/hamstix/haby/pull/212) and [PR #224](https://github.com/hamstix/haby/pull/224). The conditional UPDATE kernel is not durable Workload UPDATE admission.
- [ ] Complete ADR-049 inventory and closed effect contracts for the remaining supported fields/companion objects, durable updates and deletion. Validate kind-specific names and headless suffixes without truncation; no foreign-object adoption, implicit rename/recreation or companion-object cascade. Prove against a real Kubernetes API.
- [x] Implement internal pre-Applied exact document preparation under [issue #208](docs/development/208-preapplied-workload-configuration.md), with original Resource proof, stable recipient associations and unchanged public/executable guards. Merged [PR #210](https://github.com/hamstix/haby/pull/210) establishes this preparation boundary; subsequent identity/publication/CREATE slices are listed below. Static Profile configuration-secret execution under [ADR-057](docs/adr/0057-profile-configuration-secret-delivery.md) is delivered by [#209 / PR #242](https://github.com/hamstix/haby/pull/242), including exact frozen secret versions and authorized delivery.
- [x] Implement internal stable Workload identity and owned ServiceAccount/binding preparation after complete exact documents ([issue #211](docs/development/211-stable-workload-runtime-identity.md)). Merged [PR #212](https://github.com/hamstix/haby/pull/212). Binding alone grants no access; publication and configured CREATE are separate implemented slices below, and operator submission follows below.
- [x] Complete the supported bounded ResourcesReady в†’ configuration/access в†’ submission в†’ readiness в†’ retirement в†’ Applied paths. [#237](docs/development/237-initial-retirement-applied.md) covers initial finalization, [#319 / PR #333](https://github.com/hamstix/haby/pull/333) covers image updates and correction, and [#325 / PR #342](https://github.com/hamstix/haby/pull/342) separates protected acquisition from authorized Workload advance. Preserve the Resource-only path and ordinary fully-applied configuration selection.
- [x] Accept [ADR-051](docs/adr/0051-workload-readiness-wait-and-retirement.md): exact readiness, bounded server-side wait/resume, product-upgrade and CI batch waiting, mandatory planned retirement before AppliedGeneration, and recovery by observation after external repairs. Design acceptance, not implementation.
- [x] Expose bounded submission without waiting through authenticated Host/generated RPC and API-only habyctl for the two supported initial shapes: [#229 / merged PR #230](https://github.com/hamstix/haby/pull/230), [submission guide](docs/development/229-operator-workload-submission.md). Staged documents/identity/publication/CREATE retain durable partial progress, observation-only uncertainty and immutable principal attribution. Historical Submitted is distinct from current rights and readiness. Bounded wait/batch and initial Applied are delivered below.
- [x] Expose exact-generation readiness observation, explicit expired-attempt renewal and bounded product/CI batch observation under ADR-051 ([single-generation guide](docs/development/233-operator-readiness-observation.md), [batch guide](docs/development/235-batch-readiness-wait.md)). CLI uses one Host RPC and never contacts Kubernetes; original rollout deadlines, immutable request history and current-rights checks remain effective. Later completion boundaries are listed below.
- [x] Accept [ADR-053](docs/adr/0053-forward-correction-without-rollback.md): forward correction through explicit desired generations, without automatic or dedicated rollback. Historical revisions/earlier images remain explicitly selectable under current admission rules, never as reversal of external effects. Keep the bounded ADR-052 incomplete-rollout path.
- [x] Accept [ADR-052](docs/adr/0052-corrective-generations-for-incomplete-workload-rollout.md): explicit corrective generation after confirmed ResourcesReady, with no uncertain writes and before retirement, atomic executor handoff, direct original Resource evidence and accumulated inventory. This narrow P3 exception to ADR-045 is implemented for the bounded image-only Host path below.
- [x] Deliver bounded ADR-052 image-only Host correction in [#319 / PR #333](https://github.com/hamstix/haby/pull/333), building on [#318 Plan/Check](docs/development/318-corrective-planning.md). Accept a corrective Commit only with authenticated continuation and durable fencing. Reuse direct original Resource proof, preserve accumulated inventory and require safe retirement before Applied. No rollback or adoption is included.
- [x] Deliver bounded settings/configuration correction in [#321](https://github.com/hamstix/haby/issues/321) and the API-only update CLI and rehearsal in [PR #354](https://github.com/hamstix/haby/pull/354).
- [x] Accept [ADR-050](docs/adr/0050-kubernetes-runtime-identity-and-configuration-publication.md): stable per-ManagedWorkload ServiceAccount/binding, service-account-bound TokenReview, separate exact-document publication/revocation and bounded mass startup. Old Pods may request newer explicitly published revisions; materialization alone grants no access. Design acceptance, not implementation.
- [x] Implement the bounded ADR-050 initial identity/publication/delivery/client/projected-token path through the completed slices below. Audience, restore/clone identity and operator boundaries are documented in the [mechanism guide](docs/architecture/kubernetes-runtime-configuration.md) and slice guides. Bounded cross-generation rollout and retirement are delivered by #319 within its image-only scope.
- [x] Persist friend-only exact runtime publication/revocation metadata with immutable intent receipts, conditional permission lifecycle and terminal binding revoke: [issue #213 guide](docs/development/213-runtime-configuration-publication.md). Merged [PR #214](https://github.com/hamstix/haby/pull/214); authentication, delivery and configured CREATE follow below, without conflating publication history with current authority.
- [x] Add internal exact-binding Kubernetes TokenReview authentication with original identity proof, a fresh binding lifecycle check and validated shared Host admission: [issue #215 guide](docs/development/215-runtime-tokenreview-authentication.md). Merged [PR #216](https://github.com/hamstix/haby/pull/216). Authentication grants no document permission; subsequent delivery and projected-file integration remain separately authorized.
- [x] Deliver exact published configuration through the independent runtime RPC with online identity authentication, fresh metadata-only publication authorization and bounded transient application-material resolution: [issue #219 guide](docs/development/219-runtime-configuration-delivery.md). Merged [PR #220](https://github.com/hamstix/haby/pull/220). P2 static delivery stays separate; startup, configured CREATE and readiness are separate slices below. Passing evidence must be attributed to its exact source; the post-P4 load rehearsal remains pending.
- [x] Fetch all exact mandatory documents before primary application startup, rereading projected credentials per attempt with bounded temporary retry/backoff/jitter and one total deadline: [issue #221 guide](docs/development/221-runtime-startup-client.md), merged [PR #222](https://github.com/hamstix/haby/pull/222). This does not promise a stable public SDK, hot reload or the deferred load capacity.
- [x] Implement bounded friend-only initial configured Deployment CREATE with frozen Placement endpoint/trust, exact non-secret bootstrap and complete owned token projection: [issue #223 guide](docs/development/223-configured-deployment-bootstrap.md). Merged [PR #224](https://github.com/hamstix/haby/pull/224). Operator submission is delivered separately by PR #230, observation/batch by #233/#235 and bounded initial retirement-aware Applied by #237. Internal readiness follows below. Executable inventory is distinct from exact-source passing evidence.
- [x] Implement friend-only exact confirmed Deployment observation and audited expired-attempt resume: [issue #225 guide](docs/development/225-deployment-readiness.md). Merged [PR #226](https://github.com/hamstix/haby/pull/226). Per-Workload deadlines and truthful Submitted/Ready evidence persist; #233/#235 add bounded public observation/batch and #237 adds initial empty-retirement Applied completion. Executable coverage is distinct from exact-source passing evidence.
- [x] Admit the two supported initial Workload desired-state shapes through authenticated operator Plan/Check/Commit ([issue #227 guide](docs/development/227-operator-workload-admission.md)). Merged [PR #228](https://github.com/hamstix/haby/pull/228). These admission calls perform no submission; explicit submission is implemented separately by PR #230 above. Bounded public observation/expired-attempt renewal and batch are delivered by #233/#235; #237 adds initial retirement-aware Applied completion.
- [x] Add authenticated exact-generation readiness observation and explicit expired-observation renewal through Host/generated RPC and API-only CLI ([issue #233 guide](docs/development/233-operator-readiness-observation.md)). This staged boundary preserves historical/current authority and original deadlines; #235 adds bounded product/CI batch observation and #237 adds initial empty-retirement Applied completion. Exact-source passing evidence is recorded separately.
- [x] Carry typed CPU/memory requirements from exact Placement or whole Workload overrides through initial CREATE, confirmation, restart and readiness ([issue #243 guide](docs/development/243-deployment-resource-requirements.md)). Stateless conditional patch supports owned leaf changes/removals.
- [x] Execute existing named ports and startup/liveness/readiness probes in both initial Deployment shapes ([issue #245 guide](docs/development/245-deployment-ports-probes.md)), preserving exact frozen values, keyed ownership and real controller readiness. Changing ports/probes during UPDATE and Service exposure remain separate.
- [x] Implement validated operator-configurable TokenReview concurrency/rate/queue/timeouts ([PR #216](https://github.com/hamstix/haby/pull/216), [Host settings](docs/development/215-runtime-tokenreview-authentication.md#host-settings)) and client startup/retry settings ([PR #222](https://github.com/hamstix/haby/pull/222), [client options](docs/development/221-runtime-startup-client.md#validated-startup-options-and-bounds)), including frozen Placement client settings in [PR #224](https://github.com/hamstix/haby/pull/224), under ADR-055. Ordinary CI covers fast deterministic correctness, cancellation/revocation/identity, token rotation and real API validation plus existing mandatory gates. Preserve bounded queue/memory/credential lifetimes, no positive cache and the total client startup deadline with backoff/jitter. Separate mass-start qualification is deferred until after P4; it does not gate P3 completion or current runtime-delivery acceptance.
- [x] Add independent whole-group named-port/probe defaults from exact KubernetesPlacement, preserving authored absent/empty groups, pure effective-reference validation and frozen initial CREATE/readiness inputs ([#248 / PR #250](https://github.com/hamstix/haby/pull/250), [guide](docs/development/248-placement-ports-probes-defaults.md)). Assignment changes require explicit new Plans. Updating those groups remains outside the image-only scope.
- [x] Support bounded authenticated image/ApplicationVersion UPDATE through a new accepted desired generation with observable completion and safe failure behavior ([#319 / PR #333](https://github.com/hamstix/haby/pull/333)).
- [ ] Separate desired replicas from suspend/resume and temporary operational overrides.
- [ ] Plan Application/Component removal and workload cleanup explicitly; apply Resource retain/orphan/delete policy only when that capability is implemented and authorized.
- [ ] Implement explicit cleanup for removed Components/Bindings: remove only owned obsolete Workload objects and revoke superseded document grants after the accepted rollout/retirement boundary. Track partial failure/retry and protect still-running recipients; do not delete retained databases/roles or infer cleanup from a P2 declaration removal. No automatic cleanup is claimed before this path is implemented.
- [ ] Prove install -> configure -> deploy -> update -> remove on a real disposable/test cluster, including restart and partial failure.

Exit evidence: an operator can deploy, inspect, update and remove the chosen
application through supported interfaces. Explicit object ownership prevents
accidental removal of unrelated objects. Workload removal does not implicitly
drop a still-declared database or rotate credentials.

Kubernetes is the first and only supported Workload runtime in this scope;
its declarations/implementation may be Kubernetes-specific. Shared deployment
logic and persistence stay independent of Kubernetes client types and fixed object
structure; additional runtime abstractions require actual demand. A Kubernetes
Provider/reconciler is an integration. Haby still uses PostgreSQL as its default
source of truth; Kubernetes is not a mandatory runtime for hosting Haby. A CRD
operator, leader election and Kubernetes-only storage mode are separate later
capabilities, not prerequisites for this milestone.

- [x] Accept [ADR-060](docs/adr/0060-explicit-kubernetes-provider-tls-policy.md): explicit Kubernetes Provider TLS trust/revocation policy, unchanged omitted Online default and an explicit fresh-catalog format-2 transition.
- [x] Implement explicit Kubernetes Provider TLS policy under [#261 / PR #277](https://github.com/hamstix/haby/pull/277), including production client and frozen-input paths and controlled TLS evidence ([guide](docs/development/261-kubernetes-provider-tls.md)). This TLS slice precedes bounded image-only UPDATE and correction. The integrated lifecycle rehearsal remains open. Historical unexplained TLS failures remain separately recorded; completion is not a claim that every historical cause was fixed.

- [x] Accept [ADR-061](docs/adr/0061-focused-development-and-final-qualification.md) and its latest amendment. The earlier #297 targeted/smoke policy is historical. The installed #337 policy below governs current PR and Merge qualification.
- [x] Retire [#263](https://github.com/hamstix/haby/issues/263) as superseded by #337. Its former full-before-every-merge policy is superseded and is no longer an execution prerequisite.

### Accepted staged acquisition and pre-P4 architecture checkpoint

- [x] Accept [ADR-065](docs/adr/0065-explicit-resource-stage-before-workload-advance.md): one full immutable Application revision, one deployment/generation and full frozen Plan; explicit protected Import/Reference Resource stage, then separately authorized Workload advance of that same generation. ResourcesReady is not Applied. Architecture acceptance is not implementation.
- [x] Deliver [#325 / PR #342](https://github.com/hamstix/haby/pull/342) after full #319 activation. Stage protected Import and legitimate Reference using one immutable revision, frozen Plan and deployment generation. Exact Resource proof establishes ResourcesReady with Applied unset. A separate authorized Submit advances Workloads for that generation without copying or stripping the manifest. See the [staged acquisition guide](docs/development/staged-resource-acquisition.md).
- [x] Accept [ADR-070](docs/adr/0070-application-parameters.md) for Application parameters. One definition, Component defaults, two operator scopes, atomic object replacement and explicit JSON projections. No Liquid or Environment-wide assignments.
- [x] Deliver [Application parameters](docs/development/application-parameters.md) through #373–#377. [PR #404](https://github.com/hamstix/haby/pull/404) qualified typed delivery across updates and published [operator guidance](docs/development/application-parameter-assignments.md).
- [x] Accept [ADR-073](docs/adr/0073-declarative-resource-exports.md) for declarative Resource exports between Applications.
- [x] [#405](https://github.com/hamstix/haby/issues/405) Implement same-Environment exports through `spec.exports` and `application-export` Bindings. Resolve confirmed outputs from the Applied owner, pin dependencies in the consumer Plan, enforce shared application credential and delivery checks, and protect active consumers. Use ordinary automated deployments without a separate grant step.
- [x] Accept [ADR-074](docs/adr/0074-developer-configuration-pull.md) for developer configuration snapshots.
- [ ] After #405, [isolate Resource Provider inputs and simplify PostgreSQL (#410)](https://github.com/hamstix/haby/issues/410) under [ADR-075](docs/adr/0075-provider-isolation.md). Haby supplies only the operation group and direct dependencies. Preserve local planning and reuse when unrelated Resources or Bindings change.

- [ ] After #410, deliver [habydev pull (#408)](https://github.com/hamstix/haby/issues/408) as a Native AOT .NET Tool. Resolve only the current Applied configuration with Environment-scoped developer access. Keep personal contexts in `~/.haby/dev.yaml` and one shared Component map in `.haby/development.json`. Overwrite only Git-ignored, untracked files without printing secrets.

### Accepted existing Workload adoption and Resource authority

- [x] Original decision in [ADR-066](docs/adr/0066-workload-adoption-and-explicit-resource-authority.md): one installation-neutral full Application revision and migration Plan with Resources, existing Deployment/Service/individual Ingress adoption, and new ServiceAccount/Headless Service under the original policy, revised by ADR-071. Preserve baseName/nameOverride conventions, exact UID/network identity, conditional field updates and forward correction. Shared product Ingress and per-object name overrides are excluded.
- [x] Accept explicit capability-checked Resource management-authority transfer in the same Plan. Import remains observational and Imported provenance/credentials remain original; deletion is separately authorized and default-retained. Acceptance grants no new rotation/ALTER/deletion implementation and no automatic upgrade of existing imports.
- [x] Deliver explicit Resource authority in [#328 / PR #343](https://github.com/hamstix/haby/pull/343) after #319 and #325. A registered management capability requires explicit acceptance in the same Plan and exact original attachment proof. Acquisition provenance and Retain policy stay separate. Focused local evidence covers the opt-in grant. Hosted qualification covers the inherited configured path; this slice adds no management effects.
- [x] Deliver bounded adoption planning in [#329 / PR #345](https://github.com/hamstix/haby/pull/345) and durable adoption and dependency creation in [#330 / PR #346](https://github.com/hamstix/haby/pull/346).
- [x] Integrate the public migration path in [PR #347](https://github.com/hamstix/haby/pull/347).
- [ ] Carry unresolved [#327](https://github.com/hamstix/haby/issues/327) qualification into #379 and #384. The previous-source transition is retired in the target design.
- [ ] Qualify the full public migration against existing PostgreSQL and real Kubernetes objects, preserving data/passwords, object UIDs and Service network identity; cover explicit authority, drift, partial progress, uncertainty and restart. Architecture acceptance is not runtime or P3-completion evidence.

### Accepted credentialless import and shared database credentials

- [x] Accept [ADR-067](docs/adr/0067-credentialless-import-and-shared-resource-delivery.md): one Resource with confirmed physical identity, exact Provider configuration and explicitly permitted shared ApplicationDelivery; typed driver formatting resolves material only at authorized delivery. No separate access Resource or multi-output expression mechanism.
- [x] Deliver #334 credentialless import in [PR #357](https://github.com/hamstix/haby/pull/357).
- [x] Deliver #335 shared delivery from confirmed producers in [PR #358](https://github.com/hamstix/haby/pull/358).

### Accepted PostgreSQL qualification policy (2026-12-01)

- [x] Accept the latest [ADR-061 amendment](docs/adr/0061-focused-development-and-final-qualification.md): NO PostgreSQL integration in individual-PR CI or merge qualification, including targeted/smoke and sensitive/unknown full fallback. Other non-PG checks remain unchanged; local focused PostgreSQL is optional diagnostic work.
- [x] Implement [#337 / PR #339](https://github.com/hamstix/haby/pull/339) across ordinary/reusable workflows and installed Merge controls. Keep the 120-minute PostgreSQL test limit and same-candidate failed-peer cancellation. Full nightly, agreed large-block completion and release/install routes remain available. There is no per-issue PostgreSQL gate.
- [x] Verify current routing in [PR #333](https://github.com/hamstix/haby/pull/333) ordinary CI and [installed Merge run 46797316320](https://github.com/hamstix/haby/actions/runs/46797316320), subsequently in [PR #342](https://github.com/hamstix/haby/pull/342). Applicable non-PostgreSQL gates passed and PostgreSQL was skipped by policy. Retained full routes were inspected in source; these runs provide no full PostgreSQL or release qualification credit. See the [qualification policy and review card](docs/development/postgresql-block-qualification.md).

### P3 delivery checkpoints

- [x] Deliver ordinary and mixed renderer outputs under ADR-036 in [PR #353](https://github.com/hamstix/haby/pull/353) and [PR #356](https://github.com/hamstix/haby/pull/356). Public CLI composition and Provider status are delivered. Shell completion and Reference retirement (#301) remain separate.

- [x] Expose public Native AOT command composition and typed context resolution,
  retaining upstream root commands and a downstream registry parent: [#292 / PR #302](https://github.com/hamstix/haby/pull/302).
- [x] Add downstream-preserving config adapters, safe views, configurable paths and
  a public external AOT example ([composition guide](docs/development/292-public-cli-composition.md)).
- [x] Show contextual help for bare command groups without resolving configuration,
  endpoints or credentials ([#292 guide](docs/development/292-public-cli-composition.md)).
- [ ] Add explicitly installed Windows/Linux shell completion from the composed
  command tree; #292 does not claim shell completion.

Accepted Deployment priority: implement bounded ApplicationVersion/image
updates under [ADR-058](docs/adr/0058-bounded-deployment-image-updates.md), before
Service, headless Service and individual Ingress. Those objects remain in P3.

- [x] Admit and freeze bounded image-only updates internally from Applied=Desired,
  with proven Resource reuse and exact prior/target inventory: [#252 / PR #254](https://github.com/hamstix/haby/pull/254).
  Public image-only activation followed in #319.
- [x] Implement internal generation-specific configuration, stable runtime identity
  reuse, exact publication and durable same-UID conditional PATCH under
  [issue #257](docs/development/257-durable-deployment-update-submission.md).
  This slice established durable submission and confirmed history.
- [x] Complete internal target readiness and old-recipient observation (including
  terminating Pods), exact obsolete runtime publication retirement and only then
  Applied advancement under [issue #259](docs/development/259-update-readiness-retirement.md).
- [x] Qualify bounded public operational UPDATE and corrective continuation in
  [#319 / PR #333](https://github.com/hamstix/haby/pull/333), including original
  Resource continuity, current authority, readiness and retirement before Applied.
- [x] Rehearse the bounded update and corrective paths in #320.
- [ ] Retain full install through removal rehearsal for the broader lifecycle.

Changed Profile or Placement inputs remain outside the bounded image-only path.
Static delivery grants remain independent, and load qualification remains post-P4.

Completed user-approved sequencing exception after #237 / PR #238: the narrow
[#239 trusted public Host composition boundary](docs/development/239-public-host-composition.md)
was delivered by [PR #240](https://github.com/hamstix/haby/pull/240) before #209 / PR #242. It permits downstream application service
registration and protected custom gRPC mapping with the existing Host. General
SDK/NuGet packaging remains deferred. Bounded public CLI composition is delivered
by #292, and additive typed Host catalog composition by #275-E; neither changes
remaining Workload lifecycle semantics.

**Historical stop-loss (accepted 2026-11-13):** the instruction was to stop new
qualification attempts for [#191](https://github.com/hamstix/haby/issues/191) and
[#188](https://github.com/hamstix/haby/issues/188), safely reconcile owned resources
and preserve completed, failed and unperformed evidence. Keep the issues and PRs
open and unmerged at that checkpoint, then start maintenance from main under
[ADR-056](docs/adr/0056-test-responsibilities-isolation-and-execution.md), without
requiring the unmerged local harness. That historical instruction is retained here
as context; the maintenance prerequisite is now complete:

- [x] Map every case/theory parameter and provide the documented runner/preflight: merged [PR #194](https://github.com/hamstix/haby/pull/194).
- [x] Separate catalog persistence from Provider effects with explicit database/server isolation and measured configurable concurrency: merged [PR #196](https://github.com/hamstix/haby/pull/196).
- [x] Separate functional/Host and infrastructure qualification execution with complete coverage mapping: merged [PR #198](https://github.com/hamstix/haby/pull/198).
- [x] Finish #188 through the new path with bounded row-associated failure evidence: merged [PR #199](https://github.com/hamstix/haby/pull/199). #191 / PR #192 was superseded, not implemented on main.

Functional P3 has resumed. Earlier failed runs and unresolved historical causes
remain separately attributed; maintenance completion does not erase that evidence.

GitHub-hosted Linux is the primary full integration gate; a separate Linux runner
can support diagnostics and periodic heavy qualification. Preserve Windows-specific
and published Native AOT checks and real external semantics. ADR-055 mass-start
qualification remains pending after P4 under the user-approved 2026-11-14
supersession; it does not block P3. The maintenance migration is complete; deferred
load qualification is not a waiver of current checks. Ordinary validation uses
source/build/results attribution rather than immutable Git-index or repeated forensic preparation requirements.

Under [ADR-055](docs/adr/0055-p3-implementation-closure-and-coordination.md):

1. Completed: #177 contracts and pure resolution ([PR #178](https://github.com/hamstix/haby/pull/178)).
2. Completed: Kubernetes technical qualification ([PR #180](https://github.com/hamstix/haby/pull/180)).
3. Completed: Placement persistence and administration ([PR #182](https://github.com/hamstix/haby/pull/182), [PR #184](https://github.com/hamstix/haby/pull/184)).
4. Completed for the initial shapes: durable exact Provider inputs and stage checkpoints, including Workload-only empty ResourcesReady ([PR #186](https://github.com/hamstix/haby/pull/186), [PR #189](https://github.com/hamstix/haby/pull/189), [PR #203](https://github.com/hamstix/haby/pull/203), [PR #207](https://github.com/hamstix/haby/pull/207)).
5. Delivered for bounded initial CREATE and image-only UPDATE: conditional Deployment kernel, durable dispatch/uncertain observation and public operational image UPDATE. Wider fields/settings and companion objects remain open.
6. Completed for the bounded initial path: runtime identity/publication/delivery/client and configurable protections; separate mass-start qualification follows P4.
7. Delivered for the supported shapes: operator admission/submission, bounded public observation/renewal and batch, retirement-aware Applied, and protected staged Resource acquisition with separate Workload advance. General lifecycle resume and broader configuration updates remain open.
8. Delivered for bounded image rollout: obsolete publication retirement before Applied. General explicit removal remains open.
9. Delivered in #319 for the bounded image-only Host path: corrective generation, fenced execution and accumulated inventory.
10. Delivered #320 for bounded update and correction. Full removal rehearsal remains separate. #239 / PR #240 delivers trusted Host composition and #209 / PR #242 delivers exact Profile configuration-secret execution under ADR-057.

Qualification may run alongside contract work; production slices are accepted
sequentially. The coordinator may split narrow issues and choose ordinary technical
details inside accepted semantics, but ownership/auth/lifecycle/scope/replay changes
return for architectural approval. This does not change review/gate or Git/merge
authorization rules. Contract acceptance never enables an incomplete executor.

### Existing Resource adoption priority

- [x] Accept [ADR-062](docs/adr/0062-existing-resource-import-and-attachment.md): standard Provider-neutral existing Resource import/attachment, Imported provenance and enforced use-and-retain authority.
- [x] Accept the 2026-11-22 ADR-062 amendment: authenticated server-side read-only names-to-OID preparation and explicit unconfirmed-import correction before Commit and after failed Commit/execution, with a new request/SecretVersion, immutable history, atomic reservation transfer and fenced desired-generation supersession. This grants no external mutation or change to confirmed imports.
- [x] Implement the operator amendment under #267: pure Plan/Check, Execute rechecks of frozen identities, required server UUID and optional once-per-invocation CLI UUID with safe recovery ticket, guarded credential-owner/desired-generation transfer, immutable history and retry/restart/lost-response convergence. Delivered by [PR #284](https://github.com/hamstix/haby/pull/284), [#285](https://github.com/hamstix/haby/pull/285), [#286](https://github.com/hamstix/haby/pull/286) and [#287](https://github.com/hamstix/haby/pull/287), with secret-safe pre/post-Commit race/no-mutation evidence.
- [x] Deliver the bounded [#267](https://github.com/hamstix/haby/issues/267) capability: [generic intent/capability/provenance/authority](docs/development/267-resource-import-authority.md) in [PR #280](https://github.com/hamstix/haby/pull/280), [PostgreSQL pair and protected credential](docs/development/267-postgresql-import.md) in [#281](https://github.com/hamstix/haby/pull/281), and the authenticated API-only operator/restart/delivery rehearsal in #287, with hosted-profile prerequisite [#288](https://github.com/hamstix/haby/pull/288). Accepted on 2026-11-23 at main `1f87cdfd877f3834321a33a2fed0569322ee735f`. Existing database-owner imports may preserve an administrator-owned public schema when effective permissions satisfy the declared contract; fresh creation remains unchanged. No external repair, ownership/grant/password mutation or deletion during import. Initial public import is Resource-only; this completion does not enable public UPDATE, general CLI composition or declare P3 complete. Unexplained TLS/drain failures and historical local cleanup limits remain recorded in the issue's closure notes.
- [x] Support explicit pre-Commit import input correction to a new immutable revision of the same Application under [#296](https://github.com/hamstix/haby/issues/296): preserve staged ownership until atomic Commit, old revision/history and exact retries; retain same-revision-only post-Commit correction. See the [operator sequence](docs/development/267-postgresql-import.md#correcting-a-staged-request-to-a-new-application-revision).

### Resource capabilities and bounded Provider observation

- [x] Accept [ADR-063](docs/adr/0063-resource-capabilities-rendering-and-provider-status.md): explicit Provision/Import/Reference capabilities; verified Resource use without provisioning; provenance and lifecycle authority separate from reusable typed outputs/rendering; explicit application-secret delivery authority.
- [x] Deliver #275-A shared Reference kernel ([PR #290](https://github.com/hamstix/haby/pull/290)): canonical per-Resource acquisition, atomic observation groups and safe outputs, conflict-safe claims, historical proof separate from active authority. Test-only adapter; no production Reference registration.
- [x] Complete #275-B explicitly compatible shared associations across Resources/Applications, preserving Import/reservation exclusion and independent authority ([PR #291](https://github.com/hamstix/haby/pull/291)).
- [x] Deliver #275-C accepted shared-secret authority ([PR #293](https://github.com/hamstix/haby/pull/293)): Environment-owned SharedApplicationCredential, protected named intake, exact SystemAccess/ApplicationDelivery bindings atomically issued with Provider revision, irreversible per-use revocation and durable safe audit.
- [x] Deliver and qualify #275-D bounded Reference configuration delivery ([PR #294](https://github.com/hamstix/haby/pull/294)) through existing materialization and static/runtime authorization: frozen typed options, no duplicate secret material, whole-response failure and no old-grant revival. See the [accepted credential package](docs/adr/0063-resource-capabilities-rendering-and-provider-status.md#accepted-shared-credential-and-delivery-package-2026-11-23).
- [ ] After #386, [retire a removed Reference through the ordinary Application update (#301)](https://github.com/hamstix/haby/issues/301). Derive removal from the manifest. Close only the affected association after the replacement is Applied and old recipients have retired safely. Preserve peers, shared credentials, external objects and immediate administrative revocation. Reuse existing completion checks without a separate retirement command. Keep unsupported cases blocked, including unmanaged recipients without explicit confirmation under [ADR-063 §25](docs/adr/0063-resource-capabilities-rendering-and-provider-status.md#25-retirement-not-early-declaration-removal).
- [x] Deliver [shared Reference #275](https://github.com/hamstix/haby/issues/275) through #267's common foundation: bounded typed admission, durable receipt and authority-checked delivery, with no CREATE fallback or external lifecycle authority. Sharing requires explicit adapter semantics and does not bypass ADR-062 Import conflicts.
- [x] Preserve renderer defaults < exact Profile binding-rule options < Component Binding options, whole top-level replacement, closed typed validation and Plan-frozen effective values/origins. Reuse typed consumption contracts across supported modes, separate system access from application-deliverable exact SecretRefs and retain independent static Profile/secret projection semantics. Provider endpoint/credential and mandatory TLS are not Binding overrides.
- [x] Deliver [Provider status #274 / PR #316](https://github.com/hamstix/haby/pull/316) as bounded operator-admin API/CLI endpoint, TLS and system-credential login observation. Resolve the current alias-bound revision once. Unbound Providers report not configured or not selected without implicit latest. Provider status grants no management authority or stronger Resource preflight claim.

The #275 A-E implementation is merged, including [initial downstream public
admission](docs/development/275-public-reference-admission.md) and additive typed
Host catalog composition in [PR #295](https://github.com/hamstix/haby/pull/295).
The bounded AвЂ“E scope is closed as completed. Reference retirement is scheduled
in #301 after #386. Production upstream Reference Provider onboarding remains outside this
delivery. Provider status #274 remains a separate connection/authentication
observation without stronger preflight credit.
A private adapter cannot fabricate CREATE evidence or bypass application-delivery
authority. No generic SDK, runtime plugin loader, Kubernetes adoption or upstream
Redis implementation is admitted by this decision. P3 remains incomplete.

- [x] Deliver Int32-compatible external configuration JSON under [#313 / PR #314](https://github.com/hamstix/haby/pull/314),
  preserving internal canonical codecs, fingerprint inputs and persisted bytes
  ([compatibility guide](docs/development/313-int32-configuration-json.md)). This
  requires no migration or catalog reset and grants no additional delivery authority.

## P3.5 - Architecture simplification

[ADR-071](docs/adr/0071-direct-plans-and-workload-adoption.md) defines the accepted target. Earlier
ChangeSet and staged intake descriptions record prior behavior. The new operator
path is manifest import в†’ Plan with optional acquisitions and protected inputs в†’
Commit в†’ Execute. Check is optional. Application batches compose independent
operations. A Deployment can replace unfinished desired state before mutations
under section 13. Existing bounded Workload correction remains available.

- [x] [A / #379](https://github.com/hamstix/haby/issues/379) Measure the current deployment path and account for #327 regressions.
- [x] [B / #380](https://github.com/hamstix/haby/issues/380) Replace ChangeSet and ImportRequest with direct immutable Plans.
- [x] [D / #382](https://github.com/hamstix/haby/issues/382) Apply mixed Kubernetes adoption directly to target state.
- [x] [C / #381](https://github.com/hamstix/haby/issues/381) Bound generation execution and Direct Wait proof reads.
- [x] [#391](https://github.com/hamstix/haby/issues/391) Replace Workload Submit with invocation-local inputs, exact grouped observation, atomic dispatch admission and direct conditional confirmation.
- [x] [E / #383](https://github.com/hamstix/haby/issues/383) Simplify Provider authoring and document the supported paths.
- [x] [#340](https://github.com/hamstix/haby/issues/340) Resolve uncertain Provision attempts through inspect, explicit acceptance and safe retry under [ADR-072](docs/adr/0072-operator-assisted-provision-recovery.md).
- [ ] [F / #384](https://github.com/hamstix/haby/issues/384) Qualify the simplified deployment block and reconcile #327.

Pause the old #327 fixture campaign without declaring success. Preserve its
evidence and classify every outstanding failure. Carry retained checks into the
new path, retire superseded fixtures with their implementation and require full
block qualification before closure. Keep #337 routing and independent review.

## P4 - Standard Providers

Status: planned. Goal: cover the external systems needed by real Applications
through complete Provider scenarios, preserving the shared Provider-neutral model.

- [ ] Prioritize exact supported Resource/effect contracts from concrete adoption requirements before implementing each Provider.
- [ ] Add RabbitMQ credentials and the queue/exchange/binding capabilities required by the first application scenario.
- Upstream Redis implementation is excluded. Product-neutral Redis examples in ADR-063 illustrate private, unregistered adapter contracts only; they are not a scheduled standard Provider delivery.
- [ ] Add HTTP/auth configuration contracts, using configuration-only integration when no external provisioning effect is needed.
- [ ] Extend PostgreSQL beyond the accepted initial pilot only through separately agreed policy and lifecycle slices.
- [ ] For each admitted Provider/capability, explicitly declare supported Provision/Import/Reference modes and supply purpose-authorized credentials, confirmed typed outputs, reusable configuration renderer/formatter and real-client evidence. A Resource need not create an external object; Reference still requires durable confirmation.
- [ ] Prove each external effect's idempotency, dispatch/uncertainty behavior, restart and safe failures without inventing universal recovery or database requirements.
- [ ] Keep shared persistence, operation infrastructure, Host/CLI metadata and configuration composition free of Provider-specific fields and branching.

Exit evidence: a real application can use each admitted integration through the
supported operator/provisioning/configuration path. An HTTP/auth integration may
need only configuration; a RabbitMQ credential scenario need not create a database.
Synthetic second-type tests alone are not production Provider support.

Needed Providers may be implemented before Workload lifecycle is complete.
Build-time trusted composition remains the supported model under ADR-003. Public
SDK/NuGet packaging and general downstream server extension remain separate later
work (apart from the narrow #239 Host application-service boundary), informed by
several real adapters rather than prerequisites for P4. The bounded public CLI
composition implementation is delivered by [#292](https://github.com/hamstix/haby/issues/292)
and the [composition guide](docs/development/292-public-cli-composition.md); it does
not implement shell completion or publish a NuGet SDK.
Dynamic managed DLL loading, runtime provider protocols and WebAssembly execution
are not introduced.

## Historical validation policy - 2026-11-24 (superseded by #337)

The November 24 [ADR-061 amendment](docs/adr/0061-focused-development-and-final-qualification.md)
separated merge and release qualification and introduced targeted PostgreSQL coverage.
The checklist below records that historical transition.

- [x] Accept fast checks, independent review, relevant real PostgreSQL integration
  tests and a small fixed smoke set before merge; expand relevant coverage for
  migrations, transactions/locks, secret authority and shared persistence.
- [x] Accept full PostgreSQL regression nightly on pinned main, with prioritized
  failure triage; unrelated work is not automatically blocked by every failure.
- [x] Require full exact-candidate qualification before release or updating a real
  installation. A development merge does not declare installation readiness.
- [x] Implement [#297](https://github.com/hamstix/haby/issues/297): bounded CI scheduling/selection and distinct merge/release gates;
  preserve all regression tests, safe reporting and existing execution venues.
  Delivered by [PR #300](https://github.com/hamstix/haby/pull/300), with guidance in
  the [nightly/merge guide](docs/development/297-nightly-postgresql.md).
  Frozen #263 remains historical context, not an execution dependency.

The #297 Merge/Final/nightly controls were deployed. Its historical Merge used deterministic relevant
real PostgreSQL coverage plus the fixed smoke set, full shared/sensitive/unknown
fallback and both Native AOT targets; release/install Final remains full exact-candidate
qualification. A development merge or ancestor nightly is not installation credit.
The installed December 1 #337 policy above supersedes that per-PR PostgreSQL requirement. No bypass, retroactive approval or remote protection change is
authorized. The completed #296 pre-Commit import correction and #297 do not introduce a new
infrastructure prerequisite for functional P3 work.

## Post-P4 - Deferred mass-start qualification

User-approved scheduling supersession, 2026-11-14: [issue #217](https://github.com/hamstix/haby/issues/217)
and this unchecked item track the deferred work; no duplicate implementation issue
is needed. This is not a gate for P3 completion or current runtime-delivery
acceptance. Capacity at this load remains unverified and must not be advertised as
demonstrated. Ordinary protection, correctness/security tests and mandatory CI
remain required; P3 is not declared complete. This timing also supersedes the
future load-gate wording in [issue #215](https://github.com/hamstix/haby/issues/215),
without excusing its functional failures or changing its authentication acceptance.

- [ ] After P4, run the separate real-cluster rehearsal with at least 150 simultaneous clients, two mandatory documents each. Require healthy-profile retrieval within the configured total startup deadline and a constrained-overload scenario proving queue saturation, bounded rate/concurrency/memory/credential lifetimes, cancellation and deadline expiry. Record exact SHA/settings, payload/fan-out, latency, retries/rejections and actual TokenReview calls, with failures and omissions. Run manually/periodically, then after material runtime-path changes; ordinary CI does not substitute for this evidence.

## Supporting capabilities and release gates

These are retained work, not implicitly completed by P1 or cancelled by the new
delivery sequence. Pull a narrow item forward when the next pilot needs it.
A public production release must explicitly state which capabilities and
operating profiles it supports; completing a pilot alone is insufficient.

- **Operational safety:** broader resource reconciliation, additional effect-specific recovery, secret/resource rotation, audit/observability, restore/upgrade runbooks and explicit lifecycle/deletion policies. Use ADR-053 forward correction; no dedicated historical-state rollback or general inverse-effect/compensation guarantee.
- **Recovery documentation** was completed in [#92](https://github.com/hamstix/haby/issues/92) through [#340 / PR #395](https://github.com/hamstix/haby/pull/395). The [Provider guide](docs/development/provider-authoring.md#recover-an-uncertain-provision-effect) and [operator guide](docs/development/alpha-operator-local.md#explicit-recovery-of-one-uncertain-operation) cover typed recovery under [ADR-072](docs/adr/0072-operator-assisted-provision-recovery.md) and the standalone PostgreSQL assignment limits of [ADR-025](docs/adr/0025-pilot-durable-postgresql-create-recovery.md).
- **Security:** before production, implement [#386](https://github.com/hamstix/haby/issues/386) under [ADR-006](docs/adr/0006-secret-storage-and-encryption.md). MasterKey is the primary target with a replaceable protector. Plaintext remains supported with documented database and backup exposure. One policy covers all recoverable secrets per installation. #380 uses existing Plaintext without waiting for #386. Retain scoped operator/runtime authorization, OIDC/API accounts and rate limits as required by the supported deployment.
- **Public extension SDK:** after several real Providers validate the boundaries, package versioned abstractions, explicit module/custom gRPC registration and Native AOT CLI command composition. Prove an external sample without core edits; keep the CLI API-only. This is separate from P4 standard Provider delivery.
- **Configuration evolution:** typed parameters, selectors/groups, Profile rollout, YAML/text execution and optional publication channels. No silent latest resolution or unrestricted JSON merge.
- **Scale and availability:** independent Application batch orchestration, broader Resource/deployment evolution beyond the limited P2 update checkpoint, and leases/workers/HA require separate accepted contracts and tests. The limited generation-update path is scheduled in P2 before P3; current execution remains sequential and single-instance.
- **Automated apply (deferred):** provide one `habyctl apply` command/request that performs Plan creation -> freshness verification -> desired-state Commit on the server for one explicit Application target. Preserve separate immutable Plan and Commit records, exact planning inputs and atomic commit/precondition checks; keep the reviewable separate commands. The CLI must not orchestrate these steps locally. Execute remains an explicit separate operation; this item does not authorize automatic provisioning, materialization, access issuance or Workload rollout. Define retry/response-loss semantics before implementation.
- **Public API:** stable versioned REST/gRPC contracts and client/compatibility policy follow the mutable internal alpha operator surface.
- **UI:** MudBlazor administration after the useful CLI/API path; navigation Folders follow stable UI views. Folders never imply identity, configuration or permission inheritance.
- **Distribution:** versioned images/packages, installation and empty-environment rehearsals, supported-version matrix, vulnerability handling and documented upgrade/reset boundaries.
- **Later integrations:** external secret stores, ConfigMap/Secret/HTTP/optional Consul publication and Kubernetes CRD operator mode remain future capabilities. None is silently implemented or newly required for P2.

Detailed historical capability lists remain in the
[archived roadmap](docs/history/roadmap-before-delivery-milestones.md).
Accepted ADRs govern conflicts; archive checkboxes and old stage-specific
statements must not be interpreted as current implementation status.

## Architecture and working rules

- Keep this public repository product-neutral. Downstream conventions belong outside the core.
- Domain/Application stay independent of hosting, EF Core and concrete adapters. The Host is the composition root.
- Shared persistence uses generic Provider-neutral entities/fields; adapters own typed versioned configuration, naming, evidence and effects under ADR-035.
- Import is side-effect-free; exact Plan/commit precedes external execution.
- Current-build restart, retry, uncertainty, history and backup/restore remain required. ADR-033 permits explicit breaking alpha/reset-required changes, never silent data reset.
- Secret material belongs in SecretStore, not ordinary configuration snapshots, errors or logs. Confidential delivery is a separate authorization boundary.
- Use source-generated metadata and explicit registration. Production habyctl remains Native AOT and API-only; the server remains CoreCLR while moving toward trimming/AOT-compatible boundaries.
- Use focused regression tests, independent persisted arrange/act/assert contexts and real disposable integration infrastructure for external effects.
- An accepted design is not an implemented capability. A passed synthetic seam test is not support for another production Provider.

See [CONTRIBUTING](CONTRIBUTING.md),
[agent workflow](docs/development/agent-coding-workflow.md),
[ADRs](docs/adr/) and the
[Application contract](docs/architecture/application-manifest-v1alpha1.md).

## Tracking and next implementation session

**Functional queue** (after #377)

1. [#405](https://github.com/hamstix/haby/issues/405) Declarative Resource exports between Applications.
2. [#410](https://github.com/hamstix/haby/issues/410) Isolate Resource Provider inputs and simplify PostgreSQL.
3. [#408](https://github.com/hamstix/haby/issues/408) Pull Applied configuration for local development with `habydev`.
4. [#386](https://github.com/hamstix/haby/issues/386) One installation-wide secret protection policy with replaceable master-key encryption.
5. [#301](https://github.com/hamstix/haby/issues/301) Remove a Reference through an ordinary manifest update.

Block qualification for #384 and #327 proceeds separately.

GitHub tracking follows the delivery sequence:

- [P1 - Resource provisioning pilot](https://github.com/hamstix/haby/milestone/2): closed, delivered within the documented pilot boundary.
- [P2 - Application configuration](https://github.com/hamstix/haby/milestone/3): functionally delivered within the bounded profile. The milestone remains open. [#174](https://github.com/hamstix/haby/issues/174) remains open and its report is PARTIAL solely because of private-file cleanup.
- [P3 - Workload lifecycle](https://github.com/hamstix/haby/milestone/4): open. Use this milestone for the P3.5 sequence below. Full qualification and broader removal remain outstanding.
- [P4 - Standard Providers](https://github.com/hamstix/haby/milestone/5): open, planned; individual needed Providers may be pulled forward.

The completed [M2.1 - Manifest foundation](https://github.com/hamstix/haby/milestone/1)
is closed and retained for history. Closed issues keep their historical milestone
membership. ADR identifiers are not renumbered. Future issues belong to the
delivery milestone whose observable outcome they advance.

Issue #126 is delivered by PR #127. Issue #128 implements the Profile/assignment
JSON boundary accepted in ADR-038. Issue #130 implements the current-alpha
Application slot and snapshot changes. Secret declaration parsing does not authorize secret resolution or delivery.
### Delivery evidence snapshot (2026-12-13)

| Outcome | Verified delivery | Remaining boundary |
| --- | --- | --- |
| Bounded image UPDATE and corrective continuation | [#319 / PR #333](https://github.com/hamstix/haby/pull/333) | #320 and #321 completed within their bounded scope. |
| Protected staging before Workload advance | [#325 / PR #342](https://github.com/hamstix/haby/pull/342) | [PR #347](https://github.com/hamstix/haby/pull/347) integrated the operator path. #327 qualification remains open. |
| Individual PR/Merge qualification without PostgreSQL | [#337 / PR #339](https://github.com/hamstix/haby/pull/339), verified in [installed Merge run 46797316320](https://github.com/hamstix/haby/actions/runs/46797316320) | Full nightly, declared-block and release/install routes remain available. #263 closed as superseded. |
| Explicit Resource management capability authority | [#328 / PR #343](https://github.com/hamstix/haby/pull/343) | This slice adds no management effects. |
| Bounded adoption planning and durable execution | [#329 / PR #345](https://github.com/hamstix/haby/pull/345), [#330 / PR #346](https://github.com/hamstix/haby/pull/346) | [PR #347](https://github.com/hamstix/haby/pull/347) integrated the operator path. #327 qualification remains open. |
| Provider connection status and shared Reference AвЂ“E | [#274 / PR #316](https://github.com/hamstix/haby/pull/316), [#275](https://github.com/hamstix/haby/issues/275) through [PR #295](https://github.com/hamstix/haby/pull/295) | [#301](https://github.com/hamstix/haby/issues/301) Reference retirement follows #386. |

The P3.5 delivery order is A, B, D, C, #391, E, #340, F. Direct target-state adoption
(#382) precedes execution simplification (#381). The Workload Submit replacement
(#391) follows #381 and precedes Provider guidance (#383). Preserve the pre- and
post-adoption measurements for comparison. After #383, unify PostgreSQL recovery
with the public Provider contract in #340. Preserve the distinction between
operator acceptance and proven effects. Include recovery in #384 block
qualification. Application parameters are complete (#377). Mass-start rehearsal remains post-P4.
