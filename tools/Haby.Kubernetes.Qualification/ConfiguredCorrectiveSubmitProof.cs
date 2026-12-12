using System.Data;
using Haby.Application;
using Haby.Kubernetes;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;

internal static class ConfiguredCorrectiveSubmitProof
{
    internal enum ReadState { Complete, Insufficient, Canceled, Unavailable }
    internal enum Evidence { Confirmed, Missing, Unconfirmed, Ambiguous, Unknown }
    internal readonly record struct Result(ReadState Read, Evidence Attempt, Evidence Checkpoint)
    {
        internal string Record => $"Q243 configured corrective-submit-proof {Read} {Attempt} {Checkpoint}";
    }

    private const string Subject = "Workload/api/main";
    private const string Stage = "WorkloadsSubmitted";
    private static readonly TimeSpan Cap = TimeSpan.FromSeconds(2);

    internal static async Task<Result> CaptureAsync(ConfiguredLifecycle lifetime, Func<CancellationToken, Task<Result>> read)
    {
        if (lifetime.Functional.Token.IsCancellationRequested)
            return new(ReadState.Canceled, Evidence.Unknown, Evidence.Unknown);
        // Keep this inside the existing functional window and leave room for unwind.
        if (lifetime.Functional.Remaining <= Cap + TimeSpan.FromSeconds(1))
            return new(ReadState.Insufficient, Evidence.Unknown, Evidence.Unknown);
        using var cap = new CancellationTokenSource(Cap, lifetime.Clock);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cap.Token, lifetime.Functional.Token);
        var started = lifetime.Clock.GetTimestamp();
        try
        {
            var result = await read(request.Token);
            return request.IsCancellationRequested || lifetime.Clock.GetElapsedTime(started) >= Cap ||
                lifetime.Functional.Remaining <= TimeSpan.FromSeconds(1)
                ? new(ReadState.Canceled, Evidence.Unknown, Evidence.Unknown) : result;
        }
        catch (OperationCanceledException) { return new(ReadState.Canceled, Evidence.Unknown, Evidence.Unknown); }
        catch (Exception) { return new(ReadState.Unavailable, Evidence.Unknown, Evidence.Unknown); }
    }

    internal static async Task<Result> ReadAsync(IDbContextFactory<ManifestCatalogDbContext> contexts, Guid deployment,
        long generation, Guid changeSet, Guid plan, Guid resourcesReady, string expectedUid, CancellationToken token)
    {
        await using var catalog = await contexts.CreateDbContextAsync(token);
        await using var snapshot = await catalog.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var source = await catalog.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(row =>
            row.DeploymentId == deployment && row.Generation == generation && row.ChangeSetId == changeSet &&
            row.PlanId == plan && row.InternalEffects, token);
        if (source is null) return new(ReadState.Unavailable, Evidence.Unknown, Evidence.Unknown);
        var checkpoints = await catalog.GenerationStageCheckpoints.AsNoTracking().Where(row =>
            row.DeploymentId == deployment && row.Generation == generation && row.Stage == Stage).Take(2).ToArrayAsync(token);
        var intents = await catalog.ActionIntents.AsNoTracking().Where(row =>
            row.DeploymentId == deployment && row.Generation == generation && row.SubjectKind == "Workload" &&
            row.Component == "api" && row.LocalId == "main").Take(2).ToArrayAsync(token);
        if (intents.Length == 0) return Evaluate(source.Fingerprint, Evidence.Missing, null, checkpoints);
        if (intents is not [var intent] || intent.ActionContract != InternalDeploymentAction.Update ||
            intent.CheckpointId != resourcesReady || intent.InputFingerprint != source.Fingerprint)
            return Evaluate(source.Fingerprint, Evidence.Ambiguous, null, checkpoints);

        var operation = await catalog.DurableOperations.AsNoTracking().SingleOrDefaultAsync(row =>
            row.DeploymentId == deployment && row.Generation == generation && row.OperationId == intent.OperationId, token);
        if (operation is null) return Evaluate(source.Fingerprint, Evidence.Ambiguous, null, checkpoints);
        if (operation.State != nameof(DurableOperationState.Succeeded))
            return Evaluate(source.Fingerprint, Evidence.Unconfirmed, null, checkpoints);

        var attempt = await catalog.DurableOperationAttempts.AsNoTracking().SingleOrDefaultAsync(row =>
            row.DeploymentId == deployment && row.Generation == generation && row.OperationId == intent.OperationId &&
            row.AttemptId == operation.CurrentAttemptId && row.AttemptNumber == operation.AttemptNumber, token);
        var output = await catalog.OperationOutputs.AsNoTracking().Where(row =>
            row.DeploymentId == deployment && row.Generation == generation && row.OperationId == intent.OperationId).Take(2).ToArrayAsync(token);
        var observations = await catalog.ActionObservations.AsNoTracking().Where(row =>
            row.DeploymentId == deployment && row.Generation == generation && row.OperationId == intent.OperationId && row.Confirmed)
            .Take(2).ToArrayAsync(token);
        RolloutOrigin? origin;
        try { origin = ConfirmedOrigin(intent, operation, attempt, output, observations, expectedUid); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or System.Text.Json.JsonException) { origin = null; }
        return Evaluate(source.Fingerprint, origin is null ? Evidence.Ambiguous : Evidence.Confirmed, origin, checkpoints);
    }

    internal static Result Evaluate(string inputFingerprint, Evidence attempt, RolloutOrigin? origin, GenerationStageCheckpointRow[] checkpoints)
    {
        if (checkpoints.Length == 0) return new(ReadState.Complete, attempt, Evidence.Missing);
        if (checkpoints is [var saved] && origin is not null && saved.Id != Guid.Empty && saved.FormatVersion == 1 &&
            saved.InputFingerprint == inputFingerprint && saved.EvidenceJson ==
                RolloutJson.Encode(new SubmittedProof(1, Stage, saved.DeploymentId, saved.Generation, inputFingerprint, [origin])) &&
            saved.EvidenceFingerprint == ResourcesReadyCheckpointCodec.Hash(saved.EvidenceJson))
            return new(ReadState.Complete, attempt, Evidence.Confirmed);
        return new(ReadState.Complete, attempt, Evidence.Ambiguous);
    }

    private static RolloutOrigin? ConfirmedOrigin(DurableActionIntentRow intent, DurableOperationRow operation, DurableOperationAttemptRow? attempt,
        OperationOutputRow[] outputs, DurableActionObservationRow[] observations, string expectedUid)
    {
        if (attempt is null || attempt.AttemptId == Guid.Empty || attempt.DispatchedAt is null || attempt.FinishedAt is null ||
            attempt.DispatchedAt != operation.DispatchedAt || outputs is not [var output] || output.Contract != intent.OutputContract ||
            output.Key != "receipt" || observations.Length > 1)
            return null;
        var observation = observations.SingleOrDefault();
        if (observation is null ? attempt.Outcome != nameof(DurableAttemptOutcome.Succeeded) :
            attempt.Outcome != nameof(DurableAttemptOutcome.Uncertain) || observation.AttemptId != attempt.AttemptId || observation.Receipt != output.Payload)
            return null;
        var payload = DeploymentIntents.Decode(intent.Payload);
        var receipt = DeploymentIntents.DecodeReceipt(output.Payload);
        if (!MatchesReceipt(intent, payload, receipt, expectedUid, observation is not null)) return null;
        return new(Subject, intent.ManagedIdentity, intent.OperationId, attempt.AttemptId, observation?.Id, intent.OutputContract,
            ResourcesReadyCheckpointCodec.Hash(output.Payload));
    }

    internal static bool MatchesReceipt(DurableActionIntentRow intent, DeploymentIntent payload, DeploymentReceipt receipt,
        string expectedUid, bool observed) =>
        payload.Owner == intent.DeploymentId && receipt.Owner == intent.DeploymentId &&
        payload.TargetGeneration == intent.Generation && receipt.TargetGeneration == intent.Generation &&
        payload.Operation == intent.Marker && receipt.Operation == intent.Marker &&
        payload.ManagedWorkload == intent.ManagedIdentity && receipt.ManagedWorkload == intent.ManagedIdentity &&
        payload.ExpectedUid == expectedUid && receipt.Uid == expectedUid &&
        payload.Component == intent.Component && payload.Workload == intent.LocalId &&
        receipt.Source == (observed ? ConfirmationSource.Observation : ConfirmationSource.Response) &&
        receipt.Binding == payload.Binding && receipt.Namespace == payload.Namespace && receipt.Name == payload.Name &&
        DeploymentIntents.Encode(payload with { Target = receipt.Projection }) == intent.Payload;
}
