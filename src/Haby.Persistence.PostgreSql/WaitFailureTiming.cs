using Haby.Application;
using Microsoft.Extensions.Logging;

namespace Haby.Persistence.PostgreSql;

internal enum WaitFailureStage { Inspect, Gate, Prepare, Sample, SampleClosure, FinishClosure, UpdateCompletion }
internal enum SampleClosurePhase { None, Promotion, Lock, Guards, Capture, Finish, Persist, Closed }

// Samples cancellation state, not the causal ordering of concurrent tokens.
internal sealed class WaitFailureTiming(ILogger logger, TimeProvider clock, long started)
{
    internal const int EventNumber = 2293;
    internal const string EventName = "WaitFailureTiming";
    private WaitFailureStage stage;
    private CancellationToken closure;
    private SampleClosurePhase phase;
    private long phaseStarted;
    private int completedPhases;

    internal static WaitFailureTiming? TryStart(ILogger? logger, TimeProvider clock, long started)
    {
        try { return logger?.IsEnabled(LogLevel.Debug) == true ? new(logger, clock, started) : null; }
        catch { return null; }
    }

    internal void Mark(WaitFailureStage next, CancellationToken closureToken = default)
    {
        stage = next;
        closure = closureToken;
        phase = SampleClosurePhase.None;
        completedPhases = 0;
    }

    internal void MarkClosure(SampleClosurePhase next)
    {
        if (stage != WaitFailureStage.SampleClosure) return;
        try
        {
            var now = clock.GetTimestamp();
            // A transition records a completed predecessor. Capture and Finish are optional.
            if (phase is > SampleClosurePhase.None and < SampleClosurePhase.Closed)
                completedPhases |= 1 << ((int)phase - 1);
            phase = next;
            phaseStarted = now;
        }
        catch { phase = SampleClosurePhase.None; }
    }

    internal void Emit(GenerationReadinessOutcome outcome, CancellationToken caller, CancellationToken linked = default,
        bool windowElapsed = false)
    {
        if (outcome is not (GenerationReadinessOutcome.Deadline or GenerationReadinessOutcome.Canceled)) return;
        try
        {
            var elapsed = (int)Math.Clamp(clock.GetElapsedTime(started).TotalMilliseconds, 0, 360000);
            var receipt = FormattableString.Invariant(
                $"{stage} {elapsed} {Flag(caller.IsCancellationRequested)} {Flag(linked.IsCancellationRequested)} {Flag(closure.IsCancellationRequested)} {Flag(windowElapsed)} {outcome}");
            if (phase != SampleClosurePhase.None)
            {
                var phaseElapsed = (int)Math.Clamp(clock.GetElapsedTime(phaseStarted).TotalMilliseconds, 0, elapsed);
                receipt += FormattableString.Invariant($" {phase} {phaseElapsed} {completedPhases}");
            }
            logger.Log(LogLevel.Debug, new EventId(EventNumber, EventName), receipt, null, static (value, _) => value);
        }
        catch { } // Diagnostic failure must not change the original Wait outcome.
    }

    private static int Flag(bool set) => set ? 1 : 0;
}
