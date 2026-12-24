using Google.Protobuf;
using Haby.Operator.Contracts;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class OperatorHostIntegrationTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Initial_pair_with_independent_databases_plans_exact_actions_without_acceptance_or_external_effects(int extraCount)
    {
        await using var scenario = await ExecutionScenarioAsync();
        var envelope = PostgreSqlPairPlanningTests.Example();
        var resources = envelope["manifest"]!["spec"]!["resources"]!;
        resources["db"]!["properties"]!["name"] = scenario.Database;
        var names = new List<string> { scenario.Database };
        for (var i = 0; i < extraCount; i++)
        {
            var name = "initial_extra_" + Guid.NewGuid().ToString("N"); names.Add(name);
            resources["extra-" + i] = resources["db"]!.DeepClone();
            resources["extra-" + i]!["properties"]!["name"] = name;
        }
        await using var host = await StartAsync(scenario.Connection, scenario.CertificatePath);
        using var channel = Channel(host, scenario.Certificate); var client = OperatorTestCredentials.Client(channel);
        var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFrom(PostgreSqlPairPlanningTests.Bytes(envelope)) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        var proposal = new CreatePlanRequest()
        {
            EnvironmentId = "pilot", Reference = imported.Created.Revision.Reference,
            Precondition = PlanningPrecondition.ExpectedAbsence
        };

        var planned = await client.CreatePlanAsync(proposal);
        Assert.Equal(PlanningStatus.Planned, planned.Status);
        Assert.Equal(5 + extraCount, planned.Plan.Operations.Count);
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = planned.Plan.PlanId })).Status);

        await using (var verify = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(scenario.Connection).Options))
        {
            var persisted = Assert.Single(await verify.DurablePlans.AsNoTracking().ToArrayAsync());
            Assert.Equal(Guid.Parse(planned.Plan.PlanId), persisted.Id);
            var nodes = Haby.Application.DurableOperationGraphCodec.Decode(persisted.GraphJson).Nodes;
            Assert.Equal(5 + extraCount, nodes.Count);
            for (var i = 0; i < extraCount; i++)
            {
                var resource = "extra-" + i;
                var node = Assert.Single(nodes, x => x.ResourceId.Value == resource);
                var operation = Assert.Single(planned.Plan.Operations, x => x.ResourceId == resource);
                Assert.Equal(node.Id.Value, operation.OperationId);
                Assert.Equal(Haby.PostgreSql.PostgreSqlDatabaseCreateAction.RegistrationKey, node.Action);
                Assert.Empty(node.Dependencies);
                Assert.Empty(operation.Dependencies);
            }
            Assert.Empty(await verify.DeploymentPlanCommits.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.ApplicationDeployments.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.DeploymentGenerations.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.DurableOperations.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.ResourceManagement.AsNoTracking().ToArrayAsync());
        }
        await using var external = new NpgsqlConnection(fixture.ConnectionString); await external.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_database WHERE datname = ANY($1)", external);
        command.Parameters.AddWithValue(names.ToArray());
        Assert.Equal(0L, await command.ExecuteScalarAsync());
    }
}
