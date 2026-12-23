using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Manifest;
using Haby.Kubernetes;
using Haby.Tests;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using ConfigurationDocumentStatus = Haby.Operator.Contracts.ConfigurationDocumentStatus;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ResourceReferenceKernelTests
{
    private const string OpaqueOptions = """{"type":"object","properties":{"selection":{"enum":["both","api","none"]},"includeTimeout":{"type":"boolean"},"timeout":{"type":"integer","minimum":1,"maximum":60}},"additionalProperties":false}""";

    private sealed record OpaqueRendererContract() : ConfigurationRendererContract(DeliveryRenderer, DeliveryType,
        DeliveryOutput.Contract, DeliveryOutput.Key, DeliveryAction(ResourceAcquisitionMode.Provision), DeliveryFormatter)
    {
        public override bool SupportsProducer(DurableActionExecutionKey producer) => producer == ProducerAction ||
            producer == DeliveryAction(ResourceAcquisitionMode.Reference) || producer == DeliveryAction(ResourceAcquisitionMode.Adopt);
        public override ConfigurationObject Defaults => new(new Dictionary<string, ConfigurationValue>
        {
            ["selection"] = new ConfigurationString("both"),
            ["includeTimeout"] = new ConfigurationBoolean(true)
        });
        public override bool ValidateOptions(ConfigurationObject options, bool complete) =>
            (!complete || options.Members.ContainsKey("selection") && options.Members.ContainsKey("includeTimeout")) &&
            options.Members.All(member => member.Key switch
            {
                "selection" => member.Value is ConfigurationString { Value: "both" or "api" or "none" },
                "includeTimeout" => member.Value is ConfigurationBoolean,
                "timeout" => member.Value is ConfigurationNumber number && Enumerable.Range(1, 60).Any(value => ConfigurationNumber.Parse(value.ToString()).Equals(number)),
                _ => false
            });
        public override ConfigurationObject NormalizeOptions(ConfigurationObject options) => options;
        public override IReadOnlyList<string> SharedApplicationDeliverySlots(DurableActionExecutionKey producer, ConfigurationObject options) =>
            options.Members.GetValueOrDefault("selection") is ConfigurationString selection ? selection.Value switch
            {
                "both" => [SigningKeySlot, ApiTokenSlot],
                "api" => [ApiTokenSlot],
                _ => []
            } : [];
        public override IReadOnlyList<string> SharedApplicationDeliveryFactNames(DurableActionExecutionKey producer, ConfigurationObject options) =>
            producer == DeliveryAction(ResourceAcquisitionMode.Reference) ? ["authentication"] : [];

        public override IReadOnlyList<string>? SharedApplicationDeliverySlots(DurableActionExecutionKey producer, ConfigurationObject options,
            ConfigurationObject facts) => facts.Members.GetValueOrDefault("authentication") is ConfigurationString authentication ? authentication.Value switch
            {
                "anonymous" => [],
                "password" => SharedApplicationDeliverySlots(producer, options).Where(slot => slot == ApiTokenSlot).ToArray(),
                "certificate" => SharedApplicationDeliverySlots(producer, options),
                "unknown-slot" => ["unknown"],
                "system-slot" => [SystemSlot],
                "duplicate-slot" => [ApiTokenSlot, ApiTokenSlot],
                _ => null
            } : null;
    }

    private sealed record OpaqueFormatterContract() : ConfigurationFormatterContract(DeliveryFormatter)
    {
        public override bool ValidateArguments(ConfigurationObject arguments) => arguments.Members.Count == 2 &&
            arguments.Members.GetValueOrDefault("slot") is ConfigurationString { Value: ApiTokenSlot or SigningKeySlot } &&
            arguments.Members.GetValueOrDefault("secret") is ConfigurationSecretReference;
    }

    private sealed class OpaqueRendering : IConfigurationRenderer, IConfigurationFormatter, IConfigurationResolutionBinding
    {
        ConfigurationRendererId IConfigurationRenderer.Contract => DeliveryRenderer;
        ConfigurationFormatterId IConfigurationFormatter.Contract => DeliveryFormatter;
        public ManifestLocalId Identity => DeliveryImplementation;
        public ConfigurationFormatterId Formatter => DeliveryFormatter;
        public ManifestLocalId Implementation => DeliveryImplementation;
        public ConfigurationFragment? Render(ExternalOperationOutput output, ConfigurationObject options) =>
            Render(output, options, new OpaqueRendererContract().SharedApplicationDeliverySlots(DeliveryAction(ResourceAcquisitionMode.Provision), options));

        public ConfigurationFragment? Render(ExternalOperationOutput output, ConfigurationObject options, IReadOnlyList<string> selectedSlots)
        {
            if (DecodeSharedOutput(output) is not { ApplicationSlot: ApiTokenSlot } db || !new OpaqueRendererContract().ValidateOptions(options, true)) return null;
            var fields = new Dictionary<string, ConfigurationValue>
            {
                ["namespace"] = new ConfigurationString(db.Name),
                ["endpoint"] = new ConfigurationString(db.Host + ":" + db.Port)
            };
            if (options.Members["includeTimeout"] is ConfigurationBoolean { Value: true })
                fields["timeout"] = options.Members.GetValueOrDefault("timeout") ?? ConfigurationNumber.Parse(db.Timeout.ToString());
            foreach (var slot in selectedSlots)
            {
                var scope = DeliveryCapabilities(db)?.Scopes.SingleOrDefault(item => item.Slot == slot);
                if (scope is null) return null;
                fields.Add(slot, new ConfigurationDeferredValue(DeliveryFormatter, new(new Dictionary<string, ConfigurationValue>
                { ["slot"] = new ConfigurationString(slot), ["secret"] = new ConfigurationSecretReference(scope.Reference) })));
            }
            return new(new ConfigurationObject(fields));
        }
        public SecretResolutionReference? Bind(ConfigurationRenderPin pin, ExternalOperationOutput output, ConfigurationDeferredValue value)
        {
            if (DecodeSharedOutput(output) is not { ApplicationSlot: ApiTokenSlot } db || !new OpaqueFormatterContract().ValidateArguments(value.Arguments)) return null;
            var slot = ((ConfigurationString)value.Arguments.Members["slot"]).Value;
            var scope = DeliveryCapabilities(db)?.Scopes.SingleOrDefault(item => item.Slot == slot);
            return scope is not null && ((ConfigurationSecretReference)value.Arguments.Members["secret"]).Reference == scope.Reference
                ? new(scope.Reference, SecretPurpose.SharedApplicationCredential, scope) : null;
        }
        public bool ValidateMaterial(ReadOnlySpan<char> material) => !material.IsEmpty;
        public ConfidentialConfigurationValue Format(ConfigurationObject arguments, ReadOnlySpan<char> material) => new(material.ToString());
    }

    [Fact]
    public async Task Public_reference_plan_selects_shared_slots_from_frozen_provider_settings()
    {
        var catalog = await CreateDatabaseAsync("selection_catalog_");
        var source = new NpgsqlConnectionStringBuilder(await CreateDatabaseAsync("selection_source_"));
        var user = "selection_reader_" + Guid.NewGuid().ToString("N")[..10];
        var systemMaterial = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        SharedCredentialScope? systemScope = null;
        var apiMaterial = Guid.NewGuid().ToString("N");
        var signingMaterial = Guid.NewGuid().ToString("N");
        var rotated = Guid.NewGuid().ToString("N");
        var signingNext = Guid.NewGuid().ToString("N");
        await using var kubernetes = new WorkloadPlanAbsenceFixture();
        await kubernetes.StartAsync();
        var workload = DurableDeploymentPlanningTests.ImportedWorkloadHandlers(distinctOwnedUids: true);
        foreach (var component in new[] { "api", "peer" })
        {
            kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/selection-{component}-main");
            kubernetes.ExpectMissing($"/api/v1/namespaces/test/serviceaccounts/selection-{component}-main-runtime");
        }
        var runtimeDocuments = new Dictionary<string, Guid>();
        await using var administrator = new NpgsqlConnection(fixture.ConnectionString);
        await administrator.OpenAsync();
        await new NpgsqlCommand($"CREATE ROLE \"{user}\" LOGIN PASSWORD '{systemMaterial}'", administrator).ExecuteNonQueryAsync();
        try
        {
            var args = new[] { "--Haby:PostgreSql:ConnectionString=" + catalog, "--Haby:Tls:Enabled=false", "--Haby:Port=0" };
            Task<uint?> Observe(string name, SharedCredentialScope scope, IServiceProvider services, CancellationToken token) =>
                ObserveSharedDatabaseAsync(source, name, user, scope, services, token);
            void Compose(IServiceCollection services)
            {
                ConfigureSharedDatabaseAdapter(services, source.Database!, () => systemScope!, Observe,
                    (_, _) => throw new InvalidOperationException("Reference cannot dispatch Create."), new OpaqueRendering(), opaque: true);
                services.AddSingleton<IDurableResourceReuseVerifier>(sp => new ExportImportReuseVerifier(sp, Observe));
                ConfigureExportWorkloadFixture(services, kubernetes, workload);
            }
            await using var host = OperatorHostApplication.Build(args, Compose);
            await host.Services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            var environment = EnvironmentRecordId.Parse((await client.CreateEnvironmentAsync(new() { Name = "pilot" })).Environment.RecordId);
            await PostgreSqlPairImportTests.ArrangeWorkloadProvider(host.Services, environment, kubernetes);
            var systemSecret = await CreateSecret(client, "system", systemMaterial);
            SecretRef? rotatedSecret = null;
            SecretRef? signingNextSecret = null;
            var declaration = JsonNode.Parse("""
                {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"opaque","environment":"pilot"},"spec":{
                "revision":1,"providerKind":"test.shared-database/v1","configurationContract":"test.shared-database-config/v1","implementationId":"test.shared-database/v1",
                "properties":{},"secretRefs":{"system":{"secretName":"system","version":1}}}}
                """u8)!;
            var manifest = JsonNode.Parse("""
                {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"selection"},"spec":{
                "resources":{"referenced":{"type":"test.shared-database/v1","providerRef":"opaque.primary","properties":{"name":"placeholder"}}},
                "components":{"api":{"documents":{"settings":{"fileName":"settings.json","format":"json","template":{}}},"bindings":{"access":{"target":{"kind":"local-resource","resourceRef":"referenced"},"documentProjections":[{"documentRef":"settings","path":"/access","rendererRef":"test.shared-database/v1"}]}}}}}}}
                """u8)!;
            manifest["manifest"]!["spec"]!["resources"]!["referenced"]!["properties"]!["name"] = source.Database;
            var components = manifest["manifest"]!["spec"]!["components"]!.AsObject();
            components["peer"] = components["api"]!.DeepClone();
            components["peer"]!["bindings"]!["access"]!["options"] = JsonNode.Parse("""{"selection":"none"}"""u8);
            foreach (var component in components)
                component.Value!["workloads"] = JsonNode.Parse("""
                    {"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary","properties":{"image":{"reference":"registry.example/selection:v1"},"configuration":{"documents":["settings"]}}}}
                    """u8);
            manifest["manifest"]!["spec"]!["exports"] = JsonNode.Parse("""{"access":{"resourceRef":"referenced","contract":"test.shared-database-output/v1"}}"""u8);
            var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(manifest.ToJsonString()) });
            Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
            var request = new CreatePlanRequest
            {
                EnvironmentId = "pilot",
                Reference = imported.Created.Revision.Reference,
                Precondition = PlanningPrecondition.ExpectedAbsence,
                Acquisitions = new()
            };
            request.Acquisitions.ReferenceGroups.Add(new PlanAcquisitionGroup
            {
                Credentialless = true,
                Resources = { "referenced" },
                Input = new() { Format = DeliveryFormat, Json = JsonSerializer.Serialize(new SharedDatabaseInput(source.Database!), SharedDatabaseJson.Default.SharedDatabaseInput) }
            });
            var pins = new List<ConfigurationRenderPin>();
            DurableCommitSummary? installed = null;
            DurableCommitSummary? consumer = null;
            var consumerGrants = new Dictionary<string, (string Document, ConfigurationAccessReply Access)>();
            string? stalePlan = null;
            string? originalPlan = null;

            ProviderInstanceId? instance = null;
            var planner = host.Services.GetRequiredService<IDurableDeploymentPlanner>();
            foreach (var (revision, authentication) in new[] { (1, "anonymous"), (2, "password"), (3, "certificate"), (4, "certificate"), (5, "anonymous"), (6, "anonymous") })
            {
                declaration["spec"]!["revision"] = revision;
                declaration["spec"]!["properties"] = JsonSerializer.SerializeToNode(
                    new SharedDatabaseSettings(source.Host!, source.Port, user, Authentication: authentication), SharedDatabaseJson.Default.SharedDatabaseSettings);
                if (revision == 2)
                {
                    Assert.Equal(ProviderStatus.ConfigurationUnavailable, (await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(declaration.ToJsonString()) })).Status);
                    await CreateSecret(client, "api-token", apiMaterial);
                    declaration["spec"]!["secretRefs"]!["apiToken"] = JsonNode.Parse("""{"secretName":"api-token","version":1}"""u8);
                }
                if (revision == 3)
                {
                    await CreateSecret(client, "signing-key", signingMaterial);
                    declaration["spec"]!["secretRefs"]!["signingKey"] = JsonNode.Parse("""{"secretName":"signing-key","version":1}"""u8);
                }
                if (revision == 4)
                {
                    signingNextSecret = await CreateSecret(client, "signing-next", signingNext);
                    declaration["spec"]!["secretRefs"]!["signingKey"]!["secretName"] = "signing-next";
                }
                if (revision == 6)
                {
                    rotatedSecret = await CreateSecret(client, "rotated", rotated);
                    declaration["spec"]!["secretRefs"]!["apiToken"]!["secretName"] = "rotated";
                }
                var provider = await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(declaration.ToJsonString()) });
                Assert.Equal(ProviderStatus.Created, provider.Status);
                instance ??= ProviderInstanceId.Parse(provider.Provider.InstanceId);
                Assert.Equal(instance.ToString(), provider.Provider.InstanceId);
                systemScope = new(environment, instance, ProviderConfigurationRevisionNumber.Create(revision), SystemSlot, SharedCredentialUse.SystemAccess, systemSecret);
                var alias = new SetProviderAliasRequest { Environment = "pilot", Alias = "opaque.primary", Target = new() { Name = "opaque", Revision = revision } };
                if (revision == 1) alias.ExpectedAbsent = true;
                else alias.Expected = new() { Name = "opaque", Revision = revision - 1 };
                Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(alias)).Status);
                if (stalePlan is not null)
                {
                    Assert.Equal(PlanningStatus.PlanStale, (await client.CheckPlanAsync(new() { PlanId = stalePlan })).Status);
                    Assert.Equal(CommitStatus.PlanStale, (await client.CommitPlanAsync(new() { PlanId = stalePlan })).Status);
                    stalePlan = null;
                }
                PlanningReply plan;
                if (installed is null)
                {
                    plan = await client.CreatePlanAsync(request);
                    Assert.Equal(PlanningStatus.Planned, plan.Status);
                    originalPlan = plan.Plan.PlanId;
                    stalePlan = (await client.CreatePlanAsync(request)).Plan.PlanId;
                }
                else
                {
                    var preview = await client.PreviewReconfigureAsync(new() { Environment = "pilot", Provider = "opaque.primary" });
                    Assert.Equal(ReconfigureImpactStatus.Found, preview.Status);
                    var selected = preview.Applications.Single(value => value.ApplicationId == "selection");
                    Assert.Equal(revision == 6 ? [] : new[] { "api" }, selected.Components.Where(component => component.Documents.Count != 0).Select(component => component.Component));
                    Assert.Equal(revision == 6 ? [] : new[] { "api" }, selected.Components.Where(component => component.Workloads.Count != 0).Select(component => component.Component));
                    var expectation = new Haby.Operator.Contracts.ReconfigurePlanExpectation
                    {
                        DeploymentId = selected.DeploymentId,
                        AppliedGeneration = selected.AppliedGeneration,
                        Revision = selected.TargetRevision.Clone(),
                        SelectionToken = selected.SelectionToken
                    };
                    expectation.Owners.AddRange(selected.Owners.Select(owner => owner.Clone()));
                    plan = await client.CreatePlanAsync(new() { EnvironmentId = "pilot", InstalledApplicationId = "selection", ReconfigureExpectation = expectation });
                    Assert.Equal(PlanningStatus.Planned, plan.Status);
                    Assert.Empty(plan.Plan.Operations);
                    Assert.Single(plan.Plan.ReusedResources);
                }
                Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId })).Status);
                var frozen = await planner.FindPlanAsync(DeploymentPlanId.Parse(plan.Plan.PlanId), default);
                Assert.NotNull(frozen);
                if (installed is null) Assert.Equal(DeliveryAction(ResourceAcquisitionMode.Reference), Assert.Single(frozen.Graph.Nodes).Action);
                Assert.Equal(revision, frozen.Inputs.Providers.Resource(Referenced).Configuration.Value);
                pins.Add(frozen.Inputs.Configuration!.RenderPins.Single(pin => pin.Component.Value == "api"));
                Assert.Empty(frozen.Inputs.Configuration.RenderPins.Single(pin => pin.Component.Value == "peer").SharedApplicationDeliverySlots);
                installed = await CommitAndExecute(client, plan, withWorkload: true);
                await using var verify = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                var deployment = Guid.Parse(installed.DeploymentId);
                if (revision == 1)
                {
                    var providerId = Guid.Parse(instance!.ToString());
                    Assert.Equal(SystemSlot, Assert.Single(await verify.ProviderRevisionSecretRefs.AsNoTracking().Where(row => row.ProviderInstanceId == providerId).ToArrayAsync()).Slot);
                    Assert.Equal("SystemAccess", Assert.Single(await verify.SharedCredentialBindings.AsNoTracking().Where(row => row.ProviderInstanceId == providerId).ToArrayAsync()).Use);
                }
                var documents = await verify.ConfigurationDocuments.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation == installed.Generation)
                    .ToDictionaryAsync(row => row.Component, row => row.Id);
                Assert.Equal(revision == 1 ? 2 : revision == 6 ? 0 : 1, documents.Count);
                if (revision is > 1 and < 6) Assert.Equal("api", Assert.Single(documents).Key);
                foreach (var (component, document) in documents) runtimeDocuments[component] = document;
                Assert.Equal(2, workload.CreateWrites());
                Assert.Equal(Math.Min(revision - 1, 4), workload.UpdateWrites());
                foreach (var component in new[] { "api", "peer" })
                {
                    var delivered = await Deliver(component, installed);
                    using var json = JsonDocument.Parse(delivered.Json.Memory);
                    var value = json.RootElement.GetProperty("access"u8);
                    Assert.Equal(source.Database, value.GetProperty("namespace"u8).GetString());
                    var api = component == "api" && authentication != "anonymous";
                    var signing = component == "api" && authentication == "certificate";
                    Assert.Equal(api, value.TryGetProperty(ApiTokenSlot, out var apiValue));
                    Assert.Equal(signing, value.TryGetProperty(SigningKeySlot, out var signingValue));
                    if (api) Assert.True(apiValue.GetString() == apiMaterial);
                    if (signing) Assert.True(signingValue.GetString() == (revision == 3 ? signingMaterial : signingNext));
                }
                Assert.Single(await verify.OperationOutputs.AsNoTracking().Where(row => row.Contract == DeliveryOutput.Contract).ToArrayAsync());
                Assert.Single(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
                if (revision == 3)
                {
                    var consumerManifest = JsonNode.Parse("""
                        {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"selection-consumer"},"spec":{
                        "components":{"api-only":{"documents":{"settings":{"fileName":"settings.json","format":"json","template":{}}},"bindings":{"access":{
                        "target":{"kind":"application-export","applicationId":"selection","exportRef":"access","contract":"test.shared-database-output/v1"},
                        "options":{"selection":"api"},"documentProjections":[{"documentRef":"settings","path":"/access","rendererRef":"test.shared-database/v1"}]}}}}}}}
                        """u8)!;
                    var consumerComponents = consumerManifest["manifest"]!["spec"]!["components"]!.AsObject();
                    consumerComponents["both"] = consumerComponents["api-only"]!.DeepClone();
                    consumerComponents["both"]!["bindings"]!["access"]!.AsObject().Remove("options");
                    var importedConsumer = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(consumerManifest.ToJsonString()) });
                    Assert.Equal(ImportReply.OutcomeOneofCase.Created, importedConsumer.OutcomeCase);
                    var proposed = await client.CreatePlanAsync(new() { EnvironmentId = "pilot", Reference = importedConsumer.Created.Revision.Reference, Precondition = PlanningPrecondition.ExpectedAbsence });
                    Assert.Equal(PlanningStatus.Planned, proposed.Status);
                    Assert.Empty(proposed.Plan.Operations);
                    consumer = await CommitAndExecute(client, proposed);
                    await CheckConsumer(signingMaterial);
                }
                if (revision == 4)
                {
                    var previewConsumer = await client.PreviewReconfigureAsync(new() { Environment = "pilot", Applications = { "selection-consumer" } });
                    Assert.Equal(ReconfigureImpactStatus.Found, previewConsumer.Status);
                    var selectedConsumer = Assert.Single(previewConsumer.Applications);
                    Assert.Equal(new[] { "both" }, selectedConsumer.Components.Where(component => component.Documents.Count != 0).Select(component => component.Component));
                    var expectation = new Haby.Operator.Contracts.ReconfigurePlanExpectation
                    {
                        DeploymentId = selectedConsumer.DeploymentId,
                        AppliedGeneration = selectedConsumer.AppliedGeneration,
                        Revision = selectedConsumer.TargetRevision.Clone(),
                        SelectionToken = selectedConsumer.SelectionToken
                    };
                    expectation.Owners.AddRange(selectedConsumer.Owners.Select(owner => owner.Clone()));
                    var proposed = await client.CreatePlanAsync(new() { EnvironmentId = "pilot", InstalledApplicationId = "selection-consumer", ReconfigureExpectation = expectation });
                    Assert.Equal(PlanningStatus.Planned, proposed.Status);
                    Assert.Empty(proposed.Plan.Operations);
                    consumer = await CommitAndExecute(client, proposed);
                    await CheckConsumer(signingNext);
                    var signingScope = new SharedCredentialScope(environment, instance!, ProviderConfigurationRevisionNumber.Create(4), SigningKeySlot,
                        SharedCredentialUse.ApplicationDelivery, signingNextSecret!);
                    Assert.Equal(SharedCredentialRevocationOutcome.Revoked, await host.Services.GetRequiredService<ISharedCredentialAdministration>().RevokeAsync(signingScope, "fixture", default));
                    var denied = await Assert.ThrowsAsync<RpcException>(() => Deliver("api", installed));
                    Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
                    var consumerDenied = await Assert.ThrowsAsync<RpcException>(() => DeliverConsumer("both"));
                    Assert.Equal(StatusCode.PermissionDenied, consumerDenied.StatusCode);
                    Assert.NotEmpty((await Deliver("peer", installed)).Json);
                    Assert.NotEmpty((await DeliverConsumer("api-only")).Json);
                }
                if (revision == 5)
                {
                    var previewConsumer = await client.PreviewReconfigureAsync(new() { Environment = "pilot", Applications = { "selection-consumer" } });
                    Assert.Equal(Haby.Operator.Contracts.ReconfigureImpactAction.Blocked, Assert.Single(previewConsumer.Applications).Action);
                    var proposed = await client.CreatePlanAsync(new() { EnvironmentId = "pilot", InstalledApplicationId = "selection-consumer" });
                    Assert.Equal(PlanningStatus.ConfigurationRefused, proposed.Status);
                    Assert.NotEmpty((await DeliverConsumer("api-only")).Json);
                }
            }
            Assert.All(pins, pin => Assert.Equal(pins[0].Options, pin.Options));
            Assert.Empty(pins[0].SharedApplicationDeliverySlots);
            Assert.Equal(new[] { ApiTokenSlot }, pins[1].SharedApplicationDeliverySlots);
            Assert.Equal(new[] { ApiTokenSlot, SigningKeySlot }, pins[2].SharedApplicationDeliverySlots);
            Assert.Equal(new[] { ApiTokenSlot, SigningKeySlot }, pins[3].SharedApplicationDeliverySlots);
            Assert.All(pins.Skip(4), pin => Assert.Empty(pin.SharedApplicationDeliverySlots));
            Assert.Empty((await planner.FindPlanAsync(DeploymentPlanId.Parse(originalPlan!), default))!.Inputs.Configuration!.RenderPins.Single(pin => pin.Component.Value == "api").SharedApplicationDeliverySlots);
            var revoked = new SharedCredentialScope(environment, instance!, ProviderConfigurationRevisionNumber.Create(6), ApiTokenSlot, SharedCredentialUse.ApplicationDelivery, rotatedSecret!);
            Assert.Equal(SharedCredentialRevocationOutcome.Revoked, await host.Services.GetRequiredService<ISharedCredentialAdministration>().RevokeAsync(revoked, "fixture", default));
            Assert.NotEmpty((await Deliver("api", installed!)).Json);
            Assert.NotEmpty((await Deliver("peer", installed!)).Json);
            await host.StopAsync();
            await using var restarted = OperatorHostApplication.Build(args, Compose);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
            using var restartedChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
            var restartedClient = OperatorTestCredentials.Client(restartedChannel);
            var restartedPlanner = restarted.Services.GetRequiredService<IDurableDeploymentPlanner>();
            Assert.Empty((await restartedPlanner.FindPlanAsync(DeploymentPlanId.Parse(originalPlan!), default))!.Inputs.Configuration!.RenderPins.Single(pin => pin.Component.Value == "api").SharedApplicationDeliverySlots);
            var replay = await restartedClient.ExecuteGenerationAsync(new() { DeploymentId = installed!.DeploymentId, Generation = installed.Generation });
            Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, replay.Status);
            Assert.NotEmpty((await Deliver("api", installed, restarted.Services, restartedChannel)).Json);
            Assert.NotEmpty((await Deliver("peer", installed, restarted.Services, restartedChannel)).Json);
            Assert.Equal(2, workload.CreateWrites());
            Assert.Equal(4, workload.UpdateWrites());

            var invalidModes = new[] { "invalid", "unknown-slot", "system-slot", "duplicate-slot" };
            for (var index = 0; index < invalidModes.Length; index++)
            {
                var revision = 7 + index;
                declaration["spec"]!["revision"] = revision;
                declaration["spec"]!["properties"] = JsonSerializer.SerializeToNode(
                    new SharedDatabaseSettings(source.Host!, source.Port, user, Authentication: invalidModes[index]), SharedDatabaseJson.Default.SharedDatabaseSettings);
                Assert.Equal(ProviderStatus.Created, (await restartedClient.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(declaration.ToJsonString()) })).Status);
                Assert.Equal(ProviderAccessStatus.Changed, (await restartedClient.SetProviderAliasAsync(new()
                {
                    Environment = "pilot",
                    Alias = "opaque.primary",
                    Target = new() { Name = "opaque", Revision = revision },
                    Expected = new() { Name = "opaque", Revision = revision - 1 }
                })).Status);
                systemScope = new(environment, instance!, ProviderConfigurationRevisionNumber.Create(revision), SystemSlot, SharedCredentialUse.SystemAccess, systemSecret);
                Assert.Equal(PlanningStatus.ConfigurationRefused, (await restartedClient.CreatePlanAsync(new() { EnvironmentId = "pilot", InstalledApplicationId = "selection" })).Status);
            }
            Assert.NotEmpty((await Deliver("api", installed, restarted.Services, restartedChannel)).Json);
            Assert.NotEmpty((await Deliver("peer", installed, restarted.Services, restartedChannel)).Json);
            Assert.Equal(2, workload.CreateWrites());
            Assert.Equal(4, workload.UpdateWrites());
            await using (var verified = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
            {
                Assert.Single(await verified.OperationOutputs.AsNoTracking().Where(row => row.Contract == DeliveryOutput.Contract).ToArrayAsync());
                Assert.Single(await verified.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
            }

            async Task CheckConsumer(string signing)
            {
                foreach (var component in new[] { "api-only", "both" })
                {
                    var selector = new ConfigurationDocumentRequest
                    {
                        Environment = "pilot",
                        ApplicationId = "selection-consumer",
                        Generation = consumer!.Generation,
                        ComponentId = component,
                        DocumentId = "settings"
                    };
                    var document = await client.MaterializeConfigurationAsync(selector);
                    Assert.True(document.Status is ConfigurationDocumentStatus.Created or ConfigurationDocumentStatus.Found);
                    var access = await client.CreateConfigurationAccessAsync(new() { Selector = selector });
                    Assert.Equal(ConfigurationAccessStatus.Created, access.Status);
                    consumerGrants[component] = (document.Artifact.RevisionId, access);
                    using var json = JsonDocument.Parse((await DeliverConsumer(component)).Json.Memory);
                    var value = json.RootElement.GetProperty("access"u8);
                    Assert.True(value.GetProperty(ApiTokenSlot).GetString() == apiMaterial);
                    Assert.Equal(component == "both", value.TryGetProperty(SigningKeySlot, out var key));
                    if (component == "both") Assert.True(key.GetString() == signing);
                }
            }

            Task<DeliverConfigurationReply> DeliverConsumer(string component)
            {
                var grant = consumerGrants[component];
                return new ConfigurationDelivery.ConfigurationDeliveryClient(channel).DeliverAsync(new() { RevisionId = grant.Document },
                    new Metadata { { "authorization", "Bearer " + grant.Access.Credential } }).ResponseAsync;
            }

            async Task<DeliverConfigurationReply> Deliver(string component, DurableCommitSummary commit, IServiceProvider? services = null, GrpcChannel? activeChannel = null)
            {
                await using var verify = await (services ?? host.Services).GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                var deployment = Guid.Parse(commit.DeploymentId);
                var managed = await verify.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Component == component);
                var binding = await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == managed.Id);
                var account = RuntimeIdentityCodec.Receipt((await verify.OwnedObjects.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == managed.Id && row.Role == RuntimeIdentityCodec.Role)).Payload);
                var document = runtimeDocuments[component];
                var pod = $"fixture-{component}-{document:N}";
                var token = pod + "-token";
                kubernetes.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid, token, pod);
                return await new ConfigurationDelivery.ConfigurationDeliveryClient(activeChannel ?? channel).DeliverRuntimeAsync(new() { BindingId = binding.Id.ToString("D"), RevisionId = document.ToString("D") },
                    new Metadata { { "authorization", "Bearer " + token } });
            }
        }
        finally { await new NpgsqlCommand($"DROP ROLE \"{user}\"", administrator).ExecuteNonQueryAsync(); }
    }

    [Fact]
    public async Task Public_named_shared_delivery_reconfigures_only_changed_effective_documents()
    {
        var catalog = await CreateDatabaseAsync("opaque_catalog_");
        var adoptedDb = new NpgsqlConnectionStringBuilder(await CreateDatabaseAsync("opaque_adopted_"));
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var provisioned = "opaque_provisioned_" + suffix;
        var user = "opaque_reader_" + suffix;
        var systemMaterial = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        var apiMaterial = Guid.NewGuid().ToString("N");
        var signingMaterial = Guid.NewGuid().ToString("N");
        var changedSigning = Guid.NewGuid().ToString("N");
        var administratorSettings = new NpgsqlConnectionStringBuilder(fixture.ConnectionString);
        var rendering = new OpaqueRendering();
        var retainedDeliveryReads = new DurableDeploymentPlanningTests.SupersededGenerationReads();
        var exportDeliveryReads = new DurableDeploymentPlanningTests.SupersededGenerationReads();
        var previewReads = new DurableDeploymentPlanningTests.SupersededGenerationReads();
        var provisionRefreshReads = new DurableDeploymentPlanningTests.SupersededGenerationReads();
        var adoptRefreshReads = new DurableDeploymentPlanningTests.SupersededGenerationReads();
        var duplicateAccepted = false;
        await using var kubernetes = new WorkloadPlanAbsenceFixture();
        await kubernetes.StartAsync();
        var workload = DurableDeploymentPlanningTests.ImportedWorkloadHandlers(distinctOwnedUids: true);
        foreach (var component in new[] { "a", "b", "c" })
        {
            kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/opaque-new-{component}-main");
            kubernetes.ExpectMissing($"/api/v1/namespaces/test/serviceaccounts/opaque-new-{component}-main-runtime");
        }
        var runtimeDocuments = new Dictionary<string, Guid>();
        var writes = 0;
        var observations = 0;
        ResourceObservationAcceptanceStatus? missingNameStatus = null;
        SharedCredentialScope? systemScope = null;
        await using var administrator = new NpgsqlConnection(fixture.ConnectionString);
        await administrator.OpenAsync();
        await new NpgsqlCommand($"CREATE ROLE \"{user}\" LOGIN PASSWORD '{systemMaterial}'", administrator).ExecuteNonQueryAsync();
        try
        {
            await using (var data = new NpgsqlConnection(adoptedDb.ConnectionString))
            {
                await data.OpenAsync();
                await new NpgsqlCommand("CREATE TABLE retained_data (value text); INSERT INTO retained_data VALUES ('preserved')", data).ExecuteNonQueryAsync();
            }
            Task<uint?> Observe(string name, SharedCredentialScope scope, IServiceProvider services, CancellationToken token)
            {
                Interlocked.Increment(ref observations);
                return ObserveSharedDatabaseAsync(adoptedDb, name, user, scope, services, token, administratorSettings.Username);
            }
            async Task Create(string name, CancellationToken token)
            {
                Assert.Equal(provisioned, name);
                Interlocked.Increment(ref writes);
                await new NpgsqlCommand($"CREATE DATABASE \"{name}\"", administrator).ExecuteNonQueryAsync(token);
            }
            void Compose(IServiceCollection services)
            {
                ConfigureSharedDatabaseAdapter(services, adoptedDb.Database!, () => systemScope!, Observe, Create, rendering, opaque: true,
                    adoptProbe: status => missingNameStatus = status);
                services.AddSingleton<IDurableResourceReuseVerifier>(sp => new ExportImportReuseVerifier(sp, Observe, ResourceAcquisitionMode.Adopt));
                ConfigureExportWorkloadFixture(services, kubernetes, workload);
                services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(retainedDeliveryReads, exportDeliveryReads, provisionRefreshReads, adoptRefreshReads, previewReads));
            }
            var args = new[] { "--Haby:PostgreSql:ConnectionString=" + catalog, "--Haby:Tls:Enabled=false", "--Haby:Port=0" };
            var grants = new Dictionary<string, (ConfigurationAccessReply Access, string Revision)>();
            DurableCommitSummary provision;
            DurableCommitSummary consumer;
            SecretRef signingNext;
            string providerId;
            EnvironmentRecordId environment;
            var declaration = JsonNode.Parse("""
                {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"opaque","environment":"pilot"},"spec":{
                "revision":1,"providerKind":"test.shared-database/v1","configurationContract":"test.shared-database-config/v1","implementationId":"test.shared-database/v1",
                "properties":{},"secretRefs":{"system":{"secretName":"system","version":1},"apiToken":{"secretName":"api-token","version":1},"signingKey":{"secretName":"signing-key","version":1}}}}
                """u8)!;
            declaration["spec"]!["properties"] = JsonSerializer.SerializeToNode(new SharedDatabaseSettings(adoptedDb.Host!, adoptedDb.Port, user), SharedDatabaseJson.Default.SharedDatabaseSettings);
            await using (var host = OperatorHostApplication.Build(args, Compose))
            {
                await host.Services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                using var channel = GrpcChannel.ForAddress(host.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                environment = EnvironmentRecordId.Parse((await client.CreateEnvironmentAsync(new() { Name = "pilot" })).Environment.RecordId);
                await PostgreSqlPairImportTests.ArrangeWorkloadProvider(host.Services, environment, kubernetes);
                var systemRef = await CreateSecret(client, "system", systemMaterial);
                _ = await CreateSecret(client, "api-token", apiMaterial);
                _ = await CreateSecret(client, "signing-key", signingMaterial);
                signingNext = await CreateSecret(client, "signing-next", changedSigning);
                var provider = await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(declaration.ToJsonString()) });
                Assert.Equal(ProviderStatus.Created, provider.Status);
                providerId = provider.Provider.InstanceId;
                systemScope = new(environment, ProviderInstanceId.Parse(providerId), ProviderConfigurationRevisionNumber.Create(1), SystemSlot, SharedCredentialUse.SystemAccess, systemRef);
                Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(new()
                { Environment = "pilot", Alias = "opaque.primary", ExpectedAbsent = true, Target = new() { Name = "opaque", Revision = 1 } })).Status);
                provision = await Install(client, "opaque-new", provisioned, false);
                var adopted = await Install(client, "opaque-adopted", adoptedDb.Database!, true);
                Assert.Equal(ResourceObservationAcceptanceStatus.InputUnavailable, missingNameStatus);
                Assert.Equal(1, writes);
                await CheckRuntimeDocuments(channel, provision, signingMaterial, 15, host.Services);
                await using (var proof = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
                {
                    var document = runtimeDocuments["b"];
                    Assert.Single(await proof.ConfigurationSharedUses.AsNoTracking().Where(row => row.Document == document).ToArrayAsync());
                    var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => proof.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE configuration_shared_credential_uses SET projection_hash = projection_hash WHERE document_revision_id = {document}
                        """));
                    Assert.Equal("P0001", refused.SqlState);
                    var both = await proof.ConfigurationDocuments.AsNoTracking().SingleAsync(row => row.Id == runtimeDocuments["a"]);
                    var artifact = new ConfigurationDeliveryArtifact(ConfigurationDocumentCodec.Decode(both.Payload, both.Fingerprint), environment);
                    var resolution = ConfigurationResolutionPlan.Build(artifact, host.Services.GetRequiredService<ConfigurationRenderingCatalog>(),
                        host.Services.GetServices<IConfigurationResolutionBinding>(), default);
                    Assert.Equal(2, resolution.SharedUses.Length);
                    duplicateAccepted = await host.Services.GetRequiredService<IConfigurationApplicationAuthorization>()
                        .AuthorizeAsync(artifact, [resolution.SharedUses[0], resolution.SharedUses[0]], default);
                }
                Assert.Equal(3, workload.CreateWrites());
                await CheckDocuments(client, channel, adopted, "opaque-adopted", adoptedDb.Database!, signingMaterial, 15);
                consumer = await InstallConsumer(client, null);
                await CheckDocuments(client, channel, consumer, "opaque-consumer", provisioned, signingMaterial, 15);
                foreach (var (revision, timeout) in new[] { (2, 15), (3, 30) })
                {
                    var originalObservations = observations;
                    declaration["spec"]!["revision"] = revision;
                    if (revision == 2) declaration["spec"]!["secretRefs"]!["signingKey"]!["secretName"] = "signing-next";
                    else declaration["spec"]!["properties"] = JsonSerializer.SerializeToNode(new SharedDatabaseSettings(adoptedDb.Host!, adoptedDb.Port, user, timeout), SharedDatabaseJson.Default.SharedDatabaseSettings);
                    await ApplyRevision(client, revision - 1, revision);
                    provision = await Refresh(client, "opaque-new", provision, host.Services);
                    Assert.Equal(originalObservations, observations);
                    adopted = await Refresh(client, "opaque-adopted", adopted, host.Services);
                    Assert.True(observations > originalObservations);
                    await CheckDocuments(client, channel, adopted, "opaque-adopted", adoptedDb.Database!, changedSigning, timeout);
                    await CheckRuntimeDocuments(channel, provision, changedSigning, timeout, host.Services);
                    consumer = await Refresh(client, "opaque-consumer", consumer, host.Services);
                    await CheckDocuments(client, channel, consumer, "opaque-consumer", provisioned, changedSigning, timeout);
                    Assert.Equal(1, writes);
                    Assert.Equal(revision - 1, workload.UpdateWrites());
                    Assert.Equal(3, workload.CreateWrites());
                }
            }
            await using (var restarted = OperatorHostApplication.Build(args, Compose))
            {
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
                using var channel = GrpcChannel.ForAddress(restarted.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                var repeat = await client.ExecuteGenerationAsync(new() { DeploymentId = provision.DeploymentId, Generation = provision.Generation });
                Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, repeat.Status);
                Assert.Equal(1, writes);
                await CheckRuntimeDocuments(channel, provision, changedSigning, 30, restarted.Services, replay: true);
                var revoked = new SharedCredentialScope(environment, ProviderInstanceId.Parse(providerId), ProviderConfigurationRevisionNumber.Create(3), SigningKeySlot,
                    SharedCredentialUse.ApplicationDelivery, signingNext);
                Assert.Equal(SharedCredentialRevocationOutcome.Revoked, await restarted.Services.GetRequiredService<ISharedCredentialAdministration>().RevokeAsync(revoked, "fixture", default));
                var runtimeDenied = await Assert.ThrowsAsync<RpcException>(() => DeliverRuntime(channel, provision, "a", restarted.Services));
                Assert.Equal(StatusCode.PermissionDenied, runtimeDenied.StatusCode);
                Assert.NotEmpty((await DeliverRuntime(channel, provision, "b", restarted.Services)).Json);
                Assert.NotEmpty((await DeliverRuntime(channel, provision, "c", restarted.Services)).Json);
                var denied = await Assert.ThrowsAsync<RpcException>(() => Deliver(channel, "opaque-consumer", "a"));
                Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
                Assert.NotEmpty((await MeasureExportDelivery(channel, "b")).Json);
                Assert.Equal(PlanningStatus.PlanInputUnavailable, (await client.CreatePlanAsync(new() { EnvironmentId = "pilot", InstalledApplicationId = "opaque-consumer" })).Status);
                var apiOnly = await InstallConsumer(client, consumer);
                await CheckDocuments(client, channel, apiOnly, "opaque-consumer", provisioned, changedSigning, 30, components: ["b"]);
            }
            await using (var data = new NpgsqlConnection(adoptedDb.ConnectionString))
            {
                await data.OpenAsync();
                Assert.Equal("preserved", await new NpgsqlCommand("SELECT value FROM retained_data", data).ExecuteScalarAsync());
            }

            Assert.True(retainedDeliveryReads.CommandsFor("DeliverRuntime") > 0);
            Console.WriteLine($"Retained shared runtime delivery audit: {retainedDeliveryReads.Totals}; outside={retainedDeliveryReads.Outside}; historical={retainedDeliveryReads.Count}.");
            Assert.True(retainedDeliveryReads.Count == 0, $"Historical shared runtime delivery commands: {retainedDeliveryReads.Summary}.");
            Assert.Equal(0, retainedDeliveryReads.Outside);
            Assert.True(exportDeliveryReads.CommandsFor("Deliver") > 0);
            Console.WriteLine($"Export shared delivery audit: {exportDeliveryReads.Totals}; outside={exportDeliveryReads.Outside}; historical={exportDeliveryReads.Count}; duplicateAccepted={duplicateAccepted}.");
            Assert.True(exportDeliveryReads.Count == 0 && !duplicateAccepted, $"Historical export commands: {exportDeliveryReads.Summary}; duplicateAccepted={duplicateAccepted}.");
            Assert.Equal(0, exportDeliveryReads.Outside);
            DurableDeploymentPlanningTests.SupersededGenerationReads.VerifyDetector();
            Assert.True(previewReads.CommandsFor("PreviewReconfigure") > 0);
            Console.WriteLine($"Current-head impact preview audit: {previewReads.Totals}; outside={previewReads.Outside}; historical={previewReads.Count}.");
            Assert.True(previewReads.Count == 0, $"Historical impact preview commands: {previewReads.Summary}.");
            Assert.True(previewReads.Outside == 0, $"Outside preview commands: {previewReads.OutsideSummary}.");
            Assert.Equal(1, previewReads.CurrentAppliedPlanQueries);
            Assert.True(provisionRefreshReads.CompleteRpcCoverage);
            Assert.True(provisionRefreshReads.CurrentExportHeadQueries > 0);
            Console.WriteLine($"Provision current export dependency query count={provisionRefreshReads.CurrentExportHeadQueries}.");
            Assert.True(new[] { "Plan", "Commit", "Execute" }.All(phase => adoptRefreshReads.CommandsFor(phase) > 0));
            Console.WriteLine($"Provision refresh audit: {provisionRefreshReads.Totals}; outside={provisionRefreshReads.Outside}; historical={provisionRefreshReads.Count}.");
            Console.WriteLine($"Adopt refresh audit: {adoptRefreshReads.Totals}; outside={adoptRefreshReads.Outside}; historical={adoptRefreshReads.Count}.");
            Assert.True(provisionRefreshReads.Count == 0 && adoptRefreshReads.Count == 0,
                $"Historical Provision refresh commands: {provisionRefreshReads.Summary}; Adopt: {adoptRefreshReads.Summary}.");
            Assert.Equal(0, provisionRefreshReads.Outside + adoptRefreshReads.Outside);

            async Task ApplyRevision(ManifestOperator.ManifestOperatorClient client, int previous, int revision)
            {
                Assert.Equal(ProviderStatus.Created, (await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(declaration.ToJsonString()) })).Status);
                Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(new()
                { Environment = "pilot", Alias = "opaque.primary", Expected = new() { Name = "opaque", Revision = previous }, Target = new() { Name = "opaque", Revision = revision } })).Status);
            }
            async Task<DurableCommitSummary> Install(ManifestOperator.ManifestOperatorClient client, string application, string name, bool adopt)
            {
                var manifest = JsonNode.Parse("""
                    {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"placeholder"},"spec":{
                    "resources":{"referenced":{"type":"test.shared-database/v1","providerRef":"opaque.primary","properties":{"name":"placeholder"}}},
                    "components":{"a":{"documents":{"settings":{"fileName":"settings.json","format":"json","template":{}}},"bindings":{"access":{"target":{"kind":"local-resource","resourceRef":"referenced"},"documentProjections":[{"documentRef":"settings","path":"/access","rendererRef":"test.shared-database/v1"}]}}}}}}}
                    """u8)!;
                manifest["manifest"]!["metadata"]!["id"] = application;
                var spec = manifest["manifest"]!["spec"]!;
                spec["resources"]!["referenced"]!["properties"]!["name"] = name;
                if (!adopt) spec["exports"] = JsonNode.Parse("""{"access":{"resourceRef":"referenced","contract":"test.shared-database-output/v1"}}"""u8);
                var components = spec["components"]!.AsObject();
                components["b"] = components["a"]!.DeepClone();
                components["b"]!["bindings"]!["access"]!["options"] = JsonNode.Parse("""{"selection":"api","timeout":15}"""u8);
                components["c"] = components["a"]!.DeepClone();
                components["c"]!["bindings"]!["access"]!["options"] = JsonNode.Parse("""{"selection":"none","includeTimeout":false}"""u8);
                if (!adopt)
                    foreach (var component in components)
                        component.Value!["workloads"] = JsonNode.Parse("""
                            {"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary","properties":{"image":{"reference":"registry.example/opaque:v1"},"configuration":{"documents":["settings"]}}}}
                            """u8);
                var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(manifest.ToJsonString()) });
                Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
                var request = new CreatePlanRequest { EnvironmentId = "pilot", Reference = imported.Created.Revision.Reference, Precondition = PlanningPrecondition.ExpectedAbsence };
                if (adopt)
                {
                    request.Acquisitions = new();
                    request.Acquisitions.AdoptGroups.Add(new PlanAcquisitionGroup
                    {
                        Credentialless = true,
                        Resources = { "referenced" },
                        Input = new() { Format = DeliveryFormat, Json = JsonSerializer.Serialize(new SharedDatabaseInput(name), SharedDatabaseJson.Default.SharedDatabaseInput) }
                    });
                }
                var plan = await client.CreatePlanAsync(request);
                Assert.Equal(PlanningStatus.Planned, plan.Status);
                Assert.Single(plan.Plan.Operations);
                return await CommitAndExecute(client, plan, withWorkload: !adopt);
            }
            async Task<DurableCommitSummary> InstallConsumer(ManifestOperator.ManifestOperatorClient client, DurableCommitSummary? previous)
            {
                var manifest = JsonNode.Parse("""
                    {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"opaque-consumer"},"spec":{
                    "components":{"b":{"documents":{"settings":{"fileName":"settings.json","format":"json","template":{}}},"bindings":{"access":{
                    "target":{"kind":"application-export","applicationId":"opaque-new","exportRef":"access","contract":"test.shared-database-output/v1"},
                    "options":{"selection":"api","timeout":15},"documentProjections":[{"documentRef":"settings","path":"/access","rendererRef":"test.shared-database/v1"}]}}}}}}}
                    """u8)!;
                if (previous is not null) manifest["applicationVersion"] = "2";
                else
                {
                    var components = manifest["manifest"]!["spec"]!["components"]!.AsObject();
                    components["a"] = components["b"]!.DeepClone();
                    components["a"]!["bindings"]!["access"]!.AsObject().Remove("options");
                }
                var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(manifest.ToJsonString()) });
                Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
                var request = new CreatePlanRequest
                {
                    EnvironmentId = "pilot",
                    Reference = imported.Created.Revision.Reference,
                    Precondition = previous is null ? PlanningPrecondition.ExpectedAbsence : PlanningPrecondition.ExpectedGeneration
                };
                if (previous is not null) request.ExpectedGeneration = previous.Generation;
                var plan = await client.CreatePlanAsync(request);
                Assert.Equal(PlanningStatus.Planned, plan.Status);
                Assert.Empty(plan.Plan.Operations);
                return await CommitAndExecute(client, plan, withWorkload: false);
            }
            async Task<DurableCommitSummary> Refresh(ManifestOperator.ManifestOperatorClient client, string application, DurableCommitSummary before, IServiceProvider services)
            {
                var measurePreview = before.Generation == 2 && application == "opaque-new";
                if (measurePreview)
                {
                    await using var catalog = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                    var heads = await catalog.ApplicationDeployments.AsNoTracking().ToArrayAsync();
                    Assert.Equal(3, heads.Length);
                    Assert.All(heads, head => { Assert.Equal(2L, head.AppliedGeneration); Assert.Equal(2L, head.DesiredGeneration); });
                    var ids = heads.Select(head => head.Id).ToArray();
                    var plans = await catalog.DeploymentGenerations.AsNoTracking().Where(row => ids.Contains(row.DeploymentId) && row.Generation < 2)
                        .Select(row => row.PlanId).ToArrayAsync();
                    var stages = await catalog.GenerationStageCheckpoints.AsNoTracking().Where(row => ids.Contains(row.DeploymentId) && row.Generation < 2)
                        .Select(row => row.Id).ToArrayAsync();
                    previewReads.SupersededIds = plans.Concat(stages).ToHashSet();
                    previewReads.Phase = "PreviewReconfigure";
                    previewReads.MinimumGeneration = 2;
                }
                PreviewReconfigureReply preview;
                try { preview = await client.PreviewReconfigureAsync(new() { Environment = "pilot", Provider = "opaque.primary" }); }
                finally { previewReads.MinimumGeneration = 0; }
                Assert.Equal(ReconfigureImpactStatus.Found, preview.Status);
                var selected = preview.Applications.Single(value => value.ApplicationId == application);
                Assert.Equal(new[] { "a" }, selected.Components.Where(component => component.Documents.Count != 0).Select(component => component.Component));
                if (application == "opaque-new") Assert.Equal(new[] { "a" }, selected.Components.Where(component => component.Workloads.Count != 0).Select(component => component.Component));
                var expectation = new Haby.Operator.Contracts.ReconfigurePlanExpectation
                {
                    DeploymentId = selected.DeploymentId,
                    AppliedGeneration = selected.AppliedGeneration,
                    Revision = selected.TargetRevision.Clone(),
                    SelectionToken = selected.SelectionToken
                };
                expectation.Owners.AddRange(selected.Owners.Select(owner => owner.Clone()));
                var audit = before.Generation == 2 ? application switch
                {
                    "opaque-new" => provisionRefreshReads,
                    "opaque-adopted" => adoptRefreshReads,
                    _ => null
                } : null;
                if (audit is not null)
                {
                    await using var catalog = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                    var deployment = Guid.Parse(before.DeploymentId);
                    var plans = await catalog.DeploymentGenerations.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation < before.Generation)
                        .Select(row => row.PlanId).ToArrayAsync();
                    var stages = await catalog.GenerationStageCheckpoints.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation < before.Generation)
                        .Select(row => row.Id).ToArrayAsync();
                    audit.SupersededIds = plans.Concat(stages).ToHashSet();
                    audit.Phase = "Plan";
                    audit.MinimumGeneration = before.Generation;
                }
                try
                {
                    var plan = await client.CreatePlanAsync(new() { EnvironmentId = "pilot", InstalledApplicationId = application, ReconfigureExpectation = expectation });
                    Assert.Equal(PlanningStatus.Planned, plan.Status);
                    Assert.Empty(plan.Plan.Operations);
                    if (application == "opaque-consumer") Assert.Empty(plan.Plan.ReusedResources);
                    else Assert.Single(plan.Plan.ReusedResources);
                    var accepted = await CommitAndExecute(client, plan, withWorkload: application == "opaque-new", audit);
                    Assert.Equal(before.DeploymentId, accepted.DeploymentId);
                    Assert.Equal(before.Generation + 1, accepted.Generation);
                    return accepted;
                }
                finally { if (audit is not null) audit.MinimumGeneration = 0; }
            }
            async Task CheckRuntimeDocuments(GrpcChannel channel, DurableCommitSummary commit, string signing, int timeout, IServiceProvider services, bool replay = false)
            {
                await using var catalog = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                var deployment = Guid.Parse(commit.DeploymentId);
                var current = await catalog.ConfigurationDocuments.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation == commit.Generation)
                    .ToDictionaryAsync(row => row.Component, row => row.Id);
                Assert.Equal(commit.Generation == 1 ? 3 : 1, current.Count);
                if (commit.Generation > 1)
                {
                    Assert.Equal("a", Assert.Single(current).Key);
                    Assert.Empty(await catalog.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation == commit.Generation && row.Component != "a").ToArrayAsync());
                    var managed = await catalog.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Component == "a");
                    var original = await catalog.OwnedObjects.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == managed.Id && row.Role == "deployment");
                    var updated = await catalog.ManagedObjectStates.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == managed.Id && row.Role == "deployment");
                    Assert.Equal(DeploymentIntents.DecodeReceipt(original.Payload).Uid, DeploymentIntents.DecodeReceipt(updated.Payload).Uid);
                }
                foreach (var (component, document) in current)
                {
                    if (replay) Assert.Equal(runtimeDocuments[component], document);
                    else runtimeDocuments[component] = document;
                }
                foreach (var component in new[] { "a", "b", "c" })
                    CheckValue((await DeliverRuntime(channel, commit, component, services)).Json, component, provisioned, signing, timeout);
            }
            async Task<DeliverConfigurationReply> DeliverRuntime(GrpcChannel channel, DurableCommitSummary commit, string component, IServiceProvider services)
            {
                await using var catalog = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                var deployment = Guid.Parse(commit.DeploymentId);
                var managed = await catalog.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Component == component);
                var binding = await catalog.RuntimeIdentityBindings.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == managed.Id);
                var account = RuntimeIdentityCodec.Receipt((await catalog.OwnedObjects.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == managed.Id && row.Role == RuntimeIdentityCodec.Role)).Payload);
                var document = runtimeDocuments[component];
                var pod = $"fixture-{component}-{document:N}";
                var token = pod + "-token";
                kubernetes.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid, token, pod);
                var measure = commit.Generation == 3 && component == "b";
                if (measure)
                {
                    var plans = await catalog.DeploymentGenerations.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation < commit.Generation)
                        .Select(row => row.PlanId).ToArrayAsync();
                    var stages = await catalog.GenerationStageCheckpoints.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation < commit.Generation)
                        .Select(row => row.Id).ToArrayAsync();
                    retainedDeliveryReads.SupersededIds = plans.Concat(stages).ToHashSet();
                    retainedDeliveryReads.Phase = "DeliverRuntime";
                    retainedDeliveryReads.MinimumGeneration = commit.Generation;
                }
                try
                {
                    return await new ConfigurationDelivery.ConfigurationDeliveryClient(channel).DeliverRuntimeAsync(new() { BindingId = binding.Id.ToString("D"), RevisionId = document.ToString("D") },
                        new Metadata { { "authorization", "Bearer " + token } });
                }
                finally { retainedDeliveryReads.MinimumGeneration = 0; }
            }
            async Task CheckDocuments(ManifestOperator.ManifestOperatorClient client, GrpcChannel channel, DurableCommitSummary commit,
                string application, string name, string signing, int timeout, IReadOnlyList<string>? components = null)
            {
                foreach (var component in components ?? (application == "opaque-consumer" ? ["a", "b"] : ["a", "b", "c"]))
                {
                    var selector = new ConfigurationDocumentRequest
                    {
                        Environment = "pilot",
                        ApplicationId = application,
                        Generation = commit.Generation,
                        ComponentId = component,
                        DocumentId = "settings"
                    };
                    var document = await client.MaterializeConfigurationAsync(selector);
                    Assert.True(document.Status is ConfigurationDocumentStatus.Created or ConfigurationDocumentStatus.Found);
                    var access = await client.CreateConfigurationAccessAsync(new() { Selector = selector });
                    Assert.Equal(ConfigurationAccessStatus.Created, access.Status);
                    grants[application + "." + component] = (access, document.Artifact.RevisionId);
                    var delivered = application == "opaque-consumer" && commit.Generation == 3
                        ? await MeasureExportDelivery(channel, component) : await Deliver(channel, application, component);
                    CheckValue(delivered.Json, component, name, signing, timeout);
                }
            }
            void CheckValue(ByteString bytes, string component, string name, string signing, int timeout)
            {
                using var json = JsonDocument.Parse(bytes.Memory);
                var value = json.RootElement.GetProperty("access"u8);
                Assert.Equal(name, value.GetProperty("namespace"u8).GetString());
                Assert.Equal(adoptedDb.Host + ":" + adoptedDb.Port, value.GetProperty("endpoint"u8).GetString());
                Assert.False(value.TryGetProperty("user"u8, out _));
                Assert.False(value.TryGetProperty("system"u8, out _));
                if (component == "c")
                {
                    Assert.False(value.TryGetProperty("timeout"u8, out _));
                    Assert.False(value.TryGetProperty("apiToken"u8, out _));
                }
                else
                {
                    Assert.Equal(component == "a" ? timeout : 15, value.GetProperty("timeout"u8).GetInt32());
                    Assert.True(value.GetProperty("apiToken"u8).GetString() == apiMaterial);
                }
                if (component == "a") Assert.True(value.GetProperty("signingKey"u8).GetString() == signing);
                else Assert.False(value.TryGetProperty("signingKey"u8, out _));
            }
            async Task<DeliverConfigurationReply> MeasureExportDelivery(GrpcChannel channel, string component)
            {
                exportDeliveryReads.SupersededIds = retainedDeliveryReads.SupersededIds;
                exportDeliveryReads.Phase = "Deliver";
                exportDeliveryReads.MinimumGeneration = 3;
                try { return await Deliver(channel, "opaque-consumer", component); }
                finally { exportDeliveryReads.MinimumGeneration = 0; }
            }
            Task<DeliverConfigurationReply> Deliver(GrpcChannel channel, string application, string component)
            {
                var grant = grants[application + "." + component];
                return new ConfigurationDelivery.ConfigurationDeliveryClient(channel).DeliverAsync(new() { RevisionId = grant.Revision },
                    new Metadata { { "authorization", "Bearer " + grant.Access.Credential } }).ResponseAsync;
            }
        }
        finally
        {
            await new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{provisioned}\"", administrator).ExecuteNonQueryAsync();
            await new NpgsqlCommand($"DROP ROLE \"{user}\"", administrator).ExecuteNonQueryAsync();
        }
    }

    private static async Task<SecretRef> CreateSecret(ManifestOperator.ManifestOperatorClient client, string name, string material)
    {
        var reply = await client.CreateSecretAsync(new()
        {
            Environment = "pilot",
            Name = name,
            Purpose = "SharedApplicationCredential",
            RequestId = Guid.NewGuid().ToString("D"),
            Material = ByteString.CopyFromUtf8(material)
        });
        Assert.Equal(SecretStatus.Created, reply.Status);
        return Secret(reply.Secret.SecretId, Assert.Single(reply.Secret.Versions).VersionId);
    }

    private static async Task<DurableCommitSummary> CommitAndExecute(ManifestOperator.ManifestOperatorClient client, PlanningReply plan, bool withWorkload = false, DurableDeploymentPlanningTests.SupersededGenerationReads? audit = null)
    {
        if (audit is not null) audit.Phase = "Commit";
        var committed = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, committed.Status);
        if (audit is not null) audit.Phase = "Execute";
        var execution = await client.ExecuteGenerationAsync(new() { DeploymentId = committed.Commit.DeploymentId, Generation = committed.Commit.Generation });
        Assert.Equal(withWorkload ? GenerationExecutionStatus.ResourcesReady : GenerationExecutionStatus.Succeeded, execution.Status);
        if (withWorkload)
        {
            var generation = new GenerationRequest { DeploymentId = committed.Commit.DeploymentId, Generation = committed.Commit.Generation };
            if (audit is not null) audit.Phase = "Submit";
            var submitted = await client.SubmitGenerationAsync(generation);
            Assert.True(submitted.Outcome == "submitted", submitted.Outcome + "/" + submitted.Reason);
            if (audit is not null) audit.Phase = "Wait";
            var ready = await client.WaitGenerationAsync(new()
            {
                DeploymentId = generation.DeploymentId,
                Generation = generation.Generation,
                RequestId = "opaque-effective-" + generation.Generation
            });
            Assert.True(ready.CurrentApplied, ready.Outcome + "/" + ready.CompletionReason);
        }
        else Assert.Equal(committed.Commit.Generation, execution.Progress.AppliedGeneration);
        return committed.Commit;
    }
}
