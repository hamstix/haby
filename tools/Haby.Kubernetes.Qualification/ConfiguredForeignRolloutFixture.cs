using System.Text.Json.Nodes;
using Haby.Kubernetes;
using k8s.Models;

internal static class ConfiguredForeignRolloutFixture
{
    private const string ForeignAnnotation = "qualification.example/foreign";
    private const string ForeignName = "foreign";
    private static readonly string[] ForeignCommand = ["/bin/sh", "-c", "sleep 3600"];

    internal static JsonArray Pause(V1Deployment current, DeploymentIntent prior, DeploymentReceipt receipt, string image)
    {
        RequireProjection(current, prior, receipt, paused: false);
        if (current.Metadata.Annotations.ContainsKey(ForeignAnnotation) ||
            current.Spec.Template.Spec.Containers.Any(x => x.Name == ForeignName))
            throw new InvalidOperationException("Foreign fixture fields already exist.");

        return new JsonArray(
            Operation("test", "/metadata/uid", JsonValue.Create(receipt.Uid)),
            Operation("test", "/metadata/resourceVersion", JsonValue.Create(current.Metadata.ResourceVersion)),
            Operation("add", "/spec/paused", JsonValue.Create(true)),
            Operation("add", "/metadata/annotations/" + DeploymentObjects.Pointer(ForeignAnnotation), JsonValue.Create("retained")),
            Operation("add", "/spec/template/spec/containers/0",
                new JsonObject { ["name"] = ForeignName, ["image"] = image, ["command"] = new JsonArray(ForeignCommand.Select(x => JsonValue.Create(x)).ToArray()) }));
    }

    internal static JsonArray Resume(V1Deployment current, DeploymentIntent target, DeploymentReceipt receipt, string image)
    {
        RequireTarget(current, target, receipt, image, paused: true);
        return new JsonArray(
            Operation("test", "/metadata/uid", JsonValue.Create(receipt.Uid)),
            Operation("test", "/metadata/resourceVersion", JsonValue.Create(current.Metadata.ResourceVersion)),
            Operation("test", "/spec/paused", JsonValue.Create(true)),
            Operation("replace", "/spec/paused", JsonValue.Create(false)));
    }

    internal static void RequireTarget(V1Deployment current, DeploymentIntent target, DeploymentReceipt receipt, string image, bool paused)
    {
        RequireProjection(current, target, receipt, paused);
        var containers = current.Spec.Template.Spec.Containers;
        if (!current.Metadata.Annotations.TryGetValue(ForeignAnnotation, out var value) || value != "retained" ||
            containers[0].Name != ForeignName || containers[0].Image != image ||
            containers[0].Command?.SequenceEqual(ForeignCommand) != true ||
            containers.Single(x => x.Name == target.Target.Container).ImagePullPolicy is null)
            throw new InvalidOperationException("Foreign fixture projection changed.");
    }

    private static void RequireProjection(V1Deployment current, DeploymentIntent intent, DeploymentReceipt saved, bool paused)
    {
        if (current.Metadata.Uid != saved.Uid || current.Metadata.DeletionTimestamp is not null ||
            string.IsNullOrEmpty(current.Metadata.ResourceVersion) || (current.Spec.Paused == true) != paused)
            throw new InvalidOperationException("Exact fixture Deployment precondition failed.");
        var actual = DeploymentObjects.Receipt(DeploymentObjects.Read(current), intent, saved.Source);
        if (actual.KubernetesGeneration < saved.KubernetesGeneration ||
            DeploymentIntents.Encode(actual with { KubernetesGeneration = saved.KubernetesGeneration }) != DeploymentIntents.Encode(saved))
            throw new InvalidOperationException("Exact fixture receipt projection changed.");
    }

    private static JsonObject Operation(string operation, string path, JsonNode? value) =>
        new() { ["op"] = operation, ["path"] = path, ["value"] = value };
}
