using Haby.Application;
using Haby.Domain;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

[Collection("Catalog database group")]
public sealed class ProtectedApplicationCredentialTests(CatalogServerFixture fixture) : CatalogTestCase(fixture)
{
    [Fact]
    public async Task Supported_unrelated_provider_revisions_do_not_block_import_schema_startup()
    {
        var connection = await CreateDatabaseAsync("unrelated_provider_");
        EnvironmentRecordId environment;
        ProviderInstanceId instance;
        var configuration = new SampleConfiguration("unrelated-target", "sample.impl/v1");
        await using (var arrange = Services(connection))
        {
            await using (var db = await arrange.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
                await db.GetService<IMigrator>().MigrateAsync("20261120122700_PersistResourceImportAuthority");
            environment = await arrange.GetRequiredService<ISecretStore>().CreateEnvironmentAsync(EnvironmentId.Create("pilot"), default);
            var providers = arrange.GetRequiredService<IProviderConfigurationStore>();
            instance = await providers.CreateInstanceAsync(environment, configuration, default);
            await providers.AddRevisionAsync(environment, instance, ProviderConfigurationRevisionNumber.Create(1), configuration, default);
        }
        await using (var act = Services(connection))
            await act.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        await using (var verify = Services(connection))
        {
            Assert.Equal(configuration, (await verify.GetRequiredService<IProviderConfigurationStore>().FindRevisionAsync<SampleConfiguration>(
                environment, instance, ProviderConfigurationRevisionNumber.Create(1), default))!.Configuration);
            await using var db = await verify.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Empty(await db.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
            Assert.Empty(await db.ProtectedApplicationCredentials.AsNoTracking().ToArrayAsync());
        }
    }
    private static ServiceProvider Services(string connection) => new ServiceCollection()
        .AddPostgreSqlManifestCatalog(connection).AddPostgreSqlPlaintextSecretStore()
        .AddPostgreSqlProviderConfigurationStore().AddSingleton<IProviderConfigurationCodec, SampleConfigurationCodec>().BuildServiceProvider();
}
