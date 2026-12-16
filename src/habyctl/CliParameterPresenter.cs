using System.Globalization;
using System.Text.Json;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliParameterAssignment(string ConcurrencyToken, string TechnicalActorId, string ChangedAtUtc, CliReference CheckedRevision);
internal sealed record CliParameterLayer(string Origin, bool Compatible, JsonElement? Value);
internal sealed record CliParameterItem(string Parameter, bool Declared, string? Origin, JsonElement? Value, CliParameterLayer[] Layers);
internal sealed record CliParameterData(string Environment, string Application, string ApplicationVersion, string? Component,
    CliReference? Revision, CliParameterAssignment? Assignment, string[]? Components, CliParameterItem[]? Parameters);

internal static class ParameterPresentation
{
    internal static CliParameterData? Inspect(ApplicationParameterInspectionReply reply, ApplicationParameterListRequest selection, string? parameter)
    {
        if (reply.Status != ApplicationParameterStatus.Found)
        {
            if (!ReadRefusal(reply.Status) || reply.Scope is not null || reply.Revision is not null || reply.Assignment is not null ||
                reply.HasComponent || reply.Components.Count != 0 || reply.Parameters.Count != 0)
                throw InvalidReply();
            return null;
        }
        if (!Equals(reply.Scope, selection.Scope) || reply.HasComponent != selection.HasComponent ||
            selection.HasComponent && reply.Component != selection.Component ||
            parameter is not null && (reply.Parameters.Count != 1 || reply.Parameters[0].Parameter != parameter) ||
            reply.Parameters.Any(item => !LocalName(item.Parameter)) ||
            reply.Parameters.Select(item => item.Parameter).Distinct(StringComparer.Ordinal).Count() != reply.Parameters.Count ||
            reply.Components.Any(component => !LocalName(component)) ||
            reply.Components.Distinct(StringComparer.Ordinal).Count() != reply.Components.Count)
            throw InvalidReply();
        var revision = Reference(reply.Revision);
        var assignment = Version(reply.Assignment);
        if (assignment is not null && assignment.CheckedRevision.ApplicationRecordId != revision.ApplicationRecordId)
            throw InvalidReply();
        return new(selection.Scope.Environment, selection.Scope.ApplicationId, selection.Scope.ApplicationVersion,
            selection.HasComponent ? selection.Component : null, revision, assignment, reply.Components.ToArray(),
            [.. reply.Parameters.Select(Parameter)]);
    }

    internal static CliParameterData? Write(ApplicationParameterWriteReply reply, ApplicationParameterScope scope)
    {
        if (!Succeeded(reply.Status) || reply.Status == ApplicationParameterStatus.Found)
        {
            if ((!ReadRefusal(reply.Status) && reply.Status is not (ApplicationParameterStatus.Conflict or ApplicationParameterStatus.InvalidValue)) ||
                reply.Scope is not null || reply.Assignment is not null) throw InvalidReply();
            return null;
        }
        if (!Equals(reply.Scope, scope) || reply.Status != ApplicationParameterStatus.Unchanged && reply.Assignment is null)
            throw InvalidReply();
        return new(scope.Environment, scope.ApplicationId, scope.ApplicationVersion, null, null, Version(reply.Assignment), null, null);
    }

