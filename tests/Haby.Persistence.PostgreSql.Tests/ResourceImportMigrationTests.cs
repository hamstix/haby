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
        var withdrawal = Array.FindIndex(migrations, x => x.EndsWith("_WithdrawInstalledWorkloads", StringComparison.Ordinal));
        Assert.True(withdrawal > maintenance);
        var release = db.GetService<IMigrator>().GenerateScript(migrations[maintenance], migrations[withdrawal]);
        Assert.Contains("verify_current_workload_origin", release);
        Assert.Contains("require_workload_withdrawal", release);
        Assert.Contains("verify_workload_withdrawal", release);
        Assert.Contains("DEFERRABLE INITIALLY DEFERRED", release);
        Assert.Contains("FOR KEY SHARE", release);
        Assert.Contains("member_fingerprint", release);
        Assert.DoesNotContain("DELETE FROM", release, StringComparison.OrdinalIgnoreCase);
        var facts = db.Model.FindEntityType(typeof(AppliedMemberFactRow))!.GetForeignKeys().ToArray();
        Assert.DoesNotContain(facts, key => key.PrincipalEntityType.ClrType == typeof(ManagedWorkloadRow));
        Assert.Contains(facts, key => key.PrincipalEntityType.ClrType == typeof(DurableActionIntentRow));
        var receipts = db.Model.FindEntityType(typeof(RuntimePublicationReceiptRow))!.GetForeignKeys().ToArray();
        Assert.DoesNotContain(receipts, key => key.PrincipalEntityType.ClrType == typeof(RuntimeIdentityBindingRow));
        Assert.Contains(receipts, key => key.PrincipalEntityType.ClrType == typeof(ConfigurationDocumentRow));
        Assert.Contains(db.Model.FindEntityType(typeof(RuntimeConfigurationPermissionRow))!.GetForeignKeys(),
            key => key.PrincipalEntityType.ClrType == typeof(RuntimeIdentityBindingRow));
        var original = Guid.NewGuid();
        var peer = Guid.NewGuid();
        var expected = InternalDurableActions.MaintenanceFingerprint([original, peer]);
        Assert.Equal(expected, InternalDurableActions.MaintenanceFingerprint([peer, original]));
        Assert.NotEqual(expected, InternalDurableActions.MaintenanceFingerprint([peer]));
        Assert.NotEqual(expected, InternalDurableActions.MaintenanceFingerprint([peer, Guid.NewGuid()]));
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.MaintenanceFingerprint([]));
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.MaintenanceFingerprint([peer, peer]));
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
