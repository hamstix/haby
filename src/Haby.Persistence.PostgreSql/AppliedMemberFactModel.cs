using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class ManifestCatalogDbContext
{
    internal DbSet<AppliedMemberFactRow> AppliedMemberFacts => Set<AppliedMemberFactRow>();

    private static void ConfigureAppliedMemberFacts(ModelBuilder model)
    {
        model.Entity<AppliedMemberFactRow>(e =>
        {
            e.ToTable("applied_member_facts", table => table.HasCheckConstraint("CK_applied_member_fact_scope",
                "generation > 0 AND fact_generation > 0 AND fact_generation <= generation AND stage = 'RetirementCompleted' AND output_key = 'receipt' AND length(role) BETWEEN 1 AND 128 AND ((role = 'primary-action' AND object_format = 0 AND NOT retired) OR (role <> 'primary-action' AND object_format > 0))"));
            e.HasKey(x => new { x.DeploymentId, x.Generation, x.ManagedWorkloadId, x.Role });
            e.Property(x => x.DeploymentId).HasColumnName("deployment_id");
            e.Property(x => x.Generation).HasColumnName("generation");
            e.Property(x => x.ManagedWorkloadId).HasColumnName("managed_workload_id");
            e.Property(x => x.Role).HasColumnName("role").HasMaxLength(128);
            e.Property(x => x.Stage).HasColumnName("stage").HasMaxLength(64);
            e.Property(x => x.FactGeneration).HasColumnName("fact_generation");
            e.Property(x => x.OperationId).HasColumnName("operation_id").HasMaxLength(128);
            e.Property(x => x.OutputContract).HasColumnName("output_contract").HasMaxLength(128);
            e.Property(x => x.OutputKey).HasColumnName("output_key").HasMaxLength(128);
            e.Property(x => x.AttemptId).HasColumnName("attempt_id");
            e.Property(x => x.ConfirmationId).HasColumnName("confirmation_id");
            e.Property(x => x.Retired).HasColumnName("retired");
            e.Property(x => x.ObjectFormat).HasColumnName("object_format");
            e.HasOne<GenerationStageCheckpointRow>().WithMany().HasForeignKey(x => new { x.DeploymentId, x.Generation, x.Stage }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ManagedWorkloadRow>().WithMany().HasForeignKey(x => new { x.DeploymentId, Id = x.ManagedWorkloadId })
                .HasPrincipalKey(x => new { x.DeploymentId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<DurableActionIntentRow>().WithMany().HasForeignKey(x => new { x.DeploymentId, Generation = x.FactGeneration, x.OperationId, ManagedIdentity = x.ManagedWorkloadId })
                .HasPrincipalKey(x => new { x.DeploymentId, x.Generation, x.OperationId, x.ManagedIdentity }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<OperationOutputRow>().WithMany().HasForeignKey(x => new { x.DeploymentId, Generation = x.FactGeneration, x.OperationId, Contract = x.OutputContract, Key = x.OutputKey }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<DurableOperationAttemptRow>().WithMany().HasForeignKey(x => new { x.AttemptId, x.DeploymentId, Generation = x.FactGeneration, x.OperationId })
                .HasPrincipalKey(x => new { x.AttemptId, x.DeploymentId, x.Generation, x.OperationId }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<DurableActionObservationRow>().WithMany().HasForeignKey(x => x.ConfirmationId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

// An Applied member refers to its exact confirmed immutable physical fact. The current
// physical projection may advance during a later transition without changing this fact.
internal sealed class AppliedMemberFactRow
{
    public Guid DeploymentId { get; set; }
    public long Generation { get; set; }
    public Guid ManagedWorkloadId { get; set; }
    public required string Role { get; set; }
    public string Stage { get; set; } = InitialRetirementCompletion.Stage;
    public long FactGeneration { get; set; }
    public required string OperationId { get; set; }
    public required string OutputContract { get; set; }
    public string OutputKey { get; set; } = "receipt";
    public Guid AttemptId { get; set; }
    public Guid? ConfirmationId { get; set; }
    public bool Retired { get; set; }
    public int ObjectFormat { get; set; }
}
