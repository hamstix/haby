# Author a Resource Provider

The [public composition sample](../../tools/Haby.Operator.Composition.Sample/Program.cs)
calls `OperatorHostApplication.BuildComposedMigratedAsync` from a Web SDK
project that references `Haby.Operator.Host`. Its callback adds Provider
registrations to the stock Host. The Host retains authentication, Plan and
generation state, dispatch, recovery and delivery authorization. Adapters define
their typed external operations, evidence and output formats.

## Validate only your Resources and their direct dependencies

Follow [ADR-075](../adr/0075-provider-isolation.md). Haby supplies
`ResourceOperationInputs` for one Resource, its direct dependencies and any
explicit acquisition group. The adapter verifies its typed declarations, exact
Provider pins and acquisition inputs. It receives no Application manifest,
Workload, Binding roster or complete operation graph. A worker can render a
connection from its own database and another from an Application export. Haby
validates each Binding and rechecks the exact output and delivery authority.

Test local admission, planned actions and reuse with and without another
Provider or unrelated Binding. Then break a direct dependency and verify
that the adapter refuses it. Test invalid export evidence separately at the
Host boundary.

### Stock PostgreSQL scope

A standalone database owns its create action. A database with an application
login validates that pair's exact database reference and Provider pin. Each
pair has five actions with typed selectors within that pair. Protected Import
uses its exact two-member acquisition group and a protected login credential.
Other Resources and Bindings stay outside those checks. Haby retains the
complete immutable Plan and validates ownership, operation references,
configuration and current delivery authority.

