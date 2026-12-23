namespace Haby.Operator.Contracts;

public sealed partial class WorkloadMaintenanceRequest
{
    public bool TryReadOptions(out Guid request, out Guid? stopReference)
    {
        stopReference = null;
        if (!Guid.TryParseExact(RequestId, "D", out request) || request == Guid.Empty ||
            Action is not (WorkloadMaintenanceAction.Stop or WorkloadMaintenanceAction.Start or WorkloadMaintenanceAction.Restart or WorkloadMaintenanceAction.Scale) ||
            HasExpectedGeneration && ExpectedGeneration <= 0 || HasStopReference && Action != WorkloadMaintenanceAction.Start ||
            Action == WorkloadMaintenanceAction.Start && HasStopReference != HasExpectedGeneration ||
            (Action == WorkloadMaintenanceAction.Scale) != HasReplicas || HasReplicas && Replicas is < 0 or > 10000)
            return false;
        if (!HasStopReference) return true;
        if (!Guid.TryParseExact(StopReference, "D", out var stop) || stop == Guid.Empty) return false;
        stopReference = stop;
        return true;
    }
}
