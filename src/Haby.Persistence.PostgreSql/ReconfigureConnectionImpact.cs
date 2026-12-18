using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Persistence.PostgreSql;

public sealed partial class PostgreSqlReconfigureImpact
{
    private sealed record CapturedOrigin(DeploymentGenerationRow Row, DurablePlanningInputs Inputs, DurableOperationGraph Graph);
    private sealed record AliasSelection(ProviderAliasRow Alias, ProviderConfigurationRevisionRow Revision, string Kind);
    private sealed record ConnectionEvidence(ILookup<(Guid Deployment, long Generation), ResourceObservationReceiptIntegrity.ExactMember> Outputs,
        ILookup<(Guid Deployment, long Generation), ResourceObservationReceiptRow> Receipts,
        IReadOnlyDictionary<(Guid Deployment, string Resource), ResourceManagementRow> Associations,
        ILookup<(Guid Provider, long Revision), ProviderRevisionSecretRefRow> References,
        ILookup<Guid, SharedCredentialBindingRow> Uses, ILookup<Guid, LocalSharedUse> LocalUses)
    {
        internal static ConnectionEvidence Empty { get; } = new(
            Array.Empty<ResourceObservationReceiptIntegrity.ExactMember>().ToLookup(row => (row.Deployment, row.Generation)),
            Array.Empty<ResourceObservationReceiptRow>().ToLookup(row => (row.Deployment, row.Generation)),
            new Dictionary<(Guid, string), ResourceManagementRow>(),
            Array.Empty<ProviderRevisionSecretRefRow>().ToLookup(row => (row.ProviderInstanceId, row.RevisionNumber)),
            Array.Empty<SharedCredentialBindingRow>().ToLookup(row => row.ProviderInstanceId), Array.Empty<LocalSharedUse>().ToLookup(row => row.Deployment));
    }
    private sealed record LocalSharedUse(Guid Deployment, long Generation, string Component, string Document, ConfigurationSharedUseRow Use);
    private sealed record ConfirmedConnection(AcceptedOperation Accepted, ExternalOperationOutput Output,
        IExternalOperationOutputContract Contract, ResourceManagementRow Association, Guid Attempt, long SourceGeneration);
    private sealed record ConnectionImpact(IReadOnlyList<FrozenResourceConnection> Connections, IReadOnlyList<ApplicationExportSource> Exports,
        IReadOnlyList<string> Reasons, bool PinsChanged, bool Unknown, bool Blocked);

