using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Haby.Persistence.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class ScopeDurableActionMembers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(name: "CK_managed_object_state", table: "managed_object_states");
            migrationBuilder.AddCheckConstraint(name: "CK_managed_object_state", table: "managed_object_states",
                sql: "format > 0 AND (generation > origin_generation OR (generation = origin_generation AND operation_id = origin_operation)) AND octet_length(payload) BETWEEN 1 AND 1048576");

            migrationBuilder.DropIndex(
                name: "IX_durable_action_intents_deployment_id_generation_subject_kin~",
                table: "durable_action_intents");

            migrationBuilder.AddColumn<string>(
                name: "action_member",
                table: "durable_action_intents",
                type: "character varying(80)",
                maxLength: 80,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_durable_action_intents_deployment_id_generation_subject_kin~",
                table: "durable_action_intents",
                columns: new[] { "deployment_id", "generation", "subject_kind", "component", "local_id", "action_contract", "action_member" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(name: "CK_managed_object_state", table: "managed_object_states");
            migrationBuilder.AddCheckConstraint(name: "CK_managed_object_state", table: "managed_object_states",
                sql: "format > 0 AND generation > origin_generation AND octet_length(payload) BETWEEN 1 AND 1048576");

            migrationBuilder.DropIndex(
                name: "IX_durable_action_intents_deployment_id_generation_subject_kin~",
                table: "durable_action_intents");

            migrationBuilder.DropColumn(
                name: "action_member",
                table: "durable_action_intents");

            migrationBuilder.CreateIndex(
                name: "IX_durable_action_intents_deployment_id_generation_subject_kin~",
                table: "durable_action_intents",
                columns: new[] { "deployment_id", "generation", "subject_kind", "component", "local_id", "action_contract" },
                unique: true);
        }
    }
}
