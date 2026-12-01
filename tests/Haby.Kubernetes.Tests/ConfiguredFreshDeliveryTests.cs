using System.Text;
using Haby.Configuration.Contracts;
using k8s.Models;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class ConfiguredFreshDeliveryTests
{
    [Theory]
    [InlineData(true, "fresh", true, "fresh", true)]
    [InlineData(false, "fresh", true, "fresh", false)]
    [InlineData(true, "old", true, "old", false)]
    [InlineData(true, "fresh", false, "fresh", false)]
    [InlineData(true, "fresh", true, "replaced", false)]
    [InlineData(true, "fresh", true, null, false)]
    public async Task Requests_alone_cannot_prove_fresh_delivery(bool requested, string uid, bool marker, string? confirmed, bool expected)
    {
        var result = await ConfiguredFreshDelivery.IsDeliveredAsync(requested, "old",
            _ => Task.FromResult<V1Pod?>(Pod(uid)), (_, _) => Task.FromResult(marker),
            (_, _) => Task.FromResult(confirmed is null ? null : Pod(confirmed)), CancellationToken.None);

        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task Startup_marker_requires_an_exact_line_and_bounded_output()
    {
        static MemoryStream Output(string value) => new(Encoding.UTF8.GetBytes(value));
        Assert.False(await ConfiguredFreshDelivery.ReadMarkerAsync(Output("private-primary-started-data"), CancellationToken.None));
        Assert.True(await ConfiguredFreshDelivery.ReadMarkerAsync(Output("primary-started\r\n"), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ConfiguredFreshDelivery.ReadMarkerAsync(Output(new string('x', 4097)), CancellationToken.None));
    }

    [Fact]
    public void Restart_and_replacement_require_one_exact_candidate_with_nonempty_identity()
    {
        var old = ExactPod("old");
        var fresh = ExactPod("fresh");
        bool Matches(V1Pod pod) => ConfiguredFreshDelivery.IsExact(pod, "fixture", "account", "app", "image", "bootstrap");

        Assert.Same(old, ConfiguredFreshDelivery.SingleCandidate([old], null, Matches));
        Assert.Same(fresh, ConfiguredFreshDelivery.SingleCandidate([old, fresh], "old", Matches));
        Assert.Throws<InvalidOperationException>(() => ConfiguredFreshDelivery.SingleCandidate([old, fresh], null, Matches));
        Assert.Throws<InvalidOperationException>(() => ConfiguredFreshDelivery.SingleCandidate([fresh, ExactPod("other")], "old", Matches));
        Assert.Null(ConfiguredFreshDelivery.SingleCandidate([ExactPod("")], null, Matches));

        fresh.Spec.Containers[0].Image = "foreign";
        Assert.Null(ConfiguredFreshDelivery.SingleCandidate([old, fresh], "old", Matches));
        fresh.Spec.Containers[0].Image = "image";
        fresh.Metadata.DeletionTimestamp = DateTime.UtcNow;
        Assert.Null(ConfiguredFreshDelivery.SingleCandidate([old, fresh], "old", Matches));
    }

    [Fact]
    public void Exact_chain_refuses_unrelated_or_identity_free_controller_references()
    {
        var pod = ExactPod("pod");
        pod.Metadata.OwnerReferences = [Owner("ReplicaSet", "set", "set-uid")];
        var owner = ConfiguredFreshDelivery.Controller(pod.Metadata, "ReplicaSet")!;
        var set = new V1ReplicaSet
        {
            Metadata = new()
            {
                Name = "set",
                NamespaceProperty = "fixture",
                Uid = "set-uid",
                OwnerReferences = [Owner("Deployment", "target", "deployment-uid")]
            }
        };
        Assert.True(ConfiguredFreshDelivery.HasExactParent(set, owner, "fixture", "target", "deployment-uid"));
        set.Metadata.Uid = "replaced";
        Assert.False(ConfiguredFreshDelivery.HasExactParent(set, owner, "fixture", "target", "deployment-uid"));
        set.Metadata.Uid = "set-uid";
        set.Metadata.OwnerReferences[0].Uid = "foreign";
        Assert.False(ConfiguredFreshDelivery.HasExactParent(set, owner, "fixture", "target", "deployment-uid"));
        pod.Metadata.OwnerReferences[0].Uid = "";
        Assert.Null(ConfiguredFreshDelivery.Controller(pod.Metadata, "ReplicaSet"));
    }

    private static V1OwnerReference Owner(string kind, string name, string uid) =>
        new() { ApiVersion = "apps/v1", Kind = kind, Name = name, Uid = uid, Controller = true };

    private static V1Pod ExactPod(string uid)
    {
        var container = new V1Container { Name = "app", Image = "image", Env = [new() { Name = RuntimeBootstrap.Variable, Value = "bootstrap" }] };
        return new V1Pod
        {
            Metadata = new() { Name = "pod", NamespaceProperty = "fixture", Uid = uid },
            Spec = new() { ServiceAccountName = "account", Containers = [container] }
        };
    }

    private static V1Pod Pod(string uid) => new() { Metadata = new() { Uid = uid } };
}
