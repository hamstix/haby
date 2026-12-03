using Haby.Operator.Contracts;
using Haby.PostgreSql.IntegrationTests;

internal static class DirectMigrationContinuationControls
{
    internal static async Task Run()
    {
        foreach (var source in new[] { AdoptionSource.HabyDelivery, AdoptionSource.PreviousSource })
            if (PostgreSqlPairImportTests.MigrationSubmissionOption(source) != (source == AdoptionSource.PreviousSource
                ? "--Haby:WorkloadSubmission:RequestMilliseconds=105000"
                : "--Haby:WorkloadSubmission:RequestMilliseconds=75000"))
                throw new InvalidOperationException("Migration fixture request setting differs.");
        Console.WriteLine("PASS configured migration Host submission setting: PreviousSource 105000ms, Direct 75000ms");
        await Check("eligible", expectedInspection: 1, expectedSubmit: 1);
        await Check("wrong-phase", first: x => x.Stage = "Identity");
        await Check("wrong-reason", first: x => x.Reason = "input-unavailable");
        await Check("wrong-outcome", first: x => x.Outcome = "stopped");
        await Check("missing-inspection", first: x => x.RequiresInspection = false);
        await Check("missing-reply-proof", first: x => x.Progress = null);
        await Check("wrong-reply-checkpoint", first: x => x.Progress.ResourcesReadyId = "different");
        await Check("no-handoff", request: x => x.AdoptionManagerHandoff = false);
        await Check("closed-outer-window", cancelled: true);
        await Check("read-not-found", persisted: x => x.Status = CommitStatus.GenerationNotFound, expectedInspection: 1);
        await Check("stale-resource-proof", persisted: x => x.Progress.ResourcesReady.CheckpointId = "stale", expectedInspection: 1);
        await Check("wrong-frozen-fingerprint", persisted: x => x.Progress.ResourcesReady.InputFingerprint = "other", expectedInspection: 1);
        await Check("stale-submission-proof", persisted: x => x.WorkloadSubmission.ResourcesReadyId = "stale", expectedInspection: 1);
        await Check("other-deployment", persisted: x => x.WorkloadSubmission.DeploymentId = "other", expectedInspection: 1);
        await Check("superseded", persisted: x => x.WorkloadSubmission.DesiredGeneration++, expectedInspection: 1);
        await Check("already-applied", persisted: x => x.WorkloadSubmission.AppliedGeneration = 1, expectedInspection: 1);
        await Check("already-submitted", persisted: x => x.WorkloadSubmission.SubmittedId = "submitted", expectedInspection: 1);
        await Check("missing-member", persisted: x => x.WorkloadSubmission.Members.Clear(), expectedInspection: 1);
        await Check("wrong-member", persisted: x => x.WorkloadSubmission.Members[0].Workload = "other", expectedInspection: 1);
        await Check("permission-unavailable", persisted: x => x.WorkloadSubmission.Members[0].RuntimeAuthority = "revoked", expectedInspection: 1);
        await Check("no-publication", persisted: x => x.WorkloadSubmission.Members[0].Publication = "partial", expectedInspection: 1);
        await Check("target-intent", persisted: x => x.WorkloadSubmission.Members[0].OperationId = "intent", expectedInspection: 1);
        await Check("target-preparing-projects-pending", persisted: x => { x.WorkloadSubmission.Members[0].Submission = "pending"; x.WorkloadSubmission.Members[0].OperationId = "intent"; }, expectedInspection: 1);
        await Check("target-uncertain", persisted: x => x.WorkloadSubmission.Members[0].Submission = "uncertain", expectedInspection: 1);
        await Check("cancelled-during-inspection", cancelDuringInspection: true, expectedInspection: 1);
        await Check("second-failure-not-retried", secondFails: true, expectedInspection: 1, expectedSubmit: 1);
        Console.WriteLine("PASS configured direct migration continuation controls: 26 deterministic cases");
    }

    private static async Task Check(string name, Action<GenerationRequest>? request = null, Action<WorkloadSubmissionReply>? first = null,
        Action<CommitReply>? persisted = null, bool cancelled = false, bool cancelDuringInspection = false,
        bool secondFails = false, int expectedInspection = 0, int expectedSubmit = 0)
    {
        var generation = new GenerationRequest { DeploymentId = "deployment", Generation = 1, AdoptionManagerHandoff = true };
        var progress = new WorkloadSubmissionProgress
        {
            DeploymentId = generation.DeploymentId, Generation = generation.Generation, DesiredGeneration = generation.Generation,
            ResourcesReadyId = "checkpoint", Submission = "partial", Total = 1
        };
        progress.Members.Add(new WorkloadSubmissionMember
        {
            Component = "worker", Workload = "main", Documents = "prepared", Identity = "confirmed",
            Publication = "published", RuntimeAuthority = "available", Submission = "notAttempted"
        });
        var reply = new WorkloadSubmissionReply
        {
            Outcome = "cancelled", Stage = "Deployment", Reason = "cancelled", RequiresInspection = true, Progress = progress.Clone()
        };
        var checkpoint = new ResourceStageCheckpointSummary { CheckpointId = "checkpoint", InputFingerprint = "fingerprint" };
        var saved = new CommitReply
        {
            Status = CommitStatus.Found, WorkloadSubmission = progress,
            Progress = new() { ResourcesReady = checkpoint.Clone(), DeploymentId = generation.DeploymentId,
                Generation = generation.Generation, DesiredGeneration = generation.Generation }
        };
        var second = new WorkloadSubmissionReply { Outcome = secondFails ? "cancelled" : "submitted" };
        request?.Invoke(generation);
        first?.Invoke(reply);
        persisted?.Invoke(saved);
        using var outer = new CancellationTokenSource();
        if (cancelled) outer.Cancel();
        var inspections = 0;
        var submissions = 0;
        var actual = await DirectMigrationContinuation.RunAsync(reply, generation, checkpoint,
            _ =>
            {
                inspections++;
                if (cancelDuringInspection) outer.Cancel();
                return Task.FromResult(saved);
            },
            _ =>
            {
                submissions++;
                return Task.FromResult(second);
            }, outer.Token);
        if (!ReferenceEquals(actual, expectedSubmit == 1 ? second : reply) || inspections != expectedInspection ||
            submissions != expectedSubmit)
            throw new InvalidOperationException("Direct migration continuation control failed: " + name);
    }
}
