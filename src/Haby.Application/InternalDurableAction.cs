using Haby.Domain;

namespace Haby.Application;

internal sealed record InternalActionContract(string Subject, string ProviderKind, string Configuration,
    string Implementation, string Action, string InputFormat, string OutputContract);
internal sealed record InternalActionContext(DurableOperationKey Key, DurablePlanningInputs Inputs,
    ProviderInput Subject, ExactProviderResolution Provider, PreparedProviderConfiguration Configuration,
    string ApplicationVersion, Guid Marker, Guid ManagedIdentity, PlacementDeclaration? Placement, Guid InstallationId = default,
    InternalPreparedRuntime? Runtime = null, InternalUpdatePreparation? Update = null, DurableActionPayload? Adoption = null, IReadOnlyDictionary<string, string>? AdoptionReceipts = null,
    WorkloadAdoptionMember? RetainedAdoption = null)
{
    internal string? PlacementAssignment { get; init; }
    internal WorkloadComposition? ReleaseComposition { get; init; }
    internal InternalDeletionPreparation? Deletion { get; init; }
    internal bool ReplacementCandidate { get; init; }
    // Paired with the verified deletion receipt only during historical target reconstruction.
    internal OperationId? ReplacementDeleteOperation { get; init; }
    internal ConfirmedWorkloadFact? ConfirmedFact { get; init; }
    internal string ActionMember { get; init; } = "";
    internal WorkloadCompanionUpdate? CompanionUpdate { get; init; }
    internal WorkloadCompanionScope? CompanionScope { get; init; }
    internal IReadOnlyList<string>? ReferenceRemovals { get; init; }
    internal IReadOnlyList<string>? ReferenceReintroductions { get; init; }
    internal WorkloadMaintenanceBaseline? MaintenanceTarget { get; init; }
}
// Transient inventory for one subject. Never serialize it into an intent or a receipt.
internal sealed record WorkloadCompanionScope(WorkloadUpdateObject[] Current, WorkloadCompanionUpdate[] Pending);

// Constructed from an exact, protected Applied or submitted member fact, after terminal evidence validation.
internal sealed record ConfirmedWorkloadFact(DurableOperationKey Operation, Guid ManagedIdentity, Guid Marker, string Intent, string Receipt)
{
    internal bool WrittenScaleSuperseded { get; init; }
    internal RetainedReplicaDeclaration? RetainedReplicas { get; init; }
    internal WorkloadMaintenanceBaseline? RetainedScale { get; init; }
    internal WorkloadUpdateObject[]? CurrentCompanions { get; init; }
    internal WorkloadMaintenanceBaseline? Maintenance { get; init; }
}
internal sealed record InternalUpdatePreparation(InternalActionContext Original, DurableActionPayload Delta, string Intent, string Receipt,
    InternalCorrectiveUpdateOrigin? Correction = null, InternalWorkloadReplacementOrigin? Replacement = null,
    long? RetainedThrough = null, DurablePlanningInputs? AppliedInputs = null, WorkloadUpdateObject[]? CurrentCompanions = null, WorkloadMaintenanceBaseline? Maintenance = null);
internal sealed record InternalWorkloadReplacementOrigin(long ReplacedDesiredGeneration);
// Catalog-derived origin for a confirmed member of an explicitly superseded incomplete
// generation. This is never accepted from an RPC or substituted for the original receipt.
internal sealed record InternalCorrectiveUpdateOrigin(long ExpectedDesired, string InventoryFingerprint, string ConfirmedIdentity,
    CorrectivePhysicalWorkloadFact Physical, CorrectiveDocumentDelta? Document = null, CorrectiveSelectionDelta? Selection = null);
internal enum InternalActionOutcome { Confirmed, Uncertain, Refused, Unavailable, NotConfirmed }
internal sealed record InternalActionResult(InternalActionOutcome Outcome, string Code, string? Receipt = null);

/// <summary>Trusted exact registration. Implementations own bounded codecs and semantic evidence.
/// All methods except Execute/Observe are pure and must never resolve material or perform I/O.</summary>
internal sealed record OwnedObjectOrigin(string Role, Guid Deployment, Guid Managed, Guid Marker, long Generation,
    ExactProviderResolution Provider, InternalManagedTarget Target, bool Observed);

// The original context remains bound to its Applied action. Only the enclosing
// context identifies the newly authorized deletion command.
internal sealed record InternalDeletionPreparation(WorkloadDeletion Step, InternalActionContext Original,
    WorkloadUpdateObject[] Active, string[] Predecessors);

