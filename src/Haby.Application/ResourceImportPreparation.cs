using System.Text;
using Haby.Domain;

namespace Haby.Application;

public enum ResourceImportPreparationStatus
{
    Prepared, InvalidInput, RevisionNotFound, ImportNotSupported, ProviderUnavailable,
    SecretUnavailable, Conflict, Connectivity
}

public sealed record ResourceImportPreparationRequest(Guid RequestId, EnvironmentRecordId Environment,
    ManifestRevisionRef Revision, DurableActionPayload Input)
{
    public string? CredentialSlot { get; init; }
    public bool Credentialless { get; init; }
}

public sealed record ImportCredentialSlot(string Name, SecretPurpose Purpose);

public sealed record ResourceImportPreparationResult(ResourceImportPreparationStatus Status,
    OperatorImportRequestBinding? Binding = null);

/// <summary>Adapter-owned, read-only preparation. No credential staging or desired-state acceptance.</summary>
public interface IResourceImportPreparer
{
    string InputFormat { get; }
    ImportCredentialSlot? CredentialSlot => null;
    bool SupportsCredentialless => false;
    // Pure replay comparison against a trusted durable binding, never a client attestation.
    bool MatchesPreparedRequest(ResourceImportPreparationRequest request, OperatorImportRequestBinding binding) => false;
    ValueTask<ResourceImportPreparationResult> PrepareAsync(ResourceImportPreparationRequest request,
        NormalizedManifestSpec spec, CancellationToken token);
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

    internal bool Matches(ResourceImportPreparationRequest request, OperatorImportRequestBinding binding) =>
        binding.RequestId == request.RequestId && binding.Environment == request.Environment && binding.Revision == request.Revision &&
        binding.Credentialless == request.Credentialless &&
        (!request.Credentialless || binding.CredentiallessInputFormat == request.Input.Format) &&
        _preparers.TryGetValue(request.Input.Format, out var preparer) && preparer.MatchesPreparedRequest(request, binding);

    public async ValueTask<ResourceImportPreparationResult> ExecuteAsync(ResourceImportPreparationRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Valid(request))
            return new(ResourceImportPreparationStatus.InvalidInput);
        if (!Supports(request) || !_preparers.TryGetValue(request.Input.Format, out var preparer)) return new(ResourceImportPreparationStatus.ImportNotSupported);
        var revision = await revisions.FindAsync(request.Revision, token);
        if (revision is null) return new(ResourceImportPreparationStatus.RevisionNotFound);
        var result = await preparer.PrepareAsync(request, revision.Declaration.Spec, token);
        if (result.Status != ResourceImportPreparationStatus.Prepared) return result with { Binding = null };
        try
        {
            var binding = result.Binding ?? throw new InvalidDataException("Prepared binding is unavailable.");
            if (binding.Credentialless) binding = binding with { CredentiallessInputFormat = request.Input.Format };
            binding.Validate();
            if (binding.Input.Resources.Any(x => !revision.Declaration.Spec.Resources.ContainsKey(x.Resource)))
                throw new InvalidDataException("Prepared import group is outside the target declaration.");
            if (binding.RequestId != request.RequestId || binding.Environment != request.Environment || binding.Revision != request.Revision ||
                binding.Credentialless != request.Credentialless)
                return new(ResourceImportPreparationStatus.ImportNotSupported);
            return result with { Binding = binding };
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException)
        { return new(ResourceImportPreparationStatus.ImportNotSupported); }
    }
}
