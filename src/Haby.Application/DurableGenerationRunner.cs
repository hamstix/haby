using Haby.Domain;

namespace Haby.Application;

public sealed record DurableNodeProgress(DurableOperation Operation, IReadOnlyList<OperationId> BlockingDependencies, DurableAttemptOutcome? LastAttemptOutcome = null);
public sealed record DurableGenerationProgress(ApplicationDeploymentId DeploymentId, DeploymentGeneration Generation,
    long DesiredGeneration, long? AppliedGeneration, IReadOnlyList<DurableNodeProgress> Nodes)
{
    public int Reused { get; init; }
    public int Retained { get; init; }
    public int Reintroduced { get; init; }
    public ResourcesReadyCheckpoint? ResourcesReady { get; init; }
    public long? SupersededByGeneration { get; init; }
    public bool DeferredWorkloadAdvance { get; init; }
    public bool ConfigurationOnly { get; init; }
    public int Completed => Nodes.Count(n => n.Operation.State == DurableOperationState.Succeeded);
    public int Total => Nodes.Count;
    public DurableNodeProgress? StoppedAt => Nodes.FirstOrDefault(n => n.Operation.State is
        DurableOperationState.Dispatching or DurableOperationState.NeedsAttention or DurableOperationState.Failed ||
        n.Operation.State == DurableOperationState.Preparing && n.LastAttemptOutcome is
            DurableAttemptOutcome.FailedBeforeDispatch or DurableAttemptOutcome.CanceledBeforeDispatch);
}
public sealed record DurableGenerationRunResult(DurableGenerationProgress? Progress,
    OperationId? StoppedAt = null, DurableExecutionOutcome? StopOutcome = null, bool Canceled = false)
{
    public ResourceReuseValidationStatus? ReuseStatus { get; init; }
}

/// <summary>Explicit sequential pass; one owner of the deployment gate, no recursive locking.</summary>
public sealed class DurableGenerationRunner(ExactDurableOperationExecutor executor,
    IDurableOperationJournal journal, DurableOperationSerialization serialization, DurableActionAdmission admission)
{
    public ValueTask<DurableGenerationProgress?> ProgressAsync(ApplicationDeploymentId deployment,
        DeploymentGeneration generation, CancellationToken cancellationToken) => journal.ProgressAsync(deployment, generation, cancellationToken);

    public async ValueTask<DurableGenerationRunResult> RunAsync(ApplicationDeploymentId deployment,
        DeploymentGeneration generation, CancellationToken cancellationToken)
    {
        try
        {
            return await serialization.RunAsync(new(deployment, generation, OperationId.Create("generation")),
                () => RunCoreAsync(deployment, generation, cancellationToken), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return new(await ProgressAsync(deployment, generation, CancellationToken.None), Canceled: true); }
    }

    internal async ValueTask<DurableGenerationProgress?> ResumeAsync(ApplicationDeploymentId deployment,
        DeploymentGeneration generation, CancellationToken token)
    {
        var resumed = await serialization.TryRunDeploymentAsync(deployment,
            () => RunCoreAsync(deployment, generation, token, resume: true), token);
        return resumed?.Progress ?? await ProgressAsync(deployment, generation, token);
    }

    private async ValueTask<DurableGenerationRunResult> RunCoreAsync(ApplicationDeploymentId deployment,
        DeploymentGeneration generation, CancellationToken cancellationToken, bool resume = false)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var progress = await ProgressAsync(deployment, generation, cancellationToken);
            if (progress is null) return new(null);
            if (progress.SupersededByGeneration is not null) return new(progress, StopOutcome: DurableExecutionOutcome.InputUnavailable);
            if ((resume || progress.DeferredWorkloadAdvance) && progress.ResourcesReady is not null &&
                progress.Completed == progress.Total) return new(progress);
            if (progress.Completed == progress.Total)
            {
                // Historical success is metadata, not a new consequential transition or a health probe.
                if (progress.AppliedGeneration >= generation.Value && progress.ResourcesReady is not null) return new(progress);
                using var reuse = progress.Reused > 0 && !(progress.DeferredWorkloadAdvance && DeploymentExecutionScope.Current is not null)
                    ? await journal.ValidateReuseAsync(deployment, generation, admission, cancellationToken)
                    : new ResourceReuseValidationResult(ResourceReuseValidationStatus.Confirmed);
                if (reuse.Status != ResourceReuseValidationStatus.Confirmed)
                    return new(progress, StopOutcome: reuse.FailureOutcome) { ReuseStatus = reuse.Status };
                var complete = await journal.TryCompleteGenerationAsync(deployment, generation, admission, cancellationToken);
                return complete is not null ? new(complete) : new(await ProgressAsync(deployment, generation, CancellationToken.None),
                    StopOutcome: DurableExecutionOutcome.InputUnavailable);
            }
            // Existing uncertainty/failure stops the pass even if independent pending work is ready.
            var stop = progress.Nodes.FirstOrDefault(n => n.Operation.State is DurableOperationState.Dispatching
                or DurableOperationState.NeedsAttention or DurableOperationState.Failed);
            var next = stop ?? progress.Nodes.FirstOrDefault(n => n.Operation.State != DurableOperationState.Succeeded &&
                n.BlockingDependencies.Count == 0);
            if (next is null) return new(progress, StopOutcome: DurableExecutionOutcome.Blocked);
            if (resume && next.Operation.State == DurableOperationState.Dispatching &&
                next.Operation.Node.Action.Admission.Mode == ResourceAcquisitionMode.Provision)
                return new(progress, next.Operation.Key.OperationId, DurableExecutionOutcome.DispatchUncertain);
            var result = await executor.ExecuteCoreAsync(next.Operation.Key, cancellationToken);
            if (result.Outcome != DurableExecutionOutcome.Succeeded)
                return new(await ProgressAsync(deployment, generation, CancellationToken.None), next.Operation.Key.OperationId, result.Outcome, cancellationToken.IsCancellationRequested)
                { ReuseStatus = result.ReuseStatus };
        }
    }
}
