using Haby.Domain;

namespace Haby.Application;

public sealed record ConsumedConfigurationOutput(ConfigurationRenderPin Pin, ExternalOperationOutput Output)
{
    internal ApplicationExportSource? Export { get; init; }
}
public sealed record ComposedConfigurationDocument(ConfigurationValue Tree, IReadOnlyList<ConsumedConfigurationOutput> Outputs);

/// <summary>The common one-document seam. Receives only frozen inputs and confirmed containing-generation outputs.</summary>
public sealed class ComposeConfigurationDocument(ConfigurationRenderingCatalog rendering,
    ConfigurationFormatterCatalog formatters, IConfigurationOutputEvidence evidence,
    IEnumerable<IConfigurationResolutionBinding>? resolutionBindings = null)
{
    internal bool RequiresSharedUseValidation(ConfigurationRenderPin pin) =>
        pin.ProducerAction.Admission.Mode == ResourceAcquisitionMode.Reference || pin.SharedApplicationDeliverySlot is not null;

    internal ConfigurationResolutionPlan ResolutionPlan(ConfigurationDeliveryArtifact artifact, CancellationToken token) =>
        ConfigurationResolutionPlan.Build(artifact, rendering, resolutionBindings ?? [], token);

    public async ValueTask<ComposedConfigurationDocument?> ExecuteAsync(ConfigurationPlanningSnapshot frozen,
        ConfigurationDocumentTarget target, EnvironmentRecordId environment, CancellationToken token)
    {
        var layout = frozen.Layouts.SingleOrDefault(x => x.Component == target.Component);
        var document = layout?.Documents.SingleOrDefault(x => x.Definition.Id == target.Document)?.Definition;
        if (layout is null || document is null || document.Format != StructuredDocumentFormat.Json ||
            !Static(document.Template)) return null;
        var projections = new List<ConfigurationProjection>();
        if (frozen.Manifest.Spec.Components[target.Component].Documents.TryGetValue(target.Document, out var declared) &&
            declared is NormalizedStructuredDocument { ParameterProjections.Count: > 0 } parameterDocument)
        {
            if (frozen.Parameters is not { } parameterInputs) return null;
            var parameters = parameterInputs.Values.Where(x => x.Component == target.Component)
                .ToDictionary(x => x.Parameter, x => x.Value);
            foreach (var projection in parameterDocument.ParameterProjections)
            {
                if (!parameters.TryGetValue(projection.ParameterRef, out var value)) return null;
                projections.Add(new(projection.Path.Value, new(value), projection.ParameterRef));
            }
        }
        var outputs = new List<ConsumedConfigurationOutput>();
        ConfigurationDocumentCodec.ValidateTree(document.Template);
        foreach (var contribution in layout.Contributions.Where(x => x.Contribution.Document == target.Document))
        {
            if (!Static(contribution.Contribution.Value)) return null;
            ConfigurationDocumentCodec.ValidateTree(contribution.Contribution.Value);
            var projected = ProfileSecretInsertion.Apply(contribution.Contribution.Value,
                contribution.Contribution.SecretProjections, frozen.FrozenSecrets, contribution.Contribution.Path);
            projections.Add(new(contribution.Contribution.Path, new(projected), contribution.Origin.Source));
        }
        for (var i = 0; i < layout.BindingRequests.Count; i++)
        {
            var request = layout.BindingRequests[i];
            var targets = request.Projections.Where(x => x.Document == target.Document).ToArray();
            if (targets.Length == 0) continue;
            var pin = frozen.RenderPins.Single(x => x.Component == target.Component && x.Request == i);
            if (!rendering.Supports(pin) || !Static(pin.Options)) return null;
            var export = frozen.ExportFor(request.Binding.Target);
            if (export is not null && export.Delivery.Environment != environment) return null;
            var key = export?.Producer ?? new(target.Deployment, target.Generation, pin.Producer);
            var owner = new ManagedResourceKey(environment, export?.Revision.ApplicationRecordId ?? frozen.Revision.ApplicationRecordId, pin.ResourceLocalId);
            var output = await evidence.ReadAsync(key, owner, pin.ProducerAction, pin.OutputContract, pin.OutputKey, token);
            if (output is null || export is not null && !export.Matches(output)) return null;
            var connection = export is null ? frozen.ConnectionFor(pin.ResourceLocalId) : null;
            var effective = export is not null ? export.Apply(output) : connection is null ? output : connection.Apply(output);
            if (effective is null || rendering.Render(pin, effective) is not { } fragment ||
                export is not null && fragment.Value is not ConfigurationDeferredValue) return null;
            ConfigurationDocumentCodec.ValidateTree(fragment.Value);
            outputs.Add(new(pin, output) { Export = export });
            foreach (var projection in targets) projections.Add(new(projection.Path, fragment, request.BindingId));
        }
        // Bound aggregate work before the composer copies intermediate immutable objects.
        if (projections.Sum(x => (long)x.Path.Length) > ConfigurationDocumentCodec.MaxBytes) throw new ConfigurationDocumentLimitException();
        if (projections.Any(x => x.Path.Count(c => c == '/') > ConfigurationDocumentCodec.MaxContainers)) throw new ConfigurationDocumentLimitException();
        ConfigurationDocumentCodec.ValidateTrees(projections.Select(x => x.Fragment.Value).Prepend(document.Template));
        var composed = new ConfigurationComposer(formatters).Compose(document.Template, projections);
        if (composed.Document is not { } tree) return null;
        ConfigurationDocumentCodec.ValidateTree(tree);
        _ = ConfigurationJson.Preview(tree);
        return new(tree, outputs);
    }
    private static bool Static(ConfigurationValue value) => value switch
    {
        ConfigurationString s => !s.Value.Contains("{{", StringComparison.Ordinal) && !s.Value.Contains("{%", StringComparison.Ordinal),
        ConfigurationArray a => a.Items.All(Static),
        ConfigurationObject o => o.Members.Values.All(Static),
        ConfigurationSecretReference or ConfigurationDeferredValue or ConfigurationProjectedSecret => false,
        _ => true
    };
}
