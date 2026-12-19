using System.Text;
using Haby.Domain;
using Haby.Manifest;
using Haby.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.Application.Tests;

/// <summary>
/// Deterministic contract tests for the durable Create executor against the dispatch barrier. The
/// fakes mirror the real journal's compare-and-transition semantics, so the SQL-free windows
/// (restart, cancellation, uncertain marker and success persistence) are decided without a server.
/// </summary>
public sealed class DurableCreateExecutorTests
{
    private const string DatabaseSchema =
        """{"type":"object","required":["name"],"properties":{"name":{"type":"string"}}}""";

    private static readonly ManifestContractCatalog Catalog = new(
        [new ResourceTypeDefinition(PostgreSqlDatabaseContract.Id, DatabaseSchema)],
        [], [], []);

    [Fact]
    public async Task Read_only_observation_resumes_only_the_exact_open_marked_attempt()
    {
        var (_, journal, _, _) = Harness();
        var operation = journal.Operation;
        var clock = TimeProvider.System;
        var key = operation.Key;
        Assert.Equal(DurableExecutionOutcome.InputUnavailable,
            (await ResourceObservationAttempt.PrepareAsync(journal, key, clock, default)).Failure!.Outcome);
        Assert.Empty(journal.Attempts);

        var action = operation.Node.Action with { Admission = operation.Node.Action.Admission with { Mode = ResourceAcquisitionMode.Reference } };
        journal.SetNode(operation.Node with { Action = action });
        var prepared = await ResourceObservationAttempt.PrepareAsync(journal, key, clock, default);
        Assert.Null(prepared.Failure);
        var recorded = Assert.Single(journal.Attempts);
        Assert.Equal(recorded.AttemptId, prepared.AttemptId);
        Assert.NotNull(recorded.DispatchedAt);
        Assert.Equal(prepared, await ResourceObservationAttempt.PrepareAsync(journal, key, clock, default));

        journal.Attempts[0] = recorded with { DispatchedAt = recorded.DispatchedAt!.Value.AddSeconds(1) };
        var mismatch = await ResourceObservationAttempt.PrepareAsync(journal, key, clock, default);
        Assert.Null(mismatch.AttemptId);
        Assert.Equal(DurableExecutionOutcome.InputUnavailable, mismatch.Failure!.Outcome);
        Assert.Single(journal.Attempts);
        Assert.Equal(["marker"], journal.Log);
    }

    [Fact]
    public async Task Imported_reuse_refusal_precedes_dependent_handler_attempt_and_external_effects()
    {
        foreach (var status in new[] { ResourceReuseValidationStatus.Conflict, ResourceReuseValidationStatus.InputUnavailable, ResourceReuseValidationStatus.Connectivity })
        {
            var (_, journal, target, _) = Harness();
            journal.ReuseStatus = status;
            var handler = new RoutingHandler(journal.Operation.Node.Action, new("sample.output/v1", "value"));
            var executor = new ExactDurableOperationExecutor(journal, new DurableActionRegistry([], [handler]), new(), TimeProvider.System);
            var result = await executor.ExecuteAsync(journal.Operation.Key, default);
            Assert.Equal(0, handler.Calls);
            Assert.Equal(status, result.ReuseStatus);
            Assert.Equal(status == ResourceReuseValidationStatus.Conflict ? DurableExecutionOutcome.Failed :
                status == ResourceReuseValidationStatus.Connectivity ? DurableExecutionOutcome.RetryableFailure : DurableExecutionOutcome.InputUnavailable, result.Outcome);
            Assert.Empty(journal.Attempts);
            Assert.Empty(journal.Log);
            Assert.Empty(target.Inputs);
            Assert.False(journal.AppliedGenerationAdvanced);
        }
    }

    [Fact]
    public async Task Success_commits_the_marker_before_SQL_and_advances_the_applied_generation_once()
    {
        var (executor, journal, target, _) = Harness();

        var result = await executor.ExecuteAsync(HarnessKey(), default);

        Assert.Equal(DurableExecutionOutcome.Succeeded, result.Outcome);
        Assert.Equal(DurableOperationState.Succeeded, result.Operation!.State);
        Assert.Equal(["check", "marker", "create", "confirm", "success-recorded"], journal.Log);
        Assert.True(journal.AppliedGenerationAdvanced);
        var attempt = Assert.Single(journal.Attempts);
        Assert.Equal(DurableAttemptOutcome.Succeeded, attempt.Outcome);
        Assert.NotNull(attempt.DispatchedAt);
    }

    [Fact]
    public async Task Retry_after_success_never_sends_a_second_create()
    {
        var (executor, journal, target, _) = Harness();
        await executor.ExecuteAsync(HarnessKey(), default);

        var second = await executor.ExecuteAsync(HarnessKey(), default);

        Assert.Equal(DurableExecutionOutcome.Succeeded, second.Outcome);
        Assert.Equal(["check", "marker", "create", "confirm", "success-recorded"], journal.Log);
        Assert.Single(journal.Attempts);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(DurableOperationReason.InputUnavailable)]
    [InlineData(DurableOperationReason.HandlerUnavailable)]
    public async Task Restart_from_dispatching_moves_to_needs_attention_without_SQL(DurableOperationReason? reason)
    {
        var attemptId = Guid.CreateVersion7();
        var (executor, journal, target, _) = Harness(new Fixture
        {
            State = DurableOperationState.Dispatching,
            Reason = reason,
            AttemptId = attemptId,
            AttemptNumber = 1,
            OpenAttempt = true
        });

        var result = await executor.ExecuteAsync(HarnessKey(), default);

        Assert.Equal(DurableExecutionOutcome.NeedsAttention, result.Outcome);
        Assert.Equal(DurableOperationReason.UncertainAfterDispatch, result.Operation!.Reason);
        Assert.Equal(["recover"], journal.Log);
        Assert.Empty(target.Inputs);
        var attempt = Assert.Single(journal.Attempts);
        Assert.Equal(DurableAttemptOutcome.Uncertain, attempt.Outcome);
    }

