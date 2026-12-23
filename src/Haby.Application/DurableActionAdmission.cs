using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Haby.Domain;
using Haby.Manifest;

namespace Haby.Application;

/// <summary>Exact Resource and Provider envelope identity; no compatibility fallback.</summary>
public sealed record DurableActionAdmissionKey(ResourceTypeId ResourceContract, ProviderKindId ProviderKind,
    ProviderConfigurationContractId ConfigurationContract, ProviderImplementationId ImplementationId)
{
    public ResourceAcquisitionMode Mode { get; init; }

    public DurableActionAdmissionKey(ResourceTypeId resourceContract, ProviderAdapterKey provider)
        : this(resourceContract, ProviderKindId.Create(provider.ProviderKind),
            ProviderConfigurationContractId.Create(provider.ConfigurationContract), ProviderImplementationId.Create(provider.ImplementationId))
    { }
}
public sealed record DurableActionInputReferences(EnvironmentRecordId Environment, ProviderInstanceId ProviderInstance,
    ProviderConfigurationRevisionNumber ConfigurationRevision, string ImplementationId)
{
    public ResourceNamingSnapshot Naming { get; init; } = ResourceNamingSnapshot.Default;
}
public sealed record DurableActionExecutionKey(DurableActionAdmissionKey Admission, OperationContractId ActionContract);

/// <summary>Build-time action registration. Admission is metadata-only and performs no I/O.</summary>
public interface IDurableActionAdmissionHandler
{
    DurableActionExecutionKey Key { get; }
    bool Validate(ResourceOperationInputs inputs);
    IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs);

}

/// <summary>Optional pure composition seam. The exact Resource registration owns its nodes and relationships.
/// Configuration is the validated pinned envelope, never a current alias lookup or credential material.</summary>
public interface IDurableResourcePlanComposer
{
    bool Validate(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration);
    IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration);
    bool ValidateGraph(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration,
        IReadOnlyList<DurableOperationNode> nodes);
}

public interface IDurableActionHandler
{
    /// <summary>Execution requires exactly one registered atomic external-output validator for this producer.</summary>
    bool RequiresExternalOutput => false;
    ExternalOperationOutputIdentity? OutputIdentity => null;
    DurableActionExecutionKey Key { get; }
    ValueTask<DurableExecutionResult> ExecuteAsync(DurableOperation operation,
        CancellationToken cancellationToken);
    bool Supports(DurableOperationNode node);
}

/// <summary>Explicit trusted capability for observational verification only. Restart may reverify
/// the same dispatched attempt because this handler performs no external mutation.</summary>
public interface IReadOnlyResourceObservationHandler : IDurableActionHandler;

/// <summary>Typed preparation stays inside the adapter, without an object target bridge.</summary>
public abstract class DurableActionAdmissionHandler<TInput> : IDurableActionAdmissionHandler where TInput : class
{
    public abstract DurableActionExecutionKey Key { get; }
    public abstract IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs);
    public abstract TInput? Prepare(NormalizedResource resource, DurableActionInputReferences inputs);
    public bool Validate(ResourceOperationInputs inputs)
    {
        var provider = inputs.Owned.Provider;
        return Prepare(inputs.Owned.Declaration, new(provider.Environment, provider.Instance, provider.Configuration, provider.Implementation.Value)
        { Naming = provider.ResourceNaming() }) is not null;
    }
}

public abstract class DurableActionHandler<TInput> : DurableActionAdmissionHandler<TInput>, IDurableActionHandler where TInput : class
{
    public virtual bool RequiresExternalOutput => false;
    public virtual ExternalOperationOutputIdentity? OutputIdentity => null;
    public abstract string InputFormat { get; }
    public abstract JsonTypeInfo<TInput> InputTypeInfo { get; }
    protected DurableOperationNode PrepareNode(OperationId id, ResourceOperationInputs inputs)
    {
        var provider = inputs.Owned.Provider;
        var references = new DurableActionInputReferences(provider.Environment, provider.Instance, provider.Configuration, provider.Implementation.Value);
        var input = Prepare(inputs.Owned.Declaration, references with { Naming = provider.ResourceNaming() }) ?? throw new InvalidDataException("Invalid action input.");
        return new(id, inputs.Resource, Key, references, new(InputFormat, JsonSerializer.Serialize(input, InputTypeInfo)), [])
        { RequiresExternalOutput = RequiresExternalOutput, RequiredOutput = OutputIdentity };
    }
    public bool Supports(DurableOperationNode node) => Decode(node) is not null;
    public TInput? Decode(DurableOperationNode node)
    {
        if (node.Action != Key || node.Input.Format != InputFormat) return null;
        try { return JsonSerializer.Deserialize(node.Input.Json, InputTypeInfo); }
        catch (JsonException) { return null; }
    }
    public abstract ValueTask<DurableExecutionResult> ExecuteTypedAsync(DurableOperation operation,
        TInput? input, CancellationToken cancellationToken);
    public ValueTask<DurableExecutionResult> ExecuteAsync(DurableOperation operation, CancellationToken cancellationToken)
    {
        var input = Decode(operation.Node);
        return input is null ? ValueTask.FromResult(new DurableExecutionResult(DurableExecutionOutcome.InputUnavailable, operation))
            : ExecuteTypedAsync(operation, input, cancellationToken);
    }
}

