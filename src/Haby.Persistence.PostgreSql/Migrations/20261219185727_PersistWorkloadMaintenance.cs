using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class PersistWorkloadMaintenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "workload_maintenance_requests",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    generation = table.Column<long>(type: "bigint", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    component = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    workload = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    expected_stop_reference = table.Column<Guid>(type: "uuid", nullable: true),
                    expected_generation = table.Column<long>(type: "bigint", nullable: true),
                    target_replicas = table.Column<int>(type: "integer", nullable: true),
                    actor = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    accepted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workload_maintenance_requests", x => x.id);
                    table.CheckConstraint("CK_maintenance_request", "kind IN ('Stop', 'Start', 'Restart', 'Scale') AND ((kind = 'Scale' AND target_replicas IS NOT NULL AND target_replicas BETWEEN 0 AND 10000) OR (kind <> 'Scale' AND target_replicas IS NULL)) AND generation > 0 AND (expected_generation IS NULL OR expected_generation > 0) AND (expected_stop_reference IS NULL OR kind = 'Start')");
                    table.ForeignKey(
                        name: "FK_workload_maintenance_requests_application_deployment_genera~",
                        columns: x => new { x.deployment_id, x.generation },
                        principalTable: "application_deployment_generations",
                        principalColumns: new[] { "deployment_id", "generation" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "workload_maintenance_members",
                columns: table => new
                {
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    managed_workload_id = table.Column<Guid>(type: "uuid", nullable: false),
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    origin_generation = table.Column<long>(type: "bigint", nullable: false),
                    origin_operation = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    code = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    stop_reference = table.Column<Guid>(type: "uuid", nullable: true),
                    saved_replicas = table.Column<int>(type: "integer", nullable: true),
                    uid = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    active_hold = table.Column<bool>(type: "boolean", nullable: false),
                    current_replica_baseline = table.Column<bool>(type: "boolean", nullable: false),
                    released_by = table.Column<Guid>(type: "uuid", nullable: true),
                    effect = table.Column<string>(type: "text", nullable: true),
                    observation = table.Column<string>(type: "text", nullable: true),
                    dispatched_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workload_maintenance_members", x => new { x.request_id, x.managed_workload_id });
                    table.CheckConstraint("CK_maintenance_member", "state IN ('Accepted', 'Prepared', 'Dispatched', 'Completed', 'Refused') AND origin_generation > 0 AND (saved_replicas IS NULL OR saved_replicas BETWEEN 0 AND 10000) AND ((stop_reference IS NULL AND saved_replicas IS NULL) OR (stop_reference IS NOT NULL AND saved_replicas IS NOT NULL AND uid IS NOT NULL)) AND (NOT active_hold OR (stop_reference IS NOT NULL AND released_by IS NULL)) AND (NOT current_replica_baseline OR (state = 'Completed' AND uid IS NOT NULL AND observation IS NOT NULL)) AND (effect IS NULL OR octet_length(effect) BETWEEN 1 AND 16384) AND (observation IS NULL OR octet_length(observation) BETWEEN 1 AND 16777216) AND (state NOT IN ('Prepared', 'Dispatched') OR effect IS NOT NULL) AND (state <> 'Dispatched' OR dispatched_at IS NOT NULL) AND ((state IN ('Completed', 'Refused')) = (completed_at IS NOT NULL))");
                    table.ForeignKey(
                        name: "FK_workload_maintenance_members_durable_action_intents_deploym~",
                        columns: x => new { x.deployment_id, x.origin_generation, x.origin_operation },
                        principalTable: "durable_action_intents",
                        principalColumns: new[] { "deployment_id", "generation", "operation_id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_workload_maintenance_members_managed_workloads_managed_work~",
                        column: x => x.managed_workload_id,
                        principalTable: "managed_workloads",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_workload_maintenance_members_workload_maintenance_requests_~",
                        column: x => x.released_by,
                        principalTable: "workload_maintenance_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_workload_maintenance_members_workload_maintenance_requests~1",
                        column: x => x.request_id,
                        principalTable: "workload_maintenance_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_active_hold",
                table: "workload_maintenance_members",
                column: "managed_workload_id",
                unique: true,
                filter: "active_hold");

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_replica_baseline",
                table: "workload_maintenance_members",
                column: "managed_workload_id",
                unique: true,
                filter: "current_replica_baseline");

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_pending_member",
                table: "workload_maintenance_members",
                column: "managed_workload_id",
                unique: true,
                filter: "state IN ('Accepted', 'Prepared', 'Dispatched')");

            migrationBuilder.CreateIndex(
                name: "IX_workload_maintenance_members_deployment_id_origin_generatio~",
                table: "workload_maintenance_members",
                columns: new[] { "deployment_id", "origin_generation", "origin_operation" });

            migrationBuilder.CreateIndex(
                name: "IX_workload_maintenance_members_deployment_id_state",
                table: "workload_maintenance_members",
                columns: new[] { "deployment_id", "state" });

            migrationBuilder.CreateIndex(
                name: "IX_workload_maintenance_members_released_by",
                table: "workload_maintenance_members",
                column: "released_by");

            migrationBuilder.CreateIndex(
                name: "IX_workload_maintenance_requests_deployment_id_generation",
                table: "workload_maintenance_requests",
                columns: new[] { "deployment_id", "generation" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "workload_maintenance_members");

            migrationBuilder.DropTable(
                name: "workload_maintenance_requests");
        }
    }
}
