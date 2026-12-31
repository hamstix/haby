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
        (configuration.Manifest.Spec.Components.Values.Any(c => c.Workloads.Count > 0) ||
            inputs.Providers.Entries.Count == 0 && graph.Baseline is { } baseline && graph.WorkloadUpdate?.Document is { } update &&
            WorkloadUpdateDocument.EmptyAfterWithdrawal(update) && baseline.Deployment.ToString() == update.Deployment.ToString() &&
            baseline.Generation == update.BaselineGeneration && baseline.Fingerprint == update.Fingerprint) &&
        inputs.Providers.Entries.Keys.All(x => x is ProviderInput.Workload) &&
        (graph.Baseline is null || graph.WorkloadUpdate is not null) && graph.Nodes.Count == 0 && graph.ReusedResources.Count == 0 && graph.RetainedResources.Count == 0;

    // Only the existing initial Provision graph may precede a first Workload rollout.
    internal static bool IsInitialCreate(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        inputs.Configuration is { } configuration && configuration.Manifest.Equals(inputs.Providers.Declaration) &&
        configuration.Manifest.Spec.Resources.Count > 0 && configuration.Manifest.Spec.Components.Values.Any(c => c.Workloads.Count > 0) &&
        graph.Baseline is null && graph.ReusedResources.Count == 0 && graph.RetainedResources.Count == 0 &&
        graph.Nodes.Count > 0 && graph.Nodes.All(x => x.Action.Admission.Mode == ResourceAcquisitionMode.Provision) &&
        inputs.Acquisitions.Resources.All(x => x.Mode == ResourceAcquisitionMode.Provision) &&
        ResourceReadinessCoverage.IsComplete(configuration.Manifest.Spec.Resources.Keys.Select(x => x.Value),
            graph.Nodes.Select(x => x.ResourceId.Value), []);

    internal static bool SupportsProtectedAcquisition(ResourceAcquisitionIntent acquisitions) =>
        (acquisitions.Resources.Any(x => x.Mode != ResourceAcquisitionMode.Provision && x.GroupId is not null) ||
            acquisitions.Resources.Any(x => x.Mode == ResourceAcquisitionMode.Reference) &&
            acquisitions.Resources.Any(x => x.Mode == ResourceAcquisitionMode.Provision)) &&
        acquisitions.Resources.All(x => x.Mode is ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.Provision ||
            x.Mode == ResourceAcquisitionMode.Adopt && x.GroupId is not null);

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
            graph.WorkloadUpdate is not null ||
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
        if (reintroductions is not { Count: > 0 } || graph.Baseline is null ||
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

    internal static bool FinalReferenceRetirement(DurableOperationGraph graph) =>
        graph.WorkloadUpdate?.Document is
        {
            Release: not null, ReferenceRetirements.Length: > 0,
            ReplacedDesiredGeneration: null, ReferenceReintroductions: null, SupersededIncomplete: null
        } &&
        graph.Baseline is { ConfirmedImportGeneration: null } && graph.Nodes.Count == 0 &&
        graph.ReusedResources.Count == 0 && graph.RetainedResources.Count == 0;

    internal static bool RetainedOnly(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        graph.WorkloadUpdate is not null && inputs.Providers.Declaration.Spec.Resources.Count == 0 &&
        graph.ReusedResources.Count == 0 && graph.Nodes.Count == 0 && graph.RetainedResources.Count > 0 &&
        ProvisionedRelease(inputs, graph);

    // Structural eligibility only. ReuseGraphAsync separately proves ownership, physical
    // names and the adapter's CanAdd / CanRetain policy at proposal and revalidation.
    internal static bool FirstWorkloadProvision(DurablePlanningInputs inputs, DurableOperationGraph graph, bool proposal = false) =>
        graph.WorkloadUpdate is null && graph.Nodes.Count > 0 && graph.ReusedResources.Count > 0 &&
        graph.RetainedResources.Count == 0 && !graph.ReusedResources.Any(item => item.Reintroduced) &&
        graph.Baseline is { ConfirmedImportGeneration: null } baseline &&
        (proposal && graph.Retirement is null || graph.Retirement?.Document is
        { Shape: "ResourceBaseline", ResourceOnly: { Kind: WorkloadAppliedBaselineKind.ResourceOnly } prior } &&
            prior.Generation == baseline.Generation && prior.Fingerprint == baseline.Fingerprint) &&
        inputs.Providers.Entries.Keys.Any(key => key is ProviderInput.Workload) &&
        inputs.Acquisitions.Resources.All(item => item.Mode == ResourceAcquisitionMode.Provision);

    internal static bool ProvisionedRelease(DurablePlanningInputs inputs, DurableOperationGraph graph, bool proposal = false)
    {
        var returning = graph.ReusedResources.Any(item => item.Reintroduced);
        var first = FirstWorkloadProvision(inputs, graph, proposal);
        if (graph.Baseline is not { ConfirmedImportGeneration: null } || !first && graph.Retirement is not null ||
            graph.HasIncompleteSupersession || graph.AdoptionProof.Count != 0 || graph.ObservationGroups.Count != 0 ||
            inputs.Acquisitions.Resources.Any(x => x.Mode != ResourceAcquisitionMode.Provision &&
                (x is not { Mode: ResourceAcquisitionMode.Adopt, GroupId: not null } || graph.Nodes.Count != 0 && graph.RetainedResources.Count != 0 ||
                 returning && graph.RetainedResources.Count != 0 ||
                 !graph.ReusedResources.Any(item => item.Resource == x.Resource && item.Reintroduced == returning))) ||
            (returning ? graph.Nodes.Count != 0 : graph.Nodes.Count + graph.RetainedResources.Count == 0) ||
            graph.WorkloadUpdate is null && !proposal && !first || graph.WorkloadUpdate is not null &&
            (graph.WorkloadUpdate.Document is not
            {
                ReferenceRetirements: null,
                ReferenceReintroductions: null, ReplacedDesiredGeneration: null, SupersededIncomplete: null
            } ||
             graph.WorkloadUpdate.Document.Release is null && (graph.Nodes.Count != 0 || returning)))
            return false;
        var resources = inputs.Providers.Declaration.Spec.Resources;
        return resources.Count + graph.RetainedResources.Count <= 512 &&
            graph.RetainedResources.All(item => !resources.ContainsKey(item.Resource) && !item.Reintroduced) &&
            graph.Nodes.All(node => node.Action.Admission.Mode == ResourceAcquisitionMode.Provision &&
                resources.ContainsKey(node.ResourceId) && inputs.Acquisitions.Resource(node.ResourceId).Mode == ResourceAcquisitionMode.Provision) &&
            ResourceReadinessCoverage.IsComplete(resources.Keys.Select(x => x.Value),
                graph.Nodes.Select(x => x.ResourceId.Value), graph.ReusedResources.Select(x => x.Resource.Value));
    }

    internal static bool ProvisionsAlongsideAdoption(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        graph.Nodes.Count != 0 && inputs.Acquisitions.Resources.Any(x => x.Mode == ResourceAcquisitionMode.Adopt) &&
        ProvisionedRelease(inputs, graph);

    internal static bool MatchesProvisionedRelease(DurablePlanningInputs previous, DurableOperationGraph prior,
        DurablePlanningInputs target, DurableOperationGraph graph)
    {
        var before = previous.Providers.Declaration.Spec.Resources;
        var after = target.Providers.Declaration.Spec.Resources;
        var retained = graph.RetainedResources.Select(x => x.Resource).ToHashSet();
        var existing = graph.ReusedResources.Where(x => !x.Reintroduced).Select(x => x.Resource).ToHashSet();
        var returning = prior.RetainedResources.Where(item => after.ContainsKey(item.Resource)).ToHashSet();
        var reserved = prior.RetainedResources.Where(item => !after.ContainsKey(item.Resource)).ToHashSet();
        var changed = !previous.Providers.Entries.Keys.OfType<ProviderInput.Workload>().ToHashSet()
            .SetEquals(target.Providers.Entries.Keys.OfType<ProviderInput.Workload>());
        // An ordinary update can carry forward an existing reservation only.
        // Introduction and first retention require an explicit composition change.
        return ProvisionedRelease(target, graph, proposal: true) &&
            (graph.WorkloadUpdate is null || changed == (graph.WorkloadUpdate.Document.Release is not null)) &&
            (changed || graph.Nodes.Count == 0 && before.Keys.ToHashSet().SetEquals(after.Keys) &&
                prior.RetainedResources.SequenceEqual(graph.RetainedResources)) &&
            existing.SetEquals(before.Keys.Intersect(after.Keys)) &&
            before.Keys.Except(after.Keys).All(id => before[id].DeletionPolicy == ResourceDeletionPolicy.Retain &&
                previous.Acquisitions.Resource(id) is { Mode: ResourceAcquisitionMode.Provision } or
                { Mode: ResourceAcquisitionMode.Adopt, GroupId: not null }) &&
            reserved.IsSubsetOf(graph.RetainedResources) &&
            retained.SetEquals(before.Keys.Except(after.Keys).Concat(reserved.Select(x => x.Resource))) &&
            returning.SetEquals(graph.ReusedResources.Where(item => item.Reintroduced).Select(item => item with { Reintroduced = false })) &&
            graph.Nodes.Select(node => node.ResourceId).ToHashSet()
                .SetEquals(after.Keys.Except(before.Keys).Except(returning.Select(item => item.Resource))) &&
            existing.All(id => previous.Acquisitions.Resource(id) == target.Acquisitions.Resource(id));
    }

    internal static bool HasResourceOperations(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        IsInitialWithResources(inputs, graph) || HasReferenceReintroductions(inputs, graph) ||
        graph.Nodes.Count != 0 && ProvisionedRelease(inputs, graph);

    internal static DurableOperationGraph Project(DurableOperationGraph graph) =>
        new(graph.Nodes, graph.ReusedResources, graph.Baseline, graph.RetainedResources)
        { Acquisitions = graph.Acquisitions, ObservationGroups = graph.ObservationGroups };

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
