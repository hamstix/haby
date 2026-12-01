using System.Text.Json.Nodes;
using Haby.Kubernetes;
using k8s;
using k8s.Models;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class ConfiguredSurgeFixtureTests
{
    private const string GoodImage = "ghcr.io/hamstix/haby-runtime-consumer@sha256:192203c5c93a3d21989b0b7b54a1e687fa03c35ea75b14fb11018aef99fd378a";

    [Fact]
    public void R08_and_B03_requests_are_isolated_from_primary_and_R07_templates()
    {
        var primary = Template();
        var original = primary.DeepClone();
        var b03 = ConfiguredSurgeFixture.CopyForOverlappingRollout(primary);
        var r08 = ConfiguredSurgeFixture.CopyForOverlappingRollout(primary);
        var r07 = primary.DeepClone();
        Properties(r07)["probes"] = new JsonObject();

        Assert.Equal("100m", Requests(b03)["cpu"]?.GetValue<string>());
        Assert.Equal("100m", Requests(r08)["cpu"]?.GetValue<string>());
        foreach (var candidate in new[] { b03, r08 })
        {
            var withoutBudget = candidate.DeepClone();
            Requests(withoutBudget).AsObject().Remove("cpu");
            Assert.True(JsonNode.DeepEquals(original, withoutBudget));
        }

        Assert.True(JsonNode.DeepEquals(original, primary));
        Assert.False(Requests(primary).AsObject().ContainsKey("cpu"));
        Assert.False(Requests(r07).AsObject().ContainsKey("cpu"));
        Assert.False(Project(primary).Spec.Template.Spec.Containers.Single().Resources.Requests.ContainsKey("cpu"));
        Assert.False(Project(r07).Spec.Template.Spec.Containers.Single().Resources.Requests.ContainsKey("cpu"));

        Requests(b03)["cpu"] = "200m";
        Assert.Equal("100m", Requests(r08)["cpu"]?.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Surge_request_is_projected_before_acceptance_and_survives_image_only_generation(bool corrective)
    {
        var initial = ConfiguredSurgeFixture.CopyForOverlappingRollout(Template());
        if (corrective)
            Properties(initial)["image"]!["reference"] = "registry.invalid/haby/absent:never";
        else
        {
            Properties(initial)["ports"] = new JsonObject();
            Properties(initial)["probes"] = new JsonObject();
        }

        var next = initial.DeepClone();
        if (corrective)
            Properties(next)["image"]!["reference"] = GoodImage;
        else
            _ = ConfiguredDeploymentUpdateTarget.PrepareEnvelope(next, GoodImage);

        var initialDeployment = Project(initial);
        var nextDeployment = Project(next);
        var initialPod = initialDeployment.Spec.Template.Spec;
        var nextPod = nextDeployment.Spec.Template.Spec;
        foreach (var deployment in new[] { initialDeployment, nextDeployment })
        {
            Assert.Equal(1, deployment.Spec.Replicas);
            Assert.Equal("RollingUpdate", deployment.Spec.Strategy.Type);
            Assert.Equal("25%", deployment.Spec.Strategy.RollingUpdate.MaxSurge.ToString());
            Assert.Equal("25%", deployment.Spec.Strategy.RollingUpdate.MaxUnavailable.ToString());
            Assert.Equal(1, deployment.Spec.MinReadySeconds);
            var resources = deployment.Spec.Template.Spec.Containers.Single().Resources;
            Assert.True(resources.Requests.TryGetValue("cpu", out var cpu));
            Assert.True(DeploymentResources.Equivalent("100m", cpu.ToString()));
            Assert.True(DeploymentResources.Equivalent("128Mi", resources.Requests["memory"].ToString()));
            Assert.True(DeploymentResources.Equivalent("1", resources.Limits["cpu"].ToString()));
            Assert.True(DeploymentResources.Equivalent("512Mi", resources.Limits["memory"].ToString()));
        }

        Assert.NotEqual(initialPod.Containers.Single().Image, nextPod.Containers.Single().Image);
        nextPod.Containers.Single().Image = initialPod.Containers.Single().Image;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(KubernetesJson.Serialize(initialPod)), JsonNode.Parse(KubernetesJson.Serialize(nextPod))));
    }

    private static JsonNode Template() => JsonNode.Parse("""
        {"applicationVersion":"configured-initial","manifest":{"spec":{"components":{"api":{"workloads":{"main":{"properties":{
        "containerName":"configured-consumer","image":{"reference":"ghcr.io/hamstix/haby-runtime-consumer@sha256:192203c5c93a3d21989b0b7b54a1e687fa03c35ea75b14fb11018aef99fd378a"},
        "overrides":{"minReadySeconds":1,"resources":{"requests":{"memory":"128Mi"},"limits":{"cpu":"1","memory":"512Mi"}}}
        }}}}}}}}
        """u8)!;

    private static JsonNode Properties(JsonNode envelope) => envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!;
    private static JsonNode Requests(JsonNode envelope) => Properties(envelope)["overrides"]!["resources"]!["requests"]!;

    private static V1Deployment Project(JsonNode envelope)
    {
        var workload = PreparationTests.Resolve(Properties(envelope).ToJsonString());
        var intent = DeploymentIntents.Prepare(workload, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        return DeploymentObjects.Create(intent);
    }
}
