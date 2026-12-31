using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class WithdrawInstalledWorkloads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_applied_member_facts_managed_workloads_deployment_id_manage~",
                table: "applied_member_facts");

            migrationBuilder.DropForeignKey(
                name: "FK_runtime_publication_receipts_runtime_identity_bindings_bind~",
                table: "runtime_publication_receipts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_maintenance_request",
                table: "workload_maintenance_requests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_generation_stage_applied_count",
                table: "generation_stage_checkpoints");

            migrationBuilder.AddColumn<string>(
                name: "member_fingerprint",
                table: "workload_maintenance_requests",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.Sql("""
                -- The accepted request survives disposal of active maintenance state.
                UPDATE workload_maintenance_requests r SET member_fingerprint = (
                    SELECT upper(encode(sha256(convert_to(string_agg(replace(m.managed_workload_id::text, '-', ''),
                        ',' ORDER BY m.managed_workload_id), 'UTF8')), 'hex'))
                    FROM workload_maintenance_members m WHERE m.request_id = r.id AND m.deployment_id = r.deployment_id
                    HAVING count(*) BETWEEN 1 AND 128);
                ALTER TABLE workload_maintenance_requests ALTER COLUMN member_fingerprint SET NOT NULL;
                CREATE TRIGGER immutable_maintenance_request BEFORE UPDATE OR DELETE ON workload_maintenance_requests
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();

                -- Permanent evidence must reference live membership at insertion, not forever.
                CREATE FUNCTION verify_current_workload_origin() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_TABLE_NAME = 'applied_member_facts' THEN
                        PERFORM 1 FROM managed_workloads WHERE id = NEW.managed_workload_id
                            AND deployment_id = NEW.deployment_id FOR KEY SHARE;
                    ELSE
                        PERFORM 1 FROM runtime_identity_bindings WHERE id = NEW.binding_id FOR KEY SHARE;
                    END IF;
                    IF NOT FOUND THEN RAISE EXCEPTION 'Missing current Workload origin'; END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER verify_current_workload_origin BEFORE INSERT ON applied_member_facts
                    FOR EACH ROW EXECUTE FUNCTION verify_current_workload_origin();
                CREATE TRIGGER verify_current_workload_origin BEFORE INSERT ON runtime_publication_receipts
                    FOR EACH ROW EXECUTE FUNCTION verify_current_workload_origin();

                CREATE FUNCTION require_workload_withdrawal() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE target uuid; owner_id uuid; prior bigint; desired bigint; approved jsonb; submitted jsonb;
                BEGIN
                    IF TG_TABLE_NAME = 'managed_workloads' THEN
                        target := OLD.id;
                    ELSIF TG_TABLE_NAME = 'runtime_configuration_permissions' THEN
                        IF OLD.status <> 'Revoked' THEN RAISE EXCEPTION 'Active configuration permission'; END IF;
                        SELECT managed_workload_id INTO target FROM runtime_identity_bindings
                            WHERE id = OLD.binding_id AND status = 'Revoked' FOR UPDATE;
                    ELSE
                        target := OLD.managed_workload_id;
                        IF TG_TABLE_NAME = 'runtime_identity_bindings' THEN
                            IF OLD.status <> 'Revoked' THEN RAISE EXCEPTION 'Active runtime identity'; END IF;
                        ELSIF TG_TABLE_NAME = 'workload_maintenance_members' THEN
                            IF OLD.state NOT IN ('Completed', 'Refused') THEN RAISE EXCEPTION 'Pending maintenance'; END IF;
                        END IF;
                    END IF;

                    SELECT d.id, d.applied_generation, d.desired_generation, removal, s.evidence_json::jsonb
                    INTO owner_id, prior, desired, approved, submitted
                    FROM managed_workloads w JOIN application_deployments d ON d.id = w.deployment_id
                    JOIN application_deployment_generations g ON g.deployment_id = d.id AND g.generation = d.desired_generation
                    JOIN generation_stage_checkpoints s ON s.deployment_id = g.deployment_id AND s.generation = g.generation
                        AND s.stage = 'WorkloadsSubmitted' AND s.input_fingerprint = g.fingerprint
                    JOIN generation_stage_checkpoints ready ON ready.deployment_id = g.deployment_id AND ready.generation = g.generation
                        AND ready.stage = 'RolloutReady' AND ready.input_fingerprint = g.fingerprint
                    CROSS JOIN LATERAL jsonb_array_elements(g.graph_json::jsonb #> '{WorkloadUpdate,Release,Removed}') removal
                    WHERE w.id = target AND g.internal_effects AND g.generation = d.applied_generation + 1
                        AND removal ->> 'ManagedIdentity' = target::text AND removal ->> 'Component' = w.component
                        AND removal ->> 'Workload' = w.workload AND removal ->> 'Provider' = w.provider_id::text
                        AND EXISTS (SELECT 1 FROM applied_member_facts f WHERE f.deployment_id = d.id
                            AND f.generation = d.applied_generation AND f.managed_workload_id = target
                            AND f.role = 'primary-action' AND NOT f.retired)
                    FOR UPDATE OF d;
                    IF NOT FOUND THEN RAISE EXCEPTION 'No current Workload withdrawal'; END IF;

                    -- Each live role needs its own confirmed deletion. Child-only deletes
                    -- must also remove the parent in this transaction (checked below).
                    IF TG_TABLE_NAME = 'managed_workloads' AND (
                        NOT EXISTS (SELECT 1 FROM applied_member_facts f WHERE f.deployment_id = owner_id
                            AND f.generation = prior AND f.managed_workload_id = target AND f.role <> 'primary-action' AND NOT f.retired)
                        OR EXISTS (
                        SELECT 1 FROM applied_member_facts f WHERE f.deployment_id = owner_id AND f.generation = prior
                        AND f.managed_workload_id = target AND f.role <> 'primary-action' AND NOT f.retired
                        AND NOT EXISTS (
                            SELECT 1 FROM durable_action_intents i
                            JOIN durable_create_operations o USING (deployment_id, generation, operation_id)
                            JOIN durable_create_operation_attempts a ON a.attempt_id = o.current_attempt_id
                                AND a.deployment_id = o.deployment_id AND a.generation = o.generation AND a.operation_id = o.operation_id
                            JOIN operation_outputs r ON r.deployment_id = i.deployment_id AND r.generation = i.generation
                                AND r.operation_id = i.operation_id AND r.output_contract = i.output_contract AND r.output_key = 'receipt'
                            CROSS JOIN LATERAL jsonb_array_elements(submitted -> 'Deletions') proof
                            LEFT JOIN durable_operation_observations c ON c.id::text = proof ->> 'Confirmation'
                            WHERE i.deployment_id = owner_id AND i.generation = desired AND i.managed_identity = target
                                AND i.subject_kind = 'Workload' AND i.action_member = 'retire:' || replace(f.attempt_id::text, '-', '')
                                AND i.component = approved ->> 'Component' AND i.local_id = approved ->> 'Workload'
                                AND i.provider_id::text = approved ->> 'Provider' AND i.configuration_revision::text = approved ->> 'Configuration'
                                AND i.placement_id::text = approved ->> 'PlacementId'
                                AND proof ->> 'Managed' = target::text AND proof ->> 'Operation' = i.operation_id
                                AND proof ->> 'DispatchAttempt' = a.attempt_id::text AND proof ->> 'ReceiptContract' = i.output_contract
                                AND proof ->> 'ReceiptHash' = upper(encode(sha256(convert_to(r.payload, 'UTF8')), 'hex'))
                                AND o.state = 'Succeeded' AND a.attempt_number = 1 AND o.attempt_number = 1
                                AND a.dispatched_at = o.dispatched_at AND a.finished_at IS NOT NULL
                                AND ((a.outcome = 'Succeeded' AND proof ->> 'Confirmation' IS NULL AND a.finished_at = o.finalized_at)
                                    OR (a.outcome = 'Uncertain' AND c.confirmed AND c.outcome = 'Confirmed'
                                        AND c.deployment_id = i.deployment_id AND c.generation = i.generation AND c.operation_id = i.operation_id
                                        AND c.attempt_id = a.attempt_id AND c.receipt = r.payload
                                        AND c.observed_at = o.finalized_at AND a.finished_at <= c.observed_at))))) THEN
                        RAISE EXCEPTION 'Incomplete Workload withdrawal evidence';
                    END IF;
                    RETURN OLD;
                END $$;

                CREATE FUNCTION verify_workload_withdrawal() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_TABLE_NAME = 'application_deployments' THEN
                        -- Even an entirely skipped removal must block the owner CAS.
                        IF EXISTS (
                            SELECT 1 FROM application_deployment_generations g
                            CROSS JOIN LATERAL jsonb_array_elements(g.graph_json::jsonb #> '{WorkloadUpdate,Release,Removed}') removal
                            JOIN managed_workloads w ON w.deployment_id = NEW.id AND (
                                w.id::text = removal ->> 'ManagedIdentity' OR
                                (w.component = removal ->> 'Component' AND w.workload = removal ->> 'Workload'))
                            WHERE g.deployment_id = NEW.id AND g.generation = NEW.applied_generation) THEN
                            RAISE EXCEPTION 'Workload withdrawal still has active membership';
                        END IF;
                    ELSIF TG_TABLE_NAME = 'managed_workloads' THEN
                        IF EXISTS (SELECT 1 FROM managed_workloads WHERE id = OLD.id) OR NOT EXISTS (
                            SELECT 1 FROM application_deployments d
                            JOIN application_deployment_generations g ON g.deployment_id = d.id AND g.generation = d.applied_generation
                            JOIN generation_stage_checkpoints c ON c.deployment_id = d.id AND c.generation = g.generation
                                AND c.input_fingerprint = g.fingerprint AND c.stage = 'RetirementCompleted'
                            CROSS JOIN LATERAL jsonb_array_elements(g.graph_json::jsonb #> '{WorkloadUpdate,Release,Removed}') removal
                            WHERE d.id = OLD.deployment_id AND d.applied_generation = d.desired_generation
                                AND removal ->> 'ManagedIdentity' = OLD.id::text) THEN
                            RAISE EXCEPTION 'Workload withdrawal was not applied';
                        END IF;
                    ELSIF TG_TABLE_NAME = 'runtime_configuration_permissions' THEN
                        IF EXISTS (SELECT 1 FROM runtime_identity_bindings WHERE id = OLD.binding_id) THEN
                            RAISE EXCEPTION 'Partial Workload binding withdrawal';
                        END IF;
                    ELSE
                        IF EXISTS (SELECT 1 FROM managed_workloads WHERE id = OLD.managed_workload_id) THEN
                            RAISE EXCEPTION 'Partial Workload withdrawal';
                        END IF;
                    END IF;
                    RETURN OLD;
                END $$;

                CREATE CONSTRAINT TRIGGER verify_workload_withdrawal AFTER UPDATE OF applied_generation ON application_deployments
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (OLD.applied_generation IS DISTINCT FROM NEW.applied_generation)
                    EXECUTE FUNCTION verify_workload_withdrawal();

                CREATE FUNCTION verify_empty_workload_completion() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM managed_workloads WHERE deployment_id = NEW.deployment_id) OR NOT EXISTS (
                        SELECT 1 FROM application_deployments d JOIN application_deployment_generations g ON g.deployment_id = d.id
                        WHERE d.id = NEW.deployment_id AND g.generation = NEW.generation AND g.generation = d.applied_generation + 1
                            AND d.desired_generation = g.generation AND g.internal_effects AND g.fingerprint = NEW.input_fingerprint
                            AND g.graph_json::jsonb #> '{WorkloadUpdate,Members}' = '[]'::jsonb
                            AND g.graph_json::jsonb #> '{WorkloadUpdate,Release,Added}' = '[]'::jsonb
                            AND jsonb_array_length(g.graph_json::jsonb #> '{WorkloadUpdate,Release,Removed}') > 0
                            AND EXISTS (SELECT 1 FROM applied_member_facts f WHERE f.deployment_id = d.id
                                AND f.generation = d.applied_generation AND f.role = 'primary-action')) THEN
                        RAISE EXCEPTION 'Empty Workload roster lacks complete withdrawal';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER verify_empty_workload_completion BEFORE INSERT ON generation_stage_checkpoints
                    FOR EACH ROW WHEN (NEW.applied_member_count = 0) EXECUTE FUNCTION verify_empty_workload_completion();

                DROP TRIGGER immutable_managed_workloads ON managed_workloads;
                CREATE TRIGGER immutable_managed_workloads BEFORE UPDATE ON managed_workloads
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                DROP TRIGGER immutable_owned_objects ON owned_objects;
                CREATE TRIGGER immutable_owned_objects BEFORE UPDATE ON owned_objects
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                DROP TRIGGER immutable_runtime_permission_identity ON runtime_configuration_permissions;
                CREATE TRIGGER immutable_runtime_permission_identity BEFORE UPDATE ON runtime_configuration_permissions
                    FOR EACH ROW EXECUTE FUNCTION reject_runtime_permission_identity_mutation();
                CREATE TRIGGER require_workload_withdrawal BEFORE DELETE ON managed_workloads
                    FOR EACH ROW EXECUTE FUNCTION require_workload_withdrawal();
                CREATE CONSTRAINT TRIGGER verify_workload_withdrawal AFTER DELETE ON managed_workloads
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION verify_workload_withdrawal();
                CREATE TRIGGER require_workload_withdrawal BEFORE DELETE ON owned_objects
                    FOR EACH ROW EXECUTE FUNCTION require_workload_withdrawal();
                CREATE CONSTRAINT TRIGGER verify_workload_withdrawal AFTER DELETE ON owned_objects
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION verify_workload_withdrawal();
                CREATE TRIGGER require_workload_withdrawal BEFORE DELETE ON managed_object_states
                    FOR EACH ROW EXECUTE FUNCTION require_workload_withdrawal();
                CREATE CONSTRAINT TRIGGER verify_workload_withdrawal AFTER DELETE ON managed_object_states
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION verify_workload_withdrawal();
                CREATE TRIGGER require_workload_withdrawal BEFORE DELETE ON runtime_identity_bindings
                    FOR EACH ROW EXECUTE FUNCTION require_workload_withdrawal();
                CREATE CONSTRAINT TRIGGER verify_workload_withdrawal AFTER DELETE ON runtime_identity_bindings
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION verify_workload_withdrawal();
                CREATE TRIGGER require_workload_withdrawal BEFORE DELETE ON runtime_configuration_permissions
                    FOR EACH ROW EXECUTE FUNCTION require_workload_withdrawal();
                CREATE CONSTRAINT TRIGGER verify_workload_withdrawal AFTER DELETE ON runtime_configuration_permissions
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION verify_workload_withdrawal();
                CREATE TRIGGER require_workload_withdrawal BEFORE DELETE ON workload_maintenance_members
                    FOR EACH ROW EXECUTE FUNCTION require_workload_withdrawal();
                CREATE CONSTRAINT TRIGGER verify_workload_withdrawal AFTER DELETE ON workload_maintenance_members
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION verify_workload_withdrawal();
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_maintenance_request",
                table: "workload_maintenance_requests",
                sql: "member_fingerprint ~ '^[A-F0-9]{64}$' AND kind IN ('Stop', 'Start', 'Restart', 'Scale') AND ((kind = 'Scale' AND target_replicas IS NOT NULL AND target_replicas BETWEEN 0 AND 10000) OR (kind <> 'Scale' AND target_replicas IS NULL)) AND generation > 0 AND (expected_generation IS NULL OR expected_generation > 0) AND (expected_stop_reference IS NULL OR kind = 'Start')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_generation_stage_applied_count",
                table: "generation_stage_checkpoints",
                sql: "(stage = 'RetirementCompleted' AND applied_member_count IS NOT NULL AND applied_member_count BETWEEN 0 AND 1536) OR (stage <> 'RetirementCompleted' AND applied_member_count IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER require_workload_withdrawal ON managed_workloads;
                DROP TRIGGER verify_workload_withdrawal ON managed_workloads;
                DROP TRIGGER require_workload_withdrawal ON owned_objects;
                DROP TRIGGER verify_workload_withdrawal ON owned_objects;
                DROP TRIGGER require_workload_withdrawal ON managed_object_states;
                DROP TRIGGER verify_workload_withdrawal ON managed_object_states;
                DROP TRIGGER require_workload_withdrawal ON runtime_identity_bindings;
                DROP TRIGGER verify_workload_withdrawal ON runtime_identity_bindings;
                DROP TRIGGER require_workload_withdrawal ON runtime_configuration_permissions;
                DROP TRIGGER verify_workload_withdrawal ON runtime_configuration_permissions;
                DROP TRIGGER require_workload_withdrawal ON workload_maintenance_members;
                DROP TRIGGER verify_workload_withdrawal ON workload_maintenance_members;
                DROP TRIGGER verify_workload_withdrawal ON application_deployments;
                DROP FUNCTION verify_workload_withdrawal();
                DROP FUNCTION require_workload_withdrawal();
                DROP TRIGGER verify_empty_workload_completion ON generation_stage_checkpoints;
                DROP FUNCTION verify_empty_workload_completion();
                DROP TRIGGER verify_current_workload_origin ON applied_member_facts;
                DROP TRIGGER verify_current_workload_origin ON runtime_publication_receipts;
                DROP FUNCTION verify_current_workload_origin();
                DROP TRIGGER immutable_maintenance_request ON workload_maintenance_requests;
                DROP TRIGGER immutable_managed_workloads ON managed_workloads;
                CREATE TRIGGER immutable_managed_workloads BEFORE UPDATE OR DELETE ON managed_workloads
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                DROP TRIGGER immutable_owned_objects ON owned_objects;
                CREATE TRIGGER immutable_owned_objects BEFORE UPDATE OR DELETE ON owned_objects
                    FOR EACH ROW EXECUTE FUNCTION reject_applied_fact_mutation();
                DROP TRIGGER immutable_runtime_permission_identity ON runtime_configuration_permissions;
                CREATE TRIGGER immutable_runtime_permission_identity BEFORE UPDATE OR DELETE ON runtime_configuration_permissions
                    FOR EACH ROW EXECUTE FUNCTION reject_runtime_permission_identity_mutation();
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_maintenance_request",
                table: "workload_maintenance_requests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_generation_stage_applied_count",
                table: "generation_stage_checkpoints");

            migrationBuilder.DropColumn(
                name: "member_fingerprint",
                table: "workload_maintenance_requests");

            migrationBuilder.AddCheckConstraint(
                name: "CK_maintenance_request",
                table: "workload_maintenance_requests",
                sql: "kind IN ('Stop', 'Start', 'Restart', 'Scale') AND ((kind = 'Scale' AND target_replicas IS NOT NULL AND target_replicas BETWEEN 0 AND 10000) OR (kind <> 'Scale' AND target_replicas IS NULL)) AND generation > 0 AND (expected_generation IS NULL OR expected_generation > 0) AND (expected_stop_reference IS NULL OR kind = 'Start')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_generation_stage_applied_count",
                table: "generation_stage_checkpoints",
                sql: "(stage = 'RetirementCompleted' AND applied_member_count IS NOT NULL AND applied_member_count BETWEEN 1 AND 1536) OR (stage <> 'RetirementCompleted' AND applied_member_count IS NULL)");

            migrationBuilder.AddForeignKey(
                name: "FK_applied_member_facts_managed_workloads_deployment_id_manage~",
                table: "applied_member_facts",
                columns: new[] { "deployment_id", "managed_workload_id" },
                principalTable: "managed_workloads",
                principalColumns: new[] { "deployment_id", "id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_runtime_publication_receipts_runtime_identity_bindings_bind~",
                table: "runtime_publication_receipts",
                column: "binding_id",
                principalTable: "runtime_identity_bindings",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
