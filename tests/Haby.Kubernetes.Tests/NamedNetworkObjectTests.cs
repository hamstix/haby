using System.Collections.Immutable;
using Haby.Application;
using Haby.Kubernetes.Contracts;
using Haby.Domain;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class NamedNetworkObjectTests
{
    [Fact]
    public async Task Release_vacancy_requires_a_named_not_found_in_the_same_authenticated_namespace()
    {
        foreach (var (kind, group, resource) in new[]
        {
            ("Service", "", "services"), ("ServiceAccount", "", "serviceaccounts"),
            ("Deployment", "apps", "deployments"), ("Ingress", "networking.k8s.io", "ingresses")
        })
            foreach (var scenario in new[] { "gone", "missing-details", "foreign", "scope", "second-scope", "null", "recreated", "denied" })
            {
                var target = new WorkloadObjectTarget("test", kind, "worker", "old-uid");
                var ns = 0;
                var reads = 0;
                var api = new KernelTests.FakeApi((request, _) =>
                {
                    Assert.Equal(HttpMethod.Get, request.Method);
                    var path = request.RequestUri!.AbsolutePath;
                    if (path == "/api/v1/namespaces/test")
                    {
                        ns++;
                        return KernelTests.Reply(200, new JsonObject
                        {
                            ["metadata"] = new JsonObject
                            {
                                ["name"] = "test",
                                ["uid"] = scenario == "scope" || scenario == "second-scope" && ns == 2 ? "other" : "scope-id"
                            },
                            ["status"] = new JsonObject { ["phase"] = "Active" }
                        });
                    }
                    Assert.Equal((group.Length == 0 ? "/api/v1" : $"/apis/{group}/v1") + "/namespaces/test/" + resource + "/worker", path);
                    reads++;
                    if (scenario == "denied") return KernelTests.Reply(403);
                    if (scenario == "null") return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    { Content = new StringContent("null", System.Text.Encoding.UTF8, "application/json") };
                    if (scenario == "recreated") return KernelTests.Reply(200, new JsonObject
                    { ["metadata"] = new JsonObject { ["uid"] = "other" } });
                    var details = new JsonObject { ["name"] = scenario == "foreign" ? "other" : "worker", ["kind"] = resource };
                    if (group.Length > 0) details["group"] = group;
                    return KernelTests.Reply(404, new JsonObject
                    {
                        ["apiVersion"] = "v1",
                        ["kind"] = "Status",
                        ["status"] = "Failure",
                        ["reason"] = "NotFound",
                        ["code"] = 404,
                        ["details"] = scenario == "missing-details" ? null : details
                    });
                });
                using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
                Assert.Equal(scenario == "gone", await RemovalVacancy.ObservedAsync(client, target, "scope-id", default));
                Assert.Equal(scenario == "scope" ? 0 : 1, reads);
                if (scenario == "gone") Assert.Equal(2, ns);
            }
    }

    private static JsonObject Installed() => JsonNode.Parse("""
        {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"installed-api","namespace":"test","uid":"deployment-one","resourceVersion":"1"},
         "spec":{"selector":{"matchLabels":{"app":"installed"}},"template":{"metadata":{"labels":{"app":"installed"}},
         "spec":{"containers":[{"name":"app","image":"registry.example/app:v1","ports":[{"name":"http","containerPort":5005},{"name":"grpc","containerPort":5006}]}]}}}}
        """u8)!.AsObject();
    private static JsonObject Primary() => JsonNode.Parse("""
        {"apiVersion":"v1","kind":"Service","metadata":{"name":"installed-api-primary","namespace":"test","uid":"service-primary","resourceVersion":"2"},
         "spec":{"clusterIP":"10.43.1.5","clusterIPs":["10.43.1.5"],"selector":{"app":"installed"},
         "ports":[{"name":"http-local","port":80,"targetPort":"http"},{"name":"grpc-local","port":5006,"targetPort":"grpc"}]}}
        """u8)!.AsObject();
    private static JsonObject Discovery() => JsonNode.Parse("""
        {"apiVersion":"v1","kind":"Service","metadata":{"name":"installed-api-http-discovery","namespace":"test","uid":"service-discovery","resourceVersion":"3"},
         "spec":{"clusterIP":"None","clusterIPs":["None"],"selector":{"app":"installed"},"ports":[{"name":"http","port":5005,"targetPort":"http"}]}}
        """u8)!.AsObject();

    private const string Placement = """{"namespace":"test","ingress":{"enabled":true,"domain":"example.test","className":"private"}}""";
    private static EffectiveWorkload Target() => Target(out _);
    private static EffectiveWorkload Target(out NormalizedApplicationManifest manifest) => PreparationTests.Resolve("""
            {
              "image": {"reference":"registry.example/app:v1"},
              "nameOverride":"installed-api",
              "ports": {"http":{"containerPort":5005},"grpc":{"containerPort":5006}},
              "services": {
                "primary": {"type":"ClusterIP","ports":{"http-local":{"port":80,"targetPort":"http"},"grpc-local":{"port":5006,"targetPort":"grpc"}}},
                "http-discovery": {"type":"Headless","ports":{"http":{"port":5005}}},
                "grpc-discovery": {"type":"Headless","ports":{"grpc":{"port":5006}}}
              },
              "ingresses": {
                "external": {"routes":[{"hostLabel":"orders","path":"/","serviceRef":"primary","port":"http-local"}]}
              }
            }
            """, Placement, out manifest);

    [Fact]
    public void Named_services_select_independent_container_ports_and_ingress_targets_exact_service_port()
    {
        var workload = Target();
        Assert.Equal(new[] { "installed-api-grpc-discovery", "installed-api-http-discovery", "installed-api-primary" },
            workload.Objects.Where(item => item.Kind == "Service").Select(item => item.Name).Order(StringComparer.Ordinal));
        Assert.Equal("installed-api-external", Assert.Single(workload.Objects.Where(item => item.Kind == "Ingress")).Name);
        var primary = Assert.Single(workload.Services.Where(item => item.Key == "primary"));
        Assert.False(primary.Headless);
        Assert.Equal(80, primary.Ports["http-local"].Number);
        Assert.Equal("http", primary.Ports["http-local"].TargetPort);
        Assert.Equal("grpc", primary.Ports["grpc-local"].TargetPort);
        var discovery = Assert.Single(workload.Services.Where(item => item.Key == "http-discovery"));
        Assert.True(discovery.Headless);
        Assert.Equal("http", Assert.Single(discovery.Ports).Value.TargetPort);
        Assert.Equal("grpc", Assert.Single(Assert.Single(workload.Services.Where(item => item.Key == "grpc-discovery")).Ports).Value.TargetPort);
        var route = Assert.Single(Assert.Single(workload.Ingresses).Routes);
        Assert.Equal("primary", route.ServiceRef);
        Assert.Equal("http-local", route.Port);
        Assert.Equal(5005, workload.Ports["http"].Number);
        Assert.Equal(5006, workload.Ports["grpc"].Number);
    }
    [Fact]
    public async Task Named_network_acquisition_freezes_two_existing_services_and_independent_missing_members()
    {
        var target = Target();
        var api = new KernelTests.FakeApi((request, _) => request.RequestUri!.AbsolutePath switch
        {
            _ when AdoptionPlanningTests.Inventory(request, Installed(), Primary(), Discovery()) is { } inventory => inventory,
            "/apis/apps/v1/namespaces/test/deployments/installed-api" => KernelTests.Reply(200, Installed()),
            "/api/v1/namespaces/test/services/installed-api-primary" => KernelTests.Reply(200, Primary()),
            "/api/v1/namespaces/test/services/installed-api-http-discovery" => KernelTests.Reply(200, Discovery()),
            _ => KernelTests.Reply(404)
        });
        using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
        var observed = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, target, WorkloadAcquisitionMode.AdoptOrCreate, default);
        var roster = new WorkloadAdoptionIntent([observed.Member]);
        Assert.Equal(5, Assert.Single(roster.Members).Objects.Length);
        var proof = KubernetesAdoptionObjects.Decode(observed.Proof);
        Assert.Equal("service-primary", proof.Objects.Single(item => item.Role == "service:primary").Uid);
        Assert.Equal("service-discovery", proof.Objects.Single(item => item.Role == "service:http-discovery").Uid);
        Assert.Equal(AdoptionObjectAction.Create, proof.Objects.Single(item => item.Role == "service:grpc-discovery").Action);
        Assert.Equal(AdoptionObjectAction.Create, proof.Objects.Single(item => item.Role == "ingress:external").Action);
        Assert.Equal("http", proof.NamedServices!.Single(item => item.Role == "service:primary").Service.Ports.Single(port => port.Name == "http-local").Target);
        Assert.Equal("installed-api-primary", Assert.Single(Assert.Single(proof.NamedIngresses!).Routes).Service);
        Assert.Equal(15, api.Methods.Count());
        Assert.All(api.Methods, method => Assert.Equal("GET", method));
    }

    [Theory]
    [InlineData("vacant", true)]
    [InlineData("competing-zero", false)]
    [InlineData("foreign-pod", false)]
    [InlineData("truncated", false)]
    [InlineData("denied", false)]
    public async Task Absent_target_with_existing_named_services_requires_vacant_selector(string fault, bool accepted)
    {
        var target = Target();
        var api = new KernelTests.FakeApi((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/namespaces/test/services/installed-api-primary" => KernelTests.Reply(200, Primary()),
            "/api/v1/namespaces/test/services/installed-api-http-discovery" => KernelTests.Reply(200, Discovery()),
            "/api/v1/namespaces/test/services" => AdoptionPlanningTests.Inventory(request, null, Primary(), Discovery())!,
            "/apis/batch/v1/namespaces/test/cronjobs" when fault == "denied" => KernelTests.Reply(403),
            "/apis/apps/v1/namespaces/test/deployments" when fault == "competing-zero" => KernelTests.Reply(200, JsonNode.Parse("""{"metadata":{"resourceVersion":"5"},"items":[{"metadata":{"name":"peer","namespace":"test","uid":"peer"},"spec":{"replicas":0,"template":{"metadata":{"labels":{"app":"installed"}}}}}]}"""u8)!.AsObject()),
            "/api/v1/namespaces/test/pods" when fault == "foreign-pod" => KernelTests.Reply(200, JsonNode.Parse("""{"metadata":{"resourceVersion":"5"},"items":[{"metadata":{"name":"peer","namespace":"test","uid":"peer","labels":{"app":"installed"}}}]}"""u8)!.AsObject()),
            "/apis/apps/v1/namespaces/test/deployments" or "/apis/apps/v1/namespaces/test/replicasets" or "/api/v1/namespaces/test/pods" or
            "/apis/apps/v1/namespaces/test/statefulsets" or "/apis/apps/v1/namespaces/test/daemonsets" or "/apis/batch/v1/namespaces/test/jobs" or
            "/apis/batch/v1/namespaces/test/cronjobs" or "/api/v1/namespaces/test/replicationcontrollers" => KernelTests.Reply(200, new JsonObject
            { ["metadata"] = new JsonObject { ["resourceVersion"] = "5", ["continue"] = fault == "truncated" ? "next" : "" }, ["items"] = new JsonArray() }),
            _ => KernelTests.Reply(404)
        });
        using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
        if (accepted)
        {
            var observed = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, target, WorkloadAcquisitionMode.AdoptOrCreate, default);
            var proof = KubernetesAdoptionObjects.Decode(observed.Proof);
            Assert.Null(proof.Objects.Single(item => item.Role == "deployment").Uid);
            Assert.Equal("installed", proof.SelectorLabels!["app"]);
            Assert.Equal(15, api.Methods.Count());
        }
        else await Assert.ThrowsAsync<InvalidDataException>(() => KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, target, WorkloadAcquisitionMode.AdoptOrCreate, default));
        Assert.All(api.Methods, method => Assert.Equal("GET", method));
    }

    [Theory]
    [InlineData("exclusive", true)]
    [InlineData("competing-zero", false)]
    [InlineData("foreign-pod", false)]
    [InlineData("truncated", false)]
    [InlineData("denied", false)]
    public async Task Compatible_service_selector_requires_complete_controller_and_pod_evidence(string fault, bool accepted)
    {
        const string deploymentJson = """
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"installed-api","namespace":"test","uid":"owner","resourceVersion":"5","generation":1},
             "spec":{"replicas":0,"selector":{"matchLabels":{"app":"installed","tier":"api"}},"template":{"metadata":{"labels":{"app":"installed","tier":"api"}},"spec":{"containers":[]}}}}
            """;
        var deployment = KubernetesJson.Deserialize<k8s.Models.V1Deployment>(deploymentJson);
        var api = new KernelTests.FakeApi((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/deployments/installed-api", StringComparison.Ordinal))
                return KernelTests.Reply(200, System.Text.Json.Nodes.JsonNode.Parse(deploymentJson)!.AsObject());
            if (fault == "denied" && path.EndsWith("/cronjobs", StringComparison.Ordinal)) return KernelTests.Reply(403);
            var items = new System.Text.Json.Nodes.JsonArray();
            if (path.EndsWith("/deployments", StringComparison.Ordinal))
            {
                items.Add(System.Text.Json.Nodes.JsonNode.Parse(deploymentJson));
                if (fault == "competing-zero")
                {
                    var peer = System.Text.Json.Nodes.JsonNode.Parse(deploymentJson)!;
                    peer["metadata"]!["name"] = "foreign";
                    peer["metadata"]!["uid"] = "foreign-owner";
                    items.Add(peer);
                }
            }
            if (fault == "exclusive" && path.EndsWith("/pods", StringComparison.Ordinal))
            {
                items.Add(JsonNode.Parse("""
                    {"metadata":{"name":"unlabeled","namespace":"test","uid":"unlabeled-pod"}}
                    """u8));
                items.Add(JsonNode.Parse("""
                    {"metadata":{"name":"empty-labels","namespace":"test","uid":"empty-labels-pod","labels":{}}}
                    """u8));
            }
            if (fault == "foreign-pod" && path.EndsWith("/pods", StringComparison.Ordinal))
                items.Add(System.Text.Json.Nodes.JsonNode.Parse("""
                    {"metadata":{"name":"foreign","namespace":"test","uid":"foreign-pod","labels":{"app":"installed"}}}
                    """u8));
            return KernelTests.Reply(200, new System.Text.Json.Nodes.JsonObject
            {
                ["metadata"] = new System.Text.Json.Nodes.JsonObject { ["resourceVersion"] = "9", ["continue"] = fault == "truncated" ? "next" : "" },
                ["items"] = items
            });
        });
        using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
        var selectors = new[] { (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { ["app"] = "installed" } };
        if (accepted)
        {
            await NamedServiceExclusivity.RequireAsync(client, deployment, selectors, default);
            Assert.Equal(10, api.Methods.Count());
        }
        else if (fault == "denied")
            await Assert.ThrowsAsync<k8s.Autorest.HttpOperationException>(() => NamedServiceExclusivity.RequireAsync(client, deployment, selectors, default));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => NamedServiceExclusivity.RequireAsync(client, deployment, selectors, default));
        Assert.All(api.Methods, method => Assert.Equal("GET", method));
    }


    [Fact]
    public async Task Reverse_selectors_and_controller_chains_are_checked_even_at_zero_replicas()
    {
        foreach (var fault in new[] { "exclusive", "owner", "service", "reverse", "expression", "unknown", "broken-chain", "replica", "stale" })
        {
            var target = JsonNode.Parse("""
                {"metadata":{"name":"api","namespace":"test","uid":"owner","resourceVersion":"5","generation":1},
                 "spec":{"replicas":0,"selector":{"matchLabels":{"app":"orders"}},
                 "template":{"metadata":{"labels":{"app":"orders","team":"shared"}},"spec":{"containers":[]}}}}
                """u8)!.AsObject();
            var deployment = KubernetesJson.Deserialize<k8s.Models.V1Deployment>(target.ToJsonString());
            var api = new KernelTests.FakeApi((request, _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/deployments/api", StringComparison.Ordinal))
                    return KernelTests.Reply(200, target);
                var items = new JsonArray();
                if (path.EndsWith("/deployments", StringComparison.Ordinal))
                {
                    var current = target.DeepClone();
                    if (fault == "stale") current["metadata"]!["resourceVersion"] = "6";
                    items.Add(current);
                    var peer = JsonNode.Parse("""
                        {"metadata":{"name":"other","namespace":"test","uid":"other-owner","resourceVersion":"3"},
                         "spec":{"replicas":0,"selector":{"matchLabels":{"team":"shared"}},
                         "template":{"metadata":{"labels":{"app":"other","team":"shared"}},"spec":{"containers":[]}}}}
                        """u8)!;
                    if (fault is "expression" or "unknown")
                        peer["spec"]!["selector"] = JsonNode.Parse("""
                            {"matchExpressions":[{"key":"team","operator":"In","values":["shared"]}]}
                            """u8);
                    if (fault == "unknown") peer["spec"]!["selector"]!["matchExpressions"]![0]!["operator"] = "unsupported";
                    if (fault is "reverse" or "expression" or "unknown") items.Add(peer);
                }
                if (fault == "service" && path.EndsWith("/services", StringComparison.Ordinal))
                    items.Add(JsonNode.Parse("""
                        {"metadata":{"name":"foreign","namespace":"test","uid":"foreign-service","resourceVersion":"9"},
                         "spec":{"selector":{"team":"shared"}}}
                        """u8));
                if (fault is "owner" or "broken-chain" or "replica")
                {
                    if (path.EndsWith("/replicasets", StringComparison.Ordinal))
                    {
                        var set = JsonNode.Parse("""
                            {"metadata":{"name":"rs","namespace":"test","uid":"set","resourceVersion":"7",
                              "ownerReferences":[{"controller":true,"apiVersion":"apps/v1","kind":"Deployment","name":"api","uid":"owner"}]},
                             "spec":{"replicas":0,"selector":{"matchLabels":{"team":"shared"}},
                              "template":{"metadata":{"labels":{"team":"shared"}},"spec":{"containers":[]}}}}
                            """u8)!;
                        if (fault == "replica") set["metadata"]!["ownerReferences"]![0]!["uid"] = "other-owner";
                        items.Add(set);
                    }
                    if (path.EndsWith("/pods", StringComparison.Ordinal) && fault != "replica")
                    {
                        var pod = JsonNode.Parse("""
                            {"metadata":{"name":"pod","namespace":"test","uid":"pod-uid","labels":{"app":"orders"},
                             "ownerReferences":[{"controller":true,"apiVersion":"apps/v1","kind":"ReplicaSet","name":"rs","uid":"set"}]}}
                            """u8)!;
                        if (fault == "broken-chain") pod["metadata"]!["ownerReferences"]![0]!["uid"] = "other-set";
                        items.Add(pod);
                    }
                }
                return KernelTests.Reply(200, new JsonObject { ["metadata"] = new JsonObject { ["resourceVersion"] = "9" }, ["items"] = items });
            });
            using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
            Task Require() => NamedServiceExclusivity.RequireAsync(client, deployment, [new Dictionary<string, string> { ["app"] = "orders" }], default);
            if (fault is "exclusive" or "owner") await Require();
            else await Assert.ThrowsAsync<InvalidDataException>(Require);
            Assert.All(api.Methods, method => Assert.Equal("GET", method));
        }
    }

    [Fact]
    public async Task Same_kind_service_effects_have_independent_identity_and_observation_after_lost_reply()
    {
        await VerifyServices(false);
        await VerifyServices(true);
    }

    private static async Task VerifyServices(bool explicitSelection)
    {
        var workload = explicitSelection ? PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/app:v1"},"nameOverride":"installed-api",
             "selector":{"app":"orders"},"ports":{"web":{"containerPort":5005}},
             "services":{"primary":{"type":"ClusterIP","ports":{"web":{"port":80}}},
                         "discovery":{"type":"Headless","ports":{"web":{"port":5005}}}}}
            """, """{"namespace":"test"}""", out var manifest) : Target(out manifest);
        var placement = new KubernetesPlacementCodec().Decode(System.Text.Encoding.UTF8.GetBytes("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"KubernetesPlacement","metadata":{"name":"standard","revision":1},"spec":
            """ + (explicitSelection ? """{"namespace":"test"}""" : Placement) + "}"));
        var roster = workload.Objects.Select(item => new AdoptionObjectIntent(KubernetesAdoptionPlanning.Role(workload, item), AdoptionObjectAction.Create)).ToArray();
        var member = new WorkloadAdoptionMember(workload.Input.Component.Value, workload.Input.Id.Value,
            Guid.Parse(workload.Provider.Instance.ToString()), workload.Provider.Configuration.Value, "test", roster);
        var services = workload.Services.ToDictionary(item => "service:" + item.Key, _ => (k8s.Models.V1Service?)null);
        var ingresses = workload.Ingresses.ToDictionary(item => "ingress:" + item.Key, _ => (k8s.Models.V1Ingress?)null);
        var proof = KubernetesAdoptionPlanning.Project(workload, member, null, null, null, false, null, services, ingresses);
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
        var deployment = ApplicationDeploymentId.New(); var managed = Guid.NewGuid();
        InternalActionContext Context(string role) => new(new(deployment, DeploymentGeneration.Create(1), OperationId.Create("effect-" + WorkloadAdoptionAction.Request(workload.Input, role))),
            inputs, workload.Input, provider, configuration, "1.0.0", Guid.NewGuid(), managed, placement,
            Adoption: new(KubernetesAdoptionPlanning.Format, JsonSerializer.Serialize(proof, AdoptionProofJson.Default.KubernetesAdoptionProof)))
        { ActionMember = role };
        var first = Context("service:primary"); var second = Context("service:http-discovery");
        Assert.NotEqual(first.Key, second.Key);
        InternalAdoptionTakeoverAction Handler(KernelTests.FakeApi transport) => new(null!, "service", _ =>
            ValueTask.FromResult(new KernelClient(new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, transport))));
        var lost = new KernelTests.FakeApi((request, _) => request.Method == HttpMethod.Get ? KernelTests.Reply(404) : KernelTests.Reply(500));
        if (explicitSelection)
        {
            var ordered = inputs.Acquisitions.WorkloadAdoption!.RequireMember(workload.Input).Member;
            Assert.Empty(WorkloadAdoptionAction.CreatedDependencies(ordered, "service:discovery"));
            Assert.Equal("service:discovery", Assert.Single(WorkloadAdoptionAction.CreatedDependencies(ordered, "service:primary")).Role);
            Assert.Equal(2, WorkloadAdoptionAction.CreatedDependencies(ordered, "target").Count());
            Assert.Throws<InvalidDataException>(() => WorkloadAdoptionAction.CreatedDependencies(ordered, "service:unknown"));
            var discovery = Context("service:discovery");
            var earlier = Handler(lost);
            var payload = earlier.Prepare(discovery);
            var vacant = new KernelTests.FakeApi((request, _) => request.Method == HttpMethod.Get
                ? AdoptionPlanningTests.Inventory(request) ?? KernelTests.Reply(404) : KernelTests.Reply(500));
            Assert.Equal(InternalActionOutcome.Uncertain, (await Handler(vacant).ExecuteAsync(discovery, payload, default)).Outcome);
            var live = JsonNode.Parse(Assert.Single(vacant.Bodies))!.AsObject();
            live["metadata"]!["uid"] = "discovery-uid";
            live["metadata"]!["resourceVersion"] = "15";
            Assert.Equal("orders", live["spec"]!["selector"]!["app"]!.GetValue<string>());
            Assert.Equal("None", live["spec"]!["clusterIP"]!.GetValue<string>());
            var recovering = new KernelTests.FakeApi((request, _) => AdoptionPlanningTests.Inventory(request, null, live) ??
                (request.RequestUri!.AbsolutePath.EndsWith("/installed-api-discovery", StringComparison.Ordinal)
                    ? KernelTests.Reply(200, live) : KernelTests.Reply(404)));
            var prior = await Handler(recovering).ObserveAsync(discovery, payload, default);
            Assert.Equal(InternalActionOutcome.Confirmed, prior.Outcome);
            JsonObject? primary = null;
            foreach (var fault in new[] { "no-proof", "swapped", "missing", "foreign", "valid" })
            {
                var current = live.DeepClone().AsObject();
                if (fault == "swapped") current["metadata"]!["uid"] = "other-uid";
                if (fault == "foreign") current["metadata"]!["annotations"]![DeploymentIntents.OperationKey] = Guid.NewGuid().ToString("N");
                var check = new KernelTests.FakeApi((request, _) => request.Method == HttpMethod.Get
                    ? AdoptionPlanningTests.Inventory(request, null, fault == "missing" ? [] : [current]) ?? KernelTests.Reply(404)
                    : KernelTests.Reply(500));
                var submit = first with
                {
                    AdoptionReceipts = fault == "no-proof" ? null :
                    new Dictionary<string, string> { ["service:discovery"] = prior.Receipt! }
                };
                var result = await Handler(check).ExecuteAsync(submit, earlier.Prepare(submit), default);
                Assert.Equal(fault == "valid" ? InternalActionOutcome.Uncertain : InternalActionOutcome.Refused, result.Outcome);
                Assert.Equal(fault == "valid" ? 1 : 0, check.Bodies.Count);
                if (fault == "valid") primary = JsonNode.Parse(check.Bodies.Single())!.AsObject();
            }
            primary!["metadata"]!["uid"] = "primary-uid";
            primary["metadata"]!["resourceVersion"] = "16";
            primary["spec"]!["clusterIP"] = "10.43.1.15";
            var confirmPrimary = new KernelTests.FakeApi((request, _) => AdoptionPlanningTests.Inventory(request, null, live, primary) ??
                (request.RequestUri!.AbsolutePath.EndsWith("/installed-api-primary", StringComparison.Ordinal)
                    ? KernelTests.Reply(200, primary) : KernelTests.Reply(404)));
            var submitPrimary = first with { AdoptionReceipts = new Dictionary<string, string> { ["service:discovery"] = prior.Receipt! } };
            var accepted = await Handler(confirmPrimary).ObserveAsync(submitPrimary, earlier.Prepare(submitPrimary), default);
            Assert.Equal(InternalActionOutcome.Confirmed, accepted.Outcome);
            var active = Context("target") with { RetainedAdoption = member, Adoption = null };
            var intent = DeploymentIntents.PrepareWithSelection(workload, Guid.Parse(deployment.ToString()), managed, 1, active.Marker,
                null, null, null, proof);
            var currentDeployment = KernelTests.Object(intent);
            var receipt = DeploymentObjects.Receipt(currentDeployment, intent, ConfirmationSource.Response);
            active = active with
            {
                ConfirmedFact = new(active.Key, managed, active.Marker, DeploymentIntents.Encode(intent), DeploymentIntents.Encode(receipt))
                {
                    CurrentCompanions = [new(managed, "adopted-service:discovery", "service", 1, prior.Receipt!, 1, discovery.Key.OperationId.Value),
                    new(managed, "adopted-service:primary", "service", 1, accepted.Receipt!, 1, first.Key.OperationId.Value)]
                }
            };
            foreach (var fault in new[] { "foreign", "recreated", "valid" })
            {
                var listed = primary.DeepClone().AsObject();
                if (fault == "recreated") listed["metadata"]!["uid"] = "recreated";
                var foreign = primary.DeepClone().AsObject();
                foreign["metadata"]!["uid"] = "other-uid";
                foreign["metadata"]!["name"] = "other";
                var api = new KernelTests.FakeApi((request, _) => AdoptionPlanningTests.Inventory(request, currentDeployment,
                    fault == "foreign" ? [live, listed, foreign] : [live, listed]) ?? KernelTests.Reply(200, request.RequestUri!.Segments.Last() switch
                    {
                        "installed-api-primary" => primary,
                        "installed-api-discovery" => live,
                        _ => currentDeployment
                    }));
                using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
                Task Check() => KubernetesAdoptionObjects.ConfirmCurrentDependenciesAsync(client, active, active, default, null);
                if (fault == "valid") await Check();
                else await Assert.ThrowsAsync<InvalidDataException>(Check);
                Assert.All(api.Methods, method => Assert.Equal("GET", method));
            }
            foreach (var fault in new[] { "current", "finalizer", "kind", "version", "rv", "missing-meta", "managed", "owner" })
            {
                var observed = primary.DeepClone().AsObject();
                switch (fault)
                {
                    case "finalizer": observed["metadata"]!["finalizers"] = new JsonArray("peer/finalizer"); break;
                    case "kind": observed["kind"] = "EndpointSlice"; break;
                    case "version": observed["apiVersion"] = "v2"; break;
                    case "rv": observed["metadata"]!["resourceVersion"] = ""; break;
                    case "missing-meta": observed.Remove("metadata"); break;
                    case "managed": observed["metadata"]!["labels"]![DeploymentIntents.ManagedKey] = "peer"; break;
                    case "owner": observed["metadata"]!["ownerReferences"] = new JsonArray(new JsonObject()); break;
                }
                var api = new KernelTests.FakeApi((request, _) => AdoptionPlanningTests.Inventory(request, currentDeployment, live, primary)
                    ?? KernelTests.Reply(200, request.RequestUri!.Segments.Last() switch
                    {
                        "installed-api-primary" => observed,
                        "installed-api-discovery" => live,
                        _ => currentDeployment
                    }));
                using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
                Task CheckRemoval() => KubernetesAdoptionObjects.ConfirmRemovalDependenciesAsync(client, active,
                    receipt, active.ConfirmedFact!.CurrentCompanions!, default);
                if (fault == "current") await CheckRemoval();
                else await Assert.ThrowsAsync<InvalidDataException>(CheckRemoval);
                Assert.All(api.Methods, method => Assert.Equal("GET", method));
            }
            foreach (var scenario in new[] { "current", "reappeared", "wrong-uid", "undeclared", "drift" })
            {
                var old = new WorkloadObjectTarget("test", "Service", "installed-api-discovery",
                    scenario == "wrong-uid" ? "other" : "discovery-uid");
                var next = new WorkloadObjectTarget("test", "Service", "installed-api-primary", "primary-uid");
                var remaining = primary.DeepClone().AsObject();
                if (scenario == "drift") remaining["metadata"]!["uid"] = "other";
                var api = new KernelTests.FakeApi((request, _) =>
                {
                    if (request.Method == HttpMethod.Delete)
                    {
                        Assert.Equal("/api/v1/namespaces/test/services/installed-api-primary", request.RequestUri!.AbsolutePath);
                        return KernelTests.Reply(409, new JsonObject());
                    }
                    Assert.Equal(HttpMethod.Get, request.Method);
                    var path = request.RequestUri!.AbsolutePath;
                    if (path == "/api/v1/namespaces/test") return KernelTests.Reply(200, new JsonObject
                    {
                        ["metadata"] = new JsonObject { ["name"] = "test", ["uid"] = "scope-id" },
                        ["status"] = new JsonObject { ["phase"] = "Active" }
                    });
                    if (path.EndsWith("/installed-api-discovery", StringComparison.Ordinal))
                        return scenario == "reappeared" ? KernelTests.Reply(200, live) : KernelTests.Reply(404, new JsonObject
                        {
                            ["apiVersion"] = "v1",
                            ["kind"] = "Status",
                            ["status"] = "Failure",
                            ["reason"] = "NotFound",
                            ["code"] = 404,
                            ["details"] = new JsonObject { ["name"] = old.Name, ["kind"] = "services" }
                        });
                    return AdoptionPlanningTests.Inventory(request, currentDeployment, remaining) ??
                        KernelTests.Reply(200, path.EndsWith("/installed-api-primary", StringComparison.Ordinal) ? remaining : currentDeployment);
                });
                using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
                var progress = new RemovalDependencies("scope-id",
                    new Dictionary<string, WorkloadObjectTarget> { [scenario == "undeclared" ? "service:other" : "service:discovery"] = old });
                Task CheckRemaining() => KubernetesAdoptionObjects.ConfirmRemovalDependenciesAsync(client, active,
                    receipt, active.ConfirmedFact!.CurrentCompanions!, default, progress);
                if (scenario == "current")
                {
                    await CheckRemaining();
                    Assert.Equal("16", progress.Version("service:primary", next));
                    Assert.Throws<InvalidDataException>(() => progress.Version("service:discovery", old));
                    var sent = 0;
                    Task Send(WorkloadObjectTarget target) => progress.DeleteNetworkAsync(client, "service:primary", target, () => sent++, default);
                    using var other = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
                    await Assert.ThrowsAsync<InvalidDataException>(() =>
                        progress.DeleteNetworkAsync(other, "service:primary", next, () => sent++, default));
                    await Assert.ThrowsAsync<InvalidDataException>(() => Send(next with { Identity = "recreated" }));
                    await Assert.ThrowsAsync<k8s.Autorest.HttpOperationException>(() => Send(next));
                    await Assert.ThrowsAsync<InvalidDataException>(() => Send(next));
                    Assert.Equal(1, sent);
                    var preconditions = JsonNode.Parse(Assert.Single(api.Bodies))!["preconditions"]!;
                    Assert.Equal("16", preconditions["resourceVersion"]!.GetValue<string>());
                    Assert.Equal("primary-uid", preconditions["uid"]!.GetValue<string>());
                }
                else
                {
                    await Assert.ThrowsAsync<InvalidDataException>(CheckRemaining);
                    Assert.Throws<InvalidDataException>(() => progress.Version("service:primary", next));
                    Assert.Throws<InvalidDataException>(() => progress.RequireSubset(client, ["service:discovery", "service:other"]));
                }
                Assert.Throws<InvalidDataException>(() => progress.Version("service:primary", next with { Identity = "wrong" }));
            }
            var savedPrimary = JsonSerializer.Deserialize(accepted.Receipt!, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)!;
            var detached = submitPrimary with { Provider = provider with { Instance = ProviderInstanceId.New() } };
            Assert.Throws<InvalidDataException>(() => InternalAdoptionTakeoverAction.Proof(detached));
            var reviewed = new OwnedObjectOrigin("adopted-service:primary", Guid.Parse(deployment.ToString()), managed,
                submitPrimary.Marker, 1, provider, earlier.ManagedTarget(submitPrimary), true);
            var submitted = earlier.Prepare(submitPrimary);
            Assert.Equal(new WorkloadObjectTarget("test", "Service", "installed-api-primary", "primary-uid"),
                earlier.DescribeOwnedObject(reviewed, submitted, accepted.Receipt!));
            foreach (var foreign in new[]
            {
                reviewed with { Managed = Guid.NewGuid() }, reviewed with { Marker = Guid.NewGuid() },
                reviewed with { Role = "adopted-service:discovery" }, reviewed with { Observed = false },
                reviewed with { Generation = 2 }
            })
                Assert.Throws<InvalidDataException>(() => earlier.DescribeOwnedObject(foreign, submitted, accepted.Receipt!));
            foreach (var invalid in new[]
            {
                savedPrimary with { Network = savedPrimary.Network! with { Addresses = null! } },
                savedPrimary with { Network = savedPrimary.Network! with { Families = null! } },
                savedPrimary with { Network = savedPrimary.Network! with { Ports = null! } },
                savedPrimary with { Network = savedPrimary.Network! with { Ports = [null!] } },
                savedPrimary with { Source = ConfirmationSource.Response },
                savedPrimary with { Retired = true }, savedPrimary with { Uid = "" }, savedPrimary with { Network = null }
            })
                Assert.Throws<InvalidDataException>(() => earlier.DescribeOwnedObject(reviewed, submitted,
                    JsonSerializer.Serialize(invalid, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)));
            var savedProof = savedPrimary.Intent.Baseline;
            var savedTarget = savedProof.Objects.Single(item => item.Role == savedPrimary.Intent.Role);
            foreach (var objects in new[]
            {
                savedProof.Objects.Append(savedTarget).ToArray(),
                savedProof.Objects.Select(item => item == savedTarget ? item with { Group = "foreign" } : item).ToArray(),
                savedProof.Objects.Select(item => item == savedTarget ? null! : item).ToArray()
            })
            {
                var altered = savedPrimary.Intent with { Baseline = savedProof with { Objects = objects } };
                Assert.Throws<InvalidDataException>(() => earlier.DescribeOwnedObject(reviewed,
                    JsonSerializer.Serialize(altered, AdoptionTakeoverJson.Default.AdoptionTakeoverIntent),
                    JsonSerializer.Serialize(savedPrimary with { Intent = altered }, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)));
            }
            var declaration = workload.Services.Single(item => item.Key == "primary");
            var previous = declaration with { Ports = declaration.Ports.SetItem("web", new(79, "web")) };
            var previousNetwork = savedPrimary.Network! with { Ports = [savedPrimary.Network!.Ports.Single() with { Port = 79 }] };
            var origin = active.ConfirmedFact!.CurrentCompanions![1] with
            {
                Payload = JsonSerializer.Serialize(savedPrimary with { Network = previousNetwork }, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)
            };
            var change = new NamedServiceUpdate("service:primary", declaration.Name, savedPrimary.Uid, receipt, savedPrimary.Intent.Ownership,
                previousNetwork, savedPrimary.Network!, previous, declaration, null);
            var transition = new WorkloadCompanionUpdate(change.Role, origin, new(NamedNetworkChanges.ServiceFormat,
                JsonSerializer.Serialize(change, NamedNetworkUpdateJson.Default.NamedServiceUpdate)))
            { TargetName = declaration.Name, TargetIdentity = change.Uid };
            var updating = first with
            {
                Key = new(deployment, DeploymentGeneration.Create(2), first.Key.OperationId),
                Marker = Guid.NewGuid(),
                Adoption = null,
                CompanionUpdate = transition,
                CompanionScope = new([active.ConfirmedFact.CurrentCompanions[0], origin], [transition])
            };
            var existing = primary.DeepClone().AsObject();
            existing["spec"]!["ports"]![0]!["port"] = 79;
            foreach (var fault in new[] { "recreated", "foreign", "drift", "valid" })
            {
                var sibling = live.DeepClone().AsObject();
                if (fault == "recreated") sibling["metadata"]!["uid"] = "recreated";
                var other = live.DeepClone().AsObject();
                other["metadata"]!["uid"] = "other-uid";
                other["metadata"]!["name"] = "other-name";
                var deployed = currentDeployment.DeepClone().AsObject();
                if (fault == "drift") deployed["spec"]!["selector"]!["matchExpressions"] =
                    JsonNode.Parse("""[{"key":"tier","operator":"Exists"}]"""u8);
                var api = new KernelTests.FakeApi((request, _) =>
                {
                    if (request.Method != HttpMethod.Get) return KernelTests.Reply(500);
                    if (request.RequestUri!.Segments.Last() == "ingresses")
                        return KernelTests.Reply(200, JsonNode.Parse("""{"metadata":{"resourceVersion":"14"},"items":[]}"""u8)!.AsObject());
                    return AdoptionPlanningTests.Inventory(request, deployed, fault == "foreign" ? [existing, sibling, other] : [existing, sibling])
                        ?? KernelTests.Reply(200, request.RequestUri.Segments.Last() == declaration.Name ? existing : deployed);
                });
                using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
                Task Plan() => NamedNetworkChanges.ObserveAsync(client, workload, [transition], WorkloadAcquisitionMode.Create, updating.CompanionScope.Current, default);
                if (fault == "valid") await Plan();
                else await Assert.ThrowsAsync<InvalidDataException>(Plan);
                var adapter = Handler(api);
                var effect = await adapter.ExecuteAsync(updating, adapter.Prepare(updating), default);
                Assert.Equal(fault == "valid" ? InternalActionOutcome.Uncertain : InternalActionOutcome.Refused, effect.Outcome);
                Assert.Equal(fault == "valid" ? 1 : 0, api.Bodies.Count);
            }
            return;
        }
        var otherLost = new KernelTests.FakeApi((request, _) => request.Method == HttpMethod.Get ? KernelTests.Reply(404) : KernelTests.Reply(500));
        var handler = Handler(lost);
        var firstIntent = handler.Prepare(first); var secondIntent = handler.Prepare(second);
        Assert.False(handler.Validate(second, firstIntent));
        Assert.Equal(InternalActionOutcome.Uncertain, (await handler.ExecuteAsync(first, firstIntent, default)).Outcome);
        Assert.Equal(InternalActionOutcome.Uncertain, (await Handler(otherLost).ExecuteAsync(second, secondIntent, default)).Outcome);
        Assert.Equal(new[] { "GET", "POST" }, lost.Methods);
        Assert.Equal(new[] { "GET", "POST" }, otherLost.Methods);
        var created = lost.Bodies.Concat(otherLost.Bodies).Select(body => JsonNode.Parse(body)!.AsObject()).ToArray();
        Assert.Equal("installed-api-primary", (string?)created[0]["metadata"]!["name"]);
        Assert.Equal("http", (string?)created[0]["spec"]!["ports"]!.AsArray().Single(port => (string?)port!["name"] == "http-local")!["targetPort"]);
        Assert.Equal("installed-api-http-discovery", (string?)created[1]["metadata"]!["name"]);
        created[0]["metadata"]!["uid"] = "primary-uid"; created[0]["spec"]!["clusterIP"] = "10.43.1.15";
        created[1]["metadata"]!["uid"] = "discovery-uid";
        var recovery = new KernelTests.FakeApi((_, _) => KernelTests.Reply(200, created[0]));
        var otherRecovery = new KernelTests.FakeApi((_, _) => KernelTests.Reply(200, created[1]));
        var restarted = Handler(recovery);
        var recoveredFirst = await restarted.ObserveAsync(first, firstIntent, default);
        var recoveredSecond = await Handler(otherRecovery).ObserveAsync(second, secondIntent, default);
        Assert.Equal(InternalActionOutcome.Confirmed, recoveredFirst.Outcome);
        Assert.Equal(InternalActionOutcome.Confirmed, recoveredSecond.Outcome);
        Assert.Equal("adopted-service:primary", restarted.ObjectConfirmation(first, firstIntent, recoveredFirst.Receipt!).Role);
        Assert.Equal("adopted-service:http-discovery", restarted.ObjectConfirmation(second, secondIntent, recoveredSecond.Receipt!).Role);
        Assert.False(restarted.ValidateReceipt(second, secondIntent, recoveredFirst.Receipt!, true));
        Assert.Equal(new[] { "GET" }, recovery.Methods);
        Assert.Equal(new[] { "GET" }, otherRecovery.Methods);

        // A generated selector does not authorize another Service with the saved name.
        var generated = DeploymentIntents.PrepareWithSelection(workload, Guid.Parse(deployment.ToString()), managed, 1, Guid.NewGuid(),
            null, null, null, proof);
        var obj = KernelTests.Object(generated);
        var confirmed = DeploymentObjects.Receipt(obj, generated, ConfirmationSource.Response);
        var scope = new WorkloadCompanionScope([
            new(managed, "adopted-service:primary", "service", 1, recoveredFirst.Receipt!, 1, first.Key.OperationId.Value),
            new(managed, "adopted-service:http-discovery", "service", 1, recoveredSecond.Receipt!, 1, second.Key.OperationId.Value)], []);
        created[0]["metadata"]!["resourceVersion"] = "51";
        created[1]["metadata"]!["resourceVersion"] = "52";
        foreach (var valid in new[] { false, true })
        {
            var peer = created[1].DeepClone().AsObject();
            if (!valid) peer["metadata"]!["uid"] = "swapped";
            var reads = new KernelTests.FakeApi((request, _) => AdoptionPlanningTests.Inventory(request, obj, created[0], peer)
                ?? KernelTests.Reply(200, obj));
            using var api = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, reads);
            Task Require() => NamedNetworkChanges.RequireServicesAsync(api, KubernetesJson.Deserialize<k8s.Models.V1Deployment>(obj.ToJsonString()),
                confirmed, scope, default);
            if (valid) await Require();
            else await Assert.ThrowsAsync<InvalidDataException>(Require);
            Assert.All(reads.Methods, method => Assert.Equal("GET", method));
        }
    }


    [Theory]
    [InlineData("missing-target", "service.target-port")]
    [InlineData("missing-service", "ingress.service-port")]
    [InlineData("missing-exposed-port", "ingress.service-port")]
    [InlineData("udp-ingress", "ingress.service-port")]
    [InlineData("duplicate-name", "name.collision")]
    public void Named_network_requires_exact_local_references_and_unique_physical_identity(string fault, string code)
    {
        var properties = JsonNode.Parse("""
            {"image":{"reference":"registry.example/app:v1"},"ports":{"http":{"containerPort":5005}},
             "services":{"one":{"type":"ClusterIP","ports":{"alias":{"port":80,"targetPort":"http"}}}},
             "ingresses":{"external":{"routes":[{"hostLabel":"orders","path":"/","serviceRef":"one","port":"alias"}]}}}
            """u8)!;
        switch (fault)
        {
            case "missing-target": properties["services"]!["one"]!["ports"]!["alias"]!["targetPort"] = "foreign"; break;
            case "missing-service": properties["ingresses"]!["external"]!["routes"]![0]!["serviceRef"] = "foreign"; break;
            case "missing-exposed-port": properties["ingresses"]!["external"]!["routes"]![0]!["port"] = "http"; break;
            case "udp-ingress": properties["ports"]!["http"]!["protocol"] = "UDP"; break;
            case "duplicate-name":
                properties["services"]!["one"]!["nameOverride"] = "same-name";
                properties["services"]!["two"] = properties["services"]!["one"]!.DeepClone();
                break;
        }
        Assert.Equal(code, Assert.Throws<WorkloadContractException>(() => PreparationTests.Resolve(properties.ToJsonString(), Placement)).Code);
    }

    [Fact]
    public void Named_maps_and_legacy_workload_roster_cannot_be_combined()
    {
        var error = Assert.Throws<WorkloadContractException>(() => KubernetesContract.DecodeWorkload("""
            {"image":{"reference":"registry.example/app:v1"},"services":{},"routes":[]}
            """u8.ToArray()));
        Assert.Equal("network.mixed-syntax", error.Code);
    }


    [Fact]
    public async Task Named_acquisition_preserves_exclusive_existing_selector_and_rechecks_before_effect()
    {
        var workload = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/app:v1"},"nameOverride":"installed-api","ports":{"http":{"containerPort":5005}},
             "services":{"primary":{"type":"ClusterIP","ports":{"http":{"port":5005}}}}}
            """, """{"namespace":"test"}""");
        var deployment = JsonNode.Parse("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"installed-api","namespace":"test","uid":"owner","resourceVersion":"5","generation":1},
             "spec":{"replicas":0,"selector":{"matchLabels":{"app":"installed","tier":"api"}},"template":{"metadata":{"labels":{"app":"installed","tier":"api"}},
             "spec":{"containers":[{"name":"app","image":"registry.example/app:v1","ports":[{"name":"http","containerPort":5005}]}]}}}}
            """u8)!.AsObject();
        var service = JsonNode.Parse("""
            {"apiVersion":"v1","kind":"Service","metadata":{"name":"installed-api-primary","namespace":"test","uid":"primary","resourceVersion":"1"},
             "spec":{"selector":{"app":"installed"},"clusterIP":"10.43.1.5","ports":[{"name":"http","port":5005,"targetPort":"http"}]}}
            """u8)!.AsObject();
        KernelTests.FakeApi Transport(bool competing) => new((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/deployments/installed-api", StringComparison.Ordinal)) return KernelTests.Reply(200, deployment);
            if (path.EndsWith("/services/installed-api-primary", StringComparison.Ordinal)) return KernelTests.Reply(200, service);
            var items = new JsonArray();
            if (path.EndsWith("/services", StringComparison.Ordinal)) items.Add(service.DeepClone());
            if (path.EndsWith("/deployments", StringComparison.Ordinal))
            {
                items.Add(deployment.DeepClone());
                if (competing)
                {
                    var peer = deployment.DeepClone();
                    peer["metadata"]!["name"] = "foreign"; peer["metadata"]!["uid"] = "foreign-owner";
                    items.Add(peer);
                }
            }
            return KernelTests.Reply(200, new JsonObject { ["metadata"] = new JsonObject { ["resourceVersion"] = "7" }, ["items"] = items });
        });
        var planApi = Transport(false);
        using var plan = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, planApi);
        var observed = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(plan, workload, WorkloadAcquisitionMode.AdoptOrCreate, default);
        var proof = KubernetesAdoptionObjects.Decode(observed.Proof);
        Assert.Equal(0, proof.Baseline!.Replicas);
        Assert.Equal("installed", Assert.Single(Assert.Single(proof.NamedServices!).ExclusiveSelector!).Value);
        Assert.Equal(2, proof.SelectorLabels!.Count);
        Assert.Equal("10.43.1.5", Assert.Single(Assert.Single(proof.NamedServices!).Service.Addresses));
        Assert.Equal(12, planApi.Methods.Count());
        var freshApi = Transport(true);
        using var fresh = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, freshApi);
        await Assert.ThrowsAsync<InvalidDataException>(() => KubernetesAdoptionObjects.RequireExclusivityAsync(fresh, proof, default));
        Assert.All(freshApi.Methods, method => Assert.Equal("GET", method));
    }


    [Fact]
    public void Named_network_diff_is_per_member_with_no_implicit_replacement()
    {
        var previous = Target();
        var target = ResolveSuccessor("""
            {"image":{"reference":"registry.example/app:v1"},"nameOverride":"installed-api",
             "ports":{"http":{"containerPort":5005},"grpc":{"containerPort":5006}},
             "services":{"primary":{"type":"ClusterIP","ports":{"http-local":{"port":81,"targetPort":"http"},"grpc-local":{"port":5006,"targetPort":"grpc"}}},
             "http-discovery":{"type":"Headless","ports":{"http":{"port":5005}}},
             "metrics":{"type":"ClusterIP","ports":{"http":{"port":5005}}}},
             "ingresses":{"external":{"routes":[{"hostLabel":"orders","path":"/","serviceRef":"primary","port":"http-local"}]}}}
            """);
        Assert.Equal(new[]
        {
            new NamedNetworkChange("ingress:external", "installed-api-external", NamedNetworkAction.Unchanged),
            new NamedNetworkChange("service:grpc-discovery", "installed-api-grpc-discovery", NamedNetworkAction.Retire),
            new NamedNetworkChange("service:http-discovery", "installed-api-http-discovery", NamedNetworkAction.Unchanged),
            new NamedNetworkChange("service:metrics", "installed-api-metrics", NamedNetworkAction.Create),
            new NamedNetworkChange("service:primary", "installed-api-primary", NamedNetworkAction.Update)
        }, NamedNetworkChanges.Capture(previous, target));
        Assert.Throws<InvalidDataException>(() => NamedNetworkChanges.Capture(previous,
            target with { Services = target.Services.Select(item => item.Key == "primary" ? item with { Name = "renamed" } : item).ToImmutableArray() }));
        Assert.Throws<InvalidDataException>(() => NamedNetworkChanges.Capture(previous,
            target with { Services = target.Services.Select(item => item.Key == "primary" ? item with { Headless = true } : item).ToImmutableArray() }));

        EffectiveWorkload ResolveSuccessor(string properties)
        {
            _ = PreparationTests.Resolve(properties, Placement, out var manifest);
            var provider = previous.Provider;
            return Assert.Single(KubernetesWorkloadPlanner.Resolve(manifest, ApplicationVersion.Create("1.0.0"),
                new ExactProviderResolutionSet(manifest, provider.Environment, [provider]),
                new PlacementInputs([previous.Placement], [new(new(provider.Environment, provider.Alias), previous.Placement.Declaration.Reference)])));
        }
    }

}
