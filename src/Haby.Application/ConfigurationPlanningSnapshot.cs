using System.Collections.Immutable;
using Haby.Domain;

namespace Haby.Application;

/// <summary>Absence is an exact input, distinct from a persisted empty local decision set.</summary>
public sealed record ConfigurationPlanningScope(ProfileAssignmentTarget Target, AssignmentToken? Token,
    ConfigurationProfileAssignment Declaration);

/// <summary>Frozen structural layouts and exact renderer readiness; grants no secret resolution or delivery permission.</summary>
public sealed class ConfigurationPlanningSnapshot : IEquatable<ConfigurationPlanningSnapshot>
{
    private ConfigurationPlanningSnapshot(ManifestRevisionRef revision, NormalizedApplicationManifest manifest,
        IReadOnlyList<ConfigurationPlanningScope> scopes, IReadOnlyList<ConfigurationProfileRevision> profiles,
        IReadOnlyList<EffectiveComponentLayout> layouts, IReadOnlyList<ConfigurationRenderPin> pins,
        IReadOnlyDictionary<ProfileNamedSecretRef, SecretRef> secrets, ParameterPlanningSnapshot? parameters, IReadOnlyList<ApplicationExportSource> exports)
    {
        Revision = revision; Manifest = manifest; Scopes = scopes; Profiles = profiles; Layouts = layouts; RenderPins = pins; FrozenSecrets = secrets; Parameters = parameters; Exports = exports;
    }

    public IReadOnlyList<ConfigurationRenderPin> RenderPins { get; }
    public IReadOnlyDictionary<ProfileNamedSecretRef, SecretRef> FrozenSecrets { get; }
    public ParameterPlanningSnapshot? Parameters { get; }
    internal IReadOnlyList<ApplicationExportSource> Exports { get; }
    internal IReadOnlyList<FrozenResourceConnection> Connections { get; private init; } = [];

    internal ConfigurationPlanningSnapshot WithConnections(IEnumerable<FrozenResourceConnection> connections)
    {
        var exact = connections.OrderBy(item => item.Resource.Value, StringComparer.Ordinal).ToImmutableArray();
        if (exact.Any(item => !Manifest.Spec.Resources.ContainsKey(item.Resource)) || exact.Select(item => item.Resource).Distinct().Count() != exact.Length)
            throw new InvalidDataException("Invalid frozen Resource connection inventory.");
        return exact.SequenceEqual(Connections) ? this :
            new(Revision, Manifest, Scopes, Profiles, Layouts, RenderPins, FrozenSecrets, Parameters, Exports) { Connections = exact };
    }

    internal FrozenResourceConnection? ConnectionFor(ManifestLocalId resource) => Connections.SingleOrDefault(item => item.Resource == resource);

    internal ApplicationExportSource? ExportFor(NormalizedBindingTarget target) => target is NormalizedApplicationExportTarget export
        ? Exports.Single(source => source.Matches(export)) : null;
    internal IEnumerable<SharedCredentialScope> SelectedExportDelivery()
    {
        foreach (var pin in RenderPins)
        {
            var request = Layouts.Single(layout => layout.Component == pin.Component).BindingRequests[pin.Request];
            if (ExportFor(request.Binding.Target) is not { } export) continue;
            foreach (var scope in export.Delivery.Scopes.Where(scope => pin.SharedApplicationDeliverySlots.Contains(scope.Slot, StringComparer.Ordinal)))
                yield return scope;
        }
    }
    public ManifestRevisionRef Revision { get; }
    public NormalizedApplicationManifest Manifest { get; }
    public IReadOnlyList<ConfigurationPlanningScope> Scopes { get; }
    public IReadOnlyList<ConfigurationProfileRevision> Profiles { get; }
    public IReadOnlyList<EffectiveComponentLayout> Layouts { get; }

    public static IReadOnlyList<ProfileAssignmentTarget> Targets(NormalizedApplicationManifest manifest) =>
        new ProfileAssignmentTarget[] { new ProfileAssignmentTarget.Environment(), new ProfileAssignmentTarget.Application(manifest.ApplicationId) }
            .Concat(manifest.Spec.Components.Keys.OrderBy(x => x.Value, StringComparer.Ordinal)
                .Select(x => new ProfileAssignmentTarget.Component(manifest.ApplicationId, x))).ToImmutableArray();

