using System.Collections.Immutable;
using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Application;

public sealed class ApplicationParameterAdministration(IEnvironmentCatalog environments, IManifestRevisionQuery revisions,
    IApplicationParameterAssignmentStore assignments, TimeProvider clock)
{
    public async ValueTask<ApplicationParameterReadResult> InspectAsync(EnvironmentId environment, ApplicationId application,
        ApplicationVersion version, ManifestLocalId? component, ManifestLocalId? parameter, CancellationToken token)
    {
        var scope = await environments.GetAsync(environment, token);
        if (scope is null) return new(ApplicationParameterStatus.EnvironmentNotFound);
        var revision = await revisions.FindVersionAsync(application, version, token);
        if (revision is null) return new(ApplicationParameterStatus.RevisionNotFound);
        var current = await assignments.FindAsync(scope.RecordId, revision.Reference.ApplicationRecordId, token);
        var values = current?.Values ?? ImmutableDictionary<ApplicationParameterKey, ConfigurationValue>.Empty;
        var declared = revision.Declaration.Spec.Components;
        var components = declared.Keys.Concat(values.Keys.Select(key => key.Component).OfType<ManifestLocalId>())
            .Distinct().OrderBy(key => key.Value, StringComparer.Ordinal).ToImmutableArray();
        if (component is not null && !components.Contains(component)) return new(ApplicationParameterStatus.ComponentNotFound);
        var applicationValues = At(null);
        var componentValues = component is not null ? At(component) : ImmutableDictionary<ManifestLocalId, ConfigurationValue>.Empty;
        var resolved = ApplicationParameterResolver.Resolve(revision.Declaration, environment, component, applicationValues, componentValues);
        if (parameter is not null)
        {
            var match = resolved.SingleOrDefault(item => item.Parameter == parameter);
            if (match is null) return new(ApplicationParameterStatus.ParameterNotFound);
            resolved = [match];
        }
        return new(ApplicationParameterStatus.Found, revision.Reference, resolved, components, current?.Token, current?.Audit);

        ImmutableDictionary<ManifestLocalId, ConfigurationValue> At(ManifestLocalId? target) =>
            values.Where(entry => entry.Key.Component == target).ToImmutableDictionary(entry => entry.Key.Parameter, entry => entry.Value);
    }

    public async ValueTask<ApplicationParameterWriteResult> ChangeAsync(EnvironmentId environment, ApplicationId application,
        ApplicationVersion version, ApplicationParameterMutation mutation, AssignmentPrecondition precondition, string actor,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(precondition);
        ArgumentNullException.ThrowIfNull(mutation);
        if (string.IsNullOrEmpty(actor) || actor.Length > 256 || actor.Any(char.IsControl))
            throw new ArgumentException("Invalid operator identity.", nameof(actor));
        var scope = await environments.GetAsync(environment, token);
        if (scope is null) return new(ApplicationParameterStatus.EnvironmentNotFound);
        var revision = await revisions.FindVersionAsync(application, version, token);
        if (revision is null) return new(ApplicationParameterStatus.RevisionNotFound);
        if (mutation is ApplicationParameterMutation.Apply apply)
        {
            var spec = revision.Declaration.Spec;
            foreach (var (key, value) in apply.Values)
            {
                token.ThrowIfCancellationRequested();
                if (key.Component is { } component && !spec.Components.ContainsKey(component))
                    return new(ApplicationParameterStatus.ComponentNotFound);
                if (!spec.Parameters.TryGetValue(key.Parameter, out var definition))
                    return new(ApplicationParameterStatus.ParameterNotFound);
                if (!ApplicationParameterResolver.AcceptsLiteral(definition, value))
                    return new(ApplicationParameterStatus.InvalidValue);
            }
        }

        // Reset addresses the exact stored key, even when the current imported declaration omits its definition or Component.
        return await assignments.ChangeAsync(scope.RecordId, revision.Reference.ApplicationRecordId, mutation, precondition,
            new(actor, clock.GetUtcNow(), revision.Reference), token);
    }
}