    private static async Task<ConnectionEvidence> ReadConnectionEvidenceAsync(ManifestCatalogDbContext db, Installed[] relevant,
        IReadOnlyDictionary<(Guid, long), CapturedOrigin> origins, IReadOnlyDictionary<string, AliasSelection> aliases,
        Guid environment, CancellationToken token)
    {
        var relevantIds = relevant.Select(item => item.Owner.Id).ToHashSet();
        var keys = origins.Keys.Where(key => relevantIds.Contains(key.Item1)).ToArray();
        var ids = keys.Select(key => key.Item1).ToArray();
        var generations = keys.Select(key => key.Item2).ToArray();
        var exact = db.DeploymentGenerations.FromSqlInterpolated($"""
            SELECT source.* FROM unnest({ids}, {generations}) AS accepted(deployment_id, generation)
            JOIN application_deployment_generations AS source ON source.deployment_id = accepted.deployment_id AND source.generation = accepted.generation
            """).AsNoTracking();
        var outputs = await (from member in ResourceObservationReceiptIntegrity.ConfirmedMembers(db)
                             join source in exact on new { DeploymentId = member.Deployment, member.Generation } equals new { source.DeploymentId, source.Generation }
                             select member).ToArrayAsync(token);
        var receipts = await (from receipt in db.ResourceObservationReceipts.AsNoTracking()
                              join source in exact on new { DeploymentId = receipt.Deployment, receipt.Generation } equals new { source.DeploymentId, source.Generation }
                              select receipt).ToArrayAsync(token);
        var deployments = relevant.Select(item => item.Owner.Id).ToArray();
        var associations = await db.CurrentResourceManagement.AsNoTracking().Where(row => row.Environment == environment && deployments.Contains(row.Deployment)).ToArrayAsync(token);
        var aliasNames = aliases.Keys.ToArray();
        var references = await (from reference in db.ProviderRevisionSecretRefs.AsNoTracking()
                                join alias in db.ProviderAliases.AsNoTracking() on new { reference.ProviderInstanceId, reference.RevisionNumber, reference.EnvironmentRecordId }
                                    equals new { alias.ProviderInstanceId, alias.RevisionNumber, alias.EnvironmentRecordId }
                                where alias.EnvironmentRecordId == environment && aliasNames.Contains(alias.Alias)
                                select reference).Distinct().ToArrayAsync(token);
        var providers = relevant.SelectMany(item => item.Inputs.Providers.Entries.Values).Select(pin => Guid.Parse(pin.Instance.ToString()))
            .Concat(relevant.SelectMany(item => item.Snapshot.Exports).Select(export => Guid.Parse(export.Delivery.Provider.ToString()))).Distinct().ToArray();
        var uses = await PostgreSqlConfigurationApplicationAuthorization.ActiveApplicationUses(db, environment)
            .Where(row => providers.Contains(row.ProviderInstanceId)).ToArrayAsync(token);
        var localUses = await (from document in db.ConfigurationDocuments.AsNoTracking()
                               join source in exact on new { document.DeploymentId, document.Generation } equals new { source.DeploymentId, source.Generation }
                               join use in db.ConfigurationSharedUses.AsNoTracking() on document.Id equals use.Document
                               where use.Application == source.ApplicationRecordId && use.Environment == environment
                               select new LocalSharedUse(document.DeploymentId, document.Generation, document.Component, document.Document, use)).ToArrayAsync(token);
        return new(outputs.ToLookup(row => (row.Deployment, row.Generation)), receipts.ToLookup(row => (row.Deployment, row.Generation)),
            associations.ToDictionary(row => (row.Deployment, row.Resource)), references.ToLookup(row => (row.ProviderInstanceId, row.RevisionNumber)),
            uses.ToLookup(row => row.ProviderInstanceId), localUses.ToLookup(row => row.Deployment));
    }

