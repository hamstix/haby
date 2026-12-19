using System.Globalization;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;

namespace Haby.PostgreSql;

/// <summary>Equivalent ordinary output contracts for exact import producers. No CREATE evidence.</summary>
public sealed class PostgreSqlExistingPairOutputContract(ResourceTypeId type, PostgreSqlProviderConfigurationCodec codec,
    IApplicationCredentialReader credentials, ResourceAcquisitionMode mode) : IResourceReferenceOutputContract
{
    public DurableActionExecutionKey Producer => type == PostgreSqlDatabaseContract.Id ? PostgreSqlExistingPairContracts.DatabaseFor(mode) : PostgreSqlExistingPairContracts.LoginFor(mode);
    public ExternalOperationOutputIdentity Identity => type == PostgreSqlDatabaseContract.Id
        ? new(PostgreSqlDatabaseOutputContract.Contract, PostgreSqlDatabaseOutputContract.Key)
        : new(PostgreSqlApplicationConnectionContract.Contract, PostgreSqlApplicationConnectionContract.Key);

    public bool ValidateObservationEvidence(AcceptedOperation accepted, DurableActionPayload evidence) =>
        PostgreSqlExistingPairContracts.Decode(accepted.Node) is { } input &&
        PostgreSqlExistingPairAdmission.Prepare(accepted.Inputs) == input &&
        PostgreSqlExistingPairEvidence.Decode(evidence) is { } observed &&
        PostgreSqlExistingPairEvidence.Verify(input.Pair, observed, mode == ResourceAcquisitionMode.Adopt) == PostgreSqlExistingPairVerificationStatus.Confirmed;

    public bool ValidateReferenceIdentities(AcceptedOperation accepted, IReadOnlyList<ProviderResourceReservation> identities) =>
        mode == ResourceAcquisitionMode.Reference && PostgreSqlExistingPairContracts.Decode(accepted.Node) is { } input &&
        PostgreSqlExistingPairAdmission.Prepare(accepted.Inputs) == input &&
        Reservations(accepted.Inputs, input.Pair).ToHashSet().SetEquals(identities);

    public bool Validate(DurableOperationNode node, ExternalOperationOutput output)
    {
        if (node.Action != Producer || PostgreSqlExistingPairContracts.Decode(node) is not { } input ||
            new ExternalOperationOutputIdentity(output.Contract, output.Key) != Identity) return false;
        return type == PostgreSqlDatabaseContract.Id
            ? PostgreSqlDatabaseOutputContract.Decode(output) == new PostgreSqlDatabaseOutput(input.Pair.DatabaseName, input.Pair.DatabaseOid, input.Pair.PublicSchemaOid)
            : PostgreSqlApplicationConnectionContract.Decode(output) is { } connection && connection.DatabaseName == input.Pair.DatabaseName &&
                connection.Schema == input.Pair.Schema && connection.UserName == input.Pair.LoginName && connection.Password == PostgreSqlExistingPairContracts.Reference(input);
    }

    public ExternalOperationOutput? ProjectConnection(AcceptedOperation historical, ExternalOperationOutput output,
        ExactProviderResolution target, PreparedProviderConfiguration configuration, SecretRef? credential = null)
    {
        if (!Validate(historical.Node, output) || configuration.ProviderKindId != PostgreSqlProviderConfigurationCodec.Kind ||
            configuration.ShapeId != PostgreSqlProviderConfigurationCodec.Shape ||
            configuration.ImplementationId != target.Implementation.Value) return null;
        if (type == PostgreSqlDatabaseContract.Id) return credential is null ? output : null;
        var connection = PostgreSqlApplicationConnectionContract.Decode(output)!;
        var configured = codec.DecodeTyped(configuration.PayloadJson);
        var applied = connection with { Host = configured.Host, Port = configured.Port, Password = credential ?? connection.Password };
        return applied == connection ? output : PostgreSqlApplicationConnectionContract.Encode(applied);
    }

    public bool ValidateReuse(DurableOperationKey key, AcceptedOperation accepted, ExternalOperationOutput output,
        IReadOnlyList<ConfirmedOperationOutput> sources, PreparedProviderConfiguration configuration,
        IReadOnlyCollection<ProviderResourceReservation> reservations)
    {
        if (!Validate(accepted.Node, output) || PostgreSqlExistingPairContracts.Decode(accepted.Node) is not { } input ||
            PostgreSqlExistingPairAdmission.Prepare(accepted.Inputs) != input ||
            configuration.ProviderKindId != PostgreSqlProviderConfigurationCodec.Kind || configuration.ShapeId != PostgreSqlProviderConfigurationCodec.Shape ||
            configuration.ImplementationId != Producer.Admission.ImplementationId.Value) return false;
        var configured = codec.DecodeTyped(configuration.PayloadJson);
        if (type == PostgreSqlApplicationLoginContract.Id && PostgreSqlApplicationConnectionContract.Decode(output) !=
            new PostgreSqlApplicationConnection(configured.Host, configured.Port, input.Pair.DatabaseName, input.Pair.Schema, input.Pair.LoginName, PostgreSqlExistingPairContracts.Reference(input))) return false;
        // Reference identities are confirmed by the immutable observation receipt and exact identity-claim proof.
        // They are not exclusive managed reservations.
        return mode == ResourceAcquisitionMode.Reference || Reservations(accepted.Inputs, input.Pair).All(reservations.Contains);
    }

    public async ValueTask<bool> ValidateAcceptedAsync(DurableOperationKey key, AcceptedOperation accepted,
        ExternalOperationOutput output, CancellationToken cancellationToken)
    {
        if (!Validate(accepted.Node, output) || PostgreSqlExistingPairContracts.Decode(accepted.Node) is not { } input ||
            PostgreSqlExistingPairAdmission.Prepare(accepted.Inputs) != input) return false;
        return await credentials.FindAsync(new(accepted.Inputs.Environment, accepted.Inputs.Revision.ApplicationRecordId,
            ManifestLocalId.Create(input.Pair.LoginResource)), PostgreSqlExistingPairContracts.Reference(input), cancellationToken) is
        { Provenance: ApplicationCredentialProvenance.Imported };
    }

    internal static IReadOnlyList<ProviderResourceReservation> Reservations(ResourceOperationInputs inputs, PostgreSqlExistingPairInput pair)
    {
        var db = ManifestLocalId.Create(pair.DatabaseResource); var role = ManifestLocalId.Create(pair.LoginResource);
        ProviderResourceReservation R(ManifestLocalId resource, string ns, string value) =>
            new(inputs.Members[resource].Provider.Instance, inputs.Environment, inputs.Revision.ApplicationRecordId, resource, ns, value);
        return [R(db, PostgreSqlResourceNaming.DatabaseReservationNamespace, pair.DatabaseName), R(db, "postgresql.database.identity", pair.DatabaseOid.ToString(CultureInfo.InvariantCulture)),
            R(role, PostgreSqlApplicationLoginAction.RoleReservationNamespace, pair.LoginName), R(role, "postgresql.role.identity", pair.LoginOid.ToString(CultureInfo.InvariantCulture))];
    }
}
