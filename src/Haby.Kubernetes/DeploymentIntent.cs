using Haby.Application;
using System.Collections.Immutable;
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using System.Text;
using System.Text.RegularExpressions;
using Haby.Kubernetes.Contracts;
using Haby.Configuration.Contracts;

namespace Haby.Kubernetes;

/// <summary>Exact non-secret authority selected by the trusted caller, never inferred from an endpoint.</summary>
public sealed record KubernetesBinding(string Environment, string Provider, long Configuration, string Implementation);
public sealed record DeploymentProjection(string Container, string Image, int Replicas, string Strategy,
    string? MaxSurge, string? MaxUnavailable, int MinReadySeconds, int ProgressDeadlineSeconds,
    ImmutableSortedDictionary<string, string> NodeSelector, ImmutableArray<string> ImagePullSecrets, ImmutableSortedDictionary<string, ContainerPort> Ports, Probes Probes, DeploymentRuntime? Runtime = null, ResourceRequirements? Resources = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AdoptedSelector = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AdoptedAccount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DeploymentPodInputs? PodInputs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkloadSelection? Selection = null);
public sealed record DeploymentRuntime(string ServiceAccount, string ServiceAccountUid, string Audience, string Bootstrap);
public sealed record DeploymentIntent(int Format, KubernetesBinding Binding, string Component, string Workload,
    string Placement, int PlacementRevision, string Namespace, string Name, Guid Owner, Guid ManagedWorkload,
    long TargetGeneration, Guid Operation, DeploymentProjection Target, string? ExpectedUid,
    DeploymentProjection? LastConfirmed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RemovedSelectedDocument = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AddedSelectedDocument = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AdoptsObject = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImmutableSortedDictionary<string, string>? CreateSelector = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? StopReference = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PreviousSuspended = false);
public enum ConfirmationSource { Response = 1, Observation = 2 }
public sealed record DeploymentReceipt(int Format, KubernetesBinding Binding, string Namespace, string Name,
    Guid Owner, Guid ManagedWorkload, long TargetGeneration, Guid Operation, string Uid, long KubernetesGeneration,
    DeploymentProjection Projection, ConfirmationSource Source,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? StopReference = null);
public enum KernelOutcome { Confirmed, Refused, Conflict, Uncertain, CanceledBeforeDispatch, ObservationUnavailable, NotConfirmed }
/// <summary>Finite value-free diagnostics; never includes SDK exceptions or raw API responses.</summary>
public sealed record KernelResult(KernelOutcome Outcome, string Code, int WriteDispatches, DeploymentReceipt? Receipt = null);

public static class DeploymentIntents
{
    public const string OwnerKey = "haby.dev/owner";
    public const string ManagedKey = "haby.dev/managed-workload";
    public const string OperationKey = "haby.dev/write-operation";
    public const string GenerationKey = "haby.dev/target-generation";
    internal static readonly string[] Reserved = [OwnerKey, ManagedKey, OperationKey, GenerationKey];

    /// <summary>Pure preparation; refuses unsupported effective defaults as well as explicit requests.</summary>
    public static DeploymentIntent Prepare(EffectiveWorkload workload, Guid owner, Guid managedWorkload,
        long generation, Guid operation, DeploymentReceipt? previous = null, DeploymentRuntime? runtime = null) =>
        PrepareWithSelection(workload, owner, managedWorkload, generation, operation, previous, runtime, null);

