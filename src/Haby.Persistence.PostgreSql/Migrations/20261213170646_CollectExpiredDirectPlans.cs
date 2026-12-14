using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class CollectExpiredDirectPlans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_deployment_plans_expires_at_id",
                table: "deployment_plans",
                columns: new[] { "expires_at", "id" },
                filter: "change_set_id IS NULL");
            migrationBuilder.Sql("""
                CREATE FUNCTION reject_live_plan_mutation() RETURNS trigger
                LANGUAGE plpgsql AS $$ BEGIN
                    IF TG_OP = 'DELETE' AND OLD.change_set_id IS NULL AND OLD.expires_at <= statement_timestamp() AND
                        NOT EXISTS (SELECT 1 FROM change_set_commits c WHERE c.plan_id = OLD.id) THEN
                        RETURN OLD;
                    END IF;
                    RAISE EXCEPTION 'Deployment planning records are immutable';
                END $$;
                DROP TRIGGER immutable_deployment_plans ON deployment_plans;
                CREATE TRIGGER immutable_deployment_plans BEFORE UPDATE OR DELETE ON deployment_plans
                    FOR EACH ROW EXECUTE FUNCTION reject_live_plan_mutation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER immutable_deployment_plans ON deployment_plans;
                CREATE TRIGGER immutable_deployment_plans BEFORE UPDATE OR DELETE ON deployment_plans
                    FOR EACH ROW EXECUTE FUNCTION reject_deployment_planning_mutation();
                DROP FUNCTION reject_live_plan_mutation();
                """);
            migrationBuilder.DropIndex(
                name: "IX_deployment_plans_expires_at_id",
                table: "deployment_plans");
        }
    }
}