/// <summary>Validates current registrations at construction, without inspecting stored history.</summary>
public sealed class DurableActionRegistry
{
    private readonly Dictionary<DurableActionAdmissionKey, IDurableActionAdmissionHandler> admissions = [];
    private readonly Dictionary<DurableActionExecutionKey, IDurableActionHandler> handlers = [];
    private readonly Dictionary<DurableActionExecutionKey, IExternalOperationOutputContract> outputContracts;
    private readonly Dictionary<DurableActionExecutionKey, ExternalOperationOutputIdentity> outputIdentities;
    internal ResourceOperationProjection Projection { get; }

    public DurableActionRegistry(IEnumerable<IDurableActionAdmissionHandler> registrations,
        IEnumerable<IDurableActionHandler> executors, IEnumerable<IExternalOperationOutputContract>? outputs = null,
        ResourceOperationProjection? projection = null)
    {
        Projection = projection ?? ResourceOperationProjection.Empty;
        var contracts = (outputs ?? []).ToArray();
        if (contracts.GroupBy(c => c.Producer).Any(g => g.Count() != 1))
            throw new InvalidOperationException("External output registration is ambiguous.");
        outputContracts = contracts.ToDictionary(c => c.Producer);
        outputIdentities = contracts.ToDictionary(c => c.Producer, c => c.Identity);
        foreach (var handler in registrations)
        {
            var key = handler.Key;
            if (key?.Admission?.ResourceContract is null || key.ActionContract is null ||
                key.Admission.ProviderKind is null || key.Admission.ConfigurationContract is null ||
                key.Admission.ImplementationId is null || !Enum.IsDefined(key.Admission.Mode) ||
                !admissions.TryAdd(key.Admission, handler))
                throw new InvalidOperationException("Durable action registration is invalid or ambiguous.");
        }
        foreach (var executor in executors)
            if (executor.Key is not { } key || key.Admission?.ResourceContract is null || key.ActionContract is null ||
                key.Admission.ProviderKind is null || key.Admission.ConfigurationContract is null || key.Admission.ImplementationId is null || !Enum.IsDefined(key.Admission.Mode) ||
                !handlers.TryAdd(key, executor))
                throw new InvalidOperationException("Durable executor registration is invalid or ambiguous.");
    }

    public IDurableActionAdmissionHandler? Find(DurableActionAdmissionKey key) => admissions.GetValueOrDefault(key);
    internal DurableOperationNode FreezeEvidence(DurableOperationNode node, DurablePlanningInputs inputs) =>
        FreezeEvidence(node, inputs.Acquisitions.Resource(node.ResourceId));