    internal static DeploymentIntent PrepareWithSelection(EffectiveWorkload workload, Guid owner, Guid managedWorkload,
        long generation, Guid operation, DeploymentReceipt? previous, DeploymentRuntime? runtime, CorrectiveSelectionDelta? selection,
        KubernetesAdoptionProof? acquisition = null, bool retainedDependencies = false, WorkloadMaintenanceBaseline? maintenance = null,
        bool supersedesScale = false)
    {
        ValidatePreparation(workload, acquisition is not null || retainedDependencies);
        Need(workload.Declaration.Documents.IsEmpty == (runtime is null), "runtime-preparation-required");
        if (runtime is not null)
        {
            var bootstrap = RuntimeBootstrapCodec.Decode(runtime.Bootstrap);
            Need(runtime.ServiceAccount == workload.Objects.Single(x => x.Kind == "ServiceAccount").Name &&
                bootstrap.Documents.Keys.SequenceEqual(workload.Declaration.Documents.Select(x => x.Value).Order(StringComparer.Ordinal)) &&
                bootstrap.Delivery == workload.Placement.Declaration.RuntimeConfiguration, "runtime-preparation-mismatch");
        }
        var d = workload.Declaration; var p = workload.Placement;
        var obj = workload.Objects[0]; var provider = workload.Provider;
        var binding = new KubernetesBinding(provider.Environment.ToString()!, provider.Instance.ToString(),
            provider.Configuration.Value, provider.Implementation.Value);
        var target = ProjectionFor(workload) with
        {
            Runtime = runtime,
            AdoptedSelector = previous?.Projection.AdoptedSelector ?? acquisition?.Target.Selector,
            AdoptedAccount = previous?.Projection.AdoptedAccount ?? (acquisition?.Target.Selector is null ? null : acquisition.Target.Account)
        };
        if (previous is not null)
        {
            Validate(previous);
            Need(previous.Binding == binding && previous.Namespace == obj.Namespace && previous.Name == obj.Name &&
                previous.Owner == owner && previous.ManagedWorkload == managedWorkload && previous.Projection.Container == target.Container,
                "immutable-identity");
        }
        Need(!supersedesScale || maintenance is { StopReference: null, EffectiveReplicas: > 0 }, "maintenance-baseline");
        if (maintenance is not null)
        {
            Need(maintenance.Valid && previous is not null && previous.Uid == maintenance.Uid && maintenance.Generation < generation &&
                (maintenance.EffectiveReplicas > 0 || maintenance.StopReference is not null), "maintenance-baseline");
            if (!supersedesScale) target = target with { Replicas = maintenance.EffectiveReplicas };
        }
        var baseline = previous is null || maintenance is null ? previous?.Projection : previous.Projection with { Replicas = maintenance.EffectiveReplicas };
        var intent = new DeploymentIntent(4, binding, workload.Input.Component.Value, workload.Input.Id.Value,
            p.Declaration.Reference.Name.Value, p.Declaration.Reference.Revision, obj.Namespace, obj.Name, owner,
            managedWorkload, generation, operation, target, previous?.Uid, baseline, RemovedSelectedDocument: selection?.Removed,
            AddedSelectedDocument: selection?.Added, CreateSelector: acquisition?.SelectorLabels, StopReference: maintenance?.StopReference,
            PreviousSuspended: baseline?.Replicas == 0);
        Validate(intent); return intent;
    }

    internal static DeploymentProjection ProjectionFor(EffectiveWorkload workload)
    {
        var d = workload.Declaration; var s = workload.Settings; var p = workload.Placement;
        if (!d.Documents.IsEmpty)
        {
            Need(d.Documents.Length <= 64 && p.Declaration.RuntimeConfiguration is not null, "runtime-delivery-required");
            Need(!d.Environment.ContainsKey(RuntimeBootstrap.Variable) && !d.Volumes.ContainsKey("haby-runtime-token") &&
                !d.Mounts.Any(x => x.MountPath == "/var/run/haby/runtime" || x.MountPath.StartsWith("/var/run/haby/runtime/", StringComparison.Ordinal) ||
                    "/var/run/haby/runtime".StartsWith(x.MountPath + "/", StringComparison.Ordinal)), "runtime-collision");
        }
        var strategy = s.Strategy ?? new RolloutStrategy("RollingUpdate", new(25, true), new(25, true));
        string? Bound(RolloutBound? b) => b is null ? null : b.Value.ToString(CultureInfo.InvariantCulture) + (b.Percent ? "%" : "");
        return new DeploymentProjection(d.ContainerName, workload.ImageReference, s.Replicas ?? 1, strategy.Type,
            Bound(strategy.MaxSurge), Bound(strategy.MaxUnavailable), s.MinReadySeconds ?? 0, s.RolloutSeconds ?? 600,
            p.Declaration.NodeSelector.ToImmutableSortedDictionary(StringComparer.Ordinal), p.Declaration.ImagePullSecrets.Order(StringComparer.Ordinal).ToImmutableArray(), workload.Ports.ToImmutableSortedDictionary(StringComparer.Ordinal), workload.Probes, Resources: s.Resources,
            PodInputs: DeploymentPodInputs.From(d), Selection: d.Selection);
    }

