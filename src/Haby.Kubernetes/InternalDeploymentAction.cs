using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes.Contracts;
using Haby.Configuration.Contracts;
using System.Collections.Immutable;

namespace Haby.Kubernetes;

/// <summary>Internal exact CREATE or bounded same-identity UPDATE adapter. The UPDATE
/// registration requires catalog-verified original inputs and generation authority.</summary>
internal sealed class InternalDeploymentAction(ISecretStore secrets,
    Func<KubernetesConnection, DeploymentKernel>? fixtureKernel = null, bool update = false, Action<DeploymentRecipientDiagnostic>? recipientDiagnostic = null, bool adoption = false) : IInternalActionHandler, IInternalReadinessHandler, IInternalWorkloadUpdatePlanner, IInternalRecipientObserver, IInternalWorkloadCorrectionPlanner, IInternalWorkloadAdoptionPlanner, IInternalWorkloadMaintenance, IReplacementObserver, IInternalRemovalPlanner
{
    public void ValidateRemovalObservation(ConfirmedWorkloadFact fact, DurableActionPayload observation) =>
        _ = RemovalSnapshot.Decode(observation, DeploymentIntents.Decode(fact.Intent), DeploymentIntents.DecodeReceipt(fact.Receipt));

    public async Task<DurableActionPayload> ObserveRemovalAsync(InternalActionContext context,
        WorkloadMaintenanceBaseline? maintenance, WorkloadObjectTarget[] targets, WorkloadUpdateObject[] active, CancellationToken token)
    {
        if (context.ConfirmedFact is not { } fact || fact.Operation != context.Key ||
            fact.ManagedIdentity != context.ManagedIdentity || fact.Marker != context.Marker)
            throw new InvalidDataException("Retirement authority missing.");
        var planned = DeploymentIntents.Decode(fact.Intent);
        var saved = DeploymentIntents.DecodeReceipt(fact.Receipt);
        if (planned.Owner.ToString() != context.Key.DeploymentId.ToString() ||
            planned.ManagedWorkload != context.ManagedIdentity || planned.Operation != context.Marker ||
            planned.TargetGeneration != context.Key.Generation.Value ||
            planned.Binding != new KubernetesBinding(context.Provider.Environment.ToString(), context.Provider.Instance.ToString(),
                context.Provider.Configuration.Value, context.Provider.Implementation.Value))
            throw new InvalidDataException("Retirement target differs.");
        var configuration = new KubernetesProviderConfigurationCodec().DecodeTyped(context.Configuration.PayloadJson);
        if (configuration.Tls.Mode == KubernetesTlsMode.Insecure) throw new InvalidDataException("Authenticated target required.");
        try
        {
            using var access = await KubernetesClientFactory.CreateAccess(context.Provider.Environment, configuration, secrets, token,
                handlers: [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes)]);
            return await RemovalPreflight.ObserveAsync(access.Client, planned, saved, maintenance, targets, token,
                ct => KubernetesAdoptionObjects.ConfirmRemovalDependenciesAsync(access.Client, context, saved, active, ct));
        }
        catch (Exception error) when (error is k8s.Autorest.HttpOperationException or HttpRequestException or
            ArgumentException or InvalidOperationException or System.Text.Json.JsonException or FormatException or OverflowException or IOException)
        { throw new InvalidDataException("Removal observation unavailable."); }
    }

    public async ValueTask<ObservedWorkloadAcquisition> ObserveProgressAsync(ReplacementProgress progress, CancellationToken token)
    {
        if (update || adoption) throw new InvalidDataException("Replacement observation unavailable.");
        var context = progress.Context;
        var configuration = new KubernetesProviderConfigurationCodec().DecodeTyped(context.Configuration.PayloadJson);
        using var access = await KubernetesClientFactory.CreateAccess(context.Provider.Environment, configuration, secrets, token,
            handlers: [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes)]);
        return await ReplacementPreflight.ObserveProgressAsync(access.Client, progress, token);
    }

    public async ValueTask<ObservedWorkloadAcquisition> ObserveAcquisitionAsync(InternalActionContext context,
        WorkloadAcquisitionMode mode, CancellationToken token)
    {
        if (update || adoption) throw new InvalidDataException("Workload acquisition planning capability unavailable.");
        var effective = Resolve(context);
        var configuration = new KubernetesProviderConfigurationCodec().DecodeTyped(context.Configuration.PayloadJson);
        ReplacementTarget? target = null;
        if (context.ReplacementCandidate)
        {
            if (mode != WorkloadAcquisitionMode.AdoptOrCreate || configuration.Tls.Mode == KubernetesTlsMode.Insecure)
                throw new InvalidDataException("Verified replacement target required.");
            // Assignment is review provenance only. Catalog authority separately pins the effective revision.
            var source = context.Adoption is null ? context.PlacementAssignment :
                KubernetesAdoptionObjects.Decode(context.Adoption).Replacement?.Target.Assignment;
            target = new(configuration.Endpoint.AbsoluteUri, source ?? throw new InvalidDataException("Missing reviewed Placement."));
        }
        using var access = await KubernetesClientFactory.CreateAccess(context.Provider.Environment, configuration, secrets, token,
            handlers: [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes)]);
        try { return await KubernetesAdoptionPlanning.ObserveAcquisitionAsync(access.Client, effective, mode, token, target); }
        catch (InvalidDataException error) when (target is not null && error.InnerException is WorkloadContractException refusal)
        {
            var parts = refusal.Code.Split('.');
            if (parts.Length is < 2 or > 3 || parts[0] != "replacement" ||
                parts[1] is not ("containers" or "initContainers" or "ephemeralContainers" or "envFrom" or "volumeDevices" or
                    "env" or "volumes" or "volumeMounts" or "template" or "pod-settings" or "container-settings" or
                    "pull-credentials" or "imagePullPolicy" or "resources")) throw;
            var category = parts.Length == 3 && parts[2] is "count" or "entry" or "mode" or "changed" ? parts[2] : "unsupported";
            throw new ReplacementInputRefusedException(new(effective.Input, effective.Declaration.ContainerName, parts[1], category));
        }
    }

    public DurableActionPayload CaptureUpdate(InternalActionContext previous, DurablePlanningInputs target, string targetVersion, string intent, string receipt) =>
        CaptureUpdate(previous, target, targetVersion, intent, receipt, null);
    public DurableActionPayload CaptureUpdate(InternalActionContext previous, DurablePlanningInputs target, string targetVersion, string intent, string receipt, DurablePlanningInputs? applied) =>
        DeploymentImageUpdate.Payload(DeploymentImageUpdate.Capture(previous, target, targetVersion, intent, receipt, applied: applied));
    public CorrectiveReplicaDelta? SupersedingReplicas(DurableActionPayload delta, WorkloadMaintenanceBaseline scale) =>
        DeploymentImageUpdate.SupersedingReplicas(delta, scale);

    public bool SupportsDisjointResourceRelease(DurablePlanningInputs source, DurablePlanningInputs target,
        WorkloadComposition release, IReadOnlyList<string> removed, IReadOnlyList<string> restored) =>
        release.Shared.IsEmpty && (release.ProvisionedTransition ? removed.Count + restored.Count == 0 : (removed.Count > 0) != (restored.Count > 0)) &&
        WorkloadUpdateInputs.SameReleaseSettings(source, target, release, removed, restored);

    public bool SameDeploymentSettings(InternalActionContext previous, DurablePlanningInputs target, string targetVersion)
    {
        if (previous.Subject is not ProviderInput.Workload subject ||
            !(previous.ReleaseComposition is null ? WorkloadUpdateInputs.SameApartFromDeploymentSettings(previous.Inputs, target) :
                WorkloadUpdateInputs.SameReleaseSettings(previous, target))) return false;
        var before = DeploymentIntents.ProjectionFor(Resolve(previous));
        var after = DeploymentIntents.ProjectionFor(Resolve(target, targetVersion, subject));
        if (previous.MaintenanceTarget?.StopReference is not null) before = before with { Replicas = after.Replicas };
        if (before.Replicas != after.Replicas && previous.MaintenanceTarget is { StopReference: null, EffectiveReplicas: > 0 } scale)
            before = before with { Replicas = scale.EffectiveReplicas };
        return DeploymentResources.Same(before.Resources, after.Resources) &&
            System.Text.Json.JsonSerializer.Serialize(before, KernelJson.Default.DeploymentProjection) ==
            System.Text.Json.JsonSerializer.Serialize(after with { Resources = before.Resources }, KernelJson.Default.DeploymentProjection);
    }

    public bool CanRetainDelivery(InternalActionContext previous, DurablePlanningInputs target, string targetVersion,
        string receipt, InternalPreparedRuntime runtime)
    {
        if (previous.Subject is not ProviderInput.Workload subject || DeploymentIntents.DecodeReceipt(receipt).Projection.Runtime is not { } before)
            return false;
        var workload = Resolve(target, targetVersion, subject);
        var context = previous with { Inputs = target, Provider = target.Providers.Entries[subject], ApplicationVersion = targetVersion, Runtime = runtime };
        return PrepareRuntime(context, workload) == before;
    }
    public bool ChangesLabels(InternalActionContext deployment, DurablePlanningInputs target, string targetVersion) =>
        !(Resolve(deployment).Declaration.Selection?.Labels.AsEnumerable() ?? []).SequenceEqual(
            Resolve(target, targetVersion, (ProviderInput.Workload)deployment.Subject).Declaration.Selection?.Labels.AsEnumerable() ?? []);

    public bool UsesCompanionTransitions(InternalActionContext deployment) => Resolve(deployment).Declaration.Services is not null;
    public WorkloadCompanionUpdate[]? CaptureCompanionUpdates(InternalActionContext deployment, DurablePlanningInputs previous,
        string previousVersion, DurablePlanningInputs target, string targetVersion, string deploymentReceipt,
        IReadOnlyList<WorkloadUpdateObject> objects, IReadOnlyList<WorkloadCompanionUpdate>? frozen = null) => NamedNetworkChanges.CaptureServiceUpdates(deployment, previous, previousVersion, target, targetVersion, deploymentReceipt, objects, frozen);
    public async ValueTask<WorkloadCompanionUpdate[]> ObserveCompanionUpdatesAsync(InternalActionContext deployment, DurablePlanningInputs target,
        string targetVersion, WorkloadCompanionUpdate[] updates, WorkloadAcquisitionMode mode, CancellationToken token)
    {
        var configuration = new KubernetesProviderConfigurationCodec().DecodeTyped(deployment.Configuration.PayloadJson);
        using var access = await KubernetesClientFactory.CreateAccess(deployment.Provider.Environment, configuration, secrets, token,
            handlers: [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes)]);
        try
        {
            if (updates.Length == 0)
            {
                var proposed = deployment with { Inputs = target, ApplicationVersion = targetVersion };
                if (deployment.ConfirmedFact?.CurrentCompanions is not null)
                    await KubernetesAdoptionObjects.ConfirmCurrentDependenciesAsync(access.Client, proposed, deployment, token, null);
                else await KubernetesAdoptionObjects.ConfirmLegacyDependenciesAsync(access.Client, proposed, token, null);
                return [];
            }
            return await NamedNetworkChanges.ObserveAsync(access.Client, Resolve(target, targetVersion, (ProviderInput.Workload)deployment.Subject), updates, mode,
                deployment.CompanionScope?.Current ?? throw new InvalidDataException("Current companions unavailable."), token);
        }
        catch (Exception error) when (error is k8s.Autorest.HttpOperationException or HttpRequestException or System.Text.Json.JsonException or InvalidOperationException or NullReferenceException)
        { throw new InvalidDataException("Companion observation unavailable."); }
        catch (WorkloadContractException) { throw new InvalidDataException("Current Workload label observation unavailable."); }
    }
    public CorrectivePhysicalUpdate CapturePhysicalCorrection(InternalActionContext current, DurablePlanningInputs target,
        string targetVersion, CorrectivePhysicalWorkloadFact physical, CorrectiveDocumentDelta? document = null,
        CorrectiveSelectionDelta? selection = null) => DeploymentImageUpdate.CapturePhysicalCorrection(current, target, targetVersion, physical, document, selection, adoptedTarget: adoption);
    public CorrectiveConfirmedObject CaptureConfirmedObject(InternalActionContext previous, string intent, string receipt)
    {
        var captured = DeploymentImageUpdate.Capture(previous, previous.Inputs, previous.ApplicationVersion, intent, receipt);
        return new(captured.Uid, captured.PreviousImage);
    }
    public CorrectiveImageDelta CaptureCorrection(DurablePlanningInputs previous, string previousVersion,
        DurablePlanningInputs target, string targetVersion, ProviderInput.Workload subject, WorkloadAdoptionMember? retainedAdoption = null)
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
        ValidateRetainedAdoption(next, retainedAdoption);
        DeploymentIntents.ValidatePreparation(next, retainedAdoption is not null);
        return new(old.ImageReference, next.ImageReference, DeploymentImageUpdate.CaptureReplicas(old, next),
            DeploymentImageUpdate.CaptureMinReadySeconds(old, next), DeploymentImageUpdate.CaptureRolloutSeconds(old, next), document, selection);
    }
    internal static void ValidateRetainedAdoption(EffectiveWorkload workload, WorkloadAdoptionMember? retainedAdoption)
    {
        if (retainedAdoption is { } member && (member.Component != workload.Input.Component.Value || member.Workload != workload.Input.Id.Value ||
            member.Provider.ToString() != workload.Provider.Instance.ToString() || member.Configuration != workload.Provider.Configuration.Value ||
            member.Scope != workload.Placement.Declaration.Namespace || !member.Objects.Select(item => item.Role).ToHashSet(StringComparer.Ordinal)
                .SetEquals(workload.Objects.Select(item => KubernetesAdoptionPlanning.Role(workload, item)))))
            throw new InvalidDataException("Retained corrective dependency selection differs.");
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
    public int ObservationCalls(string intent) => DeploymentIntents.Decode(intent).StopReference is null ? MaximumObservationCalls : 7;
    public bool ValidateRecipients(string intent, string receipt, RecipientObservation observation) => DeploymentRecipients.Validate(intent, receipt, observation);
    public int ObservationSeconds(string intent, string receipt) => DeploymentReadiness.Budget(intent, receipt);
    public bool ValidateObservation(string intent, string receipt, RolloutObservation observation) => DeploymentReadiness.Validate(intent, receipt, observation);
    public async ValueTask<RolloutObservation> ReadinessAsync(InternalActionContext context, string intent, string receipt, CancellationToken token) =>
        await Kernel(context).ReadinessAsync(DeploymentIntents.Decode(intent), DeploymentIntents.DecodeReceipt(receipt), token,
            verifyAdoption: VerifyAdoption(context), replacement: Recreates(context));
    public async ValueTask<RolloutObservation> ReadinessAsync(InternalActionContext context, string intent, string receipt,
        IReadinessReadAdmission admission, CancellationToken token) =>
        await Kernel(context).ReadinessAsync(DeploymentIntents.Decode(intent), DeploymentIntents.DecodeReceipt(receipt), token, admission,
            VerifyAdoption(context, admission), Recreates(context));

    private static bool Recreates(InternalActionContext context) =>
        context.Adoption is not null && context.AdoptionReceipts?.ContainsKey(WorkloadAdoptionAction.Delete) == true;

    internal Func<k8s.Kubernetes, CancellationToken, Task>? VerifyAdoption(InternalActionContext context, IReadinessReadAdmission? admission = null)
    {
        var original = context;
        while (original.Adoption is null && original.Update is { } previous) original = previous.Original;
        if (original.Adoption is null)
        {
            if (context.RetainedAdoption is null) return null;
            if (original.ConfirmedFact is null)
                throw new InvalidDataException("Direct retained Workload dependency proof unavailable.");
            if (context.Update?.CurrentCompanions is null && context.ConfirmedFact?.CurrentCompanions is null)
                return (client, ct) => KubernetesAdoptionObjects.ConfirmLegacyDependenciesAsync(client, context, ct, admission);
            return (client, ct) => KubernetesAdoptionObjects.ConfirmCurrentDependenciesAsync(client, context, original, ct, admission);
        }
        if (context.Update?.CurrentCompanions is not null)
            return (client, ct) => KubernetesAdoptionObjects.ConfirmCurrentDependenciesAsync(client, context, original, ct, admission);
        return async (client, ct) =>
        {
            if (Recreates(context))
                await ReplacementPreflight.VerifyRecoveryAsync(client, context, admission, ct);
            await KubernetesAdoptionObjects.ConfirmDependenciesAsync(client, original, ct, admission);
        };
    }
    public WorkloadObjectTarget DescribeOwnedObject(OwnedObjectOrigin origin, string intent, string receipt) =>
        KubernetesRemovalReview.Deployment(origin, intent, receipt);
    public InternalManagedTarget ManagedTarget(InternalActionContext context) => RuntimeIdentityCodec.Target(Resolve(context));
    public string Prepare(InternalActionContext context)
    {
        var workload = Resolve(context);
        var runtime = PrepareRuntime(context, workload);
        if (adoption) return DeploymentIntents.Encode(AdoptionIntent(context, workload, runtime));
        if (context.Adoption is not null) throw new InvalidDataException("Ordinary deployment action cannot consume adoption proof.");
        DeploymentReceipt? previous = null;
        if (update) previous = UpdateReceipt(context);
        else if (context.Update is not null) throw new InvalidDataException("CREATE cannot consume update authority.");
        return DeploymentIntents.Encode(DeploymentIntents.PrepareWithSelection(workload, Guid.Parse(context.Key.DeploymentId.ToString()),
            context.ManagedIdentity, context.Key.Generation.Value, context.Marker, previous, runtime, SelectedDocumentDelta(context), retainedDependencies: context.RetainedAdoption is not null ||
                context.Update?.Original.Inputs.Acquisitions.WorkloadDependencies is not null, maintenance: context.Update?.Maintenance,
                supersedesScale: DeploymentImageUpdate.SupersedesScale(context.Update)));
    }

    internal static DeploymentRuntime? PrepareRuntime(InternalActionContext context, EffectiveWorkload workload)
    {
        DeploymentRuntime? runtime = null;
        if (!workload.Declaration.Documents.IsEmpty)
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
        return runtime;
    }

    internal static CorrectiveSelectionDelta? SelectedDocumentDelta(InternalActionContext context)
    {
        var selection = context.Update?.Correction?.Selection;
        return selection is not null && context.Subject is ProviderInput.Workload subject &&
            selection.Component == subject.Component.Value && selection.Workload == subject.Id.Value ? selection : null;
    }

    internal static DeploymentIntent AdoptionIntent(InternalActionContext context, EffectiveWorkload workload, DeploymentRuntime? runtime)
    {
        var proof = InternalAdoptionTakeoverAction.Proof(context);
        var original = proof.Objects.Single(x => x.Role == "deployment");
        if ((proof.Documents.Length != 0) != (runtime is not null) ||
            proof.Objects.Any(x => x.Role == "service-account") &&
                runtime?.ServiceAccount != proof.Target.Account)
            throw new InvalidDataException("Adoption target proof differs.");
        if (original.Action == AdoptionObjectAction.Replace)
        {
            if (context.AdoptionReceipts is null || !context.AdoptionReceipts.TryGetValue(WorkloadAdoptionAction.Delete, out var receipt))
                throw new InvalidDataException("Confirmed replacement deletion required.");
            var removed = System.Text.Json.JsonSerializer.Deserialize(receipt, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
            var owner = Guid.Parse(context.Key.DeploymentId.ToString());
            if (removed is not { Retired: true, Network: null, Intent: { Version: 1, Role: WorkloadAdoptionAction.Delete } } ||
                removed.Uid != original.Uid || removed.Intent.Ownership.Owner != owner || removed.Intent.Ownership.Managed != context.ManagedIdentity ||
                removed.Intent.Ownership.Generation != context.Key.Generation.Value || removed.Intent.Ownership.Operation == Guid.Empty ||
                removed.Intent.Ownership.Operation == context.Marker ||
                System.Text.Json.JsonSerializer.Serialize(removed.Intent.Baseline, AdoptionProofJson.Default.KubernetesAdoptionProof) !=
                System.Text.Json.JsonSerializer.Serialize(proof, AdoptionProofJson.Default.KubernetesAdoptionProof))
                throw new InvalidDataException("Confirmed replacement deletion differs.");
            return DeploymentIntents.PrepareWithSelection(workload, owner, context.ManagedIdentity,
                context.Key.Generation.Value, context.Marker, null, runtime, null, acquisition: proof);
        }
        if (original.Uid is null)
        {
            if (proof.Baseline is not null) throw new InvalidDataException("Unexpected Deployment adoption baseline.");
            return DeploymentIntents.PrepareWithSelection(workload, Guid.Parse(context.Key.DeploymentId.ToString()), context.ManagedIdentity,
                context.Key.Generation.Value, context.Marker, null, runtime, null, acquisition: proof);
        }
        var projection = DeploymentIntents.ProjectionFor(workload);
        var before = proof.Baseline ?? throw new InvalidDataException("Deployment adoption baseline unavailable.");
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
            context.Marker, target, original.Uid, previous, AdoptsObject: true);
    }

    internal static DeploymentReceipt UpdateReceipt(InternalActionContext context, int remaining = 256)
    {
        if (remaining < 1) throw new InvalidDataException("Update origin history exceeds bound.");
        var authority = context.Update ?? throw new InvalidDataException("Verified update preparation required.");
        if (authority.Correction is { } corrective &&
            (corrective.Physical.Intent != authority.Intent || corrective.Physical.Receipt != authority.Receipt))
            throw new InvalidDataException("Frozen corrective physical evidence differs.");
        var captured = authority.Correction is { } correctionOrigin
            ? DeploymentImageUpdate.CapturePhysicalCorrection(authority.Original, context.Inputs, context.ApplicationVersion,
                correctionOrigin.Physical, correctionOrigin.Document, correctionOrigin.Selection).Delta
            : DeploymentImageUpdate.Payload(DeploymentImageUpdate.Capture(authority.Original, context.Inputs,
                context.ApplicationVersion, authority.Intent, authority.Receipt, remaining, applied: authority.AppliedInputs));
        var previous = DeploymentIntents.DecodeReceipt(authority.Receipt);
        var originalGeneration = authority.Original.Key.Generation.Value;
        var baselineGeneration = authority.RetainedThrough ?? originalGeneration;
        var generationMatches = (authority.Correction, authority.Replacement, authority.RetainedThrough) switch
        {
            (null, null, _) => originalGeneration <= baselineGeneration && baselineGeneration + 1 == context.Key.Generation.Value,
            (null, { } replacement, _) => originalGeneration <= baselineGeneration &&
                baselineGeneration + 1 == replacement.ReplacedDesiredGeneration && replacement.ReplacedDesiredGeneration + 1 == context.Key.Generation.Value,
            ({ ExpectedDesired: > 0, InventoryFingerprint.Length: 64 } correction, null, null) =>
                correction.InventoryFingerprint.All(char.IsAsciiHexDigit) && correction.ExpectedDesired + 1 == context.Key.Generation.Value &&
                originalGeneration <= correction.ExpectedDesired && correction.ConfirmedIdentity == previous.Uid,
            _ => false
        };
        if (captured != authority.Delta || authority.Original.ManagedIdentity != context.ManagedIdentity ||
            authority.Original.Key.DeploymentId != context.Key.DeploymentId || !generationMatches)
            throw new InvalidDataException("Frozen update delta mismatch.");
        if (authority.Original.ConfirmedFact?.RetainedScale is { StopReference: null } retained)
            previous = previous with { Projection = previous.Projection with { Replicas = retained.EffectiveReplicas } };
        return previous;
    }
    public InternalObjectConfirmation? ObjectConfirmation(InternalActionContext context, string payload, string receipt)
    {
        var decoded = DeploymentIntents.DecodeReceipt(receipt);
        if (!ValidateReceipt(context, payload, receipt, decoded.Source == ConfirmationSource.Observation)) throw new InvalidDataException("Deployment receipt invalid.");
        return new("deployment", Contract.OutputContract, 4, receipt, decoded.Uid);
    }

    public IReadOnlyList<ManifestLocalId> PreparationDocuments(InternalActionContext context)
    {
        var workload = Resolve(context);
        if (adoption && (context.ConfirmedFact is null || context.RetainedAdoption is null))
        {
            _ = InternalAdoptionTakeoverAction.Proof(context);
        }
        else if (context.RetainedAdoption is { } inherited)
            KubernetesAdoptionPlanning.ValidateRequest(workload, inherited, retainedNamedMembership: true);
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
            return (update || intent.AdoptsObject) == (intent.ExpectedUid is not null && intent.LastConfirmed is not null) &&
                (context.ConfirmedFact is { } fact ? DeploymentImageUpdate.MatchesConfirmedFact(context, payload, fact.Receipt, Resolve(context)) : Prepare(context) == payload);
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
                result.ManagedWorkload == intent.ManagedWorkload && result.TargetGeneration == intent.TargetGeneration && result.Operation == intent.Operation && result.StopReference == intent.StopReference &&
                result.Source == (observation ? ConfirmationSource.Observation : ConfirmationSource.Response) &&
                (intent.ExpectedUid is null || result.Uid == intent.ExpectedUid) &&
                (context.AdoptionReceipts?.ContainsKey(WorkloadAdoptionAction.Delete) != true ||
                    InternalAdoptionTakeoverAction.Proof(context).Objects.Single(x => x.Role == "deployment").Uid != result.Uid) &&
                DeploymentIntents.Encode(intent with { Target = result.Projection }) == payload;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException) { return false; }
    }
    private bool ValidateMaintenanceOrigin(InternalActionContext origin, string intent, string receipt) =>
        ValidateReceipt(origin, intent, receipt, DeploymentIntents.DecodeReceipt(receipt).Source == ConfirmationSource.Observation);

    public async ValueTask<WorkloadMaintenanceSnapshot?> CaptureMaintenanceAsync(InternalActionContext origin, string intent, string receipt, CancellationToken token) =>
        ValidateMaintenanceOrigin(origin, intent, receipt) ? await Kernel(origin).CaptureMaintenanceAsync(DeploymentIntents.Decode(intent), DeploymentIntents.DecodeReceipt(receipt), token, VerifyAdoption(origin)) : null;

    public WorkloadMaintenanceEffect PrepareMaintenance(InternalActionContext origin, string intent, string receipt, Guid request,
        WorkloadMaintenanceKind kind, WorkloadMaintenanceSnapshot before, int targetReplicas)
    {
        if (!ValidateMaintenanceOrigin(origin, intent, receipt)) throw new InvalidDataException("Maintenance origin unavailable.");
        return DeploymentMaintenance.Prepare(DeploymentIntents.Decode(intent), DeploymentIntents.DecodeReceipt(receipt), request, kind, before, targetReplicas);
    }

    public async ValueTask<WorkloadMaintenanceResult> ExecuteMaintenanceAsync(InternalActionContext origin, string intent, string receipt,
        WorkloadMaintenanceEffect effect, CancellationToken token) =>
        ValidateMaintenanceOrigin(origin, intent, receipt) ? await Kernel(origin).ExecuteMaintenanceAsync(DeploymentIntents.Decode(intent), DeploymentIntents.DecodeReceipt(receipt), effect, token, VerifyAdoption(origin)) : new(WorkloadMaintenanceOutcome.Conflict, "maintenance-origin-unavailable");

    public async ValueTask<WorkloadMaintenanceResult> ObserveMaintenanceAsync(InternalActionContext origin, string intent, string receipt,
        WorkloadMaintenanceEffect effect, CancellationToken token, IReadinessReadAdmission? dependencyReads = null) =>
        ValidateMaintenanceOrigin(origin, intent, receipt)
            ? await Kernel(origin).ObserveMaintenanceAsync(DeploymentIntents.Decode(intent), DeploymentIntents.DecodeReceipt(receipt),
                effect, token, VerifyAdoption(origin, dependencyReads),
                origin.ConfirmedFact is { WrittenScaleSuperseded: false, Maintenance: { } written } &&
                    written.Request == effect.Request ? written : null)
            : new(WorkloadMaintenanceOutcome.Conflict, "maintenance-origin-unavailable");

    private DeploymentKernel Kernel(InternalActionContext context)
    {
        var config = new KubernetesProviderConfigurationCodec().DecodeTyped(context.Configuration.PayloadJson);
        var binding = new KubernetesBinding(context.Provider.Environment.ToString(), context.Provider.Instance.ToString(),
            context.Provider.Configuration.Value, context.Provider.Implementation.Value);
        var connection = new KubernetesConnection(binding, config.Endpoint, config.ServerCaPem, config.BearerToken, config.ClientCertificate, config.ClientPrivateKey, config.Tls);
        var declaration = Resolve(context).Declaration;
        return fixtureKernel?.Invoke(connection) ?? new(connection, secrets, declaration.Services is not null || declaration.Selection is not null ||
            context.Adoption is not null || context.RetainedAdoption is not null || context.Update?.Original.Adoption is not null);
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
        var check = VerifyAdoption(context);
        if (Recreates(context))
        {
            var proof = InternalAdoptionTakeoverAction.Proof(context);
            check = async (client, ct) =>
            {
                await ReplacementPreflight.RecheckAsync(client, context, proof, false, ct);
                await KubernetesAdoptionObjects.ConfirmDependenciesAsync(client, context, ct, requireVacancy: true);
            };
        }
        return Result(await Kernel(context).ExecuteAsync(DeploymentIntents.Decode(payload), check, token, Recreates(context)));
    }
    public async ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token)
    {
        if (!Validate(context, payload)) return new(InternalActionOutcome.Refused, "intent-invalid");
        return Result(await Kernel(context).ObserveAsync(DeploymentIntents.Decode(payload),
            VerifyAdoption(context), token, Recreates(context)));
    }
}
