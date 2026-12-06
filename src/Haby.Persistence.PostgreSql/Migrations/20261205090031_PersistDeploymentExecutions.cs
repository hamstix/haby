using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class PersistDeploymentExecutions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "deployment_executions",
                columns: table => new
                {
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    generation = table.Column<long>(type: "bigint", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    accepted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    released_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_deployment_executions", x => new { x.deployment_id, x.generation });
                    table.UniqueConstraint("AK_deployment_executions_id", x => x.id);
                    table.ForeignKey(
                        name: "FK_deployment_executions_application_deployment_generations_de~",
                        columns: x => new { x.deployment_id, x.generation },
                        principalTable: "application_deployment_generations",
                        principalColumns: new[] { "deployment_id", "generation" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_deployment_executions_deployment_id",
                table: "deployment_executions",
                column: "deployment_id",
                unique: true,
                filter: "released_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    LOCK TABLE deployment_executions IN ACCESS EXCLUSIVE MODE;
                    IF EXISTS (SELECT FROM deployment_executions) THEN
                        RAISE EXCEPTION 'Cannot downgrade a catalog with durable deployment executions';
                    END IF;
                END;
                $$;
                """);

            migrationBuilder.DropTable(
                name: "deployment_executions");
        }
    }
}
