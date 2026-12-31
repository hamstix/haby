using System.Collections.Immutable;
using Haby.Application;
using Haby.Kubernetes.Contracts;
using k8s;
using k8s.Models;

namespace Haby.Kubernetes;

internal sealed record ReplacementTarget(string Endpoint, string Assignment);
internal sealed record ReplacementDependency(string Kind, string Name, string Uid, string Version);
internal sealed record ReplacementInput(string Name, string Source, ObjectKey? Reference);
internal sealed record ReplacementEvidence(ReplacementTarget Target, string Alias, string NamespaceUid, string ResourceVersion,
    ImmutableSortedDictionary<string, string> OldSelector, ImmutableSortedDictionary<string, string> OldLabels,
    ImmutableSortedDictionary<string, string> OldPodLabels, ReplacementDependency[] Dependencies,
    ReplacementInput[] Environment, ImmutableSortedDictionary<string, ExistingVolume> Volumes, VolumeMount[] Mounts,
    ImmutableSortedDictionary<string, string> NodeSelector, string[] PullSecrets, ResourceRequirements? Resources,
    Probes Probes, OperationalSettings Overrides, string[] Limitations);

internal static class ReplacementPreflight
{
    internal static async Task<ReplacementEvidence> CheckAsync(k8s.Kubernetes client, ReplacementTarget target, EffectiveWorkload workload,
        V1Deployment deployment, KubernetesAdoptionProof proof, CancellationToken token)
    {
        if (target.Assignment is not ("component" or "application" or "environment" or "named") ||
            deployment.Metadata.ResourceVersion is not { Length: > 0 and <= 128 } version ||
            version.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.')) ||
            deployment.Metadata.Annotations?.Keys.Any(k => k != "deployment.kubernetes.io/revision") == true)
            throw new InvalidDataException("Replacement identity unavailable.");
        var scope = proof.Namespace;
        var ns = await VerifyAccessAsync(client, proof, token);
        var dependencies = await DependenciesAsync(client, workload, token);
        var projection = DeploymentIntents.ProjectionFor(workload);
        var environment = workload.Declaration.Environment.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(pair =>
            pair.Value switch
            {
                EnvironmentValue.Literal => new ReplacementInput(pair.Key, "literal-redacted", null),
                EnvironmentValue.ConfigMap map => new(pair.Key, "configMap", map.Reference),
                EnvironmentValue.Secret secret => new(pair.Key, "secret-unverified", secret.Reference),
                _ => throw new InvalidDataException("Unknown environment input.")
            }).ToArray();
        return new(target, workload.Provider.Alias.Value, ns, version, Labels(deployment.Spec.Selector.MatchLabels),
            Labels(deployment.Metadata.Labels), Labels(deployment.Spec.Template.Metadata.Labels), dependencies, environment,
            workload.Declaration.Volumes.ToImmutableSortedDictionary(StringComparer.Ordinal), workload.Declaration.Mounts.ToArray(),
            projection.NodeSelector, projection.ImagePullSecrets.ToArray(), projection.Resources, projection.Probes, workload.Declaration.Overrides,
            ["downtime", "new-deployment-uid", "services-may-have-no-endpoints", "secret-objects-and-keys-unverified",
             "occupied-name-prevents-create-preview", "admission-scheduling-image-pull-volume-attachment-and-readiness-not-guaranteed"]);

        static ImmutableSortedDictionary<string, string> Labels(IDictionary<string, string>? labels)
        {
            if (labels?.Count > 64 || labels?.Any(p => p.Key.Length > 317 || p.Value.Length > 63 ||
                p.Key.Any(char.IsControl) || p.Value.Any(char.IsControl)) == true)
                throw new InvalidDataException("Replacement labels unavailable.");
            return (labels ?? new Dictionary<string, string>()).ToImmutableSortedDictionary(StringComparer.Ordinal);
        }
    }

