using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class UnifyResourceAcquisition : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM deployment_plans WHERE snapshot_format_version <> 11)
                        OR EXISTS (SELECT 1 FROM application_deployment_generations WHERE snapshot_format_version <> 11)
                        OR EXISTS (SELECT 1 FROM resource_management WHERE origin = 'Imported' OR authority = 'UseAndRetain')
                        OR EXISTS (SELECT 1 FROM generation_stage_checkpoints WHERE stage = 'ResourcesReady' AND format_version <> 2)
                    THEN
                        RAISE EXCEPTION 'Superseded resource acquisition history requires an explicitly initialized fresh catalog.'
                            USING ERRCODE = '55000';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_resource_management_identity",
                table: "resource_management");

            migrationBuilder.DropCheckConstraint(
                name: "CK_generation_stage_checkpoints_identity",
                table: "generation_stage_checkpoints");

            migrationBuilder.AddCheckConstraint(
                name: "CK_resource_management_identity",
                table: "resource_management",
                sql: "source_generation > 0 AND length(resource_local_id) > 0 AND ((origin = 'Provisioned' AND authority = 'Provisioned') OR (origin = 'Adopted' AND authority = 'Provisioned') OR (origin = 'Referenced' AND authority = 'ConsumptionOnly'))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_generation_stage_checkpoints_identity",
                table: "generation_stage_checkpoints",
                sql: "generation > 0 AND ((format_version = 2 AND stage = 'ResourcesReady') OR (format_version = 1 AND stage IN ('WorkloadsSubmitted', 'RolloutReady', 'ObjectTransitions', 'RetirementStarted', 'RetirementCompleted')))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_resource_management_identity",
                table: "resource_management");

            migrationBuilder.DropCheckConstraint(
                name: "CK_generation_stage_checkpoints_identity",
                table: "generation_stage_checkpoints");

            migrationBuilder.AddCheckConstraint(
                name: "CK_resource_management_identity",
                table: "resource_management",
                sql: "source_generation > 0 AND length(resource_local_id) > 0 AND ((origin = 'Provisioned' AND authority = 'Provisioned') OR (origin = 'Imported' AND authority = 'UseAndRetain') OR (origin = 'Referenced' AND authority = 'ConsumptionOnly'))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_generation_stage_checkpoints_identity",
                table: "generation_stage_checkpoints",
                sql: "generation > 0 AND format_version = 1 AND stage IN ('ResourcesReady', 'WorkloadsSubmitted', 'RolloutReady', 'ObjectTransitions', 'RetirementStarted', 'RetirementCompleted')");
        }
    }
}
