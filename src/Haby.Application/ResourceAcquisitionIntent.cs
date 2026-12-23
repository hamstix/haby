using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Domain;

namespace Haby.Application;

/// <summary>One exact Resource's acquisition. Payloads are closed adapter contracts, never material.</summary>
public sealed record ResourceAcquisitionRequest(ManifestLocalId Resource, ResourceAcquisitionMode Mode,
    DurableActionPayload? Input = null, ProtectedCredentialReference? Credential = null)
{
    public DurableActionPayload? SharingRequest { get; init; }
    public Guid? GroupId { get; init; }
}

public sealed class ResourceAcquisitionIntent : IEquatable<ResourceAcquisitionIntent>
{
    public IReadOnlyList<ResourceAcquisitionRequest> Resources { get; }
    public WorkloadAdoptionIntent? WorkloadAdoption { get; }

    // Ordinary Deployment and runtime-account creation already have exact named
    // journal actions. The Plan still carries their observed absence and roster.
    internal WorkloadAdoptionIntent? WorkloadDependencies =>
        WorkloadAdoption is { RequiresDependencies: true } intent ? intent : null;
    public ResourceAcquisitionIntent(IEnumerable<ResourceAcquisitionRequest> resources, WorkloadAdoptionIntent? workloadAdoption = null)
    {
        var values = resources.ToArray();
        if (values.Length > 256 || values.Any(x => x?.Resource is null || !Enum.IsDefined(x.Mode) ||
                x.Mode == ResourceAcquisitionMode.Provision && (x.Input is not null || x.Credential is not null || x.GroupId is not null) ||
                x.Mode != ResourceAcquisitionMode.Provision && (x.Input is null || x.Input.Format is not { Length: > 0 and <= 128 } || x.Input.Json is not { Length: > 0 and <= 65536 }) ||
                x.GroupId == Guid.Empty || x.Credential is not null && x.GroupId is null ||
                x.SharingRequest is not null && (x.Mode != ResourceAcquisitionMode.Reference || !ReferenceSharingAuthorizationCodec.IsBounded(x.SharingRequest)) ||
                x.Credential is { } credential && (credential.Id == Guid.Empty || credential.Reference is null)) ||
            values.Select(x => x.Resource).Distinct().Count() != values.Length ||
            values.Where(x => x.GroupId is not null).GroupBy(x => x.GroupId).Any(group =>
                group.Select(x => x.Mode).Distinct().Count() != 1 || group.Count(x => x.Credential is not null) > 1))
            throw new ArgumentException("Invalid Resource acquisition set.");
        WorkloadAdoption = workloadAdoption;
        Resources = Array.AsReadOnly(values.OrderBy(x => x.Resource.Value, StringComparer.Ordinal).ToArray());
    }
    public ResourceAcquisitionRequest Resource(ManifestLocalId resource) => Resources.Single(x => x.Resource == resource);
    public void Validate(NormalizedManifestSpec spec)
    {
        if (!spec.Resources.Keys.ToHashSet().SetEquals(Resources.Select(x => x.Resource)) ||
            Resources.Any(x => x.Mode == ResourceAcquisitionMode.Adopt && x.GroupId is null))
            throw new InvalidDataException("Acquisition Resource coverage differs from declaration.");
    }
    public static ResourceAcquisitionIntent Provision(IEnumerable<ManifestLocalId> resources) => new(resources.Select(x => new ResourceAcquisitionRequest(x, ResourceAcquisitionMode.Provision)));
    public bool Equals(ResourceAcquisitionIntent? other) => other is not null && Equals(WorkloadAdoption, other.WorkloadAdoption) && Resources.SequenceEqual(other.Resources);
    public override bool Equals(object? obj) => obj is ResourceAcquisitionIntent other && Equals(other);
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(ResourceAcquisitionIntentCodec.Encode(this));
    public static ResourceOrigin Origin(ResourceAcquisitionMode mode) => mode switch
    { ResourceAcquisitionMode.Provision => ResourceOrigin.Provisioned, ResourceAcquisitionMode.Adopt => ResourceOrigin.Adopted, ResourceAcquisitionMode.Reference => ResourceOrigin.Referenced, _ => throw new InvalidDataException() };
    public static ResourceLifecycleAuthority Authority(ResourceAcquisitionMode mode) => mode switch
    { ResourceAcquisitionMode.Provision or ResourceAcquisitionMode.Adopt => ResourceLifecycleAuthority.Provisioned, ResourceAcquisitionMode.Reference => ResourceLifecycleAuthority.ConsumptionOnly, _ => throw new InvalidDataException() };
}

