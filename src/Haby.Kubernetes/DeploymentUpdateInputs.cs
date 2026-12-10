using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haby.Application;

namespace Haby.Kubernetes;

internal static class WorkloadUpdateInputs
{
    // Compare all selected inputs, including absence/tokens and exact Profile revisions.
    // Only explicitly admitted adapter-owned declarations may differ. Layout
    // origins are derived from these declarations, not independently selected inputs.
    internal static bool Same(DurablePlanningInputs previous, DurablePlanningInputs target,
        ProviderInput.Workload? deliveryTransition = null, bool correctiveSettings = false)
    {
        previous.Validate(); target.Validate();
        if (previous.Environment != target.Environment || previous.EnvironmentKey != target.EnvironmentKey ||
            previous.Revision.ApplicationRecordId != target.Revision.ApplicationRecordId ||
            previous.Providers.Entries.Count != target.Providers.Entries.Count ||
            previous.Providers.Entries.Any(x => !target.Providers.Entries.TryGetValue(x.Key, out var value) || x.Value != value)) return false;
        return Semantic(ConfigurationPlanningSnapshotCodec.Encode(previous.Configuration!), deliveryTransition, correctiveSettings) ==
            Semantic(ConfigurationPlanningSnapshotCodec.Encode(target.Configuration!), deliveryTransition, correctiveSettings);
    }

    private static string Semantic(string json, ProviderInput.Workload? deliveryTransition, bool correctiveSettings)
    {
        // Match ConfigurationPlanningSnapshotCodec: accepted Profile wrappers can exceed the default depth.
        var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 160 })!.AsObject();
        root.Remove("revision");
        var manifest = root["manifest"]!;
        foreach (var component in manifest["spec"]!["components"]!.AsObject())
            if (component.Value?["workloads"] is JsonObject workloads)
                foreach (var workload in workloads)
                {
                    var properties = workload.Value!["properties"]!["members"]!.AsObject();
                    properties.Remove("image");
                    if (correctiveSettings && properties["overrides"]?["members"] is JsonObject overrides)
                    {
                        overrides.Remove("replicas");
                        overrides.Remove("minReadySeconds");
                        overrides.Remove("rolloutSeconds");
                        if (overrides.Count == 0) properties.Remove("overrides");
                    }
                    if (deliveryTransition is not null && component.Key == deliveryTransition.Component.Value &&
                        workload.Key == deliveryTransition.Id.Value)
                        properties.Remove("configuration");
                }
        // Preserve renderer/formatter/default pins and expanded layouts: selected
        // implementation or effective configuration changes are meaningful inputs.
        return Canonical(root);
    }

    internal static string Canonical(JsonNode node)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) Write(node, writer);
        return Encoding.UTF8.GetString(stream.ToArray());
        static void Write(JsonNode? value, Utf8JsonWriter writer)
        {
            if (value is JsonObject obj)
            {
                writer.WriteStartObject();
                foreach (var item in obj.OrderBy(x => x.Key, StringComparer.Ordinal)) { writer.WritePropertyName(item.Key); Write(item.Value, writer); }
                writer.WriteEndObject();
            }
            else if (value is JsonArray array) { writer.WriteStartArray(); foreach (var item in array) Write(item, writer); writer.WriteEndArray(); }
            else if (value is null) writer.WriteNullValue();
            else value.WriteTo(writer);
        }
    }
}
