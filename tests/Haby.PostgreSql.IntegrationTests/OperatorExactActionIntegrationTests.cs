using Google.Protobuf;
using Haby.Application;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class OperatorHostIntegrationTests
{
    [Theory]
    [InlineData(OperationState.Pending, false)]
    [InlineData(OperationState.Preparing, false)]
    [InlineData(OperationState.Preparing, true)]
    [InlineData(OperationState.Dispatching, false)]
    [InlineData(OperationState.NeedsAttention, false)]
    [InlineData(OperationState.Succeeded, false)]
    [InlineData(OperationState.Failed, false)]
    public async Task Missing_exact_action_preserves_history_barriers_and_restored_safe_work(OperationState state, bool closedAttempt)
    {
        await using var scenario = await ExecutionScenarioAsync();
        OperationRequest request;
        OperationReply before;
        await using (var host = await StartAsync(scenario.Connection, scenario.CertificatePath))
        {
            using var channel = Channel(host, scenario.Certificate);
            var client = OperatorTestCredentials.Client(channel);
            request = await CommitExecutionAsync(client, scenario.Database);
            if (state == OperationState.Succeeded)
                Assert.Equal(OperationStatus.Succeeded, (await client.ExecuteOperationAsync(request)).Status);
            else if (state != OperationState.Pending)
            {
                var journal = host.Services.GetRequiredService<IDurableOperationJournal>();
                var key = ExecutionKey(request);
                var begun = Assert.IsType<DurableBeginAttemptResult.Started>(await journal.TryBeginAttemptAsync(key, DateTimeOffset.UtcNow, default));
                if (state is OperationState.Dispatching or OperationState.NeedsAttention)
                    Assert.IsType<DurableMarkerResult.Committed>(await journal.TryCommitDispatchMarkerAsync(key, begun.AttemptId, DateTimeOffset.UtcNow, default));
                if (state == OperationState.NeedsAttention)
                    Assert.True(await journal.TryRecoverDispatchingAsync(key, DateTimeOffset.UtcNow, default));
                if (closedAttempt)
                    Assert.True(await journal.TryCloseAttemptBeforeDispatchAsync(key, begun.AttemptId,
                        DurableAttemptOutcome.FailedBeforeDispatch, DurableOperationReason.Connectivity,
                        DateTimeOffset.UtcNow, default));
                if (state == OperationState.Failed)
                    Assert.True(await journal.TryFinalizeFailureAsync(key, begun.AttemptId, DurableOperationState.Failed,
                        DurableOperationReason.InputInvalid, DateTimeOffset.UtcNow, default));
            }
            before = await client.GetOperationAsync(request);
        }
        var keyForInspection = ExecutionKey(request);
        var contexts = scenario.Setup.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var independentJournal = new PostgreSqlDurableOperationJournal(contexts, []);
        async Task<DeploymentExecutionRow?> ReadClaimAsync()
        {
            await using var catalog = await contexts.CreateDbContextAsync();
            var deployment = Guid.Parse(request.DeploymentId);
            return await catalog.DeploymentExecutions.AsNoTracking().SingleOrDefaultAsync(x =>
                x.DeploymentId == deployment && x.Generation == request.Generation);
        }
        DurableOperationAttempt? originalMarker = null;
        if (state == OperationState.Dispatching)
        {
            originalMarker = Assert.Single(await independentJournal.FindAttemptsAsync(keyForInspection, default));
            Assert.Equal(Guid.Parse(Assert.Single(before.Attempts).AttemptId), originalMarker.AttemptId);
            Assert.NotNull(originalMarker.DispatchedAt);
            Assert.Null(originalMarker.FinishedAt);
            Assert.Null(originalMarker.Outcome);
            Assert.Null(await ReadClaimAsync());
            await AssertExecutionCatalog(scenario, exists: false, applied: false, dispatched: 1);
        }

        var noCalls = new NoActionTarget();
        await using (var missing = OperatorHostApplication.Build(Arguments(scenario.Connection, scenario.CertificatePath), services =>
        {
            services.RemoveAll<IDurableActionHandler>().RemoveAll<IDurableActionAdmissionHandler>();
            services.RemoveAll<IProviderConfigurationCodec>().RemoveAll<IProviderDeclarationAdapter>().RemoveAll<IProviderPreflightHandler>()
                .RemoveAll<IProviderConnectionProbe>();
            services.AddSingleton<IPostgreSqlDatabaseCreateTarget>(noCalls);
        }))
        {
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(missing);
            using var channel = Channel(missing, scenario.Certificate);
            var client = OperatorTestCredentials.Client(channel);
            Assert.Equal(before, await client.GetOperationAsync(request));
            var expected = state switch
            {
                OperationState.Pending or OperationState.Preparing => OperationStatus.HandlerUnavailable,
                OperationState.Succeeded => OperationStatus.Succeeded,
                OperationState.Failed => OperationStatus.Failed,
                OperationState.Dispatching => OperationStatus.Blocked,
                _ => OperationStatus.NeedsAttention
            };
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.ExecuteOperationAsync(request).ResponseAsync));
            Assert.All(results, result => Assert.Equal(expected, result.Status));
            Assert.All(results, result => Assert.Equal((int)expected, (int)OperationReply.Parser.ParseFrom(result.ToByteArray()).Status));
            var after = await client.GetOperationAsync(request);
            if (state == OperationState.Dispatching)
            {
                Assert.Equal(before, after);
                Assert.All(results, result => Assert.Equal(before.Operation, result.Operation));
                Assert.Equal(originalMarker, Assert.Single(await independentJournal.FindAttemptsAsync(keyForInspection, default)));
                Assert.Null(await ReadClaimAsync());
                await AssertExecutionCatalog(scenario, exists: false, applied: false, dispatched: 1);
            }
            else Assert.Equal(before, after);
            Assert.Equal(0, noCalls.Calls);
            var binary = Environment.GetEnvironmentVariable("HABY_AOT_CLI_PATH");
            if (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1") Assert.False(string.IsNullOrEmpty(binary));
            if (binary is not null && expected == OperationStatus.HandlerUnavailable)
            {
                Assert.Equal(11, (int)expected);
                foreach (var format in new[] { "text", "json" })
                {
                    var text = await RunNativeCommitCli(binary, missing.Urls.Single(),
                        ["operation", "execute", request.DeploymentId, "1", "db-create"], 2, format);
                    Assert.Contains("handlerUnavailable", text);
                    Assert.DoesNotContain(scenario.Password, text);
                    if (format == "json")
                    {
                        using var json = System.Text.Json.JsonDocument.Parse(text);
                        var snapshot = json.RootElement.GetProperty("data"u8).GetProperty("operation"u8);
                        Assert.Equal(state == OperationState.Pending ? "pending" : "preparing", snapshot.GetProperty("state"u8).GetString());
                        if (closedAttempt) Assert.Equal("connectivity", snapshot.GetProperty("reason"u8).GetString());
                        else Assert.False(snapshot.TryGetProperty("reason"u8, out _));
                        Assert.Equal(before.Operation.AttemptNumber, snapshot.GetProperty("attemptNumber"u8).GetInt64());
                    }
                }
                Assert.Equal(after, await client.GetOperationAsync(request));
            }
        }
        await using (var restored = await StartAsync(scenario.Connection, scenario.CertificatePath))
        {
            using var channel = Channel(restored, scenario.Certificate);
            var client = OperatorTestCredentials.Client(channel);
            var result = await client.ExecuteOperationAsync(request);
            Assert.Equal(state switch
            {
                OperationState.Dispatching => OperationStatus.DispatchUncertain,
                OperationState.NeedsAttention => OperationStatus.NeedsAttention,
                OperationState.Failed => OperationStatus.Failed,
                _ => OperationStatus.Succeeded
            }, result.Status);
            if (state == OperationState.Dispatching)
            {
                Assert.Equal(before.Operation, result.Operation);
                Assert.Equal(before, await client.GetOperationAsync(request));
                var current = await independentJournal.FindAsync(keyForInspection, default);
                Assert.NotNull(current);
                Assert.Equal(DurableOperationState.Dispatching, current.State);
                Assert.Equal(originalMarker!.AttemptId, current.AttemptId);
                Assert.Equal(originalMarker, Assert.Single(await independentJournal.FindAttemptsAsync(keyForInspection, default)));
                var claim = await ReadClaimAsync();
                Assert.NotNull(claim);
                Assert.Null(claim.ReleasedAt);
            }
        }
        await AssertExecutionCatalog(scenario,
            exists: state is OperationState.Pending or OperationState.Preparing or OperationState.Succeeded,
            applied: state is OperationState.Pending or OperationState.Preparing or OperationState.Succeeded,
            dispatched: state is OperationState.Failed ? 0 : 1);
    }

    private sealed class NoActionTarget : IPostgreSqlDatabaseCreateTarget
    {
        public int Calls;
        public ValueTask<PostgreSqlDatabaseOutput?> ReadDatabaseEvidenceAsync(PostgreSqlDatabaseCreateInput input, CancellationToken cancellationToken)
        { throw new InvalidOperationException("Unexpected evidence read."); }
        public ValueTask<PostgreSqlDatabaseAbsenceOutcome> CheckDatabaseAbsentAsync(PostgreSqlDatabaseCreateInput input,
            CancellationToken cancellationToken)
        { Interlocked.Increment(ref Calls); throw new InvalidOperationException(); }
        public ValueTask<PostgreSqlDatabaseCreateDispatchOutcome> DispatchCreateAsync(PostgreSqlDatabaseCreateInput input,
            CancellationToken cancellationToken)
        { Interlocked.Increment(ref Calls); throw new InvalidOperationException(); }
    }
}