    public static (ConfigurationPlanningSnapshot? Snapshot, ProfileExpansionResult Expansion) Prepare(
        ManifestRevisionRef revision, NormalizedApplicationManifest manifest,
        IEnumerable<ConfigurationPlanningScope> scopes, IEnumerable<ConfigurationProfileRevision> profiles,
        ConfigurationRenderingCatalog? rendering = null, IReadOnlyList<DurableOperationNode>? producers = null) => PrepareCore(revision, manifest, scopes, profiles, rendering, producers: producers);

    internal static (ConfigurationPlanningSnapshot? Snapshot, ProfileExpansionResult Expansion) PrepareCore(
        ManifestRevisionRef revision, NormalizedApplicationManifest manifest,
        IEnumerable<ConfigurationPlanningScope> scopes, IEnumerable<ConfigurationProfileRevision> profiles,
        ConfigurationRenderingCatalog? rendering = null, IReadOnlyList<ConfigurationRenderPin>? frozenPins = null, IReadOnlyList<DurableOperationNode>? producers = null,
        IReadOnlyDictionary<ProfileNamedSecretRef, SecretRef>? frozenSecrets = null, ParameterPlanningSnapshot? parameters = null,
        IReadOnlyList<ApplicationExportSource>? exports = null,
        Func<ManifestLocalId, ApplicationExportSource?, PreparedProviderConfiguration?>? provider = null)
    {
        var (resolved, expansion) = Resolve(revision, manifest, scopes, profiles, frozenSecrets, parameters, exports);
        return resolved is null ? (null, expansion) : Bind(resolved, rendering, frozenPins, producers, provider: provider);
    }

    internal sealed record Resolved(ManifestRevisionRef Revision, NormalizedApplicationManifest Manifest,
        ImmutableArray<ConfigurationPlanningScope> Scopes, ImmutableArray<ConfigurationProfileRevision> Profiles,
        ProfileExpansionResult Expansion, IReadOnlyDictionary<ProfileNamedSecretRef, SecretRef> Secrets,
        ParameterPlanningSnapshot? Parameters, ImmutableArray<ApplicationExportSource> Exports);

    internal static (Resolved? Inputs, ProfileExpansionResult Expansion) Resolve(
        ManifestRevisionRef revision, NormalizedApplicationManifest manifest,
        IEnumerable<ConfigurationPlanningScope> scopes, IEnumerable<ConfigurationProfileRevision> profiles,
        IReadOnlyDictionary<ProfileNamedSecretRef, SecretRef>? frozenSecrets, ParameterPlanningSnapshot? parameters,
        IReadOnlyList<ApplicationExportSource>? exports)
    {
        if ((parameters is null) != (manifest.Spec.Parameters.Count == 0))
            throw new InvalidDataException("Configuration parameter inputs are unavailable.");
        var exportTargets = ApplicationExportSource.Targets(manifest).ToArray();
        var sources = (exports ?? []).OrderBy(x => x.Owner.Value, StringComparer.Ordinal).ThenBy(x => x.Export.Value, StringComparer.Ordinal)
            .ThenBy(x => x.Contract.Value, StringComparer.Ordinal).ToImmutableArray();
        if (sources.Length != exportTargets.Length || exportTargets.Any(target => sources.Count(source => source.Matches(target)) != 1) ||
            sources.Any(source => source.Owner == manifest.ApplicationId))
            throw new InvalidDataException("Configuration export inputs are unavailable.");
        var targets = Targets(manifest);
        var local = scopes.ToImmutableArray();
        if (local.Length != targets.Count || local.Select(x => x.Target).Distinct().Count() != targets.Count ||
            local.Any(x => !targets.Contains(x.Target) || x.Declaration.Target != x.Target ||
                x.Token is null && x.Declaration.Decisions.Count != 0))
            throw new InvalidDataException("Configuration scope inputs are inconsistent.");
        local = targets.Select(t => local.Single(x => x.Target == t)).ToImmutableArray();
        var content = profiles.OrderBy(x => x.Reference.ProfileId.Value, StringComparer.Ordinal).ThenBy(x => x.Reference.Revision).ToImmutableArray();
        var required = local.SelectMany(x => x.Declaration.Decisions).OfType<ProfileDecision.Use>().Select(x => x.Reference).Distinct().ToArray();
        if (content.Select(x => x.Reference).Distinct().Count() != content.Length ||
            content.Length != required.Length || required.Any(x => !content.Any(p => p.Reference == x)))
            throw new InvalidDataException("Configuration Profile inputs are unavailable.");
        var result = new ConfigurationProfileExpander(new(content)).Expand(local[0].Declaration.Decisions,
            local[1].Declaration.Decisions, local.Skip(2).Select(x =>
            {
                var target = (ProfileAssignmentTarget.Component)x.Target;
                return new ProfileComponentInput(target.ComponentRef, manifest.Spec.Components[target.ComponentRef], x.Declaration.Decisions);
            }), frozenSecrets, sources);
        if (!result.IsSuccess) return (null, result);
        var needed = result.Layouts!.SelectMany(x => x.Contributions).SelectMany(x => x.Contribution.SecretProjections)
            .Select(x => x.SecretRef).Distinct();
        return (new(revision, manifest, local, content, result,
            needed.ToImmutableDictionary(x => x, x => frozenSecrets![x]), parameters, sources), result);
    }

