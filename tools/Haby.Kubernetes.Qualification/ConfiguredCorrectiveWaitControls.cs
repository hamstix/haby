using System.Collections.Immutable;
using System.Text.Json;
using k8s.Models;
using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Persistence.PostgreSql;
using GenerationReadinessMember = Haby.Operator.Contracts.GenerationReadinessMember;
using static ConfiguredCorrectiveWaitDiagnostics.AwaitSite;

// Data-only producer controls. Never connect to Host, PostgreSQL or Kubernetes.
internal static class ConfiguredCorrectiveWaitControls
{
    private static async Task CheckFailedSubmitProof()
    {
        const string input = "fixture-fingerprint";
        var id = Guid.CreateVersion7();
        var origin = new RolloutOrigin("Workload/api/main", id, "fixture-operation", id, null, "fixture-receipt", "fixture-hash");
        var checkpoint = new GenerationStageCheckpointRow
        {
            Id = id, DeploymentId = id, Generation = 2, FormatVersion = 1, InputFingerprint = input,
            EvidenceJson = RolloutJson.Encode(new SubmittedProof(1, "WorkloadsSubmitted", id, 2, input, [origin]))
        };
        checkpoint.EvidenceFingerprint = ResourcesReadyCheckpointCodec.Hash(checkpoint.EvidenceJson);
        using var lifetime = new ConfiguredLifecycle(report: _ => { });
        var completed = ConfiguredCorrectiveSubmitProof.Evaluate(input, ConfiguredCorrectiveSubmitProof.Evidence.Confirmed, origin, [checkpoint]);
        var read = await ConfiguredCorrectiveSubmitProof.CaptureAsync(lifetime, _ => Task.FromResult(completed));
        var absent = ConfiguredCorrectiveSubmitProof.Evaluate(input, ConfiguredCorrectiveSubmitProof.Evidence.Missing, null, []);
        var independent = ConfiguredCorrectiveSubmitProof.Evaluate(input, ConfiguredCorrectiveSubmitProof.Evidence.Confirmed, origin, []);
        var ambiguous = ConfiguredCorrectiveSubmitProof.Evaluate(input, ConfiguredCorrectiveSubmitProof.Evidence.Confirmed, origin, [checkpoint, checkpoint]);
        var foreign = ConfiguredCorrectiveSubmitProof.Evaluate(input, ConfiguredCorrectiveSubmitProof.Evidence.Confirmed,
            origin with { DispatchAttempt = Guid.CreateVersion7() }, [checkpoint]);
        var canceled = await ConfiguredCorrectiveSubmitProof.CaptureAsync(lifetime, _ => throw new OperationCanceledException());
        var failed = await ConfiguredCorrectiveSubmitProof.CaptureAsync(lifetime, _ => throw new IOException("protected-unavailable"));
        var clock = new MigrationPodSnapshotControls.ManualClock();
        using var bounded = new ConfiguredLifecycle(clock: clock, report: _ => { });
        var late = await ConfiguredCorrectiveSubmitProof.CaptureAsync(bounded, _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(2), dispatchTimers: false);
            return Task.FromResult(completed);
        });
        clock.Advance(TimeSpan.FromSeconds(145), dispatchTimers: false);
        var invokedWithoutRoom = false;
        var insufficient = await ConfiguredCorrectiveSubmitProof.CaptureAsync(bounded, _ =>
        {
            invokedWithoutRoom = true;
            return Task.FromResult(completed);
        });
        if (read.Record != "Q243 configured corrective-submit-proof Complete Confirmed Confirmed" ||
            absent.Record != "Q243 configured corrective-submit-proof Complete Missing Missing" ||
            independent.Record != "Q243 configured corrective-submit-proof Complete Confirmed Missing" ||
            ambiguous.Record != "Q243 configured corrective-submit-proof Complete Confirmed Ambiguous" || foreign != ambiguous ||
            canceled.Record != "Q243 configured corrective-submit-proof Canceled Unknown Unknown" ||
            failed.Record != "Q243 configured corrective-submit-proof Unavailable Unknown Unknown" ||
            late != canceled || insufficient.Record != "Q243 configured corrective-submit-proof Insufficient Unknown Unknown" ||
            invokedWithoutRoom)
            throw new InvalidOperationException("Failed corrective Submit evidence differs.");
    }

    private sealed class CorrectiveCaptureSpy : IInternalActionHandler, IInternalWorkloadUpdatePlanner, IInternalWorkloadCorrectionPlanner
    {
        internal readonly CorrectivePhysicalUpdate Expected = new(new("fixture", "image"), new("fixture", "{}"), null);
        internal readonly CorrectivePhysicalWorkloadFact Physical = new(default!, Guid.Empty, Guid.Empty, "intent", "receipt");
        internal CorrectiveDocumentDelta? Document { get; set; }
        internal CorrectiveSelectionDelta? Selection { get; set; }
        internal int Calls { get; private set; }

        public CorrectivePhysicalUpdate CapturePhysicalCorrection(InternalActionContext current, DurablePlanningInputs target,
            string targetVersion, CorrectivePhysicalWorkloadFact physical, CorrectiveDocumentDelta? document = null, CorrectiveSelectionDelta? selection = null)
        {
            if (targetVersion != "target" || !ReferenceEquals(physical, Physical) || !ReferenceEquals(document, Document) || !ReferenceEquals(selection, Selection))
                throw new InvalidOperationException("Corrective capture arguments differ.");
            Calls++;
            return Expected;
        }

        public DurableActionPayload CaptureUpdate(InternalActionContext previous, DurablePlanningInputs target,
            string targetVersion, string intent, string receipt) =>
            throw new InvalidOperationException("Corrective wrapper used ordinary UPDATE capture.");

        public CorrectiveConfirmedObject CaptureConfirmedObject(InternalActionContext previous, string intent, string receipt) =>
            throw new NotSupportedException();
        public CorrectiveImageDelta CaptureCorrection(DurablePlanningInputs previous, string previousVersion,
            DurablePlanningInputs target, string targetVersion, ProviderInput.Workload subject, WorkloadAdoptionMember? retainedAdoption = null) => throw new NotSupportedException();
        public InternalActionContract Contract => throw new NotSupportedException();
        public bool ObservationRecovery => false;
        public string Prepare(InternalActionContext context) => throw new NotSupportedException();
        public bool Validate(InternalActionContext context, string payload) => throw new NotSupportedException();
        public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation) =>
            throw new NotSupportedException();
        public ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token) =>
            throw new NotSupportedException();
        public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token) =>
            throw new NotSupportedException();
    }

    private static void CheckCorrectiveWrapperCapture()
    {
        var inner = new CorrectiveCaptureSpy();
        IInternalWorkloadCorrectionPlanner wrapper = new ConfiguredCorrectiveReadinessHandler(inner, new());
        var failures = new List<Exception>();
        foreach (var (document, selection) in new (CorrectiveDocumentDelta?, CorrectiveSelectionDelta?)[]
        {
            (null, null),
            (new("api", "main", "settings", ResourcesReadyCheckpointCodec.Hash("property"),
                ResourcesReadyCheckpointCodec.Hash("before"), ResourcesReadyCheckpointCodec.Hash("after")), null),
            (null, new("api", "main", ["other", "settings"], ["settings"], Removed: "other"))
        })
        {
            inner.Document = document;
            inner.Selection = selection;
            try
            {
                if (!ReferenceEquals(inner.Expected, wrapper.CapturePhysicalCorrection(null!, null!, "target", inner.Physical, document, selection)))
                    throw new InvalidOperationException("Corrective wrapper replaced the captured delta.");
            }
            catch (Exception failure) { failures.Add(failure); }
        }
        if (failures.Count != 0) throw new AggregateException("Corrective wrapper capture failed.", failures);
        if (inner.Calls != 3) throw new InvalidOperationException("Corrective wrapper capture count differs.");
    }

    private static void CheckDocumentBudget()
    {
        static void Require(bool valid)
        {
            if (!valid) throw new InvalidOperationException("Configured document lifecycle or routing differs.");
        }

        var document = ConfiguredLifecycle.ForConfiguredMode("--configured-document");
        Require(document == ConfiguredLifecycle.Profile.Document);
        foreach (var mode in new[] { "--configured-deployment", "--configured-history", "--configured-update-diagnostic" })
        {
            var profile = ConfiguredLifecycle.ForConfiguredMode(mode);
            using var standard = new ConfiguredLifecycle(clock: new MigrationPodSnapshotControls.ManualClock(), report: _ => { }, profile: profile);
            Require(profile == ConfiguredLifecycle.Profile.Standard && standard.Functional.Remaining == TimeSpan.FromSeconds(150) &&
                standard.Remaining == TimeSpan.FromSeconds(240));
        }

        var clock = new MigrationPodSnapshotControls.ManualClock();
        using var lifetime = new ConfiguredLifecycle(clock: clock, report: _ => { }, profile: document);
        Require(lifetime.Functional.Remaining == TimeSpan.FromSeconds(305) && lifetime.Remaining == TimeSpan.FromSeconds(355));
        using (var normal = lifetime.Start(ConfiguredLifecycle.Kind.NativeCli))
        {
            Require(normal.Remaining == TimeSpan.FromSeconds(30));
            normal.Complete();
        }

        clock.Advance(TimeSpan.FromSeconds(304));
        using var final = lifetime.Start(ConfiguredLifecycle.Kind.NativeCli);
        Require(final.Remaining == TimeSpan.FromSeconds(1) && lifetime.Remaining == TimeSpan.FromSeconds(51));
        clock.Advance(TimeSpan.FromSeconds(1), dispatchTimers: false);
        Require(final.Remaining == TimeSpan.Zero && lifetime.Functional.Remaining == TimeSpan.Zero &&
            lifetime.Remaining == TimeSpan.FromSeconds(50) && !lifetime.Token.IsCancellationRequested);
        try { final.Complete(); throw new InvalidOperationException("Late document child completion accepted."); }
        catch (OperationCanceledException) { }
        try { lifetime.Functional.Complete(); throw new InvalidOperationException("Late document functional completion accepted."); }
        catch (OperationCanceledException) { }
        clock.Advance(TimeSpan.FromSeconds(50));
        Require(lifetime.Token.IsCancellationRequested && lifetime.Remaining == TimeSpan.Zero);
    }

    internal static void Run()
    {
        CheckDocumentBudget();
        CheckCorrectiveWrapperCapture();
        CheckRolloutProof();
        CheckFailedSubmitProof().GetAwaiter().GetResult();
        var original = Console.Out;
        void Scenario(string name, Action action, int expected, bool failed)
        {
            var writer = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            try { Console.SetOut(writer); action(); }
            finally { Console.SetOut(original); }
            var text = writer.ToString();
            var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length != expected || lines.Length > 3 || text.Contains("protected", StringComparison.Ordinal) ||
                lines.Any(x => x.Length > 160) || lines.Any(x => x.Contains(" Failure ", StringComparison.Ordinal) ||
                    x.StartsWith("Q243 configured corrective InitialFailure ", StringComparison.Ordinal)) != failed)
                throw new InvalidOperationException("Corrective wait record/privacy bound failed.");
            Console.WriteLine("CASE " + name); Console.Write(text);
        }
        Scenario("success", () =>
        {
            var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            var pending = new GenerationReadinessMember { Subject = "protected-subject", Outcome = "Pending", Code = "rollout-pending" };
            for (var i = 0; i < 10000; i++) { value.Submitted(); value.Reply(false, false, false, "protected-password", [pending]); }
            value.Reply(true, true, true, "applied", [new() { Outcome = "Ready", Code = "ready" }]);
            value.Dispose(); value.Dispose(); value.Submitted();
        }, 2, false);
        Scenario("local", () =>
        {
            using var local = new CancellationTokenSource();
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            value.Submitted(); value.Link(local.Token);
            value.Reply(false, false, false, "not-ready", [new() { Outcome = "Pending", Code = "rollout-pending" }]);
            local.Cancel(); local.Dispose(); value.Failed(new OperationCanceledException("protected-password"), PollDelay);
        }, 3, true);
        Scenario("outer", () =>
        {
            using var outer = new CancellationTokenSource(); using var linked = new CancellationTokenSource();
            using var value = new ConfiguredCorrectiveWaitDiagnostics(outer.Token);
            value.Link(linked.Token); linked.Cancel(); outer.Cancel(); linked.Dispose(); outer.Dispose();
            value.Failed(new RpcException(new(StatusCode.Internal, "protected-details")), WaitRpc);
        }, 2, true);
        Scenario("unknown", () =>
        {
            var primary = new InvalidOperationException("protected-password"); Exception? observed = null;
            try
            {
                using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
                try
                {
                    value.Submitted();
                    value.Reply(false, false, false, "protected-details", [new() { Outcome = "protected-outcome", Code = "protected-code" }]);
                    throw primary;
                }
                catch (Exception error) { value.Failed(error); throw; }
            }
            catch (Exception error) { observed = error; }
            if (!ReferenceEquals(primary, observed)) throw new InvalidOperationException("Primary exception replaced.");
        }, 3, true);
        Scenario("multiple", () =>
        {
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            value.Reply(false, false, false, "not-ready", [new() { Outcome = "Pending", Code = "progress-deadline" }, new() { Outcome = "protected-outcome" }]);
        }, 1, false);
        Scenario("empty", () =>
        {
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            value.Reply(false, false, false, "not-ready", [new() { Outcome = "Pending", Code = "progress-deadline" }]);
            value.Reply(false, false, false, "not-ready", []);
        }, 1, false);
        Scenario("adapter", () =>
        {
            var deployment = ApplicationDeploymentId.New();
            var subject = new ProviderInput.Workload(ManifestLocalId.Create("api"), ManifestLocalId.Create("main"));
            var target = new DeploymentIntent(4, new(EnvironmentRecordId.New().ToString(), ProviderInstanceId.New().ToString(), 1, "haby.kubernetes/v1"),
                "api", "main", "standard", 1, "fixture", "protected-deployment", Guid.Parse(deployment.ToString()), Guid.NewGuid(), 2, Guid.NewGuid(),
                new("protected-container", "registry.example/app:v2", 1, "RollingUpdate", "25%", "25%", 0, 600,
                    ImmutableSortedDictionary<string, string>.Empty, [], ImmutableSortedDictionary<string, Haby.Kubernetes.Contracts.ContainerPort>.Empty,
                    new(null, null, null)), null, null);
            var deploymentObject = DeploymentObjects.Read(DeploymentObjects.Create(target));
            deploymentObject["metadata"]!["uid"] = "protected-uid";
            deploymentObject["metadata"]!["resourceVersion"] = "1";
            deploymentObject["metadata"]!["generation"] = 1;
            var receipt = DeploymentObjects.Receipt(deploymentObject, target, ConfirmationSource.Response);
            var observation = DeploymentReadiness.Evaluate(deploymentObject, target, receipt);
            var capture = new ConfiguredCorrectiveAdapterObservation();
            using var scope = capture.Open(deployment, target.TargetGeneration, subject);
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None, scope);
            var context = new InternalActionContext(new(deployment, DeploymentGeneration.Create(target.TargetGeneration), OperationId.Create("fixture")),
                null!, subject, null!, null!, "fixture", target.Operation, target.ManagedWorkload, null);
            scope.Returned(context, DeploymentIntents.Encode(target), DeploymentIntents.Encode(receipt), observation);
        }, 1, false);
        Scenario("podSnapshot", () =>
        {
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            value.Submitted();
            value.Failed(new RpcException(new(StatusCode.Unavailable, "protected-error")), WaitRpc);
            value.PodSnapshot(new(ConfiguredCorrectivePodSnapshot.Replacement.RunningUnready, true, true));
            value.PodSnapshot(default);
        }, 3, true);
        foreach (var status in Enum.GetValues<StatusCode>())
            Scenario("rpc" + (int)status, () =>
            {
                using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
                value.Failed(new RpcException(new(status, "protected-details")), WaitRpc);
            }, 2, true);
        Scenario("rpcOther", () =>
        {
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            value.Failed(new RpcException(new((StatusCode)999, "protected-details")), WaitRpc);
        }, 2, true);
        void InitialDocumentFailure(string name, ConfiguredCorrectiveDiagnostics.InitialDocument.Step step, string? reply,
            Exception error, CancellationToken outer = default, CancellationToken recipient = default) =>
            Scenario(name, () =>
            {
                using var phase = new ConfiguredCorrectiveDiagnostics();
                phase.Enter(ConfiguredCorrectiveDiagnostics.Phase.BadSubmitWait);
                var document = new ConfiguredCorrectiveDiagnostics.InitialDocument(outer);
                document.Enter(step, recipient);
                if (reply is not null) document.SubmitReply(reply);
                document.Failed(error);
            }, 2, true);
        InitialDocumentFailure("documentOid", ConfiguredCorrectiveDiagnostics.InitialDocument.Step.DatabaseOid, null,
            new InvalidOperationException("protected-OID"));
        InitialDocumentFailure("documentSubmit", ConfiguredCorrectiveDiagnostics.InitialDocument.Step.Submit, "stopped",
            new InvalidOperationException("protected-stop"));
        InitialDocumentFailure("documentUnknown", ConfiguredCorrectiveDiagnostics.InitialDocument.Step.Submit, "protected-outcome",
            new RpcException(new(StatusCode.Unavailable, "protected-details")));
        using (var outer = new CancellationTokenSource())
        using (var recipient = new CancellationTokenSource())
        {
            recipient.Cancel();
            InitialDocumentFailure("documentRecipient", ConfiguredCorrectiveDiagnostics.InitialDocument.Step.ReadyPod, "submitted",
                new OperationCanceledException("protected-recipient"), outer.Token, recipient.Token);
            outer.Cancel();
            InitialDocumentFailure("documentOuter", ConfiguredCorrectiveDiagnostics.InitialDocument.Step.PodToken, "submitted",
                new OperationCanceledException("protected-outer"), outer.Token, recipient.Token);
        }
        InitialDocumentFailure("documentDelivery", ConfiguredCorrectiveDiagnostics.InitialDocument.Step.Delivery, "submitted",
            new RpcException(new(StatusCode.PermissionDenied, "protected-credential")));

        // Reporting IO must not replace a primary result, even while unwinding.
        var primaryIO = new InvalidOperationException("protected-primary"); Exception? observedIO = null;
        try
        {
            Console.SetOut(new FailedWriter());
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            try { value.Submitted(); throw primaryIO; }
            catch (Exception error) { value.Failed(error); throw; }
        }
        catch (Exception error) { observedIO = error; }
        finally { Console.SetOut(original); }
        if (!ReferenceEquals(primaryIO, observedIO)) throw new InvalidOperationException("Diagnostic IO replaced primary.");
    }
    private static void CheckRolloutProof()
    {
        const string image = "registry.example/app:corrected";
        var prior = new DeploymentReceipt(4, null!, "namespace", "workload", Guid.Empty, Guid.Empty, 1, Guid.Empty, "same-uid", 1,
            new("app", "registry.invalid/haby/absent:never", 1, "RollingUpdate", "25%", "25%", 0, 600,
                ImmutableSortedDictionary<string, string>.Empty, [], ImmutableSortedDictionary<string, Haby.Kubernetes.Contracts.ContainerPort>.Empty, new(null, null, null)),
            ConfirmationSource.Response);
        var target = prior with { KubernetesGeneration = 2, Projection = prior.Projection with { Replicas = 2, Image = image, MinReadySeconds = 1, ProgressDeadlineSeconds = 599 } };
        var accepted = Guid.CreateVersion7();
        var marker = Guid.CreateVersion7();
        var managed = Guid.CreateVersion7();
        var binding = new KubernetesBinding(EnvironmentRecordId.New().ToString(), ProviderInstanceId.New().ToString(), 1, "haby.kubernetes/v1");
        var intent = new DeploymentIntent(4, binding, "api", "main", "fixture", 1, prior.Namespace, prior.Name,
            accepted, managed, 2, marker, target.Projection, prior.Uid, prior.Projection);
        var receipt = target with { Binding = binding, Owner = accepted, TargetGeneration = 2, Operation = marker, ManagedWorkload = managed };
        var row = new DurableActionIntentRow { DeploymentId = accepted, Generation = 2, Marker = marker,
            ManagedIdentity = managed, Component = "api", LocalId = "main", Payload = DeploymentIntents.Encode(intent) };
        if (!ConfiguredCorrectiveSubmitProof.MatchesReceipt(row, intent, receipt, prior.Uid, false))
            throw new InvalidOperationException("Exact corrective receipt refused.");
        foreach (var (foreignIntent, foreignReceipt) in new[]
        {
            (intent with { Owner = managed }, receipt with { Owner = managed }),
            (intent with { TargetGeneration = 3 }, receipt with { TargetGeneration = 3 }),
            (intent with { Operation = accepted }, receipt with { Operation = accepted }),
            (intent with { ManagedWorkload = marker }, receipt with { ManagedWorkload = marker })
        })
        {
            row.Payload = DeploymentIntents.Encode(foreignIntent);
            if (ConfiguredCorrectiveSubmitProof.MatchesReceipt(row, foreignIntent, foreignReceipt, prior.Uid, false))
                throw new InvalidOperationException("Foreign corrective receipt accepted.");
        }
        using var plan = JsonDocument.Parse("""
            {"componentId":"api","workloadId":"main","confirmedObjectIdentity":"same-uid",
             "previousImage":"registry.invalid/haby/absent:never","targetImage":"registry.example/app:corrected",
             "previousReplicas":1,"targetReplicas":2,"previousMinReadySeconds":0,"targetMinReadySeconds":1,"previousRolloutSeconds":600,"targetRolloutSeconds":599}
            """);
        if (!ConfiguredCorrectiveCases.MatchesRolloutPlan(plan.RootElement, prior, image) ||
            ConfiguredCorrectiveCases.MatchesRolloutPlan(plan.RootElement, prior with { Uid = "foreign" }, image) ||
            ConfiguredCorrectiveCases.MatchesRolloutPlan(plan.RootElement, prior, "wrong-image"))
            throw new InvalidOperationException("Configured corrective replica Plan proof differs.");
        using var changedPlan = JsonDocument.Parse(plan.RootElement.GetRawText().Replace("\"targetReplicas\":2", "\"targetReplicas\":1", StringComparison.Ordinal));
        if (ConfiguredCorrectiveCases.MatchesRolloutPlan(changedPlan.RootElement, prior, image))
            throw new InvalidOperationException("Configured corrective stale replica Plan accepted.");

        var sameImage = prior with { Projection = prior.Projection with { Image = image } };
        const string previousTemplate = "exact-before";
        const string targetTemplate = "exact-target";
        var property = Haby.Application.ResourcesReadyCheckpointCodec.Hash("CorrectiveLiteral");
        using var document = JsonDocument.Parse($$"""
            {
              "componentId":"api","workloadId":"main","confirmedObjectIdentity":"same-uid",
              "previousImage":"{{image}}","targetImage":"{{image}}",
              "documentDelta":{"documentId":"settings","propertyFingerprint":"{{property}}",
                "previousFingerprint":"{{previousTemplate}}","targetFingerprint":"{{targetTemplate}}"}
            }
            """);
        if (!ConfiguredCorrectiveCases.MatchesDocumentPlan(document.RootElement, sameImage, image, previousTemplate, targetTemplate) ||
            ConfiguredCorrectiveCases.MatchesDocumentPlan(document.RootElement, sameImage, "foreign-image", previousTemplate, targetTemplate) ||
            ConfiguredCorrectiveCases.MatchesDocumentPlan(document.RootElement, sameImage with { Uid = "foreign" }, image, previousTemplate, targetTemplate) ||
            ConfiguredCorrectiveCases.MatchesDocumentPlan(document.RootElement, sameImage, image, previousTemplate, "foreign-template") ||
            ConfiguredCorrectiveCases.MatchesDocumentPlan(plan.RootElement, sameImage, image, previousTemplate, targetTemplate))
            throw new InvalidOperationException("Configured corrective document Plan proof differs.");

        using var selection = JsonDocument.Parse($$"""
            {
              "componentId":"api","workloadId":"main","confirmedObjectIdentity":"same-uid",
              "previousImage":"{{image}}","targetImage":"{{image}}","documents":["settings"],
              "selectionRemoval":{"removedDocumentId":"other","before":["other","settings"],"after":["settings"]}
            }
            """);
        if (!ConfiguredCorrectiveCases.MatchesSelectionPlan(selection.RootElement, sameImage, image) ||
            ConfiguredCorrectiveCases.MatchesSelectionPlan(selection.RootElement, sameImage with { Uid = "foreign" }, image) ||
            ConfiguredCorrectiveCases.MatchesSelectionPlan(selection.RootElement, sameImage, "foreign-image"))
            throw new InvalidOperationException("Configured corrective selection Plan proof differs.");
        using var wrongSelection = JsonDocument.Parse(selection.RootElement.GetRawText()
            .Replace("other", "foreign", StringComparison.Ordinal));
        if (ConfiguredCorrectiveCases.MatchesSelectionPlan(wrongSelection.RootElement, sameImage, image))
            throw new InvalidOperationException("Configured corrective foreign removal accepted.");

        using var addition = JsonDocument.Parse($$"""
            {
              "componentId":"api","workloadId":"main","confirmedObjectIdentity":"same-uid",
              "previousImage":"{{image}}","targetImage":"{{image}}","documents":["other","settings"],
              "selectionAddition":{"addedDocumentId":"other","before":["settings"],"after":["other","settings"]}
            }
            """);
        using var wrongAddition = JsonDocument.Parse(addition.RootElement.GetRawText()
            .Replace("other", "foreign", StringComparison.Ordinal));
        if (!ConfiguredCorrectiveCases.MatchesAdditionPlan(addition.RootElement, sameImage, image) ||
            ConfiguredCorrectiveCases.MatchesAdditionPlan(addition.RootElement, sameImage with { Uid = "foreign" }, image) ||
            ConfiguredCorrectiveCases.MatchesAdditionPlan(addition.RootElement, sameImage, "foreign-image") ||
            ConfiguredCorrectiveCases.MatchesAdditionPlan(wrongAddition.RootElement, sameImage, image) ||
            ConfiguredCorrectiveCases.MatchesAdditionPlan(selection.RootElement, sameImage, image))
            throw new InvalidOperationException("Configured corrective addition Plan proof differs.");

        using var profile = JsonDocument.Parse($$"""
            {
              "componentId":"api","workloadId":"main","confirmedObjectIdentity":"same-uid",
              "previousImage":"{{image}}","targetImage":"{{image}}","documents":["other","settings"],
              "documentDelta":{"documentId":"settings","propertyFingerprint":"{{ResourcesReadyCheckpointCodec.Hash("CorrectiveProfileLiteral")}}",
                "previousFingerprint":"{{previousTemplate}}","targetFingerprint":"{{targetTemplate}}",
                "profile":{"profileId":"corrective-runtime-profile","previousRevision":1,"targetRevision":2}
              }
            }
            """);
        using var wrongProfile = JsonDocument.Parse(profile.RootElement.GetRawText()
            .Replace("corrective-runtime-profile", "foreign-profile", StringComparison.Ordinal));
        using var wrongRevision = JsonDocument.Parse(profile.RootElement.GetRawText()
            .Replace("\"targetRevision\":2", "\"targetRevision\":3", StringComparison.Ordinal));
        if (!ConfiguredCorrectiveCases.MatchesProfilePlan(profile.RootElement, sameImage, image, previousTemplate, targetTemplate) ||
            ConfiguredCorrectiveCases.MatchesProfilePlan(profile.RootElement, sameImage with { Uid = "foreign" }, image, previousTemplate, targetTemplate) ||
            ConfiguredCorrectiveCases.MatchesProfilePlan(wrongProfile.RootElement, sameImage, image, previousTemplate, targetTemplate) ||
            ConfiguredCorrectiveCases.MatchesProfilePlan(wrongRevision.RootElement, sameImage, image, previousTemplate, targetTemplate) ||
            ConfiguredCorrectiveCases.MatchesProfilePlan(profile.RootElement, sameImage, image, previousTemplate, "foreign-template") ||
            ConfiguredCorrectiveCases.MatchesProfilePlan(document.RootElement, sameImage, image, previousTemplate, targetTemplate))
            throw new InvalidOperationException("Configured corrective Profile Plan proof differs.");

        var live = new V1Deployment
        {
            Metadata = new() { Uid = prior.Uid, Generation = 1 },
            Spec = new() { Replicas = 1 },
            Status = new()
        };
        if (!ConfiguredCorrectiveCases.MatchesRolloutProjection(live, prior, 1, 0, 600, requireReady: false) ||
            ConfiguredCorrectiveCases.MatchesRolloutProjection(live, prior, 1, 0, 600, requireReady: true))
            throw new InvalidOperationException("Configured corrective initial projection control differs.");
        live.Metadata.Generation = 2;
        live.Spec.Replicas = 2;
        live.Spec.MinReadySeconds = 1;
        live.Spec.ProgressDeadlineSeconds = 599;
        live.Status.ObservedGeneration = 2;
        live.Status.ReadyReplicas = 2;
        live.Status.AvailableReplicas = 2;
        if (!ConfiguredCorrectiveCases.MatchesRolloutProjection(live, target, 2, 1, 599, requireReady: true) ||
            ConfiguredCorrectiveCases.MatchesRolloutProjection(live, target with { Uid = "foreign" }, 2, 1, 599, requireReady: true) ||
            ConfiguredCorrectiveCases.MatchesRolloutProjection(live, target with { Projection = prior.Projection }, 2, 1, 599, requireReady: true))
            throw new InvalidOperationException("Configured corrective final replica projection control differs.");
        using var missingMinReady = JsonDocument.Parse(plan.RootElement.GetRawText().Replace(",\"previousMinReadySeconds\":0", "", StringComparison.Ordinal));
        using var staleMinReady = JsonDocument.Parse(plan.RootElement.GetRawText().Replace("\"targetMinReadySeconds\":1", "\"targetMinReadySeconds\":0", StringComparison.Ordinal));
        if (ConfiguredCorrectiveCases.MatchesRolloutPlan(missingMinReady.RootElement, prior, image) ||
            ConfiguredCorrectiveCases.MatchesRolloutPlan(staleMinReady.RootElement, prior, image))
            throw new InvalidOperationException("Configured corrective missing or stale minimum ready time accepted.");
        live.Spec.MinReadySeconds = 0;
        if (ConfiguredCorrectiveCases.MatchesRolloutProjection(live, target, 2, 1, 599, requireReady: true))
            throw new InvalidOperationException("Configured corrective stale live minimum ready time accepted.");
        live.Spec.MinReadySeconds = 1;
        if (ConfiguredCorrectiveCases.MatchesRolloutProjection(live,
            target with { Projection = target.Projection with { MinReadySeconds = 0 } }, 2, 1, 599, requireReady: true))
            throw new InvalidOperationException("Configured corrective stale receipt minimum ready time accepted.");
        using var staleRollout = JsonDocument.Parse(plan.RootElement.GetRawText().Replace("\"targetRolloutSeconds\":599", "\"targetRolloutSeconds\":600", StringComparison.Ordinal));
        if (ConfiguredCorrectiveCases.MatchesRolloutPlan(staleRollout.RootElement, prior, image))
            throw new InvalidOperationException("Configured corrective stale rollout deadline Plan accepted.");
        live.Spec.ProgressDeadlineSeconds = 600;
        if (ConfiguredCorrectiveCases.MatchesRolloutProjection(live, target, 2, 1, 599, requireReady: true))
            throw new InvalidOperationException("Configured corrective stale live rollout deadline accepted.");
        live.Spec.ProgressDeadlineSeconds = 599;
        if (ConfiguredCorrectiveCases.MatchesRolloutProjection(live,
            target with { Projection = target.Projection with { ProgressDeadlineSeconds = 600 } }, 2, 1, 599, requireReady: true))
            throw new InvalidOperationException("Configured corrective stale receipt rollout deadline accepted.");
        live.Status.ObservedGeneration = 1;
        if (ConfiguredCorrectiveCases.MatchesRolloutProjection(live, target, 2, 1, 599, requireReady: true))
            throw new InvalidOperationException("Configured corrective stale controller accepted.");
        live.Status.ObservedGeneration = 2;
        live.Status.AvailableReplicas = 1;
        if (ConfiguredCorrectiveCases.MatchesRolloutProjection(live, target, 2, 1, 599, requireReady: true))
            throw new InvalidOperationException("Configured corrective unavailable replica accepted.");
    }

    private sealed class FailedWriter : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void WriteLine(string? value) => throw new IOException("protected-output");
    }
}
