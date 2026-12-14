using System.Text;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Xunit;

namespace Haby.Application.Tests;

public class DesiredStateTests
{
    private static readonly ManifestContractCatalog Catalog = new(
        [new ResourceTypeDefinition(ResourceTypeId.Create("example.resource/v1"), """{"type":"object"}""")],
        [], [new OutputContractDefinition(OutputContractId.Create("example.output/v1"))], []);

    [Fact]
    public async Task Import_plan_and_commit_are_separate_and_execute_no_provider()
    {
        var fixture = await Fixture.Create();
        Assert.Empty(fixture.Desired.Deployments);
        var plan = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedAbsence());
        Assert.Empty(fixture.Desired.Deployments);
        Assert.Equal([fixture.First.ApplicationRecordId], plan.DependencyOrder);
        Assert.Equal("provider-1", Assert.Single(plan.Inputs.Providers).Resolution.ProviderInstanceId);
        var commit = fixture.Commit(plan);
        Assert.Equal(1, commit.Generation.Value);
        Assert.False(commit.NoOp);
        var deployment = Assert.Single(fixture.Desired.Deployments);
        Assert.Null(deployment.AppliedGeneration);
        var generation = Assert.Single(fixture.Desired.Generations);
        Assert.Equal(fixture.First, generation.ManifestRevisionRef);
        Assert.Equal(plan.Inputs, generation.Inputs);
        Assert.Equal(DesiredPresence.Present, generation.Presence);
    }

    [Fact]
    public async Task Stale_intent_wins_over_stale_plan_and_changes_nothing()
    {
        var fixture = await Fixture.Create();
        var one = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedAbsence());
        var two = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedAbsence());
        fixture.Commit(one);
        fixture.Desired.SetProviderAlias(fixture.Environment.RecordId, ProviderAlias.Create("main"),
            new ProviderResolution("provider-2", 2, "fake-v2"));
        var stale = Assert.IsType<CommitDesiredStateResult.PreconditionChanged>(fixture.Desired.Commit(two.Id, "actor"));
        Assert.Equal(1, stale.ActualGeneration?.Value);
        Assert.Single(fixture.Desired.Generations);
        Assert.IsType<CheckpointPlanResult.PreconditionChanged>(fixture.Propose(fixture.First, new DeploymentPrecondition.ExpectedAbsence()));
    }

    [Fact]
    public async Task Changed_alias_stales_plan_and_replan_pins_new_resolution()
    {
        var fixture = await Fixture.Create();
        var original = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedAbsence());
        fixture.Desired.SetProviderAlias(fixture.Environment.RecordId, ProviderAlias.Create("main"),
            new ProviderResolution("provider-2", 2, "fake-v2"));
        Assert.IsType<CommitDesiredStateResult.PlanStale>(fixture.Desired.Commit(original.Id, "actor"));
        Assert.Empty(fixture.Desired.Deployments);
        var replacement = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedAbsence());
        Assert.Equal("provider-1", Assert.Single(original.Inputs.Providers).Resolution.ProviderInstanceId);
        Assert.Equal("provider-2", Assert.Single(replacement.Inputs.Providers).Resolution.ProviderInstanceId);
        fixture.Commit(replacement);
        Assert.Equal("provider-2", Assert.Single(Assert.Single(fixture.Desired.Generations).Inputs.Providers)
            .Resolution.ProviderInstanceId);
    }

    [Fact]
    public async Task Equivalent_state_is_no_op_but_revision_or_resolution_change_advances_generation()
    {
        var fixture = await Fixture.Create();
        var first = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedAbsence());
        fixture.Commit(first);
        var repeat = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(1)));
        Assert.True(fixture.Commit(repeat).NoOp);
        Assert.Single(fixture.Desired.Generations);
        fixture.Desired.SetProviderAlias(fixture.Environment.RecordId, ProviderAlias.Create("main"),
            new ProviderResolution("provider-1", 2, "fake-v1"));
        var changedInput = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(1)));
        Assert.Equal(2, fixture.Commit(changedInput).Generation.Value);
        var changedRevision = fixture.Plan(fixture.Second, new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(2)));
        Assert.Equal(3, fixture.Commit(changedRevision).Generation.Value);
        Assert.Equal(3, fixture.Desired.Generations.Count);
        Assert.All(fixture.Desired.Deployments, deployment => Assert.Null(deployment.AppliedGeneration));
    }

    [Fact]
    public async Task Concurrent_apply_and_retry_return_one_commit_even_with_another_plan()
    {
        var fixture = await Fixture.Create();
        var first = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedAbsence());
        var alternate = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedAbsence());
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() =>
            Assert.IsType<CommitDesiredStateResult.Committed>(fixture.Desired.Commit(first.Id, "actor")).Commit)));
        Assert.All(results, result => Assert.Equal(results[0], result));
        Assert.Equal(results[0], fixture.Commit(first));
        Assert.IsType<CommitDesiredStateResult.PreconditionChanged>(fixture.Desired.Commit(alternate.Id, "actor"));
        Assert.Single(fixture.Desired.Generations);
    }

    [Fact]
    public async Task Invalid_ownership_and_unresolved_dependencies_fail_closed()
    {
        var fixture = await Fixture.Create();
        var other = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await fixture.Import.ExecuteAsync(
            Payload("other", "1", ""), "actor"));
        Assert.IsType<CheckpointPlanResult.RevisionNotOwnedByApplication>(fixture.Desired.Plan(
            fixture.Environment.RecordId, fixture.First.ApplicationRecordId, other.ManifestRevisionRef,
            new DeploymentPrecondition.ExpectedAbsence(), "actor"));
        var missing = await Fixture.Create(addAlias: false);
        Assert.IsType<CheckpointPlanResult.ProviderAliasNotResolved>(missing.Propose(missing.First, new DeploymentPrecondition.ExpectedAbsence()));
        Assert.Empty(missing.Desired.Deployments);
        var external = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await fixture.Import.ExecuteAsync(
            Payload("example", "3", "\"components\":{\"consumer\":{\"bindings\":{\"remote\":{\"target\":{\"kind\":\"application-export\",\"applicationId\":\"other\",\"exportRef\":\"data\",\"contract\":\"example.output/v1\"}}}}}"), "actor"));
        Assert.IsType<CheckpointPlanResult.UnsupportedDependency>(fixture.Propose(external.ManifestRevisionRef, new DeploymentPrecondition.ExpectedAbsence()));
        Assert.Empty(fixture.Desired.Deployments);
    }

    [Fact]
    public async Task Cancellation_before_commit_and_returned_snapshot_mutation_change_nothing()
    {
        var fixture = await Fixture.Create();
        var plan = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedAbsence());
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => fixture.Desired.Commit(plan.Id, "actor", source.Token));
        Assert.Empty(fixture.Desired.Deployments);
        Assert.Throws<NotSupportedException>(() => ((IList<ResolvedProviderAlias>)plan.Inputs.Providers)[0] =
            new ResolvedProviderAlias(ProviderAlias.Create("main"), new ProviderResolution("changed", 1, "fake")));
        var committed = fixture.Commit(plan);
        Assert.Equal("provider-1", Assert.Single(Assert.Single(fixture.Desired.Generations).Inputs.Providers)
            .Resolution.ProviderInstanceId);
        Assert.Equal(committed, Assert.IsType<CommitDesiredStateResult.Committed>(
            fixture.Desired.Commit(plan.Id, "actor", source.Token)).Commit);
    }

    [Fact]
    public async Task Unknown_environment_change_set_and_plan_have_distinct_results()
    {
        var fixture = await Fixture.Create();
        Assert.IsType<CheckpointPlanResult.EnvironmentNotFound>(fixture.Desired.Plan(
            EnvironmentRecordId.New(), fixture.First.ApplicationRecordId, fixture.First,
            new DeploymentPrecondition.ExpectedAbsence(), "actor"));
        Assert.IsType<CommitDesiredStateResult.PlanNotFound>(fixture.Desired.Commit(DeploymentPlanId.New(), "actor"));
        Assert.Empty(fixture.Desired.Deployments);
        Assert.Empty(fixture.Desired.Generations);
    }

    [Fact]
    public async Task Wrong_expected_generation_is_stale_during_plan_and_commit()
    {
        var fixture = await Fixture.Create();
        var initial = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedAbsence());
        fixture.Commit(initial);
        var atPlan = Assert.IsType<CheckpointPlanResult.PreconditionChanged>(fixture.Propose(fixture.Second,
            new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(2))));
        Assert.Equal(1, atPlan.ActualGeneration?.Value);

        var pendingPlan = fixture.Plan(fixture.Second,
            new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(1)));
        var advancing = fixture.Plan(fixture.Second,
            new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(1)));
        fixture.Commit(advancing);
        var atCommit = Assert.IsType<CommitDesiredStateResult.PreconditionChanged>(
            fixture.Desired.Commit(pendingPlan.Id, "actor"));
        Assert.Equal(2, atCommit.ActualGeneration?.Value);
        Assert.Equal(2, fixture.Desired.Generations.Count);
    }

    [Fact]
    public async Task Rollback_to_earlier_revision_creates_a_new_generation()
    {
        var fixture = await Fixture.Create();
        var first = fixture.Plan(fixture.First, new DeploymentPrecondition.ExpectedAbsence());
        fixture.Commit(first);
        var second = fixture.Plan(fixture.Second,
            new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(1)));
        fixture.Commit(second);
        var rollback = fixture.Plan(fixture.First,
            new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(2)));
        var result = fixture.Commit(rollback);
        Assert.Equal(3, result.Generation.Value);
        Assert.Equal([fixture.First, fixture.Second, fixture.First],
            fixture.Desired.Generations.Select(item => item.ManifestRevisionRef));
        Assert.Equal([1L, 2L, 3L], fixture.Desired.Generations.Select(item => item.Generation.Value));
    }

    [Fact]
    public async Task New_value_objects_and_catalog_reject_invalid_inputs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DeploymentGeneration.Create(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => DeploymentGeneration.Create(-1));
        foreach (var value in new[] { "", "Upper", "bad--key", "bad.key", new string('a', 65) })
            Assert.Throws<ArgumentException>(() => EnvironmentId.Create(value));
        var fixture = await Fixture.Create();
        Assert.Throws<ArgumentException>(() => fixture.Desired.AddEnvironment(EnvironmentId.Create("test-env"), "Other"));
        Assert.Throws<ArgumentException>(() => fixture.Desired.SetProviderAlias(fixture.Environment.RecordId,
            ProviderAlias.Create("main"), new ProviderResolution("provider", 0, "fake")));
        Assert.Throws<ArgumentException>(() => fixture.Desired.SetProviderAlias(fixture.Environment.RecordId,
            ProviderAlias.Create("main"), new ProviderResolution("", 1, "fake")));
        Assert.Throws<ArgumentException>(() => fixture.Desired.SetProviderAlias(fixture.Environment.RecordId,
            ProviderAlias.Create("main"), new ProviderResolution("provider", 1, "")));
    }

    [Fact]
    public async Task Planning_inputs_reject_null_provider_entries()
    {
        var fixture = await Fixture.Create();
        Assert.Throws<ArgumentException>(() => new DeploymentPlanningInputs(fixture.Environment.RecordId,
            fixture.Environment.Id, fixture.First, [null!]));
        Assert.Throws<ArgumentException>(() => new DeploymentPlanningInputs(fixture.Environment.RecordId,
            fixture.Environment.Id, fixture.First, [new ResolvedProviderAlias(null!, new ProviderResolution("id", 1, "fake"))]));
        Assert.Throws<ArgumentException>(() => new DeploymentPlanningInputs(fixture.Environment.RecordId,
            fixture.Environment.Id, fixture.First, [new ResolvedProviderAlias(ProviderAlias.Create("main"), null!)]));
    }

    private static byte[] Payload(string application, string version, string additionalSpec) => Encoding.UTF8.GetBytes(
        "{\"applicationVersion\":\"" + version + "\",\"manifest\":{\"apiVersion\":\"haby.dev/v1alpha1\",\"kind\":\"Application\",\"metadata\":{\"id\":\"" + application + "\"},\"spec\":{" +
        "\"resources\":{\"database\":{\"type\":\"example.resource/v1\",\"providerRef\":\"main\",\"properties\":{}}}" +
        (additionalSpec.Length == 0 ? "" : "," + additionalSpec) + "}}}");

    private sealed class Fixture
    {
        private Fixture(InMemoryManifestImportStore revisions, ImportApplicationManifest import,
            InMemoryDesiredStateStore desired, EnvironmentRecord environment, ManifestRevisionRef first,
            ManifestRevisionRef second)
        {
            Revisions = revisions; Import = import; Desired = desired; Environment = environment; First = first; Second = second;
        }
        public InMemoryManifestImportStore Revisions { get; }
        public ImportApplicationManifest Import { get; }
        public InMemoryDesiredStateStore Desired { get; }
        public EnvironmentRecord Environment { get; }
        public ManifestRevisionRef First { get; }
        public ManifestRevisionRef Second { get; }
        public static async Task<Fixture> Create(bool addAlias = true)
        {
            var revisions = new InMemoryManifestImportStore();
            var import = new ImportApplicationManifest(revisions, Catalog, TimeProvider.System);
            var first = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await import.ExecuteAsync(
                Payload("example", "1", ""), "actor")).ManifestRevisionRef;
            var second = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await import.ExecuteAsync(
                Payload("example", "2", ""), "actor")).ManifestRevisionRef;
            var desired = new InMemoryDesiredStateStore(revisions, TimeProvider.System);
            var environment = desired.AddEnvironment(EnvironmentId.Create("test-env"), "Test");
            if (addAlias) desired.SetProviderAlias(environment.RecordId, ProviderAlias.Create("main"),
                new ProviderResolution("provider-1", 1, "fake-v1"));
            return new Fixture(revisions, import, desired, environment, first, second);
        }
        public CheckpointPlanResult Propose(ManifestRevisionRef revision, DeploymentPrecondition precondition) =>
            Desired.Plan(Environment.RecordId, revision.ApplicationRecordId, revision, precondition, "actor");
        public DeploymentPlan Plan(ManifestRevisionRef revision, DeploymentPrecondition precondition) =>
            Assert.IsType<CheckpointPlanResult.Planned>(Propose(revision, precondition)).Plan;
        public CheckpointPlanCommit Commit(DeploymentPlan plan) =>
            Assert.IsType<CommitDesiredStateResult.Committed>(Desired.Commit(plan.Id, "actor")).Commit;
    }
}
