using System.Linq.Expressions;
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

    internal static async Task<bool> HasActiveAssociationAsync(ManifestCatalogDbContext db, DurableOperationKey key, CancellationToken token,
        ManifestLocalId? resource = null, DeploymentGenerationRow? knownSource = null)
    {
        var receipt = await ReadAsync(db, key, token, knownSource: knownSource);
        return receipt is not null && await HasActiveAssociationAsync(db, receipt, token, resource);
    }

    internal static async Task<bool> HasActiveAssociationAsync(ManifestCatalogDbContext db, ResourceObservationReceipt receipt,
        CancellationToken token, ManifestLocalId? resource = null)
    {
        var row = await db.ResourceObservationReceipts.AsNoTracking().SingleAsync(x => x.Id == receipt.Id, token);
        var document = Decode(row.Document);
        var associations = resource is null ? document.Associations : document.Associations.Where(x => x.Resource == resource.Value).ToArray();
        if (associations.Length == 0 || resource is not null && associations.Length != 1) return false;
        foreach (var association in associations)
            if (!await IsActiveAsync(db, association.Management, token)) return false;
        return true;
    }

    private sealed record ReceiptHeader(ResourceObservationReceiptRow Receipt, DeploymentGenerationRow Source);

    private static Task<ReceiptHeader?> ReadHeaderAsync(ManifestCatalogDbContext db, Guid deployment, long generation, string groupId,
        bool asynchronous, CancellationToken token) =>
        (from receipt in db.ResourceObservationReceipts.AsNoTracking()
         join source in db.DeploymentGenerations.AsNoTracking()
             on new { DeploymentId = receipt.Deployment, receipt.Generation }
             equals new { source.DeploymentId, source.Generation }
         where receipt.Deployment == deployment && receipt.Generation == generation && receipt.Group == groupId
         select new ReceiptHeader(receipt, source)).ReceiptSingleAsync(asynchronous, token);

    private static ResourceObservationGroup? FindGroup(string graph, OperationId operation) =>
        DurableOperationGraphCodec.Decode(graph).ObservationGroups.SingleOrDefault(x => x.Operations.Contains(operation));

    private static async Task<ReceiptHeader?> ReadKnownHeaderAsync(ManifestCatalogDbContext db, DurableOperationKey key,
        Guid deployment, DeploymentGenerationRow? knownSource, bool asynchronous, CancellationToken token,
        DurableOperationGraph? frozenGraph = null)
    {
        if (knownSource is null || knownSource.DeploymentId != deployment || knownSource.Generation != key.Generation.Value)
            return null;
        ResourceObservationGroup? group;
        try
        {
            group = frozenGraph?.ObservationGroups.SingleOrDefault(x => x.Operations.Contains(key.OperationId)) ??
                FindGroup(knownSource.GraphJson, key.OperationId);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException or InvalidOperationException)
        { return null; }
        if (group is null) return null;
        var header = await ReadHeaderAsync(db, deployment, key.Generation.Value, group.Id, asynchronous, token);
        // Only the immutable group locator is supplied by the caller. The joined persisted
        // source and receipt must bind it before any of the original live checks can run.
        return header is not null && header.Source.GraphJson == knownSource.GraphJson &&
            header.Source.Fingerprint == knownSource.Fingerprint ? header : null;
    }

    internal sealed class WaitReadinessCapture(Guid transaction, Guid deployment)
    {
        private readonly Dictionary<DurableOperationKey, ResourceObservationReceipt> groups = [];
        private readonly HashSet<(long Generation, string Operation)> dependencies = [];

        internal IReadOnlyCollection<(long Generation, string Operation)> Dependencies => dependencies;
        internal void RememberDependency(ManifestCatalogDbContext db, DurableOperationKey key)
        {
            if (Matches(db, Guid.Parse(key.DeploymentId.ToString())))
                dependencies.Add((key.Generation.Value, key.OperationId.Value));
        }

        internal bool Matches(ManifestCatalogDbContext db, Guid id) => id == deployment && db.Database.CurrentTransaction?.TransactionId == transaction;
        internal ResourceObservationReceipt? Find(DurableOperationKey key) => groups.GetValueOrDefault(key);
        internal void Remember(ResourceObservationReceipt receipt)
        {
            foreach (var member in receipt.Operations) groups.Add(member.Key, receipt);
        }
    }

    internal static async Task<ResourceObservationReceipt?> ReadAsync(ManifestCatalogDbContext db,
        DurableOperationKey key, CancellationToken token, bool asynchronous = true, DeploymentGenerationRow? knownSource = null,
        DurableAggregateCompletion.ReadinessSource? frozenSource = null)
    {
        var deployment = Guid.Parse(key.DeploymentId.ToString());
        var capture = db.WaitReadinessReceipts;
        if (capture?.Matches(db, deployment) != true) capture = null;
        if (capture?.Find(key) is { } known)
        {
            token.ThrowIfCancellationRequested();
            return known;
        }
        var header = await ReadKnownHeaderAsync(db, key, deployment, frozenSource?.Row ?? knownSource, asynchronous, token, frozenSource?.Graph);
        if (header is null)
        {
            if (frozenSource is not null) return null;
            var sourceGraph = await db.DeploymentGenerations.AsNoTracking().Where(x => x.DeploymentId == deployment &&
                x.Generation == key.Generation.Value).Select(x => x.GraphJson).ReceiptSingleAsync(asynchronous, token);
            if (sourceGraph is null) return null;
            var frozenGroup = FindGroup(sourceGraph, key.OperationId);
            if (frozenGroup is null) return null;
            header = await ReadHeaderAsync(db, deployment, key.Generation.Value, frozenGroup.Id, asynchronous, token);
        }
        if (header is null) return null;
        var (row, source) = (header.Receipt, header.Source);
        if (row.Fingerprint != Fingerprint(source.Fingerprint, row.Document)) return null;
        if (frozenSource is { Row: var frozen } && (source.PlanId != frozen.PlanId || source.Fingerprint != frozen.Fingerprint ||
            source.ConfigurationJson != frozen.ConfigurationJson || source.ProviderInputsJson != frozen.ProviderInputsJson ||
            source.EnvironmentRecordId != frozen.EnvironmentRecordId || source.ApplicationRecordId != frozen.ApplicationRecordId)) return null;
        var inputs = frozenSource?.Inputs ?? source.Inputs();
        var graph = frozenSource?.Graph ?? DurableOperationGraphCodec.Decode(source.GraphJson);
        var document = Decode(row.Document);
        var group = graph.ObservationGroups.SingleOrDefault(x => x.Id == document.Group);
        if (frozenSource is null && DurableOperationGraphCodec.Fingerprint(inputs, graph) != source.Fingerprint || group is null || row.Group != group.Id ||
            document.Mode != (int)group.Mode || !group.Operations.Select(x => x.Value).ToHashSet(StringComparer.Ordinal).SetEquals(document.Operations.Select(x => x.Operation)) ||
            document.Operations.All(x => x.Operation != key.OperationId.Value)) return null;
        var resources = group.Operations.Select(id => graph.Nodes.Single(x => x.Id == id).ResourceId).Distinct().ToArray();
        if (document.Associations.Length != resources.Length || document.Associations.Select(x => x.Resource).Distinct().Count() != resources.Length) return null;
        var managementIds = document.Associations.Select(x => x.Management).Distinct().ToArray();
        if (managementIds.Length != resources.Length) return null;
        var management = await db.ResourceManagement.AsNoTracking().Where(x => managementIds.Contains(x.Id) &&
            x.Deployment == deployment && x.SourceGeneration == source.Generation).ReceiptArrayAsync(asynchronous, token);
        if (management.Length != resources.Length) return null;
        foreach (var resource in resources)
        {
            var association = document.Associations.SingleOrDefault(x => x.Resource == resource.Value);
            var managed = association is null ? null : management.SingleOrDefault(x => x.Id == association.Management);
            if (managed is null || managed.Resource != resource.Value || !ResourceContinuity.HasAcquisitionAuthority(managed, inputs)) return null;
        }
        foreach (var member in document.Operations)
            if (graph.Nodes.Single(x => x.Id.Value == member.Operation).RequiredOutput !=
                new ExternalOperationOutputIdentity(member.Contract, member.Key)) return null;
        var outputs = await ReadMembersAsync(db, deployment, row.Generation, document.Operations, asynchronous, token);
        if (outputs is null) return null;
        var operations = document.Operations.Select(member => new ObservationOperationConfirmation(
            key with { OperationId = OperationId.Create(member.Operation) }, member.Attempt, outputs[member.Operation])).ToArray();
        var expectedCredentials = inputs.Acquisitions.Resources.Where(x => resources.Contains(x.Resource) && x.Credential is not null).ToArray();
        if (document.Credentials.Length != expectedCredentials.Length) return null;
        foreach (var member in document.Credentials)
        {
            var expected = expectedCredentials.SingleOrDefault(x => x.Resource.Value == member.Resource)?.Credential;
            if (expected is null || expected.Id != member.Staged || expected.Reference.SecretId.ToString() != member.Secret.ToString() ||
                expected.Reference.SecretVersionId.ToString() != member.Version.ToString()) return null;
            var secret = await (
                from credential in db.ProtectedApplicationCredentials.AsNoTracking()
                join metadata in db.Secrets.AsNoTracking() on credential.Secret equals metadata.Id
                where credential.Id == member.Staged && credential.Environment == source.EnvironmentRecordId &&
                    credential.Application == source.ApplicationRecordId && credential.Resource == member.Resource &&
                    credential.Secret == member.Secret && credential.Version == member.Version && credential.ConfirmedReceipt == row.Id &&
                    credential.ProtectionFormat == db.SecretProtection.Format && credential.FormatVersion == db.SecretProtection.Version &&
                    metadata.CurrentVersionId == member.Version && db.SecretVersions.Any(version => version.Id == member.Version &&
                        version.SecretId == member.Secret && version.ProtectionFormat == db.SecretProtection.Format &&
                        version.FormatVersion == db.SecretProtection.Version)
                select metadata).ReceiptSingleAsync(asynchronous, token);
            var definition = new SecretDefinition(new SecretOwner.Resource(new(inputs.Environment, inputs.Revision.ApplicationRecordId,
                ManifestLocalId.Create(member.Resource))), SecretPurpose.ApplicationLogin);
            if (secret is null || !SecretRowMapping.Matches(definition, secret, db.SecretProtection.Backend)) return null;
        }
        if (group.Mode == ResourceAcquisitionMode.Reference)
        {
            foreach (var reservation in document.Reservations)
            {
                var association = document.Associations.Single(a => a.Resource == reservation.Resource).Management;
                var sharing = graph.Nodes.First(x => x.ResourceId.Value == reservation.Resource).Sharing;
                var sharingJson = sharing is null ? null : ReferenceSharingAuthorizationCodec.Encode(sharing);
                if (!await db.ResourceIdentityClaims.AsNoTracking().ReceiptAnyAsync(x => x.Provider == reservation.Provider && x.Namespace == reservation.Namespace &&
                    x.Value == reservation.Value && x.Association == association && x.SharingJson == sharingJson, asynchronous, token)) return null;
            }
        }
        else if (!await CheckReservationsAsync(db, source, document.Reservations, asynchronous, token)) return null;
        var receipt = new ResourceObservationReceipt(row.Id, new(document.EvidenceFormat, document.EvidenceJson), operations);
        capture?.Remember(receipt);
        return receipt;
    }

    private static async Task<bool> CheckReservationsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ImportReceiptReservation[] expected, bool asynchronous, CancellationToken token)
    {
        var scope = db.ProviderResourceReservations.AsNoTracking().Where(x => x.EnvironmentRecordId == source.EnvironmentRecordId &&
            x.ApplicationRecordId == source.ApplicationRecordId);
        foreach (var batch in expected.Distinct().Chunk(64))
        {
            var matches = scope.Where(AnyOf(batch.Select(reservation => (Expression<Func<ProviderResourceReservationRow, bool>>)(x =>
                x.ProviderInstanceId == reservation.Provider && x.ResourceLocalId == reservation.Resource &&
                x.Namespace == reservation.Namespace && x.Value == reservation.Value))));
            var count = asynchronous ? await matches.CountAsync(token) : matches.Count();
            if (count != batch.Length) return false;
        }
        return true;
    }

    internal sealed class ExactMember
    {
        public Guid Deployment { get; init; }
        public long Generation { get; init; }
        public required string Operation { get; init; }
        public Guid? Attempt { get; init; }
        public required string Contract { get; init; }
        public required string Key { get; init; }
        public required string Payload { get; init; }
    }

    internal static IQueryable<ExactMember> ConfirmedMembers(ManifestCatalogDbContext db) =>
            from operation in db.DurableOperations.AsNoTracking()
            join output in db.OperationOutputs.AsNoTracking()
                on new { operation.DeploymentId, operation.Generation, operation.OperationId }
                equals new { output.DeploymentId, output.Generation, output.OperationId }
            where operation.State == nameof(DurableOperationState.Succeeded) && operation.ReasonCode == null &&
                operation.DispatchedAt != null && operation.FinalizedAt != null &&
                db.DurableOperationAttempts.Any(attempt => attempt.AttemptId == operation.CurrentAttemptId &&
                    attempt.DeploymentId == operation.DeploymentId && attempt.Generation == operation.Generation &&
                    attempt.OperationId == operation.OperationId && attempt.AttemptNumber == operation.AttemptNumber &&
                    attempt.Outcome == nameof(DurableAttemptOutcome.Succeeded) &&
                    attempt.DispatchedAt == operation.DispatchedAt && attempt.FinishedAt == operation.FinalizedAt)
            select new ExactMember
            {
                Deployment = operation.DeploymentId,
                Generation = operation.Generation,
                Operation = operation.OperationId,
                Attempt = operation.CurrentAttemptId,
                Contract = output.Contract,
                Key = output.Key,
                Payload = output.Payload
            };

    private static async Task<IReadOnlyDictionary<string, ExternalOperationOutput>?> ReadMembersAsync(
        ManifestCatalogDbContext db, Guid deployment, long generation, ImportReceiptMember[] members, bool asynchronous, CancellationToken token)
    {
        var query = ConfirmedMembers(db).Where(member => member.Deployment == deployment && member.Generation == generation);

        var result = new Dictionary<string, ExternalOperationOutput>(StringComparer.Ordinal);
        foreach (var batch in members.Chunk(64))
        {
            var exact = query.Where(AnyOf(batch.Select(member => (Expression<Func<ExactMember, bool>>)(row =>
                row.Operation == member.Operation && row.Attempt == member.Attempt && row.Contract == member.Contract && row.Key == member.Key))))
                .Take(batch.Length + 1);
            var rows = await exact.ReceiptArrayAsync(asynchronous, token);
            if (rows.Length != batch.Length || rows.Select(row => row.Operation).Distinct(StringComparer.Ordinal).Count() != batch.Length)
                return null;
            var indexed = rows.ToDictionary(row => row.Operation, StringComparer.Ordinal);
            foreach (var member in batch)
            {
                if (!indexed.TryGetValue(member.Operation, out var row) || row.Attempt != member.Attempt || row.Contract != member.Contract ||
                    row.Key != member.Key || ResourcesReadyCheckpointCodec.Hash(row.Payload) != member.Fingerprint) return null;
                result.Add(member.Operation, new(row.Contract, row.Key, row.Payload));
            }
        }
        return result;
    }

    private static Expression<Func<T, bool>> AnyOf<T>(IEnumerable<Expression<Func<T, bool>>> matches)
    {
        var parameter = Expression.Parameter(typeof(T), "row");
        Expression? body = null;
        foreach (var match in matches)
        {
            var clause = Expression.Invoke(match, parameter);
            body = body is null ? clause : Expression.OrElse(body, clause);
        }
        return Expression.Lambda<Func<T, bool>>(body ?? Expression.Constant(false), parameter);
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
    internal static Task<T[]> ReceiptArrayAsync<T>(this IQueryable<T> query, bool asynchronous, CancellationToken token) =>
        asynchronous ? query.ToArrayAsync(token) : Task.FromResult(query.ToArray());
    internal static Task<T?> ReceiptSingleAsync<T>(this IQueryable<T> query, bool asynchronous, CancellationToken token) where T : class =>
        asynchronous ? query.SingleOrDefaultAsync(token) : Task.FromResult(query.SingleOrDefault());
    internal static Task<T?> ReceiptSingleAsync<T>(this IQueryable<T> query, System.Linq.Expressions.Expression<Func<T, bool>> predicate,
        bool asynchronous, CancellationToken token) where T : class =>
        asynchronous ? query.SingleOrDefaultAsync(predicate, token) : Task.FromResult(query.SingleOrDefault(predicate));
    internal static Task<bool> ReceiptAnyAsync<T>(this IQueryable<T> query, System.Linq.Expressions.Expression<Func<T, bool>> predicate,
        bool asynchronous, CancellationToken token) =>
        asynchronous ? query.AnyAsync(predicate, token) : Task.FromResult(query.Any(predicate));
}
