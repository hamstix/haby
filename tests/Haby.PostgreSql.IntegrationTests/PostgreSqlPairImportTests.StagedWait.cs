using System.Text.Json;
using Haby.Operator.Contracts;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    internal static WorkloadSubmissionProgress ReadStagedSubmission(JsonElement json)
    {
        var proof = new WorkloadSubmissionProgress
        {
            DeploymentId = RequiredString(json, "deploymentId"u8),
            Generation = json.GetProperty("generation"u8).GetInt64(),
            DesiredGeneration = json.GetProperty("desiredGeneration"u8).GetInt64(),
            ResourcesReadyId = RequiredString(json, "resourcesReadyId"u8),
            SubmittedId = RequiredString(json, "submittedId"u8),
            Submission = RequiredString(json, "submission"u8),
            Completed = json.GetProperty("completed"u8).GetInt32(),
            Total = json.GetProperty("total"u8).GetInt32()
        };
        if (json.TryGetProperty("appliedGeneration"u8, out var applied)) proof.AppliedGeneration = applied.GetInt64();
        var members = json.GetProperty("members"u8);
        if (members.GetArrayLength() != 1) throw new InvalidDataException("Staged Submit did not return one exact member.");
        var member = members[0];
        proof.Members.Add(new WorkloadSubmissionMember
        {
            Component = RequiredString(member, "component"u8), Workload = RequiredString(member, "workload"u8),
            Documents = RequiredString(member, "documents"u8), Identity = RequiredString(member, "identity"u8),
            Publication = RequiredString(member, "publication"u8), Submission = RequiredString(member, "submission"u8),
            RuntimeAuthority = RequiredString(member, "runtimeAuthority"u8), OperationId = RequiredString(member, "operationId"u8)
        });
        return proof;
    }

    internal static GenerationReadinessReply ReadStagedWait(JsonElement json, bool bareDeadline = false)
    {
        var reply = new GenerationReadinessReply
        {
            Outcome = bareDeadline ? "deadline" : "observed",
            RequestId = RequiredString(json, "requestId"u8),
            CurrentReady = json.GetProperty("currentReady"u8).GetBoolean(),
            CurrentApplied = json.GetProperty("currentApplied"u8).GetBoolean(),
            Replayed = json.GetProperty("replayed"u8).GetBoolean(),
            RetirementCompleted = json.GetProperty("retirementCompleted"u8).GetBoolean(),
            CompletionReason = RequiredString(json, "completionReason"u8),
            Total = json.GetProperty("total"u8).GetInt32()
        };
        if (json.TryGetProperty("stop"u8, out var stop)) reply.Stop = stop.GetString()!;
        if (json.TryGetProperty("submittedId"u8, out var submitted)) reply.SubmittedId = submitted.GetString()!;
        if (json.TryGetProperty("appliedGeneration"u8, out var applied)) reply.AppliedGeneration = applied.GetInt64();
        var members = json.GetProperty("members"u8);
        if (bareDeadline && reply.Total == 0 && members.GetArrayLength() == 0) return reply;
        if (bareDeadline || members.GetArrayLength() != 1) throw new InvalidDataException("Staged Wait did not return one exact member.");
        var member = members[0];
        var proof = new GenerationReadinessMember
        {
            Subject = RequiredString(member, "subject"u8), Budget = RequiredString(member, "budget"u8),
            Outcome = RequiredString(member, "outcome"u8), Code = RequiredString(member, "code"u8)
        };
        if (member.TryGetProperty("attemptId"u8, out var attempt)) proof.AttemptId = attempt.GetString()!;
        if (member.TryGetProperty("deadlineUtc"u8, out var deadline)) proof.DeadlineUtc = deadline.GetString()!;
        reply.Members.Add(proof);
        return reply;
    }

    internal static string StagedWaitIncompleteEvidence(GenerationReadinessReply reply, string submittedId, long generation,
        SuccessorWaitDecision? decision, bool repeatEntered)
    {
        var match = reply.HasSubmittedId && reply.SubmittedId == submittedId;
        var shape = reply switch
        {
            { Outcome: "deadline" } => "BareDeadline",
            { Outcome: "observed", CurrentReady: false, CompletionReason: "not-ready", Stop: "CallLimit" or "RequestDeadline",
                Members: [{ Subject: "Workload/worker/main", Outcome: "Pending", Code: "rollout-pending" }] } when match => "ObservedPending",
            { Outcome: "observed", CurrentReady: true, RetirementCompleted: false, CompletionReason: "old-recipients-present", Stop: "Complete",
                Members: [{ Subject: "Workload/worker/main", Outcome: "Ready", Code: "ready" }] } when match => "ObservedReadyRetirement",
            { Outcome: "observed" } => "ObservedOther",
            _ => "Other"
        };
        var cut = decision is SuccessorWaitDecision.ReplyRejected or SuccessorWaitDecision.CadenceBudget or
            SuccessorWaitDecision.CheckpointBudgetBeforeInspect or SuccessorWaitDecision.CheckpointBudgetInspectInvoked or
            SuccessorWaitDecision.CheckpointBudgetInspectReturned or SuccessorWaitDecision.RepeatBudget ? decision.ToString() : "Unknown";
        var exactApplied = reply.CurrentApplied && reply.HasAppliedGeneration && reply.AppliedGeneration == generation;
        return FormattableString.Invariant($"Q320 staged wait-incomplete {shape} {cut} {(repeatEntered ? 1 : 0)} {(match ? 1 : 0)} {(reply.CurrentReady ? 1 : 0)} {(reply.RetirementCompleted ? 1 : 0)} {(exactApplied ? 1 : 0)}");
    }

    private static string RequiredString(JsonElement json, ReadOnlySpan<byte> name) =>
        json.GetProperty(name).GetString() ?? throw new InvalidDataException("Staged operator reply lacks required evidence.");
}
