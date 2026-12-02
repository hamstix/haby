using System.Text.Json;
using System.Text.Json.Nodes;
using Haby.Application;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class ConfiguredWaitProofTests
{
    private static readonly Guid Deployment = Guid.Parse("12000000-0000-0000-0000-000000000001"u8);
    private static readonly Guid Old = Guid.Parse("12000000-0000-0000-0000-000000000002"u8);
    private static readonly Guid New = Guid.Parse("12000000-0000-0000-0000-000000000003"u8);
    private static readonly Guid Saved = Guid.Parse("12000000-0000-0000-0000-000000000004"u8);
    private static readonly DateTimeOffset Deadline = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Subject = "Workload/api/main";
    private static RolloutMember Previous => new(Subject, Old, Deadline.AddSeconds(-1), RolloutBudget.Expired, new(RolloutOutcome.Ready, "ready"));

    [Fact]
    public void Renewal_requires_one_new_exact_member_and_deadline()
    {
        var reply = Reply(resume: true);
        var renewed = ConfiguredWaitProof.ReadRenewal(JsonSerializer.SerializeToElement(reply), Previous);
        Assert.Equal(new ConfiguredWaitProof.Member(Subject, New, Deadline), renewed);

        Member(reply)["attemptId"] = Old;
        Assert.Throws<InvalidOperationException>(() => ConfiguredWaitProof.ReadRenewal(JsonSerializer.SerializeToElement(reply), Previous));
        Member(reply)["attemptId"] = New;
        Member(reply)["deadlineUtc"] = Deadline.AddSeconds(-1).ToString("O");
        Assert.Throws<InvalidOperationException>(() => ConfiguredWaitProof.ReadRenewal(JsonSerializer.SerializeToElement(reply), Previous));
        Member(reply)["deadlineUtc"] = Deadline.ToString("O");
        reply["data"]!["members"]!.AsArray().Add(Member(reply).DeepClone());
        Assert.Throws<InvalidOperationException>(() => ConfiguredWaitProof.ReadRenewal(JsonSerializer.SerializeToElement(reply), Previous));
    }

    [Fact]
    public void Wait_proof_requires_fresh_applied_generation_and_exact_renewal_member()
    {
        var reply = Reply(resume: false);
        var renewal = new ConfiguredWaitProof.Member(Subject, New, Deadline);
        ConfiguredWaitProof Read() => ConfiguredWaitProof.ReadWait(JsonSerializer.SerializeToElement(reply), Deployment, 2, renewal);

        var proof = Read();
        Assert.Equal(Deployment, proof.Deployment);
        Assert.Equal(2, proof.Generation);
        Assert.Equal(Saved, proof.SavedReady);
        Assert.Equal(renewal, proof.ReadyMember);

        reply["data"]!["appliedGeneration"] = 1;
        Assert.Throws<InvalidOperationException>(Read);
        reply["data"]!["appliedGeneration"] = 2;
        reply["data"]!["replayed"] = true;
        Assert.Throws<InvalidOperationException>(Read);
        reply["data"]!["replayed"] = false;
        Member(reply)["deadlineUtc"] = Deadline.AddTicks(1).ToString("O");
        Assert.Throws<InvalidOperationException>(Read);
        Member(reply)["deadlineUtc"] = Deadline.ToString("O");
        Member(reply)["attemptId"] = Old;
        Assert.Throws<InvalidOperationException>(Read);
        Member(reply)["attemptId"] = New;
        reply["data"]!["savedReadyId"] = Guid.Empty;
        Assert.Throws<InvalidOperationException>(Read);
        reply["data"]!["savedReadyId"] = "invalid";
        Assert.Throws<InvalidOperationException>(Read);
        reply["data"]!["savedReadyId"] = Saved;
        Member(reply)["subject"] = "Workload/api/foreign";
        Assert.Throws<InvalidOperationException>(Read);
        Member(reply)["subject"] = Subject;
        reply["data"]!["members"]!.AsArray().Add(Member(reply).DeepClone());
        Assert.Throws<InvalidOperationException>(Read);
    }

    private static JsonNode Member(JsonObject reply) => reply["data"]!["members"]![0]!;

    private static JsonObject Reply(bool resume) => new()
    {
        ["command"] = resume ? "deployment generation resume" : "deployment generation wait",
        ["outcome"] = resume ? "resumed" : "observed",
        ["data"] = new JsonObject
        {
            ["currentReady"] = !resume,
            ["currentApplied"] = !resume,
            ["replayed"] = false,
            ["appliedGeneration"] = 2,
            ["submittedId"] = Deployment,
            ["savedReadyId"] = Saved,
            ["retirementId"] = New,
            ["retirementCompleted"] = !resume,
            ["total"] = 1,
            ["members"] = new JsonArray(new JsonObject
            {
                ["subject"] = Subject,
                ["attemptId"] = New,
                ["deadlineUtc"] = Deadline.ToString("O"),
                ["outcome"] = resume ? "NotObserved" : "Ready"
            })
        }
    };
}