    private ConnectionImpact CompareConnections(ManifestCatalogDbContext db, Installed item, IReadOnlyDictionary<ApplicationId, Installed> installed,
        IReadOnlyDictionary<(Guid, long), CapturedOrigin> origins, IReadOnlyDictionary<string, AliasSelection> aliases, ConnectionEvidence evidence)
    {
        var connections = item.Snapshot.Connections.ToDictionary(connection => connection.Resource);
        var exports = new List<ApplicationExportSource>();
        var reasons = new HashSet<string>(StringComparer.Ordinal);
        var unknown = false;
        var blocked = false;
        var pinsChanged = false;
        foreach (var pin in item.Inputs.Providers.Entries.Values)
        {
            aliases.TryGetValue(pin.Alias.Value, out var selected);
            if (SameProvider(pin, selected)) continue;
            pinsChanged = true;
            reasons.Add("provider-revision-verification-required");
            if (selected is null || selected.Alias.ProviderInstanceId.ToString() != pin.Instance.ToString() || selected.Revision.ImplementationId != pin.Implementation.Value)
            {
                blocked = true; reasons.Add("provider-selection-unavailable"); continue;
            }
            if (pin.Input is not ProviderInput.Resource resource || item.Inputs.Acquisitions.Resource(resource.Id).Mode != ResourceAcquisitionMode.ImportUseAndRetain ||
                Prepared(selected, evidence) is not { } prepared || FindConfirmed(db, item, resource.Id, null, origins, evidence) is not { } confirmed)
            {
                unknown = true;
                continue;
            }
            var target = pin with { Configuration = ProviderConfigurationRevisionNumber.Create(selected.Alias.RevisionNumber) };
            var saved = connections.GetValueOrDefault(resource.Id);
            var previous = saved is null ? confirmed.Output : saved.Apply(confirmed.Output);
            var projected = confirmed.Contract.ProjectConnection(confirmed.Accepted, confirmed.Output, target, prepared, saved?.Replacement?.Candidate.Reference);
            if (previous is null || projected is null || projected.Contract != previous.Contract || projected.Key != previous.Key)
            {
                unknown = true;
                continue;
            }
            var shared = item.Snapshot.Manifest.Spec.Exports.Values.Where(export => export.ResourceRef == resource.Id && export.Contract.Value == projected.Contract)
                .Any(export => confirmed.Contract.ExportApplicationDelivery(confirmed.Accepted, confirmed.Output, export.AccessProfile) is { } original &&
                    confirmed.Contract.ExportRefreshedApplicationDelivery(confirmed.Accepted, confirmed.Output, projected, target, export.AccessProfile) != original);
            if (projected == previous && !shared) { reasons.Add("provider-management-only"); continue; }
            unknown = true;
            reasons.Add("provider-connection-changed");
            if (projected == confirmed.Output && saved?.Replacement is null) connections.Remove(resource.Id);
            else connections[resource.Id] = new(resource.Id, ApplicationExportSource.Fingerprint(confirmed.Output), projected) { Replacement = saved?.Replacement };
        }
        foreach (var pin in item.Snapshot.RenderPins.Where(pin => pin.ProducerAction.Admission.Mode == ResourceAcquisitionMode.Reference || pin.SharedApplicationDeliverySlot is not null))
        {
            var request = item.Snapshot.Layouts.Single(layout => layout.Component == pin.Component).BindingRequests[pin.Request];
            if (request.Binding.Target is not NormalizedLocalResourceTarget) continue;
            var provider = item.Inputs.Providers.Resource(pin.ResourceLocalId);
            if (!SameProvider(provider, aliases.GetValueOrDefault(provider.Alias.Value))) continue;
            var confirmed = FindConfirmed(db, item, pin.ResourceLocalId, pin.OutputContract, origins, evidence);
            if (confirmed is null)
            {
                unknown = true; reasons.Add("shared-authority-verification-required"); continue;
            }
            foreach (var document in request.Projections.Select(projection => projection.Document).Distinct())
            {
                var uses = evidence.LocalUses[item.Owner.Id].Where(row => row.Generation == item.Row.Generation && row.Component == pin.Component.Value && row.Document == document.Value &&
                    row.Use.Resource == pin.ResourceLocalId.Value && row.Use.Association == confirmed.Association.Id && row.Use.Attempt == confirmed.Attempt &&
                    row.Use.Provider.ToString() == provider.Instance.ToString() && row.Use.Revision == provider.Configuration.Value && row.Use.Producer == pin.Producer.Value &&
                    row.Use.Formatter == pin.Formatter?.Value && row.Use.Implementation == pin.FormatterImplementation?.Value &&
                    (pin.SharedApplicationDeliverySlot is null || row.Use.Slot == pin.SharedApplicationDeliverySlot)).ToArray();
                if (uses.Length == 0)
                {
                    unknown = true; reasons.Add("shared-authority-verification-required"); continue;
                }
                if (uses.Any(row => !evidence.Uses[row.Use.Provider].Any(use => use.RevisionNumber == row.Use.Revision && use.Slot == row.Use.Slot &&
                    use.SecretId == row.Use.Secret && use.SecretVersionId == row.Use.Version)))
                {
                    blocked = true; reasons.Add("shared-authority-unavailable");
                }
            }
        }
        foreach (var previous in item.Snapshot.Exports)
        {
            if (!installed.TryGetValue(previous.Owner, out var owner) || owner.Owner.AppliedGeneration != owner.Row.Generation ||
                owner.Owner.DesiredGeneration != owner.Row.Generation || !owner.Snapshot.Manifest.Spec.Exports.TryGetValue(previous.Export, out var export) ||
                export.Contract != previous.Contract || export.ResourceRef != previous.Resource ||
                FindConfirmed(db, owner, previous.Resource, previous.Contract.Value, origins, evidence) is not { } confirmed ||
                owner.Snapshot.ConnectionFor(previous.Resource) is { Replacement: not null })
            {
                reasons.Add("export-verification-required"); unknown = true; exports.Add(previous); continue;
            }
            var pin = owner.Inputs.Providers.Resource(previous.Resource);
            if (!aliases.TryGetValue(pin.Alias.Value, out var alias) || !SameProvider(pin, alias))
            {
                reasons.Add("export-owner-refresh-required"); unknown = true;
            }
            var effective = owner.Snapshot.ConnectionFor(previous.Resource);
            var projected = effective is null ? confirmed.Output : effective.Apply(confirmed.Output);
            var delivery = effective is null ? confirmed.Contract.ExportApplicationDelivery(confirmed.Accepted, confirmed.Output, export.AccessProfile) :
                projected is null ? null : confirmed.Contract.ExportRefreshedApplicationDelivery(confirmed.Accepted, confirmed.Output, projected, pin, export.AccessProfile);
            if (delivery is null || delivery.Environment != owner.Inputs.Environment || delivery.Provider != pin.Instance || delivery.Revision != pin.Configuration)
            {
                reasons.Add("export-verification-required"); unknown = true; exports.Add(previous); continue;
            }
            if (!HasUse(delivery, evidence))
            {
                reasons.Add("export-authority-unavailable"); blocked = true; exports.Add(previous); continue;
            }
            var current = new ApplicationExportSource(previous.Owner, previous.Export, export.Contract, export.AccessProfile, owner.Inputs.Revision,
                DeploymentGeneration.Create(owner.Row.Generation), new(ApplicationDeploymentId.Parse(owner.Owner.Id.ToString()), DeploymentGeneration.Create(confirmed.SourceGeneration), confirmed.Accepted.Node.Id),
                export.ResourceRef, confirmed.Accepted.Node.Action, confirmed.Output.Key, confirmed.Attempt, confirmed.Association.Id, delivery,
                ApplicationExportSource.Fingerprint(confirmed.Output))
            { EffectivePayload = effective?.Effective.Payload };
            if (!previous.SameProducer(current))
            {
                reasons.Add("export-verification-required"); unknown = true; exports.Add(previous); continue;
            }
            if (current != previous) pinsChanged = true;
            if (!previous.SameConnection(current)) reasons.Add("export-connection-changed");
            exports.Add(current);
        }
        return new([.. connections.Values], exports, [.. reasons.Order(StringComparer.Ordinal)], pinsChanged, unknown, blocked);
    }

