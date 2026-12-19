using Haby.Application;
using Haby.Domain;
using Haby.Manifest;

namespace Haby.PostgreSql;

/// <summary>Reobserves the original pinned pair without rewriting its historical receipt.</summary>
public sealed class PostgreSqlExistingPairReuseVerifier(PostgreSqlExistingPairVerifier verifier,
    IPostgreSqlExistingPairFaultHooks hooks) : IDurableResourceReuseVerifier
{
    public DurableActionAdmissionKey Key => PostgreSqlExistingPairContracts.DatabaseFor(ResourceAcquisitionMode.Reference).Admission;

    public bool Supports(DurableActionAdmissionKey admission) => admission.Mode is ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.Adopt &&
        (admission == PostgreSqlExistingPairContracts.DatabaseFor(admission.Mode).Admission || admission == PostgreSqlExistingPairContracts.LoginFor(admission.Mode).Admission);
    public bool SupportsProviderRevision(DurableActionAdmissionKey admission) => Supports(admission);

    public ValueTask<ResourceReuseValidationStatus> VerifyGroupAsync(IReadOnlyList<AcceptedOperation> members,
        ResourceObservationReceipt receipt, CancellationToken cancellationToken) =>
        VerifyGroupAsync(members, receipt, null, cancellationToken);

    public ValueTask<ResourceReuseValidationStatus> VerifyProviderRevisionAsync(IReadOnlyList<AcceptedOperation> members,
        ResourceObservationReceipt receipt, ExactProviderResolution target, CancellationToken cancellationToken,
        SecretRef? credential = null, SecretMaterial? candidate = null) =>
        VerifyGroupAsync(members, receipt, target, cancellationToken, credential, candidate);

    private ValueTask<ResourceReuseValidationStatus> VerifyGroupAsync(IReadOnlyList<AcceptedOperation> members,
        ResourceObservationReceipt receipt, ExactProviderResolution? target, CancellationToken cancellationToken,
        SecretRef? credential = null, SecretMaterial? candidate = null)
    {
        if (members is not [var first, var second] || first.Node.Action == second.Node.Action ||
            !Supports(first.Node.Action.Admission) || !Supports(second.Node.Action.Admission) ||
            first.Provider.Instance != second.Provider.Instance || first.Provider.Configuration != second.Provider.Configuration ||
            first.Provider.Implementation != second.Provider.Implementation ||
            PostgreSqlExistingPairContracts.Decode(first.Node) is not { } pair || PostgreSqlExistingPairContracts.Decode(second.Node) != pair ||
            PostgreSqlExistingPairAdmission.Prepare(second.Inputs) != pair)
            return ValueTask.FromResult(ResourceReuseValidationStatus.InputUnavailable);
        if (target is not null)
        {
            var matching = members.SingleOrDefault(member => member.Provider.Input == target.Input);
            return matching is null ? ValueTask.FromResult(ResourceReuseValidationStatus.InputUnavailable) :
                VerifyAsync(matching, receipt, target, cancellationToken, credential, candidate);
        }
        return VerifyAsync(first, receipt, cancellationToken);
    }

    public ValueTask<ResourceReuseValidationStatus> VerifyAsync(AcceptedOperation original, ResourceObservationReceipt receipt,
        CancellationToken cancellationToken) => VerifyAsync(original, receipt, original.Provider, cancellationToken);

    private async ValueTask<ResourceReuseValidationStatus> VerifyAsync(AcceptedOperation original, ResourceObservationReceipt receipt,
        ExactProviderResolution target, CancellationToken cancellationToken, SecretRef? credential = null, SecretMaterial? candidate = null)
    {
        if (!Supports(original.Node.Action.Admission) || PostgreSqlExistingPairEvidence.Decode(receipt.Evidence) is not { } previous)
            return ResourceReuseValidationStatus.InputUnavailable;
        var result = await verifier.VerifyAsync(original, target, cancellationToken, credential, candidate);
        if (result.Status != PostgreSqlExistingPairVerificationStatus.Confirmed || result.Observation is not { } current)
            return result.Status switch
            {
                PostgreSqlExistingPairVerificationStatus.Conflict => ResourceReuseValidationStatus.Conflict,
                PostgreSqlExistingPairVerificationStatus.Connectivity => ResourceReuseValidationStatus.Connectivity,
                _ => ResourceReuseValidationStatus.InputUnavailable
            };
        // VerifyAsync checks identities, safe role attributes, exact credential and effective privileges.
        // Ownership is accepted evidence too. Irrelevant ACL representation/grant changes are allowed.
        if (previous.SchemaOwner != current.SchemaOwner || previous.SchemaOwnerOid != current.SchemaOwnerOid ||
            previous.PublicSchemaOwner != current.PublicSchemaOwner || previous.PublicSchemaOwnerOid != current.PublicSchemaOwnerOid)
            return ResourceReuseValidationStatus.Conflict;
        await hooks.AfterReuseVerificationAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return ResourceReuseValidationStatus.Confirmed;
    }
}
