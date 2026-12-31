using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed class PostgreSqlDeploymentExecutionAdmission(
    IDbContextFactory<ManifestCatalogDbContext> contexts, TimeProvider clock, DurableActionRegistry registry) : IDeploymentExecutionAdmission
{
    public async ValueTask<DeploymentExecutionAdmission> AdmitAsync(ApplicationDeploymentId deployment,
        DeploymentGeneration generation, string actor, CancellationToken token)
    {
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actor);
        var id = Guid.Parse(deployment.ToString());
        await using var db = await contexts.CreateDbContextAsync(token);
        var alreadyRecorded = await db.DeploymentExecutions.AsNoTracking().AnyAsync(row => row.DeploymentId == id &&
            row.Generation == generation.Value, token);
        var eligible = alreadyRecorded ? null : await ReadEligibleAsync(db, id, generation.Value, token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await DurableAggregateCompletion.LockAsync(db, id, token);
        var existing = await db.DeploymentExecutions.AsNoTracking().SingleOrDefaultAsync(
            row => row.DeploymentId == id && row.Generation == generation.Value, token);
        if (existing is not null)
        {
            if (existing.ReleasedAt is null && !await CanContinueAsync(db, id, generation.Value, existing.Id, token) ||
                await db.Set<UnusedWorkloadSupersessionRow>().AsNoTracking().AnyAsync(x =>
                x.DeploymentId == id && x.Generation == generation.Value, token))
                return new(DeploymentExecutionAdmissionStatus.Unavailable);
            return new(DeploymentExecutionAdmissionStatus.Existing, existing.Id, existing.ReleasedAt == null);
        }
        if (await HasActiveAsync(db, id, token)) return new(DeploymentExecutionAdmissionStatus.Conflict);
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, token);
        if (eligible is null || owner is null || owner.DesiredGeneration != generation.Value || owner.AppliedGeneration != eligible.Value.Applied)
            return new(DeploymentExecutionAdmissionStatus.Unavailable);
        var source = eligible.Value.Source;
        try
        {
            var current = eligible.Value.PendingRelease is { } release
                ? await PendingReleaseAsync(db, source, release, token)
                : await MatchesAcceptedAsync(db, source, token);
            if (!current) return new(DeploymentExecutionAdmissionStatus.Unavailable);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        {
            return new(DeploymentExecutionAdmissionStatus.Unavailable);
        }
        var finished = owner.AppliedGeneration == source.Generation;
        var now = clock.GetUtcNow();
        var execution = new DeploymentExecutionRow
        {
            Id = Guid.CreateVersion7(),
            DeploymentId = id,
            Generation = source.Generation,
            Actor = actor,
            AcceptedAt = now,
            ReleasedAt = finished ? now : null
        };
        db.DeploymentExecutions.Add(execution);
        await db.SaveChangesAsync(token);
        token.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
        return new(DeploymentExecutionAdmissionStatus.Admitted, execution.Id, !finished);
    }

    private async Task<(DeploymentGenerationRow Source, long? Applied, DurableOperationGraph? PendingRelease)?> ReadEligibleAsync(ManifestCatalogDbContext db,
        Guid deployment, long generation, CancellationToken token)
    {
        try
        {
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == deployment, token);
            if (owner?.DesiredGeneration != generation) return null;
            var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(row =>
                row.DeploymentId == deployment && row.Generation == generation, token);
            if (source is null || source.Presence != nameof(DesiredPresence.Present) ||
                source.EnvironmentRecordId != owner.EnvironmentRecordId || source.ApplicationRecordId != owner.ApplicationRecordId)
                return null;
            var inputs = source.Inputs();
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            graph.ValidateReferences(inputs);
            var release = graph.WorkloadUpdate?.Document.Release is not null;
            if (release && !source.InternalEffects) return null;
            if (DurableOperationGraphCodec.Fingerprint(inputs, graph) != source.Fingerprint ||
                graph.Nodes.Any(node => registry.Find(node.Action) is not { } handler ||
                    !registry.MatchesEvidence(node) || !handler.Supports(node) ||
                    node.Action.Admission.Mode != ResourceAcquisitionMode.Provision && handler is not IReadOnlyResourceObservationHandler))
                return null;
            if (release && owner.AppliedGeneration != generation)
            {
                if (!await InternalGenerationAuthority.WithReleaseSnapshotAsync(db,
                    () => PendingReleaseAsync(db, source, graph, token), token)) return null;
                return (source, owner.AppliedGeneration, graph);
            }
            if (source.InternalEffects && owner.AppliedGeneration != generation)
                _ = await InternalGenerationAuthority.RequireStageAsync(db, source, token);
            else if (!source.InternalEffects &&
                (inputs.Configuration is not { } configuration ||
                 !DurableActionAdmission.SupportsConfigurationComponents(configuration.Manifest.Spec, exports: true) ||
                 graph.Nodes.Count + graph.ReusedResources.Count == 0 &&
                    !DurableActionAdmission.IsResourceFreeStage(inputs, graph)))
                return null;
            if (owner.AppliedGeneration == generation)
            {
                if (source.InternalEffects) _ = await InitialRetirementCompletion.RequireProofAsync(db, source, token);
                else if (await DurableAggregateCompletion.ReadAsync(db, source, token) is null) return null;
            }
            return (source, owner.AppliedGeneration, null);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    private static Task<bool> MatchesAcceptedAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token) =>
        (from desired in db.DeploymentGenerations.AsNoTracking()
         join plan in db.DurablePlans.AsNoTracking() on desired.PlanId equals plan.Id
         join accepted in db.DeploymentPlanCommits.AsNoTracking() on plan.Id equals accepted.PlanId
         where desired.DeploymentId == source.DeploymentId && desired.Generation == source.Generation &&
             desired.PlanId == source.PlanId && desired.Fingerprint == source.Fingerprint && plan.InternalEffects == desired.InternalEffects &&
             (!desired.InternalEffects || plan.DirectExpectedGeneration == desired.Generation - 1) &&
             plan.Fingerprint == desired.Fingerprint && plan.SnapshotFormatVersion == desired.SnapshotFormatVersion &&
             plan.EnvironmentKey == desired.EnvironmentKey && plan.EnvironmentRecordId == desired.EnvironmentRecordId &&
             plan.ApplicationRecordId == desired.ApplicationRecordId && plan.RevisionNumber == desired.RevisionNumber &&
             plan.GraphJson == desired.GraphJson && plan.ProviderInputsJson == desired.ProviderInputsJson &&
             plan.ConfigurationJson == desired.ConfigurationJson && accepted.DeploymentId == desired.DeploymentId &&
             accepted.Generation == desired.Generation && accepted.CommittedAt == desired.AcceptedAt && accepted.ActorId == desired.ActorId
         select desired.DeploymentId).AnyAsync(token);

    public async ValueTask<DeploymentExecutionContinuation?> FindAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation,
        CancellationToken token)
    {
        var id = Guid.Parse(deployment.ToString());
        await using var db = await contexts.CreateDbContextAsync(token);
        var recorded = await db.DeploymentExecutions.AsNoTracking().Where(row => row.DeploymentId == id &&
            row.Generation == generation.Value).Select(row => new DeploymentExecutionContinuation(row.Id, row.ReleasedAt == null))
            .SingleOrDefaultAsync(token);
        return recorded is { Active: true } && !await CanContinueAsync(db, id, generation.Value, recorded.Id, token) ? null : recorded;
    }

    // A recorded execution is not authority for another Desired generation. Do not
    // reconstruct today's membership for an already released historical reply.
    private static async Task<bool> CanContinueAsync(ManifestCatalogDbContext db, Guid id, long generation, Guid execution, CancellationToken token)
    {
        var source = await (from row in db.DeploymentGenerations.AsNoTracking()
                            join owner in db.ApplicationDeployments.AsNoTracking() on row.DeploymentId equals owner.Id
                            where row.DeploymentId == id && row.Generation == generation && owner.DesiredGeneration == generation &&
                                row.EnvironmentRecordId == owner.EnvironmentRecordId && row.ApplicationRecordId == owner.ApplicationRecordId &&
                                row.Presence == nameof(DesiredPresence.Present)
                            select row).SingleOrDefaultAsync(token);
        if (source is null) return false;
        try
        {
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            var inputs = source.Inputs();
            graph.ValidateReferences(inputs);
            if (DurableOperationGraphCodec.Fingerprint(inputs, graph) != source.Fingerprint) return false;
            if (graph.WorkloadUpdate?.Document.Release is null) return await MatchesAcceptedAsync(db, source, token);
            return await InternalGenerationAuthority.WithReleaseSnapshotAsync(db, async () =>
            {
                if (execution == Guid.Empty || !await db.DeploymentExecutions.AsNoTracking().AnyAsync(row =>
                    row.DeploymentId == id && row.Generation == generation && row.Id == execution && row.ReleasedAt == null, token))
                    return false;
                return await PendingReleaseAsync(db, source, graph, token);
            }, token);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException) { return false; }
    }

    // Admission reads precede execution scope. Mutation rechecks the exact scope under the owner lock.
    private static async Task<bool> PendingReleaseAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurableOperationGraph graph, CancellationToken token)
    {
        if (!source.InternalEffects || graph.WorkloadUpdate?.Document.Release is null ||
            !await MatchesAcceptedAsync(db, source, token)) return false;
        var current = await InternalGenerationAuthority.RequireStageAsync(db, source, token);
        await InternalGenerationAuthority.RequireCurrentStageRightsAsync(db, current, token, graph);
        return true;
    }

    public async ValueTask ReleaseObservedSubmissionAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation,
        Guid executionId, Guid submittedId, CancellationToken token)
    {
        var id = Guid.Parse(deployment.ToString());
        await using var db = await contexts.CreateDbContextAsync(token);
        if (!await db.DeploymentExecutions.AsNoTracking().AnyAsync(row => row.DeploymentId == id &&
            row.Generation == generation.Value && row.Id == executionId && row.ReleasedAt == null, token)) return;
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await DurableAggregateCompletion.LockAsync(db, id, token);
        var now = clock.GetUtcNow();
        await db.DeploymentExecutions.Where(row => row.DeploymentId == id && row.Generation == generation.Value &&
            row.Id == executionId && row.ReleasedAt == null &&
            db.GenerationStageCheckpoints.Any(checkpoint => checkpoint.DeploymentId == id && checkpoint.Generation == generation.Value &&
                checkpoint.Stage == "WorkloadsSubmitted" && checkpoint.Id == submittedId && checkpoint.FormatVersion == 1))
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ReleasedAt, now), token);
        token.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
    }

    internal static async Task<bool> AllowsMutationAsync(ManifestCatalogDbContext db, Guid deployment, long generation, CancellationToken token)
    {
        var scope = DeploymentExecutionScope.Current;
        if (scope is not null && (scope.DeploymentId != deployment || scope.Generation != generation)) return false;
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Execution verification requires an owning transition transaction.");
        await DurableAggregateCompletion.LockAsync(db, deployment, token);
        if (scope is null) return !await HasActiveAsync(db, deployment, token);
        return await db.DeploymentExecutions.AsNoTracking().AnyAsync(row => row.DeploymentId == deployment &&
            row.Generation == generation && row.Id == scope.Id && row.ReleasedAt == null, token);
    }

    internal static Task<bool> HasActiveAsync(ManifestCatalogDbContext db, Guid deployment, CancellationToken token) =>
        db.DeploymentExecutions.AsNoTracking().AnyAsync(row => row.DeploymentId == deployment &&
            row.ReleasedAt == null, token);

    internal static Task ReleaseAsync(ManifestCatalogDbContext db, Guid deployment, long generation, DateTimeOffset at, CancellationToken token) =>
        db.DeploymentExecutions.Where(row => row.DeploymentId == deployment && row.Generation == generation && row.ReleasedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ReleasedAt, at), token);
}

