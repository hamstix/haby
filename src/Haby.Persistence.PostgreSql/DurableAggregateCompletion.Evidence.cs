using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal static partial class DurableAggregateCompletion
{
    private static async Task<ResourceManagementGrant[]> BuildManagementGrantsAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, DurablePlanningInputs inputs, DurableOperationGraph graph, ResourceReadyResult[] results, CancellationToken token)
    {
        var requests = inputs.Acquisitions.Resources.Where(x => x.ManagementCapability is not null &&
            graph.Nodes.Any(n => n.ResourceId == x.Resource)).ToArray();
        if (requests.Length == 0) return [];
        graph.ValidateReferences(inputs);
        if (DurableOperationGraphCodec.Fingerprint(inputs, graph) != source.Fingerprint)
            throw new InvalidDataException("Resource management inputs differ from accepted Plan.");
        var commit = await db.ChangeSetCommits.AsNoTracking().SingleOrDefaultAsync(x => x.ChangeSetId == source.ChangeSetId &&
            x.DeploymentId == source.DeploymentId && x.Generation == source.Generation && x.PlanId == source.PlanId, token)
            ?? throw new InvalidDataException("Missing Resource management acceptance.");
        return requests.Select(x =>
        {
            var result = results.SingleOrDefault(r => r.Resource == x.Resource.Value && r.SourceGeneration == source.Generation &&
                !r.Retained && !r.Reintroduced) ?? throw new InvalidDataException("Missing Resource management attachment.");
            return new ResourceManagementGrant(result.Resource, x.ManagementCapability!.Value, result.ManagementId, commit.PlanId, commit.ActorId);
        }).ToArray();
    }

    private static async Task<ResourceReadyResult[]?> BuildResultsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow target,
        DurableOperationGraph graph, IExternalOperationOutputContract[]? contracts, IProviderConfigurationCodec[] codecs, CancellationToken token, bool checkCredential, bool referenceHistory = false, bool useFrozenReceiptLocator = false)
    {
        var ids = graph.Nodes.Select(x => x.Id.Value).ToArray();
        var current = await db.DurableOperations.AsNoTracking().Where(x => x.DeploymentId == target.DeploymentId && x.Generation == target.Generation && (!target.InternalEffects || ids.Contains(x.OperationId))).ToArrayAsync(token);
        if (current.Length != graph.Nodes.Count || graph.Nodes.Any(n => !current.Any(x => x.OperationId == n.Id.Value && x.State == nameof(DurableOperationState.Succeeded)))) return null;
        var resources = graph.Nodes.Select(n => n.ResourceId.Value).Concat(graph.ReusedResources.Select(r => r.Resource.Value))
            .Concat(graph.RetainedResources.Select(r => r.Resource.Value)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var results = new List<ResourceReadyResult>();
        foreach (var resource in resources)
        {
            var reuse = graph.ReusedResources.Concat(graph.RetainedResources).SingleOrDefault(x => x.Resource.Value == resource);
            var generation = reuse?.SourceGeneration ?? target.Generation;
            var managed = referenceHistory
                ? await db.ResourceManagement.AsNoTracking().SingleOrDefaultAsync(x => x.Deployment == target.DeploymentId && x.Resource == resource &&
                    x.SourceGeneration == generation && x.Origin == ResourceOrigin.Referenced, token) ??
                    await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(x => x.Deployment == target.DeploymentId && x.Resource == resource, token)
                : await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(x => x.Deployment == target.DeploymentId && x.Resource == resource, token);
            if (managed is null || managed.Environment != target.EnvironmentRecordId || managed.Application != target.ApplicationRecordId ||
                managed.SourceGeneration != generation || reuse is not null && managed.Id != reuse.ManagementId) return null;
            var source = generation == target.Generation ? target : await db.DeploymentGenerations.AsNoTracking()
                .SingleOrDefaultAsync(x => x.DeploymentId == target.DeploymentId && x.Generation == generation, token);
            if (source is null || source.EnvironmentRecordId != target.EnvironmentRecordId || source.ApplicationRecordId != target.ApplicationRecordId) return null;
            var inputs = source.Inputs();
            if (!ResourceContinuity.HasAcquisitionAuthority(managed, inputs)) return null;
            var original = DurableOperationGraphCodec.Decode(source.GraphJson);
            if (original.ReusedResources.Any(x => x.Resource.Value == resource)) return null;
            var nodes = original.Nodes.Where(n => n.ResourceId.Value == resource).ToArray();
            if (nodes.Length == 0) return null;
            var operations = new List<ResourceOperationResult>();
            foreach (var node in nodes)
            {
                var operation = await db.DurableOperations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId && x.Generation == generation && x.OperationId == node.Id.Value, token);
                if (operation?.State != nameof(DurableOperationState.Succeeded) || operation.ReasonCode is not null || operation.FinalizedAt is null || operation.CurrentAttemptId is not { } attemptId) return null;
                if (node.Action.Admission.Mode != ResourceAcquisitionMode.Provision &&
                    await ResourceObservationReceiptIntegrity.ReadAsync(db, new(Haby.Domain.ApplicationDeploymentId.Parse(source.DeploymentId.ToString()),
                        Haby.Domain.DeploymentGeneration.Create(generation), node.Id), token,
                        knownSource: useFrozenReceiptLocator ? source : null) is null) return null;
                var attempt = await db.DurableOperationAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.AttemptId == attemptId && x.DeploymentId == source.DeploymentId && x.Generation == generation && x.OperationId == node.Id.Value && x.AttemptNumber == operation.AttemptNumber, token);
                if (attempt?.FinishedAt is null || operation.DispatchedAt != attempt.DispatchedAt || operation.FinalizedAt != attempt.FinishedAt ||
                    (GeneratedCredentialContracts.IsProducer(node) ? attempt.DispatchedAt is not null : attempt.DispatchedAt is null)) return null;
                Guid? recovery = null;
                if (attempt.Outcome != nameof(DurableAttemptOutcome.Succeeded))
                {
                    var decision = await db.PostgreSqlDatabaseRecoveryDecisions.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId && x.Generation == generation && x.OperationId == node.Id.Value && x.AttemptId == attemptId, token);
                    if (attempt.Outcome != nameof(DurableAttemptOutcome.Uncertain) || decision is null || !decision.Acknowledged ||
                        decision.AttemptNumber != operation.AttemptNumber || decision.AttemptOutcome != attempt.Outcome ||
                        decision.OperationState != nameof(DurableOperationState.Succeeded) || decision.Reason != nameof(PostgreSqlRecoveryReason.OperatorAcceptedExistingDatabase) ||
                        original.Nodes.Count != 1 || original.Baseline is not null || node.Dependencies.Count != 0 || node.OutputReferences.Count != 0) return null;
                    recovery = decision.Id;
                }
                var outputs = await db.OperationOutputs.AsNoTracking().Where(x => x.DeploymentId == source.DeploymentId && x.Generation == generation && x.OperationId == node.Id.Value)
                    .OrderBy(x => x.Contract).ThenBy(x => x.Key).ToArrayAsync(token);
                if (recovery is not null && outputs.Length != 0) return null;
                if (recovery is null && node.RequiresExternalOutput && outputs.Length != 1) return null;
                if (recovery is null && node.RequiredOutput is { } required &&
                    (outputs[0].Contract != required.Contract || outputs[0].Key != required.Key)) return null;
                if (contracts is not null && recovery is null && !GeneratedCredentialContracts.IsProducer(node))
                {
                    var validators = contracts.Where(x => x.Producer == node.Action).ToArray();
                    if (validators.Length > 1 || validators.Length == 1 && (node.RequiredOutput != validators[0].Identity || outputs.Length != 1 || !validators[0].Validate(node, new(outputs[0].Contract, outputs[0].Key, outputs[0].Payload))) ||
                        validators.Length == 0 && outputs.Length != 0) return null;
                    if (validators.Length == 1 && !await ValidateTypedOutputAsync(db, source, inputs, original, node,
                        outputs[0], validators[0], codecs, token)) return null;
                    if (node.Action.Admission.Mode != ResourceAcquisitionMode.Provision)
                    {
                        var receipt = await ResourceObservationReceiptIntegrity.ReadAsync(db, new(Haby.Domain.ApplicationDeploymentId.Parse(source.DeploymentId.ToString()),
                            Haby.Domain.DeploymentGeneration.Create(generation), node.Id), token);
                        if (receipt is null || validators is not [IResourceObservationOutputContract observation] || !observation.ValidateObservationEvidence(
                            new(inputs, original, node, inputs.Configuration!.Manifest.Spec), receipt.Evidence)) return null;
                    }
                }
                foreach (var selector in original.Nodes.SelectMany(n => n.OutputReferences).Where(x => x.ProducerOperationId == node.Id))
                    if (!outputs.Any(x => x.Contract == selector.OutputContract && x.Key == selector.OutputKey)) return null;
                var references = new List<ResourceOutputReference>();
                foreach (var output in outputs)
                {
                    Guid? secret = null, version = null;
                    if (GeneratedCredentialContracts.IsProducer(node))
                    {
                        var input = GeneratedCredentialInputCodec.Decode(node.Input);
                        var credential = GeneratedCredentialOutputCodec.Decode(output.Contract, output.Payload);
                        if (outputs.Length != 1 || input is null || credential is null || output.Key != GeneratedCredentialContracts.Password) return null;
                        if (checkCredential)
                        {
                            var slot = await PostgreSqlGeneratedCredentialSlots.ReadAsync(db, new(input.Owner, input.SlotId), input.GenerationProfile, token, validateMaterial: false);
                            if (slot?.Outcome != GeneratedCredentialOutcome.Existing || slot.Reference != credential.Reference) return null;
                        }
                        secret = Guid.Parse(credential.Reference.SecretId.ToString()); version = Guid.Parse(credential.Reference.SecretVersionId.ToString());
                    }
                    references.Add(new(output.Contract, output.Key, ResourcesReadyCheckpointCodec.Hash(output.Payload), secret, version));
                }
                if (GeneratedCredentialContracts.IsProducer(node) && outputs.Length != 1) return null;
                operations.Add(new(node.Id.Value, attemptId, operation.AttemptNumber, recovery, references));
            }
            results.Add(new(resource, managed.Id, generation, source.Fingerprint, graph.RetainedResources.Any(x => x.Resource.Value == resource), reuse?.Reintroduced ?? false, operations));
        }
        return results.ToArray();
    }

    private static async Task<bool> ValidateTypedOutputAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurablePlanningInputs inputs, DurableOperationGraph graph, DurableOperationNode node, OperationOutputRow output,
        IExternalOperationOutputContract validator, IProviderConfigurationCodec[] codecs, CancellationToken token, bool publication = false, ProviderValidationInputs? capturedInputs = null)
    {
        var exact = inputs.Providers.Resource(node.ResourceId);
        var providerId = Guid.Parse(exact.Instance.ToString());
        var useBoundedInputs = !publication && source.Generation == 1 && source.InternalEffects &&
            inputs.Acquisitions.WorkloadAdoption?.Source == AdoptionConfigurationSource.PreviousSource &&
            graph.WorkloadUpdate is null && graph.Correction is null;
        ProviderInstanceRow? instance;
        ProviderConfigurationRevisionRow? revision;
        if (useBoundedInputs)
        {
            var pins = await (
                from owner in db.ProviderInstances.AsNoTracking()
                join pinned in db.ProviderConfigurationRevisions.AsNoTracking()
                    on new { Provider = owner.Id, owner.EnvironmentRecordId }
                    equals new { Provider = pinned.ProviderInstanceId, pinned.EnvironmentRecordId }
                where owner.Id == providerId && owner.EnvironmentRecordId == source.EnvironmentRecordId &&
                    pinned.RevisionNumber == exact.Configuration.Value && pinned.IsSealed
                select new { Instance = owner, Revision = pinned }).SingleOrDefaultAsync(token);
            instance = pins?.Instance;
            revision = pins?.Revision;
        }
        else
        {
            instance = await db.ProviderInstances.AsNoTracking().SingleOrDefaultAsync(x => x.Id == providerId && x.EnvironmentRecordId == source.EnvironmentRecordId, token);
            revision = await db.ProviderConfigurationRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.ProviderInstanceId == providerId &&
                x.EnvironmentRecordId == source.EnvironmentRecordId && x.RevisionNumber == exact.Configuration.Value && x.IsSealed, token);
        }
        if (instance is null || revision is null || revision.ImplementationId != exact.Implementation.Value) return false;
        var matches = codecs.Where(x => x.ProviderKindId == instance.ProviderKindId && x.ShapeId == revision.ConfigurationShapeId && x.PayloadFormatVersion == revision.PayloadFormatVersion).ToArray();
        if (matches is not [var codec]) return false;
        PreparedProviderConfiguration prepared;
        try { prepared = codec.Encode(codec.Decode(revision.PayloadJson)); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.Text.Json.JsonException) { return false; }
        if (prepared.PayloadJson != revision.PayloadJson || prepared.ImplementationId != exact.Implementation.Value) return false;

        var (references, reservations) = capturedInputs ??
            await ReadValidatorInputsAsync(db, source, inputs, useBoundedInputs, token);
        var key = new DurableOperationKey(Haby.Domain.ApplicationDeploymentId.Parse(source.DeploymentId.ToString()), Haby.Domain.DeploymentGeneration.Create(source.Generation), node.Id);
        if (source.InternalEffects)
        {
            inputs = InternalResourceStage.Project(inputs);
            graph = InternalResourceStage.Project(graph);
        }
        var accepted = new AcceptedOperation(inputs, graph, node, inputs.Configuration!.Manifest.Spec);
        var evidence = new ExternalOperationOutput(output.Contract, output.Key, output.Payload);
        return publication ? validator.ValidatePublicationMetadata(key, accepted, evidence, references, prepared, reservations)
            : validator.ValidateReuse(key, accepted, evidence, references, prepared, reservations);
    }

    internal sealed record ProviderValidationInputs(IReadOnlyList<ConfirmedOperationOutput> References,
        IReadOnlyCollection<ProviderResourceReservation> Reservations);

    private static IQueryable<OperationOutputRow> ValidatorOutputs(ManifestCatalogDbContext db, DeploymentGenerationRow source) =>
        db.OperationOutputs.AsNoTracking().Where(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation);

    private static IQueryable<ProviderResourceReservationRow> ValidatorReservations(ManifestCatalogDbContext db, DeploymentGenerationRow source) =>
        db.ProviderResourceReservations.AsNoTracking().Where(x => x.EnvironmentRecordId == source.EnvironmentRecordId &&
            x.ApplicationRecordId == source.ApplicationRecordId);

    internal static async Task<ProviderValidationInputs> CaptureProviderValidationInputsAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, DurablePlanningInputs inputs, CancellationToken token)
    {
        // A single statement captures both full collections before callbacks. Overflow must not split
        // the sets into different Read Committed snapshots, and no transaction crosses provider I/O.
        return await ReadCombinedValidatorInputsAsync(ValidatorOutputs(db, source), ValidatorReservations(db, source),
            inputs, null, token) ?? throw new InvalidDataException("Complete provider validation inputs unavailable.");
    }

    private static async Task<ProviderValidationInputs> ReadValidatorInputsAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, DurablePlanningInputs inputs, bool useBoundedInputs, CancellationToken token)
    {
        var outputs = ValidatorOutputs(db, source);
        var reservationsQuery = ValidatorReservations(db, source);
        const int probeLimit = 64;
        var bounded = useBoundedInputs ? await ReadCombinedValidatorInputsAsync(outputs, reservationsQuery, inputs, probeLimit, token) : null;
        return bounded ?? new(
            (await outputs.ToArrayAsync(token)).Select(x => new ConfirmedOperationOutput(OperationId.Create(x.OperationId), new(x.Contract, x.Key, x.Payload))).ToArray(),
            (await reservationsQuery.ToArrayAsync(token)).Select(x => new ProviderResourceReservation(ProviderInstanceId.Parse(x.ProviderInstanceId.ToString()),
                inputs.Environment, inputs.Revision.ApplicationRecordId, ManifestLocalId.Create(x.ResourceLocalId), x.Namespace, x.Value)).ToArray());
    }

    private static async Task<ProviderValidationInputs?> ReadCombinedValidatorInputsAsync(
        IQueryable<OperationOutputRow> outputs, IQueryable<ProviderResourceReservationRow> reservations, DurablePlanningInputs inputs,
        int? probeLimit, CancellationToken token)
    {
        // Only the existing per-callback reader may fall back on cap miss. The logical step
        // capture leaves both query arms complete and uses this one statement at all sizes.
        if (probeLimit is { } limit)
        {
            outputs = outputs.Take(limit + 1);
            reservations = reservations.Take(limit + 1);
        }
        var rows = await outputs.Select(x => new
        {
            IsOutput = true,
            Producer = x.OperationId,
            Contract = x.Contract,
            Key = x.Key,
            Payload = x.Payload,
            Provider = "",
            Resource = "",
            Namespace = "",
            Value = ""
        })
            .Concat(reservations.Select(x => new
            {
                IsOutput = false,
                Producer = "",
                Contract = "",
                Key = "",
                Payload = "",
                Provider = x.ProviderInstanceId.ToString(),
                Resource = x.ResourceLocalId,
                Namespace = x.Namespace,
                Value = x.Value
            }))
            .ToArrayAsync(token);
        if (probeLimit is { } size)
        {
            var count = rows.Count(x => x.IsOutput);
            if (count > size || rows.Length - count > size) return null;
        }
        var references = rows.Where(x => x.IsOutput)
            .Select(x => new ConfirmedOperationOutput(OperationId.Create(x.Producer), new(x.Contract, x.Key, x.Payload))).ToArray();
        var reserved = rows.Where(x => !x.IsOutput)
            .Select(x => new ProviderResourceReservation(ProviderInstanceId.Parse(x.Provider),
                inputs.Environment, inputs.Revision.ApplicationRecordId, ManifestLocalId.Create(x.Resource), x.Namespace, x.Value)).ToArray();
        return probeLimit is null ? new(Array.AsReadOnly(references), Array.AsReadOnly(reserved)) : new(references, reserved);
    }
}
