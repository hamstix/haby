using Haby.Application;
using k8s;
using k8s.Models;

namespace Haby.Kubernetes;

internal static class RemovalPreflight
{
    internal static async Task<DurableActionPayload> ObserveAsync(k8s.Kubernetes client, DeploymentIntent intent,
        DeploymentReceipt receipt, WorkloadMaintenanceBaseline? maintenance, WorkloadObjectTarget[] targets, CancellationToken token,
        Func<CancellationToken, Task>? verifyDependencies = null) =>
        (await ReadDeploymentAsync(client, intent, receipt, maintenance, targets, token, verifyDependencies)).Proof;

    // Dispatch only. Even a successful DELETE still requires independent vacancy proof.
    internal static async Task DeleteDeploymentAsync(k8s.Kubernetes client, DeploymentIntent intent,
        DeploymentReceipt receipt, WorkloadMaintenanceBaseline? maintenance, DurableActionPayload approved,
        Func<CancellationToken, Task> verifyRemaining, Action dispatching, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(verifyRemaining);
        var snapshot = RemovalSnapshot.Decode(approved, intent, receipt);
        var current = await ReadDeploymentAsync(client, intent, receipt, maintenance,
            [new(intent.Namespace, "Deployment", intent.Name, receipt.Uid)], token, verifyRemaining, snapshot, approved);
        token.ThrowIfCancellationRequested();
        dispatching();
        await client.AppsV1.DeleteNamespacedDeploymentAsync(intent.Name, intent.Namespace, new V1DeleteOptions
        {
            PropagationPolicy = "Foreground",
            Preconditions = new() { Uid = receipt.Uid, ResourceVersion = current.Version }
        }, cancellationToken: token);
    }

    internal static async Task DeleteAccountAsync(k8s.Kubernetes client, WorkloadObjectTarget target,
        RuntimeAccountReceipt receipt, WorkloadObjectTarget controller, RemovalSnapshot snapshot,
        Action dispatching, CancellationToken token)
    {
        var namespaceUid = snapshot.NamespaceUid;
        if (target != new WorkloadObjectTarget(receipt.Intent.Namespace, "ServiceAccount", receipt.Intent.Name, receipt.Uid) ||
            target.Scope != controller.Scope || target.Name != controller.Name + "-runtime" ||
            controller.Kind != "Deployment" || controller.Identity != snapshot.DeploymentUid ||
            receipt.Intent.ManagedWorkload != snapshot.Managed ||
            snapshot.Labels.GetValueOrDefault(DeploymentIntents.OwnerKey) != receipt.Intent.Owner.ToString("N") ||
            await ReplacementPreflight.RequireProviderAsync(client, target.Scope, controller.Name, token) != namespaceUid)
            throw Invalid();
        await ReplacementPreflight.RequireAccessAsync(client, target.Scope, "delete", "", "serviceaccounts", target.Name, token);
        var account = await client.CoreV1.ReadNamespacedServiceAccountAsync(target.Name, target.Scope, cancellationToken: token);
        KubernetesAdoptionObjects.VerifyRuntimeAccount(account, receipt, retiring: true);
        await NamedServiceExclusivity.RequireRetiredAsync(client, controller.Scope, controller.Name, controller.Identity,
            target.Name, snapshot.Selector, snapshot.Labels, token);
        if (await ReplacementPreflight.NamespaceUidAsync(client, target.Scope, null, token) != namespaceUid) throw Invalid();
        token.ThrowIfCancellationRequested();
        dispatching();
        await client.CoreV1.DeleteNamespacedServiceAccountAsync(target.Name, target.Scope, body: new V1DeleteOptions
        {
            Preconditions = new() { Uid = target.Identity, ResourceVersion = account.Metadata.ResourceVersion }
        }, cancellationToken: token);
    }

    internal static async Task DeleteNetworkAsync(k8s.Kubernetes client, DeploymentIntent intent, DeploymentReceipt receipt,
        WorkloadMaintenanceBaseline? maintenance, DurableActionPayload approved, string role, WorkloadObjectTarget target,
        RemovalDependencies progress, Func<CancellationToken, Task> verifyRemaining, Action dispatching, CancellationToken token)
    {
        var snapshot = RemovalSnapshot.Decode(approved, intent, receipt);
        await ReadDeploymentAsync(client, intent, receipt, maintenance,
            [new(intent.Namespace, "Deployment", intent.Name, receipt.Uid), target], token, verifyRemaining, snapshot, approved);
        await progress.DeleteNetworkAsync(client, role, target, dispatching, token);
    }

    private static async Task<(DurableActionPayload Proof, string Version)> ReadDeploymentAsync(k8s.Kubernetes client,
        DeploymentIntent intent, DeploymentReceipt receipt, WorkloadMaintenanceBaseline? maintenance,
        WorkloadObjectTarget[] targets, CancellationToken token, Func<CancellationToken, Task>? verifyDependencies,
        RemovalSnapshot? snapshot = null, DurableActionPayload? approved = null)
    {
        if (targets.Where(item => item.Kind == "Deployment").ToArray() is not [var deployment] ||
            deployment != new WorkloadObjectTarget(intent.Namespace, "Deployment", intent.Name, receipt.Uid) ||
            targets.Any(item => item.Scope != intent.Namespace)) throw Invalid();
        var uid = await ReplacementPreflight.RequireProviderAsync(client, intent.Namespace, intent.Name, token);
        if (snapshot is not null && snapshot.NamespaceUid != uid) throw Invalid();
        foreach (var target in targets)
        {
            var (group, resource) = Resource(target);
            await ReplacementPreflight.RequireAccessAsync(client, intent.Namespace, "delete", group, resource, target.Name, token);
        }
        var (actual, current) = await DeploymentObjects.ReadAdoptionAsync(client, intent.Name, intent.Namespace,
            intent.Target.Container, token, fullPreimage: true);
        if (actual is not { ApiVersion: "apps/v1", Kind: "Deployment" }) throw Invalid();
        var proof = RemovalSnapshot.Capture(current, uid, intent, receipt, maintenance);
        if (approved is not null && proof != approved) throw Invalid();
        if (verifyDependencies is not null) await verifyDependencies(token);
        if (uid != await ReplacementPreflight.NamespaceUidAsync(client, intent.Namespace, null, token)) throw Invalid();
        if (string.IsNullOrWhiteSpace(actual.Metadata?.ResourceVersion)) throw Invalid();
        return (proof, actual.Metadata.ResourceVersion);
    }

    internal static (string Group, string Resource) Resource(WorkloadObjectTarget target) => target.Kind switch
    {
        "Deployment" => ("apps", "deployments"),
        "Service" => ("", "services"),
        "Ingress" => ("networking.k8s.io", "ingresses"),
        "ServiceAccount" => ("", "serviceaccounts"),
        _ => throw Invalid()
    };

    private static InvalidDataException Invalid() => new("Retiring Deployment identity unavailable.");
}
