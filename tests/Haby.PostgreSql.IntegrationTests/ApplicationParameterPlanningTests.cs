using System.Data.Common;
using System.Text;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public async Task Direct_plan_freezes_parameter_inputs_and_rejects_late_assignment_without_execution()
    {
        var setup = await PrepareCommitAsync();
        var reads = new ParameterAssignmentReads();
        await using var first = Services(setup.Connection, setup.Time, commandInterceptor: reads);
        var declaration = JsonNode.Parse(Envelope)!;
        declaration["applicationVersion"] = "2";
        var spec = declaration["manifest"]!["spec"]!;
        spec["parameters"] = JsonNode.Parse("""
            {"label":{"type":"string","defaultExpression":"{{ environment.key }}/{{ application.id }}"},
             "unused":{"type":"string"}}
            """u8);
        spec["components"] = JsonNode.Parse("""
            {"api":{"documents":{"settings":{
              "format":"json","fileName":"settings.json","template":{},
              "parameterProjections":[{"parameterRef":"label","path":"/Label"}]
            }}}}
            """u8);
        var revision = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
            first.GetRequiredService<IManifestImportStore>(), Catalog, setup.Time)
            .ExecuteAsync(Encoding.UTF8.GetBytes(declaration.ToJsonString()), "author")).ManifestRevisionRef;

        var planner = first.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        async Task<DurablePlan> Propose(ManifestRevisionRef reference)
        {
            var before = reads.Count;
            var result = await planner.CreateDirectPlanAsync(setup.Environment, reference,
                new DeploymentPrecondition.ExpectedAbsence(), "operator", [], default, mode: DeploymentAdmissionMode.ResourceOnly);
            Assert.Equal(DurablePlanStatus.Planned, result.Status);
            Assert.Equal(1, reads.Count - before);
            return Assert.IsType<DurablePlan>(result.Plan);
        }

        var proposed = await Propose(revision);
        var frozen = proposed.Inputs.Configuration!;
        var initial = Assert.Single(frozen.Parameters!.Values);
        Assert.Equal(new ConfigurationString("pilot/operator-example"), initial.Value);
        Assert.Equal(ApplicationParameterOrigin.ApplicationDefault, initial.Origin);
        Assert.Empty(frozen.Parameters.Dependencies);
        Assert.Equal(DurablePlanCurrentStatus.Current, await planner.CheckPlanAsync(proposed.Id, default));

        declaration["applicationVersion"] = "3";
        for (var index = 0; index < 12; index++)
            spec["parameters"]![$"p{index}"] = JsonNode.Parse("""{"type":"integer","default":1}"""u8);
        var larger = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
            first.GetRequiredService<IManifestImportStore>(), Catalog, setup.Time)
            .ExecuteAsync(Encoding.UTF8.GetBytes(declaration.ToJsonString()), "author")).ManifestRevisionRef;
        Assert.Equal(initial, Assert.Single((await Propose(larger)).Inputs.Configuration!.Parameters!.Values));

        var label = new ApplicationParameterKey(null, ManifestLocalId.Create("label"));
        var unused = new ApplicationParameterKey(null, ManifestLocalId.Create("unused"));
        static ApplicationParameterMutation Apply(ApplicationParameterKey key, string value) =>
            new ApplicationParameterMutation.Apply(new Dictionary<ApplicationParameterKey, ConfigurationValue> { [key] = new ConfigurationString(value) });

        var pause = new ConfigSavePause();
        var wait = new ConfigLockSignal("pg_advisory_xact_lock_shared(", "haby-parameters:");
        var contender = new PostgreSqlDurableDesiredStateCommitter(new ConfigFactory(setup.Connection, wait),
            planner, setup.Time, first.GetRequiredService<DurableOperationSerialization>());
        var writer = new PostgreSqlApplicationParameterAssignmentStore(new ConfigFactory(setup.Connection, pause));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var audit = new AssignmentAudit("independent-writer", setup.Time.GetUtcNow(), revision);
        var pendingWrite = writer.ChangeAsync(setup.Environment, revision.ApplicationRecordId, Apply(label, "assigned"),
            new AssignmentPrecondition.ExpectedAbsence(), audit, limit.Token).AsTask();
        Task<DurableCommitResult>? pendingCommit = null;
        try
        {
            await pause.Entered.Task.WaitAsync(limit.Token);
            pendingCommit = contender.CommitDirectPlanAsync(proposed.Id, "stale", limit.Token).AsTask();
            await wait.Entered.Task.WaitAsync(limit.Token);
            await ObserveConfigurationLockWait(setup.Connection, pause.BackendPid, wait.BackendPid, pendingCommit, "ShareLock", limit.Token);
        }
        finally
        {
            pause.Resume.TrySetResult();
            if (pendingCommit is not null) await Task.WhenAll(pendingWrite, pendingCommit);
            else await pendingWrite;
        }
        var written = await pendingWrite;
        Assert.Equal(ApplicationParameterStatus.Created, written.Status);
        Assert.IsType<DurableCommitResult.PlanStale>(await pendingCommit!);
        Assert.Equal(DurablePlanCurrentStatus.PlanStale, await planner.CheckPlanAsync(proposed.Id, default));

        await using var restarted = Services(setup.Connection, setup.Time);
        var freshPlanner = restarted.GetRequiredService<IDurableDeploymentPlanner>();
        Assert.Equal(proposed, await freshPlanner.FindPlanAsync(proposed.Id, default));
        var assigned = await Propose(revision);
        Assert.Equal(new ConfigurationString("assigned"), Assert.Single(assigned.Inputs.Configuration!.Parameters!.Values).Value);
        Assert.Equal(ApplicationParameterOrigin.ApplicationAssignment, Assert.Single(assigned.Inputs.Configuration.Parameters.Values).Origin);
        var store = new PostgreSqlApplicationParameterAssignmentStore(new ConfigFactory(setup.Connection));
        ValueTask<ApplicationParameterWriteResult> Change(ApplicationParameterMutation operation, ApplicationParameterWriteResult last) =>
            store.ChangeAsync(setup.Environment, revision.ApplicationRecordId, operation,
                new AssignmentPrecondition.ExpectedConcurrencyToken(last.Token!), audit, default);
        written = await Change(Apply(unused, "irrelevant"), written);
        Assert.Equal(ApplicationParameterStatus.Updated, written.Status);
        Assert.Equal(DurablePlanCurrentStatus.Current, await freshPlanner.CheckPlanAsync(assigned.Id, default));
        Assert.Equal(assigned.Fingerprint, (await Propose(revision)).Fingerprint);

        written = await Change(Apply(label, "changed"), written);
        Assert.Equal(DurablePlanCurrentStatus.PlanStale, await freshPlanner.CheckPlanAsync(assigned.Id, default));
        var changed = await Propose(revision);
        written = await Change(new ApplicationParameterMutation.Reset(label), written);
        Assert.Equal(ApplicationParameterStatus.Updated, written.Status);
        var committer = ConfigurationCommitter(restarted);
        Assert.IsType<DurableCommitResult.PlanStale>(await committer.CommitDirectPlanAsync(changed.Id, "stale", default));

        var current = await Propose(revision);
        Assert.Equal(proposed.Fingerprint, current.Fingerprint);
        var accepted = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(current.Id, "accept", default)).Commit;
        written = await Change(Apply(label, "pending-next-plan"), written);
        Assert.Equal(ApplicationParameterStatus.Updated, written.Status);
        var persisted = (await committer.FindGenerationAsync(accepted.DeploymentId, accepted.Generation, default))!;
        Assert.Equal(current.Inputs, persisted.Inputs);
        Assert.Equal(accepted, Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(current.Id, "replay", default)).Commit);
        var execution = new PostgreSqlDeploymentExecutionAdmission(new ConfigFactory(setup.Connection), setup.Time,
            restarted.GetRequiredService<DurableActionRegistry>());
        Assert.Equal(DeploymentExecutionAdmissionStatus.Unavailable,
            (await execution.AdmitAsync(accepted.DeploymentId, accepted.Generation, "execute", default)).Status);
        var journal = restarted.GetRequiredService<IDurableOperationJournal>();
        Assert.IsType<DurableBeginAttemptResult.Terminal>(await journal.TryBeginAttemptAsync(
            new(accepted.DeploymentId, accepted.Generation, Assert.Single(current.Graph.Nodes).Id), setup.Time.GetUtcNow(), default));
        Assert.False(await journal.TryCompleteGenerationAsync(accepted.DeploymentId, accepted.Generation,
            restarted.GetRequiredService<DurableActionAdmission>(), default));
        await using var verify = new ConfigFactory(setup.Connection).CreateDbContext();
        Assert.Empty(await verify.DeploymentExecutions.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.OperationOutputs.AsNoTracking().ToArrayAsync());
        Assert.Null((await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
    }

    private sealed class ParameterAssignmentReads : DbCommandInterceptor
    {
        private int count;
        internal int Count => Volatile.Read(ref count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM application_parameter_assignments", StringComparison.Ordinal))
                Interlocked.Increment(ref count);
            return ValueTask.FromResult(result);
        }
    }
}
