using Haby.Application;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class ManifestCatalogDbContext
{
    internal DbSet<ResourceManagementRow> ResourceManagement => Set<ResourceManagementRow>();

    internal const string AdmissionConstraint = "(octet_length(admission_json) BETWEEN 1 AND 2097152 AND jsonb_typeof(admission_json::jsonb) = 'object' AND admission_json::jsonb ->> 'Version' = '1' AND admission_json::jsonb ->> 'Management' = id::text AND admission_json::jsonb ->> 'Deployment' = deployment_id::text AND admission_json::jsonb ->> 'Generation' = source_generation::text AND admission_json::jsonb ->> 'Environment' = environment_record_id::text AND admission_json::jsonb ->> 'Application' = application_record_id::text AND admission_json::jsonb -> 'Member' -> 'Acquisition' ->> 'Resource' = resource_local_id AND admission_json::jsonb -> 'Member' -> 'Acquisition' ->> 'Mode' = CASE origin WHEN 'Provisioned' THEN '0' WHEN 'Referenced' THEN '2' WHEN 'Adopted' THEN '3' END) IS TRUE";

    internal const string RetirementConstraint = "(retirement_generation IS NULL AND retirement_checkpoint_id IS NULL AND retirement_checkpoint_hash IS NULL AND retirement_evidence_fingerprint IS NULL) OR (origin = 'Referenced' AND authority = 'ConsumptionOnly' AND retirement_generation IS NOT NULL AND retirement_generation > source_generation AND retirement_checkpoint_id IS NOT NULL AND retirement_checkpoint_id <> '00000000-0000-0000-0000-000000000000' AND retirement_checkpoint_hash IS NOT NULL AND retirement_checkpoint_hash ~ '^[0-9A-F]{64}$' AND retirement_evidence_fingerprint IS NOT NULL AND retirement_evidence_fingerprint ~ '^[0-9A-F]{64}$')";

    private static void ConfigureResourceManagement(ModelBuilder model)
    {
        model.Entity<ResourceManagementRow>(e =>
        {
            e.ToTable("resource_management", t =>
            {
                t.HasCheckConstraint("CK_resource_management_identity",
                    "source_generation > 0 AND length(resource_local_id) > 0 AND ((origin = 'Provisioned' AND authority = 'Provisioned') OR (origin = 'Adopted' AND authority = 'Provisioned') OR (origin = 'Referenced' AND authority = 'ConsumptionOnly'))");
                t.HasCheckConstraint("CK_resource_management_admission", AdmissionConstraint);
                t.HasCheckConstraint("CK_resource_management_retirement", RetirementConstraint);
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Environment).HasColumnName("environment_record_id");
            e.Property(x => x.Application).HasColumnName("application_record_id");
            e.Property(x => x.Resource).HasColumnName("resource_local_id").HasMaxLength(63);
            e.Property(x => x.Deployment).HasColumnName("deployment_id");
            e.Property(x => x.SourceGeneration).HasColumnName("source_generation");
            e.Property(x => x.AdmissionJson).HasColumnName("admission_json").IsRequired();
            e.Property(x => x.RetirementGeneration).HasColumnName("retirement_generation");
            e.Property(x => x.RetirementCheckpoint).HasColumnName("retirement_checkpoint_id");
            e.Property(x => x.RetirementCheckpointHash).HasColumnName("retirement_checkpoint_hash").HasMaxLength(64);
            e.Property(x => x.RetirementEvidenceFingerprint).HasColumnName("retirement_evidence_fingerprint").HasMaxLength(64);
            e.Property(x => x.Origin).HasColumnName("origin").HasConversion<string>().HasMaxLength(32).IsRequired();
            e.Property(x => x.Authority).HasColumnName("authority").HasConversion<string>().HasMaxLength(32).IsRequired();
            e.HasIndex(x => new { x.Environment, x.Application, x.Resource, x.SourceGeneration }).IsUnique();
            e.HasOne<DeploymentGenerationRow>().WithMany().HasForeignKey(x => new { DeploymentId = x.Deployment, Generation = x.SourceGeneration })
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<GenerationStageCheckpointRow>().WithMany().HasForeignKey(x => x.RetirementCheckpoint)
                .HasPrincipalKey(x => x.Id).OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_resource_management_retirement_checkpoint");
            e.HasOne<EnvironmentRow>().WithMany().HasForeignKey(x => x.Environment).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationRow>().WithMany().HasForeignKey(x => x.Application).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

// Created at initial desired acceptance, never inferred from object names or backfilled.
// The exact source generation supplies immutable accepted inputs and original evidence.
internal sealed class ResourceManagementRow
{
    public Guid Id { get; set; }
    public Guid Environment { get; set; }
    public Guid Application { get; set; }
    public string Resource { get; set; } = "";
    public Guid Deployment { get; set; }
    public long SourceGeneration { get; set; }
    public string AdmissionJson { get; set; } = "";
    public long? RetirementGeneration { get; set; }
    public Guid? RetirementCheckpoint { get; set; }
    public string? RetirementCheckpointHash { get; set; }
    public string? RetirementEvidenceFingerprint { get; set; }
    public ResourceOrigin Origin { get; set; }
    public ResourceLifecycleAuthority Authority { get; set; }
}
