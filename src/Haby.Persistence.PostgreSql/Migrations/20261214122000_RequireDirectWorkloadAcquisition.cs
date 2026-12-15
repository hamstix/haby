using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Haby.Persistence.PostgreSql.Migrations;

[DbContext(typeof(ManifestCatalogDbContext))]
[Migration("20261214122000_RequireDirectWorkloadAcquisition")]
public sealed class RequireDirectWorkloadAcquisition : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE deployment_plans, application_deployment_generations IN SHARE MODE;
        DO $$
        BEGIN
            IF EXISTS (
                SELECT 1 FROM deployment_plans
                WHERE ((graph_json::jsonb ->> 'Acquisitions')::jsonb #> '{WorkloadAdoption,Source}') IS NOT NULL
                UNION ALL
                SELECT 1 FROM application_deployment_generations
                WHERE ((graph_json::jsonb ->> 'Acquisitions')::jsonb #> '{WorkloadAdoption,Source}') IS NOT NULL
            ) THEN
                RAISE EXCEPTION 'Retired Workload adoption proof requires an explicitly initialized fresh catalog; external resources remain unchanged.';
            END IF;
        END $$;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) { }
}
