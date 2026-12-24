using System.Text.Json.Nodes;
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

public abstract partial class ApplicationLoginScenario
{
    private protected sealed class WithoutRetentionPolicy(IDurableActionAdmissionHandler? handler = null) : IDurableActionAdmissionHandler, IDurableResourcePlanComposer, IDurableResourceReusePolicy
    {
        private readonly IDurableActionAdmissionHandler inner = handler ?? new PostgreSqlDatabaseCreateAdmission();
        public DurableActionExecutionKey Key => inner.Key;
        public bool Validate(ResourceOperationInputs inputs) => inner.Validate(inputs);
        public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs) => inner.Plan(inputs);
        public bool Validate(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) => ((IDurableResourcePlanComposer)inner).Validate(inputs, configuration);
        public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) => ((IDurableResourcePlanComposer)inner).Plan(inputs, configuration);
        public bool ValidateGraph(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration, IReadOnlyList<DurableOperationNode> nodes) => ((IDurableResourcePlanComposer)inner).ValidateGraph(inputs, configuration, nodes);
        public bool CanReuse(ResourceOperationInputs accepted, ResourceOperationInputs target, PreparedProviderConfiguration configuration) => ((IDurableResourceReusePolicy)inner).CanReuse(accepted, target, configuration);
    }
    private protected static async Task BindOtherProvider(Scenario scenario, IServiceProvider services)
    {
        var inputs = scenario.Plan.Inputs;
        var provider = inputs.Providers.RequireUniformResourceProvider();
        var store = services.GetRequiredService<IProviderConfigurationStore>();
        var original = await store.FindRevisionAsync<PostgreSqlProviderConfiguration>(inputs.Environment, provider.Instance, provider.Configuration, default);
        Assert.NotNull(original);
        var other = await store.CreateInstanceAsync(inputs.Environment, original.Configuration, default);
        await store.AddRevisionAsync(inputs.Environment, other, provider.Configuration, original.Configuration, default);
        Assert.Equal(ProviderAliasChangeOutcome.Changed, (await services.GetRequiredService<IProviderAliasStore>().ChangeAsync(
            inputs.Environment, ProviderAlias.Create("other.provider"), null, new(other, provider.Configuration), "tester", default)).Outcome);
    }

    private protected async Task EstablishRetained(Scenario scenario, ManifestOperator.ManifestOperatorClient client, string name, int through = 3, bool pair = false)
    {
        for (var generation = 2; generation <= through; generation++)
        {
            var plan = await RetentionPlan(scenario, client, name, generation, generation - 1, pair, generation == 2);
            Assert.Equal(CommitStatus.Committed, (await client.CommitPlanAsync(new() { PlanId = plan.PlanId })).Status);
            Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new() { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = generation })).Status);
        }
    }

}

