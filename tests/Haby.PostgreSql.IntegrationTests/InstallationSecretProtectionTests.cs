using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Configuration.Contracts;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

[Collection("Catalog database group")]
public sealed class InstallationSecretProtectionTests(CatalogServerFixture fixture) : CatalogTestCase(fixture)
{
    [Fact]
    public async Task MasterKey_Host_protects_administrative_material_before_storage()
    {
        var connection = await CreateDatabaseAsync("installation_protection_");
        var keyFile = Path.Combine(Path.GetTempPath(), "haby-protection-test-" + Guid.NewGuid().ToString("N"));
        var key = RandomNumberGenerator.GetBytes(32);
        var canary = "synthetic-master-key-storage-canary"u8.ToArray();
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var file = new FileStream(keyFile, options)) await file.WriteAsync(key);
            await using var host = await OperatorHostApplication.BuildMigratedAsync([
                "--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0",
                "--Haby:SecretProtection:Mode=MasterKey", "--Haby:SecretProtection:MasterKeyFile=" + keyFile]);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            var created = await client.CreateEnvironmentAsync(new() { Name = "pilot" });
            Assert.Equal(EnvironmentStatus.Created, created.Status);
            var environment = EnvironmentRecordId.Parse(created.Environment.RecordId);
            var store = host.Services.GetRequiredService<ISecretStore>();
            foreach (var (name, purpose) in new[]
            {
                ("fixture-provider-admin", SecretPurpose.ProviderAdministrator),
                ("fixture-configuration", SecretPurpose.Configuration),
                ("fixture-shared", SecretPurpose.SharedApplicationCredential),
            })
            {
                var reference = await CreateAsync(client, name, canary, purpose.ToString());
                using var material = await store.ResolveBoundedAsync(
                    new(new SecretOwner.Environment(environment), purpose), reference, canary.Length, default);
                Assert.NotNull(material);
                var decoded = material.CopyBytes();
                try { Assert.True(CryptographicOperations.FixedTimeEquals(decoded, canary)); }
                finally { CryptographicOperations.ZeroMemory(decoded); }
            }

