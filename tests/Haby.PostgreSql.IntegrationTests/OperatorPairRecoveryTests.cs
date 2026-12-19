using Google.Protobuf;
using Grpc.Core;
using Haby.Application;
using Haby.Operator.Contracts;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class OperatorHostIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Production_recovery_assigns_only_standalone_uncertain_Create_and_never_a_pair(bool pair)
    {
        await using var scenario = await ExecutionScenarioAsync();
        OperationRequest request;
        // Only the existing internal lost-confirmation hook is injected. All admissions,
        // executors, target SQL and recovery services are the production registrations.
        await using (var host = await StartExecutionFaultHost(scenario, new ExecutionHooks
        { BeforeSuccess = _ => throw new IOException("Test-only lost confirmation.") }))
        {
            using var channel = Channel(host, scenario.Certificate);
            var client = OperatorTestCredentials.Client(channel);
            if (pair)
            {
                var envelope = PostgreSqlPairPlanningTests.Example();
                envelope["manifest"]!["spec"]!["resources"]!["db"]!["properties"]!["name"] = scenario.Database;
                var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFrom(PostgreSqlPairPlanningTests.Bytes(envelope)) });
                var proposal = new CreatePlanRequest() { EnvironmentId = "pilot", Reference = imported.Created.Revision.Reference, Precondition = PlanningPrecondition.ExpectedAbsence };
                var plan = (await client.CreatePlanAsync(proposal)).Plan;
                Assert.Equal(5, plan.Operations.Count);
                var accepted = await client.CommitPlanAsync(new() { PlanId = plan.PlanId });
                request = new()
                {
                    DeploymentId = accepted.Commit.DeploymentId,
                    Generation = 1,
                    OperationId = Assert.Single(plan.Operations, n => n.ActionContract == PostgreSqlDatabaseCreateAction.Contract.Value).OperationId
                };
            }
            else request = await CommitExecutionAsync(client, scenario.Database);
            await Assert.ThrowsAsync<RpcException>(async () => await client.ExecuteOperationAsync(request));
            Assert.Equal(OperationStatus.DispatchUncertain, (await client.ExecuteOperationAsync(request)).Status);
        }
        Assert.Equal(1L, await ExecutionScalar(scenario.Connection, "SELECT count(*) FROM pg_database WHERE datname = @name",
            c => c.Parameters.AddWithValue("name", scenario.Database)));
        for (var restart = 0; restart < 2; restart++)
        {
            await using var host = await StartAsync(scenario.Connection, scenario.CertificatePath);
            using var channel = Channel(host, scenario.Certificate);
            var client = OperatorTestCredentials.Client(channel);
            var operation = await client.GetOperationAsync(request);
            var attempt = Assert.Single(operation.Attempts);
            Assert.Equal(!pair && restart == 1 ? OperationAttemptOutcome.Uncertain : OperationAttemptOutcome.Unspecified,
                attempt.Outcome);
            var before = await RecoveryCatalog(scenario);
            var preview = await client.InspectProvisionRecoveryAsync(request);
            Assert.Equal(ProvisionRecoveryOutcome.Found, preview.Status);
            Assert.Equal(pair ? ProvisionDecisionBasis.Unspecified : ProvisionDecisionBasis.OperatorAccepted, preview.Inspection.PermittedDecision);
            Assert.Equal(!pair, preview.Inspection.HasObservationId);
            Assert.Equal(before, await RecoveryCatalog(scenario));
            var assignment = new ProvisionRecoveryDecisionRequest
            {
                Key = request,
                EnvironmentRecordId = operation.Operation.EnvironmentRecordId,
                ExpectedAttemptId = attempt.AttemptId,
                ObservationId = preview.Inspection.HasObservationId ? preview.Inspection.ObservationId : new string('0', 64),
                Acknowledged = true,
                Basis = ProvisionDecisionBasis.OperatorAccepted,
                Note = RecoveryNote
            };
            var assigned = await client.AcceptProvisionRecoveryAsync(assignment);
            Assert.Equal(pair ? ProvisionRecoveryOutcome.Rejected : restart == 0 ? ProvisionRecoveryOutcome.Recorded : ProvisionRecoveryOutcome.AlreadyRecorded, assigned.Status);
            if (pair)
            {
                Assert.Null(assigned.Receipt);
                Assert.Equal(before, await RecoveryCatalog(scenario));
                var key = ExecutionKey(request);
                var journal = host.Services.GetRequiredService<IDurableOperationJournal>();
                var accepted = await host.Services.GetRequiredService<IExternalOperationOutputs>().FindAcceptedAsync(key, default);
                Assert.NotNull(accepted);
                var target = new ProvisionRecoveryTarget((await journal.FindAsync(key, default))!, accepted,
                    Assert.Single(await journal.FindAttemptsAsync(key, default)));
                var command = new ProvisionRecoveryRequest(key, scenario.Environment, Guid.Parse(attempt.AttemptId),
                    new string('0', 64), ProvisionRecoveryBasis.OperatorAccepted, true, RecoveryNote, "tester");
                // The transactional boundary must also refuse an outputless decision for the actual dependent graph.
                var transactionDecision = await host.Services.GetRequiredService<IProvisionRecoveryJournal>().RecordAsync(command, target,
                    new(ProvisionObservationState.Exists, scenario.Database), DateTimeOffset.UtcNow, default);
                Assert.Equal(ProvisionRecoveryStatus.Rejected, transactionDecision.Status);
                Assert.Equal(before, await RecoveryCatalog(scenario));
                Assert.Equal(operation, await client.GetOperationAsync(request));
            }
            await using var verify = PairContext(scenario.Connection);
            Assert.Empty(await verify.OperationOutputs.AsNoTracking().ToArrayAsync());
            Assert.Equal(pair ? 0 : 1, await verify.ProvisionRecoveryDecisions.CountAsync());
            Assert.Equal(pair ? null : 1L, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Equal(pair ? null : "Uncertain", (await verify.DurableOperationAttempts.AsNoTracking().SingleAsync()).Outcome);
        }
    }
}
