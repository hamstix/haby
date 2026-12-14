using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class PersistDirectPlanImportGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "direct_plan_import_groups",
                columns: table => new
                {
                    plan_id = table.Column<Guid>(type: "uuid", nullable: false),
                    group_id = table.Column<Guid>(type: "uuid", nullable: false),
                    input = table.Column<string>(type: "text", nullable: false),
                    credentialless_input_format = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    credential_resource = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_direct_plan_import_groups", x => new { x.plan_id, x.group_id });
                    table.ForeignKey(
                        name: "FK_direct_plan_import_groups_deployment_plans_plan_id",
                        column: x => x.plan_id,
                        principalTable: "deployment_plans",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM deployment_plans WHERE change_set_id IS NULL) THEN
                        RAISE EXCEPTION USING ERRCODE = '55000', MESSAGE = 'Catalog contains direct Plans.';
                    END IF;
                END;
                $$;
                """);

            migrationBuilder.DropTable(
                name: "direct_plan_import_groups");
        }
    }
}
