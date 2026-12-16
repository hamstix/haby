using Haby.Domain;

namespace Haby.Application;

/// <summary>Non-secret, adapter-encoded evidence. Concrete fields remain adapter-owned.</summary>
public sealed record ExternalOperationOutput(string Contract, string Key, string Payload);
public sealed record ConfirmedOperationOutput(OperationId Producer, ExternalOperationOutput Output);
public sealed record ExternalOperationOutputIdentity(string Contract, string Key);

/// <summary>Explicit registration for an external producer requiring atomic evidence publication.</summary>
public interface IExternalOperationOutputContract
{
    DurableActionExecutionKey Producer { get; }
    ExternalOperationOutputIdentity Identity { get; }
    bool Validate(DurableOperationNode node, ExternalOperationOutput output);
    /// <summary>Pure proof of the shared application scope for this confirmed output and requested profile.</summary>
    SharedCredentialScope? ExportApplicationDelivery(AcceptedOperation accepted, ExternalOperationOutput output,
        ManifestLocalId? accessProfile) => null;
    /// <summary>Catalog metadata only: no Provider I/O or secret-material resolution. Sources have confirmed original attempts.</summary>
    bool ValidateReuse(DurableOperationKey key, AcceptedOperation accepted, ExternalOperationOutput output,
        IReadOnlyList<ConfirmedOperationOutput> sources, PreparedProviderConfiguration configuration,
        IReadOnlyCollection<ProviderResourceReservation> reservations) => Validate(accepted.Node, output);
    /// <summary>Own confirmed publication metadata only; current-use material validation remains separate.</summary>
    bool ValidatePublicationMetadata(DurableOperationKey key, AcceptedOperation accepted, ExternalOperationOutput output,
        IReadOnlyList<ConfirmedOperationOutput> sources, PreparedProviderConfiguration configuration,
        IReadOnlyCollection<ProviderResourceReservation> reservations) => ValidateReuse(key, accepted, output, sources, configuration, reservations);
    /// <summary>Optional adapter-owned validation against the exact accepted context and pinned inputs.</summary>
    ValueTask<bool> ValidateAcceptedAsync(DurableOperationKey key, AcceptedOperation accepted,
        ExternalOperationOutput output, CancellationToken cancellationToken) => new(Validate(accepted.Node, output));
}

/// <summary>Explicit exact producer capability for closed observational evidence validation.</summary>
public interface IResourceObservationOutputContract : IExternalOperationOutputContract
{
    bool ValidateObservationEvidence(AcceptedOperation accepted, DurableActionPayload evidence);
}

/// <summary>Reference additionally validates its exact nonexclusive association identities.</summary>
public interface IResourceReferenceOutputContract : IResourceObservationOutputContract
{
    bool ValidateReferenceIdentities(AcceptedOperation accepted, IReadOnlyList<ProviderResourceReservation> identities);
}

public sealed record AcceptedOperation(DurablePlanningInputs Inputs, DurableOperationGraph Graph,
    DurableOperationNode Node, NormalizedManifestSpec Spec)
{
    public ExactProviderResolution Provider => Inputs.Providers.Resource(Node.ResourceId);
}

/// <summary>Trusted catalog boundary; no current aliases, inferred evidence or external calls.</summary>
public interface IExternalOperationOutputs
{
    ValueTask<AcceptedOperation?> FindAcceptedAsync(DurableOperationKey key, CancellationToken cancellationToken);
    ValueTask<bool> CompleteAsync(DurableOperationKey producer, Guid attempt, ExternalOperationOutput output,
        DateTimeOffset at, CancellationToken cancellationToken);
    ValueTask<ExternalOperationOutput?> ConsumeAsync(DurableOperationKey consumer, OperationOutputRef selector,
        CancellationToken cancellationToken);
}
