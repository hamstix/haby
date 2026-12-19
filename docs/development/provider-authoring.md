# Author a Resource Provider

This guide is for adapters that run in a composed Haby Host. The adapter
declares Resources, verifies or changes its external system, and publishes typed
evidence. The stock Host plans, commits, executes and delivers configuration.

## 1. Start with one read-only Resource

Build the [public composition sample](../../tools/Haby.Operator.Composition.Sample/Haby.Operator.Composition.Sample.csproj)
and run its shortest contract test from the repository root.

~~~powershell
dotnet build tools/Haby.Operator.Composition.Sample -p:RestoreLockedMode=true
dotnet test tests/Haby.Application.Tests -p:RestoreLockedMode=true --filter "FullyQualifiedName~CredentiallessReferenceExampleTests"
~~~

The [status adapter](../../tools/Haby.Operator.Composition.Sample/CredentiallessReferenceAdapter.cs)
uses one synthetic service status, one typed Reference input and one ordinary
JSON result. Its contract test runs the real renderer and rejects foreign
identity, unexpected output keys and unknown fields. It runs in memory. The composition sample builds against public Haby
contracts in a separate Web SDK project.

Start a downstream Web SDK project with a reference to Haby.Operator.Host.
Copy the status adapter into that project and change its declarations, client
and typed evidence to match your service. Use its registration method in the
composition callback. For example, with the sample file in the same project:

~~~csharp
using Haby.Operator.Composition.Sample;
using Haby.Operator.Host;

if (args.FirstOrDefault() == "operator-token-issue")
    return await LocalOperatorIssuance.RunAsync(args[1..], Console.Out, Console.Error);

await using var app = await OperatorHostApplication.BuildComposedMigratedAsync(
    args, (services, _) => CredentiallessReferenceAdapter.Register(services));

await app.RunAsync();
return 0;
~~~

[The sample program](../../tools/Haby.Operator.Composition.Sample/Program.cs)
also contains an stdin start/stop protocol, probe endpoint and fixture
registrations for integration tests. Use the
[local operator setup](alpha-operator-local.md) for a running catalog, operator
credentials and CLI context. Use habyctl or the generated `ManifestOperator` client against the composed Host.

## 2. Bound Haby and adapter responsibilities

| Haby owns | The adapter owns |
| --- | --- |
| The whole Application, graph, immutable Plan and accepted generation | The typed Resource or exact group, direct dependency shapes, and typed action payloads |
| Exact Provider selection, catalog ownership, reservation conflicts and the durable attempt journal | Physical identity, Provider-specific naming, external ownership checks and the effect of each operation |
| Plan freshness, Commit, scope and output-selector validation, current authority and generation progress | The site's read-only observation or mutation, receipt verification, and eligible recovery evidence |
| Workload adoption, rollout, readiness, Applied, Binding resolution and authorization for each delivered document | Interpretation of confirmed output, rendering options, and formatting the authorized application credential |

Plan describes the effects and Check revalidates the frozen inputs. Commit
accepts one exact Plan ID and rechecks
the current admission conditions. Execute runs accepted operations. For
Workloads, Submit and Wait remain separate actions for the same generation.
Keep acquisition, rendering and Workload rollout at those existing
boundaries. See [ADR-071](../adr/0071-direct-plans-and-workload-adoption.md)
and [ADR-075](../adr/0075-provider-isolation.md).

Composition adds exact registrations to the stock Host. Register one adapter
per exact key. Haby resolves a Provider kind, configuration contract and
implementation. An action key also identifies Resource type, acquisition mode
and action contract. The output has its own contract and key. Version each
meaningful format change with an explicit identity. Keep parsing strict and use
generated JSON metadata for production serialization.

## 3. Work with scoped Resource inputs

[ResourceOperationInputs](../../src/Haby.Application/ResourceOperationInputs.cs)
identifies the exact revision and Environment, the current Resource key and
its scoped members.

