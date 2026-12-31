using System.Text;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Kubernetes.Contracts;
using Haby.Manifest;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class InternalDeploymentPlacementTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_component_uses_its_frozen_exact_placement(bool distinct)
    {
        var contexts = Contexts(distinct);
        var handler = new InternalDeploymentAction(new NoSecrets());
        var api = DeploymentIntents.Decode(handler.Prepare(contexts[0]));
        var worker = DeploymentIntents.Decode(handler.Prepare(contexts[1]));
        Assert.Equal("accepted-api", api.Namespace);
        Assert.Equal(distinct ? "accepted-worker" : "accepted-api", worker.Namespace);
        Assert.Equal("api", api.Component); Assert.Equal("worker", worker.Component);
        Assert.Equal(distinct ? "worker" : "standard", worker.Placement);
        Assert.True(handler.Validate(contexts[0], DeploymentIntents.Encode(api)));
        Assert.True(handler.Validate(contexts[1], DeploymentIntents.Encode(worker)));
    }
    [Fact]
    public void Preparing_one_subject_retains_whole_generation_object_collision_refusal()
    {
        var handler = new InternalDeploymentAction(new NoSecrets());
        var contexts = Contexts(false, collision: true);
        foreach (var context in contexts)
            Assert.Equal("name.collision", Assert.Throws<WorkloadContractException>(() => handler.Prepare(context)).Code);
    }
    [Fact]
    public void Configured_workload_requires_verified_runtime_preparation_for_an_executable_intent()
    {
        var context = Contexts(false, configured: true)[0];
        IInternalActionHandler handler = new InternalDeploymentAction(new NoSecrets());
        Assert.Equal(new[] { ManifestLocalId.Create("settings") }, handler.PreparationDocuments(context));
        Assert.Throws<InvalidDataException>(() => handler.Prepare(context));
    }

    [Fact]
    public void Same_plan_checks_selection_in_both_directions_even_when_only_one_peer_sets_a_selector()
    {
        var handler = new InternalDeploymentAction(new NoSecrets());
        foreach (var reverse in new[] { false, true })
        {
            foreach (var context in Contexts(false, selectorOnWorker: reverse))
                Assert.Equal("selector.overlap", Assert.Throws<WorkloadContractException>(() => handler.Prepare(context)).Code);
            foreach (var context in Contexts(true, selectorOnWorker: reverse).Concat(Contexts(false, selectorOnWorker: reverse, peerLabel: "other")))
                Assert.True(handler.Validate(context, handler.Prepare(context)));
        }
    }

    internal static InternalActionContext[] Contexts(bool distinct, bool collision = false, bool configured = false,
        bool? selectorOnWorker = null, string peerLabel = "orders", bool serviceOnApi = false)
    {
        var envelope = JsonNode.Parse("""{"applicationVersion":"v1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"orders"},"spec":{"components":{"api":{"workloads":{"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary","properties":{"image":{"reference":"registry.example/app:v1"}}}}},"worker":{"workloads":{"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary","properties":{"image":{"reference":"registry.example/worker:v1"}}}}}}}}}"""u8)!;
        if (serviceOnApi)
        {
            var api = envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!;
            api["ports"] = JsonNode.Parse("""{"http":{"containerPort":5005}}"""u8);
            api["services"] = JsonNode.Parse("""{"primary":{"type":"ClusterIP","ports":{"http":{"port":80}}}}"""u8);
        }
        if (selectorOnWorker is { } reverse)
        {
            var components = envelope["manifest"]!["spec"]!["components"]!;
            JsonNode Properties(string name) => components[name]!["workloads"]!["main"]!["properties"]!;
            Properties(reverse ? "worker" : "api")["selector"] = new JsonObject { ["team"] = "orders" };
            Properties(reverse ? "api" : "worker")["labels"] = new JsonObject { ["team"] = peerLabel };
        }
        if (distinct) envelope["manifest"]!["spec"]!["components"]!["worker"]!["workloads"]!["main"]!["placementRef"] = "worker";
        if (collision) foreach (var component in new[] { "api", "worker" })
            envelope["manifest"]!["spec"]!["components"]![component]!["workloads"]!["main"]!["properties"]!["nameOverride"] = "shared";
        if (configured)
        {
            envelope["manifest"]!["spec"]!["components"]!["api"]!["documents"] = JsonNode.Parse("""{"settings":{"fileName":"settings.json","format":"json","template":{}}}"""u8);
            envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["configuration"] = JsonNode.Parse("""{"documents":["settings"]}"""u8);
        }
        var manifest = Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare(Encoding.UTF8.GetBytes(envelope.ToJsonString()),
            new([], [KubernetesContract.Definition], [], []))).Candidate.Declaration;
        var environment = EnvironmentRecordId.New(); var provider = ProviderInstanceId.New(); var revision = ProviderConfigurationRevisionNumber.Create(1);
        var reference = ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1));
        var scopes = ConfigurationPlanningSnapshot.Targets(manifest).Select(t => new ConfigurationPlanningScope(t, null, new(t, [])));
        var configuration = ConfigurationPlanningSnapshot.Prepare(reference, manifest, scopes, []).Snapshot!;
        PlacementDeclaration Placement(string name, string ns)
        {
            var value = JsonNode.Parse("{\"apiVersion\":\"haby.dev/v1alpha1\",\"kind\":\"KubernetesPlacement\",\"metadata\":{\"name\":\"" + name + "\",\"revision\":1},\"spec\":{\"namespace\":\"" + ns + "\"}}")!;
            if (configured) value["spec"]!["runtimeConfiguration"] = JsonNode.Parse("""{"endpoint":"https://configuration.example/","tls":{"mode":"system"}}"""u8);
            return new KubernetesPlacementCodec().Decode(Encoding.UTF8.GetBytes(value.ToJsonString()));
        }
        var standard = Placement("standard", "accepted-api"); var worker = distinct ? Placement("worker", "accepted-worker") : standard;
        var placements = new[] { standard, worker }; var placementIds = new[] { Guid.CreateVersion7(), Guid.CreateVersion7() };
        var subjects = new[] { "api", "worker" }.Select(c => new ProviderInput.Workload(ManifestLocalId.Create(c), ManifestLocalId.Create("main"))).ToArray();
        if (!distinct) placementIds[1] = placementIds[0];
        var exact = subjects.Select((s, i) => new ExactProviderResolution(s, environment, ProviderAlias.Create("kubernetes.primary"), provider,
            revision, ProviderImplementationId.Create(KubernetesProviderConfigurationCodec.Implementation), Placement: InternalPlacementInput.Encode(placementIds[i], placements[i]))).ToArray();
        var inputs = new DurablePlanningInputs(environment, EnvironmentId.Create("test"), reference, new(manifest, environment, exact)) { Configuration = configuration };
        var access = new KubernetesProviderConfigurationCodec().Encode(new(new Uri("https://api.example"), null, new(SecretId.New(), SecretVersionId.New()), null, null));
        var deployment = ApplicationDeploymentId.New();
        return subjects.Select((s, i) => new InternalActionContext(new(deployment, DeploymentGeneration.Create(2), OperationId.Create("effect-" + s.Component.Value)),
            inputs, s, exact[i], access, "v1", Guid.CreateVersion7(), Guid.CreateVersion7(), placements[i])).ToArray();
    }
    private sealed class NoSecrets : ISecretStore
    {
        public ValueTask<EnvironmentRecordId> CreateEnvironmentAsync(EnvironmentId id, CancellationToken token) => throw new InvalidOperationException("Pure preparation resolved material.");
        public ValueTask CreateAsync(SecretDefinition definition, SecretRef reference, byte[] material, CancellationToken token) => throw new InvalidOperationException("Pure preparation resolved material.");
        public ValueTask AddVersionAsync(EnvironmentRecordId environment, SecretRef reference, byte[] material, CancellationToken token) => throw new InvalidOperationException("Pure preparation resolved material.");
        public ValueTask<SecretMaterial?> ResolveAsync(SecretDefinition definition, SecretRef reference, CancellationToken token) => throw new InvalidOperationException("Pure preparation resolved material.");
        public ValueTask<SecretMaterial?> ResolveBoundedAsync(SecretDefinition definition, SecretRef reference, int maximumBytes, CancellationToken token) => throw new InvalidOperationException("Pure preparation resolved material.");
    }
}
