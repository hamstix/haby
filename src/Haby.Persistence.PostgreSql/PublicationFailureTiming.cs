using Haby.Application;
using Microsoft.Extensions.Logging;

namespace Haby.Persistence.PostgreSql;

// Operation-local timings only. No catalog identity, payload, outcome rewrite or durable state.
internal enum PublicationTimingStage { Preflight, Recipients, Origin, RequestLock, OwnerLock, Write, Commit, SameRead, Closure }
internal enum SubmissionPrefixTimingStage { Inspect, Recover, InitialProgress, Documents, Identity, DocumentReuseProbe, IdentityProvider }
internal enum SubmissionIdentityBoundary { NotEntered, Entered, Prepare, Accept, Execute, ProviderAwait, ProviderUnwound, BindingRead }
internal enum SubmissionDeploymentBoundary { None, RequireSelect, Accept, PendingProbe, ActionRead, LockedMarker, Handler, Confirmation }
internal enum SubmissionConfirmationBoundary { None, Setup, Lock, Load, Write, Capture, Commit }
internal enum SubmissionFailureStage { Inspection, Recovery, Documents, Identity, Publication, Deployment }
internal enum SubmissionFailureOutcome { Cancelled, Stopped, Unavailable, UnsupportedShape, NotFound }
internal enum SubmissionCancellationSample { None, CallerAndLinked, LinkedOnly, CallerOnly, Unknown }
internal readonly record struct SubmissionTimingFailure(SubmissionFailureStage Stage, SubmissionFailureOutcome Outcome);

