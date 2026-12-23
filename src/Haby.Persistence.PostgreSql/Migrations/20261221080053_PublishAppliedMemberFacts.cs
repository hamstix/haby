using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class PublishAppliedMemberFacts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE application_deployment_generations IN ACCESS EXCLUSIVE MODE;
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM application_deployment_generations) THEN
                        RAISE EXCEPTION 'Existing deployment state is incompatible with the current catalog format.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_generation_stage_checkpoints_identity",
                table: "generation_stage_checkpoints");

            migrationBuilder.AddColumn<int>(
                name: "applied_member_count",
                table: "generation_stage_checkpoints",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "state_format",
                table: "application_deployment_generations",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "admission_json",
                table: "resource_management",
                type: "text",
                nullable: false);

            migrationBuilder.AddCheckConstraint(
                name: "CK_resource_management_admission",
                table: "resource_management",
                sql: "(octet_length(admission_json) BETWEEN 1 AND 2097152 AND jsonb_typeof(admission_json::jsonb) = 'object' AND admission_json::jsonb ->> 'Version' = '1' AND admission_json::jsonb ->> 'Management' = id::text AND admission_json::jsonb ->> 'Deployment' = deployment_id::text AND admission_json::jsonb ->> 'Generation' = source_generation::text AND admission_json::jsonb ->> 'Environment' = environment_record_id::text AND admission_json::jsonb ->> 'Application' = application_record_id::text AND admission_json::jsonb -> 'Member' -> 'Acquisition' ->> 'Resource' = resource_local_id AND admission_json::jsonb -> 'Member' -> 'Acquisition' ->> 'Mode' = CASE origin WHEN 'Provisioned' THEN '0' WHEN 'Referenced' THEN '2' WHEN 'Adopted' THEN '3' END) IS TRUE");

            migrationBuilder.AddColumn<string>(
                name: "promotion_json",
                table: "protected_application_credentials",
                type: "text",
                nullable: true);
            migrationBuilder.AddCheckConstraint(
                name: "CK_protected_application_credentials_promotion",
                table: "protected_application_credentials",
                sql: "promotion_json IS NULL OR (input_slot = 'imported-login-replacement' AND confirmed_receipt_id IS NULL AND octet_length(promotion_json) BETWEEN 1 AND 4096 AND jsonb_typeof(promotion_json::jsonb) = 'object' AND promotion_json::jsonb ->> 'Version' = '1' AND promotion_json::jsonb ->> 'Plan' = candidate_plan_id::text AND promotion_json::jsonb ->> 'Stage' = id::text AND promotion_json::jsonb ->> 'Environment' = environment_record_id::text AND promotion_json::jsonb ->> 'Application' = application_record_id::text AND promotion_json::jsonb ->> 'Resource' = resource_local_id AND promotion_json::jsonb ->> 'Secret' = secret_id::text AND promotion_json::jsonb ->> 'SecretVersion' = version_id::text) IS TRUE");

            migrationBuilder.AddColumn<long>(
                name: "retirement_generation",
                table: "resource_management",
                type: "bigint",
                nullable: true);
            migrationBuilder.AddColumn<Guid>(
                name: "retirement_checkpoint_id",
                table: "resource_management",
                type: "uuid",
                nullable: true);
            migrationBuilder.AddColumn<string>(
                name: "retirement_checkpoint_hash",
                table: "resource_management",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
            migrationBuilder.AddColumn<string>(
                name: "retirement_evidence_fingerprint",
                table: "resource_management",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
            migrationBuilder.AddCheckConstraint(
                name: "CK_resource_management_retirement",
                table: "resource_management",
                sql: "(retirement_generation IS NULL AND retirement_checkpoint_id IS NULL AND retirement_checkpoint_hash IS NULL AND retirement_evidence_fingerprint IS NULL) OR (origin = 'Referenced' AND authority = 'ConsumptionOnly' AND retirement_generation IS NOT NULL AND retirement_generation > source_generation AND retirement_checkpoint_id IS NOT NULL AND retirement_checkpoint_id <> '00000000-0000-0000-0000-000000000000' AND retirement_checkpoint_hash IS NOT NULL AND retirement_checkpoint_hash ~ '^[0-9A-F]{64}$' AND retirement_evidence_fingerprint IS NOT NULL AND retirement_evidence_fingerprint ~ '^[0-9A-F]{64}$')");
            migrationBuilder.CreateIndex(
                name: "IX_resource_management_retirement_checkpoint_id",
                table: "resource_management",
                column: "retirement_checkpoint_id");
            migrationBuilder.AddForeignKey(
                name: "FK_resource_management_retirement_checkpoint",
                table: "resource_management",
                column: "retirement_checkpoint_id",
                principalTable: "generation_stage_checkpoints",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddColumn<string>(
                name: "initial_acquisition_json",
                table: "managed_workloads",
                type: "text",
                nullable: false);

            migrationBuilder.AddCheckConstraint(
                name: "CK_managed_workload_acquisition",
                table: "managed_workloads",
                sql: "octet_length(initial_acquisition_json) BETWEEN 4 AND 16384 AND jsonb_typeof(initial_acquisition_json::jsonb) IN ('null', 'object')");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_managed_workloads_deployment_id_id",
                table: "managed_workloads",
                columns: new[] { "deployment_id", "id" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_durable_action_intents_deployment_id_generation_operation_i~",
                table: "durable_action_intents",
                columns: new[] { "deployment_id", "generation", "operation_id", "managed_identity" });

            migrationBuilder.CreateTable(
                name: "applied_member_facts",
                columns: table => new
                {
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    generation = table.Column<long>(type: "bigint", nullable: false),
                    managed_workload_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    stage = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    fact_generation = table.Column<long>(type: "bigint", nullable: false),
                    operation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    output_contract = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    output_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    attempt_id = table.Column<Guid>(type: "uuid", nullable: false),
                    confirmation_id = table.Column<Guid>(type: "uuid", nullable: true),
                    retired = table.Column<bool>(type: "boolean", nullable: false),
                    object_format = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_applied_member_facts", x => new { x.deployment_id, x.generation, x.managed_workload_id, x.role });
                    table.CheckConstraint("CK_applied_member_fact_scope", "generation > 0 AND fact_generation > 0 AND fact_generation <= generation AND stage = 'RetirementCompleted' AND output_key = 'receipt' AND length(role) BETWEEN 1 AND 128 AND ((role = 'primary-action' AND object_format = 0 AND NOT retired) OR (role <> 'primary-action' AND object_format > 0))");
                    table.ForeignKey(
                        name: "FK_applied_member_facts_durable_action_intents_deployment_id_f~",
                        columns: x => new { x.deployment_id, x.fact_generation, x.operation_id, x.managed_workload_id },
                        principalTable: "durable_action_intents",
                        principalColumns: new[] { "deployment_id", "generation", "operation_id", "managed_identity" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_applied_member_facts_durable_create_operation_attempts_atte~",
                        columns: x => new { x.attempt_id, x.deployment_id, x.fact_generation, x.operation_id },
                        principalTable: "durable_create_operation_attempts",
                        principalColumns: new[] { "attempt_id", "deployment_id", "generation", "operation_id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_applied_member_facts_durable_operation_observations_confirm~",
                        column: x => x.confirmation_id,
                        principalTable: "durable_operation_observations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_applied_member_facts_generation_stage_checkpoints_deploymen~",
                        columns: x => new { x.deployment_id, x.generation, x.stage },
                        principalTable: "generation_stage_checkpoints",
                        principalColumns: new[] { "deployment_id", "generation", "stage" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_applied_member_facts_managed_workloads_deployment_id_manage~",
                        columns: x => new { x.deployment_id, x.managed_workload_id },
                        principalTable: "managed_workloads",
                        principalColumns: new[] { "deployment_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_applied_member_facts_operation_outputs_deployment_id_fact_g~",
                        columns: x => new { x.deployment_id, x.fact_generation, x.operation_id, x.output_contract, x.output_key },
                        principalTable: "operation_outputs",
                        principalColumns: new[] { "deployment_id", "generation", "operation_id", "output_contract", "output_key" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_generation_stage_applied_count",
                table: "generation_stage_checkpoints",
                sql: "(stage = 'RetirementCompleted' AND applied_member_count IS NOT NULL AND applied_member_count BETWEEN 1 AND 1536) OR (stage <> 'RetirementCompleted' AND applied_member_count IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_generation_stage_checkpoints_identity",
                table: "generation_stage_checkpoints",
                sql: "generation > 0 AND ((format_version = 2 AND stage = 'ResourcesReady') OR (format_version = 1 AND stage IN ('WorkloadsSubmitted', 'RolloutReady', 'ObjectTransitions', 'RetirementStarted')) OR (format_version = 2 AND stage = 'RetirementCompleted'))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_deployment_generations_current_state",
                table: "application_deployment_generations",
                sql: "state_format = 1");

            migrationBuilder.CreateIndex(
                name: "IX_applied_member_facts_attempt_id_deployment_id_fact_generati~",
                table: "applied_member_facts",
                columns: new[] { "attempt_id", "deployment_id", "fact_generation", "operation_id" });

            migrationBuilder.CreateIndex(
                name: "IX_applied_member_facts_confirmation_id",
                table: "applied_member_facts",
                column: "confirmation_id");

            migrationBuilder.CreateIndex(
                name: "IX_applied_member_facts_deployment_id_fact_generation_operati~1",
                table: "applied_member_facts",
                columns: new[] { "deployment_id", "fact_generation", "operation_id", "output_contract", "output_key" });

            migrationBuilder.CreateIndex(
                name: "IX_applied_member_facts_deployment_id_fact_generation_operatio~",
                table: "applied_member_facts",
                columns: new[] { "deployment_id", "fact_generation", "operation_id", "managed_workload_id" });

            migrationBuilder.CreateIndex(
                name: "IX_applied_member_facts_deployment_id_generation_stage",
                table: "applied_member_facts",
                columns: new[] { "deployment_id", "generation", "stage" });

            migrationBuilder.CreateIndex(
                name: "IX_applied_member_facts_deployment_id_managed_workload_id",
                table: "applied_member_facts",
                columns: new[] { "deployment_id", "managed_workload_id" });

            migrationBuilder.Sql("""
                ALTER TABLE applied_member_facts ALTER CONSTRAINT "FK_applied_member_facts_generation_stage_checkpoints_deploymen~"
                    DEFERRABLE INITIALLY DEFERRED;

                CREATE FUNCTION reject_applied_fact_mutation() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'Confirmed member evidence is immutable'; END $$;
                ALTER TABLE resource_management ALTER CONSTRAINT "FK_resource_management_retirement_checkpoint"
                    DEFERRABLE INITIALLY DEFERRED;
                CREATE FUNCTION protect_resource_management() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' OR OLD.retirement_generation IS NOT NULL OR NEW.retirement_generation IS NULL OR
                        (to_jsonb(OLD) - ARRAY['retirement_generation', 'retirement_checkpoint_id', 'retirement_checkpoint_hash', 'retirement_evidence_fingerprint'])
                        IS DISTINCT FROM
                        (to_jsonb(NEW) - ARRAY['retirement_generation', 'retirement_checkpoint_id', 'retirement_checkpoint_hash', 'retirement_evidence_fingerprint'])
                    THEN RAISE EXCEPTION 'Resource management admission and closure are immutable'; END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER immutable_resource_management BEFORE UPDATE OR DELETE ON resource_management
                    FOR EACH ROW EXECUTE FUNCTION protect_resource_management();
                CREATE FUNCTION verify_reference_retirement() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM application_deployment_generations generation
                        JOIN application_deployments owner ON owner.id = generation.deployment_id
                        JOIN deployment_plans plan ON plan.id = generation.plan_id
                        JOIN deployment_plan_commits committed ON committed.plan_id = plan.id
                            AND committed.deployment_id = generation.deployment_id AND committed.generation = generation.generation
                        JOIN generation_stage_checkpoints checkpoint ON checkpoint.id = NEW.retirement_checkpoint_id
                            AND checkpoint.deployment_id = generation.deployment_id AND checkpoint.generation = generation.generation
                        WHERE generation.deployment_id = NEW.deployment_id AND generation.generation = NEW.retirement_generation
                            AND generation.state_format = 1 AND generation.internal_effects AND generation.presence = 'Present'
                            AND owner.applied_generation = generation.generation AND owner.desired_generation = generation.generation
                            AND owner.environment_record_id = NEW.environment_record_id AND owner.application_record_id = NEW.application_record_id
                            AND generation.environment_record_id = NEW.environment_record_id AND generation.application_record_id = NEW.application_record_id
                            AND plan.fingerprint = generation.fingerprint AND plan.graph_json = generation.graph_json
                            AND plan.environment_record_id = NEW.environment_record_id AND plan.application_record_id = NEW.application_record_id
                            AND checkpoint.stage = 'RetirementCompleted' AND checkpoint.format_version = 2
                            AND checkpoint.input_fingerprint = generation.fingerprint AND checkpoint.evidence_fingerprint = NEW.retirement_checkpoint_hash
                            AND (SELECT count(*) FROM jsonb_array_elements(COALESCE(
                                generation.graph_json::jsonb -> 'WorkloadUpdate' -> 'ReferenceRetirements', '[]'::jsonb)) entry
                                WHERE entry ->> 'Association' = NEW.id::text AND entry ->> 'Resource' = NEW.resource_local_id
                                    AND entry ->> 'SourceGeneration' = NEW.source_generation::text
                                    AND entry ->> 'EvidenceFingerprint' = NEW.retirement_evidence_fingerprint) = 1
                            AND NOT EXISTS (SELECT 1 FROM resource_management_heads head
                                WHERE head.environment_record_id = NEW.environment_record_id AND head.application_record_id = NEW.application_record_id
                                    AND head.resource_local_id = NEW.resource_local_id)
                    ) THEN RAISE EXCEPTION 'Reference retirement completion does not match the accepted association'; END IF;
                    RETURN NULL;
                END $$;
                CREATE CONSTRAINT TRIGGER verify_reference_retirement AFTER UPDATE ON resource_management
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION verify_reference_retirement();
                CREATE FUNCTION verify_reference_head_removal() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM resource_management management WHERE management.id = OLD.management_id
                        AND management.environment_record_id = OLD.environment_record_id AND management.application_record_id = OLD.application_record_id
                        AND management.resource_local_id = OLD.resource_local_id AND management.retirement_checkpoint_id IS NOT NULL)
                    THEN RAISE EXCEPTION 'Reference retirement closure is required to remove its head'; END IF;
                    RETURN NULL;
                END $$;
                CREATE CONSTRAINT TRIGGER verify_reference_head_removal AFTER DELETE ON resource_management_heads
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION verify_reference_head_removal();
                CREATE FUNCTION verify_active_resource_head() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM 1 FROM resource_management management WHERE management.id = NEW.management_id
                        AND management.environment_record_id = NEW.environment_record_id AND management.application_record_id = NEW.application_record_id
                        AND management.resource_local_id = NEW.resource_local_id AND management.retirement_checkpoint_id IS NULL FOR SHARE;
                    IF NOT FOUND THEN RAISE EXCEPTION 'A closed Resource association cannot become active'; END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER verify_active_resource_head BEFORE INSERT OR UPDATE ON resource_management_heads
                    FOR EACH ROW EXECUTE FUNCTION verify_active_resource_head();
                CREATE TRIGGER immutable_resource_observation_receipts BEFORE UPDATE OR DELETE ON resource_import_receipts
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                CREATE FUNCTION protect_prepared_acquisition_group() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE selected uuid;
                BEGIN
                    selected := CASE WHEN TG_OP = 'INSERT' THEN NEW.plan_id ELSE OLD.plan_id END;
                    PERFORM 1 FROM deployment_plans WHERE id = selected FOR SHARE;
                    IF EXISTS (SELECT 1 FROM deployment_plan_commits WHERE plan_id = selected) OR
                        (TG_OP = 'UPDATE' AND NEW.plan_id <> selected)
                    THEN RAISE EXCEPTION 'Accepted prepared acquisition is immutable'; END IF;
                    IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER protect_prepared_acquisition_group BEFORE INSERT OR UPDATE OR DELETE ON direct_plan_import_groups
                    FOR EACH ROW EXECUTE FUNCTION protect_prepared_acquisition_group();
                CREATE FUNCTION protect_protected_credential_provenance() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        IF NEW.promotion_json IS NOT NULL OR NEW.confirmed_receipt_id IS NOT NULL
                        THEN RAISE EXCEPTION 'New credential stage cannot be confirmed or promoted'; END IF;
                        RETURN NEW;
                    END IF;
                    IF OLD.promotion_json IS NOT NULL OR OLD.confirmed_receipt_id IS NOT NULL
                    THEN RAISE EXCEPTION 'Confirmed credential provenance is immutable'; END IF;
                    IF TG_OP = 'DELETE' THEN
                        IF OLD.input_slot = 'imported-login-replacement' AND
                            EXISTS (SELECT 1 FROM deployment_plan_commits WHERE plan_id = OLD.candidate_plan_id)
                        THEN RAISE EXCEPTION 'Accepted credential candidate cannot be deleted'; END IF;
                        RETURN OLD;
                    END IF;
                    IF OLD.input_slot = 'imported-login-replacement' AND NEW.promotion_json IS NULL
                    THEN RAISE EXCEPTION 'Staged replacement credential is immutable'; END IF;
                    IF NEW.promotion_json IS NOT NULL AND
                        ((to_jsonb(OLD) - 'promotion_json') IS DISTINCT FROM (to_jsonb(NEW) - 'promotion_json') OR
                            OLD.input_slot <> 'imported-login-replacement')
                    THEN RAISE EXCEPTION 'Credential promotion cannot change staged identity'; END IF;
                    IF NEW.confirmed_receipt_id IS NOT NULL AND
                        ((to_jsonb(OLD) - 'confirmed_receipt_id') IS DISTINCT FROM (to_jsonb(NEW) - 'confirmed_receipt_id') OR
                            OLD.input_slot = 'imported-login-replacement' OR NOT EXISTS (
                                SELECT 1 FROM resource_import_receipts receipt,
                                    jsonb_array_elements(receipt.document::jsonb -> 'Credentials') member
                                WHERE receipt.id = NEW.confirmed_receipt_id AND member ->> 'Staged' = NEW.id::text
                                    AND member ->> 'Resource' = NEW.resource_local_id AND member ->> 'Secret' = NEW.secret_id::text
                                    AND member ->> 'Version' = NEW.version_id::text))
                    THEN RAISE EXCEPTION 'Original credential confirmation differs'; END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER protect_protected_credential_provenance BEFORE INSERT OR UPDATE OR DELETE ON protected_application_credentials
                    FOR EACH ROW EXECUTE FUNCTION protect_protected_credential_provenance();
                CREATE FUNCTION verify_credential_promotion() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE fact jsonb := NEW.promotion_json::jsonb;
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM application_deployment_generations generation
                        JOIN application_deployments owner ON owner.id = generation.deployment_id
                        JOIN application_deployment_generations prior ON prior.deployment_id = owner.id
                            AND prior.generation = owner.applied_generation
                        JOIN deployment_plans plan ON plan.id = generation.plan_id
                        JOIN deployment_plan_commits committed ON committed.plan_id = plan.id
                            AND committed.deployment_id = generation.deployment_id AND committed.generation = generation.generation
                        JOIN resource_management management ON management.id::text = fact ->> 'Association'
                        JOIN resource_management_heads head ON head.management_id = management.id
                        JOIN resource_import_receipts receipt ON receipt.id::text = fact ->> 'Receipt'
                            AND receipt.deployment_id = management.deployment_id AND receipt.generation = management.source_generation
                        JOIN secrets secret ON secret.id = NEW.secret_id
                        JOIN secret_versions version ON version.id = NEW.version_id AND version.secret_id = secret.id
                        JOIN secret_payloads payload ON payload.secret_version_id = version.id
                        WHERE generation.deployment_id::text = fact ->> 'Deployment' AND generation.generation::text = fact ->> 'Generation'
                            AND generation.state_format = 1 AND generation.plan_id = NEW.candidate_plan_id
                            AND generation.fingerprint = fact ->> 'Fingerprint' AND owner.desired_generation = generation.generation
                            AND owner.environment_record_id = NEW.environment_record_id AND owner.application_record_id = NEW.application_record_id
                            AND generation.environment_record_id = NEW.environment_record_id AND generation.application_record_id = NEW.application_record_id
                            AND prior.environment_record_id = NEW.environment_record_id AND prior.application_record_id = NEW.application_record_id
                            AND prior.generation < generation.generation AND prior.presence = 'Present'
                            AND plan.fingerprint = generation.fingerprint AND plan.graph_json = generation.graph_json
                            AND plan.configuration_json = generation.configuration_json AND committed.committed_at = generation.accepted_at
                            AND committed.actor_id = generation.actor_id AND committed.committed_at < plan.expires_at
                            AND management.deployment_id = generation.deployment_id AND management.environment_record_id = NEW.environment_record_id
                            AND management.application_record_id = NEW.application_record_id AND management.resource_local_id = NEW.resource_local_id
                            AND management.origin = 'Referenced' AND management.authority = 'ConsumptionOnly' AND management.retirement_generation IS NULL
                            AND (SELECT count(*) FROM jsonb_array_elements(COALESCE(generation.graph_json::jsonb -> 'Reuse', '[]'::jsonb)) entry
                                WHERE entry ->> 'Management' = management.id::text AND entry ->> 'Resource' = NEW.resource_local_id
                                    AND entry ->> 'Generation' = management.source_generation::text) = 1
                            AND (SELECT count(*) FROM jsonb_array_elements(COALESCE(generation.configuration_json::jsonb -> 'connections', '[]'::jsonb)) entry
                                WHERE jsonb_array_length(entry) = 12 AND entry ->> 0 = NEW.resource_local_id AND entry ->> 5 = management.id::text
                                    AND entry ->> 6 = receipt.id::text AND entry ->> 7 = fact ->> 'PreviousSecret'
                                    AND entry ->> 8 = fact ->> 'PreviousVersion' AND entry ->> 9 = NEW.id::text
                                    AND entry ->> 10 = NEW.secret_id::text AND entry ->> 11 = NEW.version_id::text) = 1
                            AND (EXISTS (SELECT 1 FROM jsonb_array_elements(COALESCE(prior.configuration_json::jsonb -> 'connections', '[]'::jsonb)) entry
                                WHERE jsonb_array_length(entry) = 12 AND entry ->> 0 = NEW.resource_local_id AND entry ->> 5 = management.id::text
                                    AND entry ->> 6 = receipt.id::text AND entry ->> 10 = fact ->> 'PreviousSecret' AND entry ->> 11 = fact ->> 'PreviousVersion')
                                OR (NOT EXISTS (SELECT 1 FROM jsonb_array_elements(COALESCE(prior.configuration_json::jsonb -> 'connections', '[]'::jsonb)) entry
                                        WHERE jsonb_array_length(entry) = 12 AND entry ->> 0 = NEW.resource_local_id)
                                    AND EXISTS (SELECT 1 FROM jsonb_array_elements(receipt.document::jsonb -> 'Credentials') member
                                        WHERE member ->> 'Resource' = NEW.resource_local_id AND member ->> 'Secret' = fact ->> 'PreviousSecret'
                                            AND member ->> 'Version' = fact ->> 'PreviousVersion')))
                            AND EXISTS (SELECT 1 FROM jsonb_array_elements(receipt.document::jsonb -> 'Associations') member
                                WHERE member ->> 'Management' = management.id::text AND member ->> 'Resource' = NEW.resource_local_id)
                            AND secret.environment_record_id = NEW.environment_record_id AND secret.application_record_id = NEW.application_record_id
                            AND secret.resource_local_id = NEW.resource_local_id AND secret.owner = 'Resource' AND secret.purpose = 'ApplicationLogin'
                            AND secret.current_version_id = NEW.version_id AND version.protection_format = NEW.protection_format
                            AND version.format_version = NEW.format_version AND octet_length(payload.bytes) > 0
                    ) THEN RAISE EXCEPTION 'Credential promotion does not match the accepted transition'; END IF;
                    RETURN NULL;
                END $$;
                CREATE CONSTRAINT TRIGGER verify_credential_promotion AFTER UPDATE ON protected_application_credentials
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.promotion_json IS NOT NULL)
                    EXECUTE FUNCTION verify_credential_promotion();
                CREATE FUNCTION verify_resource_admission_source() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.retirement_generation IS NOT NULL THEN RAISE EXCEPTION 'New Resource association cannot be closed'; END IF;
                    IF NOT EXISTS (
                        SELECT 1 FROM application_deployment_generations generation
                        JOIN application_deployments owner ON owner.id = generation.deployment_id
                        WHERE generation.deployment_id = NEW.deployment_id AND generation.generation = NEW.source_generation
                            AND generation.state_format = 1 AND owner.desired_generation = generation.generation
                            AND generation.environment_record_id = NEW.environment_record_id
                            AND generation.application_record_id = NEW.application_record_id
                            AND generation.plan_id::text = NEW.admission_json::jsonb ->> 'Plan'
                            AND generation.revision_number::text = NEW.admission_json::jsonb ->> 'Revision'
                            AND generation.fingerprint = NEW.admission_json::jsonb ->> 'Fingerprint'
                            AND NOT EXISTS (SELECT 1 FROM generation_stage_checkpoints checkpoint
                                WHERE checkpoint.deployment_id = generation.deployment_id AND checkpoint.generation = generation.generation
                                    AND checkpoint.stage = 'ResourcesReady')
                    ) THEN RAISE EXCEPTION 'Resource admission source is not current'; END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER verify_resource_admission_source BEFORE INSERT ON resource_management
                    FOR EACH ROW EXECUTE FUNCTION verify_resource_admission_source();
                CREATE TRIGGER immutable_applied_member_facts BEFORE UPDATE OR DELETE ON applied_member_facts
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                CREATE TRIGGER immutable_generation_stage_checkpoints BEFORE UPDATE OR DELETE ON generation_stage_checkpoints
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                CREATE TRIGGER immutable_durable_action_intents BEFORE UPDATE OR DELETE ON durable_action_intents
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                CREATE TRIGGER immutable_durable_operation_observations BEFORE UPDATE OR DELETE ON durable_operation_observations
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                CREATE TRIGGER immutable_applied_operation_outputs BEFORE UPDATE OR DELETE ON operation_outputs
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                CREATE TRIGGER immutable_managed_workloads BEFORE UPDATE OR DELETE ON managed_workloads
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                CREATE TRIGGER immutable_owned_objects BEFORE UPDATE OR DELETE ON owned_objects
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                CREATE TRIGGER immutable_succeeded_operation BEFORE UPDATE OR DELETE ON durable_create_operations
                    FOR EACH ROW WHEN (OLD.state = 'Succeeded') EXECUTE FUNCTION reject_applied_fact_mutation();
                CREATE TRIGGER immutable_closed_attempt BEFORE UPDATE OR DELETE ON durable_create_operation_attempts
                    FOR EACH ROW WHEN (OLD.finished_at IS NOT NULL) EXECUTE FUNCTION reject_applied_fact_mutation();


                CREATE TRIGGER immutable_configuration_document_revisions BEFORE UPDATE ON configuration_document_revisions
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                CREATE TRIGGER immutable_configuration_shared_uses BEFORE UPDATE OR DELETE ON configuration_shared_credential_uses
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                CREATE TRIGGER immutable_workload_configuration_recipients BEFORE UPDATE OR DELETE ON workload_configuration_recipients
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                CREATE TRIGGER immutable_runtime_publication_receipts BEFORE UPDATE OR DELETE ON runtime_publication_receipts
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();

                CREATE FUNCTION reject_runtime_permission_identity_mutation() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' OR NEW.id IS DISTINCT FROM OLD.id OR NEW.binding_id IS DISTINCT FROM OLD.binding_id
                        OR NEW.revision_id IS DISTINCT FROM OLD.revision_id OR NEW.origin_payload IS DISTINCT FROM OLD.origin_payload
                        OR NEW.created_by IS DISTINCT FROM OLD.created_by OR NEW.created_at IS DISTINCT FROM OLD.created_at THEN
                        RAISE EXCEPTION 'Runtime permission identity is immutable';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER immutable_runtime_permission_identity BEFORE UPDATE OR DELETE ON runtime_configuration_permissions
                    FOR EACH ROW EXECUTE FUNCTION reject_runtime_permission_identity_mutation();

                CREATE FUNCTION current_runtime_origin(origin jsonb) RETURNS boolean LANGUAGE sql IMMUTABLE AS $$
                    SELECT (jsonb_typeof(origin) = 'object'
                        AND origin -> 'Version' = '2'::jsonb
                        AND jsonb_typeof(origin -> 'ManifestRevision') = 'number'
                        AND (origin ->> 'ManifestRevision') ~ '^[1-9][0-9]{0,18}$'
                        AND (origin ->> 'ManifestRevision')::numeric <= 9223372036854775807
                        AND jsonb_typeof(origin -> 'ArtifactFingerprint') = 'string'
                        AND (origin ->> 'ArtifactFingerprint') ~ '^sha256:configuration-revision-v2:[0-9a-f]{64}$') IS TRUE;
                $$;
                ALTER TABLE runtime_configuration_permissions ADD CONSTRAINT ck_runtime_permission_current_origin
                    CHECK (current_runtime_origin(origin_payload::jsonb));
                ALTER TABLE runtime_publication_receipts ADD CONSTRAINT ck_runtime_receipt_current_origin
                    CHECK ((CASE payload::jsonb -> 'Request' -> 'Operation'
                        WHEN '0'::jsonb THEN current_runtime_origin(payload::jsonb -> 'Request' -> 'Origin')
                        WHEN '1'::jsonb THEN payload::jsonb -> 'Request' -> 'Origin' = 'null'::jsonb
                        WHEN '2'::jsonb THEN payload::jsonb -> 'Request' -> 'Origin' = 'null'::jsonb
                        ELSE false END) IS TRUE);

                CREATE FUNCTION verify_incomplete_generation_link() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.graph_json::jsonb -> 'WorkloadUpdate' -> 'SupersededIncomplete' IS NOT NULL AND NOT EXISTS (
                        SELECT 1 FROM unused_workload_supersessions link WHERE link.deployment_id = NEW.deployment_id
                            AND link.generation = NEW.generation - 1 AND link.successor_generation = NEW.generation)
                    THEN RAISE EXCEPTION 'Incomplete transition is missing its exact accepted link'; END IF;
                    RETURN NULL;
                END $$;
                CREATE CONSTRAINT TRIGGER verify_incomplete_generation_link AFTER INSERT ON application_deployment_generations
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION verify_incomplete_generation_link();

                CREATE FUNCTION verify_incomplete_supersession() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE prior application_deployment_generations%ROWTYPE; successor application_deployment_generations%ROWTYPE;
                    owner application_deployments%ROWTYPE; transition jsonb; pending jsonb; previous jsonb; inherited jsonb;
                    pins jsonb; original_pins jsonb; members_count integer; distinct_count integer;
                BEGIN
                    SELECT * INTO successor FROM application_deployment_generations WHERE deployment_id = NEW.deployment_id AND generation = NEW.successor_generation;
                    transition := successor.graph_json::jsonb -> 'WorkloadUpdate';
                    pending := transition -> 'SupersededIncomplete';
                    IF pending IS NULL THEN RETURN NULL; END IF;
                    SELECT * INTO owner FROM application_deployments WHERE id = NEW.deployment_id FOR UPDATE;
                    SELECT * INTO prior FROM application_deployment_generations WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation;
                    IF (owner.desired_generation = NEW.successor_generation AND owner.applied_generation IS NOT DISTINCT FROM (transition -> 'Applied' ->> 'Generation')::bigint
                        AND successor.generation = prior.generation + 1 AND successor.internal_effects AND prior.internal_effects
                        AND successor.state_format = 1 AND prior.state_format = 1 AND successor.presence = 'Present' AND prior.presence = 'Present'
                        AND successor.environment_record_id = owner.environment_record_id AND prior.environment_record_id = owner.environment_record_id
                        AND successor.application_record_id = owner.application_record_id AND prior.application_record_id = owner.application_record_id
                        AND transition ->> 'Deployment' = NEW.deployment_id::text AND transition ->> 'TargetGeneration' = NEW.successor_generation::text
                        AND transition ->> 'ReplacedDesiredGeneration' = NEW.generation::text
                        AND pending ->> 'Plan' = prior.plan_id::text AND pending ->> 'Fingerprint' = prior.fingerprint) IS NOT TRUE OR NOT EXISTS (
                        SELECT 1 FROM deployment_plans plan JOIN deployment_plan_commits committed ON committed.plan_id = plan.id
                        JOIN application_deployment_generations generation ON generation.plan_id = plan.id
                            AND generation.deployment_id = committed.deployment_id AND generation.generation = committed.generation
                        WHERE generation.deployment_id = NEW.deployment_id AND generation.generation IN (NEW.generation, NEW.successor_generation)
                            AND plan.internal_effects AND plan.graph_json = generation.graph_json AND plan.fingerprint = generation.fingerprint
                            AND plan.environment_record_id = generation.environment_record_id AND plan.application_record_id = generation.application_record_id
                            AND plan.provider_inputs_json = generation.provider_inputs_json AND plan.configuration_json = generation.configuration_json
                            AND plan.revision_number = generation.revision_number AND plan.snapshot_format_version = generation.snapshot_format_version
                            AND plan.environment_key = generation.environment_key AND committed.actor_id = generation.actor_id AND committed.committed_at = generation.accepted_at
                            AND (generation.generation = NEW.generation OR plan.direct_expected_generation = NEW.generation AND plan.direct_replacement_fingerprint IS NULL)
                        GROUP BY generation.deployment_id HAVING count(DISTINCT generation.generation) = 2)
                    THEN RAISE EXCEPTION 'Incomplete supersession accepted source does not match'; END IF;
                    IF jsonb_typeof(transition -> 'Members') IS DISTINCT FROM 'array' OR jsonb_typeof(pending -> 'InitialMembers') IS DISTINCT FROM 'array'
                        OR jsonb_array_length(transition -> 'Members') + jsonb_array_length(pending -> 'InitialMembers') NOT BETWEEN 1 AND 512
                        OR NOT EXISTS (SELECT 1 FROM generation_stage_checkpoints checkpoint
                            WHERE checkpoint.deployment_id = NEW.deployment_id AND checkpoint.id::text = pending ->> 'Checkpoint'
                                AND checkpoint.generation::text = pending ->> 'CheckpointGeneration' AND checkpoint.generation <= prior.generation
                                AND checkpoint.stage = 'ResourcesReady' AND checkpoint.format_version = 2
                                AND checkpoint.input_fingerprint = pending ->> 'CheckpointFingerprint' AND checkpoint.evidence_fingerprint = pending ->> 'CheckpointHash')
                    THEN RAISE EXCEPTION 'Incomplete supersession original checkpoint or member shape differs'; END IF;
                    SELECT jsonb_agg(pin ORDER BY pin ->> 'Subject'), count(*), count(DISTINCT pin ->> 'Subject')
                    INTO pins, members_count, distinct_count FROM (
                        SELECT member, member -> 'ConfirmedExisting' -> 'InitialTarget' pin FROM jsonb_array_elements(transition -> 'Members') member
                        UNION ALL
                        SELECT member, member -> 'InitialTarget' pin FROM jsonb_array_elements(pending -> 'InitialMembers') member
                    ) origin WHERE (jsonb_typeof(pin) = 'object' AND jsonb_typeof(pin -> 'Configuration') = 'number'
                        AND jsonb_typeof(pin -> 'Provider') = 'string' AND jsonb_typeof(pin -> 'Contract') = 'string'
                        AND jsonb_typeof(pin -> 'PlacementHash') = 'string' AND pin ->> 'Subject' = 'Workload/' || (member ->> 'Component') || '/' || (member ->> 'Workload')) IS TRUE;
                    IF members_count <> jsonb_array_length(transition -> 'Members') + jsonb_array_length(pending -> 'InitialMembers') OR members_count <> distinct_count
                        OR EXISTS (SELECT 1 FROM jsonb_array_elements(transition -> 'Members') member
                            WHERE member ->> 'OriginGeneration' IS DISTINCT FROM pending ->> 'CheckpointGeneration'
                                AND member -> 'ConfirmedExisting' ->> 'OriginFingerprint' IS NULL)
                        OR EXISTS (SELECT 1 FROM jsonb_array_elements(pending -> 'InitialMembers') member WHERE member ->> 'AdmittedGeneration' IS NOT NULL
                            AND member ->> 'AdmittedGeneration' IS DISTINCT FROM pending ->> 'CheckpointGeneration')
                    THEN RAISE EXCEPTION 'Incomplete supersession initial member pins differ'; END IF;
                    previous := prior.graph_json::jsonb -> 'WorkloadUpdate';
                    inherited := previous -> 'SupersededIncomplete';
                    IF jsonb_typeof(transition -> 'Applied') = 'object' AND (transition -> 'Applied' ->> 'Kind' IN ('1','2')) IS NOT TRUE
                    THEN RAISE EXCEPTION 'Incomplete supersession Applied kind differs'; END IF;
                    IF transition -> 'Applied' ->> 'Kind' = '1' THEN
                        IF transition -> 'Applied' IS DISTINCT FROM previous -> 'Applied' OR
                            (inherited IS NULL AND (previous ->> 'ReplacedDesiredGeneration' IS NOT NULL OR pending ->> 'CheckpointGeneration' IS DISTINCT FROM prior.generation::text OR
                                pending ->> 'CheckpointFingerprint' IS DISTINCT FROM prior.fingerprint)) OR
                            (inherited IS NOT NULL AND jsonb_typeof(inherited) IS DISTINCT FROM 'object') OR
                            jsonb_array_length(pending -> 'InitialMembers') <> 0 OR jsonb_array_length(previous -> 'Members') <> members_count OR
                            NOT EXISTS (SELECT 1 FROM generation_stage_checkpoints completion JOIN application_deployment_generations baseline
                                ON completion.deployment_id = baseline.deployment_id AND completion.generation = baseline.generation
                                WHERE completion.deployment_id = NEW.deployment_id AND completion.generation = owner.applied_generation AND completion.stage = 'RetirementCompleted'
                                    AND completion.id::text = transition -> 'Applied' ->> 'Completion' AND completion.evidence_fingerprint = transition -> 'Applied' ->> 'CompletionHash'
                                    AND completion.input_fingerprint = baseline.fingerprint AND baseline.plan_id::text = transition -> 'Applied' ->> 'Plan' AND baseline.fingerprint = transition -> 'Applied' ->> 'Fingerprint') OR
                            (SELECT count(*) FROM applied_member_facts fact WHERE fact.deployment_id = NEW.deployment_id AND fact.generation = owner.applied_generation AND fact.role = 'primary-action') <> members_count OR
                            EXISTS (SELECT 1 FROM jsonb_array_elements(previous -> 'Members') member WHERE NOT EXISTS (SELECT 1 FROM applied_member_facts fact
                                WHERE fact.deployment_id = NEW.deployment_id AND fact.generation = owner.applied_generation AND fact.role = 'primary-action' AND NOT fact.retired
                                    AND fact.managed_workload_id::text = member ->> 'ManagedIdentity' AND ((fact.fact_generation::text = COALESCE(member ->> 'OriginGeneration', owner.applied_generation::text)
                                        AND fact.operation_id = member ->> 'Operation' AND fact.attempt_id::text = member ->> 'Attempt' AND fact.confirmation_id::text IS NOT DISTINCT FROM member ->> 'Observation') OR
                                        (jsonb_typeof(inherited) = 'object' AND fact.fact_generation::text = member -> 'ConfirmedExisting' ->> 'PreviousGeneration' AND fact.operation_id = member -> 'ConfirmedExisting' ->> 'PreviousOperation') OR
                                        (jsonb_typeof(inherited) = 'object' AND (member ->> 'OriginGeneration')::bigint > (inherited ->> 'CheckpointGeneration')::bigint
                                            AND (member -> 'ConfirmedExisting' ->> 'PreviousGeneration')::bigint >= (inherited ->> 'CheckpointGeneration')::bigint
                                            AND EXISTS (SELECT 1 FROM unused_workload_supersessions link WHERE link.deployment_id = NEW.deployment_id AND link.successor_generation = NEW.generation)))))
                        THEN RAISE EXCEPTION 'Incomplete supersession prior Applied anchor differs'; END IF;
                    ELSIF transition -> 'Applied' ->> 'Kind' = '2' THEN
                        IF NOT EXISTS (SELECT 1 FROM application_deployment_generations baseline
                            JOIN deployment_plans plan ON plan.id = baseline.plan_id
                            JOIN deployment_plan_commits committed ON committed.plan_id = plan.id AND committed.deployment_id = baseline.deployment_id AND committed.generation = baseline.generation
                            JOIN generation_stage_checkpoints ready ON ready.deployment_id = baseline.deployment_id AND ready.generation = baseline.generation AND ready.stage = 'ResourcesReady'
                            WHERE baseline.deployment_id = NEW.deployment_id AND baseline.generation = owner.applied_generation AND NOT baseline.internal_effects AND NOT plan.internal_effects
                                AND baseline.environment_record_id = owner.environment_record_id AND baseline.application_record_id = owner.application_record_id AND baseline.presence = 'Present'
                                AND baseline.revision_number::text = transition -> 'Applied' ->> 'Revision'
                                AND baseline.plan_id::text = transition -> 'Applied' ->> 'Plan' AND baseline.fingerprint = transition -> 'Applied' ->> 'Fingerprint'
                                AND plan.graph_json = baseline.graph_json AND plan.fingerprint = baseline.fingerprint AND plan.provider_inputs_json = baseline.provider_inputs_json AND plan.configuration_json = baseline.configuration_json
                                AND plan.environment_record_id = baseline.environment_record_id AND plan.application_record_id = baseline.application_record_id AND plan.revision_number = baseline.revision_number
                                AND committed.actor_id = baseline.actor_id AND committed.committed_at = baseline.accepted_at
                                AND ready.format_version = 2 AND ready.id::text = transition -> 'Applied' ->> 'Completion' AND ready.evidence_fingerprint = transition -> 'Applied' ->> 'CompletionHash'
                                AND ready.input_fingerprint = baseline.fingerprint AND upper(encode(sha256(convert_to(ready.evidence_json, 'UTF8')), 'hex')) = ready.evidence_fingerprint
                                AND jsonb_typeof(baseline.provider_inputs_json::jsonb -> 'Entries') = 'array' AND NOT EXISTS (SELECT 1 FROM jsonb_array_elements(baseline.provider_inputs_json::jsonb -> 'Entries') entry WHERE entry ->> 'Kind' IS DISTINCT FROM 'resource')) OR
                            EXISTS (SELECT 1 FROM applied_member_facts WHERE deployment_id = NEW.deployment_id AND generation = owner.applied_generation) OR
                            (inherited IS NULL AND (prior.graph_json::jsonb -> 'Retirement' ->> 'Shape' IS DISTINCT FROM 'ResourceBaseline' OR
                                prior.graph_json::jsonb -> 'Retirement' ->> 'Version' IS DISTINCT FROM '2' OR
                                prior.graph_json::jsonb -> 'Retirement' -> 'ResourceOnly' IS DISTINCT FROM transition -> 'Applied')) OR
                            (inherited IS NOT NULL AND transition -> 'Applied' IS DISTINCT FROM previous -> 'Applied')
                        THEN RAISE EXCEPTION 'Incomplete supersession prior Resource-only anchor differs'; END IF;
                    END IF;
                    IF prior.graph_json::jsonb -> 'Retirement' ->> 'Shape' IN ('Initial','ResourceBaseline') THEN
                        SELECT jsonb_agg(target - ARRAY['Documents','RuntimeIdentity'] ORDER BY target ->> 'Subject') INTO original_pins
                            FROM jsonb_array_elements(prior.graph_json::jsonb -> 'Retirement' -> 'Targets') target;
                        IF (prior.graph_json::jsonb -> 'Retirement' ->> 'Shape' = 'Initial' AND transition -> 'Applied' IS DISTINCT FROM 'null'::jsonb) OR
                            (prior.graph_json::jsonb -> 'Retirement' ->> 'Shape' = 'ResourceBaseline' AND transition -> 'Applied' ->> 'Kind' IS DISTINCT FROM '2') OR pins IS DISTINCT FROM original_pins OR pending ->> 'CheckpointGeneration' IS DISTINCT FROM prior.generation::text
                            OR pending ->> 'CheckpointFingerprint' IS DISTINCT FROM prior.fingerprint
                            OR EXISTS (SELECT 1 FROM jsonb_array_elements(transition -> 'Members') member WHERE member ->> 'OriginGeneration' IS DISTINCT FROM prior.generation::text)
                        THEN RAISE EXCEPTION 'Incomplete supersession initial membership differs'; END IF;
                    ELSIF transition -> 'Applied' ->> 'Kind' = '1' AND inherited IS NULL AND NOT EXISTS (
                        SELECT 1 FROM durable_action_intents WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation) THEN
                        IF jsonb_typeof(pending -> 'Handoff') IS DISTINCT FROM 'object' OR pending -> 'Handoff' ->> 'Submitted' IS NOT NULL OR
                            EXISTS (SELECT 1 FROM jsonb_array_elements(transition -> 'Members') member WHERE NOT EXISTS (
                                SELECT 1 FROM jsonb_array_elements(previous -> 'Members') previous_member
                                JOIN applied_member_facts fact ON fact.deployment_id = NEW.deployment_id AND fact.generation = owner.applied_generation AND fact.role = 'primary-action'
                                    AND fact.managed_workload_id::text = member ->> 'ManagedIdentity'
                                JOIN durable_action_intents intent ON intent.deployment_id = fact.deployment_id AND intent.generation = fact.fact_generation AND intent.operation_id = fact.operation_id
                                JOIN operation_outputs output ON output.deployment_id = fact.deployment_id AND output.generation = fact.fact_generation AND output.operation_id = fact.operation_id
                                    AND output.output_contract = fact.output_contract AND output.output_key = fact.output_key
                                WHERE previous_member ->> 'ManagedIdentity' = member ->> 'ManagedIdentity' AND previous_member ->> 'Component' = member ->> 'Component' AND previous_member ->> 'Workload' = member ->> 'Workload'
                                    AND previous_member ->> 'TargetContract' = member ->> 'TargetContract' AND previous_member ->> 'TargetFormat' = member ->> 'TargetFormat' AND previous_member ->> 'TargetPayload' = member ->> 'TargetPayload'
                                    AND fact.fact_generation::text = COALESCE(previous_member ->> 'OriginGeneration', owner.applied_generation::text) AND fact.operation_id = previous_member ->> 'Operation'
                                    AND fact.fact_generation::text = member ->> 'OriginGeneration' AND fact.operation_id = member ->> 'Operation' AND fact.attempt_id::text = member ->> 'Attempt'
                                    AND fact.confirmation_id::text IS NOT DISTINCT FROM member ->> 'Observation' AND NOT fact.retired
                                    AND intent.subject_kind = 'Workload' AND intent.action_member = '' AND intent.component = member ->> 'Component' AND intent.local_id = member ->> 'Workload'
                                    AND intent.input_fingerprint = member -> 'ConfirmedExisting' ->> 'OriginFingerprint' AND intent.action_contract = member -> 'ConfirmedExisting' ->> 'Action'
                                    AND intent.subject_contract = member -> 'ConfirmedExisting' -> 'InitialTarget' ->> 'Contract' AND intent.provider_id::text = member -> 'ConfirmedExisting' -> 'InitialTarget' ->> 'Provider'
                                    AND intent.configuration_revision::text = member -> 'ConfirmedExisting' -> 'InitialTarget' ->> 'Configuration' AND output.output_contract = member -> 'ConfirmedExisting' ->> 'Contract'
                                    AND upper(encode(sha256(convert_to(intent.payload, 'UTF8')), 'hex')) = member -> 'ConfirmedExisting' ->> 'IntentHash'
                                    AND upper(encode(sha256(convert_to(output.payload, 'UTF8')), 'hex')) = member -> 'ConfirmedExisting' ->> 'ReceiptHash')) OR
                            EXISTS (SELECT 1 FROM generation_stage_checkpoints WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation AND stage <> 'ResourcesReady') OR
                            EXISTS (SELECT 1 FROM durable_action_intents WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation) OR
                            EXISTS (SELECT 1 FROM durable_create_operations WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation) OR
                            EXISTS (SELECT 1 FROM durable_create_operation_attempts WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation) OR
                            EXISTS (SELECT 1 FROM operation_outputs WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation) OR
                            EXISTS (SELECT 1 FROM deployment_executions WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation AND
                                (released_at IS NULL OR id::text IS DISTINCT FROM pending -> 'Handoff' ->> 'Execution' OR released_at IS DISTINCT FROM COALESCE((pending -> 'Handoff' ->> 'ReleasedAt')::timestamptz, successor.accepted_at))) OR
                            (pending -> 'Handoff' ->> 'Execution' IS NOT NULL AND NOT EXISTS (SELECT 1 FROM deployment_executions WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation))
                            OR (SELECT COALESCE(jsonb_agg(item ORDER BY item ->> 'Permission'), '[]'::jsonb) FROM jsonb_array_elements(
                                (transition -> 'RetainedPublications') || (transition -> 'ObsoletePublications')) item) IS DISTINCT FROM
                                (SELECT COALESCE(jsonb_agg(jsonb_build_object('Permission', permission.id, 'Binding', binding.id, 'Revision', permission.revision_id,
                                    'PermissionToken', permission.concurrency_token, 'BindingToken', binding.concurrency_token, 'Request', permission.last_request,
                                    'Receipt', receipt.id, 'ReceiptHash', upper(encode(sha256(convert_to(receipt.payload, 'UTF8')), 'hex')),
                                    'OriginHash', upper(encode(sha256(convert_to(permission.origin_payload, 'UTF8')), 'hex'))) ORDER BY permission.id::text), '[]'::jsonb)
                                    FROM runtime_configuration_permissions permission JOIN runtime_identity_bindings binding ON binding.id = permission.binding_id
                                    JOIN managed_workloads managed ON managed.id = binding.managed_workload_id
                                    LEFT JOIN runtime_publication_receipts receipt ON receipt.request_key = permission.last_request AND receipt.binding_id = binding.id AND receipt.revision_id = permission.revision_id
                                    WHERE managed.deployment_id = NEW.deployment_id AND permission.status = 'Published')
                            OR EXISTS (SELECT 1 FROM jsonb_array_elements(transition -> 'RetainedPublications') item WHERE NOT EXISTS (
                                SELECT 1 FROM runtime_identity_bindings binding JOIN managed_workloads managed ON managed.id = binding.managed_workload_id,
                                    LATERAL jsonb_array_elements(transition -> 'Members') member
                                WHERE binding.id::text = item ->> 'Binding' AND managed.deployment_id = NEW.deployment_id AND managed.id::text = member ->> 'ManagedIdentity'
                                    AND (member ->> 'RetainsDeployment' = 'true' OR member ->> 'RetainsDelivery' = 'true')))
                            OR EXISTS (SELECT 1 FROM jsonb_array_elements(transition -> 'RetainedPublications') item WHERE NOT EXISTS (
                                SELECT 1 FROM generation_stage_checkpoints completion JOIN application_deployment_generations baseline
                                    ON baseline.deployment_id = completion.deployment_id AND baseline.generation = completion.generation,
                                    LATERAL jsonb_array_elements((completion.evidence_json::jsonb -> 'Publications') ||
                                        COALESCE(baseline.graph_json::jsonb -> 'WorkloadUpdate' -> 'RetainedPublications', '[]'::jsonb)) original
                                WHERE baseline.deployment_id = NEW.deployment_id AND baseline.generation = owner.applied_generation AND completion.stage = 'RetirementCompleted'
                                    AND (original = item OR (original ->> 'OriginHash' IS NULL AND original = item - 'OriginHash'))))
                        THEN RAISE EXCEPTION 'Incomplete supersession prior Applied handoff evidence differs'; END IF;
                    ELSIF (jsonb_typeof(inherited) = 'object' OR jsonb_typeof(transition -> 'Applied') = 'object') AND jsonb_typeof(pending -> 'Handoff') = 'object' THEN
                        IF (inherited IS NOT NULL AND ((inherited - ARRAY['Plan','Fingerprint','InitialMembers','Preparations','Handoff']) IS DISTINCT FROM
                            (pending - ARRAY['Plan','Fingerprint','InitialMembers','Preparations','Handoff']) OR
                            (SELECT jsonb_agg(member - ARRAY['DesiredDelta','Documents'] ORDER BY member ->> 'Component', member ->> 'Workload') FROM jsonb_array_elements(inherited -> 'InitialMembers') member)
                                IS DISTINCT FROM (SELECT jsonb_agg(member - ARRAY['DesiredDelta','Documents'] ORDER BY member ->> 'Component', member ->> 'Workload') FROM jsonb_array_elements(pending -> 'InitialMembers') member))) OR
                            jsonb_array_length(previous -> 'Members') <> jsonb_array_length(transition -> 'Members') OR
                            (pending -> 'Handoff' ->> 'Submitted' IS NULL AND EXISTS (SELECT 1 FROM generation_stage_checkpoints WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation AND stage = 'WorkloadsSubmitted')) OR
                            (pending -> 'Handoff' ->> 'Submitted' IS NOT NULL AND (jsonb_array_length(pending -> 'InitialMembers') <> 0 OR NOT EXISTS (SELECT 1 FROM generation_stage_checkpoints checkpoint
                                WHERE checkpoint.deployment_id = NEW.deployment_id AND checkpoint.generation = NEW.generation
                                    AND checkpoint.id::text = pending -> 'Handoff' ->> 'Submitted' AND checkpoint.stage = 'WorkloadsSubmitted' AND checkpoint.format_version = 1
                                    AND checkpoint.input_fingerprint = prior.fingerprint AND checkpoint.evidence_fingerprint = pending -> 'Handoff' ->> 'SubmittedHash'
                                    AND upper(encode(sha256(convert_to(checkpoint.evidence_json, 'UTF8')), 'hex')) = checkpoint.evidence_fingerprint
                                    AND jsonb_typeof(checkpoint.evidence_json::jsonb -> 'Members') = 'array'
                                    AND jsonb_array_length(checkpoint.evidence_json::jsonb -> 'Members') = members_count))) OR
                            EXISTS (SELECT 1 FROM generation_stage_checkpoints WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation
                                AND stage NOT IN ('ResourcesReady','WorkloadsSubmitted','RolloutReady')) OR
                            (pending -> 'Handoff' ->> 'ObservedReady' IS NULL AND EXISTS (SELECT 1 FROM generation_stage_checkpoints WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation AND stage = 'RolloutReady')) OR
                            (pending -> 'Handoff' ->> 'ObservedReady' IS NOT NULL AND NOT EXISTS (SELECT 1 FROM generation_stage_checkpoints ready WHERE ready.deployment_id = NEW.deployment_id AND ready.generation = NEW.generation
                                AND ready.stage = 'RolloutReady' AND ready.format_version = 1 AND ready.input_fingerprint = prior.fingerprint AND ready.id::text = pending -> 'Handoff' ->> 'ObservedReady'
                                AND ready.evidence_fingerprint = pending -> 'Handoff' ->> 'ObservedReadyHash' AND upper(encode(sha256(convert_to(ready.evidence_json, 'UTF8')), 'hex')) = ready.evidence_fingerprint
                                AND ready.evidence_json::jsonb ->> 'Submitted' = pending -> 'Handoff' ->> 'Submitted')) OR
                            (SELECT count(*) FROM durable_action_intents WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation) <> jsonb_array_length(transition -> 'Members') OR
                            (SELECT count(*) FROM durable_create_operations WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation) <> jsonb_array_length(transition -> 'Members') OR
                            (SELECT count(*) FROM operation_outputs WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation) <> jsonb_array_length(transition -> 'Members') OR
                            EXISTS (SELECT 1 FROM jsonb_array_elements(transition -> 'Members') member WHERE NOT EXISTS (
                                SELECT 1 FROM jsonb_array_elements(previous -> 'Members') previous_member
                                JOIN durable_action_intents intent ON intent.deployment_id = NEW.deployment_id AND intent.generation = NEW.generation
                                    AND intent.operation_id = member ->> 'Operation' AND intent.managed_identity::text = member ->> 'ManagedIdentity'
                                JOIN durable_create_operations operation ON operation.deployment_id = intent.deployment_id AND operation.generation = intent.generation AND operation.operation_id = intent.operation_id
                                JOIN durable_create_operation_attempts attempt ON attempt.attempt_id = operation.current_attempt_id
                                JOIN operation_outputs output ON output.deployment_id = intent.deployment_id AND output.generation = intent.generation AND output.operation_id = intent.operation_id
                                JOIN managed_object_states physical ON physical.deployment_id = intent.deployment_id AND physical.generation = intent.generation AND physical.operation_id = intent.operation_id
                                    AND physical.managed_workload_id = intent.managed_identity
                                WHERE previous_member ->> 'ManagedIdentity' = member ->> 'ManagedIdentity' AND previous_member ->> 'Component' = member ->> 'Component' AND previous_member ->> 'Workload' = member ->> 'Workload'
                                    AND (inherited IS NULL OR previous_member -> 'ConfirmedExisting' -> 'InitialTarget' = member -> 'ConfirmedExisting' -> 'InitialTarget')
                                    AND intent.subject_contract = member -> 'ConfirmedExisting' -> 'InitialTarget' ->> 'Contract' AND intent.provider_id::text = member -> 'ConfirmedExisting' -> 'InitialTarget' ->> 'Provider'
                                    AND intent.configuration_revision::text = member -> 'ConfirmedExisting' -> 'InitialTarget' ->> 'Configuration'
                                    AND intent.subject_kind = 'Workload' AND intent.component = member ->> 'Component' AND intent.local_id = member ->> 'Workload' AND intent.action_member = ''
                                    AND member ->> 'OriginGeneration' = NEW.generation::text AND COALESCE(member -> 'ConfirmedExisting' ->> 'OriginFingerprint', pending ->> 'CheckpointFingerprint') = prior.fingerprint
                                    AND intent.input_fingerprint = prior.fingerprint AND intent.action_contract = member -> 'ConfirmedExisting' ->> 'Action'
                                    AND operation.state = 'Succeeded' AND operation.current_attempt_id::text = member ->> 'Attempt' AND attempt.finished_at IS NOT NULL
                                    AND attempt.deployment_id = intent.deployment_id AND attempt.generation = intent.generation AND attempt.operation_id = intent.operation_id
                                    AND output.output_contract = member -> 'ConfirmedExisting' ->> 'Contract' AND intent.output_contract = output.output_contract AND output.output_key = 'receipt'
                                    AND attempt.attempt_number = operation.attempt_number AND attempt.dispatched_at = operation.dispatched_at AND attempt.dispatched_at IS NOT NULL
                                    AND ((attempt.outcome = 'Succeeded' AND attempt.finished_at = operation.finalized_at AND member ->> 'Observation' IS NULL
                                        AND NOT EXISTS (SELECT 1 FROM durable_operation_observations observation WHERE observation.deployment_id = intent.deployment_id AND observation.generation = intent.generation AND observation.operation_id = intent.operation_id AND observation.confirmed)) OR
                                        (attempt.outcome = 'Uncertain' AND EXISTS (SELECT 1 FROM durable_operation_observations observation WHERE observation.deployment_id = intent.deployment_id AND observation.generation = intent.generation AND observation.operation_id = intent.operation_id AND observation.confirmed
                                            AND observation.id::text = member ->> 'Observation' AND observation.attempt_id = attempt.attempt_id AND observation.format_version = 1 AND observation.outcome = 'Confirmed'
                                            AND observation.receipt = output.payload AND observation.observed_at = operation.finalized_at AND attempt.finished_at <= observation.observed_at)))
                                    AND upper(encode(sha256(convert_to(intent.payload, 'UTF8')), 'hex')) = member -> 'ConfirmedExisting' ->> 'IntentHash'
                                    AND upper(encode(sha256(convert_to(output.payload, 'UTF8')), 'hex')) = member -> 'ConfirmedExisting' ->> 'ReceiptHash'
                                    AND physical.origin_generation::text = COALESCE(previous_member ->> 'OriginGeneration', owner.applied_generation::text) AND physical.origin_operation = previous_member ->> 'Operation'
                                    AND physical.origin_generation::text = member -> 'ConfirmedExisting' ->> 'PreviousGeneration' AND physical.origin_operation = member -> 'ConfirmedExisting' ->> 'PreviousOperation'
                                    AND (pending -> 'Handoff' ->> 'Submitted' IS NULL OR EXISTS (SELECT 1 FROM generation_stage_checkpoints submitted, LATERAL jsonb_array_elements(submitted.evidence_json::jsonb -> 'Members') submitted_member
                                        WHERE submitted.id::text = pending -> 'Handoff' ->> 'Submitted' AND submitted_member ->> 'Subject' = 'Workload/' || intent.component || '/' || intent.local_id
                                            AND submitted_member ->> 'Managed' = intent.managed_identity::text AND submitted_member ->> 'Operation' = intent.operation_id
                                            AND submitted_member ->> 'DispatchAttempt' = operation.current_attempt_id::text AND submitted_member ->> 'Confirmation' IS NOT DISTINCT FROM member ->> 'Observation'
                                            AND submitted_member ->> 'ReceiptContract' = output.output_contract AND submitted_member ->> 'ReceiptHash' = member -> 'ConfirmedExisting' ->> 'ReceiptHash'))
                                    AND physical.contract = output.output_contract AND physical.payload = output.payload AND physical.role = member -> 'ConfirmedExisting' ->> 'Role' AND physical.format::text = member -> 'ConfirmedExisting' ->> 'Format')) OR
                            (inherited IS NOT NULL AND (NOT ((pending -> 'Preparations') @> (inherited -> 'Preparations')) OR NOT ((transition -> 'ObsoletePublications') @> (previous -> 'ObsoletePublications')))) OR
                            NOT ((transition -> 'RetainedBindings') @> (previous -> 'RetainedBindings')) OR
                            EXISTS (SELECT 1 FROM deployment_executions WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation AND
                                (released_at IS NULL OR id::text IS DISTINCT FROM pending -> 'Handoff' ->> 'Execution' OR released_at IS DISTINCT FROM COALESCE((pending -> 'Handoff' ->> 'ReleasedAt')::timestamptz, successor.accepted_at))) OR
                            (pending -> 'Handoff' ->> 'Execution' IS NOT NULL AND NOT EXISTS (SELECT 1 FROM deployment_executions WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation))
                        THEN RAISE EXCEPTION 'Incomplete supersession current handoff evidence differs'; END IF;
                    ELSIF jsonb_typeof(inherited) = 'object' THEN
                        IF (inherited - ARRAY['Plan','Fingerprint','InitialMembers','Handoff']) IS DISTINCT FROM (pending - ARRAY['Plan','Fingerprint','InitialMembers','Handoff'])
                            OR (SELECT jsonb_agg((member - ARRAY['Delta','PrepareDocuments','ConfirmedExisting']) || jsonb_build_object('ConfirmedExisting', (member -> 'ConfirmedExisting') - 'DesiredDelta') ORDER BY member ->> 'Component', member ->> 'Workload') FROM jsonb_array_elements(previous -> 'Members') member)
                                IS DISTINCT FROM (SELECT jsonb_agg((member - ARRAY['Delta','PrepareDocuments','ConfirmedExisting']) || jsonb_build_object('ConfirmedExisting', (member -> 'ConfirmedExisting') - 'DesiredDelta') ORDER BY member ->> 'Component', member ->> 'Workload') FROM jsonb_array_elements(transition -> 'Members') member)
                            OR (SELECT jsonb_agg(member - ARRAY['DesiredDelta','Documents'] ORDER BY member ->> 'Component', member ->> 'Workload') FROM jsonb_array_elements(inherited -> 'InitialMembers') member)
                                IS DISTINCT FROM (SELECT jsonb_agg(member - ARRAY['DesiredDelta','Documents'] ORDER BY member ->> 'Component', member ->> 'Workload') FROM jsonb_array_elements(pending -> 'InitialMembers') member)
                            OR (previous - ARRAY['TargetGeneration','ReplacedDesiredGeneration','Members','SupersededIncomplete'])
                                IS DISTINCT FROM (transition - ARRAY['TargetGeneration','ReplacedDesiredGeneration','Members','SupersededIncomplete'])
                            OR NOT EXISTS (SELECT 1 FROM unused_workload_supersessions link WHERE link.deployment_id = NEW.deployment_id AND link.successor_generation = NEW.generation)
                            OR EXISTS (SELECT 1 FROM durable_action_intents WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation)
                            OR EXISTS (SELECT 1 FROM durable_create_operations WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation)
                            OR EXISTS (SELECT 1 FROM durable_create_operation_attempts WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation)
                            OR EXISTS (SELECT 1 FROM operation_outputs WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation)
                            OR EXISTS (SELECT 1 FROM durable_operation_observations WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation)
                            OR EXISTS (SELECT 1 FROM generation_observation_attempts WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation)
                            OR EXISTS (SELECT 1 FROM generation_observation_records WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation)
                            OR EXISTS (SELECT 1 FROM generation_stage_checkpoints WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation)
                            OR EXISTS (SELECT 1 FROM configuration_document_revisions WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation)
                            OR EXISTS (SELECT 1 FROM workload_configuration_recipients WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation)
                            OR EXISTS (SELECT 1 FROM runtime_configuration_permissions permission WHERE permission.origin_payload::jsonb ->> 'Deployment' = NEW.deployment_id::text
                                AND permission.origin_payload::jsonb ->> 'Generation' = NEW.generation::text)
                            OR EXISTS (SELECT 1 FROM runtime_publication_receipts receipt WHERE receipt.payload::jsonb -> 'Request' -> 'Origin' ->> 'Deployment' = NEW.deployment_id::text
                                AND receipt.payload::jsonb -> 'Request' -> 'Origin' ->> 'Generation' = NEW.generation::text)
                            OR EXISTS (SELECT 1 FROM managed_object_states WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation)
                            OR EXISTS (SELECT 1 FROM deployment_executions WHERE deployment_id = NEW.deployment_id AND generation = NEW.generation AND released_at IS NULL)
                        THEN RAISE EXCEPTION 'Incomplete supersession inherited origin or undispatched state differs'; END IF;
                    ELSE RAISE EXCEPTION 'Incomplete supersession origin is unsupported'; END IF;
                    RETURN NULL;
                END $$;
                CREATE CONSTRAINT TRIGGER verify_incomplete_supersession AFTER INSERT ON unused_workload_supersessions
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION verify_incomplete_supersession();

                CREATE FUNCTION verify_workload_intent_member() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM managed_workloads w WHERE w.id = NEW.managed_identity
                        AND w.deployment_id = NEW.deployment_id AND w.component = NEW.component AND w.workload = NEW.local_id) THEN
                        RAISE EXCEPTION 'Workload action is not bound to its exact managed member';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE CONSTRAINT TRIGGER verify_workload_intent_member AFTER INSERT ON durable_action_intents
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.subject_kind = 'Workload')
                    EXECUTE FUNCTION verify_workload_intent_member();
                CREATE FUNCTION verify_applied_member_insert() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE desired bigint; applied bigint;
                BEGIN
                    SELECT desired_generation, applied_generation INTO desired, applied FROM application_deployments
                        WHERE id = NEW.deployment_id FOR UPDATE;
                    IF NOT FOUND OR desired <> NEW.generation OR applied >= NEW.generation OR EXISTS (
                        SELECT 1 FROM generation_stage_checkpoints c WHERE c.deployment_id = NEW.deployment_id
                            AND c.generation = NEW.generation AND c.stage = NEW.stage) THEN
                        RAISE EXCEPTION 'Applied membership is closed or no longer current';
                    END IF;
                    IF NOT EXISTS (
                        SELECT 1 FROM durable_action_intents i
                        JOIN durable_create_operations o USING (deployment_id, generation, operation_id)
                        JOIN durable_create_operation_attempts a ON a.attempt_id = o.current_attempt_id
                            AND a.deployment_id = o.deployment_id AND a.generation = o.generation AND a.operation_id = o.operation_id
                        JOIN operation_outputs r ON r.deployment_id = i.deployment_id AND r.generation = i.generation
                            AND r.operation_id = i.operation_id AND r.output_contract = i.output_contract AND r.output_key = 'receipt'
                        LEFT JOIN durable_operation_observations c ON c.id = NEW.confirmation_id
                        WHERE i.deployment_id = NEW.deployment_id AND i.generation = NEW.fact_generation
                            AND i.operation_id = NEW.operation_id AND i.managed_identity = NEW.managed_workload_id
                            AND i.subject_kind = 'Workload' AND i.output_contract = NEW.output_contract
                            AND o.state = 'Succeeded' AND a.attempt_id = NEW.attempt_id AND a.attempt_number = o.attempt_number
                            AND a.dispatched_at IS NOT NULL AND a.finished_at IS NOT NULL AND a.dispatched_at = o.dispatched_at
                            AND ((a.outcome = 'Succeeded' AND NEW.confirmation_id IS NULL AND a.finished_at = o.finalized_at)
                                OR (a.outcome = 'Uncertain' AND c.confirmed AND c.outcome = 'Confirmed'
                                    AND c.deployment_id = i.deployment_id AND c.generation = i.generation
                                    AND c.operation_id = i.operation_id AND c.attempt_id = a.attempt_id
                                    AND c.receipt = r.payload AND c.observed_at = o.finalized_at AND a.finished_at <= c.observed_at))) THEN
                        RAISE EXCEPTION 'Applied member does not reference exact terminal evidence';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER verify_applied_member_insert BEFORE INSERT ON applied_member_facts
                    FOR EACH ROW EXECUTE FUNCTION verify_applied_member_insert();

                CREATE FUNCTION verify_applied_member_completion() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE desired bigint;
                BEGIN
                    SELECT desired_generation INTO desired FROM application_deployments
                        WHERE id = NEW.deployment_id FOR UPDATE;
                    IF NOT FOUND OR desired <> NEW.generation OR NEW.applied_member_count IS DISTINCT FROM (
                        SELECT count(*)::integer FROM applied_member_facts f WHERE f.deployment_id = NEW.deployment_id AND f.generation = NEW.generation) THEN
                        RAISE EXCEPTION 'Incomplete or superseded Applied member roster';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER verify_applied_member_completion BEFORE INSERT ON generation_stage_checkpoints
                    FOR EACH ROW WHEN (NEW.stage = 'RetirementCompleted') EXECUTE FUNCTION verify_applied_member_completion();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("The current deployment state cannot be downgraded to historical reconstruction.");
        }
    }
}
