using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Haby.Application;
using Haby.Domain;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    [Fact]
    public async Task Server_preparation_observes_exact_oids_and_pins_provider_without_staging_or_external_mutation()
    {
        var pair = await ExistingPair();
        await using var passwordGuard = await PasswordGuard(pair);
        var setup = await Prepare(pair, PostgreSqlTransportMode.Disable);
        var before = await Snapshot(pair);
        await VerificationLogging();
        var request = new ResourceAcquisitionPreparationRequest(Guid.NewGuid(), setup.Owner.EnvironmentRecordId,
            setup.Plan.Inputs.Revision, PostgreSqlExistingPairPreparer.Encode(new(pair.Database, pair.Login, "public")))
        {
            CredentialSlot = "application-password",
            SelectedResources = [ManifestLocalId.Create("db"), ManifestLocalId.Create("app-login")]
        };
        await using (var services = Services(setup.Connection))
        {
            var result = await PrepareExactAsync(services, request, default);
            Assert.Equal(ResourceAcquisitionPreparationStatus.Prepared, result.Status);
            var binding = Assert.IsType<PreparedResourceAcquisitionGroup>(result.Binding);
            Assert.Equal(request.RequestId, binding.GroupId);
            Assert.All(binding.Input.Resources, x => Assert.Null(x.Credential));
            Assert.All(binding.Input.Resources, x => Assert.Equal(pair.Input, PostgreSqlExistingPairPreparer.Decode(x.Input)?.Pair));
            var projection = services.GetRequiredService<ResourceOperationProjection>();
            ResourceAcquisitionIntent Acquisition(PreparedResourceAcquisitionGroup group) =>
                new(group.Attach(setup.Staged).Resources.Select(x => new ResourceAcquisitionRequest(
                    x.Resource, ResourceAcquisitionMode.Reference, x.Input, x.Credential)
                { GroupId = group.GroupId }));
            var inputs = setup.Plan.Inputs with { Acquisitions = Acquisition(binding) };
            Assert.NotNull(PostgreSqlExistingPairAdmission.Prepare(projection.Select(inputs, setup.Owner.ResourceLocalId)));
            // Pure admission must refuse the same observed OIDs prepared against another exact Provider revision.
            var changed = binding.Input.Resources.Select(x =>
            {
                var document = JsonNode.Parse(x.Input.Json)!;
                document["providerRevision"] = 999;
                return x with { Input = new(x.Input.Format, document.ToJsonString()) };
            });
            Assert.Null(PostgreSqlExistingPairAdmission.Prepare(projection.Select(inputs with
            {
                Acquisitions = Acquisition(binding with { Input = new(changed) })
            }, setup.Owner.ResourceLocalId)));
            await using var db = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Single(await db.ProtectedApplicationCredentials.AsNoTracking().Select(x => x.Id).ToArrayAsync());
            Assert.Equal(Guid.Parse(setup.Plan.Id.ToString()), await db.DurablePlans.AsNoTracking().Select(x => x.Id).SingleAsync());
            var exact = await db.DirectPlanImportGroups.AsNoTracking().SingleAsync();
            Assert.Equal(setup.Request, exact.Group);
            Assert.NotEqual(binding.GroupId, exact.Group);
            Assert.Empty(await db.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
        }
        Assert.True(before == await Snapshot(pair), "Preparation changed external identities, owners, ACLs or data.");
        Assert.True(await PasswordUnchanged(passwordGuard, pair), "Preparation changed the existing password verifier.");
        var logs = await fixture.ReadServerLogsAsync();
        Assert.False(logs.Contains(pair.Password, StringComparison.Ordinal), "Credential material appeared in server logs.");
        var verification = logs.Split('\n').Where(x => x.StartsWith(PostgreSqlExistingPairVerifier.ApplicationName + "|" + pair.Database + "|", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(verification);
        Assert.False(Regex.IsMatch(string.Join('\n', verification), @"(?:statement:|execute[^:]*:)\s*(?:CREATE|ALTER|GRANT|REVOKE|DROP|TRUNCATE|INSERT|UPDATE|DELETE)\b", RegexOptions.IgnoreCase),
            "Preparation dispatched an external mutation command.");
    }
}
