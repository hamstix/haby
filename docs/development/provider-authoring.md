# Author a Resource Provider

The [public composition sample](../../tools/Haby.Operator.Composition.Sample/Program.cs)
calls `OperatorHostApplication.BuildComposedMigratedAsync` from a Web SDK
project that references `Haby.Operator.Host`. Its callback adds Provider
registrations to the stock Host. The Host retains authentication, Plan and
generation state, dispatch, recovery and delivery authorization. Adapters define
their typed external operations, evidence and output formats.

## 1. Credentialless Reference

Start with the [status adapter](../../tools/Haby.Operator.Composition.Sample/CredentiallessReferenceAdapter.cs).
It observes one synthetic status Resource. It has no client dependency,
database-specific types, credential slots or formatter. Build the public
composition and run the focused contract check from the repository root.

```powershell
dotnet build tools/Haby.Operator.Composition.Sample -p:RestoreLockedMode=true
dotnet test tests/Haby.Application.Tests --filter FullyQualifiedName~CredentiallessReferenceExampleTests
```

The check uses generated JSON metadata, the public registration and the actual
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
