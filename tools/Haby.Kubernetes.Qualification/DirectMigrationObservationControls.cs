using Grpc.Core;
using k8s.Models;
using Haby.Operator.Contracts;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql.IntegrationTests;

internal static class DirectMigrationObservationControls
{
    internal static async Task Run()
    {
        await StagedSuccessorWaitControls.Run();
        await Check("observed", calls: 1, match: true);
        await Check("missing-first-hint", first: x => x.Progress = null);
        await Check("earlier-stage", first: x => x.Stage = "Identity");
        await Check("no-handoff", request: x => x.AdoptionManagerHandoff = false);
        await Check("closed-window", cancelled: true);
        await Check("public-not-found", saved: x => x.Status = CommitStatus.GenerationNotFound, calls: 1);
        await Check("other-deployment", saved: x => x.WorkloadSubmission.DeploymentId = "other", calls: 1);
        await Check("superseded", saved: x => x.WorkloadSubmission.DesiredGeneration++, calls: 1);
        await Check("stale-checkpoint", saved: x => x.Progress.ResourcesReady.CheckpointId = "other", calls: 1);
        await Check("stale-fingerprint", saved: x => x.Progress.ResourcesReady.InputFingerprint = "other", calls: 1);
        await Check("applied", saved: x => x.WorkloadSubmission.AppliedGeneration = 1, calls: 1);
        await Check("terminal-without-checkpoint", saved: x => x.WorkloadSubmission.ClearSubmittedId(), calls: 1);
        await Check("different-submitted-checkpoint", saved: x => x.WorkloadSubmission.SubmittedId = "other", calls: 1);
        await Check("partial", saved: x => x.WorkloadSubmission.Submission = "partial", calls: 1);
        await Check("uncertain", saved: x => x.WorkloadSubmission.Members[0].Submission = "uncertain", calls: 1);
        await Check("missing-operation", saved: x => x.WorkloadSubmission.Members[0].ClearOperationId(), calls: 1);
        await Check("unknown-member", saved: x => x.WorkloadSubmission.Members[0].Workload = "other", calls: 1);
        await Check("unavailable-authority", saved: x => x.WorkloadSubmission.Members[0].RuntimeAuthority = "revoked", calls: 1);
        await Check("closed-during-read", cancelDuringRead: true, calls: 1);
        Console.WriteLine("PASS configured direct migration observation controls: 19 deterministic cases");
        var wait = new GenerationReadinessReply
        {
            Outcome = "observed", Stop = "Complete", CurrentReady = true, CurrentApplied = true,
            RetirementCompleted = true, SubmittedId = "protected-checkpoint-sentinel"
        };
        wait.Members.Add(new GenerationReadinessMember { Subject = "protected-subject-sentinel", Outcome = "Ready", Code = "ready" });
        if (PostgreSqlPairImportTests.MigrationWaitEvidence(wait, "protected-checkpoint-sentinel") != "return observed Complete 1 1 1 match Ready ready")
            throw new InvalidOperationException("Migration Wait proof receipt differs.");
        wait.Outcome = wait.Stop = wait.Members[0].Outcome = wait.Members[0].Code = "protected-raw-sentinel";
        if (PostgreSqlPairImportTests.MigrationWaitEvidence(wait, "other") != "return other other 1 1 1 different other other")
            throw new InvalidOperationException("Migration Wait output was not redacted.");
        wait.Members.Add(wait.Members[0].Clone());
        if (PostgreSqlPairImportTests.MigrationWaitEvidence(wait, "") != "return other other 1 1 1 missing multiple none")
            throw new InvalidOperationException("Migration Wait multiple-member fallback differs.");
        Console.WriteLine("PASS configured migration Wait producer controls: 3 deterministic cases");
        CheckMigrationCompletion();
        CheckOldImageReadiness();
        CheckPureStagedLifecycle();
        CheckPublicationTiming();
        CheckSubmissionPrefixTiming();
        CheckSubmissionTerminalTiming();
        await CheckCaptureBudgetTimingAsync();
    }

    private static readonly SubmissionTimingFailure CancelledPublication =
        new(SubmissionFailureStage.Publication, SubmissionFailureOutcome.Cancelled);

