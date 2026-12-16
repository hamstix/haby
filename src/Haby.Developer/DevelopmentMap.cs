using System.Text.Json;
using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Developer;

internal sealed record DeveloperDestination(ManifestLocalId Component, ManifestLocalId Document, string File);

internal sealed record DeveloperPullSelection(ApplicationId Application, IReadOnlyList<DeveloperDestination> Documents)
{
    internal static async Task<DeveloperPullSelection> FromRepositoryAsync(string root, string currentDirectory, string? component,
        bool all, string? application, string? document, string? output, CancellationToken token)
    {
        if (all && component is not null) throw Invalid();
        if (application is not null || document is not null || output is not null)
        {
            if (application is null || component is null || document is null || output is null || all) throw Invalid();
            return new(ApplicationId.Create(application),
                [new(ManifestLocalId.Create(component), ManifestLocalId.Create(document), DeveloperPaths.Relative(root, output))]);
        }

        var path = Path.Combine(root, ".haby", "development.json");
        DeveloperPaths.Validate(path, directory: false);
        using var parsed = JsonDocument.Parse(await DeveloperInput.ReadBoundedAsync(path, 64 * 1024, token));
        var fields = Fields(parsed.RootElement, "application", "components");
        var app = ApplicationId.Create(Text(fields["application"]));
        var components = fields["components"].EnumerateObject().Select(entry =>
        {
            var id = ManifestLocalId.Create(entry.Name);
            var item = Fields(entry.Value, "directory", "documents");
            var directory = DeveloperPaths.Relative(root, Text(item["directory"]), allowRoot: true);
            var documents = !item.TryGetValue("documents", out var map)
                ? new[] { new DeveloperDestination(id, ManifestLocalId.Create("settings"), Path.Combine(directory, "appsettings.Development.json")) }
                : map.EnumerateObject().Select(value =>
                    new DeveloperDestination(id, ManifestLocalId.Create(value.Name), DeveloperPaths.Relative(directory, Text(value.Value)))).ToArray();
            if (documents.Length == 0 || documents.Select(d => d.Document).Distinct().Count() != documents.Length)
                throw Invalid();
            return (Id: id, Directory: directory, Documents: documents);
        }).ToArray();
        if (components.Length == 0 || components.Select(c => c.Id).Distinct().Count() != components.Length) throw Invalid();
        if (component is not null)
        {
            var id = ManifestLocalId.Create(component);
            components = components.Where(x => x.Id == id).ToArray();
        }
        else if (!all && !DeveloperPaths.Comparer.Equals(root, currentDirectory))
        {
            components = components.Where(x => DeveloperPaths.Within(x.Directory, currentDirectory)).ToArray();
            if (components.Length != 1)
                throw new InvalidDataException("This directory does not identify one Component. Select --component or --all.");
        }
        var selected = components.SelectMany(x => x.Documents).ToArray();
        if (selected.Length is < 1 or > 32 || selected.Select(x => x.File).Distinct(DeveloperPaths.Comparer).Count() != selected.Length)
            throw Invalid();
        return new(app, selected);
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement element, params string[] known)
    {
        var fields = element.EnumerateObject().ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal);
        if (fields.Keys.Any(k => !known.Contains(k, StringComparer.Ordinal))) throw Invalid();
        return fields;
    }

    private static string Text(JsonElement element) => element.GetString() ?? throw Invalid();
    private static InvalidDataException Invalid() => new("Invalid development map or pull selection.");
}
