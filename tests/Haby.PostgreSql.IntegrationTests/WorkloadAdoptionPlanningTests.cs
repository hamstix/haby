using Google.Protobuf;
using System.Text.Json.Nodes;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Operator.Composition.Sample;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public async Task Public_adoption_plans_freeze_both_sources_and_refuse_commit_or_drift()
    {
        JsonNode? envelope = null;
        await Assert.ThrowsAsync<AdoptionPreviewFinished>(() => InternalScenarioAsync(initialOnly: true, configureManifest: value => envelope = value.DeepClone(), acceptGeneration: async (services, environment, revision) =>
        {
            var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            string connection;
            Guid provider;
            await using (var setup = await contexts.CreateDbContextAsync())
            {
                connection = setup.Database.GetConnectionString()!;
                provider = (await setup.ProviderInstances.AsNoTracking().SingleAsync()).Id;
            }
            var fixture = new AdoptionPreviewReader();
            await using var host = OperatorHostApplication.BuildComposed(["--Haby:PostgreSql:ConnectionString=" + connection,
                "--Haby:Port=0", "--Haby:Tls:Enabled=false"], (registrations, _) =>
            {
                ReferenceAdapter.Register(registrations);
                registrations.AddSingleton<IResourceManagementCapability, AdoptionFixtureManagement>();
                registrations.Replace(ServiceDescriptor.Singleton<IOperatorDeploymentAdmission>(sp => new PostgreSqlOperatorDeploymentAdmission(
                    sp.GetRequiredService<PostgreSqlDurableDeploymentPlanner>(), (PostgreSqlDurableDesiredStateCommitter)sp.GetRequiredService<IDurableDesiredStateCommitter>(),
                    sp.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), [fixture])));
            });
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            foreach (var source in new[] { AdoptionSource.PreviousSource, AdoptionSource.HabyDelivery })
            {
                fixture.Uid = "original";
                var request = new CreateChangeSetRequest
                {
                    EnvironmentId = "initial",
                    Precondition = PlanningPrecondition.ExpectedAbsence,
                    Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                    Acquisitions = new() { WorkloadAdoption = new() { Source = source } }
                };
                var member = new AdoptionWorkloadRequest
                {
                    Component = "api", Workload = "main", ProviderInstanceId = provider.ToString(),
                    ProviderConfigurationRevision = 1, Scope = "test"
                };
                member.Objects.AddRange([new() { Role = "deployment", Action = AdoptionAction.Adopt }, new() { Role = "service", Action = AdoptionAction.Adopt },
                    new() { Role = "service-account", Action = AdoptionAction.Create }]);
                request.Acquisitions.WorkloadAdoption.Members.Add(member);
                var malformed = request.Clone();
                malformed.Acquisitions.WorkloadAdoption.Source = AdoptionSource.Unspecified;
                Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreateChangeSetAsync(malformed)).Status);
                await OperatorHostIntegrationTests.AuthDenied(async () => await new ManifestOperator.ManifestOperatorClient(channel).CreateChangeSetAsync(request));
                var change = await client.CreateChangeSetAsync(request);
                Assert.Equal(PlanningStatus.Created, change.Status);
                var planned = await client.CreatePlanAsync(new() { ChangeSetId = change.ChangeSet.ChangeSetId });
                Assert.Equal(PlanningStatus.Planned, planned.Status);
                Assert.Equal(request.Reference, planned.Plan.Reference);
                var key = new PlanRequest { PlanId = planned.Plan.PlanId };
                var loaded = await client.GetPlanAsync(key);
                Assert.Equal(planned.Plan, loaded.Plan);
                Assert.Contains(source.ToString(), Assert.Single(loaded.Plan.WorkloadAdoption).Json, StringComparison.Ordinal);
                Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(key)).Status);
                var refused = await client.CommitDesiredStateAsync(new() { ChangeSetId = change.ChangeSet.ChangeSetId, PlanId = key.PlanId });
                Assert.Equal(CommitStatus.PlanInputUnavailable, refused.Status);
                fixture.Uid = "replacement";
                Assert.Equal(PlanningStatus.PlanStale, (await client.CheckPlanAsync(key)).Status);
            }
            fixture.ExpectedResources = 3;
            fixture.Uid = "original";
            var suffix = Guid.NewGuid().ToString("N")[..16];
            var database = "adoption_db_" + suffix;
            var login = "adoption_login_" + suffix;
            const string material = "synthetic-adoption-import";
            await using var control = new NpgsqlConnection(connection);
            await control.OpenAsync();
            await ExecuteAsync(control, $"CREATE ROLE {login} LOGIN PASSWORD '{material}'");
            try
            {
                await ExecuteAsync(control, $"CREATE DATABASE {database} OWNER {login}");
                var target = new NpgsqlConnectionStringBuilder(connection) { Database = database, Pooling = false };
                await using (var observed = new NpgsqlConnection(target.ConnectionString))
                {
                    await observed.OpenAsync();
                    await ExecuteAsync(observed, "ALTER SCHEMA public OWNER TO postgres; GRANT USAGE, CREATE ON SCHEMA public TO PUBLIC");
                }
                await CheckMixedPreviewAsync(client, envelope!, environment, provider, connection, database, login, material);
            }
            finally
            {
                await ExecuteAsync(control, $"DROP DATABASE IF EXISTS {database}");
                await ExecuteAsync(control, $"DROP ROLE {login}");
            }

            fixture.ExpectedResources = 2;
            await CheckReferencePreviewAsync(client, envelope!, provider);

            static async Task ExecuteAsync(NpgsqlConnection target, string sql)
            {
                await using var command = new NpgsqlCommand(sql, target);
                await command.ExecuteNonQueryAsync();
            }
            await using var verify = await contexts.CreateDbContextAsync();
            var plans = await verify.DurablePlans.AsNoTracking().ToArrayAsync();
            Assert.Equal(5, plans.Length);
            var mixed = Assert.Single(plans, row => DurableOperationGraphCodec.Decode(row.GraphJson).Acquisitions.Resources.Count == 3);
            var acquisitions = DurableOperationGraphCodec.Decode(mixed.GraphJson).Acquisitions;
            Assert.NotNull(acquisitions.WorkloadAdoption);
            var imported = acquisitions.Resources.Where(item => item.Mode == ResourceAcquisitionMode.ImportUseAndRetain).ToArray();
            Assert.Equal(new[] { "app-login", "db" }, imported.Select(item => item.Resource.Value).Order(StringComparer.Ordinal));
            Assert.NotNull(Assert.Single(imported, item => item.Resource.Value == "app-login").Credential);
            var stagedRequest = await verify.OperatorImportRequestRecords.AsNoTracking().SingleAsync();
            Assert.All(imported, item => Assert.Equal(stagedRequest.Id, item.ImportRequestId));
            Assert.Equal(mixed.ChangeSetId, stagedRequest.ChangeSet);
            Assert.Equal("service", Assert.Single(acquisitions.Resources, item => item.Mode == ResourceAcquisitionMode.Reference).Resource.Value);
            Assert.Empty(await verify.ResourceManagement.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.ChangeSetCommits.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.DeploymentGenerations.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.ActionIntents.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.GenerationStageCheckpoints.AsNoTracking().ToArrayAsync());
            throw new AdoptionPreviewFinished();
        }));
    }

    private static async Task CheckMixedPreviewAsync(ManifestOperator.ManifestOperatorClient client, JsonNode envelope,
        EnvironmentRecordId environment, Guid provider, string connection, string database, string login, string material)
    {
        const string capability = "sample.adoption-management/v1";
        envelope["applicationVersion"] = "adoption-mixed";
        envelope["manifest"]!["spec"]!["resources"] = JsonNode.Parse("""
            {"db":{"type":"postgresql.database/v1alpha1","providerRef":"postgresql.primary","properties":{"name":"adoption_fixture"},"lifecycle":{"deletionPolicy":"retain"}},
             "app-login":{"type":"postgresql.application-login/v1alpha1","providerRef":"postgresql.primary","properties":{"databaseRef":"db","schema":"public","privilegePolicy":"database-owner/v1"},"lifecycle":{"deletionPolicy":"retain"}},
             "service":{"type":"sample.reference/v1","providerRef":"sample.primary","properties":{}}}
            """u8);
        envelope["manifest"]!["spec"]!["resources"]!["db"]!["properties"]!["name"] = database;
        var control = new NpgsqlConnectionStringBuilder(connection);
        await Secret("administrator", "ProviderAdministrator", control.Password!);
        await Secret("shared", "SharedApplicationCredential", "fixture-shared-reference");
        var pg = JsonNode.Parse("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"postgresql","environment":"initial"},"spec":{
              "revision":1,"providerKind":"postgresql/v1","configurationContract":"haby.postgresql.connection/v1","implementationId":"haby.postgresql.database-checkpoint/v1",
              "properties":{"host":"127.0.0.1","port":5432,"maintenanceDatabase":"postgres","administratorUserName":"postgres","transportMode":"disable"},
              "secretRefs":{"administrator-password":{"secretName":"administrator","version":1}}}}
            """u8)!;
        pg["spec"]!["properties"]!["port"] = control.Port;
        pg["spec"]!["implementationId"] = PostgreSqlDatabaseCheckpointCapability.ImplementationId;
        await Provider(pg, "postgresql");
        var sample = JsonNode.Parse("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"sample","environment":"initial"},"spec":{
              "revision":1,"providerKind":"sample.service/v1","configurationContract":"sample.service.configuration/v1","implementationId":"sample.service.impl/v1",
              "properties":{"Endpoint":"https://service.example.invalid/"},"secretRefs":{"system":{"secretName":"shared","version":1},"application":{"secretName":"shared","version":1}}}}
            """u8)!;
        await Provider(sample, "sample");
        sample["metadata"]!["name"] = "monitor";
        await Provider(sample, "monitor");
        var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        var revision = imported.Created.Revision.Reference;
        var id = Guid.NewGuid().ToString();
        var staged = await client.StageResourceImportAsync(new()
        {
            RequestId = id,
            EnvironmentRecordId = environment.ToString(),
            Reference = revision,
            InputFormat = PostgreSqlImportPreparer.NamesFormat,
            InputJson = ByteString.CopyFromUtf8(PostgreSqlImportPreparer.Encode(new(database, login, "public")).Json),
            CredentialMaterial = ByteString.CopyFromUtf8(material),
            CredentialSlot = "application-password"
        });
        Assert.Equal(ResourceImportRequestStatus.Pending, staged.Status);
        var request = new CreateChangeSetRequest
        {
            EnvironmentId = "initial",
            Precondition = PlanningPrecondition.ExpectedAbsence,
            Reference = revision,
            Acquisitions = new() { WorkloadAdoption = new() { Source = AdoptionSource.PreviousSource } }
        };
        request.Acquisitions.Resources.AddRange([
            new() { Resource = "db", Mode = AcquisitionMode.ImportUseAndRetain, ImportRequestId = id, Management = new() { Capability = capability } },
            new() { Resource = "app-login", Mode = AcquisitionMode.ImportUseAndRetain, ImportRequestId = id },
            new() { Resource = "service", Mode = AcquisitionMode.Reference, Input = new() { Format = "sample.reference-input/v1", Json = """{"Identity":"sample-service"}""" } }]);
        var workload = new AdoptionWorkloadRequest { Component = "api", Workload = "main", ProviderInstanceId = provider.ToString(),
            ProviderConfigurationRevision = 1, Scope = "test" };
        workload.Objects.AddRange([new() { Role = "deployment", Action = AdoptionAction.Adopt }, new() { Role = "service", Action = AdoptionAction.Adopt },
            new() { Role = "service-account", Action = AdoptionAction.Create }]);
        request.Acquisitions.WorkloadAdoption.Members.Add(workload);

        var change = await client.CreateChangeSetAsync(request);
        Assert.Equal(PlanningStatus.Created, change.Status);
        Assert.Equal(change.ChangeSet.ChangeSetId, (await client.CreateChangeSetAsync(request)).ChangeSet.ChangeSetId);
        var result = await client.CreatePlanAsync(new() { ChangeSetId = change.ChangeSet.ChangeSetId });
        Assert.Equal(PlanningStatus.Planned, result.Status);
        Assert.True(result.Plan.RequiresSeparateWorkloadAdvance);
        Assert.Equal(revision, result.Plan.Reference);
        Assert.Single(result.Plan.WorkloadAdoption);
        Assert.Equal(new[] { "app-login", "db", "service" }, result.Plan.Operations.Select(operation => operation.ResourceId).Order(StringComparer.Ordinal));
        var management = Assert.Single(result.Plan.ResourceManagement);
        Assert.Equal("db", management.Resource);
        Assert.Equal(capability, management.Capability);
        var planKey = new PlanRequest { PlanId = result.Plan.PlanId };
        Assert.Equal(result.Plan, (await client.GetPlanAsync(planKey)).Plan);
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(planKey)).Status);
        Assert.DoesNotContain(material, result.Plan.ToString(), StringComparison.Ordinal);
        Assert.Equal(CommitStatus.PlanInputUnavailable, (await client.CommitDesiredStateAsync(
            new() { ChangeSetId = change.ChangeSet.ChangeSetId, PlanId = planKey.PlanId })).Status);

        async Task Secret(string name, string purpose, string value) =>
            Assert.Equal(SecretStatus.Created, (await client.CreateSecretAsync(new() { Environment = "initial", Name = name, Purpose = purpose,
                RequestId = Guid.NewGuid().ToString(), Material = ByteString.CopyFromUtf8(value) })).Status);

        async Task Provider(JsonNode declaration, string name)
        {
            Assert.Equal(ProviderStatus.Created, (await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(declaration.ToJsonString()) })).Status);
            Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(new()
            { Environment = "initial", Alias = name + ".primary", ExpectedAbsent = true, Target = new() { Name = name, Revision = 1 } })).Status);
        }
    }

    private static async Task CheckReferencePreviewAsync(ManifestOperator.ManifestOperatorClient client, JsonNode envelope, Guid provider)
    {
        envelope["applicationVersion"] = "adoption-reference-only";
        envelope["manifest"]!["spec"]!["resources"] = JsonNode.Parse("""
            {"service":{"type":"sample.reference/v1","providerRef":"sample.primary","properties":{}},
             "monitor":{"type":"sample.reference/v1","providerRef":"monitor.primary","properties":{}}}
            """u8);
        var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        var request = new CreateChangeSetRequest
        {
            EnvironmentId = "initial",
            Precondition = PlanningPrecondition.ExpectedAbsence,
            Reference = imported.Created.Revision.Reference,
            Acquisitions = new()
        };
        request.Acquisitions.Resources.AddRange([
            new() { Resource = "service", Mode = AcquisitionMode.Reference, Input = new() { Format = "sample.reference-input/v1", Json = """{"Identity":"sample-service"}""" } },
            new() { Resource = "monitor", Mode = AcquisitionMode.Reference, Input = new() { Format = "sample.reference-input/v1", Json = """{"Identity":"sample-service"}""" } }]);
        Assert.Equal(PlanningStatus.ReferenceNotSupported, (await client.CreateChangeSetAsync(request)).Status);
        request.Acquisitions.WorkloadAdoption = new() { Source = AdoptionSource.PreviousSource };
        var member = new AdoptionWorkloadRequest { Component = "api", Workload = "main", ProviderInstanceId = provider.ToString(),
            ProviderConfigurationRevision = 1, Scope = "test" };
        member.Objects.AddRange([new() { Role = "deployment", Action = AdoptionAction.Adopt }, new() { Role = "service", Action = AdoptionAction.Adopt },
            new() { Role = "service-account", Action = AdoptionAction.Create }]);
        request.Acquisitions.WorkloadAdoption.Members.Add(member);
        var unregistered = request.Clone();
        unregistered.Acquisitions.Resources[0].Input.Format = "sample.unregistered/v1";
        Assert.NotEqual(PlanningStatus.Created, (await client.CreateChangeSetAsync(unregistered)).Status);
        var change = await client.CreateChangeSetAsync(request);
        Assert.Equal(PlanningStatus.Created, change.Status);
        var replay = await client.CreateChangeSetAsync(request);
        Assert.Equal(PlanningStatus.Created, replay.Status);
        var result = await client.CreatePlanAsync(new() { ChangeSetId = change.ChangeSet.ChangeSetId });
        Assert.Equal(PlanningStatus.Planned, result.Status);
        Assert.Equal(request.Reference, result.Plan.Reference);
        Assert.Single(result.Plan.WorkloadAdoption);
        Assert.Empty(result.Plan.ResourceManagement);
        Assert.False(result.Plan.RequiresSeparateWorkloadAdvance);
        Assert.Equal(new[] { "monitor", "service" }, result.Plan.Operations.Select(operation => operation.ResourceId).Order(StringComparer.Ordinal));
        var repeated = await client.CreatePlanAsync(new() { ChangeSetId = replay.ChangeSet.ChangeSetId });
        Assert.Equal(PlanningStatus.Planned, repeated.Status);
        Assert.Equal(result.Plan.Fingerprint, repeated.Plan.Fingerprint);
        Assert.Equal(result.Plan.WorkloadAdoption, repeated.Plan.WorkloadAdoption);
        var key = new PlanRequest { PlanId = result.Plan.PlanId };
        Assert.Equal(result.Plan, (await client.GetPlanAsync(key)).Plan);
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(key)).Status);
        Assert.Equal(CommitStatus.PlanInputUnavailable, (await client.CommitDesiredStateAsync(
            new() { ChangeSetId = change.ChangeSet.ChangeSetId, PlanId = key.PlanId })).Status);
    }

    private sealed class AdoptionFixtureManagement : IResourceManagementCapability
    {
        public DurableActionAdmissionKey ImportAdapter => PostgreSqlImportContracts.Database.Admission;
        public OperationContractId Capability => OperationContractId.Create("sample.adoption-management/v1");

        public bool Supports(ManifestLocalId resource, NormalizedResource declaration, DurableActionInputReferences provider,
            PreparedProviderConfiguration configuration) => resource.Value == "db";
    }

    private sealed class AdoptionPreviewFinished : Exception;

    private sealed class AdoptionPreviewReader : IInternalActionHandler, IInternalWorkloadAdoptionPlanner
    {
        internal int ExpectedResources { get; set; }
        internal string Uid { get; set; } = "original";
        public InternalActionContract Contract { get; } = new("kubernetes.workload/v1alpha1", KubernetesProviderConfigurationCodec.Kind,
            KubernetesProviderConfigurationCodec.Shape, KubernetesProviderConfigurationCodec.Implementation, InternalDeploymentAction.Create,
            "fixture.intent/v1", "fixture.result/v1");
        public bool ObservationRecovery => false;
        public ValueTask<DurableActionPayload> ObserveAdoptionAsync(InternalActionContext context, AdoptionConfigurationSource source,
            WorkloadAdoptionMember request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(ExpectedResources, context.Inputs.Providers.Declaration.Spec.Resources.Count);
            Assert.Equal("test", request.Scope);
            return ValueTask.FromResult(new DurableActionPayload("fixture.adoption/v1",
                new JsonObject { ["uid"] = Uid, ["source"] = source.ToString() }.ToJsonString()));
        }
        public string Prepare(InternalActionContext context) => throw new InvalidOperationException("Runtime path reached.");
        public bool Validate(InternalActionContext context, string payload) => throw new InvalidOperationException("Runtime path reached.");
        public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation) => throw new InvalidOperationException("Runtime path reached.");
        public ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token) => throw new InvalidOperationException("Runtime path reached.");
        public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token) => throw new InvalidOperationException("Runtime path reached.");
    }
}
