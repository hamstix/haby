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
    private const string TargetProperties = """
        {"image":{"reference":"registry.example/app:v1"},"nameOverride":"installed-api",
         "ports":{"web":{"containerPort":8080}},
         "routes":[{"hostLabel":"orders","path":"/","port":"web","pathType":"Prefix"}],
         "configuration":{"documents":["settings"]}}
        """;
    private const string PlacementProperties = """
        {"namespace":"test","service":{"enabled":true},"headlessService":{"enabled":true},
         "ingress":{"enabled":true,"domain":"example.test","className":"private","tlsSecret":"existing-tls"},
         "runtimeConfiguration":{"endpoint":"https://runtime.example.test/","tls":{"mode":"system"}}}
        """;

    private static EffectiveWorkload Target(bool direct) => PreparationTests.Resolve(TargetProperties, PlacementProperties) with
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

    [Fact]
    public async Task Adopt_or_create_derives_exact_named_objects_without_an_operator_roster()
    {
        var target = Target(true);
        var api = new KernelTests.FakeApi((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            JsonObject? body =
                path.EndsWith("/deployments/installed-api", StringComparison.Ordinal) ? DeploymentObjects.Read(Deployment()) :
                path.EndsWith("/services/installed-api", StringComparison.Ordinal) ? JsonNode.Parse(KubernetesJson.Serialize(Service()))!.AsObject() :
                path.EndsWith("/ingresses/installed-api", StringComparison.Ordinal) ? JsonNode.Parse(KubernetesJson.Serialize(Ingress()))!.AsObject() : null;
            return body is null ? KernelTests.Reply(404) : KernelTests.Reply(200, body);
        });
        using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
        var observed = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, target, WorkloadAcquisitionMode.AdoptOrCreate, default);

        Assert.Equal(target.Provider.Instance.ToString(), observed.Member.Provider.ToString());
        Assert.Equal("test", observed.Member.Scope);
        Assert.Equal(new[]
        {
            new AdoptionObjectIntent("deployment", AdoptionObjectAction.Adopt),
            new AdoptionObjectIntent("service", AdoptionObjectAction.Adopt),
            new AdoptionObjectIntent("headless", AdoptionObjectAction.Create),
            new AdoptionObjectIntent("ingress", AdoptionObjectAction.Adopt),
            new AdoptionObjectIntent("service-account", AdoptionObjectAction.Create)
        }, observed.Member.Objects);
        var proof = KubernetesAdoptionObjects.Decode(observed.Proof);
        Assert.Equal("original-deployment", proof.Objects.Single(x => x.Role == "deployment").Uid);
        Assert.Equal("installed-api-runtime", proof.Objects.Single(x => x.Role == "service-account").Name);
        Assert.DoesNotContain("synthetic-private-value", observed.Proof.Json, StringComparison.Ordinal);
        Assert.Equal(Enumerable.Repeat("GET", 5), api.Methods);
    }

    [Fact]
    public async Task Service_less_adoption_reads_only_deployment_and_leaves_existing_configuration_source()
    {
        var target = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/app:v2"},"nameOverride":"installed-api",
             "ports":{"web":{"containerPort":8080}}}
            """, """{"namespace":"test"}""");
        var api = new KernelTests.FakeApi((_, _) => KernelTests.Reply(200, DeploymentObjects.Read(Deployment())));
        using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
        var observed = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, target, WorkloadAcquisitionMode.AdoptOrCreate, default);

        Assert.Equal(new AdoptionObjectIntent("deployment", AdoptionObjectAction.Adopt), Assert.Single(observed.Member.Objects));
        var proof = KubernetesAdoptionObjects.Decode(observed.Proof);
        Assert.Empty(proof.Documents);
        Assert.Equal(Assert.IsType<AdoptionDeployment>(proof.Baseline).Account, proof.Target.Account);
        Assert.DoesNotContain("configuration-bootstrap", proof.Changes);
        Assert.Equal(new[] { "GET" }, api.Methods);
    }

    [Theory]
    [InlineData(WorkloadAcquisitionMode.Create)]
    [InlineData(WorkloadAcquisitionMode.AdoptOrCreate)]
    public async Task Missing_service_less_workload_freezes_create_under_either_policy(WorkloadAcquisitionMode mode)
    {
        var target = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/app:v2"},"nameOverride":"installed-api"}
            """, """{"namespace":"test"}""");
        var api = new KernelTests.FakeApi((_, _) => KernelTests.Reply(404));
        using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
        var observed = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, target, mode, default);

        Assert.Equal(new AdoptionObjectIntent("deployment", AdoptionObjectAction.Create), Assert.Single(observed.Member.Objects));
        var proof = KubernetesAdoptionObjects.Decode(observed.Proof);
        Assert.Null(proof.Baseline);
        Assert.Null(Assert.Single(proof.Objects).Uid);
        Assert.Equal("registry.example/app:v2", proof.Target.Image);
        Assert.Equal(new[] { "GET" }, api.Methods);
    }

    [Fact]
    public void Object_action_is_frozen_from_presence_and_exact_owned_identity()
    {
        var target = Target(true);
        var name = target.Objects.Single(x => x.Kind == "Deployment");
        var account = target.Objects.Single(x => x.Kind == "ServiceAccount");
        var unmanaged = Deployment().Metadata;
        Assert.Equal(AdoptionObjectAction.Create,
            KubernetesAdoptionPlanning.SelectAction(WorkloadAcquisitionMode.AdoptOrCreate, account, null, null));
        Assert.Equal(AdoptionObjectAction.Adopt,
            KubernetesAdoptionPlanning.SelectAction(WorkloadAcquisitionMode.AdoptOrCreate, name, unmanaged, null));
        Assert.Throws<InvalidDataException>(() =>
            KubernetesAdoptionPlanning.SelectAction(WorkloadAcquisitionMode.Create, name, unmanaged, null));
        Assert.Throws<InvalidDataException>(() =>
            KubernetesAdoptionPlanning.SelectAction(WorkloadAcquisitionMode.AdoptOrCreate, account,
                new V1ObjectMeta { Name = account.Name, NamespaceProperty = account.Namespace, Uid = "foreign-account" }, null));

        var ownership = new AdoptionOwnership(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        var owned = Deployment().Metadata;
        owned.Labels = new Dictionary<string, string>
        {
            [DeploymentIntents.OwnerKey] = ownership.Owner.ToString("N"),
            [DeploymentIntents.ManagedKey] = ownership.Managed.ToString("N")
        };
        owned.Annotations = new Dictionary<string, string>
        {
            [DeploymentIntents.GenerationKey] = "1",
            [DeploymentIntents.OperationKey] = ownership.Operation.ToString("N")
        };
        var baseline = (owned.Uid, ownership);
        Assert.Equal(AdoptionObjectAction.Update,
            KubernetesAdoptionPlanning.SelectAction(WorkloadAcquisitionMode.Create, name, owned, baseline));
        Assert.Throws<InvalidDataException>(() =>
            KubernetesAdoptionPlanning.SelectAction(WorkloadAcquisitionMode.AdoptOrCreate, name, owned, null));
        Assert.Throws<InvalidDataException>(() =>
            KubernetesAdoptionPlanning.SelectAction(WorkloadAcquisitionMode.AdoptOrCreate, name, null, baseline));
        owned.Uid = "replacement";
        Assert.Throws<InvalidDataException>(() =>
            KubernetesAdoptionPlanning.SelectAction(WorkloadAcquisitionMode.AdoptOrCreate, name, owned, baseline));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Adoption_projects_exact_inventory_and_document_delivery(bool direct)
    {
        var target = Target(direct);
        var request = Request(target);
        var deployment = Deployment();
        var proof = KubernetesAdoptionPlanning.Project(target, request, deployment, Service(), Ingress(), false, null);
        var encoded = JsonSerializer.Serialize(proof, AdoptionProofJson.Default.KubernetesAdoptionProof);
        Assert.Equal("original-deployment", proof.Objects.Single(x => x.Role == "deployment").Uid);
        Assert.Equal("original-service", proof.Objects.Single(x => x.Role == "service").Uid);
        Assert.Equal("original-ingress", proof.Objects.Single(x => x.Role == "ingress").Uid);
        Assert.Equal("installed-api-runtime", proof.Objects.Single(x => x.Role == "service-account").Name);
        Assert.Equal("installed-api-headless", proof.Objects.Single(x => x.Role == "headless").Name);
        Assert.Equal("10.43.1.5", Assert.Single(Assert.IsType<AdoptionService>(proof.Service).Addresses));
        Assert.Equal("web", Assert.Single(proof.Routes).Port);
        Assert.Equal(Assert.IsType<AdoptionDeployment>(proof.Baseline).Selector, proof.Target.Selector);
        Assert.True(proof.PodTemplateRollout);
        Assert.True(proof.HeadlessSelectsExistingPods);
        Assert.Contains("configuration-bootstrap", proof.Changes);
        Assert.Equal(direct, proof.Changes.Contains("image"));
        var sameAccount = Deployment();
        sameAccount.Spec.Template.Spec.ServiceAccountName = "installed-api-runtime";
        var unchangedPod = KubernetesAdoptionPlanning.Project(target, request, sameAccount, Service(), Ingress(), false, null);
        Assert.True(unchangedPod.PodTemplateRollout);
        Assert.Equal(encoded, JsonSerializer.Serialize(JsonSerializer.Deserialize(encoded, AdoptionProofJson.Default.KubernetesAdoptionProof), AdoptionProofJson.Default.KubernetesAdoptionProof));
        Assert.DoesNotContain("synthetic-private-value", encoded, StringComparison.Ordinal);
        Assert.DoesNotContain("resourceVersion", encoded, StringComparison.Ordinal);
        deployment.Metadata.ResourceVersion = "20";
        deployment.Metadata.Annotations = new Dictionary<string, string> { ["external"] = "new-value" };
        Assert.Equal(encoded, JsonSerializer.Serialize(KubernetesAdoptionPlanning.Project(target, request, deployment, Service(), Ingress(), false, null),
            AdoptionProofJson.Default.KubernetesAdoptionProof));
        deployment.Metadata.Uid = "replacement";
        Assert.NotEqual(encoded, JsonSerializer.Serialize(KubernetesAdoptionPlanning.Project(target, request, deployment, Service(), Ingress(), false, null),
            AdoptionProofJson.Default.KubernetesAdoptionProof));
    }

    [Fact]
    public void Adoption_refuses_scope_inventory_foreign_identity_occupied_or_missing_objects()
    {
        var target = Target(false);
        var request = Request(target);
        var deployment = Deployment();
        var service = Service();
        var ingress = Ingress();
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, request with { Provider = Guid.NewGuid() }, deployment, service, ingress, false, null));
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, request with { Scope = "foreign" }, deployment, service, ingress, false, null));
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, request with { Objects = request.Objects[..^1] }, deployment, service, ingress, false, null));
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, request, deployment, service, ingress, true, null));
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, request, deployment, service, ingress, false, Service()));
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, request, deployment, service, null, false, null));
        deployment.Metadata.Labels = new Dictionary<string, string> { [DeploymentIntents.OwnerKey] = "foreign" };
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, request, deployment, service, ingress, false, null));
        deployment.Metadata.Labels.Clear();
        deployment.Metadata.Name = "other";
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, request, deployment, service, ingress, false, null));
        deployment.Metadata.Name = "installed-api";
        service.Spec.Selector["app"] = "foreign";
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target, request, deployment, service, ingress, false, null));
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
            Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.Project(target,
                request, deployment, Service(), Ingress(), false, null));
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
        AssertDeliveryPatch();

    [Fact]
    public void Frozen_Service_identity_and_network_shape_are_independently_required()
    {
        var workload = Target(true);
        var original = Service();
        var proof = KubernetesAdoptionPlanning.Project(workload,
            Request(workload), Deployment(), original, Ingress(), false, null);
        var target = proof.Objects.Single(obj => obj.Role == "service");
        var ownership = new AdoptionOwnership(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        var receipt = new AdoptionTakeoverReceipt(new(1, "service", proof, ownership), original.Metadata.Uid, ConfirmationSource.Response);
        var encoded = JsonSerializer.Serialize(receipt, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
        original.Metadata.Labels = new Dictionary<string, string>
        {
            [DeploymentIntents.OwnerKey] = ownership.Owner.ToString("N"),
            [DeploymentIntents.ManagedKey] = ownership.Managed.ToString("N")
        };
        original.Metadata.Annotations = new Dictionary<string, string>
        {
            [DeploymentIntents.OperationKey] = ownership.Operation.ToString("N"),
            [DeploymentIntents.GenerationKey] = "1"
        };

        KubernetesAdoptionObjects.RequireTakeover(original.Metadata, target, "test", encoded);
        KubernetesAdoptionObjects.ServiceBaseline(original, workload, proof, target, ownership);
        original.Spec.Ports[0].Port++;
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionObjects.ServiceBaseline(original, workload, proof, target, ownership));
        original.Metadata.Uid = "replacement";
        Assert.Throws<InvalidDataException>(() => KubernetesAdoptionObjects.RequireTakeover(original.Metadata, target, "test", encoded));
    }

    [Fact]
    public async Task Created_dependency_confirms_exact_attempt_and_network_without_retrying_the_write()
    {
        var workload = PreparationTests.Resolve(TargetProperties, PlacementProperties, out var manifest);
        var placement = new KubernetesPlacementCodec().Decode(System.Text.Encoding.UTF8.GetBytes("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"KubernetesPlacement","metadata":{"name":"standard","revision":1},"spec":
            """ + PlacementProperties + "}"));
        var member = Request(workload) with
        {
            Objects = Request(workload).Objects.Select(item => item.Role is "service" or "ingress"
                ? item with { Action = AdoptionObjectAction.Create } : item).ToArray()
        };
        var proof = KubernetesAdoptionPlanning.Project(workload, member, Deployment(), null, null, false, null);
        var provider = workload.Provider with { Placement = InternalPlacementInput.Encode(Guid.NewGuid(), placement) };
        var revision = ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1));
        var scopes = ConfigurationPlanningSnapshot.Targets(manifest).Select(target => new ConfigurationPlanningScope(target, null, new(target, [])));
        var inputs = new DurablePlanningInputs(provider.Environment, EnvironmentId.Create("test"), revision,
            new ExactProviderResolutionSet(manifest, provider.Environment, [provider]))
        {
            Acquisitions = new([], new([member])),
            Configuration = ConfigurationPlanningSnapshot.Prepare(revision, manifest, scopes, []).Snapshot
        };
        var configuration = new KubernetesProviderConfigurationCodec().Encode(new(new Uri("https://fixture.invalid"),
            null, new(SecretId.New(), SecretVersionId.New()), null, null));
        var context = new InternalActionContext(new(ApplicationDeploymentId.New(), DeploymentGeneration.Create(1), OperationId.Create("create-service")),
            inputs, workload.Input, provider, configuration, "1.0.0", Guid.NewGuid(), Guid.NewGuid(), placement,
            Adoption: new(KubernetesAdoptionPlanning.Format, JsonSerializer.Serialize(proof, AdoptionProofJson.Default.KubernetesAdoptionProof)));
        var api = new KernelTests.FakeApi((request, _) => request.Method == HttpMethod.Get
            ? KernelTests.Reply(404) : KernelTests.Reply(500));
        InternalAdoptionTakeoverAction Handler(KernelTests.FakeApi transport) => new(null!, "service", _ =>
            ValueTask.FromResult(new KernelClient(new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, transport))));
        var create = Handler(api);
        var payload = create.Prepare(context);

        var uncertain = await create.ExecuteAsync(context, payload, default);
        Assert.Equal(InternalActionOutcome.Uncertain, uncertain.Outcome);
        Assert.Equal(new[] { "GET", "POST" }, api.Methods);
        var created = JsonNode.Parse(Assert.Single(api.Bodies))!.AsObject();
        Assert.Equal("installed", (string?)created["spec"]!["selector"]!["app"]);
        created["metadata"]!["uid"] = "created-service";
        created["spec"]!["clusterIP"] = "10.43.1.15";
        created["spec"]!["clusterIPs"] = new JsonArray("10.43.1.15");
        var recoveredApi = new KernelTests.FakeApi((_, _) => KernelTests.Reply(200, created));
        var recovered = await Handler(recoveredApi).ObserveAsync(context, payload, default);
        Assert.Equal(InternalActionOutcome.Confirmed, recovered.Outcome);
        Assert.Equal(new[] { "GET" }, recoveredApi.Methods);
        var result = JsonSerializer.Deserialize(recovered.Receipt!, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)!;
        Assert.Equal("created-service", result.Uid);
        Assert.Equal("10.43.1.15", Assert.Single(result.Network!.Addresses));
        Assert.True(create.ValidateReceipt(context, payload, recovered.Receipt!, true));

        created["metadata"]!["annotations"]![DeploymentIntents.OperationKey] = Guid.NewGuid().ToString("N");
        var foreignApi = new KernelTests.FakeApi((_, _) => KernelTests.Reply(200, created));
        var refused = Handler(foreignApi);
        Assert.Equal(InternalActionOutcome.NotConfirmed, (await refused.ObserveAsync(context, payload, default)).Outcome);
        Assert.Equal(new[] { "GET" }, foreignApi.Methods);
        var occupiedApi = new KernelTests.FakeApi((_, _) => KernelTests.Reply(200, created));
        Assert.Equal(InternalActionOutcome.Refused, (await Handler(occupiedApi).ExecuteAsync(context, payload, default)).Outcome);
        Assert.Equal(new[] { "GET" }, occupiedApi.Methods);
    }

    private static EffectiveWorkload ProbeTarget()
    {
        var properties = JsonNode.Parse(PortsAndProbesTests.Properties)!;
        properties["ports"]!.AsObject().Remove("dns");
        properties["nameOverride"] = "installed-api";
        return PreparationTests.Resolve(properties.ToJsonString(), """{"namespace":"test"}""") with { ImageReference = "registry.example/app:v2" };
    }

    private static JsonNode MainContainer(JsonObject body) => body["spec"]!["template"]!["spec"]!["containers"]![0]!;

    private static JsonObject NumericDeployment()
    {
        var body = DeploymentObjects.Read(Deployment());
        var main = MainContainer(body);
        main["startupProbe"] = JsonNode.Parse("""{"httpGet":{"path":"/health","port":8080}}"""u8);
        main["livenessProbe"] = JsonNode.Parse("""{"tcpSocket":{"port":8080},"periodSeconds":10}"""u8);
        main["readinessProbe"] = JsonNode.Parse("""{"httpGet":{"port":8080,"scheme":"HTTPS","path":"/ready"},"successThreshold":2,"failureThreshold":5}"""u8);
        return body;
    }

    private sealed class ResponseStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task Adoption_resolves_only_the_expected_main_container_TCP_probe_port()
    {
        var workload = ProbeTarget();
        var body = NumericDeployment();
        var status = 200;
        var api = new KernelTests.FakeApi((request, _) =>
        {
            Assert.Equal("/apis/apps/v1/namespaces/test/deployments/installed-api", request.RequestUri!.PathAndQuery);
            if (status != 200) return KernelTests.Reply(status);
            var stream = new ResponseStream(System.Text.Encoding.UTF8.GetBytes(body.ToJsonString()));
            var content = new StreamContent(stream);
            content.Headers.ContentType = new("application/json");
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
        });
        using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
        Task<ObservedWorkloadAcquisition> Plan() =>
            KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, workload, WorkloadAcquisitionMode.AdoptOrCreate, default);

        var observed = await Plan();
        Assert.Equal("original-deployment", Assert.Single(KubernetesAdoptionObjects.Decode(observed.Proof).Objects).Uid);
        Assert.Equal(new[] { "GET" }, api.Methods);
        MainContainer(body)["startupProbe"]!["httpGet"]!["port"] = "web";
        Assert.Equal(observed.Proof, (await Plan()).Proof);

        Task Reject(Action<JsonNode> change)
        {
            body = NumericDeployment();
            change(MainContainer(body));
            return Assert.ThrowsAsync<WorkloadContractException>(Plan);
        }
        await Reject(c => c["startupProbe"]!["httpGet"]!["port"] = "8080");
        await Reject(c => c["startupProbe"]!["httpGet"]!["port"] = "other");
        await Reject(c => c["startupProbe"]!["httpGet"]!["port"] = 8081);
        await Reject(c => c["ports"]![0]!["protocol"] = "UDP");
        await Reject(c => c["ports"]![0]!["containerPort"] = 8081);
        await Reject(c => c["ports"]!.AsArray().Add(c["ports"]![0]!.DeepClone()));
        await Reject(c => c["ports"]![0]!["name"] = "other");
        await Reject(c => c["startupProbe"]!["httpGet"]!["path"] = "/wrong");
        await Reject(c => c["readinessProbe"]!["httpGet"]!["scheme"] = "HTTP");
        await Reject(c => c["livenessProbe"]!["periodSeconds"] = 11);
        await Reject(c => c["livenessProbe"]!["tcpSocket"]!["host"] = "other");
        await Reject(c => c["livenessProbe"] = c["startupProbe"]!.DeepClone());
        await Reject(c => c["startupProbe"]!["unexpected"] = true);
        await Reject(c =>
        {
            body["spec"]!["template"]!["spec"]!["containers"]![1]!["ports"] = c["ports"]!.DeepClone();
            c.AsObject().Remove("ports");
        });
        var before = api.Methods.Count;
        status = 403;
        await Assert.ThrowsAsync<InvalidDataException>(Plan);
        status = 404;
        Assert.Equal(AdoptionObjectAction.Create, Assert.Single((await Plan()).Member.Objects).Action);
        Assert.Equal(before + 2, api.Methods.Count);
        Assert.All(api.Methods, method => Assert.Equal("GET", method));
    }

    [Fact]
    public Task Initial_adoption_applies_image_and_ownership_in_one_patch_and_recovers_read_only() =>
        VerifyTakeoverAsync(Target(true), Deployment());

    [Fact]
    public Task Numeric_adoption_writes_named_probes_once_and_rechecks_after_conflict() =>
        VerifyTakeoverAsync(ProbeTarget(), KubernetesJson.Deserialize<V1Deployment>(NumericDeployment().ToJsonString()));

    private static async Task VerifyTakeoverAsync(EffectiveWorkload workload, V1Deployment original)
    {
        var projection = DeploymentIntents.ProjectionFor(workload);
        var selector = KubernetesAdoptionPlanning.SelectorHash(original.Spec.Selector.MatchLabels);
        var before = projection with { Image = "registry.example/app:v1", AdoptedSelector = selector, AdoptedAccount = "default" };
        var target = before with { Image = workload.ImageReference };
        var intent = ConfiguredDeploymentTests.Intent() with
        {
            Namespace = original.Metadata.NamespaceProperty,
            Name = original.Metadata.Name,
            TargetGeneration = 1,
            ExpectedUid = original.Metadata.Uid,
            LastConfirmed = before,
            Target = target,
            AdoptsObject = true
        };
        var accepted = Deployment();
        accepted.Metadata.Generation = 2;
        accepted.Metadata.Labels = new Dictionary<string, string>
        {
            [DeploymentIntents.OwnerKey] = intent.Owner.ToString("N"),
            [DeploymentIntents.ManagedKey] = intent.ManagedWorkload.ToString("N")
        };
        accepted.Metadata.Annotations = new Dictionary<string, string>
        {
            [DeploymentIntents.GenerationKey] = "1",
            [DeploymentIntents.OperationKey] = intent.Operation.ToString("N")
        };
        accepted.Spec.Template.Spec.Containers[0].Image = target.Image;
        var response = DeploymentObjects.Read(accepted);
        var numeric = target.Probes.Startup is not null;
        if (numeric)
        {
            MainContainer(response)["startupProbe"] = DeploymentPortsAndProbes.ProbeJson(target.Probes.Startup!);
            MainContainer(response)["livenessProbe"] = DeploymentPortsAndProbes.ProbeJson(target.Probes.Liveness!);
            MainContainer(response)["readinessProbe"] = DeploymentPortsAndProbes.ProbeJson(target.Probes.Readiness!);
        }
        var dispatched = false;
        var api = new KernelTests.FakeApi((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
                return KernelTests.Reply(200, dispatched ? response : DeploymentObjects.Read(original));
            dispatched = true;
            return KernelTests.Reply(500);
        });
        var kernel = new DeploymentKernel(intent.Binding, _ => ValueTask.FromResult(new KernelClient(
            new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api))));

        var result = await kernel.ExecuteAsync(intent);
        Assert.Equal(KernelOutcome.Uncertain, result.Outcome);
        Assert.Equal(1, result.WriteDispatches);
        Assert.Null(result.Receipt);
        var patch = JsonNode.Parse(Assert.Single(api.Bodies))!.AsArray();
        Assert.Equal(original.Metadata.Uid, (string?)patch[0]!["value"]);
        Assert.Equal(original.Metadata.ResourceVersion, (string?)patch[1]!["value"]);
        Assert.Contains(patch, item => (string?)item!["path"] == "/metadata/labels");
        Assert.Contains(patch, item => (string?)item!["path"] == "/spec/template/spec/containers/0/image");
        Assert.DoesNotContain(patch, item => (string?)item!["path"] == "/spec/template/spec/serviceAccountName");

        var reloaded = DeploymentIntents.Decode(DeploymentIntents.Encode(intent));
        var recoveryApi = new KernelTests.FakeApi((_, _) => KernelTests.Reply(200, response));
        var restarted = new DeploymentKernel(intent.Binding, _ => ValueTask.FromResult(new KernelClient(
            new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, recoveryApi))));
        var observed = await restarted.ObserveAsync(reloaded);
        Assert.Equal(KernelOutcome.Confirmed, observed.Outcome);
        Assert.Equal(intent.Operation, observed.Receipt!.Operation);
        Assert.Equal(original.Metadata.Uid, observed.Receipt!.Uid);
        Assert.Equal(0, observed.WriteDispatches);
        Assert.Equal(new[] { "GET", "PATCH" }, api.Methods);
        Assert.Equal(new[] { "GET" }, recoveryApi.Methods);

        if (!numeric) return;
        foreach (var (slot, action) in new[] { ("startupProbe", "httpGet"), ("livenessProbe", "tcpSocket"), ("readinessProbe", "httpGet") })
        {
            var operation = Assert.Single(patch, item => (string?)item!["path"] == "/spec/template/spec/containers/0/" + slot);
            Assert.Equal("web", (string?)operation!["value"]![action]!["port"]);
        }
        var raw = NumericDeployment();
        var originalBytes = raw.ToJsonString();
        DeploymentObjects.Patch(raw, intent);
        Assert.Equal(originalBytes, raw.ToJsonString());
        foreach (var literal in new[] { "8080.0", "8.08e3", "\"8080\"" })
        {
            var nonInteger = NumericDeployment();
            MainContainer(nonInteger)["startupProbe"]!["httpGet"]!["port"] = JsonNode.Parse(literal);
            Assert.Throws<WorkloadContractException>(() => DeploymentObjects.Patch(nonInteger, intent));
        }
        var changed = NumericDeployment();
        changed["metadata"]!["resourceVersion"] = "2";
        MainContainer(changed)["startupProbe"]!["httpGet"]!["port"] = "8080";
        var reads = 0;
        var conflict = new KernelTests.FakeApi((request, _) => request.Method != HttpMethod.Get
            ? KernelTests.PositiveTestRejection() : KernelTests.Reply(200, ++reads == 1 ? raw : changed));
        var retry = new DeploymentKernel(intent.Binding, _ => ValueTask.FromResult(new KernelClient(
            new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, conflict))));
        Assert.Equal(KernelOutcome.Conflict, (await retry.ExecuteAsync(intent)).Outcome);
        Assert.Equal(new[] { "GET", "PATCH", "GET" }, conflict.Methods);

        MainContainer(response)["livenessProbe"]!["tcpSocket"]!["port"] = 8080;
        Assert.Throws<WorkloadContractException>(() => DeploymentObjects.Receipt(response, intent, ConfirmationSource.Response));
        var update = intent with { AdoptsObject = false, TargetGeneration = 2, LastConfirmed = target };
        Assert.Throws<WorkloadContractException>(() => DeploymentObjects.Patch(response, update));
        Assert.Equal(RolloutOutcome.Conflict, DeploymentReadiness.Evaluate(response, intent, observed.Receipt).Outcome);
        var drift = new KernelTests.FakeApi((_, _) => KernelTests.Reply(200, response));
        var reader = new DeploymentKernel(intent.Binding, _ => ValueTask.FromResult(new KernelClient(
            new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, drift))));
        Assert.Equal(KernelOutcome.NotConfirmed, (await reader.ObserveAsync(intent)).Outcome);
        Assert.Equal(new[] { "GET" }, drift.Methods);
    }

    private static void AssertDeliveryPatch()
    {
        var workload = Target(true);
        var deployment = Deployment();
        var proof = KubernetesAdoptionPlanning.Project(workload,
            Request(workload), deployment, Service(), Ingress(), false, null);
        var projection = DeploymentIntents.ProjectionFor(workload);
        var configured = ConfiguredDeploymentTests.Intent();
        var runtime = configured.Target.Runtime! with { ServiceAccount = proof.Target.Account };
        var baseline = projection with
        {
            Image = Assert.IsType<AdoptionDeployment>(proof.Baseline).Image,
            AdoptedSelector = Assert.IsType<AdoptionDeployment>(proof.Baseline).Selector,
            AdoptedAccount = Assert.IsType<AdoptionDeployment>(proof.Baseline).Account
        };
        var target = projection with { AdoptedSelector = proof.Target.Selector, AdoptedAccount = proof.Target.Account, Runtime = runtime };
        var intent = configured with
        {
            Namespace = proof.Namespace,
            Name = deployment.Metadata.Name,
            TargetGeneration = 1,
            ExpectedUid = deployment.Metadata.Uid,
            LastConfirmed = baseline,
            Target = target,
            AdoptsObject = true
        };
        Assert.Equal(DeploymentIntents.Encode(intent), DeploymentIntents.Encode(DeploymentIntents.Decode(DeploymentIntents.Encode(intent))));
        var occupied = DeploymentObjects.Read(deployment);
        occupied["spec"]!["template"]!["spec"]!["containers"]![0]!["envFrom"] = new JsonArray();
        Assert.Throws<InvalidDataException>(() => DeploymentObjects.Patch(occupied, intent));
        var patch = DeploymentObjects.Patch(DeploymentObjects.Read(deployment), intent);
        var paths = patch.Select(x => (string?)x!["path"]).ToArray();
        Assert.Contains("/spec/template/spec/containers/0/env/-", paths);
        Assert.Contains("/spec/template/spec/containers/0/volumeMounts", paths);
        Assert.Contains("/spec/template/spec/volumes", paths);
        Assert.Contains("/spec/template/spec/serviceAccountName", paths);
        Assert.Contains("/spec/template/spec/automountServiceAccountToken", paths);
        Assert.Contains("/spec/template/spec/containers/0/image", paths);
        Assert.DoesNotContain("/spec/template/spec/containers/0/env", paths);
        Assert.DoesNotContain("/spec/template/spec/containers", paths);
        Assert.DoesNotContain("/spec/selector", paths);
        Assert.DoesNotContain("synthetic-private-value", patch.ToJsonString(), StringComparison.Ordinal);
    }
}