    internal DurableOperationNode FreezeEvidence(DurableOperationNode node, ResourceAcquisitionRequest acquisition)
    {
        // Exact registered metadata wins while planning. Absence never writes a false
        // obligation over the typed planner's explicit declaration.
        if (handlers.TryGetValue(node.Action, out var handler))
        {
            if (handler.RequiresExternalOutput != (handler.OutputIdentity is not null))
                throw new InvalidDataException("Action evidence metadata is incomplete.");
            if (node.RequiresExternalOutput != handler.RequiresExternalOutput || node.RequiredOutput != handler.OutputIdentity)
                throw new InvalidDataException("Planned evidence obligation disagrees with the exact action registration.");
        }
        if (outputIdentities.TryGetValue(node.Action, out var identity) && node.RequiredOutput != identity)
            throw new InvalidDataException("Planned evidence obligation disagrees with the exact output registration.");
        var request = acquisition.SharingRequest;
        if (request is null) return node with { Sharing = null };
        if (node.Action.Admission.Mode != ResourceAcquisitionMode.Reference ||
            outputContracts.GetValueOrDefault(node.Action) is not IResourceReferenceSharingContract sharing ||
            sharing.AuthorizeSharing(node with { Sharing = null }, request) is not { } decision)
            throw new InvalidDataException("Explicit Reference sharing capability is unavailable.");
        node = node with { Sharing = new(sharing.SharingContract, request, decision) };
        if (!ReferenceSharingAuthorizationCodec.Supports(node, sharing)) throw new InvalidDataException("Reference sharing authorization is invalid.");
        return node;
    }
    private bool SupportsRequiredEvidence(DurableActionExecutionKey key) => key.Admission.Mode switch
    {
        ResourceAcquisitionMode.Provision => true,
        ResourceAcquisitionMode.Adopt => outputContracts.GetValueOrDefault(key) is IResourceObservationOutputContract,
        ResourceAcquisitionMode.Reference => outputContracts.GetValueOrDefault(key) is IResourceReferenceOutputContract,
        _ => false
    };
    public IDurableActionHandler? Find(DurableActionExecutionKey key) =>
        handlers.TryGetValue(key, out var handler) && SupportsRequiredEvidence(key) &&
        (!handler.RequiresExternalOutput || outputContracts.ContainsKey(key)) ? handler : null;
    internal bool MatchesEvidence(DurableOperationNode node) => Find(node.Action) is { } handler &&
        node.RequiresExternalOutput == handler.RequiresExternalOutput && node.RequiredOutput == handler.OutputIdentity &&
        (node.Sharing is null || outputContracts.TryGetValue(node.Action, out var contract) && ReferenceSharingAuthorizationCodec.Supports(node, contract)) &&
        (node.RequiredOutput is null || outputIdentities.TryGetValue(node.Action, out var identity) && identity == node.RequiredOutput);

}

/// <summary>The same pure admission rule is used by durable Plan, Check and atomic Commit.</summary>
public sealed record DurableResourceProviderContext(ProviderAdapterKey Provider, PreparedProviderConfiguration Configuration);

public sealed class DurableActionAdmission(DurableActionRegistry registry)
{
    internal ResourceOperationProjection Projection => registry.Projection;

    private static DurableActionAdmissionKey AdmissionKey(ResourceTypeId type, ProviderAdapterKey provider, DurablePlanningInputs inputs, ManifestLocalId resource) =>
        new(type, provider) { Mode = inputs.Acquisitions.Resource(resource).Mode };

    internal ProviderResourceReservation? PlannedName(DurablePlanningInputs inputs, ManifestLocalId resource, ProviderAdapterKey provider)
    {
        var declaration = inputs.Providers.Declaration.Spec.Resources[resource];
        if (registry.Find(AdmissionKey(declaration.Type, provider, inputs, resource)) is not IDurableResourceNamingCompatibility naming)
            return null;
        var scope = Projection.Select(inputs, resource);
        return ValidatePlannedName(scope, naming.PlannedName(scope));
    }

    private static ProviderResourceReservation? ValidatePlannedName(ResourceOperationInputs scope, ProviderResourceReservation? name)
    {
        if (name is not null && (name.ProviderInstanceId != scope.Owned.Provider.Instance ||
            name.EnvironmentRecordId != scope.Environment || name.ApplicationRecordId != scope.Revision.ApplicationRecordId ||
            name.ResourceLocalId != scope.Resource || name.Namespace is not { Length: > 0 and <= 128 } || name.Value is not { Length: > 0 and <= 512 } ||
            name.Namespace.Contains('\0') || name.Value.Contains('\0')))
            throw new InvalidDataException("A planned Resource name has invalid ownership or bounds.");
        return name;
    }

    internal bool PlannedNamesAreDistinct(DurablePlanningInputs inputs, ProviderAdapterKey? provider,
        IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? exact,
        IEnumerable<ProviderResourceReservation> existing, IReadOnlySet<ManifestLocalId>? existingResources = null)
    {
        var names = new Dictionary<(ProviderInstanceId, string, string), ProviderResourceReservation>();
        foreach (var claim in existing)
            if (!Add(claim)) return false;
        foreach (var resource in inputs.Providers.Declaration.Spec.Resources.Keys.Where(resource => existingResources?.Contains(resource) != true))
        {
            var adapter = exact?.GetValueOrDefault(resource)?.Provider ?? provider;
            if (adapter is null || PlannedName(inputs, resource, adapter) is { } claim && !Add(claim))
                return false;
        }
        return true;

        bool Add(ProviderResourceReservation claim)
        {
            var key = (claim.ProviderInstanceId, claim.Namespace, claim.Value);
            return names.TryAdd(key, claim) || names[key] == claim;
        }
    }