    // Validates every supported effective field while deliberately granting no write intent.
    internal static void ValidatePreparation(EffectiveWorkload workload, bool acquiredDependencies = false)
    {
        var d = workload.Declaration; var s = workload.Settings; var p = workload.Placement;
        Projection(ProjectionFor(workload));
        if (!acquiredDependencies)
        {
            Need(d.Services is null ? d.Routes.IsEmpty && s.Service != true && s.HeadlessService != true && s.Ingress?.Enabled != true :
                workload.Services.IsEmpty && workload.Ingresses.IsEmpty, "unsupported-fields");
            Need(workload.Objects.Length == (d.Documents.IsEmpty ? 1 : 2), "unsupported-objects");
        }
        if (!d.Documents.IsEmpty)
        {
            var account = workload.Objects.Single(x => x.Kind == "ServiceAccount");
            Need(account.Group == "" && account.Kind == "ServiceAccount" && account.Provider == workload.Provider.Instance &&
                account.Namespace == p.Declaration.Namespace, "unsupported-objects");
        }
        var obj = workload.Objects[0]; var provider = workload.Provider;
        Need(obj.Group == "apps" && obj.Kind == "Deployment" && obj.Provider == provider.Instance &&
            obj.Namespace == p.Declaration.Namespace && p.Provider == provider.Instance && p.Configuration == provider.Configuration &&
            p.Implementation == provider.Implementation && p.Environment == provider.Environment && p.Alias == provider.Alias &&
            provider.Input == workload.Input, "exact-input");
    }

    public static string Encode(DeploymentIntent intent) { Validate(intent); return JsonSerializer.Serialize(intent, KernelJson.Default.DeploymentIntent); }
    public static DeploymentIntent Decode(string json)
    {
        Need(json is { Length: > 0 and <= 1_048_576 }, "intent-format");
        try { var value = JsonSerializer.Deserialize(json, KernelJson.Default.DeploymentIntent); Need(value is not null, "intent-format"); Validate(value!); return value!; }
        catch (JsonException) { throw new WorkloadContractException("intent-format"); }
        catch (ArgumentException) { throw new WorkloadContractException("intent-format"); }
    }
    public static string Encode(DeploymentReceipt receipt) { Validate(receipt); return JsonSerializer.Serialize(receipt, KernelJson.Default.DeploymentReceipt); }
    public static DeploymentReceipt DecodeReceipt(string json)
    {
        Need(json is { Length: > 0 and <= 1_048_576 }, "receipt-format");
        try { var value = JsonSerializer.Deserialize(json, KernelJson.Default.DeploymentReceipt); Need(value is not null, "receipt-format"); Validate(value!); return value!; }
        catch (JsonException) { throw new WorkloadContractException("receipt-format"); }
        catch (ArgumentException) { throw new WorkloadContractException("receipt-format"); }
    }
    internal static void Validate(DeploymentIntent i)
    {
        Need(i is { Format: 4, Binding: not null, Target: not null } && i.Owner != Guid.Empty && i.ManagedWorkload != Guid.Empty &&
            i.Operation != Guid.Empty && i.TargetGeneration > 0 && i.PlacementRevision > 0, "intent-format");
        Binding(i.Binding); Name(i.Namespace); Name(i.Name); Name(i.Component); Name(i.Workload); Name(i.Placement);
        Need(i.Namespace.Length <= 63 && !i.Namespace.Contains('.'), "namespace");
        Need(i.StopReference != Guid.Empty && (i.StopReference is null ? i.Target.Replicas > 0 : i.Target.Replicas == 0 && i.ExpectedUid is not null && !i.AdoptsObject) &&
            (!i.PreviousSuspended || i.LastConfirmed is { Replicas: 0 } && i.ExpectedUid is not null && !i.AdoptsObject), "intent-suspension");
        Projection(i.Target, i.StopReference is not null); Need((i.ExpectedUid is null) == (i.LastConfirmed is null), "intent-update-pair");
        if (i.CreateSelector is { } selector)
            Need(i.ExpectedUid is null && selector is { Count: > 0 and <= 64 } &&
                selector.Keys.All(key => !Reserved.Contains(key)) &&
                KubernetesAdoptionPlanning.SelectorHash(selector) == i.Target.AdoptedSelector, "create-selector");
        else
            Need(i.Target.AdoptedSelector is null || i.ExpectedUid is not null, "adopted-uid");
        if (i.AdoptsObject)
            Need(i.Target.AdoptedSelector is not null &&
                i.LastConfirmed is { Runtime: null } &&
                (i.Target.Runtime is not null || i.Target.AdoptedAccount == i.LastConfirmed.AdoptedAccount), "adoption-transition");
        if ((i.RemovedSelectedDocument ?? i.AddedSelectedDocument) is { } changedDocument)
        {
            Name(changedDocument);
            Need(i.RemovedSelectedDocument is null || i.AddedSelectedDocument is null, "immutable-runtime-identity");
            Need(i.LastConfirmed?.Runtime is not null && i.Target.Runtime is not null, "immutable-runtime-identity");
        }
        if (i.LastConfirmed is not null)
        {
            Text(i.ExpectedUid!, 128); Projection(i.LastConfirmed, i.AdoptsObject || i.PreviousSuspended);
            var before = i.LastConfirmed.PodInputs;
            var after = i.Target.PodInputs;
            Need((before?.Volumes.AsEnumerable() ?? []).SequenceEqual(after?.Volumes.AsEnumerable() ?? []) &&
                (before?.Mounts.AsEnumerable() ?? []).SequenceEqual(after?.Mounts.AsEnumerable() ?? []) &&
                (!i.AdoptsObject || (before?.Environment.AsEnumerable() ?? []).SequenceEqual(after?.Environment.AsEnumerable() ?? [])),
                "immutable-pod-inputs");
            if (i.Target.AdoptedSelector is null)
                Need((i.LastConfirmed.Selection?.Selector?.AsEnumerable() ?? []).SequenceEqual(i.Target.Selection?.Selector?.AsEnumerable() ?? []),
                    "immutable-selector");
            Need(i.LastConfirmed.Container == i.Target.Container && i.LastConfirmed.AdoptedSelector == i.Target.AdoptedSelector &&
                (i.AdoptsObject || i.LastConfirmed.AdoptedAccount == i.Target.AdoptedAccount), "immutable-container");
            Need(i.AdoptsObject || (i.LastConfirmed.Runtime is null) == (i.Target.Runtime is null), "immutable-runtime-mode");
            if (i.LastConfirmed.Runtime is { } prior && i.Target.Runtime is { } next)
            {
                var oldBootstrap = RuntimeBootstrapCodec.Decode(prior.Bootstrap);
                var newBootstrap = RuntimeBootstrapCodec.Decode(next.Bootstrap);
                Need(prior.ServiceAccount == next.ServiceAccount && prior.ServiceAccountUid == next.ServiceAccountUid && prior.Audience == next.Audience &&
                    oldBootstrap.BindingId == newBootstrap.BindingId && oldBootstrap.ProjectedTokenPath == newBootstrap.ProjectedTokenPath &&
                    oldBootstrap.Delivery == newBootstrap.Delivery && SelectionMatches(i, oldBootstrap, newBootstrap), "immutable-runtime-identity");
            }
        }
    }
    private static bool SelectionMatches(DeploymentIntent intent, RuntimeBootstrap previous, RuntimeBootstrap target)
    {
        if (intent.RemovedSelectedDocument is { } removed)
            return previous.Documents.ContainsKey(removed) && target.Documents.Count > 0 &&
                previous.Documents.Keys.Where(x => x != removed).SequenceEqual(target.Documents.Keys);
        if (intent.AddedSelectedDocument is { } added)
            return previous.Documents.Count > 0 && target.Documents.ContainsKey(added) &&
                previous.Documents.Keys.SequenceEqual(target.Documents.Keys.Where(x => x != added));
        return previous.Documents.Keys.SequenceEqual(target.Documents.Keys);
    }

