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
    /// <summary>Project a confirmed output for a verified current Provider revision without rewriting the producer receipt.</summary>
    ExternalOperationOutput? ProjectConnection(AcceptedOperation historical, ExternalOperationOutput output,
        ExactProviderResolution target, PreparedProviderConfiguration configuration, SecretRef? credential = null) => null;
    /// <summary>Pure proof of the shared application scope for this confirmed output and requested profile.</summary>
    SharedApplicationDelivery? ExportApplicationDelivery(AcceptedOperation accepted, ExternalOperationOutput output,
        ManifestLocalId? accessProfile) => null;
    /// <summary>Pure shared delivery scope for a verified projection of the same original producer.</summary>
    SharedApplicationDelivery? ExportRefreshedApplicationDelivery(AcceptedOperation historical, ExternalOperationOutput original,
        ExternalOperationOutput effective, ExactProviderResolution target, ManifestLocalId? accessProfile) => null;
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

public sealed record AcceptedOperation(ResourceOperationInputs Inputs, DurableOperationNode Node,
    IReadOnlyList<DurableOperationNode> Nodes, ResourceObservationGroup? ObservationGroup = null)
{
    public ExactProviderResolution Provider => Inputs.Owned.Provider;
    internal bool IsStandalone { get; init; }
    public bool IsInitial { get; internal init; }

    internal ConfirmedOperationOutput[] RelevantOutputs(IEnumerable<ConfirmedOperationOutput> outputs) =>
        outputs.Where(output => Nodes.Any(node => node.Id == output.Producer)).ToArray();

    internal ProviderResourceReservation[] RelevantReservations(IEnumerable<ProviderResourceReservation> reservations) =>
        reservations.Where(reservation => Inputs.Members.TryGetValue(reservation.ResourceLocalId, out var member) &&
            member.Provider.Instance == reservation.ProviderInstanceId).ToArray();
}

internal sealed record AcceptedOperationSnapshot(DurablePlanningInputs Inputs, DurableOperationGraph Graph,
    DurableOperationNode Node, NormalizedManifestSpec Spec)
{
    internal ExactProviderResolution Provider => Inputs.Providers.Resource(Node.ResourceId);

    internal AcceptedOperation Project(ResourceOperationProjection projection)
    {
        var scope = projection.Select(Inputs, Node.ResourceId);
        var nodes = Graph.Nodes.Where(node => scope.Members.ContainsKey(node.ResourceId)).ToArray();
        var group = Graph.ObservationGroups.SingleOrDefault(candidate => candidate.Operations.Contains(Node.Id));
        if (group is not null && group.Operations.Any(operation => !nodes.Any(node => node.Id == operation)))
            throw new InvalidDataException("An observation group is outside the operation scope.");
        return new(scope, Node, Array.AsReadOnly(nodes), group)
        {
            IsStandalone = ProvisionRecovery.IsStandalone(Graph, Node),
            IsInitial = Graph.Baseline is null
        };
    }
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
