using Grpc.Core;
using Haby.Operator.Contracts;

namespace Haby.PostgreSql.IntegrationTests;

internal enum SuccessorWaitDecision
{
    ReplyRejected, CadenceBudget, CheckpointBudgetBeforeInspect, CheckpointBudgetInspectInvoked, CheckpointBudgetInspectReturned,
    CheckpointCanceled, CheckpointDeadline, CheckpointFailed,
    CheckpointMismatch, RepeatBudget, RepeatStarted
}

public sealed partial class PostgreSqlPairImportTests
{
    // Keep a useful request window in the range of measured local Waits, without extending any deadline.
    private const int PreviousSourceMinimumRepeatWaitMilliseconds = 35000;

    private static async Task<GenerationReadinessReply> WaitPreviousSourceSuccessorAsync(
        ManifestOperator.ManifestOperatorClient client, GenerationRequest generation, WorkloadSubmissionProgress submitted,
        (TimeProvider Clock, Func<TimeSpan> Remaining) timing,
        Func<Func<Task<GenerationReadinessReply>>, Task<GenerationReadinessReply>> diagnoseFirst,
        Func<string?> readFirstTiming, Func<string, string?> readCheckpoint, CancellationToken token)
    {
        const string step = "successor";
        Console.WriteLine("Q331 migration wait successor entry");
        var calls = 0;
        GenerationReadinessReply? lastReply = null;
        SuccessorWaitDecision? decision = null;
        string? nonce = null;
        string? probeTiming = null;
        var probeRemaining = TimeSpan.Zero;
        long budgetSampledAt = 0;
        var probeEnabled = Environment.GetEnvironmentVariable("HABY_TEST_PREVIOUS_CHECKPOINT") == "1";
        try
        {
            return await WaitForSubmittedSuccessorAsync(generation, submitted, timing,
                async (request, ct) =>
                {
                    lastReply = null;
                    Task<GenerationReadinessReply> Call() => client.WaitGenerationAsync(request, cancellationToken: ct).ResponseAsync;
                    lastReply = await CallMigrationWaitAsync(() => ++calls == 1 ? diagnoseFirst(Call) : Call(), step);
                    return lastReply;
                },
                async ct =>
                {
                    if (!probeEnabled || nonce is not null)
                        return await client.GetGenerationAsync(generation, cancellationToken: ct);
                    nonce = Guid.NewGuid().ToString("N");
                    var headers = new Metadata { { "haby-fixture-checkpoint", nonce } };
                    var start = timing.Clock.GetTimestamp();
                    var available = probeRemaining - timing.Clock.GetElapsedTime(budgetSampledAt, start);
                    var outcome = "Failed";
                    try
                    {
                        var reply = await client.GetGenerationAsync(generation,
                            headers, cancellationToken: ct);
                        outcome = "Returned";
                        return reply;
                    }
                    catch (Exception error) when (error is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
                    {
                        outcome = "Cancelled";
                        throw;
                    }
                    finally
                    {
                        var elapsed = timing.Clock.GetElapsedTime(start);
                        probeTiming = CheckpointProbeTiming(available, elapsed, outcome);
                    }
                }, token, noteDecision: value => decision = value,
                beforeInspect: probeEnabled ? value =>
                {
                    probeRemaining = value;
                    budgetSampledAt = timing.Clock.GetTimestamp();
                } : null);
        }
        finally
        {
            if (lastReply is not null)
                Console.WriteLine($"Q331 migration wait {step} {MigrationWaitEvidence(lastReply, submitted.SubmittedId)}");
            if (calls == 1 && readFirstTiming() is { } firstTiming)
                Console.WriteLine("Q331 migration wait-timing " + firstTiming);
            if (nonce is not null && probeTiming is not null)
                Console.WriteLine("Q331 migration checkpoint-probe " + probeTiming + " " + (readCheckpoint(nonce) ?? "Absent 0"));
            if (decision is { } recorded)
                Console.WriteLine($"Q331 migration wait-decision {recorded} {(calls > 1 ? 1 : 0)}");
        }
    }

    private static async Task ReadFailedSuccessorCheckpointAsync(ManifestOperator.ManifestOperatorClient client,
        GenerationRequest generation, WorkloadSubmissionProgress submitted,
        (TimeProvider Clock, Func<TimeSpan> Remaining) timing, Func<string, string> witness, CancellationToken token)
    {
        const int cap = 25000;
        if (token.IsCancellationRequested || !IsExactSuccessorSubmission(submitted, generation) ||
            timing.Remaining() < TimeSpan.FromMilliseconds(cap + AfterSuccessorWaitReserveMilliseconds)) return;
        var nonce = Guid.NewGuid().ToString("N");
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(cap), timing.Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
        var started = timing.Clock.GetTimestamp();
        var result = "Failed";
        try
        {
            var saved = await client.GetGenerationAsync(generation,
                new Metadata { { "haby-fixture-checkpoint-witness", nonce } }, cancellationToken: linked.Token);
            result = MatchesPublicWaitCheckpoint(saved, generation, submitted) &&
                (saved.Progress is null || MatchesSuccessorWaitProgress(saved, generation, submitted)) ? "Exact" : "Mismatch";
        }
        catch (Exception error) when (error is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
        {
            result = "Cancelled";
        }
        catch (RpcException) { }
        var elapsed = timing.Clock.GetElapsedTime(started);
        Console.WriteLine("Q331 migration checkpoint-witness " + CheckpointProbeTiming(TimeSpan.FromMilliseconds(cap), elapsed, result) +
            " " + witness(nonce));
    }

    internal static async Task<GenerationReadinessReply> WaitForSubmittedSuccessorAsync(
        GenerationRequest generation, WorkloadSubmissionProgress submitted,
        (TimeProvider Clock, Func<TimeSpan> Remaining) timing,
        Func<GenerationWaitRequest, CancellationToken, Task<GenerationReadinessReply>> wait,
        Func<CancellationToken, Task<CommitReply>> inspect, CancellationToken token, bool stagedOrdinary = false,
        Action<SuccessorWaitDecision>? noteDecision = null, Action<TimeSpan>? beforeInspect = null)
    {
        if (!IsExactSuccessorSubmission(submitted, generation))
            throw new InvalidOperationException("Successor Wait lacks exact submitted proof.");

        // The staged contour retains its existing default 30s request and only repeats when one full request fits.
        var maximumWait = stagedOrdinary ? 30000 : PreviousSourceSuccessorWaitMilliseconds;
        var minimumRepeat = stagedOrdinary ? maximumWait : PreviousSourceMinimumRepeatWaitMilliseconds;
        GenerationReadinessReply? previous = null;
        var stagedBareFirst = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var id = Guid.NewGuid().ToString(stagedOrdinary ? "D" : "N");
            var requestMilliseconds = maximumWait;
            var duringRepeat = TimeSpan.Zero;
            if (previous is not null)
            {
                duringRepeat = timing.Remaining() - TimeSpan.FromMilliseconds(AfterSuccessorWaitReserveMilliseconds);
                var available = duringRepeat.Ticks / TimeSpan.TicksPerMillisecond;
                if (available < minimumRepeat)
                {
                    noteDecision?.Invoke(SuccessorWaitDecision.RepeatBudget);
                    return previous;
                }
                requestMilliseconds = (int)Math.Min(requestMilliseconds, available);
                token.ThrowIfCancellationRequested();
                noteDecision?.Invoke(SuccessorWaitDecision.RepeatStarted);
            }
            using var repeatCap = stagedOrdinary && previous is not null ? new CancellationTokenSource(duringRepeat, timing.Clock) : null;
            using var repeat = repeatCap is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token, repeatCap.Token);
            var reply = await wait(new()
            {
                DeploymentId = generation.DeploymentId,
                Generation = generation.Generation,
                RequestId = id,
                Settings = new() { RequestMilliseconds = requestMilliseconds }
            }, repeat?.Token ?? token);
            (repeat?.Token ?? token).ThrowIfCancellationRequested();
            if (reply.RequestId != id || reply.Replayed)
                throw new InvalidOperationException("Successor Wait did not answer the current request.");

            var boundMember = reply.Total == 1 && reply.Members is
                [{ Subject: "Workload/worker/main", HasAttemptId: true, HasDeadlineUtc: true } member] &&
                member.AttemptId.Length != 0 && member.DeadlineUtc.Length != 0 ? member : null;
            if (HasExactMigrationCompletion(reply, submitted.SubmittedId, generation.Generation))
            {
                if (reply is not { Outcome: "observed", Stop: "Complete", CompletionReason: "applied" } ||
                    boundMember is not { Outcome: "Ready", Code: "ready" })
                    throw new InvalidOperationException("Successor Wait returned an invalid completion.");
                return reply;
            }

            if (stagedOrdinary && (stagedBareFirst || previous is not null && reply.Outcome != "observed") ||
                !CanContinueSuccessorWait(reply, boundMember, submitted, generation))
            {
                noteDecision?.Invoke(SuccessorWaitDecision.ReplyRejected);
                return reply;
            }

            stagedBareFirst = stagedOrdinary && reply.Outcome == "deadline";

            // Both the cadence and checkpoint read must leave time for a useful repeat and the delivery reserve.
            var probeBudget = timing.Remaining() - TimeSpan.FromMilliseconds(
                minimumRepeat + AfterSuccessorWaitReserveMilliseconds);
            var cadence = TimeSpan.FromSeconds(1);
            if (probeBudget <= cadence)
            {
                noteDecision?.Invoke(SuccessorWaitDecision.CadenceBudget);
                return reply;
            }
            var probeStarted = beforeInspect is null ? 0 : timing.Clock.GetTimestamp();
            using var reserve = new CancellationTokenSource(probeBudget, timing.Clock);
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(token, reserve.Token);

            CommitReply saved;
            var inspectInvoked = false;
            try
            {
                await Task.Delay(cadence, timing.Clock, probe.Token);
                probe.Token.ThrowIfCancellationRequested();
                inspectInvoked = true;
                beforeInspect?.Invoke(probeBudget - timing.Clock.GetElapsedTime(probeStarted));
                saved = await inspect(probe.Token);
            }
            catch (OperationCanceledException) when (reserve.IsCancellationRequested && !token.IsCancellationRequested)
            {
                noteDecision?.Invoke(inspectInvoked
                    ? SuccessorWaitDecision.CheckpointBudgetInspectInvoked
                    : SuccessorWaitDecision.CheckpointBudgetBeforeInspect);
                return reply;
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Cancelled &&
                reserve.IsCancellationRequested && !token.IsCancellationRequested)
            {
                noteDecision?.Invoke(inspectInvoked
                    ? SuccessorWaitDecision.CheckpointBudgetInspectInvoked
                    : SuccessorWaitDecision.CheckpointBudgetBeforeInspect);
                return reply;
            }
            catch (Exception error) when (noteDecision is not null)
            {
                noteDecision(error switch
                {
                    OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled } => SuccessorWaitDecision.CheckpointCanceled,
                    RpcException { StatusCode: StatusCode.DeadlineExceeded } => SuccessorWaitDecision.CheckpointDeadline,
                    _ => SuccessorWaitDecision.CheckpointFailed
                });
                throw;
            }

            token.ThrowIfCancellationRequested();
            if (reserve.IsCancellationRequested)
            {
                noteDecision?.Invoke(SuccessorWaitDecision.CheckpointBudgetInspectReturned);
                return reply;
            }
            if (!MatchesPublicWaitCheckpoint(saved, generation, submitted) ||
                ((!stagedOrdinary || stagedBareFirst) && saved.Progress is not null && !MatchesSuccessorWaitProgress(saved, generation, submitted)))
            {
                noteDecision?.Invoke(SuccessorWaitDecision.CheckpointMismatch);
                throw new InvalidOperationException("Successor Wait checkpoint is no longer current.");
            }
            previous = reply;
        }
    }

    internal static string CheckpointProbeTiming(TimeSpan remaining, TimeSpan elapsed, string outcome) =>
        FormattableString.Invariant($"{Math.Clamp((long)remaining.TotalMilliseconds, 0, 360000)} {Math.Clamp((long)elapsed.TotalMilliseconds, 0, 360000)} {outcome}");

    private static bool CanContinueSuccessorWait(GenerationReadinessReply reply, GenerationReadinessMember? member,
        WorkloadSubmissionProgress submitted, GenerationRequest generation)
    {
        if (reply.CurrentApplied || reply.RetirementCompleted) return false;
        if (reply.Outcome == "deadline")
            return !reply.HasSubmittedId && !reply.HasAppliedGeneration && !reply.CurrentReady &&
                !reply.HasStop && reply.Total == 0 && reply.Members.Count == 0 && reply.CompletionReason == "not-ready";

        return reply.Outcome == "observed" && reply.SubmittedId == submitted.SubmittedId &&
            (!reply.HasAppliedGeneration || reply.AppliedGeneration == generation.Generation - 1) &&
            member is { Budget: "Active" } &&
            (reply is { CurrentReady: false, CompletionReason: "not-ready", Stop: "CallLimit" or "RequestDeadline" } &&
                member is { Outcome: "Pending", Code: "rollout-pending" } ||
             reply is { CurrentReady: true, CompletionReason: "old-recipients-present", Stop: "Complete" } &&
                member is { Outcome: "Ready", Code: "ready" });
    }

    private static bool IsExactSuccessorSubmission(WorkloadSubmissionProgress? progress, GenerationRequest generation) =>
        progress is { Submission: "submitted", HasSubmittedId: true, Completed: 1, Total: 1, HasAppliedGeneration: true } &&
        progress.SubmittedId.Length != 0 && progress.ResourcesReadyId.Length != 0 &&
        progress.DeploymentId == generation.DeploymentId && progress.Generation == generation.Generation &&
        progress.DesiredGeneration == generation.Generation && progress.AppliedGeneration == generation.Generation - 1 &&
        progress.Members is [
        {
            Component: "worker", Workload: "main", Documents: "prepared", Identity: "confirmed",
            Publication: "published", Submission: "confirmed", RuntimeAuthority: "available", HasOperationId: true
        } member] &&
        member.OperationId.Length != 0;

    private static bool MatchesPublicWaitCheckpoint(CommitReply saved, GenerationRequest generation, WorkloadSubmissionProgress expected) =>
        saved is
        {
            Status: CommitStatus.Found, DesiredGeneration: { } desired,
            WorkloadStage: { Submission: "submitted", HasAppliedGeneration: true } stage, WorkloadSubmission: { } proof
        } &&
        desired.DeploymentId == generation.DeploymentId && desired.Generation == generation.Generation &&
        proof.DeploymentId == generation.DeploymentId && proof.Generation == generation.Generation &&
        proof.DesiredGeneration == generation.Generation && proof.HasAppliedGeneration &&
        proof.AppliedGeneration == stage.AppliedGeneration &&
        (proof.AppliedGeneration == generation.Generation - 1 || proof.AppliedGeneration == generation.Generation) &&
        proof.Submission == "submitted" && proof.SubmittedId == expected.SubmittedId &&
        proof.ResourcesReadyId == expected.ResourcesReadyId && proof.Completed == 1 && proof.Total == 1 &&
        proof.Members.Equals(expected.Members);

    // Public GetGeneration omits execution Progress for a noninitial staged generation.
    // If a projection supplies it, retain the consistency check alongside the public checkpoint.
    private static bool MatchesSuccessorWaitProgress(CommitReply saved, GenerationRequest generation,
        WorkloadSubmissionProgress submitted) =>
        saved is { Progress: { } progress, WorkloadSubmission: { } proof } &&
        progress.DeploymentId == generation.DeploymentId && progress.Generation == generation.Generation &&
        progress.DesiredGeneration == generation.Generation && progress.HasAppliedGeneration &&
        progress.AppliedGeneration == proof.AppliedGeneration &&
        progress.ResourcesReady?.CheckpointId == submitted.ResourcesReadyId;
}
