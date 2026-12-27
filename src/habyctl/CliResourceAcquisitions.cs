using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Operator.Contracts;

namespace Haby.Cli;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(CliDirectAcquisitionInput))]
internal partial class CliAcquisitionInputJsonContext : JsonSerializerContext;

internal sealed record CliAcquisitionPayload(string Format, JsonElement Input);
internal sealed record CliDirectAcquisitionInput(string[]? Provisions = null, CliDirectReference[]? References = null,
    CliDirectAcquisitionGroup[]? ReferenceGroups = null, CliDirectAcquisitionGroup[]? AdoptGroups = null, CliWorkloadInput? Workloads = null);
internal sealed record CliWorkloadInput(string Mode, CliReplacementCandidate[]? ReplaceDeployments = null);
internal sealed record CliReplacementCandidate(string Component, string Workload);
internal sealed record CliDirectReference(string Resource, CliAcquisitionPayload Input, CliAcquisitionPayload? SharingRequest = null);
internal sealed record CliDirectAcquisitionGroup(string[] Resources, CliAcquisitionPayload Input, CliDirectCredential? Credential = null,
    bool Credentialless = false);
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
            if (value.Workloads?.ReplaceDeployments is { } candidates)
            {
                if (result.Workloads.Mode != WorkloadAcquisitionMode.AdoptOrCreate || candidates.Length is < 1 or > 32 ||
                    candidates.Any(item => item is null || !ValidName(item.Component) || !ValidName(item.Workload)) ||
                    candidates.Distinct().Count() != candidates.Length)
                    throw Invalid();
                result.Workloads.ReplaceDeployments.AddRange(candidates.Select(item =>
                    new ReplacementCandidate { Component = item.Component, Workload = item.Workload }));
            }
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
            ReadGroups(value.ReferenceGroups, result.ReferenceGroups);
            ReadGroups(value.AdoptGroups, result.AdoptGroups);
            return result;

            void ReadGroups(CliDirectAcquisitionGroup[]? groups, Google.Protobuf.Collections.RepeatedField<PlanAcquisitionGroup> target)
            {
                foreach (var group in groups ?? [])
                {
                    token.ThrowIfCancellationRequested();
                    if (group is null || group.Resources is not { Length: > 0 } || group.Input is null ||
                        group.Credentialless == (group.Credential is not null)) throw Invalid();
                    var acquisition = new PlanAcquisitionGroup { Input = Payload(group.Input) };
                    acquisition.Resources.AddRange(group.Resources.Select(UniqueResource));
                    if (group.Credentialless) acquisition.Credentialless = true;
                    else if (group.Credential is { } credential && ValidName(credential.Slot) &&
                        ValidName(credential.InputName) && inputNames.Add(credential.InputName))
                        acquisition.Credential = new() { Slot = credential.Slot, InputName = credential.InputName };
                    else throw Invalid();
                    target.Add(acquisition);
                }
            }

            string UniqueResource(string resource) =>
                ValidName(resource) && resources.Add(resource) && resources.Count <= 256 ? resource : throw Invalid();
        }
        catch (JsonException) { throw Invalid(); }
        finally { Array.Clear(bytes); }
    }

    private static bool ValidName(string value) => value is { Length: > 0 and <= 63 } &&
        char.IsAsciiLetterLower(value[0]) && value[^1] != '-' &&
        value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    private static AcquisitionPayload Payload(CliAcquisitionPayload input)
    {
        if (input.Format is not { Length: > 0 and <= 128 } || input.Input.ValueKind != JsonValueKind.Object)
            throw Invalid();
        return new() { Format = input.Format, Json = input.Input.GetRawText() };
    }

    private static InvalidDataException Invalid() => new("Invalid Resource acquisitions document.");
}