    internal static (ConfigurationPlanningSnapshot? Snapshot, ProfileExpansionResult Expansion) Bind(
        Resolved inputs, ConfigurationRenderingCatalog? rendering, IReadOnlyList<ConfigurationRenderPin>? frozenPins,
        IReadOnlyList<DurableOperationNode>? producers,
        IReadOnlyDictionary<ProfileBindingRenderRequest, ConfigurationRenderingCatalog.PreparedOptions>? options = null,
        Func<ManifestLocalId, ApplicationExportSource?, PreparedProviderConfiguration?>? provider = null)
    {
        var result = inputs.Expansion;
        var pins = new List<ConfigurationRenderPin>();
        var errors = new List<ProfileExpansionDiagnostic>();
        foreach (var layout in result.Layouts!)
            for (var i = 0; i < layout.BindingRequests.Count; i++)
            {
                var request = layout.BindingRequests[i];
                var export = request.Binding.Target is NormalizedApplicationExportTarget target
                    ? inputs.Exports.Single(source => source.Matches(target)) : null;
                if (frozenPins is not null)
                {
                    var pin = frozenPins.SingleOrDefault(x => x.Component == layout.Component && x.Request == i)
                        ?? throw new InvalidDataException();
                    ConfigurationRenderPinCodec.ValidateFrozen(pin, request, inputs.Manifest.Spec, export);
                    pins.Add(pin);
                }
                else
                {
                    var resolved = (rendering ?? ConfigurationRenderingCatalog.Empty).Prepare(layout.Component, i, request, inputs.Manifest.Spec, producers ?? [], export, options?.GetValueOrDefault(request), provider);
                    if (resolved.Pin is { } pin) pins.Add(pin);
                    else errors.Add(new(resolved.Error!, layout.Component.Value, "", "", request.BindingId.Value));
                }
            }
        if (frozenPins is not null && frozenPins.Count != pins.Count) throw new InvalidDataException();
        if (errors.Count != 0) return (null, new([], errors));
        return (new(inputs.Revision, inputs.Manifest, inputs.Scopes, inputs.Profiles, result.Layouts!,
            pins.ToImmutableArray(), inputs.Secrets, inputs.Parameters, inputs.Exports), result);
    }

