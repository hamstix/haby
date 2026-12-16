extern alias HabyDev;

using System.Diagnostics;
using Google.Protobuf;
using Haby.Configuration.Contracts;
using HabyDev::Haby.Developer;
using Xunit;

namespace Haby.Cli.Tests;

public sealed class DeveloperPullTests
{
    [Fact]
    public async Task Root_nested_explicit_and_multi_document_selection_write_only_ignored_files()
    {
        using var repo = await Repository.CreateAsync();
        using var status = new StringWriter();
        var pull = new DeveloperPull(new());
        await File.WriteAllTextAsync(repo.PathFor("worker/appsettings.Development.json"), "old local edit");
        await pull.ExecuteAsync(repo.Root, null, false, null, null, null, (request, _) =>
        {
            Assert.Equal("events", request.Application);
            Assert.Equal(new[] { "main/settings", "worker/settings", "tools/settings", "tools/logging" },
                request.Documents.Select(d => d.Component + "/" + d.Document));
            return Task.FromResult(Reply(request));
        }, status, default);
        Assert.Equal("{\"private\":\"worker-settings\"}", await File.ReadAllTextAsync(repo.PathFor("worker/appsettings.Development.json")));
        Assert.Equal("{\"private\":\"tools-logging\"}", await File.ReadAllTextAsync(repo.PathFor("tools/logging.local.json")));
        HabyDev::Haby.Cli.PrivateLocalFile.RequirePrivate(repo.PathFor("worker/appsettings.Development.json"));
        Assert.DoesNotContain("tools-logging", status.ToString(), StringComparison.Ordinal);
        Directory.CreateDirectory(repo.PathFor("worker/child"));
        await pull.ExecuteAsync(repo.PathFor("worker/child"), null, false, null, null, null, (request, _) =>
        {
            Assert.Equal("worker", Assert.Single(request.Documents).Component);
            return Task.FromResult(Reply(request));
        }, status, default);
        await pull.ExecuteAsync(repo.PathFor("main"), "worker", false, "other-application", "settings", "tools/explicit.local.json", (request, _) =>
        {
            Assert.Equal("other-application", request.Application);
            Assert.Equal("worker", Assert.Single(request.Documents).Component);
            return Task.FromResult(Reply(request));
        }, status, default);
        Assert.True(File.Exists(repo.PathFor("tools/explicit.local.json")));
        Assert.Empty(Directory.GetFiles(repo.Root, ".habydev-*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Tracked_unignored_escape_and_ambiguous_destinations_refuse_before_retrieval()
    {
        using var repo = await Repository.CreateAsync();
        using var status = new StringWriter();
        var pull = new DeveloperPull(new());
        var calls = 0;
        Task<PullDeveloperConfigurationReply> Retrieve(PullDeveloperConfigurationRequest request, CancellationToken _)
        {
            calls++;
            return Task.FromResult(Reply(request));
        }
        await File.WriteAllTextAsync(repo.PathFor("worker/appsettings.Development.json"), "tracked bytes");
        await ProcessAsync("git", repo.Root, "add", "-f", "--", "worker/appsettings.Development.json");
        var tracked = await Assert.ThrowsAsync<InvalidDataException>(() =>
            pull.ExecuteAsync(repo.Root, null, false, null, null, null, Retrieve, status, default));
        Assert.Contains("worker/appsettings.Development.json", tracked.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            pull.ExecuteAsync(repo.Root, "main", false, "events", "settings", "main/not-ignored.json", Retrieve, status, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            pull.ExecuteAsync(repo.Root, "main", false, "events", "settings", "../escaped.local.json", Retrieve, status, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            pull.ExecuteAsync(repo.Root, "main", false, "events", "settings", ".git/config", Retrieve, status, default));
        if (OperatingSystem.IsWindows())
        {
            const string indexed = "tools/ExactTracked.local.json";
            const string alias = "tools/exacttracked.local.json";
            await File.WriteAllTextAsync(repo.PathFor(indexed), "tracked");
            Assert.Equal(0, (await ProcessAsync("git", repo.Root, "add", "-f", "--", indexed)).ExitCode);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                pull.ExecuteAsync(repo.Root, "main", false, "events", "settings", alias, Retrieve, status, default));
            Assert.Equal("tracked", await File.ReadAllTextAsync(repo.PathFor(indexed)));
            File.Delete(repo.PathFor(indexed));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                pull.ExecuteAsync(repo.Root, "main", false, "events", "settings", alias, Retrieve, status, default));
            Assert.False(File.Exists(repo.PathFor(alias)));
        }
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateSymbolicLink(repo.PathFor("alias"), repo.PathFor("tools"));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                pull.ExecuteAsync(repo.Root, "main", false, "events", "settings", "alias/settings.local.json", Retrieve, status, default));
            Directory.Delete(repo.PathFor("alias"));
        }
        await File.WriteAllTextAsync(repo.PathFor(".haby/development.json"), """
            {"application":"events","components":{"a":{"directory":"main"},"b":{"directory":"main"}}}
            """);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            pull.ExecuteAsync(repo.Root, null, false, null, null, null, Retrieve, status, default));
        Assert.Equal(0, calls);
        Assert.Equal("tracked bytes", await File.ReadAllTextAsync(repo.PathFor("worker/appsettings.Development.json")));
    }

