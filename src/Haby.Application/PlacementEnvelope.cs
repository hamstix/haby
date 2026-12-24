using System.Text;
using System.Text.Json;
using Haby.Manifest;

namespace Haby.Placement;

// The portable envelope is common; only the registered adapter interprets spec.
internal sealed record PlacementEnvelope(string ApiVersion, string Kind, string Name, int Revision)
{
    internal static PlacementEnvelope Read(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length is 0 or > 1048576) throw Invalid();
        try
        {
            _ = new UTF8Encoding(false, true).GetCharCount(payload.Span);
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            Unique(root);
            var metadata = root.GetProperty("metadata"u8);
            var kind = root.GetProperty("kind"u8).GetString();
            var apiVersion = root.GetProperty("apiVersion"u8).GetString();
            var name = metadata.GetProperty("name"u8).GetString();
            var number = metadata.GetProperty("revision"u8);
            if (number.ValueKind != JsonValueKind.Number || !number.TryGetDecimal(out var value) ||
                value is < 1 or > int.MaxValue || decimal.Truncate(value) != value) throw Invalid();
            var revision = (int)value;
            if (JsonNumberParts.Normalize(number.GetRawText()) !=
                JsonNumberParts.Normalize(revision.ToString(System.Globalization.CultureInfo.InvariantCulture))) throw Invalid();
            if (!Label(kind, 63) || !Label(apiVersion, 128) || !LocalName(name) ||
                root.GetProperty("spec"u8).ValueKind != JsonValueKind.Object)
                throw Invalid();
            return new(apiVersion!, kind!, name!, revision);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
        { throw Invalid(); }
    }

    internal static bool Label(string? value, int maxLength) => value is { Length: > 0 } && value.Length <= maxLength &&
        char.IsAsciiLetterOrDigit(value[0]) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '/');

    private static bool LocalName(string? value) => value is { Length: > 0 and <= 63 } && value[0] is >= 'a' and <= 'z' &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') && !value.EndsWith('-') && !value.Contains("--", StringComparison.Ordinal);

    private static void Unique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw Invalid();
                Unique(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) Unique(item);
        else if (value.ValueKind == JsonValueKind.Null) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("Invalid Placement envelope.");
}
