using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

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

        var reuse = await Plan(new()
        {
            EnvironmentId = "pilot",
            Reference = receipt.Created.Revision.Reference,
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = baseline.Commit.Generation
        });
        var next = await client.CommitPlanAsync(new() { PlanId = reuse.PlanId });
        Assert.Equal(CommitStatus.Committed, next.Status);
        Assert.Equal(baseline.Commit.DeploymentId, next.Commit.DeploymentId);
        Assert.Equal(GenerationExecutionStatus.NotFound, (await client.ExecuteGenerationAsync(new()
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
            Assert.Equal(baseline.Commit.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        }
        Assert.True(unchanged == await Snapshot(pair), "Parameter planning changed the imported external Resource.");
        Assert.True(await PasswordUnchanged(passwordGuard, pair), "Parameter planning changed the existing password verifier.");
    }
}
