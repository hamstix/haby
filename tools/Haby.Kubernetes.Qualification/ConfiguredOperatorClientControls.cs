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
    private sealed class AttemptClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task ImageRetentionAsync(GenerationRequest image)
    {
        static string Id() => Guid.NewGuid().ToString("D");
        var clock = new AttemptClock();
        var deadline = clock.GetUtcNow().AddMinutes(2);
        var submitted = new WorkloadSubmissionProgress
        {
            DeploymentId = image.DeploymentId, Generation = 2, DesiredGeneration = 2, AppliedGeneration = 1,
            SubmittedId = Id(), ResourcesReadyId = Id(), Submission = "submitted", Total = 1, Completed = 1,
            Members = { new WorkloadSubmissionMember
            {
                Component = "api", Workload = "main", Documents = "notApplicable", Identity = "notApplicable",
                Publication = "notApplicable", RuntimeAuthority = "notApplicable", Submission = "confirmed", OperationId = "update"
            } }
        };
        var checkpoint = new CommitReply
        {
            Status = CommitStatus.Found, DesiredGeneration = new() { DeploymentId = image.DeploymentId, Generation = 2 },
            WorkloadStage = new() { Submission = "submitted", AppliedGeneration = 1 }, WorkloadSubmission = submitted.Clone()
        };
        var pending = new GenerationReadinessReply
        {
            Outcome = "observed", Stop = "Complete", SubmittedId = submitted.SubmittedId, SavedReadyId = Id(),
            CurrentReady = true, OriginalRequestReady = true, AppliedGeneration = 1,
            CompletionReason = "old-recipients-present", Total = 1,
            Members = { new GenerationReadinessMember
            {
                Subject = "Workload/api/main", AttemptId = Id(), DeadlineUtc = deadline.ToString("O"),
                Budget = "Active", Outcome = "Ready", Code = "ready"
            } }
        };
        var applied = pending.Clone();
        applied.CurrentApplied = applied.OriginalRequestApplied = applied.RetirementCompleted = true;
        applied.RetirementId = Id();
        applied.CompletionReason = "applied";
        applied.AppliedGeneration = 2;
        var requests = new List<string>();
        var inspected = 0;
        await ConfiguredDeploymentUpdateCases.WaitImageAsync(image, submitted, clock, (request, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            requests.Add(request.RequestId);
            if (request.DeploymentId != image.DeploymentId || request.Generation != 2 || request.Settings is not null)
                throw new InvalidOperationException("Image Wait changed target or limits.");
            var reply = (requests.Count == 1 ? pending : applied).Clone();
            reply.RequestId = request.RequestId;
            if (requests.Count == 3)
            {
                reply.Replayed = true;
                reply.CurrentApplied = reply.CurrentReady = false;
            }
            return Task.FromResult(reply);
        }, _ =>
        {
            inspected++;
            return Task.FromResult(checkpoint);
        }, _ => { }, CancellationToken.None);
        if (inspected != 1 || requests.Count != 3 || requests[0] == requests[1] || requests[1] != requests[2])
            throw new InvalidOperationException("Image Wait did not advance and replay the successful request.");

        using var cancel = new CancellationTokenSource();
        try
        {
            await ConfiguredDeploymentUpdateCases.WaitImageAsync(image, submitted, clock, (request, _) =>
            {
                if (cancel.IsCancellationRequested) throw new InvalidOperationException("Repeated after cancellation.");
                var result = pending.Clone();
                result.RequestId = request.RequestId;
                return Task.FromResult(result);
            }, _ => throw new InvalidOperationException("Inspected after cancellation."), stage =>
            {
                if (stage == "Q243 configured update-image-pending failed") cancel.Cancel();
            }, cancel.Token);
            throw new InvalidOperationException("Image Wait ignored cancellation.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }

        foreach (var change in new Action<GenerationReadinessReply>[]
        {
            x => x.RequestId = Id(), x => x.SubmittedId = Id(), x => x.Replayed = true, x => x.SavedReadyId = "",
            x => x.Outcome = "refused", x => x.Outcome = "unknown", x => x.Outcome = "deadline",
            x => x.AppliedGeneration = 2, x => x.OriginalRequestApplied = true, x => x.RetirementId = Id(),
            x => x.Members[0].DeadlineUtc = DateTimeOffset.UnixEpoch.ToString("O"),
            x => x.Members[0].DeadlineUtc = deadline.ToOffset(TimeSpan.FromHours(1)).ToString("O"),
            x => x.Members[0].Subject = "Workload/peer/main", x => x.Members[0].Budget = "Expired",
            x => x.Members[0].Outcome = "Pending", x => x.Members[0].Code = "unknown",
            x => x.CompletionReason = "recipient-evidence-incomplete", x => x.Members.Add(x.Members[0].Clone())
        }) await RejectAsync(1, change);
        await RejectAsync(1, _ => { }, stale: true);
        await RejectAsync(2, x => x.Members[0].AttemptId = Id());
        await RejectAsync(2, x => x.SavedReadyId = Id());
        await RejectAsync(2, x => x.RequestId = Id(), replay: true);
        await RejectAsync(1, _ => { }, expireDuringInspection: true);

        async Task RejectAsync(int expected, Action<GenerationReadinessReply> change, bool stale = false, bool replay = false,
            bool expireDuringInspection = false)
        {
            var calls = 0;
            var reads = 0;
            try
            {
                await ConfiguredDeploymentUpdateCases.WaitImageAsync(image, submitted, clock, (request, _) =>
                {
                    if (++calls > expected) throw new InvalidOperationException("Unexpected repeat.");
                    var result = (calls == 1 && !replay ? pending : applied).Clone();
                    result.RequestId = request.RequestId;
                    if (replay && calls == 2)
                    {
                        result.Replayed = true;
                        result.CurrentApplied = result.CurrentReady = false;
                    }
                    if (calls == expected) change(result);
                    return Task.FromResult(result);
                }, _ =>
                {
                    reads++;
                    if (expireDuringInspection) clock.Now = deadline;
                    var saved = checkpoint.Clone();
                    if (stale) saved.WorkloadSubmission.ResourcesReadyId = Id();
                    return Task.FromResult(saved);
                }, _ => { }, CancellationToken.None);
            }
            catch (InvalidOperationException) when (calls == expected && reads == (stale || expireDuringInspection || expected == 2 && !replay ? 1 : 0)) { return; }
            throw new InvalidOperationException("Invalid image readiness evidence accepted.");
        }
        Console.WriteLine("PASS configured image Wait pending, checkpoint, replay and strict refusal controls.");
    }

    internal static async Task Run()
    {
        var image = new GenerationRequest { DeploymentId = Guid.NewGuid().ToString("D"), Generation = 2 };
        await ImageRetentionAsync(image);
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
