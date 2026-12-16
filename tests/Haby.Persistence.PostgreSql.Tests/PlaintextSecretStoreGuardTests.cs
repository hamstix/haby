using Haby.Domain;
using Haby.Persistence.PostgreSql;
using Xunit;

namespace Haby.Persistence.PostgreSql.Tests;

public sealed class PlaintextSecretStoreGuardTests
{
    [Fact]
    public async Task Unsupported_protection_format_fails_without_echoing_stored_metadata()
    {
        var storage = PostgreSqlSecretProtection.Plaintext;
        var scope = new Haby.Application.SecretProtectionContext.InstallationCheck(Guid.Empty);
        using var valid = await storage.UnprotectAsync(scope, "Plaintext", 1, [1], null, default);
        Assert.True(valid.CopyBytes().AsSpan().SequenceEqual(new byte[] { 1 }));

        foreach (var (format, version) in new[] { ("Unknown-sensitive-marker", 1), ("Plaintext", 2) })
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                storage.UnprotectAsync(scope, format, version, [1], null, default).AsTask());
            Assert.Equal("Unsupported stored secret protection format.", error.Message);
            Assert.DoesNotContain("sensitive-marker", error.ToString());
        }
    }

    [Fact]
    public async Task Null_arguments_are_rejected_before_storage_access()
    {
        var store = new PostgreSqlPlaintextSecretStore(null!);
        var environment = EnvironmentRecordId.New();
        var reference = new SecretRef(SecretId.New(), SecretVersionId.New());

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await store.CreateEnvironmentAsync(null!, default));
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await store.CreateAsync(null!, reference, [], default));
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await store.AddVersionAsync(environment, null!, [], default));
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await store.CreateAsync(new SecretDefinition(new SecretOwner.Environment(environment), SecretPurpose.ProviderAdministrator), reference, null!, default));
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await store.ResolveAsync(null!, reference, default));
    }
}
