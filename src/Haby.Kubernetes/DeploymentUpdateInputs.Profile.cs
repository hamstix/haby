using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes.Contracts;

namespace Haby.Kubernetes;

internal static partial class WorkloadUpdateInputs
{
    private static CorrectiveDocumentDelta CaptureProfileDocumentDelta(DurablePlanningInputs previous, DurablePlanningInputs target)
    {
        var before = previous.Configuration!;
        var after = target.Configuration!;
        if (previous.Revision != target.Revision || !before.Manifest.Equals(after.Manifest) ||
            !previous.Providers.Declaration.Equals(target.Providers.Declaration) || before.Scopes.Count != after.Scopes.Count)
            throw InvalidDocumentDelta();

        var changes = before.Scopes.Zip(after.Scopes).Where(x => !SameScope(x.First, x.Second)).ToArray();
        if (changes is not [(var prior, var next)] || prior.Target is not ProfileAssignmentTarget.Component component ||
            next.Target != component || prior.Token is null || next.Token is null || prior.Token == next.Token ||
            prior.Declaration.Decisions.Count != next.Declaration.Decisions.Count)
            throw InvalidDocumentDelta();

        var decisions = prior.Declaration.Decisions.Zip(next.Declaration.Decisions).Where(x => x.First != x.Second).ToArray();
        if (decisions is not [(ProfileDecision.Use oldUse, ProfileDecision.Use newUse)] ||
            oldUse.ProfileId != newUse.ProfileId || oldUse.Reference == newUse.Reference ||
            before.Scopes.SelectMany(x => x.Declaration.Decisions).Count(x => x.ProfileId == oldUse.ProfileId) != 1 ||
            after.Scopes.SelectMany(x => x.Declaration.Decisions).Count(x => x.ProfileId == newUse.ProfileId) != 1)
            throw InvalidDocumentDelta();

        var original = before.Profiles.SingleOrDefault(x => x.Reference == oldUse.Reference);
        var revised = after.Profiles.SingleOrDefault(x => x.Reference == newUse.Reference);
        if (original is null || revised is null ||
            !before.Profiles.Where(x => x.Reference != oldUse.Reference).SequenceEqual(after.Profiles.Where(x => x.Reference != newUse.Reference)) ||
            original.Documents.Count != 0 || revised.Documents.Count != 0 || original.Rules.Count != 0 || revised.Rules.Count != 0 ||
            original.Contributions.ToArray() is not [var oldValue] || revised.Contributions.ToArray() is not [var newValue] ||
            oldValue.Id != newValue.Id || oldValue.Document != newValue.Document || oldValue.Path != newValue.Path ||
            oldValue.SecretProjections.Count != 0 || newValue.SecretProjections.Count != 0 ||
            !OrdinaryScalar(oldValue.Value) || !OrdinaryScalar(newValue.Value) || oldValue.Value.Equals(newValue.Value))
            throw InvalidDocumentDelta();

        // Restrict this slice to plain top-level members without escaped pointer syntax.
        var path = oldValue.Path;
        if (path.Length < 2 || path[0] != '/' || path[1..].Any(x => !char.IsAsciiLetterOrDigit(x) && x is not '_' and not '-'))
            throw InvalidDocumentDelta();
        var property = path[1..];
        var declaration = before.Manifest.Spec.Components[component.ComponentRef];
        if (!declaration.Documents.TryGetValue(oldValue.Document, out var document) ||
            document is not NormalizedStructuredDocument { Format: StructuredDocumentFormat.Json, Template: ConfigurationObject template } ||
            template.Members.ContainsKey(property))
            throw InvalidDocumentDelta();
        var consumers = declaration.Workloads.Where(x => KubernetesContract.Decode(x.Value).Documents.Contains(oldValue.Document)).ToArray();
        if (consumers is not [var consumer] ||
            !ExactProfileScalarLayout(before, component.ComponentRef, oldUse.Reference, oldValue, template) ||
            !ExactProfileScalarLayout(after, component.ComponentRef, newUse.Reference, newValue, template))
            throw InvalidDocumentDelta();

        // Recreate the complete target from original immutable inputs plus the two validated substitutions.
        var reconstructed = ConfigurationPlanningSnapshot.PrepareCore(before.Revision, before.Manifest,
            before.Scopes.Select(x => x.Target == component ? next : x),
            before.Profiles.Select(x => x.Reference == oldUse.Reference ? revised : x),
            frozenPins: before.RenderPins, frozenSecrets: before.FrozenSecrets, exports: before.Exports).Snapshot;
        if (reconstructed is null || !reconstructed.Equals(after)) throw InvalidDocumentDelta();

        return new(component.ComponentRef.Value, consumer.Key.Value, oldValue.Document.Value, ResourcesReadyCheckpointCodec.Hash(property),
            ScalarDocumentFingerprint(template, property, oldValue.Value), ScalarDocumentFingerprint(template, property, newValue.Value),
            new(oldUse.ProfileId.Value, oldUse.Reference.Revision, newUse.Reference.Revision,
                AssignmentFingerprint(prior), AssignmentFingerprint(next)));
    }

    private static bool SameScope(ConfigurationPlanningScope before, ConfigurationPlanningScope after) =>
        before.Target == after.Target && before.Token == after.Token &&
        before.Declaration.Decisions.SequenceEqual(after.Declaration.Decisions);

    private static string AssignmentFingerprint(ConfigurationPlanningScope scope) =>
        ResourcesReadyCheckpointCodec.Hash(scope.Token + "\n" + AssignmentSnapshotCodec.Encode(scope.Declaration));

    private static string ScalarDocumentFingerprint(ConfigurationObject template, string property, ConfigurationValue value) =>
        ResourcesReadyCheckpointCodec.Hash(ConfigurationJson.SerializeCanonical(
            new ConfigurationObject(template.Members.Append(new(property, value)))).Json ?? throw InvalidDocumentDelta());

    private static bool ExactProfileScalarLayout(ConfigurationPlanningSnapshot snapshot, ManifestLocalId component,
        ProfileRevisionRef revision, ProfileStaticContribution expected, ConfigurationObject template)
    {
        var layout = snapshot.Layouts.Single(x => x.Component == component);
        return layout.Documents.Single(x => x.Definition.Id == expected.Document).Definition.Template.Equals(template) &&
            layout.Contributions.Where(x => x.Contribution.Document == expected.Document).ToArray() is [var contribution] &&
            contribution.Origin.Profile == revision && contribution.Origin.Source == expected.Id && contribution.Contribution.Equals(expected) &&
            !layout.BindingRequests.Any(x => x.Projections.Any(p => p.Document == expected.Document));
    }
}
