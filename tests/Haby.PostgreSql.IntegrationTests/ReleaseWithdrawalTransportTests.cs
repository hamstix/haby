using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Kubernetes;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    // Adapter control only. Every request terminates in this handler against copies
    // of the planned objects. No issued Host action or catalog mutation occurs.
    private sealed class WithdrawalTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private static async Task CheckWithdrawalTransportAsync(InternalActionContext controller, InternalActionContext account,
        WorkloadPlanAbsenceFixture fixture, string workerPath, string accountPath)
    {
        var objects = new Dictionary<string, JsonNode>
        {
            [workerPath] = fixture.RetiringDeployment!.DeepClone(),
            [accountPath] = fixture.RetiringAccount!.DeepClone()
        };
        var removed = new List<string>();
        var absent = new HashSet<string>();
        var permissions = 0;
        var reads = 0;
        async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken token)
        {
            HttpResponseMessage Reply(JsonNode body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
            {
                RequestMessage = request, Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            token.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath;
            Assert.Equal("fixture.invalid", request.RequestUri.Host);
            if (request.Method == HttpMethod.Post)
            {
                if (path == "/apis/authentication.k8s.io/v1/selfsubjectreviews")
                    return Reply(JsonNode.Parse("""{"status":{"userInfo":{"username":"operator"}}}"""u8)!);
                Assert.Equal("/apis/authorization.k8s.io/v1/selfsubjectaccessreviews", path);
                permissions++;
                return Reply(JsonNode.Parse("""{"status":{"allowed":true}}"""u8)!);
            }
            if (request.Method == HttpMethod.Delete)
            {
                Assert.Equal(removed.Count == 0 ? workerPath : accountPath, path);
                var options = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!;
                if (path == workerPath) Assert.Equal("Foreground", options["propagationPolicy"]!.GetValue<string>());
                foreach (var field in new[] { "uid", "resourceVersion" })
                    Assert.Equal(objects[path]["metadata"]![field]!.GetValue<string>(), options["preconditions"]![field]!.GetValue<string>());
                Assert.True(absent.Add(path));
                removed.Add(path);
                throw new HttpRequestException("Simulated response loss");
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            reads++;
            if (path == "/api/v1/namespaces/test")
                return Reply(new JsonObject
                {
                    ["metadata"] = new JsonObject { ["name"] = "test", ["uid"] = fixture.RemovalNamespace },
                    ["status"] = new JsonObject { ["phase"] = "Active" }
                });
            if (objects.TryGetValue(path, out var item))
            {
                if (!absent.Contains(path)) return Reply(item);
                return Reply(new JsonObject
                {
                    ["apiVersion"] = "v1", ["kind"] = "Status", ["status"] = "Failure", ["reason"] = "NotFound", ["code"] = 404,
                    ["details"] = new JsonObject
                    {
                        ["name"] = item["metadata"]!["name"]!.GetValue<string>(), ["group"] = path == workerPath ? "apps" : "",
                        ["kind"] = path == workerPath ? "deployments" : "serviceaccounts"
                    }
                }, HttpStatusCode.NotFound);
            }
            Assert.True(path.EndsWith("/horizontalpodautoscalers", StringComparison.Ordinal) ||
                request.RequestUri.Query.Contains("limit=512", StringComparison.Ordinal));
            return Reply(JsonNode.Parse("""{"metadata":{"resourceVersion":"9"},"items":[]}"""u8)!);
        }
        InternalReleaseDelete Adapter() => new(null!, _ => ValueTask.FromResult(new KernelClient(new k8s.Kubernetes(
            new k8s.KubernetesClientConfiguration { Host = "https://fixture.invalid" }, new WithdrawalTransport(Send)))));
        var steps = new[] { (controller, workerPath), (account, accountPath) };
        var intents = new Dictionary<string, string>();
        foreach (var (step, path) in steps)
        {
            var handler = Adapter();
            var intent = handler.Prepare(step);
            intents.Add(path, intent);
            Assert.Equal(InternalActionOutcome.Uncertain, (await handler.ExecuteAsync(step, intent, default)).Outcome);
            Assert.Equal(path, removed.Last());
            var prior = (removed.Count, permissions, reads);
            var restarted = Adapter();
            var observation = await restarted.ObserveAsync(step, intent, default);
            Assert.Equal(InternalActionOutcome.Confirmed, observation.Outcome);
            Assert.True(restarted.ValidateReceipt(step, intent, observation.Receipt!, observation: true));
            Assert.Equal((prior.Count, prior.permissions), (removed.Count, permissions));
            Assert.True(reads > prior.reads);
        }
        Assert.Equal(new[] { workerPath, accountPath }, removed);
        // Recreate the account first, while the Deployment is still absent. Then
        // change only the Deployment UID. The original intent cannot touch either.
        foreach (var (step, path) in steps.Reverse())
        {
            Assert.True(absent.Remove(path));
            var newUid = Guid.CreateVersion7().ToString();
            objects[path]["metadata"]!["uid"] = newUid;
            var handler = Adapter();
            var prior = (permissions, reads);
            Assert.Equal(InternalActionOutcome.NotConfirmed, (await handler.ObserveAsync(step, intents[path], default)).Outcome);
            Assert.Equal(prior.permissions, permissions);
            Assert.True(reads > prior.reads);
            Assert.Equal(InternalActionOutcome.Refused, (await handler.ExecuteAsync(step, intents[path], default)).Outcome);
            Assert.Equal(newUid, objects[path]["metadata"]!["uid"]!.GetValue<string>());
            Assert.Equal(new[] { workerPath, accountPath }, removed);
        }
        Assert.Empty(absent);
    }
}
