using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class UnifyProvisionRecoveryDecisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "provision_recovery_decisions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    generation = table.Column<long>(type: "bigint", nullable: false),
                    operation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    attempt_id = table.Column<Guid>(type: "uuid", nullable: false),
                    attempt_number = table.Column<long>(type: "bigint", nullable: false),
                    attempt_outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "Uncertain"),
                    reason = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    note = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    technical_actor = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    acknowledged = table.Column<bool>(type: "boolean", nullable: false),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    operation_state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "Succeeded"),
                    applied_generation = table.Column<long>(type: "bigint", nullable: true),
                    observation_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    target = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    output_fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provision_recovery_decisions", x => x.id);
                    table.CheckConstraint("CK_provision_recovery_acknowledged", "reason NOT IN ('OperatorAcceptedExistingDatabase', 'OperatorAccepted') OR (acknowledged AND length(btrim(note)) > 0)");
                    table.CheckConstraint("CK_provision_recovery_actor", "length(btrim(technical_actor)) > 0 AND length(technical_actor) <= 256");
                    table.CheckConstraint("CK_provision_recovery_committed_state", "(reason = 'RetryAuthorized' AND operation_state = 'Pending' AND applied_generation IS NULL AND output_fingerprint IS NULL) OR (reason <> 'RetryAuthorized' AND operation_state = 'Succeeded' AND (applied_generation IS NULL OR applied_generation = generation))");
                    table.CheckConstraint("CK_provision_recovery_observation", "(reason = 'OperatorAcceptedExistingDatabase' AND observation_id IS NULL AND target IS NULL AND output_fingerprint IS NULL) OR (observation_id IS NOT NULL AND length(observation_id) = 64 AND target IS NOT NULL AND length(btrim(target)) > 0)");
                    table.CheckConstraint("CK_provision_recovery_reason", "reason IN ('OperatorAcceptedExistingDatabase', 'OperatorAccepted', 'ProviderConfirmed', 'RetryAuthorized')");
                    table.CheckConstraint("CK_provision_recovery_uncertain_attempt", "attempt_outcome = 'Uncertain'");
                    table.ForeignKey(
                        name: "FK_provision_recovery_decisions_durable_create_operation_attem~",
                        column: x => x.attempt_id,
                        principalTable: "durable_create_operation_attempts",
                        principalColumn: "attempt_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_provision_recovery_decisions_durable_create_operations_depl~",
                        columns: x => new { x.deployment_id, x.generation, x.operation_id },
                        principalTable: "durable_create_operations",
                        principalColumns: new[] { "deployment_id", "generation", "operation_id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_provision_recovery_decisions_attempt_id",
                table: "provision_recovery_decisions",
                column: "attempt_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_provision_recovery_decisions_deployment_id_generation_opera~",
                table: "provision_recovery_decisions",
                columns: new[] { "deployment_id", "generation", "operation_id" });

            migrationBuilder.Sql("""
                INSERT INTO provision_recovery_decisions
                  (id, deployment_id, generation, operation_id, attempt_id, attempt_number,
                   attempt_outcome, reason, note, technical_actor, acknowledged, decided_at,
                   operation_state, applied_generation)
                SELECT id, deployment_id, generation, operation_id, attempt_id, attempt_number,
                   attempt_outcome, reason, note, technical_actor, acknowledged, decided_at,
                   operation_state, applied_generation FROM postgresql_database_recovery_decisions;
                CREATE TRIGGER provision_recovery_decisions_before_mutation
                  BEFORE UPDATE OR DELETE ON provision_recovery_decisions
                  FOR EACH ROW EXECUTE FUNCTION guard_postgresql_recovery_decision_mutation();
                """);
            migrationBuilder.DropTable(name: "postgresql_database_recovery_decisions");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                  IF EXISTS (SELECT 1 FROM provision_recovery_decisions WHERE
                      reason <> 'OperatorAcceptedExistingDatabase' OR observation_id IS NOT NULL) THEN
                    RAISE EXCEPTION 'Cannot remove current Provision recovery decisions.';
                  END IF;
                END $$;
                """);

            migrationBuilder.CreateTable(
                name: "postgresql_database_recovery_decisions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    acknowledged = table.Column<bool>(type: "boolean", nullable: false),
                    applied_generation = table.Column<long>(type: "bigint", nullable: true),
                    attempt_id = table.Column<Guid>(type: "uuid", nullable: false),
                    attempt_number = table.Column<long>(type: "bigint", nullable: false),
                    attempt_outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "Uncertain"),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    generation = table.Column<long>(type: "bigint", nullable: false),
                    note = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    operation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    operation_state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "Succeeded"),
                    reason = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    technical_actor = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_postgresql_database_recovery_decisions", x => x.id);
                    table.CheckConstraint("CK_postgresql_recovery_acknowledged", "acknowledged = true");
                    table.CheckConstraint("CK_postgresql_recovery_actor", "length(btrim(technical_actor)) > 0 AND length(technical_actor) <= 256");
                    table.CheckConstraint("CK_postgresql_recovery_committed_state", "operation_state = 'Succeeded' AND (applied_generation IS NULL OR applied_generation = generation)");
                    table.CheckConstraint("CK_postgresql_recovery_note", "length(btrim(note)) > 0 AND length(note) <= 512");
                    table.CheckConstraint("CK_postgresql_recovery_reason", "reason = 'OperatorAcceptedExistingDatabase'");
                    table.CheckConstraint("CK_postgresql_recovery_uncertain_attempt", "attempt_outcome = 'Uncertain'");
                    table.ForeignKey(
                        name: "FK_postgresql_database_recovery_decisions_durable_create_opera~",
                        column: x => x.attempt_id,
                        principalTable: "durable_create_operation_attempts",
                        principalColumn: "attempt_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_postgresql_database_recovery_decisions_durable_create_oper~1",
                        columns: x => new { x.deployment_id, x.generation, x.operation_id },
                        principalTable: "durable_create_operations",
                        principalColumns: new[] { "deployment_id", "generation", "operation_id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_postgresql_database_recovery_decisions_attempt_id",
                table: "postgresql_database_recovery_decisions",
                column: "attempt_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_postgresql_database_recovery_decisions_deployment_id_genera~",
                table: "postgresql_database_recovery_decisions",
                columns: new[] { "deployment_id", "generation", "operation_id" },
                unique: true);

            migrationBuilder.Sql("""
                INSERT INTO postgresql_database_recovery_decisions
                  (id, deployment_id, generation, operation_id, attempt_id, attempt_number,
                   attempt_outcome, reason, note, technical_actor, acknowledged, decided_at,
                   operation_state, applied_generation)
                SELECT id, deployment_id, generation, operation_id, attempt_id, attempt_number,
                   attempt_outcome, reason, note, technical_actor, acknowledged, decided_at,
                   operation_state, applied_generation FROM provision_recovery_decisions;
                CREATE TRIGGER postgresql_recovery_decisions_before_mutation
                  BEFORE UPDATE OR DELETE ON postgresql_database_recovery_decisions
                  FOR EACH ROW EXECUTE FUNCTION guard_postgresql_recovery_decision_mutation();
                """);
            migrationBuilder.DropTable(name: "provision_recovery_decisions");
        }
    }
}
