using System.Text.Json;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal static partial class PlanningPresentation
{
    // The Native CLI has no Kubernetes SDK dependency. Accept only the v2 disclosure fields.
    private static void Fields(JsonElement item, string required, string optional = "", string children = "")
    {
        var nested = children.Split(' ');
        var names = required.Split(' ');
        var allowed = optional.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var name in names) _ = item.GetProperty(name);
        foreach (var field in item.EnumerateObject())
        {
            if (!names.Contains(field.Name) && !allowed.Contains(field.Name)) throw new InvalidDataException();
            if (field.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object && !nested.Contains(field.Name))
                throw new InvalidDataException();
        }
    }

    private static void Strings(JsonElement values)
    {
        foreach (var value in values.EnumerateArray())
            if (value.GetString() is not { Length: > 0 } text || text.Any(char.IsControl)) throw new InvalidDataException();
    }

    private static void Labels(JsonElement labels)
    {
        foreach (var pair in labels.EnumerateObject())
            if (pair.Value.GetString() is not { } text || text.Any(char.IsControl)) throw new InvalidDataException();
    }

    private static void ValidateShape(JsonElement proof)
    {
        Fields(proof, "Version Component Workload Provider Namespace Placement PlacementRevision Objects Baseline Target Service Headless SelectorLabels Routes IngressClass TlsSecret Documents Changes PodTemplateRollout HeadlessSelectsExistingPods",
            "NamedServices NamedIngresses Selection Replacement",
            "Provider Objects Baseline Target Service Headless SelectorLabels Routes Documents Changes NamedServices NamedIngresses Selection Replacement");
        Fields(proof.GetProperty("Provider"), "Environment Provider Configuration Implementation");
        foreach (var item in proof.GetProperty("Objects").EnumerateArray()) Fields(item, "Role Group Kind Name Uid Action");
        foreach (var name in new[] { "Baseline", "Target" })
        {
            var side = proof.GetProperty(name);
            if (side.ValueKind == JsonValueKind.Null && name == "Baseline") continue;
            Fields(side, "Container Image Account Replicas MinReadySeconds DeadlineSeconds Strategy MaxSurge MaxUnavailable Selector");

        }
        foreach (var name in new[] { "Service", "Headless" })
            if (proof.GetProperty(name).ValueKind != JsonValueKind.Null) Service(proof.GetProperty(name));
        Routes(proof.GetProperty("Routes"));
        if (proof.TryGetProperty("NamedServices", out var services))
            foreach (var item in services.EnumerateArray())
            {
                Fields(item, "Role Service", "ExclusiveSelector", "Service ExclusiveSelector");
                Service(item.GetProperty("Service"));
                if (item.TryGetProperty("ExclusiveSelector", out var selector)) Labels(selector);
            }
        if (proof.TryGetProperty("NamedIngresses", out var ingresses))
            foreach (var item in ingresses.EnumerateArray())
            {
                Fields(item, "Role Routes", children: "Routes");
                Routes(item.GetProperty("Routes"));
            }
        if (proof.GetProperty("SelectorLabels").ValueKind != JsonValueKind.Null) Labels(proof.GetProperty("SelectorLabels"));
        if (proof.TryGetProperty("Selection", out var selection))
        {
            Fields(selection, "Labels Selector", children: "Labels Selector");
            Labels(selection.GetProperty("Labels"));
            if (selection.GetProperty("Selector").ValueKind != JsonValueKind.Null) Labels(selection.GetProperty("Selector"));
        }
        Strings(proof.GetProperty("Documents"));
        Strings(proof.GetProperty("Changes"));
        static void Routes(JsonElement rows)
        {
            foreach (var row in rows.EnumerateArray()) Fields(row, "Host Path PathType Port", "Service");
        }
        static void Service(JsonElement service)
        {
            Fields(service, "Type Addresses Families FamilyPolicy Ports", "ReplacementSelector", "Addresses Families Ports ReplacementSelector");
            if (service.TryGetProperty("ReplacementSelector", out var selector)) Labels(selector);
            Strings(service.GetProperty("Addresses"));
            Strings(service.GetProperty("Families"));
            foreach (var port in service.GetProperty("Ports").EnumerateArray()) Fields(port, "Name Protocol Port NodePort", "Target");
        }
    }

    private static string Text(JsonElement item, string field) =>
        item.GetProperty(field).GetString() is { Length: > 0 and <= 1024 } text && !text.Any(char.IsControl)
            ? text : throw new InvalidDataException();

    private static void ValidateReview(JsonElement review, JsonElement selection, JsonElement primary)
    {
        Fields(review, "Target Alias NamespaceUid ResourceVersion OldSelector OldLabels OldPodLabels Dependencies Environment Volumes Mounts NodeSelector PullSecrets Resources Probes Overrides Limitations",
            children: "Target OldSelector OldLabels OldPodLabels Dependencies Environment Volumes Mounts NodeSelector PullSecrets Resources Probes Overrides Limitations");
        Fields(review.GetProperty("Target"), "Endpoint Assignment");
        foreach (var name in new[] { "OldSelector", "OldLabels", "OldPodLabels", "NodeSelector" }) Labels(review.GetProperty(name));
        var labels = selection.GetProperty("Labels");
        if (!JsonElement.DeepEquals(primary, selection.GetProperty("Selector")) ||
            primary.EnumerateObject().Any(pair => Text(labels, pair.Name) != pair.Value.GetString()))
            throw new InvalidDataException();
        foreach (var dep in review.GetProperty("Dependencies").EnumerateArray())
        {
            Fields(dep, "Kind Name Uid Version");
            _ = Text(dep, "Name");
            _ = Text(dep, "Uid");
            _ = Text(dep, "Version");
            if (dep.GetProperty("Kind").GetString() is not ("persistentVolumeClaim" or "configMap")) throw new InvalidDataException();
        }
        var volumes = review.GetProperty("Volumes");
        foreach (var volume in volumes.EnumerateObject())
        {
            Fields(volume.Value, "Kind Name Optional ReadOnly");
            var name = Text(volume.Value, "Name");
            var kind = Text(volume.Value, "Kind");
            _ = volume.Value.GetProperty("Optional").GetBoolean();
            _ = volume.Value.GetProperty("ReadOnly").GetBoolean();
            if (kind is not ("configMap" or "persistentVolumeClaim" or "secret") ||
                kind != "secret" && review.GetProperty("Dependencies").EnumerateArray().Count(d =>
                    Text(d, "Kind") == kind && Text(d, "Name") == name) != 1) throw new InvalidDataException();
        }
        foreach (var mount in review.GetProperty("Mounts").EnumerateArray())
        {
            Fields(mount, "Volume MountPath ReadOnly SubPath");
            _ = volumes.GetProperty(Text(mount, "Volume"));
            _ = Text(mount, "MountPath");
            _ = mount.GetProperty("ReadOnly").GetBoolean();
            _ = mount.GetProperty("SubPath").GetString();
        }
        Strings(review.GetProperty("PullSecrets"));
        var probes = review.GetProperty("Probes");
        Fields(probes, "Startup Liveness Readiness", children: "Startup Liveness Readiness");
        foreach (var probe in probes.EnumerateObject())
            if (probe.Value.ValueKind != JsonValueKind.Null)
                Fields(probe.Value, "Port Path Scheme InitialDelaySeconds PeriodSeconds TimeoutSeconds SuccessThreshold FailureThreshold");
        var overrides = review.GetProperty("Overrides");
        Fields(overrides, "Replicas Strategy MinReadySeconds RolloutSeconds Resources Service HeadlessService Ingress",
            children: "Strategy Resources Ingress");
        var strategy = overrides.GetProperty("Strategy");
        if (strategy.ValueKind != JsonValueKind.Null)
        {
            Fields(strategy, "Type MaxSurge MaxUnavailable", children: "MaxSurge MaxUnavailable");
            foreach (var name in new[] { "MaxSurge", "MaxUnavailable" })
                if (strategy.GetProperty(name).ValueKind != JsonValueKind.Null) Fields(strategy.GetProperty(name), "Value Percent");
        }
        var ingress = overrides.GetProperty("Ingress");
        if (ingress.ValueKind != JsonValueKind.Null) Fields(ingress, "Enabled ClassName Domain TlsSecret");
        foreach (var resources in new[] { review.GetProperty("Resources"), overrides.GetProperty("Resources") })
        {
            if (resources.ValueKind == JsonValueKind.Null) continue;
            Fields(resources, "Requests Limits", children: "Requests Limits");
            foreach (var quantity in resources.EnumerateObject())
                if (quantity.Value.ValueKind != JsonValueKind.Null) Fields(quantity.Value, "Cpu Memory");
        }
    }

    // Do not display or approve an incomplete handoff list, even for an unattended exact Plan.
    internal static bool ValidDisclosure(DurablePlanSummary plan)
    {
        var pins = plan.ProviderInputs.Where(input => input.Kind == "workload").ToArray();
        if (pins.Length != plan.WorkloadAdoption.Count ||
            pins.Select(p => (p.ComponentId, p.WorkloadId)).Distinct().Count() != pins.Length) return false;
        var replacements = 0;
        try
        {
            foreach (var (pin, payload) in pins.Zip(plan.WorkloadAdoption))
            {
                if (payload.Format != "haby.kubernetes.adoption-plan/v2" || payload.Json.Length is < 1 or > 32768) return false;
                using var document = JsonDocument.Parse(payload.Json, new JsonDocumentOptions { AllowDuplicateProperties = false });
                var proof = document.RootElement;
                ValidateShape(proof);
                var provider = proof.GetProperty("Provider");
                var objects = proof.GetProperty("Objects");
                if (proof.GetProperty("Version").GetInt32() != 2 || Text(proof, "Component") != pin.ComponentId ||
                    Text(proof, "Workload") != pin.WorkloadId || Text(provider, "Environment") != plan.EnvironmentRecordId ||
                    pin.EnvironmentRecordId != plan.EnvironmentRecordId || Text(provider, "Provider") != pin.ProviderInstanceId ||
                    Text(provider, "Implementation") != pin.ImplementationId || provider.GetProperty("Configuration").GetInt64() != pin.ConfigurationRevision ||
                    pin.ConfigurationRevision < 1 || proof.GetProperty("PlacementRevision").GetInt32() < 1 ||
                    objects.GetArrayLength() is < 1 or > 16) return false;
                _ = Text(proof, "Namespace");
                _ = Text(proof, "Placement");
                var roles = new HashSet<string>(StringComparer.Ordinal);
                var replace = false;
                foreach (var item in objects.EnumerateArray())
                {
                    var role = Text(item, "Role");
                    var kind = Text(item, "Kind");
                    _ = Text(item, "Name");
                    var action = item.GetProperty("Action").GetInt32();
                    if (!roles.Add(role) || action is not (1 or 2 or 4) || action == 4 && role != "deployment" ||
                        kind != (role.Split(':', 2)[0] switch
                        {
                            "deployment" when role == "deployment" => "Deployment",
                            "service" or "headless" => "Service",
                            "ingress" => "Ingress",
                            "service-account" when action == 2 => "ServiceAccount",
                            _ => throw new InvalidDataException()
                        })) return false;
                    if (action == 2 ? item.GetProperty("Uid").ValueKind != JsonValueKind.Null : Text(item, "Uid").Length > 128) return false;
                    if (action == 4) replace = true;
                }
                var routes = new HashSet<string>(StringComparer.Ordinal);
                if (proof.GetProperty("Service").ValueKind != JsonValueKind.Null) routes.Add("service");
                if (proof.GetProperty("Headless").ValueKind != JsonValueKind.Null) routes.Add("headless");
                if (proof.GetProperty("Routes").GetArrayLength() > 0) routes.Add("ingress");
                foreach (var section in new[] { "NamedServices", "NamedIngresses" })
                    if (proof.TryGetProperty(section, out var named))
                        foreach (var row in named.EnumerateArray())
                        {
                            var role = Text(row, "Role");
                            if (!role.StartsWith(section == "NamedServices" ? "service:" : "ingress:", StringComparison.Ordinal) ||
                                !routes.Add(role)) return false;
                        }
                if (!routes.SetEquals(roles.Where(role => role is not ("deployment" or "service-account"))) ||
                    roles.Contains("service-account") != (proof.GetProperty("Documents").GetArrayLength() != 0)) return false;
                if (!roles.Contains("deployment") || proof.TryGetProperty("Replacement", out var review) != replace) return false;
                if (!replace) continue;
                replacements++;
                ValidateReview(review, proof.GetProperty("Selection"), proof.GetProperty("SelectorLabels"));
                var target = review.GetProperty("Target");
                if (!Uri.TryCreate(Text(target, "Endpoint"), UriKind.Absolute, out var endpoint) ||
                    endpoint.Scheme != "https" || endpoint.UserInfo.Length + endpoint.Query.Length + endpoint.Fragment.Length != 0 ||
                    Text(target, "Assignment") is not ("component" or "application" or "named" or "environment") ||
                    Text(review, "Alias") != pin.ProviderAlias || Text(review, "NamespaceUid").Length > 128 ||
                    Text(review, "ResourceVersion").Length > 128 || !review.GetProperty("OldSelector").EnumerateObject().Any() ||
                    !proof.GetProperty("SelectorLabels").EnumerateObject().Any()) return false;
                foreach (var side in new[] { "Baseline", "Target" })
                {
                    _ = Text(proof.GetProperty(side), "Image");
                    if (proof.GetProperty(side).GetProperty("Replicas").GetInt32() < 0) return false;
                }
                var warnings = review.GetProperty("Limitations").EnumerateArray().Select(value => value.GetString());
                if (!warnings.SequenceEqual(["downtime", "new-deployment-uid", "services-may-have-no-endpoints",
                    "secret-objects-and-keys-unverified", "occupied-name-prevents-create-preview",
                    "admission-scheduling-image-pull-volume-attachment-and-readiness-not-guaranteed"])) return false;
                foreach (var entry in review.GetProperty("Environment").EnumerateArray())
                {
                    _ = Text(entry, "Name");
                    var source = Text(entry, "Source");
                    var reference = entry.GetProperty("Reference");
                    if (entry.EnumerateObject().Count() != 3 || source is not ("literal-redacted" or "configMap" or "secret-unverified")) return false;
                    if (source == "literal-redacted")
                    {
                        if (reference.ValueKind != JsonValueKind.Null) return false;
                        continue;
                    }
                    _ = Text(reference, "Name");
                    _ = Text(reference, "Key");
                    _ = reference.GetProperty("Optional").GetBoolean();
                    if (reference.EnumerateObject().Count() != 3) return false;
                }
            }
            return replacements > 0;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or InvalidDataException or KeyNotFoundException or FormatException)
        { return false; }

    }
}
