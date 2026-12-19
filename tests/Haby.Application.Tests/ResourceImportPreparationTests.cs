using Haby.Domain;
using Haby.Manifest;
using Xunit;

namespace Haby.Application.Tests;

public sealed class ResourceImportPreparationTests
{
    [Fact]
    public async Task Invalid_uuid_is_refused_before_revision_or_adapter_access()
    {
        var (request, revision) = await Fixture();
        var result = await new PrepareResourceAcquisition([new NoPrepare()])
            .ExecuteAsync(request with { RequestId = Guid.Empty }, revision, default);
        Assert.Equal(ResourceAcquisitionPreparationStatus.InvalidInput, result.Status);
        Assert.Null(result.Binding);
    }

    [Fact]
    public async Task Unknown_format_never_falls_back_to_an_adapter()
    {
        var (request, revision) = await Fixture();
        var result = await new PrepareResourceAcquisition([new NoPrepare()])
            .ExecuteAsync(request with { Input = new("unsupported/v1", "{}") }, revision, default);
        Assert.Equal(ResourceAcquisitionPreparationStatus.UnsupportedMode, result.Status);
        Assert.Null(result.Binding);
    }

    [Fact]
    public async Task Cancellation_prevents_preparation_io()
    {
        var (request, revision) = await Fixture();
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PrepareResourceAcquisition([new NoPrepare()])
            .ExecuteAsync(request, revision, canceled.Token).AsTask());
    }

    [Fact]
    public async Task Missing_exact_revision_cannot_reach_adapter()
    {
        var (request, revision) = await Fixture();
        var different = request with { Revision = ManifestRevisionRef.Create(request.Revision.ApplicationRecordId, ManifestRevisionNumber.Create(2)) };
        var result = await new PrepareResourceAcquisition([new NoPrepare()]).ExecuteAsync(different, revision, default);
        Assert.Equal(ResourceAcquisitionPreparationStatus.InvalidInput, result.Status);
        Assert.Null(result.Binding);
    }

    private static async Task<(ResourceAcquisitionPreparationRequest Request, ManifestRevision Revision)> Fixture()
    {
        var revisions = new InMemoryManifestImportStore();
        var imported = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(revisions,
            new([new(ResourceTypeId.Create("sample.resource/v1"), "{}")], [], [], []), TimeProvider.System).ExecuteAsync("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"sample"},
              "spec":{"resources":{"db":{"type":"sample.resource/v1","providerRef":"main","properties":{}}}}}}
            """u8.ToArray(), "operator"));
        return (new(Guid.NewGuid(), EnvironmentRecordId.New(), imported.ManifestRevisionRef, new("fixture.names/v1", "{}"))
        { CredentialSlot = "application-password", SelectedResources = [ManifestLocalId.Create("db")] }, revisions.Find(imported.ManifestRevisionRef)!);
    }

    private sealed class NoPrepare : IResourceAcquisitionPreparer
    {
        public string InputFormat => "fixture.names/v1";
        public AcquisitionCredentialSlot CredentialSlot => new("application-password", SecretPurpose.ApplicationLogin);
        public ValueTask<ResourceAcquisitionPreparationResult> PrepareAsync(ResourceAcquisitionPreparationRequest request, IReadOnlyDictionary<ManifestLocalId, NormalizedResource> resources, CancellationToken token) =>
            throw new InvalidOperationException("Preparation must not reach an adapter on this path.");
    }
}
