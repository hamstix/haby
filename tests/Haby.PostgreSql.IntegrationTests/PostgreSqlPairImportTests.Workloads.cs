using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Kubernetes.Contracts;
using Haby.Manifest;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Haby.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    [Fact]
    public async Task Imported_pair_supports_standard_internal_workload_deployment_and_image_update_without_new_resource_effects()
    {
        var pair = await ExistingPair();
        await using var passwordGuard = await PasswordGuard(pair);
        var originalResource = await Snapshot(pair);
        var prepared = await PreparePublicFirstWorkload(pair, checkInheritedGroup: true);
        var target = Generation(prepared.Accepted);
        var fixture = DurableDeploymentPlanningTests.ImportedWorkloadHandlers();
        await ThroughPublicWorkloadHost(prepared.Connection, null, async (client, services) =>
        {
            var resources = await RequireWorkloadResources(client, target);
            Assert.Equal(prepared.Baseline.Generation, resources.Progress.AppliedGeneration);
            await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.False(await verify.ActionIntents.AnyAsync(x => x.Generation == target.Generation));
            Assert.False(await verify.DurableOperationAttempts.AnyAsync(x => x.Generation == target.Generation));
        });

        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
        {
            var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            var deployment = Guid.Parse(target.DeploymentId);
            await using (var read = await contexts.CreateDbContextAsync())
            await using (var snapshot = await read.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
            {
                var captured = await PostgreSqlReuseVerificationScopes.ReadAsync(read, deployment, target.Generation, null,
                    services.GetRequiredService<DurableActionAdmission>(), services.GetServices<IExternalOperationOutputContract>().ToArray(),
                    services.GetServices<IProviderConfigurationCodec>().ToArray(), default, validateMaterial: true, internalResourceStage: true);
                Assert.NotNull(captured);
                Assert.Equal(2, captured.Originals.Count);
                Assert.All(captured.Originals, original => Assert.Equal(prepared.Baseline.Generation, original.Key.Generation.Value));
            }
            var refusal = await client.SubmitGenerationAsync(target);
            Assert.Equal("stopped", refusal.Outcome);
            Assert.Equal("resource-reuse-unavailable", refusal.Reason);
            await using var verify = await contexts.CreateDbContextAsync();
            Assert.False(await verify.ActionIntents.AnyAsync(x => x.Generation == target.Generation));
            Assert.False(await verify.DurableOperationAttempts.AnyAsync(x => x.Generation == target.Generation));
            Assert.Equal(0, fixture.CreateWrites());
        }, configure: registrations => registrations.RemoveAll<IDurableResourceReuseVerifier>());

        GenerationRequest update = null!;
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
        {
            await SubmitWorkload(client, target);
            Assert.True((await WaitWorkload(client, target, "initial-ready")).CurrentApplied);
            Assert.Equal(1, fixture.CreateWrites());
            update = await PreparePublicImageUpdate(client, prepared.Target, target);
            await RequireWorkloadResources(client, update);
            await SubmitWorkload(client, update);
            var completed = await WaitWorkload(client, update, "update-ready");
            Assert.True(completed.CurrentApplied, completed.CompletionReason);
            Assert.Equal(update.Generation, completed.AppliedGeneration);
            await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            var original = await verify.ResourceObservationReceipts.AsNoTracking().SingleAsync();
            Assert.Equal(prepared.Baseline.Generation, original.Generation);
            Assert.Equal(await WorkloadUid(verify, target, fixture.Create.Contract.OutputContract),
                await WorkloadUid(verify, update, fixture.Update.Contract.OutputContract));
            Assert.Equal(2, await verify.DurableOperationAttempts.CountAsync(x => x.Generation == prepared.Baseline.Generation));
            Assert.Empty(await verify.GeneratedCredentialSlots.AsNoTracking().ToArrayAsync());
            Assert.Equal(originalResource, await Snapshot(pair));
        });

        await OwnedPassword(pair, "out-of-band-after-completion");
        var databaseProbe = new UnexpectedHistoricalReuse(PostgreSqlExistingPairContracts.DatabaseFor(ResourceAcquisitionMode.Reference).Admission);
        var loginProbe = new UnexpectedHistoricalReuse(PostgreSqlExistingPairContracts.LoginFor(ResourceAcquisitionMode.Reference).Admission);
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, _) =>
        {
            Assert.True((await WaitWorkload(client, update, "historical-new-observation")).CurrentApplied);
            Assert.Equal(0, databaseProbe.Calls + loginProbe.Calls);
            Assert.Equal(1, fixture.UpdateWrites());
        }, configure: registrations =>
        {
            registrations.RemoveAll<IDurableResourceReuseVerifier>();
            registrations.AddSingleton<IDurableResourceReuseVerifier>(databaseProbe);
            registrations.AddSingleton<IDurableResourceReuseVerifier>(loginProbe);
        });
    }

    [Fact]
    public async Task Imported_pair_drift_blocks_workload_dispatch_and_initial_applied_after_persisted_resource_readiness()
    {
        var pair = await ExistingPair();
        await using var passwordGuard = await PasswordGuard(pair);
        var prepared = await PreparePublicFirstWorkload(pair);
        var target = Generation(prepared.Accepted);
        var fixture = DurableDeploymentPlanningTests.ImportedWorkloadHandlers();
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, _) =>
        {
            await RequireWorkloadResources(client, target);
        });

        using (var canceled = new CancellationTokenSource())
        {
            await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
            {
                var refusal = await Assert.ThrowsAsync<Grpc.Core.RpcException>(() =>
                    client.SubmitGenerationAsync(target, cancellationToken: canceled.Token).ResponseAsync);
                Assert.Equal(Grpc.Core.StatusCode.Cancelled, refusal.StatusCode);
                await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                Assert.False(await verify.ActionIntents.AnyAsync(x => x.Generation == target.Generation));
            }, configure: registrations => registrations.AddSingleton<IPostgreSqlExistingPairFaultHooks>(new CancelReuse(canceled)));
        }

        await OwnedPassword(pair, "changed-owned-password");
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
        {
            var refusal = await client.SubmitGenerationAsync(target);
            Assert.Equal("stopped", refusal.Outcome);
            Assert.Equal("resource-reuse-conflict", refusal.Reason);
            Assert.Equal(0, fixture.CreateWrites());
            await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Equal(prepared.Baseline.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.False(await verify.ActionIntents.AnyAsync(x => x.Generation == target.Generation));
            Assert.False(await verify.DurableOperationAttempts.AnyAsync(x => x.Generation == target.Generation));
            Assert.True(await verify.GenerationStageCheckpoints.AnyAsync(x => x.Generation == target.Generation && x.Stage == "ResourcesReady"));
        });
        await OwnedPassword(pair, pair.Password);
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, (client, _) => SubmitWorkload(client, target));

        using (var canceled = new CancellationTokenSource())
        {
            await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
            {
                var refusal = await Assert.ThrowsAsync<Grpc.Core.RpcException>(() =>
                    WaitWorkload(client, target, "cancel-ready-verification", canceled.Token));
                Assert.Equal(Grpc.Core.StatusCode.Cancelled, refusal.StatusCode);
                await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                Assert.Equal(prepared.Baseline.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                Assert.False(await verify.GenerationStageCheckpoints.AnyAsync(x => x.Generation == target.Generation && x.Stage == "RolloutReady"));
            }, configure: registrations => registrations.AddSingleton<IPostgreSqlExistingPairFaultHooks>(new CancelReuse(canceled)));
        }

        await OwnedPassword(pair, "changed-before-applied");
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
        {
            Assert.False((await WaitWorkload(client, target, "refuse-applied")).CurrentApplied);
            await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Equal(prepared.Baseline.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        });
        await OwnedPassword(pair, pair.Password);
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, _) =>
        {
            Assert.True((await WaitWorkload(client, target, "fresh-applied")).CurrentApplied);
            Assert.Equal(1, fixture.CreateWrites());
        });
    }

    [Fact]
    public async Task Imported_pair_drift_before_update_applied_rechecks_zero_resource_effect_completion_after_restart()
    {
        var pair = await ExistingPair();
        await using var passwordGuard = await PasswordGuard(pair);
        var prepared = await PreparePublicFirstWorkload(pair);
        var target = Generation(prepared.Accepted);
        var fixture = DurableDeploymentPlanningTests.ImportedWorkloadHandlers();
        GenerationRequest update = null!;
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, _) =>
        {
            await RequireWorkloadResources(client, target);
            await SubmitWorkload(client, target);
            Assert.True((await WaitWorkload(client, target, "initial-ready")).CurrentApplied);
            update = await PreparePublicImageUpdate(client, prepared.Target, target);
            await RequireWorkloadResources(client, update);
            await SubmitWorkload(client, update);
        });
        var injected = false;
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
        {
            var refused = await WaitWorkload(client, update, "refuse-update-applied");
            Assert.False(refused.CurrentApplied);
            Assert.True(injected);
            await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Equal(target.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Equal(2, await verify.DurableOperationAttempts.CountAsync(x => x.Generation == prepared.Baseline.Generation));
            Assert.Equal(1, fixture.UpdateWrites());
        }, fault: point =>
        {
            if (point != InternalActionFault.BeforeUpdateApplied || injected) return;
            injected = true;
            OwnedPassword(pair, "changed-at-update-cas").GetAwaiter().GetResult();
        });

        await OwnedPassword(pair, pair.Password);
        var observed = new CountReuse();
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
        {
            var completed = await WaitWorkload(client, update, "retry-update-after-restart");
            Assert.True(completed.CurrentApplied, completed.CompletionReason);
            Assert.Equal(update.Generation, completed.AppliedGeneration);
            Assert.True(observed.Count > 0);
            Assert.Equal(1, fixture.UpdateWrites());
            await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Equal(await WorkloadUid(verify, target, fixture.Create.Contract.OutputContract),
                await WorkloadUid(verify, update, fixture.Update.Contract.OutputContract));
            Assert.Equal(update.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        }, configure: registrations => registrations.AddSingleton<IPostgreSqlExistingPairFaultHooks>(observed));
    }

    private static async Task ThroughPublicWorkloadHost(string connection, DurableDeploymentPlanningTests.ImportedWorkloadFixture? fixture,
        Func<ManifestOperator.ManifestOperatorClient, IServiceProvider, Task> run,
        Action<IServiceCollection>? configure = null, Action<InternalActionFault>? fault = null)
    {
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + connection,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], registrations =>
        {
            if (fixture is not null) registrations.AddSingleton<InternalDurableActions>(p => new(
                p.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), [fixture.Create, fixture.Identity, fixture.Update],
                p.GetServices<IProviderConfigurationCodec>(), p.GetServices<IExternalOperationOutputContract>(),
                p.GetRequiredService<DurableActionAdmission>(), p.GetRequiredService<DurableOperationSerialization>(), p.GetRequiredService<TimeProvider>(),
                fault: fault, configurationPreparation: p.GetRequiredService<InternalWorkloadConfiguration>(),
                reuseVerifiers: p.GetServices<IDurableResourceReuseVerifier>()));
            configure?.Invoke(registrations);
        });
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        await run(OperatorTestCredentials.Client(channel), host.Services);
        await host.StopAsync();
    }

    private static async Task<GenerationExecutionReply> RequireWorkloadResources(ManifestOperator.ManifestOperatorClient client, GenerationRequest target)
    {
        var resources = await client.ExecuteGenerationAsync(target);
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, resources.Status);
        Assert.True(resources.HasExecutionId);
        Assert.NotEmpty(resources.Progress.ResourcesReady.CheckpointId);
        Assert.Equal(target.Generation, resources.Progress.Generation);
        return resources;
    }

    private static async Task SubmitWorkload(ManifestOperator.ManifestOperatorClient client, GenerationRequest target)
    {
        var submitted = await client.SubmitGenerationAsync(target);
        Assert.True(submitted.Outcome == "submitted", $"{submitted.Outcome}/{submitted.Stage}/{submitted.Reason}");
        Assert.NotEmpty(submitted.Progress.SubmittedId);
    }

    private static Task<GenerationReadinessReply> WaitWorkload(ManifestOperator.ManifestOperatorClient client, GenerationRequest target,
        string request, CancellationToken token = default) => client.WaitGenerationAsync(new()
        {
            DeploymentId = target.DeploymentId,
            Generation = target.Generation,
            RequestId = request,
            Settings = new() { MaximumRounds = 1 }
        }, cancellationToken: token).ResponseAsync;

    private static async Task<GenerationRequest> PreparePublicImageUpdate(ManifestOperator.ManifestOperatorClient client,
        JsonObject envelope, GenerationRequest source)
    {
        envelope["applicationVersion"] = "stock-imported-workload-image-update";
        envelope["manifest"]!["spec"]!["components"]!["worker"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:v2";
        var imported = await client.ImportAsync(new() { OriginalEnvelope = Google.Protobuf.ByteString.CopyFromUtf8(envelope.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        var accepted = await CheckAndCommitWorkload(client, new()
        {
            EnvironmentId = "pilot",
            Reference = imported.Created.Revision.Reference,
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = source.Generation
        });
        Assert.Equal(source.DeploymentId, accepted.DeploymentId);
        Assert.Equal(source.Generation + 1, accepted.Generation);
        return Generation(accepted);
    }

    private static async Task<string> WorkloadUid(ManifestCatalogDbContext db, GenerationRequest target, string contract)
    {
        var deployment = Guid.Parse(target.DeploymentId);
        var output = await db.OperationOutputs.AsNoTracking().SingleAsync(x =>
            x.DeploymentId == deployment && x.Generation == target.Generation && x.Contract == contract);
        return DeploymentIntents.DecodeReceipt(output.Payload).Uid;
    }

    private static GenerationRequest Generation(DurableCommitSummary commit) =>
        new() { DeploymentId = commit.DeploymentId, Generation = commit.Generation };

    private async Task<(string Connection, DurableCommitSummary Baseline, DurableCommitSummary Accepted, JsonObject Target)>
        PreparePublicFirstWorkload(Pair pair, bool checkInheritedGroup = false)
    {
        var (catalog, environment, seedRevision) = await PrepareCatalog(PostgreSqlTransportMode.Disable, null, null);
        await using var planning = new WorkloadPlanAbsenceFixture();
        await planning.StartAsync();
        await using var setup = WorkloadServices(catalog, kubernetesProbe: planning.CheckFixtureConfigurationAsync);
        await ArrangeWorkloadProvider(setup, environment, planning);
        var seed = await setup.GetRequiredService<IManifestRevisionQuery>().FindAsync(seedRevision, default);
        var application = seed!.Declaration.ApplicationId.Value;
        planning.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{application}-worker-main");
        planning.ExpectMissing($"/api/v1/namespaces/test/serviceaccounts/{application}-worker-main");

        await using var host = OperatorHostApplication.Build([
            "--Haby:PostgreSql:ConnectionString=" + catalog, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        var intake = DirectImportPlan(new RevisionReference
        {
            ApplicationRecordId = seedRevision.ApplicationRecordId.ToString(),
            RevisionNumber = seedRevision.RevisionNumber.Value
        }, pair);
        var imported = await CheckAndCommitWorkload(client, intake);
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(Generation(imported))).Status);
        var contexts = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using (var read = await contexts.CreateDbContextAsync())
        {
            Assert.Equal(imported.Generation, (await read.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Single(await read.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
        }
        var target = WorkloadDeclaration(application);
        target["applicationVersion"] = "stock-first-configured-after-applied-import";
        var revision = await client.ImportAsync(new() { OriginalEnvelope = Google.Protobuf.ByteString.CopyFromUtf8(target.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, revision.OutcomeCase);
        if (checkInheritedGroup)
        {
            var replacement = DirectImportPlan(revision.Created.Revision.Reference, pair);
            replacement.Precondition = PlanningPrecondition.ExpectedGeneration;
            replacement.ExpectedGeneration = imported.Generation;
            PlanningReply refused;
            try { refused = await client.CreatePlanAsync(replacement); }
            finally { replacement.Acquisitions.ProtectedInputs.Clear(); }
            Assert.Equal(PlanningStatus.UnsupportedShape, refused.Status);
            Assert.Null(refused.Plan);
            await using var verify = await contexts.CreateDbContextAsync();
            Assert.Equal(imported.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
            Assert.Single(await verify.DurablePlans.AsNoTracking().ToArrayAsync());
            Assert.Single(await verify.DirectPlanImportGroups.AsNoTracking().ToArrayAsync());
            var credential = await verify.ProtectedApplicationCredentials.AsNoTracking().SingleAsync();
            Assert.Equal((await verify.ResourceObservationReceipts.AsNoTracking().SingleAsync()).Id, credential.ConfirmedReceipt);
            Assert.Equal(Guid.Parse(imported.PlanId), credential.CandidatePlan);
        }
        var accepted = await CheckAndCommitWorkload(client, new()
        {
            EnvironmentId = "pilot",
            Reference = revision.Created.Revision.Reference,
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = imported.Generation
        });
        Assert.Equal(imported.DeploymentId, accepted.DeploymentId);
        Assert.Equal(imported.Generation + 1, accepted.Generation);
        planning.AssertReads(0);
        await host.StopAsync();
        return (catalog, imported, accepted, target);
    }

    private static async Task<DurableCommitSummary> CheckAndCommitWorkload(ManifestOperator.ManifestOperatorClient client, CreatePlanRequest request)
    {
        PlanningReply plan;
        try { plan = await client.CreatePlanAsync(request); }
        finally { request.Acquisitions?.ProtectedInputs.Clear(); }
        Assert.Equal(PlanningStatus.Planned, plan.Status);
        var key = new PlanRequest { PlanId = plan.Plan.PlanId };
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(key)).Status);
        var result = await client.CommitPlanAsync(key);
        Assert.Equal(CommitStatus.Committed, result.Status);
        Assert.Equal(plan.Plan.PlanId, result.Commit.PlanId);
        return result.Commit;
    }

    [Fact]
    public Task Direct_protected_Workload_requires_Resource_confirmation_and_explicit_Workload_advance() =>
        VerifyDirectProtectedWorkloadAsync(parameterOnly: false);

    [Fact]
    public Task Direct_protected_Workload_applies_same_image_parameter_update_with_retained_Resource_authority() =>
        VerifyDirectProtectedWorkloadAsync(parameterOnly: true);

    [Fact]
    public Task Direct_protected_Workload_retains_its_published_document_after_management_refresh() =>
        VerifyDirectProtectedWorkloadAsync(parameterOnly: false, refreshManagement: true);

    [Fact]
    public Task Direct_protected_Workload_rolls_out_a_confirmed_endpoint_with_its_existing_Deployment_UID() =>
        VerifyDirectProtectedWorkloadAsync(parameterOnly: false, refreshEndpoint: true);

    private async Task VerifyDirectProtectedWorkloadAsync(bool parameterOnly, bool refreshManagement = false, bool refreshEndpoint = false)
    {
        var refreshConnection = refreshManagement || refreshEndpoint;
        var pair = await ExistingPair();
        var (catalog, environment, seedRevision) = await PrepareCatalog(PostgreSqlTransportMode.Disable, null, null);
        await using var planningBackend = new WorkloadPlanAbsenceFixture();
        await using var services = WorkloadServices(catalog, kubernetesProbe: planningBackend.CheckFixtureConfigurationAsync);
        var seed = await services.GetRequiredService<IManifestRevisionQuery>().FindAsync(seedRevision, default);
        var application = seed!.Declaration.ApplicationId.Value;
        planningBackend.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{application}-worker-main");
        planningBackend.ExpectMissing($"/api/v1/namespaces/test/serviceaccounts/{application}-worker-main-runtime");
        await planningBackend.StartAsync();
        await ArrangeWorkloadProvider(services, environment, planningBackend);
        var envelope = WorkloadDeclaration(application);
        envelope["applicationVersion"] = "direct-protected-workload";
        const string refreshAlias = "postgresql.refresh";
        if (refreshConnection)
            foreach (var resource in envelope["manifest"]!["spec"]!["resources"]!.AsObject())
                resource.Value!["providerRef"] = refreshAlias;
        if (parameterOnly)
        {
            var spec = envelope["manifest"]!["spec"]!;
            spec["parameters"] = JsonNode.Parse("""{"name":{"type":"string","default":"configured"}}"""u8);
            spec["components"]!["worker"]!["documents"]!["settings"]!["parameterProjections"] =
                JsonNode.Parse("""[{"parameterRef":"name","path":"/Name"}]"""u8);
        }
        var contracts = new ManifestContractCatalog([PostgreSqlDatabaseContract.Definition, PostgreSqlApplicationLoginContract.Definition],
            [KubernetesContract.Definition], [], [new(PostgreSqlConnectionRendering.Renderer)]);
        var revision = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
            services.GetRequiredService<IManifestImportStore>(), contracts, TimeProvider.System).ExecuteAsync(
                Encoding.UTF8.GetBytes(envelope.ToJsonString()), "tester")).ManifestRevisionRef;
        var fixture = DurableDeploymentPlanningTests.ImportedWorkloadHandlers();
        IInternalActionHandler[] handlers = [fixture.Create, fixture.Identity, fixture.Update];
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + catalog,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], registrations => registrations.AddSingleton<InternalDurableActions>(p => new(
                p.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), handlers,
                p.GetServices<IProviderConfigurationCodec>(), p.GetServices<IExternalOperationOutputContract>(),
                p.GetRequiredService<DurableActionAdmission>(), p.GetRequiredService<DurableOperationSerialization>(), p.GetRequiredService<TimeProvider>(),
                configurationPreparation: p.GetRequiredService<InternalWorkloadConfiguration>(), reuseVerifiers: p.GetServices<IDurableResourceReuseVerifier>())));
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        if (refreshConnection)
        {
            await ApplyRefreshProviderRevisionAsync(client, new(Control()), 1, "initial-admin");
            await SelectRefreshProviderRevisionAsync(client, refreshAlias, 0, 1);
        }
        var names = PostgreSqlExistingPairPreparer.Encode(new(pair.Database, pair.Login, pair.Input.Schema));
        var request = new CreatePlanRequest
        {
            EnvironmentId = "pilot",
            Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
            Precondition = PlanningPrecondition.ExpectedAbsence,
            Acquisitions = new()
            {
                ReferenceGroups = { new PlanAcquisitionGroup
                {
                    Resources = { "db", "app-login" }, Input = new() { Format = names.Format, Json = names.Json },
                    Credential = new() { Slot = "application-password", InputName = "database-login" }
                } }
            }
        };
        Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(request)).Status);
        request.Acquisitions.ProtectedInputs.Add(new PlanProtectedInput { Name = "database-login", Material = Google.Protobuf.ByteString.CopyFromUtf8(pair.Password) });
        PlanningReply planned;
        try { planned = await client.CreatePlanAsync(request); }
        finally { request.Acquisitions.ProtectedInputs.Clear(); }
        planningBackend.AssertReads(1);
        Assert.Equal(PlanningStatus.Planned, planned.Status);
        Assert.Equal(request.Reference, planned.Plan.Reference);
        Assert.False(planned.ToString().Contains(pair.Password, StringComparison.Ordinal), "Plan review disclosed private input.");
        var plan = new PlanRequest { PlanId = planned.Plan.PlanId };
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(plan)).Status);
        var accepted = await client.CommitPlanAsync(plan);
        Assert.Equal(CommitStatus.Committed, accepted.Status);
        Assert.Equal(plan.PlanId, accepted.Commit.PlanId);
        Assert.Equal(accepted.Commit, (await client.CommitPlanAsync(plan)).Commit);
        var target = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
        var factory = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using (var before = await factory.CreateDbContextAsync())
        {
            Assert.Empty(await before.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
            Assert.False(await before.Secrets.AnyAsync(x => x.Purpose == nameof(SecretPurpose.ApplicationLogin)));
        }
        var refused = await client.SubmitGenerationAsync(target);
        Assert.Equal("execution-not-admitted", refused.Reason);
        var execution = await client.ExecuteGenerationAsync(target);
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, execution.Status);
        Assert.NotNull(execution.Progress.ResourcesReady);
        Assert.False(execution.Progress.HasAppliedGeneration);
        Assert.Equal(0, fixture.CreateWrites());
        await using (var stopped = await factory.CreateDbContextAsync())
        {
            var receipt = await stopped.ResourceObservationReceipts.AsNoTracking().SingleAsync();
            Assert.Equal(target.Generation, receipt.Generation);
            Assert.Equal(receipt.Id, (await stopped.ProtectedApplicationCredentials.AsNoTracking().Select(x => x.ConfirmedReceipt).SingleAsync()));
            Assert.Empty(await stopped.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync());
            Assert.False(await stopped.ActionIntents.AnyAsync());
        }
        var submitted = await client.SubmitGenerationAsync(target);
        Assert.Equal("submitted", submitted.Outcome);
        Assert.NotEmpty(submitted.Progress.SubmittedId);
        Assert.Equal("available", Assert.Single(submitted.Progress.Members).RuntimeAuthority);
        var waited = await client.WaitGenerationAsync(new()
        {
            DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = "direct-protected-ready",
            Settings = new() { MaximumRounds = 1 }
        });
        Assert.True(waited.CurrentApplied);
        Assert.True(waited.RetirementCompleted);
        Assert.Equal(1, fixture.CreateWrites());
        await using var done = await factory.CreateDbContextAsync();
        Assert.Equal(target.Generation, (await done.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        var generation = await done.DeploymentGenerations.AsNoTracking().SingleAsync();
        Assert.Equal(Guid.Parse(plan.PlanId), generation.PlanId);
        var proof = await InitialRetirementCompletion.RequireProofAsync(done, generation, default);
        Assert.Equal(generation.PlanId, proof.Plan);
        Assert.Equal(submitted.Progress.SubmittedId, proof.Submitted.ToString());
        Assert.NotEmpty(proof.Publications);
        var deploymentReceipt = await done.OperationOutputs.AsNoTracking().SingleAsync(x =>
            x.DeploymentId == generation.DeploymentId && x.Generation == target.Generation && x.Contract == fixture.Create.Contract.OutputContract);
        Assert.Equal("deployment-uid", DeploymentIntents.DecodeReceipt(deploymentReceipt.Payload).Uid);

        var grant = await client.CreateConfigurationAccessAsync(new()
        {
            Selector = new()
            {
                Environment = "pilot",
                ApplicationId = application,
                ComponentId = "worker",
                DocumentId = "settings",
                Generation = target.Generation
            }
        });
        Assert.Equal(ConfigurationAccessStatus.NotFound, grant.Status);
        Assert.Null(grant.Grant);
        Assert.True(string.IsNullOrEmpty(grant.Credential), "Blocked ordinary issuance returned a credential.");

        var publication = Assert.Single(proof.Publications);
        var binding = await done.RuntimeIdentityBindings.AsNoTracking().SingleAsync(x => x.Id == publication.Binding);
        var accountRow = await done.OwnedObjects.AsNoTracking().SingleAsync(x =>
            x.ManagedWorkloadId == binding.ManagedWorkloadId && x.Role == RuntimeIdentityCodec.Role);
        var account = RuntimeIdentityCodec.Receipt(accountRow.Payload);
        Assert.Equal("test", account.Intent.Namespace);
        Assert.Equal(application + "-worker-main-runtime", account.Intent.Name);
        Assert.Equal(RuntimeIdentityCodec.Audience(account.Intent), binding.Audience);
        planningBackend.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid);

        var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
        var publishedRevision = publication.Revision.ToString("D");
        var delivered = await delivery.DeliverRuntimeAsync(new() { BindingId = binding.Id.ToString("D"), RevisionId = publishedRevision },
            new Metadata { { "authorization", "Bearer " + WorkloadPlanAbsenceFixture.ProjectedToken } });
        Assert.Equal(publishedRevision, delivered.RevisionId);
        planningBackend.AssertTokenReviewed();
        using (var json = JsonDocument.Parse(delivered.Json.Memory))
        {
            if (parameterOnly) Assert.Equal("configured", json.RootElement.GetProperty("Name"u8).GetString());
            var connection = new Npgsql.NpgsqlConnectionStringBuilder(json.RootElement.GetProperty("Connection"u8).GetString());
            try
            {
                Assert.True(connection.Database == pair.Database && connection.Username == pair.Login && connection.Password == pair.Password,
                    "Delivery must contain the retained database, login and exact protected credential.");
            }
            finally { connection.Password = null; }
        }

        var successor = revision;
        string? endpoint = null;
        if (refreshConnection)
        {
            var admin = new Npgsql.NpgsqlConnectionStringBuilder(Control());
            if (refreshEndpoint) endpoint = EquivalentRefreshEndpoint(Assert.IsType<string>(admin.Host));
            await ApplyRefreshProviderRevisionAsync(client, admin, 2, "replacement-admin", endpoint, refreshEndpoint ? 1 : null);
            await SelectRefreshProviderRevisionAsync(client, refreshAlias, 1, 2);
        }
        else if (parameterOnly)
        {
            var change = await client.SetApplicationParameterAsync(new()
            {
                Context = new()
                {
                    Scope = new() { Environment = "pilot", ApplicationId = application, ApplicationVersion = "direct-protected-workload" },
                    ExpectedAbsence = true
                },
                Parameter = "name",
                ValueJson = Google.Protobuf.ByteString.CopyFromUtf8("\"assigned\"")
            });
            Assert.Equal(Haby.Operator.Contracts.ApplicationParameterStatus.Created, change.Status);
        }
        else
        {
            envelope["applicationVersion"] = "direct-protected-workload-update";
            envelope["manifest"]!["spec"]!["components"]!["worker"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:v2";
            successor = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
                services.GetRequiredService<IManifestImportStore>(), contracts, TimeProvider.System).ExecuteAsync(
                    Encoding.UTF8.GetBytes(envelope.ToJsonString()), "tester")).ManifestRevisionRef;
        }
        var updateRequest = refreshConnection
            ? new CreatePlanRequest { EnvironmentId = "pilot", InstalledApplicationId = application }
            : new CreatePlanRequest
            {
                EnvironmentId = "pilot",
                Reference = new() { ApplicationRecordId = successor.ApplicationRecordId.ToString(), RevisionNumber = successor.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = target.Generation
            };
        var update = await client.CreatePlanAsync(updateRequest);
        Assert.Equal(PlanningStatus.Planned, update.Status);
        var updatePlan = new PlanRequest { PlanId = update.Plan.PlanId };
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(updatePlan)).Status);
        var acceptedUpdate = await client.CommitPlanAsync(updatePlan);
        Assert.Equal(CommitStatus.Committed, acceptedUpdate.Status);
        Assert.Equal(target.DeploymentId, acceptedUpdate.Commit.DeploymentId);
        Assert.Equal(target.Generation + 1, acceptedUpdate.Commit.Generation);
        var next = new GenerationRequest { DeploymentId = acceptedUpdate.Commit.DeploymentId, Generation = acceptedUpdate.Commit.Generation };
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(next)).Status);
        var submittedUpdate = await client.SubmitGenerationAsync(next);
        Assert.Equal("submitted", submittedUpdate.Outcome);
        Assert.NotEmpty(submittedUpdate.Progress.SubmittedId);
        var appliedUpdate = await client.WaitGenerationAsync(new()
        {
            DeploymentId = next.DeploymentId, Generation = next.Generation, RequestId = "direct-protected-update-ready",
            Settings = new() { MaximumRounds = 1 }
        });
        Assert.True(appliedUpdate.CurrentApplied, appliedUpdate.CompletionReason);
        Assert.True(appliedUpdate.RetirementCompleted);
        Assert.Equal(1, fixture.CreateWrites());
        Assert.Equal(refreshManagement ? 0 : 1, fixture.UpdateWrites());
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(next.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        Assert.Equal(target.Generation, (await verify.ResourceObservationReceipts.AsNoTracking().SingleAsync()).Generation);
        if (refreshManagement)
        {
            var refreshed = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.Generation == next.Generation);
            var graph = DurableOperationGraphCodec.Decode(refreshed.GraphJson);
            Assert.Empty(graph.Nodes);
            Assert.True(Assert.Single(graph.WorkloadUpdate!.Document.Members).RetainsDeployment);
            Assert.Equal(publication.Permission, Assert.Single(graph.WorkloadUpdate.Document.RetainedPublications).Permission);
            Assert.Equal("Published", (await verify.RuntimeConfigurationPermissions.AsNoTracking()
                .SingleAsync(x => x.Id == publication.Permission)).Status);
            Assert.False(await verify.OperationOutputs.AnyAsync(x => x.Generation == next.Generation && x.Contract == fixture.Update.Contract.OutputContract));
            planningBackend.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid);
            var unchanged = await delivery.DeliverRuntimeAsync(new() { BindingId = binding.Id.ToString("D"), RevisionId = publishedRevision },
                new Metadata { { "authorization", "Bearer " + WorkloadPlanAbsenceFixture.ProjectedToken } });
            Assert.Equal(publishedRevision, unchanged.RevisionId);
            Assert.True(delivered.Json.Equals(unchanged.Json), "The same Pod credential must receive its unchanged published document.");
            planningBackend.AssertTokenReviewed(expected: 2);
            return;
        }
        var updateReceipt = await verify.OperationOutputs.AsNoTracking().SingleAsync(x =>
            x.DeploymentId == generation.DeploymentId && x.Generation == next.Generation && x.Contract == fixture.Update.Contract.OutputContract);
        Assert.Equal("deployment-uid", DeploymentIntents.DecodeReceipt(updateReceipt.Payload).Uid);
        if (parameterOnly || refreshEndpoint)
        {
            var nextSource = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.Generation == next.Generation);
            var nextProof = await InitialRetirementCompletion.RequireProofAsync(verify, nextSource, default);
            var nextPublication = Assert.Single(nextProof.Publications);
            Assert.Equal(binding.Id, nextPublication.Binding);
            Assert.NotEqual(publication.Revision, nextPublication.Revision);
            Assert.Equal("Revoked", (await verify.RuntimeConfigurationPermissions.AsNoTracking()
                .SingleAsync(x => x.Id == publication.Permission)).Status);
            Assert.Equal(DeploymentIntents.DecodeReceipt(deploymentReceipt.Payload).Projection.Image,
                DeploymentIntents.DecodeReceipt(updateReceipt.Payload).Projection.Image);
            Assert.Empty(DurableOperationGraphCodec.Decode(nextSource.GraphJson).Nodes);
            var nextDelivery = new DeliverRuntimeConfigurationRequest
            {
                BindingId = binding.Id.ToString("D"),
                RevisionId = nextPublication.Revision.ToString("D")
            };
            var headers = new Metadata { { "authorization", "Bearer " + WorkloadPlanAbsenceFixture.ProjectedToken } };
            planningBackend.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid);
            var result = await delivery.DeliverRuntimeAsync(nextDelivery, headers);
            Assert.Equal(nextDelivery.RevisionId, result.RevisionId);
            planningBackend.AssertTokenReviewed(expected: 2);
            using var json = JsonDocument.Parse(result.Json.Memory);
            if (parameterOnly) Assert.Equal("assigned", json.RootElement.GetProperty("Name"u8).GetString());
            var nextConnection = new Npgsql.NpgsqlConnectionStringBuilder(json.RootElement.GetProperty("Connection"u8).GetString());
            try
            {
                if (refreshEndpoint) Assert.Equal(endpoint, nextConnection.Host);
                Assert.True(nextConnection.Database == pair.Database && nextConnection.Username == pair.Login && nextConnection.Password == pair.Password,
                    "The update must preserve the exact retained database and protected credential.");
            }
            finally { nextConnection.Password = null; }
            planningBackend.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid);
            nextDelivery.RevisionId = publishedRevision;
            Assert.Equal(StatusCode.PermissionDenied, (await Assert.ThrowsAsync<RpcException>(async () =>
                await delivery.DeliverRuntimeAsync(nextDelivery, headers))).StatusCode);
            planningBackend.AssertTokenReviewed(expected: 3);
        }
    }

    private sealed class UnexpectedHistoricalReuse(DurableActionAdmissionKey key) : IDurableResourceReuseVerifier
    {
        public DurableActionAdmissionKey Key => key;
        public int Calls;
        public ValueTask<ResourceReuseValidationStatus> VerifyAsync(AcceptedOperation original, ResourceObservationReceipt receipt, CancellationToken token)
        {
            Calls++;
            throw new InvalidOperationException("Historical observation must not invoke import verification.");
        }
    }

    private Task OwnedPassword(Pair pair, string value) => Sql(Control(),
        $"ALTER ROLE \"{pair.Login}\" PASSWORD '{value.Replace("'", "''", StringComparison.Ordinal)}'");

    internal static JsonObject WorkloadDeclaration(string application)
    {
        var envelope = Declaration(application);
        envelope["manifest"]!["spec"]!["components"]!["worker"]!["workloads"] = JsonNode.Parse("""
            {"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary",
              "properties":{"image":{"reference":"registry.example/app:v1"},"configuration":{"documents":["settings"]}}}}
            """u8);
        return envelope;
    }
    private static ServiceProvider WorkloadServices(string connection, IPostgreSqlExistingPairFaultHooks? hooks = null, bool includeVerifiers = true,
        Action<IServiceCollection>? configure = null, InternalKubernetesFixtureProbe? kubernetesProbe = null) => Services(connection, hooks, configure: s =>
    {
        s.AddSingleton<KubernetesProviderConfigurationCodec>();
        s.AddSingleton<IProviderConfigurationCodec>(p => p.GetRequiredService<KubernetesProviderConfigurationCodec>());
        s.AddSingleton<IInternalActionHandler>(p => new InternalDeploymentAction(p.GetRequiredService<ISecretStore>()));
        s.AddSingleton<IInternalActionHandler>(p => new InternalDeploymentAction(p.GetRequiredService<ISecretStore>(), update: true));
        s.AddSingleton<IProviderPreflightHandler, PostgreSqlPreflightHandler>();
        if (!includeVerifiers) s.RemoveAll<IDurableResourceReuseVerifier>();
        s.AddInternalKubernetesFixturePreflight(p => new InternalKubernetesFixturePreflight(
            p.GetRequiredService<KubernetesProviderConfigurationCodec>(), p.GetRequiredService<ISecretStore>(),
            kubernetesProbe ?? InternalKubernetesFixturePreflight.DeterministicProbe));
        configure?.Invoke(s);
    });

    internal static async Task ArrangeWorkloadProvider(IServiceProvider services, EnvironmentRecordId environment,
        WorkloadPlanAbsenceFixture? planning = null)
    {
        KubernetesProviderConfiguration configuration;
        if (planning is not null)
            configuration = await planning.ConfigureAsync(services.GetRequiredService<ISecretStore>(), environment);
        else
        {
            var secret = new SecretRef(SecretId.New(), SecretVersionId.New());
            await services.GetRequiredService<ISecretStore>().CreateAsync(new(new SecretOwner.Environment(environment), SecretPurpose.ProviderAdministrator), secret, "fixture-token"u8.ToArray(), default);
            configuration = new KubernetesProviderConfiguration(new Uri("https://127.0.0.1:6443"), null, secret, null, null);
        }
        var providers = services.GetRequiredService<IProviderConfigurationStore>();
        var instance = await providers.CreateInstanceAsync(environment, configuration, default);
        await providers.AddRevisionAsync(environment, instance, ProviderConfigurationRevisionNumber.Create(1), configuration, default);
        var alias = ProviderAlias.Create("kubernetes.primary");
        Assert.Equal(ProviderAliasChangeOutcome.Changed, (await services.GetRequiredService<IProviderAliasStore>().ChangeAsync(environment, alias, null,
            new(instance, ProviderConfigurationRevisionNumber.Create(1)), "tester", default)).Outcome);
        var codec = new KubernetesPlacementCodec();
        var placement = codec.Decode("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"KubernetesPlacement","metadata":{"name":"standard","revision":1},
             "spec":{"namespace":"test","runtimeConfiguration":{"endpoint":"https://configuration.example/","tls":{"mode":"system"}}}}
            """u8.ToArray());
        var key = new PlacementRevisionKey(environment, alias, placement.Name, placement.Revision);
        var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await new PostgreSqlPlacementRevisionStore(factory, new PlacementCodecs([codec])).CompareAndCreateAsync(key, placement, new("tester", TimeProvider.System.GetUtcNow()), default);
        await new PostgreSqlPlacementSelectionStore(factory, new PlacementCodecs([codec])).ApplyAsync(Haby.Application.PlacementSelectionTarget.Create("environment", "", "", ""), key,
            new PlacementSelectionPrecondition.ExpectedAbsence(), new("tester", TimeProvider.System.GetUtcNow(), null), default);
    }

}