public sealed partial class ApplicationGenerationTests
{

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retained_execute_requires_registered_retention_policy_and_original_creation_support(bool removeRegistration)
    {
        var scenario = await Prepare(full: true, render: true); await AccessReady(scenario); await AccessExecute(scenario);
        var name = "retain_policy_" + Guid.NewGuid().ToString("N");
        await using (var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]))
        {
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single()); var client = OperatorTestCredentials.Client(channel);
            await EstablishRetained(scenario, client, name, 2);
            var plan = await UpdatePlan(client, await ImportUpdate(client, UpdateEnvelope(scenario, 3)), 2);
            Assert.Equal(CommitStatus.Committed, (await client.CommitPlanAsync(new() { PlanId = plan.PlanId })).Status);
            await host.StopAsync();
        }
        var history = await ReuseHistory(scenario.Connection);
        await using var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"], services =>
        {
            foreach (var registration in services.Where(x => x.ServiceType == typeof(IDurableActionAdmissionHandler) && x.ImplementationType == typeof(PostgreSqlDatabaseCreateAdmission)).ToArray()) services.Remove(registration);
            if (!removeRegistration) services.AddSingleton<IDurableActionAdmissionHandler>(new WithoutRetentionPolicy());
        });
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var restartedChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
        var result = await OperatorTestCredentials.Client(restartedChannel).ExecuteGenerationAsync(new() { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = 3 });
        Assert.Equal(GenerationExecutionStatus.InputUnavailable, result.Status); Assert.Equal(2, result.Progress.AppliedGeneration);
        Assert.Equal(history, await ReuseHistory(scenario.Connection)); Assert.NotNull(await DatabaseOid(name));
        await restarted.StopAsync();
    }

    [Theory]
    [InlineData("name")]
    [InlineData("type")]
    [InlineData("properties")]
    [InlineData("provider")]
    [InlineData("provider-revision")]
    [InlineData("delete")]
    [InlineData("different-key")]
    [InlineData("pair-removal")]
    [InlineData("all-removal")]
    [InlineData("dangling-reference")]
    public async Task Retained_incompatible_reintroductions_and_name_claims_refuse_without_acceptance(string mutation)
    {
        var scenario = await Prepare(full: true, render: true); await AccessReady(scenario); await AccessExecute(scenario);
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single()); var client = OperatorTestCredentials.Client(channel);
        var name = "retain_refuse_" + Guid.NewGuid().ToString("N");
        await EstablishRetained(scenario, client, name);
        if (mutation == "provider") await BindOtherProvider(scenario, host.Services);
        if (mutation == "provider-revision")
        {
            var inputs = scenario.Plan.Inputs; var providers = host.Services.GetRequiredService<IProviderConfigurationStore>();
            var original = (await providers.FindRevisionAsync<PostgreSqlProviderConfiguration>(inputs.Environment, inputs.Providers.RequireUniformResourceProvider().Instance, inputs.Providers.RequireUniformResourceProvider().Configuration, default))!;
            await providers.AddRevisionAsync(inputs.Environment, inputs.Providers.RequireUniformResourceProvider().Instance, ProviderConfigurationRevisionNumber.Create(2), original.Configuration, default);
            Assert.Equal(ProviderAliasChangeOutcome.Changed, (await host.Services.GetRequiredService<IProviderAliasStore>().ChangeAsync(inputs.Environment, inputs.Providers.RequireUniformResourceProvider().Alias,
                new(inputs.Providers.RequireUniformResourceProvider().Instance, inputs.Providers.RequireUniformResourceProvider().Configuration), new(inputs.Providers.RequireUniformResourceProvider().Instance, ProviderConfigurationRevisionNumber.Create(2)), "tester", default)).Outcome);
        }
        var envelope = MixedEnvelope(scenario, 4, name); var spec = envelope["manifest"]!["spec"]!;
        switch (mutation)
        {
            case "name": spec["resources"]!["extra"]!["properties"]!["name"] = name + "_new"; break;
            case "type": spec["resources"]!["extra"] = spec["resources"]!["app-login"]!.DeepClone(); break;
            case "properties": spec["resources"]!["extra"]!["properties"]!["unknown"] = true; break;
            case "provider": spec["resources"]!["extra"]!["providerRef"] = "other.provider"; break;
            case "delete": spec["resources"]!["extra"]!["lifecycle"] = JsonNode.Parse("""{"deletionPolicy":"delete"}"""u8); break;
            case "different-key": spec["resources"]!["other"] = spec["resources"]!["extra"]!.DeepClone(); spec["resources"]!.AsObject().Remove("extra"); break;
            case "pair-removal": spec["resources"]!.AsObject().Remove("app-login"); spec["components"]!.AsObject().Clear(); break;
            case "all-removal": spec["resources"]!.AsObject().Clear(); spec["components"]!.AsObject().Clear(); break;
            case "dangling-reference": spec["resources"]!.AsObject().Remove("db"); break;
        }
        var history = await ReuseHistory(scenario.Connection); var oid = await DatabaseOid(name);
        var import = await client.ImportAsync(new() { OriginalEnvelope = Google.Protobuf.ByteString.CopyFrom(PostgreSqlPairPlanningTests.Bytes(envelope)) });
        var revision = import.Created?.Revision.Reference ?? import.ExistingEquivalent?.Revision.Reference;
        if (mutation is "properties" or "dangling-reference")
        {
            Assert.Equal(ImportReply.OutcomeOneofCase.InvalidManifest, import.OutcomeCase);
            Assert.Null(revision);
        }
        else
        {
            Assert.NotNull(revision);
            var proposal = new CreatePlanRequest() { EnvironmentId = "pilot", Reference = revision, Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = 3 };
            var plan = await client.CreatePlanAsync(proposal);
            if (mutation == "all-removal")
            {
                Assert.Equal(PlanningStatus.Planned, plan.Status);
                Assert.Empty(plan.Plan.Operations);
                Assert.Empty(plan.Plan.ReusedResources);
                Assert.Equal(new[] { "app-login", "db", "extra" }, plan.Plan.RetainedResources.Select(x => x.ResourceId).Order(StringComparer.Ordinal));
                Assert.All(plan.Plan.RetainedResources, x => Assert.Equal(x.ResourceId == "extra" ? 2 : 1, x.SourceGeneration));
                Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId })).Status);
            }
            else
            {
                Assert.Null(plan.Plan);
                Assert.Equal(PlanningStatus.UnsupportedShape, plan.Status);
            }
        }
        Assert.Equal(history, await ReuseHistory(scenario.Connection)); Assert.Equal(oid, await DatabaseOid(name));
        await using var verify = Context(scenario.Connection);
        Assert.Equal(3, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
        Assert.Equal(3, await verify.DeploymentGenerations.CountAsync());
        await host.StopAsync();
    }

    [Theory]
    [InlineData("reservation", false)]
    [InlineData("reservation", true)]
    [InlineData("missing-source", false)]
    [InlineData("missing-source", true)]
    [InlineData("missing-management", false)]
    [InlineData("foreign-management", false)]
    [InlineData("missing-output", false)]
    [InlineData("corrupt-output", false)]
    [InlineData("missing-management", true)]
    [InlineData("foreign-management", true)]
    [InlineData("missing-output", true)]
    [InlineData("corrupt-output", true)]
    public async Task Retained_original_evidence_refuses_planning_and_execute_without_fallback(string damage, bool accepted)
    {
        var scenario = await Prepare(full: true, render: true); await AccessReady(scenario); await AccessExecute(scenario);
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single()); var client = OperatorTestCredentials.Client(channel);
        var name = "retain_evidence_" + Guid.NewGuid().ToString("N");
        await EstablishRetained(scenario, client, name);
        var revision = await ImportUpdate(client, MixedEnvelope(scenario, 4, name));
        var plan = await UpdatePlan(client, revision, 3, added: true);
        if (accepted)
        {
            Assert.Equal(CommitStatus.Committed, (await client.CommitPlanAsync(new() { PlanId = plan.PlanId })).Status);
        }
        var proposal = new CreatePlanRequest { EnvironmentId = "pilot", Reference = revision, Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = 3 };
        var planner = host.Services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        ValueTask<DurablePlanResult> Direct() => planner.CreateDirectPlanAsync(scenario.Plan.Inputs.Environment,
            ManifestRevisionRef.Create(scenario.Plan.Inputs.Revision.ApplicationRecordId, ManifestRevisionNumber.Create(revision.RevisionNumber)),
            new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(3)), "tester", [], default);
        async Task<Guid[]> PlanIds()
        {
            await using var db = Context(scenario.Connection);
            return await db.DurablePlans.OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync();
        }
        if (!accepted)
        {
            Assert.Equal(DurablePlanStatus.Planned, (await Direct()).Status);
            var malformed = proposal.Clone();
            malformed.Acquisitions = new() { Provisions = { "missing" } };
            Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(malformed)).Status);
        }
        var plans = await PlanIds();
        if (damage == "missing-source")
            await DamageManagementAsync(scenario, "extra", fact => fact with { Generation = 999 });
        else if (damage == "foreign-management")
            await DamageManagementAsync(scenario, "extra", fact => fact with { Member = fact.Member with { Acquisition = fact.Member.Acquisition with { Resource = "foreign" } } });
        else await Sql(scenario.Connection, "SET session_replication_role = replica; " + (damage switch
        {
            "reservation" => "DELETE FROM provider_resource_reservations",
            "missing-management" => "DELETE FROM resource_management WHERE resource_local_id = 'extra'",
            "missing-output" => "DELETE FROM operation_outputs WHERE generation = 2",
            _ => "UPDATE operation_outputs SET payload = '{}' WHERE generation = 2"
        }));
        var history = await ReuseHistory(scenario.Connection); var oid = await DatabaseOid(name);
        if (accepted)
        {
            var result = await client.ExecuteGenerationAsync(new() { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = 4 });
            Assert.Equal(GenerationExecutionStatus.InputUnavailable, result.Status); Assert.Equal(3, result.Progress.AppliedGeneration);
        }
        else
        {
            var reply = await client.CreatePlanAsync(proposal);
            var direct = await Direct();
            Assert.Equal(PlanningStatus.PlanInputUnavailable, reply.Status);
            Assert.Null(reply.Plan);
            Assert.Equal(DurablePlanStatus.PlanInputUnavailable, direct.Status);
            Assert.Null(direct.Plan);
            Assert.Equal(plans, await PlanIds());
        }
        Assert.Equal(history, await ReuseHistory(scenario.Connection)); Assert.Equal(oid, await DatabaseOid(name));
        await host.StopAsync();
    }

}
