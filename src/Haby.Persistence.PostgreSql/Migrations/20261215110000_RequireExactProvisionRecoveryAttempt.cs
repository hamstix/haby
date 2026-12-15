using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Haby.Persistence.PostgreSql.Migrations;

[DbContext(typeof(ManifestCatalogDbContext))]
[Migration("20261215110000_RequireExactProvisionRecoveryAttempt")]
public sealed class RequireExactProvisionRecoveryAttempt : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE provision_recovery_decisions
            ADD CONSTRAINT fk_provision_recovery_exact_attempt
            FOREIGN KEY (attempt_id, deployment_id, generation, operation_id, attempt_number, attempt_outcome)
            REFERENCES durable_create_operation_attempts (attempt_id, deployment_id, generation, operation_id, attempt_number, outcome);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE provision_recovery_decisions DROP CONSTRAINT fk_provision_recovery_exact_attempt;
        """);
}