    internal static string Outcome(ApplicationParameterStatus status)
    {
        var name = status.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    internal static bool Succeeded(ApplicationParameterStatus status) => status is ApplicationParameterStatus.Found or
        ApplicationParameterStatus.Created or ApplicationParameterStatus.Updated or ApplicationParameterStatus.Unchanged;

    private static bool ReadRefusal(ApplicationParameterStatus status) => status is
        ApplicationParameterStatus.InvalidRequest or ApplicationParameterStatus.InputTooLarge or ApplicationParameterStatus.EnvironmentNotFound or
        ApplicationParameterStatus.RevisionNotFound or ApplicationParameterStatus.ComponentNotFound or ApplicationParameterStatus.ParameterNotFound;

    private static CliParameterItem Parameter(ApplicationParameterInspection item)
    {
        if (item.Layers.Count > 4 || item.Layers.Select(layer => layer.Origin).Distinct().Count() != item.Layers.Count ||
            !item.Layers.Select(layer => layer.Origin).SequenceEqual(item.Layers.Select(layer => layer.Origin).Order()) ||
            item.HasEffectiveLayer != (item.Layers.LastOrDefault()?.Compatible == true) ||
            item.HasEffectiveLayer && (item.EffectiveLayer != item.Layers.Count - 1 || !item.Declared) ||
            !item.Declared && item.Layers.Any(layer => layer.Compatible))
            throw InvalidReply();
        var layers = item.Layers.Select(Layer).ToArray();
        var effective = item.HasEffectiveLayer ? layers[item.EffectiveLayer] : null;
        return new(item.Parameter, item.Declared, effective?.Origin, effective?.Value, layers);
    }

    private static CliParameterLayer Layer(ApplicationParameterLayer layer)
    {
        var origin = layer.Origin switch
        {
            ApplicationParameterOrigin.ApplicationDefault => "applicationDefault",
            ApplicationParameterOrigin.ComponentDefault => "componentDefault",
            ApplicationParameterOrigin.ApplicationAssignment => "applicationAssignment",
            ApplicationParameterOrigin.ComponentAssignment => "componentAssignment",
            _ => throw InvalidReply()
        };
        if (!layer.HasValueJson)
        {
            if (layer.Compatible) throw InvalidReply();
            return new(origin, false, null);
        }
        try
        {
            using var json = JsonDocument.Parse(layer.ValueJson.Memory);
            if (json.RootElement.ValueKind is JsonValueKind.Null or JsonValueKind.Array) throw InvalidReply();
            return new(origin, layer.Compatible, json.RootElement.Clone());
        }
        catch (JsonException) { throw InvalidReply(); }
    }

    private static CliParameterAssignment? Version(ApplicationParameterAssignmentVersion? value)
    {
        if (value is null) return null;
        if (!AssignmentPresentation.ValidToken(value.ConcurrencyToken) || value.Actor.Length is 0 or > 256 || value.Actor.Any(char.IsControl) ||
            !DateTimeOffset.TryParseExact(value.ChangedAtUtc, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ||
            time.Offset != TimeSpan.Zero) throw InvalidReply();
        return new(value.ConcurrencyToken, value.Actor, value.ChangedAtUtc, Reference(value.CheckedRevision));
    }

    private static CliReference Reference(RevisionReference? value) =>
        value is { RevisionNumber: > 0 } && AssignmentPresentation.ValidToken(value.ApplicationRecordId)
            ? new(value.ApplicationRecordId, value.RevisionNumber) : throw InvalidReply();

    private static bool LocalName(string value) => value.Length <= 63 && !value.Contains('.') && ProfilePresentation.ValidProfileId(value);
    private static InvalidDataException InvalidReply() => new("Invalid Application parameter reply.");
}

internal sealed partial class CliJsonPresenter
{
    internal int PrintParameters(string command, ApplicationParameterStatus status, CliParameterData? data)
    {
        Write(command, ParameterPresentation.Outcome(status), data, NoDiagnostics, CliOutputJsonContext.Default.CliEnvelopeCliParameterData);
        return ParameterPresentation.Succeeded(status) ? 0 : 1;
    }
}

internal sealed partial class CliTextPresenter
{
    internal int PrintParameters(ApplicationParameterStatus status, CliParameterData? data)
    {
        _output.WriteLine(ParameterPresentation.Outcome(status));
        if (data?.Parameters is { } values)
            foreach (var item in values)
            {
                var rendered = item.Value is { } value ? JsonSerializer.Serialize(value, CliOutputJsonContext.Default.JsonElement) : "(unresolved)";
                _output.WriteLine($"{item.Parameter}: {rendered} ({item.Origin ?? "no effective value"})");
                foreach (var layer in item.Layers.Where(layer => !layer.Compatible))
                    _output.WriteLine($"  {layer.Origin}: incompatible");
            }
        if (data?.Assignment is { } assignment)
            _output.WriteLine($"concurrencyToken: {assignment.ConcurrencyToken}");
        return ParameterPresentation.Succeeded(status) ? 0 : 1;
    }
}
