using System.Text.Json.Nodes;

internal static class ConfiguredDeploymentUpdateTarget
{
    internal static string PrepareEnvelope(JsonNode envelope, string image)
    {
        var targetImage = ImageReference(image);
        envelope["applicationVersion"] = "configured-update-v2";
        envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = targetImage;
        return targetImage;
    }

    internal static string ImageReference(string image)
    {
        const string sourcePrefix = "ghcr.io/hamstix/haby-runtime-consumer@sha256:";
        if (image.Length != sourcePrefix.Length + 64 || !image.StartsWith(sourcePrefix, StringComparison.Ordinal) ||
            image.AsSpan(sourcePrefix.Length).ContainsAnyExcept("0123456789abcdef"))
            throw new InvalidOperationException("Update qualification requires the canonical consumer image reference.");

        // The launcher already verified the tracked digest binding. Change only the registry port spelling.
        return "ghcr.io:443" + image["ghcr.io".Length..];
    }
}
