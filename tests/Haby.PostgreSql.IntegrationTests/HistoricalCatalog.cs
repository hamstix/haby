using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

internal static class HistoricalCatalog
{
    // Seed only prerequisite metadata. Each test inserts its own incompatible journal
    // into the actual predecessor schema, without downgrading an initialized catalog.
    internal static async Task SeedAsync(ManifestCatalogDbContext source, ManifestCatalogDbContext target, string predecessor)
    {
        Assert.NotEqual(source.Database.GetDbConnection().Database, target.Database.GetDbConnection().Database);
        Assert.Empty(await target.Database.GetAppliedMigrationsAsync());
        await target.GetService<IMigrator>().MigrateAsync(predecessor);
        Assert.Equal(predecessor, (await target.Database.GetAppliedMigrationsAsync()).Last());
        await using var tx = await target.Database.BeginTransactionAsync();
        async Task Copy(string table, string projection = "")
        {
            var select = $"""SELECT coalesce(jsonb_agg(to_jsonb(row){projection}), '[]'::jsonb)::text AS "Value" FROM {table} row""";
            var rows = await source.Database.SqlQueryRaw<string>(select).SingleAsync();
            var insert = $"INSERT INTO {table} SELECT * FROM jsonb_populate_recordset(NULL::{table}, CAST({{0}} AS jsonb))";
            await target.Database.ExecuteSqlRawAsync(insert, rows);
        }
        foreach (var table in new[] { "environments", "applications", "manifest_revisions" }) await Copy(table);
        if (predecessor is "20261111200023_AddPlacementSelections" or "20261114015351_PrepareWorkloadConfiguration")
        {
            await Copy("provider_instances");
            await Copy("provider_configuration_revisions", " || jsonb_build_object('is_sealed', false)");
            await target.Database.ExecuteSqlRawAsync("UPDATE provider_configuration_revisions SET is_sealed = true");
            await Copy("placement_revisions");
        }
        await tx.CommitAsync();
    }
}
