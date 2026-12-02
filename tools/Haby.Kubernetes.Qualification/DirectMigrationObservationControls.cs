using Haby.Operator.Contracts;
using Haby.PostgreSql.IntegrationTests;

internal static class DirectMigrationObservationControls
{
    internal static async Task Run()
    {
        await Check("observed", calls: 1, match: true);
        await Check("missing-first-hint", first: x => x.Progress = null);
        await Check("earlier-stage", first: x => x.Stage = "Identity");
        await Check("no-handoff", request: x => x.AdoptionManagerHandoff = false);
        await Check("closed-window", cancelled: true);
        await Check("public-not-found", saved: x => x.Status = CommitStatus.GenerationNotFound, calls: 1);
        await Check("other-deployment", saved: x => x.WorkloadSubmission.DeploymentId = "other", calls: 1);
        await Check("superseded", saved: x => x.WorkloadSubmission.DesiredGeneration++, calls: 1);
        await Check("stale-checkpoint", saved: x => x.Progress.ResourcesReady.CheckpointId = "other", calls: 1);
        await Check("stale-fingerprint", saved: x => x.Progress.ResourcesReady.InputFingerprint = "other", calls: 1);
        await Check("applied", saved: x => x.WorkloadSubmission.AppliedGeneration = 1, calls: 1);
        await Check("terminal-without-checkpoint", saved: x => x.WorkloadSubmission.ClearSubmittedId(), calls: 1);
        await Check("different-submitted-checkpoint", saved: x => x.WorkloadSubmission.SubmittedId = "other", calls: 1);
        await Check("partial", saved: x => x.WorkloadSubmission.Submission = "partial", calls: 1);
        await Check("uncertain", saved: x => x.WorkloadSubmission.Members[0].Submission = "uncertain", calls: 1);
        await Check("missing-operation", saved: x => x.WorkloadSubmission.Members[0].ClearOperationId(), calls: 1);
        await Check("unknown-member", saved: x => x.WorkloadSubmission.Members[0].Workload = "other", calls: 1);
        await Check("unavailable-authority", saved: x => x.WorkloadSubmission.Members[0].RuntimeAuthority = "revoked", calls: 1);
        await Check("closed-during-read", cancelDuringRead: true, calls: 1);
        Console.WriteLine("PASS configured direct migration observation controls: 19 deterministic cases");
        var wait = new GenerationReadinessReply
        {
            Outcome = "observed", Stop = "Complete", CurrentReady = true, CurrentApplied = true,
            RetirementCompleted = true, SubmittedId = "protected-checkpoint-sentinel"
        };
        wait.Members.Add(new GenerationReadinessMember { Subject = "protected-subject-sentinel", Outcome = "Ready", Code = "ready" });
        if (PostgreSqlPairImportTests.MigrationWaitEvidence(wait, "protected-checkpoint-sentinel") != "return observed Complete 1 1 1 match Ready ready")
            throw new InvalidOperationException("Migration Wait proof receipt differs.");
        wait.Outcome = wait.Stop = wait.Members[0].Outcome = wait.Members[0].Code = "protected-raw-sentinel";
        if (PostgreSqlPairImportTests.MigrationWaitEvidence(wait, "other") != "return other other 1 1 1 different other other")
            throw new InvalidOperationException("Migration Wait output was not redacted.");
        wait.Members.Add(wait.Members[0].Clone());
        if (PostgreSqlPairImportTests.MigrationWaitEvidence(wait, "") != "return other other 1 1 1 missing multiple none")
            throw new InvalidOperationException("Migration Wait multiple-member fallback differs.");
        Console.WriteLine("PASS configured migration Wait producer controls: 3 deterministic cases");
    }

    private static async Task Check(string name, Action<GenerationRequest>? request = null, Action<WorkloadSubmissionReply>? first = null,
        Action<CommitReply>? saved = null, bool cancelled = false, bool cancelDuringRead = false, int calls = 0, bool match = false)
    {
        var generation = new GenerationRequest { DeploymentId = "deployment", Generation = 1, AdoptionManagerHandoff = true };
        var checkpoint = new ResourceStageCheckpointSummary { CheckpointId = "resources", InputFingerprint = "fingerprint" };
        var progress = new WorkloadSubmissionProgress
        {
            DeploymentId = generation.DeploymentId, Generation = generation.Generation, DesiredGeneration = generation.Generation,
            ResourcesReadyId = checkpoint.CheckpointId, SubmittedId = "submitted", Submission = "submitted", Completed = 1, Total = 1
        };
        progress.Members.Add(new WorkloadSubmissionMember
        {
            Component = "worker", Workload = "main", Documents = "prepared", Identity = "confirmed",
            Publication = "published", RuntimeAuthority = "available", Submission = "confirmed", OperationId = "operation"
        });
        var reply = new WorkloadSubmissionReply
        {
            Outcome = "cancelled", Stage = "Deployment", Reason = "cancelled", RequiresInspection = true, Progress = progress.Clone()
        };
        var persisted = new CommitReply
        {
            Status = CommitStatus.Found, WorkloadSubmission = progress,
            Progress = new() { ResourcesReady = checkpoint.Clone(), DeploymentId = generation.DeploymentId,
                Generation = generation.Generation, DesiredGeneration = generation.Generation }
        };
        request?.Invoke(generation);
        first?.Invoke(reply);
        saved?.Invoke(persisted);
        using var outer = new CancellationTokenSource();
        if (cancelled) outer.Cancel();
        var inspections = 0;
        var observed = await DirectMigrationObservation.ObserveAsync(reply, generation, checkpoint, _ =>
        {
            inspections++;
            if (cancelDuringRead) outer.Cancel();
            return Task.FromResult(persisted);
        }, outer.Token);
        if (reply.Outcome != "cancelled" || inspections != calls || observed != (match ? "submitted" : null))
            throw new InvalidOperationException("Direct migration observation control failed: " + name);
    }
}