- **Owned** has the Resource declaration, exact Provider pin and acquisition
  request. Read properties and acquisition mode from this member. Haby
  constructs the scope and holds the original frozen Plan.
- **Members** contains the necessary direct Resource dependencies and explicit
  acquisition-group members. Declare dependency metadata with
  [ResourceTypeDefinition.Dependency](../../src/Haby.Manifest/ManifestContractCatalog.cs).
  PostgreSQL Provision can include a same-Provider login that directly targets
  its database. Treat the pair as one typed relationship. Independent pairs
  remain separate even under the same alias.
- **Pins** identify the Environment, Provider instance, exact configuration
  revision and implementation, plus applicable pinned naming or placement
  inputs. Runtime uses the accepted pins even if an alias now points elsewhere.
  When a handler needs configuration, load the exact revision from the
  configuration store. Use the same typed field and version checks at execution
  that you use for admission and evidence.
- **Credentials** are protected inputs or exact references with an owner and
  purpose. Haby strips the acquisition credential from a foreign direct
  dependency. Resolve only material required for this operation. Shared
  `SystemAccess` supports a Provider operation. `ApplicationDelivery` is a
  separate grant for authorized configuration. Keep material out of Plan
  inputs returned to operators, action payloads, outputs, render pins and
  diagnostics.

**Owner identity.** `ApplicationId` is the logical name in the manifest's
`metadata.id`. `Revision.ApplicationRecordId` is the catalog record ID.
Keep using the record ID with the Environment and Resource key for catalog
ownership, reservations and credentials. Use the logical name for comparisons
required by the external service's typed contract.

Haby supplies `inputs.ApplicationId` from the frozen declaration for planning,
execution and reuse. `ForMember` preserves that name. Before calling the acquisition
preparer, Haby resolves the requested immutable revision and supplies
`request.ApplicationId` from that declaration. This internal value comes from
the exact revision even if a caller includes a different name in its payload.
A typed claimed service name remains an assertion to validate, and actual
external identity and ownership still require their usual evidence. The
built-in PostgreSQL pair and public protected Reference sample verify exact record owner,
frozen input and protected credential independently.

Application Bindings, exports, unrelated Resources and Workloads remain with
Haby. Use the declared dependency key and check its type and applicable exact
Provider pin. Declare output dependencies using typed selectors to confirmed results.
At execution, [AcceptedOperation](../../src/Haby.Application/ExternalOperationOutputs.cs)
contains the scoped Inputs, the current Node, related Nodes and, if applicable,
its exact ObservationGroup. Use `IExternalOperationOutputs.ConsumeAsync` with
the consumer key and declared selector to read a dependency's confirmed
result. A missing or mismatched direct dependency is a refusal. Unrelated
Resources and Bindings never enter the choice.

For a physical name, implement the naming policy from the exact scoped input.
The optional PlannedName method exposes the claim in its Provider scope. Haby
checks conflicts against other planned and retained claims. Execute checks
physical availability and ownership at the external system. Complete managed
groups may be added, reused or retained independently. A retained group
preserves the original ownership, evidence, data and reservation. Haby checks
active consumers before accepting retirement.

## 4. Register the acquisition and reuse modes you support

Every supported acquisition needs a Resource definition, versioned Provider
configuration codec, declaration adapter, typed preflight and the exact action
admission and execution registrations that its handlers implement. Publish
an output contract and exact producer validator where the graph or delivery
consumes a result. Register a renderer for a Resource whose output appears
in configuration. The mode rows below add the following responsibilities.

