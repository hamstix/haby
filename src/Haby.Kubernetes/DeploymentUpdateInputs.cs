using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes.Contracts;

namespace Haby.Kubernetes;

internal static partial class WorkloadUpdateInputs
{
    // Compare all selected inputs, including absence/tokens and exact Profile revisions.
    // Only explicitly admitted adapter-owned declarations may differ. Layout
    // origins are derived from these declarations, not independently selected inputs.
    internal static bool Same(DurablePlanningInputs previous, DurablePlanningInputs target,
        bool correctiveSettings = false)
    {
        if (!SameProviders(previous, target)) return false;
        return Semantic(Snapshot(previous), correctiveSettings) ==
            Semantic(Snapshot(target), correctiveSettings);
    }

    internal static bool SameApartFromDeploymentSettings(DurablePlanningInputs previous, DurablePlanningInputs target) =>
        SameProviders(previous, target) && previous.Acquisitions.Resources.SequenceEqual(target.Acquisitions.Resources) &&
        Semantic(Snapshot(previous), false, ordinarySettings: true) == Semantic(Snapshot(target), false, ordinarySettings: true);

    internal static bool SameReleaseSettings(InternalActionContext previous, DurablePlanningInputs target)
    {
        if (previous.ReleaseComposition is not { } release || previous.Subject is not ProviderInput.Workload subject ||
            !release.Shared.Contains(subject) || release.Added.IsEmpty && release.Removed.IsEmpty) return false;
        return SameReleaseSettings(previous.Inputs, target, release, previous.ReferenceRemovals, previous.ReferenceReintroductions);
    }

    internal static bool SameReleaseSettings(DurablePlanningInputs source, DurablePlanningInputs target,
        WorkloadComposition release, IReadOnlyList<string>? removed, IReadOnlyList<string>? restored)
    {
        if (release.Added.IsEmpty && release.Removed.IsEmpty) return false;
        source.Validate(); target.Validate();
        if (source.Environment != target.Environment || source.EnvironmentKey != target.EnvironmentKey ||
            source.Revision.ApplicationRecordId != target.Revision.ApplicationRecordId) return false;
        var applied = source.Providers.Entries;
        var proposed = target.Providers.Entries;
        var actual = WorkloadComposition.Compare(applied.Keys.OfType<ProviderInput.Workload>(), release.Shared.Concat(release.Removed),
            proposed.Keys.OfType<ProviderInput.Workload>(), release.Shared.Concat(release.Added));
        if (!release.Shared.SequenceEqual(actual.Shared) || !release.Added.SequenceEqual(actual.Added) ||
            !release.Removed.SequenceEqual(actual.Removed)) return false;
        if (removed is { Count: > 0 } removals)
            return restored is not { Count: > 0 } &&
                SameAfterReferenceRemoval(source, target, removals, release.Removed, release.Added);
        if (restored is { Count: > 0 } reintroductions)
            return SameAfterReferenceRemoval(target, source, reintroductions, release.Added, release.Removed);
        var oldResources = source.Providers.Declaration.Spec.Resources;
        var newResources = target.Providers.Declaration.Spec.Resources;
        var omitted = oldResources.Keys.Except(newResources.Keys).ToHashSet();
        var introduced = newResources.Keys.Except(oldResources.Keys).ToHashSet();
        if (!release.ProvisionedTransition && omitted.Count + introduced.Count != 0 ||
            omitted.Any(id => source.Acquisitions.Resource(id) is not ({ Mode: ResourceAcquisitionMode.Provision } or
            { Mode: ResourceAcquisitionMode.Adopt, GroupId: not null }) ||
                oldResources[id].DeletionPolicy != ResourceDeletionPolicy.Retain) ||
            introduced.Any(id => target.Acquisitions.Resource(id) is not ({ Mode: ResourceAcquisitionMode.Provision } or
            { Mode: ResourceAcquisitionMode.Adopt, GroupId: not null })) ||
            !source.Acquisitions.Resources.Where(item => !omitted.Contains(item.Resource)).SequenceEqual(
                target.Acquisitions.Resources.Where(item => !introduced.Contains(item.Resource)))) return false;
        foreach (var (key, value) in applied)
        {
            if (key is ProviderInput.Workload workload && release.Removed.Contains(workload) ||
                key is ProviderInput.Resource resource && omitted.Contains(resource.Id)) continue;
            if (!proposed.TryGetValue(key, out var selected) || selected != value) return false;
        }
        if (proposed.Count - release.Added.Length - introduced.Count != applied.Count - release.Removed.Length - omitted.Count) return false;

        // Only a whole, one-sided Component loses its own layout and selection.
        // Removing a child never removes the shared Component's document or binding checks.
        var before = Snapshot(source);
        var after = Snapshot(target);
        foreach (var id in omitted)
            if (!before["manifest"]!["spec"]!["resources"]!.AsObject().Remove(id.Value)) return false;
        foreach (var id in introduced)
            if (!after["manifest"]!["spec"]!["resources"]!.AsObject().Remove(id.Value)) return false;
        return Project(before, target, release.Removed) && Project(after, source, release.Added) &&
            Semantic(before, false, ordinarySettings: true) == Semantic(after, false, ordinarySettings: true);
    }

