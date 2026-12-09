using System.Runtime.CompilerServices;
using System.Text.Json;
using Grpc.Core;
using Haby.Operator.Contracts;
using Haby.PostgreSql.IntegrationTests;

internal static class PreviousSourceSuccessorWaitControls
{
    private enum ProbeClockMode { CadenceOverrun, LateReturn }

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ObservationReply")]
    private static extern GenerationReadinessReply MapHostReply(Haby.Operator.Host.ManifestOperatorService? receiver,
        Haby.Application.GenerationReadinessResult result);

    internal static async Task Run()
    {
        await Check("actual Host Deadline DTO then Applied", "deadline", expectedCalls: 2,
            expectedDecision: SuccessorWaitDecision.RepeatStarted);
        await Check("public noninitial checkpoint has no execution progress", "deadline", expectedCalls: 2,
            omitProgress: true, expectedDecision: SuccessorWaitDecision.RepeatStarted);
        await Check("public noninitial checkpoint rejects foreign submitted ID", "deadline", omitProgress: true,
            changeSaved: x => x.WorkloadSubmission.SubmittedId = "foreign", rejected: true,
            expectedDecision: SuccessorWaitDecision.CheckpointMismatch);
        await Check("public noninitial checkpoint rejects stale stage", "deadline", omitProgress: true,
            changeSaved: x => x.WorkloadStage.AppliedGeneration = 0, rejected: true,
            expectedDecision: SuccessorWaitDecision.CheckpointMismatch);
        await Check("public noninitial checkpoint rejects absent stage", "deadline", omitProgress: true,
            changeSaved: x => x.WorkloadStage = null, rejected: true,
            expectedDecision: SuccessorWaitDecision.CheckpointMismatch);
        await Check("noncanonical Deadline shape refuses", "deadline", changeReply: x => x.AppliedGeneration = 1,
            expectedDecision: SuccessorWaitDecision.ReplyRejected);
        await Check("checkpoint RPC deadline", "deadline", probeFailure: StatusCode.DeadlineExceeded, rejected: true,
            expectedDecision: SuccessorWaitDecision.CheckpointDeadline);
        await Check("checkpoint RPC unavailable", "deadline", probeFailure: StatusCode.Unavailable, rejected: true,
            expectedDecision: SuccessorWaitDecision.CheckpointFailed);
        await Check("pending then old recipients then Applied", "pending", expectedCalls: 3);
        await Check("terminal refusal", "refused");
        await Check("unavailable", "unavailable");
        await Check("canceled", "canceled");
        await Check("terminal member", "pending", changeReply: x => x.Members[0].Code = "progress-deadline");
        await Check("expired member", "pending", changeReply: x => x.Members[0].Budget = "Expired");
        await Check("foreign submitted member", "pending", changeReply: x => x.SubmittedId = "foreign");
        await Check("replayed Wait", "pending", changeReply: x => x.Replayed = true, rejected: true);
        await Check("mismatched Wait echo", "pending", changeReply: x => x.RequestId = "foreign", rejected: true);
        await Check("foreign desired generation", "deadline", changeSaved: x => x.Progress.DesiredGeneration++, rejected: true);
        await Check("missing checkpoint", "deadline", changeSaved: x => x.WorkloadSubmission.ClearSubmittedId(), rejected: true,
            expectedDecision: SuccessorWaitDecision.CheckpointMismatch);
        await Check("different operation", "deadline", changeSaved: x => x.WorkloadSubmission.Members[0].OperationId = "foreign", rejected: true);
        await Check("hosted remainder narrows the repeat", "deadline", expectedCalls: 2,
            remainingBeforeProbe: 81556, remainingAtProbe: 77321.9, expectedRepeatMilliseconds: 37321);
        await Check("exact repeat floor is admitted", "deadline", expectedCalls: 2,
            remainingAtProbe: 75000, expectedRepeatMilliseconds: 35000);
        await Check("below repeat floor after inspecting", "deadline", remainingAtProbe: 74999.9, expectedDecision: SuccessorWaitDecision.RepeatBudget);
        await Check("insufficient before the cadence", "deadline", remainingBeforeProbe: 76000, expectedDecision: SuccessorWaitDecision.CadenceBudget);
        await Check("canceled while inspecting", "deadline", cancelAtProbe: true, rejected: true, expectedDecision: SuccessorWaitDecision.CheckpointCanceled);
        await Check("changed observation attempt retains submission", "pending", expectedCalls: 2, changeAttempt: true);
        await Check("cadence overrun never invokes the checkpoint", "deadline", probeClockMode: ProbeClockMode.CadenceOverrun,
            expectedDecision: SuccessorWaitDecision.CheckpointBudgetBeforeInspect);
        await Check("probe cannot spend Wait reserve", "deadline", stallProbe: true,
            expectedDecision: SuccessorWaitDecision.CheckpointBudgetInspectInvoked);
        await Check("checkpoint returns after the probe budget", "deadline", probeClockMode: ProbeClockMode.LateReturn,
            expectedDecision: SuccessorWaitDecision.CheckpointBudgetInspectReturned);
        Console.WriteLine("PASS configured PreviousSource successor Wait: 29 continuity, reserve and terminal controls");
        await Check("staged pending continues on exact submitted checkpoint", "pending", expectedCalls: 2, staged: true);
        await Check("staged first bare deadline continues on exact submitted checkpoint", "deadline", expectedCalls: 2, staged: true);
        await Check("staged bare deadline followed by pending never makes a third call", "deadline",
            expectedCalls: 2, staged: true, repeatIncomplete: true);
        await Check("staged bare deadline followed by another deadline never makes a third call", "deadline",
            expectedCalls: 2, staged: true, repeatIncomplete: true, repeatDeadline: true);
        await Check("staged bare deadline with terminal member evidence refuses", "deadline",
            changeReply: x => x.AppliedGeneration = 1, staged: true);
        await Check("staged bare deadline refuses foreign desired generation", "deadline",
            changeSaved: x => x.DesiredGeneration.Generation++, staged: true, rejected: true);
        await Check("staged bare deadline refuses changed operation", "deadline",
            changeSaved: x => x.WorkloadSubmission.Members[0].OperationId = "foreign", staged: true, rejected: true);
        await Check("staged bare deadline refuses unavailable checkpoint", "deadline",
            probeFailure: StatusCode.Unavailable, staged: true, rejected: true);
        await Check("staged bare deadline refuses without full Wait and delivery time", "deadline",
            remainingBeforeProbe: 71000, staged: true);
        await Check("staged bare deadline rechecks the full reserve after reading", "deadline",
            remainingAtProbe: 69999, staged: true);
        await Check("staged bare deadline probe cannot spend Wait reserve", "deadline", stallProbe: true, staged: true);
        await Check("staged foreign operation refuses before repeat", "pending",
            changeSaved: x => x.WorkloadSubmission.Members[0].OperationId = "foreign", rejected: true, staged: true);
        await Check("staged cadence cannot spend cleanup reserve", "pending", remainingAtProbe: 69999, staged: true);
        await Check("staged mismatched submitted ID cannot repeat", "pending", changeReply: x => x.SubmittedId = "foreign", staged: true);
        await Check("staged expired member does not renew", "pending", changeReply: x => x.Members[0].Budget = "Expired", staged: true);
        using var sample = JsonDocument.Parse("""
            {"requestId":"exact-request","currentReady":false,"currentApplied":false,"replayed":false,
             "retirementCompleted":false,"completionReason":"not-ready","total":1,"stop":"RequestDeadline",
             "submittedId":"exact-submitted","appliedGeneration":1,
             "members":[{"subject":"Workload/worker/main","budget":"Active","code":"rollout-pending",
                         "outcome":"Pending","attemptId":"current-attempt","deadlineUtc":"2026-12-07T10:00:00Z"}]}
            """);
        var read = PostgreSqlPairImportTests.ReadStagedWait(sample.RootElement);
        if (read.RequestId != "exact-request" || read.SubmittedId != "exact-submitted" ||
            read.AppliedGeneration != 1 || read.Stop != "RequestDeadline" || read.Members is not
                [{ Subject: "Workload/worker/main", Budget: "Active", Outcome: "Pending", AttemptId: "current-attempt" }])
            throw new InvalidOperationException("Staged CLI Wait omitted required live proof.");
        foreach (var cut in new[] { SuccessorWaitDecision.CadenceBudget, SuccessorWaitDecision.CheckpointBudgetBeforeInspect,
            SuccessorWaitDecision.CheckpointBudgetInspectInvoked, SuccessorWaitDecision.CheckpointBudgetInspectReturned,
            SuccessorWaitDecision.RepeatBudget })
        {
            var deadline = MapHostReply(null, new(Haby.Application.GenerationReadinessOutcome.Deadline, "private-request"));
            if (PostgreSqlPairImportTests.StagedWaitIncompleteEvidence(deadline, "private-submitted", 2, cut, false) !=
                $"Q320 staged wait-incomplete BareDeadline {cut} 0 0 0 0 0")
                throw new InvalidOperationException("Staged deadline cutoff receipt differs.");
        }
        if (PostgreSqlPairImportTests.StagedWaitIncompleteEvidence(read, "exact-submitted", 2, SuccessorWaitDecision.ReplyRejected, true) !=
            "Q320 staged wait-incomplete ObservedPending ReplyRejected 1 1 0 0 0")
            throw new InvalidOperationException("Staged repeated Pending receipt differs.");
        read.CurrentReady = true;
        read.Stop = "Complete";
        read.CompletionReason = "old-recipients-present";
        read.Members[0].Outcome = "Ready";
        read.Members[0].Code = "ready";
        if (PostgreSqlPairImportTests.StagedWaitIncompleteEvidence(read, "exact-submitted", 2, SuccessorWaitDecision.ReplyRejected, true) !=
            "Q320 staged wait-incomplete ObservedReadyRetirement ReplyRejected 1 1 1 0 0" ||
            PostgreSqlPairImportTests.StagedWaitIncompleteEvidence(read, "private-submitted", 2, (SuccessorWaitDecision)100, false) !=
            "Q320 staged wait-incomplete ObservedOther Unknown 0 0 1 0 0")
            throw new InvalidOperationException("Staged retirement or mismatch receipt differs.");
        Console.WriteLine("PASS configured staged ordinary Wait: exact checkpoint, fresh request, deadline and terminal controls");

        static async Task Check(string name, string first, int expectedCalls = 1,
            Action<GenerationReadinessReply>? changeReply = null, Action<CommitReply>? changeSaved = null,
            double remainingBeforeProbe = 100000, double remainingAtProbe = 100000, int expectedRepeatMilliseconds = 42000,
            bool cancelAtProbe = false, bool changeAttempt = false, bool rejected = false, bool stallProbe = false, bool staged = false,
            SuccessorWaitDecision? expectedDecision = null, StatusCode? probeFailure = null, bool omitProgress = false,
            ProbeClockMode? probeClockMode = null, bool repeatIncomplete = false, bool repeatDeadline = false)
        {
            var generation = new GenerationRequest { DeploymentId = "test-deployment", Generation = 2 };
            var submitted = new WorkloadSubmissionProgress
            {
                DeploymentId = generation.DeploymentId,
                Generation = 2,
                DesiredGeneration = 2,
                AppliedGeneration = 1,
                Submission = "submitted",
                ResourcesReadyId = "test-resources-ready",
                SubmittedId = "test-submitted",
                Completed = 1,
                Total = 1
            };
            submitted.Members.Add(new WorkloadSubmissionMember
            {
                Component = "worker",
                Workload = "main",
                Documents = "prepared",
                Identity = "confirmed",
                Publication = "published",
                Submission = "confirmed",
                RuntimeAuthority = "available",
                OperationId = "test-operation"
            });
            var saved = new CommitReply
            {
                Status = CommitStatus.Found,
                DesiredGeneration = new() { DeploymentId = generation.DeploymentId, Generation = generation.Generation },
                Progress = new()
                {
                    DeploymentId = generation.DeploymentId,
                    Generation = 2,
                    DesiredGeneration = 2,
                    AppliedGeneration = 1,
                    ResourcesReady = new() { CheckpointId = submitted.ResourcesReadyId }
                },
                WorkloadStage = new() { Submission = "submitted", AppliedGeneration = 1 },
                WorkloadSubmission = submitted.Clone()
            };
            if (staged || omitProgress) saved.Progress = null;
            using var cancel = new CancellationTokenSource();
            var requests = new HashSet<string>();
            var inspected = 0;
            var remaining = stallProbe || probeClockMode is not null ? 77000 : remainingBeforeProbe;
            var clock = probeClockMode is null ? null : new MigrationPodSnapshotControls.ManualClock();
            SuccessorWaitDecision? decision = null;
            var observed = PostgreSqlPairImportTests.WaitForSubmittedSuccessorAsync(generation, submitted,
                ((TimeProvider?)clock ?? TimeProvider.System, () => TimeSpan.FromMilliseconds(remaining)), (request, token) =>
                {
                    if (request.DeploymentId != generation.DeploymentId || request.Generation != 2 ||
                        request.Settings.RequestMilliseconds != (staged ? 30000 : requests.Count == 0 ? 42000 : expectedRepeatMilliseconds) ||
                        (staged && requests.Count > 0 ? !token.CanBeCanceled || token == cancel.Token : token != cancel.Token) || !requests.Add(request.RequestId))
                        throw new Exception("Wait changed frozen scope, settings, token or request ID policy.");
                    var result = new GenerationReadinessReply { RequestId = request.RequestId, CompletionReason = "not-ready" };
                    if (requests.Count == 1 && first != "pending")
                    {
                        result = first == "deadline" ? MapHostReply(null,
                            new(Haby.Application.GenerationReadinessOutcome.Deadline, request.RequestId)) : result;
                        if (first != "deadline") result.Outcome = first;
                    }
                    else if (repeatDeadline && requests.Count == 2)
                    {
                        result = MapHostReply(null, new(Haby.Application.GenerationReadinessOutcome.Deadline, request.RequestId));
                    }
                    else
                    {
                        var applied = requests.Count == expectedCalls && requests.Count > 1 && !repeatIncomplete;
                        var recipientsPending = requests.Count == 2 && !applied;
                        result.Outcome = "observed";
                        result.Stop = applied || recipientsPending ? "Complete" : "CallLimit";
                        result.SubmittedId = submitted.SubmittedId;
                        result.Total = 1;
                        result.CurrentReady = applied || recipientsPending;
                        result.CompletionReason = applied ? "applied" : recipientsPending ? "old-recipients-present" : "not-ready";
                        result.Members.Add(new GenerationReadinessMember
                        {
                            Subject = "Workload/worker/main",
                            AttemptId = changeAttempt && applied ? "foreign" : "test-attempt",
                            DeadlineUtc = "2026-12-07T10:00:00Z",
                            Budget = "Active",
                            Outcome = result.CurrentReady ? "Ready" : "Pending",
                            Code = result.CurrentReady ? "ready" : "rollout-pending"
                        });
                        if (applied)
                        {
                            result.CurrentApplied = true;
                            result.RetirementCompleted = true;
                            result.AppliedGeneration = 2;
                        }
                    }
                    if (requests.Count == 1) changeReply?.Invoke(result);
                    return Task.FromResult(result);
                }, async token =>
                {
                    if (!token.CanBeCanceled || token == cancel.Token || ++inspected != requests.Count)
                        throw new Exception("Successor checkpoint probe lacks a bounded linked cancellation token.");
                    if (stallProbe)
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    if (probeClockMode == ProbeClockMode.LateReturn) clock!.Advance(TimeSpan.FromSeconds(2));
                    remaining = remainingAtProbe;
                    if (probeFailure is { } status)
                        throw new RpcException(new Status(status, "protected-checkpoint-sentinel"));
                    if (cancelAtProbe)
                    {
                        cancel.Cancel();
                        token.ThrowIfCancellationRequested();
                    }
                    changeSaved?.Invoke(saved);
                    return saved;
                }, cancel.Token, stagedOrdinary: staged, noteDecision: staged ? null : value => decision = value);
            if (clock is not null)
                clock.Advance(TimeSpan.FromSeconds(probeClockMode == ProbeClockMode.CadenceOverrun ? 3 : 1));
            try
            {
                var reply = await observed.WaitAsync(TimeSpan.FromSeconds(8));
                if (rejected || reply.CurrentApplied != (expectedCalls > 1 && !repeatIncomplete))
                    throw new Exception("Unexpected successor Wait result: " + name);
            }
            catch (Exception error) when (error is InvalidOperationException or OperationCanceledException or RpcException)
            {
                if (!rejected) throw;
            }
            var expectedReads = expectedCalls - 1;
            if (expectedCalls == 1 && (changeSaved is not null || remainingAtProbe != 100000 || cancelAtProbe || stallProbe || probeFailure is not null || probeClockMode == ProbeClockMode.LateReturn))
                expectedReads++;
            if (requests.Count != expectedCalls || inspected != expectedReads)
                throw new InvalidOperationException("Unexpected successor Wait call/read count: " + name);
            if (expectedDecision is not null && decision != expectedDecision)
                throw new InvalidOperationException("Unexpected closed successor Wait decision: " + name);
        }
    }
}