    [Fact]
    public async Task An_uncertain_marker_commit_never_sends_SQL()
    {
        var (executor, journal, target, _) = Harness(new Fixture { ThrowOnMarkerCommit = true });

        var result = await executor.ExecuteAsync(HarnessKey(), default);

        Assert.Equal(DurableExecutionOutcome.DispatchUncertain, result.Outcome);
        Assert.Equal(DurableOperationState.Preparing, result.Operation!.State);
        Assert.DoesNotContain("marker", journal.Log);
        Assert.DoesNotContain("create", journal.Log);
    }

    [Fact]
    public async Task A_preexisting_database_conflicts_before_dispatch_and_is_never_adopted()
    {
        var (executor, journal, target, _) = Harness(new Fixture { Absence = PostgreSqlDatabaseAbsenceOutcome.Present });

        var result = await executor.ExecuteAsync(HarnessKey(), default);

        Assert.Equal(DurableExecutionOutcome.Failed, result.Outcome);
        Assert.Equal(DurableOperationReason.Conflict, result.Operation!.Reason);
        Assert.False(journal.AppliedGenerationAdvanced);
        Assert.DoesNotContain("create", journal.Log);
        Assert.Equal(DurableAttemptOutcome.Conflict, Assert.Single(journal.Attempts).Outcome);
    }





    [Fact]
    public async Task Adapter_local_name_validation_maps_to_input_invalid_without_dispatch()
    {
        var (executor, journal, _, _) = Harness(new Fixture
        { Absence = PostgreSqlDatabaseAbsenceOutcome.DatabaseNameInvalid });

        var result = await executor.ExecuteAsync(HarnessKey(), default);

        Assert.Equal(DurableExecutionOutcome.Failed, result.Outcome);
        Assert.Equal(DurableOperationReason.InputInvalid, result.Operation!.Reason);
        Assert.Equal(DurableAttemptOutcome.FailedBeforeDispatch, Assert.Single(journal.Attempts).Outcome);
        Assert.False(journal.AppliedGenerationAdvanced);
        Assert.DoesNotContain("marker", journal.Log);
        Assert.DoesNotContain("create", journal.Log);
    }

    [Fact]
    public void Database_target_contracts_belong_only_to_the_PostgreSql_adapter()
    {
        var adapter = typeof(PostgreSqlDatabaseCreateTarget).Assembly;
        Assert.Equal(adapter, typeof(PostgreSqlDatabaseCreateInput).Assembly);
        Assert.Equal(adapter, typeof(IPostgreSqlDatabaseCreateTarget).Assembly);
        Assert.Equal(adapter, typeof(PostgreSqlDatabaseAbsenceOutcome).Assembly);
        Assert.Equal(adapter, typeof(PostgreSqlDatabaseCreateDispatchOutcome).Assembly);
        var application = typeof(IDurableOperationExecutor).Assembly;
        Assert.DoesNotContain(application.GetReferencedAssemblies(), reference => reference.Name == "Haby.PostgreSql");
        Assert.DoesNotContain(application.GetExportedTypes(), type => type.Name is
            "DurableCreateTargetInput" or "IDurableCreateTarget" or "DurableCreateAbsenceOutcome" or
            "DurableCreateDispatchOutcome");
    }

    [Fact]
    public async Task Execution_uses_frozen_input_without_reading_the_manifest()
    {
        var (executor, journal, target, _) = Harness(new Fixture { CorruptManifest = true });

        var result = await executor.ExecuteAsync(HarnessKey(), default);

        Assert.Equal(DurableExecutionOutcome.Succeeded, result.Outcome);
        Assert.Equal("appdb", Assert.Single(target.Inputs.Distinct()).DatabaseName);

    }

    [Fact]
    public async Task Cancellation_during_the_absence_read_closes_the_attempt_and_stays_resumable()
    {
        var (executor, journal, target, hooks) = Harness(new Fixture { CancelDuringCheck = true });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            executor.ExecuteAsync(HarnessKey(), hooks.Token).AsTask());

