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
public interface IReadOnlyResourceImportHandler : IReadOnlyResourceObservationHandler;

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
    private readonly Dictionary<(DurableActionAdmissionKey, OperationContractId), IResourceManagementCapability> management = [];
    private readonly Dictionary<DurableActionExecutionKey, IExternalOperationOutputContract> outputContracts;
    private readonly Dictionary<DurableActionExecutionKey, ExternalOperationOutputIdentity> outputIdentities;
    internal ResourceOperationProjection Projection { get; }

    internal bool SupportsManagement(DurableActionAdmissionKey adapter, OperationContractId capability, ManifestLocalId resource,
        NormalizedResource declaration, DurableActionInputReferences provider, PreparedProviderConfiguration configuration) =>
        management.TryGetValue((adapter, capability), out var registered) && registered.Supports(resource, declaration, provider, configuration);

    public DurableActionRegistry(IEnumerable<IDurableActionAdmissionHandler> registrations,
        IEnumerable<IDurableActionHandler> executors, IEnumerable<IExternalOperationOutputContract>? outputs = null,
        IEnumerable<IResourceManagementCapability>? managementCapabilities = null,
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
        foreach (var capability in managementCapabilities ?? [])
            if (capability.ImportAdapter is not { Mode: ResourceAcquisitionMode.ImportUseAndRetain } key ||
                capability.Capability is not { } id || !admissions.ContainsKey(key) || !management.TryAdd((key, id), capability))
                throw new InvalidOperationException("Resource management capability registration is invalid or ambiguous.");
        foreach (var executor in executors)
            if (executor.Key is not { } key || key.Admission?.ResourceContract is null || key.ActionContract is null ||
                key.Admission.ProviderKind is null || key.Admission.ConfigurationContract is null || key.Admission.ImplementationId is null || !Enum.IsDefined(key.Admission.Mode) ||
                !handlers.TryAdd(key, executor))
                throw new InvalidOperationException("Durable executor registration is invalid or ambiguous.");
    }

    public IDurableActionAdmissionHandler? Find(DurableActionAdmissionKey key) => admissions.GetValueOrDefault(key);
    internal DurableOperationNode FreezeEvidence(DurableOperationNode node, DurablePlanningInputs inputs)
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
        var request = inputs.Acquisitions.Resource(node.ResourceId).SharingRequest;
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
        ResourceAcquisitionMode.ImportUseAndRetain => outputContracts.GetValueOrDefault(key) is IResourceObservationOutputContract,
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

    public bool CanReuse(ProviderAdapterKey provider, DurablePlanningInputs original,
        DurablePlanningInputs proposed, PreparedProviderConfiguration configuration)
    {
        var before = original.Providers.Declaration.Spec;
        var after = proposed.Providers.Declaration.Spec;
        var context = new DurableResourceProviderContext(provider, configuration);
        return before.Resources.Keys.All(resource => after.Resources.ContainsKey(resource) &&
            CanReuseResource(before, after, resource, provider, proposed, configuration, original)) &&
            after.Resources.Keys.Where(resource => !before.Resources.ContainsKey(resource)).All(resource =>
                CanAddResource(before, after, resource, provider, proposed, configuration)) &&
            AllowsBoundedMembershipTransition(original, proposed,
                before.Resources.Keys.ToDictionary(resource => resource, _ => context),
                after.Resources.Keys.ToDictionary(resource => resource, _ => context)) &&
            PlannedNamesAreDistinct(proposed, provider, null, []);
    }

    // Only opted-in exact registrations participate. Different providers retain their own update rules.
    internal bool AllowsBoundedMembershipTransition(DurablePlanningInputs accepted, DurablePlanningInputs proposed,
        IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext> acceptedProviders,
        IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext> proposedProviders,
        IReadOnlyDictionary<ManifestLocalId, DurablePlanningInputs>? removedSources = null,
        IReadOnlySet<ManifestLocalId>? newResources = null)
    {
        var before = accepted.Providers.Declaration.Spec;
        var after = proposed.Providers.Declaration.Spec;
        var delta = new ResourceDelta(before, after).Entries;
        var unchanged = delta.Where(entry => entry.Kind == ResourceDeltaKind.Unchanged).Select(entry => entry.Resource).ToHashSet();
        var changes = delta.Where(entry => entry.Kind == ResourceDeltaKind.Removed ||
                entry.Kind == ResourceDeltaKind.Added && (newResources?.Contains(entry.Resource) ?? true))
            .Select(entry =>
            {
                var added = entry.Kind == ResourceDeltaKind.Added;
                return (entry.Resource, Added: added, Scope: ManagedScope(entry.Resource, added ? proposed : accepted,
                    added ? proposedProviders : acceptedProviders));
            })
            .Where(change => change.Scope is not null)
            .GroupBy(change => Binding(change.Scope!.Owned.Provider));

        foreach (var binding in changes)
        {
            var added = binding.Where(change => change.Added).Select(change => Group(change.Scope!)).Distinct().Count();
            var removed = binding.Where(change => !change.Added).ToArray();
            if (added > 1 || added == 1 && removed.Length != 0 ||
                removed.Where(change => change.Scope!.Members.Count > 1)
                    .Select(change => Group(change.Scope!)).Distinct().Skip(1).Any())
                return false;
            if (added != 0 && !HasCompatibleSurvivor(accepted, binding.Key)) return false;
            foreach (var removal in removed.DistinctBy(change => Group(change.Scope!)))
            {
                var source = removedSources is null ? accepted : removedSources.GetValueOrDefault(removal.Resource);
                if (source is null || !HasCompatibleSurvivor(source, binding.Key)) return false;
            }
        }
        return true;

        bool HasCompatibleSurvivor(DurablePlanningInputs source,
            (ProviderAlias, ProviderInstanceId, ProviderConfigurationRevisionNumber, ProviderImplementationId) binding) =>
            unchanged.Any(resource => source.Providers.Declaration.Spec.Resources.ContainsKey(resource) &&
                ManagedScope(resource, source, acceptedProviders) is { } original && original.Members.Count > 1 &&
                Binding(original.Owned.Provider) == binding && original.Members.Keys.All(unchanged.Contains) &&
                ManagedScope(resource, proposed, proposedProviders) is { } survivor && Binding(survivor.Owned.Provider) == binding &&
                original.Members.Keys.ToHashSet().SetEquals(survivor.Members.Keys) &&
                CanReuseResource(source.Providers.Declaration.Spec, after, resource, acceptedProviders[resource].Provider,
                    proposed, acceptedProviders[resource].Configuration, source));

        ResourceOperationInputs? ManagedScope(ManifestLocalId resource, DurablePlanningInputs inputs,
            IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext> providers)
        {
            if (!providers.TryGetValue(resource, out var exact))
                throw new InvalidDataException("An exact Resource Provider is unavailable during a managed transition.");
            var type = inputs.Providers.Declaration.Spec.Resources[resource].Type;
            return registry.Find(AdmissionKey(type, exact.Provider, inputs, resource)) is
                IDurableResourceReusePolicy { RequiresBoundedMembershipTransition: true } ? Projection.Select(inputs, resource) : null;
        }

        static (ProviderAlias, ProviderInstanceId, ProviderConfigurationRevisionNumber, ProviderImplementationId) Binding(ExactProviderResolution pin) =>
            (pin.Alias, pin.Instance, pin.Configuration, pin.Implementation);
        static ManifestLocalId Group(ResourceOperationInputs scope) => scope.Members.Keys.OrderBy(id => id.Value, StringComparer.Ordinal).First();
    }

    internal ProviderResourceReservation? PlannedName(DurablePlanningInputs inputs, ManifestLocalId resource, ProviderAdapterKey provider)
    {
        var declaration = inputs.Providers.Declaration.Spec.Resources[resource];
        if (registry.Find(AdmissionKey(declaration.Type, provider, inputs, resource)) is not IDurableResourceNamingCompatibility naming)
            return null;
        var scope = Projection.Select(inputs, resource);
        var name = naming.PlannedName(scope);
        if (name is not null && (name.ProviderInstanceId != scope.Owned.Provider.Instance ||
            name.EnvironmentRecordId != scope.Environment || name.ApplicationRecordId != scope.Revision.ApplicationRecordId ||
            name.ResourceLocalId != resource || name.Namespace is not { Length: > 0 and <= 128 } || name.Value is not { Length: > 0 and <= 512 } ||
            name.Namespace.Contains('\0') || name.Value.Contains('\0')))
            throw new InvalidDataException("A planned Resource name has invalid ownership or bounds.");
        return name;
    }

    internal bool PlannedNamesAreDistinct(DurablePlanningInputs inputs, ProviderAdapterKey provider,
        IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? exact,
        IEnumerable<ProviderResourceReservation> existing)
    {
        var names = new Dictionary<(ProviderInstanceId, string, string), ProviderResourceReservation>();
        foreach (var claim in existing)
            if (!Add(claim)) return false;
        foreach (var resource in inputs.Providers.Declaration.Spec.Resources.Keys)
            if (PlannedName(inputs, resource, exact?.GetValueOrDefault(resource)?.Provider ?? provider) is { } claim && !Add(claim))
                return false;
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

    internal static bool IsExportConfigurationOnly(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        SupportsExportConfigurationOnly(inputs.Providers.Declaration.Spec, graph.Baseline is not null) &&
        graph.Nodes.Count == 0 && graph.ReusedResources.Count == 0 && graph.RetainedResources.Count == 0;

    public bool HasPlanningSupport(NormalizedManifestSpec spec, ProviderAdapterKey provider, DurablePlanningInputs? inputs = null,
        IReadOnlySet<ManifestLocalId>? existingResources = null) =>
        spec.Resources.Where(r => existingResources?.Contains(r.Key) != true).All(r => registry.Find(new DurableActionAdmissionKey(r.Value.Type, provider)
        { Mode = inputs?.Acquisitions.Resource(r.Key).Mode ?? ResourceAcquisitionMode.Provision }) is not null);

    internal DurablePlanStatus PlanningSupportStatus(NormalizedManifestSpec spec, ProviderAdapterKey provider,
        DurablePlanningInputs inputs, IReadOnlySet<ManifestLocalId>? existingResources = null, IReadOnlyDictionary<ManifestLocalId, ProviderAdapterKey>? exact = null)
    {
        foreach (var resource in spec.Resources.Where(x => existingResources?.Contains(x.Key) != true))
            if (registry.Find(AdmissionKey(resource.Value.Type, exact?.GetValueOrDefault(resource.Key) ?? provider, inputs, resource.Key)) is null)
                return UnsupportedMode(inputs.Acquisitions.Resource(resource.Key).Mode);
        return DurablePlanStatus.Planned;
    }
    private static DurablePlanStatus UnsupportedMode(ResourceAcquisitionMode mode) => mode switch
    {
        ResourceAcquisitionMode.ImportUseAndRetain => DurablePlanStatus.ImportNotSupported,
        ResourceAcquisitionMode.Reference => DurablePlanStatus.ReferenceNotSupported,
        _ => DurablePlanStatus.ProviderCapabilityMismatch
    };

    internal bool SupportsManagement(ManifestLocalId resource, NormalizedResource declaration, ProviderAdapterKey provider,
        DurablePlanningInputs inputs, PreparedProviderConfiguration configuration)
    {
        if (inputs.Acquisitions.Resource(resource) is not
            { Mode: ResourceAcquisitionMode.ImportUseAndRetain, ImportGroupId: not null, ManagementCapability: { } capability } ||
            declaration.DeletionPolicy != ResourceDeletionPolicy.Retain) return false;
        var pin = inputs.Providers.Resource(resource);
        return registry.SupportsManagement(AdmissionKey(declaration.Type, provider, inputs, resource), capability, resource, declaration,
            new(pin.Environment, pin.Instance, pin.Configuration, pin.Implementation.Value) { Naming = pin.ResourceNaming() }, configuration);
    }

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
            if (inputs.Acquisitions.Resource(resource.Key).ManagementCapability is not null &&
                (prepared is null || !SupportsManagement(resource.Key, resource.Value, selected?.Provider ?? provider, inputs, prepared)))
                return DurablePlanStatus.ProviderCapabilityMismatch;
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
        return PlannedNamesAreDistinct(inputs, provider, exact, []) ? DurablePlanStatus.Planned : DurablePlanStatus.UnsupportedShape;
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
        var graph = new DurableOperationGraph(nodes.Select(n => registry.FreezeEvidence(n, inputs))) { Import = inputs.Import, Acquisitions = inputs.Acquisitions };
        graph.ValidateReferences(inputs);
        if (!ValidateGraph(spec, provider, inputs, configuration, graph, exact))
            throw new InvalidDataException("Graph ownership or contracts are inconsistent.");
        return graph;
    }
    public bool ValidateGraph(NormalizedManifestSpec spec, ProviderAdapterKey provider, DurablePlanningInputs inputs,
        PreparedProviderConfiguration? configuration, DurableOperationGraph graph, IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? exact = null)
    {
        if (Admit(spec, provider, inputs, configuration, exact: exact) != DurablePlanStatus.Planned) return false;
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

    public bool CanReuseResource(NormalizedManifestSpec accepted, NormalizedManifestSpec target, ManifestLocalId resource,
        ProviderAdapterKey provider, DurablePlanningInputs inputs, PreparedProviderConfiguration configuration, DurablePlanningInputs originalInputs) =>
        accepted.Resources.TryGetValue(resource, out var declared) &&
        registry.Find(AdmissionKey(declared.Type, provider, originalInputs, resource)) is IDurableResourceReusePolicy policy &&
        policy.CanReuse(Projection.Select(originalInputs, resource), Projection.Select(inputs, resource), configuration);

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
         n.Action.Admission.Mode is ResourceAcquisitionMode.ImportUseAndRetain or ResourceAcquisitionMode.Reference && n.RequiresExternalOutput && !GeneratedCredentialContracts.IsProducer(n)) &&
        registry.MatchesEvidence(n) && registry.Find(n.Action)?.Supports(n) == true &&
        (n.Action.Admission.Mode != ResourceAcquisitionMode.Reference || registry.Find(n.Action) is IReadOnlyResourceObservationHandler);
}
