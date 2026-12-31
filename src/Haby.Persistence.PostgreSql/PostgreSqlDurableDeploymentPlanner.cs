using System.Security.Cryptography;
using System.Text;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Haby.Persistence.PostgreSql;

/// <summary>Durable, side-effect-free planning of initial work or bounded Resource reuse.</summary>
public sealed partial class PostgreSqlDurableDeploymentPlanner(
    IDbContextFactory<ManifestCatalogDbContext> contexts, IManifestRevisionQuery revisions,
    IProviderAliasResolver aliases, IEnumerable<IProviderConfigurationCodec> codecs,
    DurableActionAdmission admission, TimeProvider clock, ConfigurationRenderingCatalog? rendering = null,
    IEnumerable<IExternalOperationOutputContract>? outputContracts = null, PostgreSqlExternalOperationOutputs? exportOutputs = null,
    IEnumerable<IDurableResourceReuseVerifier>? reuseVerifiers = null, IEnumerable<IConfigurationResolutionBinding>? resolutionBindings = null,
    DescribeWorkloadPlan? workloadReview = null)
    : IDurableDeploymentPlanner
{
    private readonly ConfigurationRenderingCatalog _rendering = rendering ?? ConfigurationRenderingCatalog.Empty;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private readonly IProviderConfigurationCodec[] _codecs = codecs.ToArray();

    internal bool CanReviewRelease(DurablePlanningInputs inputs, DurableOperationGraph graph, ManifestRevision revision, CancellationToken token) =>
        graph.WorkloadUpdate?.Document.Release is null ||
        graph.Acquisitions.WorkloadAdoption is null && graph.AdoptionProof.Count == 0 && !graph.HasIncompleteSupersession &&
        workloadReview?.Project(inputs, graph, revision, token) is { Status: WorkloadPlanDescriptionStatus.Available, Items.Count: > 0 } review &&
        review.Items.All(item => item.Release is not null);

    private async Task<DeploymentPlanningProposal?> ReadProposalAsync(ManifestCatalogDbContext context, EnvironmentRecordId environment,
        ManifestRevisionRef revision, DeploymentPrecondition precondition, string actor, CancellationToken token,
        ResourceAcquisitionIntent? acquisitions, CorrectivePlanningIntent? correction)
    {
        var application = revision.ApplicationRecordId;
        var proposal = new DeploymentPlanningProposal { ActorId = actor };
        var accepted = PostgreSqlManifestImportStore.Rehydrate(await context.Revisions.AsNoTracking().SingleAsync(x =>
            x.ApplicationRecordId == Guid.Parse(application.ToString()) && x.LocalRevisionNumber == revision.RevisionNumber.Value, token));
        var defaultOmittedAcquisitions = precondition is DeploymentPrecondition.ExpectedAbsence;
        if (correction is null && precondition is DeploymentPrecondition.ExpectedGeneration expected)
        {
            var environmentId = Guid.Parse(environment.ToString());
            var applicationId = Guid.Parse(application.ToString());
            var owner = await context.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(x => x.EnvironmentRecordId == environmentId && x.ApplicationRecordId == applicationId, token);
            var previous = owner is null ? null : await context.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == owner.Id && x.Generation == expected.Generation.Value, token);
            if (previous is not null)
            {
                var retained = previous.Inputs().Acquisitions.Resources.Where(x => accepted.Declaration.Spec.Resources.ContainsKey(x.Resource)).ToList();
                // A Retain transition removes active intents, but reintroduction must
                // preserve the exact original acquisition and credential lineage.
                var reintroduced = DurableOperationGraphCodec.Decode(previous.GraphJson).RetainedResources
                    .Where(x => accepted.Declaration.Spec.Resources.ContainsKey(x.Resource)).ToArray();
                if (reintroduced.Length > 0)
                {
                    // These inputs come entirely from the accepted catalog. A damaged proof is
                    // unavailable regardless of whether the caller supplied acquisition groups.
                    try
                    {
                        if (owner is null || owner.AppliedGeneration != previous.Generation ||
                            await DirectResourceAdmission.ReadAppliedStateAsync(context, owner, token) is not { } state || state.Source.Generation != previous.Generation || state.Source.Fingerprint != previous.Fingerprint)
                            return null;
                        var ids = reintroduced.Select(item => item.ManagementId).ToArray();
                        var current = await context.CurrentResourceManagement.AsNoTracking().Where(row => ids.Contains(row.Id)).ToArrayAsync(token);
                        if (current.Length != ids.Length) return null;
                        foreach (var resource in reintroduced)
                        {
                            var management = current.Single(row => row.Id == resource.ManagementId);
                            var admitted = await DirectResourceAdmission.ReadAsync(context, management, token);
                            var expectedResource = state.Proof.Resources.SingleOrDefault(item => item.ManagementId == management.Id && item.Resource == resource.Resource.Value);
                            if (management.Deployment != previous.DeploymentId || management.Environment != previous.EnvironmentRecordId ||
                                management.Application != previous.ApplicationRecordId || management.Resource != resource.Resource.Value ||
                                management.SourceGeneration != resource.SourceGeneration || management.Authority != ResourceLifecycleAuthority.Provisioned ||
                                admitted.Inputs.Owned.Acquisition is not { Mode: ResourceAcquisitionMode.Provision or ResourceAcquisitionMode.Adopt } acquisition ||
                                expectedResource is not { Retained: true, Reintroduced: false } ||
                                (await admitted.ReadTerminalAsync(context, expectedResource, token))?.EvidenceFingerprint != resource.EvidenceFingerprint)
                                return null;
                            retained.Add(acquisition);
                        }
                    }
                    catch (InvalidDataException) { return null; }
                }
                if (acquisitions is null)
                    acquisitions = new(retained.Concat(accepted.Declaration.Spec.Resources.Keys.Where(x => !retained.Any(r => r.Resource == x))
                        .Select(x => new ResourceAcquisitionRequest(x, ResourceAcquisitionMode.Provision))));
                else if (acquisitions.Resources.Count > 0 && acquisitions.Resources.All(x => retained.All(prior => prior.Resource != x.Resource)))
                {
                    acquisitions = new(retained.Concat(acquisitions.Resources), acquisitions.WorkloadAdoption);
                    defaultOmittedAcquisitions = true;
                }
                else if (owner!.DesiredGeneration == expected.Generation.Value &&
                    owner.AppliedGeneration != owner.DesiredGeneration && previous is { InternalEffects: false } &&
                    previous.RevisionNumber == revision.RevisionNumber.Value &&
                    AcquisitionCorrectionRules.MatchesProtectedReplacementGroup(previous.Inputs().Acquisitions, acquisitions))
                {
                    var requested = acquisitions.Resources.Select(x => x.Resource).ToHashSet();
                    acquisitions = new(retained.Where(x => !requested.Contains(x.Resource)).Concat(acquisitions.Resources),
                        acquisitions.WorkloadAdoption);
                }
            }
        }
        if (acquisitions is null)
            acquisitions = ResourceAcquisitionIntent.Provision(accepted.Declaration.Spec.Resources.Keys);
        else if (defaultOmittedAcquisitions)
        {
            var selected = acquisitions.Resources.Select(x => x.Resource).ToHashSet();
            acquisitions = new(acquisitions.Resources.Concat(accepted.Declaration.Spec.Resources.Keys.Where(x => !selected.Contains(x))
                .Select(x => new ResourceAcquisitionRequest(x, ResourceAcquisitionMode.Provision))), acquisitions.WorkloadAdoption);
        }
        acquisitions.Validate(accepted.Declaration.Spec);
        proposal.CorrectiveIntent = correction;
        proposal.AcquisitionIntentJson = ResourceAcquisitionIntentCodec.Encode(acquisitions);
        proposal.EnvironmentRecordId = Guid.Parse(environment.ToString());
        proposal.ApplicationRecordId = Guid.Parse(application.ToString());
        proposal.RevisionNumber = revision.RevisionNumber.Value;
        proposal.ExpectedAbsence = precondition is DeploymentPrecondition.ExpectedAbsence;
        proposal.ExpectedGeneration = (precondition as DeploymentPrecondition.ExpectedGeneration)?.Generation.Value;
        proposal.CreatedAt = clock.GetUtcNow();
        return proposal;
    }

    internal sealed record DirectAcquisitionConfiguration(EnvironmentId Environment, ConfigurationPlanningSnapshot.Resolved Inputs,
        AssignmentToken? ParameterToken, IReadOnlyDictionary<ProfileBindingRenderRequest, ConfigurationRenderingCatalog.PreparedOptions> Options);

    internal async Task<(ManifestRevision? Revision, DirectAcquisitionConfiguration? Configuration, DurablePlanResult? Refusal)> PrevalidateDirectAcquisitionAsync(
        EnvironmentRecordId environment, ManifestRevisionRef reference, IReadOnlySet<ManifestLocalId> members, CancellationToken token)
    {
        var revision = await revisions.FindAsync(reference, token);
        if (revision is null) return (null, null, new(DurablePlanStatus.RevisionNotFound));
        var manifest = revision.Declaration;
        if (!members.IsSubsetOf(manifest.Spec.Resources.Keys)) return (null, null, new(DurablePlanStatus.InvalidInput));
        if (!manifest.Spec.Components.Values.SelectMany(component => component.Bindings.Values).Any(Affected))
            return (revision, null, null);

        try
        {
            await using var db = await contexts.CreateDbContextAsync(token);
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var id = Guid.Parse(environment.ToString());
            var key = await db.Environments.AsNoTracking().Where(x => x.Id == id).Select(x => x.EnvironmentId).SingleOrDefaultAsync(token);
            if (key is null) return (null, null, new(DurablePlanStatus.EnvironmentNotFound));
            var metadata = new EnvironmentMetadata(environment, EnvironmentId.Create(key));
            var exports = await CaptureExportsAsync(db, environment, manifest, token);
            if (exports is null) return (null, null, new(DurablePlanStatus.PlanInputUnavailable));
            var (inputs, expansion, parameterToken) = await ConfigurationPlanningCapture.ResolveAsync(db, metadata, reference, manifest, exports, token);
            if (inputs is null) return (null, null, new(DurablePlanStatus.ConfigurationRefused, ConfigurationReport: expansion));
            var options = new Dictionary<ProfileBindingRenderRequest, ConfigurationRenderingCatalog.PreparedOptions>();
            var errors = new List<ProfileExpansionDiagnostic>();
            foreach (var layout in expansion.Layouts!)
                foreach (var request in layout.BindingRequests.Where(x => Affected(x.Binding)))
                {
                    var prepared = _rendering.PrepareOptions(request);
                    if (prepared.Options is { } validated) options.Add(request, validated);
                    else errors.Add(new(prepared.Error!, layout.Component.Value, "", "", request.BindingId.Value));
                }
            if (errors.Count != 0) return (null, null, new(DurablePlanStatus.ConfigurationRefused, ConfigurationReport: new([], errors)));
            return (revision, new(metadata.Name, inputs, parameterToken, options), null);
        }
        catch (InvalidDataException) { return (null, null, new(DurablePlanStatus.PlanInputUnavailable)); }

        bool Affected(NormalizedBinding binding) => binding.Target is NormalizedLocalResourceTarget local && members.Contains(local.ResourceRef);
    }

    internal async ValueTask<DurablePlanResult> CreateDirectPlanAsync(EnvironmentRecordId environment,
        ManifestRevisionRef revision, DeploymentPrecondition? precondition, string actor,
        IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token, ApplicationDeploymentId? correctiveDeployment = null,
        ResourceAcquisitionIntent? requestedAcquisitions = null,
        IReadOnlyList<(PreparedResourceAcquisitionGroup Binding, SecretMaterial? Material)>? preparedImports = null,
        DeploymentAdmissionMode mode = DeploymentAdmissionMode.Operator,
        WorkloadAcquisitionMode? workloadMode = null, DirectAcquisitionConfiguration? importConfiguration = null,
        InstalledCredentialReplacement? replacement = null, ReconfigurePlanExpectation? expectation = null, bool supersede = false,
        IReadOnlyList<ProviderInput.Workload>? replacements = null)
    {
        ValidateActor(actor);
        token.ThrowIfCancellationRequested();
        var candidatesToReplace = replacements?.ToArray() ?? [];
        if (candidatesToReplace.Length > 0 && (candidatesToReplace.Length > 32 ||
            candidatesToReplace.Distinct().Count() != candidatesToReplace.Length || mode != DeploymentAdmissionMode.Operator ||
            precondition is not DeploymentPrecondition.ExpectedAbsence || workloadMode != WorkloadAcquisitionMode.AdoptOrCreate))
            return new(DurablePlanStatus.InvalidInput);
        if ((supersede ? precondition is not null || correctiveDeployment is not null || mode != DeploymentAdmissionMode.Operator ||
                requestedAcquisitions is not null || workloadMode is not null || preparedImports is { Count: > 0 } ||
                replacement is not null || expectation is not null || importConfiguration is not null :
                precondition is not (DeploymentPrecondition.ExpectedAbsence or DeploymentPrecondition.ExpectedGeneration)) ||
            preparedImports is { Count: > 0 } && correctiveDeployment is not null ||
            correctiveDeployment is not null && (requestedAcquisitions is not null || workloadMode is not null) ||
            workloadMode is { } selected && (!Enum.IsDefined(selected) || requestedAcquisitions?.WorkloadAdoption is not null))
            return new(DurablePlanStatus.InvalidInput);
        if (requestedAcquisitions is { } requested &&
            requested.Resources.Any(x => x.GroupId is not null || x.Mode == ResourceAcquisitionMode.Adopt))
            return new(DurablePlanStatus.UnsupportedShape);

        await using var db = await contexts.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var environmentId = Guid.Parse(environment.ToString());
        var applicationId = Guid.Parse(revision.ApplicationRecordId.ToString());
        if (!await db.Environments.AsNoTracking().AnyAsync(row => row.Id == environmentId, token))
            return new(DurablePlanStatus.EnvironmentNotFound);
        if (!await db.Revisions.AsNoTracking().AnyAsync(row => row.ApplicationRecordId == applicationId &&
            row.LocalRevisionNumber == revision.RevisionNumber.Value, token))
            return new(DurablePlanStatus.RevisionNotFound);
        if (supersede)
        {
            var gate = $"haby-deployment:{environmentId:N}:{applicationId:N}";
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({gate}, 0))", token);
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row =>
                row.EnvironmentRecordId == environmentId && row.ApplicationRecordId == applicationId, token);
            if (owner is null) return new(DurablePlanStatus.PlanStale);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM application_deployments WHERE id = {owner.Id} FOR SHARE", token);
            owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == owner.Id, token);
            if (owner.DesiredGeneration < 1 || owner.AppliedGeneration >= owner.DesiredGeneration)
                return new(DurablePlanStatus.PlanStale);
            correctiveDeployment = ApplicationDeploymentId.Parse(owner.Id.ToString());
            precondition = new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(owner.DesiredGeneration));
        }
        var acquisitions = requestedAcquisitions;
        CorrectivePlanningIntent? correction = null;
        if (correctiveDeployment is not null)
        {
            if (precondition is not DeploymentPrecondition.ExpectedGeneration desired) return new(DurablePlanStatus.InvalidInput);
            var deployment = Guid.Parse(correctiveDeployment.ToString());
            var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x =>
                x.DeploymentId == deployment && x.Generation == desired.Generation.Value, token);
            if (source is not { InternalEffects: true, Presence: nameof(DesiredPresence.Present) } || source.EnvironmentRecordId != Guid.Parse(environment.ToString()) ||
                source.ApplicationRecordId != Guid.Parse(revision.ApplicationRecordId.ToString()))
                return new(DurablePlanStatus.PlanStale);
            try
            {
                var history = DurableOperationGraphCodec.Decode(source.GraphJson);
                acquisitions = source.Inputs().Acquisitions;
                if (history.Acquisitions.WorkloadDependencies is not null ||
                    acquisitions.Resources.Any(x => x.GroupId is not null || x.Credential is not null ||
                        x.Mode == ResourceAcquisitionMode.Reference))
                    return new(DurablePlanStatus.UnsupportedShape);
                correction = new(correctiveDeployment, desired.Generation);
            }
            catch (InvalidDataException) { return new(DurablePlanStatus.PlanInputUnavailable); }
        }
        var preparedGroups = new List<DirectPlanImportGroupRow>();
        var candidates = new List<ProtectedApplicationCredentialRow>();
        ProtectedCredentialReference? replacementReference = replacement is null ? null : new(Guid.CreateVersion7(),
            new(SecretId.New(), SecretVersionId.New()));
        IDbContextTransaction? resumed = null;
        try
        {
            DeploymentPlanningProposal? proposal;
            try
            {
                if (preparedImports is { Count: > 0 })
                {
                    if (preparedImports.Count > 256 || preparedImports.Select(x => x.Binding.GroupId).Distinct().Count() != preparedImports.Count)
                        return new(DurablePlanStatus.InvalidInput);
                    var members = new List<ResourceAcquisitionRequest>(acquisitions?.Resources ?? []);
                    foreach (var (binding, material) in preparedImports)
                    {
                        binding.Validate();
                        if (binding.Environment != environment || binding.Revision != revision ||
                            binding.Credentialless != (material is null))
                            return new(DurablePlanStatus.InvalidInput);
                        var input = binding.Input;
                        if (material is not null)
                        {
                            var candidate = new ProtectedApplicationCredentialRow
                            {
                                Id = Guid.CreateVersion7(),
                                Request = binding.GroupId,
                                Environment = Guid.Parse(environment.ToString()),
                                Application = Guid.Parse(revision.ApplicationRecordId.ToString()),
                                Resource = binding.CredentialResource!.Value,
                                Secret = Guid.CreateVersion7(),
                                Version = Guid.CreateVersion7(),
                                Material = material.CopyBytes(),
                                InputSlot = binding.InputSlot,
                                ProtectionFormat = db.SecretProtection.Format,
                                FormatVersion = db.SecretProtection.Version
                            };
                            candidates.Add(candidate);
                            if (!PostgreSqlProtectedApplicationCredentialIntake.Valid(candidate.Material)) return new(DurablePlanStatus.InvalidInput);
                            input = binding.Attach(PostgreSqlProtectedApplicationCredentialIntake.Reference(candidate));
                        }
                        preparedGroups.Add(new()
                        {
                            Group = binding.GroupId,
                            Input = ResourceObservationInputsCodec.EncodePrepared(input, binding.InputSlot),
                            CredentiallessFormat = binding.CredentiallessInputFormat,
                            CredentialResource = binding.CredentialResource?.Value
                        });
                        members.AddRange(input.Resources.Select(x => new ResourceAcquisitionRequest(x.Resource,
                            binding.Mode, x.Input, x.Credential)
                        {
                            GroupId = binding.GroupId
                        }));
                    }
                    acquisitions = new(members, acquisitions?.WorkloadAdoption);
                }
                proposal = await ReadProposalAsync(db, environment, revision, precondition!, actor, token, acquisitions, correction);
            }
            catch (Exception error) when ((requestedAcquisitions is not null || preparedImports is not null) &&
                error is ArgumentException or InvalidDataException)
            {
                return new(DurablePlanStatus.InvalidInput);
            }
            if (proposal is null) return new(DurablePlanStatus.PlanInputUnavailable);
            var result = await CapturePlanAsync(db, proposal, actor, mode, handlers, workloadMode, candidatesToReplace, ObserveOutsideTransactionAsync,
                VerifyRefreshOutsideTransactionAsync, ObserveCompanionsOutsideTransactionAsync, ObserveRetainedOutsideTransactionAsync, token, importConfiguration, replacement is null ? null : (replacement, replacementReference!), expectation);
            if (result.Status != DurablePlanStatus.Planned) return result;
            if (replacement is not null)
            {
                var material = replacement.Material.CopyBytes();
                var reference = replacementReference!;
                var candidate = new ProtectedApplicationCredentialRow
                {
                    Id = reference.Id,
                    Request = Guid.CreateVersion7(),
                    Environment = environmentId,
                    Application = applicationId,
                    Resource = replacement.Resource.Value,
                    Secret = Guid.Parse(reference.Reference.SecretId.ToString()),
                    Version = Guid.Parse(reference.Reference.SecretVersionId.ToString()),
                    Material = material,
                    InputSlot = ReferencedCredentialRefresh.CandidateSlot,
                    ProtectionFormat = db.SecretProtection.Format,
                    FormatVersion = db.SecretProtection.Version
                };
                candidates.Add(candidate);
                if (!PostgreSqlProtectedApplicationCredentialIntake.Valid(material)) return new(DurablePlanStatus.InvalidInput);
            }
            if (preparedGroups.Count != 0 || candidates.Count != 0)
            {
                var planId = Guid.Parse(result.Plan!.Id.ToString());
                foreach (var group in preparedGroups) group.Plan = planId;
                foreach (var candidate in candidates)
                {
                    candidate.CandidatePlan = planId;
                    if (!db.SecretProtection.Encrypted) continue;
                    using var material = new SecretMaterial(candidate.Material);
                    var clear = candidate.Material;
                    try { candidate.Material = await db.SecretProtection.ProtectAsync(db.SecretProtection.Candidate(candidate), material, token); }
                    finally { CryptographicOperations.ZeroMemory(clear); }
                }
                db.DirectPlanImportGroups.AddRange(preparedGroups);
                db.ProtectedApplicationCredentials.AddRange(candidates);
                try { await db.SaveChangesAsync(token); }
                catch (DbUpdateException error) when (!token.IsCancellationRequested && Postgres(error)?.SqlState == PostgresErrorCodes.UniqueViolation)
                { return new(DurablePlanStatus.PlanInputUnavailable); }
            }
            token.ThrowIfCancellationRequested();
            await (resumed ?? transaction).CommitAsync(CancellationToken.None);
            return result;
        }
        finally
        {
            foreach (var candidate in candidates) CryptographicOperations.ZeroMemory(candidate.Material);
            if (resumed is not null) await resumed.DisposeAsync();
        }

        Task<ObservedWorkloadAcquisition[]> ObserveOutsideTransactionAsync(AdoptionObservation[] prepared,
            WorkloadAcquisitionMode selection, List<InternalDurableActions.RemovalProbe>? removals, CancellationToken cancellationToken) =>
            OutsideTransactionAsync(() => ObserveAdoptionAsync(prepared, selection, cancellationToken, candidatesToReplace,
                removals: removals), cancellationToken);

        Task<ResourceReuseValidationStatus> VerifyRefreshOutsideTransactionAsync(
            IReadOnlyList<PostgreSqlReuseVerificationScopes.Original> prepared, CancellationToken cancellationToken) =>
            OutsideTransactionAsync(() => WorkloadSubmitInvocation.ObserveGroupsAsync(prepared,
                (reuseVerifiers ?? []).ToArray(), cancellationToken,
                replacement is null ? null : (replacementReference!, replacement.Material)), cancellationToken);

        Task<WorkloadCompanionUpdate[][]> ObserveCompanionsOutsideTransactionAsync(CompanionPlanningObservation[] prepared,
            DurablePlanningInputs inputs, string version, WorkloadAcquisitionMode selection, CancellationToken cancellationToken) =>
            OutsideTransactionAsync(async () =>
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                budget.CancelAfter(TimeSpan.FromSeconds(20));
                var result = new WorkloadCompanionUpdate[prepared.Length][];
                for (var index = 0; index < prepared.Length; index++)
                {
                    var item = prepared[index];
                    try
                    {
                        result[index] = await item.ObserveAsync(inputs, version, selection, budget.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new InvalidDataException("Companion observation budget expired."); }
                }
                return result;
            }, cancellationToken);

        Task<RetainedWorkloadObservation?> ObserveRetainedOutsideTransactionAsync(DurablePlanningInputs inputs, DurableOperationGraph graph, CancellationToken cancellationToken) =>
            OutsideTransactionAsync(() => ObserveRetainedWorkloadsAsync(inputs, graph, handlers, cancellationToken), cancellationToken);

        async Task<T> OutsideTransactionAsync<T>(Func<Task<T>> observe, CancellationToken cancellationToken)
        {
            await (resumed ?? transaction).RollbackAsync(cancellationToken);
            if (resumed is not null) { await resumed.DisposeAsync(); resumed = null; }
            var observed = await observe();
            resumed = await db.Database.BeginTransactionAsync(cancellationToken);
            return observed;
        }
    }

    internal async Task<int> CollectExpiredDirectPlansAsync(CancellationToken token)
    {
        const int batchSize = 32;
        var now = clock.GetUtcNow();
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var ids = await db.Database.SqlQuery<Guid>($"""
            SELECT p.id AS "Value" FROM deployment_plans p
            WHERE p.expires_at <= {now} AND p.expires_at <= statement_timestamp()
              AND NOT EXISTS (SELECT 1 FROM deployment_plan_commits c WHERE c.plan_id = p.id)
            ORDER BY p.expires_at, p.id
            LIMIT {batchSize} FOR UPDATE OF p SKIP LOCKED
            """).ToArrayAsync(token);
        if (ids.Length == 0) return 0;

        // A later statement rechecks receipts after locking. Commit uses the same
        // Plan row lock before it creates any acceptance or owner state.
        var live = await db.DeploymentPlanCommits.AsNoTracking().Where(x => ids.Contains(x.PlanId))
            .Select(x => x.PlanId).ToArrayAsync(token);
        var expired = ids.Except(live).ToArray();
        if (expired.Length == 0) return 0;
        await db.InternalPlanInputs.Where(x => expired.Contains(x.PlanId)).ExecuteDeleteAsync(token);
        var deleted = await db.DurablePlans.Where(x => expired.Contains(x.Id)).ExecuteDeleteAsync(token);
        token.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None);
        return deleted;
    }

    private async Task<DurablePlanResult> CapturePlanAsync(ManifestCatalogDbContext context, DeploymentPlanningProposal row,
        string actorId, DeploymentAdmissionMode mode, IReadOnlyList<IInternalActionHandler> handlers,
        WorkloadAcquisitionMode? workloadMode, ProviderInput.Workload[] replacements,
        Func<AdoptionObservation[], WorkloadAcquisitionMode, List<InternalDurableActions.RemovalProbe>?, CancellationToken, Task<ObservedWorkloadAcquisition[]>> observe,
        Func<IReadOnlyList<PostgreSqlReuseVerificationScopes.Original>, CancellationToken, Task<ResourceReuseValidationStatus>> verifyRefresh,
        Func<CompanionPlanningObservation[], DurablePlanningInputs, string, WorkloadAcquisitionMode, CancellationToken, Task<WorkloadCompanionUpdate[][]>> observeCompanions,
        Func<DurablePlanningInputs, DurableOperationGraph, CancellationToken, Task<RetainedWorkloadObservation?>> observeRetained,
        CancellationToken cancellationToken, DirectAcquisitionConfiguration? importConfiguration,
        (InstalledCredentialReplacement Input, ProtectedCredentialReference Reference)? replacement, ReconfigurePlanExpectation? expectation)
    {
        var retirementGate = $"haby-deployment:{row.EnvironmentRecordId:N}:{row.ApplicationRecordId:N}";
        await context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({retirementGate}, 0))", cancellationToken);
        var baseline = await context.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(item =>
            item.EnvironmentRecordId == row.EnvironmentRecordId &&
            item.ApplicationRecordId == row.ApplicationRecordId, cancellationToken);
        if (!Matches(row, baseline) || expectation is not null && (baseline is null || baseline.Id.ToString() != expectation.Deployment.ToString() ||
            baseline.AppliedGeneration != expectation.AppliedGeneration || baseline.DesiredGeneration != expectation.AppliedGeneration ||
            row.RevisionNumber != expectation.Revision.RevisionNumber.Value || row.ApplicationRecordId.ToString() != expectation.Revision.ApplicationRecordId.ToString()))
            return new(DurablePlanStatus.PlanStale);
        DeploymentGenerationRow? replaced = null;
        if (row.CorrectiveIntent is { } intent)
        {
            if (baseline is null) return new(DurablePlanStatus.PlanStale);
            if (intent.Deployment.ToString() != baseline.Id.ToString() || intent.ExpectedIncompleteDesiredGeneration.Value != baseline.DesiredGeneration)
                return new(DurablePlanStatus.PlanStale);
            await DurableAggregateCompletion.LockAsync(context, baseline.Id, cancellationToken);
            baseline = await context.ApplicationDeployments.AsNoTracking().SingleAsync(item => item.Id == baseline.Id, cancellationToken);
            if (!Matches(row, baseline)) return new(DurablePlanStatus.PlanStale);
            return await CreateCorrectivePlanAsync(context, row, baseline, actorId, handlers, observeRetained, cancellationToken);
        }
        if (replaced is null && baseline is not null && baseline.AppliedGeneration != baseline.DesiredGeneration)
        {
            if (mode != DeploymentAdmissionMode.Operator) return new(DurablePlanStatus.PlanInputUnavailable);
            await DurableAggregateCompletion.LockAsync(context, baseline.Id, cancellationToken);
            baseline = await context.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == baseline.Id, cancellationToken);
            if (!Matches(row, baseline)) return new(DurablePlanStatus.PlanStale);
            replaced = await UnusedWorkloadReplacement.CaptureAsync(context, baseline, cancellationToken) ??
                await AcquisitionCorrectionRules.CaptureDirectReplacementAsync(context, baseline, row, cancellationToken) ??
                await AcquisitionCorrectionRules.CaptureMixedDirectReplacementAsync(context, baseline, row, cancellationToken);
            if (replaced is null) return new(DurablePlanStatus.PlanInputUnavailable);
            if (baseline.AppliedGeneration is null) baseline = null;
        }
        if (baseline is not null && !await HasAppliedBaselineProofAsync(context, baseline.Id, (replaced is null ? baseline.DesiredGeneration : baseline.AppliedGeneration)!.Value, cancellationToken))
            return new(DurablePlanStatus.PlanInputUnavailable);
        var reference = ManifestRevisionRef.Create(ApplicationRecordId.Parse(row.ApplicationRecordId.ToString()),
            ManifestRevisionNumber.Create(row.RevisionNumber));
        var revision = await revisions.FindAsync(reference, cancellationToken);
        if (revision is null) return new(DurablePlanStatus.RevisionNotFound);
        var environment = await context.Environments.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == row.EnvironmentRecordId, cancellationToken);
        if (environment is null) return new(DurablePlanStatus.PlanStale);
        var spec = revision.Declaration.Spec;
        if (replaced is { InternalEffects: true } && (spec.Resources.Count != 0 || !spec.Components.Values.Any(x => x.Workloads.Count > 0)))
            return new(DurablePlanStatus.UnsupportedShape);
        var acquisition = ResourceAcquisitionIntentCodec.Decode(row.AcquisitionIntentJson ?? throw new InvalidDataException());
        var hasWorkloads = spec.Components.Values.Any(x => x.Workloads.Count > 0);
        if (workloadMode is not null && !hasWorkloads) return new(DurablePlanStatus.InvalidInput);
        var hasAcquisitionPlanner = handlers.Any(handler => handler is IInternalWorkloadAdoptionPlanner) &&
            handlers.Any(handler => handler.AdoptionEffectRole == "target");
        var planAdoption = row.ExpectedAbsence && hasWorkloads &&
            (workloadMode is not null || mode == DeploymentAdmissionMode.Operator && hasAcquisitionPlanner);
        if (planAdoption && (mode != DeploymentAdmissionMode.Operator || baseline is not null))
            return new(DurablePlanStatus.UnsupportedShape);
        var workloadUpdate = await HasWorkloadBaselineAsync(context, baseline, cancellationToken);
        // An empty target can still have installed Workloads to retire.
        var lastWorkload = !hasWorkloads && workloadUpdate && mode == DeploymentAdmissionMode.Operator;
        var internalEffects = mode == DeploymentAdmissionMode.Internal || mode == DeploymentAdmissionMode.Operator && (hasWorkloads || workloadUpdate);
        if (workloadUpdate && mode == DeploymentAdmissionMode.ResourceOnly) return new(DurablePlanStatus.UnsupportedShape);
        if (workloadUpdate)
        {
            // Publication/revocation writers lock this aggregate, too. Freeze one
            // coherent baseline inventory until the immutable Plan is stored.
            await context.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM application_deployments WHERE id = {baseline!.Id} FOR SHARE", cancellationToken);
            baseline = await context.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == baseline.Id, cancellationToken);
            if (!Matches(row, baseline) || replaced is null && baseline.AppliedGeneration != baseline.DesiredGeneration) return new(DurablePlanStatus.PlanInputUnavailable);
        }
        var configurationOnly = !internalEffects && DurableActionAdmission.SupportsExportConfigurationOnly(spec, baseline is not null);
        if (!internalEffects && !configurationOnly && !DurableActionAdmission.SupportsPilotShape(spec)) return new(DurablePlanStatus.UnsupportedShape);
        if (internalEffects && (!hasWorkloads && !lastWorkload ||
            baseline is null && !row.ExpectedAbsence && replaced is null ||
            baseline is not null && spec.Resources.Count == 0 && !workloadUpdate))
            return new(DurablePlanStatus.UnsupportedShape);
        var referencePreview = planAdoption && acquisition.Resources.Count > 0 &&
            acquisition.Resources.All(x => x.Mode == ResourceAcquisitionMode.Reference);
        var emptyStage = configurationOnly || internalEffects && spec.Resources.Count == 0;
        ProviderConfigurationRevisionRow? revisionRow = null;
        ExactProviderResolution[] resourceProviders = [];
        var environmentId = EnvironmentRecordId.Parse(row.EnvironmentRecordId.ToString());
        if (!emptyStage)
        {
            var capturedProviders = await CaptureResourceProvidersAsync(context, revision.Declaration, environmentId, cancellationToken);
            if (capturedProviders.Status != DurablePlanStatus.Planned) return new(capturedProviders.Status);
            revisionRow = capturedProviders.Revision;
            resourceProviders = capturedProviders.Resources;
        }
        ExactProviderResolutionSet providers;
        try
        {
            providers = internalEffects ? await CaptureInternalProvidersAsync(context, revision.Declaration, environmentId, resourceProviders, cancellationToken)
                : new ExactProviderResolutionSet(revision.Declaration, environmentId, resourceProviders);
        }
        catch (InvalidDataException) { return new(DurablePlanStatus.PlanInputUnavailable); }
        var inputs = new DurablePlanningInputs(environmentId, EnvironmentId.Create(environment.EnvironmentId), reference, providers) { Acquisitions = acquisition };
        if (replaced is { InternalEffects: false } && !replaced.Inputs().Providers.Equals(inputs.Providers))
            return new(DurablePlanStatus.PlanStale);
        // Describe supported Resource producers before capturing the complete configuration.
        // Only graph planning uses the final Resource-stage view; accepted inputs stay complete.
        DurablePlanStatus admitted = DurablePlanStatus.Planned;
        var acquisitionRefusals = new List<AcquisitionModeRefusal>();
        var resourceInputs = inputs;
        try
        {
            if (internalEffects) resourceInputs = InternalResourceStage.Structure(inputs);
            admitted = emptyStage ? DurablePlanStatus.Planned : await AdmitAsync(context, internalEffects ? resourceInputs.Providers.Declaration.Spec : spec, revisionRow!, resourceInputs, cancellationToken, acquisitionRefusals);
            var exact = !emptyStage && admitted == DurablePlanStatus.Planned
                ? await ResourceProviderDispatch.CaptureAsync(context, resourceInputs, _codecs, cancellationToken) : null;
            var producers = exact is not null
                ? await DescribeProducersAsync(context, internalEffects ? resourceInputs.Providers.Declaration.Spec : spec, resourceInputs, cancellationToken, exact) : [];
            var exports = await CaptureExportsAsync(context, environmentId, revision.Declaration, cancellationToken);
            if (exports is null) return new(DurablePlanStatus.PlanInputUnavailable);
            var exportConfigurations = await ResourceProviderDispatch.CaptureSelectionAsync(context, environmentId,
                exports.Select(ExportProviderKey), _codecs, cancellationToken);
            PreparedProviderConfiguration? SelectionProvider(ManifestLocalId resource, ApplicationExportSource? export) =>
                export is null ? exact?.GetValueOrDefault(resource)?.Configuration : exportConfigurations.GetValueOrDefault(ExportProviderKey(export));
            var metadata = new EnvironmentMetadata(environmentId, inputs.EnvironmentKey);
            if (importConfiguration is { } prepared && (prepared.Environment != inputs.EnvironmentKey ||
                !prepared.Inputs.Manifest.Equals(revision.Declaration) || !prepared.Inputs.Exports.SequenceEqual(exports) ||
                !await ConfigurationPlanningCapture.IsCurrentAsync(context, metadata, prepared.Inputs, prepared.ParameterToken, cancellationToken)))
                return new(DurablePlanStatus.PlanStale);
            (ConfigurationPlanningSnapshot? Snapshot, ProfileExpansionResult Expansion, AssignmentToken? ParameterToken) configuration;
            if (importConfiguration is { } resolved)
            {
                var bound = ConfigurationPlanningSnapshot.Bind(resolved.Inputs, _rendering, null, producers, resolved.Options, SelectionProvider);
                if (bound.Snapshot is { Exports.Count: > 0 } preparedSnapshot &&
                    !await PostgreSqlConfigurationApplicationAuthorization.HasExportUsesAsync(context, environmentId, preparedSnapshot, cancellationToken))
                    return new(DurablePlanStatus.PlanInputUnavailable);
                configuration = (bound.Snapshot, bound.Expansion, resolved.ParameterToken);
            }
            else configuration = await ConfigurationPlanningCapture.CaptureWithParameterTokenAsync(context, metadata, reference, revision.Declaration,
                cancellationToken, _rendering, producers: producers, exports: exports, provider: SelectionProvider);
            if (configuration.Snapshot is null)
            {
                var report = configuration.Expansion;
                if (admitted != DurablePlanStatus.Planned)
                {
                    // No producer inventory exists for a refused shape. Preserve configuration
                    // diagnostics before admission without reporting synthetic missing producers.
                    var errors = report.Diagnostics.Where(d => d.Code != "render.producer.unavailable").ToArray();
                    if (errors.Length == 0) return new(admitted) { AcquisitionRefusal = acquisitionRefusals.SingleOrDefault() };
                    report = new([], errors);
                }
                return new(DurablePlanStatus.ConfigurationRefused, ConfigurationReport: report);
            }
            if (admitted != DurablePlanStatus.Planned) return new(admitted) { AcquisitionRefusal = acquisitionRefusals.SingleOrDefault() };
            if (expectation is not null && (!ReconfigureSelectionToken.MatchesOwners(configuration.Snapshot, expectation.Owners) ||
                ReconfigureSelectionToken.Compute(environmentId, expectation.Deployment, expectation.AppliedGeneration, configuration.Snapshot,
                    providers.Entries.Values.Select(ReconfigureSelectionToken.From), configuration.ParameterToken) != expectation.SelectionToken))
                return new(DurablePlanStatus.PlanStale);
            inputs = inputs with { Configuration = configuration.Snapshot };
            if (!await ValidateSelectedDeliveryAsync(context, inputs, SelectionProvider, cancellationToken))
                return new(DurablePlanStatus.PlanInputUnavailable);
            if (internalEffects && !workloadUpdate && !planAdoption && !await AdmitInternalWorkloadsAsync(context, inputs, revision.ApplicationVersion.Value, handlers, cancellationToken))
                return new(DurablePlanStatus.UnsupportedShape);
        }
        catch (InvalidDataException) { return new(DurablePlanStatus.PlanInputUnavailable); }
        resourceInputs = internalEffects ? InternalResourceStage.Project(inputs) : inputs;
        if (inputs.Acquisitions.Resources.Any(x => x.Mode == ResourceAcquisitionMode.Reference) &&
            internalEffects && baseline is null && !referencePreview && !InternalResourceStage.SupportsProtectedAcquisition(inputs.Acquisitions))
            return new(DurablePlanStatus.ReferenceNotSupported);
        var resourceSpec = internalEffects ? resourceInputs.Providers.Declaration.Spec : spec;
        ReferencedCredentialRefresh.Binding? replacementBinding = null;
        if (replacement is { } candidate)
        {
            if (baseline is null || replaced is not null || baseline.AppliedGeneration != candidate.Input.Applied.Value ||
                !resourceSpec.Resources.ContainsKey(candidate.Input.Resource)) return new(DurablePlanStatus.PlanStale);
            var applied = await context.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == baseline.Id &&
                row.Generation == candidate.Input.Applied.Value, cancellationToken);
            replacementBinding = await ReferencedCredentialRefresh.BindAsync(context, applied, candidate.Input.Resource, candidate.Reference, cancellationToken);
            if (replacementBinding is null) return new(DurablePlanStatus.UnsupportedShape);
        }
        DurableOperationGraph graph;
        var refreshed = new List<PostgreSqlReuseVerificationScopes.Original>();
        var connections = new List<FrozenResourceConnection>();
        List<WorkloadReferenceRetirement>? referenceRetirements = workloadUpdate && replaced is null ? [] : null;
        List<WorkloadReferenceRetirement>? referenceReintroductions = workloadUpdate && replaced is null ? [] : null;
        try
        {
            if (emptyStage && (baseline is null || internalEffects))
            {
                var previous = baseline is null ? null : await context.DeploymentGenerations.AsNoTracking()
                    .SingleAsync(x => x.DeploymentId == baseline.Id && x.Generation == (replaced == null ? baseline.DesiredGeneration : baseline.AppliedGeneration), cancellationToken);
                graph = previous is not null && replaced is null && (previous.Inputs().Providers.Declaration.Spec.Resources.Count != 0 ||
                    DurableOperationGraphCodec.Decode(previous.GraphJson).RetainedResources.Count != 0)
                    ? await ReuseGraphAsync(context, baseline!, resourceSpec, resourceInputs, cancellationToken, referenceRetirements: referenceRetirements)
                        ?? throw new NotSupportedException()
                    : new([], baseline: previous is null ? null : new(ApplicationDeploymentId.Parse(previous.DeploymentId.ToString()), previous.Generation, previous.Fingerprint)) { Acquisitions = acquisition };
            }
            else graph = baseline is null ? await PlanGraphAsync(context, resourceSpec, resourceInputs, cancellationToken) :
                await ReuseGraphAsync(context, baseline, resourceSpec, resourceInputs, cancellationToken,
                    replaced is { InternalEffects: false } ? replaced : null, referenceRetirements, referenceReintroductions, refreshed, connections, replacementBinding)
                    ?? throw new NotSupportedException();
        }
        catch (NotSupportedException) { return new(DurablePlanStatus.UnsupportedShape); }
        catch (InvalidDataException) { return new(DurablePlanStatus.PlanInputUnavailable); }
        if (refreshed.Count > 0)
        {
            if (await verifyRefresh(refreshed, cancellationToken) != ResourceReuseValidationStatus.Confirmed)
                return new(DurablePlanStatus.PlanInputUnavailable);
            try { if (await RebindInstalledAsync(withConnections: false) is null) return new(DurablePlanStatus.PlanStale); }
            catch (InvalidDataException) { return new(DurablePlanStatus.PlanInputUnavailable); }
        }
        if (connections.Count != 0) inputs = inputs with { Configuration = inputs.Configuration!.WithConnections(connections) };
        // Observation requires exact evidence support at planning time. Provision
        // planners may be composed separately from the Host that executes the graph.
        if (graph.Nodes.FirstOrDefault(node => node.Action.Admission.Mode != ResourceAcquisitionMode.Provision &&
            !admission.Supports(node)) is { } unsupported)
            return new(unsupported.Action.Admission.Mode == ResourceAcquisitionMode.Reference
                ? DurablePlanStatus.ReferenceNotSupported : DurablePlanStatus.AdoptNotSupported);
        if (internalEffects && !referencePreview && !InternalResourceStage.IsInitialWithResources(inputs, graph) &&
            !InternalResourceStage.HasReferenceReintroductions(inputs, graph, referenceReintroductions) &&
            !((workloadUpdate || InternalResourceStage.FirstWorkloadProvision(inputs, graph, proposal: true)) &&
                replaced is null && InternalResourceStage.ProvisionedRelease(inputs, graph, proposal: true)) && (graph.Nodes.Count != 0 || graph.RetainedResources.Count != 0 ||
            graph.ReusedResources.Count != spec.Resources.Count)) return new(DurablePlanStatus.UnsupportedShape);
        DurablePlanningInputs? installed = null;
        if (mode == DeploymentAdmissionMode.Operator && internalEffects && !planAdoption &&
            !await OperatorWorkloadShapeAsync(context, row, baseline, inputs, graph, cancellationToken, unusedReplacement: replaced is not null,
                referenceRetirements: referenceRetirements, referenceReintroductions: referenceReintroductions,
                appliedInputs: value => installed = value))
            return new(DurablePlanStatus.UnsupportedShape);
        if (planAdoption)
        {
            try
            {
                var prepared = await PrepareAdoptionObservationsAsync(context, inputs, revision.ApplicationVersion.Value, handlers, cancellationToken, replacements);
                var observed = await observe(prepared, workloadMode ?? WorkloadAcquisitionMode.Create, null, cancellationToken);

                // Recheck the catalog pins in the new write transaction, in the original lock order.
                await context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({retirementGate}, 0))", cancellationToken);
                if (await context.ApplicationDeployments.AsNoTracking().AnyAsync(item =>
                    item.EnvironmentRecordId == row.EnvironmentRecordId && item.ApplicationRecordId == row.ApplicationRecordId, cancellationToken))
                    return new(DurablePlanStatus.PlanStale);
                if (!emptyStage)
                {
                    var current = await CaptureResourceProvidersAsync(context, revision.Declaration, environmentId, cancellationToken);
                    if (current.Status != DurablePlanStatus.Planned || !resourceProviders.SequenceEqual(current.Resources))
                        return new(DurablePlanStatus.PlanStale);
                }
                if (!await ValidateInternalProvidersAsync(context, inputs, cancellationToken))
                    return new(DurablePlanStatus.PlanStale);
                var frozen = inputs.Configuration!;
                var exports = await CaptureExportsAsync(context, environmentId, frozen.Manifest, cancellationToken);
                if (exports is null || !frozen.Exports.SequenceEqual(exports)) return new(DurablePlanStatus.PlanStale);
                var configuration = await ConfigurationPlanningCapture.CaptureAsync(context,
                    new(environmentId, inputs.EnvironmentKey), reference, frozen.Manifest, cancellationToken, _rendering,
                    frozen.RenderPins, exports: exports);
                if (configuration.Snapshot is null || !configuration.Snapshot.Equals(frozen))
                    return new(DurablePlanStatus.PlanStale);

                if (observed.Length != prepared.Length || observed.Where((item, index) =>
                    prepared[index].Context.Subject is not ProviderInput.Workload subject ||
                    item.Member.Component != subject.Component.Value || item.Member.Workload != subject.Id.Value ||
                    item.Member.Provider != Guid.Parse(prepared[index].Context.Provider.Instance.ToString()) ||
                    item.Member.Configuration != prepared[index].Context.Provider.Configuration.Value ||
                    item.Member.Objects.Any(target => target.Action == AdoptionObjectAction.Update ||
                        workloadMode is null or WorkloadAcquisitionMode.Create && target.Action != AdoptionObjectAction.Create)).Any())
                    return new(DurablePlanStatus.PlanInputUnavailable);
                acquisition = new(acquisition.Resources, new(observed.Select(item => item.Member).ToArray()));
                inputs = inputs with { Acquisitions = acquisition };
                graph = graph.WithAdoption(observed.Select(item => item.Proof), acquisition);
                if (referencePreview && !InternalResourceStage.IsInitialReferenceAdoptionPreview(inputs, graph))
                    return new(DurablePlanStatus.UnsupportedShape);
                if (handlers?.Any(x => x.AdoptionEffectRole == "target") == true)
                {
                    var selected = await SelectInternalDocumentsAsync(context, inputs, revision.ApplicationVersion.Value, handlers, cancellationToken, graph);
                    graph = graph.WithRetirement(await InitialRetirementAuthority.CaptureAsync(context, inputs, graph, null, selected, cancellationToken));
                }
            }
            catch (ReplacementInputRefusedException error) when (replacements.Contains(error.Difference.Subject))
            { return new(DurablePlanStatus.PlanInputUnavailable) { ReplacementInput = error.Difference }; }
            catch (WorkloadUpdateRefusedException error) when (error.Reason == WorkloadUpdateRefusal.ImmutableSelectorMismatch)
            { return new(DurablePlanStatus.PlanInputUnavailable) { UpdateRefusal = error.Reason }; }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException)
            { return new(DurablePlanStatus.PlanInputUnavailable); }
        }
        else if (internalEffects)
        {
            try
            {
                ReleaseSelection? release = null;
                if (workloadUpdate && replaced is null && installed is not null &&
                    !installed.Providers.Entries.Keys.OfType<ProviderInput.Workload>().ToHashSet()
                        .SetEquals(inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>()))
                {
                    if (replacements.Length != 0 || expectation is not null || replacement is not null)
                        return new(DurablePlanStatus.UnsupportedShape);
                    var before = await ReadReleaseRosterAsync(context, baseline!, inputs, graph, cancellationToken);
                    var selection = workloadMode ?? WorkloadAcquisitionMode.Create;
                    var removals = new List<InternalDurableActions.RemovalProbe>();
                    _ = await InternalDurableActions.ReadRemovalFactsAsync(context, before.Applied,
                        before.Composition.Removed, handlers, _codecs, cancellationToken, removals);
                    ObservedWorkloadAcquisition[] additions;
                    {
                        var probes = await PrepareAdoptionObservationsAsync(context, inputs, revision.ApplicationVersion.Value,
                            handlers, cancellationToken, [], composition: before.Composition);
                        additions = await observe(probes, selection, removals, cancellationToken);
                        var rebound = await RebindInstalledAsync(withConnections: true);
                        if (rebound is null) return new(DurablePlanStatus.PlanStale);
                        var after = await ReadReleaseRosterAsync(context, rebound, inputs, graph, cancellationToken);
                        if (after.Roster.Anchor.Id != before.Roster.Anchor.Id ||
                            after.Roster.Anchor.EvidenceFingerprint != before.Roster.Anchor.EvidenceFingerprint ||
                            !after.Roster.Managed.Select(x => x.Id).ToHashSet().SetEquals(before.Roster.Managed.Select(x => x.Id)))
                            return new(DurablePlanStatus.PlanStale);
                        before = after;
                        baseline = rebound;
                    }
                    var reboundProbes = new List<InternalDurableActions.RemovalProbe>();
                    var facts = await InternalDurableActions.ReadRemovalFactsAsync(context, before.Applied,
                        before.Composition.Removed, handlers, _codecs, cancellationToken, reboundProbes);
                    if (removals.Count != reboundProbes.Count || removals.Any(item =>
                        !reboundProbes.Any(other => item.Context.ManagedIdentity == other.Context.ManagedIdentity &&
                            item.Context.Key == other.Context.Key && item.Context.Marker == other.Context.Marker &&
                            item.Context.Configuration.PayloadJson == other.Context.Configuration.PayloadJson &&
                            item.Maintenance == other.Maintenance && item.Facts.SequenceEqual(other.Facts))))
                        return new(DurablePlanStatus.PlanStale);
                    release = new(before.Composition, before.Roster.Managed, inputs, additions, selection)
                    {
                        Removals = facts,
                        Observations = removals.ToDictionary(x => x.Context.ManagedIdentity,
                            x => x.Result ?? throw new InvalidDataException("Retirement observation unavailable."))
                    };
                }
                var selected = await SelectInternalDocumentsAsync(context, inputs, revision.ApplicationVersion.Value, handlers,
                    cancellationToken, graph, release: release);
                if (workloadUpdate)
                {
                    var prepared = new List<CompanionPlanningObservation>();
                    var inventory = await CaptureWorkloadUpdateCoreAsync(context, baseline!, inputs, graph, revision.ApplicationVersion.Value, handlers, selected,
                        cancellationToken, replaced?.Generation, referenceRetirements, referenceReintroductions, prepared, release);
                    if (prepared.Count > 0)
                    {
                        var observed = await observeCompanions(prepared.ToArray(), inputs, revision.ApplicationVersion.Value, workloadMode ?? WorkloadAcquisitionMode.Create, cancellationToken);
                        var members = inventory.Document.Members.Select(member =>
                        {
                            var index = prepared.FindIndex(item => item.Context.ManagedIdentity == member.ManagedIdentity);
                            return index < 0 || prepared[index].Updates.Length == 0 ? member : member with { CompanionUpdates = observed[index] };
                        }).ToArray();
                        inventory = new(inventory.Document with { Members = members });
                        var currentOwner = await RebindInstalledAsync(withConnections: true);
                        if (currentOwner is null) return new(DurablePlanStatus.PlanStale);
                        var candidateGraph = graph.WithWorkloadUpdate(inventory);
                        var currentInventory = inventory.Document.Release is not null
                            ? (await RecaptureReleaseAsync(context, inputs, revision.ApplicationVersion.Value, handlers, candidateGraph, cancellationToken)).Inventory
                            : await CaptureWorkloadUpdateAsync(context, currentOwner, inputs, candidateGraph, revision.ApplicationVersion.Value, handlers,
                                selected, cancellationToken, replaced?.Generation, referenceRetirements, referenceReintroductions);
                        if (currentInventory.Fingerprint != inventory.Fingerprint) return new(DurablePlanStatus.PlanStale);
                    }
                    graph = graph.WithWorkloadUpdate(inventory);
                    if (!CanReviewRelease(inputs, graph, revision, cancellationToken))
                        return new(DurablePlanStatus.PlanInputUnavailable);
                }
                else graph = graph.WithRetirement(await InitialRetirementAuthority.CaptureAsync(context, inputs, graph, baseline, selected, cancellationToken));
            }
            catch (WorkloadUpdateRefusedException error) { return new(DurablePlanStatus.UnsupportedShape) { UpdateRefusal = error.Reason }; }
            catch (InvalidDataException) { return new(DurablePlanStatus.PlanInputUnavailable); }
        }
        return await StorePlanAsync(context, row, inputs, graph, internalEffects, actorId,
            replaced?.Fingerprint, cancellationToken);
        // Both read-only Provider paths release catalog locks and must rebind the same
        // desired/Applied owner, exact Provider pins, configuration and Resource graph.
        async Task<ApplicationDeploymentRow?> RebindInstalledAsync(bool withConnections)
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({retirementGate}, 0))", cancellationToken);
            if (workloadUpdate)
                await context.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM application_deployments WHERE id = {baseline!.Id} FOR SHARE", cancellationToken);
            var currentOwner = await context.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(item => item.Id == baseline!.Id, cancellationToken);
            if (currentOwner is null || !Matches(row, currentOwner) || currentOwner.AppliedGeneration != baseline!.AppliedGeneration ||
                currentOwner.DesiredGeneration != baseline.DesiredGeneration || !withConnections && currentOwner.DesiredGeneration != currentOwner.AppliedGeneration ||
                internalEffects && !await ValidateInternalProvidersAsync(context, inputs, cancellationToken)) return null;
            if (!emptyStage)
            {
                var current = await CaptureResourceProvidersAsync(context, revision.Declaration, environmentId, cancellationToken);
                if (current.Status != DurablePlanStatus.Planned || !resourceProviders.SequenceEqual(current.Resources)) return null;
            }
            var frozen = inputs.Configuration!;
            var exports = await CaptureExportsAsync(context, environmentId, frozen.Manifest, cancellationToken);
            if (exports is null || !frozen.Exports.SequenceEqual(exports)) return null;
            var configuration = await ConfigurationPlanningCapture.CaptureWithParameterTokenAsync(context,
                new(environmentId, inputs.EnvironmentKey), reference, frozen.Manifest, cancellationToken, _rendering,
                frozen.RenderPins, exports: exports);
            if (configuration.Snapshot is null || !(withConnections && connections.Count != 0 ? configuration.Snapshot.WithConnections(connections) : configuration.Snapshot).Equals(frozen) ||
                expectation is not null && ReconfigureSelectionToken.Compute(environmentId, expectation.Deployment, expectation.AppliedGeneration, configuration.Snapshot,
                    providers.Entries.Values.Select(ReconfigureSelectionToken.From), configuration.ParameterToken) != expectation.SelectionToken) return null;
            if (emptyStage && graph.RetainedResources.Count == 0 && referenceRetirements is not { Count: > 0 }) return currentOwner;
            referenceRetirements?.Clear();
            referenceReintroductions?.Clear();
            if (replacement is { } requested)
            {
                var applied = await context.DeploymentGenerations.AsNoTracking().SingleAsync(item => item.DeploymentId == currentOwner.Id &&
                    item.Generation == requested.Input.Applied.Value, cancellationToken);
                if (await ReferencedCredentialRefresh.BindAsync(context, applied, requested.Input.Resource, requested.Reference, cancellationToken) != replacementBinding) return null;
            }
            var currentConnections = new List<FrozenResourceConnection>();
            var currentGraph = await ReuseGraphAsync(context, currentOwner, resourceSpec, resourceInputs, cancellationToken,
                referenceRetirements: referenceRetirements, referenceReintroductions: referenceReintroductions, capturedConnections: currentConnections,
                replacement: replacementBinding);
            return currentGraph?.Equals(graph) == true && currentConnections.SequenceEqual(connections) ? currentOwner : null;
        }
    }

    private async Task<DurablePlanResult> StorePlanAsync(ManifestCatalogDbContext context, DeploymentPlanningProposal row,
        DurablePlanningInputs inputs, DurableOperationGraph graph, bool internalEffects, string actorId,
        string? replacementFingerprint, CancellationToken cancellationToken)
    {
        var id = DeploymentPlanId.New();
        var createdAt = clock.GetUtcNow();
        var planRow = new DurablePlanRow
        {
            InternalEffects = internalEffects,
            Id = Guid.Parse(id.ToString()),
            DirectExpectedGeneration = row.ExpectedGeneration ?? 0,
            DirectReplacementFingerprint = replacementFingerprint,
            EnvironmentRecordId = row.EnvironmentRecordId,
            EnvironmentKey = inputs.EnvironmentKey.Value,
            ApplicationRecordId = row.ApplicationRecordId,
            RevisionNumber = row.RevisionNumber,
            SnapshotFormatVersion = DurableInputStorage.Version,
            ProviderInputsJson = ExactProviderResolutionSetCodec.Encode(inputs.Providers),
            GraphJson = DurableOperationGraphCodec.Encode(graph),
            ConfigurationJson = ConfigurationPlanningSnapshotCodec.Encode(inputs.Configuration!),
            Fingerprint = DurableOperationGraphCodec.Fingerprint(inputs, graph),
            CreatedAt = createdAt,
            ExpiresAt = createdAt.Add(Lifetime),
            ActorId = actorId
        };
        context.DurablePlans.Add(planRow);
        if (internalEffects) foreach (var exact in inputs.Providers.Entries.Values)
        {
            var subject = exact.Input switch { ProviderInput.Workload w => "Workload/" + w.Component.Value + "/" + w.Id.Value, ProviderInput.Resource r => "Resource/" + r.Id.Value, _ => throw new InvalidDataException() };
            context.InternalPlanInputs.Add(new() { PlanId = planRow.Id, Subject = subject, ProviderId = Guid.Parse(exact.Instance.ToString()), ConfigurationRevision = exact.Configuration.Value, PlacementId = exact.Placement is { } placement ? InternalPlacementInput.Decode(placement).Id : null });
        }
        await context.SaveChangesAsync(cancellationToken);
        return new(DurablePlanStatus.Planned, ToPlan(planRow));
    }

    public async ValueTask<DurablePlan?> FindPlanAsync(DeploymentPlanId id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await context.DurablePlans.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == Guid.Parse(id.ToString()), cancellationToken);
        return row is null ? null : ToPlan(row);
    }

    public async ValueTask<DurablePlanCurrentStatus> CheckPlanAsync(DeploymentPlanId id,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        DurablePlan? plan;
        try { plan = await FindPlanAsync(id, cancellationToken); }
        catch (InvalidDataException) { return DurablePlanCurrentStatus.PlanInputUnavailable; }
        if (plan is null) return DurablePlanCurrentStatus.PlanNotFound;
        if (clock.GetUtcNow() >= plan.ExpiresAt) return DurablePlanCurrentStatus.Expired;
        (DurablePlanStatus Status, DurablePlanningInputs? Inputs) result;
        try { result = await CreateCurrentInputsAsync(plan, cancellationToken); }
        catch (InvalidDataException) { return DurablePlanCurrentStatus.PlanInputUnavailable; }
        if (result.Status == DurablePlanStatus.PlanStale) return DurablePlanCurrentStatus.PlanStale;
        if (result.Status != DurablePlanStatus.Planned || result.Inputs is null)
            return DurablePlanCurrentStatus.PlanInputUnavailable;
        if (result.Inputs != plan.Inputs || DurableOperationGraphCodec.Fingerprint(result.Inputs, plan.Graph) != plan.Fingerprint)
            return DurablePlanCurrentStatus.PlanStale;
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        if (plan.Inputs.Acquisitions.Resources.Any(x => x.GroupId is not null) &&
            await ReadPrivateCandidateOwnersAsync(context, Guid.Parse(plan.Id.ToString()), plan.Inputs, plan.Graph, cancellationToken) is null)
            return DurablePlanCurrentStatus.PlanInputUnavailable;
        var manifest = await revisions.FindAsync(plan.Inputs.Revision, cancellationToken);
        try
        {
            return manifest is not null &&
                await ValidateGraphAsync(context, manifest.Declaration.Spec, plan.Inputs, plan.Graph, cancellationToken,
                    DirectPlanProposal(plan))
                ? DurablePlanCurrentStatus.Current : plan.Graph.Baseline is null ? DurablePlanCurrentStatus.PlanInputUnavailable : DurablePlanCurrentStatus.PlanStale;
        }
        catch (InvalidDataException) { return DurablePlanCurrentStatus.PlanInputUnavailable; }
    }

    private async ValueTask<(DurablePlanStatus Status, DurablePlanningInputs? Inputs)> CreateCurrentInputsAsync(
        DurablePlan plan, CancellationToken cancellationToken)
    {
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var row = DirectPlanProposal(plan);
        var baseline = await context.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(item =>
            item.EnvironmentRecordId == row.EnvironmentRecordId &&
            item.ApplicationRecordId == row.ApplicationRecordId, cancellationToken);
        if (!Matches(row, baseline)) return (DurablePlanStatus.PlanStale, null);
        if (await HasWorkloadBaselineAsync(context, baseline, cancellationToken))
            return (DurablePlanStatus.UnsupportedShape, null);
        if (baseline is not null && baseline.AppliedGeneration != baseline.DesiredGeneration)
        {
            await DurableAggregateCompletion.LockAsync(context, baseline.Id, cancellationToken);
            baseline = await context.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == baseline.Id, cancellationToken);
            var saved = await context.DurablePlans.AsNoTracking().SingleAsync(x => x.Id == Guid.Parse(plan.Id.ToString()), cancellationToken);
            var replaced = await AcquisitionCorrectionRules.CaptureDirectReplacementAsync(context, baseline, row, cancellationToken) ??
                await AcquisitionCorrectionRules.CaptureMixedDirectReplacementAsync(context, baseline, row, cancellationToken);
            if (replaced is null || saved.DirectReplacementFingerprint != replaced.Fingerprint)
                return (DurablePlanStatus.PlanStale, null);
            if (baseline.AppliedGeneration is null) baseline = null;
        }
        if (baseline is not null && !await HasAppliedBaselineProofAsync(context, baseline.Id, baseline.AppliedGeneration!.Value, cancellationToken))
            return (DurablePlanStatus.PlanInputUnavailable, null);
        var revision = ManifestRevisionRef.Create(ApplicationRecordId.Parse(row.ApplicationRecordId.ToString()),
            ManifestRevisionNumber.Create(row.RevisionNumber));
        var manifest = await revisions.FindAsync(revision, cancellationToken);
        if (manifest is null) return (DurablePlanStatus.RevisionNotFound, null);
        var spec = manifest.Declaration.Spec;
        var configurationOnly = DurableActionAdmission.SupportsExportConfigurationOnly(spec, baseline is not null);
        if (!configurationOnly && !DurableActionAdmission.SupportsPilotShape(spec))
            return (DurablePlanStatus.UnsupportedShape, null);
        var environment = await context.Environments.AsNoTracking().SingleOrDefaultAsync(item => item.Id == row.EnvironmentRecordId, cancellationToken);
        if (environment is null) return (DurablePlanStatus.PlanStale, null);
        var environmentId = EnvironmentRecordId.Parse(row.EnvironmentRecordId.ToString());
        var acquisitions = ResourceAcquisitionIntentCodec.Decode(row.AcquisitionIntentJson ?? throw new InvalidDataException());
        var capturedProviders = configurationOnly ? (Status: DurablePlanStatus.Planned, Resources: Array.Empty<ExactProviderResolution>(), Revision: (ProviderConfigurationRevisionRow?)null) :
            await CaptureResourceProvidersAsync(context, manifest.Declaration, environmentId, cancellationToken);
        if (capturedProviders.Status != DurablePlanStatus.Planned) return (capturedProviders.Status, null);
        var providerRevision = capturedProviders.Revision!;
        var inputs = new DurablePlanningInputs(environmentId, EnvironmentId.Create(environment.EnvironmentId), revision,
            new(manifest.Declaration, environmentId, capturedProviders.Resources))
        { Acquisitions = acquisitions };
        var frozen = plan.Inputs.Configuration ?? throw new InvalidDataException();
        if (!manifest.Declaration.Equals(frozen.Manifest)) return (DurablePlanStatus.PlanInputUnavailable, null);
        if (!inputs.Providers.Equals(plan.Inputs.Providers)) return (DurablePlanStatus.Planned, inputs with { Configuration = frozen });
        var scopes = await ConfigurationPlanningCapture.ReadScopesAsync(context,
            new(environmentId, inputs.EnvironmentKey), frozen.Manifest, cancellationToken);
        if (!ConfigurationPlanningCapture.SameScopes(scopes, frozen.Scopes)) return (DurablePlanStatus.Planned, inputs);
        if (!manifest.Declaration.Equals(frozen.Manifest)) return (DurablePlanStatus.PlanInputUnavailable, null);
        if (frozen.RenderPins.Any(p => !_rendering.Supports(p))) return (DurablePlanStatus.PlanInputUnavailable, null);
        var exports = await CaptureExportsAsync(context, environmentId, manifest.Declaration, cancellationToken);
        if (exports is null || !frozen.Exports.SequenceEqual(exports)) return (DurablePlanStatus.PlanStale, null);
        var captured = await ConfigurationPlanningCapture.CaptureAsync(context,
            new(environmentId, inputs.EnvironmentKey), revision, manifest.Declaration, cancellationToken, _rendering, frozen.RenderPins, exports: exports);
        if (ConfigurationPlanningCapture.ParametersChanged(frozen.Parameters, captured.Snapshot, captured.Expansion))
            return (DurablePlanStatus.Planned, inputs);
        if (captured.Snapshot?.WithConnections(frozen.Connections).Equals(frozen) != true) return (DurablePlanStatus.PlanInputUnavailable, null);
        inputs = inputs with { Configuration = frozen };
        var admitted = configurationOnly ? DurablePlanStatus.Planned :
            await AdmitAsync(context, spec, providerRevision, inputs, cancellationToken);
        return (admitted, admitted == DurablePlanStatus.Planned ? inputs : null);
    }

    internal static async Task<ProtectedCredentialOwnerRow[]?> ReadPrivateCandidateOwnersAsync(ManifestCatalogDbContext db, Guid plan,
        DurablePlanningInputs inputs, DurableOperationGraph graph, CancellationToken token)
    {
        var resources = graph.Nodes.Where(x => inputs.Acquisitions.Resource(x.ResourceId).GroupId is not null)
            .Select(x => x.ResourceId).ToHashSet();
        var groups = inputs.Acquisitions.Resources.Where(x => resources.Contains(x.Resource)).GroupBy(x => x.GroupId).ToArray();
        var exactGroups = await db.DirectPlanImportGroups.AsNoTracking().Where(x => x.Plan == plan).ToArrayAsync(token);
        var count = await db.ProtectedApplicationCredentials.AsNoTracking().CountAsync(x => x.CandidatePlan == plan, token);
        FrozenResourceConnection? replacement;
        try { replacement = await ReferencedCredentialRefresh.FindNewAsync(db, inputs, graph, token); }
        catch (InvalidDataException) { return null; }
        if (exactGroups.Length != groups.Length || count != exactGroups.Count(x => x.CredentialResource is not null) + (replacement is null ? 0 : 1) ||
            replacement is not null && !await ReferencedCredentialRefresh.IsCandidateAsync(db, plan, inputs, replacement, token)) return null;
        var environment = Guid.Parse(inputs.Environment.ToString());
        var application = Guid.Parse(inputs.Revision.ApplicationRecordId.ToString());
        var owners = new List<ProtectedCredentialOwnerRow>(count);
        foreach (var group in groups)
        {
            if (group.Key is not { } groupId || exactGroups.SingleOrDefault(x => x.Group == groupId) is not { } exact) return null;
            var members = ResourceObservationInputsCodec.DecodePrepared(exact.Input, out var slot);
            if (members is null || !members.Equals(new ResourceObservationInputs(group.Select(x => new ResourceObservationMemberInput(x.Resource, x.Input!, x.Credential)))))
                return null;
            var protectedMembers = group.Where(x => x.Credential is not null).ToArray();
            if (exact.CredentiallessFormat is { Length: > 0 } && exact.CredentialResource is null && protectedMembers.Length == 0 && slot is null) continue;
            if (exact.CredentiallessFormat is not null || protectedMembers.Length != 1 || protectedMembers[0].Resource.Value != exact.CredentialResource)
                return null;
            var member = protectedMembers[0];
            var reference = member.Credential!;
            var candidate = await ReadRequestCredentialAsync(db, reference.Id, token);
            if (candidate is null || candidate.CandidatePlan != plan || candidate.Request != groupId ||
                candidate.Environment != environment || candidate.Application != application || candidate.Resource != member.Resource.Value ||
                candidate.Secret != Guid.Parse(reference.Reference.SecretId.ToString()) ||
                candidate.Version != Guid.Parse(reference.Reference.SecretVersionId.ToString()) ||
                slot is not null && (slot == ReferencedCredentialRefresh.CandidateSlot || slot != candidate.InputSlot) ||
                candidate.ConfirmedReceipt is null && slot is null) return null;
            owners.Add(new() { Environment = environment, Application = application, Resource = candidate.Resource, Stage = candidate.Id, Request = groupId });
        }
        return owners.ToArray();
    }

    internal static DeploymentPlanningProposal DirectPlanProposal(DurablePlan plan)
    {
        if (plan.Precondition is null)
            throw new InvalidDataException("Direct Plan proposal is inconsistent.");
        var pending = plan.Graph.WorkloadUpdate?.Document.SupersededIncomplete;
        var previousDesired = pending is null ? null : plan.Graph.WorkloadUpdate!.Document.ReplacedDesiredGeneration;
        var installation = pending is null ? (Guid?)null : plan.Graph.WorkloadUpdate!.Document.Deployment;
        if (previousDesired is not null && (plan.Precondition is not DeploymentPrecondition.ExpectedGeneration expected || expected.Generation.Value != previousDesired))
            throw new InvalidDataException("Direct corrective generation does not match the Plan.");
        return new()
        {
            CorrectiveIntent = previousDesired is null ? null : new(
                ApplicationDeploymentId.Parse(installation!.Value.ToString()), DeploymentGeneration.Create(previousDesired.Value)),
            EnvironmentRecordId = Guid.Parse(plan.Inputs.Environment.ToString()),
            ApplicationRecordId = Guid.Parse(plan.Inputs.Revision.ApplicationRecordId.ToString()),
            RevisionNumber = plan.Inputs.Revision.RevisionNumber.Value,
            ExpectedAbsence = plan.Precondition is DeploymentPrecondition.ExpectedAbsence,
            ExpectedGeneration = (plan.Precondition as DeploymentPrecondition.ExpectedGeneration)?.Generation.Value,
            AcquisitionIntentJson = ResourceAcquisitionIntentCodec.Encode(plan.Inputs.Acquisitions),
            CreatedAt = plan.CreatedAt,
            ActorId = plan.ActorId
        };
    }

    internal bool SupportsRendering(ConfigurationPlanningSnapshot snapshot) => snapshot.RenderPins.All(_rendering.Supports);

    // The caller owns the context and transaction. Commit passes its already-loaded exact
    // revision, retaining its row/advisory locks through all admission and persistence.
    internal async Task<DurablePlanStatus> AdmitAsync(ManifestCatalogDbContext context,
        NormalizedManifestSpec spec, ProviderConfigurationRevisionRow revision, DurablePlanningInputs inputs,
        CancellationToken cancellationToken, List<AcquisitionModeRefusal>? refusals = null)
    {
        try
        {
            var keys = await ResourceProviderDispatch.CaptureKeysAsync(context, inputs, cancellationToken);
            var imported = (await AcquiredGroupProducersAsync(context, inputs, cancellationToken)).Select(x => x.ResourceId).ToHashSet();
            var support = admission.PlanningSupportStatus(spec, keys.Values.First(), inputs, imported, keys, refusals);
            if (support != DurablePlanStatus.Planned) return support;
            var exact = await ResourceProviderDispatch.CaptureAsync(context, inputs, _codecs, cancellationToken);
            var representative = exact.Values.First();
            return admission.Admit(spec, representative.Provider, inputs, representative.Configuration, imported, exact);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        { return DurablePlanStatus.ProviderRevisionUnavailable; }
    }

    internal async Task<bool> CodecAvailableAsync(ManifestCatalogDbContext context,
        ProviderConfigurationRevisionRow revision, CancellationToken cancellationToken)
    {
        var instance = await context.ProviderInstances.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == revision.ProviderInstanceId && item.EnvironmentRecordId == revision.EnvironmentRecordId,
            cancellationToken);
        if (instance is null) return false;
        var matches = _codecs.Where(item => item.ProviderKindId == instance.ProviderKindId &&
            item.ShapeId == revision.ConfigurationShapeId && item.PayloadFormatVersion == revision.PayloadFormatVersion)
            .Take(2).ToArray();
        if (matches.Length != 1) return false;
        var codec = matches[0];
        var references = await context.ProviderRevisionSecretRefs.AsNoTracking().Where(item =>
            item.ProviderInstanceId == revision.ProviderInstanceId && item.RevisionNumber == revision.RevisionNumber)
            .ToListAsync(cancellationToken);
        try
        {
            var prepared = codec.Encode(codec.Decode(revision.PayloadJson));
            return prepared.ProviderKindId == instance.ProviderKindId &&
                prepared.ShapeId == revision.ConfigurationShapeId &&
                prepared.PayloadFormatVersion == revision.PayloadFormatVersion &&
                prepared.ImplementationId == revision.ImplementationId &&
                prepared.PayloadJson == revision.PayloadJson &&
                prepared.SecretReferences.Count == references.Count &&
                prepared.SecretReferences.All(reference => references.Any(item => item.Slot == reference.Slot &&
                    item.SecretId == Guid.Parse(reference.Reference.SecretId.ToString()) &&
                    item.SecretVersionId == Guid.Parse(reference.Reference.SecretVersionId.ToString())));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException or FormatException or System.Text.Json.JsonException)
        { return false; }
    }

    internal static DurablePlan ToPlan(DurablePlanRow row)
    {
        var inputs = row.Inputs();
        var graph = DurableOperationGraphCodec.Decode(row.GraphJson);
        if (DurableOperationGraphCodec.Fingerprint(inputs, graph) != row.Fingerprint) throw new InvalidDataException("Planning snapshot is inconsistent.");
        return new(DeploymentPlanId.Parse(row.Id.ToString()), inputs, row.Fingerprint, row.CreatedAt, row.ExpiresAt, row.ActorId)
        {
            Graph = graph,
            Precondition = row.DirectExpectedGeneration switch
            {
                0 => new DeploymentPrecondition.ExpectedAbsence(),
                long value when value > 0 => new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(value)),
                _ => throw new InvalidDataException("Planning precondition is inconsistent.")
            }
        };
    }

    private PreparedProviderConfiguration PreparedConfiguration(string kind, ProviderConfigurationRevisionRow revision)
    {
        var matches = _codecs.Where(c => c.ProviderKindId == kind && c.ShapeId == revision.ConfigurationShapeId &&
            c.PayloadFormatVersion == revision.PayloadFormatVersion).Take(2).ToArray();
        if (matches.Length != 1) throw new InvalidDataException("Provider codec unavailable.");
        return matches[0].Encode(matches[0].Decode(revision.PayloadJson));
    }

    private static (Guid Provider, long Revision) ExportProviderKey(ApplicationExportSource export) =>
        (Guid.Parse(export.Delivery.Provider.ToString()), export.Delivery.Revision.Value);

    private async Task<bool> ValidateSelectedDeliveryAsync(ManifestCatalogDbContext db, DurablePlanningInputs inputs,
        Func<ManifestLocalId, ApplicationExportSource?, PreparedProviderConfiguration?> provider, CancellationToken token)
    {
        var scopes = new List<SharedCredentialScope>();
        var snapshot = inputs.Configuration!;
        foreach (var pin in snapshot.RenderPins.Where(pin => pin.SharedDeliveryFacts is not null))
        {
            var request = snapshot.Layouts.Single(layout => layout.Component == pin.Component).BindingRequests[pin.Request];
            var export = snapshot.ExportFor(request.Binding.Target);
            var configuration = provider(pin.ResourceLocalId, export);
            if (configuration is null || !_rendering.MatchesProviderFacts(pin, configuration)) return false;
            if (export is not null) continue; // existing exact export use check owns its separate authority.
            var selected = inputs.Providers.Resource(pin.ResourceLocalId);
            foreach (var slot in pin.SharedApplicationDeliverySlots)
            {
                var matches = configuration.SecretReferences.Where(reference => reference.Slot == slot &&
                    reference.SharedUse == SharedCredentialUse.ApplicationDelivery).Take(2).ToArray();
                if (matches is not [var reference]) return false;
                scopes.Add(new(inputs.Environment, selected.Instance, selected.Configuration, slot, SharedCredentialUse.ApplicationDelivery, reference.Reference));
            }
        }
        return await PostgreSqlConfigurationApplicationAuthorization.HasExactUsesAsync(db, inputs.Environment, scopes, token);
    }

    internal async Task<bool> ValidateGraphAsync(ManifestCatalogDbContext context, NormalizedManifestSpec spec,
        DurablePlanningInputs inputs, DurableOperationGraph graph, CancellationToken token, DeploymentPlanningProposal? directProposal = null)
    {
        var exact = spec.Resources.Count == 0 ? null : await ResourceProviderDispatch.CaptureAsync(context, inputs, _codecs, token);
        var producers = exact is null ? [] : await DescribeProducersAsync(context, spec, inputs, token, exact);
        if (inputs.Configuration is not { } configuration) return false;
        if (configuration.RenderPins.Any(pin => pin.SharedDeliveryFacts is not null))
        {
            var exportConfigurations = await ResourceProviderDispatch.CaptureSelectionAsync(context, inputs.Environment,
                configuration.Exports.Select(ExportProviderKey), _codecs, token);
            if (!await ValidateSelectedDeliveryAsync(context, inputs, (resource, export) => export is null
                ? exact?.GetValueOrDefault(resource)?.Configuration : exportConfigurations.GetValueOrDefault(ExportProviderKey(export)), token)) return false;
        }
        foreach (var pin in configuration.RenderPins)
        {
            var layout = configuration.Layouts.SingleOrDefault(x => x.Component == pin.Component);
            if (layout is null || pin.Request < 0 || pin.Request >= layout.BindingRequests.Count) return false;
            var request = layout.BindingRequests[pin.Request];
            if (request.Binding.Target is NormalizedApplicationExportTarget target)
            {
                if (configuration.Exports.Where(source => source.Matches(target)).Take(2).ToArray() is not [var export])
                    return false;
                // The caller recaptures current export authority separately. The frozen
                // pin must identify that source even if the consumer has a same-named Resource.
                ConfigurationRenderPinCodec.ValidateFrozen(pin, request, spec, export);
                continue;
            }

            if (request.Binding.Target is not NormalizedLocalResourceTarget ||
                producers.Count(n => n.ResourceId == pin.ResourceLocalId && n.Action == pin.ProducerAction) != 1 ||
                !producers.Any(n => n.ResourceId == pin.ResourceLocalId && n.Action == pin.ProducerAction && n.Id == pin.Producer))
                return false;
        }
        if (graph.Baseline is { } baseline)
        {
            var owner = await context.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == Guid.Parse(baseline.Deployment.ToString()), token);
            if (graph.HasIncompleteSupersession)
            {
                var expectedDesired = graph.WorkloadUpdate!.Document.ReplacedDesiredGeneration!.Value;
                var lastApplied = graph.WorkloadUpdate?.Document.Applied?.Generation;
                var originalFingerprint = graph.IncompleteSupersession!.Fingerprint;
                return owner is not null && owner.EnvironmentRecordId == Guid.Parse(inputs.Environment.ToString()) &&
                    owner.ApplicationRecordId == Guid.Parse(inputs.Revision.ApplicationRecordId.ToString()) && owner.DesiredGeneration == expectedDesired &&
                    owner.AppliedGeneration == lastApplied && baseline.Generation == expectedDesired && baseline.Fingerprint == originalFingerprint &&
                    graph.Nodes.Count == 0 && graph.RetainedResources.Count == 0 && graph.ReusedResources.Count == spec.Resources.Count &&
                    !graph.ReusedResources.Any(x => x.Reintroduced) && await ResourceContinuity.ValidateAsync(context, owner.Id, graph, token);
            }
            if (owner is null || owner.EnvironmentRecordId != Guid.Parse(inputs.Environment.ToString()) ||
                owner.ApplicationRecordId != Guid.Parse(inputs.Revision.ApplicationRecordId.ToString()) || owner.AppliedGeneration != baseline.Generation)
                return false;
            var replaced = owner.DesiredGeneration != baseline.Generation && directProposal is not null
                ? await AcquisitionCorrectionRules.CaptureMixedDirectReplacementAsync(context, owner, directProposal, token) : null;
            var transition = graph.WorkloadUpdate?.Document;
            List<WorkloadReferenceRetirement>? capturedRetirements = transition?.ReferenceRetirements is null ? null : [];
            List<WorkloadReferenceRetirement>? capturedReintroductions = transition?.ReferenceReintroductions is null ? null : [];
            return (owner.DesiredGeneration == baseline.Generation || replaced is not null) &&
                (await ReuseGraphAsync(context, owner, spec, inputs, token, replaced, capturedRetirements, capturedReintroductions))?.Equals(
                    new DurableOperationGraph(graph.Nodes, graph.ReusedResources, graph.Baseline, graph.RetainedResources)
                    { Acquisitions = graph.Acquisitions, ObservationGroups = graph.ObservationGroups }) == true &&
                (capturedRetirements is null || capturedRetirements.SequenceEqual(transition!.ReferenceRetirements!)) &&
                (capturedReintroductions is null || capturedReintroductions.SequenceEqual(transition!.ReferenceReintroductions!));
        }
        if (exact is null) return DurableActionAdmission.IsResourceFreeStage(inputs, graph);
        var representative = exact.Values.First();
        return admission.ValidateGraph(spec, representative.Provider, inputs, representative.Configuration, graph, exact);
    }

    internal static bool Matches(DeploymentPlanningProposal change, ApplicationDeploymentRow? actual) =>
        change.ExpectedAbsence ? change.ExpectedGeneration is null && actual is null :
        change.ExpectedGeneration is > 0 && actual?.DesiredGeneration == change.ExpectedGeneration;

    internal async Task<DurableOperationGraph?> ReuseGraphAsync(ManifestCatalogDbContext db, ApplicationDeploymentRow owner,
        NormalizedManifestSpec target, DurablePlanningInputs inputs, CancellationToken token,
        DeploymentGenerationRow? replaced = null, List<WorkloadReferenceRetirement>? referenceRetirements = null,
        List<WorkloadReferenceRetirement>? referenceReintroductions = null,
        List<PostgreSqlReuseVerificationScopes.Original>? refreshed = null, List<FrozenResourceConnection>? capturedConnections = null,
        ReferencedCredentialRefresh.Binding? replacement = null)
    {
        var baselineGeneration = replaced is null ? owner.DesiredGeneration : owner.AppliedGeneration;
        var baseline = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == owner.Id && x.Generation == baselineGeneration, token)
            ?? throw new InvalidDataException();
        if (owner.AppliedGeneration != baselineGeneration || baseline.EnvironmentRecordId != owner.EnvironmentRecordId ||
            baseline.ApplicationRecordId != owner.ApplicationRecordId) throw new InvalidDataException();
        if (target.Resources.Count == 0 && baseline.InternalEffects &&
            (replaced is not null || !baseline.Inputs().Providers.Declaration.Spec.Resources.Any() &&
                DurableOperationGraphCodec.Decode(baseline.GraphJson).RetainedResources.Count == 0)) return null;
        if (!await HasAppliedBaselineProofAsync(db, owner.Id, baseline.Generation, token)) throw new InvalidDataException();
        var baselineInputs = baseline.InternalEffects ? InternalResourceStage.Project(baseline.Inputs()) : ResourceContinuity.Inputs(baseline);
        var exact = await ResourceProviderDispatch.CaptureAsync(db, inputs, _codecs, token);
        var representative = exact.Values.FirstOrDefault();
        var accepted = baselineInputs.Configuration!;
        var replacements = accepted.Connections.Where(item => item.Replacement is not null && target.Resources.ContainsKey(item.Resource))
            .ToDictionary(item => item.Resource, item => item.Replacement!);
        if (capturedConnections is null)
        {
            var changed = inputs.Configuration!.Connections.Where(item => item.Replacement is not null &&
                item.Replacement != replacements.GetValueOrDefault(item.Resource)).ToArray();
            if (changed.Length > 0)
            {
                if (changed is not [var selected] || replaced is not null) return null;
                replacement = await ReferencedCredentialRefresh.BindAsync(db, baseline, selected.Resource, selected.Replacement!.Candidate, token);
                if (replacement?.Proof != selected.Replacement) return null;
            }
        }
        if (replacement is not null) replacements[replacement.Resource] = replacement.Proof;
        var delta = new ResourceDelta(accepted.Manifest.Spec, target);
        var newReference = delta.Entries.Any(x => x.Kind == ResourceDeltaKind.Added && inputs.Acquisitions.Resource(x.Resource).Mode == ResourceAcquisitionMode.Reference);
        if (newReference)
        {
            if (delta.Entries.Any(x => x.Kind is ResourceDeltaKind.Changed or ResourceDeltaKind.Removed) ||
                delta.Entries.Where(x => x.Kind == ResourceDeltaKind.Added).Any(x => inputs.Acquisitions.Resource(x.Resource).Mode is not (ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.Adopt))) return null;
        }
        var baselineGraph = DurableOperationGraphCodec.Decode(baseline.GraphJson);
        if (baselineGraph.Baseline is not null && !await ResourceContinuity.ValidateAsync(db, owner.Id, baselineGraph, token)) throw new InvalidDataException();
        // Component/Binding membership belongs to the target configuration, not
        // Resource identity. CaptureAsync has expanded the complete target layout,
        // scopes (including absence), pins and provenance; Commit revalidates it.
        // Adapter reuse policies below still own Resource compatibility and targets.
        // The same immutable revision may accept different exact configuration inputs.
        // Commit compares the full captured configuration to preserve exact-input no-ops;
        // revision equality never bypasses Provider, management or original-evidence checks.

        var managedResources = await db.CurrentResourceManagement.AsNoTracking().Where(x => x.Environment == owner.EnvironmentRecordId &&
            x.Application == owner.ApplicationRecordId).ToArrayAsync(token);
        var expected = accepted.Manifest.Spec.Resources.Keys.Select(x => x.Value)
            .Concat(baselineGraph.RetainedResources.Select(x => x.Resource.Value)).ToHashSet(StringComparer.Ordinal);
        var replacedInputs = replaced?.Inputs();
        var replacedMembers = replacedInputs?.Acquisitions.Resources.Where(x => x != inputs.Acquisitions.Resource(x.Resource))
            .Select(x => x.Resource).ToHashSet() ?? [];
        if (replacedInputs is not null) expected.UnionWith(replacedInputs.Configuration!.Manifest.Spec.Resources.Keys.Select(x => x.Value));
        if (!expected.SetEquals(managedResources.Select(x => x.Resource))) throw new InvalidDataException();
        var reuse = new List<ResourceReuse>();
        var retained = new List<ResourceReuse>();
        var reservedNames = new List<ProviderResourceReservation>();
        var reusedImportNames = new HashSet<ManifestLocalId>();
        IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? baselineProviders = null;
        var confirmedRevisions = new HashSet<(ProviderInstanceId, long, long)>();
        AppliedResourceState? currentApplied = null;
        foreach (var managed in managedResources.OrderBy(x => x.Resource, StringComparer.Ordinal))
        {
            var resource = ManifestLocalId.Create(managed.Resource);
            if (managed.Deployment != owner.Id) throw new InvalidDataException();
            if (replacedMembers.Contains(resource))
            {
                if (managed.SourceGeneration != replaced!.Generation) return null;
                continue;
            }
            if (managed.SourceGeneration != replaced?.Generation)
            {
                if (!await db.CurrentResourceManagement.AsNoTracking().AnyAsync(row => row.Id == managed.Id && row.Deployment == owner.Id &&
                    row.Environment == owner.EnvironmentRecordId && row.Application == owner.ApplicationRecordId &&
                    db.ApplicationDeployments.Any(current => current.Id == owner.Id && current.EnvironmentRecordId == owner.EnvironmentRecordId &&
                        current.ApplicationRecordId == owner.ApplicationRecordId && current.AppliedGeneration == baseline.Generation), token))
                    throw new InvalidDataException("Current Resource authority unavailable.");
                currentApplied ??= await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token) ?? throw new InvalidDataException();
                var admitted = await DirectResourceAdmission.ReadAsync(db, managed, token);
                var admittedProvider = admitted.Inputs.Owned.Provider;
                var expectedResult = currentApplied.Proof.Resources.SingleOrDefault(item => item.ManagementId == managed.Id && item.Resource == managed.Resource);
                var wasRetained = baselineGraph.RetainedResources.Any(item => item.Resource == resource && item.ManagementId == managed.Id);
                if (currentApplied.Source.Generation != baseline.Generation || currentApplied.Source.Fingerprint != baseline.Fingerprint ||
                    expectedResult is null || expectedResult.Retained != wasRetained ||
                    await admitted.ReadTerminalAsync(db, expectedResult, token) is not { } terminal ||
                    baselineGraph.HasIncompleteSupersession && !baselineGraph.ReusedResources.Any(item => item.ManagementId == managed.Id && item.EvidenceFingerprint == terminal.EvidenceFingerprint) ||
                    await admitted.ReadProviderAsync(db, _codecs, token) is not { } context ||
                    !admission.ValidateScopedCreation(admitted.Inputs, context.Provider, context.Configuration, admitted.OwnNodes, admitted.ScopedNodes))
                    throw new InvalidDataException("Original Resource admission unavailable.");
                var directEvidence = terminal.EvidenceFingerprint;
                var replacesCredential = replacement is not null && admitted.Inputs.Owned.Acquisition.GroupId == replacement.Group;
                if (!target.Resources.ContainsKey(resource))
                {
                    if (replacesCredential || !admission.SameResourceNames(admitted.Inputs, admittedProvider, context.Provider)) return null;
                    if (managed.Origin == ResourceOrigin.Referenced && managed.Authority == ResourceLifecycleAuthority.ConsumptionOnly)
                    {
                        if (referenceRetirements is null || !baseline.InternalEffects || replaced is not null ||
                            await ReferenceRetirementAuthority.HasUnmanagedGrantAsync(db, managed.Id, clock.GetUtcNow(), token)) return null;
                        referenceRetirements.Add(new(managed.Resource, managed.Id, managed.SourceGeneration, directEvidence));
                    }
                    else
                    {
                        if (managed.Authority != ResourceLifecycleAuthority.Provisioned || !admission.CanRetainResource(admitted.Inputs, target, context.Provider, context.Configuration)) return null;
                        retained.Add(new(resource, managed.Id, managed.SourceGeneration, directEvidence));
                        if (admission.PlannedName(admitted.Inputs, context.Provider) is { } retainedName) reservedNames.Add(retainedName);
                    }
                    continue;
                }
                if (!accepted.Manifest.Spec.Resources.ContainsKey(resource) && !wasRetained) return null;
                var proposedProvider = inputs.Providers.Resource(resource);
                var baselineProvider = accepted.Manifest.Spec.Resources.ContainsKey(resource) ? baselineInputs.Providers.Resource(resource) : admittedProvider;
                if (admitted.Inputs.Owned.Acquisition != inputs.Acquisitions.Resource(resource) || !ResourceContinuity.SameProviderScope(admittedProvider, proposedProvider)) return null;
                if (admittedProvider.Configuration != proposedProvider.Configuration || baselineProvider.Configuration != proposedProvider.Configuration || replacesCredential)
                {
                    if (replaced is not null || !ResourceContinuity.SameProviderScope(baselineProvider, proposedProvider) || admitted.OwnNodes is not [var producer]) return null;
                    var provisioned = managed.Origin == ResourceOrigin.Provisioned && managed.Authority == ResourceLifecycleAuthority.Provisioned;
                    var adopted = managed.Origin == ResourceOrigin.Adopted && managed.Authority == ResourceLifecycleAuthority.Provisioned;
                    if ((provisioned || adopted) && (replacesCredential || producer.RequiredOutput is null || GeneratedCredentialContracts.IsProducer(producer) ||
                        context.Configuration.TargetIdentity != exact[resource].Configuration.TargetIdentity)) return null;
                    if (!provisioned && (!(managed.Origin == ResourceOrigin.Referenced && managed.Authority == ResourceLifecycleAuthority.ConsumptionOnly || adopted) ||
                        admitted.Inputs.Owned.Acquisition.GroupId is null || (reuseVerifiers ?? []).Count(verifier => verifier.SupportsProviderRevision(producer.Action.Admission)) != 1)) return null;
                    if (proposedProvider.Configuration != baselineProvider.Configuration)
                    {
                        baselineProviders ??= await ResourceProviderDispatch.CaptureAsync(db, baselineInputs, _codecs, token);
                        var baselineConfiguration = accepted.Manifest.Spec.Resources.ContainsKey(resource) ? baselineProviders[resource].Configuration : context.Configuration;
                        if (baselineConfiguration.TargetIdentity != exact[resource].Configuration.TargetIdentity)
                        {
                            if (provisioned || adopted) return null;
                            var pair = (proposedProvider.Instance, baselineProvider.Configuration.Value, proposedProvider.Configuration.Value);
                            if (!confirmedRevisions.Contains(pair))
                            {
                                var pinned = await ResourceProviderDispatch.ReadPinnedProviderAsync(db, Guid.Parse(proposedProvider.Instance.ToString()),
                                    managed.Environment, proposedProvider.Configuration.Value, token);
                                if (pinned?.Revision is not { ConfirmedAt: not null, ConfirmationActor.Length: > 0 } revision ||
                                    revision.ConfirmedPreviousRevision != baselineProvider.Configuration.Value) return null;
                                confirmedRevisions.Add(pair);
                            }
                        }
                    }
                    if (!provisioned && refreshed is not null && (replacesCredential || proposedProvider.Configuration != baselineProvider.Configuration))
                    {
                        var key = new DurableOperationKey(ApplicationDeploymentId.Parse(owner.Id.ToString()),
                            DeploymentGeneration.Create(managed.SourceGeneration), producer.Id);
                        var receipt = terminal.Observation ?? throw new InvalidDataException();
                        var credential = replacements.Values.SingleOrDefault(value => value.Receipt == receipt.Id)?.Candidate;
                        refreshed.Add(new(key, admitted.Operation(producer), receipt, await admitted.ReadGroupAsync(db, token), proposedProvider, credential));
                    }
                }
                if (!admission.SameResourceNames(admitted.Inputs, proposedProvider, context.Provider) ||
                    !admission.CanReuseResource(admitted.Inputs, inputs, context.Provider, context.Configuration)) return null;
                if (managed.Authority == ResourceLifecycleAuthority.ConsumptionOnly)
                {
                    var originalDeclaration = admitted.Inputs.Owned.Declaration;
                    var proposedDeclaration = target.Resources[resource];
                    if (originalDeclaration.Type != proposedDeclaration.Type || originalDeclaration.ProviderRef != proposedDeclaration.ProviderRef ||
                        originalDeclaration.DeletionPolicy != proposedDeclaration.DeletionPolicy || !originalDeclaration.Properties.Equals(proposedDeclaration.Properties)) return null;
                    if (admission.PlannedName(admitted.Inputs, context.Provider) is { } originalName) reservedNames.Add(originalName);
                    reusedImportNames.Add(resource);
                }
                reuse.Add(new(resource, managed.Id, managed.SourceGeneration, directEvidence)
                { Reintroduced = baselineGraph.RetainedResources.Any(item => item.Resource == resource) });
                continue;
            }
            // Only a genuinely pending confirmed sibling reaches this path.
            var source = replaced ?? throw new InvalidDataException();
            var originalInputs = ResourceContinuity.Inputs(source);
            var originalProvider = originalInputs.Providers.Resource(resource);
            var targetProvider = target.Resources.ContainsKey(resource) ? inputs.Providers.Resource(resource) : originalProvider;
            if (target.Resources.ContainsKey(resource) && inputs.Acquisitions.Resource(resource) != originalInputs.Acquisitions.Resource(resource)) return null;
            if (!ResourceContinuity.SameProviderScope(originalProvider, targetProvider)) return null;
            var sourceContexts = await ResourceProviderDispatch.CaptureAsync(db, originalInputs, _codecs, token);
            var adapter = sourceContexts[resource].Provider;
            var configuration = sourceContexts[resource].Configuration;
            var evidence = await ResourceContinuity.ConfirmedAcquisitionGroupEvidenceAsync(db, source, managed, token) ?? throw new InvalidDataException();
            var original = DurableOperationGraphCodec.Decode(source.GraphJson);
            var previousProvider = accepted.Manifest.Spec.Resources.ContainsKey(resource)
                ? baselineInputs.Providers.Resource(resource) : originalProvider;
            if (targetProvider.Configuration != originalProvider.Configuration || targetProvider.Configuration != previousProvider.Configuration ||
                replacement is not null && originalInputs.Acquisitions.Resource(resource).GroupId == replacement.Group) return null;
            // Missing registrations cannot turn a lost mandatory terminal output into
            // an action that supposedly never required confirmed evidence.
            if (!admission.Supports(original)) throw new InvalidDataException();
            var originalResourceInputs = source.InternalEffects ? InternalResourceStage.Project(originalInputs) : originalInputs;
            var originalResourceGraph = source.InternalEffects ? InternalResourceStage.Project(original) : original;
            if (!admission.ValidateCreationGraph(originalResourceInputs.Configuration!.Manifest.Spec, adapter, originalResourceInputs, configuration,
                originalResourceGraph, sourceContexts)) throw new InvalidDataException();
            var proposedOriginal = originalResourceInputs with
            {
                Providers = new(originalResourceInputs.Providers.Declaration, originalResourceInputs.Environment,
                originalResourceInputs.Providers.Entries.Values.Select(x => x.Alias == originalProvider.Alias && x.Instance == originalProvider.Instance &&
                    x.Configuration == originalProvider.Configuration && x.Implementation == originalProvider.Implementation ? x with { Naming = targetProvider.Naming } : x))
            };
            if (!admission.SameResourceNames(originalResourceInputs.Configuration!.Manifest.Spec, resource, adapter, originalResourceInputs, proposedOriginal, configuration)) return null;
            if (target.Resources.ContainsKey(resource))
            {
                if (managed.Authority == ResourceLifecycleAuthority.ConsumptionOnly)
                {
                    var a = originalInputs.Configuration!.Manifest.Spec.Resources[resource];
                    var b = target.Resources[resource];
                    if (a.Type != b.Type || a.ProviderRef != b.ProviderRef || a.DeletionPolicy != b.DeletionPolicy || !a.Properties.Equals(b.Properties)) return null;
                    // A confirmed import's physical name belongs to its original prepared group.
                    // An updated Provider pin never replaces that acquisition evidence.
                    if (admission.PlannedName(originalResourceInputs, resource, adapter) is { } originalName)
                        reservedNames.Add(originalName);
                    reusedImportNames.Add(resource);
                }
                if (!admission.CanReuseResource(originalResourceInputs.Configuration.Manifest.Spec, target, resource, adapter, inputs, configuration, originalResourceInputs)) return null;
                reuse.Add(new(resource, managed.Id, managed.SourceGeneration, evidence)
                { Reintroduced = baselineGraph.RetainedResources.Any(x => x.Resource == resource) });
            }
            else
            {
                if (managed.Origin == ResourceOrigin.Referenced && managed.Authority == ResourceLifecycleAuthority.ConsumptionOnly) return null;
                if (!admission.CanRetainResource(originalResourceInputs.Configuration.Manifest.Spec, target, resource, adapter, inputs, configuration, originalResourceInputs)) return null;
                retained.Add(new(resource, managed.Id, managed.SourceGeneration, evidence));
                if (admission.PlannedName(originalResourceInputs, resource, adapter) is { } retainedName)
                    reservedNames.Add(retainedName);
            }
        }
        foreach (var added in target.Resources.Keys.Where(resource => !expected.Contains(resource.Value)).OrderBy(x => x.Value, StringComparer.Ordinal))
        {
            if (baseline.InternalEffects && inputs.Acquisitions.Resource(added).Mode == ResourceAcquisitionMode.Reference)
            {
                if (referenceReintroductions is null || referenceRetirements is { Count: > 0 } ||
                    await ReferenceRetirementAuthority.FindClosedAsync(db, owner, baseline.Generation, added, inputs, token) is not { } prior)
                    return null;
                referenceReintroductions.Add(prior);
            }
            else if (!admission.CanAddResource(accepted.Manifest.Spec, target, added, exact[added].Provider, inputs, exact[added].Configuration))
                return null;
        }
        var basis = new ResourceReuseBaseline(ApplicationDeploymentId.Parse(owner.Id.ToString()), baseline.Generation, baseline.Fingerprint)
        { ConfirmedImportGeneration = replaced?.Generation };
        if (!admission.PlannedNamesAreDistinct(inputs, representative?.Provider, exact, reservedNames, reusedImportNames)) return null;
        var result = representative is null
            ? new DurableOperationGraph([], baseline: basis, retainedResources: retained) { Acquisitions = inputs.Acquisitions }
            : admission.PlanUpdate(target, representative.Provider, inputs, representative.Configuration, reuse, basis, retained, exact);
        if (!await ResourceContinuity.ValidateOutputsAsync(db, owner.Id, result, outputContracts ?? [], _codecs, admission, inputs, token,
            partialSource: replaced, capturedConnections: capturedConnections, replacements: replacements)) throw new InvalidDataException();
        return result;
    }
    // Reuse describes original imported producers without requiring Provision support
    // or planning a second import against target inputs with no initial import intent.
    private async Task<IReadOnlyList<DurableOperationNode>> AcquiredGroupProducersAsync(ManifestCatalogDbContext db,
        DurablePlanningInputs inputs, CancellationToken token)
    {
        var environment = Guid.Parse(inputs.Environment.ToString());
        var application = Guid.Parse(inputs.Revision.ApplicationRecordId.ToString());
        var resources = inputs.Acquisitions.Resources.Where(x => x.GroupId is not null).Select(x => x.Resource.Value).ToArray();
        if (resources.Length == 0) return [];
        var managed = await db.CurrentResourceManagement.AsNoTracking().Where(x => x.Environment == environment &&
            x.Application == application && (x.Origin == ResourceOrigin.Referenced || x.Origin == ResourceOrigin.Adopted) && resources.Contains(x.Resource)).ToArrayAsync(token);
        var producers = new List<DurableOperationNode>();
        foreach (var resource in managed)
        {
            var admitted = await DirectResourceAdmission.ReadAsync(db, resource, token);
            if (!admitted.OwnNodes.All(admission.Supports))
                throw new InvalidDataException("Imported Resource authority is unavailable.");
            producers.AddRange(admitted.OwnNodes);
        }
        return producers;
    }

    private async Task<IReadOnlyList<DurableOperationNode>> DescribeProducersAsync(ManifestCatalogDbContext context,
        NormalizedManifestSpec spec, DurablePlanningInputs inputs, CancellationToken token,
        IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>? exact = null)
    {
        exact ??= await ResourceProviderDispatch.CaptureAsync(context, inputs, _codecs, token);
        var representative = exact.Values.First();
        var imported = await AcquiredGroupProducersAsync(context, inputs, token);
        return admission.DescribeProducers(spec, representative.Provider, inputs, representative.Configuration,
            imported.Select(x => x.ResourceId).ToHashSet(), exact).Concat(imported).ToArray();
    }

    internal async Task<DurableOperationGraph> PlanGraphAsync(ManifestCatalogDbContext context,
        NormalizedManifestSpec spec, DurablePlanningInputs inputs,
        CancellationToken cancellationToken)
    {
        var exact = await ResourceProviderDispatch.CaptureAsync(context, inputs, _codecs, cancellationToken);
        var representative = exact.Values.First();
        return admission.Plan(spec, representative.Provider, inputs, representative.Configuration, exact);
    }

    internal static void ValidateActor(string actorId)
    {
        ArgumentNullException.ThrowIfNull(actorId);
        if (actorId.Length is 0 or > 256 || actorId.Any(char.IsControl))
            throw new ArgumentException("Actor identity must be bounded and nonempty.", nameof(actorId));
    }

    private static PostgresException? Postgres(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
            if (current is PostgresException postgres) return postgres;
        return null;
    }
}

public static class DurableDeploymentPlannerServiceCollectionExtensions
{
    public static IServiceCollection AddPostgreSqlDurableDeploymentPlanner(this IServiceCollection services)
    {
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.TryAddSingleton<DurableActionRegistry>();
        services.TryAddSingleton<DurableActionAdmission>();
        services.TryAddSingleton<PostgreSqlDurableDeploymentPlanner>();
        services.TryAddSingleton<IDurableDeploymentPlanner>(provider =>
            provider.GetRequiredService<PostgreSqlDurableDeploymentPlanner>());
        return services;
    }
}
