using System.Text.Json.Nodes;

internal static class ConfiguredSurgeFixture
{
    internal static JsonNode CopyForOverlappingRollout(JsonNode template)
    {
        // Leave the primary defaulting control untouched. The two surge fixtures share the disposable node.
        var envelope = template.DeepClone();
        var workload = envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!;
        workload["properties"]!["overrides"]!["resources"]!["requests"]!["cpu"] = "100m";
        return envelope;
    }
}
