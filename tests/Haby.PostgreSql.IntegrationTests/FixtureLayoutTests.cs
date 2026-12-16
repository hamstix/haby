using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed class FixtureLayoutTests
{
    [Fact]
    public void Mixed_configuration_fixture_registers_exact_preflight_for_every_declared_Provider_without_io()
    {
        // Exercise the actual mixed fixture composition. No server/secret/API operation is invoked.
        using var services = ApplicationLoginScenario.Services("Host=127.0.0.1;Port=1;Database=not_opened;Username=fixture",
            full: true, access: true, internalActions: true);
        var registry = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<Haby.Application.ProviderPreflightRegistry>(services);
        Assert.IsType<Haby.PostgreSql.PostgreSqlPreflightHandler>(registry.Find(new(Haby.PostgreSql.PostgreSqlProviderConfigurationCodec.Kind,
            Haby.PostgreSql.PostgreSqlProviderConfigurationCodec.Shape, Haby.Application.PostgreSqlDatabaseCheckpointCapability.ImplementationId)));
        Assert.IsType<Haby.Tests.InternalKubernetesFixturePreflight>(registry.Find(new(Haby.Kubernetes.KubernetesProviderConfigurationCodec.Kind,
            Haby.Kubernetes.KubernetesProviderConfigurationCodec.Shape, Haby.Kubernetes.KubernetesProviderConfigurationCodec.Implementation)));
    }

    [Theory]
    [InlineData(null, 4, 2)]
    [InlineData(null, 2, 1)]
    [InlineData("3", 4, 3)]
    public void Heavy_Host_limit_respects_server_lanes(string? value, int servers, int expected) =>
        Assert.Equal(expected, PostgreSqlResources.ParseHost(value, servers));

    [Theory]
    [InlineData("0", 4)]
    [InlineData("4", 4)]
    [InlineData("", 4)]
    [InlineData("04", 8)]
    public void Invalid_heavy_Host_limit_is_refused(string value, int servers) =>
        Assert.Throws<InvalidOperationException>(() => PostgreSqlResources.ParseHost(value, servers));

    [Fact]
    public void Heavy_Host_fixture_classes_are_assigned_only_to_configured_lanes()
    {
        foreach (var type in typeof(PostgreSqlFixture).Assembly.GetTypes()
            .Where(t => t.GetInterfaces().Contains(typeof(IClassFixture<HostPostgreSqlFixture>))))
        {
            Assert.Contains(type.Name, PostgreSqlCollections.HeavyHostClasses);
            Assert.InRange(PostgreSqlCollections.Lane(type.Name, 4, 1), 0, 0);
            Assert.InRange(PostgreSqlCollections.Lane(type.Name, 4, 2), 0, 1);
        }
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData("2", 2)]
    [InlineData("8", 8)]
    public void Server_bound_accepts_only_supported_explicit_values(string? value, int expected) => Assert.Equal(expected, PostgreSqlResources.Parse(value));

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("9")]
    [InlineData("04")]
    [InlineData("PROTECTED-invalid")]
    public void Invalid_bound_is_refused_without_echoing_its_value(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => PostgreSqlResources.Parse(value));
        Assert.Equal("HABY_TEST_POSTGRESQL_SERVERS must be an integer from 2 through 8.", error.Message);
    }

    [Fact]
    public void Catalog_candidates_do_not_allocate_one_server_per_class()
    {
        foreach (var type in new[] { typeof(ManifestCatalogPersistenceTests), typeof(ConfigurationProfilePersistenceTests),
            typeof(AdministrativeSecretTests), typeof(PlaintextSecretStoreTests), typeof(PlacementRevisionPersistenceTests) })
        {
            Assert.DoesNotContain(typeof(IClassFixture<PostgreSqlFixture>), type.GetInterfaces());
            Assert.True(typeof(CatalogTestCase).IsAssignableFrom(type));
            var collection = type.GetCustomAttributesData().Single(a => a.AttributeType == typeof(CollectionAttribute));
            Assert.Equal("Catalog database group", collection.ConstructorArguments[0].Value);
        }
    }

    [Fact]
    public void Every_nonexclusive_owned_fixture_has_a_bounded_lane()
    {
        var exclusive = new[] { typeof(ApplicationLoginLoggingTests), typeof(ProviderAliasTests),
            typeof(ProviderPreflightCompatibilityTests), typeof(OperatorProviderAccessTests), typeof(PostgreSqlPairImportTests) };
        // The import fixture changes server logging and shares the existing exclusive collection.
        Assert.Equal("Login logging isolated", typeof(PostgreSqlPairImportTests).GetCustomAttributesData()
            .Single(a => a.AttributeType == typeof(CollectionAttribute)).ConstructorArguments[0].Value);
        foreach (var type in typeof(PostgreSqlFixture).Assembly.GetTypes()
            .Where(t => (t.GetInterfaces().Contains(typeof(IClassFixture<PostgreSqlFixture>)) ||
                t.GetInterfaces().Contains(typeof(IClassFixture<HostPostgreSqlFixture>))) && !exclusive.Contains(t)))
            Assert.Contains(type.Name, PostgreSqlCollections.OwnedClasses);
    }

    [Fact]
    public void Catalog_labels_do_not_make_role_effects_eligible_for_reuse()
    {
        foreach (var type in new[] { typeof(PostgreSqlPairPersistenceTests), typeof(GeneratedCredentialSlotTests), typeof(ProviderConfigurationStoreTests) })
            Assert.Contains(typeof(IClassFixture<PostgreSqlFixture>), type.GetInterfaces());
    }
}
