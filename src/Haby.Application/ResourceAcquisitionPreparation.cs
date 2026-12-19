using System.Text;
using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Application;

public enum ResourceAcquisitionPreparationStatus
{
    Prepared, InvalidInput, UnsupportedMode, ProviderUnavailable,
    SecretUnavailable, Conflict, Connectivity
}

public sealed record ResourceAcquisitionPreparationRequest(Guid RequestId, EnvironmentRecordId Environment,
    ManifestRevisionRef Revision, DurableActionPayload Input)
{
    /// <summary>Haby sets the logical ID from the exact revision before invoking the preparer.</summary>
    public ApplicationId? ApplicationId { get; internal init; }
    public ResourceAcquisitionMode Mode { get; init; } = ResourceAcquisitionMode.Reference;
    public string? CredentialSlot { get; init; }
    public bool Credentialless { get; init; }
    public IReadOnlyList<ManifestLocalId>? SelectedResources { get; internal init; }
}

public sealed record AcquisitionCredentialSlot(string Name, SecretPurpose Purpose);

public sealed record PreparedResourceAcquisitionGroup(Guid GroupId, EnvironmentRecordId Environment,
    ManifestRevisionRef Revision, ManifestLocalId? CredentialResource, ResourceObservationInputs Input)
{
    public ResourceAcquisitionMode Mode { get; init; } = ResourceAcquisitionMode.Reference;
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
            throw new ArgumentException("Invalid prepared acquisition group.");
        _ = ResourceObservationInputsCodec.Encode(Input);
    }

    internal ResourceObservationInputs Attach(ProtectedCredentialReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (Credentialless) throw new InvalidOperationException("Acquisition has no owned credential.");
        return new(Input.Resources.Select(x => x.Resource == CredentialResource ? x with { Credential = reference } : x));
    }
}

public sealed record ResourceAcquisitionPreparationResult(ResourceAcquisitionPreparationStatus Status,
    PreparedResourceAcquisitionGroup? Binding = null);

/// <summary>Adapter-owned, read-only preparation. No credential staging or desired-state acceptance.</summary>
public interface IResourceAcquisitionPreparer
{
    string InputFormat { get; }
    AcquisitionCredentialSlot? CredentialSlot => null;
    bool SupportsCredentialless => false;
    bool SupportsMode(ResourceAcquisitionMode mode) => mode == ResourceAcquisitionMode.Reference;
    /// <summary>Pure comparison against the exact frozen nonsecret prepared group for credential replacement.</summary>
    bool MatchesPreparedInput(DurableActionPayload input, IReadOnlyDictionary<ManifestLocalId, DurableActionPayload> prepared) => false;
    ValueTask<ResourceAcquisitionPreparationResult> PrepareAsync(ResourceAcquisitionPreparationRequest request,
        IReadOnlyDictionary<ManifestLocalId, NormalizedResource> resources, CancellationToken token);
}

/// <summary>Trusted callers authenticate and derive actor identity at the public transport boundary.</summary>
public sealed class PrepareResourceAcquisition(IEnumerable<IResourceAcquisitionPreparer> preparers)
{
    private readonly IReadOnlyDictionary<string, IResourceAcquisitionPreparer> _preparers =
        preparers.ToDictionary(x => x.InputFormat, StringComparer.Ordinal);

    internal static bool Valid(ResourceAcquisitionPreparationRequest? request) => request is not null && request.RequestId != Guid.Empty &&
        request.Environment is not null && request.Revision is not null && request.Input is not null &&
        !string.IsNullOrWhiteSpace(request.Input.Format) && request.Input.Format.Length <= 128 && request.Input.Json is not null &&
        Encoding.UTF8.GetByteCount(request.Input.Json) <= 65536 &&
        request.SelectedResources is { Count: > 0 and <= 256 } selected && selected.Distinct().Count() == selected.Count;

    internal bool Supports(ResourceAcquisitionPreparationRequest request) => FindPreparer(request) is not null;

