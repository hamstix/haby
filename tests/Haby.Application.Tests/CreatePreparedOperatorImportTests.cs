using Haby.Domain;
using Haby.Manifest;
using LogicalApplicationId = Haby.Domain.ApplicationId;
using Xunit;

namespace Haby.Application.Tests;

public sealed class CreatePreparedOperatorImportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_uuid_or_client_prepared_payload_never_reaches_catalog_or_material(bool clientPrepared)
    {
        var f = await Fixture.Create();
        var request = clientPrepared ? f.Request with { Input = new("fixture.prepared/v1", "{}") } : f.Request with { RequestId = Guid.Empty };

        var result = await new PrepareResourceImport(f.Query, [f.Adapter]).ExecuteAsync(request, default);

        Assert.Equal(clientPrepared ? ResourceImportPreparationStatus.ImportNotSupported : ResourceImportPreparationStatus.InvalidInput, result.Status);
        Assert.Null(result.Binding);
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task Protected_preparation_can_bind_one_new_group_without_resubmitting_retained_resources()
    {
        var f = await Fixture.Create(true);
        var result = await new PrepareResourceImport(f.Query, [f.Adapter]).ExecuteAsync(f.Request, default);
        Assert.Equal(ResourceImportPreparationStatus.Prepared, result.Status);
        Assert.Equal(f.Binding with { InputSlot = "application-password" }, result.Binding);
        Assert.Equal(new[] { "revision", "prepare" }, f.Calls);
    }

    [Theory]
    [InlineData("sample", ResourceImportPreparationStatus.Prepared)]
    [InlineData("different-service", ResourceImportPreparationStatus.ImportNotSupported)]
    public async Task Preparation_supplies_the_exact_revision_logical_owner(string serviceName,
        ResourceImportPreparationStatus expected)
    {
        var fixture = await Fixture.Create(retained: true);
        fixture.Adapter.RequiredLogicalOwner = serviceName;
        var request = fixture.Request with { ApplicationId = LogicalApplicationId.Create("caller-claim") };
        var result = await new PrepareResourceImport(fixture.Query, [fixture.Adapter]).ExecuteAsync(request, default);

        Assert.Equal(expected, result.Status);
        Assert.Equal(expected == ResourceImportPreparationStatus.Prepared
            ? fixture.Binding with { InputSlot = "application-password" }
            : null, result.Binding);
        Assert.Equal(new[] { "revision", "prepare" }, fixture.Calls);
    }

    [Theory]
    [InlineData("exact", ResourceImportPreparationStatus.Prepared)]
    [InlineData("omitted", ResourceImportPreparationStatus.ImportNotSupported)]
    [InlineData("substituted", ResourceImportPreparationStatus.ImportNotSupported)]
    [InlineData("duplicate", ResourceImportPreparationStatus.InvalidInput)]
    public async Task Direct_plan_preparation_requires_the_exact_selected_resource_group(string selection,
        ResourceImportPreparationStatus expected)
    {
        var fixture = await Fixture.Create(retained: true);
        var database = ManifestLocalId.Create("db");
        var login = ManifestLocalId.Create("login");
        ManifestLocalId[] resources = selection switch
        {
            "exact" => [login, database],
            "omitted" => [database],
            "substituted" => [database, ManifestLocalId.Create("retained")],
            "duplicate" => [database, database],
            _ => throw new ArgumentOutOfRangeException(nameof(selection))
        };
        var request = fixture.Request with { SelectedResources = resources };
        var result = await new PrepareResourceImport(fixture.Query, [fixture.Adapter]).ExecuteAsync(request, default);

        Assert.Equal(expected, result.Status);
        Assert.Equal(expected == ResourceImportPreparationStatus.Prepared
            ? fixture.Binding with { InputSlot = "application-password" }
            : null, result.Binding);
        Assert.Equal(selection == "duplicate" ? Array.Empty<string>() : new[] { "revision", "prepare" }, fixture.Calls);
    }

    private sealed record Fixture(ResourceImportPreparationRequest Request, PreparedResourceImportGroup Binding,
        List<string> Calls, Query Query, Adapter Adapter)
    {
        internal static async Task<Fixture> Create(bool retained = false)
        {
            var revisions = new InMemoryManifestImportStore();
            var imported = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(revisions,
                new([new(ResourceTypeId.Create("sample.resource/v1"), "{}")], [], [], []), TimeProvider.System).ExecuteAsync("""
                {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"sample"},
                  "spec":{"resources":{"db":{"type":"sample.resource/v1","providerRef":"main","properties":{}},
                  "login":{"type":"sample.resource/v1","providerRef":"main","properties":{}}}}}}
                """u8.ToArray(), "operator"));
            if (retained)
            {
                var next = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(revisions,
                    new([new(ResourceTypeId.Create("sample.resource/v1"), "{}")], [], [], []), TimeProvider.System).ExecuteAsync("""
                    {"applicationVersion":"2","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"sample"},
                      "spec":{"resources":{"db":{"type":"sample.resource/v1","providerRef":"main","properties":{}},
                      "login":{"type":"sample.resource/v1","providerRef":"main","properties":{}},
                      "retained":{"type":"sample.resource/v1","providerRef":"main","properties":{}}}}}}
                    """u8.ToArray(), "operator"));
                imported = next;
            }
            var calls = new List<string>();
            var request = new ResourceImportPreparationRequest(Guid.NewGuid(), EnvironmentRecordId.New(), imported.ManifestRevisionRef, new("fixture.names/v1", "{}"))
            {
                SelectedResources = [ManifestLocalId.Create("db"), ManifestLocalId.Create("login")]
            };
            var binding = new PreparedResourceImportGroup(request.RequestId, request.Environment, request.Revision, ManifestLocalId.Create("login"),
                new([new(ManifestLocalId.Create("db"), new("fixture.prepared/v1", "{}")), new(ManifestLocalId.Create("login"), new("fixture.prepared/v1", "{}"))]));
            var query = new Query(calls, revisions);
            return new(request, binding, calls, query, new Adapter(calls, binding));
        }
    }

    private sealed class Query(List<string> calls, InMemoryManifestImportStore revisions) : IManifestRevisionQuery
    {
        public ValueTask<ManifestRevision?> FindAsync(ManifestRevisionRef reference, CancellationToken cancellationToken = default)
        {
            calls.Add("revision");
            return ValueTask.FromResult(revisions.Find(reference));
        }
    }

    private sealed class Adapter(List<string> calls, PreparedResourceImportGroup binding) : IResourceImportPreparer
    {
        public string InputFormat => "fixture.names/v1";
        public ImportCredentialSlot? CredentialSlot => new("application-password", SecretPurpose.ApplicationLogin);
        public string? RequiredLogicalOwner { get; set; }

        public ValueTask<ResourceImportPreparationResult> PrepareAsync(ResourceImportPreparationRequest request,
            IReadOnlyDictionary<ManifestLocalId, NormalizedResource> resources, CancellationToken token)
        {
            calls.Add("prepare");
            Assert.Equal(request.SelectedResources!.OrderBy(id => id.Value), resources.Keys.OrderBy(id => id.Value));
            Assert.Equal(binding.Revision, request.Revision);
            Assert.Equal(LogicalApplicationId.Create("sample"), request.ApplicationId);
            if (RequiredLogicalOwner is not null && request.ApplicationId?.Value != RequiredLogicalOwner)
                return ValueTask.FromResult(new ResourceImportPreparationResult(ResourceImportPreparationStatus.ImportNotSupported));
            return ValueTask.FromResult(new ResourceImportPreparationResult(ResourceImportPreparationStatus.Prepared, binding));
        }
    }
}
