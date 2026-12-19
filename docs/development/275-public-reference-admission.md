# Initial downstream Reference admission (275-E)

> **Current Reference entry point.** The original #275-E acceptance is historical;
> [ADR-081](../adr/0081-resource-acquisition.md) and [ADR-071](../adr/0071-direct-plans-and-workload-adoption.md)
> define the current acquisition API. The [archived original card](https://github.com/hamstix/haby/blob/6e93b1f07acd2095195d744983d2deb8d7a7e683/docs/development/275-public-reference-admission.md)
> retains the old qualification details. Use the [Provider authoring guide](provider-authoring.md)
> and [current operator sequence](staged-resource-acquisition.md#public-operator-sequence).

The authenticated operator admits explicit Reference with ordinary confirmed
outputs and independent configuration authority. Reference preserves consumption-only
semantics. Existing protected groups also use Reference; explicit Adopt transfers
managed lifecycle authority only after verified parity. Omitted first acquisition
mode means Provision, subject to exact registered support. Neither a Reference nor
an omitted unsupported mode falls back to another acquisition mode.
## Build-time composition

A downstream Web SDK executable references `Haby.Operator.Host` and calls
`OperatorHostApplication.BuildComposedMigratedAsync`. In its callback register:

- `ResourceTypeDefinition` and `OutputContractDefinition` with closed schemas.
- A single exact Provider codec instance, its `IProviderDeclarationAdapter` and
  `IProviderPreflightHandler`; declarations and reload use that same codec.
- Exact `IDurableActionAdmissionHandler` and `IReadOnlyResourceObservationHandler`
  registrations, including `ResourceAcquisitionMode.Reference` in their key.
- `IResourceReferenceOutputContract`, or explicit
  `IResourceReferenceSharingContract` when compatible sharing is supported.
- The matching `ConfigurationRendererContract`, `ConfigurationFormatterContract`,
  `ConfigurationFormatterImplementation`, `IConfigurationRenderer`,
  `IConfigurationFormatter` and `IConfigurationResolutionBinding`.

The Host assembles these with its stock definitions into one immutable catalog
snapshot. It validates current related capability registrations before listening;
conflicting schemas, ambiguous implementations and missing required capabilities
fail startup and preserve existing disposal behavior. Stock PostgreSQL/Kubernetes
registrations remain available. Do not replace authentication, engine registries
or catalog singletons. This is trusted build composition, not a security sandbox
or validation of every superseded persisted revision.

The [verification executable](../../tools/Haby.Operator.Composition.Sample/ReferenceAdapter.cs)
is a complete small example using only public engine APIs, source-generated JSON
metadata and a closed typed Reference adapter. Its external observation is
explicitly synthetic. It is not a friend assembly and does not grant production
readiness to a service integration.

### Exact preflight identity

Implement `ProviderPreflightHandler<TConfiguration>.CheckTypedAsync` with a
`ProviderPreflightContext` argument. The engine supplies its selected persisted
Environment, Provider instance and configuration revision after exact key, codec
and reload validation. Read `context.Environment` where an existing adapter only
needs Environment ownership. Do not derive these identities from configuration
properties or resolve an alias again inside the handler.

A declared shared SystemAccess slot can resolve its pinned reference through the
ordinary `ISharedCredentialSystemAccess` registration:

```csharp
public override async ValueTask<ProviderPreflightResult> CheckTypedAsync(
    ProviderPreflightContext context, Configuration configuration,
    CancellationToken cancellationToken)
{
    using var material = await system.ResolveAsync(new SharedCredentialScope(
        context.Environment, context.Provider, context.Revision, "system-access",
        SharedCredentialUse.SystemAccess, configuration.SystemAccessCredential),
        65536, cancellationToken);
    return new(material is null
        ? ProviderPreflightOutcome.SecretUnavailable
        : ProviderPreflightOutcome.Ready);
}
```

The example only demonstrates credential resolution; a real adapter still checks
its external service. Declare the same slot as `SystemAccess` in
`IProviderDeclarationAdapter.SharedCredentialSlots`. The context carries trusted
engine-selected identity, not an authorization credential or a plugin sandbox.
The resolver independently requires the complete matching persisted use binding
and checks revocation; SystemAccess never implies ApplicationDelivery authority.
Alias changes cannot retarget an invocation already selected by the engine.

This replaces the Environment-only handler callback under ADR-033. Downstream
handlers must update their override and rebuild; there is no legacy overload.
Persisted models, RPC contracts and credential authority are unchanged, so this
callback change requires no catalog migration or reset.

## Operator intake

Create the Environment and protected named SharedApplicationCredential versions,
apply the exact Provider declarations with selected SystemAccess and ApplicationDelivery
bindings and set the alias. Import the Application/Profile declarations and assignments.
Do not put material in Resource properties, acquisition payloads or outputs.

For a simple Reference, select the exact Resource in `CreatePlanRequest`:

```csharp
var request = new CreatePlanRequest
{
    EnvironmentId = "pilot",
    Reference = importedRevision,
    Precondition = PlanningPrecondition.ExpectedAbsence,
    Acquisitions = new DirectPlanAcquisitions()
};
request.Acquisitions.References.Add(new PlanReference
{
    Resource = "service",
    Input = new AcquisitionPayload
    {
        Format = "sample.reference-input/v1",
        Json = "{\"Identity\":\"sample-service\"}"
    }
});
var plan = await client.CreatePlanAsync(request, cancellationToken: token);
```

A protected group or credentialless prepared group uses `ReferenceGroups` and
an explicit group roster, as shown in the [current acquisition guide](staged-resource-acquisition.md).
Haby validates the complete effective Binding and acquisition selection before
prepared-group external reads. The ordinary Plan retains the expected-generation
compare and swap. On an existing Applied deployment, supply only new eligible
acquisition members. Existing members preserve exact frozen acquisition and
confirmed evidence; a closed Reference retirement and later reintroduction use
the separate safe transition described in the current Reference contract.

Continue through optional CheckPlan, CommitPlan and ExecuteGeneration. The
read-only handler verifies the exact target before atomic association/receipt/output
confirmation. Restart and retry use durable accepted state. Configuration delivery
remains independently authorized and validates the complete selected named
ApplicationDelivery set before material is resolved. No partial delivery or
unrelated Provider slot exposure is allowed. Administrative use revocation
remains immediate. Reference acquires no external lifecycle authority.

## Evidence boundaries

The original published-process acceptance exercised a stock generated RPC client,
real operator authentication, exact bindings, frozen configuration, restart,
sharing, revocation and preparation. Its Kubernetes backend was synthetic and
carried no rollout credit. The current supported lifecycle and qualification
matrix comes from the current ADRs and exact candidate evidence, not the original
#275-E result. No historical API aliases or legacy ChangeSet examples remain in
this guide.
