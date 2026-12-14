using System.Data;
using System.Security.Cryptography;
using System.Text;
using Haby.Application;
using Microsoft.Extensions.Logging;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed record WorkloadSubmissionOptions(int RequestMilliseconds = 30000)
{
    internal void Validate()
    {
        if (RequestMilliseconds is < 1 or > 300000) throw new ArgumentOutOfRangeException(nameof(RequestMilliseconds));
    }
}

internal sealed class PostgreSqlWorkloadSubmission(IDbContextFactory<ManifestCatalogDbContext> contexts,
    InternalWorkloadConfiguration configuration, InternalDurableActions actions, InternalRuntimeIdentityPreparation identity,
    InternalRuntimePublicationPreparation publication, DurableOperationSerialization serialization, WorkloadSubmissionOptions options,
    string deploymentAction, ILogger<PostgreSqlWorkloadSubmission>? logger = null) : IOperatorWorkloadSubmission, IAdoptionWorkloadSubmission, IOperatorGenerationQuery
{
    private static readonly AsyncLocal<DeploymentExecutionScope?> deploymentLoads = new();

    internal static bool IsDeploymentLoad(DeploymentExecutionScope? execution) =>
        execution is not null && ReferenceEquals(deploymentLoads.Value, execution);

    private sealed class DeploymentLoads : IDisposable
    {
        private readonly DeploymentExecutionScope? previous = deploymentLoads.Value;
        internal DeploymentLoads() => deploymentLoads.Value = DeploymentExecutionScope.Current;
        public void Dispose() => deploymentLoads.Value = previous;
    }

    private IDbContextFactory<ManifestCatalogDbContext> Contexts => contexts;
    private InternalWorkloadConfiguration Configuration => configuration;
    private InternalDurableActions Actions => actions;
    private InternalRuntimeIdentityPreparation Identity => identity;
    private InternalRuntimePublicationPreparation Publication => publication;
    private string DeploymentAction => deploymentAction;
    public ValueTask<WorkloadSubmissionResult> SubmitAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation, string actor, CancellationToken token) =>
        SubmitCoreAsync(deployment, generation, actor, false, token);

    public ValueTask<WorkloadSubmissionResult> SubmitWithHandoffAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation, string actor, CancellationToken token) =>
        SubmitCoreAsync(deployment, generation, actor, true, token);

    private async ValueTask<WorkloadSubmissionResult> SubmitCoreAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation, string actor,
        bool handoff, CancellationToken token)
    {
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actor); options.Validate();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(options.RequestMilliseconds);
        var armedAt = TimeProvider.System.GetTimestamp();
        try
        {
            return await serialization.RunAsync(new(deployment, generation, OperationId.Create("submission")), async () =>
            {
                var timing = PublicationFailureTiming.TryStart(logger, armedAt);
                var steps = new Steps(this, deployment, generation, actor, handoff, timing);
                var result = await new SubmitWorkloadGeneration(steps).ExecuteAsync(budget.Token);
                timing?.MarkCaptureFailureObserved();
                var failure = timing is null ? null : PublicationFailureTiming.Classify(result);
                var failedAt = failure?.Stage == SubmissionFailureStage.Publication ? timing?.FailureStage : null;
                var cancellation = failure is { } classified
                    ? PublicationFailureTiming.SampleCancellation(classified, token.IsCancellationRequested, budget.IsCancellationRequested)
                    : SubmissionCancellationSample.None;
                if (result.Progress is null)
                {
                    // Catalog-only closure has no effect/observation authority and cannot renew the request.
                    using var closure = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    if (failure is not null) timing?.Enter(PublicationTimingStage.Closure);
                    try { result = result with { Progress = await ReadAsync(deployment, generation, closure.Token) }; }
                    catch (Exception error) when (error is OperationCanceledException or InvalidDataException or Npgsql.NpgsqlException or DbUpdateException) { }
                    finally { if (failure is not null) timing?.Pause(); }
                }
                if (failure is { } terminal) timing?.Emit(logger!, failedAt, terminal, cancellation);
                return result;
            }, budget.Token);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        { return new("cancelled", Reason: "cancelled", RequiresInspection: true); }
        catch (Exception error) when (error is Npgsql.NpgsqlException or DbUpdateException ||
            error.GetType() == typeof(InvalidOperationException) &&
            error.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.SerializationFailure })
        { return new("unavailable", Reason: "storage-unavailable", RequiresInspection: true); }
    }

    public async ValueTask<WorkloadSubmissionProgress?> ReadAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == Guid.Parse(deployment.ToString()) && x.Generation == generation.Value, token);
        return source is { InternalEffects: true } ? await ReadProgressAsync(db, source, deployment, generation, token) : null;
    }

    public async ValueTask<OperatorGenerationSnapshot?> ReadGenerationAsync(ApplicationDeploymentId deployment,
        DeploymentGeneration generation, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var id = Guid.Parse(deployment.ToString());
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(
            x => x.DeploymentId == id && x.Generation == generation.Value, token);
        if (source is null) return null;
        var desired = PostgreSqlDurableDesiredStateCommitter.ToDesiredGeneration(source, deployment, generation);
        var submission = source.InternalEffects ? await ReadProgressAsync(db, source, deployment, generation, token) : null;
        return new(desired, submission);
    }

    private async ValueTask<WorkloadSubmissionProgress> ReadProgressAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, ApplicationDeploymentId deployment, DeploymentGeneration generation, CancellationToken token)
    {
        try { return await actions.ReadSubmissionAsync(db, source, configuration, token); }
        catch (InvalidDataException)
        {
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == source.DeploymentId, token);
            return new(deployment.ToString(), generation.Value, owner.DesiredGeneration, owner.AppliedGeneration, "unknown", null, null, []);
        }
    }

    private sealed class Steps(PostgreSqlWorkloadSubmission owner, ApplicationDeploymentId deployment, DeploymentGeneration generation, string actor, bool handoff, PublicationFailureTiming? timing) : IWorkloadSubmissionSteps
    {
        private DurablePlanCommit accepted = null!;
        private ProviderInput.Workload[] subjects = [];
        private WorkloadAdoptionIntent? adoption;
        public async ValueTask<WorkloadSubmissionStep> InspectAsync(CancellationToken token)
        {
            using var measurement = timing?.Measure(SubmissionPrefixTimingStage.Inspect);
            var inspection = await WorkloadGenerationAuthority.InspectAsync(owner.Contexts, owner.Configuration, owner.Actions,
                owner.DeploymentAction, owner.Identity.ActionContract, deployment, generation, token);
            if (inspection.Reason is not null) return new(inspection.Reason);
            adoption = inspection.Adoption;
            if (adoption is not null && !handoff) return new("adoption-manager-handoff-required");
            if (adoption is null && handoff) return new("unsupported-shape");
            accepted = inspection.Accepted!; subjects = inspection.Subjects;
            return new();
        }

        public async ValueTask<WorkloadSubmissionStep> RecoverAsync(CancellationToken token)
        {
            using var measurement = timing?.Measure(SubmissionPrefixTimingStage.Recover);
            // Saved immutable history is inspected before current-authority preparation.
            foreach (var subject in subjects)
            {
                token.ThrowIfCancellationRequested();
                string[] pending;
                await using (var db = await owner.Contexts.CreateDbContextAsync(token))
                {
                    pending = await (from intent in db.ActionIntents.AsNoTracking()
                                     join operation in db.DurableOperations.AsNoTracking() on new { intent.DeploymentId, intent.Generation, intent.OperationId }
                                         equals new { operation.DeploymentId, operation.Generation, operation.OperationId }
                                     where intent.DeploymentId == Guid.Parse(deployment.ToString()) && intent.Generation == generation.Value &&
                                         intent.Component == subject.Component.Value && intent.LocalId == subject.Id.Value &&
                                         (operation.State == "Dispatching" || operation.State == "NeedsAttention")
                                     orderby intent.CreatedAt, intent.OperationId
                                     select intent.OperationId).ToArrayAsync(token);
                }
                foreach (var operation in pending)
                {
                    var key = Key(operation);
                    token.ThrowIfCancellationRequested();
                    var result = await owner.Actions.ExecuteCoreAsync(key, true, token, actor);
                    if (result.Outcome != InternalActionOutcome.Confirmed) return new(result.Code, Subject(subject), true);
                }
            }
            initialProgressPending = true;
            return new();
        }
        private bool initialProgressPending;
        private bool deploymentPrepared;

        public async ValueTask<WorkloadSubmissionStep> PrepareAsync(WorkloadSubmissionStage stage, CancellationToken token)
        {
            switch (stage)
            {
                case WorkloadSubmissionStage.Documents:
                    {
                        using var measurement = timing?.Measure(SubmissionPrefixTimingStage.Documents);
                        if (adoption is not null)
                        {
                            var takeover = await AdoptionEffectsAsync(AdoptionObjectAction.Adopt, token);
                            if (takeover.Reason is not null) return takeover;
                        }
                        var prepared = await owner.Configuration.PrepareCoreAsync(accepted, actor, token, timing);
                        return prepared.Failure is null && !prepared.Cancelled ? new() : new(prepared.Cancelled ? "cancelled" : "configuration-incomplete", prepared.Failed is { } target ? target.Component.Value + "/" + target.Document.Value : null, true);
                    }
                case WorkloadSubmissionStage.Identity:
                    {
                        using var measurement = timing?.Measure(SubmissionPrefixTimingStage.Identity);
                        if (adoption is not null)
                        {
                            var dependencies = await AdoptionEffectsAsync(AdoptionObjectAction.Create, token);
                            if (dependencies.Reason is not null) return dependencies;
                        }
                        var identities = await owner.Identity.PrepareCoreAsync(accepted, actor, token, timing);
                        var blocked = identities.FirstOrDefault(x => x.Result.Outcome != InternalActionOutcome.Confirmed);
                        return blocked is null ? new() : new(blocked.Result.Code, Subject(blocked.Workload), true);
                    }
                case WorkloadSubmissionStage.Publication:
                    try
                    {
                        var published = await owner.Publication.PrepareCoreAsync(accepted, actor, token, timing);
                        return new(published.Reason, published.Failed?.Origin is { } origin ? origin.Component + "/" + origin.Workload + "/" + origin.Document : null, published.RequiresInspection);
                    }
                    finally { timing?.Pause(); }
                case WorkloadSubmissionStage.Deployment:
                    {
                        using var loads = new DeploymentLoads();
                        foreach (var subject in subjects)
                        {
                            token.ThrowIfCancellationRequested();
                            string request;
                            string action;
                            var alreadyConfirmed = false;
                            timing?.BeginDeploymentSubject();
                            await using (var db = await owner.Contexts.CreateDbContextAsync(token))
                            {
                                var source = await InternalGenerationAuthority.RequireStageAsync(db, accepted, token);
                                action = await owner.Actions.DeploymentSubmissionActionAsync(db, source, subject, owner.DeploymentAction, token);
                                var existing = await db.ActionIntents.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == Guid.Parse(deployment.ToString()) && x.Generation == generation.Value &&
                                    x.Component == subject.Component.Value && x.LocalId == subject.Id.Value && x.ActionContract == action, token);
                                if (existing is not null)
                                {
                                    var state = await db.DurableOperations.AsNoTracking().SingleAsync(x => x.DeploymentId == existing.DeploymentId && x.Generation == existing.Generation && x.OperationId == existing.OperationId, token);
                                    if (state.State == "Succeeded")
                                    {
                                        await owner.Actions.RequireConfirmedSubmissionAsync(db, Key(existing.OperationId), token);
                                        alreadyConfirmed = true;
                                    }
                                }
                                request = alreadyConfirmed ? "" : existing?.RequestId ?? "submit-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("v1|" + subject.Component.Value + "|" + subject.Id.Value)));
                            }
                            timing?.CompleteDeployment();
                            if (alreadyConfirmed) continue;
                            timing?.EnterDeployment(SubmissionDeploymentBoundary.Accept);
                            var key = await owner.Actions.AcceptCoreAsync(accepted, subject, action, request, actor, token);
                            timing?.CompleteDeployment();
                            token.ThrowIfCancellationRequested();
                            var result = await owner.Actions.ExecuteCoreAsync(key, false, token, actor, routePendingUpdate: true, deploymentTiming: timing);
                            if (result.Outcome != InternalActionOutcome.Confirmed) return new(result.Code, Subject(subject), true);
                        }
                        deploymentPrepared = true;
                        return new();
                    }
                default: throw new InvalidOperationException("Unknown submission stage.");
            }
        }
        private async ValueTask<WorkloadSubmissionStep> AdoptionEffectsAsync(AdoptionObjectAction phase, CancellationToken token)
        {
            foreach (var subject in subjects)
            {
                var (member, _) = adoption!.RequireMember(subject);
                foreach (var item in member.Objects.Where(x => x.Action == phase && WorkloadAdoptionAction.IsDependency(x.Role)))
                {

                    token.ThrowIfCancellationRequested();
                    var request = "adopt-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                        "v1|" + subject.Component.Value + "|" + subject.Id.Value + "|" + item.Role)));
                    string action;
                    await using (var db = await owner.Contexts.CreateDbContextAsync(token))
                    {
                        var source = await InternalGenerationAuthority.RequireStageAsync(db, accepted, token);
                        var handler = await owner.Actions.AdoptionSubmissionActionAsync(db, source, subject, item.Role, token);
                        if (handler.EstablishesIdentity) continue; // Existing identity/publication path owns this action.
                        action = handler.Contract.Action;
                        var priorKey = Key("effect-" + request);
                        var existing = await db.ActionIntents.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId &&
                            x.Generation == source.Generation && x.RequestId == request, token);
                        if (existing is not null)
                        {
                            if (existing.SubjectKind != "Workload" || existing.Component != subject.Component.Value ||
                                existing.LocalId != subject.Id.Value || existing.ActionContract != action || existing.OperationId != priorKey.OperationId.Value)
                                throw new InvalidDataException("Conflicting immutable adoption request.");
                            var operation = await db.DurableOperations.AsNoTracking().SingleAsync(x => x.DeploymentId == source.DeploymentId &&
                                x.Generation == source.Generation && x.OperationId == existing.OperationId, token);
                            if (operation.State == nameof(DurableOperationState.Succeeded))
                            {
                                await owner.Actions.RequireConfirmedSubmissionAsync(db, priorKey, token);
                                continue;
                            }
                        }
                    }
                    var key = await owner.Actions.AcceptCoreAsync(accepted, subject, action, request, actor, token);
                    var result = await owner.Actions.ExecuteCoreAsync(key, false, token, actor);
                    if (result.Outcome != InternalActionOutcome.Confirmed) return new(result.Code, Subject(subject) + "/" + item.Role, true);
                }
            }
            return new();
        }

        public async ValueTask<WorkloadSubmissionProgress> ReadAsync(CancellationToken token)
        {
            var stoppedRead = !initialProgressPending && !deploymentPrepared;
            using var initial = initialProgressPending ? timing?.Measure(SubmissionPrefixTimingStage.InitialProgress) : null;
            initialProgressPending = false;
            if (stoppedRead) timing?.Enter(PublicationTimingStage.SameRead);
            try { return await owner.ReadAsync(deployment, generation, token) ?? throw new InvalidDataException("Generation unavailable."); }
            finally { if (stoppedRead) timing?.Pause(); }
        }
        private DurableOperationKey Key(string operation) => new(deployment, generation, OperationId.Create(operation));
        private static string Subject(ProviderInput.Workload subject) => subject.Component.Value + "/" + subject.Id.Value;
    }
}