| Mode | Required for this mode | Optional capabilities |
| --- | --- | --- |
| Reference | Typed target, `IReadOnlyResourceObservationHandler` and IResourceReferenceOutputContract. Verify identity and record the scoped nonexclusive association with the observed result. For prepared groups use `IResourceAcquisitionPreparer` and confirm exact members and credential ownership atomically. | Typed sharing policy and a declaration of shared `SystemAccess` or `ApplicationDelivery` where supported. The [shared Reference sample](../../tools/Haby.Operator.Composition.Sample/ReferenceAdapter.cs) adds both. |
| Adopt | Explicit exact selection with `IResourceAcquisitionPreparer`, `IReadOnlyResourceObservationHandler` and `IResourceObservationOutputContract`. Verify existing identity and complete managed lifecycle parity before accepting the group; use the same managed guards as Provision. | Protected or credentialless groups where the adapter supports the precise mode and input. Reuse verification, typed naming and output delivery remain separate capabilities. |
| Provision | Exact admission and `IDurableActionHandler` for each actual write, with explicit dependencies, durable dispatch markers and confirmation. Supply typed results when the graph needs evidence. | `IDurableResourcePlanComposer` for configuration-dependent pure graph composition, planned-name projection and `IProvisionRecoveryHandler` for supported exact effects. See the [database Create action](../../src/Haby.PostgreSql/PostgreSqlDatabaseCreateAction.cs) and [typed recovery sample](../../tools/Haby.Operator.Composition.Sample/ProvisionRecoveryAdapter.cs). |
| Reuse | Preserve the direct original management identity and confirmed output. For supported managed updates, implement the exact `IDurableResourceReusePolicy` for accepted and target scoped inputs. Keep pure evidence validation on the original output contract. | Opt in to addition or Retain with the corresponding policies. Register `IDurableResourceReuseVerifier` when later use requires a live read, such as observed-pair identity and access checks. Implement `VerifyGroupAsync` for an exact multi-member observation. |

Use the same Resource type and output shape for new and existing installations
when the service represents the same kind of Resource. Register Provision, Reference and Adopt as distinct action keys. Omission requests Provision only on first acquisition. Reference never grants management; verified explicit Adopt has the same supported lifecycle as Provision. A failed verification leaves the external object untouched. For a protected observation group, declare its credential slot and use a named protected Plan input. Credentialless groups explicitly select a registered capability.

IResourceAcquisitionPreparer.PrepareAsync receives the request and a dictionary
of the exact selected Resource declarations. Validate the selected keys,
typed properties and direct relationship against that dictionary. Its count
can prove the size of that selected group. Whole-Application Resource counts,
Workload or Binding scans and Profile queries have no place in acquisition preparation.
For supported replacement of an existing protected Reference credential, implement
`MatchesPreparedInput(input, prepared)` as a pure typed identity comparison. The
method defaults to false. The dictionary holds the exact frozen nonsecret prepared
payload for each selected member. Decode and compare the required identities and
relationships, rejecting malformed or mismatched evidence. Do not query the Provider,
read credentials, or call preparation again. Haby independently verifies the selected
members, ownership, mode, slot, current generation and credential authority before
read-only verification and conditional promotion.
Admission and execution use ResourceOperationInputs and the exact operation
group. Validate options through `ConfigurationRendererContract.ValidateOptions`
when Haby constructs and revalidates the render pin. Invalid options refuse
that configuration even when acquisition preparation succeeds.

Keep `ValidateOptions` pure. With `complete: false`, check each fragment
independently. With `complete: true`, also check relationships such as
queue references to declared exchanges. Haby checks defaults as a complete
set and checks the merged result. [ADR-076](../adr/0076-direct-import-validation.md)
requires these checks for all affected Bindings before the first external
read in a direct observation Plan. Haby reuses resolved options when binding
the final graph, then checks the exact producer and Output contract.

Reuse checks use confirmed original evidence. Pure validation compares the
pinned source and target. A live verification capability performs a bounded
read outside catalog transactions before later use under current authority.
A saved receipt or configuration document carries provenance, while new
authorization checks remain at the action or delivery boundary.

