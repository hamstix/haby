# ADR-067: Credentialless import and shared credentials for Resource delivery

> P3.5 amendment ([ADR-071](0071-direct-plans-and-workload-adoption.md), accepted, implementation pending). Both credentialless and protected imports use direct Plan inputs. Preserve capability checks and shared delivery authorization.

- Status: Accepted
- Date: 2026-11-30
- Extends: [ADR-062](0062-existing-resource-import-and-attachment.md), [ADR-063](0063-resource-capabilities-rendering-and-provider-status.md), [ADR-064](0064-composable-resource-acquisition-transitions.md)
- Implementation: two separate P3 slices in the [implementation cards](../development/credentialless-import-shared-delivery.md). Design acceptance is not runtime support.

## Context and selected model

A Provider can create or import separate databases while their consumers use one
shared application account. Database identity and credential ownership are separate.
Select one database Resource whose confirmed output supplies its physical identity;
the exact Provider revision supplies connection configuration and an explicitly
authorized shared application credential reference. A typed deferred formatter
combines them at authorized delivery. No extra access Resource is required.

This is variant B of the adoption request. Multi-Resource output joins, expression
languages and cross-Application exports are not required. A static Profile can
place the result, but does not establish database identity or provisioning inputs.
Private database SQL and driver builders belong to downstream adapters, not core.

## 1. Public durable import without a Resource-owned credential

An exact typed import capability declares whether its input requires a Resource-
owned credential. Provide an explicit credentialless request variant, not an empty
password convention or an unchecked nullable slot. Reject credential material in
the credentialless variant and missing required material in the credential-bearing
variant. Never manufacture a Secret, credential owner or protected credential receipt.

Both variants use existing public preparation/staging, durable request identity,
exact Plan linkage, accepted observation/output, completion and replay/restart.
Credentialless staging records the request and exact non-secret inputs, not material.
Same-request changed inputs conflict. Preserve credential-bearing validation,
protected intake, correction and owner/purpose rules; no parallel import workflow.
An absent owned credential does not mean anonymous external access: the adapter may
use its separately authorized exact SystemAccess input for required verification.

## 2. Shared delivery is an explicit per-type capability

> [ADR-073](0073-declarative-resource-exports.md) defines declarative exports between Applications.
> Cross-Application consumers use these same per-type and delivery checks.

Allow shared ApplicationDelivery for confirmed ImportUseAndRetain and Provision
producers only when an exact registered typed Provider/Resource capability permits
it. Absence or ambiguity refuses; no implicit support from a renderer returning a
SecretRef. Reference retains its existing checks and no-fallback behavior.

SystemAccess and ApplicationDelivery are independent explicit uses even when they
refer to the same physical SecretVersion. The shared secret remains Environment-
owned SharedApplicationCredential. Database Resource identity, Imported/Provisioned
provenance, acquisition mode and lifecycle authority remain independent. Shared
credentials neither merge Resource owners nor grant rotation/deletion privileges.

The accepted Provider application-use binding authorizes consumers admitted through
this capability and normal Resource/Component binding pipeline. No mandatory manual
per-Component grant is introduced. Every delivered document still needs its own
normal authorized retrieval; knowing the secret or output identity is insufficient.

## 3. Portable manifest and exact physical identity

Use one portable Application Resource and a Binding to that Resource. Keep endpoint,
installation physical names, secret values and ownership UUIDs outside the authored
manifest. Provision freezes the existing naming policy; import takes the explicit
existing physical identity through installation input and never renames it to match
a prefix. Occupied Provision names remain conflicts, not implicit adoption.

The renderer consumes the confirmed physical identity from the actual producer
output, never a copied unconfirmed name. Provider configuration and allowed typed
Binding.options supply other connection settings. Freeze exact Resource, producer,
output contract/key/evidence, Provider instance/revision/implementation, naming
selection, secret version/slot/use, Component, projection and document dependencies.
Alias/default changes cannot retarget accepted plans, replay or existing documents.

## 4. Deferred formatting and complete authorization

Extend the complete materialization/delivery authorization chain, not just the
Reference-mode guard. Prove the producer's actual mode-specific confirmation,
Resource association, exact Provider/output linkage, permitted rendering capability
and shared-use binding. Capture validated unresolved dependencies at materialization
and revalidate current use authority at each delivery before secret disclosure.

Only authorized delivery resolves the password and passes it to the pinned typed
driver formatter. It builds one connection string with correct escaping, without
generic string interpolation, quoted secret placeholders or downstream postprocessing.
The formatter is pure: delivery does not contact the external database. Existing
acquisition/reuse stages retain their required external verification.

Ordinary Resource outputs, documents, previews, audit and errors contain no password.
Preview redacts the entire confidential connection-string node. Wrong scope, purpose,
slot, secret version, Provider, output, missing grant, unconfirmed producer or revoked
binding fails closed. A static delivery token or Kubernetes runtime permission cannot
override revoked shared use. Preserve ADR-063's in-flight authorization boundary,
irreversible binding revocation, new-revision regrant and whole-document failure.
Never revive an old document/grant by toggling an old binding or replaying success.

## 5. Lifecycle and persistence boundaries

Import remains observational: preserve database identity, data, credentials, owners
and permissions. Missing required access refuses; no hidden GRANT, ALTER OWNER or
rotation. ADR-066 management-authority transitions remain separate. Sharing a login
does not authorize deletion or imply shared ownership of the databases.

Use existing provider-neutral persistence and typed versioned payloads, asynchronous
EF and generated JSON metadata. Explicitly account for credentialless request state,
confirmed producers and mode-aware shared-use proof throughout codecs and wire DTOs.
Do not reuse protobuf field numbers or rewrite merged migrations. Determine actual
catalog/snapshot changes from source analysis; document any ADR-033 fresh-catalog
requirement, never silently reset or backfill evidence. This ADR does not assert that
schema changes are unnecessary.

## 6. Acceptance and delivery order

First deliver public durable credentialless import; then shared delivery for
confirmed Import/Provision outputs. Keep existing #319 and staged/adoption scopes
unchanged; these adjacent capabilities have separate issues, not hidden additions.
This decision does not reprioritize the existing implementation queue.

Through real public generic dispatch, a minimal typed adapter must demonstrate
import of an existing database without owned credentials and provisioning of another
database through frozen naming, both formatting valid connection strings with the
same shared account. Prove special-character escaping, different physical names,
exact pins, unchanged imported state, restart/replay/conflicts and uncertain outcomes.
No direct accepted-row seeding, fake owner or dummy password substitutes for intake.

Negative tests cover missing/wrong/revoked grants, scope, purpose, version, output
and Provider linkage and unconfirmed dependencies before secret resolution. Verify
delivery without database access, whole-node preview redaction, no material leaks,
credential-bearing Import and Reference regressions and generated serialization/AOT.
Use existing fixtures and current targeted/smoke/nightly/release policy. No second
production Provider, general recovery framework, multi-output composition, user
provisioning, rotation, DROP/retirement or Workload adoption redesign is authorized.