internal enum WorkloadDeletionStage { Route, Network, Controller, RuntimeIdentity }

internal interface IInternalDeletionHandler : IInternalActionHandler
{
    WorkloadDeletionStage? DeletionStage(WorkloadDeletion deletion);
    int VacancyCalls(WorkloadDeletion final, RecipientObservationOptions options);
    // Revalidate the exact historical receipt without reconstructing a live, deleted member.
    bool ValidateDeletion(WorkloadDeletion deletion, DurableOperationKey key, Guid marker, string intent, string receipt, bool observed);
}

internal interface IInternalActionHandler
{
    InternalActionContract Contract { get; }
    bool ObservationRecovery { get; }
    InternalManagedTarget? ManagedTarget(InternalActionContext context) => null;
    WorkloadObjectTarget DescribeOwnedObject(OwnedObjectOrigin origin, string intent, string receipt) =>
        throw new InvalidDataException("Owned object review unavailable.");
    bool RequiresPreparedConfiguration => false;
    bool EstablishesIdentity => false;
    bool RequiresInstallationIdentity => EstablishesIdentity || RequiresRuntimePublication;
    bool RequiresRuntimePublication => false;
    bool UpdatesObject => false;
    string? AdoptionEffectRole => null;
    string? AdoptionIdentityRole => null;
    int CompanionObservationCalls(InternalActionContext context) => 0;
    InternalObjectConfirmation? ObjectConfirmation(InternalActionContext context, string payload, string receipt) => null;
    InternalIdentityConfirmation? IdentityConfirmation(InternalActionContext context, string payload, string receipt) => null;
    // Pure preparation admission is distinct from permission to create an executable intent.
    IReadOnlyList<ManifestLocalId> PreparationDocuments(InternalActionContext context)
    {
        var payload = Prepare(context);
        if (!Validate(context, payload)) throw new InvalidDataException("Preparation admission refused.");
        return [];
    }
    string Prepare(InternalActionContext context);
    bool Validate(InternalActionContext context, string payload);
    bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation);
    ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token);
    ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token);
}

/// <summary>Common snapshot wrapper; the Placement payload remains owned by its exact codec.</summary>
internal static class InternalPlacementInput
{
    private static readonly AdapterInputContractId Contract = AdapterInputContractId.Create("haby.exact-placement/v1");
    internal static ExactAdapterInput Encode(Guid id, PlacementDeclaration value) => new(Contract,
        new ConfigurationObject([new("id", new ConfigurationString(id.ToString("N"))),
            new("name", new ConfigurationString(value.Name.Value)), new("revision", new ConfigurationString(value.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            new("contract", new ConfigurationString(value.Contract)), new("format", new ConfigurationString(value.FormatVersion.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            new("payload", new ConfigurationString(value.Payload))]));
    internal static (Guid Id, PlacementDeclaration Declaration) Decode(ExactAdapterInput input)
    {
        if (input.Contract != Contract || input.Value.Members.Count != 6) throw new InvalidDataException("Placement input unavailable.");
        string Read(string key) => input.Value.Members.TryGetValue(key, out var value) && value is ConfigurationString text ? text.Value : throw new InvalidDataException("Placement input unavailable.");
        if (!Guid.TryParseExact(Read("id"), "N", out var id) || id == Guid.Empty ||
            !int.TryParse(Read("revision"), out var revision) || revision <= 0 || !int.TryParse(Read("format"), out var format)) throw new InvalidDataException("Placement input unavailable.");
        return (id, new(ManifestLocalId.Create(Read("name")), revision, Read("contract"), format, Read("payload")));
    }
}

// Pure adapter projections. Persistence alone owns locks, catalog entities and transactions.
internal sealed record InternalManagedTarget(string Contract, int Format, string Payload);
internal sealed record InternalIdentityConfirmation(string Role, string InventoryContract, int Format,
    string InventoryPayload, string Authenticator, string Audience, string ValidationContract, string ValidationPayload);
internal sealed record InternalPreparedRuntime(Guid Binding, string Audience, string IdentityContract, string IdentityReceipt,
    IReadOnlyDictionary<ManifestLocalId, ConfigurationDocumentRevisionId> Documents)
{
    internal IReadOnlyList<WorkloadUpdatePublication>? RetainedPublications { get; init; }
}
internal sealed record InternalObjectConfirmation(string Role, string Contract, int Format, string Payload, string Identity);
