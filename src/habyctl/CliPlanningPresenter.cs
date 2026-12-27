using System.Text.Json;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliPlan(string PlanId, string EnvironmentRecordId, string EnvironmentId,
    CliReference Reference, CliProviderInput[] ProviderInputs, string Fingerprint, string CreatedAtUtc, string ExpiresAtUtc,
    string TechnicalActorId, CliPlanDescription IntendedWork, CliPlannedOperation[] Operations)
{
    public long? ExpectedGeneration { get; init; }
    public CliWorkloadReview? WorkloadDescription { get; init; }
    public bool RequiresSeparateWorkloadAdvance { get; init; }
    public CliCorrectivePlan? Correction { get; init; }
    public CliWorkloadAcquisition[]? WorkloadAcquisitions { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CliWorkloadCompanion[]? WorkloadCompanions { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CliApplicationExport[]? ApplicationExports { get; init; }
    public CliReusedResource[] ReusedResources { get; init; } = [];
    public CliReusedResource[] RetainedResources { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CliReusedResource[]? RetiringReferences { get; init; }
}
internal sealed record CliApplicationExport(string OwnerApplicationId, string ExportId, string Contract, string Access);
internal sealed record CliWorkloadAcquisition(string Format, JsonElement Preview);
internal sealed record CliWorkloadCompanion(string Component, string Workload, string Member, string Action, string TargetName, string? TargetIdentity);
internal sealed record CliReusedResource(string ResourceId, string ManagementId, long SourceGeneration, bool Reintroduced);
internal sealed record CliPlannedOperation(string OperationId, string ResourceId, string ActionContract, string[] Dependencies)
{ public string? TargetName { get; init; } }
internal sealed record CliPlanDescription(string Status, CliIntendedAction? Action);
internal sealed record CliIntendedAction(string Kind, string ResourceId, string ResourceType,
    CliIntendedActionTarget Target);
internal sealed record CliIntendedActionTarget(string Name);
internal sealed record CliAcquisitionModeRefusal(string ResourceId, bool ReferenceAvailable);
internal sealed record CliReplacementInput(string Component, string Workload, string Container, string Field, string Category);
internal sealed record CliPlanningData(CliPlan? Plan)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CliReplacementInput? ReplacementInput { get; init; }
    public string[] ConfigurationErrorCodes { get; init; } = [];
    public CliAcquisitionModeRefusal? AcquisitionModeRefusal { get; init; }
}

internal static partial class PlanningPresentation
{
    internal const string SelectorReason = "immutableSelectorMismatch";
    internal const string UpdateAdvice = "Immutable Deployment selector mismatch. Keep the installed selector, put additional metadata in properties.labels and plan again.";
    internal const string AdoptAdvice = "Immutable Deployment selector mismatch. For Adopt, omit properties.selector or match the existing selector and plan again.";

    internal static string Outcome(PlanningStatus status) => status switch
    {
        PlanningStatus.Created => "created",
        PlanningStatus.Found => "found",
        PlanningStatus.Planned => "planned",
        PlanningStatus.Current => "current",
        PlanningStatus.InvalidRequest => "invalidRequest",
        PlanningStatus.EnvironmentNotFound => "environmentNotFound",
        PlanningStatus.RevisionNotFound => "revisionNotFound",
        PlanningStatus.RevisionNotOwnedByApplication => "revisionNotOwnedByApplication",
        PlanningStatus.UnsupportedPrecondition => "unsupportedPrecondition",
        PlanningStatus.AliasNotResolved => "aliasNotResolved",
        PlanningStatus.ProviderRevisionUnavailable => "providerRevisionUnavailable",
        PlanningStatus.ProviderCapabilityMismatch => "providerCapabilityMismatch",
        PlanningStatus.UnsupportedShape => "unsupportedShape",
        PlanningStatus.ConfigurationRefused => "configurationRefused",
        PlanningStatus.PlanNotFound => "planNotFound",
        PlanningStatus.Expired => "expired",
        PlanningStatus.PlanStale => "planStale",
        PlanningStatus.PlanInputUnavailable => "planInputUnavailable",
        PlanningStatus.DeploymentPending => "deploymentPending",
        PlanningStatus.NoAppliedDeployment => "noAppliedDeployment",
        PlanningStatus.AdoptNotSupported => "adoptNotSupported",
        PlanningStatus.ReferenceNotSupported => "referenceNotSupported",
        _ => throw new InvalidDataException("Unknown server outcome.")
    };

    internal static int Exit(string command, PlanningReply reply)
    {
        _ = Outcome(reply.Status);
        if (reply.Plan is { HasReplacementApproval: true } plan && !CliCommandContext.ValidReplacement(plan))
            throw new InvalidDataException("Replacement disclosure unavailable.");
        if (reply.ReplacementInput is { } input &&
            (command != "plan create" || reply.Status != PlanningStatus.PlanInputUnavailable || reply.HasReason || reply.Plan is not null ||
            !ProfilePresentation.ValidVariant(input.Component) || !ProfilePresentation.ValidVariant(input.Workload) ||
            input.Container.Length is < 1 or > 63 || input.Container.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-') ||
            input.Field is not ("containers" or "initContainers" or "ephemeralContainers" or "envFrom" or "volumeDevices" or
                "env" or "volumes" or "volumeMounts" or "template" or "pod-settings" or "container-settings" or
                "pull-credentials" or "imagePullPolicy" or "resources") ||
            input.Category is not ("count" or "entry" or "mode" or "changed" or "unsupported")))
            throw new InvalidDataException("Invalid replacement input difference.");
        if (reply.HasReason && (command != "plan create" || reply.Reason != PlanningReason.ImmutableSelectorMismatch || reply.Plan is not null ||
            reply.Status is not (PlanningStatus.PlanInputUnavailable or PlanningStatus.UnsupportedShape)))
            throw new InvalidDataException("Invalid planning refusal metadata.");
        if (reply.Status == PlanningStatus.ConfigurationRefused && reply.Plan is not null)
            throw new InvalidDataException("Configuration refusal contains forbidden content.");
        if (reply.ConfigurationErrorCodes.Count > 100 ||
            reply.Status != PlanningStatus.ConfigurationRefused && reply.ConfigurationErrorCodes.Count != 0 ||
            reply.ConfigurationErrorCodes.Any(code => code is not (
                "profile.binding.unsupported" or "profile.component.duplicate" or "profile.contribution.duplicate" or
                "profile.document.duplicate" or "profile.document.file-conflict" or "profile.document.invalid-file-name" or
                "profile.document.not-found" or "profile.document.unsupported" or "profile.revision.not-found" or
                "render.renderer.unknown" or "render.renderer.unavailable" or "render.formatter.unavailable" or
                "render.output.incompatible" or "render.export.application-delivery.unavailable" or "render.producer.unavailable" or "render.options.invalid" or "profile.rule.duplicate" or "profile.secret-reference.unavailable" or "profile.selection.duplicate" or
                "profile.slot.ambiguous" or "profile.slot.duplicate" or "profile.slot.not-found" or "profile.value.unsupported" or
                "parameter.assignment.incompatible" or "parameter.value.required" or
                "render.projection.invalid-path" or "render.projection.template-collision" or "render.projection.path-conflict")))
            throw new InvalidDataException("Invalid configuration refusal metadata.");
        if (reply.AcquisitionModeRefusal is { } refusal && (reply.Status != PlanningStatus.ProviderCapabilityMismatch || reply.Plan is not null ||
            !ProfilePresentation.ValidProfileId(refusal.ResourceId))) throw new InvalidDataException("Invalid acquisition refusal metadata.");
        // Reading an existing immutable Plan succeeds even when checking it would reject execution.
        if (command == "plan get" && reply.Plan is not null) return CliApplication.Success;
        return reply.Status is PlanningStatus.Created or PlanningStatus.Found or PlanningStatus.Planned or PlanningStatus.Current
            ? CliApplication.Success : CliApplication.Rejected;
    }

    private static CliWorkloadCompanion Companion(WorkloadCompanionReview value)
    {
        if (value.Component is not { Length: > 0 and <= 63 } || value.Workload is not { Length: > 0 and <= 63 } ||
            value.Member is not { Length: > 0 and <= 80 } || value.TargetName is not { Length: > 0 and <= 253 } ||
            value.Action is not ("Create" or "Adopt" or "Update" or "Retire") || value.HasTargetIdentity != (value.Action != "Create") ||
            value.HasTargetIdentity && value.TargetIdentity is not { Length: > 0 and <= 128 })
            throw new InvalidDataException("Invalid Workload companion review.");
        return new(value.Component, value.Workload, value.Member, value.Action, value.TargetName, value.HasTargetIdentity ? value.TargetIdentity : null);
    }
    internal static CliPlanningData Data(PlanningReply reply) => new(
        reply.Plan is not { } plan ? null : new CliPlan(plan.PlanId, plan.EnvironmentRecordId,
            plan.EnvironmentId, new CliReference(plan.Reference.ApplicationRecordId, plan.Reference.RevisionNumber),
            ProviderInputs(plan.ProviderInputs),
            plan.Fingerprint, plan.CreatedAtUtc, plan.ExpiresAtUtc, plan.TechnicalActorId, Description(plan.IntendedWork), Operations(plan.Operations))
        {
            ExpectedGeneration = plan.HasExpectedGeneration ? plan.ExpectedGeneration : null,
            WorkloadDescription = WorkloadReview(plan.WorkloadDescription),
            ReusedResources = Reuse(plan.ReusedResources),
            RetainedResources = Reuse(plan.RetainedResources),
            RetiringReferences = plan.RetiringReferences.Count == 0 ? null : Reuse(plan.RetiringReferences),
            Correction = Correction(plan.Correction),
            WorkloadAcquisitions = WorkloadAcquisitions(plan.WorkloadAdoption, plan.HasReplacementApproval),
            WorkloadCompanions = plan.WorkloadCompanions.Count == 0 ? null : plan.WorkloadCompanions.Select(Companion).ToArray(),
            ApplicationExports = plan.ApplicationExports.Count == 0 ? null : plan.ApplicationExports.Select(export =>
                ProfilePresentation.ValidProfileId(export.OwnerApplicationId) && ProfilePresentation.ValidProfileId(export.ExportId) &&
                export.Contract.Length is > 0 and <= 256 && !export.Contract.Any(char.IsControl) && export.Access == "shared"
                ? new CliApplicationExport(export.OwnerApplicationId, export.ExportId, export.Contract, export.Access)
                : throw new InvalidDataException("Invalid Application export preview.")).ToArray(),
            RequiresSeparateWorkloadAdvance = plan.RequiresSeparateWorkloadAdvance
        })
    {
        Reason = reply.HasReason ? SelectorReason : null,
        ReplacementInput = reply.ReplacementInput is { } difference
            ? new(difference.Component, difference.Workload, difference.Container, difference.Field, difference.Category) : null,
        ConfigurationErrorCodes = reply.ConfigurationErrorCodes.ToArray(),
        AcquisitionModeRefusal = reply.AcquisitionModeRefusal is { } refusal ? new(refusal.ResourceId, refusal.ReferenceAvailable) : null
    };

    private static CliWorkloadAcquisition[]? WorkloadAcquisitions(IReadOnlyCollection<AcquisitionPayload> payloads, bool replacement)
    {
        if (payloads.Count == 0) return null;
        if (payloads.Count > 32) throw new InvalidDataException("Too many Workload acquisition previews.");
        return payloads.Select(payload =>
        {
            if (payload.Format is not { Length: > 0 and <= 128 } || payload.Format.Any(char.IsControl) ||
                payload.Json is not { Length: > 0 and <= 32768 })
                throw new InvalidDataException("Invalid Workload acquisition preview.");
            try
            {
                using var document = JsonDocument.Parse(payload.Json, new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Invalid Workload acquisition preview.");
                if (!replacement && payload.Format == "haby.kubernetes.adoption-plan/v2" &&
                    (document.RootElement.TryGetProperty("Replacement", out _) ||
                    document.RootElement.TryGetProperty("Objects", out var roles) && roles.ValueKind == JsonValueKind.Array &&
                    roles.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("Action", out var action) &&
                        action.ValueKind == JsonValueKind.Number && action.TryGetInt32(out var value) && value == 4)))
                    throw new InvalidDataException("Replacement approval binding missing.");
                return new CliWorkloadAcquisition(payload.Format, document.RootElement.Clone());
            }
            catch (JsonException)
            {
                throw new InvalidDataException("Invalid Workload acquisition preview.");
            }
        }).ToArray();
    }

    internal static CliReusedResource[] Reuse(IEnumerable<ReusedResourceSummary> reuse) =>
        reuse.Select(r => new CliReusedResource(r.ResourceId, r.ManagementId, r.SourceGeneration, r.Reintroduced)).ToArray();

    internal static CliPlannedOperation[] Operations(IEnumerable<PlannedOperationSummary> operations) =>
        operations.Select(n => new CliPlannedOperation(n.OperationId, n.ResourceId, n.ActionContract, n.Dependencies.ToArray()) { TargetName = n.HasTargetName ? n.TargetName : null }).ToArray();

    private static CliPlanDescription Description(PlanDescription? description)
    {
        // Missing or unknown review metadata must not fabricate intended work.
        if (description is null) return new("unavailable", null);
        var status = description.Status switch
        {
            PlanDescriptionStatus.Available => "available",
            PlanDescriptionStatus.RevisionNotFound => "revisionNotFound",
            PlanDescriptionStatus.InputCorrupt => "inputCorrupt",
            PlanDescriptionStatus.OperationGraph => "operationGraph",
            PlanDescriptionStatus.UnsupportedShape => "unsupportedShape",
            PlanDescriptionStatus.PinnedInputMismatch => "pinnedInputMismatch",
            PlanDescriptionStatus.ActionDescriberUnavailable => "actionDescriberUnavailable",
            _ => throw new InvalidDataException("Unknown server description outcome.")
        };
        if (description.Status != PlanDescriptionStatus.Available)
        {
            if (description.Action is not null) throw new InvalidDataException("Inconsistent server description.");
            return new(status, null);
        }
        var action = description.Action;
        if (action is null || action.Kind != IntendedActionKind.Create ||
            action.Target is null ||
            string.IsNullOrEmpty(action.ResourceId) || string.IsNullOrEmpty(action.ResourceType) ||
            string.IsNullOrEmpty(action.Target.Name))
            throw new InvalidDataException("Unsupported server intended action.");
        return new(status, new("create", action.ResourceId, action.ResourceType,
            new CliIntendedActionTarget(action.Target.Name)));
    }
}

internal sealed partial class CliJsonPresenter
{
    internal int PrintPlanning(string command, PlanningReply reply)
    {
        var exit = PlanningPresentation.Exit(command, reply);
        Write(command, PlanningPresentation.Outcome(reply.Status), PlanningPresentation.Data(reply), NoDiagnostics,
            CliOutputJsonContext.Default.CliEnvelopeCliPlanningData);
        return exit;
    }
}

internal sealed partial class CliTextPresenter
{
    internal int PrintPlanning(string command, PlanningReply reply)
    {
        var exit = PlanningPresentation.Exit(command, reply);
        var data = PlanningPresentation.Data(reply);
        _output.WriteLine(PlanningPresentation.Outcome(reply.Status));
        if (data.ReplacementInput is { } difference)
            _output.WriteLine($"Replacement refused for {difference.Component}/{difference.Workload} at {difference.Container}.{difference.Field} ({difference.Category}). Preserve the Pod inputs and plan again.");
        if (data.Reason is not null)
            _output.WriteLine(reply.Status == PlanningStatus.PlanInputUnavailable
                ? PlanningPresentation.AdoptAdvice : PlanningPresentation.UpdateAdvice);
        foreach (var code in data.ConfigurationErrorCodes) _output.WriteLine(code);
        if (data.AcquisitionModeRefusal is { } refusal)
            _output.WriteLine($"Provision is unavailable for Resource {refusal.ResourceId}.{(refusal.ReferenceAvailable ? " Explicit Reference is registered; its own validation still applies." : "")}");
        if (data.Plan is { } plan)
        {
            _output.WriteLine($"Plan: {plan.PlanId}");
            _output.WriteLine($"Environment: {plan.EnvironmentId}; record: {plan.EnvironmentRecordId}");
            _output.WriteLine($"Revision: {plan.Reference.ApplicationRecordId} {plan.Reference.RevisionNumber}");
            foreach (var node in plan.Operations)
                _output.WriteLine($"Operation: {node.OperationId}; Resource: {node.ResourceId}; action: {node.ActionContract}; dependencies: {string.Join(", ", node.Dependencies)}; target: {node.TargetName}");
            foreach (var resource in plan.ReusedResources)
                _output.WriteLine($"Reuse Resource: {resource.ResourceId}; reintroduced: {resource.Reintroduced}; management: {resource.ManagementId}; original generation: {resource.SourceGeneration}");
            foreach (var resource in plan.RetainedResources)
                _output.WriteLine($"Retain Resource: {resource.ResourceId}; management: {resource.ManagementId}; original generation: {resource.SourceGeneration}; no external deletion or drift check");
            if (plan.RetiringReferences is { } retiring)
                foreach (var resource in retiring)
                    _output.WriteLine($"Retire Reference: {resource.ResourceId}, association {resource.ManagementId}, original generation {resource.SourceGeneration}, at safe Applied completion");
            if (plan.ApplicationExports is { } exports)
                foreach (var export in exports)
                    _output.WriteLine($"Application export: {export.OwnerApplicationId}/{export.ExportId}; contract: {export.Contract}; access: {export.Access}");
            PrintWorkloadReview(plan.WorkloadDescription);
            if (plan.WorkloadAcquisitions is { } acquisitions)
                foreach (var acquisition in acquisitions)
                {
                    if (reply.Plan!.HasReplacementApproval)
                    {
                        var preview = acquisition.Preview;
                        var subject = preview.GetProperty("Component").GetString() + "/" + preview.GetProperty("Workload").GetString();
                        foreach (var item in preview.GetProperty("Objects").EnumerateArray())
                        {
                            var change = item.GetProperty("Action").GetInt32() switch
                            {
                                1 => "Take management of",
                                2 => "Create",
                                4 => "Replace with downtime and a new UID",
                                _ => throw new InvalidDataException()
                            };
                            _output.WriteLine($"{subject}  {change}  {item.GetProperty("Role")}  {preview.GetProperty("Namespace")}/{item.GetProperty("Name")}  UID {item.GetProperty("Uid")}");
                        }
                    }
                    _output.WriteLine($"Workload acquisition ({acquisition.Format}): {acquisition.Preview}");
                }
            if (plan.WorkloadCompanions is { } companions)
                foreach (var companion in companions)
                    _output.WriteLine($"Workload companion: {companion.Component}/{companion.Workload}/{companion.Member}; action: {companion.Action}; name: {companion.TargetName}; identity: {companion.TargetIdentity}; {(companion.Action == "Retire" ? "physical deletion" : "")}");
            if (plan.Correction is { } correction) PrintCorrection(correction);
            if (reply.Plan!.HasReplacementApproval)
                _output.WriteLine("Execute submits this accepted set. Inspect any interruption before resuming the same target.");
            else if (plan.RequiresSeparateWorkloadAdvance)
                _output.WriteLine("Execute proves ResourcesReady. Workload advance requires a separate authorized Submit for this exact generation.");
            foreach (var provider in plan.ProviderInputs) PrintProviderInput(provider);
            _output.WriteLine(plan.WorkloadAcquisitions is null && plan.WorkloadCompanions is null
                ? "Intended work only; no Provider preflight, proof of absence or execution guarantee. Commit validation still applies."
                : "Plan-time observations do not guarantee execution. Commit and execution validation still apply.");
            if (plan.IntendedWork.Action is { } action)
                _output.WriteLine($"Intended action: Create; Resource: {action.ResourceId}; type: {action.ResourceType}; target: {action.Target.Name}");
            else if (plan.IntendedWork.Status == "operationGraph")
                _output.WriteLine("Intended work: supported operation graph; single-action detail is not applicable. Review the operation graph above.");
            else
                _output.WriteLine($"Single-action detail unavailable: {plan.IntendedWork.Status}. Review the operation graph above.");
            _output.WriteLine($"Fingerprint: {plan.Fingerprint}");
            _output.WriteLine($"Created UTC: {plan.CreatedAtUtc}; expires UTC: {plan.ExpiresAtUtc}; technical actor: {plan.TechnicalActorId}");
        }
        return exit;
    }
}
