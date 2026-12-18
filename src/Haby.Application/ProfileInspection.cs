using Haby.Domain;

namespace Haby.Application;

public sealed record ProfileInspectionEdit(ProfileId Profile, ManifestLocalId? Component, ProfileDecision? Decision);
public enum ProfileInspectionStatus { Found, NoBaseline, VariantNotFound, ComponentNotFound }
public enum ProfileInspectionAction { Current, Refresh, Blocked, Unknown }
public sealed record ProfileInspectionSelection(ProfileId Profile, ProfileSelectionScope Scope, bool Winning,
    int? Revision, ProfileVariantName? Variant, bool Disabled);
public sealed record ProfileInspectionDiagnostic(string Code, string? Document);
public sealed record ProfileInspectionState(IReadOnlyList<ProfileInspectionSelection> Selections, IReadOnlyList<string> Documents,
    IReadOnlyList<ProfileInspectionDiagnostic> Diagnostics, IReadOnlyList<string> UnresolvedChecks);
public sealed record ProfileInspectionComponent(ManifestLocalId Component, ProfileInspectionState? Applied,
    ProfileInspectionState? Desired, ProfileInspectionState? Current, ProfileInspectionState? Proposed,
    IReadOnlyList<string> ChangedDocuments, IReadOnlyList<string> ProposedDocuments, ProfileInspectionAction? CurrentAction,
    ProfileInspectionAction? ProposedAction);
public sealed record ProfileInspectionResult(ProfileInspectionStatus Status, long? AppliedGeneration = null, long? DesiredGeneration = null,
    bool Pending = false, IReadOnlyList<ProfileInspectionComponent>? Components = null,
    long? AppliedRevision = null, long? DesiredRevision = null);

internal static class ProfileInspection
{
    private sealed record RenderedProjection(ManifestLocalId Binding, ConfigurationRendererId Renderer, string Path, ConfigurationObject? Options);
    private sealed record StaticProjection(string Path, ConfigurationValue Value, IReadOnlyList<ProfileSecretProjection> Secrets);
    private sealed record Document(ProfileDocument Definition, StaticProjection[] Contributions, RenderedProjection[] Rendered);
    private sealed record Component(ProfileInspectionState State, IReadOnlyDictionary<string, Document> Documents, bool HasWorkloads);

    internal static IReadOnlyList<ProfileInspectionComponent> Compare(ConfigurationPlanningSnapshot baseline,
        ConfigurationPlanningSnapshot? applied, ConfigurationPlanningSnapshot? desired,
        IReadOnlyList<ConfigurationPlanningScope> current, IReadOnlyList<ConfigurationPlanningScope>? proposed,
        IReadOnlyList<ConfigurationProfileRevision> profiles, ConfigurationRenderingCatalog rendering)
    {
        var catalog = new ConfigurationProfileCatalog(profiles);
        var expander = new ConfigurationProfileExpander(catalog);
        var actual = DescribeFrozen(applied);
        var accepted = ReferenceEquals(applied, desired) ? actual : DescribeFrozen(desired);
        var present = DescribeCurrent(Expand(current));
        var proposal = proposed is null ? null : DescribeCurrent(Expand(proposed));
        return [.. present.Keys.Union(accepted.Keys).OrderBy(id => id.Value, StringComparer.Ordinal).Select(component =>
        {
            var before = actual.GetValueOrDefault(component);
            var after = present.GetValueOrDefault(component);
            var next = proposal?.GetValueOrDefault(component);
            var changed = after is null ? [] : Changed(before, after);
            var edited = next is null ? [] : Changed(after, next);
            return new ProfileInspectionComponent(component, before?.State, accepted.GetValueOrDefault(component)?.State,
                after?.State, next?.State, changed, edited, after is null ? null : Action(before, after, changed),
                next is null ? null : Action(after, next, edited));
        })];

        Dictionary<ManifestLocalId, Component> DescribeFrozen(ConfigurationPlanningSnapshot? snapshot) =>
            snapshot is null ? [] : Describe(snapshot.Layouts, [], new(snapshot.Profiles), snapshot, rendering, frozen: true);

        Dictionary<ManifestLocalId, Component> DescribeCurrent(ProfileExpansionResult expansion) =>
            Describe(expansion.ExaminedLayouts, expansion.IsTruncated
                ? [.. expansion.Diagnostics, new("profile.diagnostics.truncated", "", "", "", "")]
                : expansion.Diagnostics, catalog, baseline, rendering, frozen: false);

        ProfileExpansionResult Expand(IReadOnlyList<ConfigurationPlanningScope> scopes) =>
            expander.Inspect(scopes[0].Declaration.Decisions, scopes[1].Declaration.Decisions,
                scopes.Skip(2).Select(scope =>
                {
                    var component = ((ProfileAssignmentTarget.Component)scope.Target).ComponentRef;
                    return new ProfileComponentInput(component, baseline.Manifest.Spec.Components[component], scope.Declaration.Decisions);
                }));
    }

