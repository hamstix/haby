using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    private enum AccountScenario { ReferenceAndProvision, PlanControls, AdoptAndProvision }

    [Fact]
    public Task Public_same_Provider_supports_explicit_existing_access_and_default_provisioned_account() => PublicMixedAccounts(AccountScenario.ReferenceAndProvision);

    [Fact]
    public Task Public_acquisition_modes_refuse_legacy_wire_and_missing_parity_before_defaulting_provision() => PublicMixedAccounts(AccountScenario.PlanControls);

    [Fact]
    public Task Public_same_Provider_adopts_managed_pair_and_provisions_independent_pair() => PublicMixedAccounts(AccountScenario.AdoptAndProvision);

    private async Task ArrangeManagedPairParity(Pair pair)
    {
        // Test-owned existing installation, configured once to the stock Provision policy.
        var target = new NpgsqlConnectionStringBuilder(Control()) { Database = pair.Database }.ConnectionString;
        await Sql(target, $"""
            ALTER SCHEMA public OWNER TO pg_database_owner;
            REVOKE ALL PRIVILEGES ON SCHEMA public FROM PUBLIC;
            REVOKE ALL PRIVILEGES ON DATABASE "{pair.Database}" FROM PUBLIC;
            ALTER ROLE "{pair.Login}" IN DATABASE "{pair.Database}" SET search_path TO public;
            ALTER DEFAULT PRIVILEGES FOR ROLE "{pair.Login}" REVOKE EXECUTE ON ROUTINES FROM PUBLIC;
            ALTER DEFAULT PRIVILEGES FOR ROLE "{pair.Login}" REVOKE USAGE ON TYPES FROM PUBLIC;
            """);
    }

    private async Task PublicMixedAccounts(AccountScenario scenario)
    {
        var adopt = scenario == AccountScenario.AdoptAndProvision;
        var pair = await ExistingPair();
        if (scenario == AccountScenario.AdoptAndProvision) await ArrangeManagedPairParity(pair);
        await using var guard = await PasswordGuard(pair);
        var before = await Snapshot(pair);
        var catalogName = "account_modes_" + Guid.NewGuid().ToString("N");
        databases.Add(catalogName);
        await Sql(Control(), $"CREATE DATABASE \"{catalogName}\"");
        var catalog = new NpgsqlConnectionStringBuilder(Control()) { Database = catalogName }.ConnectionString;
        await using (var services = Services(catalog))
        {
            await services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
            await SeedPublicImportProvider(services, PostgreSqlTransportMode.Disable);
        }
        AdoptReservationProbe? reservationProbe = null;
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + catalog, "--Haby:Tls:Enabled=false", "--Haby:Port=0"], services =>
        {
            if (scenario != AccountScenario.AdoptAndProvision) return;
            services.AddSingleton<PostgreSqlResourceObservationAcceptance>();
            services.AddSingleton<IResourceObservationAcceptance>(provider => reservationProbe = new(
                provider.GetRequiredService<PostgreSqlResourceObservationAcceptance>(),
                provider.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>()));
        });
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        var declaration = Declaration("mixed-account-" + Guid.NewGuid().ToString("N")[..12]);
        var resources = declaration["manifest"]!["spec"]!["resources"]!;
        resources["new-db"] = resources["db"]!.DeepClone();
        resources["new-db"]!["properties"]!["name"] = "newdb";
        resources["new-login"] = resources["app-login"]!.DeepClone();
        resources["new-login"]!["properties"]!["databaseRef"] = "new-db";
        var bindings = declaration["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!;
        bindings["new-use"] = bindings["use"]!.DeepClone();
        bindings["new-use"]!["target"]!["resourceRef"] = "new-login";
        bindings["new-use"]!["documentProjections"]![0]!["path"] = "/NewConnection";
        var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFrom(PostgreSqlPairPlanningTests.Bytes(declaration)) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        var request = DirectImportPlan(imported.Created.Revision.Reference, pair);
        if (adopt)
        {
            var existing = request.Acquisitions.ReferenceGroups[0];
            request.Acquisitions.ReferenceGroups.RemoveAt(0);
            request.Acquisitions.AdoptGroups.Add(existing);
        }
        await using var db = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        if (scenario == AccountScenario.PlanControls)
        {
            var legacy = request.Clone();
            legacy.Acquisitions = LegacyCredentiallessAcquisitions(request.Acquisitions.ReferenceGroups[0].Input);
            await RequireRefusal(legacy, PlanningStatus.InvalidRequest);

            var withoutParity = request.Clone();
            withoutParity.Acquisitions.AdoptGroups.Add(withoutParity.Acquisitions.ReferenceGroups[0]);
            withoutParity.Acquisitions.ReferenceGroups.Clear();
            await RequireRefusal(withoutParity, PlanningStatus.PlanInputUnavailable);

            var partial = request.Clone();
            partial.Acquisitions.ReferenceGroups.Clear();
            partial.Acquisitions.ProtectedInputs.Clear();
            partial.Acquisitions.Provisions.Add("new-db");
            var positive = await client.CreatePlanAsync(partial);
            Assert.Equal(PlanningStatus.Planned, positive.Status);
            Assert.Equal(10, positive.Plan.Operations.Count);
            Assert.All(positive.Plan.Operations, operation => Assert.Contains(operation.ResourceId, new[] { "db", "app-login", "new-db", "new-login" }));
            Assert.Empty(await db.ApplicationDeployments.AsNoTracking().ToArrayAsync());
            Assert.Equal(before, await Snapshot(pair));
            Assert.True(await PasswordUnchanged(guard, pair));
            request.Acquisitions.ProtectedInputs.Clear();
            return;

            async Task RequireRefusal(CreatePlanRequest candidate, PlanningStatus status)
            {
                var refused = await client.CreatePlanAsync(candidate);
                candidate.Acquisitions.ProtectedInputs.Clear();
                Assert.Equal(status, refused.Status);
                Assert.Null(refused.Plan);
                Assert.Empty(await db.DurablePlans.AsNoTracking().ToArrayAsync());
                Assert.Empty(await db.ApplicationDeployments.AsNoTracking().ToArrayAsync());
                Assert.Equal(before, await Snapshot(pair));
                Assert.True(await PasswordUnchanged(guard, pair));
            }
        }
        // Omitted mode must mean Provision, never implicit Reference or Adopt.
        var planned = await client.CreatePlanAsync(request);
        if (scenario == AccountScenario.ReferenceAndProvision)
        {
            var explicitRequest = request.Clone();
            explicitRequest.Acquisitions.Provisions.Add(new[] { "new-db", "new-login" });
            var explicitPlan = await client.CreatePlanAsync(explicitRequest);
            Assert.Equal(PlanningStatus.Planned, explicitPlan.Status);
            Assert.Equal(planned.Plan.Operations, explicitPlan.Plan.Operations);
            Assert.Equal(planned.Plan.ProviderInputs, explicitPlan.Plan.ProviderInputs);
            explicitRequest.Acquisitions.ProtectedInputs.Clear();
        }
        request.Acquisitions.ProtectedInputs.Clear();
        Assert.Equal(before, await Snapshot(pair));
        Assert.Empty(await db.ApplicationDeployments.AsNoTracking().ToArrayAsync());
        Assert.Equal(PlanningStatus.Planned, planned.Status);
        Assert.NotNull(planned.Plan);
        Assert.Equal(7, planned.Plan.Operations.Count);
        var newDatabase = planned.Plan.Operations.Single(operation => operation.OperationId == "new-db-create").TargetName;
        var newLogin = planned.Plan.Operations.Single(operation => operation.OperationId == "new-login-create").TargetName;
        Assert.False(string.IsNullOrEmpty(newDatabase));
        Assert.False(string.IsNullOrEmpty(newLogin));
        Assert.NotEqual(pair.Database, newDatabase);
        Assert.NotEqual(pair.Login, newLogin);
        TrackProvisionedPair(newDatabase, newLogin);
        var accepted = await client.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, accepted.Status);
        var generation = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
        var result = await client.ExecuteGenerationAsync(generation);
        Assert.Equal(GenerationExecutionStatus.Succeeded, result.Status);
        Assert.Equal(generation.Generation, result.Progress.AppliedGeneration);
        if (adopt) Assert.Equal(4, reservationProbe!.Refusals);
        var replay = await client.ExecuteGenerationAsync(generation);
        Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, replay.Status);
        Assert.Equal(result.ExecutionId, replay.ExecutionId);
        Assert.Equal(before, await Snapshot(pair));
        Assert.True(await PasswordUnchanged(guard, pair));
        var acquisitionRows = await db.ResourceManagement.AsNoTracking().OrderBy(row => row.Resource).ToArrayAsync();
        Assert.Equal(4, acquisitionRows.Length);
        Assert.All(acquisitionRows.Where(row => row.Resource is "db" or "app-login"), row =>
        {
            Assert.Equal(adopt ? Haby.Application.ResourceOrigin.Adopted : Haby.Application.ResourceOrigin.Referenced, row.Origin);
            Assert.Equal(adopt ? Haby.Application.ResourceLifecycleAuthority.Provisioned : Haby.Application.ResourceLifecycleAuthority.ConsumptionOnly, row.Authority);
        });
        async Task<DeliverConfigurationReply> DeliverDocument(long selectedGeneration)
        {
            var selection = new ConfigurationDocumentRequest
            {
                Environment = "pilot",
                ApplicationId = declaration["manifest"]!["metadata"]!["id"]!.GetValue<string>(),
                ComponentId = "worker",
                DocumentId = "settings",
                Generation = selectedGeneration
            };
            var document = await client.MaterializeConfigurationAsync(selection);
            Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, document.Status);
            var access = await client.CreateConfigurationAccessAsync(new() { Selector = selection });
            Assert.Equal(ConfigurationAccessStatus.Created, access.Status);
            return await new ConfigurationDelivery.ConfigurationDeliveryClient(channel).DeliverAsync(new() { RevisionId = document.Artifact.RevisionId },
                new Metadata { { "authorization", "Bearer " + access.Credential } });
        }
        var response = await DeliverDocument(generation.Generation);
        using var delivered = JsonDocument.Parse(response.Json.Memory);
        var originalConnection = new NpgsqlConnectionStringBuilder(delivered.RootElement.GetProperty("Connection"u8).GetString()) { Pooling = false };
        var provisionedConnection = new NpgsqlConnectionStringBuilder(delivered.RootElement.GetProperty("NewConnection"u8).GetString()) { Pooling = false };
        try
        {
            Assert.Equal(pair.Database, originalConnection.Database);
            Assert.Equal(pair.Login, originalConnection.Username);
            Assert.True(originalConnection.Password == pair.Password);
            Assert.Equal(newDatabase, provisionedConnection.Database);
            Assert.Equal(newLogin, provisionedConnection.Username);
            Assert.False(provisionedConnection.Password == originalConnection.Password);
            await using var oldDb = new NpgsqlConnection(originalConnection.ConnectionString);
            await oldDb.OpenAsync();
            await using var read = new NpgsqlCommand("SELECT value FROM public.fixture_data WHERE id = 1", oldDb);
            Assert.Equal("retained", await read.ExecuteScalarAsync());
            await using var newDb = new NpgsqlConnection(provisionedConnection.ConnectionString);
            await newDb.OpenAsync();
            await using var identity = new NpgsqlCommand("SELECT current_database() || ':' || current_user", newDb);
            Assert.Equal(newDatabase + ":" + newLogin, await identity.ExecuteScalarAsync());
            if (adopt)
            {
                // The exact managed acquisition retains the same lifecycle as Provision.
                // Remove the complete original pair, then restore its immutable membership.
                var originalOwnerIds = acquisitionRows.OrderBy(row => row.Resource).Select(row => row.Id).ToArray();
                var originalAttempts = await db.DurableOperationAttempts.AsNoTracking().OrderBy(row => row.AttemptId)
                    .Select(row => row.AttemptId).ToArrayAsync();
                var originalReceipt = await db.ResourceObservationReceipts.AsNoTracking().Select(row => row.Id).SingleAsync();
                var originalCredential = await db.ProtectedCredentialOwners.AsNoTracking().Select(row => row.Stage).SingleAsync();
                await using var physicalIdentity = new NpgsqlCommand("SELECT d.oid::text || ':' || r.oid::text FROM pg_database d JOIN pg_roles r ON d.datdba=r.oid WHERE d.datname=current_database() AND r.rolname=current_user", newDb);
                var newPairIdentity = await physicalIdentity.ExecuteScalarAsync();
                Assert.NotNull(newPairIdentity);
                var removed = declaration.DeepClone();
                removed["applicationVersion"] = "2";
                var retainedSpec = removed["manifest"]!["spec"]!;
                Assert.True(retainedSpec["resources"]!.AsObject().Remove("db"));
                Assert.True(retainedSpec["resources"]!.AsObject().Remove("app-login"));
                Assert.True(retainedSpec["components"]!["worker"]!["bindings"]!.AsObject().Remove("use"));
                var retained = await ApplyMembership(removed, 2, ["app-login", "db"], ["new-db", "new-login"], []);
                using (var json = JsonDocument.Parse((await DeliverDocument(retained.Generation)).Json.Memory))
                {
                    Assert.False(json.RootElement.TryGetProperty("Connection"u8, out _));
                    CheckConnection(json.RootElement.GetProperty("NewConnection"u8).GetString()!, provisionedConnection);
                }
                var restored = declaration.DeepClone();
                restored["applicationVersion"] = "3";
                var reintroduced = await ApplyMembership(restored, 3, [], ["app-login", "db", "new-db", "new-login"], ["app-login", "db"]);
                using (var json = JsonDocument.Parse((await DeliverDocument(reintroduced.Generation)).Json.Memory))
                {
                    CheckConnection(json.RootElement.GetProperty("Connection"u8).GetString()!, originalConnection);
                    CheckConnection(json.RootElement.GetProperty("NewConnection"u8).GetString()!, provisionedConnection);
                }
                Assert.Equal(newPairIdentity, await physicalIdentity.ExecuteScalarAsync());
                Assert.Equal("retained", await read.ExecuteScalarAsync());
                Assert.Equal(originalOwnerIds, await db.CurrentResourceManagement.AsNoTracking().OrderBy(row => row.Resource).Select(row => row.Id).ToArrayAsync());
                Assert.Equal(originalAttempts, await db.DurableOperationAttempts.AsNoTracking().OrderBy(row => row.AttemptId).Select(row => row.AttemptId).ToArrayAsync());
                Assert.Equal(originalReceipt, await db.ResourceObservationReceipts.AsNoTracking().Select(row => row.Id).SingleAsync());
                Assert.Equal(originalCredential, await db.ProtectedCredentialOwners.AsNoTracking().Select(row => row.Stage).SingleAsync());
                Assert.Equal(before, await Snapshot(pair));
                Assert.True(await PasswordUnchanged(guard, pair));
                Assert.Equal(4, reservationProbe!.Refusals);

                async Task<DurableCommitSummary> ApplyMembership(JsonNode envelope, long next, string[] retained, string[] reused, string[] reintroduced)
                {
                    var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFrom(PostgreSqlPairPlanningTests.Bytes(envelope.AsObject())) });
                    Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
                    var proposal = await client.CreatePlanAsync(new()
                    {
                        EnvironmentId = "pilot",
                        Reference = imported.Created.Revision.Reference,
                        Precondition = PlanningPrecondition.ExpectedGeneration,
                        ExpectedGeneration = next - 1
                    });
                    Assert.Equal(PlanningStatus.Planned, proposal.Status);
                    Assert.Empty(proposal.Plan.Operations);
                    Assert.Equal(retained, proposal.Plan.RetainedResources.Select(row => row.ResourceId).Order(StringComparer.Ordinal));
                    Assert.Equal(reused, proposal.Plan.ReusedResources.Select(row => row.ResourceId).Order(StringComparer.Ordinal));
                    Assert.Equal(reintroduced, proposal.Plan.ReusedResources.Where(row => row.Reintroduced).Select(row => row.ResourceId).Order(StringComparer.Ordinal));
                    Assert.All(proposal.Plan.ReusedResources.Concat(proposal.Plan.RetainedResources), row => Assert.Equal(1, row.SourceGeneration));
                    var update = await client.CommitPlanAsync(new() { PlanId = proposal.Plan.PlanId });
                    Assert.Equal(CommitStatus.Committed, update.Status);
                    Assert.Equal(generation.DeploymentId, update.Commit.DeploymentId);
                    Assert.Equal(next, update.Commit.Generation);
                    Assert.Equal(update.Commit, (await client.CommitPlanAsync(new() { PlanId = proposal.Plan.PlanId })).Commit);
                    var request = new GenerationRequest { DeploymentId = update.Commit.DeploymentId, Generation = next };
                    var applied = await client.ExecuteGenerationAsync(request);
                    Assert.Equal(GenerationExecutionStatus.Succeeded, applied.Status);
                    Assert.Equal(next, applied.Progress.AppliedGeneration);
                    Assert.Equal(applied.ExecutionId, (await client.ExecuteGenerationAsync(request)).ExecutionId);
                    Assert.Equal(next, (await db.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                    return update.Commit;
                }
                static void CheckConnection(string value, NpgsqlConnectionStringBuilder expected)
                {
                    var actual = new NpgsqlConnectionStringBuilder(value);
                    try
                    {
                        Assert.Equal(expected.Database, actual.Database);
                        Assert.Equal(expected.Username, actual.Username);
                        Assert.True(expected.Password == actual.Password, "Retained credential changed.");
                    }
                    finally { actual.Password = null; }
                }
            }
        }
        finally { originalConnection.Password = null; provisionedConnection.Password = null; }
    }

    // Use the real stock read-only observation and exact marked group. Submit malformed
    // claim sets to the existing catalog boundary before its genuine acceptance.
    private sealed class AdoptReservationProbe(PostgreSqlResourceObservationAcceptance inner,
        IDbContextFactory<ManifestCatalogDbContext> contexts) : IResourceObservationAcceptance
    {
        public int Refusals { get; private set; }
        public ValueTask<ResourceObservationReceipt?> FindAsync(DurableOperationKey operation, CancellationToken token) =>
            inner.FindAsync(operation, token);

        public async ValueTask<ResourceObservationAcceptanceResult> CompleteAsync(ResourceObservationAcceptance request,
            DateTimeOffset at, CancellationToken token)
        {
            Assert.Equal(4, request.Reservations.Count);
            foreach (var claim in request.Reservations)
            {
                var malformed = request with { Reservations = request.Reservations.Where(value => value != claim).ToArray() };
                Assert.Equal(ResourceObservationAcceptanceStatus.InputUnavailable, (await inner.CompleteAsync(malformed, at, token)).Status);
                await using var read = await contexts.CreateDbContextAsync(token);
                var deployment = Guid.Parse(request.Operations[0].Key.DeploymentId.ToString());
                var generation = request.Operations[0].Key.Generation.Value;
                var operations = request.Operations.Select(operation => operation.Key.OperationId.Value).ToArray();
                Assert.False(await read.OperationOutputs.AsNoTracking().AnyAsync(row => row.DeploymentId == deployment &&
                    row.Generation == generation && operations.Contains(row.OperationId), token));
                Assert.False(await read.ResourceObservationReceipts.AsNoTracking().AnyAsync(row => row.Deployment == deployment && row.Generation == generation, token));
                Assert.False(await read.ProtectedApplicationCredentials.AsNoTracking().AnyAsync(row => row.ConfirmedReceipt != null, token));
                Refusals++;
            }
            return await inner.CompleteAsync(request, at, token);
        }
    }

    private static DirectPlanAcquisitions LegacyCredentiallessAcquisitions(AcquisitionPayload input)
    {
        // Pre-cutover field numbers. Keep the fixture independent of removed generated types.
        using var group = new MemoryStream();
        using (var wire = new CodedOutputStream(group, leaveOpen: true))
        {
            wire.WriteTag(1, WireFormat.WireType.LengthDelimited);
            wire.WriteString("db");
            wire.WriteTag(1, WireFormat.WireType.LengthDelimited);
            wire.WriteString("app-login");
            wire.WriteTag(2, WireFormat.WireType.LengthDelimited);
            wire.WriteMessage(input);
            wire.WriteTag(4, WireFormat.WireType.Varint);
            wire.WriteBool(true);
        }
        using var acquisitions = new MemoryStream();
        using (var wire = new CodedOutputStream(acquisitions, leaveOpen: true))
        {
            wire.WriteTag(3, WireFormat.WireType.LengthDelimited);
            wire.WriteBytes(ByteString.CopyFrom(group.ToArray()));
        }
        return DirectPlanAcquisitions.Parser.ParseFrom(acquisitions.ToArray());
    }
}
