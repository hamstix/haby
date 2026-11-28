using Grpc.Core;

// Retain only three scalar flags and a closed category, never the reply or exception.
internal sealed class ConfiguredCorrectiveWaitDiagnostics(CancellationToken outer) : IDisposable
{
    internal enum FailureKind
    {
        None, OuterCanceled, LinkedCanceled, RpcOK, RpcCancelled, RpcUnknown, RpcInvalidArgument, RpcDeadlineExceeded,
        RpcNotFound, RpcAlreadyExists, RpcPermissionDenied, RpcResourceExhausted, RpcFailedPrecondition, RpcAborted, RpcOutOfRange,
        RpcUnimplemented, RpcInternal, RpcUnavailable, RpcDataLoss, RpcUnauthenticated, RpcOther, UnknownException
    }
    private CancellationToken linked;
    private bool submitted, seen, ready, applied, retirement, disposed;
    private string completion = "unknown";
    private FailureKind failure;
    internal void Submitted()
    {
        if (submitted || disposed) return;
        submitted = true; Emit("Q243 configured corrective Submitted");
    }
    internal void Link(CancellationToken value) => linked = value;
    internal void Reply(bool currentReady, bool currentApplied, bool retirementCompleted, string? reason)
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
    }
    internal void Failed(Exception error)
    {
        // Token states describe observed ownership, not the ultimate cause of an exception.
        if (failure != FailureKind.None) return;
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
    internal static string FailureRecord(FailureKind value) => "Q243 configured corrective Failure " +
        (value != FailureKind.None && Enum.IsDefined(value) ? value : FailureKind.UnknownException);
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        string Flag(bool value) => seen ? value ? "true" : "false" : "unknown";
        Emit($"Q243 configured corrective Wait {Flag(ready)} {Flag(applied)} {Flag(retirement)} {completion}");
        if (failure != FailureKind.None) Emit(FailureRecord(failure));
    }
    private static void Emit(string value)
    {
        try { Console.WriteLine(value); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { /* Preserve the existing primary result. */ }
    }
}
