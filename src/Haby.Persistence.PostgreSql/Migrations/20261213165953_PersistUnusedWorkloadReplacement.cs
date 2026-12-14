using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class PersistUnusedWorkloadReplacement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "direct_replacement_fingerprint",
                table: "deployment_plans",
                type: "character varying(67)",
                maxLength: 67,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "unused_workload_supersessions",
                columns: table => new
                {
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    generation = table.Column<long>(type: "bigint", nullable: false),
                    successor_generation = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_unused_workload_supersessions", x => new { x.deployment_id, x.generation });
                    table.CheckConstraint("CK_unused_workload_supersessions_successor", "successor_generation = generation + 1");
                    table.ForeignKey(
                        name: "FK_unused_workload_supersessions_application_deployment_genera~",
                        columns: x => new { x.deployment_id, x.generation },
                        principalTable: "application_deployment_generations",
                        principalColumns: new[] { "deployment_id", "generation" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_unused_workload_supersessions_application_deployment_gener~1",
                        columns: x => new { x.deployment_id, x.successor_generation },
                        principalTable: "application_deployment_generations",
                        principalColumns: new[] { "deployment_id", "generation" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_unused_workload_supersessions_deployment_id_successor_gener~",
                table: "unused_workload_supersessions",
                columns: new[] { "deployment_id", "successor_generation" });
            migrationBuilder.Sql("""
                CREATE TRIGGER immutable_unused_workload_supersessions BEFORE UPDATE OR DELETE ON unused_workload_supersessions
                    FOR EACH ROW EXECUTE FUNCTION reject_deployment_planning_mutation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "unused_workload_supersessions");

            migrationBuilder.DropColumn(
                name: "direct_replacement_fingerprint",
                table: "deployment_plans");
        }
    }
}
