using System.Collections.Immutable;
using Haby.Domain;

namespace Haby.Application;

public sealed record ApplicationParameterKey(ManifestLocalId? Component, ManifestLocalId Parameter);
public sealed record ApplicationParameterAssignmentState(
    IReadOnlyDictionary<ApplicationParameterKey, ConfigurationValue> Values, AssignmentToken Token, AssignmentAudit Audit);

public abstract record ApplicationParameterMutation
{
    private ApplicationParameterMutation() { }
    public sealed record Apply(IReadOnlyDictionary<ApplicationParameterKey, ConfigurationValue> Values) : ApplicationParameterMutation;
    public sealed record Reset(ApplicationParameterKey Key) : ApplicationParameterMutation;

    public ImmutableDictionary<ApplicationParameterKey, ConfigurationValue> ApplyTo(
        IReadOnlyDictionary<ApplicationParameterKey, ConfigurationValue> current)
    {
        var values = current.ToImmutableDictionary();
        return this switch
        {
            Apply change => values.SetItems(change.Values),
            Reset change => values.Remove(change.Key),
            _ => throw new InvalidOperationException("Unknown parameter mutation.")
        };
    }
}

public enum ApplicationParameterStatus
{
    Found, Created, Updated, Unchanged, Conflict, InvalidRequest, InvalidValue, InputTooLarge,
    EnvironmentNotFound, RevisionNotFound, ComponentNotFound, ParameterNotFound
}

public sealed record ApplicationParameterWriteResult(ApplicationParameterStatus Status, AssignmentToken? Token = null, AssignmentAudit? Audit = null);
public sealed record ApplicationParameterReadResult(ApplicationParameterStatus Status, ManifestRevisionRef? Revision = null,
    IReadOnlyList<ResolvedApplicationParameter>? Parameters = null, IReadOnlyList<ManifestLocalId>? Components = null,
    AssignmentToken? Token = null, AssignmentAudit? Audit = null);

public interface IApplicationParameterAssignmentStore
{
    ValueTask<ApplicationParameterAssignmentState?> FindAsync(EnvironmentRecordId environment, ApplicationRecordId application,
        CancellationToken token);
    ValueTask<ApplicationParameterWriteResult> ChangeAsync(EnvironmentRecordId environment, ApplicationRecordId application,
        ApplicationParameterMutation mutation, AssignmentPrecondition precondition, AssignmentAudit audit, CancellationToken token);
}
