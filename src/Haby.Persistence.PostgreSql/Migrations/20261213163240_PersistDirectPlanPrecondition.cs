using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class PersistDirectPlanPrecondition : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "change_set_id",
                table: "deployment_plans",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<long>(
                name: "direct_expected_generation",
                table: "deployment_plans",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_deployment_plans_proposal_source",
                table: "deployment_plans",
                sql: "(change_set_id IS NOT NULL AND direct_expected_generation IS NULL) OR (change_set_id IS NULL AND direct_expected_generation IS NOT NULL AND direct_expected_generation >= 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_deployment_plans_proposal_source",
                table: "deployment_plans");

            migrationBuilder.DropColumn(
                name: "direct_expected_generation",
                table: "deployment_plans");

            migrationBuilder.AlterColumn<Guid>(
                name: "change_set_id",
                table: "deployment_plans",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
