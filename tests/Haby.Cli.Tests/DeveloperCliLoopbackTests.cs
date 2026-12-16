extern alias HabyDev;

using HabyDev::Haby.Developer;
using Haby.Tests;
using Xunit;
using static Haby.Cli.Tests.DeveloperPullTests;

namespace Haby.Cli.Tests;

public sealed class DeveloperCliLoopbackTests
{
    [Fact]
    public async Task Developer_tool_refuses_unignored_worktree_destination_before_reading_personal_credentials()
    {
        using var repo = await Repository.CreateAsync();
        await File.WriteAllTextAsync(repo.PathFor("worker/existing.json"), "keep local data");
        var executable = "dotnet";
        string[] prefix = [typeof(DeveloperContext).Assembly.Location];
        if (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1")
        {
            var source = TestPaths.SourceRoot;
            var project = Path.Combine(source, "src", "Haby.Developer", "Haby.Developer.csproj");
            var packages = Directory.CreateDirectory(repo.PathFor("packages")).FullName;
            var install = Directory.CreateDirectory(repo.PathFor("installed")).FullName;
            var version = "0.0.0-q" + Guid.NewGuid().ToString("N")[..8];
            var rid = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
            string[] toolchain = [];
            if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("HABY_AOT_C_COMPILER") is { } compiler)
                toolchain = ["-p:CppCompilerAndLinker=" + compiler, "-p:LinkerFlavor=bfd"];
            string[] pack = ["pack", project, "-c", "Release", "-o", packages, "-p:PackageVersion=" + version,
                "-p:TreatWarningsAsErrors=true", "-p:NuGetLockFilePath=obj/habydev-qualification-packages.lock.json"];
            var pointer = await ProcessAsync("dotnet", source, pack);
            Assert.True(pointer.ExitCode == 0, "Developer pointer package build failed." + Environment.NewLine + pointer.Stdout + pointer.Stderr);
            var native = await ProcessAsync("dotnet", source, [.. pack, "-r", rid, .. toolchain]);
            Assert.True(native.ExitCode == 0, "Developer Native AOT package build failed." + Environment.NewLine + native.Stdout + native.Stderr);
            Assert.True(File.Exists(Path.Combine(packages, $"Haby.Developer.{rid}.{version}.nupkg")));
            var config = repo.PathFor("qualification-nuget.config");
            await File.WriteAllTextAsync(config, """
                <configuration><packageSources><clear /><add key="qualification" value="./packages" /></packageSources></configuration>
                """);
            var installed = await ProcessAsync("dotnet", repo.Root, "tool", "install", "Haby.Developer", "--tool-path", install,
                "--version", version, "--configfile", config);
            Assert.True(installed.ExitCode == 0, "Developer Native AOT tool install failed." + Environment.NewLine + installed.Stdout + installed.Stderr);
            if (OperatingSystem.IsWindows())
            {
                var shim = Path.Combine(install, "habydev.cmd");
                Assert.True(File.Exists(shim), "The installed Native AOT tool must provide a Windows command shim.");
                executable = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                prefix = ["/d", "/c", Path.GetRelativePath(repo.Root, shim)];
            }
            else
            {
                executable = Path.Combine(install, "habydev");
                prefix = [];
            }
        }

        var result = await ProcessAsync(executable, repo.Root,
            [.. prefix, "pull", "events", "--component", "worker", "--document", "settings", "--output", "worker/existing.json",
                "--context", "isolated-" + Guid.NewGuid().ToString("N")]);
        Assert.True(result.ExitCode == 2, $"Tool exited with {result.ExitCode}: {result.Stderr}");
        Assert.Contains("worker/existing.json", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("untracked and ignored", result.Stderr, StringComparison.Ordinal);
        Assert.Equal("", result.Stdout);
        Assert.Equal("keep local data", await File.ReadAllTextAsync(repo.PathFor("worker/existing.json")));
    }
}
