namespace Haby.Application;

/// <summary>Obtains an exact marked attempt for one member of a read-only observation group.
/// The caller checks the accepted group and any existing receipt before preparing its members.</summary>
public static class ResourceObservationAttempt
{
    public static async ValueTask<(Guid? AttemptId, DurableExecutionResult? Failure)> PrepareAsync(
        IDurableOperationJournal journal, DurableOperationKey key, TimeProvider clock, CancellationToken cancellationToken)
    {
        var current = await journal.FindAsync(key, cancellationToken);
        if (current is null || current.Node.Action.Admission.Mode is not
            (ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.ImportUseAndRetain))
            return (null, new(DurableExecutionOutcome.InputUnavailable, current));
        if (current.State == DurableOperationState.Dispatching)
        {
            if (current.AttemptId is { } attempt && current.DispatchedAt is { } dispatchedAt &&
                (await journal.FindAttemptsAsync(key, cancellationToken)).Any(x => x.AttemptId == attempt &&
                    x.AttemptNumber == current.AttemptNumber && x.DispatchedAt == dispatchedAt &&
                    x.FinishedAt is null && x.Outcome is null))
                return (attempt, null);
            return (null, new(DurableExecutionOutcome.InputUnavailable, current));
        }

        if (await journal.TryBeginAttemptAsync(key, clock.GetUtcNow(), cancellationToken) is not DurableBeginAttemptResult.Started started)
            return (null, new(DurableExecutionOutcome.InputUnavailable, current));
        if (await journal.TryCommitDispatchMarkerAsync(key, started.AttemptId, clock.GetUtcNow(), cancellationToken) is not DurableMarkerResult.Committed)
            return (null, new(DurableExecutionOutcome.DispatchUncertain, await journal.FindAsync(key, CancellationToken.None)));
        return (started.AttemptId, null);
    }
}
