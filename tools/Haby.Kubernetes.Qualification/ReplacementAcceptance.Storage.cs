using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Haby.Kubernetes;
using k8s;
using k8s.Autorest;
using k8s.Models;

internal sealed partial class ReplacementAcceptance
{
    internal static async Task RequireNodeAsync(string endpoint, string directory, CancellationToken token)
    {
        var node = Path.GetFileName(directory);
        Require(OperatingSystem.IsLinux() && endpoint == "https://127.0.0.1:16443" && node.Length == 20 &&
            node.StartsWith("haby179-", StringComparison.Ordinal) && node[8..].All(char.IsAsciiHexDigit));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        const string template = """{{.Name}} {{index .Config.Labels "haby.qualification"}} {{.State.Running}} {{range .Mounts}}{{if or (ne .Type "volume") (eq .Destination "/var") (eq .Destination "/")}}unexpected{{end}}{{end}}{{range index .NetworkSettings.Ports "6443/tcp"}}{{.HostIp}}:{{.HostPort}}{{end}}""";
        Require(await ReadAsync("inspect", "--type", "container", "--format", template, node) ==
            $"/{node} {node} true 127.0.0.1:16443");
        Require(await ReadAsync("exec", node, "cat", "/var/lib/rancher/k3s/server/tls/server-ca.crt") ==
            (await File.ReadAllTextAsync(Path.Combine(directory, "ca.crt"), ct)).TrimEnd());

        async Task<string> ReadAsync(params string[] args)
        {
            var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidDataException();
            try
            {
                var value = process.StandardOutput.ReadToEndAsync(ct);
                await Task.WhenAll(value, process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct), process.WaitForExitAsync(ct));
                Require(process.ExitCode == 0 && value.Result.Length is > 0 and < 16384);
                return value.Result.TrimEnd();
            }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        }
    }

    private sealed class Storage(string scope, string namespaceUid)
    {
        internal readonly string Scope = scope;
        internal readonly string NamespaceUid = namespaceUid;
        internal readonly string Marker = Guid.NewGuid().ToString("N");
        internal string? VolumeUid;
        internal string? ClaimUid;
        internal string? MapUid;
        internal string? DeliveredPod;
        internal string? ProbeUid;
    }

    private async Task ArrangeAsync(Storage storage)
    {
        var scope = storage.Scope;
        var claim = await admin.CoreV1.CreateNamespacedPersistentVolumeClaimAsync(new()
        {
            Metadata = new() { Name = "data" },
            Spec = new()
            {
                VolumeName = scope,
                StorageClassName = "",
                AccessModes = ["ReadWriteOnce"],
                Resources = new() { Requests = new Dictionary<string, ResourceQuantity> { ["storage"] = new("16Mi") } }
            }
        }, scope, cancellationToken: token);
        storage.ClaimUid = claim.Metadata.Uid;
        Require(!string.IsNullOrEmpty(storage.ClaimUid));
        // A new path inside this disposable K3s node, never a runner bind mount.
        var volume = await admin.CoreV1.CreatePersistentVolumeAsync(new()
        {
            Metadata = new() { Name = scope, Labels = new Dictionary<string, string> { ["haby.dev/qualification"] = scope } },
            Spec = new()
            {
                StorageClassName = "",
                AccessModes = ["ReadWriteOnce"],
                PersistentVolumeReclaimPolicy = "Retain",
                Capacity = new Dictionary<string, ResourceQuantity> { ["storage"] = new("16Mi") },
                HostPath = new() { Path = "/var/" + scope, Type = "DirectoryOrCreate" },
                ClaimRef = new() { NamespaceProperty = scope, Name = "data", Uid = storage.ClaimUid }
            }
        }, cancellationToken: token);
        storage.VolumeUid = volume.Metadata.Uid;
        Require(!string.IsNullOrEmpty(storage.VolumeUid));
        await UntilAsync(async () => (await admin.CoreV1.ReadNamespacedPersistentVolumeClaimAsync("data", scope, cancellationToken: token)).Status.Phase == "Bound", token);
        var map = await admin.CoreV1.CreateNamespacedConfigMapAsync(new()
        {
            Metadata = new() { Name = "site" },
            Data = new Dictionary<string, string> { ["site.conf"] = Site }
        }, scope, cancellationToken: token);
        storage.MapUid = map.Metadata.Uid;
        phase = "Seed";
        var probe = await admin.CoreV1.CreateNamespacedPodAsync(new()
        {
            Metadata = new() { Name = "probe" },
            Spec = new()
            {
                AutomountServiceAccountToken = false,
                RestartPolicy = "Never",
                TerminationGracePeriodSeconds = 1,
                Containers = [new()
                {
                    Name = "probe", Image = image, Command = ["/bin/bash", "-ec", "set -C; echo \"$1\" > /data/marker; exec sleep 225", "seed", storage.Marker],
                    VolumeMounts = [new() { Name = "data", MountPath = "/data" }]
                }],
                Volumes = [new() { Name = "data", PersistentVolumeClaim = new() { ClaimName = "data" } }]
            }
        }, scope, cancellationToken: token);
        storage.ProbeUid = probe.Metadata.Uid;
        await UntilAsync(async () => (await admin.CoreV1.ReadNamespacedPodAsync("probe", scope, cancellationToken: token))
            .Status?.ContainerStatuses?.SingleOrDefault()?.Ready == true, token);
        await ExecAsync(scope, "probe", "probe", "test \"$(cat /data/marker)\" = \"$1\"", storage.Marker);
    }

    private sealed record Baseline(string Deployment, string Pod, V1Service[] Services);

    private static V1Deployment LegacyDeployment()
    {
        var source = MigrationBaseline.DeploymentTarget();
        source.Metadata.Name = Name;
        source.Spec.Selector.MatchLabels["app"] = Name;
        source.Spec.Selector.MatchLabels["tier"] = "backend";
        source.Spec.Template.Metadata.Labels = new Dictionary<string, string>(source.Spec.Selector.MatchLabels);
        var container = source.Spec.Template.Spec.Containers.Single();
        container.Env = [new() { Name = "QUALIFICATION", Value = "orders" }];
        container.VolumeMounts = [
            new() { Name = "data", MountPath = "/data" },
            new() { Name = "site", MountPath = "/etc/nginx/conf.d/default.conf", SubPath = "site.conf", ReadOnlyProperty = true }];
        source.Spec.Template.Spec.Volumes = [
            new() { Name = "data", PersistentVolumeClaim = new() { ClaimName = "data" } },
            new() { Name = "site", ConfigMap = new() { Name = "site" } }];
        return source;
    }

    private static V1Service LegacyService(bool headless) => new()
    {
        Metadata = new() { Name = headless ? Name + "-headless" : Name },
        Spec = new()
        {
            ClusterIP = headless ? "None" : null,
            Selector = new Dictionary<string, string> { ["app"] = Name },
            Ports = [new() { Name = "web", Port = 8080, TargetPort = "web" },
                        new() { Name = "dns", Protocol = "UDP", Port = 5353, TargetPort = "dns" }]
        }
    };

    private async Task<Baseline> BaselineAsync(Storage storage)
    {
        phase = "Baseline";
        var scope = storage.Scope;
        var prior = await admin.AppsV1.CreateNamespacedDeploymentAsync(LegacyDeployment(), scope, cancellationToken: token);
        var services = new List<V1Service>();
        foreach (var headless in new[] { false, true })
            services.Add(await admin.CoreV1.CreateNamespacedServiceAsync(LegacyService(headless), scope, cancellationToken: token));
        await UntilAsync(async () => (await admin.AppsV1.ReadNamespacedDeploymentAsync(Name, scope, cancellationToken: token))
            .Status?.AvailableReplicas == 1, token);
        var pod = await ActivePodAsync(scope);
        await ExecAsync(scope, pod.Metadata.Name, Container, Inputs, storage.Marker, Site);
        return new(prior.Metadata.Uid, pod.Metadata.Uid, services.ToArray());
    }

    private const string Inputs = """
        test "$QUALIFICATION" = orders
        test "$(cat /data/marker)" = "$1"
        test "$(cat /etc/nginx/conf.d/default.conf)" = "$2"
        """;

    private async Task<V1Pod> ActivePodAsync(string scope)
    {
        var pod = (await admin.CoreV1.ListNamespacedPodAsync(scope, labelSelector: "app=" + Name, cancellationToken: token)).Items.Single();
        var parent = ConfiguredFreshDelivery.Controller(pod.Metadata, "ReplicaSet") ?? throw new InvalidDataException();
        var set = await admin.AppsV1.ReadNamespacedReplicaSetAsync(parent.Name, scope, cancellationToken: token);
        var deployment = await admin.AppsV1.ReadNamespacedDeploymentAsync(Name, scope, cancellationToken: token);
        Require(ConfiguredFreshDelivery.HasExactParent(set, parent, scope, Name, deployment.Metadata.Uid) &&
            pod.Metadata.DeletionTimestamp is null && pod.Status.ContainerStatuses.Single().Ready);
        return pod;
    }

    private async Task VerifyAsync(Storage storage, Baseline? baseline)
    {
        phase = "Mounts";
        var scope = storage.Scope;
        var deployment = await admin.AppsV1.ReadNamespacedDeploymentAsync(Name, scope, cancellationToken: token);
        var pod = await ActivePodAsync(scope);
        Require(pod.Metadata.Uid == storage.DeliveredPod && pod.Metadata.Uid != baseline?.Pod &&
            deployment.Metadata.Uid != baseline?.Deployment && deployment.Spec.Replicas == 1 &&
            deployment.Spec.Selector.MatchLabels.Count == 1 && deployment.Spec.Selector.MatchLabels["app"] == Name);
        foreach (var labels in new[] { deployment.Metadata.Labels, deployment.Spec.Template.Metadata.Labels, pod.Metadata.Labels })
            Require(labels["app"] == Name && !labels.ContainsKey("tier") &&
                labels[DeploymentIntents.OwnerKey] == deployment.Metadata.Labels[DeploymentIntents.OwnerKey] &&
                labels[DeploymentIntents.ManagedKey] == deployment.Metadata.Labels[DeploymentIntents.ManagedKey]);
        var claim = await admin.CoreV1.ReadNamespacedPersistentVolumeClaimAsync("data", scope, cancellationToken: token);
        var pv = await admin.CoreV1.ReadPersistentVolumeAsync(scope, cancellationToken: token);
        Require(claim.Metadata.Uid == storage.ClaimUid && claim.Status.Phase == "Bound" && claim.Spec.VolumeName == scope &&
            pv.Metadata.Uid == storage.VolumeUid && pv.Status.Phase == "Bound" && pv.Spec.HostPath.Path == "/var/" + scope &&
            pv.Spec.ClaimRef.Uid == storage.ClaimUid && pv.Spec.ClaimRef.NamespaceProperty == scope && pv.Spec.ClaimRef.Name == "data" &&
            (await admin.CoreV1.ReadNamespacedConfigMapAsync("site", scope, cancellationToken: token)).Metadata.Uid == storage.MapUid);
        await ExecAsync(scope, pod.Metadata.Name, Container, Inputs, storage.Marker, Site);
        foreach (var headless in new[] { false, true })
        {
            phase = headless ? "Headless" : "ClusterIP";
            var name = headless ? Name + "-headless" : Name;
            var service = await admin.CoreV1.ReadNamespacedServiceAsync(name, scope, cancellationToken: token);
            Require(service.Metadata.DeletionTimestamp is null && !string.IsNullOrEmpty(service.Metadata.Uid) &&
                service.Metadata.Labels[DeploymentIntents.OwnerKey] == deployment.Metadata.Labels[DeploymentIntents.OwnerKey] &&
                service.Metadata.Labels[DeploymentIntents.ManagedKey] == deployment.Metadata.Labels[DeploymentIntents.ManagedKey] &&
                service.Spec.Selector.Count == 1 && service.Spec.Selector["app"] == Name &&
                service.Spec.Type == "ClusterIP" && (service.Spec.ClusterIP == "None") == headless &&
                service.Spec.Ports.Count == 2 && service.Spec.Ports.Single(p => p.Name == "dns") is { Port: 5353, Protocol: "UDP" } dns &&
                dns.TargetPort.Value == "dns" && service.Spec.Ports.Single(p => p.Name == "web") is { Port: 8080, Protocol: "TCP" } http && http.TargetPort.Value == "web");
            if (baseline is not null)
            {
                var old = baseline.Services.Single(item => item.Metadata.Name == name);
                Require(service.Metadata.Uid == old.Metadata.Uid && service.Spec.ClusterIP == old.Spec.ClusterIP &&
                    service.Spec.ClusterIPs.SequenceEqual(old.Spec.ClusterIPs));
            }
            await UntilAsync(() => HasEndpointAsync(scope, service, pod), token);
            var address = headless ? pod.Status.PodIP : service.Spec.ClusterIP;
            Require(IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork);
            await ExecAsync(scope, "probe", "probe", """
                exec 3<>/dev/tcp/$1/8080
                printf 'GET /health HTTP/1.1\r\nHost: orders\r\nConnection: close\r\n\r\n' >&3
                read -r -t 3 response <&3
                test "$response" = $'HTTP/1.1 200 OK\r'
                """, address);
            Require(await HasEndpointAsync(scope, service, pod) &&
                (await admin.CoreV1.ReadNamespacedServiceAsync(name, scope, cancellationToken: token)).Metadata.Uid == service.Metadata.Uid &&
                (await admin.CoreV1.ReadNamespacedPodAsync("probe", scope, cancellationToken: token)).Metadata.Uid == storage.ProbeUid &&
                (await ActivePodAsync(scope)).Metadata.Uid == pod.Metadata.Uid);
        }
    }

    private async Task<bool> HasEndpointAsync(string scope, V1Service service, V1Pod pod)
    {
        var slices = await admin.DiscoveryV1.ListNamespacedEndpointSliceAsync(scope,
            labelSelector: "kubernetes.io/service-name=" + service.Metadata.Name, cancellationToken: token);
        if (slices.Items.Count != 1) return false;
        var slice = slices.Items[0];
        return slice.Metadata.DeletionTimestamp is null &&
            slice.Metadata.OwnerReferences?.SingleOrDefault(item => item.Controller == true) is
            { Kind: "Service", ApiVersion: "v1" } owner && owner.Name == service.Metadata.Name && owner.Uid == service.Metadata.Uid &&
            slice.Ports?.SingleOrDefault(item => item.Name == "web") is { Port: 8080, Protocol: "TCP" } &&
            slice.Endpoints is [{ Conditions.Ready: true, TargetRef: { Kind: "Pod" } target } endpoint] &&
            endpoint.Conditions.Terminating != true && target.NamespaceProperty == scope && target.Uid == pod.Metadata.Uid &&
            target.Name == pod.Metadata.Name && endpoint.Addresses is [var address] && address == pod.Status.PodIP;
    }

    // Only the already running qualification node and its admin kubeconfig are used.
    private async Task ExecAsync(string scope, string pod, string container, string script, params string[] arguments)
    {
        var node = Path.GetFileName(directory);
        Require(node.Length == 20 && node.StartsWith("haby179-", StringComparison.Ordinal) && node[8..].All(char.IsAsciiHexDigit));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "exec", node, "/bin/kubectl", "--kubeconfig", "/etc/rancher/k3s/k3s.yaml", "--request-timeout=8s",
            "exec", "-n", scope, pod, "-c", container, "--", container == "probe" ? "/bin/bash" : "/bin/sh", "-ec", script, "check" }.Concat(arguments))
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidDataException();
        try
        {
            await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, limit.Token),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token), process.WaitForExitAsync(limit.Token));
            Require(process.ExitCode == 0);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    private async Task CleanupAsync(Storage storage)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var scope = storage.Scope;
        try
        {
            await admin.CoreV1.DeleteNamespaceAsync(scope, new() { Preconditions = new() { Uid = storage.NamespaceUid } }, cancellationToken: ct);
        }
        finally
        {
            if (storage.VolumeUid is null && storage.ClaimUid is { Length: > 0 } claim)
            {
                try
                {
                    var pv = await admin.CoreV1.ReadPersistentVolumeAsync(scope, cancellationToken: ct);
                    Require(pv.Metadata.Labels["haby.dev/qualification"] == scope && pv.Spec.HostPath.Path == "/var/" + scope &&
                        pv.Spec.ClaimRef is { Name: "data" } owner && owner.NamespaceProperty == scope && owner.Uid == claim);
                    storage.VolumeUid = pv.Metadata.Uid;
                }
                catch (HttpOperationException error) when (error.Response.StatusCode == HttpStatusCode.NotFound) { }
            }
            if (storage.VolumeUid is { Length: > 0 } uid)
            {
                await admin.CoreV1.DeletePersistentVolumeAsync(scope, new() { Preconditions = new() { Uid = uid } }, cancellationToken: ct);
                await UntilAsync(() => Absent(() => admin.CoreV1.ReadPersistentVolumeAsync(scope, cancellationToken: ct)), ct);
            }
        }
        await UntilAsync(() => Absent(() => admin.CoreV1.ReadNamespaceAsync(scope, cancellationToken: ct)), ct);
        Require(await Absent(() => admin.CoreV1.ReadNamespacedPersistentVolumeClaimAsync("data", scope, cancellationToken: ct)));
    }

    private static async Task<bool> Absent(Func<Task> read)
    {
        try { await read(); return false; }
        catch (HttpOperationException error) when (error.Response.StatusCode == HttpStatusCode.NotFound) { return true; }
    }

    private static async Task UntilAsync(Func<Task<bool>> ready, CancellationToken token)
    {
        while (!await ready()) await Task.Delay(250, token);
    }
}
