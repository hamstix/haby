using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class RetireStandalonePlanningStorage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE deployment_change_sets, deployment_plan_closures, operator_resource_import_requests,
                    resource_import_supersessions, deployment_plans, deployment_plan_commits,
                    application_deployment_generations, protected_application_credentials IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM deployment_change_sets)
                        OR EXISTS (SELECT 1 FROM deployment_plan_closures)
                        OR EXISTS (SELECT 1 FROM operator_resource_import_requests)
                        OR EXISTS (SELECT 1 FROM resource_import_supersessions)
                        OR EXISTS (SELECT 1 FROM deployment_plans WHERE change_set_id IS NOT NULL)
                        OR EXISTS (SELECT 1 FROM deployment_plan_commits WHERE change_set_id IS NOT NULL)
                        OR EXISTS (SELECT 1 FROM application_deployment_generations WHERE change_set_id IS NOT NULL)
                        OR EXISTS (SELECT 1 FROM protected_application_credentials WHERE candidate_plan_id IS NULL) THEN
                        RAISE EXCEPTION 'Superseded planning history requires an explicitly initialized fresh catalog; external resources remain unchanged.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_application_deployment_generations_deployment_change_sets_c~",
                table: "application_deployment_generations");

            migrationBuilder.DropForeignKey(
                name: "FK_deployment_plan_commits_deployment_change_sets_change_set_id",
                table: "deployment_plan_commits");

            migrationBuilder.DropForeignKey(
                name: "FK_deployment_plans_deployment_change_sets_change_set_id",
                table: "deployment_plans");

            migrationBuilder.DropTable(
                name: "deployment_plan_closures");

            migrationBuilder.DropTable(
                name: "resource_import_supersessions");

            migrationBuilder.DropTable(
                name: "operator_resource_import_requests");

            migrationBuilder.DropTable(
                name: "deployment_change_sets");

            migrationBuilder.DropIndex(
                name: "IX_deployment_plans_change_set_id",
                table: "deployment_plans");

            migrationBuilder.DropCheckConstraint(
                name: "CK_deployment_plans_proposal_source",
                table: "deployment_plans");

            migrationBuilder.DropIndex(
                name: "IX_application_deployment_generations_change_set_id",
                table: "application_deployment_generations");

            migrationBuilder.AddCheckConstraint(
                name: "CK_deployment_plans_proposal_source",
                table: "deployment_plans",
                sql: "change_set_id IS NULL AND direct_expected_generation IS NOT NULL AND direct_expected_generation >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_deployment_plans_proposal_source",
                table: "deployment_plans");

            migrationBuilder.CreateTable(
                name: "deployment_change_sets",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    acquisition_intent_json = table.Column<string>(type: "text", nullable: true),
                    actor_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    application_record_id = table.Column<Guid>(type: "uuid", nullable: false),
                    corrective_intent_json = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    environment_record_id = table.Column<Guid>(type: "uuid", nullable: false),
                    expected_absence = table.Column<bool>(type: "boolean", nullable: false),
                    expected_generation = table.Column<long>(type: "bigint", nullable: true),
                    import_intent_json = table.Column<string>(type: "text", nullable: true),
                    revision_number = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_deployment_change_sets", x => x.id);
                    table.CheckConstraint("CK_deployment_change_sets_precondition", "(expected_absence AND expected_generation IS NULL) OR (NOT expected_absence AND expected_generation > 0 AND expected_generation IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_deployment_change_sets_applications_application_record_id",
                        column: x => x.application_record_id,
                        principalTable: "applications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_deployment_change_sets_environments_environment_record_id",
                        column: x => x.environment_record_id,
                        principalTable: "environments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_deployment_change_sets_manifest_revisions_application_recor~",
                        columns: x => new { x.application_record_id, x.revision_number },
                        principalTable: "manifest_revisions",
                        principalColumns: new[] { "application_record_id", "local_revision_number" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "deployment_plan_closures",
                columns: table => new
                {
                    plan_id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_deployment_plan_closures", x => x.plan_id);
                    table.ForeignKey(
                        name: "FK_deployment_plan_closures_deployment_plans_plan_id",
                        column: x => x.plan_id,
                        principalTable: "deployment_plans",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "operator_resource_import_requests",
                columns: table => new
                {
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    application_record_id = table.Column<Guid>(type: "uuid", nullable: false),
                    change_set_id = table.Column<Guid>(type: "uuid", nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    completed_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    correction_reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    credential_resource_local_id = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: true),
                    credentialless = table.Column<bool>(type: "boolean", nullable: false),
                    credentialless_input_format = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    environment_record_id = table.Column<Guid>(type: "uuid", nullable: false),
                    expected_deployment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    expected_generation = table.Column<long>(type: "bigint", nullable: true),
                    input = table.Column<string>(type: "text", nullable: false),
                    manifest_revision_id = table.Column<Guid>(type: "uuid", nullable: false),
                    previous_request_id = table.Column<Guid>(type: "uuid", nullable: true),
                    revision_number = table.Column<long>(type: "bigint", nullable: false),
                    staged_credential_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_operator_resource_import_requests", x => x.request_id);
                    table.CheckConstraint("CK_operator_import_request_completion", "((change_set_id IS NULL AND staged_credential_id IS NULL AND completed_at IS NULL AND completed_by IS NULL) OR (change_set_id IS NOT NULL AND completed_at IS NOT NULL AND completed_by IS NOT NULL AND ((credentialless AND staged_credential_id IS NULL) OR (NOT credentialless AND staged_credential_id IS NOT NULL)))) AND ((credentialless AND credentialless_input_format IS NOT NULL AND credential_resource_local_id IS NULL AND previous_request_id IS NULL) OR (NOT credentialless AND credentialless_input_format IS NULL AND credential_resource_local_id IS NOT NULL))");
                    table.CheckConstraint("CK_operator_import_request_correction", "(previous_request_id IS NULL AND expected_deployment_id IS NULL AND expected_generation IS NULL AND correction_reason IS NULL) OR (previous_request_id IS NOT NULL AND previous_request_id <> request_id AND correction_reason IS NOT NULL AND correction_reason IN ('CredentialRejected','InputCorrection','ExplicitRetry') AND ((expected_deployment_id IS NULL AND expected_generation IS NULL) OR (expected_deployment_id IS NOT NULL AND expected_generation IS NOT NULL AND expected_generation > 0)))");
                    table.ForeignKey(
                        name: "FK_operator_resource_import_requests_application_deployment_ge~",
                        columns: x => new { x.expected_deployment_id, x.expected_generation },
                        principalTable: "application_deployment_generations",
                        principalColumns: new[] { "deployment_id", "generation" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_operator_resource_import_requests_applications_application_~",
                        column: x => x.application_record_id,
                        principalTable: "applications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_operator_resource_import_requests_deployment_change_sets_ch~",
                        column: x => x.change_set_id,
                        principalTable: "deployment_change_sets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_operator_resource_import_requests_environments_environment_~",
                        column: x => x.environment_record_id,
                        principalTable: "environments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_operator_resource_import_requests_manifest_revisions_manife~",
                        column: x => x.manifest_revision_id,
                        principalTable: "manifest_revisions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_operator_resource_import_requests_operator_resource_import_~",
                        column: x => x.previous_request_id,
                        principalTable: "operator_resource_import_requests",
                        principalColumn: "request_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_operator_resource_import_requests_protected_application_cre~",
                        column: x => x.staged_credential_id,
                        principalTable: "protected_application_credentials",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "resource_import_supersessions",
                columns: table => new
                {
                    previous_request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    accepted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    actor_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    change_set_id = table.Column<Guid>(type: "uuid", nullable: false),
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    generation = table.Column<long>(type: "bigint", nullable: false),
                    previous_staged_credential_id = table.Column<Guid>(type: "uuid", nullable: true),
                    reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    successor_request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    successor_staged_credential_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_resource_import_supersessions", x => x.previous_request_id);
                    table.ForeignKey(
                        name: "FK_resource_import_supersessions_application_deployment_genera~",
                        columns: x => new { x.deployment_id, x.generation },
                        principalTable: "application_deployment_generations",
                        principalColumns: new[] { "deployment_id", "generation" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_resource_import_supersessions_operator_resource_import_requ~",
                        column: x => x.previous_request_id,
                        principalTable: "operator_resource_import_requests",
                        principalColumn: "request_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_resource_import_supersessions_operator_resource_import_req~1",
                        column: x => x.successor_request_id,
                        principalTable: "operator_resource_import_requests",
                        principalColumn: "request_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_resource_import_supersessions_protected_application_credent~",
                        column: x => x.previous_staged_credential_id,
                        principalTable: "protected_application_credentials",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_resource_import_supersessions_protected_application_creden~1",
                        column: x => x.successor_staged_credential_id,
                        principalTable: "protected_application_credentials",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_deployment_plans_change_set_id",
                table: "deployment_plans",
                column: "change_set_id");

            migrationBuilder.AddCheckConstraint(
                name: "CK_deployment_plans_proposal_source",
                table: "deployment_plans",
                sql: "(change_set_id IS NOT NULL AND direct_expected_generation IS NULL) OR (change_set_id IS NULL AND direct_expected_generation IS NOT NULL AND direct_expected_generation >= 0)");

            migrationBuilder.CreateIndex(
                name: "IX_application_deployment_generations_change_set_id",
                table: "application_deployment_generations",
                column: "change_set_id");

            migrationBuilder.CreateIndex(
                name: "IX_deployment_change_sets_application_record_id_revision_number",
                table: "deployment_change_sets",
                columns: new[] { "application_record_id", "revision_number" });

            migrationBuilder.CreateIndex(
                name: "IX_deployment_change_sets_environment_record_id",
                table: "deployment_change_sets",
                column: "environment_record_id");

            migrationBuilder.CreateIndex(
                name: "IX_operator_resource_import_requests_application_record_id",
                table: "operator_resource_import_requests",
                column: "application_record_id");

            migrationBuilder.CreateIndex(
                name: "IX_operator_resource_import_requests_change_set_id",
                table: "operator_resource_import_requests",
                column: "change_set_id");

            migrationBuilder.CreateIndex(
                name: "IX_operator_resource_import_requests_environment_record_id",
                table: "operator_resource_import_requests",
                column: "environment_record_id");

            migrationBuilder.CreateIndex(
                name: "IX_operator_resource_import_requests_expected_deployment_id_ex~",
                table: "operator_resource_import_requests",
                columns: new[] { "expected_deployment_id", "expected_generation" });

            migrationBuilder.CreateIndex(
                name: "IX_operator_resource_import_requests_manifest_revision_id",
                table: "operator_resource_import_requests",
                column: "manifest_revision_id");

            migrationBuilder.CreateIndex(
                name: "IX_operator_resource_import_requests_previous_request_id",
                table: "operator_resource_import_requests",
                column: "previous_request_id");

            migrationBuilder.CreateIndex(
                name: "IX_operator_resource_import_requests_staged_credential_id",
                table: "operator_resource_import_requests",
                column: "staged_credential_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_resource_import_supersessions_change_set_id",
                table: "resource_import_supersessions",
                column: "change_set_id");

            migrationBuilder.CreateIndex(
                name: "IX_resource_import_supersessions_deployment_id_generation",
                table: "resource_import_supersessions",
                columns: new[] { "deployment_id", "generation" });

            migrationBuilder.CreateIndex(
                name: "IX_resource_import_supersessions_previous_staged_credential_id",
                table: "resource_import_supersessions",
                column: "previous_staged_credential_id");

            migrationBuilder.CreateIndex(
                name: "IX_resource_import_supersessions_successor_request_id",
                table: "resource_import_supersessions",
                column: "successor_request_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_resource_import_supersessions_successor_staged_credential_id",
                table: "resource_import_supersessions",
                column: "successor_staged_credential_id");

            migrationBuilder.AddForeignKey(
                name: "FK_application_deployment_generations_deployment_change_sets_c~",
                table: "application_deployment_generations",
                column: "change_set_id",
                principalTable: "deployment_change_sets",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_deployment_plan_commits_deployment_change_sets_change_set_id",
                table: "deployment_plan_commits",
                column: "change_set_id",
                principalTable: "deployment_change_sets",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_deployment_plans_deployment_change_sets_change_set_id",
                table: "deployment_plans",
                column: "change_set_id",
                principalTable: "deployment_change_sets",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
            // Prior migrations created this foreign key with SQL outside the EF model.
            migrationBuilder.AddForeignKey(
                name: "FK_resource_import_supersessions_change_set_commits_change_set~",
                table: "resource_import_supersessions",
                column: "change_set_id",
                principalTable: "deployment_plan_commits",
                principalColumn: "change_set_id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql("""
                CREATE TRIGGER immutable_deployment_change_sets BEFORE UPDATE OR DELETE ON deployment_change_sets
                FOR EACH ROW EXECUTE FUNCTION reject_deployment_planning_mutation();
                CREATE TRIGGER immutable_deployment_plan_closures BEFORE UPDATE OR DELETE ON deployment_plan_closures
                FOR EACH ROW EXECUTE FUNCTION reject_deployment_planning_mutation();
                """);
        }
    }
}
