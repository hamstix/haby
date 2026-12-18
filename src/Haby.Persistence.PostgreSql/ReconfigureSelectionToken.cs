using System.Globalization;
using System.Text;
using Haby.Application;
using Haby.Domain;

namespace Haby.Persistence.PostgreSql;

// Only immutable identities and selection tokens enter the expectation. No configuration or secret values.
internal static class ReconfigureSelectionToken
{
    internal sealed record Provider(string Subject, string Alias, string Instance, long Revision, string Implementation,
        string? Naming, Guid? Placement);

    internal static string Subject(ProviderInput input) => input switch
    {
        ProviderInput.Resource resource => "Resource/" + resource.Id.Value,
        ProviderInput.Workload workload => "Workload/" + workload.Component.Value + "/" + workload.Id.Value,
        _ => throw new InvalidDataException("Invalid reconfigure subject.")
    };

    internal static Provider From(ExactProviderResolution pin) => new(Subject(pin.Input), pin.Alias.Value, pin.Instance.ToString(),
        pin.Configuration.Value, pin.Implementation.Value, pin.Input is ProviderInput.Resource ? pin.ResourceNaming().SelectionToken : null,
        pin.Placement is { } placement ? InternalPlacementInput.Decode(placement).Id : null);

    internal static string Compute(EnvironmentRecordId environment, ApplicationDeploymentId deployment, long applied,
        ConfigurationPlanningSnapshot configuration, IEnumerable<Provider> providers, AssignmentToken? parameters)
    {
        var canonical = new StringBuilder();
        Add("haby-reconfigure-selection/v1");
        Add(environment.ToString()); Add(deployment.ToString()); Add(Number(applied));
        Add(configuration.Revision.ApplicationRecordId.ToString()); Add(Number(configuration.Revision.RevisionNumber.Value));
        foreach (var pin in providers.OrderBy(pin => pin.Subject, StringComparer.Ordinal))
        {
            Add("provider"); Add(pin.Subject); Add(pin.Alias); Add(pin.Instance); Add(Number(pin.Revision)); Add(pin.Implementation);
            Add(pin.Naming); Add(pin.Placement?.ToString("D"));
        }
        foreach (var scope in configuration.Scopes)
        {
            Add("scope"); Add(scope.Token?.ToString());
        }
        Add("parameter"); Add(parameters?.ToString());
        foreach (var pair in configuration.FrozenSecrets.OrderBy(pair => pair.Key.Name, StringComparer.Ordinal).ThenBy(pair => pair.Key.Version))
        {
            Add("secret"); Add(pair.Key.Name); Add(Number(pair.Key.Version)); Add(pair.Value.SecretId.ToString()); Add(pair.Value.SecretVersionId.ToString());
        }
        foreach (var pin in configuration.RenderPins.OrderBy(pin => pin.Component.Value, StringComparer.Ordinal).ThenBy(pin => pin.Request))
        {
            Add("renderer"); Add(pin.Component.Value); Add(Number(pin.Request)); Add(pin.Renderer.Value); Add(pin.RendererImplementation.Value);
            Add(pin.Formatter?.Value); Add(pin.FormatterImplementation?.Value);
        }
        return ResourcesReadyCheckpointCodec.Hash(canonical.ToString());

        void Add(string? value)
        {
            if (value is null) { canonical.Append("-1:"); return; }
            canonical.Append(Number(value.Length)).Append(':').Append(value);
        }
        static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    }

    internal static bool MatchesOwners(ConfigurationPlanningSnapshot configuration, IReadOnlyList<ReconfigureOwner> expected)
    {
        var actual = configuration.Exports.Select(export => new ReconfigureOwner(export.Owner, export.Producer.DeploymentId,
            export.AppliedGeneration.Value, false)).Distinct().ToArray();
        return actual.Length == expected.Count && actual.ToHashSet().SetEquals(expected);
    }
}
