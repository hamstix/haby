using System.Text;
using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Application;

public enum ResourceImportPreparationStatus
{
    Prepared, InvalidInput, RevisionNotFound, ImportNotSupported, ProviderUnavailable,
    SecretUnavailable, Conflict, Connectivity
}

public sealed record ResourceImportPreparationRequest(Guid RequestId, EnvironmentRecordId Environment,
    ManifestRevisionRef Revision, DurableActionPayload Input)
{
    /// <summary>Haby sets the logical ID from the exact revision before invoking the preparer.</summary>
    public ApplicationId? ApplicationId { get; internal init; }
    public string? CredentialSlot { get; init; }
    public bool Credentialless { get; init; }
    public IReadOnlyList<ManifestLocalId>? SelectedResources { get; internal init; }
}

public sealed record ImportCredentialSlot(string Name, SecretPurpose Purpose);

public sealed record PreparedResourceImportGroup(Guid GroupId, EnvironmentRecordId Environment,
    ManifestRevisionRef Revision, ManifestLocalId? CredentialResource, ResourceImportIntent Input)
{
    public bool Credentialless { get; init; }
    internal string? InputSlot { get; init; }
    public string? CredentiallessInputFormat { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Environment);
        ArgumentNullException.ThrowIfNull(Revision);
        ArgumentNullException.ThrowIfNull(Input);
        if (GroupId == Guid.Empty || Input.Resources.Any(x => x.Credential is not null) ||
            (Credentialless ? CredentialResource is not null || string.IsNullOrWhiteSpace(CredentiallessInputFormat) ||
                CredentiallessInputFormat.Length > 128 :
                CredentiallessInputFormat is not null || CredentialResource is null || !Input.Resources.Any(x => x.Resource == CredentialResource)))
            throw new ArgumentException("Invalid prepared import group.");
        _ = ResourceImportIntentCodec.Encode(Input);
    }

    internal ResourceImportIntent Attach(ProtectedCredentialReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (Credentialless) throw new InvalidOperationException("Import has no owned credential.");
        return new(Input.Resources.Select(x => x.Resource == CredentialResource ? x with { Credential = reference } : x));
    }
}

public sealed record ResourceImportPreparationResult(ResourceImportPreparationStatus Status,
    PreparedResourceImportGroup? Binding = null);

/// <summary>Adapter-owned, read-only preparation. No credential staging or desired-state acceptance.</summary>
public interface IResourceImportPreparer
{
    string InputFormat { get; }
    ImportCredentialSlot? CredentialSlot => null;
    bool SupportsCredentialless => false;
    // Pure replay comparison against a trusted durable binding, never a client attestation.
    ValueTask<ResourceImportPreparationResult> PrepareAsync(ResourceImportPreparationRequest request,
        IReadOnlyDictionary<ManifestLocalId, NormalizedResource> resources, CancellationToken token);
}

/// <summary>Trusted callers authenticate and derive actor identity at the public transport boundary.</summary>
public sealed class PrepareResourceImport(IManifestRevisionQuery revisions, IEnumerable<IResourceImportPreparer> preparers)
{
    private readonly IReadOnlyDictionary<string, IResourceImportPreparer> _preparers =
        preparers.ToDictionary(x => x.InputFormat, StringComparer.Ordinal);

    internal static bool Valid(ResourceImportPreparationRequest? request) => request is not null && request.RequestId != Guid.Empty &&
        request.Environment is not null && request.Revision is not null && request.Input is not null &&
        !string.IsNullOrWhiteSpace(request.Input.Format) && request.Input.Format.Length <= 128 && request.Input.Json is not null &&
        Encoding.UTF8.GetByteCount(request.Input.Json) <= 65536;

    internal bool Supports(ResourceImportPreparationRequest request) =>
        _preparers.TryGetValue(request.Input.Format, out var adapter) &&
        (request.Credentialless
            ? adapter.SupportsCredentialless && adapter.CredentialSlot is null && request.CredentialSlot is null
            : !adapter.SupportsCredentialless && (request.CredentialSlot is null ||
                adapter.CredentialSlot is { Purpose: SecretPurpose.ApplicationLogin } declared && declared.Name == request.CredentialSlot));

    public async ValueTask<ResourceImportPreparationResult> ExecuteAsync(ResourceImportPreparationRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Valid(request))
            return new(ResourceImportPreparationStatus.InvalidInput);
        var selected = request.SelectedResources?.ToArray();
        var selectedSet = selected?.ToHashSet();
        if (selected is not null && (selected.Length == 0 || selectedSet!.Count != selected.Length))
            return new(ResourceImportPreparationStatus.InvalidInput);
        if (!Supports(request) || !_preparers.TryGetValue(request.Input.Format, out var preparer)) return new(ResourceImportPreparationStatus.ImportNotSupported);
        var revision = await revisions.FindAsync(request.Revision, token);
        if (revision is null) return new(ResourceImportPreparationStatus.RevisionNotFound);
        return await ExecuteAsync(request, revision, selectedSet, preparer, token);
    }

    internal ValueTask<ResourceImportPreparationResult> ExecuteAsync(ResourceImportPreparationRequest request,
        ManifestRevision revision, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Valid(request) || revision.Reference != request.Revision)
            return ValueTask.FromResult(new ResourceImportPreparationResult(ResourceImportPreparationStatus.InvalidInput));
        if (!Supports(request) || !_preparers.TryGetValue(request.Input.Format, out var preparer))
            return ValueTask.FromResult(new ResourceImportPreparationResult(ResourceImportPreparationStatus.ImportNotSupported));
        return ExecuteAsync(request, revision, request.SelectedResources?.ToHashSet(), preparer, token);
    }

    private static async ValueTask<ResourceImportPreparationResult> ExecuteAsync(ResourceImportPreparationRequest request,
        ManifestRevision revision, HashSet<ManifestLocalId>? selectedSet, IResourceImportPreparer preparer, CancellationToken token)
    {
        if (selectedSet is null || !selectedSet.IsSubsetOf(revision.Declaration.Spec.Resources.Keys))
            return new(ResourceImportPreparationStatus.ImportNotSupported);
        var resources = revision.Declaration.Spec.Resources
            .Where(item => selectedSet.Contains(item.Key)).ToDictionary();
        var result = await preparer.PrepareAsync(request with { ApplicationId = revision.Declaration.ApplicationId }, resources, token);
        if (result.Status != ResourceImportPreparationStatus.Prepared) return result with { Binding = null };
        try
        {
            var binding = result.Binding ?? throw new InvalidDataException("Prepared binding is unavailable.");
            if (binding.Credentialless) binding = binding with { CredentiallessInputFormat = request.Input.Format };
            binding.Validate();
            if (binding.Input.Resources.Any(x => !revision.Declaration.Spec.Resources.ContainsKey(x.Resource)))
                throw new InvalidDataException("Prepared import group is outside the target declaration.");
            if (binding.GroupId != request.RequestId || binding.Environment != request.Environment || binding.Revision != request.Revision ||
                binding.Credentialless != request.Credentialless ||
                !selectedSet.SetEquals(binding.Input.Resources.Select(x => x.Resource)))
                return new(ResourceImportPreparationStatus.ImportNotSupported);
            return result with { Binding = binding with { InputSlot = request.Credentialless ? null : preparer.CredentialSlot?.Name } };
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException)
        { return new(ResourceImportPreparationStatus.ImportNotSupported); }
    }
}
