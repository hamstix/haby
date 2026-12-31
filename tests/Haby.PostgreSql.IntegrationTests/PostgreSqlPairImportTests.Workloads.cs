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
    public async Task Public_release_retires_an_adopted_pair_recipient_only_with_current_pair_evidence()
    {
        var pair = await ExistingPair();
        await ArrangeManagedPairParity(pair);
        await using var password = await PasswordGuard(pair);
        var original = await Snapshot(pair);
        await using var backend = new WorkloadPlanAbsenceFixture();
        await backend.StartAsync();
        var prepared = await PreparePublicFirstWorkload(pair, acquisitionMode: ResourceAcquisitionMode.Adopt,
            releaseBackend: backend);
        var fixture = DurableDeploymentPlanningTests.ImportedWorkloadHandlers(distinctOwnedUids: true, distinctAccounts: true,
            retainedPrimary: true);
        var prior = Generation(prepared.Accepted);
        var manifest = prepared.Target["manifest"]!;
        var application = manifest["metadata"]!["id"]!.GetValue<string>();
        var deploymentPath = $"/apis/apps/v1/namespaces/test/deployments/{application}-worker-main";
        var accountPath = $"/api/v1/namespaces/test/serviceaccounts/{application}-worker-main-runtime";
        var deniedAtClosure = false;
        backend.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{application}-consumer-main");
        backend.ExpectMissing($"/api/v1/namespaces/test/serviceaccounts/{application}-consumer-main-runtime");
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
        {
            await RequireWorkloadResources(client, prior);
            await SubmitWorkload(client, prior);
            Assert.True((await WaitWorkload(client, prior, "initial-adopted-pair")).CurrentApplied);
            var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            await using var before = await factory.CreateDbContextAsync();
            var initial = await before.CurrentResourceManagement.AsNoTracking().OrderBy(row => row.Resource).ToArrayAsync();
            Assert.Equal(new[] { "app-login", "db" }, initial.Select(item => item.Resource));
            Assert.All(initial, item =>
            {
                Assert.Equal(ResourceOrigin.Adopted, item.Origin);
                Assert.Equal(ResourceLifecycleAuthority.Provisioned, item.Authority);
            });
            var grant = await before.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
            var receipt = await before.ResourceObservationReceipts.AsNoTracking().SingleAsync();
            var account = RuntimeIdentityCodec.Receipt((await before.OwnedObjects.AsNoTracking().SingleAsync(row =>
                row.Role == RuntimeIdentityCodec.Role)).Payload);
            await DurableDeploymentPlanningTests.StageRemovalAsync(before, backend, account);
            backend.AcceptWithdrawal = true;
            var resources = manifest["spec"]!["resources"]!.AsObject();
            var components = manifest["spec"]!["components"]!.AsObject();
            resources["db-b"] = resources["db"]!.DeepClone();
            resources["db-b"]!["properties"]!["name"] = "haby424_" + Guid.NewGuid().ToString("N");
            resources["login-b"] = resources["app-login"]!.DeepClone();
            resources["login-b"]!["properties"]!["databaseRef"] = "db-b";
            components["consumer"] = components["worker"]!.DeepClone();
            components["consumer"]!["bindings"]!["use"]!["target"]!["resourceRef"] = "login-b";
            var worker = components["worker"]!;
            var originalDatabase = resources["db"]!;
            var originalLogin = resources["app-login"]!;
            Assert.True(components.Remove("worker"));
            Assert.True(resources.Remove("app-login"));
            Assert.True(resources.Remove("db"));
            prepared.Target["applicationVersion"] = "retain-adopted-pair";
            var imported = await client.ImportAsync(new() { OriginalEnvelope = Google.Protobuf.ByteString.CopyFromUtf8(prepared.Target.ToJsonString()) });
            Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
            var accepted = await CheckAndCommitWorkload(client, new()
            {
                EnvironmentId = "pilot", Reference = imported.Created.Revision.Reference,
                Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = prior.Generation
            }, planned: plan =>
            {
                Assert.Empty(plan.Plan.ReusedResources);
                Assert.Equal(new[] { "app-login", "db" }, plan.Plan.RetainedResources.Select(item => item.ResourceId).Order());
                Assert.Equal(5, plan.Plan.Operations.Count);
                TrackProvisionedPair(plan.Plan.Operations.Single(item => item.OperationId == "db-b-create").TargetName,
                    plan.Plan.Operations.Single(item => item.OperationId == "login-b-create").TargetName);
            });
            var target = Generation(accepted);
            await RequireWorkloadResources(client, target);
            await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" NOLOGIN");
            try
            {
                var blocked = await client.SubmitGenerationAsync(target);
                Assert.Equal("stopped", blocked.Outcome);
                Assert.Equal("resource-reuse-conflict", blocked.Reason);
                Assert.Equal(1, fixture.CreateWrites());
                backend.AssertWithdrawal();
                await using var stopped = await factory.CreateDbContextAsync();
                Assert.False(await stopped.ActionIntents.AnyAsync(row => row.Generation == target.Generation && row.Component != null));
            }
            finally { await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" LOGIN"); }
            await SubmitWorkload(client, target);
            Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeAsync(factory, grant.BindingId, grant.RevisionId, default));
            try
            {
                var refused = await WaitWorkload(client, target, "adopted-closure-drift");
                Assert.True(deniedAtClosure);
                Assert.False(refused.CurrentApplied);
                await using var stopped = await factory.CreateDbContextAsync();
                Assert.Equal(prior.Generation, (await stopped.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                Assert.True(await stopped.RuntimeConfigurationPermissions.AnyAsync(row => row.Id == grant.Id &&
                    row.BindingId == grant.BindingId && row.ConcurrencyToken == grant.ConcurrencyToken));
                Assert.False(await stopped.GenerationStageCheckpoints.AnyAsync(row => row.Generation == target.Generation &&
                    row.Stage == InitialRetirementCompletion.Stage));
            }
            finally
            {
                if (deniedAtClosure) await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" LOGIN");
            }
            Assert.True((await WaitWorkload(client, target, "retained-adopted")).CurrentApplied);
            backend.AssertWithdrawal(deploymentPath, accountPath);
            Assert.Equal(2, fixture.CreateWrites());
            Assert.Equal(0, fixture.UpdateWrites());
            await using var after = await factory.CreateDbContextAsync();
            var current = await after.CurrentResourceManagement.AsNoTracking().OrderBy(row => row.Resource).ToArrayAsync();
            Assert.Equal(new[] { "app-login", "db", "db-b", "login-b" }, current.Select(item => item.Resource));
            Assert.Equal(initial.Select(item => item.Id), current.Take(2).Select(item => item.Id));
            Assert.Equal(receipt.Id, (await after.ResourceObservationReceipts.AsNoTracking().SingleAsync()).Id);
            Assert.Null(await RuntimePublicationAuthorization.AuthorizeAsync(factory, grant.BindingId, grant.RevisionId, default));

            backend.NextWithdrawal(deploymentPath, accountPath);
            resources.Add("db", originalDatabase);
            resources.Add("app-login", originalLogin);
            components.Add("worker", worker);
            var returning = await Propose("return-adopted-pair", target, plan =>
            {
                Assert.Empty(plan.Operations);
                Assert.Empty(plan.RetainedResources);
                Assert.Equal(new[] { "app-login", "db" },
                    plan.ReusedResources.Where(item => item.Reintroduced).Select(item => item.ResourceId).Order());
            });
            var execution = await RequireWorkloadResources(client, returning);
            await using (var read = await factory.CreateDbContextAsync())
            {
                var desired = await read.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == returning.Generation);
                var inputs = desired.Inputs();
                var pin = inputs.Configuration!.RenderPins.Single(item => item.Component.Value == "worker");
                var evidence = services.GetRequiredService<IConfigurationOutputEvidence>();
                var request = new DurableOperationKey(ApplicationDeploymentId.Parse(returning.DeploymentId),
                    DeploymentGeneration.Create(returning.Generation), pin.Producer);
                ValueTask<ExternalOperationOutput?> ReadOutput(DurableOperationKey key) => evidence.ReadAsync(key,
                    new(inputs.Environment, inputs.Revision.ApplicationRecordId, pin.ResourceLocalId),
                    pin.ProducerAction, pin.OutputContract, pin.OutputKey, default);
                Assert.Null(await ReadOutput(request));
                using (new DeploymentExecutionScope(request.DeploymentId, request.Generation, Guid.CreateVersion7()))
                    Assert.Null(await ReadOutput(request));
                using (new DeploymentExecutionScope(request.DeploymentId, request.Generation, Guid.Parse(execution.ExecutionId)))
                {
                    Assert.Null(await ReadOutput(request with { Generation = DeploymentGeneration.Create(prior.Generation - 1) }));
                    Assert.NotNull(await ReadOutput(request));
                }
            }
            await SubmitWorkload(client, returning);
            Assert.True((await WaitWorkload(client, returning, "returned-adopted")).CurrentApplied);
            await using var reinstalled = await factory.CreateDbContextAsync();
            var restored = await reinstalled.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.Component == "worker");
            Assert.NotEqual(account.Intent.ManagedWorkload, restored.Id);
            var restoredBinding = await reinstalled.RuntimeIdentityBindings.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == restored.Id);
            var restoredGrant = await reinstalled.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.BindingId == restoredBinding.Id);
            Assert.NotEqual(grant.BindingId, restoredGrant.BindingId);
            Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeAsync(factory, restoredGrant.BindingId, restoredGrant.RevisionId, default));
            Assert.Null(await RuntimePublicationAuthorization.AuthorizeAsync(factory, grant.BindingId, grant.RevisionId, default));
            Assert.Equal(receipt.Id, (await reinstalled.ResourceObservationReceipts.AsNoTracking().SingleAsync()).Id);
            Assert.Equal(current.Select(row => row.Id), await reinstalled.CurrentResourceManagement.AsNoTracking()
                .OrderBy(row => row.Resource).Select(row => row.Id).ToArrayAsync());
            var consumer = await reinstalled.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.Component == "consumer");
            var leaving = RuntimeIdentityCodec.Receipt((await reinstalled.OwnedObjects.AsNoTracking().SingleAsync(row =>
                row.ManagedWorkloadId == consumer.Id && row.Role == RuntimeIdentityCodec.Role)).Payload);
            await DurableDeploymentPlanningTests.StageRemovalAsync(reinstalled, backend, leaving);
            backend.AcceptWithdrawal = true;
            Assert.True(resources.Remove("login-b"));
            Assert.True(resources.Remove("db-b"));
            Assert.True(components.Remove("consumer"));
            var final = await Propose("keep-active-adopted-pair", returning, plan =>
            {
                Assert.Empty(plan.Operations);
                Assert.Equal(new[] { "db-b", "login-b" }, plan.RetainedResources.Select(item => item.ResourceId).Order());
                Assert.Equal(new[] { "app-login", "db" }, plan.ReusedResources.Select(item => item.ResourceId).Order());
                Assert.All(plan.ReusedResources, item => Assert.False(item.Reintroduced));
            });
            var resumed = await RequireWorkloadResources(client, final);
            await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" NOLOGIN");
            try
            {
                var refused = await client.SubmitGenerationAsync(final);
                Assert.Equal("stopped", refused.Outcome);
                Assert.Equal("resource-reuse-conflict", refused.Reason);
                backend.AssertWithdrawal();
            }
            finally { await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" LOGIN"); }
            using (new DeploymentExecutionScope(ApplicationDeploymentId.Parse(final.DeploymentId),
                DeploymentGeneration.Create(final.Generation), Guid.Parse(resumed.ExecutionId)))
            await using (var read = await factory.CreateDbContextAsync())
            await using (var snapshot = await read.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
            {
                var desired = await read.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == final.Generation);
                var actions = services.GetRequiredService<InternalDurableActions>();
                Assert.NotNull(await actions.ReadPendingDeletionAsync(read, desired, default));
            }
            await SubmitWorkload(client, final);
            Assert.True((await WaitWorkload(client, final, "active-adopted")).CurrentApplied);
            backend.AssertWithdrawal($"/apis/apps/v1/namespaces/test/deployments/{application}-consumer-main",
                $"/api/v1/namespaces/test/serviceaccounts/{application}-consumer-main-runtime");
            Assert.Equal(3, fixture.CreateWrites());
            Assert.Equal(0, fixture.UpdateWrites());
            Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeAsync(factory, restoredGrant.BindingId, restoredGrant.RevisionId, default));
            Assert.Null(await RuntimePublicationAuthorization.AuthorizeAsync(factory, grant.BindingId, grant.RevisionId, default));

            async Task<GenerationRequest> Propose(string version, GenerationRequest source, Action<DurablePlanSummary> verify)
            {
                prepared.Target["applicationVersion"] = version;
                var revision = await client.ImportAsync(new() { OriginalEnvelope = Google.Protobuf.ByteString.CopyFromUtf8(prepared.Target.ToJsonString()) });
                Assert.Equal(ImportReply.OutcomeOneofCase.Created, revision.OutcomeCase);
                return Generation(await CheckAndCommitWorkload(client, new()
                {
                    EnvironmentId = "pilot", Reference = revision.Created.Revision.Reference,
                    Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = source.Generation
                }, planned: value => verify(value.Plan)));
            }
        }, fault: point =>
        {
            if (point != InternalActionFault.BeforeUpdateApplied || deniedAtClosure) return;
            Sql(Control(), $"ALTER ROLE \"{pair.Login}\" NOLOGIN").GetAwaiter().GetResult();
            deniedAtClosure = true;
        }, withdrawal: true);
        Assert.True(original == await Snapshot(pair), "Retirement changed the adopted pair.");
        Assert.True(await PasswordUnchanged(password, pair));
    }

    [Fact]
    public Task Public_release_provisions_a_complete_login_pair_for_its_new_member() =>
        CheckSecondProvisionedPairAsync(null);

    [Fact]
    public async Task Public_release_provisions_a_new_pair_while_preserving_the_active_adopted_group()
    {
        var pair = await ExistingPair();
        await ArrangeManagedPairParity(pair);
        await using var password = await PasswordGuard(pair);
        var original = await Snapshot(pair);
        await CheckSecondProvisionedPairAsync(pair);
        Assert.True(original == await Snapshot(pair), "The existing adopted group changed.");
        Assert.True(await PasswordUnchanged(password, pair));
    }

    private async Task CheckSecondProvisionedPairAsync(Pair? pair)
    {
        await using var backend = new WorkloadPlanAbsenceFixture();
        await backend.StartAsync();
        var prepared = await PreparePublicFirstWorkload(pair,
            acquisitionMode: pair is null ? ResourceAcquisitionMode.Provision : ResourceAcquisitionMode.Adopt,
            releaseBackend: backend);
        var fixture = DurableDeploymentPlanningTests.ImportedWorkloadHandlers(distinctOwnedUids: true, distinctAccounts: true);
        var prior = Generation(prepared.Accepted);
        var manifest = prepared.Target["manifest"]!;
        var application = manifest["metadata"]!["id"]!.GetValue<string>();
        var deploymentPath = $"/apis/apps/v1/namespaces/test/deployments/{application}-consumer-main";
        var accountPath = $"/api/v1/namespaces/test/serviceaccounts/{application}-consumer-main-runtime";
        backend.ExpectMissing(deploymentPath);
        backend.ExpectMissing(accountPath);
        ConfigurationDelivery.ConfigurationDeliveryClient delivery = null!;
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
        {
            await RequireWorkloadResources(client, prior);
            await SubmitWorkload(client, prior);
            Assert.True((await WaitWorkload(client, prior, "initial-managed-pair")).CurrentApplied);
            var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            await using var before = await factory.CreateDbContextAsync();
            var initial = await before.CurrentResourceManagement.AsNoTracking().OrderBy(row => row.Resource).ToArrayAsync();
            Assert.Equal(new[] { "app-login", "db" }, initial.Select(item => item.Resource));
            var original = await before.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
            var resources = manifest["spec"]!["resources"]!.AsObject();
            var components = manifest["spec"]!["components"]!.AsObject();
            resources["db-b"] = resources["db"]!.DeepClone();
            resources["db-b"]!["properties"]!["name"] = "haby424_" + Guid.NewGuid().ToString("N");
            resources["login-b"] = resources["app-login"]!.DeepClone();
            resources["login-b"]!["properties"]!["databaseRef"] = "db-b";
            components["consumer"] = components["worker"]!.DeepClone();
            components["consumer"]!["bindings"]!["use"]!["target"]!["resourceRef"] = "login-b";
            string database = "", login = "";
            var accepted = await CheckAndCommitWorkload(client, await Request("add-bound-pair", prior), planned: plan =>
            {
                Assert.Equal(2, plan.Plan.ReusedResources.Count);
                Assert.Equal(new[] { "db-b-create", "db-b-restrict", "login-b-access", "login-b-create", "login-b-material" },
                    plan.Plan.Operations.Select(item => item.OperationId).Order());
                database = plan.Plan.Operations.Single(item => item.OperationId == "db-b-create").TargetName;
                login = plan.Plan.Operations.Single(item => item.OperationId == "login-b-create").TargetName;
                TrackProvisionedPair(database, login);
            });
            var added = Generation(accepted);
            if (pair is not null)
            {
                Assert.All(initial, item => Assert.Equal(ResourceOrigin.Adopted, item.Origin));
                string execution;
                await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" NOLOGIN");
                try
                {
                    var denied = await client.ExecuteGenerationAsync(added);
                    Assert.NotEqual(GenerationExecutionStatus.ResourcesReady, denied.Status);
                    Assert.True(denied.HasExecutionId);
                    execution = denied.ExecutionId;
                    await using var control = new Npgsql.NpgsqlConnection(Control());
                    await control.OpenAsync();
                    await using var query = new Npgsql.NpgsqlCommand("""
                        SELECT EXISTS (SELECT FROM pg_catalog.pg_database WHERE datname = $1)
                            OR EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname = $2)
                        """, control);
                    query.Parameters.AddWithValue(database);
                    query.Parameters.AddWithValue(login);
                    Assert.False(Assert.IsType<bool>(await query.ExecuteScalarAsync()));
                    await using var stopped = await factory.CreateDbContextAsync();
                    Assert.False(await stopped.DurableOperationAttempts.AnyAsync(row => row.Generation == added.Generation));
                    Assert.False(await stopped.GenerationStageCheckpoints.AnyAsync(row => row.Generation == added.Generation));
                    Assert.Equal(prior.Generation, (await stopped.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                    Assert.Equal(1, fixture.CreateWrites());
                    Assert.Equal(0, fixture.UpdateWrites());
                }
                finally { await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" LOGIN"); }
                var resumed = await client.ExecuteGenerationAsync(added);
                Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, resumed.Status);
                Assert.Equal(execution, resumed.ExecutionId);
                Assert.Equal(added.Generation, resumed.Progress.Generation);
                Assert.Equal(5, resumed.Progress.Completed);
                Assert.Equal(resumed.Progress.Total, resumed.Progress.Completed);
                Assert.NotNull(resumed.Progress.ResourcesReady);
                Assert.NotEmpty(resumed.Progress.ResourcesReady.CheckpointId);
            }
            else await RequireWorkloadResources(client, added);
            await SubmitWorkload(client, added);
            Assert.True((await WaitWorkload(client, added, "bound-pair-ready")).CurrentApplied);
            Assert.Equal(2, fixture.CreateWrites());
            Assert.Equal(0, fixture.UpdateWrites());

            await using var installed = await factory.CreateDbContextAsync();
            var current = await installed.CurrentResourceManagement.AsNoTracking().OrderBy(row => row.Resource).ToArrayAsync();
            Assert.Equal(new[] { "app-login", "db", "db-b", "login-b" }, current.Select(item => item.Resource));
            Assert.Equal(initial.Select(item => item.Id), current.Take(2).Select(item => item.Id));
            Assert.All(current, item => Assert.Equal(ResourceLifecycleAuthority.Provisioned, item.Authority));
            var consumer = await installed.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.Component == "consumer");
            var binding = await installed.RuntimeIdentityBindings.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == consumer.Id);
            var grant = await installed.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.BindingId == binding.Id);
            Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeAsync(factory, original.BindingId, original.RevisionId, default));
            Assert.Null(await RuntimePublicationAuthorization.AuthorizeAsync(factory, original.BindingId, grant.RevisionId, default));
            var account = RuntimeIdentityCodec.Receipt((await installed.OwnedObjects.AsNoTracking().SingleAsync(row =>
                row.ManagedWorkloadId == consumer.Id && row.Role == RuntimeIdentityCodec.Role)).Payload);
            backend.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid);
            var document = await delivery.DeliverRuntimeAsync(new()
            {
                BindingId = binding.Id.ToString("D"), RevisionId = grant.RevisionId.ToString("D")
            }, new Metadata { { "authorization", "Bearer " + WorkloadPlanAbsenceFixture.ProjectedToken } });
            backend.AssertTokenReviewed();
            using var json = JsonDocument.Parse(document.Json.Memory);
            var connection = new Npgsql.NpgsqlConnectionStringBuilder(json.RootElement.GetProperty("Connection"u8).GetString());
            Assert.True(connection.Database == database && connection.Username == login && !string.IsNullOrEmpty(connection.Password));
            connection.Pooling = false;
            async Task<string> PairIdentity()
            {
                await using var probe = new Npgsql.NpgsqlConnection(connection.ConnectionString);
                await probe.OpenAsync();
                await using var check = new Npgsql.NpgsqlCommand("""
                    SELECT d.oid::text || '/' || r.oid::text FROM pg_database d JOIN pg_roles r ON r.oid = d.datdba
                    WHERE d.datname = $1 AND current_database() = d.datname AND r.rolname = $2 AND current_user = r.rolname
                    """, probe);
                check.Parameters.AddWithValue(database);
                check.Parameters.AddWithValue(login);
                return Assert.IsType<string>(await check.ExecuteScalarAsync());
            }
            var identity = await PairIdentity();

            await DurableDeploymentPlanningTests.StageRemovalAsync(installed, backend, account);
            backend.AcceptWithdrawal = true;
            Assert.True(components.Remove("consumer"));
            Assert.True(resources.Remove("login-b"));
            var partial = await client.CreatePlanAsync(await Request("split-login-pair", added));
            Assert.Equal(PlanningStatus.UnsupportedShape, partial.Status);
            Assert.Null(partial.Plan);
            Assert.True(resources.Remove("db-b"));
            var retained = Generation(await CheckAndCommitWorkload(client, await Request("retain-bound-pair", added), planned: plan =>
            {
                Assert.Empty(plan.Plan.Operations);
                Assert.Equal(new[] { "db-b", "login-b" }, plan.Plan.RetainedResources.Select(item => item.ResourceId).Order());
            }));
            await RequireWorkloadResources(client, retained);
            await SubmitWorkload(client, retained);
            Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeAsync(factory, binding.Id, grant.RevisionId, default));
            Assert.True((await WaitWorkload(client, retained, "bound-pair-retained")).CurrentApplied);
            backend.AssertWithdrawal(deploymentPath, accountPath);
            Assert.Equal(identity, await PairIdentity());
            await using var after = await factory.CreateDbContextAsync();
            Assert.Equal(current.Select(item => item.Id), await after.CurrentResourceManagement.AsNoTracking().OrderBy(row => row.Resource)
                .Select(row => row.Id).ToArrayAsync());
            Assert.Null(await RuntimePublicationAuthorization.AuthorizeAsync(factory, binding.Id, grant.RevisionId, default));
            Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeAsync(factory, original.BindingId, original.RevisionId, default));

            async Task<CreatePlanRequest> Request(string version, GenerationRequest source)
            {
                prepared.Target["applicationVersion"] = version;
                var imported = await client.ImportAsync(new() { OriginalEnvelope = Google.Protobuf.ByteString.CopyFromUtf8(prepared.Target.ToJsonString()) });
                Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
                return new()
                {
                    EnvironmentId = "pilot", Reference = imported.Created.Revision.Reference,
                    Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = source.Generation
                };
            }
        }, withdrawal: true, releaseDelivery: value => delivery = value);
    }

    [Fact]
    public async Task Public_release_preserves_the_protected_Reference_pair_and_rechecks_login_rights()
    {
        var pair = await ExistingPair();
        await using var password = await PasswordGuard(pair);
        var original = await Snapshot(pair);
        await using var backend = new WorkloadPlanAbsenceFixture();
        await backend.StartAsync();
        var prepared = await PreparePublicFirstWorkload(pair, releaseBackend: backend);
        var prior = Generation(prepared.Accepted);
        var fixture = DurableDeploymentPlanningTests.ImportedWorkloadHandlers(distinctOwnedUids: true);
        GenerationRequest target = null!;
        Guid[] heads = [];
        Guid[] attempts = [];
        Guid receipt = default;
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
        {
            await RequireWorkloadResources(client, prior);
            await SubmitWorkload(client, prior);
            Assert.True((await WaitWorkload(client, prior, "initial-pair-ready")).CurrentApplied);
            var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            await using (var before = await factory.CreateDbContextAsync())
            {
                var current = await before.CurrentResourceManagement.AsNoTracking().OrderBy(row => row.Resource).ToArrayAsync();
                Assert.Equal(new[] { "app-login", "db" }, current.Select(row => row.Resource));
                Assert.All(current, row => Assert.Equal(ResourceLifecycleAuthority.ConsumptionOnly, row.Authority));
                heads = current.Select(row => row.Id).ToArray();
                var observation = await before.ResourceObservationReceipts.AsNoTracking().SingleAsync();
                var group = ResourceObservationReceiptIntegrity.Decode(observation.Document);
                receipt = observation.Id;
                Assert.Equal(heads, group.Associations.OrderBy(item => item.Resource).Select(item => item.Management));
                attempts = group.Operations.Select(item => item.Attempt).Order().ToArray();
                Assert.Equal(2, attempts.Distinct().Count());
                Assert.Equal(receipt, (await before.ProtectedApplicationCredentials.AsNoTracking().SingleAsync()).ConfirmedReceipt);
            }
            var manifest = prepared.Target["manifest"]!;
            var application = manifest["metadata"]!["id"]!.GetValue<string>();
            backend.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{application}-consumer-main");
            manifest["spec"]!["components"]!["consumer"] = JsonNode.Parse("""
                {"workloads":{"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary","properties":{"image":{"reference":"registry.example/peer:v1"}}}}}
                """u8);
            target = await PreparePublicImageUpdate(client, prepared.Target, prior);
            await RequireWorkloadResources(client, target);
            await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" NOLOGIN");
            try
            {
                var blocked = await client.SubmitGenerationAsync(target);
                Assert.Equal("stopped", blocked.Outcome);
                Assert.Equal("resource-reuse-conflict", blocked.Reason);
                Assert.Equal(1, fixture.CreateWrites());
                Assert.Equal(0, fixture.UpdateWrites());
                await using var check = await factory.CreateDbContextAsync();
                Assert.False(await check.ActionIntents.AsNoTracking().AnyAsync(row => row.Generation == target.Generation));
                Assert.Equal(prior.Generation, (await check.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            }
            finally { await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" LOGIN"); }
        });
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
        {
            await SubmitWorkload(client, target);
            var applied = await WaitWorkload(client, target, "pair-release-ready");
            Assert.True(applied.CurrentApplied);
            Assert.True(applied.RetirementCompleted);
            Assert.Equal(2, fixture.CreateWrites());
            Assert.Equal(1, fixture.UpdateWrites());
            await using var after = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Equal(heads, await after.CurrentResourceManagement.AsNoTracking().OrderBy(row => row.Resource).Select(row => row.Id).ToArrayAsync());
            Assert.Equal(receipt, (await after.ResourceObservationReceipts.AsNoTracking().SingleAsync()).Id);
            Assert.Equal(receipt, (await after.ProtectedApplicationCredentials.AsNoTracking().SingleAsync()).ConfirmedReceipt);
            var resourceAttempts = await after.DurableOperationAttempts.AsNoTracking()
                .Where(row => row.Generation == prepared.Baseline.Generation).Select(row => row.AttemptId).ToArrayAsync();
            Assert.Equal(attempts, resourceAttempts.Order());
        });
        Assert.True(original == await Snapshot(pair) && await PasswordUnchanged(password, pair),
            "The protected Reference pair changed during the release.");
    }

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
        var history = new DurableDeploymentPlanningTests.SupersededGenerationReads { MeasureRows = true };
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
        {
            await SubmitWorkload(client, target);
            var initialReady = await WaitWorkload(client, target, "initial-ready");
            Assert.True(initialReady.CurrentApplied, initialReady.Outcome + "/" + initialReady.CompletionReason);
            Assert.Equal(1, fixture.CreateWrites());
            await using (var read = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
            {
                var receipt = await read.ResourceObservationReceipts.AsNoTracking().SingleAsync();
                var immutableReceipt = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => read.ResourceObservationReceipts.Where(row => row.Id == receipt.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.Fingerprint, row => row.Fingerprint)));
                Assert.Equal("P0001", immutableReceipt.SqlState);
                var version = await read.ProtectedApplicationCredentials.AsNoTracking().Where(row => row.ConfirmedReceipt == receipt.Id)
                    .Select(row => row.Version).SingleAsync();
                var immutableVersion = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => read.SecretVersions.Where(row => row.Id == version)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.ProtectionFormat, row => row.ProtectionFormat)));
                Assert.Equal("P0001", immutableVersion.SqlState);
                var immutablePayload = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => read.SecretPayloads.Where(row => row.SecretVersionId == version)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.Bytes, row => row.Bytes)));
                Assert.Equal("P0001", immutablePayload.SqlState);
                var oldPlan = await read.DeploymentGenerations.AsNoTracking().Where(row => row.Generation == prepared.Baseline.Generation)
                    .Select(row => row.PlanId).SingleAsync();
                var stages = await read.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation == prepared.Baseline.Generation)
                    .Select(row => row.Id).ToArrayAsync();
                history.SupersededIds = stages.Append(oldPlan).ToHashSet();
            }
            var deployment = Guid.Parse(target.DeploymentId);
            var groupFactory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            await using (var read = await groupFactory.CreateDbContextAsync())
            await using (var snapshot = await read.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
            {
                var applied = await read.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Generation == target.Generation);
                var exactGraph = DurableOperationGraphCodec.Decode(applied.GraphJson);
                var inputs = applied.Inputs();
                var currentMembers = await read.CurrentResourceManagement.AsNoTracking().Where(row => row.Deployment == deployment).OrderBy(row => row.Resource).ToArrayAsync();
                Assert.Equal(2, currentMembers.Length);
                var first = await DirectResourceAdmission.ReadAsync(read, currentMembers[0], default);
                var second = await DirectResourceAdmission.ReadAsync(read, currentMembers[1], default);
                var verified = await ResourceObservationReceiptIntegrity.ReadDirectGroupAsync(read, first, first.OwnNodes[0], default);
                Assert.NotNull(verified);
                Assert.True(verified.Matches(second));
                Assert.False(verified.Matches(second with { Fact = second.Fact with { LogicalApplication = "wrong-logical-owner" } }));
                Assert.False(verified.Matches(second with { Fact = second.Fact with { Management = first.Management.Id } }));
                Assert.False(verified.Matches(second with { Fact = second.Fact with { ObservationGroup = second.Fact.ObservationGroup! with
                { Operations = [.. second.Fact.ObservationGroup!.Operations, second.Fact.ObservationGroup.Operations[0]] } } }));
                var reservations = (await read.ProviderResourceReservations.AsNoTracking().ToArrayAsync()).Select(row =>
                    new ProviderResourceReservation(ProviderInstanceId.Parse(row.ProviderInstanceId.ToString()), inputs.Environment,
                        inputs.Revision.ApplicationRecordId, ManifestLocalId.Create(row.ResourceLocalId), row.Namespace, row.Value)).ToArray();
                async Task<bool> VerifyGroup(bool validateMaterial = false, Action<ResourceContinuity.DirectOutputFacts>? capture = null) => await ResourceContinuity.ValidateOrdinaryResourceOutputsAsync(read, deployment,
                    exactGraph, services.GetServices<IExternalOperationOutputContract>().ToArray(), services.GetServices<IProviderConfigurationCodec>(),
                    services.GetRequiredService<DurableActionAdmission>(), inputs, reservations, validateMaterial, default, captureFacts: capture);
                ResourceContinuity.DirectOutputFacts? facts = null;
                history.MeasureResourceGroupProof = true;
                try { Assert.True(await VerifyGroup(capture: proof => facts = proof)); }
                finally { history.MeasureResourceGroupProof = false; }
                Assert.NotNull(facts);
                Assert.Equal(applied.Fingerprint, facts.SourceFingerprint);
                Assert.True(facts.Matches(read, deployment, exactGraph, inputs));
                Assert.False(facts.Matches(read, Guid.NewGuid(), exactGraph, inputs));
                Assert.False(facts.Matches(read, deployment, exactGraph, inputs with { Environment = EnvironmentRecordId.New() }));
                await using (var different = await groupFactory.CreateDbContextAsync())
                    Assert.False(facts.Matches(different, deployment, exactGraph, inputs));
                var claim = await read.ResourceIdentityClaims.AsNoTracking().Where(row => row.Application == applied.ApplicationRecordId &&
                    row.Environment == applied.EnvironmentRecordId).OrderBy(row => row.Resource).ThenBy(row => row.Namespace).FirstAsync();
                // The exact fixture-owned catalog transaction is rolled back, including every
                // fault. No external resource or permission is modified.
                Assert.Equal(1, await read.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO resource_identity_claims(provider_instance_id, namespace, value, environment_record_id, application_record_id, resource_local_id, association_id, sharing_json)
                    SELECT provider_instance_id, 'fixture-extra', value, environment_record_id, application_record_id, resource_local_id, association_id, sharing_json
                    FROM resource_identity_claims
                    WHERE provider_instance_id = {claim.Provider} AND namespace = {claim.Namespace} AND value = {claim.Value} AND association_id = {claim.Association}
                    """));
                var extraAccepted = await VerifyGroup();
                Assert.Equal(1, await read.Database.ExecuteSqlInterpolatedAsync($"""
                    DELETE FROM resource_identity_claims WHERE association_id = {claim.Association} AND namespace = 'fixture-extra'
                    """));
                Assert.Equal(1, await read.Database.ExecuteSqlInterpolatedAsync($"""
                    DELETE FROM resource_identity_claims WHERE provider_instance_id = {claim.Provider} AND namespace = {claim.Namespace} AND value = {claim.Value} AND association_id = {claim.Association}
                    """));
                Assert.False(await VerifyGroup());
                await snapshot.RollbackAsync();
                Assert.False(facts.Matches(read, deployment, exactGraph, inputs));
                Console.WriteLine($"Reference group proof queries: claims={history.GroupProofQueries("resource_identity_claims")}; receipts={history.GroupProofQueries("resource_import_receipts")}; credentials={history.GroupProofQueries("protected_application_credentials")}; extraAccepted={extraAccepted}.");
                Assert.True(history.GroupProofQueries("resource_identity_claims") == 1 && history.GroupProofQueries("resource_import_receipts") == 1 &&
                    history.GroupProofQueries("protected_application_credentials") == 1 && !extraAccepted, "One exact atomic group proof required, including its complete identity claim set.");
            }
            await using (var read = await groupFactory.CreateDbContextAsync())
            await using (var snapshot = await read.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
            {
                var applied = await read.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Generation == target.Generation);
                var inputs = applied.Inputs();
                var graph = DurableOperationGraphCodec.Decode(applied.GraphJson);
                history.ResetGroupProofQueries();
                history.MeasureResourceGroupProof = true;
                try
                {
                    Assert.True(await ResourceContinuity.ValidateOrdinaryResourceOutputsAsync(read, deployment, graph,
                        services.GetServices<IExternalOperationOutputContract>().ToArray(), services.GetServices<IProviderConfigurationCodec>(),
                        services.GetRequiredService<DurableActionAdmission>(), inputs, [], true, default));
                }
                finally { history.MeasureResourceGroupProof = false; }
                Assert.True(history.GroupProofQueries("resource_identity_claims") == 1 && history.GroupProofQueries("resource_import_receipts") == 1 &&
                    history.GroupProofQueries("protected_application_credentials") == 2,
                    $"One group proof with fresh credential/payload check required: claims={history.GroupProofQueries("resource_identity_claims")}; receipts={history.GroupProofQueries("resource_import_receipts")}; credentials={history.GroupProofQueries("protected_application_credentials")}.");
                Assert.True(history.GroupProofQueries("direct-terminal-operations") == 1,
                    $"One exact terminal operation selection for the complete pair required: {history.GroupProofQueries("direct-terminal-operations")}.");
                var membersRead = history.GroupProofQueries("group-terminal-member-query");
                var managed = await read.CurrentResourceManagement.AsNoTracking().Where(row => row.Deployment == deployment).OrderBy(row => row.Resource).FirstAsync();
                var admitted = await DirectResourceAdmission.ReadAsync(read, managed, default);
                var receipt = await ResourceObservationReceiptIntegrity.ReadDirectAsync(read, admitted, admitted.OwnNodes[0], default);
                Assert.NotNull(receipt);
                history.ResetGroupProofQueries();
                history.MeasureResourceGroupProof = true;
                try { Assert.True(await ResourceObservationReceiptIntegrity.HasActiveAssociationAsync(read, receipt, default)); }
                finally { history.MeasureResourceGroupProof = false; }
                var activeSelections = history.GroupProofQueries("active-association-selection");
                Assert.True(membersRead == 0 && activeSelections == 1,
                    $"Complete terminal proof and one fresh active association set required: member rereads={membersRead}; active selections={activeSelections}.");
            }
            update = await PreparePublicImageUpdate(client, prepared.Target, target, history);
            history.MinimumGeneration = 0;
            await using (var read = await groupFactory.CreateDbContextAsync())
            await using (var snapshot = await read.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
            {
                history.ResetGroupProofQueries();
                history.MeasureResourceGroupProof = true;
                try
                {
                    Assert.NotNull(await PostgreSqlReuseVerificationScopes.ReadAsync(read, deployment, update.Generation, null,
                        services.GetRequiredService<DurableActionAdmission>(), services.GetServices<IExternalOperationOutputContract>().ToArray(),
                        services.GetServices<IProviderConfigurationCodec>().ToArray(), default, validateMaterial: true, internalResourceStage: true));
                }
                finally { history.MeasureResourceGroupProof = false; }
                Assert.True(history.GroupProofQueries("resource_identity_claims") == 1 && history.GroupProofQueries("resource_import_receipts") == 1,
                    $"One group proof in nested reuse decision required: claims={history.GroupProofQueries("resource_identity_claims")}; receipts={history.GroupProofQueries("resource_import_receipts")}; credentials={history.GroupProofQueries("protected_application_credentials")}.");
                Assert.True(history.GroupProofQueries("provider-selection") < 6,
                    $"The same scoped provider proof should not be read for every nested consumer: selections={history.GroupProofQueries("provider-selection")}.");
            }
            history.MinimumGeneration = target.Generation;
            history.Phase = "Execute";
            await RequireWorkloadResources(client, update);
            history.Phase = "Submit";
            await SubmitWorkload(client, update);
            history.Phase = "Wait";
            var completed = await WaitWorkload(client, update, "update-ready");
            history.MinimumGeneration = 0;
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
        }, configure: registrations => registrations.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(history)));

        await OwnedPassword(pair, "out-of-band-after-completion");
        var replay = new DurableDeploymentPlanningTests.SupersededGenerationReads();
        var databaseProbe = new UnexpectedHistoricalReuse(PostgreSqlExistingPairContracts.DatabaseFor(ResourceAcquisitionMode.Reference).Admission);
        var loginProbe = new UnexpectedHistoricalReuse(PostgreSqlExistingPairContracts.LoginFor(ResourceAcquisitionMode.Reference).Admission);
        await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
        {
            await using (var read = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
            {
                var plans = await read.DeploymentGenerations.AsNoTracking().Where(row => row.Generation < update.Generation).Select(row => row.PlanId).ToArrayAsync();
                var stages = await read.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation < update.Generation).Select(row => row.Id).ToArrayAsync();
                replay.SupersededIds = plans.Concat(stages).ToHashSet();
            }
            await replay.WaitForInitialEmptyExpiryAsync();
            replay.MinimumGeneration = update.Generation;
            replay.Phase = "Wait";
            Assert.True((await WaitWorkload(client, update, "historical-new-observation")).CurrentApplied);
            replay.MinimumGeneration = 0;
            Assert.Equal(0, databaseProbe.Calls + loginProbe.Calls);
            Assert.Equal(1, fixture.UpdateWrites());
        }, configure: registrations =>
        {
            registrations.RemoveAll<IDurableResourceReuseVerifier>();
            registrations.AddSingleton<IDurableResourceReuseVerifier>(databaseProbe);
            registrations.AddSingleton<IDurableResourceReuseVerifier>(loginProbe);
            registrations.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(replay));
        });
        Assert.True(history.CompleteRpcCoverage);
        Console.WriteLine($"Reference image command audit: {history.Totals}; outside={history.Outside}; historical={history.Count}.");
        Console.WriteLine($"Reference completed Wait command audit: {replay.Totals}; outside={replay.Outside}; historical={replay.Count}.");
        Assert.True(history.Count == 0, $"Historical catalog commands: {history.Summary}.");
        Assert.True(replay.Count == 0, $"Historical completed Wait commands: {replay.Summary}.");
        Assert.Equal(0, history.Outside);
        Assert.True(replay.Outside == 0, $"Outside replay commands: {replay.OutsideSummary}.");
        Assert.True(DurableDeploymentPlanningTests.SupersededGenerationReads.IsImmutableResourceLock(
            "SELECT r.id FROM resource_import_receipts r WHERE r.deployment_id = @p0 FOR SHARE"));
        Assert.False(DurableDeploymentPlanningTests.SupersededGenerationReads.IsImmutableResourceLock(
            "SELECT r.id FROM resource_import_receipts r WHERE r.deployment_id = @p0"));
        Console.WriteLine($"Reference image immutable resource lock queries={history.ImmutableResourceLockQueries}.");
        Assert.Equal(0, history.ImmutableResourceLockQueries);
    }

    [Fact]
    public async Task Comparable_pair_image_updates_preserve_the_same_resource_and_workload_shape_in_all_modes()
    {
        var immutableLocks = 0;
        foreach (var mode in new[] { ResourceAcquisitionMode.Provision, ResourceAcquisitionMode.Adopt, ResourceAcquisitionMode.Reference })
        {
            var pair = mode == ResourceAcquisitionMode.Provision ? null : await ExistingPair();
            if (mode == ResourceAcquisitionMode.Adopt) await ArrangeManagedPairParity(pair!);
            var prepared = await PreparePublicFirstWorkload(pair, acquisitionMode: mode);
            var initial = Generation(prepared.Accepted);
            var fixture = DurableDeploymentPlanningTests.ImportedWorkloadHandlers();
            var history = new DurableDeploymentPlanningTests.SupersededGenerationReads { MeasureRows = true };
            var observations = new PairObservationCounts(history);
            GenerationRequest update = null!;
            var deployment = Guid.Parse(initial.DeploymentId);
            var baseline = prepared.Baseline.Generation;
            void Compose(IServiceCollection registrations)
            {
                registrations.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(history));
                registrations.AddSingleton<IPostgreSqlExistingPairFaultHooks>(observations);
            }
            await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
            {
                await history.WaitForInitialEmptyExpiryAsync();
                await RequireWorkloadResources(client, initial);
                await SubmitWorkload(client, initial);
                Assert.True((await WaitWorkload(client, initial, "comparable-initial-ready")).CurrentApplied);
                var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
                await using var catalog = await contexts.CreateDbContextAsync();
                var associations = await catalog.CurrentResourceManagement.AsNoTracking().Where(row => row.Deployment == deployment).OrderBy(row => row.Resource).ToArrayAsync();
                Assert.Equal(new[] { "app-login", "db" }, associations.Select(row => row.Resource));
                Assert.All(associations, row => Assert.Equal(ResourceAcquisitionIntent.Origin(mode), row.Origin));
                var attempts = await catalog.DurableOperationAttempts.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation == baseline)
                    .OrderBy(row => row.OperationId).Select(row => row.AttemptId).ToArrayAsync();
                var savedOutputs = await catalog.OperationOutputs.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation == baseline)
                    .OrderBy(row => row.OperationId).ThenBy(row => row.Key).Select(row => new { row.OperationId, row.Contract, row.Key, row.Payload }).ToArrayAsync();
                var connectionRow = Assert.Single(savedOutputs, row => row.Contract == PostgreSqlApplicationConnectionContract.Contract);
                var connection = PostgreSqlApplicationConnectionContract.Decode(new(connectionRow.Contract, connectionRow.Key, connectionRow.Payload));
                Assert.NotNull(connection);
                var identity = await PairPhysicalIdentity(connection.DatabaseName, connection.UserName);
                var permissions = await catalog.RuntimeConfigurationPermissions.AsNoTracking().Select(row => row.Id).ToArrayAsync();
                Assert.Single(permissions);
                var plans = await catalog.DeploymentGenerations.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation < initial.Generation).Select(row => row.PlanId).ToArrayAsync();
                var stages = await catalog.GenerationStageCheckpoints.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation < initial.Generation).Select(row => row.Id).ToArrayAsync();
                history.SupersededIds = plans.Concat(stages).ToHashSet();
                update = await PreparePublicImageUpdate(client, prepared.Target, initial, history);
                history.Phase = "Execute";
                await RequireWorkloadResources(client, update);
                history.Phase = "Submit";
                await SubmitWorkload(client, update);
                history.Phase = "Wait";
                history.WaitFinalizationGeneration = update.Generation;
                Assert.True((await WaitWorkload(client, update, "comparable-update-ready")).CurrentApplied);
                history.WaitFinalizationGeneration = null;
                Console.WriteLine($"Comparable pair mode={mode} finalization: {history.WaitFinalizationSummary}.");
                Assert.Equal(1, history.WaitClosureTransactions);
                Assert.Equal(4, history.SubmittedClosureSourceReads);
                Assert.Equal(0, history.ObsoleteReads);
                Assert.Equal(1, history.WaitFinalizationCount(UpdateCompletionStage.AppliedCas));
                history.MinimumGeneration = 0;
                await using var verify = await contexts.CreateDbContextAsync();
                Assert.Equal(associations.Select(row => row.Id), await verify.CurrentResourceManagement.AsNoTracking().Where(row => row.Deployment == deployment).OrderBy(row => row.Resource).Select(row => row.Id).ToArrayAsync());
                Assert.Equal(attempts, await verify.DurableOperationAttempts.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation == baseline).OrderBy(row => row.OperationId).Select(row => row.AttemptId).ToArrayAsync());
                var currentOutputs = await verify.OperationOutputs.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation == baseline)
                    .OrderBy(row => row.OperationId).ThenBy(row => row.Key).Select(row => new { row.OperationId, row.Contract, row.Key, row.Payload }).ToArrayAsync();
                Assert.True(savedOutputs.SequenceEqual(currentOutputs));
                Assert.Equal(permissions, await verify.RuntimeConfigurationPermissions.AsNoTracking().Select(row => row.Id).ToArrayAsync());
                var applied = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Generation == update.Generation);
                Assert.Empty(DurableOperationGraphCodec.Decode(applied.GraphJson).Nodes);
                await using (var snapshot = await verify.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
                {
                    var current = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Generation == update.Generation);
                    Task Inspect() => DurableAggregateCompletion.RequireConfigurationEvidenceAsync(verify, current,
                        services.GetServices<IExternalOperationOutputContract>(), services.GetServices<IProviderConfigurationCodec>(),
                        services.GetRequiredService<DurableActionAdmission>(), default, completedRead: true);
                    await Inspect();
                    current.AcceptedAt = current.AcceptedAt.AddSeconds(1);
                    await Assert.ThrowsAsync<InvalidDataException>(Inspect);
                }
                Assert.Equal(identity, await PairPhysicalIdentity(connection.DatabaseName, connection.UserName));
                Assert.Equal(await WorkloadUid(verify, initial, fixture.Create.Contract.OutputContract), await WorkloadUid(verify, update, fixture.Update.Contract.OutputContract));
                Assert.Equal(1, fixture.CreateWrites());
                Assert.Equal(1, fixture.UpdateWrites());
            }, configure: Compose, updateDiagnostic: history.ObserveCompletion);
            history.ResetInitialExpiryObservation();
            await ThroughPublicWorkloadHost(prepared.Connection, fixture, async (client, services) =>
            {
                await history.WaitForInitialEmptyExpiryAsync();
                await using (var catalog = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
                {
                    var plans = await catalog.DeploymentGenerations.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation < update.Generation).Select(row => row.PlanId).ToArrayAsync();
                    var stages = await catalog.GenerationStageCheckpoints.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation < update.Generation).Select(row => row.Id).ToArrayAsync();
                    history.SupersededIds = plans.Concat(stages).ToHashSet();
                }
                history.Phase = "WaitReplay";
                history.MinimumGeneration = update.Generation;
                Assert.True((await WaitWorkload(client, update, "comparable-completed-replay")).CurrentApplied);
                history.MinimumGeneration = 0;
                Assert.Equal(1, fixture.UpdateWrites());
            }, configure: Compose);
            Assert.True(history.CompleteRpcCoverage);
            Assert.True(history.CommandsFor("WaitReplay") > 0);
            Console.WriteLine($"Comparable pair mode={mode} commands={history.Totals}; pairObservations={observations.Totals}; historical={history.Count}; outside={history.Outside}.");
            Console.WriteLine($"Comparable pair mode={mode} rows={history.RowSummary}; immutableResourceLockQueries={history.ImmutableResourceLockQueries}.");
            immutableLocks += history.ImmutableResourceLockQueries;
            Assert.True(history.Count == 0, $"Historical pair commands for {mode}: {history.Summary}.");
            Assert.True(history.Outside == 0, $"Outside pair commands for {mode}: {history.OutsideSummary}.");
            Assert.Equal(0, observations.Count("WaitReplay"));
            if (mode == ResourceAcquisitionMode.Provision)
            {
                Assert.Equal(0, observations.Total);
                // The exact matched predecessor executes 588 catalog commands.
                // Returning the already validated reuse results removes at least one read per association.
                Assert.True(history.CommandsFor("Execute") <= 586,
                    $"Ordinary Resource proof should not be reconstructed after validation: {history.CommandsFor("Execute")} commands.");
            }
            else
            {
                Assert.Equal(1, observations.Count("Execute"));
                Assert.Equal(1, observations.Count("Submit"));
                Assert.Equal(2, observations.Count("Wait")); // Readiness and the final Applied decision.
            }
        }
        Assert.Equal(0, immutableLocks);
    }

    private async Task<(uint Database, uint Login)> PairPhysicalIdentity(string database, string login)
    {
        await using var connection = new Npgsql.NpgsqlConnection(Control());
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT d.oid, r.oid FROM pg_catalog.pg_database d CROSS JOIN pg_catalog.pg_roles r WHERE d.datname = $1 AND r.rolname = $2", connection);
        command.Parameters.AddWithValue(database);
        command.Parameters.AddWithValue(login);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetFieldValue<uint>(0), reader.GetFieldValue<uint>(1));
    }

    private sealed class PairObservationCounts(DurableDeploymentPlanningTests.SupersededGenerationReads history) : IPostgreSqlExistingPairFaultHooks
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> counts = new(StringComparer.Ordinal);
        public int Count(string phase) => counts.GetValueOrDefault(phase);
        public int Total => counts.Values.Sum();
        public string Totals => string.Join(", ", counts.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={pair.Value}"));
        public ValueTask AfterVerificationAsync(CancellationToken token) => Observe(token);
        public ValueTask AfterReuseVerificationAsync(CancellationToken token) => Observe(token);
        private ValueTask Observe(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (history.MinimumGeneration > 1) counts.AddOrUpdate(history.Phase, 1, (_, value) => value + 1);
            return ValueTask.CompletedTask;
        }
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
        Action<IServiceCollection>? configure = null, Action<InternalActionFault>? fault = null,
        Action<UpdateCompletionDiagnostic>? updateDiagnostic = null,
        bool withdrawal = false, Action<ConfigurationDelivery.ConfigurationDeliveryClient>? releaseDelivery = null)
    {
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + connection,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], registrations =>
        {
            if (fixture is not null) registrations.AddSingleton<InternalDurableActions>(p => new(
                p.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), [fixture.Create, fixture.Identity, fixture.Update],
                p.GetServices<IProviderConfigurationCodec>(), p.GetServices<IExternalOperationOutputContract>(),
                p.GetRequiredService<DurableActionAdmission>(), p.GetRequiredService<DurableOperationSerialization>(), p.GetRequiredService<TimeProvider>(),
                fault: fault, configurationPreparation: p.GetRequiredService<InternalWorkloadConfiguration>(),
                updateDiagnostic: updateDiagnostic, reuseVerifiers: p.GetServices<IDurableResourceReuseVerifier>(),
                deletionRegistrations: withdrawal ? p.GetServices<IInternalDeletionHandler>() : []));
            configure?.Invoke(registrations);
        });
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        releaseDelivery?.Invoke(new(channel));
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
        JsonObject envelope, GenerationRequest source, DurableDeploymentPlanningTests.SupersededGenerationReads? history = null)
    {
        envelope["applicationVersion"] = "stock-imported-workload-image-update";
        envelope["manifest"]!["spec"]!["components"]!["worker"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:v2";
        var imported = await client.ImportAsync(new() { OriginalEnvelope = Google.Protobuf.ByteString.CopyFromUtf8(envelope.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        if (history is not null) history.MinimumGeneration = source.Generation;
        var accepted = await CheckAndCommitWorkload(client, new()
        {
            EnvironmentId = "pilot",
            Reference = imported.Created.Revision.Reference,
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = source.Generation
        }, history);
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
        PreparePublicFirstWorkload(Pair? pair, bool checkInheritedGroup = false, ResourceAcquisitionMode acquisitionMode = ResourceAcquisitionMode.Reference,
            WorkloadPlanAbsenceFixture? releaseBackend = null)
    {
        var (catalog, environment, seedRevision) = await PrepareCatalog(PostgreSqlTransportMode.Disable, null, null);
        await using var local = releaseBackend is null ? new WorkloadPlanAbsenceFixture() : null;
        if (local is not null) await local.StartAsync();
        var planning = releaseBackend ?? local!;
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
        var reference = new RevisionReference
        {
            ApplicationRecordId = seedRevision.ApplicationRecordId.ToString(),
            RevisionNumber = seedRevision.RevisionNumber.Value
        };
        var intake = acquisitionMode == ResourceAcquisitionMode.Provision
            ? new CreatePlanRequest { EnvironmentId = "pilot", Reference = reference, Precondition = PlanningPrecondition.ExpectedAbsence }
            : DirectImportPlan(reference, pair ?? throw new InvalidOperationException("Existing pair required."));
        if (acquisitionMode == ResourceAcquisitionMode.Adopt)
        {
            intake.Acquisitions.AdoptGroups.Add(intake.Acquisitions.ReferenceGroups.Single());
            intake.Acquisitions.ReferenceGroups.Clear();
        }
        var imported = await CheckAndCommitWorkload(client, intake, planned: acquisitionMode == ResourceAcquisitionMode.Provision ? plan =>
        {
            TrackProvisionedPair(plan.Plan.Operations.Single(operation => operation.OperationId == "db-create").TargetName,
                plan.Plan.Operations.Single(operation => operation.OperationId == "app-login-create").TargetName);
        } : null);
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(Generation(imported))).Status);
        var contexts = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using (var read = await contexts.CreateDbContextAsync())
        {
            Assert.Equal(imported.Generation, (await read.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Equal(acquisitionMode == ResourceAcquisitionMode.Provision ? 0 : 1, await read.ResourceObservationReceipts.CountAsync());
        }
        var target = WorkloadDeclaration(application);
        target["applicationVersion"] = "stock-first-configured-after-applied-import";
        var revision = await client.ImportAsync(new() { OriginalEnvelope = Google.Protobuf.ByteString.CopyFromUtf8(target.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, revision.OutcomeCase);
        if (checkInheritedGroup)
        {
            var replacement = DirectImportPlan(revision.Created.Revision.Reference, pair!);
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

    private static async Task<DurableCommitSummary> CheckAndCommitWorkload(ManifestOperator.ManifestOperatorClient client, CreatePlanRequest request,
        DurableDeploymentPlanningTests.SupersededGenerationReads? history = null, Action<PlanningReply>? planned = null)
    {
        if (history is not null) history.Phase = "Plan";
        PlanningReply plan;
        try { plan = await client.CreatePlanAsync(request); }
        finally { request.Acquisitions?.ProtectedInputs.Clear(); }
        Assert.Equal(PlanningStatus.Planned, plan.Status);
        planned?.Invoke(plan);
        var key = new PlanRequest { PlanId = plan.Plan.PlanId };
        if (history is not null) history.Phase = "Check";
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(key)).Status);
        if (history is not null) history.Phase = "Commit";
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