When an adapter exposes a planned name, derive it from its exact typed input
and frozen naming rules. Haby compares the resulting reservation identities in
their Provider scope before accepting a Plan. Planning performs no reservation
write. Provision still checks physical availability and ownership at execution.
For managed UPDATE, validate each exact group and its direct dependencies. Haby
checks retained membership, original evidence and reservations across the target.
A complete group can be retained without another group remaining active. See
[ADR-075](../adr/0075-provider-isolation.md#managed-update-membership).

## Port an existing adapter

Start with one Resource and one consumer. Choose the row by what the adapter
does to the external system. Choose credentials and Workload adoption separately.

| External operation | Start here | Keep in the adapter |
| --- | --- | --- |
| Read an existing service without taking over its lifecycle | [Reference](#1-credentialless-reference) or [shared Reference](#2-shared-reference) | Typed target, identity check, read-only observation and sharing rules |
| Attach an existing database or account | [Import](#3-import-an-existing-resource) | Typed group input, read-only verification, evidence and reuse checks |
| Create a database or account | [Provision](#4-provision-a-new-resource) | Exact external actions, dependency order, naming, evidence and any safe recovery |
| Use an unchanged confirmed Resource on update | Reuse the accepted result | Check the original identity and access under current authority. Never create a replacement on drift. |

A shared login does not turn a database into a Reference. If the Application
creates the database on a new installation and takes over an existing one
on upgrade, implement Provision and Import for the same Resource type.
Share the output contract and renderer. Keep the two action identities distinct.

### What changes in an older integration

| Remove from the integration | Use today |
| --- | --- |
| ChangeSet creation, closing Plans, staging or correcting an ImportRequest | One immutable Plan per proposal. Create another Plan to correct inputs before Commit. Supply protected values again. |
| A private journal, SQL tables, locks or a retry loop for Haby operations | Use the Host's journal and acceptance APIs. Supply typed operations and evidence. Keep external calls outside catalog transactions. |
| A Resource handler that adopts Kubernetes objects, polls Pods or switches configuration sources | Let Haby apply the target Workload directly. The Resource adapter verifies or creates its own external objects only. |
| Repeating Provision or Import during rendering, Submit or Wait | Use the exact confirmed output, frozen Provider revision and Component options. Keep required read-only reuse verification. |
| Storing a password in an output or creating a placeholder secret for ordinary JSON | Return ordinary JSON or defer formatting to authorized delivery. |

For a failed check after Commit, propose a new Plan against the current
desired generation. Haby decides whether it can supersede the unfinished
generation. An active execution, an unresolved write or a completed external
mutation rules out simple replacement. Preserve confirmed identities and
credentials. For an uncertain write use [Provision recovery](#recover-an-uncertain-provision-effect).

### Wire one adapter into the Host

Copy the registration pattern in the sample. Its stdin start/stop protocol,
fixture switches, probe service and simulated clients are test infrastructure.
Leave them out of a production Host. Register only the capabilities you support.

1. Declare the Resource and output schemas. Implement
   `IProviderConfigurationCodec`, `IProviderDeclarationAdapter` and
   `IProviderPreflightHandler` for the versioned Provider settings. Use
   source-generated JSON metadata. Reject unsupported formats and unknown fields.
2. Register `IDurableActionAdmissionHandler` and `IDurableActionHandler`
   for each exact action. Supply the output contract and key and register
   `IExternalOperationOutputContract` to validate the result. Pass cancellation
   to the client. A timeout after sending a write leaves its outcome uncertain.
3. For Import add [`IResourceImportPreparer`](../../src/Haby.Application/ResourceImportPreparation.cs).
   Validate exactly the selected members and typed input. Look at
   [ImportAdapter](../../tools/Haby.Operator.Composition.Sample/ImportAdapter.cs)
   for the read-only handler, group evidence, reuse policy and
   `IDurableResourceReuseVerifier`. That example uses the Provider configuration
   from the shared Reference sample. Copying its registration alone omits that dependency.
4. Register the renderer contract and `IConfigurationRenderer`. Add a formatter,
   its implementation identity and `IConfigurationResolutionBinding` only if a
   result can require confidential material. Keep rendering free of external I/O.

### Example: an existing database and a new application version

The manifest declares the target image, Resources and Component Bindings.
The operator selects the Environment through the CLI context and supplies
installation choices in one [acquisitions file](../../src/habyctl/CliResourceAcquisitions.cs).
This example uses the input format of the [shared database test adapter](../../tests/Haby.PostgreSql.IntegrationTests/ResourceReferenceKernelTests.SharedDatabaseDelivery.cs).
Its type and service are test fixtures. Substitute your own registered format
and real observed identity. The fixture itself tests Resource delivery separately
from Kubernetes.

```json
{
  "imports": [{
    "resources": ["referenced"],
    "input": {
      "format": "test.shared-database-input/v1",
      "input": { "Name": "events" }
    },
    "credentialless": true
  }],
  "workloads": { "mode": "adopt-or-create" }
}
```

- **Existing installation.** Set `SupportsCredentialless` on the preparer only
  if verification works without an imported application secret. Return a
  credentialless group with no credential owner. Verify the actual database
  identity. No password, user creation or grant change belongs in this Import.
- **New installation.** For the same example use
  `{"provisions":["referenced"],"workloads":{"mode":"create"}}` instead.
  Provision the database using authorized system access. Reuse the existing
  application login. Never fall back to Provision after failed Import.
- **Dedicated imported credential.** For a type requiring a credential, replace
  `credentialless` with a `credential` object containing `slot` and `inputName`.
  Pass the value separately as [protected input](staged-resource-acquisition.md#cli-rehearsal).
  Do not combine both forms. Request management via the group's `management`
  entries only for explicitly supported capabilities. Adoption transfers no
  Resource management rights.

For shared delivery, allow both producers explicitly. In the linked test
`ProducerAction` is the Provision key, `DeliveryAction` constructs an exact
action key and `DeliverySlot` names the Provider's application slot.

```csharp
public override bool SupportsProducer(DurableActionExecutionKey producer) =>
    producer == ProducerAction ||
    producer == DeliveryAction(ResourceAcquisitionMode.ImportUseAndRetain);

public override string? SharedApplicationDeliverySlot(DurableActionExecutionKey producer) =>
    SupportsProducer(producer) ? DeliverySlot : null;
```

Return no slot for unrelated producers. The
[shared delivery example](credentialless-import-shared-delivery.md#registering-a-shared-delivery-producer)
shows the checks. Compose the connection string from the confirmed database
name, pinned endpoint and login, validated options and the application secret
supplied to the formatter at delivery. Never substitute a system secret.

### What the operator runs

After manifest import, use the Application record ID and revision number.
For the credentialless example the first deployment needs no stdin.

```text
habyctl plan create <application-record-id> <revision> --expected-absence --acquisitions acquisitions.json
habyctl plan check <plan-id>
habyctl plan commit <plan-id>
habyctl deployment generation execute <deployment-id> <generation>
habyctl deployment generation get <deployment-id> <generation>
```

`plan check` is optional. For an update use `--expected-generation <desired-number>`
instead of `--expected-absence`. Omit acquisition entries for unchanged confirmed
Resources. Import groups and protected inputs belong to the Plan. The adapter
does not stage them in a separate service.

When the Resource stage reports `ResourcesReady` and the generation has
Workloads, continue on the **same generation**.

```text
habyctl deployment generation submit <deployment-id> <generation>
habyctl deployment generation wait <deployment-id> <generation> --request-id <uuid>
```

Haby chooses actions for the selected objects at planning. It can adopt a
compatible Deployment and Service with their original UIDs and create a
missing dedicated ServiceAccount or headless Service. It refuses an unrelated
existing ServiceAccount or foreign ownership. Stop the previous manager first.
Haby prepares declared configuration before applying the target Deployment.
There is no intermediate `PreviousSource` generation. A rollout is possible.
Keep the previous source available to old Pods until they exit. See
[direct adoption](../adr/0071-direct-plans-and-workload-adoption.md).

### Render both authentication modes with one registration

For an unauthenticated endpoint return a `ConfigurationObject` containing
ordinary values. Even with a pinned formatter, this branch does not resolve a
secret. Nested secret references, projected secrets and deferred values are
invalid. For an authenticated endpoint return a root `ConfigurationDeferredValue`
matching the pinned formatter. Validate its exact output and binding before
material resolution. Both documents require authorization. Test different
Component options against one confirmed Resource and read the saved documents
again after restart. See [the rendering catalog](../../src/Haby.Application/ConfigurationRendering.cs).

## 1. Credentialless Reference

Start with the [status adapter](../../tools/Haby.Operator.Composition.Sample/CredentiallessReferenceAdapter.cs).
It observes one synthetic status Resource. It has no client dependency,
database-specific types, credential slots or formatter. Build the public
composition and run the focused contract check from the repository root.

```powershell
dotnet build tools/Haby.Operator.Composition.Sample -p:RestoreLockedMode=true
dotnet test tests/Haby.Application.Tests -p:RestoreLockedMode=true --filter "FullyQualifiedName~CredentiallessReferenceExampleTests|FullyQualifiedName~ResourceImportPreparationTests|FullyQualifiedName~ConfigurationRenderingCatalogTests|FullyQualifiedName~ResourceAcquisitionTests"
```

The status example check uses generated JSON metadata, the public registration and the actual
renderer. It checks an ordinary output and rejects a different output key,
foreign identity and unknown fields. It runs without a Host, PostgreSQL or
Kubernetes. The sample builds separately without test-assembly access.

Register the Resource and output contracts, a Provider codec and declaration,
typed preflight, exact admission and read-only action, evidence validator and
ordinary renderer. The Provider key identifies kind, configuration contract and
implementation. The execution key also includes Resource type, acquisition mode
and action contract. The output contract and key identify the one result the
graph expects. Keep these stable and version typed formats when their meaning
changes. Use the exact chosen configuration revision from the accepted Plan;
an alias can point elsewhere by the time the action runs.

For the sample, apply a `Provider` declaration with kind
`sample.status-service/v1`, configuration contract `sample.status-config/v1`,
implementation `sample.status-impl/v1`, properties `{"Site":"demo"}`, and
`"secretRefs":{}`. Bind a Provider alias to its revision. Register a manifest
Resource named `status` of type `sample.status/v1` with that alias and empty
properties. Use this acquisitions file for the direct Plan.

```json
{
  "references": [{
    "resource": "status",
    "input": {
      "format": "sample.status-input/v1",
      "input": {"Name": "service-status"}
    }
  }]
}
```

Use the [public Plan, Commit and Execute sequence](staged-resource-acquisition.md#public-operator-sequence).
Execute completes this Resource-only generation.
The sample verifies the frozen target and the expected one-member group.
Haby's `ResourceObservationAttempt.PrepareAsync` starts and marks that exact
operation or recognizes its existing open marker. The adapter verifies its
target, then publishes the typed result, identity association and evidence
through `IResourceObservationAcceptance.CompleteAsync`. That boundary checks
the whole group and stores the result atomically. Use a binding and Profile
rule selecting renderer `sample.status-json/v1` to project the confirmed
ordinary value into a document. Delivery still requires authorization for the
selected document revision.

After an interrupted response, check the exact accepted receipt first. If the
receipt is absent and the same open attempt is proven, a read-only adapter can
observe again under current authority. A missing or mismatched attempt is a
refusal. The example uses no mutation fallback.

## 2. Shared Reference

The [shared service example](../../tools/Haby.Operator.Composition.Sample/ReferenceAdapter.cs)
adds a typed sharing contract and a deferred rendering path. Compatible peers
must agree on the verified identity and sharing decision. It declares real
`SystemAccess` and `ApplicationDelivery` slots. The observer resolves the
first slot for its exact Environment, Provider revision and secret version.
The renderer binds the second slot to the exact output, render pin, options and
formatter implementation. It resolves material only for authorized delivery.
Document authorization and current shared-use authorization are both required;
revoking the applicable use denies subsequent requests. Previously confirmed
association or a saved rendering does not grant access.

The existing `Published_Reference_adapter_uses_stock_authenticated_intake_confirmation_delivery_and_restart`
case exercises the separately built sample through public Host calls, including
restart and delivery refusal after revocation.

## 3. Import an existing Resource

Read [PostgreSQL paired Import](../../src/Haby.PostgreSql/PostgreSqlImportAction.cs)
with the [operator guide](267-postgresql-import.md). The stock Host already
registers `AddPostgreSqlExistingPairImport`. The admitted database and login
share one observation group. Prepare or reopen each exact member attempt, verify
the external pair once, and publish both typed outputs, reservations and the
protected application credential binding in one acceptance. Failure or uncertain
acceptance never grants application access or permits an external repair.

Accept protected named inputs through Plan intake only where the registered
capability requires them. Use a credentialless Import only if its exact
capability allows it. Keep raw material out of acquisition payloads, outputs,
render pins and diagnostics. In a shared-use path, keep verification authority
separate from any explicit `ApplicationDelivery` capability. A valid output
from one producer does not enable another producer's renderer or use.

`Existing_pair_with_administrator_owned_public_schema_imports_without_external_mutation_after_restart_and_lost_response`
covers the real paired evidence, interruption, resume and no external mutation.

## 4. Provision a new Resource

Follow the stock [database Create action](../../src/Haby.PostgreSql/PostgreSqlDatabaseCreateAction.cs)
and [paired Provision planning](../../src/Haby.PostgreSql/PostgreSqlPairPlanning.cs).
Their exact action pins, reservations and output dependencies identify each
effect. The database Restrict action, for example, requires the confirmed
database identity from the Create producer before changing permissions.
Start or prepare a durable attempt, commit its marker, then perform the
specific mutation. Validate the response and conditionally record the
confirmed result for that attempt. Keep the Provider's mutation semantics and
identity checks in the typed adapter. Publish ordinary or confidential delivery
through its explicitly supported output/renderer contracts.

An unmarked interrupted attempt may be prepared again. An uncertain marked
mutation must not repeat merely because the result is absent. The
[standalone PostgreSQL database recovery](../../src/Haby.PostgreSql/PostgreSqlDatabaseRecovery.cs)
is an audited, scoped assignment with a live identity/absence check. It cannot
recover an arbitrary paired graph or replace typed dependent evidence.
Adapters lacking an explicit reconciliation contract leave such operations
for supported inspection and operator action. The case
`Public_shared_database_delivery_formats_confirmed_import_and_provision_with_same_real_account`
uses the stock Host and real PostgreSQL to verify publication and delivery from
both producers. See
[ADR-071](../adr/0071-direct-plans-and-workload-adoption.md) and
[ADR-068](../adr/0068-one-active-execution-per-deployment.md) for the durable
boundaries and current action authority requirements.

## Recover an uncertain Provision effect

Implement `IProvisionRecoveryHandler` for the exact registered Provision
action and implementation. Register it alongside the normal action and typed
output validator. A codec, action description or execution registration alone
does not provide recovery support. See the [synthetic account example](../../tools/Haby.Operator.Composition.Sample/ProvisionRecoveryAdapter.cs).
It passes the accepted key, pinned Provider revision, action payload and
original attempt to the adapter. The read-only inspection uses the same service
identity as the action. Its result has a safe identity and a typed output when
the operation requires one.

- Return `Confirmed` only when external evidence ties the effect to this
  attempt. A matching name, password or grant does not establish that tie.
- Return `Exists` for a compatible identity with verified access and output
  and unknown origin. An operator must explicitly accept responsibility.
  Return `Conflict` for known foreign or incompatible state and `Unknown`
  when evidence, registration or credentials cannot establish a result.
- Mark an `Absent` observation retry-safe only with a Provider-specific
  guarantee that the earlier request cannot still take effect or that the
  same external idempotency key prevents duplicate effects. PostgreSQL database
  Create has no such opt-in. The sample's service boundary must positively
  establish that the earlier request cannot finish.

Haby ties the decision to the inspected identity, exact attempt and fresh
catalog authority. It atomically stores the audit and typed result or a single
retry authorization, keeping the original attempt evidence. A typed dependent
operation can continue after accepted evidence. Operator acceptance does not
create lifecycle or delivery authority. Ordinary Execute retains the only
dispatch boundary. Exact decision replay reads the immutable receipt and does
not probe or mutate the service again.

The [operator recovery procedure](alpha-operator-local.md#explicit-recovery-of-one-uncertain-operation)
and [ADR-072](../adr/0072-operator-assisted-provision-recovery.md) describe the
supported public calls and PostgreSQL limits. The published sample project
builds the typed adapter. The focused
`Public_provision_recovery_keeps_original_attempt_and_advances_through_ordinary_execute`
case supplies a controlled external service and calls the real public Host
against an isolated PostgreSQL catalog.

## Before handing off an adapter

Run the fast checks above and add focused tests for your adapter. Use a
public Host composition for the scenarios your integration supports.

| Scenario | Evidence to collect |
| --- | --- |
| New database and existing database | Both paths deliver the expected database and login. Import performs zero writes. Compare the physical identity before and after. |
| Update and restart | Reuse the same confirmed identity without repeating creation or asking for the same credential. Reject identity drift. |
| Interrupted operation | Resume a read using the exact receipt or open attempt. For a write with unknown outcome, prove no blind retry. |
| Configuration | Ensure ordinary output needs no credential. Check missing or revoked access denies confidential delivery. Inspect logs and previews for leaks. |
| Mixed migration | Use one real rollout to check preserved UIDs, the new image, authorized configuration and persisted Applied. Test individual refusal cases below the cluster level. |

The examples cover Bindings within one Application. See
[Cross-Application exports](../adr/0073-declarative-resource-exports.md) for a
consumer that also binds to a Resource owned by another Application. The Host
validates that export, checks current ApplicationDelivery eligibility, and
authorizes the consumer's document independently.
