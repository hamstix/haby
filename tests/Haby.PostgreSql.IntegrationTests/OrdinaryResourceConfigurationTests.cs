using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Manifest;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using DocumentStatus = Haby.Operator.Contracts.ConfigurationDocumentStatus;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ExactActionAdmissionTests
{
    private static readonly ConfigurationRendererId OrdinaryQueueRendererId = ConfigurationRendererId.Create("sample.queue-settings/v1");

    private sealed record OrdinaryQueueDefinition(bool CanDefer = false) : ConfigurationRendererContract(OrdinaryQueueRendererId, QueueContract,
        QueueEvidenceContract.Contract, "receipt", Key, CanDefer ? QueueFormatter : null)
    {
        public override ConfigurationObject Defaults => new(new Dictionary<string, ConfigurationValue>
        { ["capacity"] = ConfigurationNumber.Parse("10") });

        public override bool ValidateOptions(ConfigurationObject options, bool complete) =>
            (!complete || options.Members.Count == 1) &&
            options.Members.All(x => x.Key == "capacity" &&
                x.Value is ConfigurationNumber { CanonicalText: "1e1" or "2e1" or "3e1" });

        public override ConfigurationObject NormalizeOptions(ConfigurationObject options) => options;
    }

    private sealed class OrdinaryQueueRenderer(bool canDefer = false) : IConfigurationRenderer
    {
        public ConfigurationRendererId Contract => OrdinaryQueueRendererId;
        public ManifestLocalId Identity => QueueImplementation;
        public int Calls;
        public bool RefuseRender;

        public ConfigurationFragment? Render(ExternalOperationOutput output, ConfigurationObject settings)
        {
            Interlocked.Increment(ref Calls);
            if (RefuseRender) throw new InvalidOperationException();
            if (QueueEvidenceContract.Decode(output) is not { } evidence) return null;
            var arguments = new Dictionary<string, ConfigurationValue>
            {
                ["receipt"] = new ConfigurationString(evidence.Receipt),
                ["capacity"] = settings.Members["capacity"]
            };
            if (canDefer && evidence.CredentialSecretId is { } secret)
            {
                arguments.Add("credential", new ConfigurationSecretReference(new(SecretId.Parse(secret), SecretVersionId.Parse(evidence.CredentialVersionId!))));
                return new(new ConfigurationDeferredValue(QueueFormatter, new(arguments)));
            }
            arguments.Add("queue", new ConfigurationString(evidence.QueueName));
            return new(new ConfigurationObject(arguments));
        }
    }

    private sealed class OrdinaryQueuePreflight(SampleConfigurationCodec codec) : ProviderPreflightHandler<SampleConfiguration>(codec)
    {
        public override IReadOnlyList<ProviderAdapterKey> Keys { get; } = [new("sample/v1", "sample.configuration/v1", "sample.impl/v1")];

        public override ValueTask<ProviderPreflightResult> CheckTypedAsync(ProviderPreflightContext context,
            SampleConfiguration configuration, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ProviderPreflightResult(ProviderPreflightOutcome.Ready));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Public_Host_materializes_previews_and_delivers_saved_ordinary_and_mixed_documents(bool mixed) =>
        VerifyPublicQueueDocuments(mixed, pinnedFormatter: false, hasCredentialOutput: mixed);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Public_Host_one_pinned_renderer_materializes_and_delivers_both_queue_auth_modes(bool authenticated) =>
        VerifyPublicQueueDocuments(mixed: false, pinnedFormatter: true, hasCredentialOutput: authenticated);

    private async Task VerifyPublicQueueDocuments(bool mixed, bool pinnedFormatter, bool hasCredentialOutput)
    {
        var database = "ordinary_queue_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin).ExecuteNonQueryAsync();
        }
        using var pools = new TestCatalogPools();
        var connection = pools.Register(new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = database });
        var ordinary = new OrdinaryQueueRenderer(pinnedFormatter);
        var ordinaryDefinition = new OrdinaryQueueDefinition(pinnedFormatter);
        var confidential = new QueueDocumentRenderer();
        var formatter = new QueueDeliveryFormatter(pinnedFormatter);
        var formatterDefinition = new QueueFormatDefinition(pinnedFormatter);
        var formatterImplementation = new ConfigurationFormatterImplementation(QueueImplementation, QueueFormatter);
        var hasFormatter = mixed || pinnedFormatter;
        var deferredQueue = pinnedFormatter && hasCredentialOutput;
        var boundary = new QueueBoundary { ExternalEvidence = true };
        var rendering = new ConfigurationRenderingCatalog(mixed ? [ordinaryDefinition, new QueueRenderDefinition()] : [ordinaryDefinition],
            mixed ? [ordinary, confidential] : [ordinary],
            hasFormatter ? new([formatterDefinition], [formatterImplementation]) : new([], []), hasFormatter ? [formatter] : []);
        const string options = """{"type":"object","properties":{"capacity":{"type":"integer"}},"additionalProperties":false}""";
        var definition = new ResourceTypeDefinition(QueueContract, """{"type":"object"}""", options);
        var declaration = JsonNode.Parse("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"ordinary-app"},"spec":{
              "resources":{"jobs":{"type":"sample.queue/v1","providerRef":"queues.primary","properties":{"queueName":"jobs"}}},
              "components":{
                "api":{"documents":{"settings":{"fileName":"settings.json","format":"json","template":{}}},
                  "bindings":{"settings":{"target":{"kind":"local-resource","resourceRef":"jobs"},"options":{"capacity":20},
                    "documentProjections":[{"documentRef":"settings","path":"/Queue","rendererRef":"sample.queue-settings/v1"}]}}}
              }}}}
            """u8)!;
        var components = declaration["manifest"]!["spec"]!["components"]!.AsObject();
        if (pinnedFormatter)
        {
            var api = components["api"]!.AsObject();
            api.Remove("documents");
            var binding = api["bindings"]!["settings"]!.AsObject();
            binding.Remove("documentProjections");
            binding["configurationSlot"] = "queue";
        }
        components["worker"] = components["api"]!.DeepClone();
        components["worker"]!["bindings"]!["settings"]!["options"]!["capacity"] = 30;
        if (mixed)
        {
            declaration["manifest"]!["spec"]!["parameters"] =
                JsonNode.Parse("""{"label":{"type":"string","default":"api-default"}}"""u8);
            components["worker"]!["parameterDefaults"] = JsonNode.Parse("""{"label":"worker-default"}"""u8);
            foreach (var component in components)
                component.Value!["documents"]!["settings"]!["parameterProjections"] =
                    JsonNode.Parse("""[{"parameterRef":"label","path":"/Label"}]"""u8);
        }
        if (mixed) components["worker"]!["bindings"]!["credential"] = JsonNode.Parse("""
            {"target":{"kind":"local-resource","resourceRef":"jobs"},
              "documentProjections":[{"documentRef":"settings","path":"/Credential","rendererRef":"sample.queue-render/v1"}]}
            """u8);

        DurablePlanCommit commit;
        await using (var services = Services(connection, boundary, rendering: rendering))
        {
            await services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
            var environment = await services.GetRequiredService<ISecretStore>().CreateEnvironmentAsync(EnvironmentId.Create("pilot"), default);
            var providers = services.GetRequiredService<IProviderConfigurationStore>();
            var configuration = new SampleConfiguration("queue-broker", "sample.impl/v1");
            var instance = await providers.CreateInstanceAsync(environment, configuration, default);
            await providers.AddRevisionAsync(environment, instance, ProviderConfigurationRevisionNumber.Create(1), configuration, default);
            await services.GetRequiredService<IProviderAliasStore>().ChangeAsync(environment, ProviderAlias.Create("queues.primary"), null,
                new(instance, ProviderConfigurationRevisionNumber.Create(1)), "tester", default);
            if (pinnedFormatter || mixed)
            {
                var layout = mixed ? """
                    {"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfile","metadata":{"id":"queue-layout","revision":1},"spec":{
                        "staticContributions":{"cluster":{"documentRef":"settings","path":"/Cluster","value":"primary"}}}}
                    """u8.ToArray() : """
                    {"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfile","metadata":{"id":"queue-layout","revision":1},"spec":{
                        "documents":{"settings":{"fileName":"settings.json","format":"json","template":{}}},
                        "bindingRules":{"queue":{"slot":"queue","rendererRef":"sample.queue-settings/v1",
                            "documentProjections":[{"documentRef":"settings","path":"/Queue"}]}}}}
                    """u8.ToArray();
                var profile = Assert.IsType<ImportConfigurationProfileResult.Succeeded>(await new ImportConfigurationProfile(
                    services.GetRequiredService<IConfigurationProfileImportStore>(), TimeProvider.System).ExecuteAsync(layout, "tester"));
                var scope = await services.GetRequiredService<IEnvironmentCatalog>().GetAsync(EnvironmentId.Create("pilot"), default);
                Assert.NotNull(scope);
                var assigned = await services.GetRequiredService<IProfileAssignmentStore>().ApplyAsync(scope,
                    new(new Haby.Domain.ProfileAssignmentTarget.Environment(), [new ProfileDecision.Use(profile.Revision.Reference)]),
                    new AssignmentPrecondition.ExpectedAbsence(), new("tester", DateTimeOffset.UtcNow, null), default);
                Assert.Equal(AssignmentOutcome.Created, assigned.Outcome);
            }
            var manifestCatalog = new ManifestContractCatalog([definition], [], [],
                mixed ? [new(OrdinaryQueueRendererId), new(QueueRenderer)] : [new(OrdinaryQueueRendererId)]);
            var revision = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
                services.GetRequiredService<IManifestImportStore>(), manifestCatalog, TimeProvider.System).ExecuteAsync(Encoding.UTF8.GetBytes(declaration.ToJsonString()), "tester")).ManifestRevisionRef;
            if (hasCredentialOutput)
            {
                var generated = await services.GetRequiredService<IGeneratedCredentialSlots>().GetOrCreateAsync(
                    new(new(environment, revision.ApplicationRecordId, ManifestLocalId.Create("jobs")), GeneratedCredentialSlot.ApplicationPassword),
                    GeneratedCredentialSlot.RandomPasswordV1, default);
                Assert.Equal(GeneratedCredentialOutcome.Created, generated.Outcome);
                boundary.DeliveryCredential = generated.Reference;
            }
            var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
            var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(services.GetRequiredService<IDurableDesiredStateCommitter>());
            var planned = await planner.CreateDirectPlanAsync(environment, revision, new DeploymentPrecondition.ExpectedAbsence(),
                "tester", [], default, mode: DeploymentAdmissionMode.ResourceOnly);
            Assert.Equal(DurablePlanStatus.Planned, planned.Status);
            var plan = planned.Plan!;
            var ordinaryPins = plan.Inputs.Configuration!.RenderPins.Where(p => p.Renderer == OrdinaryQueueRendererId).ToArray();
            Assert.Equal(2, ordinaryPins.Length);
            Assert.All(ordinaryPins, p =>
            {
                Assert.Equal(pinnedFormatter ? QueueFormatter : null, p.Formatter);
                Assert.Equal(pinnedFormatter ? QueueImplementation : null, p.FormatterImplementation);
                Assert.Equal(QueueEvidenceProducerId, p.Producer);
                Assert.Equal(ProfileOptionScope.Binding, p.OptionOrigins["capacity"]);
            });
            Assert.Equal(new[] { "2e1", "3e1" },
                ordinaryPins.Select(p => ((ConfigurationNumber)p.Options.Members["capacity"]).CanonicalText).Order(StringComparer.Ordinal));
            commit = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(plan.Id, "tester", default)).Commit;
            Assert.Equal(2, (await services.GetRequiredService<DurableGenerationRunner>().RunAsync(commit.DeploymentId, commit.Generation, default)).Progress!.Completed);
        }

        Microsoft.AspNetCore.Builder.WebApplication Host() => OperatorHostApplication.BuildComposed(
            ["--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"], (services, _) =>
            {
                services.AddSingleton(boundary).AddSingleton<QueueEvidenceProducer>()
                    .AddSingleton<IDurableActionAdmissionHandler>(p => p.GetRequiredService<QueueEvidenceProducer>())
                    .AddSingleton<IDurableActionHandler>(p => p.GetRequiredService<QueueEvidenceProducer>())
                    .AddSingleton<IDurableActionHandler, QueueEvidenceConsumer>()
                    .AddSingleton<IExternalOperationOutputContract, QueueEvidenceContract>();
                services.AddSingleton<SampleConfigurationCodec>()
                    .AddSingleton<IProviderConfigurationCodec>(p => p.GetRequiredService<SampleConfigurationCodec>())
                    .AddSingleton<IProviderDeclarationAdapter, SampleDeclarationAdapter>()
                    .AddSingleton<IProviderPreflightHandler, OrdinaryQueuePreflight>();
                services.AddSingleton(definition).AddSingleton(new OutputContractDefinition(OutputContractId.Create(QueueEvidenceContract.Contract), options))
                    .AddSingleton<ConfigurationRendererContract>(ordinaryDefinition).AddSingleton<IConfigurationRenderer>(ordinary);
                if (mixed)
                    services.AddSingleton<ConfigurationRendererContract>(new QueueRenderDefinition()).AddSingleton<IConfigurationRenderer>(confidential);
                if (hasFormatter)
                    services.AddSingleton<ConfigurationFormatterContract>(formatterDefinition).AddSingleton(formatterImplementation)
                        .AddSingleton<IConfigurationFormatter>(formatter).AddSingleton<IConfigurationResolutionBinding>(formatter);
            });

        static ConfigurationDocumentRequest Request(string component) => new()
        { Environment = "pilot", ApplicationId = "ordinary-app", ComponentId = component, DocumentId = "settings" };
        var saved = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var host = Host())
        {
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            foreach (var component in new[] { "api", "worker" })
            {
                var result = await client.MaterializeConfigurationAsync(Request(component));
                Assert.Equal(DocumentStatus.Created, result.Status);
                Assert.Equal(commit.DeploymentId.ToString(), result.Artifact.Target.DeploymentId);
                Assert.Equal(commit.Generation.Value, result.Artifact.Target.Generation);
                saved.Add(component, result.Artifact.RevisionId);
                var preview = await client.PreviewConfigurationAsync(Request(component));
                Assert.Equal(DocumentStatus.Found, preview.Status);
                using var json = JsonDocument.Parse(preview.PreviewJson.Memory);
                if (!deferredQueue)
                    Assert.Equal(component == "api" ? 20 : 30, json.RootElement.GetProperty("document"u8).GetProperty("Queue"u8).GetProperty("capacity"u8).GetInt32());
                var redactions = json.RootElement.GetProperty("redactedPaths"u8).EnumerateArray().Select(x => x.GetString());
                Assert.Equal(deferredQueue ? ["/Queue"] : mixed && component == "worker" ? ["/Credential"] : [], redactions);
            }
            await host.StopAsync();
        }

        ordinary.RefuseRender = true;
        await using (var host = Host())
        {
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var admin = OperatorTestCredentials.Client(channel);
            var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
            foreach (var component in new[] { "api", "worker" })
            {
                Assert.Equal(saved[component], (await admin.MaterializeConfigurationAsync(Request(component))).Artifact.RevisionId);
                var request = new DeliverConfigurationRequest { RevisionId = saved[component] };
                Assert.Equal(StatusCode.PermissionDenied, (await Assert.ThrowsAsync<RpcException>(async () =>
                    await delivery.DeliverAsync(request, OperatorTestCredentials.Headers(host.Urls.Single())))).StatusCode);
                var grant = await admin.CreateConfigurationAccessAsync(new()
                { Selector = new() { Environment = "pilot", ApplicationId = "ordinary-app", ComponentId = component, DocumentId = "settings" } });
                Assert.Equal(ConfigurationAccessStatus.Created, grant.Status);
                var headers = new Metadata { { "authorization", "Bearer " + grant.Credential } };
                var delivered = await delivery.DeliverAsync(request, headers);
                using var json = JsonDocument.Parse(delivered.Json.Memory);
                if (mixed)
                {
                    Assert.Equal(component == "api" ? "api-default" : "worker-default", json.RootElement.GetProperty("Label"u8).GetString());
                    Assert.Equal("primary", json.RootElement.GetProperty("Cluster"u8).GetString());
                }
                var queue = json.RootElement.GetProperty("Queue"u8);
                var capacity = component == "api" ? 20 : 30;
                if (deferredQueue)
                {
                    var prefixParts = queue.GetString()!.Split('/', 5).Take(4);
                    Assert.Equal(["queue:", "", "accepted-1", component == "api" ? "2e1" : "3e1"], prefixParts);
                }
                else
                {
                    Assert.Equal("jobs", queue.GetProperty("queue"u8).GetString());
                    Assert.Equal("accepted-1", queue.GetProperty("receipt"u8).GetString());
                    Assert.Equal(capacity, queue.GetProperty("capacity"u8).GetInt32());
                }
                var hasCredential = json.RootElement.TryGetProperty("Credential"u8, out var credential);
                Assert.Equal(mixed && component == "worker", hasCredential);
                if (hasCredential) Assert.StartsWith("queue://accepted-1/", credential.GetString());
                Assert.Equal(deferredQueue ? component == "api" ? 1 : 2 : mixed && component == "worker" ? 1 : 0, formatter.Calls);
                await admin.RevokeConfigurationAccessAsync(new() { GrantId = grant.Grant.GrantId });
                Assert.Equal(StatusCode.PermissionDenied, (await Assert.ThrowsAsync<RpcException>(async () =>
                    await delivery.DeliverAsync(request, headers))).StatusCode);
            }
            await host.StopAsync();
        }
        Assert.Equal(2, ordinary.Calls);
        Assert.Equal(mixed ? 1 : 0, confidential.Count);
        await using var verify = OutputContext(connection);
        Assert.Equal(1, await verify.OperationOutputs.AsNoTracking().CountAsync());
        Assert.Equal(2, await verify.ConfigurationDocuments.AsNoTracking().CountAsync());
        Assert.Equal(hasCredentialOutput ? 1 : 0, await verify.GeneratedCredentialSlots.AsNoTracking().CountAsync());
    }
}
