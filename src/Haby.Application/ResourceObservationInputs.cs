using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Domain;

namespace Haby.Application;

public enum ResourceAcquisitionMode { Provision = 0, Reference = 2, Adopt = 3 }
public enum ResourceOrigin { Provisioned = 0, Referenced = 2, Adopted = 3 }
public enum ResourceLifecycleAuthority { Provisioned = 0, ConsumptionOnly = 2 }

/// <summary>Adapter-owned, non-secret verification inputs for one exact accepted Resource.</summary>
public sealed record ResourceObservationMemberInput(ManifestLocalId Resource, DurableActionPayload Input,
    ProtectedCredentialReference? Credential = null);

/// <summary>Exact verified input members of a protected or credentialless acquisition group.</summary>
public sealed class ResourceObservationInputs : IEquatable<ResourceObservationInputs>
{
    public IReadOnlyList<ResourceObservationMemberInput> Resources { get; }

    public ResourceObservationInputs(IEnumerable<ResourceObservationMemberInput> resources)
    {
        ArgumentNullException.ThrowIfNull(resources);
        var supplied = resources.ToArray();
        if (supplied.Any(x => x?.Resource is null)) throw new ArgumentException("Invalid Resource observation identity.");
        var items = supplied.OrderBy(x => x.Resource.Value, StringComparer.Ordinal).ToArray();
        if (items.Length is < 1 or > 256 || items.Select(x => x.Resource).Distinct().Count() != items.Length ||
            items.Any(x => x.Credential is { } credential && (credential.Id == Guid.Empty || credential.Reference is null) || x.Input is null || string.IsNullOrWhiteSpace(x.Input.Format) || x.Input.Format.Length > 128 ||
                string.IsNullOrWhiteSpace(x.Input.Json) || x.Input.Json.Length > 65536))
            throw new ArgumentException("Invalid Resource observation inputs.");
        Resources = Array.AsReadOnly(items);
    }

    public bool Equals(ResourceObservationInputs? other) => other is not null && Resources.SequenceEqual(other.Resources);
    public override bool Equals(object? obj) => obj is ResourceObservationInputs other && Equals(other);
    public override int GetHashCode() => ResourceObservationInputsCodec.Encode(this)!.GetHashCode(StringComparison.Ordinal);
}

public static class ResourceObservationInputsCodec
{
    public static string? Encode(ResourceObservationInputs? intent)
    {
        if (intent is null) return null;
        var json = JsonSerializer.Serialize(new ObservationInputsDocument(3, intent.Resources.Select(x =>
            new ObservationMemberDocument(x.Resource.Value, x.Input.Format, x.Input.Json, x.Credential?.Id,
                x.Credential?.Reference.SecretId.ToString(), x.Credential?.Reference.SecretVersionId.ToString())).ToArray()),
            ObservationInputsJsonContext.Default.ObservationInputsDocument);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 1048576)
            throw new InvalidDataException("Observation inputs exceeds bound.");
        return json;
    }

    public static ResourceObservationInputs? Decode(string? json)
    {
        if (json is null) return null;
        try
        {
            if (System.Text.Encoding.UTF8.GetByteCount(json) > 1048576) throw new InvalidDataException("Observation inputs exceeds bound.");
            var value = JsonSerializer.Deserialize(json, ObservationInputsJsonContext.Default.ObservationInputsDocument);
            if (value is null || value.Version != 3) throw new InvalidDataException("Unsupported observation input format.");
            return new(value.Resources.Select(x => new ResourceObservationMemberInput(ManifestLocalId.Create(x.Resource), new(x.Format, x.Input),
                x.Credential is { } id && x.Secret is not null && x.Version is not null
                    ? new(id, new(SecretId.Parse(x.Secret), SecretVersionId.Parse(x.Version)))
                    : x.Credential is null && x.Secret is null && x.Version is null ? null
                    : throw new InvalidDataException("Incomplete protected input reference."))));
        }
        catch (Exception e) when (e is JsonException or ArgumentException or NullReferenceException)
        { throw new InvalidDataException("Invalid Resource observation inputs."); }
    }
}

internal sealed record ObservationInputsDocument(int Version, ObservationMemberDocument[] Resources);
internal sealed record ObservationMemberDocument(string Resource, string Format, string Input, Guid? Credential, string? Secret, string? Version);
[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(ObservationInputsDocument))]
internal partial class ObservationInputsJsonContext : JsonSerializerContext;