For a Binding with shared Provider inputs, expose only selected values through
its declared renderer. A static selector overrides `SharedApplicationDeliverySlots(producer,
options)` as before. If the selection depends on the Provider, declare the
exact required non-secret setting names with `SharedApplicationDeliveryFactNames`.
The registered typed Provider codec projects only those values through
`SharedDeliveryFacts`. From these frozen facts and effective options, override
`SharedApplicationDeliverySlots(producer, options, facts)` to return the exact
named slots. Return an empty list for valid ordinary local delivery and `null`
for an unsupported setting. A Provider that supports ordinary anonymous delivery
can declare only always-required slots in `RequiredSecretSlots` and expose the
permitted superset in `AllowedSecretSlots`. Its typed `Bind` and codec enforce
mode-specific requirements. An explicit anonymous setting can omit every
ApplicationDelivery reference, while a setting requiring a credential refuses a
missing reference. No placeholder secret or unused grant is needed. The original
acquisition mode and registered action remain the same. The renderer can receive the exact selected slots through its
three-argument `Render` overload. Replay checks the selection from the frozen
facts and applies current authority independently. Do not copy secret material
or the complete configuration into these facts. See the [Reference sample](../../tools/Haby.Operator.Composition.Sample/ReferenceAdapter.cs).
Use an ordinary configuration fragment for nonsecret settings and one deferred
value for each selected secret (for example `apiToken` and `signingKey`). The
formatter validates its own arguments, and `IConfigurationResolutionBinding`
binds each deferred value to the exact scope and SecretRef. A settings-only
selection needs no synthetic secret or account. Keep opaque Provider authority
and system credentials outside all rendered fragments. The Host checks the whole
selected set before resolving any material.
An export additionally needs an explicit `ExportApplicationDelivery` capability
returning a `SharedApplicationDelivery` with exact named scopes, and a
corresponding `ExportRefreshedApplicationDelivery` if the adapter supports
refresh. An eligible capability is not an implicit authorization to consume
all values; each Binding selects its own exact set.

## 5. Trace a registration to delivered configuration

1. **Register the adapter.** The status sample's Register method adds the
   Resource and output definitions, codec, declaration and preflight, exact
   admission, observer and output validator, and the renderer contract and
   implementation. It uses ordinary output. For confidential configuration,
   also register the formatter contract, its implementation identity and
   `IConfigurationResolutionBinding`, as the shared Reference sample does.
