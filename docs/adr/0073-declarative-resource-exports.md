# ADR-073: Declarative Resource exports between Applications

- Status: Accepted
- Date: 2026-12-16
- Delivery order: after [Application parameters](../development/application-parameters.md) (#377)
- Amends [ADR-009](0009-application-manifest-domain-model.md) and [ADR-018](0018-versioned-contract-identifiers-and-manifest-dependencies.md) for export resolution, access and removal under [direct Plans](0071-direct-plans-and-workload-adoption.md).

## Decision

One Application owns a database. A worker in another Application needs to
write events directly into that database. The owner publishes a named export
of a confirmed Resource output. The worker declares a Binding to the export.
Haby delivers the worker's configuration. The worker connects directly to
the database. Haby stays out of the event write path.

Developers declare both ends in source control. Operators and CI use the
ordinary Plan, Commit and Execute flow for each Application. Haby resolves
the dependency and checks access automatically. There is no manual manifest
comparison, separate approval, `ExportGrant` or grant command.

## Example declarations

These examples use the existing [manifest schema](../../schemas/application-manifest.v1alpha1.json).
The database type, connection contract, Provider alias and slot are illustrative.
An installation supplies the corresponding registered contracts and renderer.
The examples show the dependency declaration. See the [operator sequence and Provider requirements](../development/credentialless-import-shared-delivery.md#consume-an-application-export) for delivery.

The owner exposes one connection under the stable name `event-log`.

```json
{
  "apiVersion": "haby.dev/v1alpha1",
  "kind": "Application",
  "metadata": { "id": "events-api" },
  "spec": {
    "resources": {
      "store": {
        "type": "example.database/v1",
        "providerRef": "analytics"
      }
    },
    "exports": {
      "event-log": {
        "resourceRef": "store",
        "contract": "example.connection/v1"
      }
    }
  }
}
```

The consumer names the owner, export and exact expected output contract.
It needs no local copy of the Resource or Provider declaration.

```json
{
  "apiVersion": "haby.dev/v1alpha1",
  "kind": "Application",
  "metadata": { "id": "events-processor" },
  "spec": {
    "components": {
      "worker": {
        "bindings": {
          "logs": {
            "target": {
              "kind": "application-export",
              "applicationId": "events-api",
              "exportRef": "event-log",
              "contract": "example.connection/v1"
            },
            "configurationSlot": "logs"
          }
        }
      }
    }
  }
}
```

## Access and ownership

The first policy allows any Application deployed in the same Environment
to bind to an explicitly published export. Publishing therefore makes the
connection available to **all deployable Applications in that Environment**.
Use this model only where those consumers may share the same application
privileges. Knowing a Resource name or an output ID alone grants no access.

- The owner retains acquisition history, credential ownership and lifecycle
  authority. Binding creates no Import, Reference, Provision, principal or
  secret copy. Consumer removal releases only its dependency.
- Use the owner's existing application credentials under the exact Provider
  capability and [shared delivery rules](0067-credentialless-import-and-shared-resource-delivery.md).
  The worker inherits the external privileges of that login, potentially
  including more than write access. A Binding cannot restrict database grants.
  If the export specifies an `accessProfile`, require the Provider to
  confirm that the shared access satisfies it. Reject an unsupported profile.
  Separate consumer logins and per-consumer privilege management are out of scope.
- `SystemAccess` alone never permits application delivery. Require the exact
  authorized `ApplicationDelivery` use for shared credentials. Deny missing
  or revoked authority. Authorize retrieval of the consumer's own document
  independently, including its runtime identity when applicable.
- Use the existing typed renderer, configuration slot and validated consumer
  options. Options cannot change the producer, select credentials or broaden
  access. Resolve confidential material only during authorized delivery.
  Keep secrets out of manifests, Plan previews, diagnostics and audit.

## Deployment and updates

1. **Import in either order.** Validate declaration shape and registered
   contracts at import. Resolve the deployed producer only when planning
   the consumer. Apply the producer first.
2. **Plan one Application.** Resolve the named export from the producer's
   Applied generation in the same Environment. Reject absent, unconfirmed,
   incompatible, unauthorized or cyclic dependencies before acceptance.
   Never fall back to a local Resource or a new acquisition.
3. **Freeze the dependency.** Record the producer deployment, Applied
   generation, ManifestRevision, export, Resource, confirmed output and
   provenance, exact contract, Provider and relevant secret references,
   renderer and Component options in the ordinary Plan. Show the owner,
   export, contract and shared access in the preview. Check and Commit
   detect stale inputs. A changed pin requires a fresh Plan.
4. **Deliver from accepted inputs.** Preserve exact references across
   restart. A producer image-only update that leaves the exported connection
   and its authority intact requires no redeployment of an already applied
   consumer. Never silently follow a changed output or secret version.
   Use an ordinary consumer Plan to adopt a changed connection.
5. **Protect active dependencies.** Block removal or incompatible changes
   to the export, Resource or owner while accepted consumers depend on it.
   Report the affected consumers. Move or remove their Bindings and apply
   those changes first. For an incompatible replacement, publish a second
   export, migrate consumers, then retire the old export. A concurrent
   removal and consumer Commit must not leave a dangling dependency.

Use the existing deployment and Binding records. No separate export revision
aggregate, multi-Application transaction, cascading rollout or background
reconciliation of consumers is required.

## Acceptance

Prove the two declarations through the public Host with a typed test Provider.
Check authorized delivery after restart and direct use of the same physical
resource without extra Provider mutations. Cover an absent export, wrong
contract, cross-Environment access, system-only or revoked credentials,
stale Commit, an image-only producer update, and blocked removal
until the last consumer releases it. Use focused tests for the refusal cases.
