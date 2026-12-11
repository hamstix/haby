using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Haby.Application;
using Haby.Persistence.PostgreSql;
using Haby.TestDiagnostics;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class HostFailureDiagnosticsTests
{
    private static void CheckPublicationReceipt(CompositionDiagnosticIdentity identity, string secret)
    {
        const string valid = "OwnerLock 64021 10 5 31 6 400 8 0 0 56 1 3 NoAmbiguousCommit 200 50 219 12000 50000 11111 22222 BindingRead Publication Cancelled 503 503 127 127 66000 5000 LinkedOnly";
        var deployment = valid.Replace("Publication Cancelled", "Deployment Cancelled", StringComparison.Ordinal);
        Assert.True(CompositionExceptionDiagnostics.IsPublicationTiming(deployment + " Frontier None RequireSelect"));
        Assert.True(CompositionExceptionDiagnostics.IsPublicationTiming(deployment + " Frontier RequireSelect None"));
        Assert.True(CompositionExceptionDiagnostics.IsPublicationTiming(deployment + " Frontier PendingProbe LockedMarker"));
        Assert.True(CompositionExceptionDiagnostics.IsPublicationTiming(deployment + " Frontier LockedMarker Handler"));
        Assert.True(CompositionExceptionDiagnostics.IsPublicationTiming(deployment + " Frontier Handler Confirmation"));
        Assert.True(CompositionExceptionDiagnostics.IsPublicationTiming(deployment + " Frontier Handler None"));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(valid + " Frontier None Handler"));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(deployment + " Frontier None None"));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(deployment + " Frontier Accept Accept"));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(deployment + " Frontier Handler " + secret));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(deployment + " Frontier Handler Confirmation extra"));
        var confirmation = deployment + " Frontier Handler Confirmation Confirm ";
        Assert.True(CompositionExceptionDiagnostics.IsPublicationTiming(confirmation + "None Setup"));
        Assert.True(CompositionExceptionDiagnostics.IsPublicationTiming(confirmation + "Capture Commit"));
        Assert.True(CompositionExceptionDiagnostics.IsPublicationTiming(confirmation + "Commit None"));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(confirmation + "None None"));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(confirmation + "Setup Commit"));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(confirmation + "Write " + secret));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(deployment + " Frontier LockedMarker Handler Confirm None Setup"));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(valid + " Frontier Handler Confirmation Confirm None Setup"));
        var capture = confirmation + "Write Capture ";
        Assert.True(CompositionExceptionDiagnostics.IsPublicationTiming(capture + "59000 980"));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(capture + "59000 -1"));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(capture + "59000 66001"));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(capture + "360001 980"));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(capture + "59000 " + secret));
        Assert.False(CompositionExceptionDiagnostics.IsPublicationTiming(confirmation + "Capture Commit 59000 980"));
        var stage = CompositionDiagnosticStage.DiagnosticSentinel;
        var observed = new List<string>();
        using var provider = new CompositionExceptionDiagnostics(identity, () => stage,
            _ => throw new InvalidOperationException(secret), observed.Add);
        var logger = provider.CreateLogger(CompositionExceptionDiagnostics.PublicationCategory);
        var eventId = new EventId(2292, "PublicationFailureTiming");
        void Log(string value, EventId id) => logger.Log(LogLevel.Debug, id, value, null, (_, _) => throw new InvalidOperationException(secret));

        Assert.False(logger.IsEnabled(LogLevel.Debug));
        Log(valid, eventId);
        stage = CompositionDiagnosticStage.PreviousSourceSuccessorSubmit;
        Assert.True(logger.IsEnabled(LogLevel.Debug));
        provider.CreateLogger(secret).Log(LogLevel.Debug, eventId, valid, null, static (value, _) => value);
        Log(valid.Replace("503 503", "0 503", StringComparison.Ordinal), eventId);
        Log(valid.Replace("LinkedOnly", secret, StringComparison.Ordinal), eventId);
        Log(valid.Replace("Publication Cancelled", "Publication Stopped", StringComparison.Ordinal), eventId);
        Log(valid, new EventId(1, "PublicationFailureTiming"));
        Log(valid, new EventId(2292, secret));
        Log(valid.Replace("OwnerLock", secret, StringComparison.Ordinal), eventId);
        Log(valid.Replace("64021", "360001", StringComparison.Ordinal), eventId);
        Log(valid.Replace("1 3 NoAmbiguousCommit", "65536 3 NoAmbiguousCommit", StringComparison.Ordinal), eventId);
        Log(valid + "\n" + secret, eventId);
        Log(valid.Replace("11111", "12001", StringComparison.Ordinal), eventId);
        Log(valid.Replace("22222", "50001", StringComparison.Ordinal), eventId);
        Log(valid.Replace(" 200 ", " 360001 ", StringComparison.Ordinal), eventId);
        Assert.Empty(observed);
        for (var index = 0; index < 3; index++) Log(valid, eventId);
        Assert.Equal(new[] { valid, valid }, observed); // Two is visibly ambiguous to the reader.

        var staged = new List<string>();
        stage = CompositionDiagnosticStage.StagedSubmit;
        using var stagedProvider = new CompositionExceptionDiagnostics(identity, () => stage,
            _ => throw new InvalidOperationException(secret), staged.Add);
        var stagedLogger = stagedProvider.CreateLogger(CompositionExceptionDiagnostics.PublicationCategory);
        Assert.True(stagedLogger.IsEnabled(LogLevel.Debug));
        var both = valid.Replace("LinkedOnly", "CallerAndLinked", StringComparison.Ordinal);
        stagedLogger.Log(LogLevel.Debug, eventId, valid, null, static (value, _) => value);
        stagedLogger.Log(LogLevel.Debug, eventId, both, null, static (value, _) => value);
        Assert.Equal(new[] { valid, both }, staged);
        stage = CompositionDiagnosticStage.Inactive;
        Assert.False(stagedLogger.IsEnabled(LogLevel.Debug));
    }

    private static void CheckWaitReceipt(CompositionDiagnosticIdentity identity, string secret)
    {
        var clock = new FixedWaitClock();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var stopped = canceled.Token;
        Assert.Null(WaitFailureTiming.TryStart(null, clock, 0));
        Assert.True(CompositionExceptionDiagnostics.IsWaitTiming("SampleClosure 42000 0 0 1 0 Deadline Capture 5386 7"));
        Assert.False(CompositionExceptionDiagnostics.IsWaitTiming("SampleClosure 42000 0 0 1 0 Deadline Capture 5386 15"));
        Assert.False(CompositionExceptionDiagnostics.IsWaitTiming("SampleClosure 42000 0 0 1 0 Deadline Capture 42001 7"));
        Assert.False(CompositionExceptionDiagnostics.IsWaitTiming("Gate 42000 0 0 0 0 Deadline Capture 5386 7"));

        foreach (var (phase, outcome, caller, linked, closure, window, expected) in new[]
        {
            (WaitFailureStage.Gate, GenerationReadinessOutcome.Deadline, default(CancellationToken), stopped, default(CancellationToken), false, "Gate 42000 0 1 0 0 Deadline"),
            (WaitFailureStage.SampleClosure, GenerationReadinessOutcome.Deadline, default, default, stopped, false, "SampleClosure 42000 0 0 1 0 Deadline"),
            (WaitFailureStage.FinishClosure, GenerationReadinessOutcome.Deadline, default, stopped, stopped, false, "FinishClosure 42000 0 1 1 0 Deadline"),
            (WaitFailureStage.Sample, GenerationReadinessOutcome.Canceled, stopped, stopped, default, false, "Sample 42000 1 1 0 0 Canceled"),
            (WaitFailureStage.Prepare, GenerationReadinessOutcome.Deadline, default, default, default, false, "Prepare 42000 0 0 0 0 Deadline"),
            (WaitFailureStage.Inspect, GenerationReadinessOutcome.Deadline, default, default, default, true, "Inspect 42000 0 0 0 1 Deadline")
        })
        {
            var stage = CompositionDiagnosticStage.DiagnosticSentinel;
            var observed = new List<string>();
            using var provider = new CompositionExceptionDiagnostics(identity, () => stage,
                _ => throw new InvalidOperationException(secret), writeWait: observed.Add);
            var logger = provider.CreateLogger(CompositionExceptionDiagnostics.WaitCategory);
            Assert.Null(WaitFailureTiming.TryStart(logger, clock, 0));
            stage = CompositionDiagnosticStage.PreviousSourceSuccessorWait;
            var timing = Assert.IsType<WaitFailureTiming>(WaitFailureTiming.TryStart(logger, clock, 0));
            timing.Mark(phase, closure);
            timing.Emit(GenerationReadinessOutcome.Observed, caller, linked);
            var eventId = new EventId(WaitFailureTiming.EventNumber, WaitFailureTiming.EventName);
            logger.Log(LogLevel.Debug, eventId, secret, null, static (value, _) => value);
            logger.Log(LogLevel.Debug, eventId, "Gate 42000 0 0 1 0 Deadline", null, static (value, _) => value);
            logger.Log(LogLevel.Debug, eventId, "Gate 42000 0 0 0 0 Canceled", null, static (value, _) => value);
            logger.Log(LogLevel.Debug, eventId, "Gate 360001 0 1 0 0 Deadline", null, static (value, _) => value);
            Assert.Empty(observed);
            for (var index = 0; index < 3; index++) timing.Emit(outcome, caller, linked, window);
            Assert.Equal(new[] { expected, expected }, observed);
        }
        var phases = new List<string>();
        using var phaseProvider = new CompositionExceptionDiagnostics(identity, () => CompositionDiagnosticStage.PreviousSourceSuccessorWait,
            _ => throw new InvalidOperationException(secret), writeWait: phases.Add);
        var phaseLogger = phaseProvider.CreateLogger(CompositionExceptionDiagnostics.WaitCategory);
        var closureTiming = Assert.IsType<WaitFailureTiming>(WaitFailureTiming.TryStart(phaseLogger, clock, 0));
        closureTiming.Mark(WaitFailureStage.SampleClosure, stopped);
        clock.Timestamp = 32000;
        closureTiming.MarkClosure(SampleClosurePhase.Promotion);
        clock.Timestamp = 33600;
        closureTiming.MarkClosure(SampleClosurePhase.Lock);
        closureTiming.MarkClosure(SampleClosurePhase.Guards);
        clock.Timestamp = 33700;
        closureTiming.MarkClosure(SampleClosurePhase.Capture);
        clock.Timestamp = 42000;
        closureTiming.Emit(GenerationReadinessOutcome.Observed, default);
        Assert.Empty(phases);
        closureTiming.Emit(GenerationReadinessOutcome.Deadline, default);
        Assert.Equal("SampleClosure 42000 0 0 1 0 Deadline Capture 8300 7", Assert.Single(phases));
        closureTiming.Mark(WaitFailureStage.SampleClosure, stopped);
        closureTiming.MarkClosure(SampleClosurePhase.Lock);
        closureTiming.MarkClosure(SampleClosurePhase.Guards);
        closureTiming.MarkClosure(SampleClosurePhase.Persist);
        closureTiming.MarkClosure(SampleClosurePhase.Closed);
        closureTiming.Emit(GenerationReadinessOutcome.Deadline, default);
        Assert.Equal("SampleClosure 42000 0 0 1 0 Deadline Closed 0 38", phases[1]);

        using var broken = new CompositionExceptionDiagnostics(identity, () => CompositionDiagnosticStage.PreviousSourceSuccessorWait,
            _ => { }, writeWait: _ => throw new InvalidOperationException(secret));
        WaitFailureTiming.TryStart(broken.CreateLogger(CompositionExceptionDiagnostics.WaitCategory), clock, 0)!
            .Emit(GenerationReadinessOutcome.Deadline, default);
    }

    private sealed class FixedWaitClock : TimeProvider
    {
        public override long TimestampFrequency => 1000;
        internal long Timestamp { get; set; } = 42000;
        public override long GetTimestamp() => Timestamp;
    }

    private sealed class DiagnosticSecretException : Exception
    {
        public override string Message => throw new InvalidOperationException("SECRET-MESSAGE-MUST-NOT-BE-READ");
        public override string ToString() => throw new InvalidOperationException("SECRET-EXCEPTION-MUST-NOT-BE-FORMATTED");
    }
    [Fact]
    public async Task Composition_exception_sentinel_captures_only_bounded_stage_type_frames_and_preserves_primary_failure()
    {
        const string secret = "SECRET-MATERIAL /private/credential C:\\private\\subject";
        var retainedDirectory = Environment.GetEnvironmentVariable("HABY_TEST_TIMING_DIRECTORY");
        var retainedName = "composition-" + Guid.NewGuid().ToString("N");
        var retainedIdentity = retainedDirectory is null ? null : Path.Combine(retainedDirectory, retainedName + ".identity.json");
        var retainedExceptions = retainedDirectory is null ? null : Path.Combine(retainedDirectory, retainedName + ".exceptions.jsonl");
        var identity = new CompositionDiagnosticIdentity(new('a', 40), new('b', 64), new('c', 64), new('d', 64), new('e', 40), new('f', 64));
        var lines = new List<string>();
        var stage = CompositionDiagnosticStage.DiagnosticSentinel;
        using var diagnostic = new CompositionExceptionDiagnostics(identity, () => stage, lines.Add);
        Exception primary;
        try { throw new DiagnosticSecretException(); }
        catch (DiagnosticSecretException error) { primary = error; }
        var logger = diagnostic.CreateLogger(secret);
        logger.Log(LogLevel.Error, new(1), secret, primary, (_, _) => throw new InvalidOperationException(secret));
        var captured = JsonSerializer.Deserialize(lines.Single(), CompositionDiagnosticJson.Default.CompositionExceptionRecord)!;
        Assert.Equal(identity, captured.Identity);
        Assert.Equal(CompositionDiagnosticStage.DiagnosticSentinel, captured.Stage);
        Assert.EndsWith(nameof(DiagnosticSecretException), captured.Type);
        Assert.NotEmpty(captured.Frames);
        Assert.All(captured.Frames, frame => { Assert.True(frame.Length <= CompositionExceptionDiagnostics.MaxName); Assert.DoesNotContain('/', frame); Assert.DoesNotContain('\\', frame); Assert.DoesNotContain(':', frame); });
        Assert.DoesNotContain(secret, lines.Single());
        Assert.DoesNotContain("SECRET-", lines.Single());
        CheckPublicationReceipt(identity, secret);
        CheckWaitReceipt(identity, secret);
        var waitStage = CompositionDiagnosticStage.Inactive;
        var repeatTiming = new List<string>();
        var previousRepeatTiming = new List<string>();
        var previousTiming = new List<string>();
        using var repeatRecorder = new CompositionExceptionDiagnostics(identity, () => waitStage, _ => { },
            writeWait: previousTiming.Add, writeStagedRepeatWait: repeatTiming.Add, writePreviousRepeatWait: previousRepeatTiming.Add);
        var waitLogger = repeatRecorder.CreateLogger(CompositionExceptionDiagnostics.WaitCategory);
        void WaitEvent(string receipt) => waitLogger.Log(LogLevel.Debug, new EventId(2293, "WaitFailureTiming"), receipt,
            null, static (value, _) => value);
        Assert.False(waitLogger.IsEnabled(LogLevel.Debug));
        WaitEvent("Inspect 44 0 1 0 0 Deadline");
        waitStage = CompositionDiagnosticStage.PreviousSourceSuccessorWait;
        WaitEvent("Inspect 44 0 1 0 0 Deadline");
        Assert.Empty(repeatTiming);
        waitStage = CompositionDiagnosticStage.StagedRepeatWait;
        Assert.True(waitLogger.IsEnabled(LogLevel.Debug));
        WaitEvent("Inspect 45 1 0 0 0 Canceled");
        WaitEvent("Inspect 45 0 1 0 0 " + secret);
        Assert.Empty(repeatTiming);
        WaitEvent("UpdateCompletion 30001 0 1 0 0 Deadline");
        WaitEvent("Gate 10 0 1 0 0 Deadline");
        Assert.Equal("UpdateCompletion 30001 0 1 0 0 Deadline", Assert.Single(repeatTiming));
        Assert.Equal("Inspect 44 0 1 0 0 Deadline", Assert.Single(previousTiming));
        waitStage = CompositionDiagnosticStage.PreviousSourceRepeatWait;
        var earlierRequest = Guid.NewGuid().ToString("N");
        var terminalRequest = Guid.NewGuid().ToString("N");
        WaitEvent("Gate 10 0 1 0 0 Deadline");
        Assert.Empty(previousRepeatTiming);
        await CompositionExceptionDiagnostics.ForPreviousRepeatRequestAsync(earlierRequest, () =>
        {
            WaitEvent("Inspect 44 0 1 0 0 Deadline");
            return Task.FromResult(true);
        });
        var earlierRecord = Assert.Single(previousRepeatTiming);
        Assert.Null(CompositionExceptionDiagnostics.PreviousRepeatTiming(earlierRecord, terminalRequest));
        Assert.DoesNotContain(earlierRequest, earlierRecord);
        await CompositionExceptionDiagnostics.ForPreviousRepeatRequestAsync(terminalRequest, () =>
        {
            WaitEvent("Gate 42 1 0 0 0 Canceled");
            WaitEvent("UpdateCompletion 42005 0 1 0 0 Deadline");
            return Task.FromResult(true);
        });
        WaitEvent("Gate 10 0 1 0 0 Deadline");
        Assert.Equal(2, previousRepeatTiming.Count);
        Assert.Equal("UpdateCompletion 42005 0 1 0 0 Deadline",
            CompositionExceptionDiagnostics.PreviousRepeatTiming(previousRepeatTiming[1], terminalRequest));
        Assert.Null(CompositionExceptionDiagnostics.PreviousRepeatTiming(previousRepeatTiming[1] + "\n", terminalRequest));
        Assert.Single(previousTiming);
        var root = Path.Combine(Path.GetTempPath(), "haby-composition-sentinel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var identityPath = Path.Combine(root, "identity.json"); var stagePath = Path.Combine(root, "stage"); var output = Path.Combine(root, "records.jsonl");
            File.WriteAllText(identityPath, JsonSerializer.Serialize(identity, CompositionDiagnosticJson.Default.CompositionDiagnosticIdentity));
            File.WriteAllText(stagePath, nameof(CompositionDiagnosticStage.DiagnosticSentinel));
            using var recorder = CompositionExceptionDiagnostics.FromFiles(stagePath, output, identityPath);
            Assert.NotNull(recorder);
            recorder.CreateLogger(secret).Log(LogLevel.Error, new(1), secret, primary, (_, _) => throw new InvalidOperationException(secret));
            var recorded = File.ReadAllText(output);
            Assert.Equal(CompositionDiagnosticStage.DiagnosticSentinel, JsonSerializer.Deserialize(recorded, CompositionDiagnosticJson.Default.CompositionExceptionRecord)!.Stage);
            Assert.DoesNotContain("SECRET-", recorded); Assert.DoesNotContain(secret, recorded);
            if (retainedDirectory is not null)
            {
                var binary = Environment.GetEnvironmentVariable("HABY_COMPOSITION_SAMPLE_PATH");
                Assert.True(Path.IsPathFullyQualified(binary!) && File.Exists(binary), "Published composition bytes are required for retained sentinel identity.");
                var directory = Path.GetDirectoryName(binary)!;
                var testAssembly = typeof(HostFailureDiagnosticsTests).Assembly.Location;
                string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
                string Source(string file)
                {
                    var value = FileVersionInfo.GetVersionInfo(file).ProductVersion?.Split('+').Last();
                    return value?.Length == 40 && value.All(char.IsAsciiHexDigit) ? value.ToLowerInvariant() : "unknown";
                }
                var actualIdentity = new CompositionDiagnosticIdentity(Source(binary!), Hash(binary!), Hash(Path.Combine(directory, "Haby.Persistence.PostgreSql.dll")),
                    Hash(Path.Combine(directory, "Haby.Application.dll")), Source(testAssembly), Hash(testAssembly));
                Assert.Matches("^[a-f0-9]{40}$", actualIdentity.Source);
                Assert.Equal(actualIdentity.Source, actualIdentity.TestSource);
                Directory.CreateDirectory(retainedDirectory);
                File.WriteAllText(retainedIdentity!, JsonSerializer.Serialize(actualIdentity, CompositionDiagnosticJson.Default.CompositionDiagnosticIdentity));
                using var retainedRecorder = new CompositionExceptionDiagnostics(actualIdentity, () => CompositionDiagnosticStage.DiagnosticSentinel,
                    line => File.AppendAllText(retainedExceptions!, line + Environment.NewLine));
                retainedRecorder.CreateLogger(secret).Log(LogLevel.Error, new(1), secret, primary, (_, _) => throw new InvalidOperationException(secret));
                Assert.True(File.Exists(retainedIdentity), "Explicit sentinel identity was not retained in the timing directory.");
                Assert.True(File.Exists(retainedExceptions), "Explicit sanitized sentinel exception was not retained in the timing directory.");
                var savedIdentity = JsonSerializer.Deserialize(File.ReadAllText(retainedIdentity!), CompositionDiagnosticJson.Default.CompositionDiagnosticIdentity)!;
                var savedText = Assert.Single(File.ReadAllLines(retainedExceptions!));
                var savedRecord = JsonSerializer.Deserialize(savedText, CompositionDiagnosticJson.Default.CompositionExceptionRecord)!;
                Assert.Equal(actualIdentity, savedIdentity); Assert.Equal(savedIdentity, savedRecord.Identity);
                Assert.Equal(CompositionDiagnosticStage.DiagnosticSentinel, savedRecord.Stage);
                Assert.DoesNotContain("SECRET-", savedText); Assert.DoesNotContain(secret, savedText);
            }
        }
        finally { Directory.Delete(root, true); }
        stage = (CompositionDiagnosticStage)999;
        diagnostic.Record(primary); Assert.Single(lines);
        stage = CompositionDiagnosticStage.InitialMixedMaterialization;
        diagnostic.Record(primary);
        Assert.Equal(CompositionDiagnosticStage.InitialMixedMaterialization,
            JsonSerializer.Deserialize(lines.Last(), CompositionDiagnosticJson.Default.CompositionExceptionRecord)!.Stage);
        stage = CompositionDiagnosticStage.InitialProtectedImportBaselineCheckPlan;
        for (var i = 0; i < 100; i++) diagnostic.Record(primary);
        Assert.Equal(CompositionExceptionDiagnostics.MaxRecords, lines.Count);
        Assert.All(lines, line => Assert.True(line.Length < 10000));
        var invalid = new CompositionDiagnosticIdentity(secret, secret, secret, secret, secret, secret);
        var badIdentity = new List<string>();
        using (var recorder = new CompositionExceptionDiagnostics(invalid, () => stage, badIdentity.Add)) recorder.Record(primary);
        Assert.DoesNotContain(secret, badIdentity.Single()); Assert.Contains("unknown", badIdentity.Single());
        using var unavailable = new CompositionExceptionDiagnostics(identity, () => stage, _ => throw new IOException(secret));
        var cleanup = false;
        var actual = await Record.ExceptionAsync(() => HostFailureDiagnostics.RunAsync(defer =>
        {
            defer(() => { cleanup = true; return ValueTask.CompletedTask; });
            throw primary;
        }, () => HostFailurePhase.Catalog, () => null, (_, error, _) => unavailable.Record(error)));
        Assert.Same(primary, actual); Assert.True(cleanup);
    }
}