    [Fact]
    public async Task Personal_context_selection_resolves_relative_credentials_and_rejects_inline_tokens()
    {
        using var repo = await Repository.CreateAsync();
        var home = Directory.CreateDirectory(repo.PathFor("home")).FullName;
        var personal = Directory.CreateDirectory(Path.Combine(home, ".haby")).FullName;
        var config = Path.Combine(personal, "dev.yaml");
        const string input = """
            formatVersion: 1
            currentContext: sandbox
            instances:
              development:
                endpoint: https://dev.example.invalid
                tokenFile: tokens/developer
              shared:
                endpoint: https://shared.example.invalid
                tokenFile: tokens/other
            contexts:
              sandbox:
                instance: development
                environmentId: development
              another:
                instance: shared
                environmentId: shared
            """;
        await File.WriteAllTextAsync(config, input);
        var local = await DeveloperContext.SelectAsync(home, null, default);
        Assert.Equal("sandbox", local.Name);
        Assert.Equal("development", local.Environment.Value);
        Assert.Equal(Path.Combine(personal, "tokens", "developer"), local.TokenFile);
        var other = await DeveloperContext.SelectAsync(home, "another", default);
        Assert.Equal("shared", other.Environment.Value);
        Assert.Equal("shared.example.invalid", other.Endpoint.Host);
        await File.WriteAllTextAsync(config, input.Replace("tokenFile: tokens/developer", "token: private-sentinel", StringComparison.Ordinal));
        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => DeveloperContext.SelectAsync(home, null, default));
        Assert.DoesNotContain("private-sentinel", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_retrieval_invalid_json_and_new_tracking_preserve_previous_files()
    {
        using var repo = await Repository.CreateAsync();
        using var status = new StringWriter();
        var pull = new DeveloperPull(new());
        var untouched = repo.PathFor("main/appsettings.Development.json");
        await File.WriteAllTextAsync(untouched, "keep my edits");
        await Assert.ThrowsAsync<IOException>(() => pull.ExecuteAsync(repo.Root, null, false, null, null, null,
            (_, _) => throw new IOException("private retrieval sentinel"), status, default));
        Assert.Equal("keep my edits", await File.ReadAllTextAsync(untouched));
        await Assert.ThrowsAsync<InvalidDataException>(() => pull.ExecuteAsync(repo.Root, null, false, null, null, null, (request, _) =>
        {
            var reply = Reply(request);
            reply.Documents[^1].Json = ByteString.CopyFromUtf8("private invalid json");
            return Task.FromResult(reply);
        }, status, default));
        Assert.Equal("keep my edits", await File.ReadAllTextAsync(untouched));
        await Assert.ThrowsAsync<DeveloperFileException>(() => pull.ExecuteAsync(repo.Root, null, false, null, null, null, async (request, _) =>
        {
            await ProcessAsync("git", repo.Root, "add", "-f", "--", "main/appsettings.Development.json");
            return Reply(request);
        }, status, default));
        Assert.Equal("keep my edits", await File.ReadAllTextAsync(untouched));
        Assert.Empty(Directory.GetFiles(repo.Root, ".habydev-*.tmp", SearchOption.AllDirectories));
        Assert.DoesNotContain("private", status.ToString(), StringComparison.Ordinal);
    }

    internal static PullDeveloperConfigurationReply Reply(PullDeveloperConfigurationRequest request)
    {
        var reply = new PullDeveloperConfigurationReply { DeploymentId = Guid.NewGuid().ToString("D"), Generation = 7 };
        reply.Documents.AddRange(request.Documents.Select(s => new DeveloperConfigurationDocument
        {
            Selection = s.Clone(),
            RevisionId = Guid.NewGuid().ToString("D"),
            Json = ByteString.CopyFromUtf8($$"""{"private":"{{s.Component}}-{{s.Document}}"}""")
        }));
        return reply;
    }

    internal static async Task<(int ExitCode, string Stdout, string Stderr)> ProcessAsync(string file, string directory, params string[] arguments)
    {
        var info = new ProcessStartInfo(file) { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await stdout, await stderr);
    }

    internal sealed class Repository : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("habydev-").FullName;
        internal string PathFor(string relative) => Path.Combine(Root, relative);

        internal static async Task<Repository> CreateAsync()
        {
            var repo = new Repository();
            try
            {
                Assert.Equal(0, (await ProcessAsync("git", repo.Root, "init", "-q")).ExitCode);
                foreach (var directory in new[] { ".haby", "main", "worker", "tools" }) Directory.CreateDirectory(repo.PathFor(directory));
                await File.WriteAllTextAsync(repo.PathFor(".gitignore"), "appsettings.Development.json\n*.local.json\n");
                await File.WriteAllTextAsync(repo.PathFor(".haby/development.json"), """
                    {"application":"events","components":{"main":{"directory":"main"},"worker":{"directory":"worker"},
                    "tools":{"directory":"tools","documents":{"settings":"config.local.json","logging":"logging.local.json"}}}}
                    """);
                Assert.Equal(0, (await ProcessAsync("git", repo.Root, "add", "--", ".haby/development.json", ".gitignore")).ExitCode);
                return repo;
            }
            catch { repo.Dispose(); throw; }
        }

        public void Dispose()
        {
            if (OperatingSystem.IsWindows())
            {
                var objects = PathFor(".git/objects");
                if (Directory.Exists(objects))
                    foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
                        File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            }
            Directory.Delete(Root, recursive: true);
        }
    }
}
