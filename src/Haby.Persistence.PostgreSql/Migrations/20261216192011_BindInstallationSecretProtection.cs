using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class BindInstallationSecretProtection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_protected_application_credentials_material",
                table: "protected_application_credentials");

            migrationBuilder.AddColumn<int>(
                name: "material_length",
                table: "secret_versions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "format_version",
                table: "protected_application_credentials",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "input_slot",
                table: "protected_application_credentials",
                type: "character varying(63)",
                maxLength: 63,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "protection_format",
                table: "protected_application_credentials",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Plaintext");

            migrationBuilder.CreateTable(
                name: "secret_protection_policy",
                columns: table => new
                {
                    singleton = table.Column<int>(type: "integer", nullable: false),
                    installation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    format_id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    format_version = table.Column<int>(type: "integer", nullable: false),
                    key_check = table.Column<byte[]>(type: "bytea", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_secret_protection_policy", x => x.singleton);
                    table.CheckConstraint("CK_secret_protection_policy", "singleton = 1 AND installation_id <> '00000000-0000-0000-0000-000000000000'::uuid AND format_version > 0 AND ((mode = 'Plaintext' AND format_id = 'Plaintext' AND format_version = 1 AND key_check IS NULL) OR (mode = 'MasterKey' AND lower(format_id) <> 'plaintext' AND key_check IS NOT NULL AND octet_length(key_check) BETWEEN 1 AND 131072))");
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_protected_application_credentials_material",
                table: "protected_application_credentials",
                sql: "octet_length(material) BETWEEN 1 AND 131072");

            migrationBuilder.Sql("""
                ALTER TABLE secrets DROP CONSTRAINT ck_secrets_typed_shape;
                ALTER TABLE secrets ADD CONSTRAINT ck_secrets_typed_shape CHECK (
                  sensitivity = 'Credential' AND content_type = 'application/octet-stream'
                  AND storage_backend IN ('PostgreSqlPlaintext', 'PostgreSqlProtected') AND ownership_policy = 'Managed'
                  AND ((owner = 'Environment' AND purpose IN ('ProviderAdministrator', 'Configuration', 'SharedApplicationCredential')
                        AND (purpose <> 'SharedApplicationCredential' OR name IS NOT NULL)
                        AND application_record_id IS NULL AND resource_local_id IS NULL)
                    OR (owner = 'Resource' AND purpose = 'ApplicationLogin' AND name IS NULL
                        AND application_record_id IS NOT NULL AND resource_local_id IS NOT NULL
                        AND resource_local_id ~ '^[a-z][a-z0-9]*(-[a-z0-9]+)*$')));
                CREATE TRIGGER secret_protection_policy_immutable BEFORE UPDATE OR DELETE ON secret_protection_policy
                    FOR EACH ROW EXECUTE FUNCTION reject_secret_version_mutation();
                CREATE TRIGGER secret_protection_policy_no_truncate BEFORE TRUNCATE ON secret_protection_policy
                    FOR EACH STATEMENT EXECUTE FUNCTION reject_secret_version_mutation();
                CREATE FUNCTION require_installation_secret_format() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, public AS $$
                DECLARE
                    selected_mode text;
                    selected_format text;
                    selected_version integer;
                BEGIN
                    SELECT mode, format_id, format_version INTO selected_mode, selected_format, selected_version
                    FROM public.secret_protection_policy WHERE singleton = 1;
                    selected_mode := coalesce(selected_mode, 'Plaintext');
                    selected_format := coalesce(selected_format, 'Plaintext');
                    selected_version := coalesce(selected_version, 1);
                    IF TG_TABLE_NAME = 'secrets' THEN
                        IF NEW.storage_backend IS DISTINCT FROM (CASE WHEN selected_mode = 'MasterKey'
                            THEN 'PostgreSqlProtected' ELSE 'PostgreSqlPlaintext' END) THEN
                            RAISE EXCEPTION 'Secret protection policy mismatch';
                        END IF;
                    ELSIF TG_TABLE_NAME = 'secret_payloads' THEN
                        IF NOT EXISTS (SELECT 1 FROM public.secret_versions v WHERE v.id = NEW.secret_version_id
                            AND v.protection_format = selected_format AND v.format_version = selected_version) OR
                            (selected_mode = 'MasterKey' AND octet_length(NEW.bytes) NOT BETWEEN 1 AND 131072) THEN
                            RAISE EXCEPTION 'Secret protection policy mismatch';
                        END IF;
                    ELSE
                        IF NEW.protection_format IS DISTINCT FROM selected_format OR NEW.format_version IS DISTINCT FROM selected_version THEN
                            RAISE EXCEPTION 'Secret protection policy mismatch';
                        END IF;
                        IF TG_TABLE_NAME = 'secret_versions' THEN
                            IF (selected_mode = 'MasterKey' AND (NEW.material_length IS NULL OR NEW.material_length NOT BETWEEN 1 AND 65536)) OR
                                (selected_mode = 'Plaintext' AND NEW.material_length IS NOT NULL) THEN
                                RAISE EXCEPTION 'Secret protection policy mismatch';
                            END IF;
                        ELSIF (selected_mode = 'MasterKey' AND (NEW.candidate_plan_id IS NULL OR NEW.input_slot IS NULL OR
                            NEW.input_slot !~ '^[a-z][a-z0-9]*(-[a-z0-9]+)*$')) OR
                            (selected_mode = 'Plaintext' AND octet_length(NEW.material) > 65536) THEN
                            RAISE EXCEPTION 'Secret protection policy mismatch';
                        END IF;
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER secrets_protection_format BEFORE INSERT ON secrets
                    FOR EACH ROW EXECUTE FUNCTION require_installation_secret_format();
                CREATE TRIGGER secret_versions_protection_format BEFORE INSERT ON secret_versions
                    FOR EACH ROW EXECUTE FUNCTION require_installation_secret_format();
                CREATE TRIGGER secret_payloads_protection_format BEFORE INSERT ON secret_payloads
                    FOR EACH ROW EXECUTE FUNCTION require_installation_secret_format();
                CREATE TRIGGER protected_credentials_protection_format BEFORE INSERT ON protected_application_credentials
                    FOR EACH ROW EXECUTE FUNCTION require_installation_secret_format();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE secret_protection_policy, secrets, secret_versions, secret_payloads, protected_application_credentials IN ACCESS EXCLUSIVE MODE;
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM secret_protection_policy WHERE mode = 'MasterKey') THEN
                        RAISE EXCEPTION 'Secret protection schema cannot be downgraded in MasterKey mode';
                    END IF;
                END $$;
                DROP TRIGGER secrets_protection_format ON secrets;
                DROP TRIGGER secret_versions_protection_format ON secret_versions;
                DROP TRIGGER secret_payloads_protection_format ON secret_payloads;
                DROP TRIGGER protected_credentials_protection_format ON protected_application_credentials;
                DROP FUNCTION require_installation_secret_format();
                ALTER TABLE secrets DROP CONSTRAINT ck_secrets_typed_shape;
                ALTER TABLE secrets ADD CONSTRAINT ck_secrets_typed_shape CHECK (
                  sensitivity = 'Credential' AND content_type = 'application/octet-stream'
                  AND storage_backend = 'PostgreSqlPlaintext' AND ownership_policy = 'Managed'
                  AND ((owner = 'Environment' AND purpose IN ('ProviderAdministrator', 'Configuration', 'SharedApplicationCredential')
                        AND (purpose <> 'SharedApplicationCredential' OR name IS NOT NULL)
                        AND application_record_id IS NULL AND resource_local_id IS NULL)
                    OR (owner = 'Resource' AND purpose = 'ApplicationLogin' AND name IS NULL
                        AND application_record_id IS NOT NULL AND resource_local_id IS NOT NULL
                        AND resource_local_id ~ '^[a-z][a-z0-9]*(-[a-z0-9]+)*$')));
                """);

            migrationBuilder.DropTable(
                name: "secret_protection_policy");

            migrationBuilder.DropCheckConstraint(
                name: "CK_protected_application_credentials_material",
                table: "protected_application_credentials");

            migrationBuilder.DropColumn(
                name: "material_length",
                table: "secret_versions");

            migrationBuilder.DropColumn(
                name: "format_version",
                table: "protected_application_credentials");

            migrationBuilder.DropColumn(
                name: "input_slot",
                table: "protected_application_credentials");

            migrationBuilder.DropColumn(
                name: "protection_format",
                table: "protected_application_credentials");

            migrationBuilder.AddCheckConstraint(
                name: "CK_protected_application_credentials_material",
                table: "protected_application_credentials",
                sql: "octet_length(material) BETWEEN 1 AND 65536");
        }
    }
}
