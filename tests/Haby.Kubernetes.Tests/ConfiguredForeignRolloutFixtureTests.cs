using System.Text.Json.Nodes;
using Haby.Kubernetes.Contracts;
using k8s;
using k8s.Models;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class ConfiguredForeignRolloutFixtureTests
{
    [Fact]
    public void Pause_patch_binds_the_original_uid_and_revision_before_mutating_the_template()
    {
        var intent = ConfiguredDeploymentTests.Intent();
        var current = Live(intent);
        var receipt = DeploymentObjects.Receipt(DeploymentObjects.Read(current), intent, ConfirmationSource.Observation);

        var patch = ConfiguredForeignRolloutFixture.Pause(current, intent, receipt, "foreign-image");
        Assert.Equal(new[] { "/metadata/uid", "/metadata/resourceVersion", "/spec/paused",
            "/metadata/annotations/qualification.example~1foreign", "/spec/template/spec/containers/0" }, Paths(patch));
        Assert.Equal(receipt.Uid, patch[0]!["value"]!.GetValue<string>());
        Assert.Equal(current.Metadata.ResourceVersion, patch[1]!["value"]!.GetValue<string>());
        Assert.True(patch[2]!["value"]!.GetValue<bool>());

        current.Spec.Paused = true;
        Assert.Throws<InvalidOperationException>(() => ConfiguredForeignRolloutFixture.Pause(current, intent, receipt, "foreign-image"));
        current.Spec.Paused = false;
        current.Metadata.Uid = "foreign-uid";
        Assert.Throws<InvalidOperationException>(() => ConfiguredForeignRolloutFixture.Pause(current, intent, receipt, "foreign-image"));
    }

    [Fact]
    public void Resume_requires_paused_exact_target_and_foreign_fields_without_rewriting_receipt()
    {
        var prior = ConfiguredDeploymentTests.Intent();
        var target = prior with
        {
            ExpectedUid = "saved-uid",
            LastConfirmed = prior.Target,
            Operation = Guid.NewGuid(),
            TargetGeneration = 2,
            Target = prior.Target with { Image = "registry.example/app:v2" }
        };
        var current = Live(target);
        var receipt = DeploymentObjects.Receipt(DeploymentObjects.Read(current), target, ConfirmationSource.Observation);
        current.Metadata.Annotations["qualification.example/foreign"] = "retained";
        current.Spec.Template.Spec.Containers.Insert(0, new V1Container { Name = "foreign", Image = "foreign-image", Command = ["/bin/sh", "-c", "sleep 3600"] });
        current.Spec.Template.Spec.Containers[1].ImagePullPolicy = "IfNotPresent";
        current.Spec.Paused = true;

        var patch = ConfiguredForeignRolloutFixture.Resume(current, target, receipt, "foreign-image");
        Assert.Equal(new[] { "/metadata/uid", "/metadata/resourceVersion", "/spec/paused", "/spec/paused" }, Paths(patch));
        Assert.True(patch[2]!["value"]!.GetValue<bool>());
        Assert.False(patch[3]!["value"]!.GetValue<bool>());

        current.Metadata.Annotations[DeploymentIntents.OperationKey] = Guid.NewGuid().ToString("N");
        Assert.Throws<WorkloadContractException>(() => ConfiguredForeignRolloutFixture.Resume(current, target, receipt, "foreign-image"));
        current.Metadata.Annotations[DeploymentIntents.OperationKey] = target.Operation.ToString("N");
        current.Spec.Template.Spec.Containers[0].Image = "replaced";
        Assert.Throws<InvalidOperationException>(() => ConfiguredForeignRolloutFixture.Resume(current, target, receipt, "foreign-image"));
        current.Spec.Template.Spec.Containers[0].Image = "foreign-image";
        current.Spec.Paused = false;
        current.Metadata.Generation = receipt.KubernetesGeneration + 1;
        ConfiguredForeignRolloutFixture.RequireTarget(current, target, receipt, "foreign-image", paused: false);
    }

    private static V1Deployment Live(DeploymentIntent intent) =>
        KubernetesJson.Deserialize<V1Deployment>(DeploymentReadinessTests.ReadyObject(intent).ToJsonString());

    private static IEnumerable<string> Paths(JsonArray patch) => patch.Select(x => x!["path"]!.GetValue<string>());
}
