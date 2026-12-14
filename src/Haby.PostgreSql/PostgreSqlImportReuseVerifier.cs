using Haby.Application;
using Haby.Domain;
using Haby.Manifest;

namespace Haby.PostgreSql;

/// <summary>Reobserves the original pinned pair without rewriting its historical receipt.</summary>
public sealed class PostgreSqlImportReuseVerifier(PostgreSqlImportVerifier verifier,
    IPostgreSqlImportFaultHooks hooks) : IDurableResourceReuseVerifier
{
    public DurableActionAdmissionKey Key => PostgreSqlImportContracts.Database.Admission;

    public bool Supports(DurableActionAdmissionKey admission) => admission == Key || admission == PostgreSqlImportContracts.Login.Admission;

    public ValueTask<ResourceReuseValidationStatus> VerifyGroupAsync(IReadOnlyList<AcceptedOperation> members,
        ResourceObservationReceipt receipt, CancellationToken cancellationToken)
    {
        if (members is not [var first, var second] || first.Node.Action == second.Node.Action ||
            !Supports(first.Node.Action.Admission) || !Supports(second.Node.Action.Admission) ||
            first.Provider.Instance != second.Provider.Instance || first.Provider.Configuration != second.Provider.Configuration ||
            first.Provider.Implementation != second.Provider.Implementation ||
            PostgreSqlImportContracts.Decode(first.Node) is not { } pair || PostgreSqlImportContracts.Decode(second.Node) != pair ||
            PostgreSqlImportAdmission.Prepare(second.Spec, second.Inputs, second.Node.ResourceId) != pair)
            return ValueTask.FromResult(ResourceReuseValidationStatus.InputUnavailable);
        return VerifyAsync(first, receipt, cancellationToken);
    }

    public async ValueTask<ResourceReuseValidationStatus> VerifyAsync(AcceptedOperation original, ResourceObservationReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (!Supports(original.Node.Action.Admission) || PostgreSqlImportObservation.Decode(receipt.Evidence) is not { } previous)
            return ResourceReuseValidationStatus.InputUnavailable;
        var result = await verifier.VerifyAsync(original, cancellationToken);
        if (result.Status != PostgreSqlImportVerificationStatus.Confirmed || result.Observation is not { } current)
            return result.Status switch
            {
                PostgreSqlImportVerificationStatus.Conflict => ResourceReuseValidationStatus.Conflict,
                PostgreSqlImportVerificationStatus.Connectivity => ResourceReuseValidationStatus.Connectivity,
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