    private IResourceAcquisitionPreparer? FindPreparer(ResourceAcquisitionPreparationRequest request) =>
        _preparers.TryGetValue(request.Input.Format, out var adapter) && adapter.SupportsMode(request.Mode) &&
        (request.Credentialless
            ? adapter.SupportsCredentialless && adapter.CredentialSlot is null && request.CredentialSlot is null
            : !adapter.SupportsCredentialless && adapter.CredentialSlot is { Purpose: SecretPurpose.ApplicationLogin } declared &&
                declared.Name == request.CredentialSlot) ? adapter : null;

    internal bool MatchesPreparedInput(DurableActionPayload input, string slot,
        IReadOnlyDictionary<ManifestLocalId, DurableActionPayload> prepared)
    {
        if (input.Format is not { Length: > 0 and <= 128 } || input.Json is null || Encoding.UTF8.GetByteCount(input.Json) > 65536 ||
            !_preparers.TryGetValue(input.Format, out var adapter) || !adapter.SupportsMode(ResourceAcquisitionMode.Reference) ||
            adapter.SupportsCredentialless || adapter.CredentialSlot is not { Purpose: SecretPurpose.ApplicationLogin } declared || declared.Name != slot)
            return false;
        try { return adapter.MatchesPreparedInput(input, prepared); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        { return false; }
    }
    internal ValueTask<ResourceAcquisitionPreparationResult> ExecuteAsync(ResourceAcquisitionPreparationRequest request,
        ManifestRevision revision, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Valid(request) || revision.Reference != request.Revision)
            return ValueTask.FromResult(new ResourceAcquisitionPreparationResult(ResourceAcquisitionPreparationStatus.InvalidInput));
        if (FindPreparer(request) is not { } preparer)
            return ValueTask.FromResult(new ResourceAcquisitionPreparationResult(ResourceAcquisitionPreparationStatus.UnsupportedMode));
        return ExecuteAsync(request, revision, request.SelectedResources!.ToHashSet(), preparer, token);
    }
    private static async ValueTask<ResourceAcquisitionPreparationResult> ExecuteAsync(ResourceAcquisitionPreparationRequest request,
        ManifestRevision revision, HashSet<ManifestLocalId> selectedSet, IResourceAcquisitionPreparer preparer, CancellationToken token)
    {
        if (!selectedSet.IsSubsetOf(revision.Declaration.Spec.Resources.Keys))
            return new(ResourceAcquisitionPreparationStatus.UnsupportedMode);
        var resources = revision.Declaration.Spec.Resources
            .Where(item => selectedSet.Contains(item.Key)).ToDictionary();
        var result = await preparer.PrepareAsync(request with { ApplicationId = revision.Declaration.ApplicationId }, resources, token);
        if (result.Status != ResourceAcquisitionPreparationStatus.Prepared) return result with { Binding = null };
        try
        {
            var binding = result.Binding ?? throw new InvalidDataException("Prepared binding is unavailable.");
            if (binding.Credentialless) binding = binding with { CredentiallessInputFormat = request.Input.Format };
            binding.Validate();
            if (binding.Input.Resources.Any(x => !revision.Declaration.Spec.Resources.ContainsKey(x.Resource)))
                throw new InvalidDataException("Prepared acquisition group is outside the target declaration.");
            if (binding.GroupId != request.RequestId || binding.Environment != request.Environment || binding.Revision != request.Revision ||
                binding.Credentialless != request.Credentialless || binding.Mode != request.Mode ||
                !selectedSet.SetEquals(binding.Input.Resources.Select(x => x.Resource)))
                return new(ResourceAcquisitionPreparationStatus.UnsupportedMode);
            return result with { Binding = binding with { InputSlot = request.Credentialless ? null : preparer.CredentialSlot?.Name } };
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException)
        { return new(ResourceAcquisitionPreparationStatus.UnsupportedMode); }
    }
}
