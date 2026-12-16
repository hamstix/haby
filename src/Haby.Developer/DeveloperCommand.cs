using System.CommandLine;
using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Cli;
using Haby.Configuration.Contracts;
using YamlDotNet.Core;

namespace Haby.Developer;

internal sealed class DeveloperCommand(string home, string directory, TextWriter output, TextWriter error, ISecretTerminal terminal)
{
    internal async Task<int> RunAsync(string[] arguments, CancellationToken token)
    {
        var root = new RootCommand("Pull Applied configuration into Git-ignored development files. Pull overwrites local edits.");
        var context = new Option<string?>("--context") { Recursive = true };
        root.Options.Add(context);
        var login = new Command("login", "Store a developer credential from protected input.");
        var stdin = new Option<bool>("--stdin") { Description = "Read the credential from standard input." };
        login.Options.Add(stdin);
        login.SetAction((parsed, ct) => RunCommand(() => LoginAsync(parsed.GetValue(context), parsed.GetValue(stdin), ct)));
        var logout = new Command("logout", "Remove the local developer credential.");
        logout.SetAction((parsed, ct) => RunCommand(() => LogoutAsync(parsed.GetValue(context), ct)));
        var pull = new Command("pull", "Replace selected development files with one Applied generation.");
        var application = new Argument<string?>("application") { Arity = ArgumentArity.ZeroOrOne };
        var component = new Option<string?>("--component");
        var document = new Option<string?>("--document");
        var target = new Option<string?>("--output");
        var all = new Option<bool>("--all");
        pull.Arguments.Add(application);
        pull.Options.Add(component);
        pull.Options.Add(document);
        pull.Options.Add(target);
        pull.Options.Add(all);
        pull.SetAction((parsed, ct) => RunCommand(() => new DeveloperPull(new()).ExecuteAsync(directory, parsed.GetValue(component),
            parsed.GetValue(all), parsed.GetValue(application), parsed.GetValue(document), parsed.GetValue(target),
            (request, requestToken) => RetrieveAsync(parsed.GetValue(context), request, requestToken), output, ct)));
        root.Subcommands.Add(login);
        root.Subcommands.Add(logout);
        root.Subcommands.Add(pull);
        var result = root.Parse(arguments);
        if (result.Errors.Count != 0)
        {
            error.WriteLine("Invalid habydev arguments. Use --help.");
            return 2;
        }
        return await result.InvokeAsync(cancellationToken: token);
    }

    private async Task<PullDeveloperConfigurationReply> RetrieveAsync(string? selected, PullDeveloperConfigurationRequest request, CancellationToken token)
    {
        var context = await DeveloperContext.SelectAsync(home, selected, token);
        request.Environment = context.Environment.Value;
        await new DeveloperGit().RequireOutsideWorktreeAsync(Path.GetDirectoryName(context.TokenFile)!, token);
        var credential = await context.ReadCredentialAsync(token);
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        using var channel = GrpcChannel.ForAddress(context.Endpoint, new GrpcChannelOptions
        { HttpHandler = handler, MaxReceiveMessageSize = 8 * 1024 * 1024 });
        var client = new DeveloperConfigurationDelivery.DeveloperConfigurationDeliveryClient(channel);
        var headers = new Metadata { { "authorization", "Bearer " + credential } };
        using var call = client.PullDeveloperAsync(request, headers, DateTime.UtcNow.AddSeconds(35), token);
        return await call.ResponseAsync;
    }

    private async Task LoginAsync(string? selected, bool stdin, CancellationToken token)
    {
        var context = await DeveloperContext.SelectAsync(home, selected, token);
        var parent = Path.GetDirectoryName(context.TokenFile)!;
        var existing = new DirectoryInfo(parent);
        while (!existing.Exists) existing = existing.Parent ?? throw new InvalidDataException("Invalid credential directory.");
        DeveloperPaths.Validate(existing.FullName, directory: true);
        var git = new DeveloperGit();
        await git.RequireOutsideWorktreeAsync(existing.FullName, token);
        var bytes = await SecretInput.ReadAsync(terminal, stdin, error, token);
        string? temporary = null;
        try
        {
            // Validate before creating directories or replacing an existing credential.
            _ = DeveloperContext.Credential(bytes);
            Directory.CreateDirectory(parent);
            DeveloperPaths.Validate(context.TokenFile, directory: false, allowMissingFile: true);
            if (File.Exists(context.TokenFile)) _ = await context.ReadCredentialAsync(token);
            var candidate = Path.Combine(parent, ".habydev-token-" + Guid.NewGuid().ToString("N"));
            await using (var stream = PrivateLocalFile.Create(candidate))
            {
                temporary = candidate;
                await stream.WriteAsync(bytes, token);
                await stream.FlushAsync(token);
                stream.Flush(flushToDisk: true);
            }
            await git.RequireOutsideWorktreeAsync(parent, token);
            DeveloperPaths.Validate(context.TokenFile, directory: false, allowMissingFile: true);
            if (File.Exists(context.TokenFile)) _ = await context.ReadCredentialAsync(token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, context.TokenFile, overwrite: true);
            temporary = null;
            output.WriteLine($"Developer credential stored for context '{context.Name}'.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (temporary is not null && File.Exists(temporary))
                try
                {
                    DeveloperPaths.Validate(temporary, directory: false);
                    File.Delete(temporary);
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
                { error.WriteLine("A private temporary credential file could not be removed."); }
        }
    }

    private async Task LogoutAsync(string? selected, CancellationToken token)
    {
        var context = await DeveloperContext.SelectAsync(home, selected, token);
        var parent = Path.GetDirectoryName(context.TokenFile)!;
        if (Directory.Exists(parent))
        {
            await new DeveloperGit().RequireOutsideWorktreeAsync(parent, token);
            DeveloperPaths.Validate(context.TokenFile, directory: false, allowMissingFile: true);
            if (File.Exists(context.TokenFile))
            {
                _ = await context.ReadCredentialAsync(token);
                token.ThrowIfCancellationRequested();
                File.Delete(context.TokenFile);
            }
        }
        output.WriteLine($"Local developer credential removed for context '{context.Name}'.");
    }

    private async Task<int> RunCommand(Func<Task> action)
    {
        try { await action(); return 0; }
        catch (DeveloperFileException failure) { error.WriteLine(failure.Message); return 1; }
        catch (RpcException failure)
        {
            error.WriteLine(failure.StatusCode switch
            {
                StatusCode.Unauthenticated or StatusCode.PermissionDenied => "Developer configuration access denied.",
                StatusCode.FailedPrecondition or StatusCode.NotFound => "Requested Applied configuration is unavailable.",
                StatusCode.ResourceExhausted => "Developer configuration delivery limit exceeded.",
                _ => "Developer configuration retrieval failed."
            });
            return 1;
        }
        catch (InvalidDataException failure) { error.WriteLine(failure.Message); return 2; }
        catch (OperationCanceledException) { error.WriteLine("Developer command canceled."); return 1; }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or KeyNotFoundException or DecoderFallbackException or YamlException or System.Text.Json.JsonException or
            System.ComponentModel.Win32Exception or NotSupportedException)
        {
            error.WriteLine("Developer command failed to read its configuration or access a local path.");
            return 2;
        }
    }
}
