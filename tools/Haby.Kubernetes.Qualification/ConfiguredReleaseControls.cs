using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using k8s;
using k8s.Autorest;
using k8s.Models;

internal static class ConfiguredReleaseControls
{
    private const string Hold = "qualification.haby.dev/old-recipient";
    private const string Rejected = """
        {"apiVersion":"v1","kind":"Status","status":"Failure","reason":"Invalid","code":422,
        "details":{"causes":[{"field":"patch","reason":"FieldValueInvalid","message":"Invalid value: patch: testing value /metadata/resourceVersion failed: test failed"}]}}
        """;

    internal static async Task Run()
    {
        foreach (var mode in new[] { "changed", "same", "uid", "owner", "name", "missing", "duplicate", "absent",
            "conflict", "invalid", "wrong-test", "transport", "canceled", "second", "version", "foreign", "repeated", "malformed",
            "ordinary", "already-absent", "released", "status-uid", "status-group" })
        {
            using var cancel = new CancellationTokenSource();
            using var probe = new Probe(mode, cancel);
            using var api = new Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, probe);
            Exception? failure = null;
            try { await ConfiguredUpdateRetirement.ReleaseAsync(api, "sample", Pod(), cancel.Token); }
            catch (Exception error) when (error is HttpOperationException or HttpRequestException or OperationCanceledException or InvalidOperationException)
            { failure = error; }
            var reread = mode is "changed" or "same" or "uid" or "owner" or "name" or "missing" or "duplicate" or "absent" or "second";
            var noWrite = mode is "already-absent" or "released";
            if ((failure is null) != (noWrite || mode is "changed" or "ordinary") || probe.Reads != (reread ? 2 : 1) ||
                probe.Patches != (noWrite ? 0 : mode is "changed" or "second" ? 2 : 1) || probe.Invalid)
                throw new InvalidOperationException("Held Pod release control failed: " + mode);
        }
        Console.WriteLine("PASS configured held Pod release guards");
    }

    private static V1Pod Pod() => new()
    {
        Metadata = new()
        {
            NamespaceProperty = "sample",
            Name = "old",
            Uid = "original",
            ResourceVersion = "1",
            OwnerReferences = [new() { ApiVersion = "apps/v1", Kind = "ReplicaSet", Name = "owner", Uid = "set", Controller = true }],
            Finalizers = [Hold, "other.dev/foreign"]
        }
    };

    private sealed class Probe(string mode, CancellationTokenSource cancel) : DelegatingHandler
    {
        internal int Reads, Patches;
        internal bool Invalid;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            HttpResponseMessage Reply(int code, string content) => new((HttpStatusCode)code)
            { RequestMessage = request, Content = new StringContent(content, Encoding.UTF8, "application/json") };
            Invalid |= request.RequestUri!.AbsolutePath != "/api/v1/namespaces/sample/pods/old";
            var pod = Pod();
            if (request.Method == HttpMethod.Get)
            {
                Reads++;
                if (mode == "already-absent") return Reply(404, "{}");
                if (mode == "released") pod.Metadata.Finalizers = ["other.dev/foreign"];
                if (Reads > 1)
                {
                    if (mode == "absent") return Reply(404, "{}");
                    if (mode != "same") pod.Metadata.ResourceVersion = "2";
                    if (mode == "uid") pod.Metadata.Uid = "changed";
                    if (mode == "owner") pod.Metadata.OwnerReferences[0].Uid = "changed";
                    if (mode == "name") pod.Metadata.OwnerReferences[0].Name = "changed";
                    pod.Metadata.Finalizers = mode switch
                    {
                        "missing" => ["other.dev/foreign"],
                        "duplicate" => [Hold, Hold],
                        _ => ["other.dev/foreign", Hold]
                    };
                }
                return Reply(200, KubernetesJson.Serialize(pod));
            }
            var index = Patches++;
            var expected = JsonNode.Parse($$"""
                [{"op":"test","path":"/metadata/uid","value":"original"},
                 {"op":"test","path":"/metadata/resourceVersion","value":"{{index + 1}}"},
                 {"op":"test","path":"/metadata/finalizers/{{index}}","value":"{{Hold}}"},
                 {"op":"remove","path":"/metadata/finalizers/{{index}}"}]
                """);
            Invalid |= request.Method != HttpMethod.Patch || !JsonNode.DeepEquals(expected,
                JsonNode.Parse(await request.Content!.ReadAsStringAsync(token)));
            if (mode == "transport") throw new HttpRequestException("Unconfirmed.");
            if (mode == "canceled") cancel.Cancel();
            if (mode == "conflict") return Reply(409, "{}");
            if (mode == "ordinary") return Reply(200, KubernetesJson.Serialize(pod));
            if (mode == "status-uid") return Reply(422, Rejected.Replace("\"causes\"", "\"uid\":\"foreign\",\"causes\"", StringComparison.Ordinal));
            if (mode == "status-group") return Reply(422, Rejected.Replace("\"causes\"", "\"group\":\"apps\",\"causes\"", StringComparison.Ordinal));
            if (mode == "invalid") return Reply(422, "{}");
            if (mode == "version") return Reply(422, Rejected.Replace("v1", "v2", StringComparison.Ordinal));
            if (mode == "foreign") return Reply(422, Rejected.Replace("\"causes\"", "\"name\":\"foreign\",\"causes\"", StringComparison.Ordinal));
            if (mode == "repeated") return Reply(422, Rejected.Replace("\"code\":422", "\"code\":409,\"code\":422", StringComparison.Ordinal));
            if (mode == "malformed") return Reply(422, Rejected.Replace("\"code\":422", "\"code\":0.1", StringComparison.Ordinal));
            if (mode == "wrong-test") return Reply(422, Rejected.Replace("resourceVersion", "uid", StringComparison.Ordinal));
            if (index == 0 || mode == "second") return Reply(422, Rejected);
            return Reply(200, KubernetesJson.Serialize(pod));
        }
    }
}
