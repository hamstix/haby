# ADR-081: Choose Resource acquisition per Resource

- Status: Accepted for P4, implementation pending in [#445](https://github.com/hamstix/haby/issues/445)
- Date: 2026-12-19
- Scope: Resource acquisition, provider contracts and pre-release cutover

## Context

An Application can use a shared service and request a dedicated account from
the same ProviderInstance. A database can also have its own lifecycle while
using a shared application login. Neither the scope of the credential nor the
set of operations an adapter implements establishes ownership of an object.

Today Haby offers Provision, ImportUseAndRetain and Reference for Resources.
The existing Workload adoption support does not by itself implement Resource
Adopt. This decision describes the target model. It revises the acquisition
choices in [ADR-062](0062-existing-resource-import-and-attachment.md),
[ADR-063](0063-resource-capabilities-rendering-and-provider-status.md) and
[ADR-066](0066-workload-adoption-and-explicit-resource-authority.md).
Importing manifest revisions, profiles or Provider declarations is unaffected.

## Decision

**Installation parity.** Installing an Application from scratch and explicitly
adopting the equivalent existing installation into Haby must lead to
functionally equivalent managed state. With the same target, capabilities
and policy, operators can perform the same supported updates, recovery,
retirement and deletion. Preserve existing identities, data and audit history.
A reference to an externally managed dependency stays a Reference on either
path. If parity cannot be verified, refuse Adopt for that type.

Applications declare Resources and consume their outputs through Bindings.
The registered adapter defines supported operations for each ResourceType.
The operator selects how Haby acquires an individual Resource or an exact
atomic group at first installation or addition. Keep the existing manifest
reusable across installations. Add neither a ProviderBinding nor a public
Managed flag. No switch changes the mode of a whole ProviderInstance.

| First acquisition | Operator intent | Result after confirmation |
| --- | --- | --- |
| Provision | Default when omitted, or explicit | Create under the type's lifecycle policy |
| Adopt | Always explicit, with verified identity and authority | Take over the existing object with the same lifecycle as Provision |
| Reference | Always explicit, even for access-only types | Verify and use the external object without managing it |

Resolve the choice before effects. If Provision is unsupported, refuse the
Plan and identify the affected Resource and supported choices. For an
access-only type, suggest explicit Reference. Never infer another mode from
object existence, missing credentials, a failed operation or a change to an
adapter. Reject conflicting selections and partial groups.

### One instance, two independent choices

The following example illustrates operator intent, not wire syntax. Both
Resources use the same Redis instance and the same Resource-to-Binding model.

| Resource | ResourceType | First acquisition | Expected effect |
| --- | --- | --- | --- |
| cache | redis.access | Explicit Reference | Verify existing access and deliver the authorized connection |
| worker-user | redis.acl-user | Omitted, hence Provision | Create a dedicated account if supported |
| worker-user on a migrated installation | redis.acl-user | Explicit Adopt | Verify the existing account and accept its lifecycle |

Extend the existing Redis adapter with another ResourceType. Both Resources
resolve the same Provider alias, for example `redis-main`, to one registered
instance. Reuse its endpoints and authorized configuration. Adding a type
requires no second Provider, duplicate cluster registration or mode switch.
If account creation requires additional administrative access, verify that
access separately. Never elevate the shared application credential.

Adding support for accounts changes nothing for cache. An Application that
needs both declares both. Changing from shared access to a dedicated account
requires an explicit update of the consuming Binding. Verify the replacement
and retire obsolete delivery safely. No implicit user creation, conversion
or deletion of the shared account occurs. These examples add no new stock
Provider to P4.

### Updates and authority

Defaulting applies only to first acquisition. On a subsequent Plan, reuse
the accepted mode, physical identity and pinned evidence. Omitted input for
an existing Reference cannot request Provision. Restart, replay, adapter
upgrade and configuration refresh cannot widen authority. Revalidate the
current actor, scope, capabilities and effective inputs. Fail closed if
the pinned operation is no longer supported.

A successful Adopt completes the transfer. Use the same update, recovery,
retirement and deletion guards for created and adopted objects. Keep origin
for audit. Retain and Delete are independent of acquisition. Retain is the
safe default. Neither policy authorizes a write by itself. Require exact
ownership, supported operations and installation policy under
[ADR-080](0080-installed-application-lifecycle.md).

Reference permits verification and authorized delivery. It grants Haby no
external create, modification, privilege change, password rotation or purge.
The application's own data access follows its external permissions.
Detaching a Reference retires its association and obsolete delivery rights.
Preserve peers and do not revive old grants on reintroduction.

### Replace use-only Resource Import

Use the existing observation and confirmation path for Reference. Support
both an ordinary single target and a typed group such as a database and
login. Confirm all members, credential ownership, reservations, outputs and
evidence atomically. Never expose a partial group. Keep protected intake,
expiry, correction, refresh, replay and restart checks. Explicit replacement
uses the same acquisition selection and protected input as the original request,
limited to one existing protected Reference group. The adapter must positively
match the typed nonsecret input against frozen prepared evidence. Haby derives
the exact Applied generation and ownership and requires ordinary Commit
freshness and authority. Replacement never repeats acquisition. Validate effective
Bindings before external reads as in [ADR-076](0076-direct-import-validation.md).

A group may require protected application credentials or explicitly support
input without a dedicated credential. Respect separate system and delivery
purposes under [ADR-067](0067-credentialless-import-and-shared-resource-delivery.md).
A shared credential or static setting can contribute to one Resource's
output without a synthetic account Resource.

One Binding may select zero, one or several named shared ApplicationDelivery
credentials alongside selected nonsecret Provider settings and a confirmed
Resource output. Under [#450](https://github.com/hamstix/haby/issues/450)
the adapter selects slots from the producer action, effective normalized
options and the required non-secret settings of the exact frozen Provider
revision. Only the Provider determines its authentication mode. A Binding
or Profile cannot override it. The same registration and action can serve
different modes without changing the manifest or acquiring a new Resource.

Selection is deterministic and performs no I/O. Use the existing frozen
inputs and render pin. Never pass secret bytes to the selector or copy the
entire Provider configuration into the pin. A valid empty selection permits
ordinary local delivery. An unknown mode or a missing required slot fails
closed. Require an exact match between selected and rendered slots.

Each deferred field binds its own immutable Provider revision, slot,
use and SecretRef version; the complete document is authorized before any
material read. Reordering declarations has no meaning. Missing, revoked,
ambiguous, system-only or cross-scope inputs cannot produce partial delivery.
An exported Resource requires separate typed eligibility and authorization;
its consumer chooses only explicitly eligible named capabilities.

Use the effective nonsecret values and deferred references selected by each
document for comparison under [ADR-079](0079-application-reconfiguration.md).
An unrelated Provider setting, unselected secret version or pin-only refresh
must not restart a recipient whose effective configuration is unchanged.
Preview is read-only and an explicit ordinary reconfiguration remains required.

Keep exact identity and sharing compatibility checks across modes. Shared
use requires explicit adapter support and compatible participants. Export
requires separate typed eligibility and authorization under
[ADR-073](0073-declarative-resource-exports.md). Preserve eligible use-only
sources without making every Reference exportable. Keep adapter inputs scoped
under [ADR-075](0075-provider-isolation.md).

### Database ownership and shared access

A ClickHouse adapter can provision or explicitly adopt a Database and use
the same ProviderInstance's shared application login for its Binding.
Haby manages only the Database. Verify the actual database identity and
authenticated user through the delivered connection. Check that the entire
delivery excludes administrative credentials, that replay and restart do
not repeat creation, and that users and grants stay unchanged. Verify
authorized delivery after restart and denial after revocation.

If the adapter later supports dedicated users, keep Database independent.
Provision the User on the same instance and confirm the required access
against both exact identities before switching the Binding. Preserve the
database identity, name, data and other consumers of the shared login.
Adding this capability alone must never create users or change access.

### Transition and acceptance

1. Apply [ADR-033](0033-development-compatibility-and-catalog-resets.md).
   Replace Resource Import with Reference in the current contracts, CLI,
   schemas, adapters and examples together. Remove obsolete readers, wire
   aliases, partial management grants and compatibility-only tests. Keep
   useful behavior tests on the new path. No parallel executor or old API.
2. Document any fresh catalog requirement in the PR and runbook. Refuse an
   incompatible catalog with actionable guidance. Never silently reset data,
   repeat external creation or infer Adopt from a prior attachment. Recheck
   identity and authority before accepting existing external objects.
3. Within the current build, preserve pinned inputs, audit, operation identity,
   recovery of uncertain work and backup/restore without repeated effects.
4. Test mixed modes on one instance, unsupported omission, adapter upgrades,
   protected pairs, shared-login database provisioning, conflicting claims,
   failure before confirmation, restart, credential refresh, revocation,
   export and independent retirement. Compare fresh and adopted installations
   under identical type and policy. Measure SQL, RPC and external calls on
   the ordinary single-Resource path.