    internal static async Task<ObservedWorkloadAcquisition> ObserveProgressAsync(k8s.Kubernetes client, ReplacementProgress progress,
        CancellationToken token)
    {
        try
        {
            var context = progress.Context with { AdoptionReceipts = progress.Receipts };
            var proof = InternalAdoptionTakeoverAction.Proof(context);
            var member = context.Inputs.Acquisitions.WorkloadAdoption!.RequireMember(context.Subject).Member;
            var target = proof.Objects.Single(item => item.Role == "deployment");
            var deleted = progress.Receipts.ContainsKey(WorkloadAdoptionAction.Delete);
            var completed = progress.Receipts.TryGetValue("target", out var receipt);
            if (proof.Replacement is not null)
            {
                if (completed) await VerifyRecoveryAsync(client, context, null, token);
                else await RecheckAsync(client, context, proof, !deleted, token);
            }
            var workload = InternalDeploymentAction.Resolve(context);
            if (completed)
            {
                var current = await client.AppsV1.ReadNamespacedDeploymentAsync(target.Name, proof.Namespace, cancellationToken: token);
                var confirmed = DeploymentIntents.DecodeReceipt(receipt!);
                var intent = InternalDeploymentAction.AdoptionIntent(context, workload, InternalDeploymentAction.PrepareRuntime(context, workload));
                var body = DeploymentObjects.Read(current);
                if (proof.Replacement is not null) DeploymentPodInputs.RequireRecreatedTemplate(body, intent.Target);
                var observed = DeploymentObjects.Receipt(body, intent, confirmed.Source);
                if (observed.Uid != confirmed.Uid || observed.KubernetesGeneration != confirmed.KubernetesGeneration)
                    throw new InvalidDataException("A previously confirmed Deployment changed.");
            }
            else if (target.Action == AdoptionObjectAction.Adopt)
            {
                var (actual, body) = await DeploymentObjects.ReadAdoptionAsync(client, target.Name, proof.Namespace,
                    workload.Declaration.ContainerName, token);
                if (KubernetesAdoptionPlanning.Identity(actual.Metadata, proof.Namespace, target.Name, target.Role, target.Group, target.Kind) != target ||
                    KubernetesAdoptionPlanning.ReadBaseline(workload, actual, body, proof.Baseline!.Selector!,
                        DeploymentIntents.ProjectionFor(workload)) != proof.Baseline)
                    throw new InvalidDataException("Pending Deployment differs.");
            }
            var selection = await KubernetesAdoptionObjects.ConfirmDependenciesAsync(client, context, token,
                requireVacancy: !completed && (deleted || target.Action == AdoptionObjectAction.Create), partial: true);
            return new(member, context.Adoption!, selection);
        }
        catch (Exception error) when (error is k8s.Autorest.HttpOperationException or HttpRequestException or
            InvalidOperationException or ArgumentException or System.Text.Json.JsonException or NullReferenceException)
        { throw new InvalidDataException("Replacement progress unavailable."); }
    }

    internal static async Task RecheckAsync(k8s.Kubernetes client, InternalActionContext context,
        KubernetesAdoptionProof proof, bool requireOriginal, CancellationToken token)
    {
        var old = proof.Replacement ?? throw new InvalidDataException("Missing reviewed replacement proof.");
        var configuration = new KubernetesProviderConfigurationCodec().DecodeTyped(context.Configuration.PayloadJson);
        var workload = InternalDeploymentAction.Resolve(context);
        if (configuration.Tls.Mode == KubernetesTlsMode.Insecure || configuration.Endpoint.AbsoluteUri != old.Target.Endpoint ||
            await VerifyAccessAsync(client, proof, token) != old.NamespaceUid ||
            !(await DependenciesAsync(client, workload, token)).SequenceEqual(old.Dependencies))
            throw new InvalidDataException("Replacement scope or dependencies changed.");
        if (!requireOriginal) return;
        var target = proof.Objects.Single(x => x.Role == "deployment");
        var (actual, body) = await DeploymentObjects.ReadAdoptionAsync(client, target.Name, proof.Namespace,
            workload.Declaration.ContainerName, token, fullPreimage: true);
        var projection = DeploymentIntents.ProjectionFor(workload);
        DeploymentPodInputs.RequireReplacementTemplate(body, projection);
        if (actual.Metadata.ResourceVersion != old.ResourceVersion ||
            KubernetesAdoptionPlanning.Identity(actual.Metadata, proof.Namespace, target.Name, target.Role, target.Group, target.Kind).Uid != target.Uid ||
            KubernetesAdoptionPlanning.ReadBaseline(workload, actual, body,
                KubernetesAdoptionPlanning.SelectorHash(old.OldSelector), projection) != proof.Baseline)
            throw new InvalidDataException("Replacement preimage differs.");
    }