    private static void CheckMigrationCompletion()
    {
        const string submittedId = "fixture-submitted";
        const long generation = 2;
        var reply = new GenerationReadinessReply
        {
            SubmittedId = submittedId, AppliedGeneration = generation, CurrentReady = true,
            CurrentApplied = true, RetirementCompleted = true
        };
        if (!PostgreSqlPairImportTests.HasExactMigrationCompletion(reply, submittedId, generation))
            throw new InvalidOperationException("Exact saved migration completion was refused.");
        foreach (Action<GenerationReadinessReply> change in new Action<GenerationReadinessReply>[]
        {
            x => x.ClearSubmittedId(), x => x.SubmittedId = "prior-submitted",
            x => x.ClearAppliedGeneration(), x => x.AppliedGeneration = generation - 1,
            x => x.CurrentReady = false, x => x.CurrentApplied = false, x => x.RetirementCompleted = false
        })
        {
            var changed = reply.Clone();
            change(changed);
            if (PostgreSqlPairImportTests.HasExactMigrationCompletion(changed, submittedId, generation))
                throw new InvalidOperationException("Wrong migration completion was accepted.");
        }
        if (PostgreSqlPairImportTests.HasExactMigrationCompletion(reply, null, generation))
            throw new InvalidOperationException("Migration completion accepted an absent expected checkpoint.");
        Console.WriteLine("PASS configured migration exact submitted generation, readiness, retirement and Applied");
    }

