using System.Diagnostics;

namespace Haby.Developer;

internal sealed class DeveloperGit
{
    private readonly string executable = FindGit();

    internal async Task<string> RootAsync(string workingDirectory, CancellationToken token)
    {
        var result = await RunAsync(workingDirectory, token, "rev-parse", "--show-toplevel");
        var root = result.Output.TrimEnd('\r', '\n');
        if (result.ExitCode != 0 || !Path.IsPathFullyQualified(root) || root.Any(char.IsControl))
            throw new InvalidDataException("A verified Git worktree is required.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    internal async Task RequireIgnoredUntrackedAsync(string root, string path, CancellationToken token)
    {
        // An indexed file can be missing locally and still have a case alias on Windows.
        var indexPath = (OperatingSystem.IsWindows() ? ":(literal,icase)" : ":(literal)") + path;
        var tracked = await RunAsync(root, token, "ls-files", "-z", "--", indexPath);
        var ignored = await RunAsync(root, token, "check-ignore", "--no-index", "-q", "--", path);
        if (tracked.ExitCode != 0 || tracked.Output.Length != 0 || ignored.ExitCode != 0)
            throw new InvalidDataException($"Destination '{path}' must be untracked and ignored. Add an exact ignore rule for /{path}.");
    }

    internal async Task RequireTrackedMapAsync(string root, CancellationToken token)
    {
        var tracked = await RunAsync(root, token, "--literal-pathspecs", "ls-files", "-z", "--", ".haby/development.json");
        if (tracked.ExitCode != 0 || tracked.Output != ".haby/development.json\0")
            throw new InvalidDataException("A Git-tracked .haby/development.json is required for mapped pull.");
    }

    internal async Task RequireOutsideWorktreeAsync(string directory, CancellationToken token)
    {
        for (var parent = new DirectoryInfo(directory); parent is not null; parent = parent.Parent)
            if (File.Exists(Path.Combine(parent.FullName, ".git")) || Directory.Exists(Path.Combine(parent.FullName, ".git")))
                throw new InvalidDataException("Developer credentials must be stored outside Git worktrees.");
        var result = await RunAsync(directory, token, "rev-parse", "--is-inside-work-tree", "--is-inside-git-dir");
        if (result.ExitCode != 128) throw new InvalidDataException("Developer credentials must be stored outside Git worktrees.");
    }

    private async Task<(int ExitCode, string Output)> RunAsync(string directory, CancellationToken token, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(name);
        using var process = Process.Start(info) ?? throw new InvalidDataException("Git could not be started.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            var text = await output;
            _ = await errors;
            return (process.ExitCode, text);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            token.ThrowIfCancellationRequested();
            throw new InvalidDataException("Git did not respond within the deadline.");
        }
    }

    private static string FindGit()
    {
        var name = OperatingSystem.IsWindows() ? "git.exe" : "git";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate)) return candidate;
        }
        throw new InvalidDataException("Git is required.");
    }
}