    private static Dictionary<ManifestLocalId, Component> Describe(IEnumerable<EffectiveComponentLayout> layouts,
        IReadOnlyList<ProfileExpansionDiagnostic> expansion, ConfigurationProfileCatalog catalog,
        ConfigurationPlanningSnapshot baseline, ConfigurationRenderingCatalog rendering, bool frozen) =>
        layouts.ToDictionary(layout => layout.Component, layout =>
        {
            var diagnostics = expansion.Where(x => x.Component.Length == 0 || x.Component == layout.Component.Value)
                .Select(x => new ProfileInspectionDiagnostic(x.Code, x.Document.Length == 0 ? null : ManifestLocalId.Create(x.Document).Value)).ToList();
            var checks = new SortedSet<string>(StringComparer.Ordinal);
            var options = new Dictionary<ProfileBindingRenderRequest, ConfigurationObject?>();
            for (var index = 0; index < layout.BindingRequests.Count; index++)
            {
                var request = layout.BindingRequests[index];
                if (frozen)
                    options[request] = baseline.RenderPins.Single(pin => pin.Component == layout.Component && pin.Request == index).Options;
                else
                {
                    var (prepared, error) = rendering.PrepareOptions(request);
                    options[request] = prepared?.Options;
                    if (error is not null) diagnostics.AddRange(request.Projections.Select(p => new ProfileInspectionDiagnostic(error, p.Document.Value)));
                }
                checks.Add(request.Binding.Target is NormalizedApplicationExportTarget ? "export-authority" : "resource-output");
            }
            if (layout.Contributions.Any(x => x.Contribution.SecretProjections.Count != 0)) checks.Add("secret-authority");
            var component = baseline.Manifest.Spec.Components[layout.Component];
            if (component.Documents.Values.OfType<NormalizedStructuredDocument>()
                .Any(x => x.ParameterProjections.Count != 0)) checks.Add("parameter-inputs");
            if (component.Workloads.Count != 0) checks.Add("workload-document-use");
            var documents = layout.Documents.GroupBy(x => x.Definition.Id).ToDictionary(group => group.Key.Value,
                group =>
                {
                    var id = group.Key;
                    return new Document(group.First().Definition, [.. layout.Contributions.Where(x => x.Contribution.Document == id)
                        .Select(x => new StaticProjection(x.Contribution.Path, x.Contribution.Value, x.Contribution.SecretProjections))],
                        [.. layout.BindingRequests.SelectMany(x => x.Projections.Where(p => p.Document == id)
                            .Select(p => new RenderedProjection(x.BindingId, x.Renderer, p.Path, options[x])))]);
                }, StringComparer.Ordinal);
            var selections = Selections(layout, catalog);
            return new Component(new(selections, [.. documents.Keys.Order(StringComparer.Ordinal)],
                [.. diagnostics.Distinct().OrderBy(x => x.Code, StringComparer.Ordinal).ThenBy(x => x.Document, StringComparer.Ordinal)],
                [.. checks]), documents, component.Workloads.Count != 0);
        });

    internal static ProfileInspectionSelection[] Selections(EffectiveComponentLayout layout, ConfigurationProfileCatalog catalog) =>
        layout.ScopeDecisions.Select(x =>
        {
            var use = x.Decision as ProfileDecision.Use;
            return new ProfileInspectionSelection(x.Decision.ProfileId, x.Scope, layout.Decisions.Contains(x), use?.Reference.Revision,
                use?.Variant ?? (use is null ? null : catalog.Find(use.Reference)?.Variant), x.Decision is ProfileDecision.Disable);
        }).ToArray();

    private static string[] Changed(Component? before, Component after) => before is null ? [] :
        [.. before.Documents.Keys.Union(after.Documents.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Where(id => !before.Documents.TryGetValue(id, out var a) || !after.Documents.TryGetValue(id, out var b) ||
                a.Definition != b.Definition || !a.Rendered.SequenceEqual(b.Rendered) || !SameContributions(a.Contributions, b.Contributions))];

    private static bool SameContributions(StaticProjection[] before, StaticProjection[] after) =>
        before.Length == after.Length && before.Zip(after).All(pair => pair.First.Path == pair.Second.Path &&
            pair.First.Value.Equals(pair.Second.Value) && pair.First.Secrets.SequenceEqual(pair.Second.Secrets));

    private static ProfileInspectionAction Action(Component? before, Component after, string[] changed)
    {
        if (after.State.Diagnostics.Count > 0) return ProfileInspectionAction.Blocked;
        if (before is null || before.State.Diagnostics.Count > 0) return ProfileInspectionAction.Unknown;
        if (changed.Length > 0) return after.HasWorkloads ? ProfileInspectionAction.Unknown : ProfileInspectionAction.Refresh;
        if (after.State.UnresolvedChecks.Count > 0) return ProfileInspectionAction.Unknown;
        return before.State.Selections.Where(x => x.Winning).SequenceEqual(after.State.Selections.Where(x => x.Winning))
            ? ProfileInspectionAction.Current : ProfileInspectionAction.Refresh;
    }
}
