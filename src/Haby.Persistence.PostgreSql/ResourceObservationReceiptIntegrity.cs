using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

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
        if (associations.Select(item => item.Resource).Distinct(StringComparer.Ordinal).Count() != associations.Length ||
            associations.Select(item => item.Management).Distinct().Count() != associations.Length) return false;
        return await ReadActiveAssociationsAsync(db, row.Deployment, row.Generation,
            associations.ToDictionary(item => item.Resource, item => item.Management, StringComparer.Ordinal), token);
    }

    private static async Task<bool> ReadActiveAssociationsAsync(ManifestCatalogDbContext db, Guid deployment, long generation,
        IReadOnlyDictionary<string, Guid> associations, CancellationToken token, Guid? environment = null, Guid? application = null)
    {
        var ids = associations.Values.ToArray();
        var active = await (from head in db.ResourceManagementHeads.AsNoTracking()
                            join history in db.ResourceManagement.AsNoTracking() on head.Management equals history.Id
                            where ids.Contains(history.Id) && history.Deployment == deployment && history.SourceGeneration == generation &&
                                (environment == null || history.Environment == environment) && (application == null || history.Application == application) &&
                                head.Environment == history.Environment && head.Application == history.Application && head.Resource == history.Resource
                            select new { history.Id, history.Resource }).Take(ids.Length + 1).ToArrayAsync(token);
        return active.Length == ids.Length && active.All(row => associations.GetValueOrDefault(row.Resource) == row.Id);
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
        // A superseded producer is never reconstructed from its generation. Its
        // exact admitted own operation and protected receipt identify the group.
        // Current source reads retain their existing full accepted-graph checks.
        if (knownSource is null && frozenSource is null &&
            !await db.ApplicationDeployments.AsNoTracking().ReceiptAnyAsync(row => row.Id == deployment &&
                (row.AppliedGeneration == key.Generation.Value || row.DesiredGeneration == key.Generation.Value), asynchronous, token))
        {
            var selector = "[{\"Id\":\"" + key.OperationId.Value + "\"}]";
            var matches = await db.ResourceManagement.FromSqlInterpolated($"""
                SELECT association.* FROM resource_management association
                WHERE association.deployment_id = {deployment} AND association.source_generation = {key.Generation.Value}
                    AND (association.admission_json::jsonb -> 'Nodes') @> CAST({selector} AS jsonb)
                """).AsNoTracking().Take(2).ReceiptArrayAsync(asynchronous, token);
            if (matches is not [var managed]) return null;
            var admitted = await DirectResourceAdmission.ReadAsync(db, managed, token, asynchronous);
            var node = admitted.OwnNodes.SingleOrDefault(operation => operation.Id == key.OperationId);
            if (node is null) return null;
            var direct = await ReadDirectAsync(db, admitted, node, token, asynchronous);
            if (direct is not null) capture?.Remember(direct);
            return direct;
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
        if (frozenSource is null && DurableOperationGraphCodec.Fingerprint(inputs, graph) != source.Fingerprint || group is null) return null;
        var receipt = await VerifyReceiptAsync(db, key, row, document, group, graph.Nodes, inputs.Acquisitions.Resources,
            source.EnvironmentRecordId, source.ApplicationRecordId, null, asynchronous, token);
        if (receipt is not null) capture?.Remember(receipt);
        return receipt;
    }

    internal sealed class VerifiedDirectGroup
    {
        private readonly ResourceAdmissionFact source;
        private readonly ResourceObservationGroup group;
        private readonly IReadOnlyDictionary<string, Guid> associations;
        private readonly ImportReceiptCredential[] credentials;
        private readonly ManifestCatalogDbContext context;
        private readonly IDbContextTransaction? transaction;
        internal ResourceObservationReceipt Receipt { get; }
        internal string Fingerprint { get; }

        private VerifiedDirectGroup(ResourceAdmissionFact source, ResourceObservationGroup group,
            IReadOnlyDictionary<string, Guid> associations, ResourceObservationReceipt receipt, string fingerprint,
            ImportReceiptCredential[] credentials, ManifestCatalogDbContext context)
        {
            this.source = source;
            this.group = group;
            this.associations = associations;
            Receipt = receipt;
            Fingerprint = fingerprint;
            this.credentials = credentials;
            this.context = context;
            transaction = context.Database.CurrentTransaction;
        }

        internal bool SharesCredentialSnapshot(ManifestCatalogDbContext db) =>
            ReferenceEquals(context, db) && transaction is not null &&
            ReferenceEquals(transaction, db.Database.CurrentTransaction) &&
            transaction.GetDbTransaction().IsolationLevel == System.Data.IsolationLevel.RepeatableRead;

        internal bool CoversCredentialOwner(ManagedResourceKey owner) =>
            source.Environment == Guid.Parse(owner.EnvironmentRecordId.ToString()) &&
            source.Application == Guid.Parse(owner.ApplicationRecordId.ToString()) &&
            associations.ContainsKey(owner.ResourceLocalId.Value);

        internal bool ConfirmsCredential(ManagedResourceKey owner, Guid staged, SecretRef reference, Guid receipt) =>
            Receipt.Id == receipt && CoversCredentialOwner(owner) &&
            credentials.Any(member => member.Resource == owner.ResourceLocalId.Value && member.Staged == staged &&
                member.Secret == Guid.Parse(reference.SecretId.ToString()) && member.Version == Guid.Parse(reference.SecretVersionId.ToString()));

        internal bool Matches(DirectResourceAdmission admitted) => MatchesDirectGroup(source, group, associations, admitted);

        internal static async Task<VerifiedDirectGroup?> ReadAsync(ManifestCatalogDbContext db,
            DirectResourceAdmission admitted, DurableOperationNode node, CancellationToken token, bool asynchronous = true,
            DirectResourceAdmission.VerifiedTerminalSelection? selected = null)
        {
            var accepted = admitted.Operation(node);
            var group = accepted.ObservationGroup;
            if (group is null || DirectGroupAssociations(admitted, group) is not { } associations) return null;
            var fact = admitted.Fact;
            var row = await db.ResourceObservationReceipts.AsNoTracking().Where(receipt => receipt.Deployment == fact.Deployment &&
                receipt.Generation == fact.Generation && receipt.Group == group.Id).ReceiptSingleAsync(asynchronous, token);
            if (row is null || row.Fingerprint != Fingerprint(fact.Fingerprint, row.Document)) return null;
            var document = Decode(row.Document);
            var key = new DurableOperationKey(ApplicationDeploymentId.Parse(fact.Deployment.ToString()), DeploymentGeneration.Create(fact.Generation), node.Id);
            ExactMember[]? complete = null;
            if (selected is not null && !selected.TryGroupMembers(db, admitted, group, associations, out complete)) return null;
            var receipt = await VerifyReceiptAsync(db, key, row, document, group, accepted.Nodes,
                accepted.Inputs.Members.Values.Select(member => member.Acquisition).ToArray(),
                fact.Environment, fact.Application, associations, asynchronous, token, complete);
            return receipt is null ? null : new(fact, group, associations, receipt, row.Fingerprint, document.Credentials, db);
        }


        internal Task<bool> HasActiveAssociationsAsync(ManifestCatalogDbContext db, CancellationToken token) =>
            ReadActiveAssociationsAsync(db, source.Deployment, source.Generation, associations, token, source.Environment, source.Application);
    }

    internal static bool MatchesDirectGroup(ResourceAdmissionFact source, ResourceObservationGroup group,
        IReadOnlyDictionary<string, Guid> associations, DirectResourceAdmission admitted)
    {
        var fact = admitted.Fact;
        if (source.Deployment != fact.Deployment || source.Environment != fact.Environment || source.Application != fact.Application ||
            source.Generation != fact.Generation || source.Plan != fact.Plan || source.Revision != fact.Revision || source.Fingerprint != fact.Fingerprint ||
            source.LogicalApplication != fact.LogicalApplication || fact.Management != admitted.Management.Id ||
            fact.Deployment != admitted.Management.Deployment || fact.Environment != admitted.Management.Environment || fact.Application != admitted.Management.Application ||
            fact.Generation != admitted.Management.SourceGeneration || admitted.Inputs.Resource.Value != admitted.Management.Resource || admitted.OwnNodes.Length == 0 ||
            admitted.Operation(admitted.OwnNodes[0]).ObservationGroup is not { } exact || exact.Id != group.Id || exact.Mode != group.Mode ||
            exact.Operations.Count != group.Operations.Count || !exact.Operations.ToHashSet().SetEquals(group.Operations)) return false;
        var members = DirectGroupAssociations(admitted, exact);
        return members is not null && members.Count == associations.Count && members.All(member => associations.GetValueOrDefault(member.Key) == member.Value);
    }

    private static Dictionary<string, Guid>? DirectGroupAssociations(DirectResourceAdmission admitted, ResourceObservationGroup group)
    {
        var members = admitted.ScopedNodes.Where(node => group.Operations.Contains(node.Id)).ToArray();
        if (members.Length != group.Operations.Count) return null;
        var resources = members.Select(node => node.ResourceId.Value).Distinct(StringComparer.Ordinal).ToArray();
        var associations = admitted.Fact.Scope.Where(edge => edge.ReusedMember is null && resources.Contains(edge.Resource, StringComparer.Ordinal))
            .ToDictionary(edge => edge.Resource, edge => edge.Management, StringComparer.Ordinal);
        associations.Add(admitted.Management.Resource, admitted.Management.Id);
        return resources.ToHashSet(StringComparer.Ordinal).SetEquals(associations.Keys) ? associations : null;
    }

    internal static async Task<ResourceObservationReceipt?> ReadDirectAsync(ManifestCatalogDbContext db,
        DirectResourceAdmission admitted, DurableOperationNode node, CancellationToken token, bool asynchronous = true) =>
        (await ReadDirectGroupAsync(db, admitted, node, token, asynchronous))?.Receipt;

    internal static Task<VerifiedDirectGroup?> ReadDirectGroupAsync(ManifestCatalogDbContext db,
        DirectResourceAdmission admitted, DurableOperationNode node, CancellationToken token, bool asynchronous = true) =>
        VerifiedDirectGroup.ReadAsync(db, admitted, node, token, asynchronous);

    internal static async Task<VerifiedDirectGroup?> ReadGroupInDecisionAsync(ManifestCatalogDbContext db,
        DirectResourceAdmission admitted, Dictionary<(Guid Deployment, long Generation, string Group), VerifiedDirectGroup> groups, CancellationToken token, bool sharedSnapshot = false, DirectResourceAdmission.VerifiedTerminalSelection? selected = null)
    {
        if (admitted.Fact.ObservationGroup is not { } declared) return null;
        var key = (admitted.Fact.Deployment, admitted.Fact.Generation, declared.Id);
        if (groups.TryGetValue(key, out var saved))
            return (!sharedSnapshot || saved.SharesCredentialSnapshot(db)) && saved.Matches(admitted) ? saved : null;
        var verified = await VerifiedDirectGroup.ReadAsync(db, admitted, admitted.OwnNodes[0], token, selected: selected);
        if (verified is not null) groups.Add(key, verified);
        return verified;
    }

    private static async Task<ResourceObservationReceipt?> VerifyReceiptAsync(ManifestCatalogDbContext db, DurableOperationKey key,
        ResourceObservationReceiptRow row, ImportReceiptDocument document, ResourceObservationGroup group,
        IReadOnlyList<DurableOperationNode> nodes, IReadOnlyList<ResourceAcquisitionRequest> acquisitions,
        Guid environment, Guid application, IReadOnlyDictionary<string, Guid>? admittedAssociations,
        bool asynchronous, CancellationToken token, ExactMember[]? complete = null)
    {
        var deployment = Guid.Parse(key.DeploymentId.ToString());
        if (row.Deployment != deployment || row.Generation != key.Generation.Value || row.Group != group.Id ||
            document.Group != group.Id || document.Mode != (int)group.Mode ||
            !group.Operations.Select(x => x.Value).ToHashSet(StringComparer.Ordinal).SetEquals(document.Operations.Select(x => x.Operation)) ||
            document.Operations.All(x => x.Operation != key.OperationId.Value) ||
            group.Operations.Any(operation => !nodes.Any(node => node.Id == operation))) return null;
        var resources = group.Operations.Select(id => nodes.Single(x => x.Id == id).ResourceId).Distinct().ToArray();
        if (document.Associations.Length != resources.Length || document.Associations.Select(x => x.Resource).Distinct().Count() != resources.Length) return null;
        var managementIds = document.Associations.Select(x => x.Management).Distinct().ToArray();
        if (managementIds.Length != resources.Length) return null;
        var management = await db.ResourceManagement.AsNoTracking().Where(x => managementIds.Contains(x.Id) &&
            x.Deployment == deployment && x.SourceGeneration == row.Generation).ReceiptArrayAsync(asynchronous, token);
        if (management.Length != resources.Length) return null;
        foreach (var resource in resources)
        {
            var association = document.Associations.SingleOrDefault(x => x.Resource == resource.Value);
            var managed = association is null ? null : management.SingleOrDefault(x => x.Id == association.Management);
            var acquisition = acquisitions.SingleOrDefault(item => item.Resource == resource);
            if (managed is null || acquisition is null || managed.Resource != resource.Value ||
                managed.Environment != environment || managed.Application != application ||
                managed.Origin != ResourceAcquisitionIntent.Origin(acquisition.Mode) ||
                managed.Authority != ResourceAcquisitionIntent.Authority(acquisition.Mode) ||
                admittedAssociations is not null && admittedAssociations.GetValueOrDefault(resource.Value) != managed.Id) return null;
        }
        foreach (var member in document.Operations)
            if (nodes.Single(x => x.Id.Value == member.Operation).RequiredOutput !=
                new ExternalOperationOutputIdentity(member.Contract, member.Key)) return null;
        var outputs = complete is null ? await ReadMembersAsync(db, deployment, row.Generation, document.Operations, asynchronous, token) :
            MatchConfirmedMembers(deployment, row.Generation, document.Operations, complete);
        if (outputs is null) return null;
        var operations = document.Operations.Select(member => new ObservationOperationConfirmation(
            key with { OperationId = OperationId.Create(member.Operation) }, member.Attempt, outputs[member.Operation])).ToArray();
        var expectedCredentials = acquisitions.Where(x => resources.Contains(x.Resource) && x.Credential is not null).ToArray();
        if (document.Credentials.Length != expectedCredentials.Length) return null;
        foreach (var member in document.Credentials)
        {
            var expected = expectedCredentials.SingleOrDefault(x => x.Resource.Value == member.Resource)?.Credential;
            if (expected is null || expected.Id != member.Staged || expected.Reference.SecretId.ToString() != member.Secret.ToString() ||
                expected.Reference.SecretVersionId.ToString() != member.Version.ToString()) return null;
            var secret = await (
                from credential in db.ProtectedApplicationCredentials.AsNoTracking()
                join metadata in db.Secrets.AsNoTracking() on credential.Secret equals metadata.Id
                where credential.Id == member.Staged && credential.Environment == environment &&
                    credential.Application == application && credential.Resource == member.Resource &&
                    credential.Secret == member.Secret && credential.Version == member.Version && credential.ConfirmedReceipt == row.Id &&
                    credential.ProtectionFormat == db.SecretProtection.Format && credential.FormatVersion == db.SecretProtection.Version &&
                    metadata.CurrentVersionId == member.Version && db.SecretVersions.Any(version => version.Id == member.Version &&
                        version.SecretId == member.Secret && version.ProtectionFormat == db.SecretProtection.Format &&
                        version.FormatVersion == db.SecretProtection.Version)
                select metadata).ReceiptSingleAsync(asynchronous, token);
            var definition = new SecretDefinition(new SecretOwner.Resource(new(EnvironmentRecordId.Parse(environment.ToString()), ApplicationRecordId.Parse(application.ToString()),
                ManifestLocalId.Create(member.Resource))), SecretPurpose.ApplicationLogin);
            if (secret is null || !SecretRowMapping.Matches(definition, secret, db.SecretProtection.Backend)) return null;
        }
        if (group.Mode == ResourceAcquisitionMode.Reference)
        {
            if (!await CheckClaimsAsync(db, environment, application, document, nodes, asynchronous, token)) return null;
        }
        else if (!await CheckReservationsAsync(db, environment, application, document.Reservations, asynchronous, token)) return null;
        return new ResourceObservationReceipt(row.Id, new(document.EvidenceFormat, document.EvidenceJson), Array.AsReadOnly(operations));
    }

    private sealed record ExactClaim(Guid Provider, string Namespace, string Value, Guid Environment, Guid Application,
        string Resource, Guid Association, string? Sharing);

    private static async Task<bool> CheckClaimsAsync(ManifestCatalogDbContext db, Guid environment, Guid application,
        ImportReceiptDocument document, IReadOnlyList<DurableOperationNode> nodes, bool asynchronous, CancellationToken token)
    {
        if (document.Reservations.Length > 1024 || !document.Associations.Select(item => item.Resource).ToHashSet(StringComparer.Ordinal)
            .SetEquals(document.Reservations.Select(item => item.Resource))) return false;
        var expected = new HashSet<ExactClaim>();
        foreach (var reservation in document.Reservations)
        {
            var association = document.Associations.Single(item => item.Resource == reservation.Resource);
            var node = nodes.First(item => item.ResourceId.Value == reservation.Resource);
            var sharing = node.Sharing is { } authorization ? ReferenceSharingAuthorizationCodec.Encode(authorization) : null;
            if (node.References.ProviderInstance.ToString() != reservation.Provider.ToString() ||
                !expected.Add(new(reservation.Provider, reservation.Namespace, reservation.Value, environment, application,
                    reservation.Resource, association.Management, sharing))) return false;
        }
        var ids = document.Associations.Select(item => item.Management).ToArray();
        // Select by membership alone. Filtering other columns before the exact set
        // comparison could hide malformed or extra claims on a selected association.
        var rows = await db.ResourceIdentityClaims.AsNoTracking().Where(row => ids.Contains(row.Association))
            .Select(row => new ExactClaim(row.Provider, row.Namespace, row.Value, row.Environment, row.Application,
                row.Resource, row.Association, row.SharingJson)).Take(expected.Count + 1).ReceiptArrayAsync(asynchronous, token);
        return rows.Length == expected.Count && expected.SetEquals(rows);
    }

    private static async Task<bool> CheckReservationsAsync(ManifestCatalogDbContext db, Guid environment, Guid application,
        ImportReceiptReservation[] expected, bool asynchronous, CancellationToken token)
    {
        var scope = db.ProviderResourceReservations.AsNoTracking().Where(x => x.EnvironmentRecordId == environment &&
            x.ApplicationRecordId == application);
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

    internal static async Task<IReadOnlyDictionary<string, ExternalOperationOutput>?> ReadMembersAsync(
        ManifestCatalogDbContext db, Guid deployment, long generation, ImportReceiptMember[] members, bool asynchronous, CancellationToken token)
    {
        var query = ConfirmedMembers(db).Where(member => member.Deployment == deployment && member.Generation == generation);

        var selected = new List<ExactMember>();
        foreach (var batch in members.Chunk(64))
        {
            var exact = query.Where(AnyOf(batch.Select(member => (Expression<Func<ExactMember, bool>>)(row =>
                row.Operation == member.Operation && row.Attempt == member.Attempt && row.Contract == member.Contract && row.Key == member.Key))))
                .Take(batch.Length + 1);
            var rows = await exact.ReceiptArrayAsync(asynchronous, token);
            if (rows.Length != batch.Length) return null;
            selected.AddRange(rows);
        }
        return MatchConfirmedMembers(deployment, generation, members, selected);
    }

    private static IReadOnlyDictionary<string, ExternalOperationOutput>? MatchConfirmedMembers(Guid deployment, long generation,
        ImportReceiptMember[] members, IReadOnlyList<ExactMember> rows)
    {
        if (rows.Count != members.Length || rows.Select(row => row.Operation).Distinct(StringComparer.Ordinal).Count() != members.Length ||
            rows.Any(row => row.Deployment != deployment || row.Generation != generation)) return null;
        var indexed = rows.ToDictionary(row => row.Operation, StringComparer.Ordinal);
        var result = new Dictionary<string, ExternalOperationOutput>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (!indexed.TryGetValue(member.Operation, out var row) || row.Attempt != member.Attempt || row.Contract != member.Contract ||
                row.Key != member.Key || ResourcesReadyCheckpointCodec.Hash(row.Payload) != member.Fingerprint) return null;
            result.Add(member.Operation, new(row.Contract, row.Key, row.Payload));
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
