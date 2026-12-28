using System.Text.Json;
using Haby.Cli;
using Haby.Operator.Contracts;
using Xunit;

namespace Haby.Cli.Tests;

public sealed class CliWorkloadPresentationTests
{
    [Fact]
    public void Desired_Workload_snapshot_is_not_submitted_or_ready_and_uses_generated_JSON()
    {
        var review = new WorkloadReview { Status = "available" };
        review.Items.Add(new WorkloadReviewItem { ComponentId = "api", WorkloadId = "main", Contract = "sample.workload/v1", TargetName = "orders-api-main", ImageReference = "registry.example/app:v1" });
        var reply = new CommitReply
        {
            Status = CommitStatus.Found,
            DesiredGeneration = new DesiredGenerationSummary
            { DeploymentId = "deployment", Generation = 2, DesiredPresence = "Present", Reference = new RevisionReference(), WorkloadDescription = review },
            WorkloadStage = new() { Submission = "notSubmitted", AppliedGeneration = 1 }
        };
        using var text = new StringWriter(); using var json = new StringWriter();
        new CliTextPresenter(text).PrintCommit("deployment generation get", reply);
        new CliJsonPresenter(json).PrintCommit("deployment generation get", reply);
        Assert.Contains("notSubmitted", text.ToString());
        Assert.Contains("Readiness is not established", text.ToString());
        Assert.Contains("orders-api-main", text.ToString());
        using var document = JsonDocument.Parse(json.ToString());
        var desired = document.RootElement.GetProperty("data"u8).GetProperty("desiredGeneration"u8);
        Assert.Equal("notSubmitted", document.RootElement.GetProperty("data"u8).GetProperty("workloadStage"u8).GetProperty("submission"u8).GetString());
        Assert.Equal(1, document.RootElement.GetProperty("data"u8).GetProperty("workloadStage"u8).GetProperty("appliedGeneration"u8).GetInt64());
        Assert.Equal("available", desired.GetProperty("workloadDescription"u8).GetProperty("status"u8).GetString());
        Assert.False(desired.GetProperty("workloadDescription"u8).GetProperty("items"u8)[0].TryGetProperty("deploymentEffect"u8, out _));

        var item = review.Items[0];
        item.Documents.Add("settings");
        item.DeploymentEffect = WorkloadDeploymentEffect.PatchInPlace;
        item.DeliveryEffect = WorkloadDeliveryEffect.Reuse;
        using var updatedText = new StringWriter(); using var updatedJson = new StringWriter();
        new CliTextPresenter(updatedText).PrintCommit("deployment generation get", reply);
        new CliJsonPresenter(updatedJson).PrintCommit("deployment generation get", reply);
        Assert.Contains("patch in place", updatedText.ToString());
        Assert.Contains("reuse delivery", updatedText.ToString());
        using var updated = JsonDocument.Parse(updatedJson.ToString());
        var changed = updated.RootElement.GetProperty("data"u8).GetProperty("desiredGeneration"u8)
            .GetProperty("workloadDescription"u8).GetProperty("items"u8)[0];
        Assert.Equal("patchInPlace", changed.GetProperty("deploymentEffect"u8).GetString());
        Assert.Equal("reuse", changed.GetProperty("deliveryEffect"u8).GetString());
        Assert.False(changed.TryGetProperty("startReplicas"u8, out _));
        item.LiveReplicas = 0;
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(review));
        item.StartReplicas = 4;
        using var heldText = new StringWriter(); using var heldJson = new StringWriter();
        new CliTextPresenter(heldText).PrintCommit("deployment generation get", reply);
        new CliJsonPresenter(heldJson).PrintCommit("deployment generation get", reply);
        Assert.Contains("live replicas 0, Start target 4", heldText.ToString());
        using var held = JsonDocument.Parse(heldJson.ToString());
        var stopped = held.RootElement.GetProperty("data"u8).GetProperty("desiredGeneration"u8)
            .GetProperty("workloadDescription"u8).GetProperty("items"u8)[0];
        Assert.Equal(0, stopped.GetProperty("liveReplicas"u8).GetInt32());
        Assert.Equal(4, stopped.GetProperty("startReplicas"u8).GetInt32());
        item.LiveReplicas = 1;
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(review));
        item.ClearLiveReplicas();
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(review));
        item.LiveReplicas = 0;
        item.StartReplicas = 10001;
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(review));
        item.ClearLiveReplicas();
        item.ClearStartReplicas();
        review.Status = "unavailable";
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(review));
        review.Status = "available";
        review.Items.Add(item.Clone());
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(review));
        review.Items[1].ComponentId = "worker";
        review.Items[1].ClearDeploymentEffect();
        review.Items[1].ClearDeliveryEffect();
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(review));
        review.Items.RemoveAt(1);
        item.DeliveryEffect = WorkloadDeliveryEffect.Prepare;
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(review));
        item.DeploymentEffect = WorkloadDeploymentEffect.TemplateRollout;
        Assert.Equal("prepare", Assert.Single(PlanningPresentation.WorkloadReview(review)!.Items).DeliveryEffect);
        item.ClearDeliveryEffect();
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(review));
        item.Documents.Clear();
        item.DeploymentEffect = (WorkloadDeploymentEffect)999;
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(review));
    }
}
