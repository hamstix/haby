using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed record ImportReceiptMember(string Operation, Guid Attempt, string Contract, string Key, string Fingerprint);
internal sealed record ImportReceiptCredential(string Resource, Guid Staged, Guid Secret, Guid Version);
internal sealed record ImportReceiptReservation(Guid Provider, string Resource, string Namespace, string Value);
internal sealed record ImportReceiptDocument(int Version, string EvidenceFormat, string EvidenceJson,
    ImportReceiptMember[] Operations, ImportReceiptCredential[] Credentials, ImportReceiptReservation[] Reservations, string Group, int Mode, ImportReceiptAssociation[] Associations);
internal sealed record ImportReceiptAssociation(string Resource, Guid Management);
[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(ImportReceiptDocument))]
internal partial class ImportReceiptJsonContext : JsonSerializerContext;

internal static class ResourceObservationReceiptIntegrity
{
    internal static string Fingerprint(string sourceFingerprint, string document) =>
        ResourcesReadyCheckpointCodec.Hash(sourceFingerprint + "\n" + document);
    internal static ImportReceiptDocument Decode(string json)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 1048576) throw new InvalidDataException("Observation receipt exceeds bound.");
        var value = JsonSerializer.Deserialize(json, ImportReceiptJsonContext.Default.ImportReceiptDocument);
        if (value is null || value.Version != 2 || value.Operations.Length is < 1 or > 256 ||
            value.Operations.Select(x => x.Operation).Distinct(StringComparer.Ordinal).Count() != value.Operations.Length ||
            value.Credentials.Select(x => x.Resource).Distinct(StringComparer.Ordinal).Count() != value.Credentials.Length)
            throw new InvalidDataException("Invalid observation receipt.");
        return value;
    }

    internal static Task<bool> IsActiveAsync(ManifestCatalogDbContext db, Guid association, CancellationToken token) =>
        (from head in db.ResourceManagementHeads.AsNoTracking()
         join history in db.ResourceManagement.AsNoTracking() on head.Management equals history.Id
         where history.Id == association && head.Environment == history.Environment && head.Application == history.Application && head.Resource == history.Resource
         select history.Id).AnyAsync(token);

    internal static async Task<bool> HasActiveAssociationAsync(ManifestCatalogDbContext db, DurableOperationKey key, CancellationToken token, ManifestLocalId? resource = null)
    {
        var receipt = await ReadAsync(db, key, token);
        if (receipt is null) return false;
        var row = await db.ResourceObservationReceipts.AsNoTracking().SingleAsync(x => x.Id == receipt.Id, token);
        var document = Decode(row.Document);
        var associations = resource is null ? document.Associations : document.Associations.Where(x => x.Resource == resource.Value).ToArray();
        if (associations.Length == 0 || resource is not null && associations.Length != 1) return false;
        foreach (var association in associations)
            if (!await IsActiveAsync(db, association.Management, token)) return false;
        return true;
    }

    internal static async Task<ResourceObservationReceipt?> ReadAsync(ManifestCatalogDbContext db,
        DurableOperationKey key, CancellationToken token, bool asynchronous = true)
    {
        var deployment = Guid.Parse(key.DeploymentId.ToString());
        var sourceGraph = await db.DeploymentGenerations.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == key.Generation.Value).Select(x => x.GraphJson).ReceiptSingleAsync(asynchronous, token);
        if (sourceGraph is null) return null;
        var frozenGroup = DurableOperationGraphCodec.Decode(sourceGraph).ObservationGroups.SingleOrDefault(x => x.Operations.Contains(key.OperationId));
        if (frozenGroup is null) return null;
        var row = await db.ResourceObservationReceipts.AsNoTracking().ReceiptSingleAsync(x => x.Deployment == deployment && x.Generation == key.Generation.Value && x.Group == frozenGroup.Id, asynchronous, token);
        if (row is null) return null;
        var source = await db.DeploymentGenerations.AsNoTracking().ReceiptSingleAsync(x => x.DeploymentId == deployment && x.Generation == key.Generation.Value, asynchronous, token);
        if (source is null || row.Fingerprint != Fingerprint(source.Fingerprint, row.Document)) return null;
        var inputs = source.Inputs();
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        var document = Decode(row.Document);
        var group = graph.ObservationGroups.SingleOrDefault(x => x.Id == document.Group);
        if (DurableOperationGraphCodec.Fingerprint(inputs, graph) != source.Fingerprint || group is null || row.Group != group.Id ||
            document.Mode != (int)group.Mode || !group.Operations.Select(x => x.Value).ToHashSet(StringComparer.Ordinal).SetEquals(document.Operations.Select(x => x.Operation)) ||
            document.Operations.All(x => x.Operation != key.OperationId.Value)) return null;
        var resources = group.Operations.Select(id => graph.Nodes.Single(x => x.Id == id).ResourceId).Distinct().ToArray();
        if (document.Associations.Length != resources.Length || document.Associations.Select(x => x.Resource).Distinct().Count() != resources.Length) return null;
        foreach (var resource in resources)
        {
            var association = document.Associations.SingleOrDefault(x => x.Resource == resource.Value);
            if (association is null) return null;
            // Historical proof uses immutable source identity, never the current head.
            var managed = await db.ResourceManagement.AsNoTracking().ReceiptSingleAsync(x => x.Id == association.Management, asynchronous, token);
            if (managed is null || managed.Deployment != deployment || managed.Resource != resource.Value ||
                managed.SourceGeneration != source.Generation || !ResourceContinuity.HasAcquisitionAuthority(managed, inputs)) return null;
        }
        var operations = new List<ObservationOperationConfirmation>();
        foreach (var member in document.Operations)
        {
            var node = graph.Nodes.Single(x => x.Id.Value == member.Operation);
            if (node.RequiredOutput != new ExternalOperationOutputIdentity(member.Contract, member.Key)) return null;
            var output = await ReadMemberAsync(db, deployment, row.Generation, member, asynchronous, token);
            if (output is null) return null;
            operations.Add(new(key with { OperationId = node.Id }, member.Attempt, output));
        }
        var expectedCredentials = inputs.Acquisitions.Resources.Where(x => resources.Contains(x.Resource) && x.Credential is not null).ToArray();
        if (document.Credentials.Length != expectedCredentials.Length) return null;
        foreach (var member in document.Credentials)
        {
            var expected = expectedCredentials.SingleOrDefault(x => x.Resource.Value == member.Resource)?.Credential;
            if (expected is null || expected.Id != member.Staged || expected.Reference.SecretId.ToString() != member.Secret.ToString() ||
                expected.Reference.SecretVersionId.ToString() != member.Version.ToString() ||
                !await db.ProtectedApplicationCredentials.AsNoTracking().ReceiptAnyAsync(x => x.Id == member.Staged && x.Environment == source.EnvironmentRecordId &&
                    x.Application == source.ApplicationRecordId && x.Resource == member.Resource && x.Secret == member.Secret && x.Version == member.Version && x.ConfirmedReceipt == row.Id, asynchronous, token)) return null;
            var definition = new SecretDefinition(new SecretOwner.Resource(new(inputs.Environment, inputs.Revision.ApplicationRecordId,
                ManifestLocalId.Create(member.Resource))), SecretPurpose.ApplicationLogin);
            var secret = await db.Secrets.AsNoTracking().ReceiptSingleAsync(x => x.Id == member.Secret, asynchronous, token);
            if (secret is null || !SecretRowMapping.Matches(definition, secret) || secret.CurrentVersionId != member.Version ||
                !await db.SecretVersions.ReceiptAnyAsync(x => x.Id == member.Version && x.SecretId == member.Secret &&
                    x.ProtectionFormat == PlaintextProtectionFormat.Name && x.FormatVersion == PlaintextProtectionFormat.Version, asynchronous, token)) return null;
        }
        foreach (var reservation in document.Reservations)
        {
            if (group.Mode == ResourceAcquisitionMode.Reference)
            {
                var association = document.Associations.Single(a => a.Resource == reservation.Resource).Management;
                var sharing = graph.Nodes.First(x => x.ResourceId.Value == reservation.Resource).Sharing;
                var sharingJson = sharing is null ? null : ReferenceSharingAuthorizationCodec.Encode(sharing);
                if (!await db.ResourceIdentityClaims.AsNoTracking().ReceiptAnyAsync(x => x.Provider == reservation.Provider && x.Namespace == reservation.Namespace &&
                    x.Value == reservation.Value && x.Association == association && x.SharingJson == sharingJson, asynchronous, token)) return null;
            }
            else if (!await db.ProviderResourceReservations.AsNoTracking().ReceiptAnyAsync(x => x.ProviderInstanceId == reservation.Provider &&
                x.EnvironmentRecordId == source.EnvironmentRecordId && x.ApplicationRecordId == source.ApplicationRecordId && x.ResourceLocalId == reservation.Resource &&
                x.Namespace == reservation.Namespace && x.Value == reservation.Value, asynchronous, token)) return null;
        }
        return new(row.Id, new(document.EvidenceFormat, document.EvidenceJson), operations);
    }

    internal static async Task<ExternalOperationOutput?> ReadMemberAsync(ManifestCatalogDbContext db, Guid deployment,
        long generation, ImportReceiptMember member, bool asynchronous, CancellationToken token)
    {
        var proof =
            from operation in db.DurableOperations.AsNoTracking()
            join output in db.OperationOutputs.AsNoTracking()
                on new { operation.DeploymentId, operation.Generation, operation.OperationId }
                equals new { output.DeploymentId, output.Generation, output.OperationId }
            where operation.DeploymentId == deployment && operation.Generation == generation && operation.OperationId == member.Operation &&
                operation.State == nameof(DurableOperationState.Succeeded) && operation.CurrentAttemptId == member.Attempt &&
                operation.ReasonCode == null && operation.DispatchedAt != null && operation.FinalizedAt != null &&
                output.Contract == member.Contract && output.Key == member.Key &&
                db.DurableOperationAttempts.Any(attempt => attempt.AttemptId == member.Attempt &&
                    attempt.DeploymentId == operation.DeploymentId && attempt.Generation == operation.Generation &&
                    attempt.OperationId == operation.OperationId && attempt.AttemptNumber == operation.AttemptNumber &&
                    attempt.Outcome == nameof(DurableAttemptOutcome.Succeeded) &&
                    attempt.DispatchedAt == operation.DispatchedAt && attempt.FinishedAt == operation.FinalizedAt)
            select new ExternalOperationOutput(output.Contract, output.Key, output.Payload);
        var value = await proof.ReceiptSingleAsync(asynchronous, token);
        return value is not null && ResourcesReadyCheckpointCodec.Hash(value.Payload) == member.Fingerprint ? value : null;
    }
}

// The synchronous identity writer uses the identical historical proof without asynchronous I/O.
internal static class ReceiptProofQueries
{
    internal static Task<T?> ReceiptSingleAsync<T>(this IQueryable<T> query, bool asynchronous, CancellationToken token) where T : class =>
        asynchronous ? query.SingleOrDefaultAsync(token) : Task.FromResult(query.SingleOrDefault());
    internal static Task<T?> ReceiptSingleAsync<T>(this IQueryable<T> query, System.Linq.Expressions.Expression<Func<T, bool>> predicate,
        bool asynchronous, CancellationToken token) where T : class =>
        asynchronous ? query.SingleOrDefaultAsync(predicate, token) : Task.FromResult(query.SingleOrDefault(predicate));
    internal static Task<bool> ReceiptAnyAsync<T>(this IQueryable<T> query, System.Linq.Expressions.Expression<Func<T, bool>> predicate,
        bool asynchronous, CancellationToken token) =>
        asynchronous ? query.AnyAsync(predicate, token) : Task.FromResult(query.Any(predicate));
}
