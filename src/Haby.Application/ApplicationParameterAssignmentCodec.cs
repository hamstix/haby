using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Haby.Domain;
using Haby.Manifest;

namespace Haby.Application;

/// <summary>One bounded ordinary JSON document, used for both partial apply input and current assignment snapshots.</summary>
public static class ApplicationParameterAssignmentCodec
{
    public const int MaxBytes = 1024 * 1024;
    private static readonly JsonDocumentOptions Options = new() { MaxDepth = ConfigurationDocumentCodec.MaxContainers };

    public static ImmutableDictionary<ApplicationParameterKey, ConfigurationValue> Decode(ReadOnlyMemory<byte> input)
    {
        using var document = Read(input);
        var root = Members(document.RootElement);
        if (root.Keys.Any(key => key is not ("parameters" or "components"))) throw new InvalidDataException("Invalid parameter assignment shape.");
        var values = ImmutableDictionary.CreateBuilder<ApplicationParameterKey, ConfigurationValue>();
        if (root.TryGetValue("parameters", out var application)) Add(null, application);
        if (root.TryGetValue("components", out var components))
        {
            foreach (var (component, entry) in Members(components))
            {
                var fields = Members(entry);
                if (fields.Count != 1 || !fields.TryGetValue("parameters", out var componentValues))
                    throw new InvalidDataException("Invalid Component parameter assignments.");
                Add(ManifestLocalId.Create(component), componentValues);
            }
        }
        return values.ToImmutable();

        void Add(ManifestLocalId? component, JsonElement map)
        {
            foreach (var (key, value) in Members(map))
                values.Add(new(component, ManifestLocalId.Create(key)), Literal(value));
        }
    }

    public static ConfigurationValue DecodeLiteral(ReadOnlyMemory<byte> input)
    {
        using var document = Read(input);
        return Literal(document.RootElement);
    }

    public static string? Encode(IReadOnlyDictionary<ApplicationParameterKey, ConfigurationValue> assignments)
    {
        ConfigurationObject Parameters(IEnumerable<KeyValuePair<ApplicationParameterKey, ConfigurationValue>> values) =>
            new(values.Select(entry => KeyValuePair.Create(entry.Key.Parameter.Value, entry.Value)));
        var components = assignments.Where(entry => entry.Key.Component is not null).GroupBy(entry => entry.Key.Component!);
        var root = new ConfigurationObject([
            KeyValuePair.Create<string, ConfigurationValue>("parameters", Parameters(assignments.Where(entry => entry.Key.Component is null))),
            KeyValuePair.Create<string, ConfigurationValue>("components", new ConfigurationObject(components.Select(group =>
                KeyValuePair.Create<string, ConfigurationValue>(group.Key.Value, new ConfigurationObject([
                    KeyValuePair.Create<string, ConfigurationValue>("parameters", Parameters(group))
                ])))))
        ]);
        try { ConfigurationDocumentCodec.ValidateTree(root); }
        catch (ConfigurationDocumentLimitException) { return null; }
        var encoded = ConfigurationJson.SerializeCanonical(root).Json;
        return encoded is not null && Encoding.UTF8.GetByteCount(encoded) <= MaxBytes ? encoded : null;
    }

    private static JsonDocument Read(ReadOnlyMemory<byte> input)
    {
        if (input.Length > MaxBytes) throw new ConfigurationDocumentLimitException();
        return JsonDocument.Parse(input, Options);
    }

    private static ConfigurationValue Literal(JsonElement value)
    {
        if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Object))
            throw new InvalidDataException("A parameter root requires a scalar or object.");
        return ConfigurationValueMapper.FromValidatedJson(value);
    }

    private static Dictionary<string, JsonElement> Members(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a parameter assignment object.");
        return value.EnumerateObject().ToDictionary(member => member.Name, member => member.Value, StringComparer.Ordinal);
    }
}