            await using var db = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            var stored = await db.SecretPayloads.AsNoTracking().ToArrayAsync();
            Assert.Equal(3, stored.Length);
            try
            {
                Assert.All(stored, row => Assert.False(row.Bytes.AsSpan().IndexOf(canary) >= 0, "MasterKey payload contained the clear canary."));
            }
            finally { foreach (var row in stored) CryptographicOperations.ZeroMemory(row.Bytes); }
            await host.StopAsync();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(canary);
            File.Delete(keyFile);
        }
    }

    [Fact]
    public async Task Earlier_MasterKey_backup_restores_authorized_reads_and_fresh_writes_with_the_same_root()
    {
        var source = await CreateDatabaseAsync("protection_original_");
        var restored = await CreateDatabaseAsync("protection_restored_");
        var temp = Path.Combine(Path.GetTempPath(), "haby-protection-key-" + Guid.NewGuid().ToString("N"));
        var root = temp + "-original";
        var backupRoot = temp + "-backup";
        var wrongRoot = temp + "-wrong";
        var directory = "/tmp/haby-protection-backup-" + Guid.NewGuid().ToString("N");
        var archive = directory + "/catalog.dump";
        var before = "synthetic-before-backup"u8.ToArray();
        var intervening = "synthetic-after-backup"u8.ToArray();
        var resumed = "synthetic-after-restore"u8.ToArray();
        var createdDirectory = false;
        try
        {
            await WriteKeyAsync(root);
            await WriteKeyAsync(backupRoot, root);
            await WriteKeyAsync(wrongRoot);
            await fixture.RunClientUtilityAsync("mkdir", "-m", "700", directory);
            createdDirectory = true;
            SecretRef first;
            EnvironmentRecordId environment;
            byte[] originalEpoch;
            await using (var original = await OperatorHostApplication.BuildMigratedAsync(Arguments(source, root)))
            {
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(original);
                using var channel = GrpcChannel.ForAddress(original.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                var reply = await client.CreateEnvironmentAsync(new() { Name = "pilot" });
                Assert.Equal(EnvironmentStatus.Created, reply.Status);
                environment = EnvironmentRecordId.Parse(reply.Environment.RecordId);
                first = await CreateAsync(client, "before-backup", before);
                originalEpoch = await StoredEpochAsync(original.Services, first, before);
                await fixture.RunClientUtilityAsync("pg_dump", "-U", "postgres", "--format=custom", "--file=" + archive,
                    "--dbname=" + new NpgsqlConnectionStringBuilder(source).Database);
                var later = await CreateAsync(client, "after-backup", intervening);
                Assert.Equal(originalEpoch, await StoredEpochAsync(original.Services, later, intervening));
                await ReadAsync(original.Services, environment, later, intervening);
                await original.StopAsync();
            }
            // The original Host is fully disposed. The replacement only has the separately copied key and older database archive.
            File.Delete(root);
            await fixture.RunClientUtilityAsync("pg_restore", "-U", "postgres", "--exit-on-error", "--no-owner", "--no-privileges",
                "--dbname=" + new NpgsqlConnectionStringBuilder(restored).Database, archive);
            await Assert.ThrowsAsync<InvalidOperationException>(() => OperatorHostApplication.BuildMigratedAsync(Arguments(restored, wrongRoot)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => OperatorHostApplication.BuildMigratedAsync(Arguments(restored, null)));

            SecretRef written;
            await using (var replacement = await OperatorHostApplication.BuildMigratedAsync(Arguments(restored, backupRoot)))
            {
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(replacement);
                using var channel = GrpcChannel.ForAddress(replacement.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                await using (var catalog = await replacement.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
                {
                    Assert.Equal(1, await catalog.SecretPayloads.CountAsync());
                    await Assert.ThrowsAsync<PostgresException>(() =>
                        catalog.Database.ExecuteSqlRawAsync("TRUNCATE TABLE secret_protection_policy"));
                    var firstVersion = Guid.Parse(first.SecretVersionId.ToString());
                    var secret = Guid.Parse(first.SecretId.ToString());
                    var rejected = await Assert.ThrowsAsync<PostgresException>(() => catalog.Database.ExecuteSqlInterpolatedAsync(
                        $"INSERT INTO secret_versions (id, secret_id, number, protection_format, format_version) VALUES ({Guid.CreateVersion7()}, {secret}, 2, 'Plaintext', 1)"));
                    Assert.Equal("Secret protection policy mismatch", rejected.MessageText);
                    Assert.True(await catalog.SecretVersions.AsNoTracking().AnyAsync(x => x.Id == firstVersion));
                }
                Assert.Equal(originalEpoch, await StoredEpochAsync(replacement.Services, first, before));
                await ReadAsync(replacement.Services, environment, first, before);
                written = await CreateAsync(client, "after-restore", resumed);
                var replacementEpoch = await StoredEpochAsync(replacement.Services, written, resumed);
                Assert.False(originalEpoch.AsSpan().SequenceEqual(replacementEpoch));
                await ReadAsync(replacement.Services, environment, written, resumed);
                await replacement.StopAsync();
            }
            await using (var restarted = await OperatorHostApplication.BuildMigratedAsync(Arguments(restored, backupRoot)))
            {
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
                await ReadAsync(restarted.Services, environment, first, before);
                await ReadAsync(restarted.Services, environment, written, resumed);
                await restarted.StopAsync();
            }
        }
        finally
        {
            foreach (var bytes in new[] { before, intervening, resumed }) CryptographicOperations.ZeroMemory(bytes);
            foreach (var path in new[] { root, backupRoot, wrongRoot }) File.Delete(path);
            if (createdDirectory)
            {
                try
                {
                    await fixture.RunClientUtilityAsync("rm", "-f", archive);
                    await fixture.RunClientUtilityAsync("rmdir", directory);
                }
                catch { PostgreSqlResources.CleanupFailed(); throw; }
            }
        }
    }

    [Fact]
    public async Task Earlier_Plaintext_catalog_preserves_its_bytes_and_refuses_MasterKey_activation()
    {
        var connection = await CreateDatabaseAsync("previous_protection_");
        var keyFile = Path.Combine(Path.GetTempPath(), "haby-upgrade-key-" + Guid.NewGuid().ToString("N"));
        var environment = EnvironmentRecordId.New();
        var reference = new SecretRef(SecretId.New(), SecretVersionId.New());
        var environmentId = Guid.Parse(environment.ToString());
        var secret = Guid.Parse(reference.SecretId.ToString());
        var version = Guid.Parse(reference.SecretVersionId.ToString());
        var clear = "synthetic-legacy-plaintext"u8.ToArray();
        const string previous = "20261216161927_AddDeveloperConfigurationAccess";
        var options = new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(connection).Options;
        try
        {
            await using (var arrange = new ManifestCatalogDbContext(options))
            {
                await arrange.GetService<IMigrator>().MigrateAsync(previous);
                await arrange.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO environments (id, environment_id) VALUES ({environmentId}, 'pilot')");
                await arrange.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO secrets (id, environment_record_id, owner, purpose, sensitivity, content_type, storage_backend, ownership_policy) VALUES ({secret}, {environmentId}, 'Environment', 'ProviderAdministrator', 'Credential', 'application/octet-stream', 'PostgreSqlPlaintext', 'Managed')");
                await arrange.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO secret_versions (id, secret_id, number, protection_format, format_version) VALUES ({version}, {secret}, 1, 'Plaintext', 1)");
                await arrange.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO secret_payloads (secret_version_id, bytes) VALUES ({version}, {clear})");
                await arrange.Database.ExecuteSqlInterpolatedAsync($"UPDATE secrets SET current_version_id = {version} WHERE id = {secret}");
            }
            await WriteKeyAsync(keyFile);
            await Assert.ThrowsAsync<InvalidOperationException>(() => OperatorHostApplication.BuildMigratedAsync(Arguments(connection, keyFile)));
            await using (var previousSchema = new ManifestCatalogDbContext(options))
                Assert.Equal(previous, (await previousSchema.Database.GetAppliedMigrationsAsync()).Last());
            await using (var upgraded = await OperatorHostApplication.BuildMigratedAsync(Arguments(connection, null)))
            {
                await ReadAsync(upgraded.Services, environment, reference, clear);
                await using var catalog = await upgraded.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                var stored = await catalog.SecretPayloads.AsNoTracking().SingleAsync();
                try { Assert.True(stored.Bytes.AsSpan().SequenceEqual(clear)); }
                finally { CryptographicOperations.ZeroMemory(stored.Bytes); }
                Assert.Equal("Plaintext", (await catalog.SecretProtectionPolicies.AsNoTracking().SingleAsync()).Mode);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => OperatorHostApplication.BuildMigratedAsync(Arguments(connection, keyFile)));
            await using (var restarted = await OperatorHostApplication.BuildMigratedAsync(Arguments(connection, null)))
                await ReadAsync(restarted.Services, environment, reference, clear);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            File.Delete(keyFile);
        }
    }

    [Fact]
    public async Task Composed_authenticated_format_is_pinned_and_stock_protector_cannot_replace_it()
    {
        var connection = await CreateDatabaseAsync("composed_protection_");
        var file = Path.Combine(Path.GetTempPath(), "haby-alternate-format-" + Guid.NewGuid().ToString("N"));
        var key = RandomNumberGenerator.GetBytes(32);
        var clear = "synthetic-alternate-format"u8.ToArray();
        var arguments = Arguments(connection, null);
        arguments[^1] = "--Haby:SecretProtection:Mode=MasterKey";
        long invocation = 0;
        void Register(IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration) =>
            services.AddSingleton<ISecretProtector>(provider =>
            {
                Assert.Same(configuration, provider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>());
                return new TestChaChaProtector(key, () => Interlocked.Increment(ref invocation));
            });
        try
        {
            SecretRef reference;
            EnvironmentRecordId environment;
            await using (var host = await OperatorHostApplication.BuildComposedMigratedAsync(arguments, Register))
            {
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                using var channel = GrpcChannel.ForAddress(host.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                var created = await client.CreateEnvironmentAsync(new() { Name = "pilot" });
                Assert.Equal(EnvironmentStatus.Created, created.Status);
                environment = EnvironmentRecordId.Parse(created.Environment.RecordId);
                reference = await CreateAsync(client, "alternate-format", clear);
                await using var catalog = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                Assert.Equal(TestChaChaProtector.AlternateFormat, (await catalog.SecretVersions.AsNoTracking().SingleAsync()).ProtectionFormat);
                var stored = await catalog.SecretPayloads.AsNoTracking().SingleAsync();
                Assert.False(stored.Bytes.AsSpan().IndexOf(clear) >= 0);
                await host.StopAsync();
            }
            await WriteKeyAsync(file);
            await Assert.ThrowsAsync<InvalidOperationException>(() => OperatorHostApplication.BuildMigratedAsync(Arguments(connection, file)));
            var issuer = new[] { arguments[0], arguments[^1], "--token-stdout", "--display-name", "composed issuance" };
            using var refused = new StringWriter();
            using var refusedError = new StringWriter();
            Assert.Equal(2, await LocalOperatorIssuance.RunAsync(
                [.. issuer, "--Haby:SecretProtection:MasterKeyFile=" + file], refused, refusedError));
            var otherKey = RandomNumberGenerator.GetBytes(32);
            try
            {
                using var wrong = new TestChaChaProtector(otherKey, () => throw new InvalidOperationException());
                Assert.Equal(2, await LocalOperatorIssuance.RunComposedAsync(issuer, refused, refusedError,
                    (services, _) => services.AddSingleton<ISecretProtector>(wrong)));
            }
            finally { CryptographicOperations.ZeroMemory(otherKey); }
            Assert.Empty(refused.ToString());
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(0, await LocalOperatorIssuance.RunComposedAsync(issuer, output, error, Register));
            var credential = output.ToString().TrimEnd();
            Assert.True(credential.Length > 0 && !error.ToString().Contains(credential, StringComparison.Ordinal));
            await using (var restart = await OperatorHostApplication.BuildComposedMigratedAsync(arguments, Register))
            {
                await ReadAsync(restart.Services, environment, reference, clear);
                await using var catalog = await restart.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                var grant = await catalog.OperatorAccess.AsNoTracking().SingleAsync(row => row.DisplayName == "composed issuance");
                Assert.True(OperatorCredential.Verify(credential, grant.CredentialHash));
                Assert.Equal(2, await catalog.OperatorAccess.CountAsync());
                Assert.Equal(1, await catalog.SecretPayloads.CountAsync());
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(clear);
            File.Delete(file);
        }
    }

    [Fact]
    public async Task MasterKey_generated_metadata_needs_no_payload_access_and_material_checks_exact_scope()
    {
        var connection = await CreateDatabaseAsync("protected_generated_");
        var keyFile = Path.Combine(Path.GetTempPath(), "haby-generated-protection-" + Guid.NewGuid().ToString("N"));
        var arguments = Arguments(connection, keyFile);
        var role = "protected_metadata_" + Guid.NewGuid().ToString("N");
        byte[]? first = null;
        try
        {
            await WriteKeyAsync(keyFile);
            SecretRef reference;
            GeneratedCredentialSlot slot;
            await using (var host = await OperatorHostApplication.BuildMigratedAsync(arguments))
            {
                var store = host.Services.GetRequiredService<ISecretStore>();
                var environment = await store.CreateEnvironmentAsync(EnvironmentId.Create("pilot"), default);
                var app = ApplicationRecordId.New();
                slot = new(new(environment, app, ManifestLocalId.Create("login")), GeneratedCredentialSlot.ApplicationPassword);
                var factory = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
                await using (var arrange = await factory.CreateDbContextAsync())
                {
                    arrange.Applications.Add(new() { Id = Guid.Parse(app.ToString()), ApplicationId = "protected-generated" });
                    await arrange.SaveChangesAsync();
                }
                var slots = host.Services.GetRequiredService<IGeneratedCredentialSlots>();
                var created = await slots.GetOrCreateAsync(slot, GeneratedCredentialSlot.RandomPasswordV1, default);
                Assert.Equal(GeneratedCredentialOutcome.Created, created.Outcome);
                reference = Assert.IsType<SecretRef>(created.Reference);
                var definition = new SecretDefinition(new SecretOwner.Resource(slot.Owner), SecretPurpose.ApplicationLogin);
                using (var resolved = await store.ResolveAsync(definition, reference, default))
                {
                    Assert.NotNull(resolved);
                    first = resolved.CopyBytes();
                }
                Assert.Equal(43, first.Length);
                await using var catalog = await factory.CreateDbContextAsync();
                var stored = await catalog.SecretPayloads.AsNoTracking().SingleAsync();
                var policy = await catalog.SecretProtectionPolicies.AsNoTracking().SingleAsync();
                var protection = host.Services.GetRequiredService<ISecretProtector>();
                var scope = new SecretProtectionContext.Permanent(policy.Installation, definition, reference);
                var payload = new ProtectedPayload(protection.FormatId, protection.FormatVersion, stored.Bytes);
                Assert.False(stored.Bytes.AsSpan().IndexOf(first) >= 0);
                await Assert.ThrowsAsync<InvalidDataException>(() => protection.UnprotectAsync(scope with { Installation = Guid.NewGuid() }, payload, default).AsTask());
                await Assert.ThrowsAsync<InvalidDataException>(() => protection.UnprotectAsync(scope with { Reference = new(reference.SecretId, SecretVersionId.New()) }, payload, default).AsTask());
                await Assert.ThrowsAsync<InvalidDataException>(() => protection.UnprotectAsync(scope, payload with { FormatVersion = 2 }, default).AsTask());
                foreach (var offset in new[] { 0, 32, 44, stored.Bytes.Length - 1 })
                {
                    stored.Bytes[offset] ^= 1;
                    await Assert.ThrowsAsync<InvalidDataException>(() => protection.UnprotectAsync(scope, payload, default).AsTask());
                    stored.Bytes[offset] ^= 1;
                }
                await catalog.Database.OpenConnectionAsync();
                var connectionForRole = (NpgsqlConnection)catalog.Database.GetDbConnection();
                async Task CommandAsync(string statement)
                {
                    await using var command = new NpgsqlCommand(statement, connectionForRole);
                    await command.ExecuteNonQueryAsync();
                }
                // The identifier is a fixed prefix and a fixture-generated hexadecimal GUID.
                await CommandAsync("CREATE ROLE " + role + " NOLOGIN");
                try
                {
                    await CommandAsync("GRANT USAGE ON SCHEMA public TO " + role);
                    await CommandAsync("GRANT SELECT ON environments, applications, generated_credential_slots, generated_credential_creation_audits, secrets, secret_versions TO " + role);
                    await CommandAsync("SET ROLE " + role);
                    var canReadPayload = await catalog.Database.SqlQuery<bool>($"""
                        SELECT has_table_privilege(current_user, 'secret_payloads', 'SELECT') AS "Value"
                        """).SingleAsync();
                    Assert.False(canReadPayload);
                    var metadata = await PostgreSqlGeneratedCredentialSlots.ReadAuthenticationOriginMetadataAsync(catalog, slot, GeneratedCredentialSlot.RandomPasswordV1, default);
                    Assert.Equal(new(GeneratedCredentialOutcome.Existing, reference), metadata);
                }
                finally
                {
                    await CommandAsync("RESET ROLE");
                    await CommandAsync("REVOKE SELECT ON environments, applications, generated_credential_slots, generated_credential_creation_audits, secrets, secret_versions FROM " + role);
                    await CommandAsync("REVOKE USAGE ON SCHEMA public FROM " + role);
                    await CommandAsync("DROP ROLE " + role);
                }
            }
            await using (var restart = await OperatorHostApplication.BuildMigratedAsync(arguments))
            {
                var slots = restart.Services.GetRequiredService<IGeneratedCredentialSlots>();
                Assert.Equal(new(GeneratedCredentialOutcome.Existing, reference),
                    await slots.GetOrCreateAsync(slot, GeneratedCredentialSlot.RandomPasswordV1, default));
                var definition = new SecretDefinition(new SecretOwner.Resource(slot.Owner), SecretPurpose.ApplicationLogin);
                var store = restart.Services.GetRequiredService<ISecretStore>();
                using var resolved = await store.ResolveBoundedAsync(definition, reference, first.Length, default);
                Assert.NotNull(resolved);
                var again = resolved.CopyBytes();
                try { Assert.True(CryptographicOperations.FixedTimeEquals(first, again)); }
                finally { CryptographicOperations.ZeroMemory(again); }
            }
        }
        finally
        {
            if (first is not null) CryptographicOperations.ZeroMemory(first);
            File.Delete(keyFile);
        }
    }

    [Fact]
    public async Task Local_issuance_honors_the_installed_mode_and_stores_only_the_operator_verifier()
    {
        var connection = await CreateDatabaseAsync("protected_local_issuer_");
        var keyFile = Path.Combine(Path.GetTempPath(), "haby-issuance-protection-" + Guid.NewGuid().ToString("N"));
        try
        {
            await WriteKeyAsync(keyFile);
            await using (await OperatorHostApplication.BuildMigratedAsync(Arguments(connection, keyFile))) { }
            var connectionOption = "--Haby:PostgreSql:ConnectionString=" + connection;
            using var refused = new StringWriter();
            using var refusedError = new StringWriter();
            Assert.Equal(2, await LocalOperatorIssuance.RunAsync([connectionOption, "--token-stdout"], refused, refusedError));
            Assert.Empty(refused.ToString());
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(0, await LocalOperatorIssuance.RunAsync(
                [connectionOption, "--Haby:SecretProtection:Mode=MasterKey", "--Haby:SecretProtection:MasterKeyFile=" + keyFile, "--token-stdout"],
                output, error));
            var token = output.ToString().TrimEnd();
            Assert.True(token.Length > 0 && !error.ToString().Contains(token, StringComparison.Ordinal));
            await using var restart = await OperatorHostApplication.BuildMigratedAsync(Arguments(connection, keyFile));
            await using var catalog = await restart.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            var issued = await catalog.OperatorAccess.AsNoTracking().SingleAsync();
            Assert.True(OperatorCredential.Verify(token, issued.CredentialHash));
            Assert.Equal(LocalOperatorIssuance.LocalActor, issued.Actor);
            Assert.Empty(await catalog.SecretPayloads.ToArrayAsync());
        }
        finally { File.Delete(keyFile); }
    }

    private sealed class TestChaChaProtector(byte[] key, Func<long> reserveInvocation) : ISecretProtector, IDisposable
    {
        private readonly ChaCha20Poly1305 cipher = new(key);
        public const string AlternateFormat = "test-chacha20poly1305";
        public string FormatId => AlternateFormat;
        public int FormatVersion => 1;

        public ValueTask<ProtectedPayload> ProtectAsync(SecretProtectionContext context, SecretMaterial material, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var clear = material.CopyBytes();
            try
            {
                var bytes = new byte[28 + clear.Length];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(4, 8), reserveInvocation());
                cipher.Encrypt(bytes.AsSpan(0, 12), clear, bytes.AsSpan(28), bytes.AsSpan(12, 16), Scope(context));
                return ValueTask.FromResult(new ProtectedPayload(FormatId, FormatVersion, bytes));
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }

        public ValueTask<SecretMaterial> UnprotectAsync(SecretProtectionContext context, ProtectedPayload payload, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var bytes = payload.Bytes;
            if (payload.FormatId != FormatId || payload.FormatVersion != FormatVersion || bytes.Length <= 28) throw new InvalidDataException();
            var clear = new byte[bytes.Length - 28];
            try
            {
                cipher.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), clear, Scope(context));
                return ValueTask.FromResult(new SecretMaterial(clear));
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }

        private static byte[] Scope(SecretProtectionContext scope) => scope switch
        {
            SecretProtectionContext.InstallationCheck => Encoding.UTF8.GetBytes($"test-chacha/v1/check/{scope.Installation:N}"),
            SecretProtectionContext.Permanent { Definition: { Owner: SecretOwner.Environment } } value =>
                Encoding.UTF8.GetBytes($"test-chacha/v1/value/{scope.Installation:N}/{value.Definition.Environment}/{value.Definition.Purpose}/{value.Reference.SecretId}/{value.Reference.SecretVersionId}"),
            _ => throw new InvalidDataException(),
        };

        public void Dispose() => cipher.Dispose();
    }

    internal static string[] Arguments(string connection, string? key) =>
    [
        "--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0",
        .. (key is null ? new[] { "--Haby:SecretProtection:Mode=Plaintext" } :
            new[] { "--Haby:SecretProtection:Mode=MasterKey", "--Haby:SecretProtection:MasterKeyFile=" + key })
    ];

    internal static async Task WriteKeyAsync(string path, string? copy = null)
    {
        var key = copy is null ? RandomNumberGenerator.GetBytes(32) : await File.ReadAllBytesAsync(copy);
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var file = new FileStream(path, options);
            await file.WriteAsync(key);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static async Task<SecretRef> CreateAsync(ManifestOperator.ManifestOperatorClient client, string name, byte[] canary,
        string purpose = "")
    {
        var accepted = await client.CreateSecretAsync(new()
        {
            Environment = "pilot",
            Name = name,
            RequestId = Guid.NewGuid().ToString("D"),
            Material = ByteString.CopyFrom(canary),
            Purpose = purpose,
        });
        Assert.Equal(SecretStatus.Created, accepted.Status);
        return new(SecretId.Parse(accepted.Secret.SecretId), SecretVersionId.Parse(Assert.Single(accepted.Secret.Versions).VersionId));
    }

    private static async Task ReadAsync(IServiceProvider services, EnvironmentRecordId environment, SecretRef reference, byte[] expected)
    {
        var definition = new SecretDefinition(new SecretOwner.Environment(environment), SecretPurpose.ProviderAdministrator);
        var store = services.GetRequiredService<ISecretStore>();
        using var material = await store.ResolveBoundedAsync(definition, reference, expected.Length, default);
        Assert.NotNull(material);
        var clear = material.CopyBytes();
        try { Assert.True(CryptographicOperations.FixedTimeEquals(clear, expected)); }
        finally { CryptographicOperations.ZeroMemory(clear); }
        Assert.Null(await store.ResolveAsync(definition with { Purpose = SecretPurpose.Configuration }, reference, default));
    }

    private static async Task<byte[]> StoredEpochAsync(IServiceProvider services, SecretRef reference, byte[] clear)
    {
        await using var catalog = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var version = Guid.Parse(reference.SecretVersionId.ToString());
        var payload = await catalog.SecretPayloads.AsNoTracking().SingleAsync(x => x.SecretVersionId == version);
        try
        {
            Assert.False(payload.Bytes.AsSpan().IndexOf(clear) >= 0, "MasterKey payload contained the clear canary.");
            return payload.Bytes.AsSpan(0, 32).ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(payload.Bytes); }
    }

}

public sealed partial class PostgreSqlPairImportTests
{
    [Fact]
    public async Task MasterKey_promotes_an_exact_protected_Import_and_delivers_only_after_confirmation()
    {
        var pair = await ExistingPair();
        await using var passwordGuard = await PasswordGuard(pair);
        var before = await Snapshot(pair);
        var catalogName = "protected_pair_" + Guid.NewGuid().ToString("N");
        databases.Add(catalogName);
        await Sql(Control(), $"CREATE DATABASE \"{catalogName}\"");
        var catalog = new NpgsqlConnectionStringBuilder(Control()) { Database = catalogName }.ConnectionString;
        var keyFile = Path.Combine(Path.GetTempPath(), "haby-import-protection-" + Guid.NewGuid().ToString("N"));
        var arguments = InstallationSecretProtectionTests.Arguments(catalog, keyFile);
        var clear = Encoding.UTF8.GetBytes(pair.Password);
        try
        {
            await InstallationSecretProtectionTests.WriteKeyAsync(keyFile);
            const string applicationName = "protected-pair";
            EnvironmentRecordId environment;
            ManagedResourceKey owner;
            ProtectedCredentialReference reference;
            byte[] candidateCipher;
            GenerationRequest generation;
            await using (var host = await OperatorHostApplication.BuildMigratedAsync(arguments))
            {
                environment = await SeedPublicImportProvider(host.Services, PostgreSqlTransportMode.Disable);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                using var channel = GrpcChannel.ForAddress(host.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                var revision = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFrom(PostgreSqlPairPlanningTests.Bytes(Declaration(applicationName))) });
                Assert.Equal(ImportReply.OutcomeOneofCase.Created, revision.OutcomeCase);
                owner = new(environment, ApplicationRecordId.Parse(revision.Created.Revision.Reference.ApplicationRecordId), ManifestLocalId.Create("app-login"));
                var request = DirectImportPlan(revision.Created.Revision.Reference, pair);
                PlanningReply planned;
                try { planned = await client.CreatePlanAsync(request); }
                finally { request.Acquisitions.ProtectedInputs.Clear(); }
                Assert.Equal(PlanningStatus.Planned, planned.Status);
                var factory = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
                await using (var read = await factory.CreateDbContextAsync())
                {
                    var candidate = await read.ProtectedApplicationCredentials.AsNoTracking().SingleAsync();
                    Assert.Equal(Guid.Parse(planned.Plan.PlanId), candidate.CandidatePlan);
                    Assert.Equal("application-password", candidate.InputSlot);
                    Assert.Equal("haby-aes256gcm-epoch", candidate.ProtectionFormat);
                    Assert.False(candidate.Material.AsSpan().IndexOf(clear) >= 0);
                    candidateCipher = candidate.Material;
                    reference = PostgreSqlProtectedApplicationCredentialIntake.Reference(candidate);
                    var protection = host.Services.GetRequiredService<ISecretProtector>();
                    var scope = Assert.IsType<SecretProtectionContext.PlanCandidate>(read.SecretProtection.Candidate(candidate));
                    var protectedValue = new ProtectedPayload(candidate.ProtectionFormat, candidate.FormatVersion, candidateCipher);
                    await Assert.ThrowsAsync<InvalidDataException>(() => protection.UnprotectAsync(
                        scope with { Plan = DeploymentPlanId.New() }, protectedValue, default).AsTask());
                    await Assert.ThrowsAsync<InvalidDataException>(() => protection.UnprotectAsync(
                        scope with { InputSlot = ManifestLocalId.Create("wrong-slot") }, protectedValue, default).AsTask());
                    Assert.Empty(await read.ProtectedCredentialOwners.ToArrayAsync());
                }
                var credential = host.Services.GetRequiredService<IApplicationCredentialReader>();
                var intake = host.Services.GetRequiredService<IProtectedApplicationCredentialIntake>();
                Assert.Null(await intake.ResolveStagedAsync(reference, owner, default));
                Assert.Null(await credential.FindAsync(owner, reference.Reference, default));
                var commit = await client.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, commit.Status);
                generation = new() { DeploymentId = commit.Commit.DeploymentId, Generation = commit.Commit.Generation };
                Assert.Null(await credential.FindAsync(owner, reference.Reference, default));
                using (var accepted = await intake.ResolveStagedAsync(reference, owner, default)) Assert.NotNull(accepted);
                await host.StopAsync();
            }
            await using (var restart = await OperatorHostApplication.BuildMigratedAsync(arguments))
            {
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(restart);
                using var channel = GrpcChannel.ForAddress(restart.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                var executed = await client.ExecuteGenerationAsync(generation);
                Assert.Equal(GenerationExecutionStatus.Succeeded, executed.Status);
                var reader = restart.Services.GetRequiredService<IApplicationCredentialReader>();
                Assert.Null(await reader.FindAsync(owner with { ResourceLocalId = ManifestLocalId.Create("foreign") }, reference.Reference, default));
                var accepted = await reader.FindAsync(owner, reference.Reference, default);
                Assert.NotNull(accepted);
                Assert.Equal(ApplicationCredentialProvenance.Imported, accepted.Provenance);
                await using (var verify = await restart.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
                {
                    var staged = await verify.ProtectedApplicationCredentials.AsNoTracking().SingleAsync();
                    Assert.Equal(candidateCipher, staged.Material);
                    Assert.NotNull(staged.ConfirmedReceipt);
                    var result = await verify.SecretPayloads.AsNoTracking()
                        .SingleAsync(row => row.SecretVersionId == Guid.Parse(reference.Reference.SecretVersionId.ToString()));
                    Assert.False(result.Bytes.AsSpan().IndexOf(clear) >= 0);
                    Assert.False(result.Bytes.AsSpan().SequenceEqual(candidateCipher));
                    Assert.Equal(generation.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                }
                var selector = new ConfigurationDocumentRequest
                {
                    Environment = "pilot",
                    ApplicationId = applicationName,
                    ComponentId = "worker",
                    DocumentId = "settings",
                    Generation = generation.Generation
                };
                var document = await client.MaterializeConfigurationAsync(selector);
                Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, document.Status);
                var access = await client.CreateConfigurationAccessAsync(new() { Selector = selector });
                Assert.Equal(ConfigurationAccessStatus.Created, access.Status);
                var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
                var deliveryRequest = new DeliverConfigurationRequest { RevisionId = document.Artifact.RevisionId };
                var headers = new Metadata { { "authorization", "Bearer " + access.Credential } };
                var delivered = await delivery.DeliverAsync(deliveryRequest, headers);
                using var json = System.Text.Json.JsonDocument.Parse(delivered.Json.Memory);
                var target = new NpgsqlConnectionStringBuilder(json.RootElement.GetProperty("Connection"u8).GetString()) { Pooling = false };
                Assert.Equal(pair.Database, target.Database);
                Assert.Equal(pair.Login, target.Username);
                Assert.True(pair.Password == target.Password, "Delivered connection does not contain the accepted credential.");
                target.Password = null;
                await client.RevokeConfigurationAccessAsync(new() { GrantId = access.Grant.GrantId });
                var denied = await Assert.ThrowsAsync<RpcException>(async () => await delivery.DeliverAsync(deliveryRequest, headers));
                Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
                await restart.StopAsync();
            }
            Assert.True(await PasswordUnchanged(passwordGuard, pair), "Confirmation changed the external password verifier.");
            Assert.True(before == await Snapshot(pair), "Confirmation changed external identity, ACL or data.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            File.Delete(keyFile);
        }
    }
}
