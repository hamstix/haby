using System.Text;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Kubernetes.Contracts;
using Haby.Manifest;
using k8s;
using k8s.Models;

internal static class AdoptionDefaultingCases
{
    internal static async Task Run(Kubernetes client, Uri endpoint, string directory, string scope, CancellationToken token)
    {
        const string name = "adoption-preview";
        var (target, inputs, placement) = Target(scope);
        Console.WriteLine("API completed adoption-target");
        // Arrange in the existing run-owned namespace. No Pods are needed to
        // exercise server-side defaulting, allocation and immutable identities.
        var deployment = KubernetesJson.Deserialize<V1Deployment>("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"adoption-preview"},
             "spec":{"replicas":0,"selector":{"matchLabels":{"app":"adoption-preview"}},
             "template":{"metadata":{"labels":{"app":"adoption-preview"}},
             "spec":{"containers":[{"name":"app","image":"registry.k8s.io/pause:3.10","ports":[{"name":"web","containerPort":8080}]}]}}}}
            """);
        var service = KubernetesJson.Deserialize<V1Service>("""
            {"apiVersion":"v1","kind":"Service","metadata":{"name":"adoption-preview"},
             "spec":{"selector":{"app":"adoption-preview"},"ports":[{"name":"web","port":8080}]}}
            """);
        var ingress = KubernetesJson.Deserialize<V1Ingress>("""
            {"apiVersion":"networking.k8s.io/v1","kind":"Ingress","metadata":{"name":"adoption-preview"},
             "spec":{"ingressClassName":"fixture","rules":[{"host":"adoption.example.test","http":{"paths":[
             {"path":"/","pathType":"Prefix","backend":{"service":{"name":"adoption-preview","port":{"number":8080}}}}
             ]}}]}}
            """);
        var originalDeployment = await client.AppsV1.CreateNamespacedDeploymentAsync(deployment, scope, cancellationToken: token);
        Console.WriteLine("API completed adoption-deployment");
        var originalService = await client.CoreV1.CreateNamespacedServiceAsync(service, scope, cancellationToken: token);
        Console.WriteLine("API completed adoption-service");
        var originalIngress = await client.NetworkingV1.CreateNamespacedIngressAsync(ingress, scope, cancellationToken: token);
        Console.WriteLine("API completed adoption-ingress");
        var observed = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, target, WorkloadAcquisitionMode.AdoptOrCreate, token);
        Console.WriteLine("API completed adoption-observation");
        var replay = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, target, WorkloadAcquisitionMode.AdoptOrCreate, token);
        Console.WriteLine("API completed adoption-replay");
        var proof = System.Text.Json.JsonSerializer.Deserialize(observed.Proof.Json, AdoptionProofJson.Default.KubernetesAdoptionProof);
        if (proof is null || replay.Proof != observed.Proof || !replay.Member.Objects.SequenceEqual(observed.Member.Objects) ||
            proof.Objects.Single(x => x.Role == "deployment").Uid != originalDeployment.Metadata.Uid ||
            proof.Objects.Single(x => x.Role == "service").Uid != originalService.Metadata.Uid ||
            proof.Objects.Single(x => x.Role == "ingress").Uid != originalIngress.Metadata.Uid ||
            proof.Service?.Addresses.Single() != originalService.Spec.ClusterIP || proof.Baseline?.Strategy != "RollingUpdate" ||
            proof.Baseline?.MaxSurge != "25%" || proof.Routes.Single().Port != "web" || !proof.PodTemplateRollout ||
            (await client.AppsV1.ReadNamespacedDeploymentAsync(name, scope, cancellationToken: token)).Metadata.Generation != originalDeployment.Metadata.Generation)
            throw new InvalidDataException("Adoption defaulting or read-only replay assertion failed.");
        Console.WriteLine("PASS adoption real API defaulting, exact identities and read-only replay");

        var adoptedInputs = inputs with { Acquisitions = new([], new([observed.Member])) };
        var configuration = new KubernetesProviderConfigurationCodec().Encode(new(endpoint, null,
            new(SecretId.New(), SecretVersionId.New()), null, null));
        var deploymentId = ApplicationDeploymentId.New();
        var managed = Guid.NewGuid();
        var installation = Guid.NewGuid();
        var generation = DeploymentGeneration.Create(1);
        var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
        InternalActionContext Context(string role) => new(new(deploymentId, generation, OperationId.Create("fixture-" + role)),
            adoptedInputs, target.Input, target.Provider, configuration, "1", Guid.NewGuid(), managed, placement, installation,
            Adoption: observed.Proof, AdoptionReceipts: receipts);
        KernelClient Connect(params DelegatingHandler[] handlers) => new(ClientFactory.Create(endpoint, directory, handlers: handlers));
        ValueTask<KernelClient> Fresh(CancellationToken _) => ValueTask.FromResult(Connect());

        // External metadata churn after preview is safe and remains untouched.
        await client.CoreV1.PatchNamespacedServiceAsync(new V1Patch("""{"metadata":{"annotations":{"external":"preserve"}}}""", V1Patch.PatchType.MergePatch),
            name, scope, cancellationToken: token);
        foreach (var role in new[] { "service", "ingress" })
        {
            var context = Context(role);
            var handler = new InternalAdoptionTakeoverAction(null!, role, Fresh);
            var action = handler.Prepare(context);
            InternalActionResult result;
            if (role == "service")
            {
                using var loss = new DeploymentKernelAcceptedLoss(patch: true);
                var uncertain = await new InternalAdoptionTakeoverAction(null!, role, _ => ValueTask.FromResult(Connect(loss))).ExecuteAsync(context, action, token);
                if (uncertain.Outcome != InternalActionOutcome.Uncertain || loss.Dispatches != 1 || loss.AcceptedUid != originalService.Metadata.Uid)
                    throw new InvalidDataException("Adoption did not preserve the accepted Service lost-response boundary.");
                result = await handler.ObserveAsync(context, action, token);
            }
            else result = await handler.ExecuteAsync(context, action, token);
            if (result.Outcome != InternalActionOutcome.Confirmed || result.Receipt is null ||
                !handler.ValidateReceipt(context, action, result.Receipt, role == "service"))
                throw new InvalidDataException("Adoption takeover confirmation failed.");
            receipts.Add(role, result.Receipt);
        }
        var taken = await client.AppsV1.ReadNamespacedDeploymentAsync(name, scope, cancellationToken: token);
        if (!JsonNode.DeepEquals(JsonNode.Parse(KubernetesJson.Serialize(taken.Spec.Template)),
                JsonNode.Parse(KubernetesJson.Serialize(originalDeployment.Spec.Template))))
            throw new InvalidDataException("Adoption ownership markers changed the Pod template.");

        await Execute("headless", new InternalAdoptionTakeoverAction(null!, "headless", Fresh));
        var adapter = new InternalDeploymentAction(null!, connection => new(connection.Binding, Fresh), adoption: true);
        await Execute("target", adapter);
        var final = await client.AppsV1.ReadNamespacedDeploymentAsync(name, scope, cancellationToken: token);
        var ordinary = await client.CoreV1.ReadNamespacedServiceAsync(name, scope, cancellationToken: token);
        var headless = await client.CoreV1.ReadNamespacedServiceAsync(name + "-headless", scope, cancellationToken: token);
        var stableIngress = await client.NetworkingV1.ReadNamespacedIngressAsync(name, scope, cancellationToken: token);
        var expectedTemplate = JsonNode.Parse(KubernetesJson.Serialize(originalDeployment.Spec.Template))!;
        var labels = expectedTemplate["metadata"]!["labels"]!;
        labels[DeploymentIntents.OwnerKey] = Guid.Parse(deploymentId.ToString()).ToString("N");
        labels[DeploymentIntents.ManagedKey] = managed.ToString("N");
        if (!JsonNode.DeepEquals(JsonNode.Parse(KubernetesJson.Serialize(final.Spec.Template)), expectedTemplate) ||
            final.Metadata.Uid != originalDeployment.Metadata.Uid || ordinary.Metadata.Uid != originalService.Metadata.Uid ||
            ordinary.Spec.ClusterIP != originalService.Spec.ClusterIP || stableIngress.Metadata.Uid != originalIngress.Metadata.Uid ||
            ordinary.Metadata.Annotations["external"] != "preserve" || headless.Spec.ClusterIP != "None" ||
            final.Spec.Template.Spec.ServiceAccountName != originalDeployment.Spec.Template.Spec.ServiceAccountName ||
            final.Spec.Template.Spec.Containers.Single().Image != originalDeployment.Spec.Template.Spec.Containers.Single().Image ||
            final.Spec.Template.Spec.Containers.Single().Env?.Any(v => v.Name == Haby.Configuration.Contracts.RuntimeBootstrap.Variable) == true)
            throw new InvalidDataException("Adoption changed immutable identity, external metadata, or the unselected configuration source.");
        Console.WriteLine("PASS adoption metadata-only takeover, lost response observation, dependencies and same-UID target");

        async Task Execute(string role, IInternalActionHandler handler)
        {
            var context = Context(role);
            var action = handler.Prepare(context);
            var result = await handler.ExecuteAsync(context, action, token);
            if (result.Outcome != InternalActionOutcome.Confirmed || result.Receipt is null ||
                !handler.ValidateReceipt(context, action, result.Receipt, false))
                throw new InvalidDataException("Adoption dependency or target confirmation failed: " + role + "/" + result.Code);
            receipts.Add(role, result.Receipt);
        }
    }

    private static async Task AppOnlyAsync(Kubernetes client, Uri endpoint, string directory, string scope, bool adopt, CancellationToken token, bool replace = false)
    {
        var name = replace ? "selected-replace" : adopt ? "selected-adopt" : "selected-create";
        var properties = JsonNode.Parse("""
            {"nameOverride":"selection-name","selector":{"app":"selection-name"},"labels":{"team":"orders"},
             "image":{"reference":"registry.k8s.io/pause:3.10"},"ports":{"web":{"containerPort":8080}},
             "services":{"primary":{"type":"ClusterIP","ports":{"web":{"port":80}}},
                         "discovery":{"type":"Headless","ports":{"web":{"port":8080}}}}}
            """.Replace("selection-name", name, StringComparison.Ordinal))!.AsObject();
        if (replace) properties["labels"]!["external"] = "keep";
        var (workload, inputs, placement) = Target(scope, properties);
        V1Deployment? original = null;
        var existing = new Dictionary<string, V1Service>(StringComparer.Ordinal);
        if (adopt)
        {
            var source = KubernetesJson.Deserialize<V1Deployment>("""
                {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"selection-name","labels":{"external":"keep"}},
                 "spec":{"replicas":0,"selector":{"matchLabels":{"app":"selection-name"}},
                 "template":{"metadata":{"labels":{"app":"selection-name","external":"keep"}},
                 "spec":{"containers":[{"name":"app","image":"registry.k8s.io/pause:3.10","ports":[{"name":"web","containerPort":8080}]}]}}}}
                """.Replace("selection-name", name, StringComparison.Ordinal));
            if (replace)
            {
                source.Spec.Selector.MatchLabels["tier"] = "backend";
                source.Spec.Template.Metadata.Labels["tier"] = "backend";
            }
            original = await client.AppsV1.CreateNamespacedDeploymentAsync(source, scope, cancellationToken: token);
            foreach (var service in workload.Services)
                existing.Add(service.Name, await client.CoreV1.CreateNamespacedServiceAsync(new V1Service
                {
                    Metadata = new() { Name = service.Name, Labels = new Dictionary<string, string> { ["external"] = "keep" } },
                    Spec = new()
                    {
                        ClusterIP = service.Headless ? "None" : null,
                        Selector = new Dictionary<string, string> { ["app"] = name },
                        Ports = [new() { Name = "web", Port = service.Ports["web"].Number, TargetPort = "web" }]
                    }
                }, scope, cancellationToken: token));
        }
        if (original is not null)
        {
            for (var attempt = 0; ; attempt++)
            {
                var ready = await client.AppsV1.ReadNamespacedDeploymentAsync(name, scope, cancellationToken: token);
                if (ready.Metadata.Uid != original.Metadata.Uid || ready.Metadata.Generation != original.Metadata.Generation)
                    throw new InvalidDataException("Unmanaged Deployment changed.");
                if (ready.Metadata.Generation is > 0 && ready.Status?.ObservedGeneration == ready.Metadata.Generation) break;
                if (attempt == 39) throw new InvalidDataException("Initial Deployment generation was not observed.");
                await Task.Delay(TimeSpan.FromMilliseconds(250), token);
            }
        }
        var observed = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, workload,
            adopt ? WorkloadAcquisitionMode.AdoptOrCreate : WorkloadAcquisitionMode.Create, token,
            replace ? new(endpoint.AbsoluteUri, "environment") : null);
        if (observed.Member.Objects.Any(item => item.Action != (replace && item.Role == "deployment" ? AdoptionObjectAction.Replace :
            adopt ? AdoptionObjectAction.Adopt : AdoptionObjectAction.Create)))
            throw new InvalidDataException("Selection acquisition mode differs.");
        var selected = inputs with { Acquisitions = new([], new([observed.Member])) };
        var connection = new KubernetesProviderConfigurationCodec().Encode(new(endpoint, null, new(SecretId.New(), SecretVersionId.New()), null, null));
        var owner = ApplicationDeploymentId.New();
        var managed = Guid.NewGuid();
        var installation = Guid.NewGuid();
        var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
        ValueTask<KernelClient> Fresh(CancellationToken _) => ValueTask.FromResult(new KernelClient(ClientFactory.Create(endpoint, directory)));
        foreach (var service in observed.Member.Objects.Where(item => item.Role.StartsWith("service:", StringComparison.Ordinal)))
            await Confirm(service.Role, new InternalAdoptionTakeoverAction(null!, "service", Fresh));
        if (replace)
        {
            await Confirm(WorkloadAdoptionAction.Delete, new InternalReplacementDelete(null!, Fresh));
            if ((await client.AppsV1.ListNamespacedDeploymentAsync(scope, cancellationToken: token)).Items.Any(item =>
                item.Metadata.Name == name || item.Metadata.Uid == original!.Metadata.Uid))
                throw new InvalidDataException("Replacement vacancy not observed.");
        }
        await Confirm("target", new InternalDeploymentAction(null!, value => new(value.Binding, Fresh), adoption: true));
        var live = await client.AppsV1.ReadNamespacedDeploymentAsync(name, scope, cancellationToken: token);
        if (!AppOnly(live.Spec.Selector.MatchLabels) || live.Spec.Selector.MatchExpressions is { Count: > 0 } ||
            original is not null && (live.Metadata.Uid != original.Metadata.Uid) != replace ||
            DeploymentIntents.DecodeReceipt(receipts["target"]).Uid != live.Metadata.Uid)
            throw new InvalidDataException("Deployment selector or identity differs.");
        foreach (var labels in new[] { live.Metadata.Labels, live.Spec.Template.Metadata.Labels })
            if (labels["app"] != name || labels["team"] != "orders" || labels.ContainsKey("tier") ||
                labels[DeploymentIntents.OwnerKey] != Guid.Parse(owner.ToString()).ToString("N") ||
                labels[DeploymentIntents.ManagedKey] != managed.ToString("N") || adopt && labels["external"] != "keep")
                throw new InvalidDataException("Selection labels or ownership differ.");
        foreach (var service in workload.Services)
        {
            var actual = await client.CoreV1.ReadNamespacedServiceAsync(service.Name, scope, cancellationToken: token);
            var saved = System.Text.Json.JsonSerializer.Deserialize(receipts["service:" + service.Key], AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
            if (saved is null || saved.Uid != actual.Metadata.Uid ||
                actual.Metadata.Labels[DeploymentIntents.OwnerKey] != Guid.Parse(owner.ToString()).ToString("N") ||
                actual.Metadata.Labels[DeploymentIntents.ManagedKey] != managed.ToString("N") ||
                !AppOnly(actual.Spec.Selector) || service.Headless != (actual.Spec.ClusterIP == "None") ||
                actual.Spec.Ports.Single().Port != service.Ports["web"].Number || adopt && (actual.Metadata.Uid != existing[service.Name].Metadata.Uid ||
                    actual.Spec.ClusterIP != existing[service.Name].Spec.ClusterIP || actual.Metadata.Labels["external"] != "keep"))
                throw new InvalidDataException("Service selection or identity differs.");
        }
        Console.WriteLine($"PASS app-only selector {name} with owned template and both Service types");

        bool AppOnly(IDictionary<string, string> labels) => labels.Count == 1 && labels["app"] == name;
        async Task Confirm(string role, IInternalActionHandler handler)
        {
            var context = new InternalActionContext(new(owner, DeploymentGeneration.Create(1), OperationId.Create(WorkloadAdoptionAction.Request(workload.Input, role))),
                selected, workload.Input, workload.Provider, connection, "1", Guid.NewGuid(), managed, placement, installation,
                Adoption: observed.Proof, AdoptionReceipts: receipts) { ActionMember = WorkloadAdoptionAction.Member(role) };
            var intent = handler.Prepare(context);
            var result = await handler.ExecuteAsync(context, intent, token);
            if (result.Outcome != InternalActionOutcome.Confirmed || result.Receipt is null || !handler.ValidateReceipt(context, intent, result.Receipt, false))
                throw new InvalidDataException("App-only confirmation failed: " + role + "/" + result.Code);
            receipts.Add(role, result.Receipt);
        }
    }

    internal static async Task NamedNetwork(Kubernetes client, Uri endpoint, string directory, string scope, CancellationToken token)
    {
        await AppOnlyAsync(client, endpoint, directory, scope, false, token);
        await AppOnlyAsync(client, endpoint, directory, scope, true, token);
        await AppOnlyAsync(client, endpoint, directory, scope, true, token, replace: true);
        const string prefix = "named-preview";
        var properties = JsonNode.Parse("""
            {"nameOverride":"named-preview","image":{"reference":"registry.k8s.io/pause:3.10"},
             "ports":{"web":{"containerPort":8080},"rpc":{"containerPort":8081}},
             "services":{"primary":{"type":"ClusterIP","ports":{"http-local":{"port":80,"targetPort":"web"},"rpc-local":{"port":8081,"targetPort":"rpc"}}},
               "web-discovery":{"type":"Headless","ports":{"web":{"port":8080}}},"rpc-discovery":{"type":"Headless","ports":{"rpc":{"port":8081}}}},
             "ingresses":{"external":{"routes":[{"hostLabel":"named","path":"/","serviceRef":"primary","port":"http-local"}]}}}
            """u8)!.AsObject();
        var (target, inputs, placement) = Target(scope, properties);
        var deployment = KubernetesJson.Deserialize<V1Deployment>("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"named-preview"},
             "spec":{"replicas":0,"selector":{"matchLabels":{"app":"named-preview","role":"main"}},
             "template":{"metadata":{"labels":{"app":"named-preview","role":"main"}},
             "spec":{"containers":[{"name":"app","image":"registry.k8s.io/pause:3.10","ports":[{"name":"web","containerPort":8080},{"name":"rpc","containerPort":8081}]}]}}}}
            """);
        var primary = KubernetesJson.Deserialize<V1Service>("""
            {"apiVersion":"v1","kind":"Service","metadata":{"name":"named-preview-primary"},
             "spec":{"selector":{"app":"named-preview"},"ports":[{"name":"http-local","port":80,"targetPort":"web"},{"name":"rpc-local","port":8081,"targetPort":"rpc"}]}}
            """);
        var discovery = KubernetesJson.Deserialize<V1Service>("""
            {"apiVersion":"v1","kind":"Service","metadata":{"name":"named-preview-web-discovery"},
             "spec":{"clusterIP":"None","selector":{"app":"named-preview","role":"main"},"ports":[{"name":"web","port":8080,"targetPort":"web"}]}}
            """);
        var originalDeployment = await client.AppsV1.CreateNamespacedDeploymentAsync(deployment, scope, cancellationToken: token);
        var originalPrimary = await client.CoreV1.CreateNamespacedServiceAsync(primary, scope, cancellationToken: token);
        var originalDiscovery = await client.CoreV1.CreateNamespacedServiceAsync(discovery, scope, cancellationToken: token);
        var peer = KubernetesJson.Deserialize<V1Deployment>(KubernetesJson.Serialize(deployment));
        peer.Metadata.Name = "named-preview-peer";
        peer.Spec.Selector.MatchLabels["role"] = "peer";
        peer.Spec.Template.Metadata.Labels["role"] = "peer";
        var competing = await client.AppsV1.CreateNamespacedDeploymentAsync(peer, scope, cancellationToken: token);
        var refused = false;
        try { await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, target, WorkloadAcquisitionMode.AdoptOrCreate, token); }
        catch (InvalidDataException) { refused = true; }
        if (!refused) throw new InvalidDataException("Competing scaled-zero template was accepted.");
        await client.AppsV1.DeleteNamespacedDeploymentAsync(competing.Metadata.Name, scope,
            new V1DeleteOptions { Preconditions = new V1Preconditions { Uid = competing.Metadata.Uid }, PropagationPolicy = "Foreground" }, cancellationToken: token);
        // Observe exact namespace membership before selecting the surviving compatible selector.
        for (var attempt = 0; ; attempt++)
        {
            var deployments = await client.AppsV1.ListNamespacedDeploymentAsync(scope, cancellationToken: token);
            if (deployments.Items.All(item => item.Metadata.Uid != competing.Metadata.Uid)) break;
            if (attempt == 19) throw new InvalidDataException("Competing controller retirement not observed.");
            await Task.Delay(TimeSpan.FromMilliseconds(250), token);
        }
        var observed = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, target, WorkloadAcquisitionMode.AdoptOrCreate, token);
        var replay = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, target, WorkloadAcquisitionMode.AdoptOrCreate, token);
        var proof = KubernetesAdoptionObjects.Decode(observed.Proof);
        if (replay.Proof != observed.Proof || proof.Objects.Single(item => item.Role == "service:primary").Uid != originalPrimary.Metadata.Uid ||
            proof.Objects.Single(item => item.Role == "service:web-discovery").Uid != originalDiscovery.Metadata.Uid ||
            proof.Objects.Single(item => item.Role == "service:rpc-discovery").Action != AdoptionObjectAction.Create ||
            proof.Objects.Single(item => item.Role == "ingress:external").Action != AdoptionObjectAction.Create ||
            proof.NamedServices!.Single(item => item.Role == "service:primary").ExclusiveSelector is not { Count: 1 } ||
            proof.NamedIngresses!.Single().Routes.Single().Service != prefix + "-primary" || proof.NamedIngresses!.Single().Routes.Single().Port != "http-local")
            throw new InvalidDataException("Exact named observation differed.");
        Console.WriteLine("PASS named network exact selector proof and competing scaled-zero refusal");

        var adopted = inputs with { Acquisitions = new([], new([observed.Member])) };
        var configuration = new KubernetesProviderConfigurationCodec().Encode(new(endpoint, null, new(SecretId.New(), SecretVersionId.New()), null, null));
        var deploymentId = ApplicationDeploymentId.New();
        var managed = Guid.NewGuid();
        var installation = Guid.NewGuid();
        var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
        var objects = new List<WorkloadUpdateObject>();
        ValueTask<KernelClient> Fresh(CancellationToken _) => ValueTask.FromResult(new KernelClient(ClientFactory.Create(endpoint, directory)));
        InternalActionContext Context(string role) => new(new(deploymentId, DeploymentGeneration.Create(1), OperationId.Create(WorkloadAdoptionAction.Request(target.Input, role))),
            adopted, target.Input, target.Provider, configuration, "1", Guid.NewGuid(), managed, placement, installation,
            Adoption: observed.Proof, AdoptionReceipts: receipts)
        { ActionMember = role.Contains(':') ? role : "" };
        foreach (var role in new[] { "service:primary", "service:web-discovery", "service:rpc-discovery", "ingress:external" })
            await Execute(Context(role), role, new InternalAdoptionTakeoverAction(null!, WorkloadAdoptionAction.Kind(role), Fresh));
        var deploymentContext = Context("target");
        var targetIntent = await Execute(deploymentContext, "target", new InternalDeploymentAction(null!, connection => new(connection.Binding, Fresh), adoption: true));
        deploymentContext = deploymentContext with
        {
            ConfirmedFact = new(deploymentContext.Key, deploymentContext.ManagedIdentity, deploymentContext.Marker, targetIntent, receipts["target"]),
            RetainedAdoption = observed.Member
        };
        var confirmed = await client.AppsV1.ReadNamespacedDeploymentAsync(prefix, scope, cancellationToken: token);
        var service = await client.CoreV1.ReadNamespacedServiceAsync(prefix + "-primary", scope, cancellationToken: token);
        var web = await client.CoreV1.ReadNamespacedServiceAsync(prefix + "-web-discovery", scope, cancellationToken: token);
        var rpc = await client.CoreV1.ReadNamespacedServiceAsync(prefix + "-rpc-discovery", scope, cancellationToken: token);
        var ingress = await client.NetworkingV1.ReadNamespacedIngressAsync(prefix + "-external", scope, cancellationToken: token);
        var backend = ingress.Spec.Rules.Single().Http.Paths.Single().Backend.Service;
        if (confirmed.Metadata.Uid != originalDeployment.Metadata.Uid || service.Metadata.Uid != originalPrimary.Metadata.Uid ||
            service.Spec.ClusterIP != originalPrimary.Spec.ClusterIP || service.Spec.ClusterIP is null or "None" ||
            web.Metadata.Uid != originalDiscovery.Metadata.Uid || web.Spec.ClusterIP != "None" || rpc.Spec.ClusterIP != "None" ||
            rpc.Metadata.Uid == web.Metadata.Uid || service.Spec.Ports.Single(p => p.Name == "http-local").TargetPort.ToString() != "web" ||
            web.Spec.Ports.Count != 1 || rpc.Spec.Ports.Count != 1 || backend.Name != service.Metadata.Name || backend.Port.Name != "http-local")
            throw new InvalidDataException("Real named member identity/network/route differs.");
        Console.WriteLine("PASS named network mixed acquisition and exact assigned IP headless identity and route");

        properties["services"]!["primary"]!["ports"]!["http-local"]!["port"] = 81;
        properties["services"]!.AsObject().Remove("web-discovery");
        var (successor, desired, _) = Target(scope, properties, inputs);
        var updates = NamedNetworkChanges.CaptureServiceUpdates(deploymentContext, adopted, "1", desired, "1", receipts["target"], objects)
            ?? throw new InvalidDataException("Network update unavailable.");
        updates = await NamedNetworkChanges.ObserveAsync(client, successor, updates, WorkloadAcquisitionMode.Create, objects.ToArray(), token);
        if (updates.Length != 2 || updates[0].Member != "service:primary" || updates[1].Member != "service:web-discovery" ||
            updates[1].Transition != WorkloadCompanionTransition.Retire) throw new InvalidDataException("Named update roster differs.");
        foreach (var update in updates)
        {
            var context = new InternalActionContext(new(deploymentId, DeploymentGeneration.Create(2), OperationId.Create(WorkloadAdoptionAction.Request(successor.Input, update.Member))),
                desired, successor.Input, successor.Provider, configuration, "1", Guid.NewGuid(), managed, placement, installation)
            { ActionMember = update.Member, CompanionUpdate = update,
                CompanionScope = new(objects.ToArray(), updates.SkipWhile(item => item.Member != update.Member).ToArray()) };
            var handler = new InternalAdoptionTakeoverAction(null!, WorkloadAdoptionAction.Kind(update.Member), Fresh);
            var action = handler.Prepare(context);
            var result = await handler.ExecuteAsync(context, action, token);
            if (result.Outcome != InternalActionOutcome.Confirmed || result.Receipt is null || !handler.ValidateReceipt(context, action, result.Receipt, false))
                throw new InvalidDataException("Conditional named transition failed.");
            var recovered = await handler.ObserveAsync(context, action, token);
            if (recovered.Outcome != InternalActionOutcome.Confirmed || recovered.Receipt is null || !handler.ValidateReceipt(context, action, recovered.Receipt, true))
                throw new InvalidDataException("Named transition read-only replay failed.");
            var confirmedObject = handler.ObjectConfirmation(context, action, result.Receipt)
                ?? throw new InvalidDataException("Confirmed network transition missing.");
            objects.RemoveAll(item => item.Role == confirmedObject.Role);
            if (update.Transition != WorkloadCompanionTransition.Retire)
                objects.Add(new(managed, confirmedObject.Role, confirmedObject.Contract, confirmedObject.Format,
                    confirmedObject.Payload, 2, context.Key.OperationId.Value));
        }
        var final = await client.AppsV1.ReadNamespacedDeploymentAsync(prefix, scope, cancellationToken: token);
        var changed = await client.CoreV1.ReadNamespacedServiceAsync(prefix + "-primary", scope, cancellationToken: token);
        var retained = await client.CoreV1.ReadNamespacedServiceAsync(prefix + "-rpc-discovery", scope, cancellationToken: token);
        var stable = await client.NetworkingV1.ReadNamespacedIngressAsync(prefix + "-external", scope, cancellationToken: token);
        try
        {
            await client.CoreV1.ReadNamespacedServiceAsync(prefix + "-web-discovery", scope, cancellationToken: token);
            throw new InvalidDataException("Retired Service remains present.");
        }
        catch (k8s.Autorest.HttpOperationException error) when (error.Response.StatusCode == System.Net.HttpStatusCode.NotFound) { }
        if (final.Metadata.Uid != confirmed.Metadata.Uid || final.Metadata.Generation != confirmed.Metadata.Generation ||
            !JsonNode.DeepEquals(JsonNode.Parse(KubernetesJson.Serialize(final.Spec.Template)), JsonNode.Parse(KubernetesJson.Serialize(confirmed.Spec.Template))) ||
            changed.Metadata.Uid != service.Metadata.Uid || changed.Spec.ClusterIP != service.Spec.ClusterIP || changed.Spec.Ports.Single(p => p.Name == "http-local").Port != 81 ||
            retained.Metadata.Uid != rpc.Metadata.Uid || retained.Spec.ClusterIP != "None" || stable.Metadata.Uid != ingress.Metadata.Uid ||
            stable.Spec.Rules.Single().Http.Paths.Single().Backend.Service.Port.Name != "http-local")
            throw new InvalidDataException("Network transition changed unrelated identity or template.");
        Console.WriteLine("PASS named network conditional update and adopted Service retirement retain Deployment template");

        async Task<string> Execute(InternalActionContext context, string role, IInternalActionHandler handler)
        {
            var action = handler.Prepare(context);
            var result = await handler.ExecuteAsync(context, action, token);
            if (result.Outcome != InternalActionOutcome.Confirmed || result.Receipt is null || !handler.ValidateReceipt(context, action, result.Receipt, false))
                throw new InvalidDataException("Named acquisition failed.");
            receipts.Add(role, result.Receipt);
            var confirmation = handler.ObjectConfirmation(context, action, result.Receipt) ?? throw new InvalidDataException("Named object confirmation missing.");
            objects.Add(new(managed, confirmation.Role, confirmation.Contract, confirmation.Format, confirmation.Payload, 1, context.Key.OperationId.Value));
            return action;
        }
    }

    internal static (EffectiveWorkload Workload, DurablePlanningInputs Inputs, PlacementDeclaration Placement) Target(
        string scope, JsonObject? named = null, DurablePlanningInputs? previous = null, Action<JsonNode>? configure = null)
    {
        var envelope = JsonNode.Parse("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"fixture"},
             "spec":{"components":{"api":{"workloads":{"main":{"providerRef":"kubernetes.primary","type":"kubernetes.workload/v1alpha1","properties":{
               "nameOverride":"adoption-preview","image":{"reference":"registry.k8s.io/pause:3.10"},"ports":{"web":{"containerPort":8080}},
               "routes":[{"hostLabel":"adoption","path":"/","pathType":"Prefix","port":"web"}]
             }}}}}}}}
            """u8)!;
        if (named is not null) envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"] = named.DeepClone();
        configure?.Invoke(envelope);
        var candidate = ManifestCandidatePipeline.Prepare(Encoding.UTF8.GetBytes(envelope.ToJsonString()), new([], [KubernetesContract.Definition], [], []));
        var declaration = (candidate as ManifestCandidateResult.Valid)?.Candidate.Declaration ?? throw new InvalidDataException("Adoption fixture declaration invalid.");
        var environment = previous?.Environment ?? EnvironmentRecordId.New();
        var provider = previous?.Providers.Entries.Values.Single().Instance ?? ProviderInstanceId.New();
        var configuration = ProviderConfigurationRevisionNumber.Create(1);
        var alias = ProviderAlias.Create("kubernetes.primary");
        var implementation = ProviderImplementationId.Create(KubernetesProviderConfigurationCodec.Implementation);
        var subject = new ProviderInput.Workload(ManifestLocalId.Create("api"), ManifestLocalId.Create("main"));

        var placementDeclaration = new KubernetesPlacementCodec().Decode(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["apiVersion"] = "haby.dev/v1alpha1",
            ["kind"] = "KubernetesPlacement",
            ["metadata"] = new JsonObject { ["name"] = "standard", ["revision"] = 1 },
            ["spec"] = configure is not null ? new JsonObject
            {
                ["namespace"] = scope,
                ["runtimeConfiguration"] = JsonNode.Parse("""{"endpoint":"https://configuration.example/","tls":{"mode":"system"}}"""u8)
            } : new JsonObject
            {
                ["namespace"] = scope,
                ["service"] = new JsonObject { ["enabled"] = named is null },
                ["headlessService"] = new JsonObject { ["enabled"] = named is null },
                ["ingress"] = new JsonObject { ["enabled"] = true, ["domain"] = "example.test", ["className"] = "fixture" }
            }
        }.ToJsonString()));
        var placement = KubernetesPlacementCodec.ToTyped(placementDeclaration);
        var exact = previous?.Providers.Entries.Values.Single() ?? new ExactProviderResolution(subject, environment, alias, provider, configuration, implementation,
            Placement: InternalPlacementInput.Encode(Guid.NewGuid(), placementDeclaration));
        var resolved = new ExactProviderResolutionSet(declaration, environment, [exact]);
        var workload = KubernetesWorkloadPlanner.Resolve(declaration, ApplicationVersion.Create("1"), resolved,
            new([new(environment, alias, provider, configuration, implementation, placement)], [new(new(environment, alias), placement.Reference)])).Single();
        var revision = ManifestRevisionRef.Create(previous?.Revision.ApplicationRecordId ?? ApplicationRecordId.New(), ManifestRevisionNumber.Create(previous is null ? 1 : 2));
        var scopes = ConfigurationPlanningSnapshot.Targets(declaration).Select(t => new ConfigurationPlanningScope(t, null, new(t, [])));
        var snapshot = ConfigurationPlanningSnapshot.Prepare(revision, declaration, scopes, []).Snapshot
            ?? throw new InvalidDataException("Fixture configuration unavailable.");
        return (workload, new(environment, EnvironmentId.Create("test"), revision, resolved) { Configuration = snapshot }, placementDeclaration);
    }
}
