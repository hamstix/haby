using System.Collections.Immutable;
using Haby.Domain;

namespace Haby.Application;

public sealed record FrozenParameterValue(ManifestLocalId Component, ManifestLocalId Parameter,
    ConfigurationValue Value, ApplicationParameterOrigin Origin);

/// <summary>Exact ordinary configuration inputs, independent of operator audit and future writes.</summary>
public sealed class ParameterPlanningSnapshot
{
    private ParameterPlanningSnapshot(EnvironmentId environment,
        ImmutableDictionary<ApplicationParameterKey, ConfigurationValue> dependencies,
        ImmutableArray<FrozenParameterValue> values)
    {
        Environment = environment;
        Dependencies = dependencies;
        Values = values;
    }

    public EnvironmentId Environment { get; }
    public IReadOnlyDictionary<ApplicationParameterKey, ConfigurationValue> Dependencies { get; }
    public IReadOnlyList<FrozenParameterValue> Values { get; }

    internal static (ParameterPlanningSnapshot? Snapshot, IReadOnlyList<ProfileExpansionDiagnostic> Diagnostics) Resolve(
        NormalizedApplicationManifest manifest, EnvironmentId environment,
        IReadOnlyDictionary<ApplicationParameterKey, ConfigurationValue> assignments)
    {
        var parameters = manifest.Spec.Parameters;
        var components = manifest.Spec.Components;
        var errors = new List<ProfileExpansionDiagnostic>();
        foreach (var (key, value) in assignments.OrderBy(x => x.Key.Component?.Value, StringComparer.Ordinal)
                     .ThenBy(x => x.Key.Parameter.Value, StringComparer.Ordinal))
        {
            if (key.Component is not null && !components.ContainsKey(key.Component) ||
                !parameters.TryGetValue(key.Parameter, out var definition) ||
                !ApplicationParameterResolver.AcceptsLiteral(definition, value))
                errors.Add(new("parameter.assignment.incompatible", key.Component?.Value ?? "", "", "", key.Parameter.Value));
        }
        if (errors.Count != 0 || parameters.Count == 0) return (null, errors);

        var application = assignments.Where(x => x.Key.Component is null)
            .ToImmutableDictionary(x => x.Key.Parameter, x => x.Value);
        var byComponent = assignments.Where(x => x.Key.Component is not null).ToLookup(x => x.Key.Component!);
        var dependencies = ImmutableDictionary.CreateBuilder<ApplicationParameterKey, ConfigurationValue>();
        var values = ImmutableArray.CreateBuilder<FrozenParameterValue>();
        foreach (var (component, content) in components.OrderBy(x => x.Key.Value, StringComparer.Ordinal))
        {
            var uses = content.Documents.OrderBy(x => x.Key.Value, StringComparer.Ordinal)
                .SelectMany(x => x.Value is NormalizedStructuredDocument document
                    ? document.ParameterProjections.Select(projection => (Document: x.Key, Projection: projection))
                    : [])
                .GroupBy(x => x.Projection.ParameterRef).ToArray();
            if (uses.Length == 0) continue;
            var local = byComponent[component].ToImmutableDictionary(x => x.Key.Parameter, x => x.Value);
            var resolved = ApplicationParameterResolver.Resolve(manifest, environment, component, application, local)
                .ToDictionary(value => value.Parameter);
            foreach (var use in uses.OrderBy(x => x.Key.Value, StringComparer.Ordinal))
            {
                if (resolved.GetValueOrDefault(use.Key)?.Effective is not { Value: { } value } layer)
                {
                    errors.AddRange(use.Select(x => new ProfileExpansionDiagnostic("parameter.value.required",
                        component.Value, x.Document.Value, x.Projection.Path.Value, use.Key.Value)));
                    continue;
                }

                values.Add(new(component, use.Key, value, layer.Origin));
                if (application.TryGetValue(use.Key, out var appValue)) dependencies[new(null, use.Key)] = appValue;
                if (local.TryGetValue(use.Key, out var localValue)) dependencies.Add(new(component, use.Key), localValue);
            }
        }
        return errors.Count == 0
            ? (new(environment, dependencies.ToImmutable(), values.ToImmutable()), errors)
            : (null, errors);
    }
}
