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
        {"apiVersion":"v1","kind":"Service","metadata":{"name":"installed-api","namespace":"test","uid":"original-service","resourceVersion":"3"},
         "spec":{"clusterIP":"10.43.1.5","clusterIPs":["10.43.1.5"],"ipFamilies":["IPv4"],"ipFamilyPolicy":"SingleStack",
         "selector":{"app":"installed"},"ports":[{"name":"web","port":80,"targetPort":"web"}]}}
        """);

    private static V1Ingress Ingress() => KubernetesJson.Deserialize<V1Ingress>("""
        {"apiVersion":"networking.k8s.io/v1","kind":"Ingress","metadata":{"name":"installed-api","namespace":"test","uid":"original-ingress"},
         "spec":{"ingressClassName":"private","tls":[{"hosts":["orders.example.test"],"secretName":"existing-tls"}],
          "rules":[{"host":"orders.example.test","http":{"paths":[{"path":"/","pathType":"Prefix","backend":{"service":{"name":"installed-api","port":{"number":80}}}}]}}]}}
        """);

    internal static HttpResponseMessage? Inventory(HttpRequestMessage request, JsonObject? deployment = null, params JsonObject[] services)
    {
        if (!request.RequestUri!.Query.Contains("limit=512", StringComparison.Ordinal)) return null;
        var items = new JsonArray();
        switch (request.RequestUri.Segments.Last())
        {
            case "deployments":
                if (deployment is not null) items.Add(deployment.DeepClone());
                break;
            case "services":
                foreach (var service in services) items.Add(service.DeepClone());
                break;
            case "replicasets" or "pods" or "statefulsets" or "daemonsets" or "jobs" or "cronjobs" or "replicationcontrollers":
                break;
            default: throw new InvalidOperationException();
        }
        return KernelTests.Reply(200, new JsonObject { ["metadata"] = new JsonObject { ["resourceVersion"] = "9" }, ["items"] = items });
    }

    [Fact]
    public async Task Release_vacancy_protects_the_old_controller_and_all_runtime_account_recipients()
    {
        foreach (var scenario in new[] { "other", "pods", "replicasets", "deployments", "cronjobs", "old-set", "old-pod", "partial", "generic",
            "alias", "contradiction", "null" })
        {
            var family = scenario switch
            {
                "other" or "partial" or "old-pod" or "generic" or "alias" or "null" => "pods",
                "contradiction" => "deployments",
                "old-set" => "replicasets",
                _ => scenario
            };
            var api = new KernelTests.FakeApi((request, _) =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                if (request.RequestUri!.AbsolutePath.EndsWith("/deployments/worker", StringComparison.Ordinal))
                    return scenario == "generic" ? KernelTests.Reply(404) : KernelTests.Reply(404, JsonNode.Parse("""
                        {"apiVersion":"v1","kind":"Status","status":"Failure","reason":"NotFound","code":404,
                         "details":{"name":"worker","kind":"deployments","group":"apps"}}
                        """u8)!.AsObject());
                if (request.RequestUri.Segments.Last() != family) return Inventory(request) ?? KernelTests.Reply(404);
                Assert.Contains("limit=512", request.RequestUri.Query, StringComparison.Ordinal);
                var item = JsonNode.Parse("""
                    {"metadata":{"name":"peer","namespace":"test","uid":"peer-uid","labels":{"app":"peer"}},
                     "spec":{"containers":[{"name":"main","image":"peer"}]}}
                    """u8)!.AsObject();
                item["spec"]!["serviceAccountName"] = scenario is "other" or "old-set" or "partial" or "generic" ? "peer-runtime" : "worker-runtime";
                if (scenario == "null")
                    return KernelTests.Reply(200, JsonNode.Parse("""{"metadata":{"resourceVersion":"9"},"items":[null]}"""u8)!.AsObject());
                if (scenario is "alias" or "contradiction")
                {
                    item["spec"]!["serviceAccount"] = "worker-runtime";
                    item["spec"]!["serviceAccountName"] = scenario == "alias" ? null : "peer-runtime";
                }
                if (scenario == "old-pod")
                {
                    item["metadata"]!["labels"]![DeploymentIntents.ManagedKey] = "retiring";
                    item["spec"]!["serviceAccountName"] = "default";
                }
                if (family != "pods")
                {
                    var template = item.DeepClone();
                    var spec = new JsonObject
                    {
                        ["template"] = template,
                        ["selector"] = JsonNode.Parse("""{"matchLabels":{"app":"peer"}}"""u8)
                    };
                    item["spec"] = family == "cronjobs" ? new JsonObject { ["jobTemplate"] = new JsonObject { ["spec"] = spec } } : spec;
                }
                if (scenario == "old-set")
                    item["metadata"]!["ownerReferences"] = JsonNode.Parse("""
                        [{"apiVersion":"apps/v1","kind":"Deployment","uid":"worker-uid","name":"worker","controller":true}]
                        """u8);
                var metadata = new JsonObject { ["resourceVersion"] = "9" };
                if (scenario == "partial") metadata["continue"] = "next";
                return KernelTests.Reply(200, new JsonObject { ["metadata"] = metadata, ["items"] = new JsonArray(item) });
            });
            using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
            var selector = new Dictionary<string, string> { ["app"] = "worker" };
            Task Require() => NamedServiceExclusivity.RequireRetiredAsync(client, "test", "worker", "worker-uid",
                scenario == "old-pod" ? null : "worker-runtime", selector,
                new Dictionary<string, string>(selector) { [DeploymentIntents.ManagedKey] = "retiring" }, default);
            if (scenario == "other") await Require();
            else await Assert.ThrowsAsync<InvalidDataException>(Require);
        }
    }

    [Fact]
    public async Task Ordinary_adoption_refuses_legacy_tier_removal_without_writing_any_object()
    {
        var workload = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/app:v1"},"nameOverride":"installed-api",
             "selector":{"app":"orders"},"ports":{"web":{"containerPort":8080}}}
            """, """{"namespace":"test","service":{"enabled":true},"headlessService":{"enabled":true}}""");
        var old = Deployment();
        old.Spec.Selector.MatchLabels["app"] = "orders";
        old.Spec.Selector.MatchLabels["tier"] = "backend";
        old.Spec.Template.Metadata.Labels = new Dictionary<string, string>(old.Spec.Selector.MatchLabels);
        old.Spec.Template.Spec.Containers.RemoveAt(1);
        old.Spec.Template.Spec.Containers[0].Env = null;
        var deployment = DeploymentObjects.Read(old);
        var pristine = deployment.DeepClone();
        var service = Service();
        service.Spec.Selector["app"] = "orders";
        service.Spec.Ports[0].Port = 8080;
        var ordinary = JsonNode.Parse(KubernetesJson.Serialize(service))!.AsObject();
        service.Metadata.Name += "-headless";
        service.Metadata.Uid = "original-headless";
        service.Spec.ClusterIP = "None";
        service.Spec.ClusterIPs = ["None"];
        var headless = JsonNode.Parse(KubernetesJson.Serialize(service))!.AsObject();
        var scenario = "";
        var deploymentReads = 0;
        var api = new KernelTests.FakeApi((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/deployments/installed-api", StringComparison.Ordinal) &&
                ++deploymentReads == 2 && scenario == "stale")
            {
                var changed = deployment.DeepClone().AsObject();
                changed["metadata"]!["resourceVersion"] = "2";
                return KernelTests.Reply(200, changed);
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/services", StringComparison.Ordinal))
            {
                if (scenario == "forbidden") return KernelTests.Reply(403);
                if (scenario == "overlap")
                {
                    var other = ordinary.DeepClone().AsObject();
                    other["metadata"]!["name"] = "foreign";
                    other["metadata"]!["uid"] = "foreign";
                    return Inventory(request, deployment, ordinary, headless, other)!;
                }
            }
            var inventory = Inventory(request, deployment, ordinary, headless);
            if (inventory is not null) return inventory;
            var path = request.RequestUri!.AbsolutePath;
            return path.EndsWith("/deployments/installed-api", StringComparison.Ordinal) ? KernelTests.Reply(200, deployment) :
                path.EndsWith("/services/installed-api", StringComparison.Ordinal) ? KernelTests.Reply(200, ordinary) :
                path.EndsWith("/services/installed-api-headless", StringComparison.Ordinal) ? KernelTests.Reply(200, headless) :
                KernelTests.Reply(404);
        });
        using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
        foreach (var fault in new[] { "missing-port", "missing-main", "duplicate-main", "forbidden", "overlap", "stale", "broken-port", "missing-version", "foreign", "tier", "compatible" })
        {
            scenario = fault;
            deployment = pristine.DeepClone().AsObject();
            var containers = deployment["spec"]!["template"]!["spec"]!["containers"]!.AsArray();
            if (fault == "missing-port") containers[0]!.AsObject().Remove("ports");
            if (fault == "missing-main") containers[0]!["name"] = "other";
            if (fault == "duplicate-main") containers.Add(containers[0]!.DeepClone());
            var original = deployment.ToJsonString();
            deploymentReads = 0;
            api.Methods.Clear();
            headless["spec"]!["ports"]![0]!["targetPort"] = fault == "broken-port" ? "missing" : "web";
            headless["metadata"]!["resourceVersion"] = fault == "missing-version" ? null : "3";
            headless["metadata"]!["labels"] = fault == "foreign" ? new JsonObject { [DeploymentIntents.OwnerKey] = "foreign" } : null;
            headless["spec"]!["selector"] = fault == "tier" ? new JsonObject { ["tier"] = "backend" } : new JsonObject { ["app"] = "orders" };
            var error = await Record.ExceptionAsync(() => KubernetesAdoptionPlanning.ObserveAcquisitionAsync(
                client, workload, WorkloadAcquisitionMode.AdoptOrCreate, default));
            Assert.NotEmpty(api.Methods);
            Assert.All(api.Methods, method => Assert.Equal("GET", method));
            Assert.Equal(original, deployment.ToJsonString());
            if (fault == "compatible")
                Assert.Equal(WorkloadUpdateRefusal.ImmutableSelectorMismatch, Assert.IsType<WorkloadUpdateRefusedException>(error).Reason);
            else Assert.IsType<InvalidDataException>(error);
            if (fault is "compatible" or "stale") Assert.Equal(2, deploymentReads);
        }
    }

    [Fact]
    public async Task Replacement_preflight_authenticates_the_namespace_and_pins_real_handoffs_without_secret_reads()
    {
        var workload = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/app:v1"},"nameOverride":"installed-api",
             "selector":{"app":"orders"},"ports":{"web":{"containerPort":8080}},
             "env":{"TOKEN":{"secretKey":{"name":"existing","key":"token"}}},
             "volumes":{"data":{"persistentVolumeClaim":{"name":"orders-data"}}},
             "mounts":[{"volume":"data","mountPath":"/var/data"}]}
            """, """{"namespace":"test","service":{"enabled":true},"headlessService":{"enabled":true}}""", out var manifest);
        var old = JsonNode.Parse("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"installed-api","namespace":"test","uid":"original","resourceVersion":"42"},
             "spec":{"selector":{"matchLabels":{"app":"orders","tier":"backend"}},
              "template":{"metadata":{"labels":{"app":"orders","tier":"backend"}},
               "spec":{"containers":[{"name":"app","image":"registry.example/app:v1","ports":[{"name":"web","containerPort":8080}],
                  "env":[{"name":"TOKEN","valueFrom":{"secretKeyRef":{"name":"existing","key":"token"}}}],
                  "volumeMounts":[{"name":"data","mountPath":"/var/data"}]}],
                  "volumes":[{"name":"data","persistentVolumeClaim":{"claimName":"orders-data"}}]}}}}
            """u8)!.AsObject();
        var service = Service();
        service.Spec.Selector["app"] = "orders";
        service.Spec.Ports[0].Port = 8080;
        var ordinary = JsonNode.Parse(KubernetesJson.Serialize(service))!.AsObject();
        service.Metadata.Name += "-headless";
        service.Metadata.Uid = "original-headless";
        service.Spec.ClusterIP = "None";
        service.Spec.ClusterIPs = ["None"];
        var headless = JsonNode.Parse(KubernetesJson.Serialize(service))!.AsObject();
        foreach (var fault in new[] { "safe", "injected", "token-path", "host-network", "anonymous", "denied", "namespace", "hpa", "extra", "tier", "unmodeled", "missing", "foreign", "overlap" })
        {
            var deployment = old.DeepClone().AsObject();
            var main = deployment["spec"]!["template"]!["spec"]!["containers"]![0]!;
            if (fault == "extra") main["env"]!.AsArray().Add(new JsonObject { ["name"] = "OTHER", ["value"] = "synthetic-private" });
            if (fault == "unmodeled") main["unknownWireField"] = "synthetic-private";
            if (fault == "missing") main.AsObject().Remove("env");
            if (fault == "foreign") deployment["metadata"]!["labels"] = new JsonObject { [DeploymentIntents.OwnerKey] = "foreign" };
            headless["spec"]!["selector"] = fault == "tier" ? new JsonObject { ["tier"] = "backend" } : new JsonObject { ["app"] = "orders" };
            var original = deployment.ToJsonString();
            var writes = 0;
            var reads = new List<string>();
            var gone = false;
            var remnant = "";
            var namespaceChanged = false;
            var claimChanged = false;
            var readOnly = false;
            JsonObject? recreated = null;
            HttpResponseMessage Reply(HttpRequestMessage request, int _)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (request.Method == HttpMethod.Post && path.EndsWith("/deployments", StringComparison.Ordinal))
                {
                    writes++;
                    Assert.True(gone);
                    Assert.Null(recreated);
                    recreated = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
                    var metadata = recreated["metadata"]!;
                    metadata["uid"] = "new-uid";
                    metadata["resourceVersion"] = "45";
                    metadata["generation"] = 1;
                    recreated["spec"]!["template"]!["spec"]!["containers"]![0]!["env"]!.AsArray()
                        .Add(new JsonObject { ["name"] = "OTHER", ["value"] = "synthetic-private" });
                    return KernelTests.Reply(201, recreated);
                }
                if (request.Method == HttpMethod.Delete)
                {
                    writes++;
                    Assert.Equal("/apis/apps/v1/namespaces/test/deployments/installed-api", path);
                    var command = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!;
                    Assert.Equal("Foreground", (string?)command["propagationPolicy"]);
                    Assert.Equal("original", (string?)command["preconditions"]!["uid"]);
                    Assert.Equal("42", (string?)command["preconditions"]!["resourceVersion"]);
                    gone = true;
                    throw new HttpRequestException("Acknowledgement lost.");
                }
                if (request.Method == HttpMethod.Post && path.EndsWith("/selfsubjectreviews", StringComparison.Ordinal))
                    return KernelTests.Reply(201, new JsonObject
                    {
                        ["status"] = new JsonObject
                        {
                            ["userInfo"] =
                        new JsonObject { ["username"] = fault == "anonymous" ? "system:anonymous" : "operator" }
                        }
                    });
                if (request.Method == HttpMethod.Post && path.EndsWith("/selfsubjectaccessreviews", StringComparison.Ordinal))
                    return KernelTests.Reply(201, new JsonObject { ["status"] = new JsonObject { ["allowed"] = fault != "denied" && !readOnly } });
                if (request.Method != HttpMethod.Get) writes++;
                reads.Add(path);
                if (path == "/api/v1/namespaces/test/persistentvolumeclaims/orders-data")
                {
                    var claim = JsonNode.Parse("""
                        {"metadata":{"namespace":"test","name":"orders-data","resourceVersion":"28","uid":"original-claim"},
                         "spec":{"volumeName":"existing-data"},"status":{"phase":"Bound"}}
                        """u8)!;
                    if (claimChanged) claim["metadata"]!["uid"] = "other-claim";
                    return KernelTests.Reply(200, claim.AsObject());
                }
                if (path == "/api/v1/namespaces/test") return KernelTests.Reply(200, new JsonObject
                {
                    ["metadata"] = new JsonObject { ["name"] = "test", ["uid"] = fault == "namespace" ? null : namespaceChanged ? "recreated" : "ns-uid" },
                    ["status"] = new JsonObject { ["phase"] = "Active" }
                });
                if (path.EndsWith("/horizontalpodautoscalers", StringComparison.Ordinal))
                    return KernelTests.Reply(200, new JsonObject
                    {
                        ["metadata"] = new JsonObject { ["resourceVersion"] = "11" },
                        ["items"] = fault == "hpa" ? new JsonArray(new JsonObject()) : new JsonArray()
                    });
                if (!gone && fault is "safe" or "injected" or "token-path" or "host-network" && (path.EndsWith("/replicasets", StringComparison.Ordinal) ||
                    path.EndsWith("/pods", StringComparison.Ordinal)))
                {
                    var set = path.EndsWith("/replicasets", StringComparison.Ordinal);
                    var member = deployment["spec"]!["template"]!.DeepClone();
                    var metadata = member["metadata"]!;
                    metadata["name"] = set ? "owned-rs" : "owned-pod";
                    metadata["uid"] = set ? "owned-rs" : "owned-pod";
                    metadata["namespace"] = "test";
                    metadata["ownerReferences"] = new JsonArray(new JsonObject
                    {
                        ["apiVersion"] = "apps/v1",
                        ["kind"] = set ? "Deployment" : "ReplicaSet",
                        ["name"] = set ? "installed-api" : "owned-rs",
                        ["uid"] = set ? "original" : "owned-rs",
                        ["controller"] = true
                    });
                    if (set) member["spec"] = deployment["spec"]!.DeepClone();
                    else if (fault == "host-network") member["spec"]!["hostNetwork"] = true;
                    else if (fault is "safe" or "token-path")
                    {
                        var projection = JsonNode.Parse("""
                            {"defaultMode":420,"sources":[{"serviceAccountToken":{"expirationSeconds":3607,"path":"token"}},
                            {"configMap":{"name":"kube-root-ca.crt","items":[{"key":"ca.crt","path":"ca.crt"}]}},
                            {"downwardAPI":{"items":[{"path":"namespace","fieldRef":{"apiVersion":"v1","fieldPath":"metadata.namespace"}}]}}]}
                            """u8)!;
                        if (fault == "token-path") projection["sources"]![1]!["configMap"]!["items"]![0]!["path"] = "elsewhere";
                        member["spec"]!["enableServiceLinks"] = true;
                        member["spec"]!["volumes"]!.AsArray().Add(new JsonObject { ["name"] = "kube-api-access-abcde", ["projected"] = projection });
                        member["spec"]!["containers"]![0]!["volumeMounts"]!.AsArray().Add(JsonNode.Parse("""
                            {"name":"kube-api-access-abcde","readOnly":true,"mountPath":"/var/run/secrets/kubernetes.io/serviceaccount"}
                            """u8));
                    }
                    else if (fault == "injected")
                        member["spec"]!["containers"]!.AsArray().Add(new JsonObject { ["name"] = "extra", ["image"] = "other" });
                    return KernelTests.Reply(200, new JsonObject
                    {
                        ["metadata"] = new JsonObject { ["resourceVersion"] = "12" },
                        ["items"] = new JsonArray(member)
                    });
                }
                if (remnant != "" && path.EndsWith("/" + remnant, StringComparison.Ordinal))
                {
                    var item = JsonNode.Parse("""
                        {"metadata":{"name":"leftover","namespace":"test","uid":"old-child","labels":{"previous":"yes"}},
                         "spec":{"selector":{"matchLabels":{"previous":"yes"}},"template":{"metadata":{"labels":{"previous":"yes"}}}}}
                        """u8)!;
                    if (remnant == "replicasets")
                    {
                        item["metadata"]!["ownerReferences"] = JsonNode.Parse("""
                            [{"apiVersion":"apps/v1","kind":"Deployment","uid":"original","name":"installed-api","controller":true}]
                            """u8);
                    }
                    else item.AsObject().Remove("spec");
                    return KernelTests.Reply(200, new JsonObject
                    {
                        ["metadata"] = new JsonObject { ["resourceVersion"] = "12" },
                        ["items"] = new JsonArray(item)
                    });
                }
                if (fault == "overlap" && path.EndsWith("/services", StringComparison.Ordinal))
                {
                    var other = ordinary.DeepClone().AsObject();
                    other["metadata"]!["name"] = "foreign";
                    other["metadata"]!["uid"] = "foreign";
                    return Inventory(request, deployment, ordinary, headless, other)!;
                }
                return Inventory(request, gone ? recreated : deployment, ordinary, headless) ??
                    (path.EndsWith("/deployments/installed-api", StringComparison.Ordinal) ? gone ? recreated is null ? KernelTests.Reply(404) : KernelTests.Reply(200, recreated) : KernelTests.Reply(200, deployment) :
                     path.EndsWith("/services/installed-api", StringComparison.Ordinal) ? KernelTests.Reply(200, ordinary) :
                     path.EndsWith("/services/installed-api-headless", StringComparison.Ordinal) ? KernelTests.Reply(200, headless) : KernelTests.Reply(404));
            }
            k8s.Kubernetes Connect() => new(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, new KernelTests.FakeApi(Reply));
            using var client = Connect();
            Task<ObservedWorkloadAcquisition> Observe() => KubernetesAdoptionPlanning.ObserveAcquisitionAsync(
                client, workload, WorkloadAcquisitionMode.AdoptOrCreate, default, new("https://fixture.invalid/", "component"));
            if (fault == "safe")
            {
                var result = await Observe();
                Assert.Contains("ns-uid", result.Proof.Json);
                Assert.Contains("original-headless", result.Proof.Json);
                Assert.Contains("original-service", result.Proof.Json);
                Assert.Contains("42", result.Proof.Json);
                Assert.Contains("secret", result.Proof.Json, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(AdoptionObjectAction.Replace, result.Member.Objects.Single(o => o.Role == "deployment").Action);
                var proof = KubernetesAdoptionObjects.Decode(result.Proof);
                var owner = new AdoptionOwnership(Guid.CreateVersion7(), Guid.NewGuid(), 1, Guid.NewGuid());
                var takeover = new AdoptionTakeoverIntent(1, "service", proof, owner);
                await KubernetesAdoptionObjects.RequireExclusivityAsync(client, proof, default, effect: takeover);
                deployment["metadata"]!["resourceVersion"] = "43";
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    KubernetesAdoptionObjects.RequireExclusivityAsync(client, proof, default, effect: takeover));
                deployment["metadata"]!["resourceVersion"] = "42";
                var placement = new KubernetesPlacementCodec().Decode("""
                    {"apiVersion":"haby.dev/v1alpha1","kind":"KubernetesPlacement","metadata":{"name":"standard","revision":1},
                     "spec":{"namespace":"test","service":{"enabled":true},"headlessService":{"enabled":true}}}
                    """u8.ToArray());
                var provider = workload.Provider with { Placement = InternalPlacementInput.Encode(Guid.NewGuid(), placement) };
                var revision = ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1));
                var scopes = ConfigurationPlanningSnapshot.Targets(manifest).Select(target => new ConfigurationPlanningScope(target, null, new(target, [])));
                var inputs = new DurablePlanningInputs(provider.Environment, EnvironmentId.Create("test"), revision,
                    new ExactProviderResolutionSet(manifest, provider.Environment, [provider]))
                {
                    Acquisitions = new([], new([result.Member])),
                    Configuration = ConfigurationPlanningSnapshot.Prepare(revision, manifest, scopes, []).Snapshot
                };
                var configuration = new KubernetesProviderConfigurationCodec().Encode(new(new Uri("https://fixture.invalid"),
                    null, new(SecretId.New(), SecretVersionId.New()), null, null));
                var receipts = new Dictionary<string, string>();
                var context = new InternalActionContext(new(ApplicationDeploymentId.Parse(owner.Owner.ToString()), DeploymentGeneration.Create(1),
                    OperationId.Create("replacement-target")), inputs, workload.Input, provider, configuration, "1.0.0", Guid.NewGuid(), owner.Managed,
                    placement, Adoption: result.Proof, AdoptionReceipts: receipts);
                DeploymentIntent Recreate() => InternalDeploymentAction.AdoptionIntent(context, workload, null);
                Assert.Throws<InvalidDataException>(() => Recreate());
                var removed = new AdoptionTakeoverReceipt(new AdoptionTakeoverIntent(1, "replacement-delete", proof, owner),
                    "original", ConfirmationSource.Observation, Retired: true);
                string Receipt(AdoptionTakeoverReceipt value) => JsonSerializer.Serialize(value, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
                receipts.Add("replacement-delete", Receipt(removed with { Uid = "foreign" }));
                Assert.Throws<InvalidDataException>(() => Recreate());
                receipts["replacement-delete"] = Receipt(removed);
                var recreate = Recreate();
                Assert.Null(recreate.ExpectedUid);
                Assert.Equal("orders", Assert.Single(recreate.CreateSelector!).Value);
                Assert.False(recreate.AdoptsObject);

                receipts.Clear();
                foreach (var (role, current, network) in new[] { ("service", ordinary, proof.Service), ("headless", headless, proof.Headless) })
                {
                    var binding = owner with { Operation = Guid.NewGuid() };
                    current["metadata"]!["labels"] = new JsonObject
                    {
                        [DeploymentIntents.OwnerKey] = owner.Owner.ToString("N"),
                        [DeploymentIntents.ManagedKey] = owner.Managed.ToString("N")
                    };
                    current["metadata"]!["annotations"] = new JsonObject
                    {
                        [DeploymentIntents.OperationKey] = binding.Operation.ToString("N"),
                        [DeploymentIntents.GenerationKey] = "1"
                    };
                    receipts[role] = Receipt(new(new(1, role, proof, binding),
                        current["metadata"]!["uid"]!.GetValue<string>(), ConfirmationSource.Response, network));
                }
                var deleting = context with { Marker = owner.Operation };
                var deletion = new InternalReplacementDelete(null!, _ => ValueTask.FromResult(new KernelClient(Connect())));
                var payload = deletion.Prepare(deleting);
                Assert.False(deletion.Validate(deleting with { Marker = Guid.Empty },
                    payload.Replace(owner.Operation.ToString(), Guid.Empty.ToString(), StringComparison.Ordinal)));
                Assert.Equal(result.Proof, (await ReplacementPreflight.ObserveProgressAsync(client, new(deleting, receipts), default)).Proof);
                deployment["metadata"]!["resourceVersion"] = "43";
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    ReplacementPreflight.ObserveProgressAsync(client, new(deleting, receipts), default));
                Assert.Equal(InternalActionOutcome.Refused, (await deletion.ExecuteAsync(deleting, payload, default)).Outcome);
                Assert.Equal(0, writes);
                deployment["metadata"]!["resourceVersion"] = "42";
                Assert.Equal(InternalActionOutcome.Uncertain, (await deletion.ExecuteAsync(deleting, payload, default)).Outcome);
                Assert.Equal(1, writes);
                readOnly = true;
                remnant = "replicasets";
                Assert.Equal(InternalActionOutcome.NotConfirmed, (await deletion.ObserveAsync(deleting, payload, default)).Outcome);
                remnant = "";
                var confirmed = await deletion.ObserveAsync(deleting, payload, default);
                Assert.Equal(InternalActionOutcome.Confirmed, confirmed.Outcome);
                Assert.True(deletion.ValidateReceipt(deleting, payload, confirmed.Receipt!, true));
                Assert.Equal(1, writes);
                receipts.Add(WorkloadAdoptionAction.Delete, confirmed.Receipt!);
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    ReplacementPreflight.ObserveProgressAsync(client, new(deleting, receipts), default));
                readOnly = false;
                Assert.Equal(result.Proof, (await ReplacementPreflight.ObserveProgressAsync(client, new(deleting, receipts), default)).Proof);
                Assert.Null(Recreate().ExpectedUid);
                var disjoint = proof with
                {
                    Replacement = proof.Replacement! with
                    {
                        OldSelector = proof.Replacement.OldSelector.Clear().Add("previous", "yes")
                    }
                };
                remnant = "pods";
                await Assert.ThrowsAsync<InvalidDataException>(() => KubernetesAdoptionObjects.RequireExclusivityAsync(client,
                    disjoint, default, createdDeployment: owner, receipts: receipts, requireVacancy: true));
                remnant = "";
                var verify = new InternalDeploymentAction(null!, adoption: true).VerifyAdoption(context)!;
                await verify(client, default);
                namespaceChanged = true;
                await Assert.ThrowsAsync<InvalidDataException>(() => verify(client, default));
                namespaceChanged = false;
                var creator = new InternalDeploymentAction(null!, connection =>
                    new(connection.Binding, _ => ValueTask.FromResult(new KernelClient(Connect()))), adoption: true);
                var createIntent = creator.Prepare(context);
                var admitted = await creator.ExecuteAsync(context, createIntent, default);
                Assert.Equal(InternalActionOutcome.Uncertain, admitted.Outcome);
                Assert.NotNull(recreated);
                Assert.NotEqual(InternalActionOutcome.Confirmed, (await creator.ObserveAsync(context, createIntent, default)).Outcome);
                recreated["spec"]!["template"]!["spec"]!["containers"]![0]!["env"]!.AsArray().RemoveAt(1);
                claimChanged = true;
                Assert.NotEqual(InternalActionOutcome.Confirmed, (await creator.ObserveAsync(context, createIntent, default)).Outcome);
                claimChanged = false;
                var observed = await creator.ObserveAsync(context, createIntent, default);
                Assert.Equal(InternalActionOutcome.Confirmed, observed.Outcome);
                Assert.True(creator.ValidateReceipt(context, createIntent, observed.Receipt!, true));
                Assert.Equal("new-uid", DeploymentIntents.DecodeReceipt(observed.Receipt!).Uid);
                readOnly = true;
                receipts["target"] = observed.Receipt!;
                Assert.Equal(result.Proof, (await ReplacementPreflight.ObserveProgressAsync(client, new(context, receipts), default)).Proof);
            }
            else
            {
                var refused = await Assert.ThrowsAsync<InvalidDataException>(Observe);
                Assert.DoesNotContain("synthetic-private", refused.Message);
            }
            Assert.DoesNotContain(reads, path => path.Contains("secrets") || path.Contains("kube-system"));
            Assert.Equal(fault == "safe" ? 2 : 0, writes);
            Assert.Equal(original, deployment.ToJsonString());
            ordinary["metadata"]!.AsObject().Remove("labels");
            ordinary["metadata"]!.AsObject().Remove("annotations");
            headless["metadata"]!.AsObject().Remove("labels");
            headless["metadata"]!.AsObject().Remove("annotations");
        }
    }

    [Fact]
    public void Replacement_projects_new_selector_and_preserves_exact_routes_but_cannot_drop_inputs()
    {
        var workload = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/app:v1"},"nameOverride":"installed-api",
             "selector":{"app":"orders"},"ports":{"web":{"containerPort":8080}}}
            """, """{"namespace":"test","service":{"enabled":true},"headlessService":{"enabled":true}}""");
        var request = Request(workload) with
        {
            Objects = [new("deployment", AdoptionObjectAction.Replace), new("service", AdoptionObjectAction.Adopt),
                new("headless", AdoptionObjectAction.Adopt)]
        };
        var service = Service();
        service.Spec.Selector["app"] = "orders";
        service.Spec.Ports[0].Port = 8080;
        var headless = KubernetesJson.Deserialize<V1Service>(KubernetesJson.Serialize(service));
        headless.Metadata.Name += "-headless";
        headless.Metadata.Uid = "original-headless";
        headless.Spec.ClusterIP = "None";
        headless.Spec.ClusterIPs = ["None"];
        var old = Deployment();
        old.Spec.Selector.MatchLabels["app"] = "orders";
        old.Spec.Selector.MatchLabels["tier"] = "backend";
        old.Spec.Template.Metadata.Labels = new Dictionary<string, string>(old.Spec.Selector.MatchLabels);
        old.Spec.Template.Spec.Containers.RemoveAt(1);
        var main = old.Spec.Template.Spec.Containers[0];
        main.Env = null;
        KubernetesAdoptionProof Project() => KubernetesAdoptionPlanning.Project(workload, request, old, service, null, false, headless);
        var proof = Project();
        Assert.Equal("orders", Assert.Single(proof.SelectorLabels!).Value);
        Assert.NotEqual(proof.Baseline!.Selector, proof.Target.Selector);
        Assert.Equal(AdoptionObjectAction.Replace, proof.Objects.Single(o => o.Uid == "original-deployment").Action);
        Assert.Equal("original-service", proof.Objects.Single(o => o.Role == "service").Uid);
        Assert.Equal("original-headless", proof.Objects.Single(o => o.Role == "headless").Uid);
        Assert.Equal("10.43.1.5", Assert.Single(proof.Service!.Addresses));
        Assert.Equal("None", Assert.Single(proof.Headless!.Addresses));
        Assert.Equal("web", Assert.Single(proof.Service.Ports).Target);
        headless.Spec.Selector["tier"] = "backend";
        Assert.Throws<InvalidDataException>(() => Project());
        var retained = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/app:v1"},"nameOverride":"installed-api",
             "selector":{"app":"orders"},"labels":{"tier":"backend"},"ports":{"web":{"containerPort":8080}}}
            """, """{"namespace":"test","service":{"enabled":true},"headlessService":{"enabled":true}}""");
        var retainedRequest = Request(retained) with { Objects = request.Objects };
        var pinned = KubernetesAdoptionPlanning.Project(retained, retainedRequest, old, service, null, false, headless);
        var headlessTarget = pinned.Objects.Single(item => item.Role == "headless");
        var ownership = new AdoptionOwnership(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        _ = KubernetesAdoptionObjects.ServiceBaseline(headless, retained, pinned, headlessTarget, ownership);
        headless.Spec.Selector.Remove("tier");
        Assert.Throws<InvalidDataException>(() =>
            KubernetesAdoptionObjects.ServiceBaseline(headless, retained, pinned, headlessTarget, ownership));
        main.Env = Deployment().Spec.Template.Spec.Containers[0].Env;
        Assert.Throws<WorkloadContractException>(() => Project());
        main.Env = null;
        main.Command = ["other"];
        Assert.Throws<WorkloadContractException>(() => Project());
        main.Command = null;
        old.Spec.Selector.MatchLabels.Remove("tier");
        Assert.Throws<InvalidDataException>(() => Project());
    }

    [Fact]
    public async Task Adopt_or_create_derives_exact_named_objects_without_an_operator_roster()
    {
        var target = Target(true);
        var api = new KernelTests.FakeApi((request, _) =>
        {
            var inventory = Inventory(request, DeploymentObjects.Read(Deployment()), JsonNode.Parse(KubernetesJson.Serialize(Service()))!.AsObject());
            if (inventory is not null) return inventory;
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
        Assert.Equal(Enumerable.Repeat("GET", 15), api.Methods);
        var vacantApi = new KernelTests.FakeApi((request, _) => Inventory(request) ?? KernelTests.Reply(404));
        using var vacant = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, vacantApi);
        async Task<ObservedWorkloadAcquisition> Peer(string key, string value)
        {
            var workload = PreparationTests.Resolve($$$"""
                {"image":{"reference":"registry.example/peer:v1"},"nameOverride":"peer","{{{key}}}":{{{value}}}}
                """);
            return await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(vacant, workload, WorkloadAcquisitionMode.Create, default);
        }
        var inherited = await Peer("labels", """{"app":"installed"}""");
        var preserved = await Peer("selector", """{"injected":"keep"}""");
        var disjoint = await Peer("selector", """{"app":"other"}""");
        Assert.Throws<InvalidDataException>(() => observed.RequireDisjoint(inherited));
        Assert.Throws<InvalidDataException>(() => observed.RequireDisjoint(preserved));
        Assert.Throws<InvalidDataException>(() => preserved.RequireDisjoint(observed));
        observed.RequireDisjoint(disjoint);
        observed.RequireDisjoint(inherited with { Member = inherited.Member with { Scope = "other" } });
        foreach (var test in new[] { "Exists", "DoesNotExist" })
        {
            var peer = DeploymentObjects.Read(Deployment());
            peer["metadata"]!["name"] = "other";
            peer["spec"]!["selector"] = JsonNode.Parse($$$"""
                {"matchExpressions":[{"key":"haby.dev/owner","operator":"{{{test}}}"}]}
                """);
            var inventory = new KernelTests.FakeApi((request, _) => Inventory(request, peer) ?? KernelTests.Reply(404));
            using var observer = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, inventory);
            var custom = PreparationTests.Resolve("""
                {"image":{"reference":"registry.example/peer:v1"},"nameOverride":"peer","selector":{"app":"free"}}
                """, """{"namespace":"test"}""");
            Task Observe() => KubernetesAdoptionPlanning.ObserveAcquisitionAsync(observer, custom, WorkloadAcquisitionMode.Create, default);
            if (test == "Exists") await Assert.ThrowsAsync<InvalidDataException>(Observe);
            else await Observe();
        }
    }

    [Fact]
    public async Task Service_less_adoption_reads_only_deployment_and_leaves_existing_configuration_source()
    {
        var target = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/app:v1"},"nameOverride":"installed-api",
             "ports":{"web":{"containerPort":8080}}}
            """, """{"namespace":"test"}""");
        var api = new KernelTests.FakeApi((request, _) => Inventory(request, DeploymentObjects.Read(Deployment())) ??
            KernelTests.Reply(200, DeploymentObjects.Read(Deployment())));
        using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
        var observed = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, target, WorkloadAcquisitionMode.AdoptOrCreate, default);

        Assert.Equal(new AdoptionObjectIntent("deployment", AdoptionObjectAction.Adopt), Assert.Single(observed.Member.Objects));
        var proof = KubernetesAdoptionObjects.Decode(observed.Proof);
        Assert.Empty(proof.Documents);
        Assert.Equal(Assert.IsType<AdoptionDeployment>(proof.Baseline).Account, proof.Target.Account);
        Assert.DoesNotContain("configuration-bootstrap", proof.Changes);
        Assert.True(proof.PodTemplateRollout);
        Assert.Equal(Enumerable.Repeat("GET", 11), api.Methods);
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
    public async Task New_ordinary_and_named_services_freeze_the_same_user_selector_as_the_Deployment()
    {
        foreach (var named in new[] { false, true })
        {
            var properties = JsonNode.Parse("""
                {"image":{"reference":"registry.example/orders:v1"},"labels":{"app":"orders","example.org/Extra":"keep"},
                 "selector":{"app":"orders"},"ports":{"web":{"containerPort":8080}}}
                """u8)!.AsObject();
            if (named)
                properties["services"] = JsonNode.Parse("""
                    {"http":{"type":"ClusterIP","ports":{"web":{"port":80}}},
                     "discovery":{"type":"Headless","ports":{"web":{"port":8080}}}}
                    """u8);
            var workload = PreparationTests.Resolve(properties.ToJsonString(), named ? """{"namespace":"test"}""" :
                """{"namespace":"test","service":{"enabled":true},"headlessService":{"enabled":true}}""");
            var competing = true;
            var api = new KernelTests.FakeApi((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/services", StringComparison.Ordinal) && competing)
                    return KernelTests.Reply(200, JsonNode.Parse("""
                        {"metadata":{"resourceVersion":"1"},"items":[{"metadata":{"namespace":"test","name":"foreign","uid":"foreign-uid"},
                         "spec":{"selector":{"example.org/Extra":"keep"}}}]}
                        """u8)!.AsObject());
                return Inventory(request) ?? KernelTests.Reply(404);
            });
            using var client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, workload, WorkloadAcquisitionMode.Create, default));
            competing = false;
            var observed = await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(client, workload, WorkloadAcquisitionMode.Create, default);
            var proof = KubernetesAdoptionObjects.Decode(observed.Proof);
            Assert.Null(proof.SelectorLabels);
            Assert.Null(proof.Target.Selector);
            Assert.Equal(2, proof.Objects.Count(item => item.Kind == "Service"));
            var ownership = new AdoptionOwnership(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
            Assert.Equal(KeyValuePair.Create("app", "orders"), Assert.Single(InternalAdoptionTakeoverAction.Selector(proof, ownership)));
            Assert.Contains("example.org/Extra", observed.Proof.Json, StringComparison.Ordinal);
            KubernetesAdoptionPlanning.ValidateSelection(workload, proof);
            Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.ValidateSelection(workload, proof with { Selection = null }));
            Assert.Throws<InvalidDataException>(() => KubernetesAdoptionPlanning.ValidateSelection(workload, proof with
            {
                Target = proof.Target with { Selector = "unbound" }
            }));
        }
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
        var deployment = DeploymentObjects.Read(Deployment());
        KernelTests.FakeApi WithInventory(params JsonObject[] services) => new((request, _) =>
        {
            if (request.Method != HttpMethod.Get) return KernelTests.Reply(500);
            if (Inventory(request, deployment, services) is { } inventory) return inventory;
            if (request.RequestUri!.AbsolutePath.EndsWith("/deployments/installed-api", StringComparison.Ordinal))
                return KernelTests.Reply(200, deployment);
            return services.Length == 0 ? KernelTests.Reply(404) : KernelTests.Reply(200, services.Single());
        });
        var api = WithInventory();
        InternalAdoptionTakeoverAction Handler(KernelTests.FakeApi transport) => new(null!, "service", _ =>
            ValueTask.FromResult(new KernelClient(new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "https://fixture.invalid" }, transport))));
        var create = Handler(api);
        var payload = create.Prepare(context);

        var uncertain = await create.ExecuteAsync(context, payload, default);
        Assert.Equal(InternalActionOutcome.Uncertain, uncertain.Outcome);
        Assert.Equal(Enumerable.Repeat("GET", 12).Append("POST"), api.Methods);
        var created = JsonNode.Parse(Assert.Single(api.Bodies))!.AsObject();
        Assert.Equal("installed", (string?)created["spec"]!["selector"]!["app"]);
        created["metadata"]!["uid"] = "created-service";
        created["spec"]!["clusterIP"] = "10.43.1.15";
        created["spec"]!["clusterIPs"] = new JsonArray("10.43.1.15");
        var recoveredApi = WithInventory(created);
        var recovered = await Handler(recoveredApi).ObserveAsync(context, payload, default);
        Assert.Equal(InternalActionOutcome.Confirmed, recovered.Outcome);
        Assert.Equal(Enumerable.Repeat("GET", 12), recoveredApi.Methods);
        var result = JsonSerializer.Deserialize(recovered.Receipt!, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)!;
        Assert.Equal("created-service", result.Uid);
        Assert.Equal("10.43.1.15", Assert.Single(result.Network!.Addresses));
        Assert.True(create.ValidateReceipt(context, payload, recovered.Receipt!, true));
        var origin = new OwnedObjectOrigin("adopted-service", Guid.Parse(context.Key.DeploymentId.ToString()),
            context.ManagedIdentity, context.Marker, 1, provider, create.ManagedTarget(context), true);
        Assert.Equal(new WorkloadObjectTarget("test", "Service", "installed-api", result.Uid),
            create.DescribeOwnedObject(origin, payload, recovered.Receipt!));
        var malformed = result with { Network = result.Network with { Addresses = [] } };
        Assert.Throws<InvalidDataException>(() => create.DescribeOwnedObject(origin, payload,
            JsonSerializer.Serialize(malformed, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)));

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
            if (Inventory(request, body) is { } inventory) return inventory;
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
        Assert.Equal(Enumerable.Repeat("GET", 11), api.Methods);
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

    [Fact]
    public void Adoption_preserves_immutable_selection_and_extends_matching_template_without_replacing_labels()
    {
        var workload = PreparationTests.Resolve(TargetProperties.Replace("\"ports\":",
            """ "labels":{"app":"installed","ext.example/team":"alpha"},"selector":{"app":"installed"},"ports": """,
            StringComparison.Ordinal), PlacementProperties);
        var original = Deployment();
        original.Metadata.Labels = new Dictionary<string, string> { ["external"] = "untouched" };
        var proof = KubernetesAdoptionPlanning.Project(workload, Request(workload), original, Service(), Ingress(), false, null);
        var projection = DeploymentIntents.ProjectionFor(workload) with
        {
            AdoptedSelector = proof.Target.Selector,
            AdoptedAccount = "default"
        };
        var intent = ConfiguredDeploymentTests.Intent() with
        {
            Namespace = original.Metadata.NamespaceProperty,
            Name = original.Metadata.Name,
            ExpectedUid = original.Metadata.Uid,
            LastConfirmed = projection,
            Target = projection,
            AdoptsObject = true
        };
        var live = DeploymentObjects.Read(original);
        DeploymentObjects.Unmanaged(live, intent);
        var changes = DeploymentObjects.Patch(live, intent).Select(item => (string?)item!["path"]).ToArray();
        foreach (var path in new[] { "/metadata/labels", "/spec/template/metadata/labels" })
        {
            Assert.DoesNotContain(path, changes);
            Assert.Contains(path + "/haby.dev~1owner", changes);
            Assert.Contains(path + "/haby.dev~1managed-workload", changes);
            Assert.Contains(path + "/ext.example~1team", changes);
        }
        Assert.DoesNotContain(changes, path => path!.Contains("selector", StringComparison.Ordinal) ||
            path.EndsWith("/external", StringComparison.Ordinal) || path.EndsWith("/injected", StringComparison.Ordinal));
        original.Spec.Template.Metadata.Labels["ext.example/team"] = "foreign";
        Assert.Throws<WorkloadContractException>(() => DeploymentObjects.Patch(DeploymentObjects.Read(original), intent));
        original.Spec.Template.Metadata.Labels.Remove("ext.example/team");
        original.Spec.Selector.MatchLabels["injected"] = "keep";
        var service = Service();
        service.Spec.Selector.Add("injected", "keep");
        var mismatch = Assert.Throws<WorkloadUpdateRefusedException>(() => KubernetesAdoptionPlanning.Project(workload,
            Request(workload), original, service, Ingress(), false, null));
        Assert.Equal(WorkloadUpdateRefusal.ImmutableSelectorMismatch, mismatch.Reason);
    }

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
        foreach (var pair in accepted.Metadata.Labels) accepted.Spec.Template.Metadata.Labels.Add(pair);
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
        Assert.Contains(patch, item => (string?)item!["path"] == "/spec/template/metadata/labels/haby.dev~1owner");
        Assert.Contains(patch, item => (string?)item!["path"] == "/spec/template/metadata/labels/haby.dev~1managed-workload");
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
