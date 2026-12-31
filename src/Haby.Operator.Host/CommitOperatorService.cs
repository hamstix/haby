using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
    public override async Task<CommitReply> CommitPlan(PlanRequest request, ServerCallContext context)
    {
        var token = context.CancellationToken;
        token.ThrowIfCancellationRequested();
        DeploymentPlanId plan;
        try { plan = DeploymentPlanId.Parse(request.PlanId); }
        catch (ArgumentException) { return CommitResult(CommitStatus.InvalidRequest); }
        var known = new PlanRequest { PlanId = request.PlanId };
        if (request.HasReplacementApproval) known.ReplacementApproval = request.ReplacementApproval;
        if (!request.Equals(known)) return CommitResult(CommitStatus.InvalidRequest);
        var result = await deploymentAdmission.CommitPlanAsync(plan, Actor, token,
            request.HasReplacementApproval ? request.ReplacementApproval : null);
        return result is DurableCommitResult.Committed committed
            ? await CommitSnapshotAsync(committed.Commit, CommitStatus.Committed, token)
            : result is DurableCommitResult.PlanStale stale
                ? new()
                {
                    Status = CommitStatus.PlanStale,
                    StaleReason = stale.Reason switch
                    {
                        PlanCommitStaleReason.DeploymentPreconditionChanged => CommitPlanStaleReason.DeploymentPreconditionChanged,
                        PlanCommitStaleReason.FrozenInputsChanged => CommitPlanStaleReason.FrozenInputsChanged,
                        _ => throw new InvalidOperationException("Unknown stale Plan reason.")
                    }
                }
                : result is DurableCommitResult.ExportInUse blocked
                    ? new() { Status = CommitStatus.ExportInUse, AffectedConsumers = { blocked.Consumers.Select(x => x.Value) } }
                    : CommitResult(CommitFailureStatus(result));
    }

    private static CommitStatus CommitFailureStatus(DurableCommitResult result) => result switch
    {
        DurableCommitResult.PlanNotFound => CommitStatus.PlanNotFound,
        DurableCommitResult.Expired => CommitStatus.Expired,
        DurableCommitResult.PlanStale => CommitStatus.PlanStale,
        DurableCommitResult.ExecutionInProgress => CommitStatus.ExecutionInProgress,
        DurableCommitResult.PlanInputUnavailable => CommitStatus.PlanInputUnavailable,
        DurableCommitResult.UnsupportedPrecondition => CommitStatus.UnsupportedPrecondition,
        DurableCommitResult.UnsupportedShape => CommitStatus.UnsupportedShape,
        _ => throw new InvalidOperationException("Unknown commit outcome.")
    };

    private async Task<CommitReply> CommitSnapshotAsync(DurablePlanCommit saved, CommitStatus status,
        CancellationToken cancellationToken)
    {
        // Project the exact accepted graph, never current aliases or a newly calculated Plan.
        var generation = await committer.FindGenerationAsync(saved.DeploymentId, saved.Generation, cancellationToken)
            ?? throw new InvalidOperationException("Committed desired generation was not found.");
        // A no-op Plan can reference a generation written by another Plan. Its
        // review must not describe the historical rollout as a new effect.
        var review = generation.Graph;
        if (saved.PlanId != generation.PlanId && generation.Inputs.Providers.Entries.Keys.Any(x => x is ProviderInput.Workload))
        {
            var alias = await deploymentAdmission.FindPlanAsync(saved.PlanId, cancellationToken);
            if (alias?.Id != saved.PlanId || alias.Graph.WorkloadUpdate?.Document is not { } update ||
                update.Deployment.ToString() != saved.DeploymentId.ToString() || update.TargetGeneration != saved.Generation.Value ||
                update.BaselineGeneration != saved.Generation.Value || update.Plan != Guid.Parse(generation.PlanId.ToString()) ||
                update.Fingerprint != DurableOperationGraphCodec.Fingerprint(generation.Inputs, generation.Graph))
                throw new InvalidDataException("Committed Workload Plan review unavailable.");
            review = alias.Graph;
        }
        return new CommitReply { Status = status, Commit = Summary(saved), DesiredGeneration = await GenerationSummaryAsync(generation, cancellationToken, review), WorkloadStage = await StageSummaryAsync(generation, cancellationToken) };
    }

    public override async Task<CommitReply> GetGeneration(GenerationRequest request, ServerCallContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        ApplicationDeploymentId id;
        DeploymentGeneration generation;
        try
        {
            id = ApplicationDeploymentId.Parse(request.DeploymentId);
            generation = DeploymentGeneration.Create(request.Generation);
        }
        catch (ArgumentException) { return CommitResult(CommitStatus.InvalidRequest); }
        var snapshot = await generationQuery.ReadGenerationAsync(id, generation, context.CancellationToken);
        if (snapshot is null) return CommitResult(CommitStatus.GenerationNotFound);
        var saved = snapshot.Desired;
        var submission = snapshot.Submission;
        return new CommitReply
        {
            Status = CommitStatus.Found,
            WorkloadSubmission = submission is null ? null : SubmissionSummary(submission),
            DesiredGeneration = await GenerationSummaryAsync(saved, context.CancellationToken),
            WorkloadStage = submission is not null && HasWorkloadStage(saved)
                ? StageSummary(submission.Submission, submission.AppliedGeneration) : null,
            Progress = await OperationCall(async () =>
            {
                var progress = await generationRunner.ProgressAsync(id, generation, context.CancellationToken);
                return progress is null ? null : Summary(progress);
            }, context)
        };
    }

    private static CommitReply CommitResult(CommitStatus status) => new() { Status = status };

    private static DurableCommitSummary Summary(DurablePlanCommit value) => new()
    {
        PlanId = value.PlanId.ToString(),
        DeploymentId = value.DeploymentId.ToString(),
        Generation = value.Generation.Value,
        CommittedAtUtc = Utc(value.CommittedAt),
        TechnicalActorId = value.ActorId
    };

    internal static bool HasWorkloadStage(DurableDesiredGeneration value) =>
        value.Inputs.Providers.Entries.Keys.Any(x => x is ProviderInput.Workload) ||
        value.Graph?.WorkloadUpdate?.Document is { } update && update.Deployment.ToString() == value.DeploymentId.ToString() &&
        update.TargetGeneration == value.Generation.Value && WorkloadUpdateDocument.EmptyAfterWithdrawal(update);

    private async Task<WorkloadAcceptanceStage?> StageSummaryAsync(DurableDesiredGeneration value, CancellationToken token)
    {
        var stage = HasWorkloadStage(value)
            ? await deploymentAdmission.ReadStageAsync(value.DeploymentId, value.Generation, token) : null;
        if (stage is null) return null;
        var submission = await workloadSubmission.ReadAsync(value.DeploymentId, value.Generation, token);
        return StageSummary(submission?.Submission ?? (stage.Submission switch
        {
            OperatorWorkloadSubmission.NotSubmitted => "notSubmitted",
            OperatorWorkloadSubmission.Unknown => "unknown",
            _ => throw new InvalidDataException("Unsupported submission summary.")
        }), stage.AppliedGeneration);
    }

    private static WorkloadAcceptanceStage StageSummary(string submission, long? appliedGeneration)
    {
        var result = new WorkloadAcceptanceStage { Submission = submission };
        if (appliedGeneration is { } applied) result.AppliedGeneration = applied;
        return result;
    }

    private async Task<DesiredGenerationSummary> GenerationSummaryAsync(DurableDesiredGeneration value, CancellationToken token,
        DurableOperationGraph? review = null)
    {
        var summary = new DesiredGenerationSummary
        {
            DeploymentId = value.DeploymentId.ToString(),
            Generation = value.Generation.Value,
            DesiredPresence = value.Presence.ToString(),
            PlanId = value.PlanId.ToString(),
            AcceptedAtUtc = Utc(value.AcceptedAt),
            TechnicalActorId = value.ActorId,
            EnvironmentRecordId = value.Inputs.Environment.ToString(),
            EnvironmentId = value.Inputs.EnvironmentKey.Value,
            Reference = Reference(value.Inputs.Revision),
        };
        summary.WorkloadDescription = await WorkloadSummaryAsync(value.Inputs, review ?? value.Graph, token);
        summary.ProviderInputs.AddRange(ProviderInputSummaries(value.Inputs));
        summary.Operations.AddRange(OperationSummaries(value.Graph));
        var names = descriptions.Targets(value.Inputs, value.Graph);
        foreach (var operation in summary.Operations)
            if (names.SingleOrDefault(n => n.Operation.Value == operation.OperationId) is { } name) operation.TargetName = name.Name;
        summary.ReusedResources.AddRange(value.Graph.ReusedResources.Select(x => new ReusedResourceSummary
        { ResourceId = x.Resource.Value, ManagementId = x.ManagementId.ToString(), SourceGeneration = x.SourceGeneration, Reintroduced = x.Reintroduced }));
        summary.RetainedResources.AddRange(value.Graph.RetainedResources.Select(x => new ReusedResourceSummary
        { ResourceId = x.Resource.Value, ManagementId = x.ManagementId.ToString(), SourceGeneration = x.SourceGeneration }));
        return summary;
    }
}
