using System.Text.Json;
using Haby.Cli;
using Haby.Operator.Contracts;
using Xunit;

namespace Haby.Cli.Tests;

public sealed class CliWorkloadPresentationTests
{
    [Fact]
    public void Release_review_keeps_update_details_and_explicit_targets_even_when_the_last_workload_is_deleted()
    {
        var provider = Guid.NewGuid().ToString();
        WorkloadReviewItem Item(string component, WorkloadReleaseAction action)
        {
            var name = $"orders-{component}";
            var target = new WorkloadReleaseTarget
            {
                Role = "deployment",
                Action = action,
                Scope = "orders",
                Kind = "Deployment",
                Name = name
            };
            if (action != WorkloadReleaseAction.Create) target.Identity = component + "-uid";
            return new()
            {
                ComponentId = component,
                WorkloadId = "main",
                Contract = "sample.workload/v1",
                TargetName = name,
                ImageReference = "registry.example/app:v1",
                Release = new() { Action = action, ProviderId = provider, Targets = { target } }
            };
        }
        var api = Item("api", WorkloadReleaseAction.Update);
        api.DeploymentEffect = WorkloadDeploymentEffect.TemplateRollout;
        var consumer = Item("consumer", WorkloadReleaseAction.Create);
        consumer.Documents.Add("settings");
        consumer.DeliveryEffect = WorkloadDeliveryEffect.Prepare;
        consumer.Release.Targets.Add(new WorkloadReleaseTarget
        {
            Role = "service-account",
            Action = WorkloadReleaseAction.Create,
            Scope = "orders",
            Kind = "ServiceAccount",
            Name = "orders-consumer-runtime"
        });
        consumer.Release.Targets.Add(new WorkloadReleaseTarget
        {
            Role = "service",
            Action = WorkloadReleaseAction.Adopt,
            Scope = "orders",
            Kind = "Service",
            Name = "orders-api",
            Identity = "service-uid"
        });
        var worker = Item("worker", WorkloadReleaseAction.Delete);
        var review = new WorkloadReview { Status = "available", Items = { api, consumer, worker } };
        var reply = new CommitReply
        {
            Status = CommitStatus.Found,
            DesiredGeneration = new()
            {
                DeploymentId = "deployment",
                Generation = 2,
                DesiredPresence = "Present",
                Reference = new RevisionReference(),
                WorkloadDescription = review
            }
        };
        using var text = new StringWriter(); using var json = new StringWriter();
        new CliTextPresenter(text).PrintCommit("deployment generation get", reply);
        new CliJsonPresenter(json).PrintCommit("deployment generation get", reply);
        Assert.Contains("Delete worker/main", text.ToString());
        Assert.Contains("orders/Deployment/orders-worker", text.ToString());
        Assert.Contains("Adopt orders/Service/orders-api", text.ToString());
        using var document = JsonDocument.Parse(json.ToString());
        var items = document.RootElement.GetProperty("data"u8).GetProperty("desiredGeneration"u8)
            .GetProperty("workloadDescription"u8).GetProperty("items"u8);
        Assert.Equal("templateRollout", items[0].GetProperty("deploymentEffect"u8).GetString());
        Assert.Equal("prepare", items[1].GetProperty("deliveryEffect"u8).GetString());
        Assert.Equal("delete", items[2].GetProperty("release"u8).GetProperty("action"u8).GetString());
        Assert.Equal("worker-uid", items[2].GetProperty("release"u8).GetProperty("targets"u8)[0].GetProperty("identity"u8).GetString());

        review.Items.Clear();
        review.Items.Add(worker);
        Assert.Single(PlanningPresentation.WorkloadReview(review)!.Items);
        foreach (Action<WorkloadReviewItem> corrupt in new Action<WorkloadReviewItem>[]
        {
            x => x.Release.Action = (WorkloadReleaseAction)999, x => x.Release.Targets.Clear(),
            x => x.Release.Targets[0].ClearIdentity(), x => x.Release.Targets[0].Action = WorkloadReleaseAction.Create,
            x => x.Release.Targets[0].Name = "foreign", x => x.Release.Targets.Add(x.Release.Targets[0].Clone()),
            x => x.Release.Targets[0].Kind = "Service", x => x.ImageReference += "\nunsafe", x => x.Release.Targets.Add(
                new WorkloadReleaseTarget { Role = "unknown", Action = WorkloadReleaseAction.Delete, Scope = "orders", Kind = "Service",
                    Name = "unknown", Identity = "unknown" }),
            x => x.DeploymentEffect = WorkloadDeploymentEffect.NoChange
        })
        {
            var altered = worker.Clone();
            corrupt(altered);
            Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(new() { Status = "available", Items = { altered } }));
        }
        var alias = worker.Clone();
        alias.Release.ProviderId = Guid.NewGuid().ToString("D");
        alias.Release.Targets[0].Name = alias.TargetName = consumer.TargetName;
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(
            new() { Status = "available", Items = { consumer, alias } }));
        alias.Release.Targets[0].Scope = "other";
        _ = PlanningPresentation.WorkloadReview(new() { Status = "available", Items = { consumer, alias } });
        alias.Release.Targets[0].Identity = api.Release.Targets[0].Identity;
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(
            new() { Status = "available", Items = { api, alias } }));
        consumer.Documents.Add("bad\ndocument");
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(new() { Status = "available", Items = { consumer } }));
        api.Release = null;
        review.Items.Add(api);
        Assert.Throws<InvalidDataException>(() => PlanningPresentation.WorkloadReview(review));
    }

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
