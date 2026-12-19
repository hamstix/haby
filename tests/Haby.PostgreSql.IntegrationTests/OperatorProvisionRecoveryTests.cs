using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using System.Data.Common;
using Xunit;
using Account = Haby.Operator.Composition.Sample.ProvisionRecoveryAdapter;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class OperatorHostIntegrationTests
{
    [Theory]
    [InlineData("operatorAccepted", true)]
    [InlineData("providerConfirmed", true)]
    [InlineData("retryAuthorized", true)]
    [InlineData("operatorAccepted", false)]
    public async Task Public_provision_recovery_keeps_original_attempt_and_advances_through_ordinary_execute(string path, bool includeConsumer)
    {
        var catalog = await NewDatabaseAsync();
        var remote = new AccountService(path);
        var args = new[] { "--Haby:PostgreSql:ConnectionString=" + catalog, "--Haby:Tls:Enabled=false", "--Haby:Port=0" };
        async Task<Microsoft.AspNetCore.Builder.WebApplication> StartAsync()
        {
            var host = await OperatorHostApplication.BuildComposedMigratedAsync(args, (services, _) => Account.Register(services, remote, includeConsumer));
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            return host;
        }

        DurableCommitSummary accepted;
        OperationRequest operation;
        ProvisionRecoveryDecisionRequest decision;
        ProvisionRecoveryDecisionReceipt original;
        await using (var host = await StartAsync())
        {
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            var configured = await client.CreateEnvironmentAsync(new() { Name = "pilot" });
            Assert.Equal(EnvironmentStatus.Created, configured.Status);
            Assert.Equal(ProviderStatus.Created, (await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8("""
                {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"accounts","environment":"pilot"},"spec":{
                "revision":1,"providerKind":"sample.accounts/v1","configurationContract":"sample.accounts-config/v1",
                "implementationId":"sample.accounts-impl/v1","properties":{"Site":"demo"},"secretRefs":{}}}
                """) })).Status);
            Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(new()
            {
                Environment = "pilot",
                Alias = "accounts.primary",
                ExpectedAbsent = true,
                Target = new() { Name = "accounts", Revision = 1 }
            })).Status);
            var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8("""
                {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"provision-recovery"},"spec":{
                "resources":{"account":{"type":"sample.account/v1","providerRef":"accounts.primary","properties":{}}}}}}
                """) });
            Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
            var planned = await client.CreatePlanAsync(new()
            {
                EnvironmentId = "pilot",
                Reference = imported.Created.Revision.Reference,
                Precondition = PlanningPrecondition.ExpectedAbsence,
                Acquisitions = new() { Provisions = { "account" } }
            });
            Assert.Equal(PlanningStatus.Planned, planned.Status);
            var committed = await client.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, committed.Status);
            accepted = committed.Commit;
            var generation = new GenerationRequest { DeploymentId = accepted.DeploymentId, Generation = accepted.Generation };
            Assert.Equal(GenerationExecutionStatus.DispatchUncertain, (await client.ExecuteGenerationAsync(generation)).Status);
            operation = new() { DeploymentId = accepted.DeploymentId, Generation = accepted.Generation, OperationId = "account-create" };
            Assert.Equal(1, remote.Dispatches);
            Assert.Equal(0, remote.Uses);
            if (includeConsumer)
            {
                var unsupported = await client.InspectProvisionRecoveryAsync(new()
                {
                    DeploymentId = accepted.DeploymentId,
                    Generation = accepted.Generation,
                    OperationId = "account-use"
                });
                Assert.Equal(ProvisionRecoveryOutcome.Unsupported, unsupported.Status);
            }

            var state = path switch
            {
                "providerConfirmed" => ProvisionInspectionState.Confirmed,
                "operatorAccepted" => ProvisionInspectionState.Exists,
                _ => ProvisionInspectionState.Absent
            };
            var basis = path switch
            {
                "providerConfirmed" => ProvisionDecisionBasis.ProviderConfirmed,
                "operatorAccepted" => ProvisionDecisionBasis.OperatorAccepted,
                _ => ProvisionDecisionBasis.RetryAuthorized
            };
            var inspected = await client.InspectProvisionRecoveryAsync(operation);
            Assert.Equal(ProvisionRecoveryOutcome.Found, inspected.Status);
            Assert.Equal(state, inspected.Inspection.State);
            Assert.Equal(OperationState.Dispatching, inspected.Inspection.Operation.State);
            Assert.Equal(1, remote.Dispatches);
            Assert.Equal(0, remote.Uses);
            decision = new()
            {
                Key = operation,
                EnvironmentRecordId = inspected.Inspection.Operation.EnvironmentRecordId,
                ExpectedAttemptId = inspected.Inspection.AttemptId,
                ObservationId = inspected.Inspection.ObservationId,
                Basis = basis,
                Acknowledged = path == "operatorAccepted",
                Note = path == "operatorAccepted" ? "Verified compatible account" : ""
            };
            if (path == "retryAuthorized")
            {
                // Absence alone does not permit retry while an earlier request can still finish.
                Assert.Equal(ProvisionDecisionBasis.Unspecified, inspected.Inspection.PermittedDecision);
                Assert.Equal(ProvisionRecoveryOutcome.Rejected, (await client.AuthorizeProvisionRetryAsync(decision)).Status);
                remote.FinishEarlierRequestWithoutEffect();
                inspected = await client.InspectProvisionRecoveryAsync(operation);
                decision.ObservationId = inspected.Inspection.ObservationId;
            }
            Assert.Equal(basis, inspected.Inspection.PermittedDecision);
            if (path == "operatorAccepted")
            {
                var anonymous = new ManifestOperator.ManifestOperatorClient(channel);
                var unauthorized = await Assert.ThrowsAsync<RpcException>(async () => await anonymous.AcceptProvisionRecoveryAsync(decision));
                Assert.Equal(StatusCode.Unauthenticated, unauthorized.StatusCode);
            }
            var denied = decision.Clone();
            denied.ExpectedAttemptId = Guid.CreateVersion7().ToString("D");
            Assert.Equal(ProvisionRecoveryOutcome.Rejected, (await DecideAsync(client, denied)).Status);
            if (path == "operatorAccepted")
            {
                var unacknowledged = decision.Clone();
                unacknowledged.Acknowledged = false;
                Assert.Equal(ProvisionRecoveryOutcome.Rejected, (await DecideAsync(client, unacknowledged)).Status);
                remote.SetCompatible(false);
                Assert.Equal(ProvisionInspectionState.Conflict, (await client.InspectProvisionRecoveryAsync(operation)).Inspection.State);
                Assert.Equal(ProvisionRecoveryOutcome.Rejected, (await DecideAsync(client, decision)).Status);
                remote.SetCompatible(true);
                remote.Access = false;
                Assert.Equal(ProvisionInspectionState.Unknown, (await client.InspectProvisionRecoveryAsync(operation)).Inspection.State);
                Assert.Equal(ProvisionRecoveryOutcome.Rejected, (await DecideAsync(client, decision)).Status);
                remote.Access = true;
                remote.ReplaceIdentity();
                Assert.Equal(ProvisionRecoveryOutcome.Rejected, (await DecideAsync(client, decision)).Status);
                decision.ObservationId = (await client.InspectProvisionRecoveryAsync(operation)).Inspection.ObservationId;
            }
            var results = await Task.WhenAll(DecideAsync(client, decision), DecideAsync(client, decision));
            original = Assert.Single(results, reply => reply.Status == ProvisionRecoveryOutcome.Recorded).Receipt;
            Assert.Equal(original, Assert.Single(results, reply => reply.Status == ProvisionRecoveryOutcome.AlreadyRecorded).Receipt);
            Assert.Equal(basis, original.Basis);
            Assert.Equal(decision.ExpectedAttemptId, original.AttemptId);
            Assert.NotEqual(accepted.Generation, (await client.GetGenerationAsync(generation)).Progress.AppliedGeneration);
            Assert.Equal(1, remote.Dispatches);
            Assert.Equal(0, remote.Uses);
            var attempt = Assert.Single((await client.GetOperationAsync(operation)).Attempts);
            Assert.Equal(OperationAttemptOutcome.Uncertain, attempt.Outcome);
        }
        await using (var host = await StartAsync())
        {
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            var observations = remote.Observations;
            var duplicate = await DecideAsync(client, decision);
            Assert.Equal(ProvisionRecoveryOutcome.AlreadyRecorded, duplicate.Status);
            Assert.Equal(original, duplicate.Receipt);
            Assert.Equal(observations, remote.Observations);
            Assert.Equal(1, remote.Dispatches);
            var generation = new GenerationRequest { DeploymentId = accepted.DeploymentId, Generation = accepted.Generation };
            var executions = await Task.WhenAll(client.ExecuteGenerationAsync(generation).ResponseAsync,
                client.ExecuteGenerationAsync(generation).ResponseAsync);
            Assert.All(executions, executed =>
                Assert.Contains(executed.Status, new[] { GenerationExecutionStatus.Succeeded, GenerationExecutionStatus.AlreadyAdmitted }));
            Assert.Equal(accepted.Generation, (await client.GetGenerationAsync(generation)).Progress.AppliedGeneration);
            var expectedDispatches = path == "retryAuthorized" ? 2 : 1;
            Assert.Equal(expectedDispatches, remote.Dispatches);
            Assert.Equal(includeConsumer ? 1 : 0, remote.Uses);
            var attempts = (await client.GetOperationAsync(operation)).Attempts;
            Assert.Equal(expectedDispatches, attempts.Count);
            Assert.Equal(OperationAttemptOutcome.Uncertain, attempts[0].Outcome);
            if (path == "retryAuthorized") Assert.Equal(OperationAttemptOutcome.Succeeded, attempts[1].Outcome);
            Assert.Equal(original, (await DecideAsync(client, decision)).Receipt);
            await client.ExecuteGenerationAsync(generation);
            Assert.Equal(expectedDispatches, remote.Dispatches);
            Assert.Equal(includeConsumer ? 1 : 0, remote.Uses);
        }
    }

    [Fact]
    public async Task Public_typed_postgresql_recovery_keeps_standalone_no_output_assignment()
    {
        await using var scenario = await ExecutionScenarioAsync();
        var key = await UncertainRecoveryOperation(scenario, created: true);
        var lost = new RecoveryCommitResponseLoss();
        await using var host = OperatorHostApplication.Build(Arguments(scenario.Connection, scenario.CertificatePath), services =>
            services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(lost)));
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = Channel(host, scenario.Certificate);
        var client = OperatorTestCredentials.Client(channel);
        var inspected = await client.InspectProvisionRecoveryAsync(key);
        Assert.Equal(ProvisionInspectionState.Exists, inspected.Inspection.State);
        Assert.Equal(ProvisionDecisionBasis.OperatorAccepted, inspected.Inspection.PermittedDecision);
        Assert.StartsWith(scenario.Database + "/", inspected.Inspection.TargetIdentity);
        var decision = new ProvisionRecoveryDecisionRequest
        {
            Key = key,
            EnvironmentRecordId = inspected.Inspection.Operation.EnvironmentRecordId,
            ExpectedAttemptId = inspected.Inspection.AttemptId,
            ObservationId = inspected.Inspection.ObservationId,
            Basis = ProvisionDecisionBasis.OperatorAccepted,
            Acknowledged = true,
            Note = RecoveryNote
        };
        var before = await RecoveryCatalog(scenario);
        await AlterRecoveryLogin(scenario, "NOLOGIN");
        Assert.Equal(ProvisionInspectionState.Unknown, (await client.InspectProvisionRecoveryAsync(key)).Inspection.State);
        Assert.Equal(ProvisionRecoveryOutcome.Rejected, (await client.AcceptProvisionRecoveryAsync(decision)).Status);
        Assert.Equal(before, await RecoveryCatalog(scenario));
        await AlterRecoveryLogin(scenario, "LOGIN");
        var recorded = await client.AcceptProvisionRecoveryAsync(decision);
        Assert.True(lost.Thrown);
        Assert.Equal(ProvisionRecoveryOutcome.AlreadyRecorded, recorded.Status);
        Assert.Equal(ProvisionDecisionBasis.OperatorAccepted, recorded.Receipt.Basis);
        Assert.DoesNotContain(RecoveryNote, recorded.ToString());
        await AssertRecoveredCatalog(scenario);
        var acceptedState = await RecoveryCatalog(scenario);
        await host.StopAsync();
        await AlterRecoveryLogin(scenario, "NOLOGIN");
        await using var restarted = await StartRecoveryWithoutManifest(scenario);
        using var restartedChannel = Channel(restarted, scenario.Certificate);
        client = OperatorTestCredentials.Client(restartedChannel);
        var repeated = await client.AcceptProvisionRecoveryAsync(decision);
        Assert.Equal(ProvisionRecoveryOutcome.AlreadyRecorded, repeated.Status);
        Assert.Equal(recorded.Receipt, repeated.Receipt);
        Assert.Equal(acceptedState, await RecoveryCatalog(scenario));
        // Fault injection in this disposable catalog: a decision alone is not the Aggregate proof.
        await ExecutionSql(scenario.Connection, """
            BEGIN;
            SET LOCAL session_replication_role = replica;
            UPDATE generation_stage_checkpoints SET evidence_fingerprint = repeat('0',64) WHERE stage = 'ResourcesReady';
            COMMIT;
            """);
        var refused = await client.AcceptProvisionRecoveryAsync(decision);
        Assert.Equal(ProvisionRecoveryOutcome.Rejected, refused.Status);
        Assert.Null(refused.Receipt);
        Assert.Equal(acceptedState, await RecoveryCatalog(scenario));
    }

    private sealed class RecoveryCommitResponseLoss : DbTransactionInterceptor
    {
        internal bool Thrown { get; private set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data,
            CancellationToken cancellationToken = default)
        {
            if (!Thrown && data.Context?.ChangeTracker.Entries<ProvisionRecoveryDecisionRow>().Any() == true)
            {
                Thrown = true;
                throw new IOException("Controlled response loss after recovery decision commit.");
            }
            return Task.CompletedTask;
        }
    }

    private static async Task<ProvisionRecoveryReply> DecideAsync(ManifestOperator.ManifestOperatorClient client,
        ProvisionRecoveryDecisionRequest request) =>
        request.Basis == ProvisionDecisionBasis.RetryAuthorized
            ? await client.AuthorizeProvisionRetryAsync(request) : await client.AcceptProvisionRecoveryAsync(request);

    private sealed class AccountService(string path) : Account.IAccountService
    {
        private readonly object gate = new();
        private Account.ObservedAccount? account;
        private bool cannotFinish;
        private DurableOperationKey? creator;
        private Guid firstAttempt;
        public int Dispatches { get; private set; }
        public int Observations { get; private set; }
        public int Uses { get; private set; }
        public bool Access { get; set; } = true;

        public void SetCompatible(bool compatible) { lock (gate) account = account! with { Compatible = compatible }; }
        public void ReplaceIdentity() { lock (gate) account = account! with { Output = account.Output with { Identity = Guid.CreateVersion7() } }; }
        public void FinishEarlierRequestWithoutEffect() { lock (gate) cannotFinish = true; }

        public ValueTask<Account.ServiceInspection> ReadAsync(DurableOperationKey key, Guid attempt, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                Observations++;
                if (!Access) throw new InvalidOperationException("Synthetic access unavailable.");
                Assert.Equal(creator, key);
                return new(new Account.ServiceInspection(account, cannotFinish && firstAttempt == attempt));
            }
        }
        public ValueTask<Account.ObservedAccount?> CreateAsync(DurableOperationKey key, Guid attempt, string name, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                Assert.Null(account);
                if (Dispatches == 0) { creator = key; firstAttempt = attempt; }
                else Assert.Equal(creator, key);
                Dispatches++;
                if (path != "retryAuthorized" || Dispatches > 1)
                    account = new(new(name, Guid.CreateVersion7()), path == "operatorAccepted" ? null : attempt, true);
                return new ValueTask<Account.ObservedAccount?>(Dispatches == 1 ? null : account);
            }
        }
        public ValueTask<bool> UseAsync(DurableOperationKey source, Account.AccountOutput output, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                Assert.Equal(creator, source);
                Assert.Equal(account?.Output, output);
                Uses++;
                return new(true);
            }
        }
    }
}
