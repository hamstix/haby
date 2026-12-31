using System.Net;
using System.Text.Json;
using Haby.Application;
using k8s;
using k8s.Autorest;

namespace Haby.Kubernetes;

// Only for an already dispatched operation. The caller supplies the approved
// target and authenticated client. Absence never authorizes a new dispatch.
internal static class RemovalVacancy
{
    internal static async Task<bool> ObservedAsync(k8s.Kubernetes client, WorkloadObjectTarget target,
        string namespaceUid, CancellationToken token)
    {
        if (await ReplacementPreflight.NamespaceUidAsync(client, target.Scope, null, token) != namespaceUid) return false;
        try
        {
            switch (target.Kind)
            {
                case "Service":
                    await client.CoreV1.ReadNamespacedServiceAsync(target.Name, target.Scope, cancellationToken: token);
                    break;
                case "Ingress":
                    await client.NetworkingV1.ReadNamespacedIngressAsync(target.Name, target.Scope, cancellationToken: token);
                    break;
                case "ServiceAccount":
                    await client.CoreV1.ReadNamespacedServiceAccountAsync(target.Name, target.Scope, cancellationToken: token);
                    break;
                case "Deployment":
                    await client.AppsV1.ReadNamespacedDeploymentAsync(target.Name, target.Scope, cancellationToken: token);
                    break;
                default:
                    throw new InvalidDataException("Unknown retirement target.");
            }
            return false;
        }
        catch (HttpOperationException error)
        {
            if (!Missing(error, target)) return false;
        }
        return await ReplacementPreflight.NamespaceUidAsync(client, target.Scope, null, token) == namespaceUid;
    }

    internal static bool Missing(HttpOperationException error, WorkloadObjectTarget target) =>
        error.Response?.StatusCode == HttpStatusCode.NotFound &&
        error.Response.Content is { Length: > 0 and <= 32768 } body && NamedStatus(body, target);

    private static bool NamedStatus(string body, WorkloadObjectTarget target)
    {
        try
        {
            using var json = JsonDocument.Parse(body, new() { AllowDuplicateProperties = false });
            var status = json.RootElement;
            var details = status.GetProperty("details"u8);
            var (group, resource) = RemovalPreflight.Resource(target);
            return status.GetProperty("kind"u8).GetString() == "Status" &&
                status.GetProperty("apiVersion"u8).GetString() == "v1" &&
                status.GetProperty("status"u8).GetString() == "Failure" &&
                status.GetProperty("reason"u8).GetString() == "NotFound" &&
                status.GetProperty("code"u8).TryGetInt32(out var code) && code == 404 &&
                details.GetProperty("name"u8).GetString() == target.Name &&
                details.GetProperty("kind"u8).GetString() == resource &&
                (details.TryGetProperty("group"u8, out var actual) ? actual.GetString() : "") == group &&
                (!details.TryGetProperty("uid"u8, out var uid) || uid.GetString() == target.Identity);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        { return false; }
    }
}