2. **Apply the Provider and bind an alias.** For the status sample, declare
   kind `sample.status-service/v1`, configuration contract `sample.status-config/v1`
   and implementation `sample.status-impl/v1`, with properties {"Site":"demo"}
   and empty secretRefs. Apply the Provider and bind `status.primary` to its exact
   revision using [checked alias administration](alpha-operator-local.md#exact-provider-checks-and-checked-alias-administration).
   The Host freezes that resolution when it creates the Plan.
3. **Import an Application manifest.** Set `metadata.id` to `service-status`.
   The sample's typed Reference target name must match that logical ID.
   Declare status with type
   `sample.status/v1`, Provider alias `status.primary` and empty properties.
   Bind the desired Component to the local status Resource. Use a
   [Profile rule](134-profile-operator-path.md) for the Component's binding
   slot that selects `sample.status-json/v1` and projects the result into the
   settings document. For a cross-Application Binding, the consumer declares the
   export reference and Haby validates it under [ADR-073](../adr/0073-declarative-resource-exports.md).
4. **Create and commit the exact Plan.** The status acquisition file is:

   ~~~json
   {
     "references": [{
       "resource": "status",
       "input": {
         "format": "sample.status-input/v1",
         "input": {"Name": "service-status"}
       }
     }]
   }
   ~~~

   Select the Environment in the operator context. Use the imported Application
   record ID and revision. Review the saved operations and commit the Plan ID
   returned by Create. Check is optional. For an update, use
   `--expected-generation` with the current desired generation. Omit acquisition
   entries for unchanged confirmed Resources.

   ~~~text
   habyctl plan create <application-record-id> <revision> --expected-absence --acquisitions status-acquisitions.json
   habyctl plan check <plan-id>
   habyctl plan commit <plan-id>
   habyctl deployment generation execute <deployment-id> <generation>
   habyctl deployment generation get <deployment-id> <generation>
   ~~~

5. **Observe or dispatch.** For Reference or Adopt, check the exact accepted
   target, mode, group, scoped Nodes and pinned ownership. First return any
   existing accepted receipt. Prepare or reopen the marked attempt for **each**
   group member before reading the external system. Use the returned failure
   if an attempt cannot be prepared. Verify the group once, then call
   `IResourceObservationAcceptance.CompleteAsync` once with all member
   confirmations, the evidence, exact associations or reservations, and any
   protected credential binding. The
   [stock pair action](../../src/Haby.PostgreSql/PostgreSqlExistingPairAction.cs)
   shows this order. The status sample uses a one-member Reference group.
   Provider preflight and later reuse verification are separate read-only
   checks outside this acquisition attempt. A Provision write uses its own
   durable dispatch marker and verified result for that exact attempt.
   Execute reaches Applied for a successful Resource-only generation. With
   Workloads, continue from ResourcesReady with
   [explicit Workload advance](staged-resource-acquisition.md#public-operator-sequence).
6. **Render and deliver.** The renderer receives the confirmed binding output,
   frozen Provider and options. Return an ordinary `ConfigurationObject` for
   unauthenticated values. For confidential output, return a root
   `ConfigurationDeferredValue` tied to the exact formatter; the delivery
   path validates the binding and pin before it resolves material. In the
   [shared delivery example](credentialless-import-shared-delivery.md#registering-a-shared-delivery-producer),
   explicitly allow the exact producing actions and select the named
   `ApplicationDelivery` slots from normalized options and, when needed, frozen Provider facts. An authorized consumer
   receives the selected document revision.
   Current document and shared-use authority are checked together. For a
   Resource-only deployment, use [authorized configuration delivery](148-authorized-configuration-delivery.md).
   A Workload uses the confirmed runtime publication and its own authorized
   recipient.

## 6. Handle refusals and interrupted effects

Reject unsupported type, format, identity or dependency during pure admission.
Missing pinned configuration or credentials refuse the action through the
typed execution outcome. Use bounded diagnostics without input contents,
secrets or raw external error messages. Distinguish an unavailable pre-dispatch
input, definite rejection and uncertain dispatched mutation. Preserve the
attempt and its marker so operators can inspect the resulting state.

A read-only Reference or Adopt may re-observe the same open attempt under
current authority. Return the existing receipt on an exact accepted replay.
A changed Plan requires new admission and its own protected inputs. After
Commit, any new proposal targets the current desired generation and Haby
checks whether that generation can be superseded. Active execution or
unresolved effects require the existing recovery path. See
[ADR-068](../adr/0068-one-active-execution-per-deployment.md).

### Recover an uncertain Provision effect

Register `IProvisionRecoveryHandler` alongside the exact Provision action and
its output validator. The [contract](../../src/Haby.Application/ProvisionRecovery.cs)
passes the accepted operation, pinned scoped evidence and original attempt.
The handler inspects the external identity using the same authorized Provider
and a read-only operation.

- Confirmed requires external evidence that ties the effect to that attempt.
  An object that matches only the name or credentials is insufficient.
- Exists means the object is compatible, with verified identity and required
  output, while its origin remains unknown. An operator must explicitly accept
  it. Conflict is known incompatible or foreign state. Unknown leaves the
  effect unresolved when the adapter lacks sufficient evidence or authority.
- Absent enables a single ordinary Execute retry only if the adapter proves
  the earlier request cannot still succeed, or the same external idempotency
  key prevents another effect. The stock PostgreSQL Create path does not offer
  that retry guarantee.

Haby rechecks the inspected identity, attempt and authority before storing
the result or one retry decision. It keeps exact historical evidence and
returns the original decision on replay. Operator acceptance does not
grant application delivery authority. Use the
[operator recovery procedure](alpha-operator-local.md#explicit-recovery-of-one-uncertain-operation)
and [ADR-072](../adr/0072-operator-assisted-provision-recovery.md). The stock
standalone PostgreSQL assignment has narrower evidence rules; adapters with
typed dependents supply the required evidence rather than relying on that
legacy exception.

## 7. Test the production paths at the smallest useful level

Follow [ADR-069](../adr/0069-simple-designs-and-execution-cost.md#test-the-production-behavior).
Use the production decision point. A controlled service client, clock or
fault hook can exercise the case. A second planner, executor or operator
service cannot verify the shipped decision.

| Level | Smallest useful check |
| --- | --- |
| Pure contract | Compare local actions and reuse before and after adding a second independent group under one alias, an unrelated Binding or a foreign Provider. Refuse a missing dependency or wrong alias in a directly coupled pair, invalid render options and invalid output. When porting a legacy owner check, also refuse an external owner bound to a different exact record. The [PostgreSQL comparison](../../tests/Haby.PostgreSql.IntegrationTests/PostgreSqlPairPlanningTests.cs) invokes the real admission and composition without a database. |
| Public Host with owned catalog | Plan, Commit and Execute through the generated client. Check the exact group membership, restart between marking and accepting, confirm the same attempts once, and verify authorized delivery. [Reference admission](../../tests/Haby.PostgreSql.IntegrationTests/OperatorReferenceAdmissionTests.cs) uses a separately built non-friend composition. |
| Real external boundary | Verify the actual external effect and expected refusal. For PostgreSQL use the owned fixture and [stock execution and read-only rejection](../../tests/Haby.PostgreSql.IntegrationTests/OperatorExecutionIntegrationTests.cs). Check ambiguity and exact recovery in the [Provision recovery test](../../tests/Haby.PostgreSql.IntegrationTests/OperatorProvisionRecoveryTests.cs). |
| Workload delivery, if supported | Check real rollout and authorized runtime configuration where those are the guarantee. Use a narrow fixture for each refusal, including missing credentials, a foreign target, revoked delivery and prior-effect uncertainty. |

The shared PostgreSQL fixture, production checkpoints, restart and
backup/restore checks remain available. The private checkpoint simulator,
its gRPC contract and its test provisioner were removed. The ordinary and
installed PR checks retain their required non-PostgreSQL gates. Full
PostgreSQL execution follows the [qualification policy](postgresql-block-qualification.md).

## 8. Migrate an adapter from the previous main to #411

Use the table when porting from the main preceding #411. Compare your
prepared input and execution evidence to the exact owner and selected group
before enabling a migrated registration.

| Previous C# or integration | #411 |
| --- | --- |
| IDurableActionAdmissionHandler.Validate(resourceId, resource, inputs) and Plan(resourceId, resource, inputs) | Validate(ResourceOperationInputs inputs) and Plan(ResourceOperationInputs inputs). Read `inputs.Resource` and inputs.Owned. |
| Typed handler PrepareNode(id, resourceId, resource, inputs) | PrepareNode(id, inputs). The typed Prepare(declaration, references) hook remains. |
| IDurableResourcePlanComposer.ValidateGraph(spec, resource, inputs, configuration, graph) | ValidateGraph(inputs, configuration, nodes). The inputs and nodes are scoped, with configuration pinned. Validate and Plan receive the same scoped inputs and configuration. |
| Execution reading `accepted.Inputs.Providers`, `accepted.Spec` or `accepted.Graph.ObservationGroups` | Use `accepted.Inputs.Owned`, Members, `accepted.Provider`, `accepted.Node`, `accepted.Nodes` and accepted.ObservationGroup. Match the exact group members and credential owner. Use a typed selector for confirmed dependency output. |
| IResourceAcquisitionPreparer.PrepareAsync(request, spec, token) | PrepareAsync(request, resources, token). Validate the exact selected Resource declarations and their typed direct relationship. Return a credentialless group or identify the selected credential-owning member. Haby attaches the protected input. |
| Reuse, addition, retention and naming policies take whole manifests and planning inputs | Compare CanReuse(accepted, target, configuration) using scoped original and target. CanAdd and CanRetain take one scope plus a set of existing or remaining member IDs, respectively. SameNames(original, proposed) compares scoped naming inputs. PlannedName(inputs) is optional. |
| Whole-manifest logical owner lookups | Compare the typed claim with authoritative `inputs.ApplicationId` during admission and execution, or `request.ApplicationId` in acquisition preparation. Keep catalog ownership on the exact `ApplicationRecordId`. |
| Provider code reading Profiles or Binding options from the whole Application | Keep projection choices in the Host. Configure renderer defaults and validate options on ConfigurationRendererContract. |
| Bounded membership opt-in and aggregate CanReuse helper | Remove `RequiresBoundedMembershipTransition`, `AllowsBoundedMembershipTransition` and aggregate calls. Keep exact per-Resource policies and complete group validation. |
| `ICheckpointDatabaseProvisioner`, `PostgreSqlCheckpointExecutor`, `InMemoryDesiredStateStore` and the private Checkpoint RPC | Port callers to the production Host or its current durable action, observation and recovery interfaces. Production checkpoints and the stock Provider compatibility/preview capability remain separate. |
| Older ChangeSet or staged Resource Import tooling | Submit one direct immutable Plan with typed acquisition inputs and any protected material supplied separately. Commit the Plan ID and use ordinary Execute. |

For a typed handler, the node factory migration is:

~~~csharp
// Previous main
public override IReadOnlyList<DurableOperationNode> Plan(
    ManifestLocalId resourceId, NormalizedResource resource, DurablePlanningInputs inputs) =>
    [PrepareNode(OperationId.Create(resourceId.Value + "-create"), resourceId, resource, inputs)];
~~~

~~~csharp
// #411
public override IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs) =>
    [PrepareNode(OperationId.Create(inputs.Resource.Value + "-create"), inputs)];
~~~

If the adapter contract requires its typed service name to match the Haby
logical Application ID, compare the already decoded value in admission:

~~~csharp
if (input.ServiceName != inputs.ApplicationId.Value) return false;
~~~

Use the enriched request in acquisition preparation and return a typed refusal
before accessing the external target:

~~~csharp
if (request.ApplicationId is not { } applicationId || input.ServiceName != applicationId.Value)
    return new(ResourceAcquisitionPreparationStatus.UnsupportedMode);
~~~

`ServiceName` is an example field in the adapter's typed payload. The status
sample implements the same comparison with `Target.Name`. Use the field your
contract defines. At execution, look up the accepted operation using the
durable operation key.
The previous accepted object exposed the whole graph. With #411, select the
scope and exact input directly:

~~~csharp
var accepted = await outputs.FindAcceptedAsync(operation.Key, token);
if (accepted is null)
    return new(DurableExecutionOutcome.InputUnavailable, operation);

var pin = accepted.Provider;
var owned = accepted.Inputs.Owned;
var group = accepted.ObservationGroup;
~~~

Pass the pin and exact owner to typed configuration and credential resolution.
For a validated read-only group with no accepted receipt, collect the marked
attempts before the external read:

~~~csharp
var attempts = new Dictionary<OperationId, Guid>();
foreach (var id in group.Operations)
{
    var key = operation.Key with { OperationId = id };
    var (attemptId, failure) = await ResourceObservationAttempt.PrepareAsync(
        journal, key, clock, token);
    if (attemptId is not { } attempt)
        return failure!;

    attempts.Add(id, attempt);
}
~~~

After the group read, use those exact IDs in `ObservationOperationConfirmation`
records and submit one CompleteAsync call. This code applies to Reference and
Adopt. Unknown Provision outcomes follow the audited recovery path.

### Placement contracts

A placement adapter registers `IPlacementCodec` with its exact `Metadata`
(`PlacementContract`: portable kind and API version, persisted contract and
format version). The Host selects that registration for decoding and reading
the adapter declaration; both identities must agree with the portable
envelope. The same `habyctl placement validate`, `import` and `get` commands
work for registered placement kinds and display safe metadata. Preserve the
original portable document for CLI reimport. Authorized typed RPC retrieval
remains available for catalog-only recovery.
