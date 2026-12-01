using System.Collections.Immutable;
using System.Net;
using System.Text.Json.Nodes;
using k8s;
using Xunit;
using static Haby.Kubernetes.DeploymentIntents;

namespace Haby.Kubernetes.Tests;

public sealed class KernelAcceptedLossTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Accepted_patch_loss_preserves_positive_RV_rejections_and_recovers_readonly(int rejections)
    {
        var old = KernelTests.Intent();
        old = old with
        {
            TargetGeneration = 2,
            Target = old.Target with
            {
                Ports = ImmutableSortedDictionary<string, Haby.Kubernetes.Contracts.ContainerPort>.Empty.Add("web", new(8081, "TCP")),
                Probes = new(new("web", null, null, 0, 10, 1, 1, 3), null, new("web", "/ready", "HTTPS", 0, 10, 1, 2, 5))
            }
        };
        var intent = old with { ExpectedUid = "saved-uid", LastConfirmed = old.Target, Operation = Guid.NewGuid() };
        var live = KernelTests.Object(old); var attempts = 0; var accepted = 0;
        var api = new KernelTests.FakeApi((request, _) =>
        {
            if (request.Method == HttpMethod.Get) return KernelTests.Reply(200, live);
            if (++attempts <= rejections) return KernelTests.Reply(422, JsonNode.Parse("""
                {"apiVersion":"v1","kind":"Status","status":"Failure","reason":"Invalid","code":422,
                "details":{"causes":[{"field":"patch","reason":"FieldValueInvalid","message":"Invalid value: patch: testing value /metadata/resourceVersion failed: test failed"}]}}
                """u8)!.AsObject());
            accepted++; live = KernelTests.Object(intent); return KernelTests.Reply(200, live);
        });
        using var loss = new DeploymentKernelAcceptedLoss(patch: true);
        var kernel = new DeploymentKernel(intent.Binding, _ => ValueTask.FromResult(new KernelClient(
            new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, loss, api))));
        var result = await kernel.ExecuteAsync(intent);
        Assert.Equal(KernelOutcome.Uncertain, result.Outcome);
        Assert.Equal(rejections + 1, result.WriteDispatches);
        Assert.Equal(result.WriteDispatches, loss.Dispatches);
        Assert.Equal(1, loss.AcceptedResponses);
        Assert.Equal(rejections, loss.RejectedResponses);
        Assert.Equal(1, accepted);
        Assert.Equal("saved-uid", loss.AcceptedUid);
        var observationApi = new KernelTests.FakeApi((_, _) => KernelTests.Reply(200, live));
        var observer = new DeploymentKernel(intent.Binding, _ => ValueTask.FromResult(new KernelClient(
            new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, observationApi))));
        var recovered = await observer.ObserveAsync(Decode(Encode(intent)));
        Assert.Equal(KernelOutcome.Confirmed, recovered.Outcome);
        Assert.Equal(0, recovered.WriteDispatches);
        Assert.Equal("saved-uid", recovered.Receipt!.Uid);
        Assert.Equal(new[] { "GET" }, observationApi.Methods);
    }

    [Theory]
    [InlineData(403, KernelOutcome.Conflict, 1)]
    [InlineData(500, KernelOutcome.Uncertain, 0)]
    public async Task Nonaccepted_patch_preserves_outcome_and_does_not_invent_response_evidence(int status, KernelOutcome expected, int rejected)
    {
        var old = KernelTests.Intent();
        var intent = old with { ExpectedUid = "saved-uid", LastConfirmed = old.Target, TargetGeneration = 2, Operation = Guid.NewGuid() };
        var api = new KernelTests.FakeApi((request, _) => KernelTests.Reply(request.Method == HttpMethod.Get ? 200 : status, KernelTests.Object(old)));
        using var loss = new DeploymentKernelAcceptedLoss(patch: true);
        var kernel = new DeploymentKernel(intent.Binding, _ => ValueTask.FromResult(new KernelClient(
            new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, loss, api))));
        var result = await kernel.ExecuteAsync(intent);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(1, result.WriteDispatches);
        Assert.Equal(1, loss.Dispatches);
        Assert.Equal(0, loss.AcceptedResponses);
        Assert.Equal(rejected, loss.RejectedResponses);
        Assert.Null(loss.AcceptedUid);
    }
}
