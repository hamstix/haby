using Haby.Application;
using Haby.Persistence.PostgreSql;
using Xunit;

namespace Haby.Persistence.PostgreSql.Tests;

public sealed class OperatorAdmissionRegistrationTests
{
    [Fact]
    public void Ambiguous_subject_handlers_refuse_at_composition_before_any_catalog_or_effect_call()
    {
        var handler = new Handler();
        var deletion = new Deletion();
        Assert.Throws<InvalidOperationException>(() => new PostgreSqlOperatorDeploymentAdmission(null!, null!, null!, [deletion]));
        Assert.Throws<InvalidOperationException>(() => new InternalDurableActions(null!, [deletion], [], [], null!, null!, null!));
        InternalDurableActions Compose(params IInternalDeletionHandler[] values) =>
            new(null!, [handler], [], [], null!, null!, null!, deletionRegistrations: values);
        Assert.Throws<InvalidOperationException>(() => Compose(deletion, deletion));
        Assert.NotNull(Compose(deletion));
        Assert.Throws<InvalidOperationException>(() => new PostgreSqlOperatorDeploymentAdmission(null!, null!, null!, [handler, handler]));
        Assert.IsAssignableFrom<IOperatorDeploymentAdmission>(new PostgreSqlOperatorDeploymentAdmission(null!, null!, null!, []));
    }

    [Fact]
    public void Release_adoption_target_requires_the_exact_deployment_registration()
    {
        IInternalActionHandler handler = new Handler("target");
        var intent = new WorkloadAdoptionMember("consumer", "main", Guid.NewGuid(), 1, "test",
            [new("deployment", AdoptionObjectAction.Adopt)]);
        var selected = WorkloadAdoptionAction.Require([handler], "target");
        var addition = new WorkloadAddition(intent, new("acquisition", "{}"), [], new("target", 1, "consumer"),
            [WorkloadAddition.Pin("deployment", handler.Contract, handler.ObservationRecovery)]);
        addition.RequireHandler("target", selected);
        Assert.Throws<InvalidDataException>(() => addition.RequireHandler("target", new Handler()));
        Assert.Throws<InvalidDataException>(() => addition.RequireHandler("service", selected));
        Assert.Throws<InvalidDataException>(() => (addition with
        {
            ActionPins = [WorkloadAddition.Pin("target", handler.Contract, handler.ObservationRecovery)]
        }).RequireHandler("target", selected));
    }

    [Fact]
    public async Task Withdrawal_checks_every_changed_controller_and_rejects_bad_or_incomplete_readiness()
    {
        var ready = new Probe(new(RolloutOutcome.Ready, "ready"));
        var held = new Probe(new(RolloutOutcome.Suspended, "held"));
        var pending = new Probe(new(RolloutOutcome.Pending, "waiting", true));
        InternalDurableActions.WithdrawalTarget Target(Probe probe, bool hold = false) => new(probe, null!, "intent", "receipt", hold, DateTimeOffset.UtcNow.AddMinutes(1), false);
        var budget = new InternalDurableActions.WithdrawalBudget(TimeProvider.System);
        Task<bool> Read(params InternalDurableActions.WithdrawalTarget[] targets) => budget.ReadyAsync(targets, default);
        Assert.True(await Read(Target(ready), Target(held, true)));
        Assert.False(await Read(Target(ready), Target(pending), Target(held, true)));
        Assert.Equal(2, ready.Reads);
        Assert.Equal(1, pending.Reads);
        Assert.Equal(1, held.Reads);
        Assert.False(await Read(Target(held)));
        Assert.False(await Read(Target(ready, true)));
        Assert.False(await Read(Target(new(new(RolloutOutcome.Conflict, "conflict")))));
        Assert.False(await Read(Target(new(new(RolloutOutcome.Ready, "ready", true)))));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(Target(new(new(RolloutOutcome.Ready, "invalid")))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            budget.ReadyAsync([Target(ready)], new CancellationToken(true)));
        Assert.Equal(3, ready.Reads);
        var expired = Target(ready) with { Deadline = DateTimeOffset.UtcNow.AddSeconds(-1) };
        Assert.False(await Read(expired));
        Assert.False(await Read(Target(ready) with { Expired = true }));
        Assert.Equal(3, ready.Reads);
    }

    private sealed class Probe(RolloutObservation result) : IInternalReadinessHandler
    {
        internal int Reads;
        public int ObservationSeconds(string intent, string receipt) => 60;
        public bool ValidateObservation(string intent, string receipt, RolloutObservation observation) =>
            intent == "intent" && receipt == "receipt" && observation == result && observation.Code != "invalid";
        public ValueTask<RolloutObservation> ReadinessAsync(InternalActionContext context, string intent, string receipt, CancellationToken token)
        {
            Reads++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Deletion : Handler, IInternalDeletionHandler
    {
        public override InternalActionContract Contract { get; } = new("sample.workload/v1", "sample", "sample.config/v1", "sample.impl/v1", "sample.delete/v1", "sample.intent/v1", "sample.receipt/v1");
        public override bool ObservationRecovery => true;
        public WorkloadDeletionStage? DeletionStage(WorkloadDeletion deletion) => WorkloadDeletionStage.Controller;
        public int VacancyCalls(WorkloadDeletion final, RecipientObservationOptions options) => throw new InvalidOperationException();
        public bool ValidateDeletion(WorkloadDeletion deletion, DurableOperationKey key, Guid marker, string intent, string receipt, bool observed) =>
            throw new InvalidOperationException();
    }

    private class Handler(string? effectRole = null) : IInternalActionHandler
    {
        public string? AdoptionEffectRole => effectRole;
        public virtual InternalActionContract Contract { get; } = new("sample.workload/v1", "sample", "sample.config/v1", "sample.impl/v1", "sample.create/v1", "sample.intent/v1", "sample.receipt/v1");
        public virtual bool ObservationRecovery => false;
        public string Prepare(InternalActionContext context) => throw new InvalidOperationException();
        public bool Validate(InternalActionContext context, string payload) => throw new InvalidOperationException();
        public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation) => throw new InvalidOperationException();
        public ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token) => throw new InvalidOperationException();
        public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token) => throw new InvalidOperationException();
    }
}
