using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Haby.TestDiagnostics;

// Linked only into the verification executable and its tests. Never serializes an Exception.
internal enum CompositionDiagnosticStage { Inactive, InitialProtectedImportBaselineCheckPlan, AdditiveCheckPlan, DiagnosticSentinel, InitialMixedMaterialization, PreviousSourceSuccessorSubmit, PreviousSourceSuccessorWait, StagedSubmit, StagedRepeatWait, PreviousSourceRepeatWait }
internal sealed record CompositionDiagnosticIdentity(string Source, string SampleSha256, string PersistenceSha256,
    string ApplicationSha256, string TestSource, string TestSha256);
internal sealed record CompositionExceptionRecord(CompositionDiagnosticIdentity Identity, CompositionDiagnosticStage Stage, string Type, string[] Frames);

internal sealed class CompositionExceptionDiagnostics(CompositionDiagnosticIdentity identity,
    Func<CompositionDiagnosticStage> stage, Action<string> write, Action<string>? writePublication = null, Action<string>? writeWait = null, Action<string>? writeStagedRepeatWait = null, Action<string>? writePreviousRepeatWait = null) : ILoggerProvider
{
    internal const int MaxRecords = 16;
    internal const int MaxFrames = 24;
    internal const int MaxName = 256;
    private readonly object _gate = new();
    internal const int PublicationMaximumBytes = 320;
    internal const string PublicationCategory = "Haby.Persistence.PostgreSql.PostgreSqlWorkloadSubmission";
    private int _records;
    private int _publicationRecords;
    internal const int WaitMaximumBytes = 96;
    internal const string WaitCategory = "Haby.Persistence.PostgreSql.PostgreSqlOperatorRolloutObservation";
    internal const int PreviousRepeatMaximumBytes = WaitMaximumBytes + 33;
    private static readonly AsyncLocal<string?> PreviousRepeatRequest = new();
    private int _waitRecords;
    private int _stagedRepeatRecords;
    private readonly CompositionDiagnosticIdentity _identity = new(Hex(identity.Source, 40), Hex(identity.SampleSha256, 64),
        Hex(identity.PersistenceSha256, 64), Hex(identity.ApplicationSha256, 64), Hex(identity.TestSource, 40), Hex(identity.TestSha256, 64));

    internal static CompositionExceptionDiagnostics? FromEnvironment()
    {
        var stagePath = Environment.GetEnvironmentVariable("HABY_TEST_COMPOSITION_STAGE");
        var outputPath = Environment.GetEnvironmentVariable("HABY_TEST_COMPOSITION_RECORDS");
        var identityPath = Environment.GetEnvironmentVariable("HABY_TEST_COMPOSITION_IDENTITY");
        return stagePath is null || outputPath is null || identityPath is null ? null : FromFiles(stagePath, outputPath, identityPath);
    }
    internal static CompositionExceptionDiagnostics? FromFiles(string stagePath, string outputPath, string identityPath)
    {
        try
        {
            if (new FileInfo(identityPath).Length > 4096) return null;
            var value = JsonSerializer.Deserialize(File.ReadAllText(identityPath), CompositionDiagnosticJson.Default.CompositionDiagnosticIdentity);
            return value is null ? null : new(value, () => new FileInfo(stagePath).Length <= 64 && Enum.TryParse<CompositionDiagnosticStage>(File.ReadAllText(stagePath), out var current) ? current : CompositionDiagnosticStage.Inactive,
                line => File.AppendAllText(outputPath, line + Environment.NewLine),
                line => File.AppendAllText(outputPath + ".publication", line + "\n"),
                line => File.AppendAllText(outputPath + ".wait", line + "\n"),
                line => File.AppendAllText(outputPath + ".staged-repeat-wait", line + "\n"),
                line => File.WriteAllText(outputPath + ".previous-repeat-wait", line + "\n"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal void Record(Exception exception)
    {
        lock (_gate)
        {
            try
            {
                var current = stage();
                if (current is not (CompositionDiagnosticStage.InitialProtectedImportBaselineCheckPlan or CompositionDiagnosticStage.AdditiveCheckPlan or CompositionDiagnosticStage.DiagnosticSentinel or CompositionDiagnosticStage.InitialMixedMaterialization)) return;
                for (var error = exception; error is not null && _records < MaxRecords; error = error.InnerException)
                {
                    // Stack metadata only: no file names, arguments, messages, state or Exception.ToString().
                    var frames = (new StackTrace(error, false).GetFrames() ?? []).Take(MaxFrames).Select(frame =>
                    {
                        var method = frame.GetMethod();
                        return Name(method?.DeclaringType?.FullName + "." + method?.Name);
                    }).ToArray();
                    var record = new CompositionExceptionRecord(_identity, current, Name(error.GetType().FullName), frames);
                    write(JsonSerializer.Serialize(record, CompositionDiagnosticJson.Default.CompositionExceptionRecord));
                    _records++;
                }
            }
            // Diagnostic I/O cannot replace the handler's primary failure or its cleanup.
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
    internal static bool IsPublicationTiming(string line)
    {
        if (line.Length > PublicationMaximumBytes) return false;
        var parts = line.Split(' ');
        if (parts.Length is not (31 or 34 or 37 or 39) || parts[0] is not ("Boundary" or "Preflight" or "Recipients" or "Origin" or "RequestLock" or "OwnerLock" or "Write" or "Commit") ||
            parts[13] is not ("CommitUnknown" or "NoAmbiguousCommit")) return false;
        for (var index = 1; index <= 12; index++)
        {
            var maximum = index switch { 11 => 65535, 12 => 3, _ => 360000 };
            if (parts[index].Length is 0 or > 6 ||
                !int.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value > maximum)
                return false;
        }
        Span<int> prefix = stackalloc int[7];
        for (var index = 0; index < prefix.Length; index++)
        {
            var field = parts[14 + index];
            if (field.Length is 0 or > 6 ||
                !int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out prefix[index]) || prefix[index] > 360000)
                return false;
        }
        if (prefix[5] > prefix[3] || prefix[6] > prefix[4] ||
            parts[21] is not ("NotEntered" or "Entered" or "Prepare" or "Accept" or "Execute" or "ProviderAwait" or "ProviderUnwound" or "BindingRead") ||
            parts[22] is not ("Inspection" or "Recovery" or "Documents" or "Identity" or "Publication" or "Deployment") ||
            parts[23] is not ("Cancelled" or "Stopped" or "Unavailable" or "UnsupportedShape" or "NotFound") ||
            (parts[23] == "Cancelled"
                ? parts[30] is not ("CallerAndLinked" or "LinkedOnly" or "CallerOnly" or "Unknown")
                : parts[30] != "None")) return false;
        if (parts.Length >= 34 && (parts[22] != "Deployment" || parts[31] != "Frontier" ||
            !IsDeploymentBoundary(parts[32]) || !IsDeploymentBoundary(parts[33]) || parts[32] == parts[33])) return false;
        if (parts.Length >= 37 && (parts[32] != "Handler" || parts[33] != "Confirmation" || parts[34] != "Confirm" ||
            !IsConfirmationFrontier(parts[35], parts[36]))) return false;
        Span<int> totals = stackalloc int[6];
        for (var index = 0; index < totals.Length; index++)
        {
            var field = parts[24 + index];
            var maximum = index < 2 ? 511 : index < 4 ? 127 : 360000;
            if (field.Length is 0 or > 6 ||
                !int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out totals[index]) ||
                totals[index] > maximum) return false;
        }
        if (parts.Length == 39 && (parts[36] != "Capture" ||
            !IsCaptureMilliseconds(parts[37], 360000) || !IsCaptureMilliseconds(parts[38], totals[4]))) return false;
        return (totals[1] & ~totals[0]) == 0 && (totals[3] & ~totals[2]) == 0 && totals[5] <= totals[4];
    }

    private static bool IsCaptureMilliseconds(string value, int maximum) =>
        value.Length is > 0 and <= 6 &&
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds) && milliseconds <= maximum;

    private static bool IsDeploymentBoundary(string value) =>
        value is "None" or "RequireSelect" or "Accept" or "PendingProbe" or "ActionRead" or "LockedMarker" or "Handler" or "Confirmation";

    private static bool IsConfirmationFrontier(string last, string active) => (last, active) switch
    {
        ("None", "Setup") or ("Setup", "Lock") or ("Lock", "Load") or ("Load", "Write") or
        ("Write", "Capture") or ("Capture", "Commit") => true,
        ("Setup" or "Lock" or "Load" or "Write" or "Capture" or "Commit", "None") => true,
        _ => false
    };

    private bool PublicationActive()
    {
        try { return writePublication is not null && IsPublicationStage(stage()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsPublicationStage(CompositionDiagnosticStage stage) =>
        stage is CompositionDiagnosticStage.PreviousSourceSuccessorSubmit or CompositionDiagnosticStage.StagedSubmit;

    private void RecordPublication(string line)
    {
        lock (_gate)
        {
            try
            {
                if (_publicationRecords >= 2 || !IsPublicationStage(stage()) ||
                    writePublication is null || !IsPublicationTiming(line)) return;
                writePublication(line);
                _publicationRecords++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static bool IsWaitTiming(string line)
    {
        if (line.Length > WaitMaximumBytes) return false;
        var fields = line.Split(' ');
        return fields.Length is 7 or 10 &&
            fields[0] is "Inspect" or "Gate" or "Prepare" or "Sample" or "SampleClosure" or "FinishClosure" or "UpdateCompletion" &&
            fields[1].Length is > 0 and <= 6 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var elapsed) && elapsed <= 360000 &&
            fields[2] is "0" or "1" && fields[3] is "0" or "1" && fields[4] is "0" or "1" && fields[5] is "0" or "1" &&
            (fields[4] == "0" || fields[0] is "SampleClosure" or "FinishClosure") &&
            (fields[5] == "0" || fields[0] == "Inspect" && fields[6] == "Deadline") &&
            (fields[6] == "Deadline" || fields[6] == "Canceled" && fields[2] == "1") &&
            (fields.Length == 7 || fields[0] == "SampleClosure" &&
                fields[8].Length is > 0 and <= 6 && int.TryParse(fields[8], NumberStyles.None, CultureInfo.InvariantCulture, out var phaseElapsed) && phaseElapsed <= elapsed &&
                ValidSampleClosure(fields[7], fields[9]));
    }

    private static bool ValidSampleClosure(string phase, string completed) => phase switch
    {
        "Promotion" => completed == "0",
        "Lock" => completed is "0" or "1",
        "Guards" => completed is "2" or "3",
        "Capture" => completed is "6" or "7",
        "Finish" => completed is "14" or "15",
        "Persist" => completed is "6" or "7" or "30" or "31",
        "Closed" => completed is "38" or "39" or "62" or "63",
        _ => false
    };


    internal static async Task<T> ForPreviousRepeatRequestAsync<T>(string requestId, Func<Task<T>> call)
    {
        var previous = PreviousRepeatRequest.Value;
        PreviousRepeatRequest.Value = PreviousRepeatTag(requestId);
        try { return await call(); }
        finally { PreviousRepeatRequest.Value = previous; }
    }

    internal static string? PreviousRepeatTiming(string line, string requestId) =>
        line.Length is > 33 and <= PreviousRepeatMaximumBytes && line[32] == ' ' &&
        PreviousRepeatTag(requestId) is { } tag && line.AsSpan(0, 32).SequenceEqual(tag.AsSpan()) && IsWaitTiming(line[33..]) &&
        line[33..].Split(' ')[6] == "Deadline" ? line[33..] : null;

    private static string? PreviousRepeatTag(string requestId) =>
        Guid.TryParseExact(requestId, "N", out var id) && id != Guid.Empty
            ? Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(id.ToString("N"))))[..32] : null;

    private bool WaitActive()
    {
        try
        {
            return stage() switch
            {
                CompositionDiagnosticStage.PreviousSourceSuccessorWait => writeWait is not null,
                CompositionDiagnosticStage.StagedRepeatWait => writeStagedRepeatWait is not null,
                CompositionDiagnosticStage.PreviousSourceRepeatWait => writePreviousRepeatWait is not null && PreviousRepeatRequest.Value is not null,
                _ => false
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private void RecordWait(string line)
    {
        lock (_gate)
        {
            try
            {
                if (!IsWaitTiming(line)) return;
                var current = stage();
                if (current == CompositionDiagnosticStage.StagedRepeatWait)
                {
                    if (_stagedRepeatRecords != 0 || writeStagedRepeatWait is null || line.Split(' ')[6] != "Deadline") return;
                    writeStagedRepeatWait(line);
                    _stagedRepeatRecords++;
                    return;
                }
                if (current == CompositionDiagnosticStage.PreviousSourceRepeatWait)
                {
                    if (PreviousRepeatRequest.Value is { } requestId && line.Split(' ')[6] == "Deadline")
                        writePreviousRepeatWait?.Invoke(requestId + " " + line);
                    return;
                }
                if (_waitRecords >= 2 || current != CompositionDiagnosticStage.PreviousSourceSuccessorWait || writeWait is null) return;
                writeWait!(line);
                _waitRecords++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string Hex(string? value, int length) => value?.Length == length && value.All(char.IsAsciiHexDigit) ? value.ToLowerInvariant() : "unknown";
    private static string Name(string? value) => new((value ?? "unknown").Take(MaxName)
        .Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '`' or '<' or '>' ? c : '_').ToArray());
    public ILogger CreateLogger(string categoryName) => new RecorderLogger(this, categoryName);
    public void Dispose() { }
    private sealed class RecorderLogger(CompositionExceptionDiagnostics owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.Debug || category switch
            {
                PublicationCategory => owner.PublicationActive(),
                WaitCategory => owner.WaitActive(),
                _ => true
            };
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null) owner.Record(exception);
            else if (category == PublicationCategory && logLevel == LogLevel.Debug && eventId.Id == 2292 && eventId.Name == "PublicationFailureTiming" && state is string receipt)
                owner.RecordPublication(receipt);
            else if (category == WaitCategory && logLevel == LogLevel.Debug && eventId.Id == 2293 && eventId.Name == "WaitFailureTiming" && state is string wait)
                owner.RecordWait(wait);
        }
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(CompositionDiagnosticIdentity))]
[JsonSerializable(typeof(CompositionExceptionRecord))]
internal partial class CompositionDiagnosticJson : JsonSerializerContext;
