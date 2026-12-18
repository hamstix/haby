using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class PersistProfileVariantNames : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "variant",
                table: "configuration_profile_revisions",
                type: "character varying(63)",
                maxLength: 63,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_configuration_profile_revisions_profile_id_variant_revision",
                table: "configuration_profile_revisions",
                columns: new[] { "profile_id", "variant", "revision" },
                descending: new[] { false, false, true },
                filter: "variant IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_profile_revisions_variant",
                table: "configuration_profile_revisions",
                sql: "variant IS NULL OR variant ~ '^[a-z][a-z0-9]*(-[a-z0-9]+)*$'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM configuration_profile_revisions WHERE variant IS NOT NULL) THEN
                        RAISE EXCEPTION 'Named Profile revisions prevent this catalog downgrade.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropIndex(
                name: "IX_configuration_profile_revisions_profile_id_variant_revision",
                table: "configuration_profile_revisions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_profile_revisions_variant",
                table: "configuration_profile_revisions");

            migrationBuilder.DropColumn(
                name: "variant",
                table: "configuration_profile_revisions");
        }
    }
}
