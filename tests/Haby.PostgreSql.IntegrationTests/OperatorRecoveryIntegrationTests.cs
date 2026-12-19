using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class OperatorHostIntegrationTests
{
    private const string RecoveryNote = "Provenance independently verified by the test operator";

    [Fact]
    public async Task Historical_provision_receipt_remains_immutable_audit_without_actionable_stamp()
    {
        await using var scenario = await ExecutionScenarioAsync();
        var operation = await UncertainRecoveryOperation(scenario, created: true);
        ProvisionRecoveryDecisionRequest assignment;
        ProvisionRecoveryDecisionReceipt original;
        await using (var host = await StartAsync(scenario.Connection, scenario.CertificatePath))
        {
            using var channel = Channel(host, scenario.Certificate);
            var client = OperatorTestCredentials.Client(channel);
            assignment = RecoveryAssignment(await client.InspectProvisionRecoveryAsync(operation));
            var recorded = await client.AcceptProvisionRecoveryAsync(assignment);
            Assert.Equal(ProvisionRecoveryOutcome.Recorded, recorded.Status);
            original = recorded.Receipt;
        }

        // Seed the exact legacy row shape from a real accepted attempt and its Applied checkpoint.
        // The temporary trigger change is confined to this disposable arrangement transaction.
        await ExecutionSql(scenario.Connection, """
            BEGIN;
            ALTER TABLE provision_recovery_decisions DISABLE TRIGGER provision_recovery_decisions_before_mutation;
            UPDATE provision_recovery_decisions SET reason = 'OperatorAcceptedExistingDatabase', observation_id = NULL, target = NULL;
            ALTER TABLE provision_recovery_decisions ENABLE TRIGGER provision_recovery_decisions_before_mutation;
            COMMIT;
            """);
        var historicalAudit = Assert.IsType<string>(await ExecutionScalar(scenario.Connection,
            "SELECT to_jsonb(d)::text FROM provision_recovery_decisions d"));
        Assert.Null(await ExecutionScalar(scenario.Connection, "SELECT to_regclass('postgresql_database_recovery_decisions')::text"));
        var rejected = await Assert.ThrowsAsync<PostgresException>(() => ExecutionSql(scenario.Connection,
            "UPDATE provision_recovery_decisions SET note = 'mutated'"));
        Assert.Equal(PostgresErrorCodes.RaiseException, rejected.SqlState);

        await AlterRecoveryLogin(scenario, "NOLOGIN");
        await using (var restarted = await StartRecoveryWithoutManifest(scenario))
        {
            using var channel = Channel(restarted, scenario.Certificate);
            var client = OperatorTestCredentials.Client(channel);
            var historicalReceipt = original.Clone();
            historicalReceipt.ClearTargetIdentity();
            var inspection = await client.InspectProvisionRecoveryAsync(operation);
            Assert.Equal(ProvisionRecoveryOutcome.Found, inspection.Status);
            Assert.Equal(historicalReceipt, inspection.Receipt);
            Assert.False(inspection.Inspection.HasObservationId);
            Assert.Equal(ProvisionDecisionBasis.Unspecified, inspection.Inspection.PermittedDecision);
            var before = await RecoveryCatalog(scenario);
            var replay = await client.AcceptProvisionRecoveryAsync(assignment);
            Assert.Equal(ProvisionRecoveryOutcome.Rejected, replay.Status);
            Assert.Null(replay.Receipt);
            Assert.Equal(before, await RecoveryCatalog(scenario));
        }
        Assert.Equal(historicalAudit, await ExecutionScalar(scenario.Connection,
            "SELECT to_jsonb(d)::text FROM provision_recovery_decisions d"));
        await AssertRecoveredCatalog(scenario);
    }

    [Fact]
    public async Task Recovery_checkpoint_failure_rolls_back_decision_operation_and_applied_with_original_uncertain_attempt()
    {
        await using var scenario = await ExecutionScenarioAsync();
        var request = await UncertainRecoveryOperation(scenario, created: true);
        await using var host = await StartAsync(scenario.Connection, scenario.CertificatePath);
        using var channel = Channel(host, scenario.Certificate);
        var client = OperatorTestCredentials.Client(channel);
        Assert.Equal(OperationStatus.DispatchUncertain, (await client.ExecuteOperationAsync(request)).Status);
        var assignment = RecoveryAssignment(await client.InspectProvisionRecoveryAsync(request));
        var before = await RecoveryCatalog(scenario);
        await AlterRecoveryLogin(scenario, "NOCREATEDB");
        await ExecutionSql(scenario.Connection, "ALTER TABLE generation_stage_checkpoints ADD CONSTRAINT test_reject_checkpoint CHECK (generation < 0)");
        await Assert.ThrowsAsync<RpcException>(async () => await client.AcceptProvisionRecoveryAsync(assignment));
        Assert.Equal(before, await RecoveryCatalog(scenario));
        Assert.Equal(0L, await ExecutionScalar(scenario.Connection, "SELECT count(*) FROM generation_stage_checkpoints"));
        Assert.Equal(0L, await ExecutionScalar(scenario.Connection, "SELECT count(*) FROM durable_create_operation_attempts WHERE outcome IS NOT NULL"));
        Assert.Equal("Dispatching", await ExecutionScalar(scenario.Connection, "SELECT state FROM durable_create_operations"));
        await ExecutionSql(scenario.Connection, "ALTER TABLE generation_stage_checkpoints DROP CONSTRAINT test_reject_checkpoint");
        Assert.Equal(ProvisionRecoveryOutcome.Recorded, (await client.AcceptProvisionRecoveryAsync(assignment)).Status);
        await AssertRecoveredCatalog(scenario);
    }

    [Fact]
    public async Task Recovery_rpc_is_read_only_then_atomically_assigns_once_and_returns_original_receipt_after_restart()
    {
        await using var scenario = await ExecutionScenarioAsync();
        var request = await UncertainRecoveryOperation(scenario, created: true);
        ProvisionRecoveryDecisionReceipt original;
        using var logs = new ExecutionLogs();
        await using (var host = await StartExecutionLoggedHost(scenario.Connection, scenario.CertificatePath, logs))
        {
            using var channel = Channel(host, scenario.Certificate);
            var client = OperatorTestCredentials.Client(channel);
            var before = await RecoveryCatalog(scenario);
            var dispatching = await client.InspectProvisionRecoveryAsync(request);
            Assert.Equal(ProvisionRecoveryOutcome.Found, dispatching.Status);
            Assert.Equal(OperationState.Dispatching, dispatching.Inspection.Operation.State);
            Assert.True(dispatching.Inspection.HasAttemptId);
            Assert.Equal(before, await RecoveryCatalog(scenario));
            Assert.Equal(OperationStatus.DispatchUncertain, (await client.ExecuteOperationAsync(request)).Status);
            var journal = host.Services.GetRequiredService<IDurableOperationJournal>();
            Assert.False(await journal.TryRecoverDispatchingAsync(ExecutionKey(request), DateTimeOffset.UtcNow, default));
            Assert.Equal(before, await RecoveryCatalog(scenario));
            var preview = await client.InspectProvisionRecoveryAsync(request);
            Assert.StartsWith(scenario.Database + "/", preview.Inspection.TargetIdentity);
            Assert.Equal(scenario.Instance.ToString(), preview.Inspection.Operation.ProviderInstanceId);
            Assert.True(preview.Inspection.HasAttemptId);
            before = await RecoveryCatalog(scenario);
            Assert.Equal(preview, await client.InspectProvisionRecoveryAsync(request));
            Assert.Equal(before, await RecoveryCatalog(scenario));
            // A read-only target login makes a hidden CREATE fail. Current alias selects an unavailable alternative.
            await AlterRecoveryLogin(scenario, "NOCREATEDB");
            await scenario.RedirectAliasAsync();
            var assignment = RecoveryAssignment(preview);
            var concurrent = await Task.WhenAll(client.AcceptProvisionRecoveryAsync(assignment).ResponseAsync,
                client.AcceptProvisionRecoveryAsync(assignment).ResponseAsync);
            Assert.Contains(concurrent, r => r.Status == ProvisionRecoveryOutcome.Recorded);
            Assert.All(concurrent, r => Assert.Contains(r.Status, new[] { ProvisionRecoveryOutcome.Recorded, ProvisionRecoveryOutcome.AlreadyRecorded }));
            original = concurrent[0].Receipt;
            Assert.Equal(original, concurrent[1].Receipt);
            Assert.StartsWith("operator-grant:", original.TechnicalActor);
            Assert.DoesNotContain(RecoveryNote, string.Join("", concurrent.Select(r => r.ToString())));
        }
        await AssertRecoveredCatalog(scenario);
        await AlterRecoveryLogin(scenario, "NOLOGIN");
        await using (var restarted = await StartRecoveryWithoutManifest(scenario))
        {
            using var channel = Channel(restarted, scenario.Certificate);
            var client = OperatorTestCredentials.Client(channel);
            var preview = await client.InspectProvisionRecoveryAsync(request);
            Assert.Equal(OperationState.Succeeded, preview.Inspection.Operation.State);
            Assert.Equal(original, preview.Receipt);
            var noConsent = RecoveryAssignment(preview); noConsent.Acknowledged = false;
            Assert.Equal(ProvisionRecoveryOutcome.Rejected, (await client.AcceptProvisionRecoveryAsync(noConsent)).Status);
            var retry = await client.AcceptProvisionRecoveryAsync(RecoveryAssignment(preview));
            Assert.Equal(ProvisionRecoveryOutcome.AlreadyRecorded, retry.Status);
            Assert.Equal(original, retry.Receipt); // No new existence check is possible with NOLOGIN.
        }
        await AssertRecoveredCatalog(scenario);
        Assert.DoesNotContain(RecoveryNote, logs.Text);
        Assert.DoesNotContain(scenario.Password, logs.Text);
    }

    [Fact]
    public async Task Raw_recovery_rpc_rejects_missing_consent_stale_identity_basis_and_note_without_partial_updates()
    {
        await using var scenario = await ExecutionScenarioAsync();
        var key = await UncertainRecoveryOperation(scenario, created: true);
        using var logs = new ExecutionLogs();
        await using var host = await StartExecutionLoggedHost(scenario.Connection, scenario.CertificatePath, logs);
        using var channel = Channel(host, scenario.Certificate);
        var client = OperatorTestCredentials.Client(channel);
        Assert.Equal(OperationStatus.DispatchUncertain, (await client.ExecuteOperationAsync(key)).Status);
        var assignment = RecoveryAssignment(await client.InspectProvisionRecoveryAsync(key));
        var before = await RecoveryCatalog(scenario);
        var cases = new List<(string Name, ProvisionRecoveryDecisionRequest Request, ProvisionRecoveryOutcome Status)>();
        void Add(string name, Action<ProvisionRecoveryDecisionRequest> mutate, ProvisionRecoveryOutcome status)
        { var copy = assignment.Clone(); mutate(copy); cases.Add((name, copy, status)); }
        Add("missing acknowledgement", r => r.Acknowledged = false, ProvisionRecoveryOutcome.Rejected);
        Add("stale attempt", r => r.ExpectedAttemptId = Guid.NewGuid().ToString("D"), ProvisionRecoveryOutcome.Rejected);
        Add("missing attempt", r => r.ExpectedAttemptId = "", ProvisionRecoveryOutcome.InvalidRequest);
        Add("foreign environment", r => r.EnvironmentRecordId = EnvironmentRecordId.New().ToString(), ProvisionRecoveryOutcome.Rejected);
        Add("missing environment", r => r.EnvironmentRecordId = "", ProvisionRecoveryOutcome.InvalidRequest);
        Add("noncanonical environment", r => r.EnvironmentRecordId = r.EnvironmentRecordId.ToUpperInvariant(), ProvisionRecoveryOutcome.InvalidRequest);
        Add("noncanonical deployment", r => r.Key.DeploymentId = r.Key.DeploymentId.ToUpperInvariant(), ProvisionRecoveryOutcome.InvalidRequest);
        Add("missing operation in admitted generation", r => r.Key.OperationId = "other", ProvisionRecoveryOutcome.OperationNotFound);
        Add("foreign deployment without execution", r => r.Key.DeploymentId = ApplicationDeploymentId.New().ToString(), ProvisionRecoveryOutcome.Rejected);
        Add("foreign generation without execution", r => r.Key.Generation = 2, ProvisionRecoveryOutcome.Rejected);
        Add("missing key", r => r.Key = null, ProvisionRecoveryOutcome.InvalidRequest);
        Add("missing reason", r => r.Basis = ProvisionDecisionBasis.Unspecified, ProvisionRecoveryOutcome.InvalidRequest);
        Add("unknown reason", r => r.Basis = (ProvisionDecisionBasis)999, ProvisionRecoveryOutcome.InvalidRequest);
        foreach (var (name, note) in new[] { ("empty note", ""), ("blank note", " "), ("oversized note", new string('x', 513)),
            ("secret note", "password=secret-sentinel"), ("multiline note", "bad\ntext"), ("directional note", "bad\u202etext") })
            Add(name, r => r.Note = note, ProvisionRecoveryOutcome.Rejected);
        foreach (var (name, request, status) in cases)
        {
            var reply = await client.AcceptProvisionRecoveryAsync(request);
            Assert.True(status == reply.Status, $"{name}: expected {status}, actual {reply.Status}");
            Assert.Null(reply.Receipt);
            Assert.DoesNotContain("secret-sentinel", reply.ToString());
            Assert.Equal(before, await RecoveryCatalog(scenario));
        }
        Assert.DoesNotContain(RecoveryNote, logs.Text); Assert.DoesNotContain("secret-sentinel", logs.Text);
        await AssertExecutionCatalog(scenario, exists: true, applied: false, dispatched: 1);
    }

    [Fact]
    public async Task Recovery_absent_database_and_unavailable_pinned_target_leave_uncertainty_unresolved()
    {
        await using var scenario = await ExecutionScenarioAsync();
        var key = await UncertainRecoveryOperation(scenario, created: false);
        await using var host = await StartAsync(scenario.Connection, scenario.CertificatePath);
        using var channel = Channel(host, scenario.Certificate);
        var client = OperatorTestCredentials.Client(channel);
        Assert.Equal(OperationStatus.DispatchUncertain, (await client.ExecuteOperationAsync(key)).Status);
        var absent = await client.InspectProvisionRecoveryAsync(key);
        Assert.Equal(ProvisionInspectionState.Absent, absent.Inspection.State);
        Assert.Equal(ProvisionDecisionBasis.Unspecified, absent.Inspection.PermittedDecision);
        var assignment = RecoveryAssignment(absent);
        var before = await RecoveryCatalog(scenario);
        Assert.Equal(ProvisionRecoveryOutcome.Rejected, (await client.AcceptProvisionRecoveryAsync(assignment)).Status);
        Assert.Equal(before, await RecoveryCatalog(scenario));
        await AlterRecoveryLogin(scenario, "NOLOGIN");
        Assert.Equal(ProvisionInspectionState.Unknown, (await client.InspectProvisionRecoveryAsync(key)).Inspection.State);
        Assert.Equal(ProvisionRecoveryOutcome.Rejected, (await client.AcceptProvisionRecoveryAsync(assignment)).Status);
        Assert.Equal(before, await RecoveryCatalog(scenario));
        await AssertExecutionCatalog(scenario, exists: false, applied: false, dispatched: 1);
    }

    [Fact]
    public async Task Recovery_definitive_conflict_is_ineligible_for_assignment()
    {
        await using var scenario = await ExecutionScenarioAsync();
        await using var host = await StartAsync(scenario.Connection, scenario.CertificatePath);
        using var channel = Channel(host, scenario.Certificate);
        var client = OperatorTestCredentials.Client(channel);
        var key = await CommitExecutionAsync(client, scenario.Database);
        await ExecutionSql(scenario.Connection, $"CREATE DATABASE \"{scenario.Database}\"");
        Assert.Equal(OperationStatus.Failed, (await client.ExecuteOperationAsync(key)).Status);
        var preview = await client.InspectProvisionRecoveryAsync(key);
        Assert.False(preview.Inspection.HasAttemptId);
        var assignment = RecoveryAssignment(preview);
        assignment.ExpectedAttemptId = preview.Inspection.Operation.AttemptId;
        var before = await RecoveryCatalog(scenario);
        Assert.Equal(ProvisionRecoveryOutcome.Rejected, (await client.AcceptProvisionRecoveryAsync(assignment)).Status);
        Assert.Equal(before, await RecoveryCatalog(scenario));
        await AssertExecutionCatalog(scenario, exists: true, applied: false, dispatched: 0);
    }

    [Fact]
    public async Task Missing_exact_recovery_handler_refuses_without_effects()
    {
        await using var scenario = await ExecutionScenarioAsync();
        var key = await UncertainRecoveryOperation(scenario, created: false);
        var host = OperatorHostApplication.Build(Arguments(scenario.Connection, scenario.CertificatePath), services =>
            services.RemoveAll<IProvisionRecoveryHandler>());
        await using (host)
        {
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = Channel(host, scenario.Certificate);
            var client = OperatorTestCredentials.Client(channel);
            Assert.Equal(OperationStatus.DispatchUncertain, (await client.ExecuteOperationAsync(key)).Status);
            var before = await RecoveryCatalog(scenario);
            var preview = await client.InspectProvisionRecoveryAsync(key);
            Assert.Equal(ProvisionRecoveryOutcome.Unsupported, preview.Status);
            var raw = new ProvisionRecoveryDecisionRequest
            {
                Key = key,
                Acknowledged = true,
                EnvironmentRecordId = scenario.Environment.ToString(),
                ExpectedAttemptId = Guid.NewGuid().ToString("D"),
                ObservationId = new string('0', 64),
                Basis = ProvisionDecisionBasis.OperatorAccepted,
                Note = RecoveryNote
            };
            Assert.Equal(ProvisionRecoveryOutcome.Unsupported, (await client.AcceptProvisionRecoveryAsync(raw)).Status);
            Assert.Equal(before, await RecoveryCatalog(scenario));
        }
    }

    [Fact]
    public async Task Recovery_inspection_projects_exact_persisted_operation_snapshot()
    {
        await using var scenario = await ExecutionScenarioAsync();
        var key = await UncertainRecoveryOperation(scenario, created: false);
        var host = OperatorHostApplication.Build(Arguments(scenario.Connection, scenario.CertificatePath));
        await using (host)
        {
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = Channel(host, scenario.Certificate);
            var client = OperatorTestCredentials.Client(channel);
            Assert.Equal(OperationStatus.DispatchUncertain, (await client.ExecuteOperationAsync(key)).Status);
            var actual = (await client.GetOperationAsync(key)).Operation;
            var preview = (await client.InspectProvisionRecoveryAsync(key)).Inspection;
            Assert.Equal(actual, preview.Operation);
            Assert.Equal(actual.AttemptId, preview.AttemptId);
        }
    }

    private sealed class UnavailableRecoveryManifest : IManifestRevisionQuery
    {
        public ValueTask<ManifestRevision?> FindAsync(ManifestRevisionRef reference, CancellationToken cancellationToken = default) =>
            throw new InvalidDataException("unavailable manifest sentinel");
    }

    private static async Task<Microsoft.AspNetCore.Builder.WebApplication> StartRecoveryWithoutManifest(ExecutionScenario scenario)
    {
        var host = OperatorHostApplication.Build(Arguments(scenario.Connection, scenario.CertificatePath), services =>
            services.AddSingleton<IManifestRevisionQuery, UnavailableRecoveryManifest>());
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        return host;
    }

    [Fact]
    public async Task Recovery_rejects_a_competing_generation_change_after_preview()
    {
        await using var scenario = await ExecutionScenarioAsync();
        var key = await UncertainRecoveryOperation(scenario, created: true);
        await using var host = await StartAsync(scenario.Connection, scenario.CertificatePath);
        using var channel = Channel(host, scenario.Certificate);
        var client = OperatorTestCredentials.Client(channel);
        Assert.Equal(OperationStatus.DispatchUncertain, (await client.ExecuteOperationAsync(key)).Status);
        var assignment = RecoveryAssignment(await client.InspectProvisionRecoveryAsync(key));
        // Like the retained-history test, relax only the pilot generation CHECKs in this disposable
        // catalog to model a later accepted generation. The recovery transaction must still reject it.
        await ExecutionSql(scenario.Connection, """
            ALTER TABLE application_deployments DROP CONSTRAINT "CK_application_deployments_desired_generation";
            ALTER TABLE application_deployment_generations DROP CONSTRAINT "CK_deployment_generations_first";
            INSERT INTO application_deployment_generations
                (deployment_id, generation, presence, plan_id,
                 application_record_id, revision_number, environment_record_id,
                 environment_key, snapshot_format_version, provider_inputs_json, fingerprint, graph_json, configuration_json, accepted_at, actor_id)
            SELECT deployment_id, 2, presence, plan_id,
                   application_record_id, revision_number, environment_record_id,
                   environment_key, snapshot_format_version, provider_inputs_json, fingerprint, graph_json, configuration_json, now(), actor_id
            FROM application_deployment_generations WHERE generation = 1;
            UPDATE application_deployments SET desired_generation = 2, concurrency_token = concurrency_token + 1;
            """);
        var before = await RecoveryCatalog(scenario);
        Assert.Equal(ProvisionRecoveryOutcome.Rejected, (await client.AcceptProvisionRecoveryAsync(assignment)).Status);
        Assert.Equal(before, await RecoveryCatalog(scenario));
    }

    [Fact]
    public async Task Recovery_persistence_failure_returns_value_free_error_without_audit_or_state_update()
    {
        await using var scenario = await ExecutionScenarioAsync();
        var key = await UncertainRecoveryOperation(scenario, created: true);
        var role = "recovery_reader_" + Guid.NewGuid().ToString("N");
        await ExecutionSql(scenario.Connection, $"CREATE ROLE {role}; GRANT ALL ON SCHEMA public TO {role}; GRANT ALL ON ALL TABLES IN SCHEMA public TO {role}; REVOKE INSERT ON provision_recovery_decisions FROM {role}");
        var restricted = new Npgsql.NpgsqlConnectionStringBuilder(scenario.Connection) { Options = "-c role=" + role }.ConnectionString;
        using var logs = new ExecutionLogs();
        await using var host = await StartExecutionLoggedHost(restricted, scenario.CertificatePath, logs);
        using var channel = Channel(host, scenario.Certificate);
        var client = OperatorTestCredentials.Client(channel);
        Assert.Equal(OperationStatus.DispatchUncertain, (await client.ExecuteOperationAsync(key)).Status);
        var assignment = RecoveryAssignment(await client.InspectProvisionRecoveryAsync(key));
        var before = await RecoveryCatalog(scenario);
        var error = await Assert.ThrowsAsync<RpcException>(async () => await client.AcceptProvisionRecoveryAsync(assignment));
        Assert.Equal(StatusCode.Internal, error.StatusCode);
        Assert.Equal(before, await RecoveryCatalog(scenario));
        Assert.DoesNotContain(RecoveryNote, error.ToString() + logs.Text);
        Assert.DoesNotContain(scenario.Password, error.ToString() + logs.Text);
        Assert.DoesNotContain("Npgsql.PostgresException", logs.Text);
    }

    [Fact]
    public async Task Recovery_native_cli_assigns_real_uncertain_Create_and_retries_original_receipt_after_restart()
    {
        var binary = Environment.GetEnvironmentVariable("HABY_AOT_CLI_PATH");
        if (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1") Assert.False(string.IsNullOrEmpty(binary));
        if (binary is null) return;
        Assert.True(File.Exists(binary));
        await using var scenario = await ExecutionScenarioAsync();
        var key = await UncertainRecoveryOperation(scenario, created: true);
        var note = Path.GetTempFileName();
        var config = Path.GetTempFileName();
        await File.WriteAllTextAsync(config, "formatVersion: 1\ninstances: {}\ncontexts: {}");
        await File.WriteAllTextAsync(note, RecoveryNote, new UTF8Encoding(false));
        string? receipt = null;
        try
        {
            for (var restart = 0; restart < 2; restart++)
            {
                await using var host = restart == 0 ? await StartAsync(scenario.Connection, scenario.CertificatePath)
                    : await StartRecoveryWithoutManifest(scenario);
                using var channel = Channel(host, scenario.Certificate);
                var client = OperatorTestCredentials.Client(channel);
                if (restart == 0)
                {
                    Assert.Equal(OperationStatus.DispatchUncertain, (await client.ExecuteOperationAsync(key)).Status);
                    await AlterRecoveryLogin(scenario, "NOCREATEDB");
                }
                else await AlterRecoveryLogin(scenario, "NOLOGIN");
                var preview = await client.InspectProvisionRecoveryAsync(key);
                var request = RecoveryAssignment(preview);
                await Run(["inspect", key.DeploymentId, "1", "db-create"], "json", 0);
                var args = new[] { "accept", key.DeploymentId, "1", "db-create",
                    "--environment-record-id", request.EnvironmentRecordId, "--expected-attempt-id", request.ExpectedAttemptId.ToUpperInvariant(),
                    "--observation-id", request.ObservationId, "--basis", "operatorAccepted", "--note-file", note, "--acknowledge" };
                if (restart == 0) await Run(args[..^1], "json", 2);
                var result = await Run(args, "json", 0);
                using var json = JsonDocument.Parse(result);
                var decision = json.RootElement.GetProperty("data"u8).GetProperty("receipt"u8).GetRawText();
                if (restart == 0) receipt = decision; else Assert.Equal(receipt, decision);
                await Run(args, "text", 0);
                Assert.Equal(OperationState.Succeeded, (await client.GetOperationAsync(key)).Operation.State);

                async Task<string> Run(string[] args, string format, int exit)
                {
                    var start = new ProcessStartInfo(binary) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                    foreach (var arg in new[] { "operation" }.Concat(args).Concat(["-o", format, "--config", config])) start.ArgumentList.Add(arg);
                    await OperatorTestCredentials.WriteConfigAsync(config, host.Urls.Single());
                    start.Environment["HABY_OPERATOR_URL"] = host.Urls.Single();
                    start.Environment["HABY_OPERATOR_SKIP_TLS_VALIDATION"] = "true";
                    using var process = Process.Start(start)!;
                    var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(entireProcessTree: true); throw; }
                    Assert.Equal(exit, process.ExitCode);
                    var text = await stdout; var error = await stderr;
                    Assert.DoesNotContain(RecoveryNote, text + error); Assert.DoesNotContain(scenario.Password, text + error);
                    if (exit == 2) Assert.Equal("", text);
                    return text;
                }
            }
            await AssertRecoveredCatalog(scenario);
        }
        finally { File.Delete(note); File.Delete(config); }
    }

    private async Task<OperationRequest> UncertainRecoveryOperation(ExecutionScenario scenario, bool created)
    {
        await using var host = created
            ? await StartExecutionFaultHost(scenario, new ExecutionHooks { BeforeSuccess = _ => throw new IOException("test-only crash") })
            : await StartAsync(scenario.Connection, scenario.CertificatePath);
        using var channel = Channel(host, scenario.Certificate);
        var client = OperatorTestCredentials.Client(channel);
        var request = await CommitExecutionAsync(client, scenario.Database);
        if (created)
            await Assert.ThrowsAsync<RpcException>(async () => await client.ExecuteOperationAsync(request));
        else
        {
            var key = ExecutionKey(request); var journal = host.Services.GetRequiredService<IDurableOperationJournal>();
            var started = Assert.IsType<DurableBeginAttemptResult.Started>(await journal.TryBeginAttemptAsync(key, DateTimeOffset.UtcNow, default));
            Assert.IsType<DurableMarkerResult.Committed>(await journal.TryCommitDispatchMarkerAsync(key, started.AttemptId, DateTimeOffset.UtcNow, default));
        }
        return request;
    }

    private static ProvisionRecoveryDecisionRequest RecoveryAssignment(ProvisionRecoveryReply preview) => new()
    {
        Key = preview.Inspection.Operation.Key.Clone(),
        EnvironmentRecordId = preview.Inspection.Operation.EnvironmentRecordId,
        ExpectedAttemptId = preview.Inspection.HasAttemptId ? preview.Inspection.AttemptId : preview.Receipt?.AttemptId ?? Guid.NewGuid().ToString("D"),
        ObservationId = preview.Inspection.HasObservationId ? preview.Inspection.ObservationId : new string('0', 64),
        Acknowledged = true,
        Basis = ProvisionDecisionBasis.OperatorAccepted,
        Note = RecoveryNote
    };

    private static async Task<string> RecoveryCatalog(ExecutionScenario scenario) =>
        (string)(await ExecutionScalar(scenario.Connection, """
            SELECT jsonb_build_object(
                'operations', (SELECT jsonb_agg(to_jsonb(o)) FROM durable_create_operations o),
                'attempts', (SELECT jsonb_agg(to_jsonb(a)) FROM durable_create_operation_attempts a),
                'decisions', (SELECT jsonb_agg(to_jsonb(d)) FROM provision_recovery_decisions d),
                'deployments', (SELECT jsonb_agg(to_jsonb(p)) FROM application_deployments p))::text
            """))!;

    private static async Task AssertRecoveredCatalog(ExecutionScenario scenario)
    {
        await AssertExecutionCatalog(scenario, exists: true, applied: true, dispatched: 1);
        Assert.Equal(1L, await ExecutionScalar(scenario.Connection, "SELECT count(*) FROM provision_recovery_decisions"));
        Assert.Equal("Succeeded", await ExecutionScalar(scenario.Connection, "SELECT state FROM durable_create_operations"));
        Assert.Equal("Uncertain", await ExecutionScalar(scenario.Connection, "SELECT outcome FROM durable_create_operation_attempts"));
        Assert.Equal(RecoveryNote, await ExecutionScalar(scenario.Connection, "SELECT note FROM provision_recovery_decisions"));
        Assert.Equal(true, await ExecutionScalar(scenario.Connection, "SELECT acknowledged FROM provision_recovery_decisions"));
        Assert.Equal(1L, await ExecutionScalar(scenario.Connection, "SELECT count(*) FROM generation_stage_checkpoints WHERE stage = 'ResourcesReady'"));
        var proof = ResourcesReadyCheckpointCodec.Decode((string)(await ExecutionScalar(scenario.Connection, "SELECT evidence_json FROM generation_stage_checkpoints"))!);
        var result = Assert.Single(Assert.Single(proof.Resources).Operations);
        Assert.Equal("db-create", result.OperationId);
        Assert.Equal((Guid)(await ExecutionScalar(scenario.Connection, "SELECT id FROM provision_recovery_decisions"))!, result.RecoveryDecisionId);
        Assert.Equal((Guid)(await ExecutionScalar(scenario.Connection, "SELECT attempt_id FROM durable_create_operation_attempts"))!, result.AttemptId);
        Assert.Empty(result.Outputs); // Accepted standalone recovery intentionally has no original success output.
    }

    private static async Task AlterRecoveryLogin(ExecutionScenario scenario, string alteration)
    {
        var revision = await scenario.Setup.GetRequiredService<IProviderConfigurationStore>()
            .FindRevisionAsync<PostgreSqlProviderConfiguration>(scenario.Environment, scenario.Instance, ProviderConfigurationRevisionNumber.Create(1), default);
        await ExecutionSql(scenario.Connection, $"ALTER ROLE \"{revision!.Configuration.AdministratorUserName}\" {alteration}");
    }
}
