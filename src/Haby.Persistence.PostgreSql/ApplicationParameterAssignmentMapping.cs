using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class ManifestCatalogDbContext
{
    internal DbSet<ApplicationParameterAssignmentRow> ApplicationParameterAssignments => Set<ApplicationParameterAssignmentRow>();

    private static void ConfigureApplicationParameterAssignments(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ApplicationParameterAssignmentRow>(entity =>
        {
            entity.ToTable("application_parameter_assignments", table =>
                table.HasCheckConstraint("CK_application_parameter_assignments_audit",
                    "length(actor_id) > 0 AND checked_revision_number > 0 AND token <> '00000000-0000-0000-0000-000000000000'::uuid"));
            entity.HasKey(row => new { row.EnvironmentRecordId, row.ApplicationRecordId });
            entity.Property(row => row.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(row => row.ApplicationRecordId).HasColumnName("application_record_id");
            entity.Property(row => row.Token).HasColumnName("token").IsConcurrencyToken();
            entity.Property(row => row.Snapshot).HasColumnName("snapshot").HasColumnType("text").IsRequired();
            entity.Property(row => row.ActorId).HasColumnName("actor_id").HasMaxLength(256).IsRequired();
            entity.Property(row => row.ChangedAtUtc).HasColumnName("changed_at_utc");
            entity.Property(row => row.CheckedRevisionNumber).HasColumnName("checked_revision_number");
            entity.HasOne<EnvironmentRow>().WithMany().HasForeignKey(row => row.EnvironmentRecordId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationRow>().WithMany().HasForeignKey(row => row.ApplicationRecordId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

internal sealed class ApplicationParameterAssignmentRow
{
    public Guid EnvironmentRecordId { get; set; }
    public Guid ApplicationRecordId { get; set; }
    public Guid Token { get; set; }
    public required string Snapshot { get; set; }
    public required string ActorId { get; set; }
    public DateTimeOffset ChangedAtUtc { get; set; }
    public long CheckedRevisionNumber { get; set; }
}
