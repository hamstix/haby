using Haby.Application;
using Xunit;

namespace Haby.Application.Tests;

public sealed class WorkloadSubmissionTests
{
    [Theory]
    [InlineData("Inspection")]
    [InlineData("Recovery")]
    [InlineData("Documents")]
    [InlineData("Identity")]
    [InlineData("Publication")]
    [InlineData("Deployment")]
    public async Task Stops_before_any_later_stage_and_preserves_exact_failed_subject(string failure)
    {
        var steps = new Steps(failure);
        var result = await new SubmitWorkloadGeneration(steps).ExecuteAsync(default);
        Assert.Equal("stopped", result.Outcome);
        Assert.Equal(failure, result.Stage);
        Assert.Equal("api/main", result.Subject);
        Assert.Equal(failure, steps.Calls.Last());
    }
    [Fact]
    public void Replacement_is_an_exact_deployment_subset_and_preserves_every_sibling_action()
    {
        const AdoptionObjectAction replacement = AdoptionObjectAction.Replace;
        var provider = Guid.NewGuid();
        var members = Enumerable.Range(1, 7).Select(i => new WorkloadAdoptionMember("worker", $"api{i}", provider, 1, "orders",
            [new("service", AdoptionObjectAction.Adopt), new("deployment", i <= 5 ? replacement :
                i == 6 ? AdoptionObjectAction.Adopt : AdoptionObjectAction.Create)])).Reverse().ToArray();
        var plan = new WorkloadAdoptionIntent(members);
        var encoded = ResourceAcquisitionIntentCodec.Encode(new ResourceAcquisitionIntent([], plan));
        var frozen = ResourceAcquisitionIntentCodec.Decode(encoded).WorkloadAdoption!;
        members[0].Objects[1] = new("deployment", replacement);
        Assert.Equal(plan, frozen);
        Assert.True(frozen.RequiresReplacement);
        Assert.Null(WorkloadAdoptionIntent.HandoffRefusal(frozen, false, false));
        Assert.Equal("unsupported-shape", WorkloadAdoptionIntent.HandoffRefusal(frozen, false, true));
        Assert.Equal("unsupported-shape", WorkloadAdoptionIntent.HandoffRefusal(frozen, true, false));

        var fresh = members[0] with
        {
            Objects = [new("deployment", AdoptionObjectAction.Create), new("service-account", AdoptionObjectAction.Create),
                new("service", AdoptionObjectAction.Create), new("headless", AdoptionObjectAction.Create)]
        };
        var created = new WorkloadAdoptionIntent([fresh]);
        Assert.True(created.RequiresDependencies);
        var subject = new ProviderInput.Workload(Haby.Domain.ManifestLocalId.Create(fresh.Component),
            Haby.Domain.ManifestLocalId.Create(fresh.Workload));
        Assert.True(created.CoversInitialSubjects([subject], 1));
        Assert.False(created.CoversInitialSubjects([subject], 0));
        Assert.False(created.CoversInitialSubjects([], 1));
        Assert.False(created.CoversInitialSubjects([new(subject.Component, Haby.Domain.ManifestLocalId.Create("peer"))], 1));
        Assert.Null(WorkloadAdoptionIntent.HandoffRefusal(created, false, false));
        Assert.Equal("unsupported-shape", WorkloadAdoptionIntent.HandoffRefusal(created, false, true));
        foreach (var role in new[] { "deployment", "service", "headless" })
        {
            var other = fresh with
            {
                Workload = "peer",
                Objects = fresh.Objects.Select(item =>
                    item.Role == role ? item with { Action = AdoptionObjectAction.Adopt } : item).ToArray()
            };
            var mixed = new WorkloadAdoptionIntent([fresh, other]);
            Assert.Equal("adoption-manager-handoff-required", WorkloadAdoptionIntent.HandoffRefusal(mixed, false, false));
            Assert.Null(WorkloadAdoptionIntent.HandoffRefusal(mixed, false, true));
        }
        foreach (var invalid in new AdoptionObjectIntent[][]
        {
            [new("service", AdoptionObjectAction.Create)],
            [new("deployment", AdoptionObjectAction.Update), new("service", AdoptionObjectAction.Adopt)]
        })
        {
            var malformed = new WorkloadAdoptionIntent([fresh with { Objects = invalid }]);
            Assert.Equal("unsupported-shape", WorkloadAdoptionIntent.HandoffRefusal(malformed, false, false));
            Assert.Equal("unsupported-shape", WorkloadAdoptionIntent.HandoffRefusal(malformed, false, true));
        }
        Assert.Null(WorkloadAdoptionIntent.HandoffRefusal(null, false, false));
        Assert.Equal("unsupported-shape", WorkloadAdoptionIntent.HandoffRefusal(null, false, true));
        Assert.Equal("adoption-manager-handoff-required", WorkloadAdoptionIntent.HandoffRefusal(null, true, false));
        Assert.Null(WorkloadAdoptionIntent.HandoffRefusal(null, true, true));
        var graph = new DurableOperationGraph([]).WithAdoption(
            frozen.Members.Select(m => new DurableActionPayload("fixture/v1", m.Workload)), new([], frozen));
        var id = Haby.Domain.DeploymentPlanId.New();
        var approval = graph.ReplacementApproval(id, "first");
        Assert.NotNull(approval);
        Assert.NotEqual(approval, graph.ReplacementApproval(id, "changed"));
        var reordered = new DurableOperationGraph([]).WithAdoption(graph.AdoptionProof.Reverse(), new([], frozen));
        Assert.NotEqual(approval, reordered.ReplacementApproval(id, "first"));
        Assert.NotEqual(approval, graph.ReplacementApproval(Haby.Domain.DeploymentPlanId.New(), "first"));
        Assert.Null(new DurableOperationGraph([]).ReplacementApproval(id, "first"));
        var json = System.Text.Json.Nodes.JsonNode.Parse(DurableOperationGraphCodec.Encode(graph))!.AsObject();
        Assert.Equal(frozen, DurableOperationGraphCodec.Decode(json.ToJsonString()).Acquisitions.WorkloadAdoption);
        json.Remove(json.Single(x => x.Key.Equals("Adoption", StringComparison.OrdinalIgnoreCase)).Key);
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(json.ToJsonString()));
        Assert.Equal(new[] { "api1", "api2", "api3", "api4", "api5" },
            frozen.Members.Where(m => m.Objects.Any(o => o.Action == replacement)).Select(m => m.Workload));
        Assert.All(frozen.Members, m => Assert.Contains(new AdoptionObjectIntent("service", AdoptionObjectAction.Adopt), m.Objects));
        Assert.Throws<ArgumentException>(() => new WorkloadAdoptionIntent([members[0], members[0]]));
        Assert.Throws<ArgumentException>(() => new WorkloadAdoptionIntent([members[0] with { Objects = [new("service", replacement)] }]));
        Assert.Throws<ArgumentException>(() => new WorkloadAdoptionIntent([members[0], members[1] with
            { Objects = [new("deployment", AdoptionObjectAction.Update)] }]));
    }

    [Fact]
    public async Task Unsafe_fifth_replacement_blocks_the_first_write_and_dependency_drift_blocks_the_first_delete()
    {
        foreach (var unsafeAt in new[] { WorkloadSubmissionStage.Documents, WorkloadSubmissionStage.Deployment })
        {
            var steps = new ReplacementSteps(unsafeAt);
            var result = await new SubmitWorkloadGeneration(steps).ExecuteAsync(default);
            Assert.Equal(0, steps.Deletes);
            Assert.Equal(unsafeAt == WorkloadSubmissionStage.Documents ? 0 : 3, steps.DependencyWrites);
            Assert.Equal(unsafeAt == WorkloadSubmissionStage.Documents ? 5 : 10, steps.Observed.Count);
            Assert.Equal("worker/api5", steps.Observed.Last());
            Assert.Equal("worker/api5", result.Subject);
            Assert.Equal("stopped", result.Outcome);
            Assert.Equal("replacement-proof-unavailable", result.Reason);
        }
    }

    private sealed class ReplacementSteps(WorkloadSubmissionStage unsafeAt) : IWorkloadSubmissionSteps
    {
        private readonly WorkloadSubmissionMember[] members = Enumerable.Range(1, 5).Select(i =>
            new WorkloadSubmissionMember("worker", $"api{i}", "pending", "pending", "pending", "notAttempted", "pending")).ToArray();
        public List<string> Observed { get; } = [];
        public int DependencyWrites { get; private set; }
        public int Deletes { get; private set; }
        public ValueTask<WorkloadSubmissionStep> InspectAsync(CancellationToken token) => ValueTask.FromResult(new WorkloadSubmissionStep());
        public ValueTask<WorkloadSubmissionStep> RecoverAsync(CancellationToken token) => ValueTask.FromResult(new WorkloadSubmissionStep());
        public ValueTask<WorkloadSubmissionStep> ValidateReplacementsAsync(WorkloadSubmissionStage stage, CancellationToken token)
        {
            foreach (var member in members)
            {
                var subject = $"{member.Component}/{member.Workload}";
                Observed.Add(subject);
                if (stage == unsafeAt && member.Workload == "api5")
                    return ValueTask.FromResult(new WorkloadSubmissionStep("replacement-proof-unavailable", subject));
            }
            return ValueTask.FromResult(new WorkloadSubmissionStep());
        }
        public ValueTask<WorkloadSubmissionStep> PrepareAsync(WorkloadSubmissionStage stage, CancellationToken token)
        {
            if (stage == WorkloadSubmissionStage.Deployment) Deletes += members.Length;
            else DependencyWrites++;
            return ValueTask.FromResult(new WorkloadSubmissionStep());
        }
        public ValueTask<WorkloadSubmissionProgress> ReadAsync(CancellationToken token) => ValueTask.FromResult(new WorkloadSubmissionProgress(
            Guid.NewGuid().ToString(), 1, 1, null, "notSubmitted", null, null, members));
    }

    [Fact]
    public async Task Complete_historical_submission_skips_all_new_preparation_even_if_current_rights_are_revoked()
    {
        var steps = new Steps(null, true);
        var result = await new SubmitWorkloadGeneration(steps).ExecuteAsync(default);
        Assert.Equal("submitted", result.Outcome);
        Assert.Equal(new[] { "Inspection", "Recovery" }, steps.Calls);
        Assert.Equal("revoked", result.Progress!.Members.Single().RuntimeAuthority);
        Assert.Null(result.Progress.AppliedGeneration);
    }
    [Fact]
    public async Task Cancellation_starts_no_later_stage_and_does_not_claim_rollback()
    {
        using var cancellation = new CancellationTokenSource();
        var steps = new Steps(null, cancel: cancellation);
        var result = await new SubmitWorkloadGeneration(steps).ExecuteAsync(cancellation.Token);
        Assert.Equal("cancelled", result.Outcome);
        Assert.True(result.RequiresInspection);
        Assert.Equal("Documents", steps.Calls.Last());
    }
    [Fact]
    public async Task Unknown_saved_proof_stops_before_any_new_preparation_after_dispatched_recovery()
    {
        var steps = new Steps(null, submission: "unknown");
        var result = await new SubmitWorkloadGeneration(steps).ExecuteAsync(default);
        Assert.Equal(new[] { "Inspection", "Recovery" }, steps.Calls);
        Assert.Equal("stopped", result.Outcome);
        Assert.Equal("unknown", result.Progress!.Submission);
        Assert.True(result.RequiresInspection);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_at_Identity_Publication_boundary_never_starts_Deployment(bool insidePublication)
    {
        using var cancellation = new CancellationTokenSource();
        var steps = new PublicationBoundarySteps(cancellation, insidePublication);
        var result = await new SubmitWorkloadGeneration(steps).ExecuteAsync(cancellation.Token);
        Assert.Equal("cancelled", result.Outcome); Assert.Equal("Publication", result.Stage);
        Assert.True(result.RequiresInspection);
        Assert.DoesNotContain("Deployment", steps.Calls);
        Assert.Equal(insidePublication, steps.Calls.Contains("Publication"));
    }
    [Fact]
    public async Task Completed_preparation_reaches_deliberate_Deployment_boundary()
    {
        var steps = new PublicationBoundarySteps(null, false);
        var result = await new SubmitWorkloadGeneration(steps).ExecuteAsync(default);
        Assert.Equal("stopped", result.Outcome); Assert.Equal("Deployment", result.Stage);
        Assert.Equal(new[] { "Inspection", "Recovery", "Documents", "Identity", "Publication", "Deployment" }, steps.Calls);
    }
    private sealed class PublicationBoundarySteps(CancellationTokenSource? cancellation, bool insidePublication) : IWorkloadSubmissionSteps
    {
        public List<string> Calls { get; } = [];
        public ValueTask<WorkloadSubmissionStep> ValidateReplacementsAsync(WorkloadSubmissionStage stage, CancellationToken token) =>
            ValueTask.FromResult(new WorkloadSubmissionStep());
        public ValueTask<WorkloadSubmissionStep> InspectAsync(CancellationToken token) { Calls.Add("Inspection"); return ValueTask.FromResult(new WorkloadSubmissionStep()); }
        public ValueTask<WorkloadSubmissionStep> RecoverAsync(CancellationToken token) { Calls.Add("Recovery"); return ValueTask.FromResult(new WorkloadSubmissionStep()); }
        public ValueTask<WorkloadSubmissionStep> PrepareAsync(WorkloadSubmissionStage stage, CancellationToken token)
        {
            Calls.Add(stage.ToString());
            if (cancellation is not null && stage == (insidePublication ? WorkloadSubmissionStage.Publication : WorkloadSubmissionStage.Identity))
            { cancellation.Cancel(); if (insidePublication) token.ThrowIfCancellationRequested(); }
            return ValueTask.FromResult(stage == WorkloadSubmissionStage.Deployment ? new WorkloadSubmissionStep("deliberate-boundary") : new());
        }
        public ValueTask<WorkloadSubmissionProgress> ReadAsync(CancellationToken token) => ValueTask.FromResult(new WorkloadSubmissionProgress(
            "deployment", 2, 2, 1, "partial", Guid.NewGuid(), null, []));
    }
    private sealed class Steps(string? failure, bool complete = false, CancellationTokenSource? cancel = null, string? submission = null) : IWorkloadSubmissionSteps
    {
        public List<string> Calls { get; } = [];
        private ValueTask<WorkloadSubmissionStep> Call(string stage)
        {
            Calls.Add(stage);
            if (stage == "Documents") cancel?.Cancel();
            return ValueTask.FromResult(stage == failure ? new WorkloadSubmissionStep("blocked", "api/main") : new());
        }
        public ValueTask<WorkloadSubmissionStep> ValidateReplacementsAsync(WorkloadSubmissionStage stage, CancellationToken token) =>
            ValueTask.FromResult(new WorkloadSubmissionStep());
        public ValueTask<WorkloadSubmissionStep> InspectAsync(CancellationToken token) => Call("Inspection");
        public ValueTask<WorkloadSubmissionStep> RecoverAsync(CancellationToken token) => Call("Recovery");
        public ValueTask<WorkloadSubmissionStep> PrepareAsync(WorkloadSubmissionStage stage, CancellationToken token) => Call(stage.ToString());
        public ValueTask<WorkloadSubmissionProgress> ReadAsync(CancellationToken token) => ValueTask.FromResult(new WorkloadSubmissionProgress(
            Guid.NewGuid().ToString(), 1, 1, null, submission ?? (complete ? "submitted" : "partial"), null, complete ? Guid.NewGuid() : null,
            [new("api", "main", "prepared", "confirmed", "published", complete ? "confirmed" : "notAttempted", "revoked")]));
    }
}
