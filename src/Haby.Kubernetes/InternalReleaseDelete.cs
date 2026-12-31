using System.Text.Json;
using Haby.Application;
using Haby.Kubernetes.Contracts;
using k8s.Autorest;

namespace Haby.Kubernetes;

internal sealed class InternalReleaseDelete(ISecretStore secrets,
    Func<CancellationToken, ValueTask<KernelClient>>? fixture = null) : IInternalDeletionHandler
{
    public InternalActionContract Contract { get; } = new("kubernetes.workload/v1alpha1", KubernetesProviderConfigurationCodec.Kind,
        KubernetesProviderConfigurationCodec.Shape, KubernetesProviderConfigurationCodec.Implementation,
        "haby.kubernetes.release-delete/v1", "haby.kubernetes.removal-intent/v1", "haby.kubernetes.removal-receipt/v1");
    public bool ObservationRecovery => true;

    public WorkloadDeletionStage? DeletionStage(WorkloadDeletion deletion) =>
        deletion.Owner.Target.Contract == "haby.kubernetes.workload-target/v1" ? RemovalJournal.Stage(deletion) : null;

    public int VacancyCalls(WorkloadDeletion final, RecipientObservationOptions options)
    {
        options.Validate();
        var last = final.Owner.Facts.Where(item => !item.Retired && item.Role != "primary-action")
            .Select(item => new WorkloadDeletion(final.Owner, item)).OrderBy(RemovalJournal.Stage)
            .ThenBy(item => item.Operation, StringComparer.Ordinal).LastOrDefault();
        if (last != final || RemovalJournal.Stage(final) is not (WorkloadDeletionStage.Controller or WorkloadDeletionStage.RuntimeIdentity) ||
            options.MaximumObjects < NamedServiceExclusivity.MaximumObjects ||
            options.MaximumResponseBytes < NamedServiceExclusivity.MaximumResponseBytes) throw Invalid();
        // Authentication, namespace and HPA; three reads per network role
        // and final target; nine controller/recipient lists, final Deployment
        // GET and namespace continuity. The observer never requests DELETE.
        var network = final.Owner.Facts.Count(item => !item.Retired && item.Role.StartsWith("adopted-", StringComparison.Ordinal));
        var calls = checked(3 + 3 * (network + 1) + 10 + 1);
        return calls <= options.MaximumCalls ? calls : throw Invalid();
    }

    public string Prepare(InternalActionContext context)
    {
        var preparation = context.Deletion ?? throw Invalid();
        var original = preparation.Original;
        var step = preparation.Step;
        var owner = step.Owner;
        if (context.ActionMember != step.Member || context.Subject != step.Subject || context.ManagedIdentity != owner.ManagedIdentity ||
            original.Subject != context.Subject || original.ManagedIdentity != context.ManagedIdentity ||
            original.Provider != context.Provider || original.Configuration != context.Configuration ||
            original.Key.DeploymentId != context.Key.DeploymentId || original.Marker == context.Marker ||
            original.Provider.Instance.ToString() != owner.Provider.ToString() || original.Provider.Configuration.Value != owner.Configuration ||
            original.ConfirmedFact is not { } fact || fact.Operation != original.Key || fact.Marker != original.Marker ||
            fact.ManagedIdentity != original.ManagedIdentity || original.Runtime is not null || original.Update is not null ||
            original.Deletion is not null || original.InstallationId != context.InstallationId)
            throw Invalid();

        var controller = owner.Facts.Single(item => item.Role == "deployment");
        if (controller.ReceiptHash != ResourcesReadyCheckpointCodec.Hash(fact.Receipt) ||
            controller.OriginGeneration != original.Key.Generation.Value || controller.Operation != original.Key.OperationId.Value ||
            controller.Target != KubernetesRemovalReview.Deployment(new("deployment", Guid.Parse(original.Key.DeploymentId.ToString()),
                owner.ManagedIdentity, original.Marker, controller.OriginGeneration, original.Provider, owner.Target,
                controller.Observation is not null), fact.Intent, fact.Receipt)) throw Invalid();
        _ = RemovalSnapshot.Decode(owner.Observation, DeploymentIntents.Decode(fact.Intent), DeploymentIntents.DecodeReceipt(fact.Receipt));
        var active = owner.Facts.Where(item => !item.Retired && item.Role != "primary-action").ToArray();
        if (active.Length != preparation.Active.Length + 1) throw Invalid();
        foreach (var item in active.Where(item => item.Role != "deployment"))
        {
            var proof = preparation.Active.Single(value => value.Role == item.Role);
            if (proof.ManagedIdentity != owner.ManagedIdentity || proof.OriginOperation != item.Operation ||
                proof.OriginGeneration != item.OriginGeneration || proof.Contract != item.Contract || proof.Format != item.Format ||
                proof.Retired || ResourcesReadyCheckpointCodec.Hash(proof.Payload) != item.ReceiptHash) throw Invalid();
        }
        var order = active.Select(item => new WorkloadDeletion(owner, item)).OrderBy(RemovalJournal.Stage)
            .ThenBy(item => item.Operation, StringComparer.Ordinal).Select(item => item.Operation).ToArray();
        if (!order.TakeWhile(id => id != step.Operation).SequenceEqual(preparation.Predecessors)) throw Invalid();
        return RemovalJournal.Prepare(step, context.Key, context.Marker);
    }

    public bool Validate(InternalActionContext context, string payload)
    {
        try { return Prepare(context) == payload; }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException or JsonException)
        { return false; }
    }

    public bool ValidateDeletion(WorkloadDeletion deletion, DurableOperationKey key, Guid marker, string intent, string receipt, bool observed)
        => RemovalJournal.Matches(deletion, key, marker, intent, receipt, observed);

    public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation)
        => Validate(context, payload) && ValidateDeletion(context.Deletion!.Step, context.Key, context.Marker, payload, receipt, observation);

    public ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token)
        => RunAsync(context, payload, false, token);
    public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token)
        => RunAsync(context, payload, true, token);

    private async ValueTask<InternalActionResult> RunAsync(InternalActionContext context, string payload, bool observing, CancellationToken token)
    {
        if (!Validate(context, payload)) return new(InternalActionOutcome.Refused, "release-intent");
        var preparation = context.Deletion!;
        var step = preparation.Step;
        var original = preparation.Original;
        var active = preparation.Active;
        var fact = original.ConfirmedFact!;
        var intent = DeploymentIntents.Decode(fact.Intent);
        var receipt = DeploymentIntents.DecodeReceipt(fact.Receipt);
        var owner = step.Owner;
        var snapshot = RemovalSnapshot.Decode(owner.Observation, intent, receipt);
        var controller = KubernetesWorkloadPlanDescriber.RemovalDeployment(owner);
        var target = step.Origin.Target!;
        var stage = RemovalJournal.Stage(step);
        var earlier = owner.Facts.Where(item => !item.Retired && item.Role != "primary-action" &&
            preparation.Predecessors.Contains(new WorkloadDeletion(owner, item).Operation, StringComparer.Ordinal)).ToArray();
        var network = earlier.Where(item => item.Role.StartsWith("adopted-", StringComparison.Ordinal))
            .ToDictionary(item => item.Role[8..], item => item.Target!, StringComparer.Ordinal);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var sent = false;
        try
        {
            var configuration = new KubernetesProviderConfigurationCodec().DecodeTyped(original.Configuration.PayloadJson);
            if (configuration.Tls.Mode == KubernetesTlsMode.Insecure) throw Invalid();
            using var access = fixture is null
                ? await KubernetesClientFactory.CreateAccess(original.Provider.Environment, configuration, secrets, ct,
                    handlers: [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes)])
                : await fixture(ct);
            var client = access.Client;
            if (!observing)
            {
                var progress = new RemovalDependencies(snapshot.NamespaceUid, network);
                Task Remaining(CancellationToken cancellation) =>
                    KubernetesAdoptionObjects.ConfirmRemovalDependenciesAsync(client, original, receipt, active, cancellation, progress);
                void Mark() => sent = true;
                switch (stage)
                {
                    case WorkloadDeletionStage.Controller:
                        await RemovalPreflight.DeleteDeploymentAsync(client, intent, receipt, owner.Maintenance,
                            owner.Observation, Remaining, Mark, ct);
                        break;
                    case WorkloadDeletionStage.Route or WorkloadDeletionStage.Network:
                        await RemovalPreflight.DeleteNetworkAsync(client, intent, receipt, owner.Maintenance,
                            owner.Observation, step.Origin.Role[8..], target, progress, Remaining, Mark, ct);
                        break;
                    case WorkloadDeletionStage.RuntimeIdentity:
                        var account = RuntimeIdentityCodec.Receipt(active.Single(item => item.Role == RuntimeIdentityCodec.Role).Payload);
                        if (account.Intent.Installation != original.InstallationId || account.Intent.Binding != receipt.Binding ||
                            account.Intent.Owner != receipt.Owner || account.Uid != receipt.Projection.Runtime?.ServiceAccountUid) throw Invalid();
                        foreach (var previous in network.Values)
                            if (!await RemovalVacancy.ObservedAsync(client, previous, snapshot.NamespaceUid, ct)) throw Invalid();
                        await RemovalPreflight.DeleteAccountAsync(client, target, account, controller, snapshot, Mark, ct);
                        break;
                    default: throw Invalid();
                }
            }
            if (await ReplacementPreflight.RequireProviderAsync(client, controller.Scope, controller.Name, ct) != snapshot.NamespaceUid)
                throw Invalid();
            foreach (var previous in network.Values)
                if (!await RemovalVacancy.ObservedAsync(client, previous, snapshot.NamespaceUid, ct)) throw Invalid();
            if (!await RemovalVacancy.ObservedAsync(client, target, snapshot.NamespaceUid, ct)) throw Invalid();
            if (stage is WorkloadDeletionStage.Controller or WorkloadDeletionStage.RuntimeIdentity)
            {
                await NamedServiceExclusivity.RequireRetiredAsync(client, controller.Scope, controller.Name, controller.Identity,
                    receipt.Projection.Runtime?.ServiceAccount, snapshot.Selector, snapshot.Labels, ct);
                if (await ReplacementPreflight.NamespaceUidAsync(client, controller.Scope, null, ct) != snapshot.NamespaceUid) throw Invalid();
            }
            return new(InternalActionOutcome.Confirmed, "release-removed", RemovalJournal.Receipt(payload, observing));
        }
        catch (Exception error) when (error is HttpOperationException or HttpRequestException or IOException or InvalidDataException or
            InvalidOperationException or ArgumentException or JsonException or OperationCanceledException or NullReferenceException)
        {
            token.ThrowIfCancellationRequested();
            return new(observing ? InternalActionOutcome.NotConfirmed : sent ? InternalActionOutcome.Uncertain : InternalActionOutcome.Refused,
                observing || sent ? "release-vacancy-unconfirmed" : "release-preflight-refused");
        }
    }

    private static InvalidDataException Invalid() => new("Release deletion proof differs.");
}
