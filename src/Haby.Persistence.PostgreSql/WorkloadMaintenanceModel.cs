using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed class WorkloadMaintenanceRequestRow
{
    public Guid Id { get; set; }
    public Guid DeploymentId { get; set; }
    public long Generation { get; set; }
    public required string Kind { get; set; }
    public required string MemberFingerprint { get; set; }
    public string? Component { get; set; }
    public string? Workload { get; set; }
    public Guid? ExpectedStopReference { get; set; }
    public long? ExpectedGeneration { get; set; }
    public int? TargetReplicas { get; set; }
    public required string Actor { get; set; }
    public DateTimeOffset AcceptedAt { get; set; }
}

internal sealed class WorkloadMaintenanceMemberRow
{
    public Guid RequestId { get; set; }
    public Guid ManagedWorkloadId { get; set; }
    public Guid DeploymentId { get; set; }
    public long OriginGeneration { get; set; }
    public required string OriginOperation { get; set; }
    public required string State { get; set; }
    public required string Code { get; set; }
    public Guid? StopReference { get; set; }
    public int? SavedReplicas { get; set; }
    public string? Uid { get; set; }
    public bool ActiveHold { get; set; }
    public bool CurrentReplicaBaseline { get; set; }
    public Guid? ReleasedBy { get; set; }
    public string? Effect { get; set; }
    public string? Observation { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed partial class ManifestCatalogDbContext
{
    internal DbSet<WorkloadMaintenanceRequestRow> WorkloadMaintenanceRequests => Set<WorkloadMaintenanceRequestRow>();
    internal DbSet<WorkloadMaintenanceMemberRow> WorkloadMaintenanceMembers => Set<WorkloadMaintenanceMemberRow>();

    private static void ConfigureWorkloadMaintenance(ModelBuilder model)
    {
        model.Entity<WorkloadMaintenanceRequestRow>(e =>
        {
            e.ToTable("workload_maintenance_requests", t => t.HasCheckConstraint("CK_maintenance_request", "member_fingerprint ~ '^[A-F0-9]{64}$' AND kind IN ('Stop', 'Start', 'Restart', 'Scale') AND ((kind = 'Scale' AND target_replicas IS NOT NULL AND target_replicas BETWEEN 0 AND 10000) OR (kind <> 'Scale' AND target_replicas IS NULL)) AND generation > 0 AND (expected_generation IS NULL OR expected_generation > 0) AND (expected_stop_reference IS NULL OR kind = 'Start')"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.MemberFingerprint).HasColumnName("member_fingerprint").HasMaxLength(64);
            e.Property(x => x.DeploymentId).HasColumnName("deployment_id");
            e.Property(x => x.Generation).HasColumnName("generation");
            e.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(16);
            e.Property(x => x.Component).HasColumnName("component").HasMaxLength(128);
            e.Property(x => x.Workload).HasColumnName("workload").HasMaxLength(128);
            e.Property(x => x.ExpectedStopReference).HasColumnName("expected_stop_reference");
            e.Property(x => x.ExpectedGeneration).HasColumnName("expected_generation");
            e.Property(x => x.TargetReplicas).HasColumnName("target_replicas");
            e.Property(x => x.Actor).HasColumnName("actor").HasMaxLength(256);
            e.Property(x => x.AcceptedAt).HasColumnName("accepted_at");
            e.HasOne<DeploymentGenerationRow>().WithMany().HasForeignKey(x => new { x.DeploymentId, x.Generation }).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<WorkloadMaintenanceMemberRow>(e =>
        {
            e.ToTable("workload_maintenance_members", t => t.HasCheckConstraint("CK_maintenance_member", "state IN ('Accepted', 'Prepared', 'Dispatched', 'Completed', 'Refused') AND origin_generation > 0 AND (saved_replicas IS NULL OR saved_replicas BETWEEN 0 AND 10000) AND ((stop_reference IS NULL AND saved_replicas IS NULL) OR (stop_reference IS NOT NULL AND saved_replicas IS NOT NULL AND uid IS NOT NULL)) AND (NOT active_hold OR (stop_reference IS NOT NULL AND released_by IS NULL)) AND (NOT current_replica_baseline OR (state = 'Completed' AND uid IS NOT NULL AND observation IS NOT NULL)) AND (effect IS NULL OR octet_length(effect) BETWEEN 1 AND 16384) AND (observation IS NULL OR octet_length(observation) BETWEEN 1 AND 16777216) AND (state NOT IN ('Prepared', 'Dispatched') OR effect IS NOT NULL) AND (state <> 'Dispatched' OR dispatched_at IS NOT NULL) AND ((state IN ('Completed', 'Refused')) = (completed_at IS NOT NULL))"));
            e.HasKey(x => new { x.RequestId, x.ManagedWorkloadId });
            e.Property(x => x.RequestId).HasColumnName("request_id");
            e.Property(x => x.ManagedWorkloadId).HasColumnName("managed_workload_id");
            e.Property(x => x.DeploymentId).HasColumnName("deployment_id");
            e.Property(x => x.OriginGeneration).HasColumnName("origin_generation");
            e.Property(x => x.OriginOperation).HasColumnName("origin_operation").HasMaxLength(128);
            e.Property(x => x.State).HasColumnName("state").HasMaxLength(16).IsConcurrencyToken();
            e.Property(x => x.Code).HasColumnName("code").HasMaxLength(128);
            e.Property(x => x.StopReference).HasColumnName("stop_reference");
            e.Property(x => x.SavedReplicas).HasColumnName("saved_replicas");
            e.Property(x => x.Uid).HasColumnName("uid").HasMaxLength(128);
            e.Property(x => x.ActiveHold).HasColumnName("active_hold").IsConcurrencyToken();
            e.Property(x => x.CurrentReplicaBaseline).HasColumnName("current_replica_baseline").IsConcurrencyToken();
            e.Property(x => x.ReleasedBy).HasColumnName("released_by");
            e.Property(x => x.Effect).HasColumnName("effect");
            e.Property(x => x.Observation).HasColumnName("observation");
            e.Property(x => x.DispatchedAt).HasColumnName("dispatched_at");
            e.Property(x => x.CompletedAt).HasColumnName("completed_at");
            e.HasIndex(x => x.ManagedWorkloadId, "MaintenanceActiveHold").IsUnique().HasFilter("active_hold").HasDatabaseName("IX_maintenance_active_hold");
            e.HasIndex(x => x.ManagedWorkloadId, "MaintenanceReplicaBaseline").IsUnique().HasFilter("current_replica_baseline").HasDatabaseName("IX_maintenance_replica_baseline");
            e.HasIndex(x => x.ManagedWorkloadId, "MaintenancePendingMember").IsUnique().HasFilter("state IN ('Accepted', 'Prepared', 'Dispatched')").HasDatabaseName("IX_maintenance_pending_member");
            e.HasIndex(x => new { x.DeploymentId, x.State });
            e.HasOne<WorkloadMaintenanceRequestRow>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ManagedWorkloadRow>().WithMany().HasForeignKey(x => x.ManagedWorkloadId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<DurableActionIntentRow>().WithMany().HasForeignKey(x => new { x.DeploymentId, Generation = x.OriginGeneration, OperationId = x.OriginOperation }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<WorkloadMaintenanceRequestRow>().WithMany().HasForeignKey(x => x.ReleasedBy).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
