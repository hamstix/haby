using Haby.Application;
using Haby.Domain;

// Delegate through the real adapter, including its placement of the read admission boundary.
internal sealed class ConfiguredCorrectiveReadinessHandler : ConfiguredDeploymentUpdateHandler, IInternalReadinessHandler,
    IInternalWorkloadUpdatePlanner, IInternalWorkloadCorrectionPlanner
{
    private readonly IInternalActionHandler inner;
    private readonly ConfiguredCorrectiveAdapterObservation capture;

    internal ConfiguredCorrectiveReadinessHandler(IInternalActionHandler inner, ConfiguredCorrectiveAdapterObservation capture)
        : base(inner, null)
    {
        this.inner = inner;
        this.capture = capture;
    }

    public DurableActionPayload CaptureUpdate(InternalActionContext previous, DurablePlanningInputs target, string targetVersion, string intent, string receipt) =>
        ((IInternalWorkloadUpdatePlanner)inner).CaptureUpdate(previous, target, targetVersion, intent, receipt);
    public CorrectivePhysicalUpdate CapturePhysicalCorrection(InternalActionContext current, DurablePlanningInputs target,
        string targetVersion, CorrectivePhysicalWorkloadFact physical, CorrectiveDocumentDelta? document = null, CorrectiveSelectionDelta? selection = null) =>
        ((IInternalWorkloadCorrectionPlanner)inner).CapturePhysicalCorrection(current, target, targetVersion, physical, document, selection);
    public CorrectiveConfirmedObject CaptureConfirmedObject(InternalActionContext previous, string intent, string receipt) =>
        ((IInternalWorkloadCorrectionPlanner)inner).CaptureConfirmedObject(previous, intent, receipt);
    public CorrectiveImageDelta CaptureCorrection(DurablePlanningInputs previous, string previousVersion,
        DurablePlanningInputs target, string targetVersion, ProviderInput.Workload subject, WorkloadAdoptionMember? retainedAdoption = null) =>
        ((IInternalWorkloadCorrectionPlanner)inner).CaptureCorrection(previous, previousVersion, target, targetVersion, subject, retainedAdoption);

    async ValueTask<RolloutObservation> IInternalReadinessHandler.ReadinessAsync(InternalActionContext context, string intent, string receipt, CancellationToken token)
    {
        var scope = capture.Match(context);
        var result = await ((IInternalReadinessHandler)inner).ReadinessAsync(context, intent, receipt, token);
        scope?.Returned(context, intent, receipt, result);
        return result;
    }

    async ValueTask<RolloutObservation> IInternalReadinessHandler.ReadinessAsync(InternalActionContext context, string intent, string receipt,
        IReadinessReadAdmission admission, CancellationToken token)
    {
        var scope = capture.Match(context);
        var result = await ((IInternalReadinessHandler)inner).ReadinessAsync(context, intent, receipt, admission, token);
        scope?.Returned(context, intent, receipt, result);
        return result;
    }
}
