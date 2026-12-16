using Haby.Domain;
using Haby.Tests;
using Xunit;

namespace Haby.Application.Tests;

public sealed class DesiredStateValueTests
{
    [Fact]
    public void Live_generation_environment_and_provider_revision_reject_invalid_values()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DeploymentGeneration.Create(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => DeploymentGeneration.Create(-1));
        foreach (var value in new[] { "", "Upper", "bad--key", "bad.key", new string('a', 65) })
            Assert.Throws<ArgumentException>(() => EnvironmentId.Create(value));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProviderConfigurationRevisionNumber.Create(0));
    }

    [Fact]
    public void Exact_provider_resolutions_reject_null_entries_and_identity()
    {
        var environment = EnvironmentRecordId.New();
        var inputs = DurableInputSamples.Create(environment, EnvironmentId.Create("pilot"),
            ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1)),
            ProviderAlias.Create("main"), ProviderInstanceId.New(), ProviderConfigurationRevisionNumber.Create(1),
            "sample.resource/v1", "database");
        var entry = Assert.Single(inputs.Providers.Entries.Values);
        var declaration = inputs.Providers.Declaration;

        Assert.Throws<ArgumentException>(() => new ExactProviderResolutionSet(declaration, environment, [null!]));
        Assert.Throws<ArgumentException>(() => new ExactProviderResolutionSet(declaration, environment, [entry with { Alias = null! }]));
        Assert.Throws<ArgumentException>(() => new ExactProviderResolutionSet(declaration, environment, [entry with { Instance = null! }]));
    }
}
