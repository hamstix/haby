using Grpc.Core;
using Haby.Operator.Contracts;

// Retain only three scalar flags and closed categories, never the reply or exception.
internal sealed class ConfiguredCorrectiveWaitDiagnostics(CancellationToken outer,
    ConfiguredCorrectiveAdapterObservation.Scope? adapterScope = null) : IDisposable
{
    internal enum AwaitSite { Unknown, WaitRpc, PollDelay }
    internal enum FailureKind
    {
        None, OuterCanceled, LinkedCanceled, RpcOK, RpcCancelled, RpcUnknown, RpcInvalidArgument, RpcDeadlineExceeded,
        RpcNotFound, RpcAlreadyExists, RpcPermissionDenied, RpcResourceExhausted, RpcFailedPrecondition, RpcAborted, RpcOutOfRange,
        RpcUnimplemented, RpcInternal, RpcUnavailable, RpcDataLoss, RpcUnauthenticated, RpcOther, UnknownException
    }
    private CancellationToken linked;
    private bool submitted, seen, ready, applied, retirement, disposed;
    private string completion = "unknown";
    private string memberOutcome = "unknown", memberCode = "unknown";
    private FailureKind failure;
    private AwaitSite failedAt;
    private ConfiguredCorrectivePodSnapshot.Result? podSnapshot;

    internal void PodSnapshot(ConfiguredCorrectivePodSnapshot.Result snapshot) => podSnapshot ??= snapshot;
    internal void Submitted()
    {
        if (submitted || disposed) return;
        submitted = true; Emit("Q243 configured corrective Submitted");
    }
    internal void Link(CancellationToken value) => linked = value;
    internal void Reply(bool currentReady, bool currentApplied, bool retirementCompleted, string? reason,
        IList<GenerationReadinessMember>? members = null)
    {
        seen = true; ready = currentReady; applied = currentApplied; retirement = retirementCompleted;
        completion = reason switch
        {
            "not-ready" => "not-ready",
            "applied" => "applied",
            "inventory-conflict" => "inventory-conflict",
            "prerequisite-incomplete" => "prerequisite-incomplete",
            "generation-superseded" => "generation-superseded",
            "current-authority-unavailable" => "current-authority-unavailable",
            "unsupported-inventory" => "unsupported-inventory",
            "commit-unconfirmed" => "commit-unconfirmed",
            "old-recipients-present" => "old-recipients-present",
            "recipient-evidence-incomplete" => "recipient-evidence-incomplete",
            _ => "unknown"
        };
        memberOutcome = members?.Count > 1 ? "multiple" : "unknown";
        memberCode = "unknown";
        if (members?.Count != 1) return;
        var member = members[0];
        memberOutcome = member.Outcome switch
        {
            "Ready" or "Pending" or "Conflict" or "Unavailable" or "Refused" or "NotSubmitted" or "NotObserved" => member.Outcome,
            _ => "unknown"
        };
        memberCode = member.Code switch
        {
            "ready" or "rollout-pending" or "progress-deadline" or "status-invalid" or "owned-state-conflict" or
            "object-absent" or "api-access-denied" or "observation-unavailable" or "api-rejected" or "input-invalid" or
            "not-submitted" or "not-observed" => member.Code,
            _ => "unknown"
        };
    }
    internal void Failed(Exception error, AwaitSite site = AwaitSite.Unknown)
    {
        // Token states describe observed ownership, not the ultimate cause of an exception.
        if (failure != FailureKind.None) return;
        failedAt = site;
        failure = outer.IsCancellationRequested ? FailureKind.OuterCanceled : linked.IsCancellationRequested ? FailureKind.LinkedCanceled :
            error is RpcException rpc ? rpc.StatusCode switch
            {
                StatusCode.OK => FailureKind.RpcOK,
                StatusCode.Cancelled => FailureKind.RpcCancelled,
                StatusCode.Unknown => FailureKind.RpcUnknown,
                StatusCode.InvalidArgument => FailureKind.RpcInvalidArgument,
                StatusCode.DeadlineExceeded => FailureKind.RpcDeadlineExceeded,
                StatusCode.NotFound => FailureKind.RpcNotFound,
                StatusCode.AlreadyExists => FailureKind.RpcAlreadyExists,
                StatusCode.PermissionDenied => FailureKind.RpcPermissionDenied,
                StatusCode.ResourceExhausted => FailureKind.RpcResourceExhausted,
                StatusCode.FailedPrecondition => FailureKind.RpcFailedPrecondition,
                StatusCode.Aborted => FailureKind.RpcAborted,
                StatusCode.OutOfRange => FailureKind.RpcOutOfRange,
                StatusCode.Unimplemented => FailureKind.RpcUnimplemented,
                StatusCode.Internal => FailureKind.RpcInternal,
                StatusCode.Unavailable => FailureKind.RpcUnavailable,
                StatusCode.DataLoss => FailureKind.RpcDataLoss,
                StatusCode.Unauthenticated => FailureKind.RpcUnauthenticated,
                _ => FailureKind.RpcOther
            } : FailureKind.UnknownException;
    }
    internal static string FailureRecord(FailureKind value, AwaitSite site, ConfiguredCorrectivePodSnapshot.Result? snapshot = null) =>
        "Q243 configured corrective Failure " +
        (value != FailureKind.None && Enum.IsDefined(value) ? value : FailureKind.UnknownException) + " " +
        (site is AwaitSite.WaitRpc or AwaitSite.PollDelay ? site : AwaitSite.Unknown) +
        (snapshot is { } result && site is AwaitSite.WaitRpc or AwaitSite.PollDelay ? " PodSnapshot " + result.Record : "");
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var lastAdapter = ConfiguredCorrectiveAdapterObservation.Terminal(adapterScope?.Close());
        string Flag(bool value) => seen ? value ? "true" : "false" : "unknown";
        Emit($"Q243 configured corrective Wait {Flag(ready)} {Flag(applied)} {Flag(retirement)} {completion} {memberOutcome} {memberCode} LastAdapter {lastAdapter}");
        if (failure != FailureKind.None) Emit(FailureRecord(failure, failedAt, podSnapshot));
    }
    private static void Emit(string value)
    {
        try { Console.WriteLine(value); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { /* Preserve the existing primary result. */ }
    }
}
