using System.Text.Json;
using Google.Protobuf;
using Haby.Cli;
using Haby.Configuration.Contracts;
using Haby.Domain;

namespace Haby.Developer;

internal sealed class DeveloperPull(DeveloperGit git)
{
    internal async Task ExecuteAsync(string currentDirectory, string? component,
        bool all, string? application, string? document, string? output,
        Func<PullDeveloperConfigurationRequest, CancellationToken, Task<PullDeveloperConfigurationReply>> retrieve, TextWriter status, CancellationToken token)
    {
        currentDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentDirectory));
        var root = await git.RootAsync(currentDirectory, token);
        DeveloperPaths.Validate(root, directory: true);
        DeveloperPaths.Validate(currentDirectory, directory: true);
        if (application is null && document is null && output is null)
            await git.RequireTrackedMapAsync(root, token);
        var selection = await DeveloperPullSelection.FromRepositoryAsync(root, currentDirectory, component, all, application, document, output, token);
        foreach (var target in selection.Documents)
            await CheckDestination(root, target.File, token);

        var request = new PullDeveloperConfigurationRequest { Application = selection.Application.Value };
        request.Documents.AddRange(selection.Documents.Select(target =>
            new DeveloperDocumentSelection { Component = target.Component.Value, Document = target.Document.Value }));
        var reply = await retrieve(request, token);
        var payloads = ValidateReply(reply, selection.Documents);

        var staged = new List<(string Temporary, string Target)>(selection.Documents.Count);
        var current = selection.Documents[0].File;
        var replaced = 0;
        try
        {
            foreach (var target in selection.Documents)
            {
                current = target.File;
                await CheckDestination(root, current, token);
                var temporary = Path.Combine(Path.GetDirectoryName(current)!, ".habydev-" + Guid.NewGuid().ToString("N") + ".tmp");
                await using var stream = PrivateLocalFile.Create(temporary);
                staged.Add((temporary, current));
                await stream.WriteAsync(payloads[(target.Component.Value, target.Document.Value)].Memory, token);
                await stream.FlushAsync(token);
                stream.Flush(flushToDisk: true);
            }
            foreach (var (temporary, target) in staged)
            {
                current = target;
                await CheckDestination(root, target, token);
                DeveloperPaths.Validate(temporary, directory: false);
                PrivateLocalFile.RequirePrivate(temporary);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, target, overwrite: true);
                replaced++;
                status.WriteLine($"Applied generation {reply.Generation}: {DeveloperPaths.RepositoryPath(root, target)}");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            throw new DeveloperFileException(DeveloperPaths.RepositoryPath(root, current), replaced);
        }
        finally
        {
            foreach (var (temporary, _) in staged.Skip(replaced))
                try
                {
                    DeveloperPaths.Validate(temporary, directory: false);
                    File.Delete(temporary);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    status.WriteLine($"Private temporary file cleanup incomplete: {DeveloperPaths.RepositoryPath(root, temporary)}");
                }
        }

    }

    private async Task CheckDestination(string root, string target, CancellationToken token)
    {
        DeveloperPaths.Validate(target, directory: false, allowMissingFile: true);
        if (!DeveloperPaths.Comparer.Equals(root, await git.RootAsync(Path.GetDirectoryName(target)!, token)))
            throw new InvalidDataException("Developer destinations must be inside the current Git worktree.");
        await git.RequireIgnoredUntrackedAsync(root, DeveloperPaths.RepositoryPath(root, target), token);
    }

    private static Dictionary<(string Component, string Document), ByteString> ValidateReply(PullDeveloperConfigurationReply reply,
        IReadOnlyList<DeveloperDestination> documents)
    {
        if (!Guid.TryParseExact(reply.DeploymentId, "D", out var deployment) || deployment == Guid.Empty ||
            reply.Generation <= 0 || reply.Documents.Count != documents.Count) throw InvalidReply();
        var expected = documents.Select(x => (x.Component.Value, x.Document.Value)).ToHashSet();
        var revisions = new HashSet<Guid>();
        var payloads = new Dictionary<(string Component, string Document), ByteString>();
        foreach (var entry in reply.Documents)
        {
            if (entry.Selection is null || !expected.Remove((entry.Selection.Component, entry.Selection.Document)) ||
                !Guid.TryParseExact(entry.RevisionId, "D", out var revision) || revision == Guid.Empty || !revisions.Add(revision) ||
                entry.Json.IsEmpty) throw InvalidReply();
            try
            {
                using var json = JsonDocument.Parse(entry.Json.Memory);
                if (json.RootElement.ValueKind != JsonValueKind.Object) throw InvalidReply();
            }
            catch (JsonException) { throw InvalidReply(); }
            payloads.Add((entry.Selection.Component, entry.Selection.Document), entry.Json);
        }
        return payloads;
    }

    private static InvalidDataException InvalidReply() => new("Developer delivery response was invalid. No local files were replaced.");
}

internal sealed class DeveloperFileException(string path, int replaced)
    : IOException($"Could not replace '{path}'. Files already replaced: {replaced}.");
