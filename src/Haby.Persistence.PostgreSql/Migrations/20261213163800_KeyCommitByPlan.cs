using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class KeyCommitByPlan : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_resource_import_supersessions_change_set_commits_change_set~",
                table: "resource_import_supersessions");

            migrationBuilder.DropPrimaryKey(
                name: "PK_change_set_commits",
                table: "change_set_commits");

            migrationBuilder.DropIndex(
                name: "IX_change_set_commits_plan_id",
                table: "change_set_commits");

            migrationBuilder.AlterColumn<Guid>(
                name: "change_set_id",
                table: "change_set_commits",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AlterColumn<Guid>(
                name: "change_set_id",
                table: "application_deployment_generations",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddPrimaryKey(
                name: "PK_change_set_commits",
                table: "change_set_commits",
                column: "plan_id");

            migrationBuilder.CreateIndex(
                name: "IX_change_set_commits_change_set_id",
                table: "change_set_commits",
                column: "change_set_id",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_resource_import_supersessions_change_set_commits_change_set~",
                table: "resource_import_supersessions",
                column: "change_set_id",
                principalTable: "change_set_commits",
                principalColumn: "change_set_id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_resource_import_supersessions_change_set_commits_change_set~",
                table: "resource_import_supersessions");

            migrationBuilder.DropPrimaryKey(
                name: "PK_change_set_commits",
                table: "change_set_commits");

            migrationBuilder.DropIndex(
                name: "IX_change_set_commits_change_set_id",
                table: "change_set_commits");

            migrationBuilder.AlterColumn<Guid>(
                name: "change_set_id",
                table: "change_set_commits",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "change_set_id",
                table: "application_deployment_generations",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AddPrimaryKey(
                name: "PK_change_set_commits",
                table: "change_set_commits",
                column: "change_set_id");

            migrationBuilder.CreateIndex(
                name: "IX_change_set_commits_plan_id",
                table: "change_set_commits",
                column: "plan_id");

            migrationBuilder.AddForeignKey(
                name: "FK_resource_import_supersessions_change_set_commits_change_set~",
                table: "resource_import_supersessions",
                column: "change_set_id",
                principalTable: "change_set_commits",
                principalColumn: "change_set_id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
