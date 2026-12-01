using System.Globalization;
using System.Text.Json;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;

// Qualification-only scope. Store predicate flags, never the input, receipt or observation payload.
internal sealed class ConfiguredCorrectiveAdapterObservation
{
    [Flags]
    internal enum Unmet
    {
        None = 0, Paused = 1, Deleting = 2, Controller = 4, Total = 8, Updated = 16, Ready = 32,
        Available = 64, Unavailable = 128, AvailableCondition = 256, ProgressingCondition = 512,
        ReplicaFailureCondition = 1024, ProgressDeadlineCondition = 2048
    }

    private readonly object gate = new();
    private Scope? active;

    internal Scope Open(ApplicationDeploymentId deployment, long generation, ProviderInput.Workload workload)
    {
        lock (gate)
        {
            if (active is not null) throw new InvalidOperationException("Corrective readiness capture already open.");
            active = new Scope(this, deployment, generation, workload);
            return active;
        }
    }

    internal Scope? Match(InternalActionContext context)
    {
        lock (gate)
            return active is { } scope && scope.Matches(context) ? scope : null;
    }

    internal sealed class Scope(ConfiguredCorrectiveAdapterObservation owner, ApplicationDeploymentId deployment,
        long generation, ProviderInput.Workload workload) : IDisposable
    {
        private Unmet? latest;

        internal bool Matches(InternalActionContext context) => context.Key.DeploymentId == deployment &&
            context.Key.Generation.Value == generation && context.Subject == workload;

        internal void Returned(InternalActionContext context, string intent, string receipt, RolloutObservation result)
        {
            lock (owner.gate)
            {
                if (!ReferenceEquals(owner.active, this) || !Matches(context)) return;
                latest = Classify(context, workload, intent, receipt, result);
            }
        }

        internal Unmet? Close()
        {
            lock (owner.gate)
            {
                if (ReferenceEquals(owner.active, this)) owner.active = null;
                return latest;
            }
        }

        public void Dispose() => Close();
    }

    internal static string Terminal(Unmet? bits) => bits is { } value && (int)value is >= 0 and <= 0xfff
        ? ((int)value).ToString("x3", CultureInfo.InvariantCulture) : "unknown";

    private static Unmet? Classify(InternalActionContext context, ProviderInput.Workload workload, string intent, string receipt, RolloutObservation result)
    {
        if (result.Evidence is null || result.Contract != DeploymentReadiness.Contract) return null;
        try
        {
            var target = DeploymentIntents.Decode(intent);
            if (target.Owner != Guid.Parse(context.Key.DeploymentId.ToString()) || target.ManagedWorkload != context.ManagedIdentity ||
                target.TargetGeneration != context.Key.Generation.Value || target.Operation != context.Marker ||
                target.Component != workload.Component.Value || target.Workload != workload.Id.Value ||
                !DeploymentReadiness.Validate(intent, receipt, result)) return null;
            var evidence = JsonSerializer.Deserialize(result.Evidence, ReadinessMetadata.Default.DeploymentStatusEvidence);
            if (evidence is null) return null;
            return (evidence.Paused ? Unmet.Paused : Unmet.None) |
                (evidence.Deleting ? Unmet.Deleting : Unmet.None) |
                (evidence.ObservedGeneration < evidence.Generation ? Unmet.Controller : Unmet.None) |
                (evidence.Total != evidence.Desired ? Unmet.Total : Unmet.None) |
                (evidence.Updated != evidence.Desired ? Unmet.Updated : Unmet.None) |
                (evidence.Ready != evidence.Desired ? Unmet.Ready : Unmet.None) |
                (evidence.Available != evidence.Desired ? Unmet.Available : Unmet.None) |
                (evidence.Unavailable != 0 ? Unmet.Unavailable : Unmet.None) |
                (Unmet)(evidence.ConditionFlags << 8);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            return null;
        }
    }
}
