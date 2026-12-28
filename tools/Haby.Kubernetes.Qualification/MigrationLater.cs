using Haby.Kubernetes;
using Haby.Kubernetes.Contracts;
using k8s.Models;

internal static class MigrationLater
{
    internal static async Task<string> CaptureAsync(ConfiguredLifecycle lifetime, V1Deployment baseline, string image,
        Func<CancellationToken, Task<(DeploymentIntent Intent, DeploymentReceipt Receipt)>> evidence,
        Func<CancellationToken, Task<V1Deployment>> deployment, Func<CancellationToken, Task<V1ReplicaSetList>> sets,
        Func<CancellationToken, Task<V1PodList>> pods)
    {
        const string unknown = "Unknown Unknown";
        var limit = TimeSpan.FromSeconds(1);
        try
        {
            if (lifetime.Remaining < TimeSpan.FromSeconds(20) + limit || lifetime.Functional.Remaining < limit)
                return unknown;
            using var cap = new CancellationTokenSource(limit, lifetime.Clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Functional.Token, cap.Token);
            var token = linked.Token;
            token.ThrowIfCancellationRequested();
            var (intent, receipt) = await evidence(token);
            token.ThrowIfCancellationRequested();
            _ = DeploymentReadiness.Budget(DeploymentIntents.Encode(intent), DeploymentIntents.Encode(receipt));
            if (!intent.AdoptsObject || intent.ExpectedUid != receipt.Uid) return unknown;
            if (receipt.Uid != baseline.Metadata.Uid || receipt.Namespace != baseline.Metadata.NamespaceProperty ||
                receipt.Name != baseline.Metadata.Name || receipt.Projection.Image != image) return unknown;
            token.ThrowIfCancellationRequested();
            var first = await deployment(token);
            token.ThrowIfCancellationRequested();
            if (Difference(first) is { } initial) return initial + " Unknown";
            token.ThrowIfCancellationRequested();
            var inventory = await sets(token);
            token.ThrowIfCancellationRequested();
            var selected = await pods(token);
            token.ThrowIfCancellationRequested();
            var last = await deployment(token);
            token.ThrowIfCancellationRequested();
            if (Difference(last) is { } final) return final + " Unknown";
            var version = first.Metadata.ResourceVersion == last.Metadata.ResourceVersion ? "Stable" : "Changed";
            var pod = MigrationPodSnapshot.Classify(baseline, image, false, inventory, selected);
            token.ThrowIfCancellationRequested();
            return version + " " + pod;

            string? Difference(V1Deployment current)
            {
                if (current.Metadata is not { ResourceVersion.Length: > 0 } meta) return "Unknown";
                if (meta.Name != receipt.Name || meta.NamespaceProperty != receipt.Namespace ||
                    meta.Uid != receipt.Uid || meta.DeletionTimestamp is not null) return "Identity";
                var obj = DeploymentObjects.Read(current);
                if (!DeploymentObjects.HasMarkers(obj, intent)) return "Marker";
                try { DeploymentObjects.Ownership(obj, intent); }
                catch (WorkloadContractException) { return "Ownership"; }
                try { DeploymentObjects.Matches(obj, receipt.Projection); }
                catch (WorkloadContractException) { return "Projection"; }
                return meta.Generation != receipt.KubernetesGeneration ? "Generation" : null;
            }
        }
        catch (Exception)
        {
            // The later snapshot must never replace the failed Wait or its cleanup.
            return unknown;
        }
    }
}
