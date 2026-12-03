using Microsoft.Extensions.Logging;

namespace Haby.Persistence.PostgreSql;

// Operation-local timings only. No catalog identity, payload, outcome rewrite or durable state.
internal enum PublicationTimingStage { Preflight, Recipients, Origin, RequestLock, OwnerLock, Write, Commit, SameRead, Closure }
internal enum SubmissionPrefixTimingStage { Inspect, Recover, InitialProgress, Documents, Identity, DocumentReuseProbe, IdentityProvider }

internal sealed class PublicationFailureTiming(TimeProvider clock)
{
    internal const int EventNumber = 2292;
    internal const string EventName = "PublicationFailureTiming";
    private const int MaximumMilliseconds = 360000;
    private readonly long started = clock.GetTimestamp();
    private readonly int[] elapsed = new int[Enum.GetValues<PublicationTimingStage>().Length];
    private readonly int[] prefix = new int[Enum.GetValues<SubmissionPrefixTimingStage>().Length];
    private long entered;
    private PublicationTimingStage? active;
    private PublicationTimingStage? last;
    private PublicationTimingStage? beforeSameRead;
    private int reads;
    private int? beforePublication;
    private int completed;
    private bool commitUnknown;

    internal void Enter(PublicationTimingStage stage)
    {
        Pause();
        if (stage == PublicationTimingStage.SameRead)
        {
            beforeSameRead = last;
            reads |= 1;
        }
        else if (stage == PublicationTimingStage.Closure) reads |= 2;
        active = last = stage;
        entered = clock.GetTimestamp();
        if (stage == PublicationTimingStage.Preflight)
            beforePublication ??= Milliseconds(clock.GetElapsedTime(started, entered));
    }

    internal void Pause()
    {
        if (active is not { } stage) return;
        var index = (int)stage;
        elapsed[index] = Math.Min(MaximumMilliseconds, elapsed[index] + Milliseconds(clock.GetElapsedTime(entered)));
        active = null;
    }

    internal void BeginCommit()
    {
        commitUnknown = true;
        Enter(PublicationTimingStage.Commit);
    }

    internal void ConfirmCommit() => commitUnknown = false;

    internal void CompleteRequest() => completed = Math.Min(65535, completed + 1);

    internal PublicationTimingStage? FailureStage => beforeSameRead ?? last;

    internal PrefixMeasurement Measure(SubmissionPrefixTimingStage stage) => new(this, stage, clock.GetTimestamp());

    // Provider portions overlap the enclosing Documents or Identity measurement.
    internal readonly struct PrefixMeasurement(PublicationFailureTiming timing, SubmissionPrefixTimingStage stage, long timestamp) : IDisposable
    {
        public void Dispose() => timing.FinishPrefix(stage, timestamp);
    }

    private void FinishPrefix(SubmissionPrefixTimingStage stage, long timestamp)
    {
        var index = (int)stage;
        prefix[index] = Math.Min(MaximumMilliseconds, prefix[index] + Milliseconds(clock.GetElapsedTime(timestamp)));
    }

    internal static PublicationFailureTiming? TryStart(ILogger? logger)
    {
        try { return logger?.IsEnabled(LogLevel.Debug) == true ? new(TimeProvider.System) : null; }
        catch { return null; }
    }

    internal string Receipt(PublicationTimingStage? failure)
    {
        Pause();
        return FormattableString.Invariant($"{failure?.ToString() ?? "Boundary"} {beforePublication ?? 0} {elapsed[0]} {elapsed[1]} {elapsed[2]} {elapsed[3]} {elapsed[4]} {elapsed[5]} {elapsed[6]} {elapsed[7]} {elapsed[8]} {completed} {reads} {(commitUnknown ? "CommitUnknown" : "NoAmbiguousCommit")} {prefix[0]} {prefix[1]} {prefix[2]} {prefix[3]} {prefix[4]} {prefix[5]} {prefix[6]}");
    }

    internal void Emit(ILogger logger, PublicationTimingStage? failure)
    {
        try
        {
            logger.Log(LogLevel.Debug, new EventId(EventNumber, EventName), Receipt(failure), null, static (receipt, _) => receipt);
        }
        // Diagnostic I/O never substitutes for the original Submit result.
        catch { }
    }

    private static int Milliseconds(TimeSpan elapsed) => (int)Math.Clamp(elapsed.TotalMilliseconds, 0, MaximumMilliseconds);
}
