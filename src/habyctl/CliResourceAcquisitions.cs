using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Operator.Contracts;

namespace Haby.Cli;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(CliDirectAcquisitionInput))]
internal partial class CliAcquisitionInputJsonContext : JsonSerializerContext;

internal sealed record CliImportInput(string Format, JsonElement Input);
internal sealed record CliDirectAcquisitionInput(string[]? Provisions = null, CliDirectReference[]? References = null,
    CliDirectImport[]? Imports = null, CliWorkloadInput? Workloads = null);
internal sealed record CliWorkloadInput(string Mode);
internal sealed record CliDirectReference(string Resource, CliImportInput Input, CliImportInput? SharingRequest = null);
internal sealed record CliDirectImport(string[] Resources, CliImportInput Input, CliDirectCredential? Credential = null,
    bool Credentialless = false, CliDirectManagement[]? Management = null);
internal sealed record CliDirectManagement(string Resource, string Capability);
internal sealed record CliDirectCredential(string Slot, string InputName);

internal static class CliResourceAcquisitions
{
    internal static async Task<DirectPlanAcquisitions> ReadDirectAsync(string path, CancellationToken token)
    {
        const int maxBytes = 1024 * 1024;
        await using var stream = File.OpenRead(path);
        var bytes = new byte[maxBytes + 1];
        try
        {
            var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, token);
            if (length is < 1 or > maxBytes) throw Invalid();
            var value = JsonSerializer.Deserialize(bytes.AsSpan(0, length), CliAcquisitionInputJsonContext.Default.CliDirectAcquisitionInput);
            if (value is null) throw Invalid();
            var result = new DirectPlanAcquisitions();
            if (value.Workloads is { } workloads)
                result.Workloads = new()
                {
                    Mode = workloads.Mode switch
                    {
                        "create" => WorkloadAcquisitionMode.Create,
                        "adopt-or-create" => WorkloadAcquisitionMode.AdoptOrCreate,
                        _ => throw Invalid()
                    }
                };
            var resources = new HashSet<string>(StringComparer.Ordinal);
            var inputNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var provision in value.Provisions ?? [])
                result.Provisions.Add(UniqueResource(provision));
            foreach (var reference in value.References ?? [])
            {
                if (reference is null || reference.Input is null) throw Invalid();
                result.References.Add(new PlanReference
                {
                    Resource = UniqueResource(reference.Resource),
                    Input = Payload(reference.Input),
                    SharingRequest = reference.SharingRequest is null ? null : Payload(reference.SharingRequest)
                });
            }
            foreach (var group in value.Imports ?? [])
            {
                token.ThrowIfCancellationRequested();
                if (group is null || group.Resources is not { Length: > 0 } || group.Input is null ||
                    group.Credentialless == (group.Credential is not null)) throw Invalid();
                var import = new PlanImportGroup { Input = Payload(group.Input) };
                import.Resources.AddRange(group.Resources.Select(UniqueResource));
                if (group.Credentialless) import.Credentialless = true;
                else if (group.Credential is { } credential && ValidName(credential.Slot) &&
                    ValidName(credential.InputName) && inputNames.Add(credential.InputName))
                    import.Credential = new() { Slot = credential.Slot, InputName = credential.InputName };
                else throw Invalid();
                var managed = new HashSet<string>(StringComparer.Ordinal);
                foreach (var transfer in group.Management ?? [])
                {
                    if (transfer is null || !import.Resources.Contains(transfer.Resource) || !managed.Add(transfer.Resource) ||
                        transfer.Capability is not { Length: > 0 and <= 128 }) throw Invalid();
                    import.Management.Add(new PlanImportManagement { Resource = transfer.Resource, Capability = transfer.Capability });
                }
                result.Imports.Add(import);
            }
            return result;

            string UniqueResource(string resource) =>
                ValidName(resource) && resources.Add(resource) && resources.Count <= 256 ? resource : throw Invalid();
        }
        catch (JsonException) { throw Invalid(); }
        finally { Array.Clear(bytes); }
    }

    private static bool ValidName(string value) => value is { Length: > 0 and <= 63 } &&
        char.IsAsciiLetterLower(value[0]) && value[^1] != '-' &&
        value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    private static AcquisitionPayload Payload(CliImportInput input)
    {
        if (input.Format is not { Length: > 0 and <= 128 } || input.Input.ValueKind != JsonValueKind.Object)
            throw Invalid();
        return new() { Format = input.Format, Json = input.Input.GetRawText() };
    }

    private static InvalidDataException Invalid() => new("Invalid Resource acquisitions document.");
}
