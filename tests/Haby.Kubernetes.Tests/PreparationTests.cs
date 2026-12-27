using System.Text;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes.Contracts;
using Haby.Manifest;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class PreparationTests
{
    internal static EffectiveWorkload Resolve(string properties = """{"image":{"reference":"registry.example/app:v1"}}""", string placementSpec = """{"namespace":"test"}""")
        => Resolve(properties, placementSpec, out _);

    internal static EffectiveWorkload Resolve(string properties, string placementSpec, out NormalizedApplicationManifest manifest)
    {
        var envelope = JsonNode.Parse("""
            {"applicationVersion":"1.0.0","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"orders"},
            "spec":{"components":{"api":{"documents":{"settings":{"fileName":"settings.json","format":"json","template":{}}},
            "workloads":{"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary","properties":{}}}}}}}}
            """u8)!;
        envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"] = JsonNode.Parse(properties);
        var catalog = new ManifestContractCatalog([], [KubernetesContract.Definition], [], []);
        manifest = Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare(Encoding.UTF8.GetBytes(envelope.ToJsonString()), catalog)).Candidate.Declaration;
        var environment = EnvironmentRecordId.New(); var provider = ProviderInstanceId.New(); var revision = ProviderConfigurationRevisionNumber.Create(3);
        var implementation = ProviderImplementationId.Create("haby.kubernetes/v1"); var alias = ProviderAlias.Create("kubernetes.primary");
        var exact = new ExactProviderResolution(new ProviderInput.Workload(ManifestLocalId.Create("api"), ManifestLocalId.Create("main")), environment, alias, provider, revision, implementation);
        var placement = KubernetesContract.DecodePlacement(Encoding.UTF8.GetBytes("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"KubernetesPlacement","metadata":{"name":"standard","revision":1},"spec":
            """ + placementSpec + "}"));
        var inputs = new PlacementInputs([new(environment, alias, provider, revision, implementation, placement)], [new(new(environment, alias), placement.Reference)]);
        return Assert.Single(KubernetesWorkloadPlanner.Resolve(manifest, ApplicationVersion.Create("1.0.0"), new(manifest, environment, [exact]), inputs));
    }
    [Fact]
    public void Minimal_existing_contract_freezes_effective_defaults_and_pure_name()
    {
        var workload = Resolve(); var i = DeploymentIntents.Prepare(workload, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        Assert.Equal("orders-api-main", i.Name); Assert.Equal("app", i.Target.Container); Assert.Equal("test", i.Namespace);
        Assert.Equal(1, i.Target.Replicas); Assert.Equal(600, i.Target.ProgressDeadlineSeconds); Assert.Equal("25%", i.Target.MaxSurge);
        Assert.Empty(i.Target.NodeSelector); Assert.Empty(i.Target.ImagePullSecrets);
        Assert.Empty(i.Target.Ports); Assert.Equal(new Probes(null, null, null), i.Target.Probes);
    }
    [Fact]
    public void Replacement_would_lose_inputs_that_an_in_place_patch_preserves()
    {
        var workload = Resolve("""
            {"image":{"reference":"registry.example/app:v1"},
             "env":{"MODE":{"value":"ordinary"},"PASSWORD":{"secretKey":{"name":"existing-secret","key":"password"}}},
             "volumes":{"data":{"persistentVolumeClaim":{"name":"orders-data"}},"settings":{"configMap":{"name":"existing-settings"}}},
             "mounts":[{"volume":"settings","mountPath":"/etc/app/config","subPath":"config"},
                       {"volume":"data","mountPath":"/var/data"}]}
            """);
        var intent = DeploymentIntents.Prepare(workload, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        var body = DeploymentObjects.Read(DeploymentObjects.Create(intent));
        var pod = body["spec"]!["template"]!["spec"]!.AsObject();
        var main = pod["containers"]![0]!;
        var env = main["env"]!.AsArray();
        var volumes = pod["volumes"]!.AsArray();
        var mounts = main["volumeMounts"]!.AsArray();
        volumes[1]!["configMap"]!["defaultMode"] = 420;
        void RequireInputs() => DeploymentPodInputs.RequireReplacementInputs(pod, intent.Target);
        RequireInputs();
        var undeclared = intent.Target with { PodInputs = null };
        var clean = new JsonObject { ["containers"] = new JsonArray(new JsonObject { ["name"] = "app" }) };
        DeploymentPodInputs.RequireReplacementInputs(clean, undeclared);
        Assert.Throws<WorkloadContractException>(() => DeploymentPodInputs.RequireReplacementInputs(pod, undeclared));
        Assert.Throws<WorkloadContractException>(() => DeploymentPodInputs.RequireReplacementInputs(clean, intent.Target));

        void Refuse(Action mutate)
        {
            var original = pod.DeepClone().AsObject();
            mutate();
            var before = pod.ToJsonString();
            var failure = Assert.Throws<WorkloadContractException>(RequireInputs);
            Assert.StartsWith("replacement.", failure.Code, StringComparison.Ordinal);
            Assert.DoesNotContain("private-example", failure.Message, StringComparison.Ordinal);
            Assert.Equal(before, pod.ToJsonString());
            pod = original;
            main = pod["containers"]![0]!;
            env = main["env"]!.AsArray();
            volumes = pod["volumes"]!.AsArray();
            mounts = main["volumeMounts"]!.AsArray();
        }

        Refuse(() => env.Add(new JsonObject { ["name"] = "FOREIGN", ["value"] = "private-example" }));
        Refuse(() => env[0]!["secret"] = new JsonObject { ["defaultMode"] = "private-example" });
        Refuse(() => env.RemoveAt(0));
        Refuse(() => env[0]!["value"] = "changed");
        Refuse(() => env[1]!["valueFrom"]!["secretKeyRef"]!["key"] = "other");
        Refuse(() => env[1]!["valueFrom"]!["secretKeyRef"]!["optional"] = true);
        Refuse(() => { var first = env[0]; env.RemoveAt(0); env.Add(first); });
        Refuse(() => volumes[0]!["persistentVolumeClaim"]!["claimName"] = "other");
        Refuse(() => volumes[1]!["configMap"]!["defaultMode"] = 384);
        Refuse(() => volumes[1]!["configMap"]!["defaultMode"] = "private-example");
        Refuse(() => volumes[0]!["name"] = 42);
        Refuse(() => main["name"] = 42);
        Refuse(() => volumes.RemoveAt(1));
        Refuse(() => volumes.Add(JsonNode.Parse("""{"name":"scratch","emptyDir":{}}"""u8)));
        Refuse(() => mounts[0]!["subPath"] = "other");
        Refuse(() => mounts[0]!["readOnly"] = false);
        Refuse(() => mounts.RemoveAt(0));
        Refuse(() => main["envFrom"] = JsonNode.Parse("""[{"secretRef":{"name":"other"}}]"""u8));
        Refuse(() => main["volumeDevices"] = JsonNode.Parse("""[{"name":"data","devicePath":"/dev/data"}]"""u8));
        Refuse(() => pod["containers"]!.AsArray().Add(new JsonObject { ["name"] = "sidecar" }));
        Refuse(() => pod["initContainers"] = new JsonArray(new JsonObject { ["name"] = "initialize" }));
        Refuse(() => pod["ephemeralContainers"] = new JsonArray(new JsonObject { ["name"] = "inspect" }));
    }

    [Fact]
    public void Declared_pod_inputs_roundtrip_without_referencing_live_values_or_other_objects()
    {
        var workload = Resolve("""
            {"image":{"reference":"registry.example/app:v1"},
             "env":{"MODE":{"value":"ordinary"},"PASSWORD":{"secretKey":{"name":"existing-secret","key":"password"}}},
             "volumes":{"settings":{"configMap":{"name":"existing-settings"}}},
             "mounts":[{"volume":"settings","mountPath":"/etc/app"}]}
            """);
        var intent = DeploymentIntents.Prepare(workload, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        var encoded = DeploymentIntents.Encode(intent);
        var reloaded = DeploymentIntents.Decode(encoded);
        Assert.Equal(encoded, DeploymentIntents.Encode(reloaded));
        var body = DeploymentObjects.Read(DeploymentObjects.Create(reloaded));
        var pod = body["spec"]!["template"]!["spec"]!;
        var main = pod["containers"]![0]!;
        Assert.Contains(main["env"]!.AsArray(), entry => (string?)entry!["value"] == "ordinary");
        Assert.Contains(main["env"]!.AsArray(), entry => (string?)entry!["valueFrom"]?["secretKeyRef"]?["name"] == "existing-secret");
        Assert.Equal("existing-settings", (string?)pod["volumes"]![0]!["configMap"]!["name"]);
        Assert.Equal("/etc/app", (string?)main["volumeMounts"]![0]!["mountPath"]);
        DeploymentObjects.Matches(body, reloaded.Target);
        main["env"]!.AsArray().Add(new JsonObject { ["name"] = "FOREIGN", ["value"] = "unchanged" });
        DeploymentObjects.Matches(body, reloaded.Target);
        main["volumeMounts"]![0]!["readOnly"] = false;
        Assert.Throws<WorkloadContractException>(() => DeploymentObjects.Matches(body, reloaded.Target));
    }

    [Theory]
    [InlineData("\"ports\":{\"http\":{\"containerPort\":8080}},\"routes\":[{\"hostLabel\":\"orders\",\"path\":\"/\",\"port\":\"http\"}]")]
    [InlineData("\"configuration\":{\"documents\":[\"settings\"]}")]
    public void Unsupported_requested_fields_refuse_before_any_adapter_can_execute(string extra)
    {
        var workload = Resolve("{\"image\":{\"reference\":\"registry.example/app:v1\"}," + extra + "}");
        Assert.Throws<WorkloadContractException>(() => DeploymentIntents.Prepare(workload, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid()));
    }
    [Theory]
    [InlineData("\"service\":{\"enabled\":true}")]
    [InlineData("\"headlessService\":{\"enabled\":true}")]
    [InlineData("\"ingress\":{\"enabled\":true,\"domain\":\"example.test\",\"className\":\"ingress\"}")]
    public void Unsupported_effective_Placement_defaults_refuse(string defaults)
    {
        var workload = Resolve();
        var placement = KubernetesContract.DecodePlacement(Encoding.UTF8.GetBytes("{\"apiVersion\":\"haby.dev/v1alpha1\",\"kind\":\"KubernetesPlacement\",\"metadata\":{\"name\":\"standard\",\"revision\":1},\"spec\":{\"namespace\":\"test\"," + defaults + "}}"));
        // Exercise each kernel admission branch independently. The pure planner also refuses
        // companion defaults lacking ports/routes; those prerequisites must not mask this check.
        workload = workload with
        {
            Placement = workload.Placement with { Declaration = placement },
            Settings = workload.Settings with
            {
                Service = placement.Settings.Service,
                HeadlessService = placement.Settings.HeadlessService,
                Resources = placement.Settings.Resources,
                Ingress = placement.Settings.Ingress
            }
        };
        Assert.Throws<WorkloadContractException>(() => DeploymentIntents.Prepare(workload, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid()));
    }
    [Fact]
    public void Updates_cannot_rename_relocate_or_change_container_identity()
    {
        var workload = Resolve(); var owner = Guid.NewGuid(); var managed = Guid.NewGuid();
        var i = DeploymentIntents.Prepare(workload, owner, managed, 1, Guid.NewGuid());
        var receipt = DeploymentObjects.Receipt(KernelTests.Object(i), i, ConfirmationSource.Response);
        var renamed = workload with { Objects = [workload.Objects[0] with { Name = "renamed" }] };
        Assert.Throws<WorkloadContractException>(() => DeploymentIntents.Prepare(renamed, owner, managed, 2, Guid.NewGuid(), receipt));
        var moved = workload with { Objects = [workload.Objects[0] with { Namespace = "elsewhere" }] };
        Assert.Throws<WorkloadContractException>(() => DeploymentIntents.Prepare(moved, owner, managed, 2, Guid.NewGuid(), receipt));
        var container = workload with { Declaration = workload.Declaration with { ContainerName = "renamed" } };
        Assert.Throws<WorkloadContractException>(() => DeploymentIntents.Prepare(container, owner, managed, 2, Guid.NewGuid(), receipt));
    }
    [Fact]
    public void Keyed_removal_preserves_unowned_entries_and_escapes_map_keys()
    {
        var old = KernelTests.Intent(); var obj = KernelTests.Object(old);
        var spec = obj["spec"]!["template"]!["spec"]!;
        spec["nodeSelector"]!["injected"] = "keep";
        spec["imagePullSecrets"]!.AsArray().Insert(0, new JsonObject { ["name"] = "injected" });
        var target = old.Target with { NodeSelector = old.Target.NodeSelector.Remove("disk").Add("pool.example/role", "api"), ImagePullSecrets = ["next"] };
        var update = old with { ExpectedUid = "saved-uid", LastConfirmed = old.Target, Target = target };
        var patch = DeploymentObjects.Patch(obj, update);
        Assert.Contains(patch, n => n!["op"]!.GetValue<string>() == "remove" && n["path"]!.GetValue<string>() == "/spec/template/spec/nodeSelector/disk");
        Assert.Contains(patch, n => n!["path"]!.GetValue<string>() == "/spec/template/spec/nodeSelector/pool.example~1role");
        Assert.Contains(patch, n => n!["op"]!.GetValue<string>() == "test" && n["path"]!.GetValue<string>() == "/spec/template/spec/imagePullSecrets/1/name" && n["value"]!.GetValue<string>() == "registry");
        Assert.Contains(patch, n => n!["op"]!.GetValue<string>() == "remove" && n["path"]!.GetValue<string>() == "/spec/template/spec/imagePullSecrets/1");
        Assert.DoesNotContain(patch, n => n!["path"]!.GetValue<string>().EndsWith("/injected", StringComparison.Ordinal) || n["path"]!.GetValue<string>() == "/spec/template/spec/imagePullSecrets/0");
    }
    [Theory]
    [InlineData("node")]
    [InlineData("pull")]
    public void Newly_requested_key_cannot_claim_preexisting_injected_entry_even_when_equal(string kind)
    {
        var old = KernelTests.Intent(); var obj = KernelTests.Object(old);
        obj["spec"]!["template"]!["spec"]!["nodeSelector"]!["injected"] = "keep";
        obj["spec"]!["template"]!["spec"]!["imagePullSecrets"]!.AsArray().Add(new JsonObject { ["name"] = "injected" });
        var target = kind == "node" ? old.Target with { NodeSelector = old.Target.NodeSelector.Add("injected", "keep") } : old.Target with { ImagePullSecrets = ["registry", "injected"] };
        var update = old with { ExpectedUid = "saved-uid", LastConfirmed = old.Target, Target = target };
        Assert.Throws<WorkloadContractException>(() => DeploymentObjects.Patch(obj, update));
    }
}