internal sealed class PublicationFailureTiming(TimeProvider clock, long? armedAt = null)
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
    private int publicationEntries;
    private int publicationExits;
    private int prefixEntries;
    private int prefixExits;
    private int reads;
    private int? beforePublication;
    private int completed;
    private bool commitUnknown;
    private SubmissionIdentityBoundary identity;
    private SubmissionDeploymentBoundary deploymentLast;
    private SubmissionDeploymentBoundary deploymentActive;
    private SubmissionConfirmationBoundary confirmationLast;
    private SubmissionConfirmationBoundary confirmationActive;
    private long? captureEntered;
    private int? captureToFailure;

    internal void Enter(PublicationTimingStage stage)
    {
        Pause();
        if (stage == PublicationTimingStage.SameRead)
        {
            beforeSameRead = last;
            reads |= 1;
        }
        else if (stage == PublicationTimingStage.Closure) reads |= 2;
        publicationEntries |= 1 << (int)stage;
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
        publicationExits |= 1 << index;
        active = null;
    }

    internal void BeginCommit()
    {
        commitUnknown = true;
        Enter(PublicationTimingStage.Commit);
    }

    internal void ConfirmCommit() => commitUnknown = false;

    internal void CompleteRequest() => completed = Math.Min(65535, completed + 1);

    internal PublicationTimingStage? FailureStage =>
        (beforeSameRead ?? last) is { } stage && stage <= PublicationTimingStage.Commit ? stage : null;

    internal void MarkIdentity(SubmissionIdentityBoundary boundary) => identity = boundary;

    internal void BeginDeploymentSubject()
    {
        deploymentLast = SubmissionDeploymentBoundary.None;
        deploymentActive = SubmissionDeploymentBoundary.RequireSelect;
        confirmationLast = confirmationActive = SubmissionConfirmationBoundary.None;
        captureEntered = null;
        captureToFailure = null;
    }

    internal void EnterDeployment(SubmissionDeploymentBoundary boundary) => deploymentActive = boundary;

    // A canceled or failed await never advances the completed frontier.
    internal void CompleteDeployment()
    {
        deploymentLast = deploymentActive;
        deploymentActive = SubmissionDeploymentBoundary.None;
    }

    internal void EnterConfirmation(SubmissionConfirmationBoundary boundary)
    {
        confirmationActive = boundary;
        if (boundary == SubmissionConfirmationBoundary.Capture && armedAt is not null)
            captureEntered = clock.GetTimestamp();
    }

    // A typed failure reaches here before the optional progress closure. Cancellation unwind
    // stays in this interval; the existing Total still starts after serialization.
    internal void MarkCaptureFailureObserved()
    {
        if (confirmationActive == SubmissionConfirmationBoundary.Capture && captureEntered is { } entry)
            captureToFailure ??= Milliseconds(clock.GetElapsedTime(entry));
    }

    internal void CompleteConfirmation()
    {
        confirmationLast = confirmationActive;
        confirmationActive = SubmissionConfirmationBoundary.None;
    }

    internal PrefixMeasurement Measure(SubmissionPrefixTimingStage stage)
    {
        if (stage == SubmissionPrefixTimingStage.Identity) MarkIdentity(SubmissionIdentityBoundary.Entered);
        else if (stage == SubmissionPrefixTimingStage.IdentityProvider) MarkIdentity(SubmissionIdentityBoundary.ProviderAwait);
        prefixEntries |= 1 << (int)stage;
        return new(this, stage, clock.GetTimestamp());
    }

    // Provider portions overlap the enclosing Documents or Identity measurement.
    internal readonly struct PrefixMeasurement(PublicationFailureTiming timing, SubmissionPrefixTimingStage stage, long timestamp) : IDisposable
    {
        public void Dispose() => timing.FinishPrefix(stage, timestamp);
    }

    private void FinishPrefix(SubmissionPrefixTimingStage stage, long timestamp)
    {
        var index = (int)stage;
        prefixExits |= 1 << index;
        prefix[index] = Math.Min(MaximumMilliseconds, prefix[index] + Milliseconds(clock.GetElapsedTime(timestamp)));
        if (stage == SubmissionPrefixTimingStage.IdentityProvider) MarkIdentity(SubmissionIdentityBoundary.ProviderUnwound);
    }

    internal static SubmissionTimingFailure? Classify(WorkloadSubmissionResult result)
    {
        SubmissionFailureStage? stage = result.Stage switch
        {
            "Inspection" => SubmissionFailureStage.Inspection,
            "Recovery" => SubmissionFailureStage.Recovery,
            "Documents" => SubmissionFailureStage.Documents,
            "Identity" => SubmissionFailureStage.Identity,
            "Publication" => SubmissionFailureStage.Publication,
            "Deployment" => SubmissionFailureStage.Deployment,
            _ => null
        };
        SubmissionFailureOutcome? outcome = result.Outcome switch
        {
            "cancelled" => SubmissionFailureOutcome.Cancelled,
            "stopped" => SubmissionFailureOutcome.Stopped,
            "unavailable" => SubmissionFailureOutcome.Unavailable,
            "unsupportedShape" => SubmissionFailureOutcome.UnsupportedShape,
            "notFound" => SubmissionFailureOutcome.NotFound,
            _ => null
        };
        return stage is { } exactStage && outcome is { } exactOutcome ? new(exactStage, exactOutcome) : null;
    }

    internal static PublicationFailureTiming? TryStart(ILogger? logger, long armedAt)
    {
        try { return logger?.IsEnabled(LogLevel.Debug) == true ? new(TimeProvider.System, armedAt) : null; }
        catch { return null; }
    }

    internal static SubmissionCancellationSample SampleCancellation(SubmissionTimingFailure failure, bool caller, bool linked) =>
        failure.Outcome != SubmissionFailureOutcome.Cancelled ? SubmissionCancellationSample.None : (caller, linked) switch
        {
            (true, true) => SubmissionCancellationSample.CallerAndLinked,
            (false, true) => SubmissionCancellationSample.LinkedOnly,
            (true, false) => SubmissionCancellationSample.CallerOnly,
            _ => SubmissionCancellationSample.Unknown
        };

    internal string Receipt(PublicationTimingStage? failure, SubmissionTimingFailure terminal,
        SubmissionCancellationSample cancellation = SubmissionCancellationSample.None)
    {
        Pause();
        // Provider subspans overlap their enclosing prefix and are excluded from attribution.
        // Entry and exit masks describe timed scope lifetime, including exception unwind.
        var total = Milliseconds(clock.GetElapsedTime(started));
        var unattributed = Math.Max(0, total - elapsed.Sum() - prefix.Take(5).Sum());
        var frontier = terminal.Stage == SubmissionFailureStage.Deployment &&
            (deploymentLast != SubmissionDeploymentBoundary.None || deploymentActive != SubmissionDeploymentBoundary.None)
            ? $" Frontier {deploymentLast} {deploymentActive}" : "";
        var confirmation = terminal.Stage == SubmissionFailureStage.Deployment &&
            deploymentLast == SubmissionDeploymentBoundary.Handler && deploymentActive == SubmissionDeploymentBoundary.Confirmation &&
            (confirmationLast != SubmissionConfirmationBoundary.None || confirmationActive != SubmissionConfirmationBoundary.None)
            ? $" Confirm {confirmationLast} {confirmationActive}" : "";
        var capture = confirmation.Length != 0 && confirmationActive == SubmissionConfirmationBoundary.Capture &&
            armedAt is { } arm && captureEntered is { } entry && captureToFailure is { } tail
            ? FormattableString.Invariant($" {Milliseconds(clock.GetElapsedTime(arm, entry))} {tail}") : "";
        return FormattableString.Invariant($"{failure?.ToString() ?? "Boundary"} {beforePublication ?? 0} {elapsed[0]} {elapsed[1]} {elapsed[2]} {elapsed[3]} {elapsed[4]} {elapsed[5]} {elapsed[6]} {elapsed[7]} {elapsed[8]} {completed} {reads} {(commitUnknown ? "CommitUnknown" : "NoAmbiguousCommit")} {prefix[0]} {prefix[1]} {prefix[2]} {prefix[3]} {prefix[4]} {prefix[5]} {prefix[6]} {identity} {terminal.Stage} {terminal.Outcome} {publicationEntries} {publicationExits} {prefixEntries} {prefixExits} {total} {unattributed} {cancellation}{frontier}{confirmation}{capture}");
    }

    internal void Emit(ILogger logger, PublicationTimingStage? failure, SubmissionTimingFailure terminal, SubmissionCancellationSample cancellation)
    {
        try
        {
            logger.Log(LogLevel.Debug, new EventId(EventNumber, EventName), Receipt(failure, terminal, cancellation), null, static (receipt, _) => receipt);
        }
        // Diagnostic I/O never substitutes for the original Submit result.
        catch { }
    }

    private static int Milliseconds(TimeSpan elapsed) => (int)Math.Clamp(elapsed.TotalMilliseconds, 0, MaximumMilliseconds);
}
