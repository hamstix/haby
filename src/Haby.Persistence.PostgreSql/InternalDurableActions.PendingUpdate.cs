using System.Security.Cryptography;
using System.Text;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    // A routing result only. It never grants permission to dispatch.
    internal sealed record PendingUpdateRoute(DurableOperationKey Key, Guid ExecutionId, string Actor, DurableActionIntentRow Intent)
    {
        internal static async Task<PendingUpdateRoute?> ReadAsync(ManifestCatalogDbContext db, DurableOperationKey key,
            Guid executionId, string actor, CancellationToken token)
        {
            var deployment = Guid.Parse(key.DeploymentId.ToString());
            var generation = key.Generation.Value;
            var exact = await (
                from intent in db.ActionIntents.AsNoTracking()
                join operation in db.DurableOperations.AsNoTracking()
                    on new { intent.DeploymentId, intent.Generation, intent.OperationId }
                    equals new { operation.DeploymentId, operation.Generation, operation.OperationId }
                join source in db.DeploymentGenerations.AsNoTracking()
                    on new { intent.DeploymentId, intent.Generation } equals new { source.DeploymentId, source.Generation }
                join owner in db.ApplicationDeployments.AsNoTracking() on intent.DeploymentId equals owner.Id
                join execution in db.DeploymentExecutions.AsNoTracking()
                    on new { intent.DeploymentId, intent.Generation } equals new { execution.DeploymentId, execution.Generation }
                where intent.DeploymentId == deployment && intent.Generation == generation && intent.OperationId == key.OperationId.Value &&
                    intent.SubjectKind == "Workload" && intent.Actor == actor && owner.DesiredGeneration == generation &&
                    execution.Id == executionId && execution.Actor == actor && execution.ReleasedAt == null &&
                    source.InternalEffects && intent.InputFingerprint == source.Fingerprint &&
                    operation.State == nameof(DurableOperationState.Pending) && operation.CurrentAttemptId == null &&
                    operation.AttemptNumber == 0 && operation.DispatchedAt == null && operation.FinalizedAt == null &&
                    operation.ReasonCode == null &&
                    !db.DurableOperationAttempts.Any(attempt => attempt.DeploymentId == deployment &&
                        attempt.Generation == generation && attempt.OperationId == intent.OperationId) &&
                    db.GenerationStageCheckpoints.Any(checkpoint => checkpoint.Id == intent.CheckpointId &&
                        checkpoint.DeploymentId == deployment && checkpoint.Generation == generation &&
                        checkpoint.Stage == ResourcesReadyCheckpoint.Stage && checkpoint.FormatVersion == ResourcesReadyCheckpoint.FormatVersion &&
                        checkpoint.InputFingerprint == source.Fingerprint)
                select new { Intent = intent, source.GraphJson }).SingleOrDefaultAsync(token);
            if (exact is null || DurableOperationGraphCodec.Decode(exact.GraphJson) is not
                { WorkloadUpdate: not null, Correction: null, Acquisitions.WorkloadAdoption: null })
                return null;
            var action = exact.Intent;
            var request = "submit-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("v1|" + action.Component + "|" + action.LocalId)));
            return action.RequestId == request && action.OperationId == "effect-" + request &&
                action.FormatVersion == 1 && action.Marker != Guid.Empty && action.ManagedIdentity != Guid.Empty &&
                action.Payload.Length is > 0 and <= 1_048_576 && Encoding.UTF8.GetByteCount(action.Payload) <= 1_048_576
                ? new(key, executionId, actor, action) : null;
        }

        internal async Task<bool> IsCurrentAsync(ManifestCatalogDbContext db, CancellationToken token) =>
            await ReadAsync(db, Key, ExecutionId, Actor, token) is { } current && Matches(current.Intent);

        internal bool Matches(DurableActionIntentRow exact) =>
            exact.DeploymentId == Intent.DeploymentId && exact.Generation == Intent.Generation && exact.OperationId == Intent.OperationId &&
            exact.RequestId == Intent.RequestId && exact.Marker == Intent.Marker && exact.ManagedIdentity == Intent.ManagedIdentity &&
            exact.FormatVersion == Intent.FormatVersion && exact.SubjectKind == Intent.SubjectKind && exact.Component == Intent.Component &&
            exact.LocalId == Intent.LocalId && exact.SubjectContract == Intent.SubjectContract && exact.ProviderId == Intent.ProviderId &&
            exact.ConfigurationRevision == Intent.ConfigurationRevision && exact.ProviderKind == Intent.ProviderKind &&
            exact.ConfigurationContract == Intent.ConfigurationContract && exact.Implementation == Intent.Implementation &&
            exact.ActionContract == Intent.ActionContract && exact.InputFormat == Intent.InputFormat && exact.OutputContract == Intent.OutputContract &&
            exact.Payload == Intent.Payload && exact.ObservationRecovery == Intent.ObservationRecovery &&
            exact.CheckpointId == Intent.CheckpointId && exact.InputFingerprint == Intent.InputFingerprint &&
            exact.PlacementId == Intent.PlacementId && exact.Actor == Intent.Actor && exact.CreatedAt == Intent.CreatedAt;
    }

    private async Task<PendingUpdateRoute?> RoutePendingUpdateAsync(DurableOperationKey key, string? actor, CancellationToken token)
    {
        if (actor is null || DeploymentExecutionScope.Current is not { } execution ||
            execution.DeploymentId != Guid.Parse(key.DeploymentId.ToString()) || execution.Generation != key.Generation.Value)
            return null;
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actor);
        await using var db = await contexts.CreateDbContextAsync(token);
        return await PendingUpdateRoute.ReadAsync(db, key, execution.Id, actor, token);
    }
}
