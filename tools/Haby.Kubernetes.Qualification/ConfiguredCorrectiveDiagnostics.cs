using System.Data.Common;
using System.Diagnostics;
using Grpc.Core;
using k8s.Autorest;

// Fixed, bounded diagnostics only: never format exceptions, payloads or identities.
internal sealed class ConfiguredCorrectiveDiagnostics : IDisposable
{
    internal enum Phase { Setup, Preflight, InitialPlanCommit, ExecuteResource, BadSubmitWait, CorrectivePlanCommit, SubmitWait, Retirement, OidProof }
    internal enum Result { Preflight, InitialPlan, InitialCommit, ResourceProof, BadSubmit, BadWait, CorrectivePlan, CorrectiveCommit, CorrectiveSubmit, RetirementProof, OriginalEffects, CopiedProof }
    private Phase phase;
    private bool complete;
    internal void Enter(Phase value) { phase = value; complete = false; }
    internal void Complete() { Console.WriteLine($"Q243 configured corrective {phase} Complete"); complete = true; }
    internal void Reject(Result value) => Console.WriteLine($"Q243 configured corrective {phase} Rejected {value}");
    public void Dispose() { if (!complete) Console.WriteLine($"Q243 configured corrective {phase} Failed"); }

    internal sealed class InitialDocument(CancellationToken outer)
    {
        internal enum Step { DatabaseOid, Submit, DurableReadback, DeploymentReadback, RecipientBootstrap, ReadyPod, PodToken, Delivery }

        private readonly long started = Stopwatch.GetTimestamp();
        private long stepStarted;
        private Step step;
        private CancellationToken recipientBudget;
        private string submit = "NoReply";

        internal void Enter(Step value, CancellationToken budget = default)
        {
            step = value;
            stepStarted = Stopwatch.GetTimestamp();
            recipientBudget = budget;
        }

        internal void SubmitReply(string outcome) => submit = outcome switch
        {
            "submitted" => "Submitted",
            "stopped" => "Stopped",
            "notFound" => "NotFound",
            "unsupportedShape" => "UnsupportedShape",
            "invalidRequest" => "InvalidRequest",
            "canceled" => "Canceled",
            "unavailable" => "Unavailable",
            _ => "Other"
        };

        internal void Failed(Exception error)
        {
            var now = Stopwatch.GetTimestamp();
            var elapsed = Milliseconds(started, now);
            var stepElapsed = Milliseconds(stepStarted, now);
            var failure = Failure(error);
            try
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"Q243 configured corrective InitialFailure {step} {elapsed} {stepElapsed} {submit} {failure}"));
            }
            catch (Exception output) when (output is IOException or ObjectDisposedException) { /* Preserve the original failure. */ }
        }

        private static long Milliseconds(long start, long end) =>
            Math.Min(3600000, (long)Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);

        private string Failure(Exception error)
        {
            if (error is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled or StatusCode.DeadlineExceeded })
            {
                if (outer.IsCancellationRequested) return "OuterCanceled";
                if (recipientBudget.IsCancellationRequested) return "RecipientCanceled";
            }
            return error switch
            {
                RpcException rpc => Enum.IsDefined(rpc.StatusCode) ? "Rpc" + rpc.StatusCode : "RpcOther",
                OperationCanceledException => "Canceled",
                DbException => "Database",
                HttpOperationException => "KubernetesApi",
                HttpRequestException => "Http",
                System.Text.Json.JsonException => "Json",
                InvalidDataException => "InvalidData",
                InvalidOperationException => "InvalidOperation",
                _ => "Other"
            };
        }
    }
}
