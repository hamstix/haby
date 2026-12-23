using System.Text.Json;
using System.Net;
using System.Net.Http.Headers;
using Grpc.Net.Client;
using Haby.Operator.Contracts;
using Haby.PostgreSql.IntegrationTests;

internal static class ConfiguredOperatorClientControls
{
    private const string Credential = "configured-fixture-credential-sentinel";
    private sealed class Capture : HttpMessageHandler
    {
        internal bool Matched;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Matched = request.RequestUri?.AbsoluteUri == "https://127.0.0.1:43219/haby.operator.v1alpha1.ManifestOperator/SubmitGeneration" &&
                request.Headers.Authorization?.Scheme == "Bearer" && request.Headers.Authorization.Parameter == Credential;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Version = HttpVersion.Version20, Content = new ByteArrayContent(new byte[5]) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            response.TrailingHeaders.Add("grpc-status", "0");
            return Task.FromResult(response);
        }
    }
    internal static async Task Run()
    {
        var image = new GenerationRequest { DeploymentId = Guid.NewGuid().ToString("D"), Generation = 2 };
        var wait = ConfiguredDeploymentUpdateCases.ImageWait(image);
        if (wait.DeploymentId != image.DeploymentId || wait.Generation != image.Generation ||
            wait.RequestId != "configured-retain-image" || wait.Settings is not null)
            throw new InvalidOperationException("Image Wait must use the exact target and Host limits.");

        var endpoint = ConfiguredDeploymentCases.LocalOperatorEndpoint("https://0.0.0.0:43219/");
        if (endpoint.AbsoluteUri != "https://127.0.0.1:43219/")
            throw new InvalidOperationException("Local operator destination control failed.");
        using var capture = new Capture();
        using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions { HttpHandler = capture });
        var client = OperatorTestCredentials.Client(channel, Credential);
        await client.SubmitGenerationAsync(new GenerationRequest());
        if (!capture.Matched) throw new InvalidOperationException("Explicit RPC destination/credential association failed.");

        // The actual CLI helper's writer must use this explicit credential, with no cache entry for loopback.
        var config = Path.Combine(Path.GetTempPath(), "haby-configured-operator-control-" + Guid.NewGuid().ToString("N") + ".yaml");
        try
        {
            await OperatorHostIntegrationTests.WriteNativeCommitConfiguration(config, endpoint.AbsoluteUri, "pilot", Credential);
            var lines = await File.ReadAllLinesAsync(config);
            if (lines.Count(x => x.Trim() == "endpoint: " + endpoint.AbsoluteUri) != 1 ||
                lines.Count(x => x.Trim() == "token: " + Credential) != 1)
                throw new InvalidOperationException("Explicit CLI destination/credential association failed.");
        }
        finally { File.Delete(config); }
        const string applied = """
            {"data":{"desiredGeneration":{"deploymentId":"deployment","generation":2},"workloadStage":{"submission":"unknown","appliedGeneration":2}}}
            """;
        using var snapshot = JsonDocument.Parse(applied);
        ConfiguredDeploymentUpdateCases.RequireAppliedGeneration(snapshot, "deployment", 2);
        foreach (var invalid in new[]
        {
            applied.Replace("\"deployment\"", "\"other\"", StringComparison.Ordinal),
            applied.Replace("\"generation\":2", "\"generation\":1", StringComparison.Ordinal),
            applied.Replace("\"appliedGeneration\":2", "\"appliedGeneration\":1", StringComparison.Ordinal),
            applied.Replace(",\"appliedGeneration\":2", "", StringComparison.Ordinal)
        })
        {
            using var refused = JsonDocument.Parse(invalid);
            try { ConfiguredDeploymentUpdateCases.RequireAppliedGeneration(refused, "deployment", 2); }
            catch (InvalidOperationException) { continue; }
            throw new InvalidOperationException("Stale, foreign or unavailable Applied evidence was accepted.");
        }
        foreach (var (json, category) in new (string, string)[]
        {
            ("""{"formatVersion":1,"command":"deployment generation submit","outcome":"cancelled","data":{"reason":"private"}}""", "SubmitCanceled"),
            ("""{"formatVersion":1,"command":"deployment generation submit","outcome":"stopped"}""", "SubmitStopped"),
            ("""{"formatVersion":1,"command":"deployment generation submit","outcome":"unavailable"}""", "SubmitUnavailable"),
            ("""{"formatVersion":1,"command":"deployment generation submit","outcome":"unsupportedShape"}""", "SubmitUnsupported"),
            ("""{"formatVersion":1,"command":"private","outcome":"stopped"}""", "CliRefused"),
            ("""{"formatVersion":1,"command":"deployment generation submit","outcome":"private"}""", "CliRefused"),
            ("{invalid", "CliRefused")
        })
            if (StagedAcquisitionCases.ClassifySubmitRefusal(new(json)).Category != category)
                throw new InvalidOperationException("Staged Submit failure classification differs.");
        var typedSubmit = StagedAcquisitionCases.ClassifySubmitRefusal(new("""
            {"formatVersion":1,"command":"deployment generation submit","outcome":"cancelled","data":{"stage":"Publication","reason":"private"}}
            """));
        var absentSubmit = StagedAcquisitionCases.ClassifySubmitRefusal(new("""
            {"formatVersion":1,"command":"deployment generation submit","outcome":"cancelled","data":{"stage":"private"}}
            """));
        if (typedSubmit != ("SubmitCanceled", "Publication") || absentSubmit != ("SubmitCanceled", "Unavailable"))
            throw new InvalidOperationException("Staged Submit stage classification differs.");
        const string bareWait = """
            {"formatVersion":1,"command":"deployment generation wait","outcome":"deadline","data":{
              "requestId":"private-synthetic","currentReady":false,"originalRequestReady":false,"replayed":false,
              "members":[],"total":0,"currentApplied":false,"originalRequestApplied":false,"completionReason":"not-ready",
              "nextAction":"private-synthetic","retirementCompleted":false},"diagnostics":[]}
            """;
        foreach (var (json, stderr, expected) in new (string, bool, string)[]
        {
            (bareWait, false, "WaitBareDeadline"),
            (bareWait, true, "WaitStderr"),
            ("", false, "WaitEnvelope"),
            ("{invalid", false, "WaitEnvelope"),
            (new string('x', 1024 * 1024 + 1), false, "WaitEnvelope"),
            (bareWait.Replace("generation wait", "generation submit", StringComparison.Ordinal), false, "WaitEnvelope"),
            (bareWait.Replace("\"deadline\"", "\"unavailable\"", StringComparison.Ordinal), false, "WaitTypedRefusal"),
            (bareWait.Replace("\"deadline\"", "\"private-synthetic\"", StringComparison.Ordinal), false, "WaitEnvelope"),
            (bareWait.Replace("\"currentApplied\":false", "\"currentApplied\":true", StringComparison.Ordinal), false, "WaitEnvelope"),
            (bareWait.Replace("\"total\":0", "\"total\":0,\"submittedId\":\"private-synthetic\"", StringComparison.Ordinal), false, "WaitTypedRefusal"),
            (bareWait.Replace("\"members\":[]", "\"members\":[{}]", StringComparison.Ordinal), false, "WaitTypedRefusal"),
            (bareWait.Replace("\"members\":[]", "\"members\":null", StringComparison.Ordinal), false, "WaitEnvelope")
        })
            if (StagedAcquisitionCases.ClassifyWaitRefusal(new(json), stderr) != expected)
                throw new InvalidOperationException("Staged ordinary Wait failure classification differs.");
        using var bareWaitJson = JsonDocument.Parse(bareWait);
        if (!StagedAcquisitionCases.CanReadUnappliedWaitReply(new(bareWait), 3) ||
            StagedAcquisitionCases.CanReadUnappliedWaitReply(new(bareWait), 1) ||
            StagedAcquisitionCases.CanReadUnappliedWaitReply(new(bareWait.Replace("\"deadline\"", "\"unavailable\"", StringComparison.Ordinal)), 3) ||
            StagedAcquisitionCases.CanReadUnappliedWaitReply(new(bareWait.Replace("\"total\":0", "\"total\":1", StringComparison.Ordinal)), 3))
            throw new InvalidOperationException("Staged CLI deadline acceptance differs.");
        var bareReply = PostgreSqlPairImportTests.ReadStagedWait(bareWaitJson.RootElement.GetProperty("data"u8), bareDeadline: true);
        if (bareReply.Outcome != "deadline" || bareReply.RequestId != "private-synthetic" || bareReply.Total != 0 ||
            bareReply.Members.Count != 0 || bareReply.HasSubmittedId || bareReply.CurrentReady || bareReply.CurrentApplied)
            throw new InvalidOperationException("Staged CLI deadline cast changed request identity or invented proof.");
        Console.WriteLine("PASS configured Staged Wait refusal categories, canonical deadline parsing and bounded redaction");
        Console.WriteLine("PASS configured-operator-client-controls exact-loopback-same-port; explicit-RPC-credential; explicit-CLI-config-credential; no-network");
    }
}
