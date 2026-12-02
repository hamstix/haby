using System.Text.Json;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes.Contracts;
using k8s;
using k8s.Models;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class AdoptionPlanningTests
{
    private static EffectiveWorkload Target(bool direct) => PreparationTests.Resolve(
        """
        {"image":{"reference":"registry.example/app:v1"},"nameOverride":"installed-api",
         "ports":{"web":{"containerPort":8080}},
         "routes":[{"hostLabel":"orders","path":"/","port":"web","pathType":"Prefix"}],
         "configuration":{"documents":["settings"]}}
        """,
        """
        {"namespace":"test","service":{"enabled":true},"headlessService":{"enabled":true},
         "ingress":{"enabled":true,"domain":"example.test","className":"private","tlsSecret":"existing-tls"},
         "runtimeConfiguration":{"endpoint":"https://runtime.example.test/","tls":{"mode":"system"}}}
        """) with
    { ImageReference = direct ? "registry.example/app:v2" : "registry.example/app:v1" };

    private static WorkloadAdoptionMember Request(EffectiveWorkload workload) => new(workload.Input.Component.Value, workload.Input.Id.Value,
        Guid.Parse(workload.Provider.Instance.ToString()), workload.Provider.Configuration.Value, "test",
        [new("deployment", AdoptionObjectAction.Adopt), new("service", AdoptionObjectAction.Adopt), new("ingress", AdoptionObjectAction.Adopt),
         new("service-account", AdoptionObjectAction.Create), new("headless", AdoptionObjectAction.Create)]);

    private static V1Deployment Deployment() => KubernetesJson.Deserialize<V1Deployment>("""
        {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"installed-api","namespace":"test","uid":"original-deployment","resourceVersion":"1"},
         "spec":{"selector":{"matchLabels":{"app":"installed"}},"template":{"metadata":{"labels":{"app":"installed","injected":"keep"}},
         "spec":{"containers":[{"name":"app","image":"registry.example/app:v1","ports":[{"name":"web","containerPort":8080}],
            "env":[{"name":"EXISTING","value":"synthetic-private-value"}]},{"name":"injected","image":"registry.example/sidecar:v1"}]}}}}
        """);

    private static V1Service Service() => KubernetesJson.Deserialize<V1Service>("""
        {"apiVersion":"v1","kind":"Service","metadata":{"name":"installed-api","namespace":"test","uid":"original-service"},
         "spec":{"clusterIP":"10.43.1.5","clusterIPs":["10.43.1.5"],"ipFamilies":["IPv4"],"ipFamilyPolicy":"SingleStack",
         "selector":{"app":"installed"},"ports":[{"name":"web","port":80,"targetPort":"web"}]}}
        """);

    private static V1Ingress Ingress() => KubernetesJson.Deserialize<V1Ingress>("""
        {"apiVersion":"networking.k8s.io/v1","kind":"Ingress","metadata":{"name":"installed-api","namespace":"test","uid":"original-ingress"},
         "spec":{"ingressClassName":"private","tls":[{"hosts":["orders.example.test"],"secretName":"existing-tls"}],
          "rules":[{"host":"orders.example.test","http":{"paths":[{"path":"/","pathType":"Prefix","backend":{"service":{"name":"installed-api","port":{"number":80}}}}]}}]}}
        """);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Adoption_projects_exact_original_inventory_and_distinguishes_configuration_sources(bool direct)
    {
        var target = Target(direct);
        var source = direct ? AdoptionConfigurationSource.HabyDelivery : AdoptionConfigurationSource.PreviousSource;
        var request = Request(target);
        var deployment = Deployment();
        var proof = KubernetesAdoptionPlanning.Project(target, source, request, deployment, Service(), Ingress(), false, false);
        var encoded = JsonSerializer.Serialize(proof, AdoptionProofJson.Default.KubernetesAdoptionProof);
        Assert.Equal("original-deployment", proof.Objects.Single(x => x.Role == "deployment").Uid);
        Assert.Equal("original-service", proof.Objects.Single(x => x.Role == "service").Uid);
        Assert.Equal("original-ingress", proof.Objects.Single(x => x.Role == "ingress").Uid);
        Assert.Equal("installed-api-runtime", proof.Objects.Single(x => x.Role == "service-account").Name);
        Assert.Equal("installed-api-headless", proof.Objects.Single(x => x.Role == "headless").Name);
        Assert.Equal("10.43.1.5", Assert.Single(proof.Service.Addresses));
        Assert.Equal("web", Assert.Single(proof.Routes).Port);
        Assert.Equal(proof.Baseline.Selector, proof.Target.Selector);
        Assert.True(proof.PodTemplateRollout);
        Assert.True(proof.HeadlessSelectsExistingPods);
        Assert.Equal(direct, proof.Changes.Contains("configuration-bootstrap"));
        Assert.Equal(direct, proof.Changes.Contains("image"));
        var sameAccount = Deployment();
        sameAccount.Spec.Template.Spec.ServiceAccountName = "installed-api-runtime";
        var unchangedPod = KubernetesAdoptionPlanning.Project(target, source, request, sameAccount, Service(), Ingress(), false, false);
        Assert.Equal(direct, unchangedPod.PodTemplateRollout);
        Assert.Equal(encoded, JsonSerializer.Serialize(JsonSerializer.Deserialize(encoded, AdoptionProofJson.Default.KubernetesAdoptionProof), AdoptionProofJson.Default.KubernetesAdoptionProof));
        Assert.DoesNotContain("synthetic-private-value", encoded, StringComparison.Ordinal);
        Assert.DoesNotContain("resourceVersion", encoded, StringComparison.Ordinal);
        deployment.Metadata.ResourceVersion = "20";
        deployment.Metadata.Annotations = new Dictionary<string, string> { ["external"] = "new-value" };
        Assert.Equal(encoded, JsonSerializer.Serialize(KubernetesAdoptionPlanning.Project(target, source, request, deployment, Service(), Ingress(), false, false),
            AdoptionProofJson.Default.KubernetesAdoptionProof));
        deployment.Metadata.Uid = "replacement";
        Assert.NotEqual(encoded, JsonSerializer.Serialize(KubernetesAdoptionPlanning.Project(target, source, request, deployment, Service(), Ingress(), false, false),
            AdoptionProofJson.Default.KubernetesAdoptionProof));
    }

    [Fact]
    public void Adoption_refuses_scope_inventory_foreign_identity_occupied_or_missing_objects()
    {
        var target = Target(false);
        var request = Request(target);
        var source = AdoptionConfigurationSource.PreviousSource;
        var deployment = Deployment();
        var service = Service();
        var ingress = Ingress();
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, source, request with { Provider = Guid.NewGuid() }, deployment, service, ingress, false, false));
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, source, request with { Scope = "foreign" }, deployment, service, ingress, false, false));
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, source, request with { Objects = request.Objects[..^1] }, deployment, service, ingress, false, false));
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, source, request, deployment, service, ingress, true, false));
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, source, request, deployment, service, ingress, false, true));
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, source, request, deployment, service, null, false, false));
        deployment.Metadata.Labels = new Dictionary<string, string> { [DeploymentIntents.OwnerKey] = "foreign" };
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, source, request, deployment, service, ingress, false, false));
        deployment.Metadata.Labels.Clear();
        deployment.Metadata.Name = "other";
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, source, request, deployment, service, ingress, false, false));
        deployment.Metadata.Name = "installed-api";
        service.Spec.Selector["app"] = "foreign";
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, source, request, deployment, service, ingress, false, false));
    }
    [Fact]
    public void Adoption_direct_delivery_requires_unoccupied_bootstrap_paths_and_explicit_environment()
    {
        var target = Target(true);
        var request = Request(target);
        void Refused(Action<V1PodSpec> mutate)
        {
            var deployment = Deployment();
            mutate(deployment.Spec.Template.Spec);
            Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, AdoptionConfigurationSource.HabyDelivery,
                request, deployment, Service(), Ingress(), false, false));
        }

        Refused(pod => pod.Containers[0].VolumeMounts = [new() { MountPath = "/", Name = "foreign" }]);
        Refused(pod => pod.Containers[0].VolumeMounts = [new() { MountPath = "/var/run/haby/", Name = "foreign" }]);
        Refused(pod => pod.Containers[0].EnvFrom = [new() { ConfigMapRef = new() { Name = "external" } }]);
        Refused(pod => pod.InitContainers = [new() { Name = "init", VolumeMounts = [new() { MountPath = "/elsewhere", Name = "haby-runtime-token" }] }]);
        Refused(pod => pod.InitContainers = [new() { Name = "init", Env = [new() { Name = "HABY_RUNTIME_BOOTSTRAP" }] }]);
    }
    [Fact]
    public void Adoption_takeover_patch_uses_live_preconditions_and_metadata_only()
    {
        var ownership = new AdoptionOwnership(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        var metadata = Deployment().Metadata;
        metadata.Labels = new Dictionary<string, string> { ["app"] = "external" };
        metadata.Annotations = new Dictionary<string, string> { ["custom"] = "preserved" };
        metadata.ResourceVersion = "17";
        var patch = KubernetesAdoptionOwnership.Takeover(metadata, "test", "installed-api", "original-deployment", ownership);
        Assert.Equal("/metadata/uid", (string?)patch[0]!["path"]);
        Assert.Equal("original-deployment", (string?)patch[0]!["value"]);
        Assert.Equal("/metadata/resourceVersion", (string?)patch[1]!["path"]);
        Assert.Equal("17", (string?)patch[1]!["value"]);
        Assert.All(patch, item => Assert.StartsWith("/metadata/", (string?)item!["path"]));
        Assert.DoesNotContain(patch, item => ((string?)item!["path"]) is "/metadata/labels" or "/metadata/annotations");
        Assert.Equal(6, patch.Count);
        Assert.Equal("external", metadata.Labels["app"]);
        Assert.Equal("preserved", metadata.Annotations["custom"]);
        Assert.False(KubernetesAdoptionOwnership.Confirmed(metadata, "test", "installed-api", "original-deployment", ownership));

        metadata.Labels.Add(DeploymentIntents.OwnerKey, ownership.Owner.ToString("N"));
        metadata.Labels.Add(DeploymentIntents.ManagedKey, ownership.Managed.ToString("N"));
        metadata.Annotations.Add(DeploymentIntents.OperationKey, ownership.Operation.ToString("N"));
        metadata.Annotations.Add(DeploymentIntents.GenerationKey, "1");
        Assert.True(KubernetesAdoptionOwnership.Confirmed(metadata, "test", "installed-api", "original-deployment", ownership));
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionOwnership.Takeover(metadata, "test", "installed-api", "original-deployment", ownership));
        Assert.False(KubernetesAdoptionOwnership.Confirmed(metadata, "test", "installed-api", "original-deployment", ownership with { Operation = Guid.NewGuid() }));

        metadata.Uid = "replacement";
        Assert.False(KubernetesAdoptionOwnership.Confirmed(metadata, "test", "installed-api", "original-deployment", ownership));
    }
    [Fact]
    public void Adoption_direct_target_appends_bootstrap_and_leaves_existing_entries() =>
        AssertDeliveryPatch(successor: false);

    [Fact]
    public void Adopted_previous_source_successor_appends_bootstrap_without_reassigning_the_account() =>
        AssertDeliveryPatch(successor: true);

    [Fact]
    public async Task Adopted_successor_refuses_retained_service_drift_in_dispatch_recovery_and_readiness()
    {
        const string placementSpec = """
            {"namespace":"test","service":{"enabled":true},
             "runtimeConfiguration":{"endpoint":"https://runtime.example.test/","tls":{"mode":"system"}}}
            """;
        var old = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/app:v1"},"nameOverride":"installed-api",
             "ports":{"web":{"containerPort":8080}}}
            """, placementSpec, out var manifest);
        var member = Request(old) with
        {
            Objects = [new("deployment", AdoptionObjectAction.Adopt), new("service", AdoptionObjectAction.Adopt),
                new("service-account", AdoptionObjectAction.Create)]
        };
        var raw = Deployment();
        var service = Service();
        var proof = KubernetesAdoptionPlanning.Project(old, AdoptionConfigurationSource.PreviousSource,
            member, raw, service, null, false, false);
        var plannedPlacement = new KubernetesPlacementCodec().Decode(System.Text.Encoding.UTF8.GetBytes("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"KubernetesPlacement","metadata":{"name":"standard","revision":1},"spec":
            """ + placementSpec + "}"));
        var provider = old.Provider with { Placement = InternalPlacementInput.Encode(Guid.NewGuid(), plannedPlacement) };
        var revision = ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1));
        var scopes = ConfigurationPlanningSnapshot.Targets(manifest).Select(t => new ConfigurationPlanningScope(t, null, new(t, [])));
        var inputs = new DurablePlanningInputs(provider.Environment, EnvironmentId.Create("test"), revision, new(manifest, provider.Environment, [provider]))
        {
            Configuration = ConfigurationPlanningSnapshot.Prepare(revision, manifest, scopes, []).Snapshot,
            Acquisitions = new([], new(AdoptionConfigurationSource.PreviousSource, [member]))
        };
        var key = new DurableOperationKey(ApplicationDeploymentId.New(), DeploymentGeneration.Create(1), OperationId.Create("adoption"));
        var owner = Guid.Parse(key.DeploymentId.ToString());
        var managed = Guid.NewGuid();
        var marker = Guid.NewGuid();
        var ownership = new AdoptionOwnership(owner, managed, 1, marker);
        var serviceReceipt = new AdoptionTakeoverReceipt(new(1, "service", proof, ownership), service.Metadata.Uid, ConfirmationSource.Response);
        var previous = new InternalActionContext(key, inputs, old.Input, provider, null!, "1.0.0", marker, managed,
            plannedPlacement, Adoption: new(KubernetesAdoptionPlanning.Format,
                JsonSerializer.Serialize(proof, AdoptionProofJson.Default.KubernetesAdoptionProof)),
            AdoptionReceipts: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["service"] = JsonSerializer.Serialize(serviceReceipt, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)
            });
        _ = InternalAdoptionTakeoverAction.Proof(previous);
        var context = previous with { Update = new(previous, new("fixture", "{}"), "", "") };
        var verify = new InternalDeploymentAction(null!, update: true).VerifyAdoption(context);
        Assert.NotNull(verify);
        var prior = DeploymentIntents.ProjectionFor(old) with { AdoptedSelector = proof.Target.Selector, AdoptedAccount = proof.Target.Account };
        var runtime = ConfiguredDeploymentTests.Intent().Target.Runtime! with { ServiceAccount = proof.Target.Account };
        var target = prior with { Image = "registry.example/app:v2", Runtime = runtime };
        var intent = new DeploymentIntent(4, proof.Provider, proof.Component, proof.Workload, proof.Placement, proof.PlacementRevision,
            proof.Namespace, raw.Metadata.Name, owner, managed, 2, Guid.NewGuid(), target, raw.Metadata.Uid, prior, ActivatesAdoptedDelivery: true);
        raw.Spec.Template.Spec.ServiceAccountName = proof.Target.Account;
        raw.Metadata.Labels = new Dictionary<string, string> { [DeploymentIntents.OwnerKey] = owner.ToString("N"), [DeploymentIntents.ManagedKey] = managed.ToString("N") };
        var receipt = new DeploymentReceipt(4, intent.Binding, intent.Namespace, intent.Name, intent.Owner, intent.ManagedWorkload,
            intent.TargetGeneration, intent.Operation, raw.Metadata.Uid, 2, target, ConfirmationSource.Response);
        foreach (var replaced in new[] { false, true })
        {
            var changed = Service();
            changed.Metadata.Uid = replaced ? "replacement" : service.Metadata.Uid;
            changed.Metadata.Labels = raw.Metadata.Labels;
            changed.Metadata.Annotations = new Dictionary<string, string>
            {
                [DeploymentIntents.OperationKey] = marker.ToString("N"),
                [DeploymentIntents.GenerationKey] = "1"
            };
            if (!replaced) changed.Spec.Ports[0].Port++;
            var methods = new List<string>();
            var services = 0;
            var kernel = new DeploymentKernel(intent.Binding, _ => ValueTask.FromResult(new KernelClient(
                new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" },
                    new KernelTests.FakeApi((request, _) =>
                    {
                        methods.Add(request.Method.Method);
                        if (!request.RequestUri!.AbsolutePath.Contains("/services/", StringComparison.Ordinal))
                            return KernelTests.Reply(200, DeploymentObjects.Read(raw));
                        services++;
                        return KernelTests.Reply(200, JsonNode.Parse(KubernetesJson.Serialize(changed))!.AsObject());
                    })))));
            var executed = await kernel.ExecuteAsync(intent, verify, default);
            Assert.Equal(0, executed.WriteDispatches);
            Assert.Null(executed.Receipt);
            var observed = await kernel.ObserveAsync(intent, verify, default);
            Assert.Null(observed.Receipt);
            var readiness = await kernel.ReadinessAsync(intent, receipt, default, verifyAdoption: verify);
            Assert.Equal(3, services);
            Assert.Equal(new[] { "GET", "GET", "GET", "GET", "GET" }, methods);
            using var dependencyOnly = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" },
                new KernelTests.FakeApi((_, _) => KernelTests.Reply(200, JsonNode.Parse(KubernetesJson.Serialize(changed))!.AsObject())));
            var refusal = await Assert.ThrowsAsync<InvalidDataException>(() => verify!(dependencyOnly, default));
            Assert.Equal(replaced ? "Adopted object drift." : "Service adoption baseline changed.", refusal.Message);
            Assert.Equal(RolloutOutcome.Conflict, readiness.Outcome);
        }
    }

    private static void AssertDeliveryPatch(bool successor)
    {
        var workload = Target(true);
        var deployment = Deployment();
        var proof = KubernetesAdoptionPlanning.Project(workload, AdoptionConfigurationSource.HabyDelivery,
            Request(workload), deployment, Service(), Ingress(), false, false);
        var projection = DeploymentIntents.ProjectionFor(workload);
        var configured = ConfiguredDeploymentTests.Intent();
        var runtime = configured.Target.Runtime! with { ServiceAccount = proof.Target.Account };
        var baseline = projection with
        {
            Image = proof.Baseline.Image,
            AdoptedSelector = proof.Baseline.Selector,
            AdoptedAccount = proof.Baseline.Account
        };
        if (successor)
        {
            deployment.Spec.Template.Spec.ServiceAccountName = proof.Target.Account;
            baseline = baseline with { AdoptedAccount = proof.Target.Account };
        }
        var target = projection with { AdoptedSelector = proof.Target.Selector, AdoptedAccount = proof.Target.Account, Runtime = runtime };
        var intent = configured with
        {
            Namespace = proof.Namespace,
            Name = deployment.Metadata.Name,
            TargetGeneration = successor ? 2 : 1,
            ExpectedUid = deployment.Metadata.Uid,
            LastConfirmed = baseline,
            Target = target,
            TakeoverOperation = successor ? null : Guid.NewGuid(),
            ActivatesAdoptedDelivery = successor
        };
        Assert.Equal(DeploymentIntents.Encode(intent), DeploymentIntents.Encode(DeploymentIntents.Decode(DeploymentIntents.Encode(intent))));
        if (successor)
        {
            Assert.Throws<WorkloadContractException>(() => DeploymentIntents.Encode(intent with { ActivatesAdoptedDelivery = false }));
            Assert.Throws<WorkloadContractException>(() => DeploymentIntents.Encode(intent with { TargetGeneration = 3 }));
            Assert.Throws<WorkloadContractException>(() => DeploymentIntents.Encode(intent with { TakeoverOperation = Guid.NewGuid() }));
            Assert.Throws<WorkloadContractException>(() => DeploymentIntents.Encode(intent with { Target = target with { Image = baseline.Image } }));
            Assert.Throws<WorkloadContractException>(() => DeploymentIntents.Encode(intent with { Target = target with { Replicas = baseline.Replicas + 1 } }));
            var occupied = DeploymentObjects.Read(deployment);
            occupied["spec"]!["template"]!["spec"]!["containers"]![0]!["envFrom"] = new JsonArray();
            Assert.Throws<InvalidDataException>(() => DeploymentObjects.Patch(occupied, intent));
        }
        var patch = DeploymentObjects.Patch(DeploymentObjects.Read(deployment), intent);
        var paths = patch.Select(x => (string?)x!["path"]).ToArray();
        Assert.Contains("/spec/template/spec/containers/0/env/-", paths);
        Assert.Contains("/spec/template/spec/containers/0/volumeMounts", paths);
        Assert.Contains("/spec/template/spec/volumes", paths);
        if (successor)
            Assert.DoesNotContain("/spec/template/spec/serviceAccountName", paths);
        else
            Assert.Contains("/spec/template/spec/serviceAccountName", paths);
        Assert.Contains("/spec/template/spec/automountServiceAccountToken", paths);
        Assert.Contains("/spec/template/spec/containers/0/image", paths);
        Assert.DoesNotContain("/spec/template/spec/containers/0/env", paths);
        Assert.DoesNotContain("/spec/template/spec/containers", paths);
        Assert.DoesNotContain("/spec/selector", paths);
        Assert.DoesNotContain("synthetic-private-value", patch.ToJsonString(), StringComparison.Ordinal);
    }
}
