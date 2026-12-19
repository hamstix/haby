using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

/// <summary>Catalog-only evidence checks. Original sources are direct, bounded and never rewritten.</summary>
internal static class ResourceContinuity
{
    internal static async Task LockAsync(ManifestCatalogDbContext db, Guid deployment, CancellationToken token)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM resource_management WHERE deployment_id = {deployment} FOR SHARE", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT r.provider_instance_id FROM provider_resource_reservations r JOIN application_deployments d ON d.environment_record_id = r.environment_record_id AND d.application_record_id = r.application_record_id WHERE d.id = {deployment} FOR SHARE OF r", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT deployment_id FROM application_deployment_generations WHERE deployment_id = {deployment} FOR SHARE", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT deployment_id FROM durable_create_operations WHERE deployment_id = {deployment} FOR SHARE", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT deployment_id FROM durable_create_operation_attempts WHERE deployment_id = {deployment} FOR SHARE", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT deployment_id FROM operation_outputs WHERE deployment_id = {deployment} FOR SHARE", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT s.secret_id FROM generated_credential_slots s JOIN application_deployments d ON d.environment_record_id = s.environment_record_id AND d.application_record_id = s.application_record_id WHERE d.id = {deployment} FOR SHARE OF s", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT s.id FROM secrets s JOIN application_deployments d ON d.environment_record_id = s.environment_record_id AND d.application_record_id = s.application_record_id WHERE d.id = {deployment} FOR SHARE OF s", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT v.id FROM secret_versions v JOIN generated_credential_slots s ON s.version_id = v.id JOIN application_deployments d ON d.environment_record_id = s.environment_record_id AND d.application_record_id = s.application_record_id WHERE d.id = {deployment} FOR SHARE OF v", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT p.secret_version_id FROM secret_payloads p JOIN generated_credential_slots s ON s.version_id = p.secret_version_id JOIN application_deployments d ON d.environment_record_id = s.environment_record_id AND d.application_record_id = s.application_record_id WHERE d.id = {deployment} FOR SHARE OF p", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT r.id FROM resource_import_receipts r WHERE r.deployment_id = {deployment} FOR SHARE", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT s.id FROM protected_application_credentials s JOIN application_deployments d ON d.environment_record_id = s.environment_record_id AND d.application_record_id = s.application_record_id WHERE d.id = {deployment} FOR SHARE OF s", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT v.id FROM secret_versions v JOIN protected_application_credentials s ON s.version_id = v.id JOIN application_deployments d ON d.environment_record_id = s.environment_record_id AND d.application_record_id = s.application_record_id WHERE d.id = {deployment} FOR SHARE OF v", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT p.secret_version_id FROM secret_payloads p JOIN protected_application_credentials s ON s.version_id = p.secret_version_id JOIN application_deployments d ON d.environment_record_id = s.environment_record_id AND d.application_record_id = s.application_record_id WHERE d.id = {deployment} FOR SHARE OF p", token);
    }
    internal static DurablePlanningInputs Inputs(DeploymentGenerationRow row) => row.Inputs();

    internal static bool SameProviderScope(ExactProviderResolution original, ExactProviderResolution target) =>
        original.Input == target.Input && original.Environment == target.Environment && original.Alias == target.Alias &&
        original.Instance == target.Instance && original.Implementation == target.Implementation;

    internal static bool HasAcquisitionAuthority(ResourceManagementRow management, DurablePlanningInputs inputs) =>
        management.Environment == Guid.Parse(inputs.Environment.ToString()) &&
        management.Application == Guid.Parse(inputs.Revision.ApplicationRecordId.ToString()) &&
        inputs.Providers.Declaration.Spec.Resources.Keys.Any(x => x.Value == management.Resource) &&
        management.Origin == ResourceAcquisitionIntent.Origin(inputs.Acquisitions.Resource(ManifestLocalId.Create(management.Resource)).Mode) &&
        management.Authority == ResourceAcquisitionIntent.Authority(inputs.Acquisitions.Resource(ManifestLocalId.Create(management.Resource)).Mode);


    internal static async Task<bool> ValidateOutputsAsync(ManifestCatalogDbContext db, Guid deployment,
        DurableOperationGraph reuse, IEnumerable<IExternalOperationOutputContract> registrations,
        IEnumerable<IProviderConfigurationCodec> codecs, DurableActionAdmission admission, DurablePlanningInputs target, CancellationToken token,
        bool validateMaterial = false, long? creationGeneration = null, DeploymentGenerationRow? partialSource = null,
        List<FrozenResourceConnection>? capturedConnections = null,
        IReadOnlyDictionary<ManifestLocalId, ReferencedCredentialReplacementProof>? replacements = null)
    {
        var contracts = registrations.ToArray();
        var connections = new List<FrozenResourceConnection>();
        replacements ??= target.Configuration!.Connections.Where(item => item.Replacement is not null)
            .ToDictionary(item => item.Resource, item => item.Replacement!);
        IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? targetProviders = null;
        // Adapter validation consumes this transaction's snapshot, never rents another
        // connection while completion holds the aggregate/continuity locks.
        var environment = Guid.Parse(target.Environment.ToString());
        var application = Guid.Parse(target.Revision.ApplicationRecordId.ToString());
        var reservationRows = await db.ProviderResourceReservations.AsNoTracking().Where(x =>
            x.EnvironmentRecordId == environment && x.ApplicationRecordId == application).ToArrayAsync(token);
        var reservations = reservationRows.Select(x => new ProviderResourceReservation(ProviderInstanceId.Parse(x.ProviderInstanceId.ToString()),
            target.Environment, target.Revision.ApplicationRecordId, ManifestLocalId.Create(x.ResourceLocalId), x.Namespace, x.Value)).ToArray();
        foreach (var generation in reuse.ReusedResources.Concat(reuse.RetainedResources).Select(x => x.SourceGeneration).Concat(creationGeneration is { } g ? [g] : []).Distinct())
        {
            var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == deployment && x.Generation == generation, token);
            var inputs = Inputs(source);
            var contexts = await ResourceProviderDispatch.CaptureAsync(db, inputs, codecs, token);
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            var resourceInputs = source.InternalEffects ? InternalResourceStage.Project(inputs) : inputs;
            var resourceGraph = source.InternalEffects ? InternalResourceStage.Project(graph) : graph;
            if (!admission.Supports(resourceGraph) || !await ResourceProviderDispatch.ValidateCreationAsync(db, resourceInputs, resourceGraph, codecs, admission, token)) return false;
            var confirmedSubset = new HashSet<ManifestLocalId>();
            foreach (var requirement in reuse.ReusedResources.Where(x => x.SourceGeneration == generation))
            {
                var management = await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(x => x.Id == requirement.ManagementId, token);
                if (management is null) return false;
                if (partialSource?.Generation == generation ||
                    graph.Baseline is not null && graph.ObservationGroups.Count == 2 &&
                    await AcceptedReplacementReuseAsync(db, source, management, token) is { } accepted && accepted == requirement)
                    confirmedSubset.Add(requirement.Resource);
                if (management.Authority == ResourceLifecycleAuthority.ConsumptionOnly)
                {
                    var a = inputs.Configuration!.Manifest.Spec.Resources[requirement.Resource];
                    if (!target.Configuration!.Manifest.Spec.Resources.TryGetValue(requirement.Resource, out var b) ||
                        a.Type != b.Type || a.ProviderRef != b.ProviderRef || a.DeletionPolicy != b.DeletionPolicy || !a.Properties.Equals(b.Properties)) return false;
                }
                var context = contexts[requirement.Resource];
                if (!admission.CanReuseResource(resourceInputs.Configuration!.Manifest.Spec, target.Configuration!.Manifest.Spec, requirement.Resource, context.Provider, target, context.Configuration, resourceInputs)) return false;
            }
            foreach (var requirement in reuse.RetainedResources.Where(x => x.SourceGeneration == generation))
                if (!admission.CanRetainResource(resourceInputs.Configuration!.Manifest.Spec, target.Configuration!.Manifest.Spec, requirement.Resource,
                    contexts[requirement.Resource].Provider, target, contexts[requirement.Resource].Configuration, resourceInputs)) return false;
            var observed = graph.Nodes;
            if (confirmedSubset.Count > 0)
            {
                var operations = graph.ObservationGroups.Where(x => x.Mode == ResourceAcquisitionMode.Reference &&
                    x.Operations.Any(operation => graph.Nodes.Any(node => node.Id == operation && confirmedSubset.Contains(node.ResourceId))))
                    .SelectMany(x => x.Operations).ToHashSet();
                observed = graph.Nodes.Where(x => operations.Contains(x.Id)).ToArray();
                if (observed.Count == 0 || !confirmedSubset.SetEquals(observed.Select(x => x.ResourceId))) return false;
            }
            var all = await db.OperationOutputs.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == generation).ToArrayAsync(token);
            var references = all.Where(x => confirmedSubset.Count == 0 || observed.Any(node => node.Id.Value == x.OperationId))
                .Select(x => new ConfirmedOperationOutput(OperationId.Create(x.OperationId), new(x.Contract, x.Key, x.Payload))).ToArray();
            foreach (var node in observed)
            {
                var accepted = db.ProjectOperation(resourceInputs, resourceGraph, node);
                if (node.Action.Admission.Mode != ResourceAcquisitionMode.Provision)
                {
                    var receipt = await ResourceObservationReceiptIntegrity.ReadAsync(db, new(ApplicationDeploymentId.Parse(deployment.ToString()),
                        DeploymentGeneration.Create(generation), node.Id), token);
                    var validator = contracts.SingleOrDefault(x => x.Producer == node.Action);
                    if (receipt is null || validator is not IResourceObservationOutputContract observation || !observation.ValidateObservationEvidence(
                        accepted, receipt.Evidence)) return false;
                    if (validateMaterial)
                        foreach (var request in inputs.Acquisitions.Resources.Where(x => x.Credential is not null &&
                            (confirmedSubset.Count == 0 || confirmedSubset.Contains(x.Resource))))
                            if (!await PostgreSqlApplicationCredentialReader.ConfirmImportedAsync(db, new(inputs.Environment,
                                inputs.Revision.ApplicationRecordId, request.Resource), request.Credential!.Reference, token)) return false;
                }
                var outputs = await db.OperationOutputs.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == generation && x.OperationId == node.Id.Value).ToArrayAsync(token);
                var validators = contracts.Where(x => x.Producer == node.Action).ToArray();
                if (validators.Length > 1 || (validators.Length == 1 && (outputs.Length != 1 || node.RequiredOutput != validators[0].Identity))) return false;
                foreach (var output in outputs)
                {
                    if (GeneratedCredentialContracts.IsProducer(node))
                    {
                        var input = GeneratedCredentialInputCodec.Decode(node.Input);
                        var credential = GeneratedCredentialOutputCodec.Decode(output.Contract, output.Payload);
                        if (outputs.Length != 1 || input is null || credential is null || output.Key != GeneratedCredentialContracts.Password) return false;
                        var slot = await PostgreSqlGeneratedCredentialSlots.ReadAsync(db, new(input.Owner, input.SlotId), input.GenerationProfile, token, validateMaterial);
                        if (slot?.Outcome != GeneratedCredentialOutcome.Existing || slot.Reference != credential.Reference) return false;
                        continue;
                    }
                    var value = new ExternalOperationOutput(output.Contract, output.Key, output.Payload);
                    if (validators.Length != 1 || !validators[0].Validate(node, value) ||
                        !validators[0].ValidateReuse(new(ApplicationDeploymentId.Parse(deployment.ToString()), DeploymentGeneration.Create(generation), node.Id),
                            accepted, value, accepted.RelevantOutputs(references), contexts[node.ResourceId].Configuration,
                            accepted.RelevantReservations(reservations))) return false;
                    if (reuse.ReusedResources.Any(item => item.Resource == node.ResourceId && item.SourceGeneration == generation))
                    {
                        var pin = target.Providers.Resource(node.ResourceId);
                        if (!SameProviderScope(accepted.Provider, pin)) return false;
                        var replacement = replacements.GetValueOrDefault(node.ResourceId);
                        if (accepted.Provider.Configuration != pin.Configuration || replacement is not null)
                        {
                            targetProviders ??= await ResourceProviderDispatch.CaptureAsync(db, target, codecs, token);
                            var proposed = validators[0].ProjectConnection(accepted, value, pin, targetProviders[node.ResourceId].Configuration,
                                replacement?.Candidate.Reference);
                            if (proposed is null || proposed.Contract != value.Contract || proposed.Key != value.Key) return false;
                            foreach (var export in target.Providers.Declaration.Spec.Exports.Values.Where(item =>
                                item.ResourceRef == node.ResourceId && item.Contract.Value == value.Contract))
                            {
                                if (validators[0].ExportApplicationDelivery(accepted, value, export.AccessProfile) is null) continue;
                                var scope = validators[0].ExportRefreshedApplicationDelivery(accepted, value, proposed, pin, export.AccessProfile);
                                if (replacement is not null || scope is null || scope.Provider != pin.Instance || scope.Revision != pin.Configuration ||
                                    !await PostgreSqlConfigurationApplicationAuthorization.HasUsesAsync(db, scope, token)) return false;
                            }
                            if (proposed != value || node.Action.Admission.Mode is ResourceAcquisitionMode.Provision or ResourceAcquisitionMode.Adopt)
                                connections.Add(new(node.ResourceId, ApplicationExportSource.Fingerprint(value), proposed) { Replacement = replacement });
                        }
                    }
                }
            }
        }
        var ordered = connections.OrderBy(item => item.Resource.Value, StringComparer.Ordinal).ToArray();
        if (ordered.Select(item => item.Resource).Distinct().Count() != ordered.Length ||
            !replacements.Keys.ToHashSet().SetEquals(ordered.Where(item => item.Replacement is not null).Select(item => item.Resource))) return false;
        if (capturedConnections is null) return ordered.SequenceEqual(target.Configuration!.Connections);
        capturedConnections.AddRange(ordered);
        return true;
    }
    internal static async Task<string?> EvidenceAsync(ManifestCatalogDbContext db, ResourceManagementRow management,
        CancellationToken token, bool requireApplied = true, bool referenceHistory = false)
    {
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.DeploymentId == management.Deployment && x.Generation == management.SourceGeneration, token);
        if (source is null || source.EnvironmentRecordId != management.Environment || source.ApplicationRecordId != management.Application)
            return null;
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        var inputs = Inputs(source);
        var mode = inputs.Acquisitions.Resource(ManifestLocalId.Create(management.Resource)).Mode;
        if (management.Origin != ResourceAcquisitionIntent.Origin(mode) ||
            management.Authority != ResourceAcquisitionIntent.Authority(mode)) return null;
        // The creation generation may contain reused peers. Its aggregate must have
        // completed; inspect this Resource's original nodes directly, never recurse.
        if (requireApplied && !await db.ApplicationDeployments.AsNoTracking().AnyAsync(x => x.Id == management.Deployment &&
            x.AppliedGeneration >= management.SourceGeneration, token))
            return await ReplacementEvidenceAsync();
        if (requireApplied)
        {
            // Validate the immutable source without requiring obsolete peer Reference heads.
            // Every current caller still resolves its own exact active management row.
            if (!referenceHistory && inputs.Acquisitions.Resources.Any(x => x.Mode == ResourceAcquisitionMode.Reference))
                referenceHistory = await db.ApplicationDeployments.AsNoTracking().AnyAsync(row => row.Id == management.Deployment &&
                    row.AppliedGeneration > management.SourceGeneration, token);
            if (source.InternalEffects)
            {
                if (await db.GenerationStageCheckpoints.AsNoTracking().AnyAsync(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation &&
                    x.Stage == InitialRetirementCompletion.Stage, token)) _ = await InitialRetirementCompletion.RequireProofAsync(db, source, token);
                else
                {
                    if (!InternalResourceStage.IsInitialWithResources(inputs, graph)) return null;
                    _ = await InternalGenerationAuthority.RequireStageReadAsync(db, source, token);
                }
                if (await DurableAggregateCompletion.ReadAsync(db, source, token, internalResourceStage: true, completedRead: true, referenceHistory: referenceHistory) is null) return null;
            }
            else if (!await DurableAggregateCompletion.HasProofAsync(db, management.Deployment, management.SourceGeneration, token, referenceHistory))
                return await ReplacementEvidenceAsync();
        }
        return await ReadEvidenceAsync(db, source, management, graph, mode, token);

        async Task<string?> ReplacementEvidenceAsync()
        {
            if (await AcceptedReplacementReuseAsync(db, source, management, token) is not { } retained) return null;
            var evidence = await ConfirmedAcquisitionGroupEvidenceAsync(db, source, management, token);
            return evidence == retained.EvidenceFingerprint ? evidence : null;
        }
    }

    internal static async Task<ResourceReuse?> AcceptedReplacementReuseAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, ResourceManagementRow management, CancellationToken token)
    {
        if (source is not { InternalEffects: false } || management.Origin != ResourceOrigin.Referenced) return null;
        var successor = await (from link in db.Set<UnusedWorkloadSupersessionRow>().AsNoTracking()
                               join generation in db.DeploymentGenerations.AsNoTracking()
                                   on new { link.DeploymentId, Generation = link.SuccessorGeneration } equals new { generation.DeploymentId, generation.Generation }
                               join plan in db.DurablePlans.AsNoTracking() on generation.PlanId equals plan.Id
                               join commit in db.DeploymentPlanCommits.AsNoTracking() on plan.Id equals commit.PlanId
                               where link.DeploymentId == source.DeploymentId && link.Generation == source.Generation &&
                                   !generation.InternalEffects &&
                                   generation.EnvironmentRecordId == source.EnvironmentRecordId && generation.ApplicationRecordId == source.ApplicationRecordId &&
                                   plan.DirectReplacementFingerprint == source.Fingerprint && plan.DirectExpectedGeneration == source.Generation &&
                                   plan.Fingerprint == generation.Fingerprint && plan.GraphJson == generation.GraphJson &&
                                   commit.DeploymentId == generation.DeploymentId && commit.Generation == generation.Generation &&
                                   commit.ActorId == generation.ActorId && commit.CommittedAt == generation.AcceptedAt
                               select generation).SingleOrDefaultAsync(token);
        if (successor is null) return null;
        var graph = DurableOperationGraphCodec.Decode(successor.GraphJson);
        var priorBaseline = DurableOperationGraphCodec.Decode(source.GraphJson).Baseline;
        if (graph.Baseline is not { } baseline || baseline.ConfirmedImportGeneration != source.Generation ||
            priorBaseline != (baseline with { ConfirmedImportGeneration = null }) || baseline.Generation >= source.Generation ||
            Guid.Parse(baseline.Deployment.ToString()) != source.DeploymentId ||
            DurableOperationGraphCodec.Fingerprint(successor.Inputs(), graph) != successor.Fingerprint) return null;
        return graph.ReusedResources.SingleOrDefault(x => x.ManagementId == management.Id &&
            x.SourceGeneration == source.Generation && x.Resource.Value == management.Resource);
    }

    internal static async Task<string?> ConfirmedAcquisitionGroupEvidenceAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, ResourceManagementRow management, CancellationToken token)
    {
        if (management.Origin != ResourceOrigin.Referenced || management.Authority != ResourceLifecycleAuthority.ConsumptionOnly ||
            source.InternalEffects || source.DeploymentId != management.Deployment ||
            source.EnvironmentRecordId != management.Environment || source.ApplicationRecordId != management.Application ||
            source.Generation != management.SourceGeneration) return null;
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        var resource = ManifestLocalId.Create(management.Resource);
        var node = graph.Nodes.FirstOrDefault(x => x.ResourceId == resource);
        if (node is null || node.Action.Admission.Mode != ResourceAcquisitionMode.Reference) return null;
        var key = new DurableOperationKey(ApplicationDeploymentId.Parse(source.DeploymentId.ToString()), DeploymentGeneration.Create(source.Generation), node.Id);
        if (!await ResourceObservationReceiptIntegrity.HasActiveAssociationAsync(db, key, token, resource, source)) return null;
        var group = graph.ObservationGroups.Single(x => x.Operations.Contains(node.Id));
        return await ReadEvidenceAsync(db, source, management, graph, ResourceAcquisitionMode.Reference, token, group);
    }

    private static async Task<string?> ReadEvidenceAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ResourceManagementRow management, DurableOperationGraph graph, ResourceAcquisitionMode mode, CancellationToken token,
        ResourceObservationGroup? group = null)
    {
        var imported = mode != ResourceAcquisitionMode.Provision;
        if (graph.ReusedResources.Any(r => r.Resource.Value == management.Resource)) return null;
        var ids = group is null ? graph.Nodes.Select(x => x.Id.Value).ToArray() : group.Operations.Select(x => x.Value).ToArray();
        var operations = db.DurableOperations.Where(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation);
        if (source.InternalEffects || group is not null) operations = operations.Where(x => ids.Contains(x.OperationId));
        if (await operations.CountAsync(token) != ids.Length || await operations.AnyAsync(x =>
                !ids.Contains(x.OperationId) || x.State != nameof(DurableOperationState.Succeeded), token)) return null;
        var nodes = graph.Nodes.Where(x => x.ResourceId.Value == management.Resource).ToArray();
        if (nodes.Length == 0 || nodes.Any(n => n.Action.Admission.Mode !=
            mode ||
            imported && (!n.RequiresExternalOutput || GeneratedCredentialContracts.IsProducer(n)))) return null;
        var fields = new List<string> { source.Fingerprint, management.Id.ToString(), management.Resource, management.Origin.ToString(), management.Authority.ToString() };
        foreach (var node in nodes)
        {
            var operation = await db.DurableOperations.AsNoTracking().SingleOrDefaultAsync(x =>
                x.DeploymentId == source.DeploymentId && x.Generation == source.Generation && x.OperationId == node.Id.Value, token);
            if (operation?.State != nameof(DurableOperationState.Succeeded) || operation.CurrentAttemptId is not { } attempt) return null;
            var local = GeneratedCredentialContracts.IsProducer(node);
            if (!await db.DurableOperationAttempts.AsNoTracking().AnyAsync(x => x.AttemptId == attempt &&
                x.DeploymentId == source.DeploymentId && x.Generation == source.Generation && x.OperationId == node.Id.Value &&
                x.AttemptNumber == operation.AttemptNumber && x.Outcome == nameof(DurableAttemptOutcome.Succeeded) &&
                x.FinishedAt != null && (local ? x.DispatchedAt == null : x.DispatchedAt != null), token)) return null;
            fields.Add(node.Id.Value); fields.Add(attempt.ToString());
            var outputs = await db.OperationOutputs.AsNoTracking().Where(x => x.DeploymentId == source.DeploymentId &&
                x.Generation == source.Generation && x.OperationId == node.Id.Value).OrderBy(x => x.Contract).ThenBy(x => x.Key).ToArrayAsync(token);
            if (node.RequiresExternalOutput && (node.RequiredOutput is null || outputs.Length != 1 ||
                outputs[0].Contract != node.RequiredOutput.Contract || outputs[0].Key != node.RequiredOutput.Key)) return null;
            foreach (var output in outputs) { fields.Add(output.Contract); fields.Add(output.Key); fields.Add(output.Payload); }
            // Every declared consumer selector must have its exact original producer output.
            foreach (var selector in graph.Nodes.SelectMany(x => x.OutputReferences).Where(x => x.ProducerOperationId == node.Id))
                if (!outputs.Any(x => x.Contract == selector.OutputContract && x.Key == selector.OutputKey)) return null;
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields.ToArray(), ManifestCatalogJsonContext.Default.StringArray))));
    }

    // An incomplete initial producer has Resource authority, never a fabricated Applied baseline.
    // The caller already validates the complete current corrective capture; this separately
    // binds its Resource entry to the direct original confirmed producer checkpoint.
    internal static async Task<string?> CorrectiveEvidenceAsync(ManifestCatalogDbContext db, ResourceManagementRow management,
        ResourcesReadyCheckpoint current, CancellationToken token, bool referenceHistory = false)
    {
        var applied = await db.ApplicationDeployments.AsNoTracking().Where(x => x.Id == management.Deployment).Select(x => x.AppliedGeneration).SingleAsync(token);
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == management.Deployment && x.Generation == management.SourceGeneration, token);
        if (source is not null && applied >= management.SourceGeneration && (!source.InternalEffects || await db.GenerationStageCheckpoints.AsNoTracking().AnyAsync(x =>
            x.DeploymentId == management.Deployment && x.Generation == management.SourceGeneration && x.Stage == InitialRetirementCompletion.Stage, token)))
            return await EvidenceAsync(db, management, token, referenceHistory: referenceHistory);
        if (source is null || !source.InternalEffects || !InternalResourceStage.IsInitialCreate(source.Inputs(), DurableOperationGraphCodec.Decode(source.GraphJson)) ||
            current.DeploymentId != management.Deployment || current.Generation < source.Generation) return null;
        var proof = await DurableAggregateCompletion.ReadAsync(db, source, token, internalResourceStage: true, completedRead: true, referenceHistory: referenceHistory);
        var original = proof?.Resources.SingleOrDefault(x => x.ManagementId == management.Id && x.Resource == management.Resource);
        var retained = current.Resources.SingleOrDefault(x => x.ManagementId == management.Id && x.Resource == management.Resource);
        if (original is null || retained is null || original.SourceGeneration != retained.SourceGeneration || original.SourceFingerprint != retained.SourceFingerprint ||
            original.Operations.Count != retained.Operations.Count || original.Operations.Zip(retained.Operations).Any(pair =>
                pair.First.OperationId != pair.Second.OperationId || pair.First.AttemptId != pair.Second.AttemptId || pair.First.AttemptNumber != pair.Second.AttemptNumber ||
                pair.First.RecoveryDecisionId != pair.Second.RecoveryDecisionId || !pair.First.Outputs.SequenceEqual(pair.Second.Outputs))) return null;
        return await EvidenceAsync(db, management, token, requireApplied: false, referenceHistory: referenceHistory);
    }

    internal static async Task<bool> ValidateAsync(ManifestCatalogDbContext db, Guid deployment,
        DurableOperationGraph graph, CancellationToken token, bool referenceHistory = false,
        IReadOnlyList<ResourceAcquisitionRequest>? inheritedImports = null)
    {
        if (graph.Baseline is not { } baseline || Guid.Parse(baseline.Deployment.ToString()) != deployment) return false;
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == deployment, token);
        if (owner is null) return false;
        var previous = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.DeploymentId == deployment && x.Generation == baseline.Generation, token);
        if (previous?.Fingerprint != baseline.Fingerprint) return false;
        var accepted = previous.InternalEffects ? InternalResourceStage.Project(Inputs(previous)) : Inputs(previous);
        // An imported baseline is already Applied Resource-only history. The
        // successor inherits its exact acquisitions and bindings without new imports.
        if (inheritedImports is not null && (previous.InternalEffects ||
            accepted.Configuration!.Manifest.Spec.Components.Values.Any(x => x.Workloads.Count > 0) ||
            !accepted.Acquisitions.Resources.SequenceEqual(inheritedImports)))
            return false;

        var previousGraph = DurableOperationGraphCodec.Decode(previous.GraphJson);
        var inventory = accepted.Configuration!.Manifest.Spec.Resources.Keys.Concat(previousGraph.RetainedResources.Select(x => x.Resource)).ToHashSet();
        var requirements = graph.ReusedResources.Concat(graph.RetainedResources).ToArray();
        if (graph.WorkloadUpdate?.Document is { ReferenceRetirements: { } retired } update)
        {
            var completed = owner.AppliedGeneration >= update.TargetGeneration;
            foreach (var item in retired)
            {
                if (!inventory.Remove(ManifestLocalId.Create(item.Resource)) || requirements.Any(x => x.Resource.Value == item.Resource)) return false;
                var history = await db.ResourceManagement.AsNoTracking().SingleOrDefaultAsync(row =>
                    row.Id == item.Association && row.Deployment == deployment && row.Environment == owner.EnvironmentRecordId &&
                    row.Application == owner.ApplicationRecordId && row.Resource == item.Resource &&
                    row.SourceGeneration == item.SourceGeneration && row.Origin == ResourceOrigin.Referenced &&
                    row.Authority == ResourceLifecycleAuthority.ConsumptionOnly, token);
                if (history is null ||
                    await db.ResourceManagementHeads.AnyAsync(row => row.Management == item.Association, token) == completed ||
                    await EvidenceAsync(db, history, token, referenceHistory: completed) != item.EvidenceFingerprint) return false;
            }
        }
        foreach (var reuse in requirements)
        {
            var managed = referenceHistory
                ? await db.ResourceManagement.AsNoTracking().SingleOrDefaultAsync(x => x.Id == reuse.ManagementId && x.Origin == ResourceOrigin.Referenced, token) ??
                    await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(x => x.Id == reuse.ManagementId, token)
                : await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(x => x.Id == reuse.ManagementId, token);
            if (managed is null || managed.Deployment != deployment || managed.Environment != owner.EnvironmentRecordId ||
                managed.Application != owner.ApplicationRecordId || managed.Resource != reuse.Resource.Value || managed.SourceGeneration != reuse.SourceGeneration ||
                (graph.Correction is { } correction
                    ? await CorrectiveEvidenceAsync(db, managed, ResourcesReadyCheckpointCodec.Decode(correction.Document.ResourceProof), token, referenceHistory)
                    : await EvidenceAsync(db, managed, token, referenceHistory: referenceHistory)) != reuse.EvidenceFingerprint) return false;
            if (graph.ReusedResources.Contains(reuse) && reuse.Reintroduced != previousGraph.RetainedResources.Any(x => x.Resource == reuse.Resource)) return false;
            var original = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == deployment && x.Generation == reuse.SourceGeneration, token);
            if (!inventory.Contains(reuse.Resource))
            {
                if (!graph.ReusedResources.Contains(reuse) || reuse.SourceGeneration != baseline.ConfirmedImportGeneration ||
                    await AcceptedReplacementReuseAsync(db, original, managed, token) != reuse) return false;
                inventory.Add(reuse.Resource);
            }
            var originalInputs = Inputs(original);
            var originalProvider = originalInputs.Providers.Resource(reuse.Resource);
            var previousProvider = accepted.Providers.Declaration.Spec.Resources.ContainsKey(reuse.Resource) ? accepted.Providers.Resource(reuse.Resource) : originalProvider;
            if (!SameProviderScope(originalProvider, previousProvider) || originalProvider.Configuration != previousProvider.Configuration &&
                (!(managed.Origin == ResourceOrigin.Referenced && managed.Authority == ResourceLifecycleAuthority.ConsumptionOnly ||
                   managed.Origin is ResourceOrigin.Provisioned or ResourceOrigin.Adopted && managed.Authority == ResourceLifecycleAuthority.Provisioned &&
                    accepted.Configuration!.ConnectionFor(reuse.Resource) is { Replacement: null }) ||
                    !previousGraph.ReusedResources.Any(prior => prior.Resource == reuse.Resource && prior.ManagementId == reuse.ManagementId &&
                        prior.SourceGeneration == reuse.SourceGeneration && prior.EvidenceFingerprint == reuse.EvidenceFingerprint) ||
                    DurableOperationGraphCodec.Fingerprint(Inputs(previous), previousGraph) != previous.Fingerprint)) return false;
        }
        if (!inventory.SetEquals(requirements.Select(x => x.Resource))) return false;
        // A corrective generation may have an explicitly empty original Resource stage.
        // Its exact original checkpoint is authenticated by the caller; continuity here
        // still requires the pinned predecessor and exact empty inventory above.
        return requirements.Length > 0 || inventory.Count == 0 &&
            (graph.Correction is not null && graph.Nodes.Count == 0 ||
             !previous.InternalEffects && DurableActionAdmission.IsResourceFreeStage(accepted, previousGraph));
    }

    // The caller owns the document's fresh repeatable-read draft transaction.
    internal static async Task<DurableOperationKey[]?> ResolveDocumentOutputsAsync(ManifestCatalogDbContext db,
        ConfigurationDocumentTarget target, IReadOnlyList<ConsumedConfigurationOutput> outputs, CancellationToken token)
    {
        var deployment = Guid.Parse(target.Deployment.ToString());
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.DeploymentId == deployment && x.Generation == target.Generation.Value, token);
        if (source is null) return null;
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        var inputs = Inputs(source);
        if (graph.Baseline is not null &&
            (outputs.Any(x => x.Export is null && !inputs.Configuration!.Manifest.Spec.Resources.ContainsKey(x.Pin.ResourceLocalId)) ||
             outputs.Any(x => x.Export is null) && !await ValidateAsync(db, deployment, graph, token))) return null;

        var resolved = new DurableOperationKey[outputs.Count];
        for (var index = 0; index < outputs.Count; index++)
        {
            if (outputs[index].Export is { } export)
            {
                resolved[index] = export.Producer;
                continue;
            }
            var pin = outputs[index].Pin;
            var generation = target.Generation;
            if (graph.Baseline is not null)
            {
                var reuse = graph.ReusedResources.SingleOrDefault(x => x.Resource == pin.ResourceLocalId);
                if (reuse is not null) generation = DeploymentGeneration.Create(reuse.SourceGeneration);
                else if (!graph.Nodes.Any(n => n.ResourceId == pin.ResourceLocalId && n.Id == pin.Producer)) return null;
            }
            resolved[index] = new(target.Deployment, generation, pin.Producer);
        }
        return resolved;
    }

    internal static async Task<DurableOperationKey?> ResolveAsync(ManifestCatalogDbContext db, DurableOperationKey requested,
        ManifestLocalId resource, CancellationToken token)
    {
        var deployment = Guid.Parse(requested.DeploymentId.ToString());
        var target = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.DeploymentId == deployment && x.Generation == requested.Generation.Value, token);
        if (target is null) return null;
        var graph = DurableOperationGraphCodec.Decode(target.GraphJson);
        var inputs = Inputs(target);
        if (graph.Baseline is null) return requested;
        if (!inputs.Configuration!.Manifest.Spec.Resources.ContainsKey(resource)) return null;
        var reuse = graph.ReusedResources.SingleOrDefault(x => x.Resource == resource);
        if (!await ValidateAsync(db, deployment, graph, token)) return null;
        return reuse is not null ? requested with { Generation = DeploymentGeneration.Create(reuse.SourceGeneration) }
            : graph.Nodes.Any(n => n.ResourceId == resource && n.Id == requested.OperationId) ? requested : null;
    }
}
