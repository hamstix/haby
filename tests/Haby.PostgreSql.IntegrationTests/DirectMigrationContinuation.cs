using Haby.Operator.Contracts;

namespace Haby.PostgreSql.IntegrationTests;

internal static class DirectMigrationContinuation
{
    internal static async Task<WorkloadSubmissionReply> RunAsync(WorkloadSubmissionReply first, GenerationRequest generation,
        ResourceStageCheckpointSummary checkpoint,
        Func<CancellationToken, Task<CommitReply>> inspect,
        Func<CancellationToken, Task<WorkloadSubmissionReply>> submit, CancellationToken token)
    {
        if (token.IsCancellationRequested || !generation.AdoptionManagerHandoff ||
            first is not { Outcome: "cancelled", Stage: "Deployment", Reason: "cancelled", RequiresInspection: true } ||
            checkpoint.InputFingerprint.Length == 0 || !MatchesFrozenProgress(first.Progress, generation, checkpoint.CheckpointId))
            return first;

        var persisted = await inspect(token);
        if (token.IsCancellationRequested || persisted.Status != CommitStatus.Found ||
            persisted.Progress is not { HasAppliedGeneration: false, ResourcesReady: { } resources } ||
            persisted.Progress.DeploymentId != generation.DeploymentId || persisted.Progress.Generation != generation.Generation ||
            persisted.Progress.DesiredGeneration != generation.Generation || resources.CheckpointId != checkpoint.CheckpointId ||
            resources.InputFingerprint != checkpoint.InputFingerprint ||
            !MatchesFrozenProgress(persisted.WorkloadSubmission, generation, checkpoint.CheckpointId) ||
            persisted.WorkloadSubmission.Members is not [var member] ||
            member is not { Component: "worker", Workload: "main", Documents: "prepared", Identity: "confirmed",
                Publication: "published", RuntimeAuthority: "available", Submission: "notAttempted", HasOperationId: false } ||
            token.IsCancellationRequested)
            return first;

        return await submit(token);
    }

    private static bool MatchesFrozenProgress(WorkloadSubmissionProgress? progress, GenerationRequest generation, string checkpoint) =>
        checkpoint.Length > 0 && progress is { Submission: "partial", HasAppliedGeneration: false, HasSubmittedId: false, Completed: 0, Total: 1 } &&
        progress.DeploymentId == generation.DeploymentId && progress.Generation == generation.Generation &&
        progress.DesiredGeneration == generation.Generation && progress.ResourcesReadyId == checkpoint;
}
