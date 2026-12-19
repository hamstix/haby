using System.Text.Json;
using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Application;

internal static class ApplicationExportSourceCodec
{
    internal static void Write(Utf8JsonWriter w, ApplicationExportSource source)
    {
        if (source.Producer.Generation.Value > source.AppliedGeneration.Value ||
            source.Attempt == Guid.Empty || source.Association == Guid.Empty ||
            source.Action.Admission.Mode is not (ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.Adopt or ResourceAcquisitionMode.Provision) ||
            source.OutputKey.Length is < 1 or > 128 || source.OutputKey.Any(char.IsControl) ||
            source.OutputFingerprint.Length != 64 || source.OutputFingerprint.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("Invalid frozen Application export evidence.");

        w.WriteStartObject();
        w.WriteString("owner"u8, source.Owner.Value);
        w.WriteString("export"u8, source.Export.Value);
        w.WriteString("contract"u8, source.Contract.Value);
        w.WriteString("profile"u8, source.AccessProfile?.Value);
        w.WriteString("application"u8, source.Revision.ApplicationRecordId.ToString());
        w.WriteNumber("revision"u8, source.Revision.RevisionNumber.Value);
        w.WriteNumber("applied"u8, source.AppliedGeneration.Value);
        w.WriteString("deployment"u8, source.Producer.DeploymentId.ToString());
        w.WriteNumber("source"u8, source.Producer.Generation.Value);
        w.WriteString("operation"u8, source.Producer.OperationId.Value);
        w.WriteString("resource"u8, source.Resource.Value);
        w.WritePropertyName("action"u8);
        ConfigurationRenderPinCodec.WriteAction(w, source.Action);
        w.WriteString("output"u8, source.OutputKey);
        w.WriteString("attempt"u8, source.Attempt);
        w.WriteString("association"u8, source.Association);
        w.WriteString("environment"u8, source.Delivery.Environment.ToString());
        w.WriteString("provider"u8, source.Delivery.Provider.ToString());
        w.WriteNumber("providerRevision"u8, source.Delivery.Revision.Value);
        w.WriteStartArray("delivery"u8);
        foreach (var scope in source.Delivery.Scopes)
        {
            w.WriteStartObject();
            w.WriteString("slot"u8, scope.Slot);
            w.WriteString("secret"u8, scope.Reference.SecretId.ToString());
            w.WriteString("version"u8, scope.Reference.SecretVersionId.ToString());
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteString("fingerprint"u8, source.OutputFingerprint);
        if (source.EffectivePayload is { } effective)
        {
            if (effective.Length is < 1 or > 65536) throw new InvalidDataException("Invalid frozen export connection.");
            w.WriteString("effective"u8, effective);
        }
        w.WriteEndObject();
    }

    internal static ApplicationExportSource Read(JsonElement e)
    {
        string Text(string name) => e.GetProperty(name).GetString() ?? throw new InvalidDataException();
        long Number(string name) => e.GetProperty(name).GetInt64();
        var profile = e.GetProperty("profile"u8).GetString();
        return new(ApplicationId.Create(Text("owner")), ManifestLocalId.Create(Text("export")), OutputContractId.Create(Text("contract")),
            profile is null ? null : ManifestLocalId.Create(profile),
            ManifestRevisionRef.Create(ApplicationRecordId.Parse(Text("application")), ManifestRevisionNumber.Create(Number("revision"))),
            DeploymentGeneration.Create(Number("applied")),
            new(ApplicationDeploymentId.Parse(Text("deployment")), DeploymentGeneration.Create(Number("source")), OperationId.Create(Text("operation"))),
            ManifestLocalId.Create(Text("resource")), ConfigurationRenderPinCodec.Action(e.GetProperty("action"u8)), Text("output"),
            e.GetProperty("attempt"u8).GetGuid(), e.GetProperty("association"u8).GetGuid(),
            new SharedApplicationDelivery(e.GetProperty("delivery"u8).EnumerateArray().Select(slot => new SharedCredentialScope(
                EnvironmentRecordId.Parse(Text("environment")), ProviderInstanceId.Parse(Text("provider")),
                ProviderConfigurationRevisionNumber.Create(Number("providerRevision")), slot.GetProperty("slot"u8).GetString() ?? throw new InvalidDataException(),
                SharedCredentialUse.ApplicationDelivery, new(SecretId.Parse(slot.GetProperty("secret"u8).GetString() ?? throw new InvalidDataException()),
                    SecretVersionId.Parse(slot.GetProperty("version"u8).GetString() ?? throw new InvalidDataException()))))), Text("fingerprint"))
        { EffectivePayload = e.TryGetProperty("effective"u8, out var saved) ? saved.GetString() : null };
    }
}
