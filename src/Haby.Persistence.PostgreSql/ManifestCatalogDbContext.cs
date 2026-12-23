using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

/// <summary>Durable catalog schema, independent of manifest and domain objects.</summary>
public sealed partial class ManifestCatalogDbContext(DbContextOptions<ManifestCatalogDbContext> options,
    PostgreSqlReuseVerificationScopes? reuseVerificationScopes = null,
    IEnumerable<Haby.Application.IExternalOperationOutputContract>? identityOutputContracts = null,
    Haby.Application.ResourceOperationProjection? resourceProjection = null,
    PostgreSqlSecretProtection? secretProtection = null) : DbContext(options)
{
    private readonly Haby.Application.IExternalOperationOutputContract[] identityContracts = (identityOutputContracts ?? []).ToArray();
    internal PostgreSqlSecretProtection SecretProtection { get; } = secretProtection ?? PostgreSqlSecretProtection.Plaintext;
    internal DbSet<SecretProtectionPolicyRow> SecretProtectionPolicies => Set<SecretProtectionPolicyRow>();
    internal PostgreSqlReuseVerificationScopes? ReuseVerificationScopes { get; } = reuseVerificationScopes;
    internal Haby.Application.ResourceOperationProjection ResourceProjection { get; } =
        resourceProjection ?? Haby.Application.ResourceOperationProjection.Empty;

    internal Haby.Application.AcceptedOperation ProjectOperation(Haby.Application.DurablePlanningInputs inputs,
        Haby.Application.DurableOperationGraph graph, Haby.Application.DurableOperationNode node) =>
        new Haby.Application.AcceptedOperationSnapshot(inputs, graph, node, inputs.Providers.Declaration.Spec).Project(ResourceProjection);
    internal ResourceObservationReceiptIntegrity.WaitReadinessCapture? WaitReadinessReceipts { get; set; }
    internal DbSet<ApplicationRow> Applications => Set<ApplicationRow>();
    internal DbSet<ManifestRevisionRow> Revisions => Set<ManifestRevisionRow>();
    internal DbSet<EnvironmentRow> Environments => Set<EnvironmentRow>();
    internal DbSet<SecretRow> Secrets => Set<SecretRow>();
    internal DbSet<SecretVersionRow> SecretVersions => Set<SecretVersionRow>();
    internal DbSet<SecretCreationReceiptRow> SecretCreationReceipts => Set<SecretCreationReceiptRow>();
    internal DbSet<SecretPayloadRow> SecretPayloads => Set<SecretPayloadRow>();
    internal DbSet<OperationOutputRow> OperationOutputs => Set<OperationOutputRow>();
    internal DbSet<GeneratedCredentialSlotRow> GeneratedCredentialSlots => Set<GeneratedCredentialSlotRow>();
    internal DbSet<GeneratedCredentialCreationAuditRow> GeneratedCredentialCreationAudits => Set<GeneratedCredentialCreationAuditRow>();
    internal DbSet<ProviderInstanceRow> ProviderInstances => Set<ProviderInstanceRow>();
    internal DbSet<ProviderConfigurationRevisionRow> ProviderConfigurationRevisions => Set<ProviderConfigurationRevisionRow>();
    internal DbSet<SharedCredentialBindingRow> SharedCredentialBindings => Set<SharedCredentialBindingRow>();
    internal DbSet<SharedCredentialRevocationRow> SharedCredentialRevocations => Set<SharedCredentialRevocationRow>();
    internal DbSet<ProviderRevisionSecretRefRow> ProviderRevisionSecretRefs => Set<ProviderRevisionSecretRefRow>();
    internal DbSet<ProviderAliasRow> ProviderAliases => Set<ProviderAliasRow>();
    internal DbSet<ProviderAliasAuditRow> ProviderAliasAudits => Set<ProviderAliasAuditRow>();
    internal DbSet<DurablePlanRow> DurablePlans => Set<DurablePlanRow>();
    internal DbSet<ApplicationDeploymentRow> ApplicationDeployments => Set<ApplicationDeploymentRow>();
    internal DbSet<DeploymentGenerationRow> DeploymentGenerations => Set<DeploymentGenerationRow>();
    internal DbSet<DeploymentPlanCommitRow> DeploymentPlanCommits => Set<DeploymentPlanCommitRow>();
    internal DbSet<DurableOperationRow> DurableOperations => Set<DurableOperationRow>();
    internal DbSet<DurableOperationAttemptRow> DurableOperationAttempts =>
        Set<DurableOperationAttemptRow>();
    internal DbSet<ProvisionRecoveryDecisionRow> ProvisionRecoveryDecisions =>
        Set<ProvisionRecoveryDecisionRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SecretProtectionPolicyRow>(entity =>
        {
            entity.ToTable("secret_protection_policy", table => table.HasCheckConstraint("CK_secret_protection_policy", "singleton = 1 AND installation_id <> '00000000-0000-0000-0000-000000000000'::uuid AND format_version > 0 AND ((mode = 'Plaintext' AND format_id = 'Plaintext' AND format_version = 1 AND key_check IS NULL) OR (mode = 'MasterKey' AND lower(format_id) <> 'plaintext' AND key_check IS NOT NULL AND octet_length(key_check) BETWEEN 1 AND 131072))"));
            entity.HasKey(x => x.Singleton);
            entity.Property(x => x.Singleton).HasColumnName("singleton").ValueGeneratedNever();
            entity.Property(x => x.Installation).HasColumnName("installation_id");
            entity.Property(x => x.Mode).HasColumnName("mode").HasMaxLength(16);
            entity.Property(x => x.Format).HasColumnName("format_id").HasMaxLength(32);
            entity.Property(x => x.Version).HasColumnName("format_version");
            entity.Property(x => x.KeyCheck).HasColumnName("key_check");
        });
        ConfigureAppliedMemberFacts(modelBuilder);
        ConfigureManagedObjectStates(modelBuilder);
        ConfigureWorkloadMaintenance(modelBuilder);
        ConfigureGenerationObservations(modelBuilder);
        ConfigureRuntimeIdentities(modelBuilder);
        ConfigureRuntimePublication(modelBuilder);
        ConfigureInternalActions(modelBuilder);
        ConfigureWorkloadConfigurationRecipients(modelBuilder);
        ConfigureGenerationStageCheckpoints(modelBuilder);
        ConfigureDeploymentExecutions(modelBuilder);
        ConfigureResourceNaming(modelBuilder);
        ConfigureResourceManagement(modelBuilder);
        ConfigureApplicationCredentials(modelBuilder);
        ConfigureResourceIdentityClaims(modelBuilder);
        ConfigureProtectedCredentialOwners(modelBuilder);
        ConfigureResourceManagementHeads(modelBuilder);
        ConfigureOperatorAccess(modelBuilder);
        ConfigureDeveloperAccess(modelBuilder);
        ConfigureConfigurationAccess(modelBuilder);
        ConfigureConfigurationDocuments(modelBuilder);
        ConfigureConfigurationSharedUses(modelBuilder);
        ConfigureProfileRevisions(modelBuilder);
        ConfigurePlacementRevisions(modelBuilder);
        ConfigurePlacementSelections(modelBuilder);
        ConfigureProfileAssignments(modelBuilder);
        ConfigureApplicationParameterAssignments(modelBuilder);
        ConfigureProviderResourceReservations(modelBuilder);
        modelBuilder.Entity<ApplicationRow>(entity =>
        {
            entity.ToTable("applications");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.ApplicationId).HasColumnName("application_id").HasMaxLength(128).IsRequired();
            entity.HasIndex(row => row.ApplicationId).IsUnique();
        });
        modelBuilder.Entity<ManifestRevisionRow>(entity =>
        {
            entity.ToTable("manifest_revisions");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.ApplicationRecordId).HasColumnName("application_record_id");
            entity.Property(row => row.ApplicationId).HasColumnName("application_id").HasMaxLength(128).IsRequired();
            entity.Property(row => row.ApplicationVersion).HasColumnName("application_version").HasMaxLength(128).IsRequired();
            entity.Property(row => row.LocalRevisionNumber).HasColumnName("local_revision_number");
            entity.Property(row => row.InputApiVersion).HasColumnName("input_api_version").IsRequired();
            entity.Property(row => row.NormalizedModelVersion).HasColumnName("normalized_model_version");
            entity.Property(row => row.SnapshotFormatVersion).HasColumnName("snapshot_format_version");
            entity.Property(row => row.Snapshot).HasColumnName("snapshot").HasColumnType("text").IsRequired();
            entity.Property(row => row.HistoricalWarnings).HasColumnName("historical_warnings").HasColumnType("text").IsRequired();
            entity.Property(row => row.ActorId).HasColumnName("actor_id").HasMaxLength(256).IsRequired();
            entity.Property(row => row.ImportedAt).HasColumnName("imported_at").HasColumnType("timestamp with time zone");
            entity.HasOne<ApplicationRow>().WithMany().HasForeignKey(row => row.ApplicationRecordId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(row => new { row.ApplicationId, row.ApplicationVersion }).IsUnique();
        });
        modelBuilder.Entity<EnvironmentRow>(entity =>
        {
            entity.ToTable("environments");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.EnvironmentId).HasColumnName("environment_id").HasMaxLength(64).IsRequired();
            entity.HasIndex(row => row.EnvironmentId).IsUnique();
        });
        modelBuilder.Entity<SecretRow>(entity =>
        {
            entity.ToTable("secrets", table => table.HasCheckConstraint("CK_secrets_name", "name IS NULL OR name ~ '^[a-z][a-z0-9]*(-[a-z0-9]+)*$'"));
            entity.Property(row => row.Name).HasColumnName("name").HasMaxLength(64);
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(row => new { row.EnvironmentRecordId, row.Name }).IsUnique();
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(row => row.Owner).HasColumnName("owner").HasMaxLength(64).IsRequired();
            entity.Property(row => row.ApplicationRecordId).HasColumnName("application_record_id");
            entity.Property(row => row.ResourceLocalId).HasColumnName("resource_local_id").HasMaxLength(63);
            entity.HasOne<ApplicationRow>().WithMany().HasForeignKey(row => row.ApplicationRecordId).OnDelete(DeleteBehavior.Restrict);
            entity.Property(row => row.Purpose).HasColumnName("purpose").HasMaxLength(64).IsRequired();
            entity.Property(row => row.Sensitivity).HasColumnName("sensitivity").HasMaxLength(32).IsRequired();
            entity.Property(row => row.ContentType).HasColumnName("content_type").HasMaxLength(64).IsRequired();
            entity.Property(row => row.StorageBackend).HasColumnName("storage_backend").HasMaxLength(64).IsRequired();
            entity.Property(row => row.OwnershipPolicy).HasColumnName("ownership_policy").HasMaxLength(32).IsRequired();
            entity.Property(row => row.CurrentVersionId).HasColumnName("current_version_id");
            entity.HasOne<EnvironmentRow>().WithMany().HasForeignKey(row => row.EnvironmentRecordId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasAlternateKey(row => new { row.Id, row.EnvironmentRecordId });
            entity.HasOne<SecretVersionRow>().WithMany()
                .HasForeignKey(row => new { row.Id, row.CurrentVersionId })
                .HasPrincipalKey(row => new { row.SecretId, row.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<SecretVersionRow>(entity =>
        {
            entity.ToTable("secret_versions", table => table.HasCheckConstraint("CK_secret_versions_number", "number IS NULL OR number > 0"));
            entity.Property(row => row.Number).HasColumnName("number");
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(row => new { row.SecretId, row.Number }).IsUnique();
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.SecretId).HasColumnName("secret_id");
            entity.Property(row => row.ProtectionFormat).HasColumnName("protection_format").HasMaxLength(32).IsRequired();
            entity.Property(row => row.FormatVersion).HasColumnName("format_version");
            entity.Property(row => row.MaterialLength).HasColumnName("material_length");
            entity.HasOne<SecretRow>().WithMany().HasForeignKey(row => row.SecretId).OnDelete(DeleteBehavior.Restrict);
            entity.HasAlternateKey(row => new { row.SecretId, row.Id });
        });
        modelBuilder.Entity<GeneratedCredentialSlotRow>(entity =>
        {
            entity.ToTable("generated_credential_slots");
            entity.HasKey(row => new { row.EnvironmentRecordId, row.ApplicationRecordId, row.ResourceLocalId, row.SlotId });
            entity.Property(row => row.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(row => row.ApplicationRecordId).HasColumnName("application_record_id");
            entity.Property(row => row.ResourceLocalId).HasColumnName("resource_local_id").HasMaxLength(63);
            entity.Property(row => row.SlotId).HasColumnName("slot_id").HasMaxLength(64);
            entity.Property(row => row.GenerationProfile).HasColumnName("generation_profile").HasMaxLength(64).IsRequired();
            entity.Property(row => row.SecretId).HasColumnName("secret_id");
            entity.Property(row => row.VersionId).HasColumnName("version_id");
            entity.HasAlternateKey(row => row.SecretId);
            entity.HasOne<ApplicationRow>().WithMany().HasForeignKey(row => row.ApplicationRecordId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SecretRow>().WithMany().HasForeignKey(row => new { row.SecretId, row.EnvironmentRecordId })
                .HasPrincipalKey(row => new { row.Id, row.EnvironmentRecordId }).OnDelete(DeleteBehavior.Restrict);
            // The migration also adds a composite FK to the nullable Secret owner/current-version tuple.
            // An EF principal alternate key would make those administrative-secret columns non-nullable.
            entity.HasOne<SecretVersionRow>().WithMany().HasForeignKey(row => new { row.SecretId, row.VersionId })
                .HasPrincipalKey(row => new { row.SecretId, row.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<GeneratedCredentialCreationAuditRow>(entity =>
        {
            entity.ToTable("generated_credential_creation_audits");
            entity.HasKey(row => row.SecretId);
            entity.Property(row => row.SecretId).HasColumnName("secret_id");
            entity.Property(row => row.TechnicalActor).HasColumnName("technical_actor").HasMaxLength(64).IsRequired();
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.HasOne<GeneratedCredentialSlotRow>().WithOne().HasForeignKey<GeneratedCredentialCreationAuditRow>(row => row.SecretId)
                .HasPrincipalKey<GeneratedCredentialSlotRow>(row => row.SecretId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<SecretCreationReceiptRow>(entity =>
        {
            entity.ToTable("secret_creation_receipts");
            entity.HasKey(row => new { row.EnvironmentRecordId, row.Operation, row.RequestId });
            entity.Property(row => row.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(row => row.Operation).HasColumnName("operation").HasMaxLength(64);
            entity.Property(row => row.RequestId).HasColumnName("request_id");
            entity.Property(row => row.Name).HasColumnName("name").HasMaxLength(64).IsRequired();
            entity.Property(row => row.SecretId).HasColumnName("secret_id");
            entity.Property(row => row.VersionId).HasColumnName("version_id");
            entity.Property(row => row.Actor).HasColumnName("actor").HasMaxLength(256).IsRequired();
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.HasOne<SecretRow>().WithMany().HasForeignKey(row => new { row.SecretId, row.EnvironmentRecordId })
                .HasPrincipalKey(row => new { row.Id, row.EnvironmentRecordId }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SecretVersionRow>().WithMany().HasForeignKey(row => new { row.SecretId, row.VersionId })
                .HasPrincipalKey(row => new { row.SecretId, row.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<SecretPayloadRow>(entity =>
        {
            entity.ToTable("secret_payloads");
            entity.HasKey(row => row.SecretVersionId);
            entity.Property(row => row.SecretVersionId).HasColumnName("secret_version_id");
            entity.Property(row => row.Bytes).HasColumnName("bytes").HasColumnType("bytea").IsRequired();
            entity.HasOne<SecretVersionRow>().WithOne().HasForeignKey<SecretPayloadRow>(row => row.SecretVersionId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<ProviderInstanceRow>(entity =>
        {
            entity.ToTable("provider_instances");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(row => row.ProviderKindId).HasColumnName("provider_kind_id").HasMaxLength(128).IsRequired();
            entity.Property(row => row.Name).HasColumnName("name").HasMaxLength(64);
            entity.HasIndex(row => new { row.EnvironmentRecordId, row.Name }).IsUnique();
            entity.Property(row => row.TargetFormatVersion).HasColumnName("target_format_version");
            entity.Property(row => row.TargetIdentity).HasColumnName("target_identity").HasMaxLength(512).IsRequired();
            entity.HasOne<EnvironmentRow>().WithMany().HasForeignKey(row => row.EnvironmentRecordId).OnDelete(DeleteBehavior.Restrict);
            entity.HasAlternateKey(row => new { row.Id, row.EnvironmentRecordId });
        });
        modelBuilder.Entity<ProviderConfigurationRevisionRow>(entity =>
        {
            entity.ToTable("provider_configuration_revisions");
            entity.HasKey(row => new { row.ProviderInstanceId, row.RevisionNumber });
            entity.Property(row => row.ProviderInstanceId).HasColumnName("provider_instance_id");
            entity.Property(row => row.RevisionNumber).HasColumnName("revision_number");
            entity.Property(row => row.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(row => row.ImplementationId).HasColumnName("implementation_id").HasMaxLength(128).IsRequired();
            entity.Property(row => row.ConfigurationShapeId).HasColumnName("configuration_shape_id").HasMaxLength(128).IsRequired();
            entity.Property(row => row.PayloadFormatVersion).HasColumnName("payload_format_version");
            entity.Property(row => row.PayloadJson).HasColumnName("payload_json").HasColumnType("text").IsRequired();
            entity.Property(row => row.IsSealed).HasColumnName("is_sealed");
            entity.Property(row => row.ConfirmedPreviousRevision).HasColumnName("confirmed_previous_revision");
            entity.Property(row => row.ConfirmationActor).HasColumnName("confirmation_actor").HasMaxLength(256);
            entity.Property(row => row.ConfirmedAt).HasColumnName("confirmed_at");
            entity.HasOne<ProviderInstanceRow>().WithMany()
                .HasForeignKey(row => new { row.ProviderInstanceId, row.EnvironmentRecordId })
                .HasPrincipalKey(row => new { row.Id, row.EnvironmentRecordId })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasAlternateKey(row => new { row.ProviderInstanceId, row.RevisionNumber, row.EnvironmentRecordId });
        });
        modelBuilder.Entity<ProviderRevisionSecretRefRow>(entity =>
        {
            entity.ToTable("provider_revision_secret_refs");
            entity.HasKey(row => new { row.ProviderInstanceId, row.RevisionNumber, row.Slot });
            entity.Property(row => row.ProviderInstanceId).HasColumnName("provider_instance_id");
            entity.Property(row => row.RevisionNumber).HasColumnName("revision_number");
            entity.Property(row => row.Slot).HasColumnName("slot").HasMaxLength(128).IsRequired();
            entity.Property(row => row.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(row => row.SecretId).HasColumnName("secret_id");
            entity.Property(row => row.SecretVersionId).HasColumnName("secret_version_id");
            entity.HasOne<ProviderConfigurationRevisionRow>().WithMany()
                .HasForeignKey(row => new { row.ProviderInstanceId, row.RevisionNumber, row.EnvironmentRecordId })
                .HasPrincipalKey(row => new { row.ProviderInstanceId, row.RevisionNumber, row.EnvironmentRecordId })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SecretRow>().WithMany()
                .HasForeignKey(row => new { row.SecretId, row.EnvironmentRecordId })
                .HasPrincipalKey(row => new { row.Id, row.EnvironmentRecordId })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SecretVersionRow>().WithMany()
                .HasForeignKey(row => new { row.SecretId, row.SecretVersionId })
                .HasPrincipalKey(row => new { row.SecretId, row.Id })
                .OnDelete(DeleteBehavior.Restrict);
        });
        SharedCredentialPersistence.Configure(modelBuilder);
        modelBuilder.Entity<ProviderAliasRow>(entity =>
        {
            entity.ToTable("provider_aliases");
            entity.HasKey(row => new { row.EnvironmentRecordId, row.Alias });
            entity.Property(row => row.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(row => row.Alias).HasColumnName("alias").HasMaxLength(128).IsRequired();
            entity.Property(row => row.ProviderInstanceId).HasColumnName("provider_instance_id");
            entity.Property(row => row.RevisionNumber).HasColumnName("revision_number");
            entity.HasIndex(row => row.ProviderInstanceId).IsUnique();
            entity.HasOne<EnvironmentRow>().WithMany().HasForeignKey(row => row.EnvironmentRecordId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ProviderConfigurationRevisionRow>().WithMany()
                .HasForeignKey(row => new { row.ProviderInstanceId, row.RevisionNumber, row.EnvironmentRecordId })
                .HasPrincipalKey(row => new { row.ProviderInstanceId, row.RevisionNumber, row.EnvironmentRecordId })
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<ProviderAliasAuditRow>(entity =>
        {
            entity.ToTable("provider_alias_audit");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(row => row.Alias).HasColumnName("alias").HasMaxLength(128).IsRequired();
            entity.Property(row => row.PreviousInstanceId).HasColumnName("previous_instance_id");
            entity.Property(row => row.PreviousRevisionNumber).HasColumnName("previous_revision_number");
            entity.Property(row => row.NewInstanceId).HasColumnName("new_instance_id");
            entity.Property(row => row.NewRevisionNumber).HasColumnName("new_revision_number");
            entity.Property(row => row.TechnicalActor).HasColumnName("technical_actor").HasMaxLength(256).IsRequired();
            entity.Property(row => row.ChangedAt).HasColumnName("changed_at").HasColumnType("timestamp with time zone");
            entity.HasOne<EnvironmentRow>().WithMany().HasForeignKey(row => row.EnvironmentRecordId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<DurablePlanRow>(entity =>
        {
            entity.ToTable("deployment_plans", table => table.HasCheckConstraint("CK_deployment_plans_proposal_source",
                "direct_expected_generation IS NOT NULL AND direct_expected_generation >= 0"));
            entity.Property(row => row.InternalEffects).HasColumnName("internal_effects").HasDefaultValue(false);
            entity.HasKey(row => row.Id);
            entity.HasIndex(row => new { row.ExpiresAt, row.Id });
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.DirectExpectedGeneration).HasColumnName("direct_expected_generation");
            entity.Property(row => row.DirectReplacementFingerprint).HasColumnName("direct_replacement_fingerprint").HasMaxLength(67);
            entity.Property(row => row.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(row => row.EnvironmentKey).HasColumnName("environment_key").HasMaxLength(64).IsRequired();
            entity.Property(row => row.ApplicationRecordId).HasColumnName("application_record_id");
            entity.Property(row => row.RevisionNumber).HasColumnName("revision_number");
            entity.Property(row => row.SnapshotFormatVersion).HasColumnName("snapshot_format_version");
            entity.Property(row => row.ProviderInputsJson).HasColumnName("provider_inputs_json").IsRequired();
            entity.Property(row => row.GraphJson).HasColumnName("graph_json").IsRequired();
            entity.Property(row => row.ConfigurationJson).HasColumnName("configuration_json").IsRequired();
            entity.Property(row => row.Fingerprint).HasColumnName("fingerprint").HasMaxLength(67).IsRequired();
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.Property(row => row.ExpiresAt).HasColumnName("expires_at");
            entity.Property(row => row.ActorId).HasColumnName("actor_id").HasMaxLength(256).IsRequired();
        });
        modelBuilder.Entity<ApplicationDeploymentRow>(entity =>
        {
            entity.ToTable("application_deployments", table => table.HasCheckConstraint("CK_application_deployments_desired_generation", "desired_generation > 0 AND (applied_generation IS NULL OR (applied_generation > 0 AND applied_generation <= desired_generation))"));
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(row => row.ApplicationRecordId).HasColumnName("application_record_id");
            entity.Property(row => row.DesiredGeneration).HasColumnName("desired_generation");
            entity.Property(row => row.AppliedGeneration).HasColumnName("applied_generation");
            entity.Property(row => row.ConcurrencyToken).HasColumnName("concurrency_token");
            entity.HasIndex(row => new { row.EnvironmentRecordId, row.ApplicationRecordId }).IsUnique();
            entity.HasOne<EnvironmentRow>().WithMany().HasForeignKey(row => row.EnvironmentRecordId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationRow>().WithMany().HasForeignKey(row => row.ApplicationRecordId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<DeploymentGenerationRow>(entity =>
        {
            entity.ToTable("application_deployment_generations", table =>
            {
                table.HasCheckConstraint("CK_deployment_generations_first", "generation > 0 AND presence = 'Present'");
                table.HasCheckConstraint("CK_deployment_generations_current_state", "state_format = 1");
            });
            entity.Property(row => row.StateFormat).HasColumnName("state_format").HasDefaultValue(0);
            entity.Property(row => row.InternalEffects).HasColumnName("internal_effects").HasDefaultValue(false);
            entity.HasKey(row => new { row.DeploymentId, row.Generation });
            entity.Property(row => row.DeploymentId).HasColumnName("deployment_id");
            entity.Property(row => row.SnapshotFormatVersion).HasColumnName("snapshot_format_version");
            entity.Property(row => row.Generation).HasColumnName("generation");
            entity.Property(row => row.Presence).HasColumnName("presence").HasMaxLength(16).IsRequired();
            entity.Property(row => row.PlanId).HasColumnName("plan_id");
            entity.Property(row => row.ApplicationRecordId).HasColumnName("application_record_id");
            entity.Property(row => row.RevisionNumber).HasColumnName("revision_number");
            entity.Property(row => row.EnvironmentRecordId).HasColumnName("environment_record_id");
            entity.Property(row => row.EnvironmentKey).HasColumnName("environment_key").HasMaxLength(64).IsRequired();
            entity.Property(row => row.ProviderInputsJson).HasColumnName("provider_inputs_json").IsRequired();
            entity.Property(row => row.GraphJson).HasColumnName("graph_json").IsRequired();
            entity.Property(row => row.ConfigurationJson).HasColumnName("configuration_json").IsRequired();
            entity.Property(row => row.Fingerprint).HasColumnName("fingerprint").HasMaxLength(67).IsRequired();
            entity.Property(row => row.AcceptedAt).HasColumnName("accepted_at");
            entity.Property(row => row.ActorId).HasColumnName("actor_id").HasMaxLength(256).IsRequired();
            entity.HasOne<ApplicationDeploymentRow>().WithMany().HasForeignKey(row => row.DeploymentId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<DurablePlanRow>().WithMany().HasForeignKey(row => row.PlanId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ManifestRevisionRow>().WithMany().HasForeignKey(row => new { row.ApplicationRecordId, row.RevisionNumber })
                .HasPrincipalKey(row => new { row.ApplicationRecordId, row.LocalRevisionNumber }).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<UnusedWorkloadSupersessionRow>(entity =>
        {
            entity.ToTable("unused_workload_supersessions", table => table.HasCheckConstraint(
                "CK_unused_workload_supersessions_successor", "successor_generation = generation + 1"));
            entity.HasKey(row => new { row.DeploymentId, row.Generation });
            entity.Property(row => row.DeploymentId).HasColumnName("deployment_id");
            entity.Property(row => row.Generation).HasColumnName("generation");
            entity.Property(row => row.SuccessorGeneration).HasColumnName("successor_generation");
            entity.HasOne<DeploymentGenerationRow>().WithMany().HasForeignKey(row => new { row.DeploymentId, row.Generation })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<DeploymentGenerationRow>().WithMany().HasForeignKey(row => new { row.DeploymentId, Generation = row.SuccessorGeneration })
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<DeploymentPlanCommitRow>(entity =>
        {
            entity.ToTable("deployment_plan_commits", table => table.HasCheckConstraint("CK_deployment_plan_commits_first", "generation > 0"));
            entity.HasKey(row => row.PlanId);
            entity.Property(row => row.PlanId).HasColumnName("plan_id");
            entity.Property(row => row.DeploymentId).HasColumnName("deployment_id");
            entity.Property(row => row.Generation).HasColumnName("generation");
            entity.Property(row => row.CommittedAt).HasColumnName("committed_at");
            entity.Property(row => row.ActorId).HasColumnName("actor_id").HasMaxLength(256).IsRequired();
            entity.HasOne<DurablePlanRow>().WithOne().HasForeignKey<DeploymentPlanCommitRow>(row => row.PlanId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<DeploymentGenerationRow>().WithMany().HasForeignKey(row => new { row.DeploymentId, row.Generation })
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<DurableOperationRow>(entity =>
        {
            entity.ToTable("durable_create_operations", table =>
            {
                table.HasCheckConstraint("CK_durable_create_operations_state",
                    "state IN ('Pending', 'Preparing', 'Dispatching', 'Succeeded', 'Failed', 'NeedsAttention')");
                table.HasCheckConstraint("CK_durable_create_operations_resource_id", "length(operation_id) > 0");
                table.HasCheckConstraint("CK_durable_create_operations_attempt",
                    "attempt_number >= 0 AND (attempt_number = 0) = (current_attempt_id IS NULL)");
                table.HasCheckConstraint("CK_durable_create_operations_dispatch",
                    "(state = 'Dispatching') = (dispatched_at IS NOT NULL AND finalized_at IS NULL)");
                table.HasCheckConstraint("CK_durable_create_operations_final",
                    "(state IN ('Succeeded', 'Failed', 'NeedsAttention')) = (finalized_at IS NOT NULL)");
                table.HasCheckConstraint("CK_durable_create_operations_reason",
                    "reason_code IS NULL OR reason_code IN ('SecretUnavailable', " +
                    "'Connectivity', 'Conflict', 'ServerRejected', " +
                    "'UncertainAfterDispatch', 'InputInvalid', 'InputUnavailable', 'HandlerUnavailable')");
                table.HasCheckConstraint("CK_durable_create_operations_needs_attention",
                    "reason_code IS DISTINCT FROM 'UncertainAfterDispatch' OR state = 'NeedsAttention'");
            });
            entity.HasKey(row => new { row.DeploymentId, row.Generation, row.OperationId });
            entity.Property(row => row.DeploymentId).HasColumnName("deployment_id");
            entity.Property(row => row.Generation).HasColumnName("generation");
            entity.Property(row => row.OperationId).HasColumnName("operation_id").HasMaxLength(128).IsRequired();
            entity.Property(row => row.State).HasColumnName("state").HasMaxLength(32).IsRequired();
            entity.Property(row => row.ReasonCode).HasColumnName("reason_code").HasMaxLength(32);
            entity.Property(row => row.CurrentAttemptId).HasColumnName("current_attempt_id");
            entity.Property(row => row.AttemptNumber).HasColumnName("attempt_number");
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.Property(row => row.UpdatedAt).HasColumnName("updated_at");
            entity.Property(row => row.DispatchedAt).HasColumnName("dispatched_at");
            entity.Property(row => row.FinalizedAt).HasColumnName("finalized_at");
            entity.HasIndex(row => new { row.DeploymentId, row.Generation, row.OperationId, row.State })
                .IsUnique();
            entity.HasIndex(row => new
            {
                row.DeploymentId,
                row.Generation,
                row.OperationId,
                row.CurrentAttemptId,
                row.State
            }).IsUnique();
            entity.HasOne<DeploymentGenerationRow>().WithMany()
                .HasForeignKey(row => new { row.DeploymentId, row.Generation })
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<OperationOutputRow>(entity =>
        {
            entity.ToTable("operation_outputs", table =>
            {
                table.HasCheckConstraint("CK_operation_outputs_contract", "length(output_contract) > 0 AND length(output_key) > 0");
            });
            entity.HasKey(r => new { r.DeploymentId, r.Generation, r.OperationId, r.Contract, r.Key });
            entity.Property(r => r.DeploymentId).HasColumnName("deployment_id");
            entity.Property(r => r.Generation).HasColumnName("generation");
            entity.Property(r => r.OperationId).HasColumnName("operation_id").HasMaxLength(128);
            entity.Property(r => r.Contract).HasColumnName("output_contract").HasMaxLength(128);
            entity.Property(r => r.Key).HasColumnName("output_key").HasMaxLength(128);
            entity.Property(r => r.Payload).HasColumnName("payload").IsRequired();
            entity.HasOne<DurableOperationRow>().WithMany()
                .HasForeignKey(r => new { r.DeploymentId, r.Generation, r.OperationId }).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<DurableOperationAttemptRow>(entity =>
        {
            entity.ToTable("durable_create_operation_attempts", table =>
            {
                table.HasCheckConstraint("CK_durable_create_operation_attempts_number", "attempt_number > 0");
                table.HasCheckConstraint("CK_durable_create_operation_attempts_outcome",
                    "outcome IS NULL OR outcome IN ('Succeeded', 'Conflict', 'ServerRejected', 'Uncertain', " +
                    "'CanceledBeforeDispatch', 'AbandonedBeforeDispatch', 'FailedBeforeDispatch')");
                table.HasCheckConstraint("CK_durable_create_operation_attempts_close",
                    "(outcome IS NULL) = (finished_at IS NULL)");
                table.HasCheckConstraint("CK_durable_create_operation_attempts_uncertain_dispatch",
                    "outcome IS DISTINCT FROM 'Uncertain' OR dispatched_at IS NOT NULL");
            });
            entity.HasKey(row => row.AttemptId);
            entity.HasAlternateKey(row => new { row.AttemptId, row.DeploymentId, row.Generation, row.OperationId });
            entity.Property(row => row.AttemptId).HasColumnName("attempt_id");
            entity.Property(row => row.DeploymentId).HasColumnName("deployment_id");
            entity.Property(row => row.Generation).HasColumnName("generation");
            entity.Property(row => row.OperationId).HasColumnName("operation_id").HasMaxLength(128).IsRequired();
            entity.Property(row => row.AttemptNumber).HasColumnName("attempt_number");
            entity.Property(row => row.Actor).HasColumnName("actor").HasMaxLength(256);
            entity.Property(row => row.StartedAt).HasColumnName("started_at");
            entity.Property(row => row.DispatchedAt).HasColumnName("dispatched_at");
            entity.Property(row => row.FinishedAt).HasColumnName("finished_at");
            entity.Property(row => row.Outcome).HasColumnName("outcome").HasMaxLength(32);
            entity.HasIndex(row => new
            {
                row.DeploymentId,
                row.Generation,
                row.OperationId,
                row.AttemptNumber
            }).IsUnique();
            entity.HasIndex(row => new { row.DeploymentId, row.Generation, row.OperationId });
            entity.HasIndex(row => new
            {
                row.AttemptId,
                row.DeploymentId,
                row.Generation,
                row.OperationId,
                row.AttemptNumber,
                row.Outcome
            }).IsUnique();
            entity.HasOne<DurableOperationRow>().WithMany()
                .HasForeignKey(row => new { row.DeploymentId, row.Generation, row.OperationId })
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<ProvisionRecoveryDecisionRow>(entity =>
        {
            entity.ToTable("provision_recovery_decisions", table =>
            {
                table.HasCheckConstraint("CK_provision_recovery_reason",
                    "reason IN ('OperatorAcceptedExistingDatabase', 'OperatorAccepted', 'ProviderConfirmed', 'RetryAuthorized')");
                table.HasCheckConstraint("CK_provision_recovery_acknowledged",
                    "reason NOT IN ('OperatorAcceptedExistingDatabase', 'OperatorAccepted') OR (acknowledged AND length(btrim(note)) > 0)");
                table.HasCheckConstraint("CK_provision_recovery_actor",
                    "length(btrim(technical_actor)) > 0 AND length(technical_actor) <= 256");
                table.HasCheckConstraint("CK_provision_recovery_committed_state",
                    "(reason = 'RetryAuthorized' AND operation_state = 'Pending' AND applied_generation IS NULL AND output_fingerprint IS NULL) OR " +
                    "(reason <> 'RetryAuthorized' AND operation_state = 'Succeeded' AND (applied_generation IS NULL OR applied_generation = generation))");
                table.HasCheckConstraint("CK_provision_recovery_uncertain_attempt",
                    "attempt_outcome = 'Uncertain'");
                table.HasCheckConstraint("CK_provision_recovery_observation",
                    "(reason = 'OperatorAcceptedExistingDatabase' AND observation_id IS NULL AND target IS NULL AND output_fingerprint IS NULL) OR " +
                    "(observation_id IS NOT NULL AND length(observation_id) = 64 AND target IS NOT NULL AND length(btrim(target)) > 0)");
            });
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.DeploymentId).HasColumnName("deployment_id");
            entity.Property(row => row.Generation).HasColumnName("generation");
            entity.Property(row => row.OperationId).HasColumnName("operation_id").HasMaxLength(128).IsRequired();
            entity.Property(row => row.AttemptId).HasColumnName("attempt_id");
            entity.Property(row => row.AttemptNumber).HasColumnName("attempt_number");
            entity.Property(row => row.AttemptOutcome).HasColumnName("attempt_outcome")
                .HasMaxLength(32).HasDefaultValue("Uncertain").IsRequired();
            entity.Property(row => row.Reason).HasColumnName("reason").HasMaxLength(48).IsRequired();
            entity.Property(row => row.Note).HasColumnName("note").HasMaxLength(512).IsRequired();
            entity.Property(row => row.TechnicalActor).HasColumnName("technical_actor").HasMaxLength(256).IsRequired();
            entity.Property(row => row.Acknowledged).HasColumnName("acknowledged");
            entity.Property(row => row.DecidedAt).HasColumnName("decided_at");
            entity.Property(row => row.OperationState).HasColumnName("operation_state")
                .HasMaxLength(32).HasDefaultValue("Succeeded").IsRequired();
            entity.Property(row => row.AppliedGeneration).HasColumnName("applied_generation");
            entity.Property(row => row.ObservationId).HasColumnName("observation_id").HasMaxLength(64);
            entity.Property(row => row.Target).HasColumnName("target").HasMaxLength(256);
            entity.Property(row => row.OutputFingerprint).HasColumnName("output_fingerprint").HasMaxLength(64);
            entity.HasIndex(row => new { row.DeploymentId, row.Generation, row.OperationId });
            entity.HasIndex(row => row.AttemptId).IsUnique();
            entity.HasOne<DurableOperationRow>().WithMany()
                .HasForeignKey(row => new { row.DeploymentId, row.Generation, row.OperationId })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<DurableOperationAttemptRow>().WithMany()
                .HasForeignKey(row => row.AttemptId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

internal class DeploymentPlanningProposal
{
    public Haby.Application.CorrectivePlanningIntent? CorrectiveIntent { get; set; }
    public string? AcquisitionIntentJson { get; set; }
    public Guid Id { get; set; }
    public Guid EnvironmentRecordId { get; set; }
    public Guid ApplicationRecordId { get; set; }
    public long RevisionNumber { get; set; }
    public bool ExpectedAbsence { get; set; }
    public long? ExpectedGeneration { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public required string ActorId { get; set; }
}

internal sealed class DurablePlanRow
{
    public bool InternalEffects { get; set; }
    public Guid Id { get; set; }
    public long? DirectExpectedGeneration { get; set; }
    public string? DirectReplacementFingerprint { get; set; }
    public Guid EnvironmentRecordId { get; set; }
    public required string EnvironmentKey { get; set; }
    public Guid ApplicationRecordId { get; set; }
    public long RevisionNumber { get; set; }
    public int SnapshotFormatVersion { get; set; }
    public required string Fingerprint { get; set; }
    public required string GraphJson { get; set; }
    public required string ConfigurationJson { get; set; }
    public required string ProviderInputsJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public required string ActorId { get; set; }
}

internal sealed class ApplicationDeploymentRow
{
    public Guid Id { get; set; }
    public Guid EnvironmentRecordId { get; set; }
    public Guid ApplicationRecordId { get; set; }
    public long DesiredGeneration { get; set; }
    public long? AppliedGeneration { get; set; }
    public long ConcurrencyToken { get; set; }
}

internal sealed class DeploymentGenerationRow
{
    public int StateFormat { get; set; } = 1;
    public bool InternalEffects { get; set; }
    public Guid DeploymentId { get; set; }
    public int SnapshotFormatVersion { get; set; }
    public long Generation { get; set; }
    public required string Presence { get; set; }
    public Guid PlanId { get; set; }
    public Guid ApplicationRecordId { get; set; }
    public long RevisionNumber { get; set; }
    public Guid EnvironmentRecordId { get; set; }
    public required string EnvironmentKey { get; set; }
    public required string Fingerprint { get; set; }
    public required string GraphJson { get; set; }
    public required string ConfigurationJson { get; set; }
    public required string ProviderInputsJson { get; set; }
    public DateTimeOffset AcceptedAt { get; set; }
    public required string ActorId { get; set; }
}

internal sealed class UnusedWorkloadSupersessionRow
{
    public Guid DeploymentId { get; set; }
    public long Generation { get; set; }
    public long SuccessorGeneration { get; set; }
}

internal sealed class DeploymentPlanCommitRow
{
    public Guid PlanId { get; set; }
    public Guid DeploymentId { get; set; }
    public long Generation { get; set; }
    public DateTimeOffset CommittedAt { get; set; }
    public required string ActorId { get; set; }
}

internal sealed class DurableOperationRow
{
    public Guid DeploymentId { get; set; }
    public long Generation { get; set; }
    public required string OperationId { get; set; }
    public required string State { get; set; }
    public string? ReasonCode { get; set; }
    public Guid? CurrentAttemptId { get; set; }
    public long AttemptNumber { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
    public DateTimeOffset? FinalizedAt { get; set; }
}

internal sealed class DurableOperationAttemptRow
{
    public string? Actor { get; set; }
    public Guid AttemptId { get; set; }
    public Guid DeploymentId { get; set; }
    public long Generation { get; set; }
    public required string OperationId { get; set; }
    public long AttemptNumber { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Outcome { get; set; }
}

internal sealed class ProvisionRecoveryDecisionRow
{
    public Guid Id { get; set; }
    public Guid DeploymentId { get; set; }
    public long Generation { get; set; }
    public required string OperationId { get; set; }
    public Guid AttemptId { get; set; }
    public long AttemptNumber { get; set; }
    public required string AttemptOutcome { get; set; }
    public required string Reason { get; set; }
    public required string Note { get; set; }
    public required string TechnicalActor { get; set; }
    public bool Acknowledged { get; set; }
    public DateTimeOffset DecidedAt { get; set; }
    public required string OperationState { get; set; }
    public long? AppliedGeneration { get; set; }
    public string? ObservationId { get; set; }
    public string? Target { get; set; }
    public string? OutputFingerprint { get; set; }
}

internal sealed class EnvironmentRow
{
    public Guid Id { get; set; }
    public required string EnvironmentId { get; set; }
}

internal sealed class SecretRow
{
    public Guid? ApplicationRecordId { get; set; }
    public string? ResourceLocalId { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public Guid Id { get; set; }
    public Guid EnvironmentRecordId { get; set; }
    public required string Owner { get; set; }
    public required string Purpose { get; set; }
    public required string Sensitivity { get; set; }
    public required string ContentType { get; set; }
    public required string StorageBackend { get; set; }
    public required string OwnershipPolicy { get; set; }
    public Guid? CurrentVersionId { get; set; }
}

internal sealed class GeneratedCredentialSlotRow
{
    public Guid EnvironmentRecordId { get; set; }
    public Guid ApplicationRecordId { get; set; }
    public required string ResourceLocalId { get; set; }
    public required string SlotId { get; set; }
    public required string GenerationProfile { get; set; }
    public Guid SecretId { get; set; }
    public Guid VersionId { get; set; }
}

internal sealed class GeneratedCredentialCreationAuditRow
{
    public Guid SecretId { get; set; }
    public required string TechnicalActor { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class SecretVersionRow
{
    public int? Number { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public Guid Id { get; set; }
    public Guid SecretId { get; set; }
    public int? MaterialLength { get; set; }
    public required string ProtectionFormat { get; set; }
    public int FormatVersion { get; set; }
}

internal sealed class SecretPayloadRow
{
    public Guid SecretVersionId { get; set; }
    public required byte[] Bytes { get; set; }
}

internal sealed class ProviderInstanceRow
{
    public Guid Id { get; set; }
    public Guid EnvironmentRecordId { get; set; }
    public string? Name { get; set; }
    public required string ProviderKindId { get; set; }
    public int TargetFormatVersion { get; set; }
    public required string TargetIdentity { get; set; }
}

internal sealed class ProviderConfigurationRevisionRow
{
    public Guid ProviderInstanceId { get; set; }
    public long RevisionNumber { get; set; }
    public Guid EnvironmentRecordId { get; set; }
    public required string ImplementationId { get; set; }
    public required string ConfigurationShapeId { get; set; }
    public int PayloadFormatVersion { get; set; }
    public required string PayloadJson { get; set; }
    public bool IsSealed { get; set; }
    public long? ConfirmedPreviousRevision { get; set; }
    public string? ConfirmationActor { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
}

internal sealed class ProviderRevisionSecretRefRow
{
    public Guid ProviderInstanceId { get; set; }
    public long RevisionNumber { get; set; }
    public required string Slot { get; set; }
    public Guid EnvironmentRecordId { get; set; }
    public Guid SecretId { get; set; }
    public Guid SecretVersionId { get; set; }
}

internal sealed class ProviderAliasRow
{
    public Guid EnvironmentRecordId { get; set; }
    public required string Alias { get; set; }
    public Guid ProviderInstanceId { get; set; }
    public long RevisionNumber { get; set; }
}

internal sealed class ProviderAliasAuditRow
{
    public Guid Id { get; set; }
    public Guid EnvironmentRecordId { get; set; }
    public required string Alias { get; set; }
    public Guid? PreviousInstanceId { get; set; }
    public long? PreviousRevisionNumber { get; set; }
    public Guid NewInstanceId { get; set; }
    public long NewRevisionNumber { get; set; }
    public required string TechnicalActor { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}

internal sealed class ApplicationRow
{
    public Guid Id { get; set; }
    public required string ApplicationId { get; set; }
}

internal sealed class ManifestRevisionRow
{
    public Guid Id { get; set; }
    public Guid ApplicationRecordId { get; set; }
    public required string ApplicationId { get; set; }
    public required string ApplicationVersion { get; set; }
    public long LocalRevisionNumber { get; set; }
    public required string InputApiVersion { get; set; }
    public int NormalizedModelVersion { get; set; }
    public int SnapshotFormatVersion { get; set; }
    public required string Snapshot { get; set; }
    public required string HistoricalWarnings { get; set; }
    public required string ActorId { get; set; }
    public DateTimeOffset ImportedAt { get; set; }
}

internal sealed class SecretCreationReceiptRow
{
    public Guid EnvironmentRecordId { get; set; }
    public required string Operation { get; set; }
    public Guid RequestId { get; set; }
    public required string Name { get; set; }
    public Guid SecretId { get; set; }
    public Guid VersionId { get; set; }
    public required string Actor { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class OperationOutputRow
{
    public Guid DeploymentId { get; set; }
    public long Generation { get; set; }
    public required string OperationId { get; set; }
    public required string Contract { get; set; }
    public required string Key { get; set; }
    public required string Payload { get; set; }
}
