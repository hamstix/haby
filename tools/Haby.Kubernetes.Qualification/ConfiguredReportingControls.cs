using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Kubernetes;
using Haby.Persistence.PostgreSql;
using k8s.Models;

// Source-bound diagnostic envelope only: no database, Host, subprocess or API.
// Includes every configured assertion and one-off producer, maximum caller
// multiplicities, both bounded UPDATE waits and negative cleanup suffixes.
internal static class ConfiguredReportingControls
{
    internal static void Run()
    {
        var root = Environment.GetEnvironmentVariable("HABY_TEST_SOURCE_ROOT");
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) throw new InvalidOperationException("Explicit source root required.");
        string Source(string file) => File.ReadAllText(Path.Combine(root, "tools/Haby.Kubernetes.Qualification", file + ".cs"));
        var configured = Source("ConfiguredDeploymentCases");
        if (!Source("Program").Contains("profile: ConfiguredLifecycle.ForConfiguredMode(args[2])", StringComparison.Ordinal) ||
            !File.ReadAllText(Path.Combine(root, "scripts/run-kubernetes-qualification.ps1"))
                .Contains("elseif($ConfiguredDeployment){240}else{180}", StringComparison.Ordinal))
            throw new InvalidOperationException("Configured document profile lost its real mode or hard-launcher binding.");
        if (Regex.Matches(configured, "await WithHost\\(").Count != 4 ||
            Regex.Matches(configured, "Task RunCorrection\\(bool withDocument\\) => WithHost\\(").Count != 1 ||
            Regex.Matches(configured, "await RunCorrection\\(withDocument: (?:true|false)\\);").Count != 2 ||
            Regex.Matches(configured, "Task RunUpdate\\(\\) => WithHost\\(").Count != 1 ||
            Regex.Matches(configured, "await RunUpdate\\(\\);").Count != 2 ||
            Regex.Matches(configured, "await Startup\\(").Count != 4 ||
            !Source("ConfiguredUpdateRetirement").Contains("MaximumRounds: 128", StringComparison.Ordinal))
            throw new InvalidOperationException("Configured caller multiplicities changed; re-inventory reporting bounds.");
        const string documentMarker = "Q243 configured corrective document verified";
        var scalar = configured.IndexOf("var scalar = await Correct(selectionOnly: false);", StringComparison.Ordinal);
        var selection = configured.IndexOf("await Correct(selectionOnly: true);", StringComparison.Ordinal);
        var addition = configured.IndexOf("await Correct(selectionOnly: false, additionForeign: scalar);", StringComparison.Ordinal);
        var profile = configured.IndexOf("await Correct(selectionOnly: false, profileOnly: true);", StringComparison.Ordinal);
        var documentContour = configured.IndexOf("await RunCorrection(withDocument: true);", StringComparison.Ordinal);
        var documentComplete = documentContour < 0 ? -1 : configured.IndexOf("lifetime.Functional.Complete();", documentContour, StringComparison.Ordinal);
        var documentProof = configured.IndexOf(documentMarker, StringComparison.Ordinal);
        if (scalar < 0 || selection <= scalar || addition <= selection || profile <= addition || documentContour <= profile || documentComplete <= documentContour ||
            documentProof <= documentComplete || Regex.Matches(configured, documentMarker).Count != 1 ||
            Source("ConfiguredCorrectiveCases").Contains(documentMarker, StringComparison.Ordinal))
            throw new InvalidOperationException("Document proof must follow all four corrective cases and functional completion.");
        var correctiveSource = Source("ConfiguredCorrectiveCases");
        var unpublished = correctiveSource.IndexOf("await RequireDenial(addedRequest, priorHeaders!", StringComparison.Ordinal);
        var submitted = correctiveSource.IndexOf("waitDiagnostics.Submitted();", StringComparison.Ordinal);
        var published = correctiveSource.IndexOf("publish.Status != \"Published\"", StringComparison.Ordinal);
        var predecessorDelivery = correctiveSource.IndexOf("await RequireAddedDocument(addedRequest, priorHeaders!);", StringComparison.Ordinal);
        var firstWait = correctiveSource.IndexOf("await client.WaitGenerationAsync(new()", submitted, StringComparison.Ordinal);
        if (unpublished < 0 || submitted <= unpublished || published <= submitted || predecessorDelivery <= published ||
            firstWait <= predecessorDelivery)
            throw new InvalidOperationException("The same predecessor credential must prove denial before publication and delivery after publication before corrective Wait.");
        var updateCaller = Source("ConfiguredDeploymentUpdateCases");
        if (!updateCaller.Contains("recipientDiagnostic: diagnostics.Recipient", StringComparison.Ordinal) ||
            !updateCaller.Contains("value => diagnostics.Completion(value.Stage.ToString(), value.Predicate.ToString())", StringComparison.Ordinal))
            throw new InvalidOperationException("Configured reporting observer is no longer bound to the actual caller.");
        var text = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        var original = Console.Out;
        try
        {
            Console.SetOut(text);
            Console.WriteLine("Q243 configured entry start");
            foreach (var file in new[] { "ConfiguredDeploymentCases", "ConfiguredDeploymentUpdateCases", "ConfiguredCorrectiveCases", "ConfiguredUpdateRetirement" })
            {
                var source = Source(file);
                // Every fixed success emission at its actual lexical caller; all
                // alternate failures are exercised separately below. Host builds
                // execute six times, Startup four; other fixed sites once.
                foreach (Match match in Regex.Matches(source, "Console\\.WriteLine\\(\"((?:Q243 configured|PASS configured-)[^\"]+)\"\\)"))
                {
                    var line = match.Groups[1].Value;
                    if (line == "Q243 configured corrective document verified" || // Only the separate document contour emits this proof.
                        line.EndsWith(" failed", StringComparison.Ordinal) || line.Contains("Expired", StringComparison.Ordinal) ||
                        line.Contains("DrainExhausted", StringComparison.Ordinal) || line.Contains("DrainOwnershipRefused", StringComparison.Ordinal)) continue;
                    var count = line.StartsWith("Q243 configured host-", StringComparison.Ordinal) ? 6 :
                        line.StartsWith("Q243 configured pod-startup", StringComparison.Ordinal) ? 4 : 1;
                    for (var i = 0; i < count; i++) Console.WriteLine(line);
                }
                foreach (Match match in Regex.Matches(source, "\"((?:C|R|A|B|U)[0-9]{2}-[a-zA-Z0-9-]+)\""))
                {
                    var id = match.Groups[1].Value;
                    if (file == "ConfiguredDeploymentCases") ConfiguredDeploymentCases.Check(true, id);
                    else if (file == "ConfiguredDeploymentUpdateCases") ConfiguredDeploymentUpdateCases.Check(true, id);
                    else ConfiguredUpdateRetirement.Check(true, id);
                }
            }
            using (var corrective = new ConfiguredCorrectiveDiagnostics())
            {
                foreach (var phase in Enum.GetValues<ConfiguredCorrectiveDiagnostics.Phase>())
                { corrective.Enter(phase); corrective.Complete(); }
            }
            using (var wait = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None))
            { wait.Submitted(); wait.Reply(true, true, true, "applied", [new() { Outcome = "Ready", Code = "ready" }]); }
            using (var lifetime = new ConfiguredLifecycle())
            {
                var source = Source("ConfiguredDeploymentCases");
                var cliCalls = Regex.Matches(source, "ConfiguredNativeCli\\.Run\\(").Count;
                for (var i = 0; i < cliCalls; i++)
                {
                    using var phase = lifetime.Start(ConfiguredLifecycle.Kind.NativeCli);
                    ConfiguredCliProcess.WithOwnedConfigurationAsync(() => Task.FromResult("complete"), () => { }, phase.Complete).GetAwaiter().GetResult();
                }
                using (var delivery = lifetime.Start(ConfiguredLifecycle.Kind.Delivery)) delivery.Complete();
                lifetime.Functional.Complete();
                lifetime.Complete();
            }
            var updateSource = Source("ConfiguredDeploymentUpdateCases");
            foreach (Match match in Regex.Matches(updateSource, "(Begin|Require)\\(UpdateStage\\.([A-Za-z0-9]+)"))
            {
                var stage = Enum.Parse<ConfiguredDeploymentUpdateDiagnostics.Stage>(match.Groups[2].Value);
                if (stage == ConfiguredDeploymentUpdateDiagnostics.Stage.ExpectedLoss) continue; // This Require is the failure-only unexpected-return branch.
                Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Progress(stage, ConfiguredDeploymentUpdateDiagnostics.State.Start));
                Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Progress(stage, match.Groups[1].Value == "Require" ?
                    ConfiguredDeploymentUpdateDiagnostics.State.Passed : ConfiguredDeploymentUpdateDiagnostics.State.Completed));
            }
            Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Wire(200, 1));
            Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Progress(ConfiguredDeploymentUpdateDiagnostics.Stage.ExpectedLoss, ConfiguredDeploymentUpdateDiagnostics.State.Observed));
            var confirmed = new InternalActionResult(InternalActionOutcome.Confirmed, "observation-confirmed");
            Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Result(ConfiguredDeploymentUpdateDiagnostics.Stage.Recover, confirmed, 1));
            foreach (var stage in new[] { ConfiguredDeploymentUpdateDiagnostics.Stage.DelegateExecute, ConfiguredDeploymentUpdateDiagnostics.Stage.DelegateObserve })
                Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Delegated(stage, confirmed, 1));
            var output = new ConfiguredRetirementDiagnostics.Output();
            // Two WaitUpdate calls, each bounded to128 rounds by the real caller.
            for (var i = 0; i < 256; i++)
            {
                output.Completion("Begin", "Unknown");
                output.Completion("Recipients", "Unknown");
                output.Recipient(new(1, 1, i < 128 ? 1 : 0, RecipientProjectionFailure.None, RecipientProjectionFailure.None));
                output.Completion("CloseRequest", "Unknown");
            }
            foreach (var stage in Enum.GetValues<UpdateCompletionStage>().Where(x => x is not (UpdateCompletionStage.Unknown or UpdateCompletionStage.PrerequisiteIncomplete)))
                output.Completion(stage.ToString(), "Unknown");
            // Existing Wait wrappers retain returned complete member inventory.
            for (var i = 0; i < 2; i++)
                ConfiguredRetirementDiagnostics.WaitAsync(() => ValueTask.FromResult(new RolloutResult(true, null, null, RolloutStop.Complete,
                    [new("protected-subject", Guid.Empty, DateTimeOffset.MaxValue, RolloutBudget.Active, new(RolloutOutcome.Ready, "ready"))],
                    AppliedGeneration: 2, CompletionReason: "applied")), 2).GetAwaiter().GetResult();
            ConfiguredRetirementDiagnostics.ReadHeldAsync(() => Task.FromResult(new V1Pod())).GetAwaiter().GetResult();
            foreach (var condition in new[] { "U09Ready", "U09NotApplied", "U09OldRecipients", "U09HeldUid", "U09Terminating", "U11Ready", "U11Applied", "U11Generation" })
                Console.WriteLine(ConfiguredRetirementDiagnostics.Condition(condition, true));
            Console.WriteLine(ConfiguredRetirementDiagnostics.Finalizer(null));
            Console.WriteLine(ConfiguredRetirementDiagnostics.Finalizer(true) + " ReleasePatch AfterVersionRejection Returned");
            Console.WriteLine(ConfiguredRetirementDiagnostics.Finalizer(null));
            Console.WriteLine(ConfiguredRetirementDiagnostics.Finalizer(false));
            Console.WriteLine("Q243 configured rpc OK");
        }
        finally { Console.SetOut(original); }
        var envelope = text.ToString();
        Console.WriteLine("CASE full"); Console.Write(envelope);
        Console.WriteLine("CASE negative"); Console.Write(envelope);
        Console.WriteLine("Q243 configured update-replacement-commit failed");
        // Worst-case suffix: first failure after all repetitive success callbacks,
        // failed release/namespace/catalog plus CLI termination/output categories.
        // Worst-case conservative suffix retains all nine successes plus a rejected failure.
        using (var corrective = new ConfiguredCorrectiveDiagnostics())
        { corrective.Enter(ConfiguredCorrectiveDiagnostics.Phase.OidProof); corrective.Reject(ConfiguredCorrectiveDiagnostics.Result.CopiedProof); }
        Console.WriteLine(ConfiguredCorrectiveWaitDiagnostics.FailureRecord(ConfiguredCorrectiveWaitDiagnostics.FailureKind.RpcResourceExhausted,
            ConfiguredCorrectiveWaitDiagnostics.AwaitSite.PollDelay, new(ConfiguredCorrectivePodSnapshot.Replacement.UnscheduledCpuMemory, true, true)));
        var negative = new ConfiguredRetirementDiagnostics.Output();
        for (var i = 0; i < 256; i++)
        {
            negative.Completion("Begin", "Unknown");
            negative.Recipient(new(1, 1, 0, RecipientProjectionFailure.None, RecipientProjectionFailure.None));
        }
        for (var i = 0; i < 256; i++)
        {
            negative.Completion("PrerequisiteIncomplete", "UpdateInventoryMissing");
            negative.Recipient(new(1, 1, 1, RecipientProjectionFailure.Container, RecipientProjectionFailure.Shape));
        }
        foreach (var phase in new[] { "Primary", "DrainCleanup", "ReleaseCleanup", "NamespaceAbsence", "WaitThrew", "HeldReadThrew" })
            Console.WriteLine(ConfiguredRetirementDiagnostics.Failure(phase, new OperationCanceledException("protected-secret")));
        foreach (var phase in new[] { "cleanup-namespace", "cleanup-catalog" }) Console.WriteLine("Q243 configured " + phase + " failed");
        using (var lifetime = new ConfiguredLifecycle())
        {
            foreach (var handoff in Enum.GetValues<ConfiguredLifecycle.Handoff>()) lifetime.Mark(handoff);
            using var cli = lifetime.Start(ConfiguredLifecycle.Kind.NativeCli);
            cli.NoteIncomplete("Output");
        }
        try { ConfiguredDeploymentCases.Check(false, "C07-complete-saved-projection-and-Pod-identity"); }
        catch (InvalidOperationException) { }
        foreach (var (invocation, exit) in new[]
        {
            (ConfiguredNativeCli.CorrectiveInvocation.Execute, 1),
            (ConfiguredNativeCli.CorrectiveInvocation.Submit, 0)
        })
        {
            try
            {
                ConfiguredNativeCli.RunCorrective(invocation, () =>
                {
                    ConfiguredNativeCli.RequireProcessResult(exit, 0, "protected-output", "protected-error");
                    throw new InvalidOperationException("Unexpected valid process result.");
                }).GetAwaiter().GetResult();
            }
            catch (InvalidOperationException failure) when (failure.Message == "Configured CLI result invalid; output withheld.") { }
        }
        using (var response = ConfiguredNativeCli.RunCorrective(ConfiguredNativeCli.CorrectiveInvocation.Submit,
            () => Task.FromResult(System.Text.Json.JsonDocument.Parse("{}"))).GetAwaiter().GetResult())
        {
            if (response.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                throw new InvalidOperationException("Corrective CLI success result differs.");
        }
        var proofCalls = 0;
        foreach (var output in new[] { "", """
            {"formatVersion":1,"command":"deployment generation submit","outcome":"stopped","data":{"stage":"Deployment","reason":"api-conflict","subject":"protected-subject","requiresInspection":true}}
            """, """
            {"formatVersion":1,"command":"deployment generation submit","outcome":"stopped","data":{"stage":"Deployment","reason":"api-conflict","subject":"commit-secret-sentinel","requiresInspection":true}}
            """, """
            {"formatVersion":1,"command":"deployment generation submit","outcome":"stopped","data":{"stage":"Deployment","reason":"api-conflict","subject":"never-connect","requiresInspection":false}}
            """ })
        {
            try
            {
                ConfiguredNativeCli.RunCorrective(ConfiguredNativeCli.CorrectiveInvocation.LegacySubmit, () =>
                {
                    ConfiguredNativeCli.RequireProcessResult(1, 0, output, "", submit: true);
                    throw new InvalidOperationException("Unexpected valid process result.");
                }, output.Length == 0 ? () =>
                {
                    proofCalls++;
                    throw new IOException("protected-unavailable");
                } : null).GetAwaiter().GetResult();
            }
            catch (InvalidOperationException failure) when (failure.Message == "Configured CLI result invalid; output withheld.") { }
        }
        if (proofCalls != 1) throw new InvalidOperationException("Corrective failure observation count differs.");
        try
        {
            ConfiguredNativeCli.RunCorrective(ConfiguredNativeCli.CorrectiveInvocation.LegacySubmit, () =>
            {
                ConfiguredNativeCli.RequireProcessResult(3, 0, "", "RPC failed: Internal\nSubmission response unavailable; protected-id", submit: true);
                throw new InvalidOperationException("Unexpected valid process result.");
            }).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException failure) when (failure.Message == "Configured CLI result invalid; output withheld.") { }
        foreach (var (exit, output, error, expected) in new[]
        {
            (1, "wrong-shape", "", "OtherEnvelope Unavailable None"),
            (3, "", "protected-error", "Stderr Unavailable None"),
            (3, """{"formatVersion":1,"command":"deployment generation submit","outcome":"stopped"}""", "", "OtherEnvelope Unavailable None"),
            (1, """{"formatVersion":1,"command":"deployment generation submit","outcome":"stopped"}""", "", "OtherEnvelope Unavailable None"),
            (1, """{"formatVersion":1,"command":"deployment generation submit","outcome":"stopped","data":[]}""", "", "OtherEnvelope Unavailable None"),
            (1, """{"formatVersion":1,"command":"deployment generation submit","outcome":"stopped","data":{"stage":"Deployment"}}""", "", "OtherEnvelope Unavailable None"),
            (1, """{"formatVersion":1,"command":"deployment generation submit","outcome":"stopped","data":{"requiresInspection":"true"}}""", "", "OtherEnvelope Unavailable None"),
            (1, """{"formatVersion":1,"command":"deployment generation submit","outcome":"stopped","data":{"requiresInspection":true,"stage":7}}""", "", "OtherEnvelope Unavailable None"),
            (1, """{"formatVersion":1,"command":"deployment generation submit","outcome":"stopped","data":{"requiresInspection":true,"reason":null}}""", "", "OtherEnvelope Unavailable None"),
            (1, """{"formatVersion":1,"command":"deployment generation submit","outcome":"stopped","data":{"requiresInspection":false,"stage":"protected-stage","reason":"protected-reason"}}""", "", "SubmitStopped Unavailable Other"),
            (3, """{"formatVersion":1,"command":"deployment generation submit","outcome":"unavailable","data":{"requiresInspection":true,"reason":"storage-unavailable"}}""", "", "SubmitUnavailable Unavailable StorageUnavailable")
        })
            if (StagedAcquisitionCases.ClassifyCorrectiveSubmitExit(exit, output, error) != expected)
                throw new InvalidOperationException("Corrective Submit exit classification differs.");
        Console.WriteLine("Q243 configured cli-tail Output");
        Console.WriteLine("Q243 configured cli-tail Termination");
        // Full bounded supplemental rejection/read-only diagnosis, rather than
        // testing only its formatter. The real UPDATE caller has one PATCH.
        using var rejected = new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity);
        var patch = new JsonArray(new JsonObject { ["op"] = "test", ["path"] = "/metadata/uid", ["value"] = "protected-uid" });
        var causes = string.Join(",", Enumerable.Repeat("{\"reason\":\"FieldValueInvalid\",\"message\":\"protected-secret\",\"field\":\"protected-field\"}", 16));
        foreach (var record in ConfiguredDeploymentPatchStatus.Classify(rejected, "{\"reason\":\"Invalid\",\"details\":{\"causes\":[" + causes + "]}}", patch)) Console.WriteLine(record);
        foreach (var predicate in Enum.GetValues<ConfiguredDeploymentUpdateDiagnostics.Predicate>())
            Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Proof(predicate, false, null));
        foreach (var probe in new[] { ConfiguredDeploymentPatchStatus.ProbeCase.Control, ConfiguredDeploymentPatchStatus.ProbeCase.BootstrapValueTest })
            Console.WriteLine(ConfiguredDeploymentPatchStatus.Probe(probe, 422));
        Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Wire(422, 1));
        Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Progress(ConfiguredDeploymentUpdateDiagnostics.Stage.ExpectedLoss, ConfiguredDeploymentUpdateDiagnostics.State.Failed));
        Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Failure(ConfiguredDeploymentUpdateDiagnostics.Stage.U06PatchUid, 1));
    }
}
