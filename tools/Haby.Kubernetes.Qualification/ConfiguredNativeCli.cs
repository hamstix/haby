using System.Diagnostics;
using System.Text.Json;
using Haby.PostgreSql.IntegrationTests;

internal static class ConfiguredNativeCli
{
    internal enum CorrectiveInvocation { Execute, Submit, LegacySubmit }

    private enum ProcessFailureKind { ExitCode, StandardError, ProtectedOutput }
    private sealed class ProcessFailure(ProcessFailureKind kind, string? submitExit = null)
        : InvalidOperationException("Configured CLI result invalid; output withheld.")
    {
        internal ProcessFailureKind Kind => kind;
        internal string? SubmitExit => submitExit;
    }

    internal static async Task<JsonDocument> RunCorrective(CorrectiveInvocation invocation,
        Func<Task<JsonDocument>> run, Func<Task<ConfiguredCorrectiveSubmitProof.Result>>? inspectFailure = null)
    {
        try { return await run(); }
        catch (Exception error)
        {
            var category = error switch
            {
                ProcessFailure failure => failure.Kind.ToString(),
                ConfiguredCliProcess.Incomplete { Reason: "Output" } => "Output",
                ConfiguredCliProcess.Incomplete { Reason: "Termination" } => "Termination",
                System.ComponentModel.Win32Exception => "OperatingSystem",
                OperationCanceledException => "Canceled",
                JsonException => "InvalidJson",
                _ => "Unknown"
            };
            var command = invocation == CorrectiveInvocation.LegacySubmit ? CorrectiveInvocation.Submit : invocation;
            var suffix = invocation == CorrectiveInvocation.LegacySubmit && error is ProcessFailure { SubmitExit: { } exit }
                ? " " + exit : "";
            ReportFailure($"Q243 configured corrective-cli {command} {category}{suffix}");
            if (invocation == CorrectiveInvocation.LegacySubmit && inspectFailure is not null)
            {
                try { ReportFailure((await inspectFailure()).Record); }
                catch (Exception) { ReportFailure("Q243 configured corrective-submit-proof Unavailable Unknown Unknown"); }
            }
            throw;
        }
    }

    private static void ReportFailure(string record)
    {
        try { Console.WriteLine(record); }
        catch (Exception) { } // Diagnostic output cannot replace the original result.
    }

    internal static async Task<JsonDocument> RunJson(ConfiguredLifecycle lifetime, string privateDirectory, string binary,
        string endpoint, string[] arguments, string expectedOutcome, string credential, string environment, bool diagnoseSubmit = false)
    {
        var output = await Run(lifetime, privateDirectory, binary, endpoint, arguments, environment: environment, credential: credential,
            diagnoseSubmit: diagnoseSubmit);
        var json = JsonDocument.Parse(output);
        try
        {
            var command = string.Join(" ", arguments.Take(arguments[0] == "deployment" ? 3 : 2));
            if (json.RootElement.GetProperty("formatVersion"u8).GetInt32() != 1 ||
                json.RootElement.GetProperty("command"u8).GetString() != command ||
                json.RootElement.GetProperty("outcome"u8).GetString() != expectedOutcome)
                throw new InvalidOperationException("Configured CLI outcome differs.");
            return json;
        }
        catch
        {
            json.Dispose();
            throw;
        }
    }

    internal static async Task<string> Run(ConfiguredLifecycle lifetime, string privateDirectory, string binary, string endpoint, string[] args,
        int expectedExit = 0, string format = "json", string environment = "pilot", string? credential = null, bool diagnoseSubmit = false)
    {
        using var phase = lifetime.Start(ConfiguredLifecycle.Kind.NativeCli);
        // The launcher's existing owned private directory is removed even when
        // the child is hard-killed before owned configuration cleanup can run.
        var config = Path.Combine(privateDirectory, "configured-cli-" + Guid.NewGuid().ToString("N") + ".yaml");
        return await ConfiguredCliProcess.WithOwnedConfigurationAsync(async () =>
        {
            try
            {
                await OperatorHostIntegrationTests.WriteNativeCommitConfiguration(config, endpoint, environment, credential);
                phase.Token.ThrowIfCancellationRequested();
                var start = new ProcessStartInfo(binary) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var argument in args.Concat(new[] { "--config", config, "-o", format })) start.ArgumentList.Add(argument);
                start.Environment["HABY_OPERATOR_SKIP_TLS_VALIDATION"] = "true";
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Configured CLI launch failed.");
                var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
                var result = await ConfiguredCliProcess.CollectAsync(process.WaitForExitAsync(), output, error,
                    () => { if (!process.HasExited) process.Kill(entireProcessTree: true); }, phase.Token, lifetime.Clock);
                RequireProcessResult(process.ExitCode, expectedExit, result.Output, result.Error,
                    diagnoseSubmit && args is ["deployment", "generation", "submit", ..]);
                return result.Output;
            }
            catch (ConfiguredCliProcess.Incomplete error)
            {
                phase.NoteIncomplete(error.Reason);
                Console.WriteLine("Q243 configured cli-tail " + error.Reason);
                throw;
            }
        }, () => { if (File.Exists(config)) File.Delete(config); }, phase.Complete);
    }

    internal static void RequireProcessResult(int exit, int expectedExit, string output, string error, bool submit = false)
    {
        if (exit != expectedExit)
        {
            var detail = submit ? ClassifySubmitExit(exit, output, error) : null;
            throw new ProcessFailure(ProcessFailureKind.ExitCode, detail);
        }
        if (error.Length != 0) throw new ProcessFailure(ProcessFailureKind.StandardError);
        if (ContainsProtectedOutput(output)) throw new ProcessFailure(ProcessFailureKind.ProtectedOutput);
    }

    private static string ClassifySubmitExit(int exit, string output, string error) =>
        ContainsProtectedOutput(output) || ContainsProtectedOutput(error)
            ? "OtherEnvelope Unavailable None"
            : StagedAcquisitionCases.ClassifyCorrectiveSubmitExit(exit, output, error) + " " + ClassifySubmitProcess(exit, error);

    private static string ClassifySubmitProcess(int exit, string error)
    {
        var family = exit switch { 1 => "Rejected", 2 => "Usage", 3 => "Transport", _ => "OtherExit" };
        if (error.Length == 0) return family + " NoStderr";
        if (error.Length > 4096) return family + " OtherStderr";
        var firstLine = error.Split(['\r', '\n'], 5, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var reason = firstLine switch
        {
            "Operation canceled." => "Canceled",
            "Invalid CLI configuration." => "Configuration",
            "Invalid command syntax." => "Syntax",
            "Operation failed; check local file, TLS trust and server availability." => "GenericOperation",
            _ => "OtherStderr"
        };
        foreach (var status in Enum.GetValues<Grpc.Core.StatusCode>())
            if (firstLine == $"RPC failed: {status}") return family + " Rpc" + status;
        return family + " " + reason;
    }

    private static bool ContainsProtectedOutput(string output) =>
        output.Contains("commit-secret-sentinel", StringComparison.Ordinal) ||
        output.Contains("never-connect", StringComparison.Ordinal);
}