    internal static async Task<string> VerifyAccessAsync(k8s.Kubernetes client, KubernetesAdoptionProof proof, CancellationToken token)
    {
        var scope = proof.Namespace;
        var name = proof.Objects.Single(o => o.Role == "deployment").Name;
        var uid = await RequireProviderAsync(client, scope, name, token);
        await Require("delete", "apps", "deployments", name);
        await Require("create", "apps", "deployments", "");
        foreach (var item in proof.Objects.Where(item => item.Role != "deployment"))
        {
            var resource = item.Kind switch
            {
                "Service" => "services",
                "ServiceAccount" => "serviceaccounts",
                "Ingress" => "ingresses",
                _ => throw new InvalidDataException("Unexpected adoption role.")
            };
            if (item.Action == AdoptionObjectAction.Adopt) await Require("patch", item.Group, resource, item.Name);
            else await Require("create", item.Group, resource, "");
        }
        return uid;

        Task Require(string verb, string group, string resource, string target) =>
            RequireAccessAsync(client, scope, verb, group, resource, target, token);
    }

    internal static async Task<string> RequireProviderAsync(k8s.Kubernetes client, string scope, string name, CancellationToken token)
    {
        var user = (await client.AuthenticationV1.CreateSelfSubjectReviewAsync(new V1SelfSubjectReview(), cancellationToken: token)).Status?.UserInfo;
        if (string.IsNullOrWhiteSpace(user?.Username) || user.Username == "system:anonymous" ||
            user.Groups?.Contains("system:unauthenticated") == true)
            throw new InvalidDataException("Authenticated Provider access required.");
        var uid = await NamespaceUidAsync(client, scope, null, token);
        var scaling = await client.AutoscalingV2.ListNamespacedHorizontalPodAutoscalerAsync(scope,
            limit: NamedServiceExclusivity.MaximumObjects, cancellationToken: token);
        if (!DeploymentMaintenance.HasNoAutoscaler(scaling, scope, name, NamedServiceExclusivity.MaximumObjects))
            throw new InvalidDataException("Autoscaler conflict or incomplete list.");
        return uid;
    }

    internal static async Task RequireAccessAsync(k8s.Kubernetes client, string scope, string verb, string group,
        string resource, string target, CancellationToken token)
    {
        var review = await client.AuthorizationV1.CreateSelfSubjectAccessReviewAsync(new V1SelfSubjectAccessReview
        {
            Spec = new V1SelfSubjectAccessReviewSpec
            {
                ResourceAttributes = new V1ResourceAttributes
                { Verb = verb, Group = group, Resource = resource, NamespaceProperty = scope, Name = target }
            }
        }, cancellationToken: token);
        if (review.Status?.Allowed != true || review.Status.Denied == true || !string.IsNullOrEmpty(review.Status.EvaluationError))
            throw new InvalidDataException("Provider capability denied.");
    }

