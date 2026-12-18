using System.Collections.Immutable;
using Haby.Domain;

namespace Haby.Application;

/// <summary>A pure Resource-stage view for the internal mixed-generation capability.
/// The accepted snapshot and fingerprint always retain the complete declaration.</summary>
internal static class InternalResourceStage
{
    // Always inspect the original complete inputs, never the Resource projection.
    internal static bool IsEmpty(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        inputs.Configuration is { } configuration && configuration.Manifest.Equals(inputs.Providers.Declaration) &&
        configuration.Manifest.Spec.Resources.Count == 0 &&
        configuration.Manifest.Spec.Components.Values.Any(c => c.Workloads.Count > 0) &&
        inputs.Providers.Entries.Keys.All(x => x is ProviderInput.Workload) &&
        (graph.Baseline is null || graph.WorkloadUpdate is not null || graph.Correction is not null) && graph.Nodes.Count == 0 && graph.ReusedResources.Count == 0 && graph.RetainedResources.Count == 0;

    // Only the existing initial Provision graph may precede a first Workload rollout.
    internal static bool IsInitialCreate(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        inputs.Configuration is { } configuration && configuration.Manifest.Equals(inputs.Providers.Declaration) &&
        configuration.Manifest.Spec.Resources.Count > 0 && configuration.Manifest.Spec.Components.Values.Any(c => c.Workloads.Count > 0) &&
        graph.Baseline is null && graph.ReusedResources.Count == 0 && graph.RetainedResources.Count == 0 && graph.Import is null &&
        graph.Nodes.Count > 0 && graph.Nodes.All(x => x.Action.Admission.Mode == ResourceAcquisitionMode.Provision) &&
        inputs.Acquisitions.Resources.All(x => x.Mode == ResourceAcquisitionMode.Provision) &&
        ResourceReadinessCoverage.IsComplete(configuration.Manifest.Spec.Resources.Keys.Select(x => x.Value),
            graph.Nodes.Select(x => x.ResourceId.Value), []);

    internal static bool SupportsProtectedAcquisition(ResourceAcquisitionIntent acquisitions) =>
        (acquisitions.Resources.Any(x => x.Mode == ResourceAcquisitionMode.ImportUseAndRetain) ||
            acquisitions.Resources.Any(x => x.Mode == ResourceAcquisitionMode.Reference) &&
            acquisitions.Resources.Any(x => x.Mode == ResourceAcquisitionMode.Provision)) &&
        acquisitions.Resources.All(x => x.Mode switch
        {
            ResourceAcquisitionMode.ImportUseAndRetain => x.ImportGroupId is not null,
            ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.Provision => true,
            _ => false
        });

    internal static bool IsInitialAcquisition(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        SupportsProtectedAcquisition(inputs.Acquisitions) && IsInitialObservation(inputs, graph);

    // This predicate is for the immutable operator preview, never generation authority.
    internal static bool SupportsReferenceAdoptionPreview(ResourceAcquisitionIntent acquisitions) =>
        acquisitions.WorkloadAdoption is not null && acquisitions.Resources.Count > 0 &&
        acquisitions.Resources.All(x => x.Mode == ResourceAcquisitionMode.Reference);

    internal static bool IsInitialReferenceAdoptionPreview(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        SupportsReferenceAdoptionPreview(inputs.Acquisitions) && IsInitialObservation(inputs, graph);

    private static bool IsInitialObservation(DurablePlanningInputs inputs, DurableOperationGraph graph)
    {
        if (inputs.Configuration is not { } configuration || !configuration.Manifest.Equals(inputs.Providers.Declaration) ||
            !configuration.Manifest.Spec.Components.Values.Any(x => x.Workloads.Count > 0) ||
            graph.Baseline is not null || graph.ReusedResources.Count != 0 || graph.RetainedResources.Count != 0 ||
            graph.Import is not null || graph.Correction is not null || graph.WorkloadUpdate is not null ||
            !graph.Acquisitions.Equals(inputs.Acquisitions) ||
            !ResourceReadinessCoverage.IsComplete(configuration.Manifest.Spec.Resources.Keys.Select(x => x.Value),
                graph.Nodes.Select(x => x.ResourceId.Value), [])) return false;
        try
        {
            inputs.Acquisitions.Validate(configuration.Manifest.Spec);
            graph.ValidateObservationGroups();
            return graph.ObservationGroups.Count > 0;
        }
        catch (InvalidDataException) { return false; }
    }

    internal static bool IsInitialWithResources(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        IsInitialCreate(inputs, graph) || IsInitialObservedAcquisition(inputs, graph);

    internal static bool IsInitialObservedAcquisition(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        IsInitialAcquisition(inputs, graph) ||
        graph.AdoptionProof.Count > 0 && graph.Retirement?.Document is { Shape: "Initial" } && IsInitialReferenceAdoptionPreview(inputs, graph);

    internal static bool HasReferenceReintroductions(DurablePlanningInputs inputs, DurableOperationGraph graph,
        IReadOnlyList<WorkloadReferenceRetirement>? reintroductions = null)
    {
        reintroductions ??= graph.WorkloadUpdate?.Document.ReferenceReintroductions;
        if (reintroductions is not { Count: > 0 } || graph.Baseline is null || graph.Correction is not null ||
            graph.RetainedResources.Count != 0 || graph.ReusedResources.Any(x => x.Reintroduced) ||
            !inputs.Providers.Declaration.Spec.Components.Values.Any(c => c.Workloads.Count > 0)) return false;
        var added = reintroductions.Select(x => x.Resource).ToHashSet(StringComparer.Ordinal);
        return added.SetEquals(graph.Nodes.Select(x => x.ResourceId.Value)) &&
            !graph.ReusedResources.Any(x => added.Contains(x.Resource.Value)) &&
            graph.Nodes.All(x => x.Action.Admission.Mode == ResourceAcquisitionMode.Reference &&
                inputs.Acquisitions.Resource(x.ResourceId).Mode == ResourceAcquisitionMode.Reference) &&
            ResourceReadinessCoverage.IsComplete(inputs.Providers.Declaration.Spec.Resources.Keys.Select(x => x.Value),
                graph.Nodes.Select(x => x.ResourceId.Value), graph.ReusedResources.Select(x => x.Resource.Value));
    }

    internal static bool HasResourceOperations(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        IsInitialWithResources(inputs, graph) || HasReferenceReintroductions(inputs, graph);

    internal static DurableOperationGraph Project(DurableOperationGraph graph) =>
        new(graph.Nodes, graph.ReusedResources, graph.Baseline, graph.RetainedResources)
        { Import = graph.Import, Acquisitions = graph.Acquisitions, ObservationGroups = graph.ObservationGroups };

    internal static DurablePlanningInputs Structure(DurablePlanningInputs inputs)
    {
        inputs.Validate();
        var original = inputs.Providers.Declaration;
        if (original.Spec.Components.Values.All(c => c.Workloads.Count == 0)) return inputs;
        var spec = original.Spec;
        var manifest = new NormalizedApplicationManifest(original.InputApiVersion, original.Metadata,
            new(spec.Parameters.ToImmutableDictionary(), spec.Resources.ToImmutableDictionary(),
                spec.Exports.ToImmutableDictionary(), spec.Components.ToImmutableDictionary(x => x.Key,
                    x => new NormalizedComponent(x.Value.DisplayName, x.Value.Labels.ToImmutableDictionary(),
                        x.Value.Bindings.ToImmutableDictionary(), x.Value.Documents.ToImmutableDictionary(), [],
                        x.Value.ParameterDefaults.ToImmutableDictionary()))));
        return inputs with
        {
            Configuration = null,
            Providers = new(manifest, inputs.Environment,
            inputs.Providers.Entries.Values.Where(x => x.Input is ProviderInput.Resource))
        };
    }
    internal static DurablePlanningInputs Project(DurablePlanningInputs inputs)
    {
        var structural = Structure(inputs);
        var frozen = inputs.Configuration ?? throw new InvalidDataException("Configuration snapshot unavailable.");
        var configuration = ConfigurationPlanningSnapshot.PrepareCore(inputs.Revision, structural.Providers.Declaration,
            frozen.Scopes, frozen.Profiles, frozenPins: frozen.RenderPins, frozenSecrets: frozen.FrozenSecrets, parameters: frozen.Parameters, exports: frozen.Exports).Snapshot
            ?? throw new InvalidDataException("Resource-stage configuration unavailable.");
        return structural with { Configuration = configuration.WithConnections(frozen.Connections) };
    }

}