    // Compare the frozen inputs that produce a recipient's documents. Assignment
    // and option origins are audit pins and do not by themselves change delivery.
    internal bool SameDocuments(ConfigurationPlanningSnapshot other, ManifestLocalId component,
        IReadOnlyList<ManifestLocalId> documents, ConfigurationRenderingCatalog? rendering = null,
        Func<ConfigurationRenderPin, ApplicationExportSource?, ExternalOperationOutput?>? originalOutput = null)
    {
        if (documents.Count == 0) return true;
        var before = Layouts.Single(layout => layout.Component == component);
        var after = other.Layouts.Single(layout => layout.Component == component);
        var selected = documents.ToHashSet();
        if (!before.Documents.Select(x => x.Definition).Where(x => selected.Contains(x.Id))
            .SequenceEqual(after.Documents.Select(x => x.Definition).Where(x => selected.Contains(x.Id))))
            return false;

        var oldStatic = before.Contributions.Select(x => x.Contribution).Where(x => selected.Contains(x.Document)).ToArray();
        var newStatic = after.Contributions.Select(x => x.Contribution).Where(x => selected.Contains(x.Document)).ToArray();
        if (oldStatic.Length != newStatic.Length || oldStatic.Zip(newStatic).Any(pair =>
            pair.First.Document != pair.Second.Document || pair.First.Path != pair.Second.Path ||
            !pair.First.Value.Equals(pair.Second.Value) ||
            !pair.First.SecretProjections.Select(projection => (projection.Path, projection.Format, FrozenSecrets[projection.SecretRef]))
                .SequenceEqual(pair.Second.SecretProjections.Select(projection => (projection.Path, projection.Format, other.FrozenSecrets[projection.SecretRef])))))
            return false;

        var manifest = Manifest.Spec.Components[component];
        var parameters = manifest.Documents.Where(pair => selected.Contains(pair.Key)).Select(pair => pair.Value)
            .OfType<NormalizedStructuredDocument>().SelectMany(document => document.ParameterProjections)
            .Select(projection => projection.ParameterRef).ToHashSet();
        if (!(Parameters?.Values ?? []).Where(x => x.Component == component && parameters.Contains(x.Parameter))
            .Select(x => (x.Parameter, x.Value)).SequenceEqual((other.Parameters?.Values ?? [])
                .Where(x => x.Component == component && parameters.Contains(x.Parameter)).Select(x => (x.Parameter, x.Value))))
            return false;

        var oldRenders = Renders(this, before).ToArray();
        var newRenders = Renders(other, after).ToArray();
        return oldRenders.Length == newRenders.Length && oldRenders.Zip(newRenders).All(pair => SameRender(pair.First, pair.Second));

        bool SameRender((ManifestLocalId Binding, ConfigurationRenderPin Pin, ProfileProjection[] Projections, ApplicationExportSource? Export) left,
            (ManifestLocalId Binding, ConfigurationRenderPin Pin, ProfileProjection[] Projections, ApplicationExportSource? Export) right)
        {
            var a = left.Pin;
            var b = right.Pin;
            if (left.Binding != right.Binding || !left.Projections.SequenceEqual(right.Projections) ||
                (a with { Defaults = b.Defaults, Options = b.Options, SharedApplicationDeliverySlots = [], SharedDeliveryFacts = null }) !=
                (b with { SharedApplicationDeliverySlots = [], SharedDeliveryFacts = null }) ||
                !a.SharedApplicationDeliverySlots.SequenceEqual(b.SharedApplicationDeliverySlots)) return false;
            var beforeConnection = ConnectionFor(a.ResourceLocalId);
            var afterConnection = other.ConnectionFor(b.ResourceLocalId);
            if (left.Export is { } source)
            {
                if (right.Export is not { } target || !source.SameProducer(target)) return false;
                if (a.Options.Equals(b.Options) && Equals(a.SharedDeliveryFacts, b.SharedDeliveryFacts) && source.SameConnection(target)) return true;
            }
            else
            {
                if (right.Export is not null) return false;
                if (a.Options.Equals(b.Options) && Equals(a.SharedDeliveryFacts, b.SharedDeliveryFacts) && beforeConnection == afterConnection) return true;
            }
            if (rendering is null || originalOutput?.Invoke(a, left.Export) is not { } original) return false;
            var beforeOutput = left.Export is { } prior ? prior.Apply(original) : beforeConnection is null ? original : beforeConnection.Apply(original);
            var afterOutput = right.Export is { } next ? next.Apply(original) : afterConnection is null ? original : afterConnection.Apply(original);
            if (beforeOutput is null || afterOutput is null || rendering.Render(a, beforeOutput) is not { } beforeFragment ||
                rendering.Render(b, afterOutput) is not { } afterFragment) return false;
            return beforeFragment.Value.Equals(afterFragment.Value);
        }

        IEnumerable<(ManifestLocalId Binding, ConfigurationRenderPin Pin, ProfileProjection[] Projections, ApplicationExportSource? Export)>
            Renders(ConfigurationPlanningSnapshot snapshot, EffectiveComponentLayout layout)
        {
            foreach (var (request, index) in layout.BindingRequests.Select((value, index) => (value, index)))
            {
                var projections = request.Projections.Where(x => selected.Contains(x.Document)).ToArray();
                if (projections.Length == 0) continue;
                var pin = snapshot.RenderPins.Single(x => x.Component == component && x.Request == index);
                yield return (request.BindingId, pin with { Request = 0, OptionOrigins = ImmutableDictionary<string, ProfileOptionScope>.Empty },
                    projections, snapshot.ExportFor(request.Binding.Target));
            }
        }
    }

    public bool Equals(ConfigurationPlanningSnapshot? other) => other is not null &&
        ConfigurationPlanningSnapshotCodec.Encode(this) == ConfigurationPlanningSnapshotCodec.Encode(other);
    public override bool Equals(object? obj) => obj is ConfigurationPlanningSnapshot other && Equals(other);
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(ConfigurationPlanningSnapshotCodec.Encode(this));
}
