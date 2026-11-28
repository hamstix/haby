using Grpc.Core;

// Data-only producer controls. Never connect to Host, PostgreSQL or Kubernetes.
internal static class ConfiguredCorrectiveWaitControls
{
    internal static void Run()
    {
        var original = Console.Out;
        void Scenario(string name, Action action, int expected, bool failed)
        {
            var writer = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            try { Console.SetOut(writer); action(); }
            finally { Console.SetOut(original); }
            var text = writer.ToString();
            var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length != expected || lines.Length > 3 || text.Contains("protected", StringComparison.Ordinal) ||
                lines.Any(x => x.Length > 160) || lines.Any(x => x.Contains(" Failure ", StringComparison.Ordinal)) != failed)
                throw new InvalidOperationException("Corrective wait record/privacy bound failed.");
            Console.WriteLine("CASE " + name); Console.Write(text);
        }
        Scenario("success", () =>
        {
            var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            for (var i = 0; i < 10000; i++) { value.Submitted(); value.Reply(false, false, false, "protected-password"); }
            value.Reply(true, true, true, "applied"); value.Dispose(); value.Dispose(); value.Submitted();
        }, 2, false);
        Scenario("local", () =>
        {
            using var local = new CancellationTokenSource();
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            value.Submitted(); value.Link(local.Token); value.Reply(true, false, false, "prerequisite-incomplete");
            local.Cancel(); local.Dispose(); value.Failed(new OperationCanceledException("protected-password"));
        }, 3, true);
        Scenario("outer", () =>
        {
            using var outer = new CancellationTokenSource(); using var linked = new CancellationTokenSource();
            using var value = new ConfiguredCorrectiveWaitDiagnostics(outer.Token);
            value.Link(linked.Token); linked.Cancel(); outer.Cancel(); linked.Dispose(); outer.Dispose(); value.Failed(new RpcException(new(StatusCode.Internal, "protected-details")));
        }, 2, true);
        Scenario("unknown", () =>
        {
            var primary = new InvalidOperationException("protected-password"); Exception? observed = null;
            try
            {
                using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
                try { value.Submitted(); value.Reply(false, false, false, "protected-details"); throw primary; }
                catch (Exception error) { value.Failed(error); throw; }
            }
            catch (Exception error) { observed = error; }
            if (!ReferenceEquals(primary, observed)) throw new InvalidOperationException("Primary exception replaced.");
        }, 3, true);
        foreach (var status in Enum.GetValues<StatusCode>())
            Scenario("rpc" + (int)status, () =>
            {
                using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
                value.Failed(new RpcException(new(status, "protected-details")));
            }, 2, true);
        Scenario("rpcOther", () =>
        {
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            value.Failed(new RpcException(new((StatusCode)999, "protected-details")));
        }, 2, true);
        // Reporting IO must not replace a primary result, even while unwinding.
        var primaryIO = new InvalidOperationException("protected-primary"); Exception? observedIO = null;
        try
        {
            Console.SetOut(new FailedWriter());
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            try { value.Submitted(); throw primaryIO; }
            catch (Exception error) { value.Failed(error); throw; }
        }
        catch (Exception error) { observedIO = error; }
        finally { Console.SetOut(original); }
        if (!ReferenceEquals(primaryIO, observedIO)) throw new InvalidOperationException("Diagnostic IO replaced primary.");
    }
    private sealed class FailedWriter : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void WriteLine(string? value) => throw new IOException("protected-output");
    }
}
