using System.Net;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Kubernetes;
using k8s;
using k8s.Models;
using Xunit;
using static ConfiguredCorrectivePodSnapshot;

namespace Haby.Kubernetes.Tests;

public sealed class ConfiguredCorrectivePodSnapshotTests
{
    private const string Image = "registry.invalid/protected-corrected:v2";

    private static (DeploymentReceipt Receipt, string Fingerprint, V1ReplicaSetList Sets, V1PodList Pods) Fixture()
    {
        var intent = ConfiguredDeploymentTests.Intent() with { Owner = Guid.CreateVersion7() };
        var obj = DeploymentReadinessTests.ReadyObject(intent);
        var receipt = DeploymentObjects.Receipt(obj, intent, ConfirmationSource.Response);
        var runtime = intent.Target.Runtime!;
        var originalBootstrap = RuntimeBootstrapCodec.Decode(runtime.Bootstrap);
        var bootstrap = originalBootstrap with { Documents = originalBootstrap.Documents.SetItem("settings", Guid.CreateVersion7().ToString("D")) };
        var target = intent with
        {
            ExpectedUid = receipt.Uid,
            LastConfirmed = receipt.Projection,
            Target = intent.Target with { Image = Image, Runtime = runtime with { Bootstrap = RuntimeBootstrapCodec.Encode(bootstrap) } }
        };
        var corrected = DeploymentObjects.Create(target);
        var actual = DeploymentReadinessTests.ReadyObject(target);
        var saved = DeploymentObjects.Receipt(actual, target, ConfirmationSource.Response);
        var observed = DeploymentReadiness.Evaluate(actual, target, saved);
        var deployment = ApplicationDeploymentId.Parse(target.Owner.ToString());
        var subject = new ProviderInput.Workload(ManifestLocalId.Create(target.Component), ManifestLocalId.Create(target.Workload));
        var context = new InternalActionContext(new(deployment, DeploymentGeneration.Create(target.TargetGeneration), OperationId.Create("fixture")),
            null!, subject, null!, null!, "fixture", target.Operation, target.ManagedWorkload, null);
        var observer = new ConfiguredCorrectiveAdapterObservation();
        using var scope = observer.Open(deployment, target.TargetGeneration, subject);
        scope.Returned(context, DeploymentIntents.Encode(target), DeploymentIntents.Encode(saved), observed);
        var fingerprint = Assert.IsType<string>(scope.CloseSample()?.RuntimeFingerprint);
        var prior = DeploymentObjects.Create(intent);
        V1ObjectMeta Metadata(string name, string kind, string ownerName, string ownerUid) => new()
        {
            NamespaceProperty = receipt.Namespace,
            Name = name,
            Uid = "protected-" + name,
            Labels = new Dictionary<string, string>(prior.Metadata.Labels),
            OwnerReferences = [new() { ApiVersion = "apps/v1", Kind = kind, Name = ownerName, Uid = ownerUid, Controller = true }]
        };
        V1ReplicaSet Set(string name, V1PodTemplateSpec template) => new()
        {
            Metadata = Metadata(name, "Deployment", receipt.Name, receipt.Uid),
            Spec = new() { Selector = new() { MatchLabels = template.Metadata.Labels }, Template = template }
        };
        var current = Set("current", corrected.Spec.Template);
        var old = Set("old", prior.Spec.Template);
        var pod = new V1Pod
        {
            Metadata = Metadata("replacement", "ReplicaSet", current.Metadata.Name, current.Metadata.Uid),
            Spec = corrected.Spec.Template.Spec,
            Status = new()
            {
                Conditions = [new() { Type = "Ready", Status = "False" }],
                ContainerStatuses = [new() { Name = receipt.Projection.Container, State = new() { Running = new() } }]
            }
        };
        pod.Spec.NodeName = "protected-node";
        var oldPod = new V1Pod
        {
            Metadata = Metadata("old-pod", "ReplicaSet", old.Metadata.Name, old.Metadata.Uid),
            Spec = prior.Spec.Template.Spec
        };
        oldPod.Metadata.DeletionTimestamp = DateTime.UtcNow;
        return (receipt, fingerprint, new() { Metadata = new() { ResourceVersion = "1" }, Items = [current, old] },
            new() { Metadata = new() { ResourceVersion = "2" }, Items = [pod, oldPod] });
    }

