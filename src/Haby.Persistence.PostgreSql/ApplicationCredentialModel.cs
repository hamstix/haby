using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class ManifestCatalogDbContext
{
    internal DbSet<ProtectedApplicationCredentialRow> ProtectedApplicationCredentials => Set<ProtectedApplicationCredentialRow>();
    internal DbSet<ResourceObservationReceiptRow> ResourceObservationReceipts => Set<ResourceObservationReceiptRow>();
    internal DbSet<DirectPlanImportGroupRow> DirectPlanImportGroups => Set<DirectPlanImportGroupRow>();

    private static void ConfigureApplicationCredentials(ModelBuilder model)
    {
        model.Entity<ResourceObservationReceiptRow>(e =>
        {
            e.ToTable("resource_import_receipts");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Deployment).HasColumnName("deployment_id");
            e.Property(x => x.Generation).HasColumnName("generation");
            e.Property(x => x.Group).HasColumnName("group_id").HasMaxLength(128);
            e.Property(x => x.Fingerprint).HasColumnName("input_fingerprint").HasMaxLength(128);
            e.Property(x => x.Document).HasColumnName("document").HasColumnType("text");
            e.HasIndex(x => new { x.Deployment, x.Generation, x.Group }).IsUnique();
            e.HasOne<DeploymentGenerationRow>().WithMany().HasForeignKey(x => new { DeploymentId = x.Deployment, Generation = x.Generation })
                .OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<DirectPlanImportGroupRow>(e =>
        {
            e.ToTable("direct_plan_import_groups");
            e.HasKey(x => new { x.Plan, x.Group });
            e.Property(x => x.Plan).HasColumnName("plan_id");
            e.Property(x => x.Group).HasColumnName("group_id");
            e.Property(x => x.Input).HasColumnName("input").HasColumnType("text");
            e.Property(x => x.CredentiallessFormat).HasColumnName("credentialless_input_format").HasMaxLength(128);
            e.Property(x => x.CredentialResource).HasColumnName("credential_resource").HasMaxLength(63);
            e.HasOne<DurablePlanRow>().WithMany().HasForeignKey(x => x.Plan).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<ProtectedApplicationCredentialRow>(e =>
        {
            e.ToTable("protected_application_credentials", t =>
            {
                t.HasCheckConstraint("CK_protected_application_credentials_material", "octet_length(material) BETWEEN 1 AND 131072");
                t.HasCheckConstraint("CK_protected_application_credentials_promotion", "promotion_json IS NULL OR (input_slot = 'imported-login-replacement' AND confirmed_receipt_id IS NULL AND octet_length(promotion_json) BETWEEN 1 AND 4096 AND jsonb_typeof(promotion_json::jsonb) = 'object' AND promotion_json::jsonb ->> 'Version' = '1' AND promotion_json::jsonb ->> 'Plan' = candidate_plan_id::text AND promotion_json::jsonb ->> 'Stage' = id::text AND promotion_json::jsonb ->> 'Environment' = environment_record_id::text AND promotion_json::jsonb ->> 'Application' = application_record_id::text AND promotion_json::jsonb ->> 'Resource' = resource_local_id AND promotion_json::jsonb ->> 'Secret' = secret_id::text AND promotion_json::jsonb ->> 'SecretVersion' = version_id::text) IS TRUE");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Request).HasColumnName("request_id");
            e.Property(x => x.CandidatePlan).HasColumnName("candidate_plan_id");
            e.HasOne<DurablePlanRow>().WithMany().HasForeignKey(x => x.CandidatePlan).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Environment).HasColumnName("environment_record_id");
            e.Property(x => x.Application).HasColumnName("application_record_id");
            e.Property(x => x.Resource).HasColumnName("resource_local_id").HasMaxLength(63);
            e.Property(x => x.Secret).HasColumnName("secret_id");
            e.Property(x => x.Version).HasColumnName("version_id");
            e.Property(x => x.Material).HasColumnName("material");
            e.Property(x => x.ProtectionFormat).HasColumnName("protection_format").HasMaxLength(32).HasDefaultValue("Plaintext");
            e.Property(x => x.FormatVersion).HasColumnName("format_version").HasDefaultValue(1);
            e.Property(x => x.InputSlot).HasColumnName("input_slot").HasMaxLength(63);
            e.Property(x => x.ConfirmedReceipt).HasColumnName("confirmed_receipt_id");
            e.Property(x => x.PromotionJson).HasColumnName("promotion_json");
            e.HasIndex(x => x.Request).IsUnique();
            e.HasIndex(x => x.Secret).IsUnique();
            e.HasIndex(x => x.Version).IsUnique();
            e.HasOne<EnvironmentRow>().WithMany().HasForeignKey(x => x.Environment).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationRow>().WithMany().HasForeignKey(x => x.Application).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ResourceObservationReceiptRow>().WithMany().HasForeignKey(x => x.ConfirmedReceipt).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

internal sealed class DirectPlanImportGroupRow
{
    public Guid Plan { get; set; }
    public Guid Group { get; set; }
    public string Input { get; set; } = "";
    public string? CredentiallessFormat { get; set; }
    public string? CredentialResource { get; set; }
}

internal sealed class ProtectedApplicationCredentialRow
{
    public Guid Id { get; set; }
    public Guid Request { get; set; }
    public Guid? CandidatePlan { get; set; }
    public Guid Environment { get; set; }
    public Guid Application { get; set; }
    public string Resource { get; set; } = "";
    public Guid Secret { get; set; }
    public Guid Version { get; set; }
    public byte[] Material { get; set; } = [];
    public string ProtectionFormat { get; set; } = "Plaintext";
    public int FormatVersion { get; set; } = 1;
    public string? InputSlot { get; set; }
    public Guid? ConfirmedReceipt { get; set; }
    public string? PromotionJson { get; set; }
}

internal sealed class ResourceObservationReceiptRow
{
    public Guid Id { get; set; }
    public Guid Deployment { get; set; }
    public long Generation { get; set; }
    public string Group { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string Document { get; set; } = "";
}
