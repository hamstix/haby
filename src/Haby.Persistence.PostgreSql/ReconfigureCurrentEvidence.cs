using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class PostgreSqlReconfigureImpact
{
    private sealed record PreviewResources(
        IReadOnlyDictionary<Guid, DirectResourceAdmission> Admissions,
        IReadOnlySet<Guid> Terminals,
        ILookup<(Guid Deployment, long Generation), ResourceObservationReceiptIntegrity.ExactMember> Outputs,
        ILookup<(Guid Deployment, long Generation), ResourceObservationReceiptRow> Receipts)
    {
        internal static PreviewResources Empty { get; } = new(
            new Dictionary<Guid, DirectResourceAdmission>(), new HashSet<Guid>(),
            Array.Empty<ResourceObservationReceiptIntegrity.ExactMember>().ToLookup(row => (row.Deployment, row.Generation)),
            Array.Empty<ResourceObservationReceiptRow>().ToLookup(row => (row.Deployment, row.Generation)));
    }

    private static async Task<PreviewResources> ReadPreviewResourcesAsync(ManifestCatalogDbContext db,
        IReadOnlyDictionary<Guid, AppliedResourceState> states, CancellationToken token)
    {
        var expected = states.Values.SelectMany(state => state.Proof.Resources.Where(resource => !resource.Retained))
            .ToDictionary(resource => resource.ManagementId);
        var ids = expected.Keys.ToArray();
        if (ids.Length == 0) return PreviewResources.Empty;
        var rows = await db.CurrentResourceManagement.AsNoTracking().Where(row => ids.Contains(row.Id)).ToArrayAsync(token);
        if (rows.Length != ids.Length || rows.Any(row => !states.TryGetValue(row.Deployment, out var state) ||
            row.Environment != state.Source.EnvironmentRecordId || row.Application != state.Source.ApplicationRecordId))
            throw new InvalidDataException("Current impact Resource membership differs.");
        var admissions = await DirectResourceAdmission.ReadBatchAsync(db, rows, token);
        if (admissions.Values.Any(admitted => !admitted.MatchesExpected(expected[admitted.Management.Id])))
            throw new InvalidDataException("Current impact Resource evidence differs.");
        var terminals = await DirectResourceAdmission.ReadTerminalRowsAsync(db, admissions, expected, token);
        var groupKeys = admissions.Values.Where(admitted => admitted.Fact.ObservationGroup is not null).Select(admitted =>
            (admitted.Fact.Deployment, admitted.Fact.Generation, Group: admitted.Fact.ObservationGroup!.Id)).Distinct().ToArray();
        var receipts = await db.ResourceObservationReceipts.FromSqlInterpolated($"""
            SELECT receipt.* FROM unnest({groupKeys.Select(key => key.Deployment).ToArray()}, {groupKeys.Select(key => key.Generation).ToArray()}, {groupKeys.Select(key => key.Group).ToArray()}) AS accepted(deployment_id, generation, group_id)
            JOIN resource_import_receipts receipt ON receipt.deployment_id = accepted.deployment_id AND receipt.generation = accepted.generation AND receipt.group_id = accepted.group_id
            """).AsNoTracking().ToArrayAsync(token);
        var confirmed = new HashSet<Guid>();
        var outputs = new List<ResourceObservationReceiptIntegrity.ExactMember>();
        foreach (var admitted in admissions.Values)
        {
            var terminal = expected[admitted.Management.Id];
            var (deployment, generation) = (admitted.Fact.Deployment, admitted.Fact.Generation);
            var terminalRows = terminals[admitted.Management.Id];
            var exactOutputs = terminalRows.Outputs.OrderBy(row => row.OperationId).ThenBy(row => row.Contract).ThenBy(row => row.Key).ToArray();
            var fingerprint = admitted.ValidateTerminalFacts(terminal, terminalRows.Operations, terminalRows.Attempts, exactOutputs);
            if (fingerprint is null) continue;
            var state = states[deployment];
            var graph = state.Graph;
            if (generation != state.Source.Generation && !graph.ReusedResources.Any(reuse => reuse.ManagementId == admitted.Management.Id &&
                reuse.Resource == admitted.Inputs.Resource && reuse.SourceGeneration == generation && reuse.EvidenceFingerprint == fingerprint))
                continue;
            if (generation == state.Source.Generation && (admitted.Fact.Plan != state.Source.PlanId || admitted.Fact.Fingerprint != state.Source.Fingerprint))
                continue;
            if (!confirmed.Add(admitted.Management.Id))
                throw new InvalidDataException("Current impact Resource evidence is duplicated.");
            foreach (var output in exactOutputs)
            {
                var operation = terminalRows.Operations.Single(row => row.OperationId == output.OperationId);
                if (operation.DispatchedAt is null) continue;
                outputs.Add(new()
                {
                    Deployment = deployment,
                    Generation = generation,
                    Operation = output.OperationId,
                    Attempt = operation.CurrentAttemptId,
                    Contract = output.Contract,
                    Key = output.Key,
                    Payload = output.Payload
                });
            }
        }
        return new(admissions, confirmed, outputs.ToLookup(row => (row.Deployment, row.Generation)),
            receipts.ToLookup(row => (row.Deployment, row.Generation)));
    }
    private sealed record PreviewDocuments(IReadOnlyDictionary<(Guid Deployment, string Component, string Workload), string[]> Members,
        Guid[] RetainedRevisions);

    private static async Task<PreviewDocuments> ReadPreviewDocumentsAsync(ManifestCatalogDbContext db,
        IReadOnlyDictionary<Guid, AppliedResourceState> states, CancellationToken token)
    {
        if (states.Values.All(state => state.Completion is null))
            return new(new Dictionary<(Guid, string, string), string[]>(), []);
        var publications = states.Values.Where(state => state.Completion is not null).SelectMany(state =>
        {
            var graph = state.Graph;
            var retained = graph.WorkloadUpdate?.Document.RetainedPublications.Select(item => new CompletionPublication(
                item.Permission, item.Binding, item.Revision, item.PermissionToken, item.BindingToken, item.Request, item.Receipt, item.ReceiptHash)) ?? [];
            return state.Completion!.Publications.Select(item => (State: state, Publication: item, Retained: false))
                .Concat(retained.Select(item => (State: state, Publication: item, Retained: true)));
        }).ToArray();
        if (publications.Select(item => item.Publication.Permission).Distinct().Count() != publications.Length)
            throw new InvalidDataException("Ambiguous selected publication membership.");
        var ids = publications.Select(item => item.Publication.Permission).ToArray();
        var bindingIds = publications.Select(item => item.Publication.Binding).Distinct().ToArray();
        var receiptIds = publications.Select(item => item.Publication.Receipt).Distinct().ToArray();
        var revisions = publications.Select(item => item.Publication.Revision).Distinct().ToArray();
        var permissions = await db.RuntimeConfigurationPermissions.AsNoTracking().Where(row => ids.Contains(row.Id)).ToDictionaryAsync(row => row.Id, token);
        var bindings = await db.RuntimeIdentityBindings.AsNoTracking().Where(row => bindingIds.Contains(row.Id)).ToDictionaryAsync(row => row.Id, token);
        var receipts = await db.RuntimePublicationReceipts.AsNoTracking().Where(row => receiptIds.Contains(row.Id)).ToDictionaryAsync(row => row.Id, token);
        var documents = await db.ConfigurationDocuments.AsNoTracking().Where(row => revisions.Contains(row.Id))
            .Select(row => new { row.Id, row.DeploymentId, row.Generation, row.Component, row.Document, row.Fingerprint })
            .ToDictionaryAsync(row => row.Id, token);
        var recipients = (await db.WorkloadConfigurationRecipients.AsNoTracking().Where(row => revisions.Contains(row.RevisionId)).ToArrayAsync(token))
            .ToLookup(row => (row.DeploymentId, row.Generation, row.Component, row.Workload, row.Document, row.RevisionId));
        var publicationsByDeployment = publications.ToLookup(item => item.State.Source.DeploymentId);
        var selected = new Dictionary<(Guid Deployment, string Component, string Workload), string[]>();
        var retainedRevisions = new HashSet<Guid>();
        foreach (var state in states.Values.Where(state => state.Completion is not null))
        {
            var source = state.Source;
            var graph = state.Graph;
            var members = state.Roster!.Managed.ToDictionary(member => member.Id);
            var expected = InitialRetirementCompletion.CompletionTargets(state.Inputs, graph).ToLookup(item => item.Subject, StringComparer.Ordinal);
            var saved = publicationsByDeployment[source.DeploymentId];
            foreach (var item in saved)
                if (!bindings.TryGetValue(item.Publication.Binding, out var binding) || !members.ContainsKey(binding.ManagedWorkloadId))
                    throw new InvalidDataException("Selected publication binding membership differs.");
            var entriesByMember = saved.ToLookup(item => bindings[item.Publication.Binding].ManagedWorkloadId);
            var updates = graph.WorkloadUpdate?.Document.Members.ToDictionary(item => item.ManagedIdentity);
            foreach (var member in members.Values)
            {
                var update = updates?.GetValueOrDefault(member.Id);
                var retains = update is { RetainsDeployment: true } or { RetainsDelivery: true };
                var entries = entriesByMember[member.Id];
                var names = new HashSet<string>(StringComparer.Ordinal);
                var retained = new List<Guid>();
                var valid = true;
                foreach (var item in entries)
                {
                    var publication = item.Publication;
                    var binding = bindings[publication.Binding];
                    if (item.Retained != retains || !permissions.TryGetValue(publication.Permission, out var permission) ||
                        !receipts.TryGetValue(publication.Receipt, out var savedReceipt) || !documents.TryGetValue(publication.Revision, out var document))
                    { valid = false; break; }
                    var origin = RuntimePublicationCodec.Origin(permission.OriginPayload);
                    var receipt = InternalRuntimePublication.ReadReceipt(savedReceipt);
                    var recipient = recipients[(origin.Deployment, origin.Generation, origin.Component, origin.Workload, origin.Document, publication.Revision)].SingleOrDefault();
                    if (origin.Deployment != source.DeploymentId || origin.Environment != source.EnvironmentRecordId ||
                        origin.Application != source.ApplicationRecordId || origin.ManagedWorkload != member.Id || origin.Component != member.Component || origin.Workload != member.Workload ||
                        origin.Generation > source.Generation || item.Retained == (origin.Generation == source.Generation) ||
                        !item.Retained && (origin.Fingerprint != source.Fingerprint || origin.Plan != source.PlanId || origin.ManifestRevision != source.RevisionNumber || origin.Checkpoint != state.Proof.Id) ||
                        document.DeploymentId != source.DeploymentId || document.Generation != origin.Generation || document.Component != origin.Component ||
                        document.Document != origin.Document || document.Fingerprint != origin.ArtifactFingerprint || recipient is null ||
                        recipient.CheckpointId != origin.Checkpoint || recipient.InputFingerprint != origin.Fingerprint ||
                        binding.EnvironmentId != source.EnvironmentRecordId || binding.ProviderId != member.ProviderId ||
                        binding.Status != "Prepared" || binding.ConcurrencyToken != publication.BindingToken ||
                        permission.BindingId != publication.Binding || permission.RevisionId != publication.Revision || permission.Status != "Published" ||
                        permission.ConcurrencyToken != publication.PermissionToken || permission.LastRequest != publication.Request ||
                        savedReceipt.RequestKey != publication.Request || ResourcesReadyCheckpointCodec.Hash(savedReceipt.Payload) != publication.ReceiptHash ||
                        receipt.Request.Operation != RuntimePublicationOperation.PublishPermission || receipt.Outcome != RuntimePublicationOutcome.Published ||
                        receipt.Request.Origin != origin || receipt.Request.Binding != publication.Binding || receipt.Request.Revision != publication.Revision ||
                        receipt.After != InternalRuntimePublication.PermissionState(permission) || receipt.Binding != InternalRuntimePublication.BindingState(binding) ||
                        !names.Add(origin.Document))
                    { valid = false; break; }
                    if (item.Retained) retained.Add(document.Id);
                }
                var target = expected["Workload/" + member.Component + "/" + member.Workload].SingleOrDefault();
                if (!retains && (target is null || !names.SetEquals(target.Documents)) ||
                    retains && update is { RetainsDelivery: true } && names.Count == 0)
                    valid = false;
                if (!valid) continue;
                selected.Add((source.DeploymentId, member.Component, member.Workload), names.Order(StringComparer.Ordinal).ToArray());
                retainedRevisions.UnionWith(retained);
            }
        }
        return new(selected, retainedRevisions.ToArray());
    }
}
