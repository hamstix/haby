using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    private static Task<ProviderAdapterKey> SubmissionProviderAsync(ManifestCatalogDbContext db, ExactProviderResolution exact, CancellationToken token)
    {
        var provider = Guid.Parse(exact.Instance.ToString());
        return (from owner in db.ProviderInstances.AsNoTracking()
                join revision in db.ProviderConfigurationRevisions.AsNoTracking() on owner.Id equals revision.ProviderInstanceId
                where owner.Id == provider && revision.RevisionNumber == exact.Configuration.Value
                select new ProviderAdapterKey(owner.ProviderKindId, revision.ConfigurationShapeId, exact.Implementation.Value))
            .SingleAsync(token);
    }

    private static bool MatchesSubmission(IInternalActionHandler handler, string subject, ProviderAdapterKey key) =>
        handler.Contract.Subject == subject && handler.Contract.ProviderKind == key.ProviderKind &&
        handler.Contract.Configuration == key.ConfigurationContract && handler.Contract.Implementation == key.ImplementationId;

    internal async Task RequireSubmissionSupportAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        IReadOnlyDictionary<ProviderInput.Workload, IReadOnlyList<ManifestLocalId>> selection, string deploymentAction, string identityAction, CancellationToken token)
    {
        var inputs = source.Inputs();
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        foreach (var pair in selection)
        {
            var key = await SubmissionProviderAsync(db, inputs.Providers.Entries[pair.Key], token);
            var subject = inputs.Configuration!.Manifest.Spec.Components[pair.Key.Component].Workloads[pair.Key.Id].Type.Value;
            bool Matches(IInternalActionHandler handler) => MatchesSubmission(handler, subject, key);
            var selected = SubmissionDeploymentHandler(graph, pair.Key, deploymentAction, Matches);
            if (pair.Value.Count > 0 || graph.WorkloadUpdate?.Document.Members.Any(item =>
                    item.RetainsDelivery && item.Component == pair.Key.Component.Value && item.Workload == pair.Key.Id.Value) == true)
            {
                var identity = IdentitySubmissionHandler(identityAction, Matches);
                graph.WorkloadUpdate?.Document.Release?.Addition(pair.Key)?.RequireHandler("service-account", identity);
            }
            if (graph.WorkloadUpdate is not null && selected is not IInternalRecipientObserver)
                throw new InvalidDataException("Exact submission support unavailable.");
        }
    }

    // Retained members are absent from the write selection. Check the full
    // held roster against its Applied predecessor before submission and at closure.
    internal async Task RequireUpdateMaintenanceAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurableOperationGraph graph, CancellationToken token)
    {
        var document = graph.WorkloadUpdate!.Document;
        var starts = new Dictionary<Guid, int>();
        await RequireMaintenanceBaselinesAsync(db, source.DeploymentId, document.BaselineGeneration, document.Members, token, starts, document.Release);
        if (starts.Count == 0) return;
        var inputs = source.Inputs();
        foreach (var member in document.Members)
        {
            if (member.Maintenance is not { StopReference: not null } hold) continue;
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
            var provider = await SubmissionProviderAsync(db, inputs.Providers.Entries[subject], token);
            var contract = inputs.Providers.Declaration.Spec.Components[subject.Component].Workloads[subject.Id].Type.Value;
            if (SubmissionDeploymentHandler(graph, subject, string.Empty, h => MatchesSubmission(h, contract, provider)) is not IInternalWorkloadUpdatePlanner planner ||
                !starts.TryGetValue(member.ManagedIdentity, out var previous) ||
                member.StartReplicas != (planner.SupersedingReplicas(member.Delta, hold)?.Target ?? previous))
                throw new InvalidDataException("Stopped Workload Start target differs.");
        }
    }

    private IInternalActionHandler IdentitySubmissionHandler(string action, Func<IInternalActionHandler, bool> matches)
    {
        var candidates = handlers.Where(h => matches(h) && h.EstablishesIdentity && h.Contract.Action == action).ToArray();
        return candidates is [var handler] ? handler : throw new InvalidDataException("Exact runtime identity support unavailable.");
    }

    internal async Task<string> RuntimeIdentitySubmissionActionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ProviderInput.Workload subject, string initialAction, CancellationToken token)
    {
        var inputs = source.Inputs();
        var key = await SubmissionProviderAsync(db, inputs.Providers.Entries[subject], token);
        var contract = inputs.Providers.Declaration.Spec.Components[subject.Component].Workloads[subject.Id].Type.Value;
        var identity = IdentitySubmissionHandler(initialAction, h => MatchesSubmission(h, contract, key));
        DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document.Release?.Addition(subject)?
            .RequireHandler("service-account", identity);
        return identity.Contract.Action;
    }

    private IInternalActionHandler SubmissionDeploymentHandler(DurableOperationGraph graph, ProviderInput.Workload subject,
        string initialAction, Func<IInternalActionHandler, bool> matches)
    {
        var addition = graph.WorkloadUpdate?.Document.Release?.Addition(subject);
        if (addition is not null)
        {
            var dependencies = new WorkloadAdoptionIntent([addition.Member]).RequiresDependencies;
            var registered = handlers.Where(h => matches(h) && h is IInternalReadinessHandler && !h.UpdatesObject &&
                (dependencies ? h.AdoptionEffectRole == "target" : h.AdoptionEffectRole is null && h.Contract.Action == initialAction)).ToArray();
            if (registered is not [var initialHandler]) throw new InvalidDataException("Release deployment unavailable or ambiguous.");
            addition.RequireHandler("deployment", initialHandler);
            return initialHandler;
        }
        var updating = graph.IncompleteSupersession is not null
            ? graph.WorkloadUpdate!.Document.Members.Any(member => member.Component == subject.Component.Value && member.Workload == subject.Id.Value)
            : graph.WorkloadUpdate is not null;
        var candidates = handlers.Where(h => matches(h) && h is IInternalReadinessHandler && h.UpdatesObject == updating &&
            (graph.Acquisitions.WorkloadDependencies is null
                ? h.AdoptionEffectRole is null && (updating || h.Contract.Action == initialAction)
                : h.AdoptionEffectRole == "target")).ToArray();
        if (candidates is not [var handler]) throw new InvalidDataException("Exact member deployment action unavailable or ambiguous.");
        if (graph.IncompleteSupersession?.InitialMembers.SingleOrDefault(member => member.Component == subject.Component.Value && member.Workload == subject.Id.Value) is { } initial &&
            (handler.Contract.Action != initial.Action || handler.Contract.OutputContract != initial.OutputContract))
            throw new InvalidDataException("Frozen initial action contract differs.");
        return handler;
    }

    internal async Task<string> DeploymentSubmissionActionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ProviderInput.Workload subject, string initialAction, CancellationToken token)
    {
        var inputs = source.Inputs();
        var key = await SubmissionProviderAsync(db, inputs.Providers.Entries[subject], token);
        var contract = inputs.Configuration!.Manifest.Spec.Components[subject.Component].Workloads[subject.Id].Type.Value;
        return SubmissionDeploymentHandler(DurableOperationGraphCodec.Decode(source.GraphJson), subject, initialAction,
            h => MatchesSubmission(h, contract, key)).Contract.Action;
    }

    internal async Task<IInternalActionHandler> AdoptionSubmissionActionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ProviderInput.Workload subject, string role, CancellationToken token, DurablePlanningInputs? frozenInputs = null)
    {
        var inputs = frozenInputs ?? source.Inputs();
        var key = await SubmissionProviderAsync(db, inputs.Providers.Entries[subject], token);
        var contract = inputs.Configuration!.Manifest.Spec.Components[subject.Component].Workloads[subject.Id].Type.Value;
        var handler = WorkloadAdoptionAction.Require(handlers.Where(h => !h.UpdatesObject && MatchesSubmission(h, contract, key)), role);
        DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document.Release?.Addition(subject)?.RequireHandler(role, handler);
        return handler;
    }

    internal async Task CaptureRetainedSubmissionAsync(WorkloadSubmitInvocation submission, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        if (submission.Graph.WorkloadUpdate?.Document.Members.All(member => member.RetainsDeployment) != true ||
            !await submission.HasCurrentAuthorityAsync(db, typedCodecs, token))
            throw new InvalidDataException("A retained submission requires the exact accepted Resource stage.");
        var source = await submission.RequireSourceAsync(db, token);
        if ((await InspectSubmittedAsync(db, source, persist: true, token, submission: submission, authorizeRetained: true)).Checkpoint is null)
            throw new InvalidDataException("Retained submission proof unavailable.");
        await db.SaveChangesAsync(token);
        token.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None);
    }

    internal async Task<WorkloadSubmissionProgress> ReadSubmissionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        InternalWorkloadConfiguration preparation, CancellationToken token, WorkloadSubmitInvocation? submission = null)
    {
        var set = await InspectSubmittedAsync(db, source, false, token, completedRead: true, submission: submission);
        var (selection, rows) = await preparation.ReadSelectionAsync(db, source, token);
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == source.DeploymentId, token);
        var resources = await DurableAggregateCompletion.ReadAsync(db, source, token, true, completedRead: true);
        var members = new List<WorkloadSubmissionMember>();
        var deploymentActions = handlers.Where(h => h is IInternalReadinessHandler).Select(h => h.Contract.Action).ToArray();
        foreach (var pair in selection.OrderBy(x => x.Key.Component.Value, StringComparer.Ordinal).ThenBy(x => x.Key.Id.Value, StringComparer.Ordinal))
        {
            var subject = pair.Key;
            var documents = rows.Where(x => x.Component == subject.Component.Value && x.Workload == subject.Id.Value).ToArray();
            foreach (var document in documents)
            {
                if (resources is null || document.CheckpointId != resources.Id || document.InputFingerprint != source.Fingerprint ||
                    !pair.Value.Any(x => x.Value == document.Document)) throw new InvalidDataException("Prepared recipient proof mismatch.");
                var saved = await PostgreSqlConfigurationDocumentStore.RequireStoredPreparationAsync(db, source,
                    new(ApplicationDeploymentId.Parse(source.DeploymentId.ToString()), DeploymentGeneration.Create(source.Generation), subject.Component,
                        ManifestLocalId.Create(document.Document)), token);
                if (saved.Metadata.Id.ToString() != document.RevisionId.ToString() || saved.Metadata.Actor != document.Actor ||
                    saved.Metadata.CreatedAt.AddTicks(-(saved.Metadata.CreatedAt.Ticks % TimeSpan.TicksPerMicrosecond)) != document.CreatedAt)
                    throw new InvalidDataException("Prepared document proof mismatch.");
            }
            var managed = await db.ManagedWorkloads.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId && x.Component == subject.Component.Value && x.Workload == subject.Id.Value, token);
            var binding = managed is null ? null : await db.RuntimeIdentityBindings.AsNoTracking().SingleOrDefaultAsync(x => x.ManagedWorkloadId == managed.Id, token);
            var identity = "notAttempted"; var publication = "notAttempted"; var authority = "notApplicable";
            if (pair.Value.Count == 0) identity = publication = "notApplicable";
            else if (binding is not null)
            {
                await RequireIdentityOriginCoreAsync(db, binding, OriginPurpose.HistoricalRead, token);
                identity = "confirmed"; authority = InternalRuntimePublication.BindingState(binding).Status == "Prepared" ? "available" : "revoked";
                var permissions = await db.RuntimeConfigurationPermissions.AsNoTracking().Where(x => x.BindingId == binding.Id).ToArrayAsync(token);
                var exact = documents.Select(x => x.RevisionId).ToArray();
                var published = 0;
                foreach (var document in exact)
                {
                    var permission = permissions.SingleOrDefault(x => x.RevisionId == document);
                    if (permission is null) { authority = authority == "revoked" ? authority : "unavailable"; continue; }
                    _ = InternalRuntimePublication.PermissionState(permission);
                    // Original publication proof and current permission are deliberately separate.
                    var origin = RuntimePublicationCodec.Origin(permission.OriginPayload);
                    var receipt = await db.RuntimePublicationReceipts.AsNoTracking().SingleOrDefaultAsync(x => x.RequestKey == InternalRuntimePublicationPreparation.Key(origin, document), token);
                    if (receipt is null) throw new InvalidDataException("Publication origin unavailable.");
                    var original = InternalRuntimePublication.ReadReceipt(receipt);
                    if (original.Outcome != RuntimePublicationOutcome.Published || original.Request.Origin != origin || original.Request.Binding != binding.Id || original.Request.Revision != document ||
                        origin.Deployment != source.DeploymentId || origin.Generation != source.Generation || origin.ManagedWorkload != managed!.Id ||
                        origin.Component != subject.Component.Value || origin.Workload != subject.Id.Value || origin.Checkpoint != resources!.Id)
                        throw new InvalidDataException("Publication origin mismatch.");
                    published++;
                    if (permission.Status == "Revoked") authority = "revoked";
                }
                publication = published == pair.Value.Count ? "published" : published > 0 ? "partial" : "notAttempted";
            }
            else if (pair.Value.Count > 0)
            {
                authority = "unavailable";
                var identityActions = handlers.Where(h => h.EstablishesIdentity).Select(h => h.Contract.Action).ToArray();
                var account = await db.ActionIntents.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation &&
                    x.Component == subject.Component.Value && x.LocalId == subject.Id.Value && identityActions.Contains(x.ActionContract), token);
                if (account is not null)
                {
                    var operation = await db.DurableOperations.AsNoTracking().SingleAsync(x => x.DeploymentId == account.DeploymentId && x.Generation == account.Generation && x.OperationId == account.OperationId, token);
                    identity = operation.State is "Pending" or "Preparing" ? "pending" : "uncertain";
                }
            }
            var confirmed = set.Members.SingleOrDefault(x => x.Subject == Logical(subject));
            var intent = await db.ActionIntents.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation &&
                x.Component == subject.Component.Value && x.LocalId == subject.Id.Value && deploymentActions.Contains(x.ActionContract), token);
            var state = intent is null ? null :
                confirmed is not null && SameConfirmationIntent(intent, confirmed.Loaded.Intent) &&
                db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel == System.Data.IsolationLevel.RepeatableRead
                    ? confirmed.Loaded.Operation
                    : await db.DurableOperations.AsNoTracking().SingleAsync(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation && x.OperationId == intent.OperationId, token);
            members.Add(new(subject.Component.Value, subject.Id.Value,
                pair.Value.Count == 0 ? "notApplicable" : documents.Length == pair.Value.Count ? "prepared" : documents.Length > 0 ? "partial" : "notAttempted",
                identity, publication, confirmed is not null ? "confirmed" : state is null ? "notAttempted" : state.State == "Pending" || state.State == "Preparing" ? "pending" : "uncertain", authority, intent?.OperationId));
        }
        var evidence = await db.ActionIntents.AsNoTracking().AnyAsync(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation, token) || rows.Length > 0;
        return new(source.DeploymentId.ToString(), source.Generation, owner.DesiredGeneration, owner.AppliedGeneration,
            set.Checkpoint is not null ? "submitted" : evidence ? "partial" : "notSubmitted", resources?.Id, set.Checkpoint, members, set.RetainedWorkloads)
        { RemovedWorkloads = set.RemovedWorkloads };
    }
}
