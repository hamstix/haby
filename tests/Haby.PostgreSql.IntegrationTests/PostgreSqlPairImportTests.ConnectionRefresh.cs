using System.Data.Common;
using System.Net;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Configuration.Contracts;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    private static string EquivalentRefreshEndpoint(string host)
    {
        if (!IPAddress.TryParse(host, out var address))
        {
            // DNS names are case-insensitive, including through the driver and TLS hostname check.
            var upper = host.ToUpperInvariant();
            var alias = upper == host ? host.ToLowerInvariant() : upper;
            Assert.NotEqual(host, alias);
            return alias;
        }

        var canonical = address.ToString();
        if (host != canonical) return canonical;
        var bytes = address.GetAddressBytes();
        // Both forms are parsed by the driver as the same address independently of venue IP or DNS.
        var endpoint = bytes.Length == 4
            ? $"{bytes[0]}.{bytes[1]}.{(bytes[2] << 8) | bytes[3]}"
            : address.ScopeId == 0 ? $"[{canonical}]" : string.Join(":", Enumerable.Range(0, 8)
                .Select(index => $"{bytes[2 * index]:x2}{bytes[2 * index + 1]:x2}")) + $"%{address.ScopeId}";
        Assert.NotEqual(host, endpoint);
        Assert.Equal(address, IPAddress.Parse(endpoint));
        return endpoint;
    }

    [Fact]
    public async Task Management_revision_refreshes_an_Applied_pair_without_reacquisition_or_delivery_change()
    {
        var pair = await ExistingPair();
        await using var passwordGuard = await PasswordGuard(pair);
        var originalState = await Snapshot(pair);
        var name = "refresh_catalog_" + Guid.NewGuid().ToString("N");
        databases.Add(name);
        await Sql(Control(), $"CREATE DATABASE \"{name}\"");
        var admin = new NpgsqlConnectionStringBuilder(Control());
        var catalog = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = name }.ConnectionString;
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + catalog,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await host.Services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        Assert.Equal(EnvironmentStatus.Created, (await client.CreateEnvironmentAsync(new() { Name = "pilot" })).Status);
        await ApplyRefreshProviderRevisionAsync(client, admin, 1, "initial-admin");
        await SelectRefreshProviderRevisionAsync(client, "postgresql.primary", 0, 1);

        const string application = "refresh-importer";
        var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(Declaration(application).ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        var acquire = DirectImportPlan(imported.Created.Revision.Reference, pair);
        PlanningReply first;
        try { first = await client.CreatePlanAsync(acquire); }
        finally { acquire.Acquisitions.ProtectedInputs.Clear(); }
        Assert.Equal(PlanningStatus.Planned, first.Status);
        var committed = await client.CommitPlanAsync(new() { PlanId = first.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, committed.Status);
        var initial = new GenerationRequest { DeploymentId = committed.Commit.DeploymentId, Generation = committed.Commit.Generation };
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(initial)).Status);
        var owner = Guid.Parse(initial.DeploymentId);
        var document = new ConfigurationDocumentRequest
        {
            Environment = "pilot", ApplicationId = application, ComponentId = "worker",
            DocumentId = "settings", Generation = initial.Generation
        };
        var materialized = await client.MaterializeConfigurationAsync(document);
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, materialized.Status);
        var grant = await client.CreateConfigurationAccessAsync(new() { Selector = document });
        Assert.Equal(ConfigurationAccessStatus.Created, grant.Status);
        var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
        var headers = new Metadata { { "authorization", "Bearer " + grant.Credential } };
        var boundDocument = new DeliverConfigurationRequest { RevisionId = materialized.Artifact.RevisionId };
        var before = await delivery.DeliverAsync(boundDocument, headers);

        var contexts = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        Guid[] originalManagement;
        Guid[] originalAttempts;
        await using (var read = await contexts.CreateDbContextAsync())
        {
            var applied = await read.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == owner);
            Assert.Equal(initial.Generation, applied.AppliedGeneration);
            originalManagement = await read.CurrentResourceManagement.AsNoTracking()
                .Where(row => row.Deployment == owner && row.SourceGeneration == initial.Generation)
                .OrderBy(row => row.Id).Select(row => row.Id).ToArrayAsync();
            originalAttempts = await read.DurableOperationAttempts.AsNoTracking().Where(row => row.DeploymentId == owner)
                .OrderBy(row => row.AttemptId).Select(row => row.AttemptId).ToArrayAsync();
            Assert.Equal(2, originalManagement.Length);
            Assert.Equal(2, originalAttempts.Length);
        }

        await ApplyRefreshProviderRevisionAsync(client, admin, 2, "replacement-admin");
        await SelectRefreshProviderRevisionAsync(client, "postgresql.primary", 1, 2);
        var reconfigure = new CreatePlanRequest { EnvironmentId = "pilot", InstalledApplicationId = application };
        var managementPreview = await client.PreviewReconfigureAsync(new() { Environment = "pilot", Provider = "postgresql.primary" });
        Assert.Equal(ReconfigureImpactStatus.Found, managementPreview.Status);
        var managementImpact = Assert.Single(managementPreview.Applications);
        Assert.Equal(application, managementImpact.ApplicationId);
        Assert.Equal(ReconfigureImpactAction.Refresh, managementImpact.Action);
        Assert.Contains("provider-management-only", managementImpact.Reasons);
        Assert.All(managementImpact.Components, component => Assert.Empty(component.Documents));
        var refresh = await client.CreatePlanAsync(reconfigure);

        var stillDelivered = await delivery.DeliverAsync(boundDocument, headers);
        Assert.True(before.Json.Equals(stillDelivered.Json), "Management access changed the existing authorized document.");
        Assert.True(originalState == await Snapshot(pair), "Management refresh changed the imported external pair.");
        Assert.Equal(PlanningStatus.Planned, refresh.Status);
        var plan = new PlanRequest { PlanId = refresh.Plan.PlanId };
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(plan)).Status);
        await SelectRefreshProviderRevisionAsync(client, "postgresql.primary", 2, 1);
        Assert.Equal(PlanningStatus.PlanStale, (await client.CheckPlanAsync(plan)).Status);
        Assert.Equal(CommitStatus.PlanStale, (await client.CommitPlanAsync(plan)).Status);
        await SelectRefreshProviderRevisionAsync(client, "postgresql.primary", 1, 2);
        refresh = await client.CreatePlanAsync(reconfigure);
        Assert.Equal(PlanningStatus.Planned, refresh.Status);
        var refreshed = await client.CommitPlanAsync(new() { PlanId = refresh.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, refreshed.Status);
        Assert.Equal(initial.DeploymentId, refreshed.Commit.DeploymentId);
        Assert.Equal(initial.Generation + 1, refreshed.Commit.Generation);
        var update = new GenerationRequest { DeploymentId = refreshed.Commit.DeploymentId, Generation = refreshed.Commit.Generation };
        await host.StopAsync();
        await using var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + catalog,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var restartedChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
        client = OperatorTestCredentials.Client(restartedChannel);
        delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(restartedChannel);
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(update)).Status);
        Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, (await client.ExecuteGenerationAsync(update)).Status);
        await using (var read = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            var applied = await read.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == owner);
            Assert.Equal(update.Generation, applied.AppliedGeneration);
            Assert.Equal(originalManagement, await read.CurrentResourceManagement.AsNoTracking()
                .Where(row => row.Deployment == owner && row.SourceGeneration == initial.Generation)
                .OrderBy(row => row.Id).Select(row => row.Id).ToArrayAsync());
            Assert.Equal(originalAttempts, await read.DurableOperationAttempts.AsNoTracking().Where(row => row.DeploymentId == owner)
                .OrderBy(row => row.AttemptId).Select(row => row.AttemptId).ToArrayAsync());
            var generation = await read.DeploymentGenerations.AsNoTracking()
                .SingleAsync(row => row.DeploymentId == owner && row.Generation == update.Generation);
            Assert.All(generation.Inputs().Providers.Entries.Values, provider => Assert.Equal(2L, provider.Configuration.Value));
        }
        document.Generation = update.Generation;
        var updatedDocument = await client.MaterializeConfigurationAsync(document);
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, updatedDocument.Status);
        var updatedGrant = await client.CreateConfigurationAccessAsync(new() { Selector = document });
        Assert.Equal(ConfigurationAccessStatus.Created, updatedGrant.Status);
        var updated = await delivery.DeliverAsync(new DeliverConfigurationRequest { RevisionId = updatedDocument.Artifact.RevisionId },
            new Metadata { { "authorization", "Bearer " + updatedGrant.Credential } });
        Assert.True(before.Json.Equals(updated.Json), "Management refresh changed the authorized application connection.");
        Assert.True(originalState == await Snapshot(pair), "The confirmed pair changed during the management refresh.");
        Assert.True(await PasswordUnchanged(passwordGuard, pair), "Management refresh changed the imported login password.");

        // The equivalent endpoint reaches the same server. Use a fixture-owned replacement with
        // the same name, login and clone data to prove identity mismatch rather than connection failure.
        var nextHost = EquivalentRefreshEndpoint(Assert.IsType<string>(admin.Host));
        await ApplyRefreshProviderRevisionAsync(client, admin, 3, "endpoint-admin", nextHost, 2);
        await SelectRefreshProviderRevisionAsync(client, "postgresql.primary", 2, 3);
        var retained = await ReplaceOwnedDatabaseIdentity(pair);
        var replacement = await Snapshot(pair);
        using (var originalJson = JsonDocument.Parse(originalState))
        using (var replacementJson = JsonDocument.Parse(replacement))
            Assert.NotEqual(originalJson.RootElement[0][0].GetString(), replacementJson.RootElement[0][0].GetString());
        var endpointPreview = await client.PreviewReconfigureAsync(new() { Environment = "pilot", Provider = "postgresql.primary" });
        Assert.Equal(ReconfigureImpactStatus.Found, endpointPreview.Status);
        var endpointImpact = Assert.Single(endpointPreview.Applications);
        Assert.Equal(ReconfigureImpactAction.Unknown, endpointImpact.Action);
        Assert.Contains("provider-connection-changed", endpointImpact.Reasons);
        Assert.Contains(endpointImpact.Components, component => component.Documents.Contains("settings"));
        var blocked = await client.CreatePlanAsync(reconfigure);
        Assert.Equal(PlanningStatus.PlanInputUnavailable, blocked.Status);
        Assert.Null(blocked.Plan);
        Assert.True(replacement == await Snapshot(pair) && originalState == await Snapshot(retained),
            "The refused refresh changed the replacement or original database.");
        await using (var read = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            var applied = await read.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == owner);
            Assert.Equal(update.Generation, applied.AppliedGeneration);
            Assert.Equal(update.Generation, applied.DesiredGeneration);
            Assert.Equal(originalAttempts, await read.DurableOperationAttempts.AsNoTracking().Where(row => row.DeploymentId == owner)
                .OrderBy(row => row.AttemptId).Select(row => row.AttemptId).ToArrayAsync());
        }

        var displaced = pair.Database + "_displaced";
        await Sql(Control(), $"ALTER DATABASE \"{pair.Database}\" RENAME TO \"{displaced}\"");
        databases.Add(displaced);
        await Sql(Control(), $"ALTER DATABASE \"{retained.Database}\" RENAME TO \"{pair.Database}\"");
        Assert.True(originalState == await Snapshot(pair), "The original physical database must be restored before refresh.");
        var endpointPlan = await client.CreatePlanAsync(reconfigure);
        Assert.Equal(PlanningStatus.Planned, endpointPlan.Status);
        var endpointCommit = await client.CommitPlanAsync(new() { PlanId = endpointPlan.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, endpointCommit.Status);
        Assert.Equal(initial.DeploymentId, endpointCommit.Commit.DeploymentId);
        Assert.Equal(update.Generation + 1, endpointCommit.Commit.Generation);
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new()
        {
            DeploymentId = endpointCommit.Commit.DeploymentId, Generation = endpointCommit.Commit.Generation
        })).Status);
        document.Generation = endpointCommit.Commit.Generation;
        var endpointDocument = await client.MaterializeConfigurationAsync(document);
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, endpointDocument.Status);
        var endpointAccess = await client.CreateConfigurationAccessAsync(new() { Selector = document });
        Assert.Equal(ConfigurationAccessStatus.Created, endpointAccess.Status);
        var endpointDelivery = await delivery.DeliverAsync(new DeliverConfigurationRequest { RevisionId = endpointDocument.Artifact.RevisionId },
            new Metadata { { "authorization", "Bearer " + endpointAccess.Credential } });
        using var rendered = JsonDocument.Parse(endpointDelivery.Json.Memory);
        var connection = new NpgsqlConnectionStringBuilder(rendered.RootElement.GetProperty("Connection"u8).GetString()) { Pooling = false };
        Assert.Equal(nextHost, connection.Host);
        Assert.True(connection.Database == pair.Database && connection.Username == pair.Login && connection.Password == pair.Password,
            "Endpoint refresh changed the retained database, user or authorized password.");
        try
        {
            await using var target = new NpgsqlConnection(connection.ConnectionString);
            await target.OpenAsync();
            await using var probe = new NpgsqlCommand("SELECT value FROM public.fixture_data WHERE id = 1", target);
            Assert.Equal("retained", await probe.ExecuteScalarAsync());
        }
        finally { connection.Password = null; }
        Assert.True(originalState == await Snapshot(pair) && await PasswordUnchanged(passwordGuard, pair),
            "Successful endpoint refresh changed the imported pair.");
    }

    [Fact]
    public async Task Installed_plan_replaces_only_the_exact_imported_login_credential()
    {
        var pair = await ExistingPair();
        var (catalog, _, _) = await PrepareCatalog(Haby.PostgreSql.PostgreSqlTransportMode.Disable, null, null);
        var clock = new CandidateClock(DateTimeOffset.UtcNow.AddDays(-2));
        var commitClock = new AdvanceReplacementCommitClock(clock);
        var currentReads = new DurableDeploymentPlanningTests.SupersededGenerationReads();
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + catalog,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], services => services.AddSingleton<TimeProvider>(clock)
                .AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(commitClock)));
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        const string application = "credential-refresh";
        var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(Declaration(application).ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        var acquired = await CheckAndCommitWorkload(client, DirectImportPlan(imported.Created.Revision.Reference, pair));
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(Generation(acquired))).Status);
        var owner = Guid.Parse(acquired.DeploymentId);
        var factory = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        Guid receipt;
        Guid[] attempts;
        Guid[] originalManagement;
        await using (var read = await factory.CreateDbContextAsync())
        {
            receipt = await read.ResourceObservationReceipts.AsNoTracking().Select(row => row.Id).SingleAsync();
            attempts = await read.DurableOperationAttempts.AsNoTracking().Where(row => row.DeploymentId == owner)
                .OrderBy(row => row.AttemptId).Select(row => row.AttemptId).ToArrayAsync();
            originalManagement = await read.CurrentResourceManagement.AsNoTracking().Where(row => row.Deployment == owner)
                .OrderBy(row => row.Id).Select(row => row.Id).ToArrayAsync();
        }
        var selector = new ConfigurationDocumentRequest
        {
            Environment = "pilot", ApplicationId = application, ComponentId = "worker", DocumentId = "settings", Generation = acquired.Generation
        };
        var originalDocument = await client.MaterializeConfigurationAsync(selector);
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, originalDocument.Status);
        var originalGrant = await client.CreateConfigurationAccessAsync(new() { Selector = selector });
        Assert.Equal(ConfigurationAccessStatus.Created, originalGrant.Status);
        var password = Guid.NewGuid().ToString("N");
        await OwnedPassword(pair, password);
        await using var changedPassword = await PasswordGuard(pair);
        var physicallyUnchanged = await Snapshot(pair);

        using (var removed = new MemoryStream())
        {
            using (var wire = new CodedOutputStream(removed, leaveOpen: true))
            {
                new CreatePlanRequest { EnvironmentId = "pilot", InstalledApplicationId = application }.WriteTo(wire);
                wire.WriteTag(9, WireFormat.WireType.LengthDelimited);
                wire.WriteBytes(ByteString.Empty);
            }
            var legacy = CreatePlanRequest.Parser.ParseFrom(removed.ToArray());
            Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(legacy)).Status);
        }
        var badPassword = await client.CreatePlanAsync(ReplacementRequest(application, pair, Guid.NewGuid().ToString("N")));
        Assert.Equal(PlanningStatus.PlanInputUnavailable, badPassword.Status);
        var wrongResource = ReplacementRequest(application, pair, password);
        wrongResource.Acquisitions.ReferenceGroups[0].Resources.Remove("app-login");
        Assert.Equal(PlanningStatus.UnsupportedShape, (await client.CreatePlanAsync(wrongResource)).Status);
        var wrongTarget = ReplacementRequest(application, pair, password);
        var differentInput = PostgreSqlExistingPairPreparer.Encode(new(pair.Database, "different_login", pair.Input.Schema));
        wrongTarget.Acquisitions.ReferenceGroups[0].Input = new() { Format = differentInput.Format, Json = differentInput.Json };
        Assert.Equal(PlanningStatus.UnsupportedShape, (await client.CreatePlanAsync(wrongTarget)).Status);
        var wrongSlot = ReplacementRequest(application, pair, password);
        wrongSlot.Acquisitions.ReferenceGroups[0].Credential.Slot = "wrong-slot";
        Assert.Equal(PlanningStatus.UnsupportedShape, (await client.CreatePlanAsync(wrongSlot)).Status);
        var adopt = ReplacementRequest(application, pair, password);
        adopt.Acquisitions.AdoptGroups.Add(adopt.Acquisitions.ReferenceGroups[0]);
        adopt.Acquisitions.ReferenceGroups.Clear();
        Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(adopt)).Status);
        await using (var read = await factory.CreateDbContextAsync())
        {
            Assert.Equal(1, await read.ProtectedApplicationCredentials.CountAsync());
            Assert.Equal(acquired.Generation, await read.ApplicationDeployments.AsNoTracking()
                .Where(row => row.Id == owner).Select(row => row.DesiredGeneration).SingleAsync());
        }
        var planned = await client.CreatePlanAsync(ReplacementRequest(application, pair, password));
        Assert.Equal(PlanningStatus.Planned, planned.Status);
        Assert.False(planned.ToString().Contains(password, StringComparison.Ordinal), "The Plan disclosed protected replacement material.");
        var reordered = ReplacementRequest(application, pair, password);
        var selected = reordered.Acquisitions.ReferenceGroups[0];
        selected.Resources.Clear();
        selected.Resources.AddRange(["app-login", "db"]);
        selected.Input.Json = JsonSerializer.Serialize(new { schema = pair.Input.Schema, loginName = pair.Login, databaseName = pair.Database });
        var competing = await client.CreatePlanAsync(reordered);
        Assert.Equal(PlanningStatus.Planned, competing.Status);
        var key = new PlanRequest { PlanId = planned.Plan.PlanId };
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(key)).Status);
        await using (var read = await factory.CreateDbContextAsync())
        {
            Assert.Equal(3, await read.ProtectedApplicationCredentials.CountAsync());
            Assert.Equal(1, await read.Secrets.CountAsync(row => row.Owner == "Resource"));
        }
        var competingId = Guid.Parse(competing.Plan.PlanId);
        DateTimeOffset expiresAt;
        await using (var read = await factory.CreateDbContextAsync())
            expiresAt = await read.DurablePlans.AsNoTracking().Where(row => row.Id == competingId).Select(row => row.ExpiresAt).SingleAsync();
        var beforeCommitClock = clock.Now;
        Assert.True(beforeCommitClock < expiresAt);
        commitClock.AdvanceTo = expiresAt;
        var lateCommit = await client.CommitPlanAsync(new() { PlanId = competing.Plan.PlanId });
        Assert.Null(commitClock.AdvanceTo);
        Assert.Equal(expiresAt, clock.Now);
        Assert.Equal(CommitStatus.Expired, lateCommit.Status);
        Assert.Null(lateCommit.Commit);
        clock.Now = beforeCommitClock;
        await using (var read = await factory.CreateDbContextAsync())
        {
            Assert.False(await read.DeploymentPlanCommits.AnyAsync(row => row.PlanId == competingId));
            Assert.Equal(acquired.Generation, await read.ApplicationDeployments.AsNoTracking()
                .Where(row => row.Id == owner).Select(row => row.DesiredGeneration).SingleAsync());
            Assert.Equal(1, await read.Secrets.CountAsync(row => row.Owner == "Resource"));
        }
        var committed = await client.CommitPlanAsync(key);
        Assert.Equal(CommitStatus.Committed, committed.Status);
        Assert.Equal(acquired.DeploymentId, committed.Commit.DeploymentId);
        Assert.Equal(acquired.Generation + 1, committed.Commit.Generation);
        Assert.Equal(committed.Commit, (await client.CommitPlanAsync(key)).Commit);
        Assert.Equal(CommitStatus.PlanStale, (await client.CommitPlanAsync(new() { PlanId = competing.Plan.PlanId })).Status);
        await using (var read = await factory.CreateDbContextAsync())
        {
            var stages = await read.ProtectedApplicationCredentials.AsNoTracking().Select(row =>
                new { row.Id, row.CandidatePlan, row.Resource, row.Secret, row.Version, row.ConfirmedReceipt, row.PromotionJson }).ToArrayAsync();
            var originalStage = Assert.Single(stages, row => row.ConfirmedReceipt == receipt);
            var promoted = Assert.Single(stages, row => row.PromotionJson is not null);
            var pending = Assert.Single(stages, row => row.CandidatePlan == competingId);
            Assert.Null(pending.PromotionJson);
            Assert.Null(promoted.ConfirmedReceipt);
            var fact = JsonSerializer.Deserialize(promoted.PromotionJson!, ReferencedCredentialPromotionJsonContext.Default.ReferencedCredentialPromotionFact)!;
            Assert.Equal(Guid.Parse(planned.Plan.PlanId), fact.Plan);
            Assert.Equal(owner, fact.Deployment);
            Assert.Equal(committed.Commit.Generation, fact.Generation);
            Assert.Equal(receipt, fact.Receipt);
            Assert.Equal(promoted.Id, fact.Stage);
            Assert.Equal(originalStage.Secret, fact.PreviousSecret);
            Assert.Equal(originalStage.Version, fact.PreviousVersion);
            var resourceOwner = new Haby.Domain.ManagedResourceKey(Haby.Domain.EnvironmentRecordId.Parse(fact.Environment.ToString()),
                Haby.Domain.ApplicationRecordId.Parse(fact.Application.ToString()), Haby.Domain.ManifestLocalId.Create(fact.Resource));
            var reference = new Haby.Domain.SecretRef(Haby.Domain.SecretId.Parse(promoted.Secret.ToString()), Haby.Domain.SecretVersionId.Parse(promoted.Version.ToString()));
            var credential = new Haby.Application.ProtectedCredentialReference(promoted.Id, reference);
            Assert.False(await ReferencedCredentialRefresh.ConfirmAsync(read, fact.Plan, resourceOwner, credential, null, default));
            var wrongReceipt = JsonSerializer.Serialize(fact with { Receipt = Guid.NewGuid() }, ReferencedCredentialPromotionJsonContext.Default.ReferencedCredentialPromotionFact);
            Assert.False(await ReferencedCredentialRefresh.ConfirmAsync(read, fact.Plan, resourceOwner, credential, wrongReceipt, default));
            // No guard is disabled; the accepted and promoted provenance cannot
            // be overwritten, and a valid-shaped uncommitted candidate cannot promote.
            await RejectAsync(trial => trial.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE protected_application_credentials SET promotion_json = NULL WHERE id = {promoted.Id}"));
            await RejectAsync(trial => trial.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE direct_plan_import_groups SET input = input WHERE plan_id = {originalStage.CandidatePlan}"));
            var forged = JsonSerializer.Serialize(fact with { Plan = competingId, Stage = pending.Id, Secret = pending.Secret, SecretVersion = pending.Version },
                ReferencedCredentialPromotionJsonContext.Default.ReferencedCredentialPromotionFact);
            await RejectAsync(async trial =>
            {
                await trial.Database.ExecuteSqlInterpolatedAsync($"UPDATE protected_application_credentials SET promotion_json = {forged} WHERE id = {pending.Id}");
                await trial.Database.ExecuteSqlRawAsync("SET CONSTRAINTS ALL IMMEDIATE");
            });
            Assert.Null(await read.ProtectedApplicationCredentials.AsNoTracking().Where(row => row.Id == pending.Id).Select(row => row.PromotionJson).SingleAsync());
        }
        await host.StopAsync();
        await using var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + catalog,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], services => services.AddSingleton<TimeProvider>(clock)
                .AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(currentReads)));
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var restartedChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
        client = OperatorTestCredentials.Client(restartedChannel);
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(Generation(committed.Commit))).Status);
        Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, (await client.ExecuteGenerationAsync(Generation(committed.Commit))).Status);
        selector.Generation = committed.Commit.Generation;
        var document = await client.MaterializeConfigurationAsync(selector);
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, document.Status);
        Assert.NotEqual(originalDocument.Artifact.RevisionId, document.Artifact.RevisionId);
        var grant = await client.CreateConfigurationAccessAsync(new() { Selector = selector });
        Assert.Equal(ConfigurationAccessStatus.Created, grant.Status);
        var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(restartedChannel);
        var delivered = await delivery.DeliverAsync(new() { RevisionId = document.Artifact.RevisionId },
            new Metadata { { "authorization", "Bearer " + grant.Credential } });
        using var rendered = JsonDocument.Parse(delivered.Json.Memory);
        var connection = new NpgsqlConnectionStringBuilder(rendered.RootElement.GetProperty("Connection"u8).GetString()) { Pooling = false };
        Assert.True(connection.Password == password && connection.Username == pair.Login && connection.Database == pair.Database,
            "The authorized document did not deliver the exact new credential for the original login.");
        try
        {
            await using var target = new NpgsqlConnection(connection.ConnectionString);
            await target.OpenAsync();
            await using var probe = new NpgsqlCommand("SELECT value FROM public.fixture_data WHERE id = 1", target);
            Assert.Equal("retained", await probe.ExecuteScalarAsync());
        }
        finally { connection.Password = null; }
        clock.Now = DateTimeOffset.UtcNow;
        Assert.Equal(CommitStatus.Expired, (await client.CommitPlanAsync(new() { PlanId = competing.Plan.PlanId })).Status);
        // Expiry refusal and physical collection are distinct. Run the normal collector before asserting storage cleanup.
        await host.Services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>().CollectExpiredDirectPlansAsync(default);
        var noChange = await client.CreatePlanAsync(new() { EnvironmentId = "pilot", InstalledApplicationId = application });
        Assert.Equal(PlanningStatus.Planned, noChange.Status);
        var replay = await client.CommitPlanAsync(new() { PlanId = noChange.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, replay.Status);
        Assert.Equal(committed.Commit.Generation, replay.Commit.Generation);

        // A later ordinary configuration update must carry the exact promoted
        // credential without reopening either the acquisition or promotion generation.
        var next = Declaration(application);
        next["applicationVersion"] = "credential-retained";
        next["manifest"]!["spec"]!["components"]!["worker"]!["documents"]!["settings"]!["template"]!["revision"] = "next";
        var changed = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(next.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, changed.OutcomeCase);
        await ArmAsync(committed.Commit.Generation);
        currentReads.Phase = "Plan";
        var later = await client.CreatePlanAsync(new()
        {
            EnvironmentId = "pilot", Reference = changed.Created.Revision.Reference,
            Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = committed.Commit.Generation
        });
        Assert.Equal(PlanningStatus.Planned, later.Status);
        Assert.Empty(later.Plan.Operations);
        currentReads.Phase = "Check";
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = later.Plan.PlanId })).Status);
        currentReads.Phase = "Commit";
        var subsequent = await client.CommitPlanAsync(new() { PlanId = later.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, subsequent.Status);
        Assert.Equal(committed.Commit.Generation + 1, subsequent.Commit.Generation);
        currentReads.Phase = "Execute";
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(Generation(subsequent.Commit))).Status);
        currentReads.MinimumGeneration = 0;
        await ArmAsync(subsequent.Commit.Generation);
        selector.Generation = subsequent.Commit.Generation;
        currentReads.Phase = "MaterializeConfiguration";
        var laterDocument = await client.MaterializeConfigurationAsync(selector);
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, laterDocument.Status);
        currentReads.MinimumGeneration = 0;
        var laterGrant = await client.CreateConfigurationAccessAsync(new() { Selector = selector });
        Assert.Equal(ConfigurationAccessStatus.Created, laterGrant.Status);
        currentReads.MinimumGeneration = subsequent.Commit.Generation;
        currentReads.Phase = "Deliver";
        var laterDelivered = await delivery.DeliverAsync(new() { RevisionId = laterDocument.Artifact.RevisionId },
            new Metadata { { "authorization", "Bearer " + laterGrant.Credential } });
        currentReads.MinimumGeneration = 0;
        using (var renderedLater = JsonDocument.Parse(laterDelivered.Json.Memory))
        {
            Assert.Equal("next", renderedLater.RootElement.GetProperty("revision"u8).GetString());
            var laterConnection = new NpgsqlConnectionStringBuilder(renderedLater.RootElement.GetProperty("Connection"u8).GetString());
            Assert.True(laterConnection.Password == password && laterConnection.Username == pair.Login && laterConnection.Database == pair.Database,
                "The later authorized document did not retain the exact promoted credential.");
            laterConnection.Password = null;
        }
        await using (var read = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            Assert.Equal(subsequent.Commit.Generation, await read.ApplicationDeployments.AsNoTracking()
                .Where(row => row.Id == owner).Select(row => row.AppliedGeneration).SingleAsync());
            Assert.Equal(receipt, await read.ResourceObservationReceipts.AsNoTracking().Select(row => row.Id).SingleAsync());
            Assert.Equal(attempts, await read.DurableOperationAttempts.AsNoTracking().Where(row => row.DeploymentId == owner)
                .OrderBy(row => row.AttemptId).Select(row => row.AttemptId).ToArrayAsync());
            Assert.Equal(originalManagement, await read.CurrentResourceManagement.AsNoTracking().Where(row => row.Deployment == owner)
                .OrderBy(row => row.Id).Select(row => row.Id).ToArrayAsync());
            Assert.Equal(2, await read.Secrets.CountAsync(row => row.Owner == "Resource"));
            Assert.Equal(2, await read.ProtectedApplicationCredentials.CountAsync());
            Assert.False(await read.DurablePlans.AnyAsync(row => row.Id == Guid.Parse(competing.Plan.PlanId)));
        }
        Assert.True(physicallyUnchanged == await Snapshot(pair) && await PasswordUnchanged(changedPassword, pair),
            "Replacement changed the existing database or login.");
        Assert.True(currentReads.CommandsFor("Deliver") > 0 && currentReads.CommandsFor("Execute") > 0);
        Console.WriteLine($"Promoted credential subsequent audit: {currentReads.Totals}; outside={currentReads.Outside}; historical={currentReads.Count}.");
        Assert.True(currentReads.Count == 0, $"Historical promoted credential commands: {currentReads.Summary}.");
        Assert.Equal(0, currentReads.Outside);

        // A second explicit replacement selects the original acquisition and the
        // current promoted credential without reopening either old generation.
        var secondPassword = Guid.NewGuid().ToString("N");
        await OwnedPassword(pair, secondPassword);
        await using var secondPasswordGuard = await PasswordGuard(pair);
        var secondSnapshot = await Snapshot(pair);
        var secondPhases = new[] { "Plan", "Check", "Commit", "Execute", "MaterializeConfiguration", "Deliver" };
        var beforeSecond = secondPhases.ToDictionary(phase => phase, currentReads.CommandsFor);
        await ArmAsync(subsequent.Commit.Generation);
        currentReads.Phase = "Plan";
        var secondPlan = await client.CreatePlanAsync(ReplacementRequest(application, pair, secondPassword));
        Assert.Equal(PlanningStatus.Planned, secondPlan.Status);
        Assert.Empty(secondPlan.Plan.Operations);
        currentReads.Phase = "Check";
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = secondPlan.Plan.PlanId })).Status);
        currentReads.Phase = "Commit";
        var secondCommit = await client.CommitPlanAsync(new() { PlanId = secondPlan.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, secondCommit.Status);
        Assert.Equal(subsequent.Commit.Generation + 1, secondCommit.Commit.Generation);
        currentReads.Phase = "Execute";
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(Generation(secondCommit.Commit))).Status);
        currentReads.MinimumGeneration = 0;
        await ArmAsync(secondCommit.Commit.Generation);
        selector.Generation = secondCommit.Commit.Generation;
        currentReads.Phase = "MaterializeConfiguration";
        var secondDocument = await client.MaterializeConfigurationAsync(selector);
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, secondDocument.Status);
        currentReads.MinimumGeneration = 0;
        var secondGrant = await client.CreateConfigurationAccessAsync(new() { Selector = selector });
        Assert.Equal(ConfigurationAccessStatus.Created, secondGrant.Status);
        currentReads.MinimumGeneration = secondCommit.Commit.Generation; currentReads.Phase = "Deliver";
        var secondDelivered = await delivery.DeliverAsync(new() { RevisionId = secondDocument.Artifact.RevisionId },
            new Metadata { { "authorization", "Bearer " + secondGrant.Credential } });
        currentReads.MinimumGeneration = 0;
        using (var renderedSecond = JsonDocument.Parse(secondDelivered.Json.Memory))
        {
            var secondConnection = new NpgsqlConnectionStringBuilder(renderedSecond.RootElement.GetProperty("Connection"u8).GetString());
            Assert.True(secondConnection.Password == secondPassword && secondConnection.Username == pair.Login && secondConnection.Database == pair.Database,
                "Second replacement must deliver the exact new material and retain the original physical identity.");
            secondConnection.Password = null;
        }
        await using (var read = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            Assert.Equal(receipt, await read.ResourceObservationReceipts.AsNoTracking().Select(row => row.Id).SingleAsync());
            Assert.Equal(attempts, await read.DurableOperationAttempts.AsNoTracking().Where(row => row.DeploymentId == owner)
                .OrderBy(row => row.AttemptId).Select(row => row.AttemptId).ToArrayAsync());
            Assert.Equal(originalManagement, await read.CurrentResourceManagement.AsNoTracking().Where(row => row.Deployment == owner)
                .OrderBy(row => row.Id).Select(row => row.Id).ToArrayAsync());
        }
        Assert.True(secondSnapshot == await Snapshot(pair) && await PasswordUnchanged(secondPasswordGuard, pair), "Second replacement changed the existing database or login.");
        Console.WriteLine($"Second replacement audit: {string.Join(", ", secondPhases.Select(phase => phase + "=" + (currentReads.CommandsFor(phase) - beforeSecond[phase])))}; historical={currentReads.Count}; outside={currentReads.Outside}.");
        Assert.True(currentReads.Count == 0, $"Historical second replacement commands: {currentReads.Summary}.");
        Assert.Equal(0, currentReads.Outside);
        async Task RejectAsync(Func<ManifestCatalogDbContext, Task> fault)
        {
            await using var trial = await factory.CreateDbContextAsync();
            await using var transaction = await trial.Database.BeginTransactionAsync();
            try
            {
                var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => fault(trial));
                Assert.Equal("P0001", error.SqlState);
            }
            finally { await transaction.RollbackAsync(); }
        }
        async Task ArmAsync(long expected)
        {
            await using var catalogRead = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            var plans = await catalogRead.DeploymentGenerations.AsNoTracking().Where(row => row.DeploymentId == owner && row.Generation < expected)
                .Select(row => row.PlanId).ToArrayAsync();
            var stages = await catalogRead.GenerationStageCheckpoints.AsNoTracking().Where(row => row.DeploymentId == owner && row.Generation < expected)
                .Select(row => row.Id).ToArrayAsync();
            currentReads.SupersededIds = plans.Concat(stages).ToHashSet();
            currentReads.MinimumGeneration = expected;
        }
    }

    private static CreatePlanRequest ReplacementRequest(string application, Pair pair, string password) => new()
    {
        EnvironmentId = "pilot",
        InstalledApplicationId = application,
        Acquisitions = new()
        {
            ReferenceGroups = { DirectPairGroup(pair, "db", "app-login", "replacement-password") },
            ProtectedInputs = { new PlanProtectedInput { Name = "replacement-password", Material = ByteString.CopyFromUtf8(password) } }
        }
    };
    private static async Task SelectRefreshProviderRevisionAsync(ManifestOperator.ManifestOperatorClient client,
        string alias, int previous, int revision)
    {
        var request = new SetProviderAliasRequest
        {
            Environment = "pilot", Alias = alias,
            Target = new() { Name = "refresh-provider", Revision = revision }
        };
        if (previous == 0) request.ExpectedAbsent = true;
        else request.Expected = new() { Name = "refresh-provider", Revision = previous };
        Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(request)).Status);
    }

    private static async Task ApplyRefreshProviderRevisionAsync(ManifestOperator.ManifestOperatorClient client,
        NpgsqlConnectionStringBuilder admin, int revision, string credential, string? endpoint = null, long? previous = null)
    {
        Assert.Equal(SecretStatus.Created, (await client.CreateSecretAsync(new()
        {
            Environment = "pilot", Name = credential, RequestId = Guid.NewGuid().ToString(),
            Material = ByteString.CopyFromUtf8(admin.Password!)
        })).Status);
        var declaration = $$$"""
            {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"refresh-provider","environment":"pilot"},
              "spec":{"revision":{{{revision}}},"providerKind":"postgresql/v1","configurationContract":"haby.postgresql.connection/v1",
                "implementationId":"haby.postgresql.database/v1alpha1","properties":{"host":"{{{endpoint ?? admin.Host}}}","port":{{{admin.Port}}},
                  "maintenanceDatabase":"postgres","transportMode":"disable","administratorUserName":"{{{admin.Username}}}"},
                "secretRefs":{"administrator-password":{"secretName":"{{{credential}}}","version":1} } } }
            """;
        var request = new ApplyProviderRequest { Declaration = ByteString.CopyFromUtf8(declaration) };
        if (previous is { } confirmed)
        {
            Assert.Equal(ProviderStatus.IdentityConfirmationRequired, (await client.ApplyProviderAsync(request)).Status);
            request.ConfirmLogicalIdentity = true;
            request.ExpectedPreviousRevision = confirmed;
        }
        Assert.Equal(ProviderStatus.Created, (await client.ApplyProviderAsync(request)).Status);
    }
    private sealed class AdvanceReplacementCommitClock(CandidateClock clock) : DbCommandInterceptor
    {
        internal DateTimeOffset? AdvanceTo { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // CommitCore loads the deployment in its transaction after checking Plan expiry.
            if (AdvanceTo is { } time && command.Transaction is not null &&
                command.CommandText.Contains("FROM application_deployments", StringComparison.Ordinal))
            {
                clock.Now = time;
                AdvanceTo = null;
            }
            return ValueTask.FromResult(result);
        }
    }

}
