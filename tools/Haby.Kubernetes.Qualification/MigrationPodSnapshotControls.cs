using System.Collections.Immutable;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Kubernetes;
using k8s.Models;

internal static class MigrationPodSnapshotControls
{
    internal static async Task Run()
    {
        var baseline = new V1Deployment { Metadata = Meta("deployment", "original") };
        var set = new V1ReplicaSet
        {
            Metadata = Meta("set", "set-uid", Owner("Deployment", "deployment", "original")),
            Spec = new() { Template = new() { Spec = Spec() } }
        };
        var pod = new V1Pod
        {
            Metadata = Meta("pod", "pod-uid", Owner("ReplicaSet", "set", "set-uid")),
            Spec = Spec(),
            Status = new() { Conditions = [new() { Type = "PodScheduled", Status = "False", Reason = "Unschedulable",
                Message = "0/1 nodes are available: 1 Insufficient cpu." }] }
        };
        var sets = new V1ReplicaSetList { Metadata = new() { ResourceVersion = "1" }, Items = [set] };
        var pods = new V1PodList { Metadata = new() { ResourceVersion = "2" }, Items = [pod] };
        await VerifyLater(baseline, sets, pods);
        var testClock = new ManualClock();
        using var lifetime = new ConfiguredLifecycle(clock: testClock, report: _ => { });
        testClock.Advance(TimeSpan.FromSeconds(150));
        if (!lifetime.Functional.Token.IsCancellationRequested || lifetime.Token.IsCancellationRequested)
            throw new InvalidOperationException("Migration test failed to expire only Functional.");
        var reads = 0;
        var state = await Capture();
        if (state != nameof(ConfiguredCorrectivePodSnapshot.Replacement.UnscheduledCpu) || reads != 2)
            throw new InvalidOperationException("Expired functional token suppressed the bounded owned migration snapshot.");

        set.Metadata.OwnerReferences![0].Uid = "foreign";
        Expect(ConfiguredCorrectivePodSnapshot.Replacement.Unknown);
        set.Metadata.OwnerReferences[0].Uid = "original";
        pod.Metadata.OwnerReferences![0].Uid = "foreign";
        Expect(ConfiguredCorrectivePodSnapshot.Replacement.Unknown);
        pod.Metadata.OwnerReferences[0].Uid = "set-uid";
        sets.Metadata.ContinueProperty = "protected-cursor";
        Expect(ConfiguredCorrectivePodSnapshot.Replacement.Unknown);
        sets.Metadata.ContinueProperty = null;
        pod.Spec.Containers[0].Image = "foreign";
        Expect(ConfiguredCorrectivePodSnapshot.Replacement.Unknown);
        pod.Spec.Containers[0].Image = "target-image";
        pods.Items.Add(new V1Pod { Metadata = Meta("other-pod", "other-uid", Owner("ReplicaSet", "set", "set-uid")), Spec = Spec() });
        Expect(ConfiguredCorrectivePodSnapshot.Replacement.Unknown);
        pods.Items = [];
        Expect(ConfiguredCorrectivePodSnapshot.Replacement.Absent);
        pods.Items = [pod];
        pod.Status.Conditions[0].Message = "protected-malformed-sentinel";
        Expect(ConfiguredCorrectivePodSnapshot.Replacement.Unscheduled);
        var bootstrap = pod.Spec.Containers[0].Env[0];
        pod.Spec.Containers[0].Env = [];
        Expect(ConfiguredCorrectivePodSnapshot.Replacement.Unknown);
        set.Spec.Template.Spec.Containers[0].Env = [];
        if (MigrationPodSnapshot.Classify(baseline, "target-image", true, sets, pods) != nameof(ConfiguredCorrectivePodSnapshot.Replacement.Unscheduled))
            throw new InvalidOperationException("Previous-source target without bootstrap was not recognized.");
        set.Spec.Template.Spec.Containers[0].Env = [bootstrap];
        pod.Spec.Containers[0].Env = [bootstrap];
        testClock.Advance(TimeSpan.FromSeconds(69));
        if (await Capture() != nameof(ConfiguredCorrectivePodSnapshot.Replacement.Unscheduled) || reads != 4)
            throw new InvalidOperationException("Exactly one read-second plus catalog disposal reserve did not admit the snapshot.");
        var expired = await MigrationPodSnapshot.CaptureAsync(lifetime, baseline, "target-image", false,
            _ => { reads++; testClock.Advance(TimeSpan.FromSeconds(1)); return Task.FromResult(sets); },
            _ => { reads++; return Task.FromResult(pods); });
        if (expired != nameof(ConfiguredCorrectivePodSnapshot.Replacement.Unknown) || reads != 5)
            throw new InvalidOperationException("Migration snapshot performed the second read after its cap.");
        if (await Capture() != nameof(ConfiguredCorrectivePodSnapshot.Replacement.Unknown) || reads != 5)
            throw new InvalidOperationException("Migration snapshot consumed the catalog disposal reserve.");
        pod.Spec.NodeName = "synthetic-node";
        var waiting = new V1ContainerStateWaiting { Message = "protected-wait-message" };
        pod.Status.ContainerStatuses = [new() { Name = "configured-consumer", State = new() { Waiting = waiting } }];
        foreach (var (reason, expected) in new (string?, string)[]
        {
            ("ContainerCreating", "WaitingCreating"), ("PodInitializing", "WaitingInitializing"),
            ("CreateContainerConfigError", "WaitingConfiguration"), ("CreateContainerError", "WaitingStartError"),
            ("RunContainerError", "WaitingStartError"), ("CrashLoopBackOff", "WaitingCrashLoop"),
            ("ErrImagePull", "ImagePull"), ("ImagePullBackOff", "ImagePull"),
            (null, "Waiting"), ("containercreating", "Waiting"), ("ContainerCreating\nprotected-reason", "Waiting"),
            (new string('x', 8192), "Waiting")
        })
        {
            waiting.Reason = reason;
            ExpectRecord(expected);
        }
        waiting.Reason = "ContainerCreating";
        pod.Metadata.OwnerReferences![0].Uid = "foreign";
        ExpectRecord("Unknown");
        pod.Metadata.OwnerReferences[0].Uid = "set-uid";
        pod.Status.ContainerStatuses.Add(pod.Status.ContainerStatuses[0]);
        ExpectRecord("Unknown");
        pod.Status.ContainerStatuses.RemoveAt(1);
        pod.Status.ContainerStatuses[0].State.Running = new();
        ExpectRecord("Unknown");
        pod.Status.ContainerStatuses[0].State.Waiting = null;
        ExpectRecord("RunningUnready");

        var consumer = pod.Status.ContainerStatuses[0];
        consumer.State = new() { Waiting = new() { Reason = "CrashLoopBackOff" } };
        consumer.RestartCount = 1;
        var started = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        foreach (var (reason, exit, signal, expected) in new (string?, int, int?, string)[]
        {
            ("OOMKilled", 137, null, "WaitingCrashLoopOom"),
            ("OOMKilled", 137, 9, "WaitingCrashLoopOom"),
            ("Error", 143, 15, "WaitingCrashLoopSignal"),
            ("Completed", 0, 0, "WaitingCrashLoopExitZero"),
            ("Error", 1, null, "WaitingCrashLoopExitOne"),
            ("Error", 137, null, "WaitingCrashLoopExitOther"),
            ("Error", 2, null, "WaitingCrashLoopExitOther"),
            ("OOMKilled", 1, null, "WaitingCrashLoop"),
            ("Completed", 1, null, "WaitingCrashLoop"),
            ("Error", 0, null, "WaitingCrashLoop"),
            ("Error", 1, 15, "WaitingCrashLoop"),
            ("Error", 255, 127, "WaitingCrashLoop"),
            ("Error\nprotected-reason", 1, null, "WaitingCrashLoop"),
            (new string('x', 8192), 1, null, "WaitingCrashLoop"),
            (null, 1, null, "WaitingCrashLoop")
        })
        {
            consumer.LastState = new()
            {
                Terminated = new() { Reason = reason, ExitCode = exit, Signal = signal,
                    StartedAt = started, FinishedAt = started.AddSeconds(1),
                    ContainerID = "synthetic-previous-id", Message = "protected-termination-message" }
            };
            ExpectRecord(expected);
        }

        var prior = consumer.LastState.Terminated;
        prior.Reason = "Error";
        ExpectRecord("WaitingCrashLoopExitOne");
        pod.Metadata.OwnerReferences![0].Uid = "foreign";
        ExpectRecord("Unknown");
        pod.Metadata.OwnerReferences[0].Uid = "set-uid";
        consumer.RestartCount = 0;
        ExpectRecord("WaitingCrashLoop");
        consumer.RestartCount = 1;
        consumer.LastState.Running = new();
        ExpectRecord("WaitingCrashLoop");
        consumer.LastState.Running = null;
        prior.FinishedAt = started.AddSeconds(-1);
        ExpectRecord("WaitingCrashLoop");
        prior.FinishedAt = started.AddSeconds(1);
        prior.ContainerID = "";
        ExpectRecord("WaitingCrashLoop");
        prior.ContainerID = "synthetic-previous-id";
        consumer.State.Waiting.Reason = "PodInitializing";
        ExpectRecord("WaitingInitializing");

        using var markerLifetime = new ConfiguredLifecycle(clock: new ManualClock(), report: _ => { });
        const string crash = "WaitingCrashLoopExitOne";
        const string refusal = "runtime-startup-refused:access-denied";
        const string classified = crash + " Marker AccessDenied";
        consumer.State.Waiting.Reason = "CrashLoopBackOff";
        pod.Metadata.Labels["pod-template-hash"] = "synthetic-template";

        await Marker(refusal + "\n", classified, 1, 1);
        await Marker(refusal + "\r\n", classified, 1, 1);
        await Marker(refusal, crash, 1, 0);
        await Marker(refusal + "\n" + refusal + "\n", crash, 1, 0);
        await Marker(refusal + "\nsynthetic-private-log\n", crash, 1, 0);
        await Marker("synthetic-private-prefix:" + refusal + "\n", crash, 1, 0);
        await Marker(new string('x', 4096) + "\n", crash, 1, 0);
        await Marker("\u00ff" + refusal + "\n", crash, 1, 0);
        await Marker(refusal + "\n", crash, 1, 1, () => pod.Metadata.Uid = "foreign");
        pod.Metadata.Uid = "pod-uid";
        await Marker(refusal + "\n", crash, 1, 1, () => pod.Metadata.OwnerReferences![0].Uid = "foreign");
        pod.Metadata.OwnerReferences![0].Uid = "set-uid";
        await Marker(refusal + "\n", crash, 1, 1, () => pod.Spec.ServiceAccountName = "foreign");
        pod.Spec.ServiceAccountName = "deployment-runtime";
        await Marker(refusal + "\n", crash, 1, 1, () => pod.Spec.Containers[0].Env[0].Value = "different");
        pod.Spec.Containers[0].Env[0].Value = "protected-bootstrap-sentinel";
        await Marker(refusal + "\n", crash, 1, 1, () => pod.Metadata.Labels["pod-template-hash"] = "different");
        pod.Metadata.Labels["pod-template-hash"] = "synthetic-template";
        await Marker(refusal + "\n", crash, 1, 1, () => consumer.RestartCount++);
        consumer.RestartCount--;
        await Marker(refusal + "\n", crash, 1, 1, () => prior.ContainerID = "different");
        prior.ContainerID = "synthetic-previous-id";
        await Marker(refusal + "\n", crash, 1, 1, () => prior.FinishedAt = started.AddSeconds(2));
        prior.FinishedAt = started.AddSeconds(1);
        await Marker(refusal + "\n", crash, 1, 1, () => prior.ExitCode = 2);
        prior.ExitCode = 1;
        pod.Metadata.OwnerReferences![0].Uid = "foreign";
        await Marker(refusal + "\n", "Unknown", 0, 0);
        pod.Metadata.OwnerReferences[0].Uid = "set-uid";
        consumer.State.Waiting.Reason = "PodInitializing";
        await Marker(refusal + "\n", "WaitingInitializing", 0, 0);
        consumer.State.Waiting.Reason = "CrashLoopBackOff";
        await Marker(refusal + "\n", crash, 1, 0, expire: true);

        async Task Marker(string wire, string expected, int logCount, int confirmCount, Action? change = null, bool expire = false)
        {
            var logs = 0;
            var confirmations = 0;
            var result = await MigrationPodSnapshot.CaptureAsync(markerLifetime, baseline, "target-image", false,
                _ => Task.FromResult(sets), _ => Task.FromResult(pods),
                (found, _) =>
                {
                    if (found != pod) throw new InvalidOperationException("Migration marker targeted a different Pod.");
                    logs++;
                    if (expire) ((ManualClock)markerLifetime.Clock).Advance(TimeSpan.FromSeconds(1));
                    return Task.FromResult<Stream>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(wire)));
                },
                (found, _) =>
                {
                    if (found != pod) throw new InvalidOperationException("Migration recheck targeted a different Pod.");
                    confirmations++;
                    change?.Invoke();
                    return Task.FromResult(pod);
                });
            if (result != expected || logs != logCount || confirmations != confirmCount)
                throw new InvalidOperationException("Migration previous marker or correlation differed.");
        }

        void ExpectRecord(string expected)
        {
            if (MigrationPodSnapshot.Classify(baseline, "target-image", false, sets, pods) != expected)
                throw new InvalidOperationException("Migration snapshot record differed.");
        }
        Console.WriteLine("PASS configured migration Pod snapshot controls: owner chain, ambiguity, closed categories and catalog disposal reserve");

        async Task<string> Capture() =>
            await MigrationPodSnapshot.CaptureAsync(lifetime, baseline, "target-image", false,
                _ => { reads++; return Task.FromResult(sets); }, _ => { reads++; return Task.FromResult(pods); });
        void Expect(ConfiguredCorrectivePodSnapshot.Replacement expected)
        {
            if (MigrationPodSnapshot.Classify(baseline, "target-image", false, sets, pods) != expected.ToString())
                throw new InvalidOperationException("Migration snapshot classification differed.");
        }
    }

    private static async Task VerifyLater(V1Deployment baseline, V1ReplicaSetList sets, V1PodList pods)
    {
        const string image = "registry.example/app:v2";
        sets = k8s.KubernetesJson.Deserialize<V1ReplicaSetList>(k8s.KubernetesJson.Serialize(sets));
        pods = k8s.KubernetesJson.Deserialize<V1PodList>(k8s.KubernetesJson.Serialize(pods));
        sets.Items.Single().Spec.Template.Spec.Containers.Single().Image = image;
        pods.Items.Single().Spec.Containers.Single().Image = image;
        var intent = new DeploymentIntent(4, new(EnvironmentRecordId.New().ToString(), ProviderInstanceId.New().ToString(), 1, "haby.kubernetes/v1"),
            "worker", "main", "standard", 1, "test", "deployment", Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(),
            new("configured-consumer", image, 1, "RollingUpdate", "25%", "25%", 0, 600,
                ImmutableSortedDictionary<string, string>.Empty, [], ImmutableSortedDictionary<string, Haby.Kubernetes.Contracts.ContainerPort>.Empty,
                new(null, null, null)), null, null);
        var subject = DeploymentObjects.Create(intent);
        subject.Metadata.Uid = baseline.Metadata.Uid;
        subject.Metadata.ResourceVersion = "1";
        subject.Metadata.Generation = 2;
        subject.Spec.Selector.MatchLabels = new Dictionary<string, string> { ["app"] = "deployment" };
        subject.Spec.Template.Metadata.Labels["app"] = "deployment";
        subject.Spec.Template.Spec.ServiceAccountName = "deployment-runtime";
        var adopted = intent.Target with
        {
            AdoptedSelector = KubernetesAdoptionPlanning.SelectorHash(subject.Spec.Selector.MatchLabels),
            AdoptedAccount = "deployment-runtime"
        };
        intent = intent with { Target = adopted, AdoptsObject = true, ExpectedUid = baseline.Metadata.Uid, LastConfirmed = adopted };
        var receipt = DeploymentObjects.Receipt(DeploymentObjects.Read(subject), intent, ConfirmationSource.Response);
        foreach (var (fault, expected) in new[]
        {
            ("stable", "Stable UnscheduledCpu"), ("advance", "Changed UnscheduledCpu"), ("generation", "Generation Unknown"),
            ("wrong-origin", "Unknown Unknown"), ("wrong-marker", "Unknown Unknown"),
            ("marker", "Marker Unknown"), ("projection", "Projection Unknown"), ("owner", "Ownership Unknown"),
            ("uid", "Identity Unknown"), ("chain", "Stable Unknown"), ("partial", "Stable Unknown"),
            ("timeout", "Unknown Unknown"), ("canceled", "Unknown Unknown"), ("failure", "Unknown Unknown")
        })
        {
            var clock = new ManualClock();
            using var lifetime = new ConfiguredLifecycle(clock: clock, report: _ => { });
            if (fault == "canceled") clock.Advance(TimeSpan.FromSeconds(150));
            var reads = 0;
            var result = await MigrationLater.CaptureAsync(lifetime, baseline, image,
                ct =>
                {
                    reads++;
                    return Task.FromResult((fault == "wrong-origin" ? intent with { ExpectedUid = "foreign" } : intent,
                        fault == "wrong-marker" ? receipt with { Operation = Guid.NewGuid() } : receipt));
                },
                ct =>
                {
                    reads++;
                    if (fault == "timeout") clock.Advance(TimeSpan.FromSeconds(1));
                    if (fault == "failure") throw new InvalidDataException("protected-failure");
                    var value = k8s.KubernetesJson.Deserialize<V1Deployment>(k8s.KubernetesJson.Serialize(subject));
                    if (reads == 5)
                    {
                        if (fault == "advance") value.Metadata.ResourceVersion = "2";
                        if (fault == "uid") value.Metadata.Uid = "foreign";
                        if (fault == "generation") value.Metadata.Generation = 3;
                        if (fault == "marker") value.Metadata.Annotations.Clear();
                        if (fault == "owner") value.Metadata.Labels.Clear();
                        if (fault == "projection") value.Spec.Replicas = 2;
                    }
                    return Task.FromResult(value);
                },
                ct => { reads++; return Task.FromResult(fault == "chain" ? new V1ReplicaSetList { Metadata = sets.Metadata, Items = [] } : sets); },
                ct => { reads++; return Task.FromResult(fault == "partial" ? new V1PodList { Metadata = new() { ContinueProperty = "private" }, Items = [] } : pods); });
            if (result != expected || reads != (fault switch
            {
                "canceled" => 0,
                "wrong-origin" or "wrong-marker" => 1,
                "timeout" or "failure" => 2,
                _ => 5
            }))
                throw new InvalidOperationException("Later conflict snapshot differed: " + fault);
        }
        Console.WriteLine("PASS configured later conflict snapshot controls");
    }

    private static V1ObjectMeta Meta(string name, string uid, V1OwnerReference? owner = null) =>
        new() { Name = name, Uid = uid, NamespaceProperty = "test", Labels = new Dictionary<string, string> { ["app"] = "deployment" },
            OwnerReferences = owner is null ? [] : [owner] };

    private static V1OwnerReference Owner(string kind, string name, string uid) =>
        new() { ApiVersion = "apps/v1", Kind = kind, Name = name, Uid = uid, Controller = true };

    private static V1PodSpec Spec() => new()
    {
        ServiceAccountName = "deployment-runtime", Containers = [new() { Name = "configured-consumer", Image = "target-image",
            Env = [new() { Name = RuntimeBootstrap.Variable, Value = "protected-bootstrap-sentinel" }] }]
    };

    internal sealed class ManualClock : TimeProvider
    {
        private readonly List<Timer> timers = [];
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;

        internal void Advance(TimeSpan interval, bool dispatchTimers = true)
        {
            ticks += interval.Ticks;
            if (dispatchTimers)
                foreach (var timer in timers.ToArray()) timer.Fire(ticks);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            timers.Add(timer);
            return timer;
        }

        private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            private long due = long.MaxValue;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan) throw new InvalidOperationException("Unexpected periodic test timer.");
                due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock.ticks + dueTime.Ticks;
                return true;
            }
            internal void Fire(long now)
            {
                if (now < due) return;
                Dispose();
                callback(state);
            }
            public void Dispose() => due = long.MaxValue;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