    [Theory]
    [InlineData("Absent")]
    [InlineData("Unscheduled")]
    [InlineData("Waiting")]
    [InlineData("ImagePull")]
    [InlineData("RunningUnready")]
    [InlineData("Ready")]
    [InlineData("Exited")]
    [InlineData("Terminating")]
    public void Separates_replacement_from_the_old_terminating_replica(string expected)
    {
        var (receipt, fingerprint, sets, pods) = Fixture();
        var replacement = pods.Items[0];
        var status = replacement.Status.ContainerStatuses[0];
        switch (expected)
        {
            case "Absent": pods.Items.RemoveAt(0); break;
            case "Unscheduled": replacement.Spec.NodeName = null; break;
            case "Waiting": status.State = new() { Waiting = new() { Reason = "protected-wait" } }; break;
            case "ImagePull": status.State = new() { Waiting = new() { Reason = "ImagePullBackOff", Message = "protected-event" } }; break;
            case "Ready": status.Ready = true; replacement.Status.Conditions[0].Status = "True"; break;
            case "Exited": status.State = new() { Terminated = new() { Reason = "protected-exit" } }; break;
            case "Terminating": replacement.Metadata.DeletionTimestamp = DateTime.UtcNow; break;
        }

        Assert.Equal(expected + " true true", Classify(receipt, Image, fingerprint, sets, pods).Record);
    }

    [Theory]
    [InlineData("cpu", "UnscheduledCpu")]
    [InlineData("preemption", "UnscheduledCpu")]
    [InlineData("ambiguous-suffix", "Unscheduled")]
    [InlineData("memory", "UnscheduledMemory")]
    [InlineData("both", "UnscheduledCpuMemory")]
    [InlineData("other", "Unscheduled")]
    [InlineData("mixed-unknown", "Unscheduled")]
    [InlineData("unanchored", "Unscheduled")]
    [InlineData("missing", "Unscheduled")]
    [InlineData("duplicate", "Unscheduled")]
    [InlineData("wrong-status", "Unscheduled")]
    [InlineData("wrong-reason", "Unscheduled")]
    [InlineData("oversized", "Unscheduled")]
    [InlineData("assigned", "RunningUnready")]
    public void Reports_only_closed_scheduling_indications_for_the_verified_replacement(string mode, string expected)
    {
        var (receipt, fingerprint, sets, pods) = Fixture();
        var replacement = pods.Items[0];
        replacement.Spec.NodeName = mode == "assigned" ? "protected-node" : null;
        var condition = new V1PodCondition
        {
            Type = "PodScheduled",
            Status = mode == "wrong-status" ? "True" : "False",
            Reason = mode == "wrong-reason" ? "SchedulingGated" : "Unschedulable",
            Message = mode switch
            {
                "preemption" => "0/1 nodes are available: 1 Insufficient cpu. preemption: 0/1 nodes are available: 1 No preemption victims found for incoming pod.",
                "ambiguous-suffix" => "0/1 nodes are available: 1 Insufficient cpu. protected-suffix.",
                "memory" => "0/1 nodes are available: 1 Insufficient memory.",
                "both" => "0/1 nodes are available: 1 Insufficient cpu, 1 Insufficient memory.",
                "other" => "0/1 nodes are available: 1 protected-constraint.",
                "mixed-unknown" => "0/1 nodes are available: 1 Insufficient cpu, 1 protected-constraint.",
                "unanchored" => "protected-text: 0/1 nodes are available: 1 Insufficient cpu.",
                "oversized" => "0/1 nodes are available: 1 Insufficient cpu." + new string('x', 8192),
                _ => "0/1 nodes are available: 1 Insufficient cpu."
            }
        };
        if (mode != "missing") replacement.Status.Conditions.Add(condition);
        if (mode == "duplicate") replacement.Status.Conditions.Add(condition);

        Assert.Equal(expected + " true true", Classify(receipt, Image, fingerprint, sets, pods).Record);
    }

