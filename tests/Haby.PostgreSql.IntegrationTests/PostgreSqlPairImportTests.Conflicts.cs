using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    private static async Task<ProviderResourceReservation[]> AssertReferenceClaims(ManifestCatalogDbContext db, Setup setup, Pair pair)
    {
        Assert.Empty(await db.ProviderResourceReservations.AsNoTracking().ToArrayAsync());
        var claims = await db.ResourceIdentityClaims.AsNoTracking().ToArrayAsync();
        Assert.Equal(4, claims.Length);
        var deployment = Guid.Parse(setup.Commit.DeploymentId.ToString());
        var associations = await db.ResourceManagement.AsNoTracking().Where(x => x.Deployment == deployment).ToArrayAsync();
        Assert.Equal(2, associations.Length);
        foreach (var claim in claims)
        {
            var member = Assert.Single(associations, x => x.Id == claim.Association);
            Assert.Equal((member.Environment, member.Application, member.Resource), (claim.Environment, claim.Application, claim.Resource));
            Assert.Equal(Guid.Parse(setup.Owner.EnvironmentRecordId.ToString()), claim.Environment);
            Assert.Equal(Guid.Parse(setup.Owner.ApplicationRecordId.ToString()), claim.Application);
        }
        var actual = claims.Select(x => new ProviderResourceReservation(Haby.Domain.ProviderInstanceId.Parse(x.Provider.ToString()),
            setup.Owner.EnvironmentRecordId, setup.Owner.ApplicationRecordId, Haby.Domain.ManifestLocalId.Create(x.Resource), x.Namespace, x.Value)).ToArray();
        var expected = PostgreSqlExistingPairOutputContract.Reservations(
            PostgreSqlPairPlanningTests.Projection.Select(setup.Plan.Inputs, setup.Owner.ResourceLocalId), pair.Input);
        Assert.True(expected.ToHashSet().SetEquals(actual));
        return actual;
    }

    [Fact]
    public async Task Existing_public_schema_cannot_shadow_import_verification_builtins()
    {
        var pair = await ExistingPair();
        await using (var control = new Npgsql.NpgsqlConnection(Control()))
        {
            await control.OpenAsync();
            Assert.True(await new Npgsql.NpgsqlCommand("SELECT rolconfig IS NULL FROM pg_catalog.pg_roles WHERE rolname = 'postgres'", control).ExecuteScalarAsync() is true);
        }
        var database = new Npgsql.NpgsqlConnectionStringBuilder(Control()) { Database = pair.Database }.ConnectionString;
        await Sql(database, $"""
            SET ROLE "{pair.Login}";
            CREATE FUNCTION public.current_database() RETURNS name LANGUAGE sql AS 'SELECT ''shadowed_database''::name';
            RESET ROLE;
            """);
        resetAdministratorSearchPath = true;
        await Sql(Control(), "ALTER ROLE postgres SET search_path = public, pg_catalog");
        await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" SET search_path = public, pg_catalog");
        var before = await Snapshot(pair);
        var setup = await Prepare(pair, PostgreSqlTransportMode.Disable);
        await using (var services = Services(setup.Connection))
            Assert.Null((await services.GetRequiredService<DurableGenerationRunner>().RunAsync(setup.Commit.DeploymentId, setup.Commit.Generation, default)).StopOutcome);
        Assert.True(before == await Snapshot(pair), "Verification rewrote existing role or schema settings.");
    }

    [Fact]
    public async Task Concurrent_imports_of_the_same_external_pair_accept_one_owner_without_partial_loser_outputs()
    {
        var pair = await ExistingPair();
        await using var passwordGuard = await PasswordGuard(pair);
        var before = await Snapshot(pair);
        var first = await Prepare(pair, PostgreSqlTransportMode.Disable);
        var second = await Prepare(pair, PostgreSqlTransportMode.Disable, existingCatalog: first.Connection);
        Assert.Equal(first.Plan.Inputs.Providers.RequireUniformResourceProvider().Instance, second.Plan.Inputs.Providers.RequireUniformResourceProvider().Instance);
        Setup winner;
        await using (var services = Services(first.Connection, new BothVerified()))
        {
            var runner = services.GetRequiredService<DurableGenerationRunner>();
            var results = await Task.WhenAll(runner.RunAsync(first.Commit.DeploymentId, first.Commit.Generation, default).AsTask(),
                runner.RunAsync(second.Commit.DeploymentId, second.Commit.Generation, default).AsTask());
            Assert.Single(results, x => x.StopOutcome is null);
            var loser = Assert.Single(results, x => x.StopOutcome == DurableExecutionOutcome.Failed);
            Assert.All(loser.Progress!.Nodes, x => Assert.Equal(DurableOperationReason.Conflict, x.Operation.Reason));
            var losingSetup = loser.Progress.DeploymentId == first.Commit.DeploymentId ? first : second;
            winner = losingSetup == first ? second : first;
            await AssertNoUsableCredential(losingSetup);
        }
        await using (var verify = Services(first.Connection))
        await using (var db = await verify.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            Assert.Single(await db.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
            Assert.Equal(2, await db.OperationOutputs.CountAsync());
            await AssertReferenceClaims(db, winner, pair);
            Assert.Equal(1, await db.ProtectedApplicationCredentials.CountAsync(x => x.ConfirmedReceipt != null));
            Assert.Equal(1, await db.ProtectedApplicationCredentials.CountAsync(x => x.ConfirmedReceipt == null));
        }
        Assert.True(before == await Snapshot(pair), "Conflicting imports changed the external pair.");
        Assert.True(await PasswordUnchanged(passwordGuard, pair), "Conflicting imports changed the existing password verifier.");
    }

    [Fact]
    public async Task Unsafe_role_missing_permission_wrong_owner_and_identity_drift_refuse_without_external_repair()
    {
        var pair = await ExistingPair();
        await using var passwordGuard = await PasswordGuard(pair);
        var database = new Npgsql.NpgsqlConnectionStringBuilder(Control()) { Database = pair.Database }.ConnectionString;
        foreach (var fault in new[] { "role", "permission", "owner", "identity" })
        {
            if (fault == "role") await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" CREATEDB");
            if (fault == "permission") await Sql(database, "REVOKE CREATE ON SCHEMA public FROM PUBLIC");
            if (fault == "owner") await Sql(Control(), $"ALTER DATABASE \"{pair.Database}\" OWNER TO postgres");
            var before = await Snapshot(pair);
            var setup = await Prepare(pair, PostgreSqlTransportMode.Disable);
            var retained = fault == "identity" ? await ReplaceOwnedDatabaseIdentity(pair) : null;
            var replacementBefore = retained is null ? before : await Snapshot(pair);
            if (retained is not null)
            {
                var original = JsonNode.Parse(before)!;
                var replacement = JsonNode.Parse(replacementBefore)!;
                Assert.NotEqual(original[0]![0]!.GetValue<string>(), replacement[0]![0]!.GetValue<string>());
                replacement[0]![0] = original[0]![0]!.DeepClone();
                Assert.True(JsonNode.DeepEquals(original, replacement), "Only the physical database OID may change.");
            }
            await using (var services = Services(setup.Connection))
            {
                var result = await services.GetRequiredService<DurableGenerationRunner>().RunAsync(setup.Commit.DeploymentId, setup.Commit.Generation, default);
                Assert.Equal(DurableExecutionOutcome.Failed, result.StopOutcome);
                Assert.All(result.Progress!.Nodes, x => Assert.Equal(DurableOperationReason.Conflict, x.Operation.Reason));
                if (retained is not null) Assert.Null(result.Progress.AppliedGeneration);
            }
            await AssertNoUsableCredential(setup);
            Assert.True(replacementBefore == await Snapshot(pair), "Refused import repaired or mutated the unsupported external state.");
            if (retained is not null)
                Assert.True(before == await Snapshot(retained), "Refused import changed the retained original database.");
            Assert.True(await PasswordUnchanged(passwordGuard, pair), "Refused import changed the existing password verifier.");
            if (fault == "role") await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" NOCREATEDB");
            if (fault == "permission") await Sql(database, "GRANT CREATE ON SCHEMA public TO PUBLIC");
            if (fault == "owner") await Sql(Control(), $"ALTER DATABASE \"{pair.Database}\" OWNER TO \"{pair.Login}\"");
        }
    }

    private async Task<Pair> ReplaceOwnedDatabaseIdentity(Pair pair)
    {
        Assert.Contains(pair.Database, databases);
        Assert.Contains(pair.Login, roles);
        var retained = pair with { Database = pair.Database + "_retained" };
        await using (var control = new Npgsql.NpgsqlConnection(Control()))
        {
            await control.OpenAsync();
            await using var verify = new Npgsql.NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_database
                    WHERE datname = $1 AND oid = $2 AND NOT datistemplate
                      AND pg_catalog.pg_get_userbyid(datdba) = $3
                ) AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_database WHERE datname = $4)
                """, control);
            verify.Parameters.AddWithValue(pair.Database);
            verify.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Oid, pair.Input.DatabaseOid);
            verify.Parameters.AddWithValue(pair.Login);
            verify.Parameters.AddWithValue(retained.Database);
            Assert.True(await verify.ExecuteScalarAsync() is true, "Expected the original owned database and an unused retained name.");
        }
        await Sql(Control(), $"ALTER DATABASE \"{pair.Database}\" RENAME TO \"{retained.Database}\"");
        databases.Add(retained.Database);
        await Sql(Control(), $"CREATE DATABASE \"{pair.Database}\" OWNER \"{pair.Login}\" TEMPLATE \"{retained.Database}\"");
        return retained;
    }

    private sealed class BothVerified : IPostgreSqlExistingPairFaultHooks
    {
        private int count;
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask AfterVerificationAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref count) == 2) ready.TrySetResult();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
        }
    }
}
