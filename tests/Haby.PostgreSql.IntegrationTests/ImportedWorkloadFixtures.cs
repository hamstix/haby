using Haby.Application;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    // Reuse the existing real adapter preparation/receipt fixtures. Only Kubernetes I/O is synthetic.
    internal sealed record ImportedWorkloadFixture(IInternalActionHandler Create, IInternalActionHandler Identity,
        IInternalActionHandler Update, Func<int> CreateWrites, Func<int> UpdateWrites,
        Action<int> SetOldRecipients, Action<bool> SetProgressDeadlineExceeded);
    internal static ImportedWorkloadFixture ImportedWorkloadHandlers(bool distinctOwnedUids = false, bool distinctAccounts = false,
        bool retainedPrimary = false)
    {
        ConfiguredSubmissionFixture create = retainedPrimary ? new RetainedSubmissionFixture() : new();
        create.DistinctOwnedUids = distinctOwnedUids;
        var identity = new IdentityFixture { DistinctAccounts = distinctAccounts };
        var update = new UpdateSubmissionFixture();
        return new(create, identity, update, () => create.Writes, () => update.Writes,
            count => update.RemainingOldRecipients = count, failed => update.ProgressDeadlineExceeded = failed);
    }

    // Retained primary reads require the original handler's maintenance capability.
    // This fixture never grants or performs a maintenance operation.
    private sealed class RetainedSubmissionFixture : ConfiguredSubmissionFixture, IInternalWorkloadMaintenance
    {
        public ValueTask<WorkloadMaintenanceSnapshot?> CaptureMaintenanceAsync(InternalActionContext origin, string intent,
            string receipt, CancellationToken token) => throw new NotSupportedException();
        public WorkloadMaintenanceEffect PrepareMaintenance(InternalActionContext origin, string intent, string receipt, Guid request,
            WorkloadMaintenanceKind kind, WorkloadMaintenanceSnapshot before, int targetReplicas) => throw new NotSupportedException();
        public ValueTask<WorkloadMaintenanceResult> ExecuteMaintenanceAsync(InternalActionContext origin, string intent,
            string receipt, WorkloadMaintenanceEffect effect, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<WorkloadMaintenanceResult> ObserveMaintenanceAsync(InternalActionContext origin, string intent,
            string receipt, WorkloadMaintenanceEffect effect, CancellationToken token, IReadinessReadAdmission? dependencyReads = null) =>
            throw new NotSupportedException();
    }
}
