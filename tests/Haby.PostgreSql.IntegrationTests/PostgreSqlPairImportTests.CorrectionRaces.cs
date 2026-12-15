using System.Data.Common;
using Haby.Application;
using Haby.Domain;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    [Theory]
    [InlineData("before-transfer")]
    [InlineData("after-transfer")]
    [InlineData("lost-response")]
    public async Task Correction_transaction_faults_preserve_old_authority_or_one_recoverable_commit(string phase)
    {
        var pair = await ExistingPair();
        var setup = await Prepare(pair, PostgreSqlTransportMode.Disable, password: Guid.NewGuid().ToString("N"));
        DurablePlan replacement;
        await using (var arrange = Services(setup.Connection))
        {
            Assert.Equal(DurableExecutionOutcome.Failed, (await arrange.GetRequiredService<DurableGenerationRunner>()
                .RunAsync(setup.Commit.DeploymentId, setup.Commit.Generation, default)).StopOutcome);
            replacement = await ProposePairRevision(arrange, pair, setup.Owner.EnvironmentRecordId, setup.Plan.Inputs.Revision,
                new DeploymentPrecondition.ExpectedGeneration(setup.Commit.Generation));
        }
        var exact = Guid.Parse(replacement.Id.ToString());
        var fault = new CorrectionTransferFault(phase);
        var lost = new CommitResponseFault(exact, afterCommit: phase == "lost-response");
        IInterceptor injected = phase == "lost-response" ? lost : fault;
        await using (var writer = Services(setup.Connection, configure: services => services.AddSingleton<IDbContextFactory<ManifestCatalogDbContext>>(
            new CandidateFaultContextFactory(setup.Connection, injected))))
        {
            var committer = (PostgreSqlDurableDesiredStateCommitter)writer.GetRequiredService<IDurableDesiredStateCommitter>();
            await Assert.ThrowsAsync<IOException>(() => committer.CommitDirectPlanAsync(replacement.Id, "original-committer", default).AsTask());
        }
        Assert.True(phase == "lost-response" ? lost.Triggered : fault.Thrown);
        await using var restart = Services(setup.Connection);
        var replay = (PostgreSqlDurableDesiredStateCommitter)restart.GetRequiredService<IDurableDesiredStateCommitter>();
        await using var verify = await restart.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        if (phase != "lost-response")
        {
            Assert.False(await verify.DeploymentPlanCommits.AnyAsync(x => x.PlanId == exact));
            Assert.Single(await verify.DeploymentGenerations.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.Set<UnusedWorkloadSupersessionRow>().ToArrayAsync());
            Assert.Equal(setup.Staged.Id, (await verify.ProtectedCredentialOwners.AsNoTracking().SingleAsync()).Stage);
            Assert.All(await verify.CurrentResourceManagement.AsNoTracking().ToArrayAsync(), x => Assert.Equal(1, x.SourceGeneration));
            Assert.Equal(1, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
        }
        else
        {
            Assert.Equal("original-committer", (await verify.DeploymentPlanCommits.AsNoTracking().SingleAsync(x => x.PlanId == exact)).ActorId);
        }

        var accepted = Assert.IsType<DurableCommitResult.Committed>(await replay.CommitDirectPlanAsync(replacement.Id, "retry-committer", default)).Commit;
        Assert.Equal(phase == "lost-response" ? "original-committer" : "retry-committer", accepted.ActorId);
        Assert.Equal(2, accepted.Generation.Value);
        Assert.Equal(accepted, Assert.IsType<DurableCommitResult.Committed>(await replay.CommitDirectPlanAsync(replacement.Id, "another-replay", default)).Commit);
        var link = await verify.Set<UnusedWorkloadSupersessionRow>().AsNoTracking().SingleAsync();
        Assert.Equal(Guid.Parse(setup.Commit.DeploymentId.ToString()), link.DeploymentId);
        Assert.Equal(1, link.Generation);
        Assert.Equal(2, link.SuccessorGeneration);
        Assert.Equal(2, await verify.DeploymentGenerations.CountAsync());
        Assert.Equal(2, await verify.DeploymentPlanCommits.CountAsync());
        Assert.Equal(4, await verify.ResourceManagement.CountAsync());
        Assert.All(await verify.CurrentResourceManagement.AsNoTracking().ToArrayAsync(), x => Assert.Equal(2, x.SourceGeneration));
        var member = replacement.Inputs.Acquisitions.Resources.Single(x => x.Credential is not null);
        Assert.Equal(member.Credential!.Id, (await verify.ProtectedCredentialOwners.AsNoTracking().SingleAsync()).Stage);
        Assert.False(await verify.ProtectedApplicationCredentials.AnyAsync(x => x.Id == setup.Staged.Id));
        using var missing = await restart.GetRequiredService<IProtectedApplicationCredentialIntake>().ResolveStagedAsync(setup.Staged, setup.Owner, default);
        Assert.Null(missing);
        Assert.Null((await restart.GetRequiredService<DurableGenerationRunner>().RunAsync(accepted.DeploymentId, accepted.Generation, default)).StopOutcome);
        await DeliveredConnection(restart, new(setup.Connection, accepted, replacement, setup.Owner, member.Credential, member.ImportGroupId!.Value), pair);
    }

    private sealed class CorrectionTransferFault(string phase) : DbCommandInterceptor
    {
        public bool Thrown { get; private set; }
        private bool Transfer(DbCommand command) => !Thrown && command.CommandText.StartsWith("UPDATE protected_application_credential_owners", StringComparison.Ordinal);
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (phase == "before-transfer" && Transfer(command)) { Thrown = true; throw new IOException("Injected before authority transfer."); }
            return ValueTask.FromResult(result);
        }
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (phase == "after-transfer" && Transfer(command)) { Thrown = true; throw new IOException("Injected after authority transfer."); }
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData("competing-corrections")]
    [InlineData("old-commit-race")]
    [InlineData("other-operation-active")]
    [InlineData("verification-active")]
    [InlineData("late-verification")]
    [InlineData("finished-uncertain")]
    [InlineData("correction-fences-begin")]
    [InlineData("cross-revision-competing-corrections")]
    [InlineData("cross-revision-old-commit-race")]
    public async Task Explicit_correction_serializes_pending_ownership_execution_and_commit(string scenario)
    {
        var pair = await ExistingPair();
        if (scenario is "other-operation-active" or "verification-active" or "late-verification" or "finished-uncertain" or "correction-fences-begin")
        {
            var setup = await Prepare(pair, PostgreSqlTransportMode.Disable);
            await ActiveCorrectionCase(setup, pair, scenario);
            return;
        }

        var (catalog, environment, revision) = await PrepareCatalog(PostgreSqlTransportMode.Disable, null, null);
        await using var first = Services(catalog);
        await using var second = Services(catalog);
        var original = await ProposePairRevision(first, pair, environment, revision);
        var next = scenario.StartsWith("cross-revision-", StringComparison.Ordinal) ? await CorrectedRevision(first, revision) : revision;
        var replacement = await ProposePairRevision(second, pair, environment, next);
        var rival = scenario.EndsWith("competing-corrections", StringComparison.Ordinal)
            ? await ProposePairRevision(first, pair, environment, next) : original;
        var firstCommitter = (PostgreSqlDurableDesiredStateCommitter)first.GetRequiredService<IDurableDesiredStateCommitter>();
        var secondCommitter = (PostgreSqlDurableDesiredStateCommitter)second.GetRequiredService<IDurableDesiredStateCommitter>();
        var results = await Task.WhenAll(firstCommitter.CommitDirectPlanAsync(rival.Id, "first", default).AsTask(),
            secondCommitter.CommitDirectPlanAsync(replacement.Id, "second", default).AsTask());
        var winner = Assert.Single(results.OfType<DurableCommitResult.Committed>()).Commit;
        Assert.Equal(PlanCommitStaleReason.DeploymentPreconditionChanged,
            Assert.Single(results.OfType<DurableCommitResult.PlanStale>()).Reason);
        var chosen = winner.PlanId == replacement.Id ? replacement : rival;
        var loser = winner.PlanId == replacement.Id ? rival : replacement;
        Assert.Equal(chosen.Id, winner.PlanId);
        Assert.Equal(chosen.Inputs.Revision, (await firstCommitter.FindGenerationAsync(winner.DeploymentId, winner.Generation, default))!.Inputs.Revision);
        await using var db = await first.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var active = chosen.Inputs.Acquisitions.Resources.Single(x => x.Credential is not null);
        var excluded = loser.Inputs.Acquisitions.Resources.Single(x => x.Credential is not null);
        Assert.Equal(active.Credential!.Id, (await db.ProtectedCredentialOwners.AsNoTracking().SingleAsync()).Stage);
        Assert.Equal(Guid.Parse(chosen.Id.ToString()), (await db.DeploymentPlanCommits.AsNoTracking().SingleAsync()).PlanId);
        using var unavailable = await first.GetRequiredService<IProtectedApplicationCredentialIntake>().ResolveStagedAsync(
            excluded.Credential!, new(environment, loser.Inputs.Revision.ApplicationRecordId, excluded.Resource), default);
        Assert.Null(unavailable);
        Assert.Empty(await db.Set<UnusedWorkloadSupersessionRow>().ToArrayAsync());
    }

    private async Task ActiveCorrectionCase(Setup setup, Pair pair, string scenario)
    {
        await using var services = Services(setup.Connection);
        var replacement = await ProposePairRevision(services, pair, setup.Owner.EnvironmentRecordId, setup.Plan.Inputs.Revision,
            new DeploymentPrecondition.ExpectedGeneration(setup.Commit.Generation));
        var committer = (PostgreSqlDurableDesiredStateCommitter)services.GetRequiredService<IDurableDesiredStateCommitter>();
        if (scenario == "correction-fences-begin")
        {
            await CorrectionFencesBegin(setup, replacement);
            return;
        }
        if (scenario is "verification-active" or "late-verification")
        {
            var pause = new PauseVerification();
            await using var running = Services(setup.Connection, pause);
            var task = running.GetRequiredService<DurableGenerationRunner>().RunAsync(setup.Commit.DeploymentId, setup.Commit.Generation, default).AsTask();
            try
            {
                await pause.Ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                if (scenario == "late-verification")
                {
                    // A second executor can close the exact read-only attempts while the first
                    // verifier is physically paused. Its late observation must not publish.
                    var journal = services.GetRequiredService<IDurableOperationJournal>();
                    foreach (var node in setup.Plan.Graph.Nodes)
                    {
                        var key = setup.Key with { OperationId = node.Id };
                        var operation = (await journal.FindAsync(key, default))!;
                        Assert.True(await journal.TryFinalizeFailureAsync(key, operation.AttemptId!.Value, DurableOperationState.Failed,
                            DurableOperationReason.Conflict, DateTimeOffset.UtcNow, default));
                    }
                    var commit = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(replacement.Id, "correcting", default)).Commit;
                    pause.Release.TrySetResult();
                    Assert.NotEqual(DurableExecutionOutcome.Succeeded, (await task).StopOutcome);
                    await AssertDirectCorrection(services, setup, replacement, commit);
                    await using var check = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                    Assert.Empty(await check.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
                    Assert.Empty(await check.OperationOutputs.AsNoTracking().ToArrayAsync());
                    var oldVersion = Guid.Parse(setup.Staged.Reference.SecretVersionId.ToString());
                    var newVersion = Guid.Parse(replacement.Inputs.Acquisitions.Resource(setup.Owner.ResourceLocalId).Credential!.Reference.SecretVersionId.ToString());
                    Assert.False(await check.SecretVersions.AsNoTracking().AnyAsync(x => x.Id == oldVersion || x.Id == newVersion));
                    Assert.Null((await check.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                    return;
                }
                Assert.IsNotType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(replacement.Id, "blocked", default));
            }
            finally { pause.Release.TrySetResult(); await task; }
        }
        else
        {
            // Catalog journal control: the non-credential database operation alone must block the coupled pair.
            var node = setup.Plan.Graph.Nodes.Single(x => x.ResourceId.Value == "db");
            var key = new DurableOperationKey(setup.Commit.DeploymentId, setup.Commit.Generation, node.Id);
            var journal = services.GetRequiredService<IDurableOperationJournal>();
            var begin = Assert.IsType<DurableBeginAttemptResult.Started>(await journal.TryBeginAttemptAsync(key, DateTimeOffset.UtcNow, default));
            Assert.IsType<DurableMarkerResult.Committed>(await journal.TryCommitDispatchMarkerAsync(key, begin.AttemptId, DateTimeOffset.UtcNow, default));
            if (scenario == "finished-uncertain")
            {
                Assert.True(await journal.TryRecoverDispatchingAsync(key, DateTimeOffset.UtcNow, default));
                var uncertain = Assert.Single(await journal.FindAttemptsAsync(key, default));
                Assert.NotNull(uncertain.FinishedAt);
                Assert.Equal(DurableAttemptOutcome.Uncertain, uncertain.Outcome);
            }
            Assert.IsNotType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(replacement.Id, "blocked", default));
        }
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Empty(await verify.Set<UnusedWorkloadSupersessionRow>().AsNoTracking().ToArrayAsync());
        Assert.Equal(setup.Staged.Id, (await verify.ProtectedCredentialOwners.AsNoTracking().SingleAsync()).Stage);
        Assert.Equal(1, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
    }

    private sealed class PauseVerification : IPostgreSqlImportFaultHooks
    {
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask AfterVerificationAsync(CancellationToken token)
        { Ready.TrySetResult(); await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), token); }
    }

    private async Task CorrectionFencesBegin(Setup setup, DurablePlan replacement)
    {
        var pause = new PauseOwnerTransfer();
        var gate = new ObserveImportGate(setup.Owner);
        await using var writer = Services(setup.Connection, configure: s => s.AddSingleton<IDbContextFactory<ManifestCatalogDbContext>>(new CorrectionFactory(setup.Connection, pause)));
        await using var reader = Services(setup.Connection, configure: s => s.AddSingleton<IDbContextFactory<ManifestCatalogDbContext>>(new CorrectionFactory(setup.Connection, gate)));
        var commit = ((PostgreSqlDurableDesiredStateCommitter)writer.GetRequiredService<IDurableDesiredStateCommitter>()).CommitDirectPlanAsync(replacement.Id, "winner", default).AsTask();
        Task<DurableBeginAttemptResult>? begin = null;
        try
        {
            await pause.Ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
            begin = reader.GetRequiredService<IDurableOperationJournal>().TryBeginAttemptAsync(setup.Key, DateTimeOffset.UtcNow, default).AsTask();
            await gate.Ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(begin.IsCompleted);
        }
        finally { pause.Release.TrySetResult(); }
        var accepted = Assert.IsType<DurableCommitResult.Committed>(await commit).Commit;
        Assert.NotNull(begin);
        Assert.IsNotType<DurableBeginAttemptResult.Started>(await begin);
        await using var verify = Services(setup.Connection);
        await AssertDirectCorrection(verify, setup, replacement, accepted);
        await using var db = await verify.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Empty(await db.DurableOperationAttempts.AsNoTracking().Where(x => x.Generation == setup.Commit.Generation.Value).ToArrayAsync());
    }

    private static async Task AssertDirectCorrection(ServiceProvider services, Setup prior, DurablePlan target, DurablePlanCommit accepted)
    {
        Assert.Equal(prior.Commit.DeploymentId, accepted.DeploymentId);
        Assert.Equal(2, accepted.Generation.Value);
        Assert.Equal(target.Id, accepted.PlanId);
        await using var db = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var current = await db.ApplicationDeployments.AsNoTracking().SingleAsync();
        Assert.Equal(2, current.DesiredGeneration);
        var replacement = target.Inputs.Acquisitions.Resource(prior.Owner.ResourceLocalId);
        var owner = await db.ProtectedCredentialOwners.AsNoTracking().SingleAsync();
        Assert.Equal(replacement.Credential!.Id, owner.Stage);
        Assert.Equal(replacement.ImportGroupId, owner.Request);
        var link = await db.Set<UnusedWorkloadSupersessionRow>().AsNoTracking().SingleAsync();
        Assert.Equal(current.Id, link.DeploymentId);
        Assert.Equal(1, link.Generation);
        Assert.Equal(2, link.SuccessorGeneration);
    }

    private sealed class CorrectionFactory(string connection, params IInterceptor[] interceptors) : IDbContextFactory<ManifestCatalogDbContext>
    {
        public ManifestCatalogDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(connection).AddInterceptors(interceptors).Options);
    }
    private sealed class PauseOwnerTransfer : DbCommandInterceptor
    {
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE protected_application_credential_owners", StringComparison.Ordinal))
            { Ready.TrySetResult(); await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken); }
            return result;
        }
    }
    private sealed class ObserveImportGate(ManagedResourceKey owner) : DbCommandInterceptor
    {
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var key = $"haby-import:{Guid.Parse(owner.EnvironmentRecordId.ToString()):N}:{Guid.Parse(owner.ApplicationRecordId.ToString()):N}";
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal) && command.Parameters.Cast<DbParameter>().Any(x => x.Value is string value && value == key))
                Ready.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }
}
