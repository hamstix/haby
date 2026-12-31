using System.Data;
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
        try
        {
            return await serialization.RunAsync(new(deployment, generation, OperationId.Create("submission")), async () =>
            {
                var timing = PublicationFailureTiming.TryStart(logger);
                var steps = new Steps(this, deployment, generation, actor, handoff, timing);
                var result = await new SubmitWorkloadGeneration(steps).ExecuteAsync(budget.Token);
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

    public ValueTask<WorkloadSubmissionProgress?> ReadAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation, CancellationToken token) =>
        ReadAsync(deployment, generation, token, null);

    private async ValueTask<WorkloadSubmissionProgress?> ReadAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation, CancellationToken token,
        WorkloadSubmitInvocation? submission)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == Guid.Parse(deployment.ToString()) && x.Generation == generation.Value, token);
        return source is { InternalEffects: true } ? await ReadProgressAsync(db, source, deployment, generation, token, submission) : null;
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
        DeploymentGenerationRow source, ApplicationDeploymentId deployment, DeploymentGeneration generation, CancellationToken token,
        WorkloadSubmitInvocation? submission = null)
    {
        try { return await actions.ReadSubmissionAsync(db, source, configuration, token, submission); }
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
        private ProviderInput.Workload[] companionSubjects = [];
        private WorkloadAdoptionIntent? adoption;
        private WorkloadGenerationInspection? dependencies;
        private bool withdraw;
        private WorkloadSubmitInvocation? submission;
        public async ValueTask<WorkloadSubmissionStep> InspectAsync(CancellationToken token)
        {
            using var measurement = timing?.Measure(SubmissionPrefixTimingStage.Inspect);
            var inspection = await WorkloadGenerationAuthority.InspectAsync(owner.Contexts, owner.Configuration, owner.Actions,
                owner.DeploymentAction, owner.Identity.ActionContract, deployment, generation, token);
            if (inspection.Reason is not null) return new(inspection.Reason);
            adoption = inspection.Adoption;
            withdraw = inspection.Release is { Removed.Length: > 0 };
            if (inspection.HandoffRefusal(handoff) is { } refusal) return new(refusal);
            if (adoption is not null || inspection.Release is { Added.Length: > 0 }) dependencies = inspection;
            accepted = inspection.Accepted!; subjects = inspection.Subjects; companionSubjects = inspection.CompanionSubjects ?? [];
            return new();
        }

        public async ValueTask<WorkloadSubmissionStep> RecoverAsync(CancellationToken token)
        {
            using var measurement = timing?.Measure(SubmissionPrefixTimingStage.Recover);
            // Saved immutable history is inspected before current-authority preparation.
            var selected = subjects.Concat(companionSubjects).Distinct().ToArray();
            ILookup<(string Component, string Workload), string>? pending = null;
            for (var index = 0; index < selected.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var subject = selected[index];
                if (pending is null)
                {
                    var remaining = selected[index..];
                    var components = remaining.Select(item => item.Component.Value).ToArray();
                    var workloads = remaining.Select(item => item.Id.Value).ToArray();
                    await using var db = await owner.Contexts.CreateDbContextAsync(token);
                    var intents = db.ActionIntents.FromSqlInterpolated($"""
                        SELECT intent.* FROM unnest({components}, {workloads}) AS selected(component, local_id)
                        JOIN durable_action_intents intent ON intent.deployment_id = {Guid.Parse(deployment.ToString())}
                            AND intent.generation = {generation.Value} AND intent.component = selected.component AND intent.local_id = selected.local_id
                        """).AsNoTracking();
                    var rows = await (from intent in intents
                                      join operation in db.DurableOperations.AsNoTracking() on new { intent.DeploymentId, intent.Generation, intent.OperationId }
                                          equals new { operation.DeploymentId, operation.Generation, operation.OperationId }
                                      where operation.State == "Dispatching" || operation.State == "NeedsAttention"
                                      orderby intent.CreatedAt, intent.OperationId
                                      select new { intent.Component, intent.LocalId, intent.OperationId }).ToArrayAsync(token);
                    pending = rows.ToLookup(row => (row.Component, row.LocalId), row => row.OperationId);
                }
                var operations = pending[(subject.Component.Value, subject.Id.Value)];
                foreach (var operation in operations)
                {
                    var key = Key(operation);
                    token.ThrowIfCancellationRequested();
                    var failure = await CaptureInvocationAsync(token);
                    if (failure is not null) return new(failure, Subject(subject), true);
                    var result = await owner.Actions.ObserveSubmitActionAsync(submission!, key, actor, token);
                    if (result.Outcome != InternalActionOutcome.Confirmed) return new(result.Code, Subject(subject), true);
                }
                // Observation crosses an external and catalog boundary. Read the
                // remaining subjects again before selecting any later recovery.
                if (operations.Any()) pending = null;
            }
            if (withdraw)
            {
                var failure = await CaptureInvocationAsync(token);
                if (failure is not null) return new(failure, RequiresInspection: true);
                var recovery = await owner.Actions.WithdrawAsync(submission!, actor, recoverOnly: true, token);
                if (recovery.Reason is not null) return recovery;
            }
            initialProgressPending = true;
            return new();
        }
        private async Task<string?> CaptureInvocationAsync(CancellationToken token)
        {
            if (submission is not null) return null;
            var captured = await owner.Actions.CaptureSubmitAsync(accepted, token);
            submission = captured.Invocation;
            return submission is not null ? null : captured.Status switch
            {
                ResourceReuseValidationStatus.Conflict => "resource-reuse-conflict",
                ResourceReuseValidationStatus.Connectivity => "resource-reuse-connectivity",
                _ => "resource-reuse-unavailable"
            };
        }

        private bool initialProgressPending;
        private bool deploymentPrepared;

        public async ValueTask<WorkloadSubmissionStep> ValidateReplacementsAsync(WorkloadSubmissionStage stage, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (adoption is not { RequiresReplacement: true }) return new();
            var failure = await CaptureInvocationAsync(token);
            if (failure is not null) return new(failure, RequiresInspection: true);
            var progress = await owner.Actions.ReplacementProgressAsync(submission!, stage == WorkloadSubmissionStage.Deployment, token);
            return await owner.Configuration.CheckReplacementAsync(submission!.Source, progress, token)
                ? new() : new("replacement-proof-unavailable", RequiresInspection: true);
        }

        public async ValueTask<WorkloadSubmissionStep> PrepareAsync(WorkloadSubmissionStage stage, CancellationToken token)
        {
            switch (stage)
            {
                case WorkloadSubmissionStage.Documents:
                    {
                        using var measurement = timing?.Measure(SubmissionPrefixTimingStage.Documents);
                        var failure = await CaptureInvocationAsync(token);
                        if (failure is not null) return new(failure, RequiresInspection: true);
                        if (companionSubjects.Length != 0)
                        {
                            var companions = await CompanionEffectsAsync(token);
                            if (companions.Reason is not null) return companions;
                        }
                        if (dependencies is not null)
                        {
                            var takeover = await AdoptionEffectsAsync(AdoptionObjectAction.Adopt, token);
                            if (takeover.Reason is not null) return takeover;
                        }
                        var prepared = await owner.Configuration.PrepareCoreAsync(accepted, actor, token, submission);
                        return prepared.Failure is null && !prepared.Cancelled ? new() : new(prepared.Cancelled ? "cancelled" : "configuration-incomplete", prepared.Failed is { } target ? target.Component.Value + "/" + target.Document.Value : null, true);
                    }
                case WorkloadSubmissionStage.Identity:
                    {
                        using var measurement = timing?.Measure(SubmissionPrefixTimingStage.Identity);
                        if (dependencies is not null)
                        {
                            var created = await AdoptionEffectsAsync(AdoptionObjectAction.Create, token);
                            if (created.Reason is not null) return created;
                        }
                        var identities = await owner.Identity.PrepareCoreAsync(submission!, actor, token, timing);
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
                        foreach (var subject in subjects)
                        {
                            token.ThrowIfCancellationRequested();
                            if (adoption is { RequiresReplacement: true } && WorkloadAdoptionAction.Replaces(adoption.RequireMember(subject).Member))
                            {
                                string remove;
                                await using (var db = await owner.Contexts.CreateDbContextAsync(token))
                                {
                                    var source = await submission!.RequireSourceAsync(db, token);
                                    remove = (await owner.Actions.AdoptionSubmissionActionAsync(db, source, subject,
                                        WorkloadAdoptionAction.Delete, token, submission.Inputs)).Contract.Action;
                                }
                                var deleted = await owner.Actions.SubmitActionAsync(submission!, subject, remove,
                                    WorkloadAdoptionAction.Request(subject, WorkloadAdoptionAction.Delete), actor, token);
                                if (deleted.Outcome != InternalActionOutcome.Confirmed) return new(deleted.Code, Subject(subject), true);
                            }
                            string request;
                            string action;
                            timing?.BeginDeploymentSubject();
                            await using (var db = await owner.Contexts.CreateDbContextAsync(token))
                            {
                                var source = await submission!.RequireSourceAsync(db, token);
                                action = await owner.Actions.DeploymentSubmissionActionAsync(db, source, subject, owner.DeploymentAction, token);
                                var existing = await db.ActionIntents.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId &&
                                    x.Generation == source.Generation && x.Component == subject.Component.Value && x.LocalId == subject.Id.Value && x.ActionContract == action, token);
                                request = existing?.RequestId ?? InternalDurableActions.DeploymentRequest(subject);
                            }
                            timing?.CompleteDeployment();
                            timing?.EnterDeployment(SubmissionDeploymentBoundary.Accept);
                            var result = await owner.Actions.SubmitActionAsync(submission!, subject, action, request, actor, token, deploymentTiming: timing);
                            if (result.Outcome != InternalActionOutcome.Confirmed) return new(result.Code, Subject(subject), true);
                        }
                        if (withdraw)
                        {
                            var withdrawal = await owner.Actions.WithdrawAsync(submission!, actor, recoverOnly: false, token);
                            if (withdrawal.Reason is not null) return withdrawal;
                        }
                        else if (subjects.Length == 0)
                            await owner.Actions.CaptureRetainedSubmissionAsync(submission!, token);
                        deploymentPrepared = true;
                        return new();
                    }
                default: throw new InvalidOperationException("Unknown submission stage.");
            }
        }
        private async ValueTask<WorkloadSubmissionStep> CompanionEffectsAsync(CancellationToken token)
        {
            foreach (var subject in companionSubjects)
            {
                var member = submission!.Graph.WorkloadUpdate!.Document.Members.Single(item => item.Component == subject.Component.Value && item.Workload == subject.Id.Value);
                foreach (var companion in member.CompanionUpdates!)
                {
                    token.ThrowIfCancellationRequested();
                    string action;
                    await using (var db = await owner.Contexts.CreateDbContextAsync(token))
                    {
                        var source = await submission.RequireSourceAsync(db, token);
                        action = (await owner.Actions.AdoptionSubmissionActionAsync(db, source, subject, companion.Member, token, submission.Inputs)).Contract.Action;
                    }
                    var result = await owner.Actions.SubmitActionAsync(submission, subject, action, WorkloadAdoptionAction.Request(subject, companion.Member), actor, token, actionMember: companion.Member);
                    if (result.Outcome != InternalActionOutcome.Confirmed) return new(result.Code, Subject(subject) + "/" + companion.Member, true);
                }
            }
            return new();
        }
        private async ValueTask<WorkloadSubmissionStep> AdoptionEffectsAsync(AdoptionObjectAction phase, CancellationToken token)
        {
            foreach (var subject in subjects)
            {
                if (dependencies!.DependenciesFor(subject) is not { } member) continue;
                foreach (var item in member.Objects.Where(x => x.Action == phase && WorkloadAdoptionAction.IsDependency(x.Role)))
                {

                    token.ThrowIfCancellationRequested();
                    var request = WorkloadAdoptionAction.Request(subject, item.Role);
                    string action;
                    await using (var db = await owner.Contexts.CreateDbContextAsync(token))
                    {
                        var source = await submission!.RequireSourceAsync(db, token);
                        var handler = await owner.Actions.AdoptionSubmissionActionAsync(db, source, subject, item.Role, token, submission.Inputs);
                        if (handler.EstablishesIdentity) continue; // Existing identity/publication path owns this action.
                        action = handler.Contract.Action;
                    }
                    var result = await owner.Actions.SubmitActionAsync(submission!, subject, action, request, actor, token, actionMember: WorkloadAdoptionAction.Member(item.Role));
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
            try { return await owner.ReadAsync(deployment, generation, token, submission) ?? throw new InvalidDataException("Generation unavailable."); }
            finally { if (stoppedRead) timing?.Pause(); }
        }
        private DurableOperationKey Key(string operation) => new(deployment, generation, OperationId.Create(operation));
        private static string Subject(ProviderInput.Workload subject) => subject.Component.Value + "/" + subject.Id.Value;
    }
}