    private static void CheckOldImageReadiness()
    {
        V1Deployment Fresh()
        {
            var deployment = MigrationBaseline.DeploymentTarget();
            deployment.Metadata.NamespaceProperty = "fixture";
            deployment.Metadata.Uid = "original";
            deployment.Metadata.Generation = 2;
            deployment.Status = new() { ObservedGeneration = 2, UpdatedReplicas = 1, ReadyReplicas = 1, AvailableReplicas = 1 };
            return deployment;
        }
        var original = Fresh();
        var container = original.Spec.Template.Spec.Containers.Single();
        if (container.Image != MigrationBaseline.OldImage || container.ImagePullPolicy != "IfNotPresent")
            throw new InvalidOperationException("Old image must be acquired by Kubernetes under its pinned reference.");
        var baseline = new MigrationBaseline(original, new(), new());
        if (!baseline.IsReady(Fresh())) throw new InvalidOperationException("Exact old-image readiness was refused.");
        foreach (Action<V1Deployment> change in new Action<V1Deployment>[]
        {
            value => value.Status.ObservedGeneration--,
            value => value.Status.UpdatedReplicas = 0,
            value => value.Status.ReadyReplicas = 0,
            value => value.Status.AvailableReplicas = 0
        })
        {
            var current = Fresh();
            change(current);
            if (baseline.IsReady(current)) throw new InvalidOperationException("Pending or stale old-image rollout was accepted.");
        }
        foreach (Action<V1Deployment> change in new Action<V1Deployment>[]
        {
            value => value.Metadata.Uid = "foreign",
            value => value.Metadata.Generation++,
            value => value.Spec.Replicas = 0,
            value => value.Spec.Template.Spec.Containers[0].Image = "fixture.invalid/other:exact"
        })
        {
            var current = Fresh();
            change(current);
            try { _ = baseline.IsReady(current); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Changed old-image Deployment was accepted.");
        }
        Console.WriteLine("PASS configured Direct old-image readiness, exact generation and UID");
    }

    private static void CheckPublicationTiming()
    {
        foreach (var stopped in Enum.GetValues<PublicationTimingStage>().Where(x => x < PublicationTimingStage.SameRead))
        {
            var clock = new MigrationPodSnapshotControls.ManualClock();
            var timing = new PublicationFailureTiming(clock);
            clock.Advance(TimeSpan.FromMilliseconds(850));
            timing.Enter(PublicationTimingStage.Preflight);
            clock.Advance(TimeSpan.FromMilliseconds(3));
            if (stopped == PublicationTimingStage.Commit) timing.BeginCommit();
            else timing.Enter(stopped);
            clock.Advance(TimeSpan.FromMilliseconds(64000));
            timing.Pause();

            timing.Enter(PublicationTimingStage.SameRead);
            clock.Advance(TimeSpan.FromMilliseconds(51));
            timing.Pause();
            var failedAt = timing.FailureStage;
            timing.Enter(PublicationTimingStage.Closure);
            clock.Advance(TimeSpan.FromMilliseconds(101));
            timing.Pause();

            var fields = timing.Receipt(failedAt, CancelledPublication, SubmissionCancellationSample.LinkedOnly).Split(' ');
            if (fields[0] != stopped.ToString() || fields[1] != "850" ||
                fields[2 + (int)stopped] != (stopped == PublicationTimingStage.Preflight ? "64003" : "64000") ||
                fields[9] != "51" || fields[10] != "101" || fields[11] != "0" || fields[12] != "3" ||
                fields[13] != (stopped == PublicationTimingStage.Commit ? "CommitUnknown" : "NoAmbiguousCommit"))
                throw new InvalidOperationException("Publication cancellation timing differed.");
        }

        var repeatedClock = new MigrationPodSnapshotControls.ManualClock();
        var repeated = new PublicationFailureTiming(repeatedClock);
        repeated.Enter(PublicationTimingStage.OwnerLock);
        repeatedClock.Advance(TimeSpan.FromMilliseconds(30));
        repeated.BeginCommit();
        repeatedClock.Advance(TimeSpan.FromMilliseconds(5));
        repeated.ConfirmCommit();
        repeated.CompleteRequest();
        repeated.Enter(PublicationTimingStage.OwnerLock);
        repeatedClock.Advance(TimeSpan.FromMilliseconds(42));
        if (repeated.Receipt(repeated.FailureStage, CancelledPublication, SubmissionCancellationSample.LinkedOnly) != "OwnerLock 0 0 0 0 0 72 0 5 0 0 1 0 NoAmbiguousCommit 0 0 0 0 0 0 0 NotEntered Publication Cancelled 80 80 0 0 77 0 LinkedOnly")
            throw new InvalidOperationException("Publication aggregate or completed prefix differed.");
        repeatedClock.Advance(TimeSpan.FromDays(42));
        repeated.Enter(PublicationTimingStage.Origin);
        repeatedClock.Advance(TimeSpan.FromDays(42));
        if (repeated.Receipt(repeated.FailureStage, CancelledPublication, SubmissionCancellationSample.LinkedOnly).Split(' ')[4] != "360000")
            throw new InvalidOperationException("Publication timing exceeded its cap.");
        Console.WriteLine("PASS configured Publication timing boundaries, aggregation and bounded ambiguity");
    }

    private static void CheckSubmissionPrefixTiming()
    {
        var clock = new MigrationPodSnapshotControls.ManualClock();
        var timing = new PublicationFailureTiming(clock);
        foreach (var phase in new[] { SubmissionPrefixTimingStage.Inspect, SubmissionPrefixTimingStage.Recover, SubmissionPrefixTimingStage.InitialProgress })
        {
            using var measurement = timing.Measure(phase);
            clock.Advance(TimeSpan.FromMilliseconds(10 + (int)phase));
        }

        using (timing.Measure(SubmissionPrefixTimingStage.Documents))
        {
            clock.Advance(TimeSpan.FromMilliseconds(5));
            using (timing.Measure(SubmissionPrefixTimingStage.DocumentReuseProbe)) clock.Advance(TimeSpan.FromMilliseconds(21));
            using (timing.Measure(SubmissionPrefixTimingStage.DocumentReuseProbe)) clock.Advance(TimeSpan.FromMilliseconds(6));
        }

        using (timing.Measure(SubmissionPrefixTimingStage.Identity))
        {
            clock.Advance(TimeSpan.FromMilliseconds(9));
            using (timing.Measure(SubmissionPrefixTimingStage.IdentityProvider)) clock.Advance(TimeSpan.FromMilliseconds(15));
            clock.Advance(TimeSpan.FromMilliseconds(6));
        }

        if (timing.FailureStage is not null)
            throw new InvalidOperationException("Prefix measurement changed Publication stage attribution.");
        timing.Enter(PublicationTimingStage.Preflight);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        var receipt = timing.Receipt(timing.FailureStage, CancelledPublication, SubmissionCancellationSample.LinkedOnly);
        if (receipt != "Preflight 95 20 0 0 0 0 0 0 0 0 0 0 NoAmbiguousCommit 10 11 12 32 30 27 15 ProviderUnwound Publication Cancelled 1 1 127 127 115 0 LinkedOnly")
            throw new InvalidOperationException("Submission prefix totals or nested provider durations differed.");

        using (timing.Measure(SubmissionPrefixTimingStage.Identity)) clock.Advance(TimeSpan.FromDays(42));
        if (timing.Receipt(timing.FailureStage, CancelledPublication, SubmissionCancellationSample.LinkedOnly).Split(' ')[18] != "360000")
            throw new InvalidOperationException("Submission prefix duration exceeded its cap.");
        Console.WriteLine("PASS configured submission prefix totals, nested provider spans and caps");
    }

    private static void CheckSubmissionTerminalTiming()
    {
        foreach (var stage in Enum.GetValues<SubmissionFailureStage>())
        {
            foreach (var (wire, outcome) in new[]
            {
                ("cancelled", SubmissionFailureOutcome.Cancelled), ("stopped", SubmissionFailureOutcome.Stopped),
                ("unavailable", SubmissionFailureOutcome.Unavailable), ("unsupportedShape", SubmissionFailureOutcome.UnsupportedShape),
                ("notFound", SubmissionFailureOutcome.NotFound)
            })
            {
                if (PublicationFailureTiming.Classify(new(wire, Stage: stage.ToString())) != new SubmissionTimingFailure(stage, outcome))
                    throw new InvalidOperationException("Typed terminal result was not classified.");
            }
        }

        if (PublicationFailureTiming.Classify(new("submitted", Stage: "Identity")) is not null ||
            PublicationFailureTiming.Classify(new("cancelled", Stage: "protected-stage-sentinel")) is not null ||
            PublicationFailureTiming.Classify(new("protected-outcome-sentinel", Stage: "Identity")) is not null)
            throw new InvalidOperationException("Unknown terminal values were accepted.");

        var terminal = new SubmissionTimingFailure(SubmissionFailureStage.Identity, SubmissionFailureOutcome.Cancelled);
        var clock = new MigrationPodSnapshotControls.ManualClock();
        var timing = new PublicationFailureTiming(clock);
        clock.Advance(TimeSpan.FromMilliseconds(7));
        var absent = timing.Receipt(null, terminal, SubmissionCancellationSample.LinkedOnly).Split(' ');
        using (timing.Measure(SubmissionPrefixTimingStage.Identity))
        using (timing.Measure(SubmissionPrefixTimingStage.IdentityProvider))
        {
            var entered = timing.Receipt(null, terminal, SubmissionCancellationSample.LinkedOnly).Split(' ');
            if (entered[21] != "ProviderAwait" || entered[26] != "80" || entered[27] != "0")
                throw new InvalidOperationException("Active provider could not be distinguished from absent provider.");
        }

        timing.Enter(PublicationTimingStage.SameRead);
        clock.Advance(TimeSpan.FromMilliseconds(11));
        timing.Pause();
        timing.Enter(PublicationTimingStage.Closure);
        clock.Advance(TimeSpan.FromMilliseconds(17));
        timing.Pause();
        var result = timing.Receipt(null, terminal, SubmissionCancellationSample.LinkedOnly).Split(' ');
        if (absent[21] != "NotEntered" || absent[26] != "0" || result[0] != "Boundary" ||
            result[9] != "11" || result[10] != "17" || result[18] != "0" || result[20] != "0" ||
            result[21] != "ProviderUnwound" || result[24] != "384" || result[25] != "384" ||
            result[26] != "80" || result[27] != "80" || result[28] != "35" || result[29] != "7" ||
            PublicationFailureTiming.SampleCancellation(terminal, true, true) != SubmissionCancellationSample.CallerAndLinked ||
            PublicationFailureTiming.SampleCancellation(terminal, false, true) != SubmissionCancellationSample.LinkedOnly ||
            PublicationFailureTiming.SampleCancellation(terminal, true, false) != SubmissionCancellationSample.CallerOnly ||
            PublicationFailureTiming.SampleCancellation(terminal, false, false) != SubmissionCancellationSample.Unknown ||
            PublicationFailureTiming.SampleCancellation(terminal with { Outcome = SubmissionFailureOutcome.Stopped }, false, true) != SubmissionCancellationSample.None)
            throw new InvalidOperationException("Scope exit, time attribution or cancellation sample differed.");
        var deploymentFailure = terminal with { Stage = SubmissionFailureStage.Deployment };
        var boundaries = new[]
        {
            SubmissionDeploymentBoundary.RequireSelect, SubmissionDeploymentBoundary.Accept,
            SubmissionDeploymentBoundary.PendingProbe, SubmissionDeploymentBoundary.LockedMarker,
            SubmissionDeploymentBoundary.Handler, SubmissionDeploymentBoundary.Confirmation
        };
        var last = SubmissionDeploymentBoundary.None;
        foreach (var boundary in boundaries)
        {
            timing.EnterDeployment(boundary);
            var active = timing.Receipt(null, deploymentFailure, SubmissionCancellationSample.LinkedOnly);
            if (!active.EndsWith($" Frontier {last} {boundary}", StringComparison.Ordinal))
                throw new InvalidOperationException("Cancellation lost the active Deployment frontier.");
            timing.CompleteDeployment();
            var completed = timing.Receipt(null, deploymentFailure, SubmissionCancellationSample.LinkedOnly);
            if (!completed.EndsWith($" Frontier {boundary} None", StringComparison.Ordinal))
                throw new InvalidOperationException("Completed Deployment frontier differed from the returned boundary.");
            last = boundary;
        }
        timing.BeginDeploymentSubject();
        timing.CompleteDeployment();
        if (!timing.Receipt(null, deploymentFailure, SubmissionCancellationSample.LinkedOnly)
            .EndsWith(" Frontier RequireSelect None", StringComparison.Ordinal))
            throw new InvalidOperationException("The terminal gap lost the last subject's completed RequireSelect.");
        timing.BeginDeploymentSubject();
        if (!timing.Receipt(null, deploymentFailure, SubmissionCancellationSample.LinkedOnly)
            .EndsWith(" Frontier None RequireSelect", StringComparison.Ordinal))
            throw new InvalidOperationException("The next subject inherited the previous subject's completed frontier.");
        if (timing.Receipt(null, terminal, SubmissionCancellationSample.LinkedOnly).Contains("Frontier", StringComparison.Ordinal))
            throw new InvalidOperationException("Non-Deployment outcome exposed the Deployment frontier.");
        timing.EnterDeployment(SubmissionDeploymentBoundary.Handler);
        timing.CompleteDeployment();
        timing.EnterDeployment(SubmissionDeploymentBoundary.Confirmation);
        var lastConfirmation = SubmissionConfirmationBoundary.None;
        foreach (var phase in new[] { SubmissionConfirmationBoundary.Setup, SubmissionConfirmationBoundary.Lock,
                     SubmissionConfirmationBoundary.Load, SubmissionConfirmationBoundary.Write,
                     SubmissionConfirmationBoundary.Capture, SubmissionConfirmationBoundary.Commit })
        {
            timing.EnterConfirmation(phase);
            var active = timing.Receipt(null, deploymentFailure, SubmissionCancellationSample.LinkedOnly);
            if (!active.EndsWith($" Frontier Handler Confirmation Confirm {lastConfirmation} {phase}", StringComparison.Ordinal))
                throw new InvalidOperationException("Confirmation interruption lost the active boundary.");
            timing.CompleteConfirmation();
            var returned = timing.Receipt(null, deploymentFailure, SubmissionCancellationSample.LinkedOnly);
            if (!returned.EndsWith($" Frontier Handler Confirmation Confirm {phase} None", StringComparison.Ordinal))
                throw new InvalidOperationException("Confirmation return did not record the completed boundary.");
            lastConfirmation = phase;
        }
        timing.CompleteDeployment();
        if (timing.Receipt(null, deploymentFailure, SubmissionCancellationSample.LinkedOnly).Contains(" Confirm ", StringComparison.Ordinal))
            throw new InvalidOperationException("A completed confirmation published an active confirmation suffix.");
        timing.BeginDeploymentSubject();
        timing.EnterDeployment(SubmissionDeploymentBoundary.Handler);
        timing.CompleteDeployment();
        timing.EnterDeployment(SubmissionDeploymentBoundary.Confirmation);
        timing.EnterConfirmation(SubmissionConfirmationBoundary.Setup);
        if (!timing.Receipt(null, deploymentFailure, SubmissionCancellationSample.LinkedOnly)
            .EndsWith(" Frontier Handler Confirmation Confirm None Setup", StringComparison.Ordinal) ||
            timing.Receipt(null, terminal, SubmissionCancellationSample.LinkedOnly).Contains(" Confirm ", StringComparison.Ordinal))
            throw new InvalidOperationException("Confirmation diagnostics escaped the exact Deployment subject.");
        Console.WriteLine("PASS configured bounded typed terminal timing and cancellation controls");
    }

    private static async Task CheckCaptureBudgetTimingAsync()
    {
        var clock = new MigrationPodSnapshotControls.ManualClock();
        var deployment = Haby.Domain.ApplicationDeploymentId.New();
        var serialize = new Haby.Application.DurableOperationSerialization();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = serialize.RunDeploymentAsync(deployment, async () =>
        {
            await release.Task;
            return true;
        }, default);
        var armedAt = clock.GetTimestamp();
        var candidate = serialize.RunDeploymentAsync(deployment, () =>
        {
            var timing = new PublicationFailureTiming(clock, armedAt);
            var failure = new SubmissionTimingFailure(SubmissionFailureStage.Deployment, SubmissionFailureOutcome.Cancelled);
            timing.BeginDeploymentSubject();
            timing.EnterDeployment(SubmissionDeploymentBoundary.Handler);
            timing.CompleteDeployment();
            timing.EnterDeployment(SubmissionDeploymentBoundary.Confirmation);
            timing.EnterConfirmation(SubmissionConfirmationBoundary.Write);
            timing.CompleteConfirmation();
            clock.Advance(TimeSpan.FromSeconds(29));
            timing.EnterConfirmation(SubmissionConfirmationBoundary.Capture);
            var incomplete = timing.Receipt(null, failure, SubmissionCancellationSample.LinkedOnly);
            if (!incomplete.EndsWith(" Confirm Write Capture", StringComparison.Ordinal))
                throw new InvalidOperationException("Capture emitted timing before the typed failure.");
            clock.Advance(TimeSpan.FromSeconds(4));
            timing.MarkCaptureFailureObserved();
            timing.Enter(PublicationTimingStage.Closure);
            clock.Advance(TimeSpan.FromSeconds(9));
            timing.Pause();
            var fields = timing.Receipt(null, failure, SubmissionCancellationSample.LinkedOnly).Split(' ');
            if (fields.Length != 39 || fields[10] != "9000" || fields[28] != "42000" ||
                fields[37] != "46000" || fields[38] != "4000")
                throw new InvalidOperationException("Capture timing mixed serialized admission, unwind, or closure.");
            timing.CompleteConfirmation();
            timing.EnterConfirmation(SubmissionConfirmationBoundary.Commit);
            if (!timing.Receipt(null, failure, SubmissionCancellationSample.LinkedOnly)
                .EndsWith(" Confirm Capture Commit", StringComparison.Ordinal))
                throw new InvalidOperationException("Capture timing escaped its active phase.");
            timing.BeginDeploymentSubject();
            timing.EnterDeployment(SubmissionDeploymentBoundary.Handler);
            timing.CompleteDeployment();
            timing.EnterDeployment(SubmissionDeploymentBoundary.Confirmation);
            timing.EnterConfirmation(SubmissionConfirmationBoundary.Write);
            timing.CompleteConfirmation();
            timing.EnterConfirmation(SubmissionConfirmationBoundary.Capture);
            if (!timing.Receipt(null, failure, SubmissionCancellationSample.LinkedOnly)
                .EndsWith(" Confirm Write Capture", StringComparison.Ordinal))
                throw new InvalidOperationException("A new subject inherited a previous typed failure sample.");
            return ValueTask.FromResult(true);
        }, default);
        if (candidate.IsCompleted)
            throw new InvalidOperationException("Capture timing control did not wait for serialized admission.");
        clock.Advance(TimeSpan.FromSeconds(17));
        release.SetResult();
        await held;
        await candidate;
        Console.WriteLine("PASS configured Capture timing includes serialized admission and excludes failure closure");
    }

    private static void CheckPureStagedLifecycle()
    {
        var clock = new MigrationPodSnapshotControls.ManualClock();
        var records = new List<string>();
        using var lifetime = new ConfiguredLifecycle(clock: clock, report: records.Add, profile: ConfiguredLifecycle.Profile.PureStaged);
        Require(lifetime.Functional.Remaining == TimeSpan.FromSeconds(265) &&
            lifetime.Remaining == TimeSpan.FromSeconds(315) && ConfiguredLifecycle.PureStagedHarnessSeconds == 320 &&
            PostgreSqlPairImportTests.StagedSubmitHostOption() == "--Haby:WorkloadSubmission:RequestMilliseconds=75000" &&
            PostgreSqlPairImportTests.StagedObservationHostOption() == "--Haby:WorkloadObservation:RequestMilliseconds=55000" &&
            PostgreSqlPairImportTests.StagedInitialWaitMilliseconds == 30000, "pure Staged exact profile");
        clock.Advance(TimeSpan.FromMilliseconds(66_514));
        using var request = new CancellationTokenSource(TimeSpan.FromMilliseconds(PostgreSqlPairImportTests.StagedSubmitMilliseconds), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Functional.Token, request.Token);
        clock.Advance(TimeSpan.FromMilliseconds(74_999));
        Require(!linked.IsCancellationRequested, "Staged Submit alive to approved deadline");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Require(linked.IsCancellationRequested && request.IsCancellationRequested && !lifetime.Functional.Token.IsCancellationRequested &&
            lifetime.Functional.Remaining == TimeSpan.FromMilliseconds(123_486), "Staged Submit expiry leaves the existing functional window");
        clock.Advance(lifetime.Functional.Remaining);
        Require(lifetime.Functional.Token.IsCancellationRequested && !lifetime.Token.IsCancellationRequested &&
            lifetime.Remaining == TimeSpan.FromSeconds(50), "Staged cleanup has independent cooperative window");
        clock.Advance(TimeSpan.FromSeconds(50));
        Require(lifetime.Token.IsCancellationRequested && records.Contains("Q243 configured budget Overall Start 0 315000 315000 None"),
            "Staged cooperative boundary and evidence");
        Console.WriteLine("PASS configured pure Staged: Submit 75s, functional 265s, cooperative 315s, launcher 320s");
    }

    private static void Require(bool condition, string fact)
    {
        if (!condition) throw new InvalidOperationException("Configured lifecycle differed: " + fact);
    }

    private static async Task Check(string name, Action<GenerationRequest>? request = null, Action<WorkloadSubmissionReply>? first = null,
        Action<CommitReply>? saved = null, bool cancelled = false, bool cancelDuringRead = false, int calls = 0, bool match = false)
    {
        var generation = new GenerationRequest { DeploymentId = "deployment", Generation = 1, AdoptionManagerHandoff = true };
        var checkpoint = new ResourceStageCheckpointSummary { CheckpointId = "resources", InputFingerprint = "fingerprint" };
        var progress = new WorkloadSubmissionProgress
        {
            DeploymentId = generation.DeploymentId, Generation = generation.Generation, DesiredGeneration = generation.Generation,
            ResourcesReadyId = checkpoint.CheckpointId, SubmittedId = "submitted", Submission = "submitted", Completed = 1, Total = 1
        };
        progress.Members.Add(new WorkloadSubmissionMember
        {
            Component = "worker", Workload = "main", Documents = "prepared", Identity = "confirmed",
            Publication = "published", RuntimeAuthority = "available", Submission = "confirmed", OperationId = "operation"
        });
        var reply = new WorkloadSubmissionReply
        {
            Outcome = "cancelled", Stage = "Deployment", Reason = "cancelled", RequiresInspection = true, Progress = progress.Clone()
        };
        var persisted = new CommitReply
        {
            Status = CommitStatus.Found, WorkloadSubmission = progress,
            Progress = new() { ResourcesReady = checkpoint.Clone(), DeploymentId = generation.DeploymentId,
                Generation = generation.Generation, DesiredGeneration = generation.Generation }
        };
        request?.Invoke(generation);
        first?.Invoke(reply);
        saved?.Invoke(persisted);
        using var outer = new CancellationTokenSource();
        if (cancelled) outer.Cancel();
        var inspections = 0;
        var observed = await DirectMigrationObservation.ObserveAsync(reply, generation, checkpoint, _ =>
        {
            inspections++;
            if (cancelDuringRead) outer.Cancel();
            return Task.FromResult(persisted);
        }, outer.Token);
        if (reply.Outcome != "cancelled" || inspections != calls || observed != (match ? "submitted" : null))
            throw new InvalidOperationException("Direct migration observation control failed: " + name);
    }
}
