using System.Text.Json;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

using GroupProofs = System.Collections.Generic.Dictionary<(System.Guid Deployment, long Generation, string Group), Haby.Persistence.PostgreSql.ResourceObservationReceiptIntegrity.VerifiedDirectGroup>;

namespace Haby.Persistence.PostgreSql;

/// <summary>Catalog-only evidence checks. Original sources are direct, bounded and never rewritten.</summary>
internal static class ResourceContinuity
{
    internal static async Task LockAsync(ManifestCatalogDbContext db, Guid deployment, CancellationToken token)
    {
        // The owning transition already holds the deployment lock. No acquired Resource
        // association means there are no Resource facts or credentials to lock.
        if (!await db.ResourceManagement.AsNoTracking().AnyAsync(row => row.Deployment == deployment, token)) return;
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT r.provider_instance_id FROM provider_resource_reservations r JOIN application_deployments d ON d.environment_record_id = r.environment_record_id AND d.application_record_id = r.application_record_id WHERE d.id = {deployment} FOR SHARE OF r", token);
        // Admitted associations, accepted generations, and terminal operation facts
        // are independently immutable. Only the current transition can have open progress.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT o.deployment_id FROM durable_create_operations o JOIN application_deployments d ON d.id = o.deployment_id WHERE d.id = {deployment} AND o.generation = d.desired_generation FOR SHARE OF o", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT a.deployment_id FROM durable_create_operation_attempts a JOIN application_deployments d ON d.id = a.deployment_id WHERE d.id = {deployment} AND a.generation = d.desired_generation FOR SHARE OF a", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT o.deployment_id FROM operation_outputs o JOIN application_deployments d ON d.id = o.deployment_id WHERE d.id = {deployment} AND o.generation = d.desired_generation FOR SHARE OF o", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT s.secret_id FROM generated_credential_slots s JOIN application_deployments d ON d.environment_record_id = s.environment_record_id AND d.application_record_id = s.application_record_id WHERE d.id = {deployment} FOR SHARE OF s", token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT s.id FROM secrets s JOIN application_deployments d ON d.environment_record_id = s.environment_record_id AND d.application_record_id = s.application_record_id WHERE d.id = {deployment} FOR SHARE OF s", token);
        // Exact version, payload and accepted receipt facts are immutable in the
        // catalog. Their current scope and material are still verified after locking
        // the mutable pointer, stage and owning transition.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT s.id FROM protected_application_credentials s JOIN application_deployments d ON d.environment_record_id = s.environment_record_id AND d.application_record_id = s.application_record_id WHERE d.id = {deployment} FOR SHARE OF s", token);
    }
    // Before publishing a terminal checkpoint, establish that every new association's
    // immutable bounded admission is exactly the projection of the accepted graph.
    internal static async Task<bool> ValidateCurrentAdmissionsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurablePlanningInputs inputs, DurableOperationGraph graph, CancellationToken token)
    {
        var resources = graph.Nodes.Select(node => node.ResourceId).Distinct().ToArray();
        if (resources.Length == 0) return true;
        var rows = await db.ResourceManagement.AsNoTracking().Where(row => row.Deployment == source.DeploymentId &&
            row.SourceGeneration == source.Generation).Take(resources.Length + 1).ToArrayAsync(token);
        if (rows.Length != resources.Length || !rows.Select(row => row.Resource).ToHashSet(StringComparer.Ordinal)
                .SetEquals(resources.Select(resource => resource.Value))) return false;
        var associations = rows.ToDictionary(row => ManifestLocalId.Create(row.Resource), row => row.Id);
        return rows.All(row => HasAcquisitionAuthority(row, inputs) &&
            row.AdmissionJson == ResourceAdmissionFactCodec.Capture(row.Id, source.DeploymentId, source.Generation,
                source.PlanId, source.Fingerprint, inputs, graph, db.ResourceProjection, ManifestLocalId.Create(row.Resource), associations));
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
        IReadOnlyDictionary<ManifestLocalId, ReferencedCredentialReplacementProof>? replacements = null, GroupProofs? groupProofs = null,
        DirectOutputFacts? prior = null, List<ResourceReadyResult>? validatedResults = null)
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
        if (creationGeneration is null && partialSource is null && reuse.Baseline?.ConfirmedImportGeneration is null &&
            !reuse.HasIncompleteSupersession && (reuse.RetainedResources.Count == 0 && reuse.ReusedResources.Count > 0 || IsOrdinaryResourceUpdate(reuse)))
            return await ValidateOrdinaryResourceOutputsAsync(db, deployment, reuse, contracts, codecs, admission,
                target, reservations, validateMaterial, token, capturedConnections: capturedConnections, groupProofs: groupProofs, replacements: replacements, prior: prior,
                results: validatedResults);
        if (validatedResults is not null) return false;
        var pendingTarget = reuse.WorkloadUpdate?.Document.ReplacedDesiredGeneration;
        var pendingApplied = reuse.WorkloadUpdate?.Document.Applied?.Generation;
        if (creationGeneration is null && partialSource is null && reuse.HasIncompleteSupersession &&
            await db.ApplicationDeployments.AsNoTracking().AnyAsync(row => row.Id == deployment &&
                row.DesiredGeneration == pendingTarget + 1 && row.AppliedGeneration == pendingApplied, token))
            return await ValidateOrdinaryResourceOutputsAsync(db, deployment, reuse, contracts, codecs, admission,
                target, reservations, validateMaterial, token, capturedConnections: capturedConnections, groupProofs: groupProofs, replacements: replacements);
        if (prior is not null) return false;
        // A first Workload may add its own producers. Resolve existing Resources
        // through the current Resource-only seal, and validate fresh outputs below.
        var generations = reuse.ReusedResources.Concat(reuse.RetainedResources).Select(x => x.SourceGeneration)
            .Concat(creationGeneration is { } g ? [g] : []).Distinct();
        if (creationGeneration is { } fresh && reuse.Retirement?.Document.ResourceOnly is { } baseline)
        {
            if (fresh != baseline.Generation + 1 || reuse.Baseline?.Generation != baseline.Generation ||
                reuse.Nodes.Count == 0 || reuse.WorkloadUpdate is not null || partialSource is not null ||
                reuse.ReusedResources.Any(item => item.SourceGeneration >= fresh) ||
                !await ValidateOrdinaryResourceOutputsAsync(db, deployment, reuse, contracts, codecs, admission, target,
                    reservations, validateMaterial, token, capturedConnections: connections, groupProofs: groupProofs,
                    replacements: replacements)) return false;
            generations = [fresh];
        }
        foreach (var generation in generations)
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
                var outputs = all.Where(x => x.OperationId == node.Id.Value).ToArray();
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
                            if (!await CaptureProjectedConnectionAsync(db, accepted, value, validators[0], target, pin,
                                targetProviders[node.ResourceId].Configuration, replacement, connections, token)) return false;
                        }
                    }
                }
            }
        }
        return CompleteConnections(connections, target, replacements.Keys, capturedConnections);
    }

    private static async Task<bool> CaptureProjectedConnectionAsync(ManifestCatalogDbContext db, AcceptedOperation accepted,
        ExternalOperationOutput value, IExternalOperationOutputContract validator, DurablePlanningInputs target,
        ExactProviderResolution pin, PreparedProviderConfiguration configuration, ReferencedCredentialReplacementProof? replacement,
        List<FrozenResourceConnection> connections, CancellationToken token)
    {
        var proposed = validator.ProjectConnection(accepted, value, pin, configuration, replacement?.Candidate.Reference);
        if (proposed is null || proposed.Contract != value.Contract || proposed.Key != value.Key) return false;
        var node = accepted.Node;
        foreach (var export in target.Providers.Declaration.Spec.Exports.Values.Where(item =>
            item.ResourceRef == node.ResourceId && item.Contract.Value == value.Contract))
        {
            if (validator.ExportApplicationDelivery(accepted, value, export.AccessProfile) is null) continue;
            var scope = validator.ExportRefreshedApplicationDelivery(accepted, value, proposed, pin, export.AccessProfile);
            if (replacement is not null || scope is null || scope.Provider != pin.Instance || scope.Revision != pin.Configuration ||
                !await PostgreSqlConfigurationApplicationAuthorization.HasUsesAsync(db, scope, token)) return false;
        }
        if (proposed != value || node.Action.Admission.Mode is ResourceAcquisitionMode.Provision or ResourceAcquisitionMode.Adopt)
            connections.Add(new(node.ResourceId, ApplicationExportSource.Fingerprint(value), proposed) { Replacement = replacement });
        return true;
    }

    private static bool CompleteConnections(List<FrozenResourceConnection> connections, DurablePlanningInputs target,
        IEnumerable<ManifestLocalId> replacements, List<FrozenResourceConnection>? capturedConnections)
    {
        var ordered = connections.OrderBy(item => item.Resource.Value, StringComparer.Ordinal).ToArray();
        if (ordered.Select(item => item.Resource).Distinct().Count() != ordered.Length ||
            !replacements.ToHashSet().SetEquals(ordered.Where(item => item.Replacement is not null).Select(item => item.Resource))) return false;
        if (capturedConnections is null) return ordered.SequenceEqual(target.Configuration!.Connections);
        capturedConnections.AddRange(ordered);
        return true;
    }

    internal sealed record DirectOutputMember(DirectResourceAdmission Admission, DirectResourceTerminal Terminal,
        DurableResourceProviderContext Provider);

    // Used only by the nested read-only reuse decision. This proof never enters
    // the permit or authorizes a later transaction.
    internal sealed record DirectOutputFacts(ManifestCatalogDbContext Catalog, IDbContextTransaction Transaction,
        Guid Deployment, string GraphJson, string SourceFingerprint, EnvironmentRecordId Environment, ManifestRevisionRef Revision,
        IReadOnlyList<DirectOutputMember> Members)
    {
        internal bool Matches(ManifestCatalogDbContext db, Guid deployment, DurableOperationGraph graph, DurablePlanningInputs target) =>
            ReferenceEquals(Catalog, db) && ReferenceEquals(Transaction, db.Database.CurrentTransaction) &&
            Transaction.GetDbTransaction().IsolationLevel == System.Data.IsolationLevel.RepeatableRead &&
            Deployment == deployment && GraphJson == DurableOperationGraphCodec.Encode(graph) &&
            Environment == target.Environment && Revision == target.Revision;
    }
    internal static async Task<bool> ValidateOrdinaryResourceOutputsAsync(ManifestCatalogDbContext db, Guid deployment,
        DurableOperationGraph graph, IExternalOperationOutputContract[] contracts, IEnumerable<IProviderConfigurationCodec> codecs,
        DurableActionAdmission admission, DurablePlanningInputs target, ProviderResourceReservation[] reservations,
        bool validateMaterial, CancellationToken token, List<DurableAggregateCompletion.PreparedCredential>? credentials = null,
        List<ResourceReadyResult>? results = null, List<FrozenResourceConnection>? capturedConnections = null, GroupProofs? groupProofs = null,
        IReadOnlyDictionary<ManifestLocalId, ReferencedCredentialReplacementProof>? replacements = null,
        Action<DirectOutputFacts>? captureFacts = null, DirectOutputFacts? prior = null,
        InternalDurableActions.OriginPurpose? origin = null)
    {
        var connections = new List<FrozenResourceConnection>();
        replacements ??= target.Configuration!.Connections.Where(item => item.Replacement is not null)
            .ToDictionary(item => item.Resource, item => item.Replacement!);
        IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? targetProviders = null;
        var requirements = graph.ReusedResources.Concat(graph.RetainedResources).ToArray();
        ResourcesReadyCheckpoint? proof = null;
        long baselineGeneration = 0;
        ResourceManagementRow[] rows = [];
        if (prior is null)
        {
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == deployment, token);
            if (owner is null) return false;
            if (graph.HasIncompleteSupersession && owner.DesiredGeneration == OrdinaryTarget(graph) &&
                (owner.AppliedGeneration is null || owner.AppliedGeneration < owner.DesiredGeneration))
            {
                var current = await DirectResourceAdmission.ReadPendingCorrectionAsync(db, owner, graph, token);
                if (current is null) return false;
                proof = current.Proof;
                baselineGeneration = current.Source.Generation;
            }
            else
            {
                var current = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
                if (current is null) return false;
                proof = current.Proof;
                baselineGeneration = current.Source.Generation;
            }
            var ids = requirements.Select(item => item.ManagementId).ToArray();
            rows = await db.CurrentResourceManagement.AsNoTracking().Where(row => ids.Contains(row.Id)).ToArrayAsync(token);
            if (rows.Length != ids.Length || rows.Any(row => row.Deployment != deployment ||
                row.Environment != owner.EnvironmentRecordId || row.Application != owner.ApplicationRecordId)) return false;
        }
        else if (replacements.Count != 0 || !prior.Matches(db, deployment, graph, target) ||
            prior.Members.Count != requirements.Length) return false;
        IReadOnlyDictionary<Guid, DirectResourceAdmission>? admissions = null;
        DirectResourceAdmission.VerifiedTerminalSelection? selectedTerminals = null;
        if (prior is null)
        {
            admissions = await DirectResourceAdmission.ReadBatchAsync(db, rows, token);
            var expected = proof!.Resources.Where(result => admissions.ContainsKey(result.ManagementId)).ToDictionary(result => result.ManagementId);
            if (expected.Count != admissions.Count || admissions.Any(pair => !pair.Value.MatchesExpected(expected[pair.Key]))) return false;
            var terminalRows = await DirectResourceAdmission.ReadTerminalRowsAsync(db, admissions, expected, token,
                expected.Values.Sum(result => result.Operations.Sum(operation => operation.Outputs.Count)));
            selectedTerminals = DirectResourceAdmission.VerifiedTerminalSelection.Verify(db, admissions, expected, terminalRows);
            if (selectedTerminals is null) return false;
        }
        var groups = groupProofs ?? new GroupProofs();
        var evidence = new List<DirectOutputMember>();
        foreach (var reuse in requirements)
        {
            var retained = graph.RetainedResources.Contains(reuse);
            var verified = prior?.Members.SingleOrDefault(item => item.Admission.Management.Id == reuse.ManagementId);
            if (prior is not null && verified is null) return false;
            var managed = verified?.Admission.Management ?? rows.Single(row => row.Id == reuse.ManagementId);
            if (managed.Resource != reuse.Resource.Value || managed.SourceGeneration != reuse.SourceGeneration ||
                (retained ? managed.Authority != ResourceLifecycleAuthority.Provisioned || target.Providers.Declaration.Spec.Resources.ContainsKey(reuse.Resource) :
                    managed.Origin != ResourceAcquisitionIntent.Origin(target.Acquisitions.Resource(reuse.Resource).Mode) ||
                    managed.Authority != ResourceAcquisitionIntent.Authority(target.Acquisitions.Resource(reuse.Resource).Mode))) return false;
            var admitted = verified?.Admission ?? admissions![managed.Id];
            var proposed = retained ? admitted.Inputs.Owned.Provider : target.Providers.Resource(reuse.Resource);
            if (!SameProviderScope(admitted.Inputs.Owned.Provider, proposed)) return false;
            if (verified is null)
            {
                var expected = proof!.Resources.SingleOrDefault(item => item.ManagementId == managed.Id && item.Resource == managed.Resource);
                var group = admitted.Inputs.Owned.Acquisition.Mode == ResourceAcquisitionMode.Provision ? null :
                    await ResourceObservationReceiptIntegrity.ReadGroupInDecisionAsync(db, admitted, groups, token, sharedSnapshot: groupProofs is not null, selected: selectedTerminals);
                if (admitted.Inputs.Owned.Acquisition.Mode != ResourceAcquisitionMode.Provision && group is null) return false;
                if (expected is null ||
                    (baselineGeneration == OrdinaryTarget(graph) ? expected.Retained != retained || expected.Reintroduced != reuse.Reintroduced :
                        !retained && expected.Retained != reuse.Reintroduced) ||
                    await selectedTerminals!.ReadAsync(db, admitted, expected, token, group) is not { } terminal ||
                    terminal.EvidenceFingerprint != reuse.EvidenceFingerprint ||
                    await admitted.ReadProviderAsync(db, codecs, token) is not { } provider) return false;
                verified = new(admitted, terminal, provider);
            }
            if (verified.Terminal.EvidenceFingerprint != reuse.EvidenceFingerprint ||
                !admission.ValidateScopedCreation(admitted.Inputs, verified.Provider.Provider, verified.Provider.Configuration, admitted.OwnNodes, admitted.ScopedNodes) ||
                !(retained ? admission.CanRetainResource(admitted.Inputs, target.Providers.Declaration.Spec, verified.Provider.Provider, verified.Provider.Configuration) :
                    admission.CanReuseResource(admitted.Inputs, target, verified.Provider.Provider, verified.Provider.Configuration))) return false;
            if (managed.Authority == ResourceLifecycleAuthority.ConsumptionOnly)
            {
                var original = admitted.Inputs.Owned.Declaration;
                if (!target.Providers.Declaration.Spec.Resources.TryGetValue(reuse.Resource, out var selected) ||
                    original.Type != selected.Type || original.ProviderRef != selected.ProviderRef || original.DeletionPolicy != selected.DeletionPolicy ||
                    !original.Properties.Equals(selected.Properties)) return false;
            }
            evidence.Add(verified);
            results?.Add(new(managed.Resource, managed.Id, managed.SourceGeneration, admitted.Fact.Fingerprint, retained,
                reuse.Reintroduced, verified.Terminal.Result.Operations));
        }
        var verifiedGroups = new HashSet<Guid>();
        foreach (var item in evidence)
        {
            var admitted = item.Admission;
            var receipt = item.Terminal.Observation;
            if (receipt is not null && verifiedGroups.Add(receipt.Id))
            {
                if (admitted.Inputs.Owned.Acquisition.Mode == ResourceAcquisitionMode.Reference &&
                    (item.Terminal.Group is null || !await item.Terminal.Group.HasActiveAssociationsAsync(db, token))) return false;
                if (validateMaterial)
                    foreach (var request in admitted.Inputs.Members.Values.Select(member => member.Acquisition).Where(request => request.Credential is not null))
                        if (!await PostgreSqlApplicationCredentialReader.ConfirmImportedAsync(db,
                            new(admitted.Inputs.Environment, admitted.Inputs.Revision.ApplicationRecordId, request.Resource),
                            request.Credential!.Reference, token, item.Terminal.Group)) return false;
            }
            var references = evidence.Where(candidate => candidate.Admission.Fact.Generation == admitted.Fact.Generation)
                .SelectMany(candidate => candidate.Terminal.Outputs).Select(output =>
                    new ConfirmedOperationOutput(OperationId.Create(output.OperationId), new(output.Contract, output.Key, output.Payload))).ToArray();
            foreach (var node in admitted.OwnNodes)
            {
                var outputs = item.Terminal.Outputs.Where(output => output.OperationId == node.Id.Value).ToArray();
                var validators = contracts.Where(contract => contract.Producer == node.Action).ToArray();
                if (validators.Length > 1 || validators.Length == 1 && (outputs.Length != 1 || node.RequiredOutput != validators[0].Identity)) return false;
                foreach (var output in outputs)
                {
                    if (GeneratedCredentialContracts.IsProducer(node))
                    {
                        var input = GeneratedCredentialInputCodec.Decode(node.Input);
                        var credential = GeneratedCredentialOutputCodec.Decode(output.Contract, output.Payload);
                        if (outputs.Length != 1 || input is null || credential is null || output.Key != GeneratedCredentialContracts.Password) return false;
                        var slot = !validateMaterial && origin == InternalDurableActions.OriginPurpose.AuthenticationIdentity
                            ? await PostgreSqlGeneratedCredentialSlots.ReadAuthenticationOriginMetadataAsync(db, new(input.Owner, input.SlotId), input.GenerationProfile, token)
                            : await PostgreSqlGeneratedCredentialSlots.ReadAsync(db, new(input.Owner, input.SlotId), input.GenerationProfile, token, validateMaterial);
                        if (slot?.Outcome != GeneratedCredentialOutcome.Existing || slot.Reference != credential.Reference) return false;
                        credentials?.Add(new(admitted.Fact.Generation, node.Id.Value, ResourcesReadyCheckpointCodec.Hash(output.Payload), input, credential));
                        continue;
                    }
                    var accepted = admitted.Operation(node);
                    var value = new ExternalOperationOutput(output.Contract, output.Key, output.Payload);
                    if (validators is not [var validator] || !validator.Validate(node, value) ||
                        node.Action.Admission.Mode != ResourceAcquisitionMode.Provision &&
                            (receipt is null || validator is not IResourceObservationOutputContract observation || !observation.ValidateObservationEvidence(accepted, receipt.Evidence)) ||
                        !validator.ValidateReuse(new(ApplicationDeploymentId.Parse(deployment.ToString()), DeploymentGeneration.Create(admitted.Fact.Generation), node.Id),
                            accepted, value, accepted.RelevantOutputs(references), item.Provider.Configuration,
                            accepted.RelevantReservations(reservations))) return false;
                    if (graph.RetainedResources.Any(requirement => requirement.ManagementId == admitted.Management.Id)) continue;
                    var proposed = target.Providers.Resource(node.ResourceId);
                    var replacement = replacements.GetValueOrDefault(node.ResourceId);
                    if (replacement is not null && (accepted.Node.Action.Admission.Mode != ResourceAcquisitionMode.Reference ||
                        receipt?.Id != replacement.Receipt || admitted.Management.Id != replacement.Association ||
                        admitted.Inputs.Owned.Acquisition.Credential is null || validateMaterial &&
                            !await PostgreSqlApplicationCredentialReader.ConfirmImportedAsync(db,
                                new(admitted.Inputs.Environment, admitted.Inputs.Revision.ApplicationRecordId, node.ResourceId),
                                replacement.Candidate.Reference, token))) return false;
                    if (accepted.Provider.Configuration != proposed.Configuration || replacement is not null)
                    {
                        targetProviders ??= await ResourceProviderDispatch.CaptureAsync(db, target, codecs, token);
                        if (!await CaptureProjectedConnectionAsync(db, accepted, value, validator, target, proposed,
                            targetProviders[node.ResourceId].Configuration, replacement, connections, token)) return false;
                    }
                }
            }
        }
        if (!CompleteConnections(connections, target, replacements.Keys, capturedConnections)) return false;
        if (captureFacts is not null)
        {
            if (prior is not null || validateMaterial || replacements.Count != 0 || db.Database.CurrentTransaction is not { } transaction ||
                transaction.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.RepeatableRead) return false;
            captureFacts(new(db, transaction, deployment, DurableOperationGraphCodec.Encode(graph), DurableOperationGraphCodec.Fingerprint(target, graph),
                target.Environment, target.Revision, evidence.AsReadOnly()));
        }
        return true;
    }

    internal static async Task<string?> EvidenceAsync(ManifestCatalogDbContext db, ResourceManagementRow management,
        CancellationToken token, bool requireApplied = true, bool referenceHistory = false)
    {
        if (requireApplied)
        {
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == management.Deployment, token);
            if (owner is null || owner.EnvironmentRecordId != management.Environment || owner.ApplicationRecordId != management.Application) return null;
            var active = await db.CurrentResourceManagement.AsNoTracking().AnyAsync(row => row.Id == management.Id, token);
            if (active && owner.AppliedGeneration is { } applied && applied >= management.SourceGeneration)
            {
                var state = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
                var expected = state?.Proof.Resources.SingleOrDefault(item => item.ManagementId == management.Id && item.Resource == management.Resource);
                if (expected is null) return null;
                var admitted = await DirectResourceAdmission.ReadAsync(db, management, token);
                var terminal = await admitted.ReadTerminalAsync(db, expected, token);
                var currentGraph = state!.Graph;
                if (currentGraph.HasIncompleteSupersession && !currentGraph.ReusedResources.Any(reuse => reuse.ManagementId == management.Id && reuse.EvidenceFingerprint == terminal?.EvidenceFingerprint)) return null;
                return terminal?.EvidenceFingerprint;
            }
            if (!active && !referenceHistory || management.Origin == ResourceOrigin.Provisioned) return null;
        }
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
        var fields = EvidenceIdentity(source.Fingerprint, management);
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
        return EvidenceFingerprint(fields);
    }

    // These canonical bytes are shared by the independent direct, pending and
    // retired evidence readers. Each still verifies its own exact terminal facts.
    internal static List<string> EvidenceIdentity(string sourceFingerprint, ResourceManagementRow management) =>
        [sourceFingerprint, management.Id.ToString(), management.Resource, management.Origin.ToString(), management.Authority.ToString()];

    internal static string EvidenceFingerprint(List<string> fields) =>
        ResourcesReadyCheckpointCodec.Hash(JsonSerializer.Serialize(fields.ToArray(), ManifestCatalogJsonContext.Default.StringArray));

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

    internal static bool MatchesReturnedAcquisition(DirectResourceAdmission admitted, DurablePlanningInputs inputs,
        DurableOperationGraph graph, ResourceReuse reuse)
    {
        var original = admitted.Inputs.Owned;
        if (admitted.Management.Id != reuse.ManagementId || admitted.Management.Resource != reuse.Resource.Value ||
            admitted.Management.SourceGeneration != reuse.SourceGeneration ||
            admitted.Management.Authority != ResourceLifecycleAuthority.Provisioned ||
            original.Acquisition != inputs.Acquisitions.Resource(reuse.Resource) ||
            original.Provider != inputs.Providers.Resource(reuse.Resource)) return false;
        if (original.Acquisition.Mode == ResourceAcquisitionMode.Provision) return true;
        return admitted.Management.Origin == ResourceOrigin.Adopted &&
            original.Acquisition is { Mode: ResourceAcquisitionMode.Adopt, GroupId: not null } &&
            admitted.Inputs.Members.All(pair => graph.ReusedResources.Any(item => item.Reintroduced && item.Resource == pair.Key) &&
                pair.Value.Acquisition == inputs.Acquisitions.Resource(pair.Key) &&
                pair.Value.Provider == inputs.Providers.Resource(pair.Key));
    }

    internal static bool IsOrdinaryResourceUpdate(DurableOperationGraph graph) =>
        (graph.WorkloadUpdate?.Document is { ReplacedDesiredGeneration: null, ReferenceRetirements: null, ReferenceReintroductions: null } ||
         graph.Retirement?.Document is { Shape: "ResourceBaseline", ResourceOnly: not null } ||
         graph.WorkloadUpdate is null && graph.Retirement is null && graph.Baseline is { ConfirmedImportGeneration: null }) &&
        graph.Nodes.Count == 0 && graph.ReusedResources.Count + graph.RetainedResources.Count > 0;

    internal static bool IsCompletedReferenceRetirement(DurableOperationGraph graph) =>
        graph.WorkloadUpdate?.Document is { ReplacedDesiredGeneration: null, ReferenceRetirements.Length: > 0, ReferenceReintroductions: null } &&
        graph.Baseline is { ConfirmedImportGeneration: null } && graph.Nodes.Count == 0 && graph.RetainedResources.Count == 0 &&
        graph.ReusedResources.All(item => !item.Reintroduced);

    private static long? OrdinaryTarget(DurableOperationGraph graph) => graph.WorkloadUpdate?.Document.TargetGeneration ??
        (graph.Baseline is { ConfirmedImportGeneration: null } baseline ? baseline.Generation + 1 : null);

    private static async Task<bool> ValidateCompletedResourceUpdateAsync(ManifestCatalogDbContext db, ApplicationDeploymentRow owner,
        DurableOperationGraph graph, CancellationToken token, GroupProofs? groupProofs = null)
    {
        var current = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
        if (current is null || current.Source.Generation != OrdinaryTarget(graph) ||
            current.Source.GraphJson != DurableOperationGraphCodec.Encode(graph)) return false;
        return await ValidateCurrentResourceMembershipAsync(db, owner, graph, current.Source, current.Proof, current.Completion?.Id, token, groupProofs);
    }

    internal static async Task<bool> ValidateReleasedProvisionAsync(ManifestCatalogDbContext db,
        ApplicationDeploymentRow owner, DurableOperationGraph graph, CancellationToken token)
    {
        var target = OrdinaryTarget(graph);
        if (graph.Nodes.Count == 0 || target is null || owner.AppliedGeneration != target ||
            graph.WorkloadUpdate?.Document.Release is null && graph.Retirement?.Document.ResourceOnly is null) return false;
        var current = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
        if (current?.Completion is null || !current.Source.InternalEffects || current.Source.Generation != target ||
            current.Source.GraphJson != DurableOperationGraphCodec.Encode(graph) ||
            !InternalResourceStage.ProvisionedRelease(current.Inputs, graph) ||
            !await ValidateCurrentAdmissionsAsync(db, current.Source, current.Inputs, graph, token)) return false;
        return await ValidateCurrentResourceMembershipAsync(db, owner, graph, current.Source, current.Proof, current.Completion.Id,
            token, null, provisioned: true);
    }

    // A reintroduced Reference has a new observation, not a reuse of its retired association.
    // Only the accepted, completed release can supply this current identity proof.
    internal static async Task<bool> ValidateReleasedReferenceReintroductionAsync(ManifestCatalogDbContext db,
        ApplicationDeploymentRow owner, DurableOperationGraph graph, CancellationToken token)
    {
        if (graph.WorkloadUpdate?.Document is not
            {
                Release: not null, ReferenceReintroductions.Length: > 0, ReferenceRetirements: null,
                SupersededIncomplete: null, ReplacedDesiredGeneration: null
            } update || owner.AppliedGeneration != update.TargetGeneration) return false;
        var current = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
        if (current?.Completion is null || current.Source.Generation != update.TargetGeneration ||
            current.Source.GraphJson != DurableOperationGraphCodec.Encode(graph) ||
            !InternalResourceStage.HasReferenceReintroductions(current.Inputs, graph) ||
            !await ValidateCurrentAdmissionsAsync(db, current.Source, current.Inputs, graph, token)) return false;

        var priorIds = update.ReferenceReintroductions.Select(item => item.Association).ToArray();
        var retired = await db.ResourceManagement.AsNoTracking().Where(row => priorIds.Contains(row.Id)).ToArrayAsync(token);
        if (retired.Length != priorIds.Length) return false;
        foreach (var item in update.ReferenceReintroductions)
        {
            var old = retired.Single(row => row.Id == item.Association);
            if (old.Deployment != owner.Id || old.Environment != owner.EnvironmentRecordId ||
                old.Application != owner.ApplicationRecordId || old.RetirementGeneration > graph.Baseline!.Generation ||
                await ReferenceRetirementAuthority.CompletedRetirementAsync(db, old, current.Source.Generation, token) != item)
                return false;
        }
        return await ValidateCurrentResourceMembershipAsync(db, owner, graph, current.Source, current.Proof, current.Completion.Id,
            token, null, update.ReferenceReintroductions);
    }

    // A return after the last Reference was detached has no reused Resource to
    // witness continuity. Bind every fresh head to its own completed retirement.
    private static async Task<bool> ValidateReferenceReturnAsync(ManifestCatalogDbContext db, ApplicationDeploymentRow owner,
        DurableOperationGraph graph, CancellationToken token)
    {
        if (graph.Baseline is not { ConfirmedImportGeneration: null } baseline ||
            graph.WorkloadUpdate?.Document is not
            {
                Release: not null, ReferenceReintroductions.Length: > 0,
                ReferenceRetirements: null, ReplacedDesiredGeneration: null, SupersededIncomplete: null
            } update ||
            update.BaselineGeneration != baseline.Generation || update.TargetGeneration != baseline.Generation + 1 ||
            update.Deployment != owner.Id || update.Fingerprint != baseline.Fingerprint) return false;
        if (owner.AppliedGeneration == update.TargetGeneration)
            return await ValidateReleasedReferenceReintroductionAsync(db, owner, graph, token);
        if (owner.DesiredGeneration != update.TargetGeneration || owner.AppliedGeneration != baseline.Generation) return false;
        var current = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
        if (current?.Completion is null || current.Source.Generation != baseline.Generation ||
            current.Source.PlanId != update.Plan || current.Source.Fingerprint != baseline.Fingerprint ||
            current.Completion.Id != update.Completion || current.Proof.Resources.Count != 0) return false;
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(row =>
            row.DeploymentId == owner.Id && row.Generation == owner.DesiredGeneration && row.InternalEffects &&
            row.EnvironmentRecordId == owner.EnvironmentRecordId && row.ApplicationRecordId == owner.ApplicationRecordId, token);
        if (source is null || source.GraphJson != DurableOperationGraphCodec.Encode(graph)) return false;
        var inputs = source.Inputs();
        if (!InternalResourceStage.HasReferenceReintroductions(inputs, graph) ||
            !await DirectResourceAdmission.IsAcceptedAsync(db, source, inputs, graph, token) ||
            !await ValidateCurrentAdmissionsAsync(db, source, inputs, graph, token)) return false;
        var returning = update.ReferenceReintroductions;
        var heads = await db.CurrentResourceManagement.AsNoTracking().Where(row => row.Environment == owner.EnvironmentRecordId &&
            row.Application == owner.ApplicationRecordId).Take(returning.Length + 1).ToArrayAsync(token);
        if (heads.Length != returning.Length || heads.Any(row => row.Deployment != owner.Id || row.SourceGeneration != source.Generation ||
            row.Origin != ResourceOrigin.Referenced || row.Authority != ResourceLifecycleAuthority.ConsumptionOnly)) return false;
        var ids = returning.Select(item => item.Association).ToArray();
        var retired = await db.ResourceManagement.AsNoTracking().Where(row => ids.Contains(row.Id)).ToArrayAsync(token);
        if (retired.Length != ids.Length) return false;
        foreach (var item in returning)
        {
            var old = retired.Single(row => row.Id == item.Association);
            if (old.Deployment != owner.Id || old.Environment != owner.EnvironmentRecordId || old.Application != owner.ApplicationRecordId ||
                !heads.Any(row => row.Resource == item.Resource && row.Id != old.Id) ||
                await ReferenceRetirementAuthority.CompletedRetirementAsync(db, old, baseline.Generation, token) != item ||
                !await ReferenceRetirementAuthority.MatchesOriginalAsync(db, old, inputs, token)) return false;
        }
        return true;
    }

    internal static async Task<bool> VerifyPendingCorrectionResourcesAsync(ManifestCatalogDbContext db, ApplicationDeploymentRow owner,
        DurableOperationGraph graph, PendingCorrectionResourceState current, CancellationToken token, GroupProofs? groupProofs = null) =>
        current.Source.DeploymentId == owner.Id && current.Source.Generation == owner.DesiredGeneration &&
        current.Source.GraphJson == DurableOperationGraphCodec.Encode(graph) &&
        await ValidateCurrentResourceMembershipAsync(db, owner, graph, current.Source, current.Proof, null, token, groupProofs);

    private static async Task<bool> ValidateCurrentResourceMembershipAsync(ManifestCatalogDbContext db, ApplicationDeploymentRow owner,
        DurableOperationGraph graph, DeploymentGenerationRow source, ResourcesReadyCheckpoint proof, Guid? completion,
        CancellationToken token, GroupProofs? groupProofs, WorkloadReferenceRetirement[]? reintroduced = null, bool provisioned = false)
    {
        var requirements = graph.ReusedResources.Concat(graph.RetainedResources).ToArray();
        var fresh = provisioned ? graph.Nodes.Select(node => node.ResourceId.Value).ToHashSet(StringComparer.Ordinal)
            : (reintroduced ?? []).Select(item => item.Resource).ToHashSet(StringComparer.Ordinal);
        var added = proof.Resources.Where(result => fresh.Contains(result.Resource)).ToArray();
        if (proof.Resources.Count != requirements.Length + fresh.Count || added.Length != fresh.Count ||
            !fresh.SetEquals(added.Select(item => item.Resource))) return false;
        var ids = requirements.Select(item => item.ManagementId).Concat(added.Select(item => item.ManagementId)).ToArray();
        var rows = await db.CurrentResourceManagement.AsNoTracking().Where(row => ids.Contains(row.Id)).ToArrayAsync(token);
        if (rows.Length != ids.Length) return false;
        var inputs = source.Inputs();
        if (!inputs.Providers.Declaration.Spec.Resources.Keys.ToHashSet().SetEquals(
            graph.ReusedResources.Select(item => item.Resource).Concat(fresh.Select(ManifestLocalId.Create)))) return false;
        if (graph.WorkloadUpdate?.Document.ReferenceRetirements is { Length: > 0 } retirements)
        {
            if (completion is null) return false;
            var retiredIds = retirements.Select(item => item.Association).ToArray();
            var closedRows = await db.ResourceManagement.AsNoTracking().Where(row => retiredIds.Contains(row.Id)).ToArrayAsync(token);
            if (closedRows.Length != retiredIds.Length) return false;
            foreach (var retirement in retirements)
            {
                var old = closedRows.Single(row => row.Id == retirement.Association);
                if (old.Deployment != owner.Id || old.Environment != owner.EnvironmentRecordId || old.Application != owner.ApplicationRecordId ||
                    old.RetirementGeneration != source.Generation || old.RetirementCheckpoint != completion ||
                    await ReferenceRetirementAuthority.CompletedRetirementAsync(db, old, source.Generation, token) != retirement)
                    return false;
            }
        }
        var admissions = await DirectResourceAdmission.ReadBatchAsync(db, rows, token);
        var selectedResults = proof.Resources.Where(result => admissions.ContainsKey(result.ManagementId)).ToDictionary(result => result.ManagementId);
        if (selectedResults.Count != admissions.Count || admissions.Any(pair => !pair.Value.MatchesExpected(selectedResults[pair.Key]))) return false;
        var terminalRows = await DirectResourceAdmission.ReadTerminalRowsAsync(db, admissions, selectedResults, token,
            selectedResults.Values.Sum(result => result.Operations.Sum(operation => operation.Outputs.Count)));
        var selectedTerminals = DirectResourceAdmission.VerifiedTerminalSelection.Verify(db, admissions, selectedResults, terminalRows);
        if (selectedTerminals is null) return false;
        var groups = groupProofs ?? new GroupProofs();
        foreach (var result in added)
        {
            var admitted = admissions[result.ManagementId];
            var managed = admitted.Management;
            if (result.Retained || result.Reintroduced || result.SourceGeneration != source.Generation ||
                result.SourceFingerprint != source.Fingerprint || managed.Deployment != owner.Id ||
                managed.Environment != owner.EnvironmentRecordId || managed.Application != owner.ApplicationRecordId ||
                managed.Resource != result.Resource || managed.SourceGeneration != source.Generation) return false;
            if (provisioned)
            {
                if (managed.Origin != ResourceOrigin.Provisioned || managed.Authority != ResourceLifecycleAuthority.Provisioned ||
                    admitted.Inputs.Owned.Acquisition.Mode != ResourceAcquisitionMode.Provision ||
                    await selectedTerminals.ReadAsync(db, admitted, result, token, null) is null) return false;
                continue;
            }
            if (managed.Origin != ResourceOrigin.Referenced || managed.Authority != ResourceLifecycleAuthority.ConsumptionOnly ||
                managed.Id == reintroduced!.Single(item => item.Resource == result.Resource).Association) return false;
            var group = await ResourceObservationReceiptIntegrity.ReadGroupInDecisionAsync(db, admitted, groups, token,
                sharedSnapshot: false, selected: selectedTerminals);
            if (group is null || await selectedTerminals.ReadAsync(db, admitted, result, token, group) is null) return false;
        }
        foreach (var reuse in requirements)
        {
            var retained = graph.RetainedResources.Contains(reuse);
            var managed = rows.Single(row => row.Id == reuse.ManagementId);
            if (managed.Deployment != owner.Id || managed.Environment != owner.EnvironmentRecordId ||
                managed.Application != owner.ApplicationRecordId || managed.Resource != reuse.Resource.Value ||
                managed.SourceGeneration != reuse.SourceGeneration ||
                (retained ? managed.Authority != ResourceLifecycleAuthority.Provisioned || inputs.Providers.Declaration.Spec.Resources.ContainsKey(reuse.Resource) :
                    managed.Origin != ResourceAcquisitionIntent.Origin(inputs.Acquisitions.Resource(reuse.Resource).Mode) ||
                    managed.Authority != ResourceAcquisitionIntent.Authority(inputs.Acquisitions.Resource(reuse.Resource).Mode))) return false;
            var expected = proof.Resources.SingleOrDefault(item => item.ManagementId == managed.Id && item.Resource == managed.Resource);
            if (expected is null || expected.Retained != retained || expected.Reintroduced != reuse.Reintroduced) return false;
            var admitted = admissions[managed.Id];
            if (reuse.Reintroduced && source.InternalEffects && graph.WorkloadUpdate?.Document.Release is not null &&
                admitted.Inputs.Owned.Acquisition.Mode == ResourceAcquisitionMode.Adopt &&
                !MatchesReturnedAcquisition(admitted, inputs, graph, reuse)) return false;
            var group = admitted.Inputs.Owned.Acquisition.Mode == ResourceAcquisitionMode.Provision ? null :
                await ResourceObservationReceiptIntegrity.ReadGroupInDecisionAsync(db, admitted, groups, token, sharedSnapshot: groupProofs is not null, selected: selectedTerminals);
            if (admitted.Inputs.Owned.Acquisition.Mode != ResourceAcquisitionMode.Provision && group is null) return false;
            var prior = admitted.Inputs.Owned.Provider;
            var selected = retained ? prior : inputs.Providers.Resource(reuse.Resource);
            if (!SameProviderScope(prior, selected) || prior.Configuration != selected.Configuration &&
                managed.Origin != ResourceOrigin.Referenced && inputs.Configuration!.ConnectionFor(reuse.Resource) is not { Replacement: null } ||
                (await selectedTerminals.ReadAsync(db, admitted, expected, token, group))?.EvidenceFingerprint != reuse.EvidenceFingerprint) return false;
        }
        return true;
    }

    internal static async Task<bool> ValidateAsync(ManifestCatalogDbContext db, Guid deployment,
        DurableOperationGraph graph, CancellationToken token, bool referenceHistory = false,
        IReadOnlyList<ResourceAcquisitionRequest>? inheritedImports = null, GroupProofs? groupProofs = null)
    {
        if (graph.Baseline is not { } baseline || Guid.Parse(baseline.Deployment.ToString()) != deployment) return false;
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == deployment, token);
        if (owner is null) return false;
        if (graph.ReusedResources.Count == 0 && graph.WorkloadUpdate?.Document.ReferenceReintroductions is { Length: > 0 })
            return await ValidateReferenceReturnAsync(db, owner, graph, token);
        if (owner.AppliedGeneration == OrdinaryTarget(graph) && graph.Nodes.Count > 0 &&
            (graph.WorkloadUpdate?.Document is { Release: not null, ReferenceReintroductions: null } ||
                graph.Retirement?.Document.ResourceOnly is not null))
            return await ValidateReleasedProvisionAsync(db, owner, graph, token);
        if ((IsOrdinaryResourceUpdate(graph) || IsCompletedReferenceRetirement(graph) || graph.HasIncompleteSupersession) && owner.AppliedGeneration == OrdinaryTarget(graph))
            return await ValidateCompletedResourceUpdateAsync(db, owner, graph, token, groupProofs);
        if (graph.HasIncompleteSupersession && owner.DesiredGeneration == OrdinaryTarget(graph))
        {
            var pending = await DirectResourceAdmission.ReadPendingCorrectionAsync(db, owner, graph, token);
            return pending is not null && await VerifyPendingCorrectionResourcesAsync(db, owner, graph, pending, token, groupProofs);
        }
        if (graph.IncompleteSupersession is { } proposedIncomplete && owner.DesiredGeneration == graph.WorkloadUpdate!.Document.ReplacedDesiredGeneration &&
            owner.AppliedGeneration == graph.WorkloadUpdate.Document.Applied?.Generation)
        {
            var predecessor = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(row => row.DeploymentId == owner.Id && row.Generation == owner.DesiredGeneration, token);
            if (predecessor is null) return false;
            var predecessorGraph = DurableOperationGraphCodec.Decode(predecessor.GraphJson);
            if (predecessorGraph.IncompleteSupersession is not null)
            {
                if (predecessorGraph.WorkloadUpdate!.Document.Applied != graph.WorkloadUpdate.Document.Applied) return false;
                var pendingBaseline = await DirectResourceAdmission.ReadPendingCorrectionAsync(db, owner, predecessorGraph, token);
                return pendingBaseline is not null && pendingBaseline.Source.PlanId == proposedIncomplete.Plan &&
                    pendingBaseline.Source.Fingerprint == proposedIncomplete.Fingerprint && pendingBaseline.Source.Fingerprint == baseline.Fingerprint &&
                    pendingBaseline.Proof.Id == proposedIncomplete.Checkpoint && pendingBaseline.Proof.Generation == proposedIncomplete.CheckpointGeneration &&
                    pendingBaseline.Proof.InputFingerprint == proposedIncomplete.CheckpointFingerprint && ResourcesReadyCheckpointCodec.Hash(ResourcesReadyCheckpointCodec.Encode(pendingBaseline.Proof)) == proposedIncomplete.CheckpointHash &&
                    graph.Nodes.Count == 0 && graph.RetainedResources.Count == 0 && graph.ReusedResources.SequenceEqual(predecessorGraph.ReusedResources) &&
                    await VerifyPendingCorrectionResourcesAsync(db, owner, predecessorGraph, pendingBaseline, token, groupProofs);
            }
        }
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
        var incompleteProof = graph.IncompleteSupersession is { } incomplete
            ? (await DirectResourceAdmission.ReadIncompleteCheckpointAsync(db, deployment, graph.WorkloadUpdate!.Document.ReplacedDesiredGeneration!.Value, incomplete, token))?.Proof : null;
        if (graph.IncompleteSupersession is not null && incompleteProof is null) return false;
        if (!referenceHistory && graph.IncompleteSupersession is { } handoff && graph.WorkloadUpdate!.Document.Applied is { } applied &&
            IsOrdinaryResourceUpdate(previousGraph) && owner.DesiredGeneration == previous.Generation && owner.AppliedGeneration == applied.Generation &&
            (previousGraph.WorkloadUpdate?.Document is { ReplacedDesiredGeneration: null } || previousGraph.Retirement?.Document is { Shape: "ResourceBaseline" }))
        {
            var acceptedSource = await (from plan in db.DurablePlans.AsNoTracking()
                                        join commit in db.DeploymentPlanCommits.AsNoTracking() on plan.Id equals commit.PlanId
                                        where plan.Id == previous.PlanId && commit.DeploymentId == previous.DeploymentId && commit.Generation == previous.Generation
                                        select new { Plan = plan, Commit = commit }).SingleOrDefaultAsync(token);
            var appliedMatches = false;
            if (applied.Kind == WorkloadAppliedBaselineKind.ResourceOnly && previousGraph.Retirement?.Document is { Shape: "ResourceBaseline" } initial)
            {
                appliedMatches = initial.ResourceOnly == applied &&
                    await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(db, owner, token) == applied;
            }
            else if (applied.Kind == WorkloadAppliedBaselineKind.Workload && previousGraph.WorkloadUpdate?.Document.Applied == applied)
            {
                var appliedState = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
                appliedMatches = appliedState?.Roster is { } roster && appliedState.Source.Generation == applied.Generation && appliedState.Source.PlanId == applied.Plan &&
                    appliedState.Source.Fingerprint == applied.Fingerprint && roster.Anchor.Id == applied.Completion && roster.Anchor.EvidenceFingerprint == applied.CompletionHash;
            }
            if (!appliedMatches || acceptedSource is null || !previous.InternalEffects || previous.EnvironmentRecordId != owner.EnvironmentRecordId || previous.ApplicationRecordId != owner.ApplicationRecordId ||
                !PostgreSqlDurableDesiredStateCommitter.MatchesDirectReceipt(acceptedSource.Plan, acceptedSource.Commit, previous) ||
                DurableOperationGraphCodec.Fingerprint(previous.Inputs(), previousGraph) != previous.Fingerprint || previous.PlanId != handoff.Plan || previous.Fingerprint != handoff.Fingerprint ||
                incompleteProof!.Generation != previous.Generation || incompleteProof.InputFingerprint != previous.Fingerprint ||
                graph.Nodes.Count != 0 || graph.RetainedResources.Count != 0 || previousGraph.RetainedResources.Count != 0 || graph.ReusedResources.Any(item => item.Reintroduced) ||
                !graph.ReusedResources.SequenceEqual(previousGraph.ReusedResources)) return false;
            return await ValidateCurrentResourceMembershipAsync(db, owner, previousGraph, previous, incompleteProof, null, token, groupProofs);
        }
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
        var direct = !referenceHistory && !graph.HasIncompleteSupersession && owner.AppliedGeneration == baseline.Generation &&
            requirements.Length > 0 && requirements.All(reuse => inventory.Contains(reuse.Resource) && reuse.SourceGeneration <= baseline.Generation);
        var current = direct ? await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token) : null;
        if (direct && current is null) return false;
        var groups = groupProofs ?? new GroupProofs();
        var requirementIds = requirements.Select(reuse => reuse.ManagementId).ToArray();
        var directRows = direct ? await db.CurrentResourceManagement.AsNoTracking().Where(row => requirementIds.Contains(row.Id)).ToArrayAsync(token) : [];
        if (direct && directRows.Length != requirementIds.Length) return false;
        foreach (var reuse in requirements)
        {
            var managed = direct ? directRows.SingleOrDefault(row => row.Id == reuse.ManagementId) : referenceHistory
                ? await db.ResourceManagement.AsNoTracking().SingleOrDefaultAsync(x => x.Id == reuse.ManagementId && x.Origin == ResourceOrigin.Referenced, token) ??
                    await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(x => x.Id == reuse.ManagementId, token)
                : await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(x => x.Id == reuse.ManagementId, token);
            if (managed is null || managed.Deployment != deployment || managed.Environment != owner.EnvironmentRecordId ||
                managed.Application != owner.ApplicationRecordId || managed.Resource != reuse.Resource.Value || managed.SourceGeneration != reuse.SourceGeneration) return false;
            DirectResourceAdmission? admitted = null;
            if (current is not null)
            {
                admitted = await DirectResourceAdmission.ReadAsync(db, managed, token);
                var expected = current.Proof.Resources.SingleOrDefault(item => item.ManagementId == managed.Id && item.Resource == managed.Resource);
                var group = admitted.Inputs.Owned.Acquisition.Mode == ResourceAcquisitionMode.Provision ? null :
                    await ResourceObservationReceiptIntegrity.ReadGroupInDecisionAsync(db, admitted, groups, token, sharedSnapshot: groupProofs is not null);
                if (admitted.Inputs.Owned.Acquisition.Mode != ResourceAcquisitionMode.Provision && group is null || expected is null ||
                    (await admitted.ReadTerminalAsync(db, expected, token, group))?.EvidenceFingerprint != reuse.EvidenceFingerprint) return false;
            }
            else if ((incompleteProof is not null ? await CorrectiveEvidenceAsync(db, managed, incompleteProof, token, referenceHistory)
                : await EvidenceAsync(db, managed, token, referenceHistory: referenceHistory)) != reuse.EvidenceFingerprint) return false;
            if (graph.ReusedResources.Contains(reuse) && reuse.Reintroduced != previousGraph.RetainedResources.Any(x => x.Resource == reuse.Resource)) return false;
            if (inventory.Contains(reuse.Resource))
            {
                admitted ??= await DirectResourceAdmission.ReadAsync(db, managed, token);
                var admittedProvider = admitted.Inputs.Owned.Provider;
                var currentProvider = accepted.Providers.Declaration.Spec.Resources.ContainsKey(reuse.Resource)
                    ? accepted.Providers.Resource(reuse.Resource) : admittedProvider;
                if (!SameProviderScope(admittedProvider, currentProvider) || admittedProvider.Configuration != currentProvider.Configuration &&
                    (managed.Origin != ResourceOrigin.Referenced && accepted.Configuration!.ConnectionFor(reuse.Resource) is not { Replacement: null } ||
                        !previousGraph.ReusedResources.Any(prior => prior.Resource == reuse.Resource && prior.ManagementId == reuse.ManagementId &&
                            prior.SourceGeneration == reuse.SourceGeneration && prior.EvidenceFingerprint == reuse.EvidenceFingerprint) ||
                        DurableOperationGraphCodec.Fingerprint(Inputs(previous), previousGraph) != previous.Fingerprint))
                    return false;
                continue;
            }
            var original = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == deployment && x.Generation == reuse.SourceGeneration, token);
            if (!graph.ReusedResources.Contains(reuse) || reuse.SourceGeneration != baseline.ConfirmedImportGeneration ||
                await AcceptedReplacementReuseAsync(db, original, managed, token) != reuse) return false;
            inventory.Add(reuse.Resource);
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
            (graph.HasIncompleteSupersession && graph.Nodes.Count == 0 ||
             InternalResourceStage.FinalReferenceRetirement(graph) ||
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
