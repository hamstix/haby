using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class PersistPrivateDirectPlanCandidates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "candidate_plan_id",
                table: "protected_application_credentials",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_protected_application_credentials_candidate_plan_id",
                table: "protected_application_credentials",
                column: "candidate_plan_id");

            migrationBuilder.AddForeignKey(
                name: "FK_protected_application_credentials_deployment_plans_candidat~",
                table: "protected_application_credentials",
                column: "candidate_plan_id",
                principalTable: "deployment_plans",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_protected_application_credentials_deployment_plans_candidat~",
                table: "protected_application_credentials");

            migrationBuilder.DropIndex(
                name: "IX_protected_application_credentials_candidate_plan_id",
                table: "protected_application_credentials");

            migrationBuilder.DropColumn(
                name: "candidate_plan_id",
                table: "protected_application_credentials");
        }
    }
}
