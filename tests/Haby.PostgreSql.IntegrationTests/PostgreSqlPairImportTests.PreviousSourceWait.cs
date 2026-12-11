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
    internal const int StagedInitialWaitMilliseconds = 30000;
    internal const int StagedSuccessorWaitMilliseconds = 55000;
    private const int StagedObservationMilliseconds = 60000;
    private const int SuccessorWaitTransportMilliseconds = 2000;

    private sealed class SuccessorWaitDispatchBudgetException()
        : InvalidOperationException("Successor Wait lacks its request and delivery reserve.");

    private static async Task<GenerationReadinessReply> WaitPreviousSourceSuccessorAsync(
        ManifestOperator.ManifestOperatorClient client, GenerationRequest generation, WorkloadSubmissionProgress submitted,
        (TimeProvider Clock, Func<TimeSpan> Remaining) timing,
        Func<Func<Task<GenerationReadinessReply>>, Task<GenerationReadinessReply>> diagnoseFirst,
        Func<string?> readFirstTiming, Func<Func<Task<GenerationReadinessReply>>, Task<GenerationReadinessReply>> diagnoseRepeat,
        Func<string, string?> readRepeatTiming, CancellationToken token)
    {
        const string step = "successor";
        Console.WriteLine("Q331 migration wait successor entry");
        var calls = 0;
        GenerationReadinessReply? lastReply = null;
        string? lastRequest = null;
        SuccessorWaitDecision? decision = null;
        (bool Inspect, int Milliseconds)? checkpointBudget = null;
        try
        {
            return await WaitForSubmittedSuccessorAsync(generation, submitted, timing,
                async (request, ct, checkDispatch) =>
                {
                    Task<GenerationReadinessReply> Call()
                    {
                        checkDispatch();
                        lastReply = null;
                        lastRequest = request.RequestId;
                        calls++;
                        return client.WaitGenerationAsync(request, cancellationToken: ct).ResponseAsync;
                    }
                    lastReply = await CallMigrationWaitAsync(() => calls == 0 ? diagnoseFirst(Call) : diagnoseRepeat(Call), step);
                    return lastReply;
                },
                ct => client.GetGenerationAsync(generation, cancellationToken: ct).ResponseAsync, token,
                noteDecision: value => decision = value,
                noteCheckpointBudget: sample => checkpointBudget = sample is { } current
                    ? (current.Inspect, (int)Math.Clamp(current.Remaining.TotalMilliseconds, 0, 445000)) : null);
        }
        finally
        {
            if (lastReply is not null)
                Console.WriteLine($"Q331 migration wait {step} {MigrationWaitEvidence(lastReply, submitted.SubmittedId)}");
            if (calls == 1 && readFirstTiming() is { } firstTiming)
                Console.WriteLine("Q331 migration wait-timing " + firstTiming);
            if (calls is >= 2 and <= 445 && lastRequest is not null && lastReply is { Outcome: "deadline", Replayed: false } &&
                lastReply.RequestId == lastRequest && readRepeatTiming(lastRequest) is { } repeatTiming)
                Console.WriteLine($"Q331 migration wait-timing Repeat {calls} {repeatTiming}");
            if (decision is { } recorded)
            {
                var budget = (recorded, checkpointBudget) switch
                {
                    (SuccessorWaitDecision.CadenceBudget, (false, <= 1000 and var milliseconds)) => $" Budget Cadence {milliseconds}",
                    (SuccessorWaitDecision.CheckpointBudgetInspectInvoked, (true, var milliseconds)) => $" Budget Inspect {milliseconds}",
                    _ => ""
                };
                Console.WriteLine($"Q331 migration wait-decision {recorded} {(calls > 1 ? 1 : 0)}{budget}");
            }
        }
    }

    internal static async Task<GenerationReadinessReply> WaitForSubmittedSuccessorAsync(
        GenerationRequest generation, WorkloadSubmissionProgress submitted,
        (TimeProvider Clock, Func<TimeSpan> Remaining) timing,
        Func<GenerationWaitRequest, CancellationToken, Action, Task<GenerationReadinessReply>> wait,
        Func<CancellationToken, Task<CommitReply>> inspect, CancellationToken token, bool stagedOrdinary = false,
        Action<SuccessorWaitDecision>? noteDecision = null, Action<(bool Inspect, TimeSpan Remaining)?>? noteCheckpointBudget = null)
    {
        if (!IsExactSuccessorSubmission(submitted, generation))
            throw new InvalidOperationException("Successor Wait lacks exact submitted proof.");

        var stagedStarted = stagedOrdinary ? timing.Clock.GetTimestamp() : 0;
        var maximumWait = stagedOrdinary ? StagedSuccessorWaitMilliseconds : PreviousSourceSuccessorWaitMilliseconds;
        var minimumRepeat = stagedOrdinary ? StagedInitialWaitMilliseconds : PreviousSourceMinimumRepeatWaitMilliseconds;
        var deliveryReserve = TimeSpan.FromMilliseconds(AfterSuccessorWaitReserveMilliseconds);
        var transport = TimeSpan.FromMilliseconds(SuccessorWaitTransportMilliseconds);

        TimeSpan StagedWallRemaining()
        {
            var observation = TimeSpan.FromMilliseconds(StagedObservationMilliseconds) - timing.Clock.GetElapsedTime(stagedStarted);
            var functional = timing.Remaining() - deliveryReserve;
            return observation < functional ? observation : functional;
        }
        GenerationReadinessReply? previous = null;
        var stagedBareFirst = false;
        while (true)
        {
            noteCheckpointBudget?.Invoke(null);
            token.ThrowIfCancellationRequested();
            var id = Guid.NewGuid().ToString(stagedOrdinary ? "D" : "N");
            TimeSpan WallRemaining() => stagedOrdinary ? StagedWallRemaining() : timing.Remaining() - deliveryReserve;
            var minimum = !stagedOrdinary && previous is null ? PreviousSourceMinimumFirstWaitMilliseconds : minimumRepeat;
            var available = (WallRemaining() - transport).Ticks / TimeSpan.TicksPerMillisecond;
            if (available < minimum)
            {
                if (previous is null) throw new SuccessorWaitDispatchBudgetException();
                noteDecision?.Invoke(SuccessorWaitDecision.RepeatBudget);
                return previous;
            }
            var requestMilliseconds = stagedOrdinary && previous is not null ? minimumRepeat : (int)Math.Min(maximumWait, available);
            var request = new GenerationWaitRequest
            {
                DeploymentId = generation.DeploymentId,
                Generation = generation.Generation,
                RequestId = id,
                Settings = new() { RequestMilliseconds = requestMilliseconds }
            };
            var required = TimeSpan.FromMilliseconds(requestMilliseconds) + transport;
            var armedAt = timing.Clock.GetTimestamp();
            var clientDeadline = required;
            using var waitCap = new CancellationTokenSource(required, timing.Clock);
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token, waitCap.Token);
            var waitToken = bounded.Token;
            void CheckDispatch()
            {
                waitToken.ThrowIfCancellationRequested();
                var remaining = WallRemaining();
                var dispatchAvailable = (remaining - transport).Ticks / TimeSpan.TicksPerMillisecond;
                if (dispatchAvailable < (stagedOrdinary ? requestMilliseconds : minimum))
                    throw new SuccessorWaitDispatchBudgetException();
                if (!stagedOrdinary)
                {
                    var elapsed = timing.Clock.GetElapsedTime(armedAt);
                    var prearmedRemaining = clientDeadline - elapsed;
                    var actual = Math.Min(dispatchAvailable, prearmedRemaining.Ticks / TimeSpan.TicksPerMillisecond);
                    if (actual < minimum) throw new SuccessorWaitDispatchBudgetException();
                    request.Settings.RequestMilliseconds = (int)Math.Min(requestMilliseconds, actual);
                    var selected = TimeSpan.FromMilliseconds(request.Settings.RequestMilliseconds) + transport;
                    clientDeadline = elapsed + TimeSpan.FromTicks(Math.Min(selected.Ticks, prearmedRemaining.Ticks));
                    var timerRemaining = clientDeadline - timing.Clock.GetElapsedTime(armedAt);
                    if (timerRemaining <= TimeSpan.Zero) throw new SuccessorWaitDispatchBudgetException();
                    waitCap.CancelAfter(timerRemaining);
                }
                if (previous is not null) noteDecision?.Invoke(SuccessorWaitDecision.RepeatStarted);
            }
            GenerationReadinessReply reply;
            try
            {
                if (stagedOrdinary) CheckDispatch();
                reply = await wait(request, waitToken, CheckDispatch);
            }
            catch (SuccessorWaitDispatchBudgetException) when (previous is not null)
            {
                noteDecision?.Invoke(SuccessorWaitDecision.RepeatBudget);
                return previous;
            }
            waitToken.ThrowIfCancellationRequested();
            if (!stagedOrdinary && timing.Clock.GetElapsedTime(armedAt) >= clientDeadline)
                throw new InvalidOperationException("Successor Wait exceeded its selected client deadline.");
            if (WallRemaining() <= TimeSpan.Zero)
                throw new InvalidOperationException("Successor Wait exceeded its observation or delivery reserve.");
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

            if (stagedOrdinary && previous is not null ||
                !CanContinueSuccessorWait(reply, boundMember, submitted, generation))
            {
                noteDecision?.Invoke(SuccessorWaitDecision.ReplyRejected);
                return reply;
            }

            stagedBareFirst = stagedOrdinary && reply.Outcome == "deadline";

            // Both the cadence and checkpoint read must leave time for a useful repeat and the delivery reserve.
            var probeBudget = (WallRemaining() - transport) -
                TimeSpan.FromMilliseconds(minimumRepeat);
            var cadence = TimeSpan.FromSeconds(1);
            noteCheckpointBudget?.Invoke((false, probeBudget));
            if (probeBudget <= cadence)
            {
                noteDecision?.Invoke(SuccessorWaitDecision.CadenceBudget);
                return reply;
            }
            var probeStarted = noteCheckpointBudget is null ? 0 : timing.Clock.GetTimestamp();
            using var reserve = new CancellationTokenSource(probeBudget, timing.Clock);
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(token, reserve.Token);

            CommitReply saved;
            var inspectInvoked = false;
            try
            {
                await Task.Delay(cadence, timing.Clock, probe.Token);
                probe.Token.ThrowIfCancellationRequested();
                inspectInvoked = true;
                noteCheckpointBudget?.Invoke((true, probeBudget - timing.Clock.GetElapsedTime(probeStarted)));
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
