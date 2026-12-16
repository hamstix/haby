using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.PostgreSql;
using Xunit;
using static Haby.PostgreSql.IntegrationTests.PostgreSqlPairPlanningTests;

namespace Haby.PostgreSql.IntegrationTests;

public sealed class IndependentPairPlanningTests
{
    internal static JsonObject TwoPairs()
    {
        var envelope = Example();
        var spec = envelope["manifest"]!["spec"]!;
        spec["resources"]!["db-b"] = spec["resources"]!["db"]!.DeepClone();
        spec["resources"]!["db-b"]!["properties"]!["name"] = "sample_b";
        spec["resources"]!["login-b"] = spec["resources"]!["app-login"]!.DeepClone();
        spec["resources"]!["login-b"]!["properties"]!["databaseRef"] = "db-b";
        spec["components"]!["consumer-b"] = spec["components"]!["worker"]!.DeepClone();
        spec["components"]!["consumer-b"]!["bindings"]!["storage"]!["target"]!["resourceRef"] = "login-b";
        return envelope;
    }

    [Theory]
    [InlineData("existing-db")]
    [InlineData("two-owners")]
    [InlineData("duplicate-name")]
    [InlineData("two-pairs")]
    public void Independent_pair_additions_validate_dependencies_names_and_all_new_groups(string fault)
    {
        var accepted = Declaration(Example()); var envelope = TwoPairs(); var resources = envelope["manifest"]!["spec"]!["resources"]!;
        if (fault == "existing-db") { resources.AsObject().Remove("db-b"); resources["login-b"]!["properties"]!["databaseRef"] = "db"; }
        if (fault == "two-owners") { resources["third-login"] = resources["login-b"]!.DeepClone(); }
        if (fault == "duplicate-name") resources["db-b"]!["properties"]!["name"] = resources["db"]!["properties"]!["name"]!.DeepClone();
        if (fault == "two-pairs")
        {
            resources["db-c"] = resources["db-b"]!.DeepClone(); resources["db-c"]!["properties"]!["name"] = "sample_c";
            resources["login-c"] = resources["login-b"]!.DeepClone(); resources["login-c"]!["properties"]!["databaseRef"] = "db-c";
        }
        var admission = new DurableActionAdmission(new(new IDurableActionAdmissionHandler[]
            { new PostgreSqlDatabaseCreateAdmission(), new PostgreSqlPairResourceAdmission(PostgreSqlApplicationLoginContract.Id) }, [], projection: Projection));
        var target = Inputs(envelope);
        var configuration = PostgreSqlPairPlanningTests.Configuration();
        if (fault == "duplicate-name")
            Assert.False(admission.PlannedNamesAreDistinct(target, Provider, null, []));
        else if (fault == "two-pairs")
        {
            var reuse = accepted.Spec.Resources.Keys.Select(resource =>
                new ResourceReuse(resource, Guid.NewGuid(), 1, new string('B', 64))).ToArray();
            var graph = admission.PlanUpdate(target.Providers.Declaration.Spec, Provider, target, configuration,
                reuse, new(ApplicationDeploymentId.New(), 1, "v2:" + new string('A', 64)));
            Assert.Equal(10, graph.Nodes.Count);
            Assert.Equal(reuse.OrderBy(entry => entry.Resource.Value, StringComparer.Ordinal), graph.ReusedResources);
        }
        else
            Assert.False(admission.CanAddResource(accepted.Spec, target.Providers.Declaration.Spec,
                ManifestLocalId.Create(fault == "two-owners" ? "db-b" : "login-b"), Provider, target, configuration));

    }