    [Theory]
    [InlineData("recreated")]
    [InlineData("dangling")]
    [InlineData("mixed")]
    [InlineData("ambiguous")]
    [InlineData("duplicate")]
    [InlineData("continued")]
    [InlineData("over-limit")]
    [InlineData("invalid-state")]
    [InlineData("wrong-pod-image")]
    [InlineData("wrong-probe")]
    public void Refuses_uncertain_or_inconsistent_ownership_and_state(string defect)
    {
        var (receipt, fingerprint, sets, pods) = Fixture();
        switch (defect)
        {
            case "recreated": sets.Items[0].Metadata.OwnerReferences[0].Uid = "protected-recreated-deployment"; break;
            case "dangling": pods.Items[0].Metadata.OwnerReferences[0].Uid = "protected-missing-set"; break;
            case "mixed": sets.Items[0].Spec.Template.Spec.Containers[0].Image = "protected-third-image"; break;
            case "ambiguous": sets.Items[0].Metadata.OwnerReferences.Add(sets.Items[0].Metadata.OwnerReferences[0]); break;
            case "duplicate": pods.Items.Add(pods.Items[0]); break;
            case "continued": sets.Metadata.ContinueProperty = "protected-page"; break;
            case "over-limit": pods.Items = Enumerable.Repeat(pods.Items[0], Limit + 1).ToList(); break;
            case "invalid-state": pods.Items[0].Status.ContainerStatuses[0].State.Waiting = new(); break;
            case "wrong-pod-image":
                pods.Items[0].Spec = KubernetesJson.Deserialize<V1PodSpec>(KubernetesJson.Serialize(pods.Items[0].Spec));
                pods.Items[0].Spec.Containers[0].Image = receipt.Projection.Image;
                break;
            case "wrong-probe":
                sets.Items[0].Spec.Template.Spec.Containers[0].ReadinessProbe = new() { HttpGet = new() { Path = "/protected-unready", Port = 8080 } };
                break;
        }

        Assert.Equal("Unknown unknown unknown", Classify(receipt, Image, fingerprint, sets, pods).Record);
    }

    [Theory]
    [InlineData("ordinary", 2)]
    [InlineData("cancel-before", 0)]
    [InlineData("cancel-between", 1)]
    [InlineData("low-functional", 0)]
    [InlineData("read-error", 1)]
    public async Task Caps_requests_and_preserves_existing_cleanup_admission(string mode, int expectedRequests)
    {
        var (receipt, fingerprint, sets, pods) = Fixture();
        using var outer = new CancellationTokenSource();
        var clock = new AdjustableClock();
        using var lifetime = new ConfiguredLifecycle(outer.Token, clock, _ => { });
        var requests = new List<string>();
        var paths = new List<string>();
        if (mode == "cancel-before") outer.Cancel();
        if (mode == "low-functional") clock.Ticks = TimeSpan.FromSeconds(149.5).Ticks;
        using var transport = new KernelTests.FakeApi((request, _) =>
        {
            requests.Add(request.RequestUri!.Query);
            paths.Add(request.RequestUri.AbsolutePath);
            if (mode == "cancel-between") outer.Cancel();
            if (mode == "read-error") return new(HttpStatusCode.Forbidden);
            var json = request.RequestUri.AbsolutePath.EndsWith("/replicasets", StringComparison.Ordinal)
                ? KubernetesJson.Serialize(sets) : KubernetesJson.Serialize(pods);
            return KernelTests.Reply(200, JsonNode.Parse(json)!.AsObject());
        });
        using var admin = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, transport);