    private static bool SameProvider(ExactProviderResolution pin, AliasSelection? selection) => selection is not null &&
        selection.Alias.ProviderInstanceId.ToString() == pin.Instance.ToString() && selection.Alias.RevisionNumber == pin.Configuration.Value &&
        selection.Revision.ImplementationId == pin.Implementation.Value;

    private PreparedProviderConfiguration? Prepared(AliasSelection selection, ConnectionEvidence evidence)
    {
        var revision = selection.Revision;
        var codec = codecs.Where(item => item.ProviderKindId == selection.Kind && item.ShapeId == revision.ConfigurationShapeId &&
            item.PayloadFormatVersion == revision.PayloadFormatVersion).Take(2).ToArray();
        if (codec is not [var exact]) return null;
        var prepared = exact.Encode(exact.Decode(revision.PayloadJson));
        var references = evidence.References[(revision.ProviderInstanceId, revision.RevisionNumber)].ToArray();
        return prepared.PayloadJson == revision.PayloadJson && prepared.ImplementationId == revision.ImplementationId &&
            prepared.ProviderKindId == selection.Kind && prepared.SecretReferences.Count == references.Length && prepared.SecretReferences.All(reference =>
                references.Any(row => row.Slot == reference.Slot && row.SecretId.ToString() == reference.Reference.SecretId.ToString() &&
                    row.SecretVersionId.ToString() == reference.Reference.SecretVersionId.ToString())) ? prepared : null;
    }