public static class ResourceAcquisitionIntentCodec
{
    public static string Encode(ResourceAcquisitionIntent intent)
    {
        var json = JsonSerializer.Serialize(new AcquisitionDocument(3, intent.Resources.Select(EncodeMember).ToArray(), intent.WorkloadAdoption), AcquisitionJsonContext.Default.AcquisitionDocument);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 1048576) throw new InvalidDataException("Acquisition set exceeds bound.");
        return json;
    }
    internal static string EncodeWorkloadMember(WorkloadAdoptionMember? member) => JsonSerializer.Serialize(
        member is null ? null : new WorkloadAdoptionIntent([member]).Members.Single(), AcquisitionJsonContext.Default.WorkloadAdoptionMember);

    internal static WorkloadAdoptionMember? DecodeWorkloadMember(string json)
    {
        try
        {
            if (string.IsNullOrEmpty(json) || System.Text.Encoding.UTF8.GetByteCount(json) > 16384) throw new InvalidDataException("Invalid frozen Workload acquisition.");
            var member = JsonSerializer.Deserialize(json, AcquisitionJsonContext.Default.WorkloadAdoptionMember);
            if (EncodeWorkloadMember(member) != json) throw new InvalidDataException("Noncanonical frozen Workload acquisition.");
            return member;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        { throw new InvalidDataException("Invalid frozen Workload acquisition.", error); }
    }

    public static ResourceAcquisitionIntent Decode(string json)
    {
        try
        {
            if (System.Text.Encoding.UTF8.GetByteCount(json) > 1048576) throw new InvalidDataException("Acquisition set exceeds bound.");
            var document = JsonSerializer.Deserialize(json, AcquisitionJsonContext.Default.AcquisitionDocument);
            if (document?.Version != 3) throw new InvalidDataException("Unsupported acquisition format.");
            return new(document.Resources.Select(DecodeMember), document.WorkloadAdoption);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or NullReferenceException or InvalidOperationException)
        { throw new InvalidDataException("Invalid acquisition set.", e); }
    }

    internal static AcquisitionMember EncodeMember(ResourceAcquisitionRequest x) => new(x.Resource.Value, (int)x.Mode,
        x.Input?.Format, x.Input?.Json, x.Credential?.Id, x.Credential?.Reference.SecretId.ToString(), x.Credential?.Reference.SecretVersionId.ToString(), x.SharingRequest, x.GroupId);

    internal static ResourceAcquisitionRequest DecodeMember(AcquisitionMember x) => new(ManifestLocalId.Create(x.Resource), (ResourceAcquisitionMode)x.Mode,
            x.Format is null && x.Input is null ? null : new(x.Format!, x.Input!),
            x.Credential is null && x.Secret is null && x.Version is null ? null :
            new(x.Credential ?? throw new InvalidDataException(), new(SecretId.Parse(x.Secret!), SecretVersionId.Parse(x.Version!))))
    {
        SharingRequest = x.SharingRequest,
        GroupId = x.GroupId
    };
}
internal sealed record AcquisitionDocument(int Version, AcquisitionMember[] Resources,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkloadAdoptionIntent? WorkloadAdoption = null);
internal sealed record AcquisitionMember(string Resource, int Mode, string? Format, string? Input, Guid? Credential, string? Secret, string? Version, DurableActionPayload? SharingRequest, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? GroupId = null);
[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(AcquisitionDocument))]
[JsonSerializable(typeof(WorkloadAdoptionMember))]
internal partial class AcquisitionJsonContext : JsonSerializerContext;
