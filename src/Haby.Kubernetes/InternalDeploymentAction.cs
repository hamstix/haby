using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes.Contracts;
using Haby.Configuration.Contracts;
using System.Collections.Immutable;

namespace Haby.Kubernetes;

/// <summary>Internal exact CREATE or bounded same-identity UPDATE adapter. The UPDATE
/// registration requires catalog-verified original inputs and generation authority.</summary>
internal sealed class InternalDeploymentAction(ISecretStore secrets,
    Func<KubernetesConnection, DeploymentKernel>? fixtureKernel = null, bool update = false, Action<DeploymentRecipientDiagnostic>? recipientDiagnostic = null, bool adoption = false) : IInternalActionHandler, IInternalReadinessHandler, IInternalWorkloadUpdatePlanner, IInternalRecipientObserver, IInternalWorkloadCorrectionPlanner, IInternalWorkloadAdoptionPlanner
{
    public async ValueTask<DurableActionPayload> ObserveAdoptionAsync(InternalActionContext context, AdoptionConfigurationSource source,
        WorkloadAdoptionMember request, CancellationToken token)
    {
        if (update || adoption) throw new InvalidDataException("Adoption planning capability unavailable.");
        var effective = Resolve(context);
        KubernetesAdoptionPlanning.ValidateRequest(effective, source, request);
        var configuration = new KubernetesProviderConfigurationCodec().DecodeTyped(context.Configuration.PayloadJson);
        using var access = await KubernetesClientFactory.CreateAccess(context.Provider.Environment, configuration, secrets, token);
        return await KubernetesAdoptionPlanning.ObserveAsync(access.Client, effective, source, request, token);
    }

    public string? RetainedIdentitySource(DurableActionPayload delta) =>
        DeploymentImageUpdate.ActivatesAdoptedDelivery(delta) ? InternalRuntimeIdentityAction.AdoptionAccountRole : null;

    public DurableActionPayload CaptureUpdate(InternalActionContext previous, DurablePlanningInputs target, string targetVersion, string intent, string receipt) =>
        DeploymentImageUpdate.Payload(DeploymentImageUpdate.Capture(previous, target, targetVersion, intent, receipt));
    public DurableActionPayload CaptureCorrectiveUpdate(InternalActionContext previous, DurablePlanningInputs target,
        string targetVersion, string intent, string receipt, CorrectiveDocumentDelta? document = null, CorrectiveSelectionDelta? selection = null) =>
        DeploymentImageUpdate.Payload(DeploymentImageUpdate.Capture(previous, target, targetVersion, intent, receipt, correctiveSettings: true, document: document, selection: selection));
    public CorrectiveConfirmedObject CaptureConfirmedObject(InternalActionContext previous, string intent, string receipt)
    {
        var captured = DeploymentImageUpdate.Capture(previous, previous.Inputs, previous.ApplicationVersion, intent, receipt);
        return new(captured.Uid, captured.PreviousImage);
    }
    public CorrectiveImageDelta CaptureCorrection(DurablePlanningInputs previous, string previousVersion,
        DurablePlanningInputs target, string targetVersion, ProviderInput.Workload subject)
    {
        CorrectiveDocumentDelta? document = null;
        CorrectiveSelectionDelta? selection = null;
        if (!WorkloadUpdateInputs.Same(previous, target, correctiveSettings: true))
        {
            selection = WorkloadUpdateInputs.CaptureSelectionDelta(previous, target);
            if (selection is null)
                document = WorkloadUpdateInputs.CaptureDocumentDelta(previous, target) ??
                    throw new InvalidDataException("Unsupported corrective delta refused.");
        }
        var old = Resolve(previous, previousVersion, subject);
        var next = Resolve(target, targetVersion, subject);
        if (document is not null && old.ImageReference != next.ImageReference)
            throw new InvalidDataException("Unsupported corrective delta refused.");
        DeploymentIntents.ValidatePreparation(next);
        return new(old.ImageReference, next.ImageReference, DeploymentImageUpdate.CaptureReplicas(old, next),
            DeploymentImageUpdate.CaptureMinReadySeconds(old, next), DeploymentImageUpdate.CaptureRolloutSeconds(old, next), document, selection);
    }
    internal const string Create = "haby.kubernetes.deployment-create/v1";
    internal const string Update = "haby.kubernetes.deployment-update/v1";
    internal const string AdoptedDeploy = "haby.kubernetes.adopted-deployment-target/v1";
    public bool UpdatesObject => update;
    public string? AdoptionEffectRole => adoption ? "target" : null;
    public InternalActionContract Contract { get; } = new("kubernetes.workload/v1alpha1", KubernetesProviderConfigurationCodec.Kind,
        KubernetesProviderConfigurationCodec.Shape, KubernetesProviderConfigurationCodec.Implementation, adoption ? AdoptedDeploy : update ? Update : Create,
        "haby.kubernetes.deployment-intent/v4", "haby.kubernetes.deployment-receipt/v4");
    public bool ObservationRecovery => true;
    public bool RequiresRuntimePublication => true;
    public async ValueTask<RecipientObservation> ObserveRecipientsAsync(InternalActionContext context, string intent, string receipt,
        RecipientObservationOptions options, CancellationToken token) =>
        await Kernel(context).RecipientsAsync(DeploymentIntents.Decode(intent), DeploymentIntents.DecodeReceipt(receipt), options, token, recipientDiagnostic);
    public int MaximumObservationCalls => 5;
    public bool ValidateRecipients(string intent, string receipt, RecipientObservation observation) => DeploymentRecipients.Validate(intent, receipt, observation);
    public int ObservationSeconds(string intent, string receipt) => DeploymentReadiness.Budget(intent, receipt);
    public bool ValidateObservation(string intent, string receipt, RolloutObservation observation) => DeploymentReadiness.Validate(intent, receipt, observation);
    public async ValueTask<RolloutObservation> ReadinessAsync(InternalActionContext context, string intent, string receipt, CancellationToken token) =>
        await Kernel(context).ReadinessAsync(DeploymentIntents.Decode(intent), DeploymentIntents.DecodeReceipt(receipt), token,
            verifyAdoption: VerifyAdoption(context));
    public async ValueTask<RolloutObservation> ReadinessAsync(InternalActionContext context, string intent, string receipt,
        IReadinessReadAdmission admission, CancellationToken token) =>
        await Kernel(context).ReadinessAsync(DeploymentIntents.Decode(intent), DeploymentIntents.DecodeReceipt(receipt), token, admission,
            VerifyAdoption(context, admission));
    internal Func<k8s.Kubernetes, CancellationToken, Task>? VerifyAdoption(InternalActionContext context, IReadinessReadAdmission? admission = null)
    {
        var original = adoption ? context : context.Update?.Original;
        if (original?.Inputs.Acquisitions.WorkloadAdoption is null) return null;
        return (client, ct) => KubernetesAdoptionObjects.ConfirmDependenciesAsync(client, original, ct, admission);
    }
    public InternalManagedTarget ManagedTarget(InternalActionContext context) => RuntimeIdentityCodec.Target(Resolve(context));
    public string Prepare(InternalActionContext context)
    {
        var workload = Resolve(context);
        DeploymentRuntime? runtime = null;
        if (!workload.Declaration.Documents.IsEmpty && context.Inputs.Acquisitions.WorkloadAdoption?.Source != AdoptionConfigurationSource.PreviousSource)
        {
            var prepared = context.Runtime ?? throw new InvalidDataException("Verified runtime preparation required.");
            if (prepared.IdentityContract != "haby.kubernetes.runtime-account-receipt/v1") throw new InvalidDataException("Runtime identity contract unavailable.");
            var account = RuntimeIdentityCodec.Receipt(prepared.IdentityReceipt);
            if (account.Intent.ManagedWorkload != context.ManagedIdentity || account.Intent.Owner != Guid.Parse(context.Key.DeploymentId.ToString()) ||
                account.Intent.Binding.Environment != context.Provider.Environment.ToString() || account.Intent.Binding.Provider != context.Provider.Instance.ToString() ||
                account.Intent.Binding.Configuration != context.Provider.Configuration.Value || account.Intent.Binding.Implementation != context.Provider.Implementation.Value ||
                account.Intent.Namespace != workload.Placement.Declaration.Namespace || RuntimeIdentityCodec.Audience(account.Intent) != prepared.Audience ||
                !prepared.Documents.Keys.OrderBy(x => x.Value, StringComparer.Ordinal).SequenceEqual(workload.Declaration.Documents.OrderBy(x => x.Value, StringComparer.Ordinal)))
                throw new InvalidDataException("Runtime preparation scope mismatch.");
            var bootstrap = new RuntimeBootstrap(1, prepared.Binding.ToString("D"), prepared.Documents.ToImmutableSortedDictionary(x => x.Key.Value,
                x => x.Value.ToString(), StringComparer.Ordinal), RuntimeBootstrap.TokenPath,
                workload.Placement.Declaration.RuntimeConfiguration ?? throw new InvalidDataException("Frozen delivery unavailable."));
            runtime = new(account.Intent.Name, account.Uid, prepared.Audience, RuntimeBootstrapCodec.Encode(bootstrap));
        }
        if (adoption) return DeploymentIntents.Encode(AdoptionIntent(context, workload, runtime));
        if (context.Adoption is not null) throw new InvalidDataException("Ordinary deployment action cannot consume adoption proof.");
        DeploymentReceipt? previous = null;
        if (update)
        {
            previous = UpdateReceipt(context);
            if (context.Update?.Original.Inputs.Acquisitions.WorkloadAdoption?.Source == AdoptionConfigurationSource.PreviousSource)
            {
                if (context.Update.Correction is not null || runtime is null)
                    throw new InvalidDataException("Approved adoption delivery transition requires prepared runtime authority.");
                var original = DeploymentIntents.Decode(context.Update.Intent);
                var target = DeploymentIntents.ProjectionFor(workload) with
                {
                    AdoptedSelector = previous.Projection.AdoptedSelector,
                    AdoptedAccount = previous.Projection.AdoptedAccount,
                    Runtime = runtime
                };
                return DeploymentIntents.Encode(original with
                {
                    TargetGeneration = context.Key.Generation.Value,
                    Operation = context.Marker,
                    Target = target,
                    ExpectedUid = previous.Uid,
                    LastConfirmed = previous.Projection,
                    TakeoverOperation = null,
                    ActivatesAdoptedDelivery = true
                });
            }
        }
        else if (context.Update is not null) throw new InvalidDataException("CREATE cannot consume update authority.");
        return DeploymentIntents.Encode(DeploymentIntents.PrepareWithSelection(workload, Guid.Parse(context.Key.DeploymentId.ToString()),
            context.ManagedIdentity, context.Key.Generation.Value, context.Marker, previous, runtime, SelectedDocumentDelta(context)));
    }

    internal static CorrectiveSelectionDelta? SelectedDocumentDelta(InternalActionContext context)
    {
        var selection = context.Update?.Correction?.Selection;
        return selection is not null && context.Subject is ProviderInput.Workload subject &&
            selection.Component == subject.Component.Value && selection.Workload == subject.Id.Value ? selection : null;
    }

    private static DeploymentIntent AdoptionIntent(InternalActionContext context, EffectiveWorkload workload, DeploymentRuntime? runtime)
    {
        var proof = InternalAdoptionTakeoverAction.Proof(context);
        var receipts = context.AdoptionReceipts ?? throw new InvalidDataException("Confirmed adoption dependencies required.");
        var takeover = System.Text.Json.JsonSerializer.Deserialize(receipts["deployment"], AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)
            ?? throw new InvalidDataException("Deployment takeover proof unavailable.");
        var original = proof.Objects.Single(x => x.Role == "deployment");
        var selected = RuntimeIdentityCodec.Receipt(receipts["service-account"]);
        if (takeover.Uid != original.Uid || selected.Intent.Name != proof.Target.Account ||
            (proof.Source == AdoptionConfigurationSource.HabyDelivery) != (runtime is not null))
            throw new InvalidDataException("Adoption target proof differs.");
        var projection = DeploymentIntents.ProjectionFor(workload);
        var before = proof.Baseline;
        var previous = projection with
        {
            Image = before.Image,
            Replicas = before.Replicas,
            Strategy = before.Strategy,
            MaxSurge = before.MaxSurge,
            MaxUnavailable = before.MaxUnavailable,
            MinReadySeconds = before.MinReadySeconds,
            ProgressDeadlineSeconds = before.DeadlineSeconds,
            AdoptedSelector = before.Selector,
            AdoptedAccount = before.Account
        };
        var target = projection with { AdoptedSelector = before.Selector, AdoptedAccount = proof.Target.Account, Runtime = runtime };
        return new DeploymentIntent(4, proof.Provider, proof.Component, proof.Workload, proof.Placement, proof.PlacementRevision,
            proof.Namespace, original.Name, Guid.Parse(context.Key.DeploymentId.ToString()), context.ManagedIdentity, context.Key.Generation.Value,
            context.Marker, target, original.Uid, previous, takeover.Intent.Ownership.Operation);
    }

    internal static DeploymentReceipt UpdateReceipt(InternalActionContext context, int remaining = 256)
    {
        if (remaining < 1) throw new InvalidDataException("Update origin history exceeds bound.");
        var authority = context.Update ?? throw new InvalidDataException("Verified update preparation required.");
        var captured = DeploymentImageUpdate.Payload(DeploymentImageUpdate.Capture(authority.Original, context.Inputs,
            context.ApplicationVersion, authority.Intent, authority.Receipt, remaining, correctiveSettings: authority.Correction is not null,
            document: authority.Correction?.Document, selection: authority.Correction?.Selection));
        var previous = DeploymentIntents.DecodeReceipt(authority.Receipt);
        var originalGeneration = authority.Original.Key.Generation.Value;
        var generationMatches = (authority.Correction, authority.Replacement) switch
        {
            (null, null) => originalGeneration + 1 == context.Key.Generation.Value,
            (null, { } replacement) => replacement.ReplacedDesiredGeneration > 0 &&
                originalGeneration + 1 == replacement.ReplacedDesiredGeneration && replacement.ReplacedDesiredGeneration + 1 == context.Key.Generation.Value,
            ({ ExpectedDesired: > 0, InventoryFingerprint.Length: 64 } correction, null) =>
                correction.InventoryFingerprint.All(char.IsAsciiHexDigit) && correction.ExpectedDesired + 1 == context.Key.Generation.Value &&
                originalGeneration <= correction.ExpectedDesired && correction.ConfirmedIdentity == previous.Uid,
            _ => false
        };
        if (captured != authority.Delta || authority.Original.ManagedIdentity != context.ManagedIdentity ||
            authority.Original.Key.DeploymentId != context.Key.DeploymentId || !generationMatches)
            throw new InvalidDataException("Frozen update delta mismatch.");
        return previous;
    }
    public InternalObjectConfirmation? ObjectConfirmation(InternalActionContext context, string payload, string receipt)
    {
        if (!update && !adoption && DeploymentIntents.Decode(payload).Target.Runtime is null) return null;
        var decoded = DeploymentIntents.DecodeReceipt(receipt);
        if (!ValidateReceipt(context, payload, receipt, decoded.Source == ConfirmationSource.Observation)) throw new InvalidDataException("Deployment receipt invalid.");
        return new("deployment", Contract.OutputContract, 4, receipt, decoded.Uid);
    }

    public IReadOnlyList<ManifestLocalId> PreparationDocuments(InternalActionContext context)
    {
        var workload = Resolve(context);
        if (adoption)
        {
            _ = InternalAdoptionTakeoverAction.Proof(context);
            if (context.Inputs.Acquisitions.WorkloadAdoption?.Source == AdoptionConfigurationSource.PreviousSource) return [];
        }
        else if (context.RetainedAdoption is { } inherited)
            KubernetesAdoptionPlanning.ValidateRequest(workload, AdoptionConfigurationSource.HabyDelivery, inherited);
        else DeploymentIntents.ValidatePreparation(workload);
        var layout = context.Inputs.Configuration?.Layouts.Single(x => x.Component == workload.Input.Component)
            ?? throw new InvalidDataException("Frozen configuration unavailable.");
        if (workload.Declaration.Documents.Any(id => !layout.Documents.Any(d => d.Definition.Id == id)))
            throw new InvalidDataException("Selected Component document unavailable.");
        return workload.Declaration.Documents.OrderBy(x => x.Value, StringComparer.Ordinal).ToArray();
    }

    internal static EffectiveWorkload Resolve(InternalActionContext context)
    {
        if (context.Subject is not ProviderInput.Workload subject || context.Placement is null) throw new InvalidDataException("Deployment subject unavailable.");
        return Resolve(context.Inputs, context.ApplicationVersion, subject);
    }
    internal static EffectiveWorkload Resolve(DurablePlanningInputs inputs, string applicationVersion, ProviderInput.Workload subject)
    {
        var manifest = inputs.Providers.Declaration;
        var revisions = new List<PlacementRevisionInput>(); var assignments = new List<PlacementAssignment>();
        var pins = new Dictionary<(EnvironmentRecordId, ProviderAlias, PlacementReference), (Guid, PlacementDeclaration)>();
        foreach (var frozen in inputs.Providers.Entries.Values.Where(x => x.Input is ProviderInput.Workload))
        {
            var input = (ProviderInput.Workload)frozen.Input;
            var savedPin = frozen.Placement is { } saved ? InternalPlacementInput.Decode(saved) : throw new InvalidDataException("Frozen Placement unavailable.");
            var pin = savedPin.Declaration;
            var placement = KubernetesPlacementCodec.ToTyped(pin);
            var revision = new PlacementRevisionInput(frozen.Environment, frozen.Alias, frozen.Instance, frozen.Configuration, frozen.Implementation, placement);
            var existing = revisions.SingleOrDefault(x => x.Environment == frozen.Environment && x.Alias == frozen.Alias && x.Declaration.Reference == placement.Reference);
            var key = (frozen.Environment, frozen.Alias, placement.Reference);
            if (existing is null) { revisions.Add(revision); pins.Add(key, (savedPin.Id, pin)); }
            else if (existing.Provider != revision.Provider || existing.Configuration != revision.Configuration || existing.Implementation != revision.Implementation || pins[key] != (savedPin.Id, pin))
                throw new InvalidDataException("Conflicting frozen Placement revision.");
            var declaration = manifest.Spec.Components[input.Component].Workloads[input.Id];
            var scope = declaration.PlacementRef is { } selector ? new PlacementScope(frozen.Environment, frozen.Alias, Selector: selector) :
                new PlacementScope(frozen.Environment, frozen.Alias, manifest.ApplicationId, input.Component);
            var assignment = new PlacementAssignment(scope, placement.Reference);
            var selected = assignments.SingleOrDefault(x => x.Scope == scope);
            if (selected is null) assignments.Add(assignment);
            else if (selected.Revision != assignment.Revision) throw new InvalidDataException("Conflicting frozen Placement selection.");
        }
        // Resolve the complete frozen generation once, including cross-Workload name
        // collisions, before selecting this action's exact declared subject.
        var effective = KubernetesWorkloadPlanner.ResolvePreparation(manifest, ApplicationVersion.Create(applicationVersion),
            inputs.Providers, new PlacementInputs(revisions, assignments), inputs.Configuration
                ?? throw new InvalidDataException("Frozen configuration unavailable."));
        return effective.Single(x => x.Input == subject);
    }
    public bool Validate(InternalActionContext context, string payload)
    {
        try
        {
            var intent = DeploymentIntents.Decode(payload);
            return (update || adoption) == (intent.ExpectedUid is not null && intent.LastConfirmed is not null) && Prepare(context) == payload;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException) { return false; }
    }
    public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation)
    {
        try
        {
            if (!Validate(context, payload)) return false;
            var intent = DeploymentIntents.Decode(payload); var result = DeploymentIntents.DecodeReceipt(receipt);
            return result.Binding == intent.Binding && result.Namespace == intent.Namespace && result.Name == intent.Name && result.Owner == intent.Owner &&
                result.ManagedWorkload == intent.ManagedWorkload && result.TargetGeneration == intent.TargetGeneration && result.Operation == intent.Operation &&
                result.Source == (observation ? ConfirmationSource.Observation : ConfirmationSource.Response) &&
                (intent.ExpectedUid is null || result.Uid == intent.ExpectedUid) &&
                DeploymentIntents.Encode(intent with { Target = result.Projection }) == payload;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException) { return false; }
    }
    private DeploymentKernel Kernel(InternalActionContext context)
    {
        var config = new KubernetesProviderConfigurationCodec().DecodeTyped(context.Configuration.PayloadJson);
        var binding = new KubernetesBinding(context.Provider.Environment.ToString(), context.Provider.Instance.ToString(),
            context.Provider.Configuration.Value, context.Provider.Implementation.Value);
        var connection = new KubernetesConnection(binding, config.Endpoint, config.ServerCaPem, config.BearerToken, config.ClientCertificate, config.ClientPrivateKey, config.Tls);
        return fixtureKernel?.Invoke(connection) ?? new(connection, secrets);
    }
    private static InternalActionResult Result(KernelResult result) => new(result.Outcome switch
    {
        KernelOutcome.Confirmed => InternalActionOutcome.Confirmed,
        KernelOutcome.Uncertain => InternalActionOutcome.Uncertain,
        KernelOutcome.ObservationUnavailable => InternalActionOutcome.Unavailable,
        KernelOutcome.NotConfirmed => InternalActionOutcome.NotConfirmed,
        _ => InternalActionOutcome.Refused
    }, result.Code, result.Receipt is null ? null : DeploymentIntents.Encode(result.Receipt));
    public async ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token)
    {
        if (!Validate(context, payload)) return new(InternalActionOutcome.Refused, "intent-invalid");
        return Result(await Kernel(context).ExecuteAsync(DeploymentIntents.Decode(payload),
            VerifyAdoption(context), token));
    }
    public async ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token)
    {
        if (!Validate(context, payload)) return new(InternalActionOutcome.Refused, "intent-invalid");
        return Result(await Kernel(context).ObserveAsync(DeploymentIntents.Decode(payload),
            VerifyAdoption(context), token));
    }
}