    private static bool Project(JsonObject root, DurablePlanningInputs other, IEnumerable<ProviderInput.Workload> changed)
    {
        var components = root["manifest"]!["spec"]!["components"]!.AsObject();
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in changed.GroupBy(item => item.Component))
        {
            var workloads = components[group.Key.Value]!["workloads"]!.AsObject();
            foreach (var item in group)
                if (!workloads.Remove(item.Id.Value)) return false;
            if (other.Providers.Declaration.Spec.Components.ContainsKey(group.Key)) continue;
            if (workloads.Count != 0 || !components.Remove(group.Key.Value)) return false;
            excluded.Add(group.Key.Value);
        }
        foreach (var section in new[] { "scopes", "layouts", "renderPins" })
        {
            var entries = root[section]!.AsArray();
            for (var index = entries.Count - 1; index >= 0; index--)
                if (entries[index]!["component"]?.GetValue<string>() is { } component && excluded.Contains(component))
                    entries.RemoveAt(index);
        }
        return true;
    }

    internal static bool SameApartFromNamedNetwork(DurablePlanningInputs previous, DurablePlanningInputs target)
    {
        if (!SameProviders(previous, target) || !previous.Acquisitions.Resources.SequenceEqual(target.Acquisitions.Resources)) return false;
        var before = Snapshot(previous); var after = Snapshot(target);
        foreach (var component in previous.Providers.Declaration.Spec.Components)
        {
            if (!target.Providers.Declaration.Spec.Components.TryGetValue(component.Key, out var next)) return false;
            foreach (var workload in component.Value.Workloads)
            {
                if (!next.Workloads.TryGetValue(workload.Key, out var desired) || workload.Value.Type != KubernetesContract.WorkloadType || desired.Type != workload.Value.Type) continue;
                if (KubernetesContract.Decode(workload.Value).Services is null || KubernetesContract.Decode(desired).Services is null) continue;
                var oldProperties = before["manifest"]!["spec"]!["components"]![component.Key.Value]!["workloads"]![workload.Key.Value]!["properties"]!["members"]!.AsObject();
                var newProperties = after["manifest"]!["spec"]!["components"]![component.Key.Value]!["workloads"]![workload.Key.Value]!["properties"]!["members"]!.AsObject();
                oldProperties.Remove("services"); oldProperties.Remove("ingresses");
                newProperties.Remove("services"); newProperties.Remove("ingresses");
            }
        }
        return Canonical(before) == Canonical(after);
    }

    internal static bool SameAfterReferenceRemoval(DurablePlanningInputs previous, DurablePlanningInputs target,
        IReadOnlyList<string> removed) => SameAfterReferenceRemoval(previous, target, removed, null, null);

    private static bool SameAfterReferenceRemoval(DurablePlanningInputs previous, DurablePlanningInputs target,
        IReadOnlyList<string> removed, IReadOnlyList<ProviderInput.Workload>? excluded,
        IReadOnlyList<ProviderInput.Workload>? introduced)
    {
        previous.Validate();
        target.Validate();
        var ids = removed.Select(ManifestLocalId.Create).ToHashSet();
        if (ids.Count == 0 || ids.Count != removed.Count) return false;
        var providerEntries = previous.Providers.Entries.Where(x =>
            (x.Key is not ProviderInput.Resource resource || !ids.Contains(resource.Id)) &&
            (x.Key is not ProviderInput.Workload workload || excluded?.Contains(workload) != true)).ToArray();
        if (previous.Environment != target.Environment || previous.EnvironmentKey != target.EnvironmentKey ||
            previous.Revision.ApplicationRecordId != target.Revision.ApplicationRecordId ||
            providerEntries.Length != target.Providers.Entries.Count - (introduced?.Count ?? 0) ||
            providerEntries.Any(x => !target.Providers.Entries.TryGetValue(x.Key, out var actual) || actual != x.Value) ||
            !previous.Acquisitions.Resources.Where(x => !ids.Contains(x.Resource)).SequenceEqual(target.Acquisitions.Resources) ||
            ids.Any(x => previous.Acquisitions.Resource(x).Mode != ResourceAcquisitionMode.Reference ||
                target.Providers.Declaration.Spec.Resources.ContainsKey(x)))
            return false;

        var before = Snapshot(previous);
        var after = Snapshot(target);
        if (excluded is not null && !Project(before, target, excluded) ||
            introduced is not null && !Project(after, previous, introduced)) return false;
        var previousSpec = previous.Providers.Declaration.Spec;
        var targetSpec = target.Providers.Declaration.Spec;
        var deletedBindings = new HashSet<(string Component, string Binding)>();
        var replacedBindings = new HashSet<(string Component, string Binding)>();
        foreach (var id in ids) before["manifest"]!["spec"]!["resources"]!.AsObject().Remove(id.Value);
        foreach (var (componentId, component) in previousSpec.Components)
        {
            if (!targetSpec.Components.TryGetValue(componentId, out var next))
            {
                if (excluded?.Any(item => item.Component == componentId) == true) continue;
                return false;
            }
            foreach (var (bindingId, binding) in component.Bindings)
            {
                if (binding.Target is not NormalizedLocalResourceTarget local || !ids.Contains(local.ResourceRef)) continue;
                var beforeBinding = before["manifest"]!["spec"]!["components"]![componentId.Value]!["bindings"]!.AsObject();
                if (!next.Bindings.TryGetValue(bindingId, out var replacement))
                {
                    beforeBinding.Remove(bindingId.Value);
                    deletedBindings.Add((componentId.Value, bindingId.Value));
                    continue;
                }
                if (replacement.Target is not NormalizedLocalResourceTarget selected ||
                    target.Acquisitions.Resource(selected.ResourceRef).Mode != ResourceAcquisitionMode.Reference) return false;
                var afterBinding = after["manifest"]!["spec"]!["components"]![componentId.Value]!["bindings"]![bindingId.Value]!;
                beforeBinding[bindingId.Value]!["target"] = afterBinding["target"]!.DeepClone();
                replacedBindings.Add((componentId.Value, bindingId.Value));
            }
        }
        NormalizeReferenceRequests(before, deletedBindings, replacedBindings);
        NormalizeReferenceRequests(after, deletedBindings, replacedBindings);
        // Keep ordinary Workload properties, document definitions, expansions and unaffected renderer pins exact.
        return Canonical(before) == Canonical(after);
    }

    private static void NormalizeReferenceRequests(JsonObject root, HashSet<(string Component, string Binding)> deleted,
        HashSet<(string Component, string Binding)> replaced)
    {
        var pins = root["renderPins"]!.AsArray();
        foreach (var layout in root["layouts"]!.AsArray())
        {
            var component = (string)layout!["component"]!;
            var requests = layout["requests"]!.AsArray();
            var identities = requests.Select(request => (string)request!["binding"]!).ToArray();
            foreach (var pin in pins.Where(pin => (string?)pin!["component"] == component).ToArray())
            {
                var binding = identities[(int)pin!["request"]!];
                if (deleted.Contains((component, binding))) pins.Remove(pin);
                else
                {
                    pin["request"] = binding;
                    if (replaced.Contains((component, binding)))
                    {
                        pin.AsObject().Remove("resourceLocalId");
                        pin.AsObject().Remove("producer");
                    }
                }
            }
            foreach (var request in requests.Where(request => deleted.Contains((component, (string)request!["binding"]!))).ToArray())
                requests.Remove(request);
        }
    }

    internal static bool ParameterConfigurationChanged(DurablePlanningInputs previous, DurablePlanningInputs target)
    {
        if (previous.Revision != target.Revision ||
            previous.Configuration?.Parameters is not { } before || target.Configuration?.Parameters is not { } after ||
            before.Values.Select(x => (x.Component, x.Parameter, x.Value))
                .SequenceEqual(after.Values.Select(x => (x.Component, x.Parameter, x.Value))) ||
            !SameProviders(previous, target) || !previous.Acquisitions.Resources.SequenceEqual(target.Acquisitions.Resources))
            return false;

        // Only the frozen parameter inputs may differ. In particular the image, Profile
        // selection, layout, renderer pins and ordinary Workload properties must match.
        var baseline = Snapshot(previous);
        var successor = Snapshot(target);
        baseline.Remove("parameters");
        successor.Remove("parameters");
        return Canonical(baseline) == Canonical(successor);
    }

    internal static bool ResourceConnectionInputsChanged(DurablePlanningInputs previous, DurablePlanningInputs target)
    {
        previous.Validate(); target.Validate();
        if (!previous.SameProvidersApartFromResourceConnections(target) ||
            !previous.Acquisitions.Resources.SequenceEqual(target.Acquisitions.Resources) ||
            previous.Configuration is not { } before || target.Configuration is not { } after) return false;
        var sameExports = before.Exports.SequenceEqual(after.Exports);
        if (previous.Providers.Equals(target.Providers) && before.Connections.SequenceEqual(after.Connections) && sameExports ||
            !sameExports && (before.Exports.Count != after.Exports.Count || before.Exports.Zip(after.Exports).Any(pair =>
                pair.First != pair.Second && (pair.Second.EffectivePayload is null || !pair.First.SameProducer(pair.Second)))))
            return false;

        // Haby independently verifies each exact local or exported connection before accepting the generation.
        var baseline = Snapshot(previous);
        var successor = Snapshot(target);
        baseline.Remove("connections");
        successor.Remove("connections");
        baseline.Remove("exportSources");
        successor.Remove("exportSources");
        // A Provider refresh may change its own selected delivery slots. Preserve every
        // other frozen renderer field, and normalize only the matching dynamic pin.
        var oldPins = baseline["renderPins"]!.AsArray();
        var newPins = successor["renderPins"]!.AsArray();
        if (oldPins.Count == newPins.Count)
            for (var index = 0; index < before.RenderPins.Count; index++)
            {
                var oldPin = before.RenderPins[index];
                var newPin = after.RenderPins[index];
                if (oldPin.SharedDeliveryFacts is null || newPin.SharedDeliveryFacts is null ||
                    oldPin.Component != newPin.Component || oldPin.Request != newPin.Request || oldPin.ResourceLocalId != newPin.ResourceLocalId ||
                    oldPin.ProducerAction != newPin.ProducerAction) continue;
                var oldRequest = before.Layouts.Single(layout => layout.Component == oldPin.Component).BindingRequests[oldPin.Request];
                var newRequest = after.Layouts.Single(layout => layout.Component == newPin.Component).BindingRequests[newPin.Request];
                var oldExport = before.ExportFor(oldRequest.Binding.Target);
                var newExport = after.ExportFor(newRequest.Binding.Target);
                var changed = oldExport is null && newExport is null &&
                    previous.Providers.Resource(oldPin.ResourceLocalId).Configuration != target.Providers.Resource(newPin.ResourceLocalId).Configuration ||
                    oldExport is not null && newExport is not null && oldExport.SameProducer(newExport) && oldExport.Delivery.Revision != newExport.Delivery.Revision;
                if (!changed) continue;
                foreach (var pin in new[] { oldPins[index]!.AsObject(), newPins[index]!.AsObject() })
                {
                    pin.Remove("sharedDeliveryFacts");
                    pin.Remove("sharedApplicationDeliverySlots");
                }
            }
        return Canonical(baseline) == Canonical(successor);
    }

    internal static bool ProfileConfigurationChanged(DurablePlanningInputs previous, DurablePlanningInputs target)
    {
        if (previous.Revision != target.Revision ||
            previous.Configuration is not { } before || target.Configuration is not { } after ||
            !before.Manifest.Equals(after.Manifest) || !SameProviders(previous, target) ||
            !previous.Acquisitions.Resources.SequenceEqual(target.Acquisitions.Resources) ||
            !before.Exports.SequenceEqual(after.Exports))
            return false;

        // A renderer's defaults may change only with its implementation contract.
        var oldDefaults = before.RenderPins.ToLookup(pin => (pin.Renderer, pin.RendererImplementation));
        if (after.RenderPins.Any(pin => oldDefaults[(pin.Renderer, pin.RendererImplementation)]
            .Any(saved => !saved.Defaults.Equals(pin.Defaults))))
            return false;

        // Parameter selection continues to use its existing separate UPDATE admission.
        if (before.Parameters is not { } oldParameters) return after.Parameters is null;
        return after.Parameters is { } newParameters && oldParameters.Environment == newParameters.Environment &&
            oldParameters.Values.SequenceEqual(newParameters.Values) &&
            oldParameters.Dependencies.Count == newParameters.Dependencies.Count &&
            oldParameters.Dependencies.All(pair => newParameters.Dependencies.TryGetValue(pair.Key, out var value) && pair.Value.Equals(value));
    }

    private static bool SameProviders(DurablePlanningInputs previous, DurablePlanningInputs target)
    {
        previous.Validate(); target.Validate();
        return previous.Environment == target.Environment && previous.EnvironmentKey == target.EnvironmentKey &&
            previous.Revision.ApplicationRecordId == target.Revision.ApplicationRecordId &&
            previous.Providers.Entries.Count == target.Providers.Entries.Count &&
            previous.Providers.Entries.All(x => target.Providers.Entries.TryGetValue(x.Key, out var value) && x.Value == value);
    }

    private static JsonObject Snapshot(DurablePlanningInputs inputs)
    {
        // Match the accepted configuration snapshot depth, including Profile wrappers.
        var root = JsonNode.Parse(ConfigurationPlanningSnapshotCodec.Encode(inputs.Configuration!),
            documentOptions: new JsonDocumentOptions { MaxDepth = 160 })!.AsObject();
        root.Remove("revision");
        return root;
    }

    internal static CorrectiveSelectionDelta? CaptureSelectionDelta(DurablePlanningInputs previous, DurablePlanningInputs target)
    {
        if (!SameProviders(previous, target) || !previous.Acquisitions.Equals(target.Acquisitions) ||
            previous.Acquisitions.WorkloadDependencies is not null)
            throw InvalidDocumentDelta();

        var before = Snapshot(previous);
        var after = Snapshot(target);
        CorrectiveSelectionDelta? delta = null;
        foreach (var (componentId, component) in previous.Providers.Declaration.Spec.Components)
        {
            if (!target.Providers.Declaration.Spec.Components.TryGetValue(componentId, out var next))
                throw InvalidDocumentDelta();
            foreach (var (workloadId, workload) in component.Workloads)
            {
                if (!next.Workloads.TryGetValue(workloadId, out var targetWorkload))
                    throw InvalidDocumentDelta();
                if (workload.Type != KubernetesContract.WorkloadType || targetWorkload.Type != KubernetesContract.WorkloadType)
                    continue;
                var oldSelection = KubernetesContract.Decode(workload).Documents.Select(x => x.Value).Order(StringComparer.Ordinal).ToArray();
                var selection = KubernetesContract.Decode(targetWorkload).Documents.Select(x => x.Value).Order(StringComparer.Ordinal).ToArray();
                if (oldSelection.SequenceEqual(selection)) continue;
                var removed = oldSelection.Except(selection, StringComparer.Ordinal).ToArray();
                var added = selection.Except(oldSelection, StringComparer.Ordinal).ToArray();
                if (delta is not null || removed.Length + added.Length != 1)
                    throw InvalidDocumentDelta();

                var changed = ManifestLocalId.Create(removed.Concat(added).Single());
                if (!component.Documents.TryGetValue(changed, out var definition) ||
                    definition is not NormalizedStructuredDocument { Format: StructuredDocumentFormat.Json, Template: ConfigurationObject template } ||
                    template.Members.Values.Any(x => !OrdinaryScalar(x)))
                    throw InvalidDocumentDelta();

                var layout = previous.Configuration!.Layouts.Single(x => x.Component == componentId);
                var documentId = changed;
                if (layout.Contributions.Any(x => x.Contribution.Document == documentId) ||
                    layout.BindingRequests.Any(x => x.Projections.Any(p => p.Document == documentId)) ||
                    !layout.Documents.Single(x => x.Definition.Id == documentId).Definition.Template.Equals(template))
                    throw InvalidDocumentDelta();

                delta = new(componentId.Value, workloadId.Value, oldSelection, selection, Removed: removed.SingleOrDefault(), Added: added.SingleOrDefault());
                if (!CorrectiveSelectionDelta.IsValid(delta)) throw InvalidDocumentDelta();
                SelectionMembers(before, delta)["documents"] = SelectionMembers(after, delta)["documents"]!.DeepClone();
            }
        }

        if (delta is not null && Canonical(before) != Canonical(after)) throw InvalidDocumentDelta();
        return delta;
    }

    private static JsonObject SelectionMembers(JsonObject snapshot, CorrectiveSelectionDelta removal) =>
        snapshot["manifest"]!["spec"]!["components"]![removal.Component]!["workloads"]![removal.Workload]!
            ["properties"]!["members"]!["configuration"]!["members"]!.AsObject();

    internal static CorrectiveDocumentDelta? CaptureDocumentDelta(DurablePlanningInputs previous, DurablePlanningInputs target)
    {
        if (!SameProviders(previous, target) || !previous.Acquisitions.Equals(target.Acquisitions) ||
            previous.Acquisitions.WorkloadDependencies is not null)
            throw InvalidDocumentDelta();

        var original = previous.Configuration!;
        var revised = target.Configuration!;
        if (!original.Scopes.SequenceEqual(revised.Scopes) || !original.Profiles.SequenceEqual(revised.Profiles))
            return CaptureProfileDocumentDelta(previous, target);

        var before = Snapshot(previous);
        var after = Snapshot(target);
        var manifest = previous.Providers.Declaration.Spec.Components;
        var targetManifest = target.Providers.Declaration.Spec.Components;
        CorrectiveDocumentDelta? result = null;
        foreach (var (componentId, component) in manifest)
        {
            if (!targetManifest.TryGetValue(componentId, out var targetComponent)) throw InvalidDocumentDelta();
            foreach (var (documentId, document) in component.Documents)
            {
                if (!targetComponent.Documents.TryGetValue(documentId, out var targetDocument)) throw InvalidDocumentDelta();
                if (document is not NormalizedStructuredDocument { Format: StructuredDocumentFormat.Json, Template: ConfigurationObject oldTemplate } ||
                    targetDocument is not NormalizedStructuredDocument { Format: StructuredDocumentFormat.Json, Template: ConfigurationObject newTemplate } ||
                    oldTemplate.Equals(newTemplate)) continue;
                if (result is not null) throw InvalidDocumentDelta();

                var changed = oldTemplate.Members.Keys.Union(newTemplate.Members.Keys, StringComparer.Ordinal).Where(key =>
                    !oldTemplate.Members.TryGetValue(key, out var value) || !newTemplate.Members.TryGetValue(key, out var next) || !value.Equals(next)).ToArray();
                if (changed is not [var property] || !newTemplate.Members.TryGetValue(property, out var scalar) || !OrdinaryScalar(scalar) ||
                    oldTemplate.Members.TryGetValue(property, out var previousScalar) && !OrdinaryScalar(previousScalar))
                    throw InvalidDocumentDelta();

                var consumers = component.Workloads.Where(x => KubernetesContract.Decode(x.Value).Documents.Contains(documentId)).ToArray();
                if (consumers is not [var consumer]) throw InvalidDocumentDelta();
                var oldLayout = previous.Configuration!.Layouts.Single(x => x.Component == componentId);
                var newLayout = target.Configuration!.Layouts.Single(x => x.Component == componentId);
                if (oldLayout.Contributions.Any(x => x.Contribution.Document == documentId) ||
                    oldLayout.BindingRequests.Any(x => x.Projections.Any(p => p.Document == documentId)) ||
                    !oldLayout.Documents.Single(x => x.Definition.Id == documentId).Definition.Template.Equals(oldTemplate) ||
                    !newLayout.Documents.Single(x => x.Definition.Id == documentId).Definition.Template.Equals(newTemplate))
                    throw InvalidDocumentDelta();

                var componentKey = componentId.Value;
                var documentKey = documentId.Value;
                var from = ConfigurationJson.SerializeCanonical(oldTemplate).Json ?? throw InvalidDocumentDelta();
                var to = ConfigurationJson.SerializeCanonical(newTemplate).Json ?? throw InvalidDocumentDelta();
                if (from == to) throw InvalidDocumentDelta();
                result = new(componentKey, consumer.Key.Value, documentKey, ResourcesReadyCheckpointCodec.Hash(property),
                    ResourcesReadyCheckpointCodec.Hash(from), ResourcesReadyCheckpointCodec.Hash(to));
                var oldManifestDoc = ManifestDocument(before, componentKey, documentKey);
                oldManifestDoc["template"] = ManifestDocument(after, componentKey, documentKey)["template"]!.DeepClone();
                var oldLayoutDoc = LayoutDocument(before, componentKey, documentKey);
                oldLayoutDoc["template"] = LayoutDocument(after, componentKey, documentKey)["template"]!.DeepClone();
            }
        }
        if (Canonical(before) != Canonical(after)) throw InvalidDocumentDelta();
        return result;
    }

    internal static bool MatchesDocumentTarget(DurablePlanningInputs inputs, CorrectiveDocumentDelta delta) =>
        CorrectiveDocumentDelta.IsValid(delta) &&
        inputs.Providers.Declaration.Spec.Components.TryGetValue(ManifestLocalId.Create(delta.Component), out var component) &&
        component.Documents.TryGetValue(ManifestLocalId.Create(delta.Document), out var document) &&
        document is NormalizedStructuredDocument { Format: StructuredDocumentFormat.Json, Template: ConfigurationObject template } &&
        template.Members.Any(x => ResourcesReadyCheckpointCodec.Hash(x.Key) == delta.PropertyFingerprint && OrdinaryScalar(x.Value)) &&
        ConfigurationJson.SerializeCanonical(template).Json is { } json &&
        ResourcesReadyCheckpointCodec.Hash(json) == delta.TargetFingerprint;

    private static bool OrdinaryScalar(ConfigurationValue value) =>
        value is ConfigurationBoolean or ConfigurationString or ConfigurationNumber or ConfigurationNull;

    private static JsonNode ManifestDocument(JsonObject snapshot, string component, string document) =>
        snapshot["manifest"]!["spec"]!["components"]![component]!["documents"]![document]!;

    private static JsonNode LayoutDocument(JsonObject snapshot, string component, string document) =>
        snapshot["layouts"]!.AsArray().Single(x => (string?)x!["component"] == component)!["documents"]!.AsArray()
            .Single(x => (string?)x!["id"] == document)!;

    private static InvalidDataException InvalidDocumentDelta() => new("Unsupported corrective delta refused.");

    private static string Semantic(JsonObject root, bool correctiveSettings, bool ordinarySettings = false)
    {
        var manifest = root["manifest"]!;
        foreach (var component in manifest["spec"]!["components"]!.AsObject())
            if (component.Value?["workloads"] is JsonObject workloads)
                foreach (var workload in workloads)
                {
                    var properties = workload.Value!["properties"]!["members"]!.AsObject();
                    properties.Remove("image");
                    if (ordinarySettings)
                    {
                        properties.Remove("labels");
                        properties.Remove("env");
                        properties.Remove("ports");
                        properties.Remove("probes");
                    }
                    if ((correctiveSettings || ordinarySettings) && properties["overrides"]?["members"] is JsonObject overrides)
                    {
                        overrides.Remove("replicas");
                        overrides.Remove("minReadySeconds");
                        overrides.Remove("rolloutSeconds");
                        if (ordinarySettings)
                        {
                            overrides.Remove("strategy");
                            overrides.Remove("resources");
                        }
                        if (overrides.Count == 0) properties.Remove("overrides");
                    }
                }
        // Preserve renderer/formatter/default pins and expanded layouts: selected
        // implementation or effective configuration changes are meaningful inputs.
        return Canonical(root);
    }

    internal static string Canonical(JsonNode node)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) Write(node, writer);
        return Encoding.UTF8.GetString(stream.ToArray());
        static void Write(JsonNode? value, Utf8JsonWriter writer)
        {
            if (value is JsonObject obj)
            {
                writer.WriteStartObject();
                foreach (var item in obj.OrderBy(x => x.Key, StringComparer.Ordinal)) { writer.WritePropertyName(item.Key); Write(item.Value, writer); }
                writer.WriteEndObject();
            }
            else if (value is JsonArray array) { writer.WriteStartArray(); foreach (var item in array) Write(item, writer); writer.WriteEndArray(); }
            else if (value is null) writer.WriteNullValue();
            else value.WriteTo(writer);
        }
    }
}