        var result = await CaptureAsync(admin, receipt, Image, fingerprint, lifetime);
        Assert.Equal(mode == "ordinary" ? "RunningUnready true true" : "Unknown unknown unknown", result.Record);
        Assert.Equal(expectedRequests, requests.Count);
        Assert.All(requests, query =>
        {
            Assert.Contains("limit=16", query, StringComparison.Ordinal);
            Assert.Contains("labelSelector=", query, StringComparison.Ordinal);
        });
        if (expectedRequests > 0) Assert.EndsWith("/replicasets", paths[0], StringComparison.Ordinal);
        if (expectedRequests > 1) Assert.EndsWith("/pods", paths[1], StringComparison.Ordinal);
        Assert.All(transport.Methods, method => Assert.Equal("GET", method));
        if (!outer.IsCancellationRequested)
        {
            using var cleanup = lifetime.Start(ConfiguredLifecycle.Kind.NamespaceCleanup);
            Assert.Equal(TimeSpan.FromSeconds(20), cleanup.Remaining);
            cleanup.Complete();
        }
    }

    [Fact]
    public async Task Diagnostic_deadline_cancels_the_list_without_canceling_outer_or_cleanup()
    {
        var (receipt, fingerprint, _, _) = Fixture();
        using var transport = new BlockingList();
        using var admin = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, transport);
        using var lifetime = new ConfiguredLifecycle(report: _ => { });

        Assert.Equal("Unknown unknown unknown", (await CaptureAsync(admin, receipt, Image, fingerprint, lifetime)).Record);
        Assert.Equal(1, transport.Calls);
        Assert.True(transport.Canceled);
        Assert.False(lifetime.Token.IsCancellationRequested);
        Assert.False(lifetime.Functional.Token.IsCancellationRequested);
        using var cleanup = lifetime.Start(ConfiguredLifecycle.Kind.NamespaceCleanup);
        Assert.False(cleanup.Token.IsCancellationRequested);
        cleanup.Complete();
    }

    [Theory]
    [InlineData("ReplicaSet", "account")]
    [InlineData("ReplicaSet", "automount")]
    [InlineData("ReplicaSet", "bootstrap")]
    [InlineData("ReplicaSet", "token-audience")]
    [InlineData("ReplicaSet", "token-mount")]
    [InlineData("Pod", "account")]
    [InlineData("Pod", "automount")]
    [InlineData("Pod", "bootstrap")]
    [InlineData("Pod", "token-audience")]
    [InlineData("Pod", "token-mount")]
    public void Refuses_drift_in_either_corrected_runtime_projection(string layer, string defect)
    {
        var (receipt, fingerprint, sets, pods) = Fixture();
        var replacement = pods.Items[0];
        replacement.Spec = KubernetesJson.Deserialize<V1PodSpec>(KubernetesJson.Serialize(replacement.Spec));
        var spec = layer == "ReplicaSet" ? sets.Items[0].Spec.Template.Spec : replacement.Spec;
        var main = spec.Containers.Single();
        switch (defect)
        {
            case "account": spec.ServiceAccountName = "protected-wrong-service-account"; break;
            case "automount": spec.AutomountServiceAccountToken = true; break;
            case "bootstrap": main.Env.Single(x => x.Name == RuntimeBootstrap.Variable).Value = receipt.Projection.Runtime!.Bootstrap; break;
            case "token-audience": spec.Volumes.Single().Projected.Sources.Single().ServiceAccountToken.Audience = "protected-wrong-audience"; break;
            case "token-mount": main.VolumeMounts.Single().SubPath = "protected-subpath"; break;
        }

        Assert.Equal("Unknown unknown unknown", Classify(receipt, Image, fingerprint, sets, pods).Record);
    }

    private sealed class BlockingList : DelegatingHandler
    {
        internal int Calls { get; private set; }
        internal bool Canceled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            try { await Task.Delay(TimeSpan.FromSeconds(5), token); }
            catch (OperationCanceledException) { Canceled = true; throw; }
            return new(HttpStatusCode.RequestTimeout);
        }
    }

    private sealed class AdjustableClock : TimeProvider
    {
        internal long Ticks { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }
}
