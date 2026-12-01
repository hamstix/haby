using System.Collections.Immutable;
using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using GenerationReadinessMember = Haby.Operator.Contracts.GenerationReadinessMember;
using static ConfiguredCorrectiveWaitDiagnostics.AwaitSite;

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
            var pending = new GenerationReadinessMember { Subject = "protected-subject", Outcome = "Pending", Code = "rollout-pending" };
            for (var i = 0; i < 10000; i++) { value.Submitted(); value.Reply(false, false, false, "protected-password", [pending]); }
            value.Reply(true, true, true, "applied", [new() { Outcome = "Ready", Code = "ready" }]);
            value.Dispose(); value.Dispose(); value.Submitted();
        }, 2, false);
        Scenario("local", () =>
        {
            using var local = new CancellationTokenSource();
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            value.Submitted(); value.Link(local.Token);
            value.Reply(false, false, false, "not-ready", [new() { Outcome = "Pending", Code = "rollout-pending" }]);
            local.Cancel(); local.Dispose(); value.Failed(new OperationCanceledException("protected-password"), PollDelay);
        }, 3, true);
        Scenario("outer", () =>
        {
            using var outer = new CancellationTokenSource(); using var linked = new CancellationTokenSource();
            using var value = new ConfiguredCorrectiveWaitDiagnostics(outer.Token);
            value.Link(linked.Token); linked.Cancel(); outer.Cancel(); linked.Dispose(); outer.Dispose();
            value.Failed(new RpcException(new(StatusCode.Internal, "protected-details")), WaitRpc);
        }, 2, true);
        Scenario("unknown", () =>
        {
            var primary = new InvalidOperationException("protected-password"); Exception? observed = null;
            try
            {
                using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
                try
                {
                    value.Submitted();
                    value.Reply(false, false, false, "protected-details", [new() { Outcome = "protected-outcome", Code = "protected-code" }]);
                    throw primary;
                }
                catch (Exception error) { value.Failed(error); throw; }
            }
            catch (Exception error) { observed = error; }
            if (!ReferenceEquals(primary, observed)) throw new InvalidOperationException("Primary exception replaced.");
        }, 3, true);
        Scenario("multiple", () =>
        {
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            value.Reply(false, false, false, "not-ready", [new() { Outcome = "Pending", Code = "progress-deadline" }, new() { Outcome = "protected-outcome" }]);
        }, 1, false);
        Scenario("empty", () =>
        {
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            value.Reply(false, false, false, "not-ready", [new() { Outcome = "Pending", Code = "progress-deadline" }]);
            value.Reply(false, false, false, "not-ready", []);
        }, 1, false);
        Scenario("adapter", () =>
        {
            var deployment = ApplicationDeploymentId.New();
            var subject = new ProviderInput.Workload(ManifestLocalId.Create("api"), ManifestLocalId.Create("main"));
            var target = new DeploymentIntent(4, new(EnvironmentRecordId.New().ToString(), ProviderInstanceId.New().ToString(), 1, "haby.kubernetes/v1"),
                "api", "main", "standard", 1, "fixture", "protected-deployment", Guid.Parse(deployment.ToString()), Guid.NewGuid(), 2, Guid.NewGuid(),
                new("protected-container", "registry.example/app:v2", 1, "RollingUpdate", "25%", "25%", 0, 60,
                    ImmutableSortedDictionary<string, string>.Empty, [], ImmutableSortedDictionary<string, Haby.Kubernetes.Contracts.ContainerPort>.Empty,
                    new(null, null, null)), null, null);
            var deploymentObject = DeploymentObjects.Read(DeploymentObjects.Create(target));
            deploymentObject["metadata"]!["uid"] = "protected-uid";
            deploymentObject["metadata"]!["resourceVersion"] = "1";
            deploymentObject["metadata"]!["generation"] = 1;
            var receipt = DeploymentObjects.Receipt(deploymentObject, target, ConfirmationSource.Response);
            var observation = DeploymentReadiness.Evaluate(deploymentObject, target, receipt);
            var capture = new ConfiguredCorrectiveAdapterObservation();
            using var scope = capture.Open(deployment, target.TargetGeneration, subject);
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None, scope);
            var context = new InternalActionContext(new(deployment, DeploymentGeneration.Create(target.TargetGeneration), OperationId.Create("fixture")),
                null!, subject, null!, null!, "fixture", target.Operation, target.ManagedWorkload, null);
            scope.Returned(context, DeploymentIntents.Encode(target), DeploymentIntents.Encode(receipt), observation);
        }, 1, false);
        Scenario("podSnapshot", () =>
        {
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            value.Submitted();
            value.Failed(new RpcException(new(StatusCode.Unavailable, "protected-error")), WaitRpc);
            value.PodSnapshot(new(ConfiguredCorrectivePodSnapshot.Replacement.RunningUnready, true, true));
            value.PodSnapshot(default);
        }, 3, true);
        foreach (var status in Enum.GetValues<StatusCode>())
            Scenario("rpc" + (int)status, () =>
            {
                using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
                value.Failed(new RpcException(new(status, "protected-details")), WaitRpc);
            }, 2, true);
        Scenario("rpcOther", () =>
        {
            using var value = new ConfiguredCorrectiveWaitDiagnostics(CancellationToken.None);
            value.Failed(new RpcException(new((StatusCode)999, "protected-details")), WaitRpc);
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
