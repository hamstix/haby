using Grpc.Core;
using Haby.Operator.Contracts;

namespace Haby.PostgreSql.IntegrationTests;

internal static class DirectMigrationObservation
{
    internal static bool HasSubmittedHint(WorkloadSubmissionReply reply) =>
        reply is { Outcome: "cancelled", Stage: "Deployment", Reason: "cancelled", RequiresInspection: true,
            Progress: { Submission: "submitted", HasSubmittedId: true } } && reply.Progress.SubmittedId.Length > 0;

    internal static async Task<string?> ObserveAsync(WorkloadSubmissionReply reply, GenerationRequest generation,
        ResourceStageCheckpointSummary checkpoint, Func<CancellationToken, Task<CommitReply>> inspect, CancellationToken token)
    {
        if (token.IsCancellationRequested || !generation.AdoptionManagerHandoff || !HasSubmittedHint(reply) ||
            checkpoint.CheckpointId.Length == 0 || checkpoint.InputFingerprint.Length == 0 ||
            !Matches(reply.Progress, generation, checkpoint))
            return null;

        CommitReply persisted;
        try { persisted = await inspect(token); }
        catch (RpcException) { return null; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        if (token.IsCancellationRequested || persisted.Status != CommitStatus.Found ||
            persisted.Progress is not { HasAppliedGeneration: false, ResourcesReady: { } resources } ||
            persisted.Progress.DeploymentId != generation.DeploymentId || persisted.Progress.Generation != generation.Generation ||
            persisted.Progress.DesiredGeneration != generation.Generation || resources.CheckpointId != checkpoint.CheckpointId ||
            resources.InputFingerprint != checkpoint.InputFingerprint ||
            !Matches(persisted.WorkloadSubmission, generation, checkpoint) ||
            persisted.WorkloadSubmission.SubmittedId != reply.Progress.SubmittedId ||
            persisted.WorkloadSubmission.Members is not [var member] ||
            member is not { Component: "worker", Workload: "main", Documents: "prepared", Identity: "confirmed",
                Publication: "published", RuntimeAuthority: "available", Submission: "confirmed", HasOperationId: true } ||
            member.OperationId.Length == 0)
            return null;

        return persisted.WorkloadSubmission.SubmittedId;
    }

    private static bool Matches(WorkloadSubmissionProgress? progress, GenerationRequest generation, ResourceStageCheckpointSummary checkpoint) =>
        progress is { Submission: "submitted", HasAppliedGeneration: false, HasSubmittedId: true, Completed: 1, Total: 1 } &&
        progress.DeploymentId == generation.DeploymentId && progress.Generation == generation.Generation &&
        progress.DesiredGeneration == generation.Generation && progress.ResourcesReadyId == checkpoint.CheckpointId;
}