    private ConfirmedConnection? FindConfirmed(ManifestCatalogDbContext db, Installed item, ManifestLocalId resource, string? outputContract,
        IReadOnlyDictionary<(Guid, long), CapturedOrigin> origins, ConnectionEvidence evidence)
    {
        if (!evidence.Associations.TryGetValue((item.Owner.Id, resource.Value), out var association) || association.Application != item.Owner.ApplicationRecordId ||
            association.Environment != item.Owner.EnvironmentRecordId || association.SourceGeneration > item.Row.Generation ||
            association.SourceGeneration != item.Row.Generation && !item.Graph.ReusedResources.Any(reuse => reuse.Resource == resource &&
                reuse.SourceGeneration == association.SourceGeneration && reuse.ManagementId == association.Id) ||
            !origins.TryGetValue((item.Owner.Id, association.SourceGeneration), out var captured)) return null;
        var (source, inputs, graph) = captured;
        if (source.ApplicationRecordId != association.Application || source.EnvironmentRecordId != association.Environment ||
            !ResourceContinuity.HasAcquisitionAuthority(association, inputs)) return null;
        var nodes = graph.Nodes.Where(node => node.ResourceId == resource && node.RequiredOutput is not null &&
            (outputContract is null || node.RequiredOutput.Contract == outputContract)).ToArray();
        if (nodes is not [var node] || node.RequiredOutput is not { } identity) return null;
        var rows = evidence.Outputs[(source.DeploymentId, source.Generation)].Where(row => row.Operation == node.Id.Value && row.Contract == identity.Contract && row.Key == identity.Key).ToArray();
        if (rows is not [var output] || output.Attempt is not { } attempt) return null;
        var registered = outputContracts.Where(contract => contract.Producer == node.Action && contract.Identity == identity).Take(2).ToArray();
        if (registered is not [var contract]) return null;
        var value = new ExternalOperationOutput(output.Contract, output.Key, output.Payload);
        var resourceInputs = source.InternalEffects ? InternalResourceStage.Project(inputs) : inputs;
        var resourceGraph = source.InternalEffects ? InternalResourceStage.Project(graph) : graph;
        var accepted = db.ProjectOperation(resourceInputs, resourceGraph, node);
        if (!contract.Validate(node, value) || !ResourceContinuity.SameProviderScope(accepted.Provider, item.Inputs.Providers.Resource(resource))) return null;
        if (node.Action.Admission.Mode != ResourceAcquisitionMode.Provision)
        {
            var group = graph.ObservationGroups.SingleOrDefault(group => group.Operations.Contains(node.Id));
            if (group is null || contract is not IResourceObservationOutputContract observation) return null;
            var receipt = evidence.Receipts[(source.DeploymentId, source.Generation)].SingleOrDefault(row => row.Group == group.Id);
            if (receipt is null || receipt.Fingerprint != ResourceObservationReceiptIntegrity.Fingerprint(source.Fingerprint, receipt.Document)) return null;
            var document = ResourceObservationReceiptIntegrity.Decode(receipt.Document);
            if (document.Group != group.Id || document.Mode != (int)group.Mode || !group.Operations.Select(operation => operation.Value).ToHashSet().SetEquals(document.Operations.Select(member => member.Operation)) ||
                !document.Associations.Select(row => row.Resource).ToHashSet(StringComparer.Ordinal).SetEquals(graph.Nodes.Where(operation => group.Operations.Contains(operation.Id)).Select(operation => operation.ResourceId.Value)) ||
                document.Associations.Any(row => !evidence.Associations.TryGetValue((source.DeploymentId, row.Resource), out var managed) || managed.Id != row.Management ||
                    managed.SourceGeneration != source.Generation || !ResourceContinuity.HasAcquisitionAuthority(managed, inputs)) ||
                document.Operations.Any(member => evidence.Outputs[(source.DeploymentId, source.Generation)].Count(row => row.Operation == member.Operation && row.Attempt == member.Attempt &&
                    row.Contract == member.Contract && row.Key == member.Key && member.Fingerprint == ResourcesReadyCheckpointCodec.Hash(row.Payload)) != 1) ||
                !observation.ValidateObservationEvidence(accepted, new(document.EvidenceFormat, document.EvidenceJson))) return null;
        }
        return new(accepted, value, contract, association, attempt, source.Generation);
    }

    private static bool HasUse(SharedCredentialScope scope, ConnectionEvidence evidence) => scope.Use == SharedCredentialUse.ApplicationDelivery &&
        evidence.Uses[Guid.Parse(scope.Provider.ToString())].Any(row => row.EnvironmentRecordId.ToString() == scope.Environment.ToString() &&
            row.RevisionNumber == scope.Revision.Value && row.Slot == scope.Slot && row.SecretId.ToString() == scope.Reference.SecretId.ToString() &&
            row.SecretVersionId.ToString() == scope.Reference.SecretVersionId.ToString());
}
