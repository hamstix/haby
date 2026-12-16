using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ApplicationParameterStatus = Haby.Operator.Contracts.ApplicationParameterStatus;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    [Fact]
    public async Task Public_parameter_plans_freeze_inputs_for_pending_import_and_retained_resources()
    {
        var pair = await ExistingPair();
        await using var passwordGuard = await PasswordGuard(pair);
        var unchanged = await Snapshot(pair);
        var (catalog, _, seed) = await PrepareCatalog(PostgreSqlTransportMode.Disable, null, null);
        var args = new[] { "--Haby:PostgreSql:ConnectionString=" + catalog, "--Haby:Tls:Enabled=false", "--Haby:Port=0" };
        await using var host = OperatorHostApplication.Build(args);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        var saved = await host.Services.GetRequiredService<IManifestRevisionQuery>().FindAsync(seed, default);
        var envelope = Declaration(saved!.Declaration.ApplicationId.Value);
        envelope["applicationVersion"] = "v2";
        var spec = envelope["manifest"]!["spec"]!;
        spec["parameters"] = JsonNode.Parse("""{"name":{"type":"string","default":"configured"}}"""u8);
        spec["components"]!["worker"]!["documents"]!["settings"]!["parameterProjections"] =
            JsonNode.Parse("""[{"parameterRef":"name","path":"/Name"}]"""u8);
        var receipt = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, receipt.OutcomeCase);

        async Task<DurablePlanSummary> Plan(CreatePlanRequest request)
        {
            PlanningReply reply;
            try { reply = await client.CreatePlanAsync(request); }
            finally { request.Acquisitions?.ProtectedInputs.Clear(); }
            Assert.Equal(PlanningStatus.Planned, reply.Status);
            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = reply.Plan.PlanId })).Status);
            return reply.Plan;
        }

        var pending = await Plan(DirectImportPlan(receipt.Created.Revision.Reference, pair));
        var factory = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using (var verify = await factory.CreateDbContextAsync())
        {
            var stored = await verify.DurablePlans.AsNoTracking().SingleAsync(row => row.Id == Guid.Parse(pending.PlanId));
            Assert.Equal(new ConfigurationString("configured"), Assert.Single(stored.Inputs().Configuration!.Parameters!.Values).Value);
            Assert.Equal(2, stored.Inputs().Acquisitions.Resources.Count(x => x.Mode == ResourceAcquisitionMode.ImportUseAndRetain));
            Assert.DoesNotContain(pair.Password, stored.ConfigurationJson, StringComparison.Ordinal);
            Assert.Empty(await verify.ProtectedCredentialOwners.AsNoTracking().ToArrayAsync());
        }

        var first = await Plan(DirectImportPlan(new()
        {
            ApplicationRecordId = seed.ApplicationRecordId.ToString(),
            RevisionNumber = seed.RevisionNumber.Value
        }, pair));
        var baseline = await client.CommitPlanAsync(new() { PlanId = first.PlanId });
        Assert.Equal(CommitStatus.Committed, baseline.Status);
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new()
        { DeploymentId = baseline.Commit.DeploymentId, Generation = baseline.Commit.Generation })).Status);
        Assert.Equal(PlanningStatus.PlanStale, (await client.CheckPlanAsync(new() { PlanId = pending.PlanId })).Status);

        CreatePlanRequest Reuse(long generation) => new()
        {
            EnvironmentId = "pilot",
            Reference = receipt.Created.Revision.Reference,
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = generation
        };
        var reuse = await Plan(Reuse(baseline.Commit.Generation));
        var next = await client.CommitPlanAsync(new() { PlanId = reuse.PlanId });
        Assert.Equal(CommitStatus.Committed, next.Status);
        Assert.Equal(baseline.Commit.DeploymentId, next.Commit.DeploymentId);
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new()
        { DeploymentId = next.Commit.DeploymentId, Generation = next.Commit.Generation })).Status);
        await using (var verify = await factory.CreateDbContextAsync())
        {
            var stored = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == next.Commit.Generation);
            var frozen = stored.Inputs();
            Assert.Equal(new ConfigurationString("configured"), Assert.Single(frozen.Configuration!.Parameters!.Values).Value);
            var graph = DurableOperationGraphCodec.Decode(stored.GraphJson);
            Assert.Empty(graph.Nodes);
            Assert.Equal(2, graph.ReusedResources.Count);
            Assert.All(graph.ReusedResources, item => Assert.Equal(baseline.Commit.Generation, item.SourceGeneration));
            Assert.Single(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
            Assert.Equal(2, await verify.DurableOperationAttempts.AsNoTracking().CountAsync());
            Assert.Equal(next.Commit.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        }
        ConfigurationDocumentRequest Select(long generation) => new()
        {
            Environment = "pilot",
            ApplicationId = saved.Declaration.ApplicationId.Value,
            ComponentId = "worker",
            DocumentId = "settings",
            Generation = generation
        };

        var old = await client.MaterializeConfigurationAsync(Select(next.Commit.Generation));
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, old.Status);
        var noop = await Plan(Reuse(next.Commit.Generation));
        var stillNext = await client.CommitPlanAsync(new() { PlanId = noop.PlanId });
        Assert.Equal(CommitStatus.Committed, stillNext.Status);
        Assert.Equal(next.Commit.Generation, stillNext.Commit.Generation);

        var changes = new ApplicationParameterWriteContext
        {
            Scope = new() { Environment = "pilot", ApplicationId = saved.Declaration.ApplicationId.Value, ApplicationVersion = "v2" },
            ExpectedAbsence = true
        };
        var assigned = await client.SetApplicationParameterAsync(new()
        {
            Context = changes,
            Parameter = "name",
            ValueJson = ByteString.CopyFromUtf8("\"assigned\"")
        });
        Assert.Equal(ApplicationParameterStatus.Created, assigned.Status);
        var successor = await Plan(Reuse(next.Commit.Generation));
        var accepted = await client.CommitPlanAsync(new() { PlanId = successor.PlanId });
        Assert.Equal(CommitStatus.Committed, accepted.Status);
        Assert.Equal(next.Commit.DeploymentId, accepted.Commit.DeploymentId);
        Assert.Equal(next.Commit.Generation + 1, accepted.Commit.Generation);

        changes.ExpectedConcurrencyToken = assigned.Assignment.ConcurrencyToken;
        var pendingValue = await client.SetApplicationParameterAsync(new()
        {
            Context = changes,
            Parameter = "name",
            ValueJson = ByteString.CopyFromUtf8("\"pending-next\"")
        });
        Assert.Equal(ApplicationParameterStatus.Updated, pendingValue.Status);
        await host.StopAsync();

        await using var restarted = OperatorHostApplication.Build(args);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var restartedChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
        var restartedClient = OperatorTestCredentials.Client(restartedChannel);
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await restartedClient.ExecuteGenerationAsync(new()
        { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation })).Status);
        var latest = await restartedClient.MaterializeConfigurationAsync(Select(accepted.Commit.Generation));
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, latest.Status);
        Assert.NotEqual(old.Artifact.RevisionId, latest.Artifact.RevisionId);
        var oldPreview = await restartedClient.PreviewConfigurationAsync(Select(next.Commit.Generation));
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Found, oldPreview.Status);
        using (var json = JsonDocument.Parse(oldPreview.PreviewJson.Memory))
            Assert.Equal("configured", json.RootElement.GetProperty("document"u8).GetProperty("Name"u8).GetString());

        var access = await restartedClient.CreateConfigurationAccessAsync(new() { Selector = Select(accepted.Commit.Generation) });
        Assert.Equal(ConfigurationAccessStatus.Created, access.Status);
        var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(restartedChannel);
        var request = new DeliverConfigurationRequest { RevisionId = latest.Artifact.RevisionId };
        Assert.Equal(StatusCode.PermissionDenied, (await Assert.ThrowsAsync<RpcException>(async () =>
            await delivery.DeliverAsync(request, OperatorTestCredentials.Headers(restarted.Urls.Single())))).StatusCode);
        var headers = new Metadata { { "authorization", "Bearer " + access.Credential } };
        var delivered = await delivery.DeliverAsync(request, headers);
        using (var json = JsonDocument.Parse(delivered.Json.Memory))
            Assert.Equal("assigned", json.RootElement.GetProperty("Name"u8).GetString());
        await restartedClient.RevokeConfigurationAccessAsync(new() { GrantId = access.Grant.GrantId });
        Assert.Equal(StatusCode.PermissionDenied, (await Assert.ThrowsAsync<RpcException>(async () =>
            await delivery.DeliverAsync(request, headers))).StatusCode);

        await using (var verify = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            var stored = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == accepted.Commit.Generation);
            Assert.Equal(new ConfigurationString("assigned"), Assert.Single(stored.Inputs().Configuration!.Parameters!.Values).Value);
            Assert.Empty(DurableOperationGraphCodec.Decode(stored.GraphJson).Nodes);
            Assert.Single(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
            Assert.Equal(2, await verify.DurableOperationAttempts.AsNoTracking().CountAsync());
            Assert.Equal(accepted.Commit.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        }
        Assert.True(unchanged == await Snapshot(pair), "Parameter planning changed the imported external Resource.");
        Assert.True(await PasswordUnchanged(passwordGuard, pair), "Parameter planning changed the existing password verifier.");
    }
}