public sealed partial class ManifestCatalogDbContext
{
    internal DbSet<DeploymentExecutionRow> DeploymentExecutions => Set<DeploymentExecutionRow>();

    private static void ConfigureDeploymentExecutions(ModelBuilder model)
    {
        model.Entity<DeploymentExecutionRow>(entity =>
        {
            entity.ToTable("deployment_executions");
            entity.HasKey(row => new { row.DeploymentId, row.Generation });
            entity.HasAlternateKey(row => row.Id);
            entity.HasIndex(row => row.DeploymentId).IsUnique().HasFilter("released_at IS NULL");
            entity.HasOne<DeploymentGenerationRow>().WithMany()
                .HasForeignKey(row => new { row.DeploymentId, row.Generation }).OnDelete(DeleteBehavior.Restrict);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.DeploymentId).HasColumnName("deployment_id");
            entity.Property(row => row.Generation).HasColumnName("generation");
            entity.Property(row => row.Actor).HasColumnName("actor").HasMaxLength(256).IsRequired();
            entity.Property(row => row.AcceptedAt).HasColumnName("accepted_at");
            entity.Property(row => row.ReleasedAt).HasColumnName("released_at");
        });
    }
}

internal sealed class DeploymentExecutionRow
{
    public Guid Id { get; set; }
    public Guid DeploymentId { get; set; }
    public long Generation { get; set; }
    public string Actor { get; set; } = "";
    public DateTimeOffset AcceptedAt { get; set; }
    public DateTimeOffset? ReleasedAt { get; set; }
}
