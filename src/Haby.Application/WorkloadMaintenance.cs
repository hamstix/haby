using Haby.Domain;

namespace Haby.Application;

internal sealed record WorkloadMaintenanceBaseline(Guid Request, Guid? StopReference, string Uid, long Generation, int EffectiveReplicas)
{
    internal bool Valid => Request != Guid.Empty && StopReference != Guid.Empty && Uid is { Length: > 0 and <= 128 } &&
        Generation > 0 && EffectiveReplicas is >= 0 and <= 10000 && (StopReference is null || EffectiveReplicas == 0);
}

internal enum WorkloadMaintenanceKind { Stop, Start, Restart, Scale }
internal enum WorkloadMaintenanceOutcome { Completed, Pending, Conflict, Unavailable, Uncertain, NotConfirmed }

// Snapshot of a positively observed physical incarnation. Adapter evidence contains no material.
internal sealed record WorkloadMaintenanceSnapshot(string Uid, string ResourceVersion, long Generation, int Replicas,
    string TemplateHash, string? RestartMarker = null);
internal sealed record WorkloadMaintenanceEffect(Guid Request, WorkloadMaintenanceKind Kind, WorkloadMaintenanceSnapshot Before,
    int TargetReplicas)
{
    internal bool RequiresWrite => Kind == WorkloadMaintenanceKind.Restart || Before.Replicas != TargetReplicas;
}
internal sealed record WorkloadMaintenanceResult(WorkloadMaintenanceOutcome Outcome, string Code, WorkloadMaintenanceSnapshot? Observation = null, DurableActionPayload? Recipients = null);

internal interface IInternalWorkloadMaintenance
{
    ValueTask<WorkloadMaintenanceSnapshot?> CaptureMaintenanceAsync(InternalActionContext origin, string intent, string receipt, CancellationToken token);
    WorkloadMaintenanceEffect PrepareMaintenance(InternalActionContext origin, string intent, string receipt, Guid request,
        WorkloadMaintenanceKind kind, WorkloadMaintenanceSnapshot before, int targetReplicas);
    ValueTask<WorkloadMaintenanceResult> ExecuteMaintenanceAsync(InternalActionContext origin, string intent, string receipt,
        WorkloadMaintenanceEffect effect, CancellationToken token);
    ValueTask<WorkloadMaintenanceResult> ObserveMaintenanceAsync(InternalActionContext origin, string intent, string receipt,
        WorkloadMaintenanceEffect effect, CancellationToken token, IReadinessReadAdmission? dependencyReads = null);
}

internal sealed record WorkloadMaintenanceSelection(EnvironmentId Environment, Haby.Domain.ApplicationId Application, ManifestLocalId? Component,
    ManifestLocalId? Workload, WorkloadMaintenanceKind Kind, Guid Request, Guid? ExpectedStopReference, long? ExpectedGeneration, int? Replicas = null);
internal sealed record WorkloadMaintenanceMemberResult(string Component, string Workload, string State, string Code, Guid? StopReference,
    int? SavedReplicas, string? Uid);
internal sealed record WorkloadMaintenanceReply(Guid Request, string Status, Guid? Deployment = null, long? Generation = null,
    IReadOnlyList<WorkloadMaintenanceMemberResult>? Members = null);