    public static bool SupportsPilotShape(NormalizedManifestSpec spec) => spec.Resources.Count is > 0 and <= 256 &&
        SupportsConfigurationComponents(spec, exports: true);

    public static bool SupportsConfigurationComponents(NormalizedManifestSpec spec) => SupportsConfigurationComponents(spec, exports: false);

    internal static bool SupportsConfigurationComponents(NormalizedManifestSpec spec, bool exports) => spec.Components.Values.All(c =>
        c.Workloads.Count == 0 && (exports || c.Bindings.Values.All(b => b.Target is NormalizedLocalResourceTarget)));

    internal static bool SupportsExportConfigurationOnly(NormalizedManifestSpec spec, bool hasAcceptedBaseline) =>
        spec.Resources.Count == 0 && spec.Exports.Count == 0 && SupportsConfigurationComponents(spec, exports: true) &&
        (hasAcceptedBaseline || spec.Components.Values.Any(c => c.Bindings.Values.Any(b => b.Target is NormalizedApplicationExportTarget)));

    internal static bool IsResourceFreeStage(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        SupportsExportConfigurationOnly(inputs.Providers.Declaration.Spec, graph.Baseline is not null) &&
        graph.Nodes.Count == 0 && graph.ReusedResources.Count == 0 &&
        (graph.RetainedResources.Count == 0 || graph.Baseline is not null);

    internal static bool IsExportConfigurationOnly(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        IsResourceFreeStage(inputs, graph) && graph.RetainedResources.Count == 0;

    internal DurablePlanStatus PlanningSupportStatus(NormalizedManifestSpec spec, ProviderAdapterKey provider,
        DurablePlanningInputs inputs, IReadOnlySet<ManifestLocalId>? existingResources = null, IReadOnlyDictionary<ManifestLocalId, ProviderAdapterKey>? exact = null, List<AcquisitionModeRefusal>? refusals = null)
    {
        foreach (var resource in spec.Resources.Where(x => existingResources?.Contains(x.Key) != true).OrderBy(x => x.Key.Value, StringComparer.Ordinal))
        {
            var key = AdmissionKey(resource.Value.Type, exact?.GetValueOrDefault(resource.Key) ?? provider, inputs, resource.Key);
            if (registry.Find(key) is not null) continue;
            if (key.Mode == ResourceAcquisitionMode.Provision)
                refusals?.Add(new(resource.Key, registry.Find(key with { Mode = ResourceAcquisitionMode.Reference }) is not null));
            return UnsupportedMode(key.Mode);
        }
        return DurablePlanStatus.Planned;
    }
    private static DurablePlanStatus UnsupportedMode(ResourceAcquisitionMode mode) => mode switch
    {
        ResourceAcquisitionMode.Adopt => DurablePlanStatus.AdoptNotSupported,
        ResourceAcquisitionMode.Reference => DurablePlanStatus.ReferenceNotSupported,
        _ => DurablePlanStatus.ProviderCapabilityMismatch
    };

    public DurablePlanStatus Admit(NormalizedManifestSpec spec, ProviderAdapterKey provider, DurablePlanningInputs inputs,
        PreparedProviderConfiguration? configuration = null, IReadOnlySet<ManifestLocalId>? existingResources = null,
        IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? exact = null)
    {
        if (!SupportsPilotShape(spec)) return DurablePlanStatus.UnsupportedShape;
        inputs.Validate();
        var completeInputs = spec.Resources.Keys.ToHashSet().SetEquals(inputs.Providers.Entries.Keys.OfType<ProviderInput.Resource>().Select(x => x.Id)) &&
            inputs.Providers.Entries.Keys.All(x => x is ProviderInput.Resource);
        if (!completeInputs) return DurablePlanStatus.PlanInputUnavailable;
        if (exact is not null && !spec.Resources.Keys.ToHashSet().SetEquals(exact.Keys) || spec.Resources.Any(resource =>
            inputs.Providers.Resource(resource.Key).Alias != resource.Value.ProviderRef ||
            (exact?.GetValueOrDefault(resource.Key)?.Provider ?? provider).ImplementationId !=
                inputs.Providers.Resource(resource.Key).Implementation.Value))
            return DurablePlanStatus.ProviderRevisionUnavailable;
        foreach (var resource in spec.Resources.Where(r => existingResources?.Contains(r.Key) != true))
        {
            var selected = exact?.GetValueOrDefault(resource.Key);
            var handler = registry.Find(AdmissionKey(resource.Value.Type, selected?.Provider ?? provider, inputs, resource.Key));
            var prepared = selected?.Configuration ?? configuration;
            if (handler is null) return UnsupportedMode(inputs.Acquisitions.Resource(resource.Key).Mode);
            var scope = Projection.Select(inputs, resource.Key);
            var valid = handler is IDurableResourcePlanComposer composer && prepared is not null
                ? composer.Validate(scope, prepared)
                : handler.Validate(scope);
            if (!valid) return DurablePlanStatus.UnsupportedShape;
            var names = inputs.Providers.Resource(resource.Key).ResourceNaming();
            if (names.Reference is not null && handler is not IResourceNamingPolicyHandler)
                return DurablePlanStatus.ProviderCapabilityMismatch;
            if (handler is IResourceNamingPolicyHandler naming && !naming.SupportsNaming(names.Policy))
                return DurablePlanStatus.UnsupportedShape;
        }
        return PlannedNamesAreDistinct(inputs, provider, exact, [], existingResources) ? DurablePlanStatus.Planned : DurablePlanStatus.UnsupportedShape;
    }
    public IReadOnlyList<DurableOperationNode> DescribeProducers(NormalizedManifestSpec spec, ProviderAdapterKey provider,
        DurablePlanningInputs inputs, PreparedProviderConfiguration configuration, IReadOnlySet<ManifestLocalId>? existingResources = null,
        IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? exact = null)
    {
        if (Admit(spec, provider, inputs, configuration, existingResources, exact) != DurablePlanStatus.Planned) throw new InvalidDataException("Planning support unavailable.");
        return spec.Resources.Where(r => existingResources?.Contains(r.Key) != true).SelectMany(r =>
        {
            var handler = registry.Find(AdmissionKey(r.Value.Type, exact?.GetValueOrDefault(r.Key)?.Provider ?? provider, inputs, r.Key))!;
            var scope = Projection.Select(inputs, r.Key);
            return handler is IDurableResourcePlanComposer composer
                ? composer.Plan(scope, exact?.GetValueOrDefault(r.Key)?.Configuration ?? configuration)
                : handler.Plan(scope);
        }).ToArray();
    }

    public DurableOperationGraph Plan(NormalizedManifestSpec spec, ProviderAdapterKey provider, DurablePlanningInputs inputs,
        PreparedProviderConfiguration? configuration = null, IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? exact = null)
    {
        if (Admit(spec, provider, inputs, configuration, exact: exact) != DurablePlanStatus.Planned)
            throw new InvalidDataException("Planning support unavailable.");
        var nodes = new List<DurableOperationNode>();
        foreach (var resource in spec.Resources.OrderBy(r => r.Key.Value, StringComparer.Ordinal))
        {
            var handler = registry.Find(AdmissionKey(resource.Value.Type, exact?.GetValueOrDefault(resource.Key)?.Provider ?? provider, inputs, resource.Key))!;
            var scope = Projection.Select(inputs, resource.Key);
            var prepared = exact?.GetValueOrDefault(resource.Key)?.Configuration ?? configuration;
            nodes.AddRange(handler is IDurableResourcePlanComposer composer && prepared is not null
                ? composer.Plan(scope, prepared)
                : handler.Plan(scope));
        }
        var graph = new DurableOperationGraph(nodes.Select(n => registry.FreezeEvidence(n, inputs))) { Acquisitions = inputs.Acquisitions };
        if (!ValidateAdmittedGraph(spec, provider, inputs, configuration, graph, exact))
            throw new InvalidDataException("Graph ownership or contracts are inconsistent.");
        return graph;
    }
    public bool ValidateGraph(NormalizedManifestSpec spec, ProviderAdapterKey provider, DurablePlanningInputs inputs,
        PreparedProviderConfiguration? configuration, DurableOperationGraph graph, IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? exact = null) =>
        Admit(spec, provider, inputs, configuration, exact: exact) == DurablePlanStatus.Planned &&
        ValidateAdmittedGraph(spec, provider, inputs, configuration, graph, exact);

    private bool ValidateAdmittedGraph(NormalizedManifestSpec spec, ProviderAdapterKey provider, DurablePlanningInputs inputs,
        PreparedProviderConfiguration? configuration, DurableOperationGraph graph,
        IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? exact)
    {
        graph.ValidateReferences(inputs);
        foreach (var node in graph.Nodes)
            if (!spec.Resources.TryGetValue(node.ResourceId, out var declared) ||
                node.Action.Admission != AdmissionKey(declared.Type, exact?.GetValueOrDefault(node.ResourceId)?.Provider ?? provider, inputs, node.ResourceId)) return false;
        foreach (var resource in spec.Resources)
        {
            var handler = registry.Find(AdmissionKey(resource.Value.Type, exact?.GetValueOrDefault(resource.Key)?.Provider ?? provider, inputs, resource.Key))!;
            var scope = Projection.Select(inputs, resource.Key);
            var localNodes = graph.Nodes.Where(node => scope.Members.ContainsKey(node.ResourceId)).ToArray();
            if (!HasScopedEdges(scope, localNodes)) return false;
            var prepared = exact?.GetValueOrDefault(resource.Key)?.Configuration ?? configuration;
            if (handler is IDurableResourcePlanComposer composer && prepared is not null)
            {
                if (!composer.ValidateGraph(scope, prepared, localNodes)) return false;
            }
            else if (!graph.Nodes.Any(n => n.ResourceId == resource.Key) ||
                graph.Nodes.Where(n => n.ResourceId == resource.Key).Any(n => registry.Find(n.Action)?.Supports(n) != true ||
                    n.OutputReferences.Any(o => o.OutputContract != GeneratedCredentialContracts.OutputContract))) return false;
        }
        return true;
    }
    public DurableOperationGraph PlanUpdate(NormalizedManifestSpec spec, ProviderAdapterKey provider, DurablePlanningInputs inputs,
        PreparedProviderConfiguration configuration, IReadOnlyList<ResourceReuse> reused, ResourceReuseBaseline baseline, IReadOnlyList<ResourceReuse>? retained = null, IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? exact = null)
    {
        if (Admit(spec, provider, inputs, configuration, reused.Select(x => x.Resource).ToHashSet(), exact) != DurablePlanStatus.Planned) throw new InvalidDataException("Planning support unavailable.");
        var nodes = spec.Resources.Where(r => !reused.Any(x => x.Resource == r.Key)).SelectMany(r =>
        {
            var handler = registry.Find(AdmissionKey(r.Value.Type, exact?.GetValueOrDefault(r.Key)?.Provider ?? provider, inputs, r.Key))!;
            var scope = Projection.Select(inputs, r.Key);
            return handler is IDurableResourcePlanComposer composer
                ? composer.Plan(scope, exact?.GetValueOrDefault(r.Key)?.Configuration ?? configuration)
                : handler.Plan(scope);
        });
        var graph = new DurableOperationGraph(nodes.Select(n => registry.FreezeEvidence(n, inputs)), reused, baseline, retained) { Acquisitions = inputs.Acquisitions };
        graph.ValidateReferences(inputs);
        if (!spec.Resources.Keys.ToHashSet().SetEquals(graph.Nodes.Select(n => n.ResourceId).Concat(reused.Select(r => r.Resource))) ||
            graph.Nodes.Any(n => !spec.Resources.TryGetValue(n.ResourceId, out var declared) ||
                n.Action.Admission != AdmissionKey(declared.Type, exact?.GetValueOrDefault(n.ResourceId)?.Provider ?? provider, inputs, n.ResourceId)))
            throw new InvalidDataException("Graph Resource inventory is inconsistent.");
        foreach (var resource in spec.Resources.Where(r => !reused.Any(x => x.Resource == r.Key)))
        {
            var handler = registry.Find(AdmissionKey(resource.Value.Type, exact?.GetValueOrDefault(resource.Key)?.Provider ?? provider, inputs, resource.Key))!;
            var scope = Projection.Select(inputs, resource.Key);
            var localNodes = graph.Nodes.Where(node => scope.Members.ContainsKey(node.ResourceId)).ToArray();
            if (!HasScopedEdges(scope, localNodes) || handler is IDurableResourcePlanComposer composer &&
                !composer.ValidateGraph(scope, exact?.GetValueOrDefault(resource.Key)?.Configuration ?? configuration, localNodes))
                throw new InvalidDataException("Graph ownership or contracts are inconsistent.");
            if (handler is not IDurableResourcePlanComposer && graph.Nodes.Where(n => n.ResourceId == resource.Key).Any(n =>
                registry.Find(n.Action)?.Supports(n) != true || n.OutputReferences.Any(o => o.OutputContract != GeneratedCredentialContracts.OutputContract)))
                throw new InvalidDataException("Graph action support is unavailable.");
        }
        return graph;
    }

    private static bool HasScopedEdges(ResourceOperationInputs scope, DurableOperationNode[] nodes)
    {
        var ids = nodes.Select(node => node.Id).ToHashSet();
        return nodes.Where(node => node.ResourceId == scope.Resource).All(node =>
            node.Dependencies.All(ids.Contains) && node.OutputReferences.All(reference => ids.Contains(reference.ProducerOperationId)));
    }

    public bool SameResourceNames(NormalizedManifestSpec spec, ManifestLocalId resource, ProviderAdapterKey provider,
        DurablePlanningInputs original, DurablePlanningInputs proposed, PreparedProviderConfiguration configuration) =>
        registry.Find(AdmissionKey(spec.Resources[resource].Type, provider, original, resource)) is IDurableResourceNamingCompatibility policy
            ? policy.SameNames(Projection.Select(original, resource), Projection.Select(proposed, resource))
            : original.Providers.Resource(resource).ResourceNaming() == proposed.Providers.Resource(resource).ResourceNaming();

    private static DurableActionAdmissionKey AdmissionKey(ResourceOperationInputs inputs, ProviderAdapterKey provider) =>
        new(inputs.Owned.Declaration.Type, provider) { Mode = inputs.Owned.Acquisition.Mode };

    internal bool ValidateScopedCreation(ResourceOperationInputs inputs, ProviderAdapterKey provider,
        PreparedProviderConfiguration configuration, DurableOperationNode[] ownedNodes,
        DurableOperationNode[] scopedNodes)
    {
        var key = AdmissionKey(inputs, provider);
        var handler = registry.Find(key);
        if (handler is null || provider.ImplementationId != inputs.Owned.Provider.Implementation.Value ||
            ownedNodes.Length == 0 || ownedNodes.Any(node => node.ResourceId != inputs.Resource || node.Action.Admission != key) ||
            !ownedNodes.All(Supports) || !HasScopedEdges(inputs, scopedNodes)) return false;
        var naming = inputs.Owned.Provider.ResourceNaming();
        if (naming.Reference is not null && handler is not IResourceNamingPolicyHandler ||
            handler is IResourceNamingPolicyHandler policy && !policy.SupportsNaming(naming.Policy)) return false;
        IReadOnlyList<DurableOperationNode> planned;
        if (handler is IDurableResourcePlanComposer composer)
        {
            if (!composer.Validate(inputs, configuration) || !composer.ValidateGraph(inputs, configuration, scopedNodes)) return false;
            planned = composer.Plan(inputs, configuration);
        }
        else
        {
            if (!handler.Validate(inputs) || ownedNodes.Any(node => node.OutputReferences.Any(output => output.OutputContract != GeneratedCredentialContracts.OutputContract)))
                return false;
            planned = handler.Plan(inputs);
        }
        return planned.Select(node => registry.FreezeEvidence(node, inputs.Owned.Acquisition))
            .OrderBy(node => node.Id.Value, StringComparer.Ordinal).Select(CanonicalNode)
            .SequenceEqual(ownedNodes.OrderBy(node => node.Id.Value, StringComparer.Ordinal).Select(CanonicalNode));

        static string CanonicalNode(DurableOperationNode node) => JsonSerializer.Serialize(
            DurableOperationGraphCodec.EncodeNode(DurableOperationGraph.OrderNode(node)), GraphJsonContext.Default.NodeDocument);
    }

    internal ProviderResourceReservation? PlannedName(ResourceOperationInputs inputs, ProviderAdapterKey provider)
    {
        if (registry.Find(AdmissionKey(inputs, provider)) is not IDurableResourceNamingCompatibility naming) return null;
        var name = naming.PlannedName(inputs);
        return ValidatePlannedName(inputs, name);
    }

    internal bool SameResourceNames(ResourceOperationInputs original, ExactProviderResolution target, ProviderAdapterKey provider)
    {
        if (registry.Find(AdmissionKey(original, provider)) is not IDurableResourceNamingCompatibility policy)
            return original.Owned.Provider.ResourceNaming() == target.ResourceNaming();
        var pinned = original.Owned.Provider;
        var members = original.Members.ToImmutableDictionary(item => item.Key, item =>
        {
            var selected = item.Value.Provider;
            return selected.Alias == pinned.Alias && selected.Instance == pinned.Instance &&
                selected.Configuration == pinned.Configuration && selected.Implementation == pinned.Implementation
                ? item.Value with { Provider = selected with { Naming = target.Naming } } : item.Value;
        });
        return policy.SameNames(original, new(original.ApplicationId, original.Revision, original.Resource, members));
    }

    internal bool CanReuseResource(ResourceOperationInputs original, DurablePlanningInputs target,
        ProviderAdapterKey provider, PreparedProviderConfiguration configuration) =>
        registry.Find(AdmissionKey(original, provider)) is IDurableResourceReusePolicy policy &&
        policy.CanReuse(original, Projection.Select(target, original.Resource), configuration);

    public bool CanReuseResource(NormalizedManifestSpec accepted, NormalizedManifestSpec target, ManifestLocalId resource,
        ProviderAdapterKey provider, DurablePlanningInputs inputs, PreparedProviderConfiguration configuration, DurablePlanningInputs originalInputs) =>
        accepted.Resources.TryGetValue(resource, out var declared) &&
        registry.Find(AdmissionKey(declared.Type, provider, originalInputs, resource)) is IDurableResourceReusePolicy policy &&
        policy.CanReuse(Projection.Select(originalInputs, resource), Projection.Select(inputs, resource), configuration);

    internal bool CanRetainResource(ResourceOperationInputs original, NormalizedManifestSpec target,
        ProviderAdapterKey provider, PreparedProviderConfiguration configuration) =>
        registry.Find(AdmissionKey(original, provider)) is IDurableResourceRetentionPolicy policy &&
        Retains(policy, original, target, configuration);
    public bool CanRetainResource(NormalizedManifestSpec original, NormalizedManifestSpec target, ManifestLocalId resource,
        ProviderAdapterKey provider, DurablePlanningInputs inputs, PreparedProviderConfiguration configuration, DurablePlanningInputs originalInputs) =>
        original.Resources.TryGetValue(resource, out var declared) &&
        registry.Find(AdmissionKey(declared.Type, provider, originalInputs, resource)) is IDurableResourceRetentionPolicy policy &&
        Retains(policy, Projection.Select(originalInputs, resource), target, configuration);

    public bool CanAddResource(NormalizedManifestSpec accepted, NormalizedManifestSpec target, ManifestLocalId resource,
        ProviderAdapterKey provider, DurablePlanningInputs inputs, PreparedProviderConfiguration configuration) =>
        target.Resources.TryGetValue(resource, out var declared) &&
        registry.Find(AdmissionKey(declared.Type, provider, inputs, resource)) is IDurableResourceAdditionPolicy policy &&
        Adds(policy, Projection.Select(inputs, resource), accepted, configuration);

    private static bool Retains(IDurableResourceRetentionPolicy policy, ResourceOperationInputs source,
        NormalizedManifestSpec target, PreparedProviderConfiguration configuration) =>
        policy.CanRetain(source, source.Members.Keys.Where(target.Resources.ContainsKey).ToHashSet(), configuration);

    private static bool Adds(IDurableResourceAdditionPolicy policy, ResourceOperationInputs target,
        NormalizedManifestSpec original, PreparedProviderConfiguration configuration) =>
        policy.CanAdd(target, target.Members.Keys.Where(original.Resources.ContainsKey).ToHashSet(), configuration);

    // Validate original creation nodes against their own frozen declaration, including
    // a source generation that itself reused peers. No baseline traversal is needed.
    public bool ValidateCreationGraph(NormalizedManifestSpec spec, ProviderAdapterKey provider, DurablePlanningInputs inputs,
        PreparedProviderConfiguration configuration, DurableOperationGraph graph, IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? exact = null)
    {
        if (!spec.Resources.Keys.ToHashSet().SetEquals(graph.Nodes.Select(n => n.ResourceId).Concat(graph.ReusedResources.Select(r => r.Resource)))) return false;
        var expected = graph.Baseline is { } baseline
            ? PlanUpdate(spec, provider, inputs, configuration, graph.ReusedResources, baseline, graph.RetainedResources, exact)
            : Plan(spec, provider, inputs, configuration, exact);
        return expected.Equals(graph);
    }

    public bool Supports(DurableOperationGraph graph) => graph.Nodes.All(Supports);

    internal bool Supports(DurableOperationNode n) =>
        (n.Action.Admission.Mode == ResourceAcquisitionMode.Provision ||
         n.Action.Admission.Mode is ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.Adopt && n.RequiresExternalOutput && !GeneratedCredentialContracts.IsProducer(n)) &&
        registry.MatchesEvidence(n) && registry.Find(n.Action)?.Supports(n) == true &&
        (n.Action.Admission.Mode == ResourceAcquisitionMode.Provision || registry.Find(n.Action) is IReadOnlyResourceObservationHandler);
}
