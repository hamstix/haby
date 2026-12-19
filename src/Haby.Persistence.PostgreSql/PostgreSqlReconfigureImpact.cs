using System.Collections.Immutable;
using System.Data;
using Haby.Application;
using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class PostgreSqlReconfigureImpact(IDbContextFactory<ManifestCatalogDbContext> contexts, ConfigurationRenderingCatalog rendering,
    IEnumerable<IExternalOperationOutputContract> outputContracts, IEnumerable<IProviderConfigurationCodec> codecs)
{
    private sealed record Installed(ApplicationId Application, ApplicationDeploymentRow Owner, DeploymentGenerationRow Row,
        DurablePlanningInputs Inputs, DurableOperationGraph Graph, ConfigurationPlanningSnapshot Snapshot);

    public async Task<IReadOnlyList<ReconfigureApplicationImpact>> InspectAsync(ReconfigureImpactSelection selection, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var view = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var environment = await db.Environments.AsNoTracking().SingleOrDefaultAsync(row => row.EnvironmentId == selection.Environment.Value, token);
        if (environment is null) return [];
        var metadata = new EnvironmentMetadata(EnvironmentRecordId.Parse(environment.Id.ToString()), selection.Environment);
        var sources = await (from owner in db.ApplicationDeployments.AsNoTracking()
                             join application in db.Applications.AsNoTracking() on owner.ApplicationRecordId equals application.Id
                             join source in db.DeploymentGenerations.AsNoTracking() on owner.Id equals source.DeploymentId
                             where owner.EnvironmentRecordId == environment.Id && (source.Generation == owner.AppliedGeneration || source.Generation == owner.DesiredGeneration)
                             orderby application.ApplicationId
                             select new { owner, application.ApplicationId, source }).ToArrayAsync(token);
        var installed = new List<Installed>();
        foreach (var item in sources.Where(item => item.source.Generation == (item.owner.AppliedGeneration ?? item.owner.DesiredGeneration)))
        {
            var application = ApplicationId.Create(item.ApplicationId);
            if (item.source.Presence == nameof(DesiredPresence.Absent)) continue;
            if (item.source.ApplicationRecordId != item.owner.ApplicationRecordId || item.source.EnvironmentRecordId != environment.Id ||
                item.source.EnvironmentKey != selection.Environment.Value || item.source.Presence != nameof(DesiredPresence.Present))
                throw new InvalidDataException("Invalid installed impact snapshot.");
            var inputs = item.source.Inputs();
            var graph = DurableOperationGraphCodec.Decode(item.source.GraphJson);
            graph.ValidateReferences(inputs);
            if (inputs.Providers.Declaration.ApplicationId != application || inputs.Configuration is not { } frozen ||
                DurableOperationGraphCodec.Fingerprint(inputs, graph) != item.source.Fingerprint) throw new InvalidDataException("Invalid installed impact snapshot.");
            installed.Add(new(application, item.owner, item.source, inputs, graph, frozen));
        }
        var desiredInputs = installed.ToDictionary(item => item.Owner.Id, item => item.Inputs);
        foreach (var item in sources.Where(item => item.source.Generation == item.owner.DesiredGeneration && item.owner.AppliedGeneration != item.owner.DesiredGeneration))
        {
            if (item.source.Presence == nameof(DesiredPresence.Absent)) { desiredInputs.Remove(item.owner.Id); continue; }
            var inputs = item.source.Inputs();
            var graph = DurableOperationGraphCodec.Decode(item.source.GraphJson);
            graph.ValidateReferences(inputs);
            if (item.source.ApplicationRecordId != item.owner.ApplicationRecordId || item.source.EnvironmentRecordId != environment.Id ||
                item.source.EnvironmentKey != selection.Environment.Value || inputs.Providers.Declaration.ApplicationId.Value != item.ApplicationId ||
                DurableOperationGraphCodec.Fingerprint(inputs, graph) != item.source.Fingerprint) throw new InvalidDataException("Invalid desired impact snapshot.");
            desiredInputs[item.owner.Id] = inputs;
        }
        var byApplication = installed.ToDictionary(item => item.Application);
        var referencedPins = installed.SelectMany(item => item.Inputs.Providers.Entries.Values)
            .Concat(desiredInputs.Values.SelectMany(inputs => inputs.Providers.Entries.Values)).ToArray();
        var referencedAliases = referencedPins.Select(pin => pin.Alias.Value).Distinct(StringComparer.Ordinal).ToArray();
        var referencedProviders = referencedPins.Select(pin => Guid.Parse(pin.Instance.ToString()))
            .Concat(installed.SelectMany(item => item.Snapshot.Exports).Concat(desiredInputs.Values.SelectMany(inputs => inputs.Configuration?.Exports ?? []))
                .Select(export => Guid.Parse(export.Delivery.Provider.ToString()))).Distinct().ToArray();
        var providerOwners = await db.ProviderInstances.AsNoTracking().Where(row => row.EnvironmentRecordId == environment.Id &&
            (referencedProviders.Contains(row.Id) || db.ProviderAliases.Any(alias => alias.EnvironmentRecordId == environment.Id &&
                alias.ProviderInstanceId == row.Id && referencedAliases.Contains(alias.Alias))))
            .Select(row => new { row.Id, row.Name, row.ProviderKindId }).ToDictionaryAsync(row => row.Id, token);
        var aliasRows = await (from alias in db.ProviderAliases.AsNoTracking()
                               join revision in db.ProviderConfigurationRevisions.AsNoTracking()
                                   on new { alias.ProviderInstanceId, alias.EnvironmentRecordId, alias.RevisionNumber }
                                   equals new { revision.ProviderInstanceId, revision.EnvironmentRecordId, revision.RevisionNumber }
                               where alias.EnvironmentRecordId == environment.Id && referencedAliases.Contains(alias.Alias) && revision.IsSealed
                               select new { alias, revision }).ToArrayAsync(token);
        var aliases = aliasRows.Where(row => providerOwners.ContainsKey(row.alias.ProviderInstanceId)).Select(row =>
            new AliasSelection(row.alias, row.revision, providerOwners[row.alias.ProviderInstanceId].ProviderKindId)).ToArray();
        var aliasIndex = aliases.ToDictionary(item => item.Alias.Alias, StringComparer.Ordinal);
        var installedNames = installed.Select(item => item.Application.Value).ToArray();
        var scopes = await db.ProfileAssignments.AsNoTracking().Where(row => row.EnvironmentRecordId == environment.Id &&
            (row.TargetKind == "environment" || installedNames.Contains(row.ApplicationId))).ToArrayAsync(token);
        var scopeIndex = scopes.ToDictionary(row => (row.TargetKind, row.ApplicationId, row.ComponentRef));
        var byDeployment = installed.ToDictionary(item => item.Owner.Id,
            item => ConfigurationPlanningCapture.MaterializeInspectionScopes(metadata, item.Snapshot.Manifest, scopeIndex));
        var candidates = installed.Where(item => selection.All || selection.Applications.Contains(item.Application) ||
            selection.Provider is { } provider && (item.Inputs.Providers.Entries.Values.Any(pin => MatchesProvider(pin, provider)) ||
                desiredInputs.GetValueOrDefault(item.Owner.Id)?.Providers.Entries.Values.Any(pin => MatchesProvider(pin, provider)) == true ||
                item.Snapshot.Exports.Concat(desiredInputs.GetValueOrDefault(item.Owner.Id)?.Configuration?.Exports ?? [])
                    .Any(export => MatchesExportProvider(export, provider))) ||
            selection.Profile is { } profile && (item.Snapshot.Scopes.Concat(byDeployment[item.Owner.Id])
                .Concat(desiredInputs.GetValueOrDefault(item.Owner.Id)?.Configuration?.Scopes ?? [])
                .SelectMany(scope => scope.Declaration.Decisions).Any(decision => decision.ProfileId == profile))).ToArray();
        if (candidates.Length == 0) return [];
        bool MatchesProvider(ExactProviderResolution pin, ProviderAlias provider) => pin.Alias == provider ||
            providerOwners.GetValueOrDefault(Guid.Parse(pin.Instance.ToString()))?.Name == provider.Value;
        bool MatchesExportProvider(ApplicationExportSource export, ProviderAlias provider) =>
            providerOwners.GetValueOrDefault(Guid.Parse(export.Delivery.Provider.ToString()))?.Name == provider.Value ||
            byApplication.TryGetValue(export.Owner, out var owner) &&
            owner.Inputs.Providers.Entries.TryGetValue(new ProviderInput.Resource(export.Resource), out var pin) &&
            pin.Alias == provider;
        var selectedIds = candidates.Select(item => item.Owner.ApplicationRecordId).ToArray();
        var selectedScopes = candidates.SelectMany(item => byDeployment[item.Owner.Id]).ToArray();
        var references = selectedScopes.SelectMany(scope => scope.Declaration.Decisions).OfType<ProfileDecision.Use>()
            .Select(use => use.Reference).Distinct().ToArray();
        var profiles = await PostgreSqlConfigurationProfileStore.ReadExactAsync(db, references, token);
        var parameters = await db.ApplicationParameterAssignments.AsNoTracking().Where(row => row.EnvironmentRecordId == environment.Id &&
            selectedIds.Contains(row.ApplicationRecordId)).ToDictionaryAsync(row => row.ApplicationRecordId, token);
        var named = profiles.SelectMany(profile => profile.Contributions).SelectMany(contribution => contribution.SecretProjections)
            .Select(projection => projection.SecretRef).Distinct().ToArray();
        var names = named.Select(reference => reference.Name).Distinct().ToArray();
        var numbers = named.Select(reference => reference.Version).Distinct().ToArray();
        var secretRows = await (from secret in db.Secrets.AsNoTracking()
                                join version in db.SecretVersions.AsNoTracking() on secret.Id equals version.SecretId
                                where secret.EnvironmentRecordId == environment.Id && secret.Owner == "Environment" && secret.Purpose == "Configuration" &&
                                secret.ApplicationRecordId == null && secret.ResourceLocalId == null && secret.Name != null && names.Contains(secret.Name) &&
                                version.Number != null && numbers.Contains(version.Number.Value)
                                select new { secret.Name, Secret = secret.Id, Version = version.Id, Number = version.Number!.Value }).ToArrayAsync(token);
        var secrets = secretRows.ToDictionary(row => new ProfileNamedSecretRef(row.Name!, row.Number),
            row => new SecretRef(SecretId.Parse(row.Secret.ToString()), SecretVersionId.Parse(row.Version.ToString())));
        var relevant = candidates.Concat(candidates.SelectMany(item => item.Snapshot.Exports.Select(export => byApplication.GetValueOrDefault(export.Owner))).OfType<Installed>())
            .DistinctBy(item => item.Owner.Id).ToArray();
        var recipientKeys = candidates.SelectMany(item => (item.Graph.WorkloadUpdate?.Document.Members ?? [])
                .Where(member => member.RetainsDeployment).Select(member => (item.Owner.Id, Generation: member.OriginGeneration ?? item.Graph.WorkloadUpdate!.Document.BaselineGeneration))
                .Append((item.Owner.Id, item.Row.Generation))).Distinct().ToArray();
        var originKeys = relevant.SelectMany(item => item.Graph.ReusedResources.Select(reuse => (item.Owner.Id, reuse.SourceGeneration)))
            .Concat(recipientKeys.Select(key => (key.Id, SourceGeneration: key.Generation))).Distinct().ToArray();
        var originIds = originKeys.Select(key => key.Id).ToArray();
        var originGenerations = originKeys.Select(key => key.SourceGeneration).ToArray();
        var origins = await ReadExactGenerationsAsync(db, originIds, originGenerations, token);
        var originIndex = relevant.ToDictionary(item => (item.Row.DeploymentId, item.Row.Generation),
            item => new CapturedOrigin(item.Row, item.Inputs, item.Graph));
        foreach (var row in origins)
        {
            if (originIndex.ContainsKey((row.DeploymentId, row.Generation))) continue;
            var inputs = row.Inputs();
            var graph = DurableOperationGraphCodec.Decode(row.GraphJson);
            graph.ValidateReferences(inputs);
            if (DurableOperationGraphCodec.Fingerprint(inputs, graph) != row.Fingerprint) throw new InvalidDataException("Invalid impact producer origin.");
            originIndex.Add((row.DeploymentId, row.Generation), new(row, inputs, graph));
        }
        var namingRows = await (from selected in db.ResourceNamingSelections.AsNoTracking()
                                join policy in db.ResourceNamingPolicies.AsNoTracking() on new { selected.Environment, selected.Name, selected.Revision }
                                    equals new { policy.Environment, policy.Name, policy.Revision }
                                where selected.Environment == environment.Id
                                select new { selected, policy.Snapshot }).ToArrayAsync(token);
        var naming = namingRows.ToDictionary(row => row.selected.Alias, row => ResourceNamingCodec.Decode(row.Snapshot) with { SelectionToken = row.selected.Token.ToString("D") }, StringComparer.Ordinal);
        var placementRows = await db.PlacementSelections.AsNoTracking().Where(row => row.EnvironmentRecordId == environment.Id).ToArrayAsync(token);
        var placements = placementRows.ToLookup(row => row.ProviderAlias, StringComparer.Ordinal);
        var connectionItems = relevant.Where(item => item.Snapshot.Exports.Count != 0 || item.Snapshot.Manifest.Spec.Exports.Count != 0 ||
            item.Inputs.Providers.Entries.Values.Any(pin => !SameProvider(pin, aliasIndex.GetValueOrDefault(pin.Alias.Value))) || item.Snapshot.RenderPins.Any(pin => pin.ProducerAction.Admission.Mode == ResourceAcquisitionMode.Reference || pin.SharedApplicationDeliverySlots.Length != 0)).ToArray();
        var connections = connectionItems.Length == 0 ? ConnectionEvidence.Empty : await ReadConnectionEvidenceAsync(db, connectionItems, originIndex, aliasIndex, environment.Id, token);
        var selectionProviders = relevant.Any(item => item.Snapshot.RenderPins.Any(pin => pin.SharedDeliveryFacts is not null))
            ? await ResourceProviderDispatch.CaptureSelectionAsync(db, metadata.RecordId,
                aliases.Select(item => (item.Alias.ProviderInstanceId, item.Alias.RevisionNumber)).Concat(
                    relevant.SelectMany(item => item.Snapshot.Exports).Select(export =>
                        (Guid.Parse(export.Delivery.Provider.ToString()), export.Delivery.Revision.Value))), codecs, token)
            : new Dictionary<(Guid Provider, long Revision), PreparedProviderConfiguration>();

        var recipients = await db.WorkloadConfigurationRecipients.FromSqlInterpolated($"""
            SELECT recipient.* FROM unnest({recipientKeys.Select(key => key.Id).ToArray()}, {recipientKeys.Select(key => key.Generation).ToArray()}) AS accepted(deployment_id, generation)
            JOIN workload_configuration_recipients AS recipient ON recipient.deployment_id = accepted.deployment_id AND recipient.generation = accepted.generation
            """).AsNoTracking().ToArrayAsync(token);
        var recipientIndex = recipients.ToLookup(row => row.DeploymentId);
        var completionTargets = new Dictionary<(Guid, long), InitialRetirementTarget[]>();
        var result = new List<ReconfigureApplicationImpact>();
        foreach (var item in candidates)
        {
            var reasons = new List<string>();
            var deployment = ApplicationDeploymentId.Parse(item.Owner.Id.ToString());
            var desired = desiredInputs.GetValueOrDefault(item.Owner.Id);
            var pending = item.Owner.AppliedGeneration != item.Owner.DesiredGeneration;
            var ownerDependencies = (desired?.Configuration?.Exports ?? []).GroupBy(export => export.Owner).Select(group =>
            {
                var original = group.First();
                var owner = byApplication.GetValueOrDefault(group.Key);
                var refresh = owner is null || owner.Owner.AppliedGeneration != owner.Owner.DesiredGeneration ||
                    group.Any(export => !owner.Inputs.Providers.Entries.TryGetValue(new ProviderInput.Resource(export.Resource), out var pin) ||
                        !SameProvider(pin, aliasIndex.GetValueOrDefault(pin.Alias.Value)) ||
                        pending && export.AppliedGeneration.Value != owner.Owner.AppliedGeneration);
                var generation = pending ? original.AppliedGeneration.Value : owner?.Owner.AppliedGeneration ?? original.AppliedGeneration.Value;
                return new ReconfigureOwner(group.Key, original.Producer.DeploymentId, generation, refresh);
            }).OrderBy(owner => owner.Application.Value, StringComparer.Ordinal).ToArray();
            ReconfigureApplicationImpact Describe(ReconfigureImpactAction action, IReadOnlyList<string> why,
                IReadOnlyList<ReconfigureComponentImpact> components, string? expectation = null) =>
                new(item.Application, item.Owner.AppliedGeneration, item.Owner.DesiredGeneration, action, why, components)
                { Deployment = deployment, TargetRevision = desired?.Revision, SelectionToken = expectation, Owners = ownerDependencies };
            if (pending)
            {
                result.Add(Describe(ReconfigureImpactAction.Pending, ["generation-pending"], []));
                continue;
            }
            var frozen = item.Snapshot;
            var currentScopes = byDeployment[item.Owner.Id];
            var selectedProfiles = currentScopes.SelectMany(scope => scope.Declaration.Decisions).OfType<ProfileDecision.Use>()
                .Select(use => use.Reference).ToHashSet();
            var exactProfiles = profiles.Where(profile => selectedProfiles.Contains(profile.Reference)).ToArray();
            var state = parameters.TryGetValue(item.Owner.ApplicationRecordId, out var assignment)
                ? PostgreSqlApplicationParameterAssignmentStore.Rehydrate(assignment, item.Inputs.Revision.ApplicationRecordId) : null;
            var parameter = ParameterPlanningSnapshot.Resolve(frozen.Manifest, selection.Environment,
                state?.Values ?? ImmutableDictionary<ApplicationParameterKey, ConfigurationValue>.Empty);
            if (parameter.Diagnostics.Count != 0)
            {
                result.Add(Describe(ReconfigureImpactAction.Blocked, ["parameter-inputs"], []));
                continue;
            }
            var producerNodes = item.Graph.Nodes.ToList();
            foreach (var reused in item.Graph.ReusedResources)
            {
                if (!originIndex.TryGetValue((item.Owner.Id, reused.SourceGeneration), out var origin) || origin.Row.ApplicationRecordId != item.Owner.ApplicationRecordId || origin.Row.EnvironmentRecordId != environment.Id)
                    throw new InvalidDataException("Missing impact producer origin.");
                producerNodes.AddRange(origin.Graph.Nodes.Where(node => node.ResourceId == reused.Resource));
            }
            var impact = CompareConnections(db, item, byApplication, originIndex, aliasIndex, connections);
            reasons.AddRange(impact.Reasons);
            var selectedProviders = new List<ReconfigureSelectionToken.Provider>();
            foreach (var pin in item.Inputs.Providers.Entries.Values)
            {
                var selectedProvider = aliasIndex.GetValueOrDefault(pin.Alias.Value);
                var selectedNaming = pin.Input is ProviderInput.Resource ? naming.GetValueOrDefault(pin.Alias.Value, ResourceNamingSnapshot.Default) : null;
                var selectedPlacement = pin.Input is ProviderInput.Workload subject ? PostgreSqlDurableDeploymentPlanner.SelectPlacement(placements[pin.Alias.Value],
                    item.Application.Value, subject.Component.Value, frozen.Manifest.Spec.Components[subject.Component].Workloads[subject.Id].PlacementRef?.Value) : null;
                if (selectedProvider is not null)
                    selectedProviders.Add(new(ReconfigureSelectionToken.Subject(pin.Input), pin.Alias.Value, selectedProvider.Alias.ProviderInstanceId.ToString(),
                        selectedProvider.Alias.RevisionNumber, selectedProvider.Revision.ImplementationId, selectedNaming?.SelectionToken, selectedPlacement));
                if (pin.Input is ProviderInput.Resource && pin.ResourceNaming() != selectedNaming)
                    reasons.Add("resource-naming-changed");
                if (pin.Input is ProviderInput.Workload && (pin.Placement is null || selectedPlacement != InternalPlacementInput.Decode(pin.Placement).Id))
                    reasons.Add("placement-changed");
            }
            PreparedProviderConfiguration? SelectionProvider(ManifestLocalId resource, ApplicationExportSource? export)
            {
                if (export is not null) return selectionProviders.GetValueOrDefault((Guid.Parse(export.Delivery.Provider.ToString()), export.Delivery.Revision.Value));
                var pin = item.Inputs.Providers.Resource(resource);
                return aliasIndex.TryGetValue(pin.Alias.Value, out var selected) ?
                    selectionProviders.GetValueOrDefault((selected.Alias.ProviderInstanceId, selected.Alias.RevisionNumber)) : null;
            }
            var captured = ConfigurationPlanningSnapshot.PrepareCore(frozen.Revision, frozen.Manifest, currentScopes, exactProfiles,
                rendering, producers: producerNodes, frozenSecrets: secrets, parameters: parameter.Snapshot, exports: impact.Exports, provider: SelectionProvider);
            if (captured.Snapshot is not { } configuration)
            {
                result.Add(Describe(ReconfigureImpactAction.Blocked, ["configuration-invalid"], []));
                continue;
            }
            configuration = configuration.WithConnections(impact.Connections);
            var selectedExportUnavailable = configuration.SelectedExportDelivery().Any(scope => !HasUse(scope, connections));
            if (selectedExportUnavailable) reasons.Add("export-authority-unavailable");
            var selectedLocalUnavailable = configuration.RenderPins.Where(pin => pin.SharedDeliveryFacts is not null &&
                pin.SharedApplicationDeliverySlots.Length != 0).Any(pin =>
            {
                var request = configuration.Layouts.Single(layout => layout.Component == pin.Component).BindingRequests[pin.Request];
                if (request.Binding.Target is not NormalizedLocalResourceTarget) return false;
                var prior = item.Inputs.Providers.Resource(pin.ResourceLocalId);
                if (!aliasIndex.TryGetValue(prior.Alias.Value, out var selected) || SelectionProvider(pin.ResourceLocalId, null) is not { } exact) return true;
                return pin.SharedApplicationDeliverySlots.Any(slot =>
                {
                    var bindings = exact.SecretReferences.Where(reference => reference.Slot == slot && reference.SharedUse == SharedCredentialUse.ApplicationDelivery).Take(2).ToArray();
                    return bindings is not [var binding] || !HasUse(new(metadata.RecordId, ProviderInstanceId.Parse(selected.Alias.ProviderInstanceId.ToString()),
                        ProviderConfigurationRevisionNumber.Create(selected.Alias.RevisionNumber), slot, SharedCredentialUse.ApplicationDelivery, binding.Reference), connections);
                });
            });
            if (selectedLocalUnavailable) reasons.Add("shared-authority-unavailable");
            ExternalOperationOutput? OriginalOutput(ConfigurationRenderPin pin, ApplicationExportSource? export)
            {
                var producer = item;
                if (export is not null && !byApplication.TryGetValue(export.Owner, out producer)) return null;
                var confirmed = FindConfirmed(db, producer, pin.ResourceLocalId, pin.OutputContract, originIndex, connections);
                return confirmed is not null && confirmed.Accepted.Node.Id == pin.Producer && confirmed.Accepted.Node.Action == pin.ProducerAction &&
                    (export is null || confirmed.Attempt == export.Attempt && confirmed.Association.Id == export.Association && export.Matches(confirmed.Output))
                    ? confirmed.Output : null;
            }
            var components = new List<ReconfigureComponentImpact>();
            var oldCatalog = new ConfigurationProfileCatalog(frozen.Profiles);
            var newCatalog = new ConfigurationProfileCatalog(exactProfiles);
            foreach (var before in frozen.Layouts)
            {
                var after = configuration.Layouts.Single(layout => layout.Component == before.Component);
                var documents = before.Documents.Select(document => document.Definition.Id).Union(after.Documents.Select(document => document.Definition.Id))
                    .Where(document => !frozen.SameDocuments(configuration, before.Component, [document], rendering, OriginalOutput)).Select(document => document.Value)
                    .Order(StringComparer.Ordinal).ToArray();
                var applied = ProfileInspection.Selections(before, oldCatalog);
                var current = ProfileInspection.Selections(after, newCatalog);
                var affectedWorkloads = new List<string>();
                var workloadEvidenceMissing = false;
                foreach (var workload in frozen.Manifest.Spec.Components[before.Component].Workloads.Keys)
                {
                    var member = item.Graph.WorkloadUpdate?.Document.Members.SingleOrDefault(value => value.Component == before.Component.Value && value.Workload == workload.Value);
                    var generation = member is { RetainsDeployment: true } ? member.OriginGeneration ?? item.Graph.WorkloadUpdate!.Document.BaselineGeneration : item.Row.Generation;
                    if (!originIndex.TryGetValue((item.Owner.Id, generation), out var origin)) { workloadEvidenceMissing = true; continue; }
                    var subject = "Workload/" + before.Component.Value + "/" + workload.Value;
                    if (!completionTargets.TryGetValue((item.Owner.Id, generation), out var targets))
                    {
                        targets = InitialRetirementCompletion.CompletionTargets(origin.Inputs, origin.Graph);
                        completionTargets.Add((item.Owner.Id, generation), targets);
                    }
                    var expected = targets.SingleOrDefault(target => target.Subject == subject);
                    var saved = recipientIndex[item.Owner.Id].Where(row => row.Component == before.Component.Value && row.Workload == workload.Value && row.Generation == generation)
                        .Select(row => row.Document).ToHashSet(StringComparer.Ordinal);
                    if (expected is null || !saved.SetEquals(expected.Documents)) { workloadEvidenceMissing = true; continue; }
                    if (expected.Documents.Any(documents.Contains)) affectedWorkloads.Add(workload.Value);
                }
                var action = documents.Length != 0 ? workloadEvidenceMissing ? ReconfigureImpactAction.Unknown :
                        affectedWorkloads.Count != 0 ? ReconfigureImpactAction.Restart : ReconfigureImpactAction.Refresh
                    : applied.Where(choice => choice.Winning).SequenceEqual(current.Where(choice => choice.Winning)) ? ReconfigureImpactAction.Current : ReconfigureImpactAction.Refresh;
                components.Add(new(before.Component, action, documents, [.. affectedWorkloads.Order(StringComparer.Ordinal)], documents.Length != 0 ? workloadEvidenceMissing ? ["effective-documents", "workload-recipient-verification-required"] : ["effective-documents"] :
                    action == ReconfigureImpactAction.Refresh ? ["selection-pin"] : [], applied, current));
            }
            var applicationAction = impact.Blocked || selectedExportUnavailable || selectedLocalUnavailable || reasons.Any(reason => reason is "resource-naming-changed" or "placement-changed") ? ReconfigureImpactAction.Blocked : impact.Unknown || components.Any(component => component.Action == ReconfigureImpactAction.Unknown) ? ReconfigureImpactAction.Unknown :
                components.Any(component => component.Action == ReconfigureImpactAction.Restart) ? ReconfigureImpactAction.Restart :
                impact.PinsChanged || !frozen.Equals(configuration) ? ReconfigureImpactAction.Refresh : ReconfigureImpactAction.Current;
            var expectation = selectedProviders.Count == item.Inputs.Providers.Entries.Count
                ? ReconfigureSelectionToken.Compute(metadata.RecordId, deployment, item.Owner.AppliedGeneration!.Value, configuration, selectedProviders, state?.Token) : null;
            result.Add(Describe(applicationAction, reasons, components, expectation));
        }
        return result;
    }

    private static Task<DeploymentGenerationRow[]> ReadExactGenerationsAsync(ManifestCatalogDbContext db, Guid[] deployments, long[] generations, CancellationToken token) =>
        db.DeploymentGenerations.FromSqlInterpolated($"""
            SELECT source.* FROM unnest({deployments}, {generations}) AS accepted(deployment_id, generation)
            JOIN application_deployment_generations AS source ON source.deployment_id = accepted.deployment_id AND source.generation = accepted.generation
            """).AsNoTracking().ToArrayAsync(token);
}
