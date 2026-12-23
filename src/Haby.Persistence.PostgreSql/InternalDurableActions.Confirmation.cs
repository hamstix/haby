using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    private static bool IsDirectConfirmationRoster(WorkloadAdoptionMember member) =>
        member.Objects.SequenceEqual(new AdoptionObjectIntent[]
        {
            new("deployment", AdoptionObjectAction.Adopt),
            new("service", AdoptionObjectAction.Adopt),
            new("service-account", AdoptionObjectAction.Create)
        });

    private static bool SameConfirmationSource(DeploymentGenerationRow original, DeploymentGenerationRow fresh) =>
        original.DeploymentId == fresh.DeploymentId && original.Generation == fresh.Generation && original.PlanId == fresh.PlanId &&
        original.Fingerprint == fresh.Fingerprint && original.GraphJson == fresh.GraphJson &&
        original.ConfigurationJson == fresh.ConfigurationJson && original.ProviderInputsJson == fresh.ProviderInputsJson &&
        original.EnvironmentRecordId == fresh.EnvironmentRecordId && original.ApplicationRecordId == fresh.ApplicationRecordId;

    private static bool SameDispatchedAttempt(DurableOperationRow current, DurableOperationRow dispatched) =>
        current.State == nameof(DurableOperationState.Dispatching) && current.CurrentAttemptId is not null &&
        current.CurrentAttemptId == dispatched.CurrentAttemptId && current.AttemptNumber == dispatched.AttemptNumber &&
        current.DispatchedAt == dispatched.DispatchedAt;

    private async Task<Loaded> RefreshBoundActionContextAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        Loaded action, IReadOnlyDictionary<string, string>? receipts, CancellationToken token, bool completedRead = false)
    {
        // Rebuild provider pins, administrative input and placement membership,
        // installation identity and configuration from the fresh persistence view.
        var context = await ContextAsync(db, source, action.Context.Key, Subject(action.Intent), action.Intent.ActionContract,
            action.Intent.Marker, action.Intent.ManagedIdentity, token, completedRead, joinFrozen: !completedRead, refreshedConfirmationReceipts: receipts, actionMember: action.Intent.ActionMember);
        if (!ReferenceEquals(action.Handler, context.Handler) || context.Context.Subject is not ProviderInput.Workload workload ||
            (await ManagedAsync(db, source, workload, context.Context, context.Handler, false, token)).Id != action.Intent.ManagedIdentity)
            throw new InvalidDataException("Rebound action ownership differs.");
        if (context.Handler.RequiresPreparedConfiguration && context.Configuration is null)
            await (configurationPreparation ?? throw new InvalidDataException("Configuration authority required.")).RequireCompleteAsync(db, source, token, completedRead);
        RequireActionContract(action.Intent, context.Context, context.Handler);
        return action with { Context = context.Context };
    }

    private static bool SameConfirmationIntent(DurableActionIntentRow left, DurableActionIntentRow right) =>
        (left.Actor, left.DeploymentId, left.Generation, left.OperationId, left.RequestId, left.Marker, left.ManagedIdentity,
            left.FormatVersion, left.SubjectKind, left.Component, left.LocalId, left.SubjectContract, left.ProviderId, left.ConfigurationRevision,
            left.ProviderKind, left.ConfigurationContract, left.Implementation, left.ActionContract, left.ActionMember, left.InputFormat, left.OutputContract,
            left.Payload, left.ObservationRecovery, left.CheckpointId, left.InputFingerprint, left.PlacementId, left.CreatedAt) ==
        (right.Actor, right.DeploymentId, right.Generation, right.OperationId, right.RequestId, right.Marker, right.ManagedIdentity,
            right.FormatVersion, right.SubjectKind, right.Component, right.LocalId, right.SubjectContract, right.ProviderId, right.ConfigurationRevision,
            right.ProviderKind, right.ConfigurationContract, right.Implementation, right.ActionContract, right.ActionMember, right.InputFormat, right.OutputContract,
            right.Payload, right.ObservationRecovery, right.CheckpointId, right.InputFingerprint, right.PlacementId, right.CreatedAt);
}
