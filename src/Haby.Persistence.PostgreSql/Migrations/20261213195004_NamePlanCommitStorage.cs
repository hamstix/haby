using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class NamePlanCommitStorage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE change_set_commits RENAME TO deployment_plan_commits;
                ALTER TABLE deployment_plan_commits RENAME CONSTRAINT "PK_change_set_commits" TO "PK_deployment_plan_commits";
                ALTER TABLE deployment_plan_commits RENAME CONSTRAINT "CK_change_set_commits_first" TO "CK_deployment_plan_commits_first";
                ALTER TABLE deployment_plan_commits RENAME CONSTRAINT "FK_change_set_commits_application_deployment_generations_deplo~" TO "FK_deployment_plan_commits_application_deployment_generations_~";
                ALTER TABLE deployment_plan_commits RENAME CONSTRAINT "FK_change_set_commits_deployment_change_sets_change_set_id" TO "FK_deployment_plan_commits_deployment_change_sets_change_set_id";
                ALTER TABLE deployment_plan_commits RENAME CONSTRAINT "FK_change_set_commits_deployment_plans_plan_id" TO "FK_deployment_plan_commits_deployment_plans_plan_id";
                ALTER INDEX "IX_change_set_commits_deployment_id_generation" RENAME TO "IX_deployment_plan_commits_deployment_id_generation";
                ALTER INDEX "IX_change_set_commits_change_set_id" RENAME TO "IX_deployment_plan_commits_change_set_id";
                ALTER TRIGGER immutable_change_set_commits ON deployment_plan_commits RENAME TO immutable_deployment_plan_commits;
                """);
            ReplaceExpiryGuard(migrationBuilder, "deployment_plan_commits");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TRIGGER immutable_deployment_plan_commits ON deployment_plan_commits RENAME TO immutable_change_set_commits;
                ALTER INDEX "IX_deployment_plan_commits_change_set_id" RENAME TO "IX_change_set_commits_change_set_id";
                ALTER INDEX "IX_deployment_plan_commits_deployment_id_generation" RENAME TO "IX_change_set_commits_deployment_id_generation";
                ALTER TABLE deployment_plan_commits RENAME CONSTRAINT "FK_deployment_plan_commits_deployment_plans_plan_id" TO "FK_change_set_commits_deployment_plans_plan_id";
                ALTER TABLE deployment_plan_commits RENAME CONSTRAINT "FK_deployment_plan_commits_deployment_change_sets_change_set_id" TO "FK_change_set_commits_deployment_change_sets_change_set_id";
                ALTER TABLE deployment_plan_commits RENAME CONSTRAINT "FK_deployment_plan_commits_application_deployment_generations_~" TO "FK_change_set_commits_application_deployment_generations_deplo~";
                ALTER TABLE deployment_plan_commits RENAME CONSTRAINT "CK_deployment_plan_commits_first" TO "CK_change_set_commits_first";
                ALTER TABLE deployment_plan_commits RENAME CONSTRAINT "PK_deployment_plan_commits" TO "PK_change_set_commits";
                ALTER TABLE deployment_plan_commits RENAME TO change_set_commits;
                """);
            ReplaceExpiryGuard(migrationBuilder, "change_set_commits");
        }

        private static void ReplaceExpiryGuard(MigrationBuilder migrationBuilder, string commitTable) =>
            migrationBuilder.Sql($"""
                CREATE OR REPLACE FUNCTION reject_live_plan_mutation() RETURNS trigger
                LANGUAGE plpgsql AS $$ BEGIN
                    IF TG_OP = 'DELETE' AND OLD.change_set_id IS NULL AND OLD.expires_at <= statement_timestamp() AND
                        NOT EXISTS (SELECT 1 FROM {commitTable} c WHERE c.plan_id = OLD.id) THEN
                        RETURN OLD;
                    END IF;
                    RAISE EXCEPTION 'Deployment planning records are immutable';
                END $$;
                """);
    }
}
