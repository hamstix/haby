using System.Text;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

/// <summary>Historical migration refusal for a prior standalone private stage.</summary>
[Collection("Catalog database group")]
public sealed class OperatorImportRequestPersistenceTests(CatalogServerFixture fixture) : CatalogTestCase(fixture)
{
    private static async Task<PreparedResourceAcquisitionGroup> ArrangeHistoricalInput(string connection)
    {
        await using var services = Services(connection);
        var environment = await services.GetRequiredService<ISecretStore>().CreateEnvironmentAsync(EnvironmentId.Create("pilot"), default);
        var revision = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
            services.GetRequiredService<IManifestImportStore>(), new([PostgreSqlDatabaseContract.Definition, PostgreSqlApplicationLoginContract.Definition], [], [], []),
            TimeProvider.System).ExecuteAsync(PostgreSqlPairPlanningTests.Bytes(PostgreSqlPairPlanningTests.Example()), "manifest-author")).ManifestRevisionRef;
        var input = new DurableActionPayload("haby.postgresql.existing-pair/v1", """{"databaseResource":"db","loginResource":"app-login","databaseName":"existing_database","databaseOid":123,"loginName":"app_login","loginOid":124,"schema":"public","schemaOid":125,"publicSchemaOid":125}""");
        return new(Guid.NewGuid(), environment, revision, ManifestLocalId.Create("app-login"),
            new([new(ManifestLocalId.Create("db"), input), new(ManifestLocalId.Create("app-login"), input)]));
    }

    private static SecretMaterial Password() => new(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString() + ";existing"));

    [Fact]
    public async Task Superseded_private_stage_and_changeset_refuse_without_mutation()
    {
        var connection = await CreateDatabaseAsync("operator_upgrade_");
        await using (var previous = Services(connection))
        await using (var db = await previous.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            var migrations = db.Database.GetMigrations().ToArray();
            var current = Array.FindIndex(migrations, x => x.EndsWith("_PersistOperatorImportRequests", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(migrations[current - 1]);
        }
        var binding = await ArrangeHistoricalInput(connection);
        using var password = Password();
        var staged = new ProtectedCredentialReference(Guid.CreateVersion7(), new(SecretId.New(), SecretVersionId.New()));
        var environment = Guid.Parse(binding.Environment.ToString());
        var application = Guid.Parse(binding.Revision.ApplicationRecordId.ToString());
        var resource = binding.CredentialResource!.Value;
        var secret = Guid.Parse(staged.Reference.SecretId.ToString());
        var version = Guid.Parse(staged.Reference.SecretVersionId.ToString());
        var change = Guid.CreateVersion7();
        var intent = ResourceObservationInputsCodec.Encode(binding.Attach(staged));
        string[] previousMigrations;
        var created = DateTimeOffset.UtcNow;
        await using (var previous = Services(connection))
        await using (var historical = await previous.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            previousMigrations = (await historical.Database.GetAppliedMigrationsAsync()).ToArray();
            var material = password.CopyBytes();
            try
            {
                await historical.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO protected_application_credentials
                        (id, request_id, environment_record_id, application_record_id, resource_local_id, secret_id, version_id, material)
                    VALUES ({staged.Id}, {binding.GroupId}, {environment}, {application}, {resource}, {secret}, {version}, {material})
                    """);
            }
            finally { Array.Clear(material); }
            await historical.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO deployment_change_sets
                    (id, environment_record_id, application_record_id, revision_number, expected_absence, created_at, actor_id, import_intent_json)
                VALUES ({change}, {environment}, {application}, {binding.Revision.RevisionNumber.Value},
                    {true}, {created}, {"previous-operator"}, {intent})
                """);
        }
        await using (var migrate = Services(connection))
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => migrate.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync());
            Assert.Contains("fresh catalog", error.Message);
        }
        await using (var verify = Services(connection))
        {
            await using var db = await verify.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Equal(previousMigrations, (await db.Database.GetAppliedMigrationsAsync()).ToArray());
            await using var sql = new NpgsqlConnection(connection); await sql.OpenAsync();
            await using (var stage = new NpgsqlCommand("""
                SELECT id, request_id, environment_record_id, application_record_id, resource_local_id, secret_id, version_id, material
                FROM protected_application_credentials
                """, sql))
            await using (var saved = await stage.ExecuteReaderAsync())
            {
                Assert.True(await saved.ReadAsync());
                var material = password.CopyBytes();
                var stored = saved.GetFieldValue<byte[]>(7);
                try { Assert.True(material.AsSpan().SequenceEqual(stored), "Staged material changed."); }
                finally { Array.Clear(material); Array.Clear(stored); }
                Assert.Equal(staged.Id, saved.GetGuid(0));
                Assert.Equal(binding.GroupId, saved.GetGuid(1));
                Assert.Equal(environment, saved.GetGuid(2));
                Assert.Equal(application, saved.GetGuid(3));
                Assert.Equal(resource, saved.GetString(4));
                Assert.Equal(secret, saved.GetGuid(5));
                Assert.Equal(version, saved.GetGuid(6));
                Assert.False(await saved.ReadAsync());
            }
            await using var command = new NpgsqlCommand("SELECT id, actor_id, import_intent_json, created_at FROM deployment_change_sets", sql);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(change, reader.GetGuid(0));
            Assert.Equal("previous-operator", reader.GetString(1));
            Assert.Equal(intent, reader.GetString(2));
            Assert.Equal(created.ToUnixTimeMilliseconds(), reader.GetFieldValue<DateTimeOffset>(3).ToUnixTimeMilliseconds());
            Assert.False(await reader.ReadAsync());
            Assert.Empty(await db.Secrets.AsNoTracking().ToArrayAsync());
            Assert.Empty(await db.OperationOutputs.AsNoTracking().ToArrayAsync());
            await reader.DisposeAsync();
            Assert.Equal(true, await new NpgsqlCommand("SELECT to_regclass('public.operator_resource_import_requests') IS NULL AND to_regclass('public.resource_identity_claims') IS NULL", sql).ExecuteScalarAsync());
            Assert.Equal(0L, await new NpgsqlCommand("SELECT count(*) FROM resource_import_receipts", sql).ExecuteScalarAsync());
        }
    }

    private static ServiceProvider Services(string connection) => new ServiceCollection()
        .AddPostgreSqlManifestCatalog(connection).AddPostgreSqlPlaintextSecretStore().BuildServiceProvider();
}
