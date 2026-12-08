using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliAcquisitionInput(CliAcquisitionMember[] Resources);
internal sealed record CliAcquisitionMember(string Resource, string Mode, string? ImportRequestId = null,
    CliImportInput? Input = null, CliImportInput? SharingRequest = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(CliAcquisitionInput))]
internal partial class CliAcquisitionInputJsonContext : JsonSerializerContext;

internal static class CliResourceAcquisitions
{
    internal static async Task<ResourceAcquisitionSet> ReadAsync(string path, CancellationToken token)
    {
        const int maxBytes = 1024 * 1024;
        await using var stream = File.OpenRead(path);
        var bytes = new byte[maxBytes + 1];
        try
        {
            var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, token);
            if (length is < 1 or > maxBytes) throw Invalid();
            var value = JsonSerializer.Deserialize(bytes.AsSpan(0, length), CliAcquisitionInputJsonContext.Default.CliAcquisitionInput);
            if (value?.Resources is not { Length: <= 256 }) throw Invalid();

            var result = new ResourceAcquisitionSet();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in value.Resources)
            {
                token.ThrowIfCancellationRequested();
                if (member?.Resource is not { Length: > 0 and <= 63 } resource || !names.Add(resource)) throw Invalid();
                var wire = new ResourceAcquisitionMember { Resource = resource };
                switch (member)
                {
                    case { Mode: "provision", ImportRequestId: null, Input: null, SharingRequest: null }:
                        wire.Mode = AcquisitionMode.Provision;
                        break;
                    case { Mode: "importUseAndRetain", Input: null, SharingRequest: null } when
                        Guid.TryParseExact(member.ImportRequestId, "D", out var id) && id != Guid.Empty:
                        wire.Mode = AcquisitionMode.ImportUseAndRetain;
                        wire.ImportRequestId = id.ToString("D");
                        break;
                    case { Mode: "reference", ImportRequestId: null, Input: { } input }:
                        wire.Mode = AcquisitionMode.Reference;
                        wire.Input = Payload(input);
                        if (member.SharingRequest is { } sharing) wire.SharingRequest = Payload(sharing);
                        break;
                    default: throw Invalid();
                }
                result.Resources.Add(wire);
            }
            return result;
        }
        catch (JsonException) { throw Invalid(); }
        finally { Array.Clear(bytes); }
    }

    private static AcquisitionPayload Payload(CliImportInput input)
    {
        if (input.Format is not { Length: > 0 and <= 128 } || input.Input.ValueKind != JsonValueKind.Object)
            throw Invalid();
        return new() { Format = input.Format, Json = input.Input.GetRawText() };
    }

    private static InvalidDataException Invalid() => new("Invalid Resource acquisitions document.");
}
