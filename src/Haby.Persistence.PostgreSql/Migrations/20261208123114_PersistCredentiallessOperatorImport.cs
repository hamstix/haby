using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class PersistCredentiallessOperatorImport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_operator_import_request_completion",
                table: "operator_resource_import_requests");

            migrationBuilder.AlterColumn<string>(
                name: "credential_resource_local_id",
                table: "operator_resource_import_requests",
                type: "character varying(63)",
                maxLength: 63,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(63)",
                oldMaxLength: 63);

            migrationBuilder.AddColumn<bool>(
                name: "credentialless",
                table: "operator_resource_import_requests",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "credentialless_input_format",
                table: "operator_resource_import_requests",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_operator_import_request_completion",
                table: "operator_resource_import_requests",
                sql: "((change_set_id IS NULL AND staged_credential_id IS NULL AND completed_at IS NULL AND completed_by IS NULL) OR (change_set_id IS NOT NULL AND completed_at IS NOT NULL AND completed_by IS NOT NULL AND ((credentialless AND staged_credential_id IS NULL) OR (NOT credentialless AND staged_credential_id IS NOT NULL)))) AND ((credentialless AND credentialless_input_format IS NOT NULL AND credential_resource_local_id IS NULL AND previous_request_id IS NULL) OR (NOT credentialless AND credentialless_input_format IS NULL AND credential_resource_local_id IS NOT NULL))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                  IF EXISTS (SELECT 1 FROM operator_resource_import_requests WHERE credentialless) THEN
                    RAISE EXCEPTION 'Cannot downgrade a catalog with credentialless import requests';
                  END IF;
                END $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_operator_import_request_completion",
                table: "operator_resource_import_requests");

            migrationBuilder.DropColumn(
                name: "credentialless",
                table: "operator_resource_import_requests");

            migrationBuilder.DropColumn(
                name: "credentialless_input_format",
                table: "operator_resource_import_requests");

            migrationBuilder.AlterColumn<string>(
                name: "credential_resource_local_id",
                table: "operator_resource_import_requests",
                type: "character varying(63)",
                maxLength: 63,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(63)",
                oldMaxLength: 63,
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_operator_import_request_completion",
                table: "operator_resource_import_requests",
                sql: "(change_set_id IS NULL AND staged_credential_id IS NULL AND completed_at IS NULL AND completed_by IS NULL) OR (change_set_id IS NOT NULL AND staged_credential_id IS NOT NULL AND completed_at IS NOT NULL AND completed_by IS NOT NULL)");
        }
    }
}
