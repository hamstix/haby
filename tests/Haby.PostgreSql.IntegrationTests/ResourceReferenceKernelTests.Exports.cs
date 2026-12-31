using System.Data.Common;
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
using Haby.Operator.Contracts;
using ReconfigureImpactAction = Haby.Operator.Contracts.ReconfigureImpactAction;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Haby.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ResourceReferenceKernelTests
{

    private static void ConfigureExportWorkloadFixture(IServiceCollection services, WorkloadPlanAbsenceFixture? kubernetes,
        DurableDeploymentPlanningTests.ImportedWorkloadFixture? workload)
    {
        if (kubernetes is not null)
        {
            services.Remove(Assert.Single(services, registration =>
                registration.ServiceType == typeof(IProviderPreflightHandler) && registration.ImplementationType == typeof(KubernetesPreflightHandler)));
            services.AddInternalKubernetesFixturePreflight(provider => new InternalKubernetesFixturePreflight(
                provider.GetRequiredService<KubernetesProviderConfigurationCodec>(), provider.GetRequiredService<ISecretStore>(),
                kubernetes.CheckFixtureConfigurationAsync));
        }
        if (workload is not null)
            services.AddSingleton<InternalDurableActions>(provider => new(
                provider.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(),
                [workload.Create, workload.Identity, workload.Update],
                provider.GetServices<IProviderConfigurationCodec>(), provider.GetServices<IExternalOperationOutputContract>(),
                provider.GetRequiredService<DurableActionAdmission>(), provider.GetRequiredService<DurableOperationSerialization>(),
                provider.GetRequiredService<TimeProvider>(), configurationPreparation: provider.GetRequiredService<InternalWorkloadConfiguration>(),
                reuseVerifiers: provider.GetServices<IDurableResourceReuseVerifier>()));
    }

    [Fact]
    public Task Public_consumer_plan_resolves_an_applied_producer_export() => ExerciseExportAsync(null);

    [Fact]
    public Task Public_export_consumer_commit_blocks_owner_removal_under_contention() => ExerciseExportAsync(true);

    [Fact]
    public Task Public_owner_removal_blocks_consumer_commit_under_contention() => ExerciseExportAsync(false);

    [Fact]
    public Task Public_owner_release_adds_peer_without_displacing_a_live_export() =>
        ExerciseExportAsync(null, withWorkload: true, withPeer: true);

    [Fact]
    public Task Public_image_only_owner_update_preserves_existing_consumer_delivery() => ExerciseExportAsync(null, withWorkload: true);

    [Fact]
    public Task Public_Workload_provisions_stock_PostgreSql_pair_and_delivers_both_connections() =>
        ExerciseExportAsync(null, stockImport: false);

    [Fact]
    public Task Public_Workload_imports_stock_PostgreSql_pair_and_delivers_both_connections() =>
        ExerciseExportAsync(null, stockImport: true);

    [Fact]
    public Task Applied_export_consumer_adds_its_first_local_pair_on_update() =>
        ExerciseExportAsync(null, firstStockUpdate: true);

    [Fact]
    public Task Applied_export_consumer_refreshes_an_independently_authorized_owner_connection() =>
        ExerciseExportAsync(null, refreshExport: true);

    [Fact]
    public Task Applied_Workload_consumer_rolls_out_a_shared_connection_without_changing_its_stock_pair() =>
        ExerciseExportAsync(null, stockImport: false, refreshExport: true);

    private async Task ExerciseExportAsync(bool? consumerFirst, bool withWorkload = false, bool? stockImport = null,
        bool firstStockUpdate = false, bool refreshExport = false, bool withPeer = false)
    {
        var stockConsumer = stockImport.HasValue;
        var catalog = await CreateDatabaseAsync("export_catalog_");
        var source = new NpgsqlConnectionStringBuilder(await CreateDatabaseAsync("export_source_"));
        var rendering = new SharedDatabaseRendering();
        var gate = new ExportCommitGate();
        var impactReads = new ImpactReadCounter();
        await using var kubernetes = withWorkload || stockConsumer ? new WorkloadPlanAbsenceFixture() : null;
        var workload = withWorkload || stockConsumer ? DurableDeploymentPlanningTests.ImportedWorkloadHandlers(distinctOwnedUids: withPeer) : null;
        if (kubernetes is not null)
        {
            await kubernetes.StartAsync();
            var application = stockConsumer ? "events-worker" : "events-api";
            kubernetes.ExpectMissing("/apis/apps/v1/namespaces/test/deployments/" + application + "-worker-main");
            kubernetes.ExpectMissing("/api/v1/namespaces/test/serviceaccounts/" + application + "-worker-main-runtime");
        }
        SharedCredentialScope? systemAccess = null;
        SharedCredentialScope? refreshedSystemAccess = null;
        var reads = 0;
        var login = "export_" + Guid.NewGuid().ToString("N");
        var password = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using var administrator = new NpgsqlConnection(source.ConnectionString);
        await administrator.OpenAsync();
        await using (var setup = new NpgsqlCommand($"""
            CREATE TABLE event_log (event text NOT NULL);
            CREATE ROLE "{login}" LOGIN PASSWORD '{password}';
            GRANT INSERT ON event_log TO "{login}";
            """, administrator))
            await setup.ExecuteNonQueryAsync();

        var stock = stockConsumer || firstStockUpdate || refreshExport ? new PostgreSqlPairImportTests(fixture) : null;
        try
        {
            var pair = stockImport is true ? await stock!.ExistingPair() : null;
            var prepared = stock is null ? default : await stock.PrepareCatalog(PostgreSqlTransportMode.Disable, null, catalog);
            await ExerciseAsync(pair, stock is null ? null : prepared.Environment);
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand($"""REVOKE INSERT ON event_log FROM "{login}"; DROP ROLE "{login}";""", administrator);
            await cleanup.ExecuteNonQueryAsync();
            if (stock is not null) await stock.DisposeAsync();
        }

        async Task<string> Ownership()
        {
            await using var query = new NpgsqlCommand("""
                SELECT d.oid::text || ':' || d.datdba::text || ':' || coalesce(d.datacl::text, '') || ':' ||
                    c.oid::text || ':' || c.relowner::text || ':' || coalesce(c.relacl::text, '')
                FROM pg_database d CROSS JOIN pg_class c
                WHERE d.datname=current_database() AND c.oid='event_log'::regclass
                """, administrator);
            return Assert.IsType<string>(await query.ExecuteScalarAsync());
        }

        Task<uint?> Observe(string name, SharedCredentialScope scope, IServiceProvider services, CancellationToken token)
        {
            if (name != source.Database || scope != systemAccess && scope != refreshedSystemAccess) return Task.FromResult<uint?>(null);
            Interlocked.Increment(ref reads);
            return ObserveSharedDatabaseAsync(source, name, login, scope, services, token);
        }

        void Compose(IServiceCollection services)
        {
            ConfigureSharedDatabaseAdapter(services, source.Database!, () => systemAccess!, Observe,
                (_, _) => throw new InvalidOperationException("An export consumer cannot provision a database."), rendering);
            services.AddSingleton(new OutputContractDefinition(OutputContractId.Create("test.other-output/v1"), "{}"));
            services.AddSingleton<IDurableResourceReuseVerifier>(sp => new ExportImportReuseVerifier(sp, Observe));
            services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(gate, impactReads));
            ConfigureExportWorkloadFixture(services, kubernetes, workload);
        }

        async Task ExerciseAsync(PostgreSqlPairImportTests.Pair? pair, EnvironmentRecordId? stockEnvironment)
        {
            string[] args = ["--Haby:PostgreSql:ConnectionString=" + catalog, "--Haby:Tls:Enabled=false", "--Haby:Port=0"];
            await using var host = OperatorHostApplication.Build(args, Compose);
            await host.Services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            Haby.Operator.Contracts.ReconfigurePlanExpectation? refreshedConsumerExpectation = null;
            var environment = stockEnvironment;
            if (environment is null)
            {
                var created = await client.CreateEnvironmentAsync(new() { Name = "pilot" });
                Assert.Equal(EnvironmentStatus.Created, created.Status);
                environment = EnvironmentRecordId.Parse(created.Environment.RecordId);
            }
            if (kubernetes is not null)
                await PostgreSqlPairImportTests.ArrangeWorkloadProvider(host.Services,
                    environment!, kubernetes);
            var secret = await client.CreateSecretAsync(new()
            {
                Environment = "pilot",
                Name = "shared",
                Purpose = "SharedApplicationCredential",
                RequestId = Guid.NewGuid().ToString("D"),
                Material = ByteString.CopyFromUtf8(password)
            });
            Assert.Equal(SecretStatus.Created, secret.Status);
            var declaration = JsonNode.Parse("""
                {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"shared","environment":"pilot"},"spec":{
                  "revision":1,"providerKind":"test.shared-database/v1","configurationContract":"test.shared-database-config/v1",
                  "implementationId":"test.shared-database/v1","properties":{},
                  "secretRefs":{"system":{"secretName":"shared","version":1},"application":{"secretName":"shared","version":1}}}}
                """u8)!;
            declaration["spec"]!["properties"] = JsonSerializer.SerializeToNode(
                new SharedDatabaseSettings(source.Host!, source.Port, login), SharedDatabaseJson.Default.SharedDatabaseSettings);
            var provider = await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(declaration.ToJsonString()) });
            Assert.Equal(ProviderStatus.Created, provider.Status);
            systemAccess = new(environment!, ProviderInstanceId.Parse(provider.Provider.InstanceId),
                ProviderConfigurationRevisionNumber.Create(1), SystemSlot, SharedCredentialUse.SystemAccess,
                Secret(secret.Secret.SecretId, Assert.Single(secret.Secret.Versions).VersionId));
            Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(new()
            { Environment = "pilot", Alias = "shared.primary", ExpectedAbsent = true, Target = new() { Name = "shared", Revision = 1 } })).Status);

            const string consumerManifest = """
                {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"events-worker"},"spec":{
                  "components":{"worker":{"documents":{"settings":{"fileName":"settings.json","format":"json","template":{}}},
                  "bindings":{"store":{"target":{"kind":"application-export","applicationId":"events-api","exportRef":"event-log","contract":"test.shared-database-output/v1"},
                  "documentProjections":[{"documentRef":"settings","path":"/ConnectionString","rendererRef":"test.shared-database/v1"}]}}}}}}}
                """;
            JsonObject? stockEnvelope = null;
            var localDatabase = pair?.Database ?? "export_local_" + Guid.NewGuid().ToString("N");
            if (stockConsumer)
            {
                stockEnvelope = PostgreSqlPairImportTests.WorkloadDeclaration("events-worker");
                var spec = stockEnvelope["manifest"]!["spec"]!;
                spec["resources"]!["db"]!["properties"]!["name"] = localDatabase;
                var resources = (JsonObject)spec["resources"]!;
                var localLogin = resources["app-login"]!;
                resources.Remove("app-login");
                resources["referenced"] = localLogin;
                if (pair is null) localLogin["properties"]!["schema"] = "app";
                var bindings = spec["components"]!["worker"]!["bindings"]!;
                bindings["use"]!["target"]!["resourceRef"] = "referenced";
                bindings["store"] = JsonNode.Parse(consumerManifest)!["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!["store"]!.DeepClone();
            }
            var consumer = await Import(stockEnvelope?.ToJsonString() ?? consumerManifest);
            const string producerManifest = """
                {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"events-api"},"spec":{
                  "resources":{"referenced":{"type":"test.shared-database/v1","providerRef":"shared.primary","properties":{"name":"portable"}}},
                  "exports":{"event-log":{"resourceRef":"referenced","contract":"test.shared-database-output/v1"},
                  "profiled":{"resourceRef":"referenced","contract":"test.shared-database-output/v1","accessProfile":"unsupported"}}}}}
                """;
            var ownerSpec = JsonNode.Parse(producerManifest)!;
            if (withWorkload)
                ownerSpec["manifest"]!["spec"]!["components"] = JsonNode.Parse("""
                    {"worker":{"documents":{"settings":{"fileName":"settings.json","format":"json","template":{}}},
                    "workloads":{"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary",
                    "properties":{"image":{"reference":"registry.example/events:v1"},"configuration":{"documents":["settings"]}}}}}}
                    """u8);
            var producer = await Import(ownerSpec.ToJsonString());

            var proposed = new CreatePlanRequest
            {
                EnvironmentId = "pilot",
                Reference = producer,
                Precondition = PlanningPrecondition.ExpectedAbsence,
                Acquisitions = new()
            };
            proposed.Acquisitions.ReferenceGroups.Add(new PlanAcquisitionGroup
            {
                Credentialless = true,
                Resources = { Referenced.Value },
                Input = new()
                {
                    Format = DeliveryFormat,
                    Json = JsonSerializer.Serialize(new SharedDatabaseInput(source.Database!), SharedDatabaseJson.Default.SharedDatabaseInput)
                }
            });
            if (consumerFirst is null && !withWorkload && stockImport is not true) await RefusedAsync(consumer);
            var producerPlan = await client.CreatePlanAsync(proposed);
            Assert.Equal(PlanningStatus.Planned, producerPlan.Status);
            var committed = await client.CommitPlanAsync(new() { PlanId = producerPlan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, committed.Status);
            if (consumerFirst is null && !withWorkload && !stockConsumer) await RefusedAsync(consumer);
            var executed = await client.ExecuteGenerationAsync(new()
            { DeploymentId = committed.Commit.DeploymentId, Generation = committed.Commit.Generation });
            if (!withWorkload)
            {
                Assert.Equal(GenerationExecutionStatus.Succeeded, executed.Status);
                Assert.Equal(committed.Commit.Generation, executed.Progress.AppliedGeneration);
            }
            else
            {
                Assert.Equal(GenerationExecutionStatus.ResourcesReady, executed.Status);
                await RefusedAsync(consumer);
                await ApplyWorkloadAsync(committed.Commit);
                kubernetes!.AssertReads(1);
            }

            var observedReads = reads;
            var ownership = await Ownership();
            var factory = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            Guid originalResourceAttempt;
            await using (var read = await factory.CreateDbContextAsync())
            {
                Assert.Single(await read.ResourceManagement.AsNoTracking().ToArrayAsync());
                originalResourceAttempt = await ResourceAttemptAsync(read);
            }

            if (consumerFirst is null && !withWorkload && !stockConsumer)
            {
                Assert.Equal(EnvironmentStatus.Created, (await client.CreateEnvironmentAsync(new() { Name = "foreign" })).Status);
                await RefusedAsync(consumer, "foreign");
                foreach (var (application, field, value) in new[]
                {
                    ("unknown-export", "exportRef", "absent"),
                    ("wrong-contract", "contract", "test.other-output/v1"),
                    ("wrong-profile", "exportRef", "profiled")
                })
                {
                    var invalid = JsonNode.Parse(consumerManifest)!;
                    invalid["manifest"]!["metadata"]!["id"] = application;
                    invalid["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!["store"]!["target"]![field] = value;
                    await RefusedAsync(await Import(invalid.ToJsonString()));
                }
                await using var verify = await factory.CreateDbContextAsync();
                Assert.Single(await verify.DurablePlans.AsNoTracking().ToArrayAsync());
                Assert.Single(await verify.ApplicationDeployments.AsNoTracking().ToArrayAsync());
                Assert.Empty(await verify.ConfigurationDocuments.AsNoTracking().ToArrayAsync());
            }
            if (stockEnvelope is not null)
            {
                var localLogin = pair?.Login ?? PostgreSqlPairResourceAdmission.RoleName(new(environment!,
                    ApplicationRecordId.Parse(consumer.ApplicationRecordId), ManifestLocalId.Create("referenced")));
                if (pair is null) stock!.TrackProvisionedPair(localDatabase, localLogin);
                var proposal = Proposal(consumer);
                if (pair is not null)
                {
                    var names = PostgreSqlExistingPairPreparer.Encode(new(pair.Database, pair.Login, pair.Input.Schema));
                    proposal.Acquisitions = new()
                    {
                        ReferenceGroups = { new PlanAcquisitionGroup
                        {
                            Resources = { "db", "referenced" }, Input = new() { Format = names.Format, Json = names.Json },
                            Credential = new() { Slot = "application-password", InputName = "database-login" }
                        } },
                        ProtectedInputs = { new PlanProtectedInput { Name = "database-login", Material = ByteString.CopyFromUtf8(pair.Password) } }
                    };
                }
                var acquisition = pair is null ? "Provision" : "Import";
                PlanningReply planned;
                try { planned = await client.CreatePlanAsync(proposal); }
                finally { proposal.Acquisitions?.ProtectedInputs.Clear(); }
                Assert.True(planned.Status == PlanningStatus.Planned, $"{acquisition} Plan {planned.Status}");
                Assert.Equal("events-api", Assert.Single(planned.Plan.ApplicationExports).OwnerApplicationId);
                var accepted = await client.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId });
                Assert.True(accepted.Status == CommitStatus.Committed, $"{acquisition} Commit {accepted.Status}");
                var ready = await client.ExecuteGenerationAsync(new()
                { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation });
                Assert.True(ready.Status == GenerationExecutionStatus.ResourcesReady, $"{acquisition} Execute {ready.Status}");
                await ApplyWorkloadAsync(accepted.Commit);
                var originalPublication = await VerifyDeliveryAsync(accepted.Commit, 1, null);

                var initial = await ReadLocalAttemptsAsync(accepted.Commit);
                Assert.NotEmpty(initial);
                CreatePlanRequest updateRequest;
                if (refreshExport)
                {
                    _ = await RefreshSharedOwnerAsync(client);
                    await VerifyImpactAsync(client, ReconfigureImpactAction.Restart);
                    updateRequest = new() { EnvironmentId = "pilot", InstalledApplicationId = "events-worker", ReconfigureExpectation = refreshedConsumerExpectation };
                }
                else
                {
                    stockEnvelope["applicationVersion"] = "v2";
                    stockEnvelope["manifest"]!["spec"]!["components"]!["worker"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] =
                        "registry.example/app:v2";
                    updateRequest = new()
                    {
                        EnvironmentId = "pilot",
                        Reference = await Import(stockEnvelope.ToJsonString()),
                        Precondition = PlanningPrecondition.ExpectedGeneration,
                        ExpectedGeneration = accepted.Commit.Generation
                    };
                }
                var update = await client.CreatePlanAsync(updateRequest);
                Assert.True(update.Status == PlanningStatus.Planned, $"{acquisition} Update Plan {update.Status}");
                Assert.Empty(update.Plan.Operations);
                Assert.Equal(2, update.Plan.ReusedResources.Count);
                var updated = await client.CommitPlanAsync(new() { PlanId = update.Plan.PlanId });
                Assert.True(updated.Status == CommitStatus.Committed, $"{acquisition} Update Commit {updated.Status}");
                Assert.Equal(accepted.Commit.DeploymentId, updated.Commit.DeploymentId);
                var updateExecution = await client.ExecuteGenerationAsync(new()
                { DeploymentId = updated.Commit.DeploymentId, Generation = updated.Commit.Generation });
                Assert.True(updateExecution.Status == GenerationExecutionStatus.ResourcesReady, $"{acquisition} Update Execute {updateExecution.Status}");
                await ApplyWorkloadAsync(updated.Commit);
                await VerifyDeliveryAsync(updated.Commit, 2, originalPublication);
                Assert.Equal(initial, await ReadLocalAttemptsAsync(accepted.Commit));
                Assert.Equal(1, workload!.CreateWrites());
                Assert.Equal(1, workload.UpdateWrites());
                if (refreshExport)
                {
                    await using var verify = await factory.CreateDbContextAsync();
                    var deploymentId = Guid.Parse(accepted.Commit.DeploymentId);
                    var originalDeployment = await verify.OperationOutputs.AsNoTracking().SingleAsync(row => row.DeploymentId == deploymentId &&
                        row.Generation == accepted.Commit.Generation && row.Contract == workload.Create.Contract.OutputContract);
                    var nextDeployment = await verify.OperationOutputs.AsNoTracking().SingleAsync(row => row.DeploymentId == deploymentId &&
                        row.Generation == updated.Commit.Generation && row.Contract == workload.Update.Contract.OutputContract);
                    var before = DeploymentIntents.DecodeReceipt(originalDeployment.Payload);
                    var after = DeploymentIntents.DecodeReceipt(nextDeployment.Payload);
                    Assert.Equal(before.Uid, after.Uid);
                    Assert.Equal(before.Projection.Image, after.Projection.Image);
                    Assert.True(await verify.ConfigurationSharedUses.AsNoTracking().AnyAsync(row => row.Provider == Guid.Parse(systemAccess!.Provider.ToString()) &&
                        row.Revision == 2 && row.Version == Guid.Parse(refreshedSystemAccess!.Reference.SecretVersionId.ToString())));
                }
                Assert.Equal(ownership, await Ownership());
                return;

                async Task<Guid[]> ReadLocalAttemptsAsync(DurableCommitSummary commit)
                {
                    await using var verify = await factory.CreateDbContextAsync();
                    var deploymentId = Guid.Parse(commit.DeploymentId);
                    var generation = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(x =>
                        x.DeploymentId == deploymentId && x.Generation == commit.Generation);
                    var ids = DurableOperationGraphCodec.Decode(generation.GraphJson).Nodes.Select(x => x.Id.Value).ToArray();
                    return await verify.DurableOperationAttempts.AsNoTracking()
                        .Where(x => x.DeploymentId == deploymentId && ids.Contains(x.OperationId))
                        .OrderBy(x => x.AttemptId).Select(x => x.AttemptId).ToArrayAsync();
                }

                async Task<CompletionPublication> VerifyDeliveryAsync(DurableCommitSummary commit, int reviews, CompletionPublication? previous)
                {
                    await using var verify = await factory.CreateDbContextAsync();
                    var deploymentId = Guid.Parse(commit.DeploymentId);
                    var generation = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(x =>
                        x.DeploymentId == deploymentId && x.Generation == commit.Generation);
                    var applied = await verify.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == deploymentId);
                    Assert.Equal(commit.Generation, applied.AppliedGeneration);
                    var submission = await client.GetGenerationAsync(new() { DeploymentId = commit.DeploymentId, Generation = commit.Generation });
                    Assert.Equal(CommitStatus.Found, submission.Status);
                    Assert.NotNull(submission.WorkloadStage);
                    Assert.True(submission.WorkloadStage.HasAppliedGeneration);
                    Assert.Equal(commit.Generation, submission.WorkloadStage.AppliedGeneration);
                    var proof = await InitialRetirementCompletion.RequireProofAsync(verify, generation, default);
                    CompletionPublication publication;
                    if (previous is not null && !refreshExport)
                    {
                        Assert.Empty(proof.Publications);
                        var update = DurableOperationGraphCodec.Decode(generation.GraphJson).WorkloadUpdate!.Document;
                        Assert.True(Assert.Single(update.Members).RetainsDelivery);
                        Assert.Empty(update.ObsoletePublications);
                        var retained = Assert.Single(update.RetainedPublications);
                        Assert.Equal(previous, new CompletionPublication(retained.Permission, retained.Binding, retained.Revision,
                            retained.PermissionToken, retained.BindingToken, retained.Request, retained.Receipt, retained.ReceiptHash));
                        publication = previous;
                    }
                    else publication = Assert.Single(proof.Publications);
                    var binding = await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync(x => x.Id == publication.Binding);
                    var accountRow = await verify.OwnedObjects.AsNoTracking().SingleAsync(x =>
                        x.ManagedWorkloadId == binding.ManagedWorkloadId && x.Role == RuntimeIdentityCodec.Role);
                    var account = RuntimeIdentityCodec.Receipt(accountRow.Payload);
                    Assert.Equal("events-worker-worker-main-runtime", account.Intent.Name);
                    var grant = await client.CreateConfigurationAccessAsync(new()
                    {
                        Selector = new()
                        {
                            Environment = "pilot",
                            ApplicationId = "events-worker",
                            ComponentId = "worker",
                            DocumentId = "settings",
                            Generation = commit.Generation
                        }
                    });
                    Assert.Equal(ConfigurationAccessStatus.NotFound, grant.Status);
                    Assert.True(string.IsNullOrEmpty(grant.Credential), "Blocked ordinary issuance returned a credential.");
                    kubernetes!.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid);
                    var runtimeDelivery = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
                    var revision = publication.Revision.ToString("D");
                    var reply = await runtimeDelivery.DeliverRuntimeAsync(new() { BindingId = binding.Id.ToString("D"), RevisionId = revision },
                        new Metadata { { "authorization", "Bearer " + WorkloadPlanAbsenceFixture.ProjectedToken } });
                    kubernetes!.AssertTokenReviewed(reviews);
                    Assert.Equal(revision, reply.RevisionId);
                    using var settings = JsonDocument.Parse(reply.Json.Memory);
                    var own = new NpgsqlConnectionStringBuilder(settings.RootElement.GetProperty("Connection"u8).GetString());
                    var exported = new NpgsqlConnectionStringBuilder(settings.RootElement.GetProperty("ConnectionString"u8).GetString());
                    try
                    {
                        Assert.True(own.Database == localDatabase && own.Username == localLogin && !string.IsNullOrEmpty(own.Password) &&
                            (pair is null || own.Password == pair.Password), "Authorized delivery must contain the exact stock PostgreSQL pair.");
                        Assert.True(exported.Database == source.Database && exported.Username == login && exported.Password == password &&
                            own.Password != exported.Password, "Authorized delivery must preserve distinct exact credentials.");
                        own.Pooling = false;
                        await using var db = new NpgsqlConnection(own.ConnectionString);
                        await db.OpenAsync();
                        await using var query = new NpgsqlCommand("SELECT current_database()", db);
                        Assert.True((string?)await query.ExecuteScalarAsync() == localDatabase, "Local credentials must authenticate to the owned database.");
                    }
                    finally { own.Password = null; exported.Password = null; }
                    return publication;
                }
            }
            var plan = await client.CreatePlanAsync(Proposal(consumer));
            Assert.Equal(PlanningStatus.Planned, plan.Status);
            Assert.Empty(plan.Plan.Operations);
            var export = Assert.Single(plan.Plan.ApplicationExports);
            Assert.Equal("events-api", export.OwnerApplicationId);
            Assert.Equal("event-log", export.ExportId);
            Assert.Equal(DeliveryOutput.Contract, export.Contract);
            Assert.Equal("shared", export.Access);
            Assert.False(plan.ToString().Contains(password, StringComparison.Ordinal), "Plan review contained fixture material.");

            // Commit independently validates the dependency; the operator may omit Check.
            if (consumerFirst is { } first)
            {
                await RaceRemovalAsync(first, plan.Plan.PlanId);
                return;
            }
            var consumerCommit = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, consumerCommit.Status);
            Assert.NotEqual(committed.Commit.DeploymentId, consumerCommit.Commit.DeploymentId);
            var consumerExecuted = await client.ExecuteGenerationAsync(new()
            { DeploymentId = consumerCommit.Commit.DeploymentId, Generation = consumerCommit.Commit.Generation });
            Assert.Equal(GenerationExecutionStatus.Succeeded, consumerExecuted.Status);
            Assert.Equal(consumerCommit.Commit.Generation, consumerExecuted.Progress.AppliedGeneration);
            if (firstStockUpdate)
            {
                var deploymentId = Guid.Parse(consumerCommit.Commit.DeploymentId);
                await using (var read = await factory.CreateDbContextAsync())
                {
                    Assert.Equal(consumerCommit.Commit.Generation, (await read.ApplicationDeployments.AsNoTracking().SingleAsync(
                        owner => owner.Id == deploymentId)).AppliedGeneration);
                    Assert.False(await read.ResourceManagement.AnyAsync(item => item.Deployment == deploymentId));
                    Assert.False(await read.DurableOperationAttempts.AnyAsync(item => item.DeploymentId == deploymentId));
                }
                var firstPair = PostgreSqlPairImportTests.WorkloadDeclaration("events-worker");
                firstPair["applicationVersion"] = "2";
                var spec = firstPair["manifest"]!["spec"]!;
                spec["resources"]!["db"]!["properties"]!["name"] = localDatabase;
                spec["resources"]!["app-login"]!["properties"]!["schema"] = "app";
                var worker = spec["components"]!["worker"]!.AsObject();
                Assert.True(worker.Remove("workloads"));
                worker["bindings"]!["store"] = JsonNode.Parse(consumerManifest)!["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!["store"]!.DeepClone();
                var role = PostgreSqlPairResourceAdmission.RoleName(new(environment!,
                    ApplicationRecordId.Parse(consumer.ApplicationRecordId), ManifestLocalId.Create("app-login")));
                stock!.TrackProvisionedPair(localDatabase, role);
                var update = Proposal(await Import(firstPair.ToJsonString()));
                update.Precondition = PlanningPrecondition.ExpectedGeneration;
                update.ExpectedGeneration = consumerCommit.Commit.Generation;
                var planned = await client.CreatePlanAsync(update);
                Assert.Equal(PlanningStatus.Planned, planned.Status);
                Assert.Equal(5, planned.Plan.Operations.Count);
                Assert.Empty(planned.Plan.ReusedResources);
                Assert.Empty(planned.Plan.RetainedResources);
                Assert.Equal(export, Assert.Single(planned.Plan.ApplicationExports));
                var accepted = await client.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, accepted.Status);
                Assert.Equal(consumerCommit.Commit.DeploymentId, accepted.Commit.DeploymentId);
                var executedUpdate = await client.ExecuteGenerationAsync(new()
                { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation });
                Assert.Equal(GenerationExecutionStatus.Succeeded, executedUpdate.Status);
                await using var verify = await factory.CreateDbContextAsync();
                Assert.Equal(accepted.Commit.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync(
                    owner => owner.Id == deploymentId)).AppliedGeneration);
                Assert.Equal(2, await verify.ResourceManagement.CountAsync(item => item.Deployment == deploymentId &&
                    item.SourceGeneration == accepted.Commit.Generation));
                Assert.Equal(5, await verify.DurableOperationAttempts.CountAsync(item => item.DeploymentId == deploymentId &&
                    item.Generation == accepted.Commit.Generation));
                Assert.Equal(originalResourceAttempt, await ResourceAttemptAsync(verify));
                Assert.Equal(ownership, await Ownership());
                return;
            }
            var selector = new ConfigurationDocumentRequest
            {
                Environment = "pilot",
                ApplicationId = "events-worker",
                ComponentId = "worker",
                DocumentId = "settings",
                Generation = consumerCommit.Commit.Generation
            };
            var materialized = await client.MaterializeConfigurationAsync(selector);
            Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, materialized.Status);
            var grant = await client.CreateConfigurationAccessAsync(new() { Selector = selector });
            Assert.Equal(ConfigurationAccessStatus.Created, grant.Status);
            if (workload is not null)
            {
                Assert.Equal(observedReads, reads);
                ownerSpec["applicationVersion"] = "2";
                ownerSpec["manifest"]!["spec"]!["components"]!["worker"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] =
                    "registry.example/events:v2";
                if (withPeer)
                {
                    kubernetes!.ExpectMissing("/apis/apps/v1/namespaces/test/deployments/events-api-observer-main");
                    ownerSpec["manifest"]!["spec"]!["components"]!["observer"] = JsonNode.Parse("""
                        {"workloads":{"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary","properties":{"image":{"reference":"registry.example/observer:v1"}}}}}
                        """u8);
                    var displaced = ownerSpec.DeepClone();
                    displaced["applicationVersion"] = "remove-live-export";
                    Assert.True(displaced["manifest"]!["spec"]!.AsObject().Remove("exports"));
                    var refused = await client.CreatePlanAsync(new()
                    {
                        EnvironmentId = "pilot",
                        Reference = await Import(displaced.ToJsonString()),
                        Precondition = PlanningPrecondition.ExpectedGeneration,
                        ExpectedGeneration = committed.Commit.Generation
                    });
                    Assert.Equal(PlanningStatus.UnsupportedShape, refused.Status);
                    Assert.Null(refused.Plan);
                    Assert.Equal(1, workload.CreateWrites());
                    Assert.Equal(0, workload.UpdateWrites());
                }
                var successor = await client.CreatePlanAsync(new()
                {
                    EnvironmentId = "pilot",
                    Reference = await Import(ownerSpec.ToJsonString()),
                    Precondition = PlanningPrecondition.ExpectedGeneration,
                    ExpectedGeneration = committed.Commit.Generation
                });
                Assert.Equal(PlanningStatus.Planned, successor.Status);
                Assert.Empty(successor.Plan.Operations);
                Assert.Single(successor.Plan.ReusedResources);
                var updated = await client.CommitPlanAsync(new() { PlanId = successor.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, updated.Status);
                Assert.Equal(committed.Commit.DeploymentId, updated.Commit.DeploymentId);
                var updateResources = await client.ExecuteGenerationAsync(new()
                { DeploymentId = updated.Commit.DeploymentId, Generation = updated.Commit.Generation });
                Assert.Equal(GenerationExecutionStatus.ResourcesReady, updateResources.Status);
                await ApplyWorkloadAsync(updated.Commit);
                if (withPeer)
                {
                    Assert.Equal(successor.Plan.WorkloadDescription, updated.DesiredGeneration.WorkloadDescription);
                    Assert.Equal(new[] { WorkloadReleaseAction.Create, WorkloadReleaseAction.Update },
                        successor.Plan.WorkloadDescription.Items.Select(item => item.Release.Action));
                }
                Assert.Equal(withPeer ? 2 : 1, workload.CreateWrites());
                Assert.Equal(1, workload.UpdateWrites());
                await using var read = await factory.CreateDbContextAsync();
                var owner = await read.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == Guid.Parse(committed.Commit.DeploymentId));
                Assert.Equal(updated.Commit.Generation, owner.AppliedGeneration);
                var before = await read.OperationOutputs.AsNoTracking().SingleAsync(x => x.DeploymentId == owner.Id &&
                    x.Generation == committed.Commit.Generation && x.Contract == workload.Create.Contract.OutputContract);
                var current = await (from output in read.OperationOutputs.AsNoTracking()
                                     join intent in read.ActionIntents.AsNoTracking()
                                         on new { output.DeploymentId, output.Generation, output.OperationId }
                                         equals new { intent.DeploymentId, intent.Generation, intent.OperationId }
                                     where output.DeploymentId == owner.Id && output.Generation == updated.Commit.Generation &&
                                         output.Contract == workload.Update.Contract.OutputContract && intent.LocalId == "main"
                                     select new { intent.Component, output.Payload }).ToArrayAsync();
                Assert.Equal(withPeer ? 2 : 1, current.Length);
                var original = DeploymentIntents.DecodeReceipt(before.Payload);
                var later = DeploymentIntents.DecodeReceipt(current.Single(item => item.Component == "worker").Payload);
                Assert.Equal(original.Uid, later.Uid);
                if (withPeer)
                {
                    var peer = DeploymentIntents.DecodeReceipt(current.Single(item => item.Component == "observer").Payload);
                    Assert.NotEqual(original.Uid, peer.Uid);
                    Assert.Equal("registry.example/observer:v1", peer.Projection.Image);
                }
                Assert.Equal("registry.example/events:v1", original.Projection.Image);
                Assert.Equal("registry.example/events:v2", later.Projection.Image);
                observedReads = reads;
            }

            var operatorCredential = OperatorTestCredentials.Credential(host.Urls.Single());
            await host.StopAsync();

            await using var restarted = OperatorHostApplication.Build(args, Compose);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
            using var restartedChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
            var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(restartedChannel);
            var request = new DeliverConfigurationRequest { RevisionId = grant.Grant.Document.RevisionId };
            var withoutDocumentGrant = await Assert.ThrowsAsync<RpcException>(async () =>
                await delivery.DeliverAsync(request, new Metadata { { "authorization", "Bearer " + operatorCredential } }));
            Assert.Equal(StatusCode.PermissionDenied, withoutDocumentGrant.StatusCode);

            var recipient = new Metadata { { "authorization", "Bearer " + grant.Credential } };
            var delivered = await delivery.DeliverAsync(request, recipient);
            using var json = JsonDocument.Parse(delivered.Json.Memory);
            var connection = new NpgsqlConnectionStringBuilder(json.RootElement.GetProperty("ConnectionString"u8).GetString());
            try
            {
                Assert.Equal(source.Database, connection.Database);
                Assert.Equal(login, connection.Username);
                Assert.True(connection.Password == password, "The exact exported application credential must be delivered.");
                await using var worker = new NpgsqlConnection(connection.ConnectionString);
                await worker.OpenAsync();
                await using var insert = new NpgsqlCommand("INSERT INTO event_log VALUES ($1)", worker);
                insert.Parameters.AddWithValue("consumer-event");
                Assert.Equal(1, await insert.ExecuteNonQueryAsync());
            }
            finally { connection.Password = null; }
            await using (var read = new NpgsqlCommand("SELECT event FROM event_log", administrator))
                Assert.Equal("consumer-event", await read.ExecuteScalarAsync());
            Assert.Equal(ownership, await Ownership());
            Assert.Equal(observedReads, reads);
            await using (var read = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
            {
                var owner = Assert.Single(await read.ResourceManagement.AsNoTracking().ToArrayAsync());
                Assert.Equal(Guid.Parse(committed.Commit.DeploymentId), owner.Deployment);
                Assert.Equal(originalResourceAttempt, await ResourceAttemptAsync(read));
                Assert.False(await read.DurableOperationAttempts.AnyAsync(x => x.DeploymentId == Guid.Parse(consumerCommit.Commit.DeploymentId)));
            }
            var afterRestart = OperatorTestCredentials.Client(restartedChannel, operatorCredential);
            if (refreshExport)
            {
                var newReference = await RefreshSharedOwnerAsync(afterRestart, restarted.Services);
                await VerifyImpactAsync(afterRestart, ReconfigureImpactAction.Refresh);
                var stillAuthorized = await delivery.DeliverAsync(request, recipient);
                Assert.True(delivered.Json.Equals(stillAuthorized.Json), "The historical authorized consumer document changed.");

                var consumerPlan = await afterRestart.CreatePlanAsync(new() { EnvironmentId = "pilot", InstalledApplicationId = "events-worker", ReconfigureExpectation = refreshedConsumerExpectation });
                Assert.Equal(PlanningStatus.Planned, consumerPlan.Status);
                Assert.Empty(consumerPlan.Plan.Operations);
                var consumerUpdate = await afterRestart.CommitPlanAsync(new() { PlanId = consumerPlan.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, consumerUpdate.Status);
                Assert.Equal(consumerCommit.Commit.DeploymentId, consumerUpdate.Commit.DeploymentId);
                Assert.Equal(consumerCommit.Commit.Generation + 1, consumerUpdate.Commit.Generation);
                Assert.Equal(GenerationExecutionStatus.Succeeded, (await afterRestart.ExecuteGenerationAsync(new()
                { DeploymentId = consumerUpdate.Commit.DeploymentId, Generation = consumerUpdate.Commit.Generation })).Status);
                selector.Generation = consumerUpdate.Commit.Generation;
                Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, (await afterRestart.MaterializeConfigurationAsync(selector)).Status);
                var refreshedGrant = await afterRestart.CreateConfigurationAccessAsync(new() { Selector = selector });
                Assert.Equal(ConfigurationAccessStatus.Created, refreshedGrant.Status);
                var refreshedRequest = new DeliverConfigurationRequest { RevisionId = refreshedGrant.Grant.Document.RevisionId };
                var refreshedRecipient = new Metadata { { "authorization", "Bearer " + refreshedGrant.Credential } };
                var refreshed = await delivery.DeliverAsync(refreshedRequest, refreshedRecipient);
                Assert.True(delivered.Json.Equals(refreshed.Json), "Equal authorized material changed the rendered connection.");
                await using (var read = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
                {
                    var pins = await read.ConfigurationSharedUses.AsNoTracking().Where(row => row.Provider == Guid.Parse(systemAccess.Provider.ToString()))
                        .OrderBy(row => row.Revision).ToArrayAsync();
                    Assert.Equal(2, pins.Length);
                    Assert.Equal((1L, Guid.Parse(systemAccess.Reference.SecretVersionId.ToString())), (pins[0].Revision, pins[0].Version));
                    Assert.Equal((2L, Guid.Parse(newReference.SecretVersionId.ToString())), (pins[1].Revision, pins[1].Version));
                    Assert.Equal(pins[0].Association, pins[1].Association);
                    Assert.Equal(pins[0].Attempt, pins[1].Attempt);
                    Assert.Equal(originalResourceAttempt, await ResourceAttemptAsync(read));
                    Assert.False(await read.DurableOperationAttempts.AnyAsync(row => row.Generation > committed.Commit.Generation));
                }
                Assert.Equal(ownership, await Ownership());
                var authority = restarted.Services.GetRequiredService<ISharedCredentialAdministration>();
                Assert.Equal(SharedCredentialRevocationOutcome.Revoked, await authority.RevokeAsync(systemAccess with
                { Slot = DeliverySlot, Use = SharedCredentialUse.ApplicationDelivery }, "original-use-revoker", default));
                var oldDenied = await Assert.ThrowsAsync<RpcException>(async () => await delivery.DeliverAsync(request, recipient));
                Assert.Equal(StatusCode.PermissionDenied, oldDenied.StatusCode);
                _ = await delivery.DeliverAsync(refreshedRequest, refreshedRecipient);
                Assert.Equal(SharedCredentialRevocationOutcome.Revoked, await authority.RevokeAsync(refreshedSystemAccess! with
                { Slot = DeliverySlot, Use = SharedCredentialUse.ApplicationDelivery, Reference = newReference }, "current-use-revoker", default));
                var newDenied = await Assert.ThrowsAsync<RpcException>(async () => await delivery.DeliverAsync(refreshedRequest, refreshedRecipient));
                Assert.Equal(StatusCode.PermissionDenied, newDenied.StatusCode);
                var revokedImpact = await afterRestart.PreviewReconfigureAsync(new() { Environment = "pilot", Applications = { "events-worker" } });
                Assert.Equal(ReconfigureImpactStatus.Found, revokedImpact.Status);
                Assert.Equal(ReconfigureImpactAction.Blocked, Assert.Single(revokedImpact.Applications).Action);
                return;
            }
            var activeGeneration = consumerCommit.Commit.Generation;
            if (!withWorkload)
            {
                const string profile = """
                    {"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfile","metadata":{"id":"worker-timeout","revision":1,"variant":"steady"},
                     "spec":{"staticContributions":{"timeout":{"documentRef":"settings","path":"/TimeoutSeconds","value":30}}}}
                    """;
                Assert.Equal(ProfileStatus.Created, (await afterRestart.ImportProfileAsync(new()
                { Payload = ByteString.CopyFromUtf8(profile) })).Status);
                const string assignment = """
                    {"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfileAssignment",
                     "spec":{"target":{"kind":"application","applicationId":"events-worker"},
                             "decisions":[{"kind":"use","profileRef":{"profileId":"worker-timeout","variant":"steady"}}]}}
                    """;
                Assert.Equal(ProfileAssignmentStatus.Created, (await afterRestart.ApplyProfileAssignmentAsync(new()
                { Environment = "pilot", ExpectedAbsence = true, Payload = ByteString.CopyFromUtf8(assignment) })).Status);
                var refresh = await afterRestart.CreatePlanAsync(new() { EnvironmentId = "pilot", InstalledApplicationId = "events-worker" });
                Assert.Equal(PlanningStatus.Planned, refresh.Status);
                Assert.Equal(consumer, refresh.Plan.Reference);
                Assert.Equal(export, Assert.Single(refresh.Plan.ApplicationExports));
                Assert.Empty(refresh.Plan.Operations);
                var accepted = await afterRestart.CommitPlanAsync(new() { PlanId = refresh.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, accepted.Status);
                Assert.Equal(consumerCommit.Commit.DeploymentId, accepted.Commit.DeploymentId);
                Assert.Equal(activeGeneration + 1, accepted.Commit.Generation);
                var refreshedExecution = await afterRestart.ExecuteGenerationAsync(new()
                { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation });
                Assert.Equal(GenerationExecutionStatus.Succeeded, refreshedExecution.Status);
                Assert.False(refreshedExecution.Progress.RequiresSeparateWorkloadAdvance);
                Assert.Equal(accepted.Commit.Generation, refreshedExecution.Progress.AppliedGeneration);
                activeGeneration = accepted.Commit.Generation;
                var refreshedSelector = selector.Clone();
                refreshedSelector.Generation = activeGeneration;
                Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created,
                    (await afterRestart.MaterializeConfigurationAsync(refreshedSelector)).Status);
                var refreshedGrant = await afterRestart.CreateConfigurationAccessAsync(new() { Selector = refreshedSelector });
                Assert.Equal(ConfigurationAccessStatus.Created, refreshedGrant.Status);
                var refreshedResult = await delivery.DeliverAsync(new() { RevisionId = refreshedGrant.Grant.Document.RevisionId },
                    new Metadata { { "authorization", "Bearer " + refreshedGrant.Credential } });
                using var refreshedJson = JsonDocument.Parse(refreshedResult.Json.Memory);
                Assert.Equal(30, refreshedJson.RootElement.GetProperty("TimeoutSeconds"u8).GetInt32());
                Assert.True(string.Equals(json.RootElement.GetProperty("ConnectionString"u8).GetString(),
                    refreshedJson.RootElement.GetProperty("ConnectionString"u8).GetString(), StringComparison.Ordinal),
                    "A configuration-only refresh must preserve the exact authorized connection.");
                await using var verify = await factory.CreateDbContextAsync();
                var id = Guid.Parse(consumerCommit.Commit.DeploymentId);
                Assert.Equal(activeGeneration, await verify.ApplicationDeployments.AsNoTracking().Where(row => row.Id == id)
                    .Select(row => row.AppliedGeneration).SingleAsync());
                Assert.False(await verify.DurableOperationAttempts.AnyAsync(row => row.DeploymentId == id));
                Assert.False(await verify.ActionIntents.AnyAsync(row => row.DeploymentId == id));
                Assert.Equal(originalResourceAttempt, await ResourceAttemptAsync(verify));
                Assert.Equal(ownership, await Ownership());
            }
            var followup = Proposal(consumer);
            followup.Precondition = PlanningPrecondition.ExpectedGeneration;
            followup.ExpectedGeneration = activeGeneration;
            var beforeRevoke = await afterRestart.CreatePlanAsync(followup);
            Assert.Equal(PlanningStatus.Planned, beforeRevoke.Status);
            Assert.Equal(SharedCredentialRevocationOutcome.Revoked, await restarted.Services.GetRequiredService<ISharedCredentialAdministration>()
                .RevokeAsync(systemAccess! with { Slot = DeliverySlot, Use = SharedCredentialUse.ApplicationDelivery }, "export-revoker", default));
            using (var permittedSystem = await restarted.Services.GetRequiredService<ISharedCredentialSystemAccess>()
                .ResolveAsync(systemAccess!, 128, default))
                Assert.NotNull(permittedSystem);
            Assert.Equal(PlanningStatus.PlanInputUnavailable, (await afterRestart.CreatePlanAsync(followup)).Status);
            var stale = await afterRestart.CommitPlanAsync(new() { PlanId = beforeRevoke.Plan.PlanId });
            Assert.Equal(CommitPlanStaleReason.FrozenInputsChanged, stale.StaleReason);
            Assert.Equal(CommitStatus.PlanStale, stale.Status);
            var afterRevocation = await Assert.ThrowsAsync<RpcException>(async () => await delivery.DeliverAsync(request, recipient));
            Assert.Equal(StatusCode.PermissionDenied, afterRevocation.StatusCode);

            async Task VerifyImpactAsync(ManifestOperator.ManifestOperatorClient previewClient, ReconfigureImpactAction expected)
            {
                var imported = await previewClient.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(PostgreSqlPairImportTests.Declaration("unrelated").ToJsonString()) });
                Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
                var unrelated = imported.Created.Revision.Reference;
                await stock!.PrepareCatalog(PostgreSqlTransportMode.Disable, null, catalog, "other");
                foreach (var target in new[] { "pilot", "other" })
                {
                    var existing = await stock.ExistingPair();
                    var input = PostgreSqlPairImportTests.DirectImportPlan(unrelated, existing);
                    input.EnvironmentId = target;
                    var proposed = await previewClient.CreatePlanAsync(input);
                    Assert.Equal(PlanningStatus.Planned, proposed.Status);
                    var committed = await previewClient.CommitPlanAsync(new() { PlanId = proposed.Plan.PlanId });
                    Assert.Equal(CommitStatus.Committed, committed.Status);
                    Assert.Equal(GenerationExecutionStatus.Succeeded, (await previewClient.ExecuteGenerationAsync(new()
                    { DeploymentId = committed.Commit.DeploymentId, Generation = committed.Commit.Generation })).Status);
                }
                var observations = Volatile.Read(ref reads);
                var single = await Timed(new() { Environment = "pilot", Applications = { "events-worker", "events-worker" } });
                Assert.Equal("events-worker", Assert.Single(single.Reply.Applications).ApplicationId);
                Assert.Equal(expected, Assert.Single(single.Reply.Applications).Action);
                var batch = await Timed(new() { Environment = "pilot", Provider = "shared.primary" });
                Assert.Equal(new[] { "events-api", "events-worker" }, batch.Reply.Applications.Select(item => item.ApplicationId));
                var consumer = batch.Reply.Applications.Single(item => item.ApplicationId == "events-worker");
                Assert.Equal(expected, consumer.Action);
                Assert.Contains("export-connection-changed", consumer.Reasons);
                Assert.Equal(ReconfigureImpactAction.Current, batch.Reply.Applications.Single(item => item.ApplicationId == "events-api").Action);
                Assert.Equal(single.Count, batch.Count);
                var byProviderName = await Timed(new() { Environment = "pilot", Provider = "shared" });
                Assert.Equal(batch.Reply, byProviderName.Reply);
                var warmSingle = await Timed(new() { Environment = "pilot", Applications = { "events-worker" } });
                var warmBatch = await Timed(new() { Environment = "pilot", Provider = "shared.primary" });
                Assert.Equal(warmSingle.Count, warmBatch.Count);
                output.WriteLine(FormattableString.Invariant($"Impact preview initial single: {single.Count} SQL commands, {single.Elapsed.TotalMilliseconds:F3} ms; owner+consumer: {batch.Count} commands, {batch.Elapsed.TotalMilliseconds:F3} ms."));
                output.WriteLine(FormattableString.Invariant($"Impact preview warm single: {warmSingle.Count} SQL commands, {warmSingle.Elapsed.TotalMilliseconds:F3} ms; owner+consumer: {warmBatch.Count} commands, {warmBatch.Elapsed.TotalMilliseconds:F3} ms."));
                var all = await Timed(new() { Environment = "pilot", All = true });
                Assert.Equal(new[] { "events-api", "events-worker", "unrelated" }, all.Reply.Applications.Select(item => item.ApplicationId));
                var other = await Timed(new() { Environment = "other", All = true });
                Assert.Equal("unrelated", Assert.Single(other.Reply.Applications).ApplicationId);
                Assert.Empty((await Timed(new() { Environment = "other", Provider = "shared.primary" })).Reply.Applications);
                Assert.Equal(observations, Volatile.Read(ref reads));
                if (stockConsumer)
                {
                    // A distinct Applied local-pair Application now accepts its first exported Binding.
                    // Its pending desired export, absent from Applied, must be included by Provider selection.
                    var firstExport = PostgreSqlPairImportTests.Declaration("unrelated");
                    firstExport["applicationVersion"] = "v2";
                    firstExport["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!["store"] =
                        JsonNode.Parse(consumerManifest)!["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!["store"]!.DeepClone();
                    var pendingSource = await previewClient.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(firstExport.ToJsonString()) });
                    Assert.Equal(ImportReply.OutcomeOneofCase.Created, pendingSource.OutcomeCase);
                    var pendingPlan = await previewClient.CreatePlanAsync(new()
                    {
                        EnvironmentId = "pilot",
                        Reference = pendingSource.Created.Revision.Reference,
                        Precondition = PlanningPrecondition.ExpectedGeneration,
                        ExpectedGeneration = 1
                    });
                    Assert.Equal(PlanningStatus.Planned, pendingPlan.Status);
                    Assert.Single(pendingPlan.Plan.ApplicationExports);
                    var pendingCommit = await previewClient.CommitPlanAsync(new() { PlanId = pendingPlan.Plan.PlanId });
                    Assert.Equal(CommitStatus.Committed, pendingCommit.Status);
                    var preparedReads = Volatile.Read(ref reads);
                    var pendingImpact = await Timed(new() { Environment = "pilot", Provider = "shared.primary" });
                    var pendingConsumer = Assert.Single(pendingImpact.Reply.Applications, item => item.ApplicationId == "unrelated");
                    Assert.Equal(ReconfigureImpactAction.Pending, pendingConsumer.Action);
                    Assert.Equal((1L, 2L), (pendingConsumer.AppliedGeneration, pendingConsumer.DesiredGeneration));
                    Assert.Equal(preparedReads, Volatile.Read(ref reads));
                }

                async Task<(PreviewReconfigureReply Reply, int Count, TimeSpan Elapsed)> Timed(PreviewReconfigureRequest query)
                {
                    impactReads.Count = 0;
                    impactReads.Active = true;
                    var started = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        var response = await previewClient.PreviewReconfigureAsync(query);
                        Assert.Equal(ReconfigureImpactStatus.Found, response.Status);
                        Assert.False(response.ToString().Contains(password, StringComparison.Ordinal), "Impact disclosed credential material.");
                        return (response, impactReads.Count, started.Elapsed);
                    }
                    finally { impactReads.Active = false; }
                }
            }

            async Task<SecretRef> RefreshSharedOwnerAsync(ManifestOperator.ManifestOperatorClient ownerClient, IServiceProvider? configuredHost = null)
            {
                configuredHost ??= host.Services;
                var earlierImpact = await ownerClient.PreviewReconfigureAsync(new() { Environment = "pilot", Applications = { "events-worker" } });
                Assert.Equal(ReconfigureImpactStatus.Found, earlierImpact.Status);
                var earlierExpectation = Expectation(Assert.Single(earlierImpact.Applications));
                Assert.False(Assert.Single(earlierExpectation.Owners).RequiresRefresh);
                var earlier = await ownerClient.CreatePlanAsync(new()
                {
                    EnvironmentId = "pilot",
                    InstalledApplicationId = "events-worker",
                    ReconfigureExpectation = earlierExpectation
                });
                Assert.Equal(PlanningStatus.Planned, earlier.Status);
                var replacement = await ownerClient.CreateSecretAsync(new()
                {
                    Environment = "pilot", Name = "shared-successor", Purpose = "SharedApplicationCredential",
                    RequestId = Guid.NewGuid().ToString("D"), Material = ByteString.CopyFromUtf8(password)
                });
                Assert.Equal(SecretStatus.Created, replacement.Status);
                var nextDeclaration = declaration.DeepClone();
                nextDeclaration["spec"]!["revision"] = 2;
                nextDeclaration["spec"]!["secretRefs"]!["application"]!["secretName"] = "shared-successor";
                nextDeclaration["spec"]!["secretRefs"]!["system"]!["secretName"] = "shared-successor";
                var providerUpdate = await ownerClient.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(nextDeclaration.ToJsonString()) });
                Assert.Equal(ProviderStatus.Created, providerUpdate.Status);
                var revisionTwo = ProviderConfigurationRevisionNumber.Create(2);
                var newReference = Secret(replacement.Secret.SecretId, Assert.Single(replacement.Secret.Versions).VersionId);
                refreshedSystemAccess = systemAccess! with { Revision = revisionTwo, Reference = newReference };
                Assert.Equal(ProviderAccessStatus.Changed, (await ownerClient.SetProviderAliasAsync(new()
                {
                    Environment = "pilot", Alias = "shared.primary", Expected = new() { Name = "shared", Revision = 1 },
                    Target = new() { Name = "shared", Revision = 2 }
                })).Status);
                await using (var read = await configuredHost.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
                    Assert.True(await PostgreSqlConfigurationApplicationAuthorization.HasUsesAsync(read, new([refreshedSystemAccess! with
                    { Slot = DeliverySlot, Use = SharedCredentialUse.ApplicationDelivery }]), default));
                using (var systemMaterial = await configuredHost.GetRequiredService<ISharedCredentialSystemAccess>()
                    .ResolveAsync(refreshedSystemAccess!, 128, default)) Assert.NotNull(systemMaterial);
                var beforeOwner = await ownerClient.PreviewReconfigureAsync(new() { Environment = "pilot", Provider = "shared.primary" });
                Assert.Equal(ReconfigureImpactStatus.Found, beforeOwner.Status);
                Assert.Equal(ReconfigureImpactAction.Unknown, beforeOwner.Applications.Single(item => item.ApplicationId == "events-worker").Action);
                Assert.Contains("export-owner-refresh-required", beforeOwner.Applications.Single(item => item.ApplicationId == "events-worker").Reasons);
                var expectedOwner = Expectation(beforeOwner.Applications.Single(item => item.ApplicationId == "events-api"));
                var expectedConsumer = Expectation(beforeOwner.Applications.Single(item => item.ApplicationId == "events-worker"));
                var prerequisite = Assert.Single(expectedConsumer.Owners);
                Assert.Equal("events-api", prerequisite.ApplicationId);
                Assert.Equal(committed.Commit.DeploymentId, prerequisite.DeploymentId);
                Assert.Equal(committed.Commit.Generation, prerequisite.AppliedGeneration);
                Assert.True(prerequisite.RequiresRefresh);
                var ownerPlan = await ownerClient.CreatePlanAsync(new() { EnvironmentId = "pilot", InstalledApplicationId = "events-api", ReconfigureExpectation = expectedOwner });
                Assert.Equal(PlanningStatus.Planned, ownerPlan.Status);
                Assert.Empty(ownerPlan.Plan.Operations);
                var ownerUpdate = await ownerClient.CommitPlanAsync(new() { PlanId = ownerPlan.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, ownerUpdate.Status);
                Assert.Equal(committed.Commit.DeploymentId, ownerUpdate.Commit.DeploymentId);
                Assert.Equal(committed.Commit.Generation + 1, ownerUpdate.Commit.Generation);
                Assert.Equal(GenerationExecutionStatus.Succeeded, (await ownerClient.ExecuteGenerationAsync(new()
                { DeploymentId = ownerUpdate.Commit.DeploymentId, Generation = ownerUpdate.Commit.Generation })).Status);
                // The original batch expectation cannot silently follow the owner's new Applied generation.
                // Only the exact successful owner result supplies the revised prerequisite for the next Plan.
                var earlierCommit = await ownerClient.CommitPlanAsync(new() { PlanId = earlier.Plan.PlanId });
                Assert.Equal(CommitStatus.PlanStale, earlierCommit.Status);
                Assert.Equal(CommitPlanStaleReason.FrozenInputsChanged, earlierCommit.StaleReason);
                var staleExpectation = expectedConsumer.Clone();
                staleExpectation.Owners[0].RequiresRefresh = false;
                await using (var read = await configuredHost.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
                {
                    var plans = await read.DurablePlans.CountAsync();
                    var attempts = await read.DurableOperationAttempts.CountAsync();
                    var staleConsumer = await ownerClient.CreatePlanAsync(new() { EnvironmentId = "pilot", InstalledApplicationId = "events-worker", ReconfigureExpectation = staleExpectation });
                    Assert.Equal(PlanningStatus.PlanStale, staleConsumer.Status);
                    Assert.Equal(plans, await read.DurablePlans.CountAsync());
                    Assert.Equal(attempts, await read.DurableOperationAttempts.CountAsync());
                }
                refreshedConsumerExpectation = staleExpectation.Clone();
                refreshedConsumerExpectation.Owners[0].AppliedGeneration = ownerUpdate.Commit.Generation;
                return newReference;
            }

            static Haby.Operator.Contracts.ReconfigurePlanExpectation Expectation(Haby.Operator.Contracts.ReconfigureApplicationImpact impact)
            {
                Assert.Equal(64, impact.SelectionToken.Length);
                var result = new Haby.Operator.Contracts.ReconfigurePlanExpectation
                {
                    DeploymentId = impact.DeploymentId,
                    AppliedGeneration = impact.AppliedGeneration,
                    Revision = impact.TargetRevision.Clone(),
                    SelectionToken = impact.SelectionToken
                };
                result.Owners.AddRange(impact.Owners.Select(owner => owner.Clone()));
                return result;
            }

            async Task RaceRemovalAsync(bool acceptConsumerFirst, string consumerPlan)
            {
                var changed = JsonNode.Parse(producerManifest)!;
                changed["applicationVersion"] = "2";
                Assert.True(changed["manifest"]!["spec"]!.AsObject().Remove("exports"));
                var remove = await client.CreatePlanAsync(new()
                {
                    EnvironmentId = "pilot",
                    Reference = await Import(changed.ToJsonString()),
                    Precondition = PlanningPrecondition.ExpectedGeneration,
                    ExpectedGeneration = committed.Commit.Generation
                });
                Assert.Equal(PlanningStatus.Planned, remove.Status);
                var removePlan = remove.Plan.PlanId;
                Assert.Empty(remove.Plan.Operations);
                Assert.Single(remove.Plan.ReusedResources);
                await using var other = OperatorHostApplication.Build(args, Compose);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(other);
                using var otherChannel = GrpcChannel.ForAddress(other.Urls.Single());
                var peer = OperatorTestCredentials.Client(otherChannel);

                gate.Arm();
                var winner = client.CommitPlanAsync(new() { PlanId = acceptConsumerFirst ? consumerPlan : removePlan }).ResponseAsync;
                Task<CommitReply> competitor;
                try
                {
                    await gate.Held.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    competitor = peer.CommitPlanAsync(new() { PlanId = acceptConsumerFirst ? removePlan : consumerPlan }).ResponseAsync;
                    await gate.Contender.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.False(competitor.IsCompleted);
                }
                finally { gate.Release.TrySetResult(); }
                var accepted = await winner;
                var refused = await competitor;
                Assert.Equal(CommitStatus.Committed, accepted.Status);

                if (!acceptConsumerFirst)
                {
                    Assert.Equal(CommitStatus.PlanStale, refused.Status);
                    Assert.Equal(CommitPlanStaleReason.FrozenInputsChanged, refused.StaleReason);
                    await using var read = await factory.CreateDbContextAsync();
                    Assert.Single(await read.ApplicationDeployments.AsNoTracking().ToArrayAsync());
                    Assert.Single(await read.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
                    return;
                }

                Assert.Equal(CommitStatus.ExportInUse, refused.Status);
                Assert.Equal("events-worker", Assert.Single(refused.AffectedConsumers));
                await Execute(accepted.Commit);

                var released = await Import("""
                    {"applicationVersion":"2","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"events-worker"},
                      "spec":{"components":{"worker":{"documents":{"settings":{"fileName":"settings.json","format":"json","template":{}}}}}}}}
                    """);
                var release = await client.CreatePlanAsync(new()
                {
                    EnvironmentId = "pilot",
                    Reference = released,
                    Precondition = PlanningPrecondition.ExpectedGeneration,
                    ExpectedGeneration = accepted.Commit.Generation
                });
                Assert.Equal(PlanningStatus.Planned, release.Status);
                var releaseCommit = await client.CommitPlanAsync(new() { PlanId = release.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, releaseCommit.Status);
                var stillRequired = await peer.CommitPlanAsync(new() { PlanId = removePlan });
                Assert.Equal(CommitStatus.ExportInUse, stillRequired.Status);
                Assert.Equal("events-worker", Assert.Single(stillRequired.AffectedConsumers));
                await Execute(releaseCommit.Commit);
                var retired = await peer.CommitPlanAsync(new() { PlanId = removePlan });
                Assert.Equal(CommitStatus.Committed, retired.Status);
                await Execute(retired.Commit);
                Assert.Equal(ownership, await Ownership());
                await using var final = await factory.CreateDbContextAsync();
                Assert.Single(await final.ResourceManagement.AsNoTracking().ToArrayAsync());
                Assert.Single(await final.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
            }

            async Task<Guid> ResourceAttemptAsync(ManifestCatalogDbContext read)
            {
                var operationId = Referenced.Value + "-database";
                var attempt = await read.DurableOperationAttempts.AsNoTracking().SingleAsync(x => x.OperationId == operationId);
                Assert.Equal(Guid.Parse(committed.Commit.DeploymentId), attempt.DeploymentId);
                Assert.Equal(committed.Commit.Generation, attempt.Generation);
                Assert.Equal(nameof(DurableAttemptOutcome.Succeeded), attempt.Outcome);
                return attempt.AttemptId;
            }

            async Task ApplyWorkloadAsync(DurableCommitSummary commit)
            {
                var submitted = await client.SubmitGenerationAsync(new() { DeploymentId = commit.DeploymentId, Generation = commit.Generation });
                Assert.True(submitted.Outcome == "submitted", $"{submitted.Outcome}/{submitted.Stage}/{submitted.Reason}");
                var result = await client.WaitGenerationAsync(new()
                {
                    DeploymentId = commit.DeploymentId,
                    Generation = commit.Generation,
                    RequestId = "export-workload-ready",
                    Settings = new() { MaximumRounds = 1 }
                });
                Assert.True(result.CurrentApplied);
                Assert.True(result.RetirementCompleted);
            }

            async Task Execute(DurableCommitSummary commit)
            {
                var result = await client.ExecuteGenerationAsync(new() { DeploymentId = commit.DeploymentId, Generation = commit.Generation });
                Assert.Equal(GenerationExecutionStatus.Succeeded, result.Status);
                Assert.Equal(commit.Generation, result.Progress.AppliedGeneration);
            }

            static CreatePlanRequest Proposal(RevisionReference reference, string environment = "pilot") =>
                new() { EnvironmentId = environment, Reference = reference, Precondition = PlanningPrecondition.ExpectedAbsence };

            async Task RefusedAsync(RevisionReference reference, string environment = "pilot")
            {
                var response = await client.CreatePlanAsync(Proposal(reference, environment));
                Assert.Equal(PlanningStatus.PlanInputUnavailable, response.Status);
                Assert.Null(response.Plan);
                Assert.Empty(response.ConfigurationErrorCodes);
                Assert.False(response.ToString().Contains(password, StringComparison.Ordinal), "Plan refusal contained fixture material.");
            }

            async Task<RevisionReference> Import(string json)
            {
                var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(json) });
                Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
                return imported.Created.Revision.Reference;
            }
        }
    }

    private sealed class ImpactReadCounter : DbCommandInterceptor
    {
        internal bool Active;
        internal int Count;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Active)
            {
                Count++;
                Assert.StartsWith("SELECT", command.CommandText.TrimStart(), StringComparison.Ordinal);
                Assert.DoesNotContain("secret_payloads", command.CommandText);
                Assert.DoesNotContain("configuration_documents", command.CommandText);
            }
            return ValueTask.FromResult(result);
        }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Assert.False(Active, "Impact issued a non-query command.");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ExportCommitGate : DbCommandInterceptor
    {
        private int arrivals;
        private bool armed;
        internal TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Contender { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Arm() => Volatile.Write(ref armed, true);

        private bool IsExportLock(DbCommand command) => Volatile.Read(ref armed) &&
            command.CommandText.StartsWith("SELECT pg_advisory_xact_lock(", StringComparison.Ordinal) &&
            command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value is string value &&
                value.StartsWith("haby-application-exports:", StringComparison.Ordinal));

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (IsExportLock(command) && Interlocked.Increment(ref arrivals) == 2) Contender.TrySetResult();
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (IsExportLock(command) && Held.TrySetResult())
            {
                await Release.Task.WaitAsync(cancellationToken);
                Volatile.Write(ref armed, false);
            }
            return result;
        }
    }

    private sealed class ExportImportReuseVerifier(IServiceProvider services,
        Func<string, SharedCredentialScope, IServiceProvider, CancellationToken, Task<uint?>> observe, ResourceAcquisitionMode mode = ResourceAcquisitionMode.Reference) : IDurableResourceReuseVerifier
    {
        public DurableActionAdmissionKey Key => DeliveryAction(mode).Admission;
        public bool SupportsProviderRevision(DurableActionAdmissionKey admission) => admission == Key;

        public ValueTask<ResourceReuseValidationStatus> VerifyProviderRevisionAsync(IReadOnlyList<AcceptedOperation> members,
            ResourceObservationReceipt receipt, ExactProviderResolution target, CancellationToken cancellationToken,
            SecretRef? credential = null, SecretMaterial? candidate = null) =>
            members is [var original] && credential is null && candidate is null && original.Provider.Instance == target.Instance &&
                original.Provider.Alias == target.Alias && original.Provider.Environment == target.Environment && original.Provider.Implementation == target.Implementation
                ? VerifyAsync(original, receipt, target, cancellationToken) : ValueTask.FromResult(ResourceReuseValidationStatus.InputUnavailable);

        public ValueTask<ResourceReuseValidationStatus> VerifyAsync(AcceptedOperation original,
            ResourceObservationReceipt receipt, CancellationToken cancellationToken) => VerifyAsync(original, receipt, original.Provider, cancellationToken);

        private async ValueTask<ResourceReuseValidationStatus> VerifyAsync(AcceptedOperation original,
            ResourceObservationReceipt receipt, ExactProviderResolution provider, CancellationToken cancellationToken)
        {
            if (!new SharedDatabaseEvidence(mode).ValidateObservationEvidence(original, receipt.Evidence) ||
                DecodeSharedOutput(new(DeliveryOutput.Contract, DeliveryOutput.Key, receipt.Evidence.Json)) is not { } expected)
                return ResourceReuseValidationStatus.InputUnavailable;
            var store = services.GetRequiredService<IProviderConfigurationStore>();
            var configuration = await store.FindRevisionAsync<SharedDatabaseConfiguration>(provider.Environment,
                provider.Instance, provider.Configuration, cancellationToken);
            if (configuration is null) return ResourceReuseValidationStatus.InputUnavailable;
            var scope = new SharedCredentialScope(provider.Environment, provider.Instance, provider.Configuration, SystemSlot,
                SharedCredentialUse.SystemAccess, Secret(configuration.Configuration.SystemSecret, configuration.Configuration.SystemVersion));
            return await observe(expected.Name, scope, services, cancellationToken) == expected.Oid
                ? ResourceReuseValidationStatus.Confirmed : ResourceReuseValidationStatus.Conflict;
        }
    }
}
