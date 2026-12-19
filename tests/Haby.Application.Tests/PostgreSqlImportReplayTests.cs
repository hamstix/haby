using Haby.Domain;
using Haby.Manifest;
using Haby.PostgreSql;
using Xunit;

namespace Haby.Application.Tests;

public sealed class PostgreSqlImportReplayTests
{
    [Fact]
    public async Task Missing_direct_import_members_refuse_preparation_before_provider_access_or_private_ownership()
    {
        var candidate = Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"sample"},
              "spec":{"resources":{"db":{"type":"postgresql.database/v1alpha1","providerRef":"main","properties":{"name":"derived_db"}},
              "login":{"type":"postgresql.application-login/v1alpha1","providerRef":"main","properties":{"databaseRef":"db","schema":"public","privilegePolicy":"database-owner/v1"}}},
              "components":{"worker":{"workloads":{"run":{"type":"sample.workload/v1","providerRef":"main","properties":{}}}}}}}}
            """u8.ToArray(), new([PostgreSqlDatabaseContract.Definition, PostgreSqlApplicationLoginContract.Definition],
                [new(WorkloadTypeId.Create("sample.workload/v1"), "{}")], [], [])));
        var provider = new NoProvider();
        var result = await new PostgreSqlExistingPairPreparer(provider, null!).PrepareAsync(new(Guid.NewGuid(), EnvironmentRecordId.New(),
            ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1)),
            PostgreSqlExistingPairPreparer.Encode(new("legacy_db", "legacy_login", "public")))
        { CredentialSlot = "application-password" },
            candidate.Candidate.Declaration.Spec.Resources.Where(resource => resource.Key.Value == "db").ToDictionary(), default);
        Assert.Equal(ResourceAcquisitionPreparationStatus.UnsupportedMode, result.Status);
        Assert.Equal(0, provider.Reads);
        Assert.Null(result.Binding);
        var oldFormat = PostgreSqlExistingPairPreparer.Encode(new("legacy_db", "legacy_login", "public")) with { Format = "haby.postgresql.import-names/v1" };
        var obsolete = await new PostgreSqlExistingPairPreparer(provider, null!).PrepareAsync(new(Guid.NewGuid(), EnvironmentRecordId.New(),
            ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1)), oldFormat)
        { CredentialSlot = "application-password" }, candidate.Candidate.Declaration.Spec.Resources, default);
        Assert.Equal(ResourceAcquisitionPreparationStatus.InvalidInput, obsolete.Status);
        Assert.Null(obsolete.Binding);
        Assert.Equal(0, provider.Reads);
    }

    private sealed class NoProvider : IProviderAliasResolver
    {
        internal int Reads;
        public ValueTask<PersistedProviderAliasResolution?> ResolveAsync(EnvironmentRecordId environment, ProviderAlias alias, CancellationToken cancellationToken)
        { Reads++; return ValueTask.FromResult<PersistedProviderAliasResolution?>(null); }
    }

    [Theory]
    [InlineData("client-oid")]
    [InlineData("duplicate-name")]
    [InlineData("prepared-input")]
    public async Task Preparation_refuses_client_oid_duplicate_names_and_prepared_inputs(string invalid)
    {
        var candidate = Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"sample"},
              "spec":{"resources":{"db":{"type":"postgresql.database/v1alpha1","providerRef":"main","properties":{"name":"derived_db"}},
              "login":{"type":"postgresql.application-login/v1alpha1","providerRef":"main","properties":{"databaseRef":"db","schema":"public","privilegePolicy":"database-owner/v1"}}}}}}
            """u8.ToArray(), new([PostgreSqlDatabaseContract.Definition, PostgreSqlApplicationLoginContract.Definition], [], [], [])));
        var names = PostgreSqlExistingPairPreparer.Encode(new("legacy_db", "legacy_login", "public"));
        var input = invalid switch
        {
            "client-oid" => names with { Json = names.Json[..^1] + ",\"databaseOid\":40}" },
            "duplicate-name" => names with { Json = names.Json[..^1] + ",\"databaseName\":\"legacy_db\"}" },
            "prepared-input" => new DurableActionPayload(PostgreSqlExistingPairPreparer.PreparedFormat, names.Json),
            _ => throw new ArgumentOutOfRangeException(nameof(invalid))
        };
        var provider = new NoProvider();
        var result = await new PostgreSqlExistingPairPreparer(provider, null!).PrepareAsync(new(Guid.NewGuid(), EnvironmentRecordId.New(),
            ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1)), input),
            candidate.Candidate.Declaration.Spec.Resources, default);

        Assert.Equal(ResourceAcquisitionPreparationStatus.InvalidInput, result.Status);
        Assert.Null(result.Binding);
        Assert.Equal(0, provider.Reads);
    }
}