    [Theory]
    [InlineData("password")]
    [InlineData("database")]
    [InlineData("extra-node")]
    [InlineData("missing-node")]
    [InlineData("action")]
    public void Complete_new_pair_graph_rejects_crossed_missing_foreign_and_extra_nodes(string fault)
    {
        var inputs = Inputs(TwoPairs()); var config = PostgreSqlPairPlanningTests.Configuration(); var target = Spec(TwoPairs());
        var admission = new DurableActionAdmission(new(new IDurableActionAdmissionHandler[]
            { new PostgreSqlDatabaseCreateAdmission(), new PostgreSqlPairResourceAdmission(PostgreSqlApplicationLoginContract.Id) }, [], projection: Projection));
        var reuse = Spec(Example()).Resources.Keys.Select(r => new ResourceReuse(r, Guid.NewGuid(), 1, new string('B', 64))).ToArray();
        var graph = admission.PlanUpdate(target, Provider, inputs, config, reuse, new(ApplicationDeploymentId.New(), 1, "v2:" + new string('A', 64)));
        var nodes = graph.Nodes.ToList(); var access = nodes.Single(n => n.Id.Value == "login-b-access");
        if (fault == "missing-node") nodes.Remove(access);
        else if (fault == "extra-node") nodes.Add(access with { Id = OperationId.Create("unexpected") });
        else nodes[nodes.IndexOf(access)] = fault == "action" ? access with { Action = access.Action with { ActionContract = OperationContractId.Create("foreign/v1") } } :
            access with { Input = access.Input with { Json = access.Input.Json.Replace(fault == "password" ? "login-b-material" : "db-b-create", fault == "password" ? "app-login-material" : "db-create", StringComparison.Ordinal) } };
        var corrupt = new DurableOperationGraph(nodes, graph.ReusedResources, graph.Baseline);
        Assert.False(new PostgreSqlPairResourceAdmission(PostgreSqlApplicationLoginContract.Id).ValidateGraph(Projection.Select(inputs, ManifestLocalId.Create("login-b")), config, corrupt.Nodes));
    }

    [Fact]
    public void Ambiguous_graph_producer_refuses_without_selecting_first()
    {
        var inputs = Inputs(); var spec = Spec(Example()); var config = PostgreSqlPairPlanningTests.Configuration();
        var graph = Admission().Plan(spec, Provider, inputs, config);
        graph = new DurableOperationGraph(graph.Nodes.Select(n => n.Id.Value == "db-create" ? n with { Action = PostgreSqlDatabaseRestrictAction.RegistrationKey } : n));
        Assert.False(Admission().ValidateCreationGraph(spec, Provider, inputs, config, graph));
    }

    [Fact]
    public void Independent_pair_update_has_only_resource_scoped_five_step_chain_and_original_reuse()
    {
        var accepted = Declaration(Example()); var target = Spec(TwoPairs());
        var inputs = Inputs(TwoPairs()); var configuration = PostgreSqlPairPlanningTests.Configuration();
        var admission = new DurableActionAdmission(new(new IDurableActionAdmissionHandler[]
            { new PostgreSqlDatabaseCreateAdmission(), new PostgreSqlPairResourceAdmission(PostgreSqlApplicationLoginContract.Id) }, [], projection: Projection));
        var original = InputsFor(accepted, inputs);
        Assert.All(accepted.Spec.Resources.Keys, resource =>
            Assert.True(admission.CanReuseResource(accepted.Spec, target, resource, Provider, inputs, configuration, original)));
        Assert.True(admission.CanAddResource(accepted.Spec, target, ManifestLocalId.Create("login-b"), Provider, inputs, configuration));
        var reuse = accepted.Spec.Resources.Keys.Select(r => new ResourceReuse(r, Guid.NewGuid(), 1, new string('B', 64))).ToArray();
        var graph = admission.PlanUpdate(target, Provider, inputs, configuration, reuse,
            new(ApplicationDeploymentId.New(), 1, "v2:" + new string('A', 64)));
        Assert.Equal(new[] { "db-b-create", "db-b-restrict", "login-b-access", "login-b-create", "login-b-material" }, graph.Nodes.Select(n => n.Id.Value));
        Assert.Equal(2, graph.ReusedResources.Count);
        Assert.True(admission.ValidateCreationGraph(target, Provider, inputs, configuration, graph));
        foreach (var n in graph.Nodes)
        {
            Assert.Contains(n.ResourceId.Value, new[] { "db-b", "login-b" });
            Assert.All(n.Dependencies, d => Assert.Contains(d, graph.Nodes.Select(x => x.Id)));
            Assert.All(n.OutputReferences, o => Assert.Contains(o.ProducerOperationId, graph.Nodes.Select(x => x.Id)));
        }
        var material = GeneratedCredentialInputCodec.Decode(graph.Nodes.Single(n => n.Id.Value == "login-b-material").Input)!;
        Assert.Equal(new ManagedResourceKey(inputs.Environment, inputs.Revision.ApplicationRecordId, ManifestLocalId.Create("login-b")), material.Owner);
        Assert.Equal(graph, DurableOperationGraphCodec.Decode(DurableOperationGraphCodec.Encode(graph)));
    }
}
