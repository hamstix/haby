using System.Data;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    private sealed class PostResponseConfirmation(ManifestCatalogDbContext catalog, IDbContextTransaction transaction,
        DurableOperationKey target, DurableOperationRow targetOperation)
    {
        private DurableAggregateCompletion.ConfirmationProviderInputs? inputs;
        internal DeploymentGenerationRow Source { get; private set; } = null!;
        internal ResourcesReadyCheckpoint Checkpoint { get; private set; } = null!;
        internal List<(Loaded Action, string Receipt)> Dependencies { get; } = [];
        internal DurableOperationRow? TargetState(DurableOperationKey key) => key == target ? targetOperation : null;

        internal async Task<DurableAggregateCompletion.ConfirmationProviderInputs> InputsAsync(ManifestCatalogDbContext db,
            DeploymentGenerationRow source, ResourcesReadyCheckpoint checkpoint, IProviderConfigurationCodec[] codecs, CancellationToken token)
        {
            if (!ReferenceEquals(db, catalog) || !ReferenceEquals(db.Database.CurrentTransaction, transaction) ||
                transaction.GetDbTransaction().IsolationLevel != IsolationLevel.RepeatableRead)
                throw new InvalidDataException("Post-response validation snapshot unavailable.");
            if (inputs is not null)
            {
                if (!SameConfirmationSource(Source, source) || Checkpoint.Id != checkpoint.Id)
                    throw new InvalidDataException("Post-response validation scope differs.");
                return inputs;
            }
            Source = source;
            Checkpoint = checkpoint;
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            foreach (var node in graph.Nodes.Where(node => node.Action.Admission.Mode == ResourceAcquisitionMode.Reference))
                if (!await PostgreSqlReuseVerificationScopes.HasCurrentReferenceAuthorityAsync(db, source, node, codecs, token))
                    throw new InvalidDataException("Post-response Reference authority is unavailable.");
            inputs = new(source.DeploymentId, source.Generation, source.EnvironmentRecordId, source.ApplicationRecordId, source.Fingerprint,
                await DurableAggregateCompletion.CaptureProviderValidationInputsAsync(db, source, source.Inputs(), token));
            return inputs;
        }
    }

    private sealed record PostResponseProof(Loaded Target, DeploymentGenerationRow Source, ResourcesReadyCheckpoint Checkpoint,
        IReadOnlyList<(Loaded Action, string Receipt)> Dependencies);

    private static bool IsDirectConfirmationRoster(WorkloadAdoptionMember member) =>
        member.Objects.SequenceEqual(new AdoptionObjectIntent[]
        {
            new("deployment", AdoptionObjectAction.Adopt),
            new("service", AdoptionObjectAction.Adopt),
            new("service-account", AdoptionObjectAction.Create)
        });

    private static bool IsDirectConfirmationTarget(Loaded dispatched) =>
        dispatched.Handler is IInternalReadinessHandler && dispatched.Handler is { AdoptionEffectRole: "target", UpdatesObject: false } &&
        dispatched.Context.Key.Generation.Value == 1 && dispatched.Context.Subject is ProviderInput.Workload workload &&
        dispatched.Context.Inputs.Acquisitions.WorkloadDependencies is { } adoption &&
        adoption.Members is [var member] && member.Component == workload.Component.Value && member.Workload == workload.Id.Value &&
        IsDirectConfirmationRoster(member) &&
        DeploymentExecutionScope.Current is { } execution && execution.DeploymentId == dispatched.Intent.DeploymentId &&
        execution.Generation == dispatched.Intent.Generation && PostgreSqlWorkloadSubmission.IsDeploymentLoad(execution);

    private async Task<PostResponseProof?> CapturePostResponseConfirmationAsync(DurableOperationKey key, Loaded dispatched,
        CancellationToken token)
    {
        // This read-only scope starts after the adapter response. Dispose it before
        // acquiring the fresh persistence transaction and its original lock order.
        await using var catalog = await contexts.CreateDbContextAsync(token);
        await using var transaction = await catalog.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var operation = await ReadActionStateAsync(catalog, key, token);
        // A concurrent observer can finish the already marked attempt before this
        // response. Keep its ordinary RC terminal path rather than add new gates.
        if (operation.State == nameof(DurableOperationState.Succeeded))
            return null;
        if (!SameDispatchedAttempt(operation, dispatched.Operation))
            throw new InvalidDataException("Stale action result.");
        var scope = new PostResponseConfirmation(catalog, transaction, key, operation);
        var target = await LoadAsync(catalog, key, token, adoptionAdmission: true, confirmation: scope);
        if (!SameConfirmationIntent(target.Intent, dispatched.Intent) ||
            scope.Dependencies.Count != 2 || scope.Dependencies.Select(value => value.Action.Intent.OperationId).Distinct(StringComparer.Ordinal).Count() != 2)
            throw new InvalidDataException("Post-response target or dependencies differ.");
        return new(target, scope.Source, scope.Checkpoint, scope.Dependencies.ToArray());
    }

    private async Task<Loaded> RefreshPostResponseConfirmationAsync(ManifestCatalogDbContext db, DurableOperationKey key,
        Loaded dispatched, PostResponseProof proof, CancellationToken token)
    {
        var target = await RefreshConfirmationActionAsync(db, proof.Target, token);
        if (target.Operation.State == nameof(DurableOperationState.Succeeded))
            return await LoadAsync(db, key, token);
        if (!SameDispatchedAttempt(target.Operation, dispatched.Operation))
            throw new InvalidDataException("Stale action result.");
        var source = await InternalGenerationAuthority.RequireStageAsync(db, proof.Source, token, joinFrozen: true);
        if (!SameConfirmationSource(proof.Source, source) ||
            await DurableAggregateCompletion.ReadAsync(db, source, token, internalResourceStage: true) is not { } checkpoint ||
            ResourcesReadyCheckpointCodec.Encode(checkpoint) != ResourcesReadyCheckpointCodec.Encode(proof.Checkpoint))
            throw new InvalidDataException("Post-response stage proof differs.");
        await RefuseUnboundHistoryAsync(db, source.DeploymentId, token);
        var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (original, receipt) in proof.Dependencies)
        {
            var dependency = await RefreshConfirmationActionAsync(db, original, token);
            if (dependency.Operation.State != nameof(DurableOperationState.Succeeded) ||
                dependency.Operation.CurrentAttemptId != original.Operation.CurrentAttemptId ||
                dependency.Operation.AttemptNumber != original.Operation.AttemptNumber)
                throw new InvalidDataException("Post-response dependency attempt differs.");
            var role = dependency.Handler.AdoptionEffectRole ?? dependency.Handler.AdoptionIdentityRole ?? throw new InvalidDataException("Post-response dependency role unavailable.");
            dependency = await RefreshBoundActionContextAsync(db, source, dependency,
                role == "service-account" ? receipts : null, token);
            if ((await TerminalAsync(db, dependency, token)).Receipt != receipt)
                throw new InvalidDataException("Post-response dependency receipt differs.");
            receipts.Add(role, receipt);
        }
        target = await RefreshBoundActionContextAsync(db, source, target, receipts, token);
        await RequireCurrentRuntimeAsync(db, target.Context, token);
        return target;
    }

    private static bool SameConfirmationSource(DeploymentGenerationRow original, DeploymentGenerationRow fresh) =>
        original.DeploymentId == fresh.DeploymentId && original.Generation == fresh.Generation && original.PlanId == fresh.PlanId &&
        original.Fingerprint == fresh.Fingerprint && original.GraphJson == fresh.GraphJson &&
        original.ConfigurationJson == fresh.ConfigurationJson && original.ProviderInputsJson == fresh.ProviderInputsJson &&
        original.EnvironmentRecordId == fresh.EnvironmentRecordId && original.ApplicationRecordId == fresh.ApplicationRecordId;

    private static bool SameDispatchedAttempt(DurableOperationRow current, DurableOperationRow dispatched) =>
        current.State == nameof(DurableOperationState.Dispatching) && current.CurrentAttemptId is not null &&
        current.CurrentAttemptId == dispatched.CurrentAttemptId && current.AttemptNumber == dispatched.AttemptNumber &&
        current.DispatchedAt == dispatched.DispatchedAt;

    private static async Task<Loaded> RefreshConfirmationActionAsync(ManifestCatalogDbContext db, Loaded original, CancellationToken token)
    {
        var intent = await db.ActionIntents.AsNoTracking().SingleOrDefaultAsync(value => value.DeploymentId == original.Intent.DeploymentId &&
            value.Generation == original.Intent.Generation && value.OperationId == original.Intent.OperationId, token);
        if (intent is null || !SameConfirmationIntent(intent, original.Intent))
            throw new InvalidDataException("Post-response action intent differs.");
        return original with { Intent = intent, Operation = await ReadActionStateAsync(db, original.Context.Key, token) };
    }

    private async Task<Loaded> RefreshBoundActionContextAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        Loaded action, IReadOnlyDictionary<string, string>? receipts, CancellationToken token, bool completedRead = false)
    {
        // Rebuild provider pins, administrative input and placement membership,
        // installation identity and configuration from the fresh persistence view.
        var context = await ContextAsync(db, source, action.Context.Key, Subject(action.Intent), action.Intent.ActionContract,
            action.Intent.Marker, action.Intent.ManagedIdentity, token, completedRead, joinFrozen: !completedRead, refreshedConfirmationReceipts: receipts);
        if (!ReferenceEquals(action.Handler, context.Handler) || context.Context.Subject is not ProviderInput.Workload workload ||
            (await ManagedAsync(db, source, workload, context.Context, context.Handler, false, token)).Id != action.Intent.ManagedIdentity)
            throw new InvalidDataException("Rebound action ownership differs.");
        if (context.Handler.RequiresPreparedConfiguration)
            await (configurationPreparation ?? throw new InvalidDataException("Configuration authority required.")).RequireCompleteAsync(db, source, token, completedRead);
        RequireActionContract(action.Intent, context.Context, context.Handler);
        return action with { Context = context.Context };
    }

    private static bool SameConfirmationIntent(DurableActionIntentRow left, DurableActionIntentRow right) =>
        (left.Actor, left.DeploymentId, left.Generation, left.OperationId, left.RequestId, left.Marker, left.ManagedIdentity,
            left.FormatVersion, left.SubjectKind, left.Component, left.LocalId, left.SubjectContract, left.ProviderId, left.ConfigurationRevision,
            left.ProviderKind, left.ConfigurationContract, left.Implementation, left.ActionContract, left.InputFormat, left.OutputContract,
            left.Payload, left.ObservationRecovery, left.CheckpointId, left.InputFingerprint, left.PlacementId, left.CreatedAt) ==
        (right.Actor, right.DeploymentId, right.Generation, right.OperationId, right.RequestId, right.Marker, right.ManagedIdentity,
            right.FormatVersion, right.SubjectKind, right.Component, right.LocalId, right.SubjectContract, right.ProviderId, right.ConfigurationRevision,
            right.ProviderKind, right.ConfigurationContract, right.Implementation, right.ActionContract, right.InputFormat, right.OutputContract,
            right.Payload, right.ObservationRecovery, right.CheckpointId, right.InputFingerprint, right.PlacementId, right.CreatedAt);
}
