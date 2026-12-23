using System.Text.Json;
using Haby.Application;
using Haby.Domain;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class ConfiguredCorrectiveAdapterObservationTests
{
    private readonly DeploymentIntent intent = KernelTests.Intent() with { Owner = Guid.CreateVersion7() };
    private ProviderInput.Workload Workload => new(ManifestLocalId.Create(intent.Component), ManifestLocalId.Create(intent.Workload));
    private ApplicationDeploymentId Deployment => ApplicationDeploymentId.Parse(intent.Owner.ToString());
    private InternalActionContext Context => new(new(Deployment, DeploymentGeneration.Create(intent.TargetGeneration), OperationId.Create("fixture")),
        null!, Workload, null!, null!, "fixture", intent.Operation, intent.ManagedWorkload, null);

    [Theory]
    [InlineData("ready", "000")]
    [InlineData("paused", "001")]
    [InlineData("deleting", "002")]
    [InlineData("controller", "004")]
    [InlineData("total", "008")]
    [InlineData("updated", "010")]
    [InlineData("ready-available", "060")]
    [InlineData("available", "040")]
    [InlineData("unavailable", "080")]
    [InlineData("condition-available", "100")]
    [InlineData("condition-progressing", "200")]
    [InlineData("condition-replica-failure", "400")]
    [InlineData("condition-deadline", "a00")]
    [InlineData("all", "fff")]
    public void Returned_observation_reports_only_the_unmet_predicates(string kind, string mask)
    {
        var fixture = Sample();
        var evidence = fixture.Evidence;
        var desired = evidence.Desired;
        evidence = kind switch
        {
            "paused" => evidence with { Paused = true },
            "deleting" => evidence with { Deleting = true },
            "controller" => evidence with { ObservedGeneration = 0 },
            "total" => evidence with { Total = desired + 1 },
            "updated" => evidence with { Updated = 0 },
            "ready-available" => evidence with { Ready = 0, Available = 0 },
            "available" => evidence with { Available = 0 },
            "unavailable" => evidence with { Unavailable = 1 },
            "condition-available" => evidence with { ConditionFlags = 1 },
            "condition-progressing" => evidence with { ConditionFlags = 2 },
            "condition-replica-failure" => evidence with { ConditionFlags = 4 },
            "condition-deadline" => evidence with { ConditionFlags = 10 },
            "all" => evidence with
            {
                Paused = true,
                Deleting = true,
                ObservedGeneration = 0,
                Total = 0,
                Updated = 0,
                Ready = 0,
                Available = 0,
                Unavailable = 1,
                ConditionFlags = 15
            },
            _ => evidence
        };
        var capture = new ConfiguredCorrectiveAdapterObservation();
        using var scope = capture.Open(Deployment, intent.TargetGeneration, Workload);
        var result = kind == "ready" ? fixture.Observation : new(RolloutOutcome.Pending,
            (evidence.ConditionFlags & 8) != 0 ? "progress-deadline" : "rollout-pending",
            Contract: DeploymentReadiness.Contract, Evidence: JsonSerializer.Serialize(evidence, ReadinessMetadata.Default.DeploymentStatusEvidence));
        scope.Returned(Context, fixture.Intent, fixture.Receipt, result);
        Assert.Equal(mask, ConfiguredCorrectiveAdapterObservation.Terminal(scope.Close()));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-contract")]
    [InlineData("malformed")]
    [InlineData("too-long")]
    [InlineData("wrong-receipt")]
    [InlineData("wrong-intent")]
    public void Invalid_later_matching_observation_replaces_previous_flags_with_unknown(string kind)
    {
        var fixture = Sample();
        var capture = new ConfiguredCorrectiveAdapterObservation();
        using var scope = capture.Open(Deployment, intent.TargetGeneration, Workload);
        scope.Returned(Context, fixture.Intent, fixture.Receipt, fixture.Observation);
        var result = kind switch
        {
            "missing" => fixture.Observation with { Evidence = null },
            "wrong-contract" => fixture.Observation with { Contract = "protected-contract" },
            "malformed" => fixture.Observation with { Evidence = "{protected-json" },
            "too-long" => fixture.Observation with { Evidence = new string('x', 16385) },
            _ => fixture.Observation
        };
        var wrongIntent = DeploymentIntents.Encode(intent with { Owner = Guid.NewGuid() });
        var wrongReceipt = DeploymentIntents.Encode(DeploymentIntents.DecodeReceipt(fixture.Receipt) with { Uid = "other-uid" });
        scope.Returned(Context, kind == "wrong-intent" ? wrongIntent : fixture.Intent, kind == "wrong-receipt" ? wrongReceipt : fixture.Receipt, result);
        Assert.Equal("unknown", ConfiguredCorrectiveAdapterObservation.Terminal(scope.Close()));
    }

    [Fact]
    public async Task Original_overloads_and_authority_capabilities_are_forwarded_and_closed_scope_cannot_be_updated()
    {
        var fixture = Sample();
        var capture = new ConfiguredCorrectiveAdapterObservation();
        var inner = new HandledRead(fixture.Observation);
        var wrapper = new ConfiguredCorrectiveReadinessHandler(inner, capture);
        IInternalReadinessHandler reads = wrapper;
        using var token = new CancellationTokenSource();
        var admission = new Admission(token.Token);
        using var scope = capture.Open(Deployment, intent.TargetGeneration, Workload);
        var context = Context;
        Assert.Same(fixture.Observation, await reads.ReadinessAsync(context, fixture.Intent, fixture.Receipt, token.Token));
        Assert.Same(fixture.Observation, await reads.ReadinessAsync(context, fixture.Intent, fixture.Receipt, admission, token.Token));
        Assert.Equal(1, inner.Plain);
        Assert.Equal(1, inner.Admitted);
        Assert.Equal(1, admission.Reads);
        Assert.Same(admission, inner.Admission);
        Assert.Equal(token.Token, inner.Token);
        Assert.Same(context, inner.Context);
        Assert.Equal(fixture.Intent, inner.Intent);
        Assert.Equal(fixture.Receipt, inner.Receipt);
        Assert.Same(inner.Contract, wrapper.Contract);
        Assert.True(wrapper.UpdatesObject && wrapper.ObservationRecovery && wrapper.RequiresRuntimePublication);
        Assert.Equal(inner.Delta, ((IInternalWorkloadUpdatePlanner)wrapper).CaptureUpdate(Context, null!, "fixture", fixture.Intent, fixture.Receipt));
        Assert.Same(inner.Confirmed, ((IInternalWorkloadCorrectionPlanner)wrapper).CaptureConfirmedObject(Context, fixture.Intent, fixture.Receipt));
        Assert.Same(inner.Correction, ((IInternalWorkloadCorrectionPlanner)wrapper).CaptureCorrection(null!, "old", null!, "new", Workload));
        Assert.Same(inner.Recipients, await wrapper.ObserveRecipientsAsync(Context, fixture.Intent, fixture.Receipt, new(), token.Token));
        Assert.Equal(inner.MaximumObservationCalls, wrapper.MaximumObservationCalls);
        Assert.True(wrapper.ValidateRecipients(fixture.Intent, fixture.Receipt, inner.Recipients));

        var invalid = fixture.Observation with { Evidence = null };
        inner.Next = Task.FromResult(invalid);
        var other = Context with { Key = Context.Key with { DeploymentId = ApplicationDeploymentId.New() } };
        var wrongGeneration = Context with { Key = Context.Key with { Generation = DeploymentGeneration.Create(intent.TargetGeneration + 1) } };
        var wrongWorkload = Context with { Subject = Workload with { Id = ManifestLocalId.Create("unrelated") } };
        Assert.Same(invalid, await reads.ReadinessAsync(other, fixture.Intent, fixture.Receipt, token.Token));
        Assert.Same(invalid, await reads.ReadinessAsync(wrongGeneration, fixture.Intent, fixture.Receipt, token.Token));
        Assert.Same(invalid, await reads.ReadinessAsync(wrongWorkload, fixture.Intent, fixture.Receipt, token.Token));

        var late = new TaskCompletionSource<RolloutObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
        inner.Next = late.Task;
        var pending = reads.ReadinessAsync(Context, fixture.Intent, fixture.Receipt, token.Token);
        Assert.Equal("000", ConfiguredCorrectiveAdapterObservation.Terminal(scope.Close()));
        using var successor = capture.Open(Deployment, intent.TargetGeneration, Workload);
        successor.Returned(Context, fixture.Intent, fixture.Receipt, fixture.Observation);
        late.SetResult(invalid);
        Assert.Same(invalid, await pending);
        Assert.Equal("000", ConfiguredCorrectiveAdapterObservation.Terminal(scope.Close()));
        Assert.Equal("000", ConfiguredCorrectiveAdapterObservation.Terminal(successor.Close()));
    }

    private (string Intent, string Receipt, RolloutObservation Observation, DeploymentStatusEvidence Evidence) Sample()
    {
        var obj = DeploymentReadinessTests.ReadyObject(intent);
        var receipt = DeploymentObjects.Receipt(obj, intent, ConfirmationSource.Response);
        var result = DeploymentReadiness.Evaluate(obj, intent, receipt);
        Assert.Equal(RolloutOutcome.Ready, result.Outcome);
        return (DeploymentIntents.Encode(intent), DeploymentIntents.Encode(receipt), result,
            JsonSerializer.Deserialize(result.Evidence!, ReadinessMetadata.Default.DeploymentStatusEvidence)!);
    }

    private sealed class Admission(CancellationToken expected) : IReadinessReadAdmission
    {
        internal int Reads;
        public ValueTask<RolloutObservation> RunAsync(Func<CancellationToken, ValueTask<RolloutObservation>> read, CancellationToken token)
        {
            Assert.Equal(expected, token);
            Reads++;
            return read(token);
        }
    }

    private sealed class HandledRead(RolloutObservation result) : IInternalActionHandler, IInternalReadinessHandler,
        IInternalRecipientObserver, IInternalWorkloadUpdatePlanner, IInternalWorkloadCorrectionPlanner
    {
        internal int Plain, Admitted;
        internal CancellationToken Token;
        internal IReadinessReadAdmission? Admission;
        internal Task<RolloutObservation>? Next;
        internal InternalActionContext? Context;
        internal string? Intent, Receipt;
        internal DurableActionPayload Delta { get; } = new("fixture", "fixture");
        internal CorrectiveConfirmedObject Confirmed { get; } = new("fixture", "fixture");
        internal CorrectiveImageDelta Correction { get; } = new("old", "new");
        internal RecipientObservation Recipients { get; } = new(false, "fixture");
        public InternalActionContract Contract { get; } = new("fixture", "fixture", "fixture", "fixture", "fixture", "fixture", "fixture");
        public bool ObservationRecovery => true;
        public bool UpdatesObject => true;
        public bool RequiresRuntimePublication => true;
        public string Prepare(InternalActionContext context) => "fixture";
        public bool Validate(InternalActionContext context, string payload) => true;
        public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation) => true;
        public ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token) => throw new NotSupportedException();
        public int ObservationSeconds(string intent, string receipt) => 12;
        public bool ValidateObservation(string intent, string receipt, RolloutObservation observation) => true;
        public ValueTask<RolloutObservation> ReadinessAsync(InternalActionContext context, string intent, string receipt, CancellationToken token)
        {
            Plain++;
            Token = token;
            (Context, Intent, Receipt) = (context, intent, receipt);
            return Next is { } task ? new(task) : ValueTask.FromResult(result);
        }
        public ValueTask<RolloutObservation> ReadinessAsync(InternalActionContext context, string intent, string receipt, IReadinessReadAdmission admission, CancellationToken token)
        {
            Admitted++;
            Admission = admission;
            Token = token;
            (Context, Intent, Receipt) = (context, intent, receipt);
            return admission.RunAsync(_ => ValueTask.FromResult(result), token);
        }
        public int MaximumObservationCalls => 5;
        public ValueTask<RecipientObservation> ObserveRecipientsAsync(InternalActionContext context, string intent, string receipt, RecipientObservationOptions options, CancellationToken token) => ValueTask.FromResult(Recipients);
        public bool ValidateRecipients(string intent, string receipt, RecipientObservation observation) => ReferenceEquals(observation, Recipients);
        public DurableActionPayload CaptureUpdate(InternalActionContext previous, DurablePlanningInputs target, string targetVersion, string intent, string receipt) => Delta;
        public CorrectiveConfirmedObject CaptureConfirmedObject(InternalActionContext previous, string intent, string receipt) => Confirmed;
        public CorrectiveImageDelta CaptureCorrection(DurablePlanningInputs previous, string previousVersion, DurablePlanningInputs target, string targetVersion, ProviderInput.Workload subject, WorkloadAdoptionMember? retainedAdoption = null) => Correction;
    }
}
