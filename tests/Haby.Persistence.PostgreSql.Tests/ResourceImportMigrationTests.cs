using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Haby.Persistence.PostgreSql.Tests;

public sealed class ResourceImportMigrationTests
{
    [Fact]
    public void Current_model_matches_snapshot_and_migration_refuses_frozen_history_before_schema_changes()
    {
        using var db = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql().Options);
        Assert.False(db.Database.HasPendingModelChanges());
        var migrations = db.Database.GetMigrations().ToArray();
        var applied = Array.FindIndex(migrations, x => x.EndsWith("_PublishAppliedMemberFacts", StringComparison.Ordinal));
        var maintenance = Array.FindIndex(migrations, x => x.EndsWith("_PersistWorkloadMaintenance", StringComparison.Ordinal));
        Assert.True(applied > 0 && maintenance > applied);
        var upgrade = db.GetService<IMigrator>().GenerateScript(migrations[applied], migrations[maintenance]);
        Assert.Contains("CREATE TABLE workload_maintenance_members", upgrade);
        Assert.DoesNotContain("DROP TABLE", upgrade, StringComparison.OrdinalIgnoreCase);
        var index = Array.FindIndex(migrations, x => x.EndsWith("_UnifyResourceAcquisition", StringComparison.Ordinal));
        Assert.True(index > 0);
        var script = db.GetService<IMigrator>().GenerateScript(migrations[index - 1], migrations[index]);
        var guard = script.IndexOf("RAISE EXCEPTION", StringComparison.Ordinal);
        Assert.True(guard >= 0 && guard < script.IndexOf("ALTER TABLE", StringComparison.Ordinal));
        Assert.Contains("deployment_plans", script);
        Assert.Contains("application_deployment_generations", script);
        Assert.Contains("snapshot_format_version <> 11", script);
        Assert.Contains("'Adopted'", script);
        Assert.DoesNotContain("UPDATE resource_management", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE FROM", script, StringComparison.OrdinalIgnoreCase);
    }
}
