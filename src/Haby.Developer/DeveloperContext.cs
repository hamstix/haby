using System.Text;
using Haby.Application;
using Haby.Cli;
using Haby.Domain;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Haby.Developer;

internal sealed record DeveloperContext(string Name, Uri Endpoint, EnvironmentId Environment, string TokenFile)
{
    internal static async Task<DeveloperContext> SelectAsync(string home, string? selected, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(home)) throw Invalid();
        var directory = Path.Combine(home, ".haby");
        var config = Path.Combine(directory, "dev.yaml");
        DeveloperPaths.Validate(config, directory: false);
        var bytes = await DeveloperInput.ReadBoundedAsync(config, 64 * 1024, token);
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\ufeff');
            var parser = new Parser(new StringReader(text));
            var depth = 0;
            while (parser.MoveNext())
            {
                if (parser.Current is AnchorAlias) throw Invalid();
                if (parser.Current is MappingStart or SequenceStart && ++depth > 8) throw Invalid();
                if (parser.Current is MappingEnd or SequenceEnd) depth--;
            }
            var yaml = new YamlStream();
            yaml.Load(new StringReader(text));
            if (yaml.Documents.Count != 1) throw Invalid();
            var root = Fields(yaml.Documents[0].RootNode, "formatVersion", "currentContext", "instances", "contexts");
            if (Scalar(root, "formatVersion") != "1") throw Invalid();
            var name = selected ?? Scalar(root, "currentContext");
            _ = ManifestLocalId.Create(name);
            var context = Fields(Fields(root["contexts"])[name], "instance", "environmentId");
            var instanceName = Scalar(context, "instance");
            _ = ManifestLocalId.Create(instanceName);
            var environment = EnvironmentId.Create(Scalar(context, "environmentId"));
            var instance = Fields(Fields(root["instances"])[instanceName], "endpoint", "tokenFile");
            if (!Uri.TryCreate(Scalar(instance, "endpoint"), UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 ||
                endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != "/" || endpoint.Host.Length == 0) throw Invalid();
            var file = Scalar(instance, "tokenFile");
            var tokenFile = Path.GetFullPath(file, directory);
            if (DeveloperPaths.Comparer.Equals(config, tokenFile)) throw Invalid();
            return new(name, endpoint, environment, tokenFile);
        }
        finally { Array.Clear(bytes); }
    }

    internal async Task<string> ReadCredentialAsync(CancellationToken token)
    {
        DeveloperPaths.Validate(TokenFile, directory: false);
        PrivateLocalFile.RequirePrivate(TokenFile);
        var bytes = await DeveloperInput.ReadBoundedAsync(TokenFile, 256, token);
        try { return Credential(bytes); }
        finally { Array.Clear(bytes); }
    }

    internal static string Credential(ReadOnlySpan<byte> bytes)
    {
        var text = Encoding.ASCII.GetString(bytes);
        if (text.EndsWith('\n')) text = text[..^1];
        if (text.EndsWith('\r')) text = text[..^1];
        if (!DeveloperCredential.TryIdentify(text, out _)) throw new InvalidDataException("A valid developer credential is required.");
        return text;
    }

    private static Dictionary<string, YamlNode> Fields(YamlNode node, params string[] names)
    {
        if (node is not YamlMappingNode map || map.Children.Count > 32) throw Invalid();
        var fields = new Dictionary<string, YamlNode>(StringComparer.Ordinal);
        foreach (var (key, value) in map.Children)
            if (key is not YamlScalarNode { Value: { Length: > 0 and <= 128 } text } ||
                names.Length > 0 && !names.Contains(text, StringComparer.Ordinal) || !fields.TryAdd(text, value)) throw Invalid();
        return fields;
    }

    private static string Scalar(Dictionary<string, YamlNode> fields, string name) =>
        fields[name] is YamlScalarNode { Value: { Length: > 0 and <= 2048 } text } && !text.Any(char.IsControl) ? text : throw Invalid();

    private static InvalidDataException Invalid() => new("Invalid personal developer context configuration.");

    public override string ToString() => "[Developer context]";
}
