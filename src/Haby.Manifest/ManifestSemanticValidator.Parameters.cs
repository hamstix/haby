using System.Text.Json;
using Haby.Domain;

namespace Haby.Manifest;

internal static partial class ManifestSemanticValidator
{
    private static void ValidateParameterDefinitions(Dictionary<string, ParameterDefinition> definitions,
        List<ManifestDiagnostic> diagnostics)
    {
        foreach (var (name, definition) in definitions)
        {
            var path = "/spec/parameters/" + Escape(name);
            if (definition is StringParameterDefinition { DefaultExpression: { } source } && !ParameterValueRules.IsExpression(source))
                diagnostics.Add(Error("manifest.parameter.expression-invalid", path + "/defaultExpression",
                    "Only environment.key and application.id substitutions are supported."));
            if (definition.Default.ValueKind != JsonValueKind.Undefined && !AcceptsLiteral(definition, definition.Default))
                diagnostics.Add(InvalidParameterLiteral(path + "/default"));
        }
    }

    private static void ValidateComponentParameters(Dictionary<string, ParameterDefinition> definitions,
        ComponentDeclaration component, string componentPath, List<Projection> projections, List<ManifestDiagnostic> diagnostics)
    {
        foreach (var (name, value) in component.ParameterDefaults)
        {
            var path = componentPath + "/parameterDefaults/" + Escape(name);
            if (!definitions.TryGetValue(name, out var definition))
                diagnostics.Add(Missing(path, "parameter", name));
            else if (!AcceptsLiteral(definition, value))
                diagnostics.Add(InvalidParameterLiteral(path));
        }

        foreach (var (name, declaration) in component.Documents)
        {
            if (declaration is not JsonConfigurationDocument document) continue;
            for (var index = 0; index < document.ParameterProjections.Count; index++)
            {
                var projection = document.ParameterProjections[index];
                var path = componentPath + "/documents/" + Escape(name) + "/parameterProjections/" + index;
                if (!definitions.ContainsKey(projection.ParameterRef))
                    diagnostics.Add(Missing(path + "/parameterRef", "parameter", projection.ParameterRef));

                var projectionPath = path + "/path";
                var segments = Decode(projection.Path);
                if (segments is null)
                {
                    diagnostics.Add(Error("manifest.document.projection-path-invalid", projectionPath, "The projection path is invalid."));
                    continue;
                }

                var collision = TemplateCollision(document.Template, segments);
                if (collision is not null)
                    diagnostics.Add(Error(collision == "array-traversal" ? "manifest.document.projection-path-invalid" : "manifest.document.projection-collision",
                        projectionPath, "A projection path conflicts with the document template.", ("reason", collision)));
                if (collision != "array-traversal")
                    projections.Add(new(name, projection.Path, null, projectionPath, segments));
            }
        }
    }

    private static ManifestDiagnostic InvalidParameterLiteral(string path) =>
        Error("manifest.parameter.literal-invalid", path, "The literal does not match the parameter type or constraints.");

    private static bool AcceptsLiteral(ParameterDefinition definition, JsonElement value) => definition switch
    {
        StringParameterDefinition text when value.ValueKind == JsonValueKind.String => ParameterValueRules.AcceptsString(value.GetString()!, text.MinLength, text.MaxLength, text.AllowedValues),
        BooleanParameterDefinition => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        ObjectParameterDefinition => value.ValueKind == JsonValueKind.Object,
        IntegerParameterDefinition integer when value.ValueKind == JsonValueKind.Number =>
            AcceptsNumber(value, true, integer.Minimum?.RawText, integer.Maximum?.RawText, integer.AllowedValues?.Select(x => x.RawText)),
        NumberParameterDefinition number when value.ValueKind == JsonValueKind.Number =>
            AcceptsNumber(value, false, number.Minimum?.RawText, number.Maximum?.RawText, number.AllowedValues?.Select(x => x.RawText)),
        _ => false
    };

    private static bool AcceptsNumber(JsonElement value, bool integer, string? minimum, string? maximum, IEnumerable<string>? allowed) =>
        ParameterValueRules.AcceptsNumber(ExactManifestNumber.Parse(value.GetRawText()), integer,
            minimum is null ? null : ExactManifestNumber.Parse(minimum),
            maximum is null ? null : ExactManifestNumber.Parse(maximum), allowed?.Select(ExactManifestNumber.Parse));
}
