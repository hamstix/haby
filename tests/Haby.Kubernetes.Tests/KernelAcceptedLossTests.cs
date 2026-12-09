using System.Collections.Immutable;
using System.Net;
using System.Text.Json.Nodes;
using k8s;
using Xunit;
using static DeploymentKernelK28Diagnostics;
using static Haby.Kubernetes.DeploymentIntents;

namespace Haby.Kubernetes.Tests;

public sealed class KernelAcceptedLossTests
{
    [Fact]
    public void K28_uses_a_separate_owned_deployment_and_an_image_change()
    {
        var shared = KernelTests.Intent() with { ExpectedUid = "shared-uid", TargetGeneration = 2 };
        var fixture = DeploymentKernelK28Fixture.Create(shared);
        var patch = DeploymentKernelK28Fixture.Patch(fixture, "fixture-uid");

        Assert.NotEqual(shared.Name, fixture.Name);
        Assert.NotEqual(shared.Owner, fixture.Owner);
        Assert.NotEqual(shared.ManagedWorkload, fixture.ManagedWorkload);
        Assert.Null(fixture.ExpectedUid);
        Assert.Null(fixture.LastConfirmed);
        Assert.Equal(1, fixture.TargetGeneration);
        Assert.Equal(shared.Namespace, fixture.Namespace);
        Assert.Equal(shared.Target.Probes, fixture.Target.Probes);
        Assert.Equal(shared.Target.Ports, fixture.Target.Ports);
        Assert.Equal("fixture-uid", patch.ExpectedUid);
        Assert.Equal(fixture.Target, patch.LastConfirmed);
        Assert.Equal(fixture.Name, patch.Name);
        Assert.Equal(fixture.Owner, patch.Owner);
        Assert.Equal(fixture.TargetGeneration + 1, patch.TargetGeneration);
        Assert.NotEqual(fixture.Operation, patch.Operation);
        Assert.NotEqual(fixture.Target.Image, patch.Target.Image);
        Assert.Equal(fixture.Target, patch.Target with { Image = fixture.Target.Image });
        Assert.Equal(Encode(patch), Encode(Decode(Encode(patch))));
    }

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
            new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, loss, api))))
        {
            CapturePatchRejectionShape = true
        };
        var result = await kernel.ExecuteAsync(intent);
        Assert.Equal(KernelOutcome.Uncertain, result.Outcome);
        Assert.Equal(rejections + 1, result.WriteDispatches);
        Assert.Equal(result.WriteDispatches, loss.Dispatches);
        Assert.Equal(1, loss.AcceptedResponses);
        Assert.Equal(rejections, loss.RejectedResponses);
        Assert.Equal(rejections == 0 ? RejectedPatchStatus.Unknown : RejectedPatchStatus.S422, loss.LastRejectedPatchStatus);
        Assert.Equal(rejections == 0 ? DeploymentKernel.PatchRejectionShape.Unknown : DeploymentKernel.PatchRejectionShape.ResourceVersionTest, kernel.LastPatchRejectionShape);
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
    [InlineData(400, KernelOutcome.Conflict, 1)]
    [InlineData(401, KernelOutcome.Conflict, 1)]
    [InlineData(403, KernelOutcome.Conflict, 1)]
    [InlineData(404, KernelOutcome.Conflict, 1)]
    [InlineData(409, KernelOutcome.Conflict, 1)]
    [InlineData(422, KernelOutcome.Conflict, 1)]
    [InlineData(500, KernelOutcome.Uncertain, 0)]
    public async Task Nonaccepted_patch_preserves_outcome_and_does_not_invent_response_evidence(int status, KernelOutcome expected, int rejected)
    {
        var old = KernelTests.Intent();
        var intent = old with { ExpectedUid = "saved-uid", LastConfirmed = old.Target, TargetGeneration = 2, Operation = Guid.NewGuid() };
        var api = new KernelTests.FakeApi((request, _) => KernelTests.Reply(request.Method == HttpMethod.Get ? 200 : status,
            request.Method == HttpMethod.Patch && status == 422 ? JsonNode.Parse("""
                {"apiVersion":"v1","kind":"Status","status":"Failure","reason":"Invalid","code":422,
                "details":{"causes":[{"field":"patch","reason":"FieldValueInvalid","message":"private-sentinel"}]}}
                """u8)!.AsObject() : KernelTests.Object(old)));
        using var loss = new DeploymentKernelAcceptedLoss(patch: true);
        var kernel = new DeploymentKernel(intent.Binding, _ => ValueTask.FromResult(new KernelClient(
            new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, loss, api))))
        {
            CapturePatchRejectionShape = true
        };
        var result = await kernel.ExecuteAsync(intent);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(1, result.WriteDispatches);
        Assert.Equal(1, loss.Dispatches);
        Assert.Equal(0, loss.AcceptedResponses);
        Assert.Equal(rejected, loss.RejectedResponses);
        Assert.Null(loss.AcceptedUid);
        Assert.Equal(rejected == 0 ? RejectedPatchStatus.Unknown : (RejectedPatchStatus)status, loss.LastRejectedPatchStatus);
        Assert.Equal(status == 422 ? DeploymentKernel.PatchRejectionShape.InvalidPatch : DeploymentKernel.PatchRejectionShape.Unknown,
            kernel.LastPatchRejectionShape);
        Assert.DoesNotContain("private-sentinel", Format(result.Outcome, result.Code, KernelOutcome.NotConfirmed, null,
            loss.Dispatches, loss.AcceptedResponses, loss.RejectedResponses, result.WriteDispatches, 0, 0, false, false,
            loss.LastRejectedPatchStatus, kernel.LastPatchRejectionShape));
    }

    [Fact]
    public async Task Recognized_resource_version_rejection_then_fresh_read_failure_matches_the_single_write_outcome()
    {
        var old = KernelTests.Intent();
        var intent = old with { ExpectedUid = "saved-uid", LastConfirmed = old.Target, TargetGeneration = 2, Operation = Guid.NewGuid() };
        var live = KernelTests.Object(old);
        var reads = 0;
        var api = new KernelTests.FakeApi((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
                return ++reads == 1 ? KernelTests.Reply(200, live) : KernelTests.Reply(409);
            return KernelTests.Reply(422, JsonNode.Parse("""
                {"apiVersion":"v1","kind":"Status","status":"Failure","reason":"Invalid","code":422,
                "details":{"causes":[{"field":"patch","reason":"FieldValueInvalid","message":"Invalid value: patch: testing value /metadata/resourceVersion failed: test failed"}]}}
                """u8)!.AsObject());
        });
        using var loss = new DeploymentKernelAcceptedLoss(patch: true);
        var kernel = new DeploymentKernel(intent.Binding, _ => ValueTask.FromResult(new KernelClient(
            new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, loss, api))))
        {
            CapturePatchRejectionShape = true
        };
        var initial = await kernel.ExecuteAsync(intent);
        var recoveryApi = new KernelTests.FakeApi((_, _) => KernelTests.Reply(200, live));
        var observer = new DeploymentKernel(intent.Binding, _ => ValueTask.FromResult(new KernelClient(
            new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, recoveryApi))));
        var recovered = await observer.ObserveAsync(Decode(Encode(intent)));

        Assert.Equal(new[] { "GET", "PATCH", "GET" }, api.Methods);
        Assert.Equal(new[] { "GET" }, recoveryApi.Methods);
        var record = Format(initial.Outcome, initial.Code, recovered.Outcome, recovered.Code, loss.Dispatches,
            loss.AcceptedResponses, loss.RejectedResponses, initial.WriteDispatches, recovered.WriteDispatches, recoveryApi.Methods.Count(method => method != "GET"),
            loss.AcceptedUid == intent.ExpectedUid, recovered.Receipt?.Uid == intent.ExpectedUid, loss.LastRejectedPatchStatus, kernel.LastPatchRejectionShape);
        Assert.Equal("Q243 kernel k28 Conflict api-conflict NotConfirmed evidence-not-confirmed 1 0 1 1 0 0 false false Reject S422 rv-test", record);
    }

    [Fact]
    public async Task Fixture_keeps_the_last_rejection_status_and_returns_the_original_unread_response()
    {
        HttpResponseMessage? original = null;
        MemoryStream? body = null;
        var api = new KernelTests.FakeApi((_, call) =>
        {
            body = new MemoryStream("private-sentinel"u8.ToArray());
            original = new HttpResponseMessage(call switch { 1 => (HttpStatusCode)422, 2 => HttpStatusCode.Conflict, 3 => HttpStatusCode.InternalServerError, _ => HttpStatusCode.OK })
            {
                Content = new StreamContent(body)
            };
            return original;
        });
        using var loss = new DeploymentKernelAcceptedLoss(patch: true, observeOnly: true) { InnerHandler = api };
        using var invoker = new HttpMessageInvoker(loss, disposeHandler: false);
        foreach (var expected in new[] { RejectedPatchStatus.S422, RejectedPatchStatus.S409, RejectedPatchStatus.S409, RejectedPatchStatus.S409 })
        {
            using var request = new HttpRequestMessage(HttpMethod.Patch, "https://fixture.invalid/");
            using var actual = await invoker.SendAsync(request, CancellationToken.None);
            Assert.Same(original, actual);
            Assert.Equal(0, body!.Position);
            Assert.Equal(expected, loss.LastRejectedPatchStatus);
        }
        Assert.Equal(2, loss.RejectedResponses);
        Assert.Equal(1, loss.AcceptedResponses);
        Assert.Null(loss.AcceptedUid);
    }
}
