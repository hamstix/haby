using System.Text;
using Haby.Application;
using Haby.Manifest;
using Xunit;

namespace Haby.Application.Tests;

public sealed class PostgreSqlManifestAdmissionTests
{
    private static readonly ManifestContractCatalog Catalog = new([PostgreSqlDatabaseContract.Definition], [], [], []);

    [Theory]
    [InlineData("\"bad-name\"")]
    [InlineData("\"Upper\"")]
    [InlineData("\"\"")]
    [InlineData("123")]
    public async Task Import_rejects_invalid_name_before_planning(string name)
    {
        var store = new InMemoryManifestImportStore();
        var import = new ImportApplicationManifest(store, Catalog, TimeProvider.System);
        Assert.IsType<ImportApplicationManifestResult.InvalidManifest>(await import.ExecuteAsync(Payload(name), "actor"));
        Assert.Empty(store.Revisions);
    }

    [Fact]
    public async Task Import_rejects_long_name_and_unknown_property()
    {
        var store = new InMemoryManifestImportStore();
        var import = new ImportApplicationManifest(store, Catalog, TimeProvider.System);
        Assert.IsType<ImportApplicationManifestResult.InvalidManifest>(await import.ExecuteAsync(
            Payload("\"" + new string('a', 64) + "\""), "actor"));
        var unknown = Encoding.UTF8.GetString(Payload("\"valid_name\""))
            .Replace("\"name\":\"valid_name\"", "\"name\":\"valid_name\",\"extra\":true", StringComparison.Ordinal);
        Assert.IsType<ImportApplicationManifestResult.InvalidManifest>(await import.ExecuteAsync(
            Encoding.UTF8.GetBytes(unknown), "actor"));
        Assert.Empty(store.Revisions);
    }

    private static byte[] Payload(string name) => Encoding.UTF8.GetBytes(
        "{\"applicationVersion\":\"1\",\"manifest\":{\"apiVersion\":\"haby.dev/v1alpha1\",\"kind\":\"Application\",\"metadata\":{\"id\":\"database-validation\"},\"spec\":{" +
        "\"resources\":{\"database\":{\"type\":\"postgresql.database/v1alpha1\",\"providerRef\":\"main\",\"properties\":{\"name\":" + name + "}}}}}}");
}
