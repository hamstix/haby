using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class ManifestCatalogDbContext
{
    internal DbSet<DeveloperAccessRow> DeveloperAccess => Set<DeveloperAccessRow>();

    private static void ConfigureDeveloperAccess(ModelBuilder builder)
    {
        builder.Entity<DeveloperAccessRow>(entity =>
        {
            entity.ToTable("developer_access_grants", table =>
            {
                table.HasCheckConstraint("ck_developer_access_hash", "octet_length(credential_hash) = 32");
                table.HasCheckConstraint("ck_developer_access_expiry", "expires_at > created_at");
                table.HasCheckConstraint("ck_developer_access_revoke", "(revoked_at IS NULL) = (revoked_by IS NULL)");
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(x => x.CredentialHash).HasColumnName("credential_hash");
            entity.Property(x => x.Actor).HasColumnName("actor").HasMaxLength(256);
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            entity.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            entity.Property(x => x.RevokedBy).HasColumnName("revoked_by").HasMaxLength(256);
            entity.HasOne<EnvironmentRow>().WithMany().HasForeignKey(x => x.EnvironmentRecordId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

internal sealed class DeveloperAccessRow
{
    public Guid Id { get; set; }
    public Guid EnvironmentRecordId { get; set; }
    public required byte[] CredentialHash { get; set; }
    public required string Actor { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedBy { get; set; }
    public override string ToString() => "[Developer access row]";
}
