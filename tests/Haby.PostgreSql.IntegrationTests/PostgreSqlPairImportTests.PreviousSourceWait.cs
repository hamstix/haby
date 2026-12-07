using Grpc.Core;
using Haby.Operator.Contracts;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    private static async Task<GenerationReadinessReply> WaitPreviousSourceSuccessorAsync(
        ManifestOperator.ManifestOperatorClient client, GenerationRequest generation, WorkloadSubmissionProgress submitted,
        (TimeProvider Clock, Func<TimeSpan> Remaining) timing,
        Func<Func<Task<GenerationReadinessReply>>, Task<GenerationReadinessReply>> diagnoseFirst,
        Func<string?> readFirstTiming, CancellationToken token)
    {
        const string step = "successor";
        Console.WriteLine("Q331 migration wait successor entry");
        var calls = 0;
        GenerationReadinessReply? lastReply = null;
        try
        {
            return await WaitForPreviousSourceSuccessorAsync(generation, submitted, timing,
                async (request, ct) =>
                {
                    lastReply = null;
                    Task<GenerationReadinessReply> Call() => client.WaitGenerationAsync(request, cancellationToken: ct).ResponseAsync;
                    lastReply = await CallMigrationWaitAsync(() => ++calls == 1 ? diagnoseFirst(Call) : Call(), step);
                    return lastReply;
                },
                ct => client.GetGenerationAsync(generation, cancellationToken: ct).ResponseAsync, token);
        }
        finally
        {
            if (lastReply is not null)
                Console.WriteLine($"Q331 migration wait {step} {MigrationWaitEvidence(lastReply, submitted.SubmittedId)}");
            if (calls == 1 && readFirstTiming() is { } firstTiming)
                Console.WriteLine("Q331 migration wait-timing " + firstTiming);
        }
    }

    internal static async Task<GenerationReadinessReply> WaitForPreviousSourceSuccessorAsync(
        GenerationRequest generation, WorkloadSubmissionProgress submitted,
        (TimeProvider Clock, Func<TimeSpan> Remaining) timing,
        Func<GenerationWaitRequest, CancellationToken, Task<GenerationReadinessReply>> wait,
        Func<CancellationToken, Task<CommitReply>> inspect, CancellationToken token)
    {
        if (!IsExactSuccessorSubmission(submitted, generation))
            throw new InvalidOperationException("Successor Wait lacks exact submitted proof.");

        while (true)
        {
            token.ThrowIfCancellationRequested();
            var id = Guid.NewGuid().ToString("N");
            var reply = await wait(new()
            {
                DeploymentId = generation.DeploymentId,
                Generation = generation.Generation,
                RequestId = id,
                Settings = MigrationWaitSettings(AdoptionSource.PreviousSource, successor: true)
            }, token);
            token.ThrowIfCancellationRequested();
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

            if (!CanContinueSuccessorWait(reply, boundMember, submitted, generation))
                return reply;

            // Both the cadence and checkpoint read must leave the established Wait and delivery reserve intact.
            var probeBudget = timing.Remaining() - TimeSpan.FromMilliseconds(
                PreviousSourceSuccessorWaitMilliseconds + PreviousSourceAfterWaitReserveMilliseconds);
            var cadence = TimeSpan.FromSeconds(1);
            if (probeBudget <= cadence) return reply;
            using var reserve = new CancellationTokenSource(probeBudget, timing.Clock);
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(token, reserve.Token);

            CommitReply saved;
            try
            {
                await Task.Delay(cadence, timing.Clock, probe.Token);
                saved = await inspect(probe.Token);
            }
            catch (OperationCanceledException) when (reserve.IsCancellationRequested && !token.IsCancellationRequested)
            {
                return reply;
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Cancelled &&
                reserve.IsCancellationRequested && !token.IsCancellationRequested)
            {
                return reply;
            }

            token.ThrowIfCancellationRequested();
            if (reserve.IsCancellationRequested) return reply;
            if (!MatchesSuccessorWaitCheckpoint(saved, generation, submitted))
                throw new InvalidOperationException("Successor Wait checkpoint is no longer current.");
            if (MigrationSuccessorWaitAdmissionFailure(timing.Remaining, token) is not null)
                return reply;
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

    private static bool MatchesSuccessorWaitCheckpoint(CommitReply saved, GenerationRequest generation,
        WorkloadSubmissionProgress submitted) =>
        saved is
        {
            Status: CommitStatus.Found, DesiredGeneration: { } desired, Progress: { } progress,
            WorkloadSubmission: { } proof
        } &&
        desired.DeploymentId == generation.DeploymentId && desired.Generation == generation.Generation &&
        progress.DeploymentId == generation.DeploymentId && progress.Generation == generation.Generation &&
        progress.DesiredGeneration == generation.Generation && progress.HasAppliedGeneration &&
        (progress.AppliedGeneration == generation.Generation - 1 || progress.AppliedGeneration == generation.Generation) &&
        progress.ResourcesReady?.CheckpointId == submitted.ResourcesReadyId &&
        proof.DeploymentId == generation.DeploymentId && proof.Generation == generation.Generation &&
        proof.DesiredGeneration == generation.Generation && proof.HasAppliedGeneration &&
        proof.AppliedGeneration == progress.AppliedGeneration && proof.Submission == "submitted" &&
        proof.SubmittedId == submitted.SubmittedId && proof.ResourcesReadyId == submitted.ResourcesReadyId &&
        proof.Completed == submitted.Completed && proof.Total == submitted.Total && proof.Members.Equals(submitted.Members);
}
