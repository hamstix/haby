using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class RetireStandalonePlanningLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE deployment_plans, deployment_plan_commits, application_deployment_generations IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM deployment_plans WHERE change_set_id IS NOT NULL)
                        OR EXISTS (SELECT 1 FROM deployment_plan_commits WHERE change_set_id IS NOT NULL)
                        OR EXISTS (SELECT 1 FROM application_deployment_generations WHERE change_set_id IS NOT NULL) THEN
                        RAISE EXCEPTION 'Superseded planning history requires an explicitly initialized fresh catalog; external resources remain unchanged.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropIndex(
                name: "IX_deployment_plans_expires_at_id",
                table: "deployment_plans");

            migrationBuilder.DropCheckConstraint(
                name: "CK_deployment_plans_proposal_source",
                table: "deployment_plans");

            migrationBuilder.DropIndex(
                name: "IX_deployment_plan_commits_change_set_id",
                table: "deployment_plan_commits");

            migrationBuilder.DropColumn(
                name: "change_set_id",
                table: "deployment_plans");

            migrationBuilder.DropColumn(
                name: "change_set_id",
                table: "deployment_plan_commits");

            migrationBuilder.DropColumn(
                name: "change_set_id",
                table: "application_deployment_generations");

            migrationBuilder.CreateIndex(
                name: "IX_deployment_plans_expires_at_id",
                table: "deployment_plans",
                columns: new[] { "expires_at", "id" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_deployment_plans_proposal_source",
                table: "deployment_plans",
                sql: "direct_expected_generation IS NOT NULL AND direct_expected_generation >= 0");
            ReplaceExpiryGuard(migrationBuilder, legacyLink: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_deployment_plans_expires_at_id",
                table: "deployment_plans");

            migrationBuilder.DropCheckConstraint(
                name: "CK_deployment_plans_proposal_source",
                table: "deployment_plans");

            migrationBuilder.AddColumn<Guid>(
                name: "change_set_id",
                table: "deployment_plans",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "change_set_id",
                table: "deployment_plan_commits",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "change_set_id",
                table: "application_deployment_generations",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_deployment_plans_expires_at_id",
                table: "deployment_plans",
                columns: new[] { "expires_at", "id" },
                filter: "change_set_id IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_deployment_plans_proposal_source",
                table: "deployment_plans",
                sql: "change_set_id IS NULL AND direct_expected_generation IS NOT NULL AND direct_expected_generation >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_deployment_plan_commits_change_set_id",
                table: "deployment_plan_commits",
                column: "change_set_id",
                unique: true);
            ReplaceExpiryGuard(migrationBuilder, legacyLink: true);
        }

        private static void ReplaceExpiryGuard(MigrationBuilder migrationBuilder, bool legacyLink)
        {
            var legacyPredicate = legacyLink ? "OLD.change_set_id IS NULL AND " : "";
            migrationBuilder.Sql($"""
                CREATE OR REPLACE FUNCTION reject_live_plan_mutation() RETURNS trigger
                LANGUAGE plpgsql AS $$ BEGIN
                    IF TG_OP = 'DELETE' AND {legacyPredicate}OLD.expires_at <= statement_timestamp() AND
                        NOT EXISTS (SELECT 1 FROM deployment_plan_commits c WHERE c.plan_id = OLD.id) THEN
                        RETURN OLD;
                    END IF;
                    RAISE EXCEPTION 'Deployment planning records are immutable';
                END $$;
                """);
        }
    }
}