    internal static async Task<string> NamespaceUidAsync(k8s.Kubernetes client, string scope, IReadinessReadAdmission? admission, CancellationToken token)
    {
        var ns = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.CoreV1.ReadNamespaceAsync(scope, cancellationToken: ct), admission, token);
        if (ns.Metadata?.Name != scope || ns.Metadata.DeletionTimestamp is not null || ns.Status?.Phase != "Active" ||
            ns.Metadata.Uid is not { Length: > 0 and <= 128 } uid)
            throw new InvalidDataException("Active namespace identity unavailable.");
        return uid;
    }

    internal static async Task VerifyRecoveryAsync(k8s.Kubernetes client, InternalActionContext context,
        IReadinessReadAdmission? admission, CancellationToken token)
    {
        var proof = InternalAdoptionTakeoverAction.Proof(context);
        var old = proof.Replacement ?? throw new InvalidDataException("Missing reviewed replacement proof.");
        var configuration = new KubernetesProviderConfigurationCodec().DecodeTyped(context.Configuration.PayloadJson);
        if (configuration.Tls.Mode == KubernetesTlsMode.Insecure || configuration.Endpoint.AbsoluteUri != old.Target.Endpoint ||
            await NamespaceUidAsync(client, proof.Namespace, admission, token) != old.NamespaceUid ||
            !(await DependenciesAsync(client, InternalDeploymentAction.Resolve(context), token, admission)).SequenceEqual(old.Dependencies))
            throw new InvalidDataException("Replacement scope or dependencies changed.");
    }

    internal static async Task<ReplacementDependency[]> DependenciesAsync(k8s.Kubernetes client, EffectiveWorkload target, CancellationToken token,
        IReadinessReadAdmission? admission = null)
    {
        var scope = target.Placement.Declaration.Namespace;
        var result = new List<ReplacementDependency>();
        var volumes = target.Declaration.Volumes;
        foreach (var name in volumes.Values.Where(v => v.Kind == "persistentVolumeClaim").Select(v => v.Name).Distinct().Order(StringComparer.Ordinal))
        {
            var claim = await KubernetesAdoptionObjects.ReadDependencyAsync(ct =>
                client.CoreV1.ReadNamespacedPersistentVolumeClaimAsync(name, scope, cancellationToken: ct), admission, token);
            if (claim.Status?.Phase != "Bound" || string.IsNullOrEmpty(claim.Spec?.VolumeName))
                throw new InvalidDataException("Bound storage required.");
            Add("persistentVolumeClaim", name, claim.Metadata);
        }
        var references = target.Declaration.Environment.Values.OfType<EnvironmentValue.ConfigMap>().Select(x => x.Reference).ToArray();
        foreach (var name in volumes.Values.Where(v => v.Kind == "configMap").Select(v => v.Name)
            .Concat(references.Select(r => r.Name)).Distinct().Order(StringComparer.Ordinal))
        {
            var map = await KubernetesAdoptionObjects.ReadDependencyAsync(ct =>
                client.CoreV1.ReadNamespacedConfigMapAsync(name, scope, cancellationToken: ct), admission, token);
            if (references.Any(r => r.Name == name && !r.Optional && map.Data?.ContainsKey(r.Key) != true) ||
                target.Declaration.Mounts.Any(m => m.SubPath is { } path && volumes[m.Volume] is { Kind: "configMap" } volume &&
                    volume.Name == name && map.Data?.ContainsKey(path) != true && map.BinaryData?.ContainsKey(path) != true))
                throw new InvalidDataException("Mandatory ConfigMap input unavailable.");
            Add("configMap", name, map.Metadata);
        }
        return result.ToArray();

        void Add(string kind, string name, V1ObjectMeta metadata)
        {
            if (metadata.Name != name || metadata.NamespaceProperty != scope || metadata.DeletionTimestamp is not null ||
                metadata.OwnerReferences is { Count: > 0 } || metadata.Uid is not { Length: > 0 and <= 128 } uid ||
                metadata.ResourceVersion is not { Length: > 0 and <= 128 } version)
                throw new InvalidDataException("Unsafe replacement dependency.");
            result.Add(new(kind, name, uid, version));
        }
    }
}
