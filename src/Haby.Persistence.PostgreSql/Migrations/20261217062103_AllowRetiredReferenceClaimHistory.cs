using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class AllowRetiredReferenceClaimHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_resource_identity_claims_provider_instance_id_environment_r~",
                table: "resource_identity_claims");

            migrationBuilder.CreateIndex(
                name: "IX_resource_identity_claims_provider_instance_id_environment_r~",
                table: "resource_identity_claims",
                columns: new[] { "provider_instance_id", "environment_record_id", "application_record_id", "resource_local_id", "namespace", "association_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_resource_identity_claims_provider_instance_id_environment_r~",
                table: "resource_identity_claims");

            migrationBuilder.CreateIndex(
                name: "IX_resource_identity_claims_provider_instance_id_environment_r~",
                table: "resource_identity_claims",
                columns: new[] { "provider_instance_id", "environment_record_id", "application_record_id", "resource_local_id", "namespace" },
                unique: true);
        }
    }
}