        Assert.Equal(DurableOperationState.Preparing, journal.Operation.State);
        Assert.DoesNotContain("create", journal.Log);
        Assert.Equal(DurableAttemptOutcome.CanceledBeforeDispatch, Assert.Single(journal.Attempts).Outcome);
    }

    [Fact]
    public async Task Cancellation_at_the_marker_boundary_leaves_preparing_to_resume_with_a_new_attempt()
    {
        var (executor, journal, _, hooks) = Harness();
        hooks.BeforeMarker = cancellationToken =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            hooks.Cancel();
            return ValueTask.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            executor.ExecuteAsync(HarnessKey(), hooks.Token).AsTask());

        Assert.Equal(DurableOperationState.Preparing, journal.Operation.State);
        Assert.DoesNotContain("marker", journal.Log);
        Assert.Null(Assert.Single(journal.Attempts).Outcome);

        var resumed = await executor.ExecuteAsync(HarnessKey(), default);
        Assert.Equal(DurableExecutionOutcome.Succeeded, resumed.Outcome);
        Assert.Equal(DurableAttemptOutcome.AbandonedBeforeDispatch, journal.Attempts[0].Outcome);
        Assert.Equal(DurableAttemptOutcome.Succeeded, journal.Attempts[1].Outcome);
    }

    [Fact]
    public async Task Cancellation_after_the_committed_marker_records_needs_attention_without_retry()
    {
        var (executor, journal, target, hooks) = Harness();
        hooks.AfterMarker = cancellationToken =>
        {
            hooks.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        };

        var result = await executor.ExecuteAsync(HarnessKey(), hooks.Token);

        Assert.Equal(DurableExecutionOutcome.NeedsAttention, result.Outcome);
        Assert.Equal(DurableOperationReason.UncertainAfterDispatch, result.Operation!.Reason);
        Assert.DoesNotContain("create", journal.Log);
        Assert.DoesNotContain("success-recorded", journal.Log);
    }

    [Fact]
    public async Task An_uncertain_dispatch_requires_attention_and_is_not_retried_in_process()
    {
        var (executor, journal, _, _) = Harness(new Fixture
        { Dispatch = PostgreSqlDatabaseCreateDispatchOutcome.Uncertain });

        var result = await executor.ExecuteAsync(HarnessKey(), default);

        Assert.Equal(DurableExecutionOutcome.NeedsAttention, result.Outcome);
        Assert.Equal(DurableOperationReason.UncertainAfterDispatch, result.Operation!.Reason);
        Assert.Equal(1, journal.Log.Count(entry => entry == "create"));
        Assert.False(journal.AppliedGenerationAdvanced);
    }

    [Fact]
    public async Task A_duplicate_answer_after_dispatch_fails_as_conflict_without_adoption()
    {
        var (executor, journal, _, _) = Harness(new Fixture
        { Dispatch = PostgreSqlDatabaseCreateDispatchOutcome.Conflict });

        var result = await executor.ExecuteAsync(HarnessKey(), default);

        Assert.Equal(DurableExecutionOutcome.Failed, result.Outcome);
        Assert.Equal(DurableOperationReason.Conflict, result.Operation!.Reason);
        Assert.False(journal.AppliedGenerationAdvanced);
    }

    [Fact]
    public async Task A_created_answer_without_confirmation_is_not_a_success()
    {
        var (executor, journal, _, _) = Harness(new Fixture
        { Confirm = PostgreSqlDatabaseAbsenceOutcome.Absent });

        var result = await executor.ExecuteAsync(HarnessKey(), default);

        Assert.Equal(DurableExecutionOutcome.NeedsAttention, result.Outcome);
        Assert.DoesNotContain("success-recorded", journal.Log);
        Assert.False(journal.AppliedGenerationAdvanced);
    }

    [Fact]
    public async Task Failed_success_persistence_leaves_the_dispatching_marker_and_no_applied_generation()
    {
        var (executor, journal, _, _) = Harness(new Fixture { ThrowOnRecordSuccess = true });

        var result = await executor.ExecuteAsync(HarnessKey(), default);

        Assert.Equal(DurableExecutionOutcome.DispatchUncertain, result.Outcome);
        Assert.Equal(DurableOperationState.Dispatching, journal.Operation.State);
        Assert.False(journal.AppliedGenerationAdvanced);
    }

    [Fact]
    public async Task Terminal_operations_are_idempotent_and_send_no_SQL()
    {
        var (failed, failedJournal, failedTarget, _) = Harness(new Fixture
        { State = DurableOperationState.Failed, Reason = DurableOperationReason.Conflict });
        var failedResult = await failed.ExecuteAsync(HarnessKey(), default);
        Assert.Equal(DurableExecutionOutcome.Failed, failedResult.Outcome);
        Assert.Empty(failedTarget.Inputs);
        Assert.Empty(failedJournal.Log);

        var (attention, _, attentionTarget, _) = Harness(new Fixture
        {
            State = DurableOperationState.NeedsAttention,
            Reason = DurableOperationReason.UncertainAfterDispatch
        });
        var attentionResult = await attention.ExecuteAsync(HarnessKey(), default);
        Assert.Equal(DurableExecutionOutcome.NeedsAttention, attentionResult.Outcome);
        Assert.Empty(attentionTarget.Inputs);
    }

    [Fact]
    public async Task Manual_recovery_requires_consent_and_never_dispatches_create()
    {
        var (_, journal, target, _) = Harness(new Fixture { Absence = PostgreSqlDatabaseAbsenceOutcome.Present });
        var attemptId = Guid.CreateVersion7();
        journal.SeedUncertain(attemptId);
        var decisions = new FakeRecoveryDecisions();
        var recovery = new PostgreSqlDatabaseRecovery(journal, decisions,
            target,
            new FixedClock(DateTimeOffset.UnixEpoch), new DurableOperationSerialization());
        var preview = await recovery.InspectAsync(journal.Operation.Key, default);
        Assert.Equal("appdb", preview!.DatabaseName);
        Assert.Equal(attemptId, preview.UncertainAttemptId);
        Assert.Empty(target.Inputs);
        var command = new AssignExistingPostgreSqlDatabase(journal.Operation.Key,
            journal.Operation.Environment, attemptId, true,
            PostgreSqlRecoveryReason.OperatorAcceptedExistingDatabase, "verified by operator", "tester");
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await recovery.AssignExistingDatabaseAsync(command with { Acknowledged = false }, default));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await recovery.AssignExistingDatabaseAsync(command with { Note = "token=secret" }, default));
        Assert.Empty(target.Inputs);
        Assert.Equal(0, decisions.AssignCalls);
        var result = await recovery.AssignExistingDatabaseAsync(command, default);
        Assert.Equal(PostgreSqlDatabaseAssignmentOutcome.Assigned, result.Outcome);
        Assert.Single(target.Inputs);
        Assert.DoesNotContain("create", journal.Log);
        Assert.Equal(1, decisions.AssignCalls);
        Assert.DoesNotContain(command.Note, command.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DurableOperationState.Pending)]
    [InlineData(DurableOperationState.Preparing)]
    [InlineData(DurableOperationState.Dispatching)]
    [InlineData(DurableOperationState.Failed)]
    [InlineData(DurableOperationState.Succeeded)]
    public async Task Manual_recovery_rejects_non_uncertain_states_before_provider_access(
        DurableOperationState state)
    {
        var (_, journal, target, _) = Harness(new Fixture { State = state });
        var decisions = new FakeRecoveryDecisions();
        var recovery = new PostgreSqlDatabaseRecovery(journal, decisions,
            target,
            new FixedClock(DateTimeOffset.UnixEpoch), new DurableOperationSerialization());
        var command = new AssignExistingPostgreSqlDatabase(journal.Operation.Key,
            journal.Operation.Environment, Guid.CreateVersion7(), true,
            PostgreSqlRecoveryReason.OperatorAcceptedExistingDatabase, "checked", "tester");
        Assert.Equal(PostgreSqlDatabaseAssignmentOutcome.Rejected,
            (await recovery.AssignExistingDatabaseAsync(command, default)).Outcome);
        Assert.Empty(target.Inputs);
        Assert.Equal(0, decisions.AssignCalls);
    }

    [Fact]
    public async Task Recovery_uses_frozen_input_without_reading_the_manifest()
    {
        var (_, journal, target, _) = Harness();
        var attemptId = Guid.CreateVersion7();
        journal.SeedUncertain(attemptId);
        var decisions = new FakeRecoveryDecisions();
        var recovery = new PostgreSqlDatabaseRecovery(journal, decisions,
            target,
            new FixedClock(DateTimeOffset.UnixEpoch), new DurableOperationSerialization());
        var preview = await recovery.InspectAsync(journal.Operation.Key, default);
        Assert.Equal("appdb", preview!.DatabaseName);
        Assert.Equal(DurableOperationReason.UncertainAfterDispatch, preview.Reason);
        var command = new AssignExistingPostgreSqlDatabase(journal.Operation.Key,
            journal.Operation.Environment, attemptId, true,
            PostgreSqlRecoveryReason.OperatorAcceptedExistingDatabase, "checked", "tester");
        Assert.Equal(PostgreSqlDatabaseAssignmentOutcome.DatabaseAbsent,
            (await recovery.AssignExistingDatabaseAsync(command, default)).Outcome);
        Assert.Single(target.Inputs);
        Assert.Equal(0, decisions.AssignCalls);
    }

    [Fact]
    public async Task Concurrent_execution_on_one_key_dispatches_exactly_once()
    {
        var (executor, journal, _, hooks) = Harness();
        var key = journal.Operation.Key;
        var markerCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        hooks.AfterMarker = async token =>
        {
            markerCommitted.TrySetResult();
            await releaseFirst.Task.WaitAsync(token);
        };

        var first = executor.ExecuteAsync(key, timeout.Token).AsTask();
        await markerCommitted.Task.WaitAsync(timeout.Token);
        // The first call holds the exact key's gate after the durable marker and before SQL.
        // Fake dependencies complete synchronously, so an unserialized second call would finish
        // recovery immediately rather than waiting here. No scheduling delay is needed.
        var second = executor.ExecuteAsync(key, timeout.Token).AsTask();
        try
        {
            Assert.False(second.IsCompleted);
            Assert.Equal(DurableOperationState.Dispatching, journal.Operation.State);
            Assert.Single(journal.Attempts);
            Assert.False(journal.AppliedGenerationAdvanced);
            Assert.DoesNotContain("create", journal.Log);
        }
        finally
        {
            releaseFirst.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(timeout.Token);
        }

        Assert.Equal(DurableExecutionOutcome.Succeeded, (await first).Outcome);
        Assert.Equal(DurableExecutionOutcome.Succeeded, (await second).Outcome);
        Assert.Equal(DurableOperationState.Succeeded, journal.Operation.State);
        Assert.True(journal.AppliedGenerationAdvanced);
        Assert.Equal(1, journal.Log.Count(entry => entry == "create"));
        Assert.Equal(DurableAttemptOutcome.Succeeded, Assert.Single(journal.Attempts).Outcome);
    }

    [Fact]
    public async Task The_target_sees_exactly_the_inputs_pinned_by_the_generation()
    {
        var instance = ProviderInstanceId.New();
        var (executor, journal, target, _) = Harness(new Fixture { ProviderInstance = instance });

        await executor.ExecuteAsync(HarnessKey(), default);

        Assert.All(target.Inputs, input =>
        {
            Assert.Equal(journal.Operation.Environment, input.Environment);
            Assert.Equal(instance, input.ProviderInstance);
            Assert.Equal(7L, input.ConfigurationRevision.Value);
            Assert.Equal("haby.postgresql.database/v1alpha1", input.ImplementationId);
            Assert.Equal("appdb", input.DatabaseName);
        });
        // The absence read and the independent confirmation read; the dispatch window itself adds none.
        Assert.Equal(2, target.Inputs.Count);
    }

    [Fact]
    public void Registration_supplies_the_null_hooks_and_the_pilot_execution_chain()
    {
        var services = new ServiceCollection().AddPostgreSqlDurableOperationExecution();
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IDurableOperationExecutor) &&
            descriptor.ImplementationFactory is not null);
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IDurableCreateDispatchFaultHooks) &&
            descriptor.ImplementationType == typeof(NullDurableCreateDispatchFaultHooks));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IPostgreSqlDatabaseCreateTarget) &&
            descriptor.ImplementationType == typeof(PostgreSqlDatabaseCreateTarget));
    }

    [Fact]
    public async Task Missing_handler_dispatch_shares_adapter_gate_while_observation_remains_journal_only()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serialization = new DurableOperationSerialization();
        var (adapter, journal, target, _) = Harness(new Fixture
        {
            BeforeMarker = async token => { entered.SetResult(); await release.Task.WaitAsync(token); }
        }, serialization);
        var common = new ExactDurableOperationExecutor(journal,
            new DurableActionRegistry([], []), serialization, TimeProvider.System);
        var key = journal.Operation.Key;
        var executing = adapter.ExecuteAsync(key, default).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var missing = common.ExecuteAsync(key, default).AsTask();
        var observing = common.ObserveAsync(key, default).AsTask();
        Assert.False(missing.IsCompleted);
        Assert.Equal(DurableOperationState.Preparing,
            (await observing.WaitAsync(TimeSpan.FromSeconds(5)))!.Operation.State);
        release.SetResult();
        Assert.Equal(DurableExecutionOutcome.Succeeded, (await executing).Outcome);
        Assert.Equal(DurableExecutionOutcome.Succeeded, (await missing).Outcome);
        Assert.Single(journal.Attempts);
        Assert.Equal(2, target.Inputs.Count);
    }

    [Fact]
    public async Task Dispatched_reverification_requires_observational_mode_and_explicit_read_only_handler()
    {
        foreach (var mode in new[] { ResourceAcquisitionMode.Provision, ResourceAcquisitionMode.Reference, ResourceAcquisitionMode.Adopt })
            foreach (var optedIn in new[] { false, true })
            {
                var (_, journal, _, _) = Harness(new Fixture
                {
                    State = DurableOperationState.Dispatching,
                    AttemptId = Guid.NewGuid(),
                    AttemptNumber = 1,
                    OpenAttempt = true
                });
                var action = new DurableActionExecutionKey(journal.Operation.Node.Action.Admission with { Mode = mode },
                    OperationContractId.Create("sample.observe-import/v1"));
                var identity = new ExternalOperationOutputIdentity("sample.observation/v1", "receipt");
                journal.SetNode(journal.Operation.Node with { Action = action, RequiresExternalOutput = true, RequiredOutput = identity });
                var handler = optedIn ? new ReadOnlyRoutingHandler(action, identity) : new RoutingHandler(action, identity);
                var executor = new ExactDurableOperationExecutor(journal, new DurableActionRegistry([], [handler],
                    [new RoutingOutput(action, identity)]), new(), TimeProvider.System);
                var result = await executor.ExecuteAsync(journal.Operation.Key, default);
                var mayReverify = mode is ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.Adopt && optedIn;
                Assert.Equal(mayReverify ? DurableExecutionOutcome.RetryableFailure : DurableExecutionOutcome.NeedsAttention, result.Outcome);
                Assert.Equal(mayReverify ? 1 : 0, handler.Calls);
                Assert.Equal(!mayReverify, journal.Log.Contains("recover"));
                if (mode == ResourceAcquisitionMode.Provision || optedIn) continue;
                var (_, pendingJournal, _, _) = Harness();
                pendingJournal.SetNode(journal.Operation.Node);
                var pendingExecutor = new ExactDurableOperationExecutor(pendingJournal, new DurableActionRegistry([], [handler],
                    [new RoutingOutput(action, identity)]), new(), TimeProvider.System);
                var pending = await pendingExecutor.ExecuteAsync(pendingJournal.Operation.Key, default);
                Assert.Equal(DurableExecutionOutcome.HandlerUnavailable, pending.Outcome);
                Assert.Equal(0, handler.Calls);
            }
    }
    private class RoutingHandler(DurableActionExecutionKey key, ExternalOperationOutputIdentity identity) : IDurableActionHandler
    {
        public int Calls;
        public DurableActionExecutionKey Key => key;
        public bool RequiresExternalOutput => true;
        public ExternalOperationOutputIdentity OutputIdentity => identity;
        public bool Supports(DurableOperationNode node) => node.Action == key;
        public ValueTask<DurableExecutionResult> ExecuteAsync(DurableOperation operation, CancellationToken cancellationToken)
        { Calls++; return ValueTask.FromResult(new DurableExecutionResult(DurableExecutionOutcome.RetryableFailure, operation)); }
    }
    private sealed class ReadOnlyRoutingHandler(DurableActionExecutionKey key, ExternalOperationOutputIdentity identity)
        : RoutingHandler(key, identity), IReadOnlyResourceObservationHandler;
    private sealed class RoutingOutput(DurableActionExecutionKey key, ExternalOperationOutputIdentity identity) : IResourceReferenceOutputContract
    {
        public DurableActionExecutionKey Producer => key;
        public ExternalOperationOutputIdentity Identity => identity;
        public bool Validate(DurableOperationNode node, ExternalOperationOutput output) => false;
        public bool ValidateReferenceIdentities(AcceptedOperation accepted, IReadOnlyList<ProviderResourceReservation> identities) => false;
        public bool ValidateObservationEvidence(AcceptedOperation accepted, DurableActionPayload evidence) =>
            throw new InvalidOperationException("Dispatch must not probe actual evidence validation.");
    }

    private const string OneResource =
        """
        "resources":{"database":{"type":"postgresql.database/v1alpha1","providerRef":"primary","properties":{"name":"appdb"}}}
        """;

    private static DurableOperationKey HarnessKey() => new(ApplicationDeploymentId.New(),
        DeploymentGeneration.Create(1), OperationId.Create("database-create"));

    private static (PostgreSqlDurableOperationExecutor Executor, FakeJournal Journal, FakeTarget Target,
        TestHooks Hooks) Harness(Fixture? fixture = null, DurableOperationSerialization? serialization = null)
    {
        fixture ??= new Fixture();
        var attemptId = fixture.AttemptId;
        var journal = new FakeJournal(
            new DurableOperation(HarnessKey(), fixture.State, EnvironmentRecordId.New(),
                ApplicationRecordId.New(),
                ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1)),
                fixture.ProviderInstance, ProviderConfigurationRevisionNumber.Create(7),
                "haby.postgresql.database/v1alpha1", DateTimeOffset.UnixEpoch, null, fixture.Reason,
                attemptId, fixture.AttemptNumber,
                fixture.State == DurableOperationState.Dispatching ? DateTimeOffset.UnixEpoch : null, null))
        {
            ThrowOnMarkerCommit = fixture.ThrowOnMarkerCommit,
            ThrowOnRecordSuccess = fixture.ThrowOnRecordSuccess
        };
        if (fixture.OpenAttempt)
            journal.Attempts.Add(new DurableOperationAttempt(attemptId!.Value, 1,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null));
        var input = new DurableActionInputReferences(journal.Operation.Environment, journal.Operation.ProviderInstance,
            journal.Operation.ConfigurationRevision, journal.Operation.ImplementationId);
        var spec = (fixture.Manifest ?? Prepare(OneResource)).Declaration.Spec;
        var resource = spec.Resources.FirstOrDefault();
        var node = new DurableOperationNode(journal.Operation.Key.OperationId, ManifestLocalId.Create("database"),
            PostgreSqlDatabaseCreateAction.RegistrationKey, input,
            new(PostgreSqlDatabaseCreateAction.Format, "{\"DatabaseName\":\"appdb\"}"), []);
        journal.SetNode(node);
        var hooks = new TestHooks();
        hooks.BeforeMarker = fixture.BeforeMarker;
        hooks.AfterMarker = fixture.AfterMarker;
        var target = new FakeTarget(journal.Log)
        {
            Absence = fixture.Absence,
            Confirm = fixture.Confirm,
            Dispatch = fixture.Dispatch,
            CancelOnCheck = fixture.CancelDuringCheck ? (Action?)hooks.Cancel : null
        };
        var executor = new PostgreSqlDurableOperationExecutor(journal,
            target, hooks,
            new FixedClock(DateTimeOffset.UnixEpoch), serialization ?? new DurableOperationSerialization(), new TestOutputs(journal));
        return (executor, journal, target, hooks);
    }

    private static ManifestRevision Prepare(string specMembers)
    {
        var payload = Encoding.UTF8.GetBytes(
            "{\"applicationVersion\":\"1.0\",\"manifest\":{\"apiVersion\":\"haby.dev/v1alpha1\"," +
            "\"kind\":\"Application\",\"metadata\":{\"id\":\"example\"},\"spec\":{" + specMembers + "}}}");
        var prepared = Assert.IsType<ManifestCandidateResult.Valid>(
            ManifestCandidatePipeline.Prepare(payload, Catalog));
        var candidate = prepared.Candidate;
        return new ManifestRevision(ManifestRevisionId.New(),
            ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1)),
            candidate.ApplicationId, candidate.ApplicationVersion, candidate.Declaration.InputApiVersion,
            candidate.Declaration.NormalizedModelVersion, candidate.Declaration, candidate.Warnings,
            new ImportAuditMetadata("actor", DateTimeOffset.UnixEpoch));
    }

    private sealed class Fixture
    {
        public DurableOperationState State { get; init; } = DurableOperationState.Pending;
        public DurableOperationReason? Reason { get; init; }
        public Guid? AttemptId { get; init; }
        public long AttemptNumber { get; init; }
        public bool OpenAttempt { get; init; }
        public ProviderInstanceId ProviderInstance { get; init; } = ProviderInstanceId.New();
        public ManifestRevision? Manifest { get; init; }
        public bool CorruptManifest { get; init; }
        public bool ThrowOnMarkerCommit { get; init; }
        public bool ThrowOnRecordSuccess { get; init; }
        public PostgreSqlDatabaseAbsenceOutcome Absence { get; init; } = PostgreSqlDatabaseAbsenceOutcome.Absent;
        public PostgreSqlDatabaseAbsenceOutcome Confirm { get; init; } = PostgreSqlDatabaseAbsenceOutcome.Present;
        public PostgreSqlDatabaseCreateDispatchOutcome Dispatch { get; init; } = PostgreSqlDatabaseCreateDispatchOutcome.Created;
        public bool CancelDuringCheck { get; init; }
        public Func<CancellationToken, ValueTask>? BeforeMarker { get; init; }
        public Func<CancellationToken, ValueTask>? AfterMarker { get; init; }
    }

    private sealed class FakeManifests(ManifestRevision revision, bool corrupt) : IManifestRevisionQuery
    {
        public ValueTask<ManifestRevision?> FindAsync(ManifestRevisionRef reference,
            CancellationToken cancellationToken = default) => corrupt
                ? throw new InvalidDataException("Stored manifest revision is corrupt.")
                : new(revision);
    }

    private sealed class FakeJournal(DurableOperation operation) : IDurableOperationJournal
    {
        public ValueTask<DurableGenerationProgress?> ProgressAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation, CancellationToken cancellationToken) =>
            ValueTask.FromResult<DurableGenerationProgress?>(new(deployment, generation, 1, null, [new(Operation, [])]) { Reused = ReuseStatus is null ? 0 : 1 });
        public ResourceReuseValidationStatus? ReuseStatus { get; set; }
        public ValueTask<ResourceReuseValidationResult> ValidateReuseAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation,
            DurableActionAdmission admission, CancellationToken cancellationToken, OperationId? operation = null) =>
            ValueTask.FromResult(new ResourceReuseValidationResult(ReuseStatus ?? ResourceReuseValidationStatus.Confirmed));
        public void SetNode(DurableOperationNode node) => Operation = Operation with { Node = node };
        public List<string> Log { get; } = [];
        public List<DurableOperationAttempt> Attempts { get; } = [];
        public bool ThrowOnMarkerCommit { get; init; }
        public bool ThrowOnRecordSuccess { get; init; }
        public bool AppliedGenerationAdvanced { get; private set; }
        public DurableOperation Operation { get; private set; } = operation;

        public void SeedUncertain(Guid attemptId)
        {
            Operation = Operation with
            {
                State = DurableOperationState.NeedsAttention,
                Reason = DurableOperationReason.UncertainAfterDispatch,
                AttemptId = attemptId,
                AttemptNumber = 1,
                DispatchedAt = DateTimeOffset.UnixEpoch,
                FinalizedAt = DateTimeOffset.UnixEpoch
            };
            Attempts.Add(new DurableOperationAttempt(attemptId, 1, DateTimeOffset.UnixEpoch,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DurableAttemptOutcome.Uncertain));
        }

        public ValueTask<DurableOperation?> FindAsync(DurableOperationKey key,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<DurableOperation?>(Operation);
        }

        public ValueTask<IReadOnlyList<DurableOperationAttempt>> FindAttemptsAsync(
            DurableOperationKey key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<IReadOnlyList<DurableOperationAttempt>>(Attempts);
        }

        public ValueTask<DurableBeginAttemptResult> TryBeginAttemptAsync(DurableOperationKey key,
            DateTimeOffset at, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Operation.State is not (DurableOperationState.Pending or DurableOperationState.Preparing))
                return new ValueTask<DurableBeginAttemptResult>(new DurableBeginAttemptResult.Terminal(Operation));
            var attemptId = Guid.CreateVersion7();
            for (var index = 0; index < Attempts.Count; index++)
                if (Attempts[index].FinishedAt is null)
                    Attempts[index] = Attempts[index] with
                    { FinishedAt = at, Outcome = DurableAttemptOutcome.AbandonedBeforeDispatch };
            var number = Operation.AttemptNumber + 1;
            Operation = Operation with
            {
                State = DurableOperationState.Preparing,
                AttemptId = attemptId,
                AttemptNumber = number,
                Reason = null,
                UpdatedAt = at
            };
            Attempts.Add(new DurableOperationAttempt(attemptId, number, at, null, null, null));
            return new ValueTask<DurableBeginAttemptResult>(
                new DurableBeginAttemptResult.Started(Operation, attemptId, number));
        }

        public ValueTask<DurableMarkerResult> TryCommitDispatchMarkerAsync(DurableOperationKey key,
            Guid attemptId, DateTimeOffset at, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ThrowOnMarkerCommit) throw new InvalidOperationException("The marker commit result is uncertain.");
            if (Operation.State != DurableOperationState.Preparing || Operation.AttemptId != attemptId)
                return new ValueTask<DurableMarkerResult>(new DurableMarkerResult.Rejected(Operation));
            Operation = Operation with
            {
                State = DurableOperationState.Dispatching,
                DispatchedAt = at,
                UpdatedAt = at
            };
            CloseAttempt(attemptId, at, dispatched: true);
            Log.Add("marker");
            return new ValueTask<DurableMarkerResult>(new DurableMarkerResult.Committed());
        }

        public ValueTask<bool> TryCloseAttemptBeforeDispatchAsync(DurableOperationKey key, Guid attemptId,
            DurableAttemptOutcome outcome, DurableOperationReason? reason, DateTimeOffset at,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return new ValueTask<bool>(false);
            if (Operation.State != DurableOperationState.Preparing || Operation.AttemptId != attemptId)
                return new ValueTask<bool>(false);
            Operation = Operation with { Reason = reason, UpdatedAt = at };
            CloseAttempt(attemptId, at, outcome: outcome);
            return new ValueTask<bool>(true);
        }

        public ValueTask<bool> TryFinalizeFailureAsync(DurableOperationKey key, Guid attemptId,
            DurableOperationState terminal, DurableOperationReason reason, DateTimeOffset at,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Operation.AttemptId != attemptId ||
                Operation.State is not (DurableOperationState.Preparing or
                    DurableOperationState.Dispatching))
                return new ValueTask<bool>(false);
            Operation = Operation with
            {
                State = terminal,
                Reason = reason,
                FinalizedAt = at,
                UpdatedAt = at
            };
            CloseAttempt(attemptId, at, outcome: terminal == DurableOperationState.NeedsAttention
                ? DurableAttemptOutcome.Uncertain
                : reason switch
                {
                    DurableOperationReason.Conflict => DurableAttemptOutcome.Conflict,
                    DurableOperationReason.ServerRejected => DurableAttemptOutcome.ServerRejected,
                    _ => DurableAttemptOutcome.FailedBeforeDispatch
                });
            return new ValueTask<bool>(true);
        }

        public ValueTask<bool> TryRecoverDispatchingAsync(DurableOperationKey key, DateTimeOffset at,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Operation.State != DurableOperationState.Dispatching) return new ValueTask<bool>(false);
            Operation = Operation with
            {
                State = DurableOperationState.NeedsAttention,
                Reason = DurableOperationReason.UncertainAfterDispatch,
                FinalizedAt = at,
                UpdatedAt = at
            };
            for (var index = 0; index < Attempts.Count; index++)
                if (Attempts[index].FinishedAt is null)
                    Attempts[index] = Attempts[index] with
                    { FinishedAt = at, Outcome = DurableAttemptOutcome.Uncertain };
            Log.Add("recover");
            return new ValueTask<bool>(true);
        }

        public ValueTask<bool> TryRecordSuccessAsync(DurableOperationKey key, Guid attemptId, DateTimeOffset at,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
            if (ThrowOnRecordSuccess) throw new InvalidOperationException("Terminal persistence failed.");
            if (Operation.State != DurableOperationState.Dispatching || Operation.AttemptId != attemptId)
                return new ValueTask<bool>(false);
            Operation = Operation with { State = DurableOperationState.Succeeded, FinalizedAt = at, UpdatedAt = at };
            CloseAttempt(attemptId, at, outcome: DurableAttemptOutcome.Succeeded);
            AppliedGenerationAdvanced = true;
            Log.Add("success-recorded");
            return new ValueTask<bool>(true);
        }

        private void CloseAttempt(Guid attemptId, DateTimeOffset at, bool dispatched = false,
            DurableAttemptOutcome? outcome = null)
        {
            for (var index = 0; index < Attempts.Count; index++)
                if (Attempts[index].AttemptId == attemptId)
                    Attempts[index] = Attempts[index] with
                    {
                        DispatchedAt = dispatched ? at : Attempts[index].DispatchedAt,
                        FinishedAt = outcome is null ? Attempts[index].FinishedAt : at,
                        Outcome = outcome ?? Attempts[index].Outcome
                    };
        }
    }

    private sealed class FakeRecoveryDecisions : IPostgreSqlDatabaseRecoveryJournal
    {
        public int AssignCalls { get; private set; }
        public ValueTask<PostgreSqlDatabaseRecoveryAudit?> FindDecisionAsync(DurableOperationKey key,
            Guid attemptId, CancellationToken cancellationToken) => new((PostgreSqlDatabaseRecoveryAudit?)null);
        public ValueTask<PostgreSqlDatabaseAssignmentResult> TryAssignAsync(
            AssignExistingPostgreSqlDatabase command, DateTimeOffset at, CancellationToken cancellationToken, string? observedTarget = null)
        {
            AssignCalls++;
            return new(new PostgreSqlDatabaseAssignmentResult(PostgreSqlDatabaseAssignmentOutcome.Assigned,
                new PostgreSqlDatabaseRecoveryReceipt(Guid.CreateVersion7(), command.Key,
                    command.ExpectedAttemptId, command.Reason, command.TechnicalActor, at, 1)));
        }
    }

    private sealed class TestOutputs(FakeJournal journal) : IExternalOperationOutputs
    {
        public ValueTask<AcceptedOperation?> FindAcceptedAsync(DurableOperationKey key, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<ExternalOperationOutput?> ConsumeAsync(DurableOperationKey key, OperationOutputRef selector, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<bool> CompleteAsync(DurableOperationKey key, Guid attempt, ExternalOperationOutput output, DateTimeOffset at, CancellationToken token)
        {
            Assert.NotNull(PostgreSqlDatabaseOutputContract.Decode(output));
            return journal.TryRecordSuccessAsync(key, attempt, at, token);
        }
    }

    private sealed class FakeTarget(List<string> log) : IPostgreSqlDatabaseCreateTarget
    {
        public async ValueTask<PostgreSqlDatabaseOutput?> ReadDatabaseEvidenceAsync(PostgreSqlDatabaseCreateInput input, CancellationToken token) =>
            await CheckDatabaseAbsentAsync(input, token) == PostgreSqlDatabaseAbsenceOutcome.Present ? new(input.DatabaseName, 42, 2200) : null;

        public List<PostgreSqlDatabaseCreateInput> Inputs { get; } = [];
        public PostgreSqlDatabaseAbsenceOutcome Absence { get; init; } = PostgreSqlDatabaseAbsenceOutcome.Absent;
        public PostgreSqlDatabaseAbsenceOutcome Confirm { get; init; } = PostgreSqlDatabaseAbsenceOutcome.Present;
        public PostgreSqlDatabaseCreateDispatchOutcome Dispatch { get; init; } = PostgreSqlDatabaseCreateDispatchOutcome.Created;
        public Action? CancelOnCheck { get; init; }
        private bool Dispatched;

        public ValueTask<PostgreSqlDatabaseAbsenceOutcome> CheckDatabaseAbsentAsync(PostgreSqlDatabaseCreateInput input,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Inputs.Add(input);
            if (CancelOnCheck is { } cancel)
            {
                cancel();
                throw new OperationCanceledException(cancellationToken);
            }

            log.Add(Dispatched ? "confirm" : "check");
            return new ValueTask<PostgreSqlDatabaseAbsenceOutcome>(Dispatched ? Confirm : Absence);
        }

        public ValueTask<PostgreSqlDatabaseCreateDispatchOutcome> DispatchCreateAsync(PostgreSqlDatabaseCreateInput input,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            log.Add("create");
            Dispatched = true;
            return new ValueTask<PostgreSqlDatabaseCreateDispatchOutcome>(Dispatch);
        }
    }

    private sealed class TestHooks : IDurableCreateDispatchFaultHooks
    {
        private readonly CancellationTokenSource _source = new();
        public Func<CancellationToken, ValueTask>? BeforeMarker { get; set; }
        public Func<CancellationToken, ValueTask>? AfterMarker { get; set; }
        public CancellationToken Token => _source.Token;
        public void Cancel() => _source.Cancel();
        public ValueTask BeforeDispatchMarkerAsync(CancellationToken cancellationToken) =>
            BeforeMarker?.Invoke(cancellationToken) ?? ValueTask.CompletedTask;
        public ValueTask AfterDispatchMarkerCommittedAsync(CancellationToken cancellationToken) =>
            AfterMarker?.Invoke(cancellationToken) ?? ValueTask.CompletedTask;
        public ValueTask DuringCreateCommandAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask BeforeSuccessPersistedAsync(CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
