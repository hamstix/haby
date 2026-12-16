using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
    public override async Task<GenerationExecutionReply> ExecuteGeneration(GenerationRequest request, ServerCallContext context)
    {
        ApplicationDeploymentId deployment;
        DeploymentGeneration generation;
        try
        {
            deployment = ApplicationDeploymentId.Parse(request.DeploymentId);
            generation = DeploymentGeneration.Create(request.Generation);
        }
        catch (ArgumentException) { return new() { Status = GenerationExecutionStatus.InvalidRequest }; }
        var admitted = await OperationCall(() => executionAdmission.AdmitAsync(deployment, generation, Actor, context.CancellationToken), context);
        if (admitted.Status == DeploymentExecutionAdmissionStatus.Conflict)
            return new() { Status = GenerationExecutionStatus.ExecutionInProgress };
        if (admitted.Status == DeploymentExecutionAdmissionStatus.Unavailable)
            return new() { Status = GenerationExecutionStatus.NotFound };
        using var scope = new DeploymentExecutionScope(deployment, generation, admitted.ExecutionId!.Value);
        if (admitted.Status == DeploymentExecutionAdmissionStatus.Existing)
        {
            var savedProgress = await OperationCall(() => admitted.Active
                ? generationRunner.ResumeAsync(deployment, generation, context.CancellationToken)
                : generationRunner.ProgressAsync(deployment, generation, context.CancellationToken), context);
            return new()
            {
                Status = GenerationExecutionStatus.AlreadyAdmitted,
                ExecutionId = admitted.ExecutionId!.Value.ToString(),
                Progress = savedProgress is null ? null : Summary(savedProgress)
            };
        }
        // The real runner owns the shared generation gate and calls the exact executor without reacquiring it.
        var result = await OperationCall(() => generationRunner.RunAsync(deployment, generation, context.CancellationToken), context);
        var reply = new GenerationExecutionReply
        {
            Status = result.Canceled ? GenerationExecutionStatus.Canceled : result.Progress is null
                ? GenerationExecutionStatus.NotFound : result.StopOutcome switch
                {
                    DurableExecutionOutcome.Blocked => GenerationExecutionStatus.Blocked,
                    DurableExecutionOutcome.Failed => GenerationExecutionStatus.Failed,
                    DurableExecutionOutcome.RetryableFailure => GenerationExecutionStatus.RetryableFailure,
                    DurableExecutionOutcome.NeedsAttention => GenerationExecutionStatus.NeedsAttention,
                    DurableExecutionOutcome.DispatchUncertain => GenerationExecutionStatus.DispatchUncertain,
                    DurableExecutionOutcome.InputUnavailable => GenerationExecutionStatus.InputUnavailable,
                    DurableExecutionOutcome.HandlerUnavailable => GenerationExecutionStatus.HandlerUnavailable,
                    DurableExecutionOutcome.OperationNotFound => GenerationExecutionStatus.NotFound,
                    null when (result.Progress.Total > 0 || result.Progress.Reused > 0 || result.Progress.ConfigurationOnly) && result.Progress.Completed == result.Progress.Total &&
                        result.Progress.ResourcesReady is not null &&
                        result.Progress.AppliedGeneration >= generation.Value => GenerationExecutionStatus.Succeeded,
                    null when result.Progress.DeferredWorkloadAdvance && result.Progress.ResourcesReady is not null &&
                        result.Progress.Completed == result.Progress.Total => GenerationExecutionStatus.ResourcesReady,
                    null => GenerationExecutionStatus.Blocked,
                    _ => throw new InvalidOperationException("Unknown generation outcome.")
                },
            ExecutionId = admitted.ExecutionId!.Value.ToString(),
            Progress = result.Progress is { } progress ? Summary(progress) : null
        };
        if (result.StoppedAt is { } stopped) reply.StoppedOperationId = stopped.Value;
        if (result.StopOutcome is { } outcome) reply.StopOutcome = ExecutionStatus(outcome);
        return reply;
    }

    private static GenerationProgress Summary(DurableGenerationProgress value)
    {
        var progress = new GenerationProgress
        {
            DeploymentId = value.DeploymentId.ToString(),
            Generation = value.Generation.Value,
            DesiredGeneration = value.DesiredGeneration,
            Completed = value.Completed,
            Total = value.Total,
            ReusedResources = value.Reused,
            RetainedResources = value.Retained,
            ReintroducedResources = value.Reintroduced,
            RequiresSeparateWorkloadAdvance = value.DeferredWorkloadAdvance,
            ConfigurationOnly = value.ConfigurationOnly
        };
        if (value.AppliedGeneration is { } applied) progress.AppliedGeneration = applied;
        if (value.SupersededByGeneration is { } superseded) progress.SupersededByGeneration = superseded;
        if (value.ResourcesReady is { } ready)
        {
            progress.ResourcesReady = new()
            {
                CheckpointId = ready.Id.ToString(),
                FormatVersion = ResourcesReadyCheckpoint.FormatVersion,
                InputFingerprint = ready.InputFingerprint,
                ConfirmedAtUtc = ready.ConfirmedAt.ToString("O"),
                ActiveResources = ready.Resources.Count(x => !x.Retained),
                RetainedResources = ready.Resources.Count(x => x.Retained),
                OriginalResults = ready.Resources.Sum(x => x.Operations.Count)
            };
            progress.ResourcesReady.ResourceManagement.AddRange(ready.ManagementGrants.Select(x => new ConfirmedResourceManagement
            {
                Resource = x.Resource,
                Capability = x.Capability,
                ManagementId = x.ManagementId.ToString(),
                PlanId = x.PlanId.ToString(),
                TechnicalActorId = x.Actor
            }));
        }
        if (value.StoppedAt is { } stopped) progress.StoppedOperationId = stopped.Operation.Key.OperationId.Value;
        foreach (var node in value.Nodes)
        {
            var item = new GenerationNodeProgress { Operation = Summary(node.Operation) };
            item.BlockingDependencies.AddRange(node.BlockingDependencies.Select(d => d.Value));
            if (node.LastAttemptOutcome is { } outcome) item.LastAttemptOutcome = AttemptOutcome(outcome);
            progress.Nodes.Add(item);
        }
        return progress;
    }
}