    internal static void Validate(DeploymentReceipt r)
    {
        Need(r is { Format: 4, Binding: not null, Projection: not null } && r.Owner != Guid.Empty && r.ManagedWorkload != Guid.Empty &&
            r.Operation != Guid.Empty && r.TargetGeneration > 0 && r.KubernetesGeneration > 0 && Enum.IsDefined(r.Source), "receipt-format");
        Binding(r.Binding); Name(r.Namespace); Name(r.Name); Text(r.Uid, 128);
        Need(r.StopReference != Guid.Empty && (r.StopReference is null ? r.Projection.Replicas > 0 : r.Projection.Replicas == 0), "receipt-suspension");
        Projection(r.Projection, r.StopReference is not null);
    }
    internal static void Binding(KubernetesBinding b)
    {
        Need(b is not null && Guid.TryParse(b.Environment, out var e) && e != Guid.Empty && Guid.TryParse(b.Provider, out var p) && p != Guid.Empty && b.Configuration > 0, "binding");
        _ = Haby.Domain.EnvironmentRecordId.Parse(b.Environment); _ = Haby.Domain.ProviderInstanceId.Parse(b.Provider);
        Text(b.Implementation, 128);
    }
    internal static void Projection(DeploymentProjection p, bool adoptionBaseline = false)
    {
        Need(p is not null && p.NodeSelector is not null && !p.ImagePullSecrets.IsDefault, "projection");
        if (p.Selection?.Selector is { } requested && p.AdoptedSelector is not null)
            Need(KubernetesAdoptionPlanning.SelectorHash(requested) == p.AdoptedSelector, "immutable-selector");
        Need(p.NodeSelector.Count <= 256 && p.ImagePullSecrets.Length <= 256, "projection-size");
        DeploymentResources.Validate(p.Resources);
        Name(p.Container); Text(p.Image, 512); Need(!p.Image.Any(char.IsWhiteSpace), "image");
        // Reuse the current portable image/container grammar; a reloaded intent cannot bypass it.
        var shape = DeploymentPortsAndProbes.Declaration(p);
        foreach (var (name, value) in DeploymentPodInputs.Declaration(p.PodInputs))
            shape[name] = value!.DeepClone();
        var declaration = KubernetesContract.DecodeWorkload(Encoding.UTF8.GetBytes(shape.ToJsonString()));
        KubernetesContract.ValidateReferences(declaration.Ports, declaration.Probes, declaration.Routes);
        Need(p.Replicas >= (adoptionBaseline ? 0 : 1) && p.Replicas <= 10000 && p.MinReadySeconds is >= 0 and <= 3600 && p.ProgressDeadlineSeconds <= 86400 && p.ProgressDeadlineSeconds > p.MinReadySeconds &&
            (p.Strategy == "Recreate" && p.MaxSurge is null && p.MaxUnavailable is null ||
             p.Strategy == "RollingUpdate" && ValidBound(p.MaxSurge) && ValidBound(p.MaxUnavailable) && (p.MaxSurge != "0" && p.MaxSurge != "0%" || p.MaxUnavailable != "0" && p.MaxUnavailable != "0%")), "projection-settings");
        foreach (var (k, v) in p.NodeSelector) { Need(!Reserved.Contains(k), "reserved-key"); Text(k, 253); Need(v is not null && v.Length <= 63 && !v.Any(char.IsControl), "node-selector"); }
        foreach (var n in p.ImagePullSecrets) Name(n);
        Need((p.AdoptedSelector is null) == (p.AdoptedAccount is null), "adopted-projection");
        if (p.AdoptedSelector is { } adoptedSelector)
        {
            Need(adoptedSelector.Length == 64 && adoptedSelector.All(char.IsAsciiHexDigit), "adopted-selector");
            Name(p.AdoptedAccount!);
            Need(p.Runtime is null || p.Runtime.ServiceAccount == p.AdoptedAccount, "adopted-account");
        }
        if (p.Runtime is { } runtime)
        {
            Name(runtime.ServiceAccount); Text(runtime.ServiceAccountUid, 128); Text(runtime.Audience, 256);
            var bootstrap = RuntimeBootstrapCodec.Decode(runtime.Bootstrap);
            Need(RuntimeBootstrapCodec.Encode(bootstrap) == runtime.Bootstrap && runtime.Audience.StartsWith("urn:haby:", StringComparison.Ordinal), "runtime-projection");
        }
        Need(p.ImagePullSecrets.Distinct(StringComparer.Ordinal).Count() == p.ImagePullSecrets.Length, "duplicate-key");
        var selector = new JsonObject(); foreach (var (key, value) in p.NodeSelector) selector[key] = value;
        var pulls = new JsonArray(); foreach (var name in p.ImagePullSecrets) pulls.Add(name);
        KubernetesContract.DecodePlacement(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["apiVersion"] = "haby.dev/v1alpha1",
            ["kind"] = "KubernetesPlacement",
            ["metadata"] = new JsonObject { ["name"] = "kernel", ["revision"] = 1 },
            ["spec"] = new JsonObject { ["namespace"] = "kernel", ["nodeSelector"] = selector, ["imagePullSecrets"] = pulls }
        }.ToJsonString()));
    }
    private static bool ValidBound(string? s) => s is not null && Regex.IsMatch(s, "\\A(0|[1-9][0-9]*)(%)?\\z", RegexOptions.CultureInvariant) &&
        int.TryParse(s.TrimEnd('%'), out var value) && value >= 0 && (!s.EndsWith('%') || value <= 100);
    internal static void Name(string s) => Need(s is not null && s.Length <= 253 && s.Split('.').All(part =>
        Regex.IsMatch(part, "\\A[a-z0-9]([a-z0-9-]*[a-z0-9])?\\z", RegexOptions.CultureInvariant)), "name");
    internal static void Text(string s, int max) => Need(!string.IsNullOrWhiteSpace(s) && s.Length <= max && !s.Any(char.IsControl), "value");
    internal static void Need([DoesNotReturnIf(false)] bool condition, string code) { if (!condition) throw new WorkloadContractException(code); }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DeploymentIntent))]
[JsonSerializable(typeof(DeploymentReceipt))]
internal partial class KernelJson : JsonSerializerContext;
