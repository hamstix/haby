using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Application;

/// <summary>Exact confirmed producer evidence frozen by an ordinary consumer Plan.</summary>
internal sealed record ApplicationExportSource(ApplicationId Owner, ManifestLocalId Export, OutputContractId Contract,
    ManifestLocalId? AccessProfile, ManifestRevisionRef Revision, DeploymentGeneration AppliedGeneration,
    DurableOperationKey Producer, ManifestLocalId Resource, DurableActionExecutionKey Action, string OutputKey,
    Guid Attempt, Guid Association, SharedApplicationDelivery Delivery, string OutputFingerprint)
{
    internal string? EffectivePayload { get; init; }

    internal bool Matches(NormalizedApplicationExportTarget target) =>
        Owner == target.ApplicationId && Export == target.ExportRef && Contract == target.Contract;

    internal static IEnumerable<NormalizedApplicationExportTarget> Targets(NormalizedApplicationManifest manifest) =>
        manifest.Spec.Components.Values.SelectMany(component => component.Bindings.Values)
            .Select(binding => binding.Target).OfType<NormalizedApplicationExportTarget>()
            .DistinctBy(target => (target.ApplicationId, target.ExportRef, target.Contract));

    // A compatible successor can keep the same confirmed origin and authorization.
    // The full record (including revision and Applied generation) is still a Plan pin.
    internal bool SameConnection(ApplicationExportSource current) =>
        (this with { Revision = current.Revision, AppliedGeneration = current.AppliedGeneration }) == current &&
        Revision.ApplicationRecordId == current.Revision.ApplicationRecordId;

    internal bool SameProducer(ApplicationExportSource current) =>
        (this with
        {
            Revision = current.Revision,
            AppliedGeneration = current.AppliedGeneration,
            Delivery = current.Delivery,
            EffectivePayload = current.EffectivePayload
        }) == current && Revision.ApplicationRecordId == current.Revision.ApplicationRecordId &&
        Delivery.Environment == current.Delivery.Environment && Delivery.Provider == current.Delivery.Provider && Delivery.Scopes.Select(scope => scope.Slot).SequenceEqual(current.Delivery.Scopes.Select(scope => scope.Slot));

    internal ExternalOperationOutput? Apply(ExternalOperationOutput original) => Matches(original)
        ? EffectivePayload is null ? original : original with { Payload = EffectivePayload }
        : null;

    internal bool Matches(ExternalOperationOutput output) =>
        output.Contract == Contract.Value && output.Key == OutputKey &&
        Fingerprint(output) == OutputFingerprint;

    internal static string Fingerprint(ExternalOperationOutput output) =>
        ResourcesReadyCheckpointCodec.Hash(output.Payload);
}
