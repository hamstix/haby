using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class PostgreSqlDurableDeploymentPlanner
{
    // Friend-only composition supplies exact handlers. Preparation is pure; these
    // preview identities are never persisted as an intent, attempt or result.
    internal async Task<bool> AdmitInternalWorkloadsAsync(ManifestCatalogDbContext db, DurablePlanningInputs inputs,
        string applicationVersion, IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token, DurableOperationGraph? graph = null)
    {
        try { _ = await SelectInternalDocumentsAsync(db, inputs, applicationVersion, handlers, token, graph); return true; }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        { return false; }
    }
    internal async Task<IReadOnlyDictionary<ProviderInput.Workload, IReadOnlyList<ManifestLocalId>>> SelectInternalDocumentsAsync(
        ManifestCatalogDbContext db, DurablePlanningInputs inputs, string applicationVersion,
        IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token, DurableOperationGraph? graph = null)
    {
        WorkloadAdoptionIntent? retained = null;
        if (graph?.Baseline is { } baseline && inputs.Acquisitions.WorkloadAdoption is null)
        {
            var id = Guid.Parse(baseline.Deployment.ToString());
            var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x =>
                x.DeploymentId == id && x.Generation == baseline.Generation && x.Fingerprint == baseline.Fingerprint, token);
            retained = source?.Inputs().Acquisitions.WorkloadAdoption;
            if (retained?.Source != AdoptionConfigurationSource.PreviousSource) retained = null;
        }
        inputs.Validate();
        var spec = inputs.Providers.Declaration.Spec;
        if (spec.Parameters.Count != 0 || spec.Exports.Count != 0) throw new InvalidDataException("Internal preparation admission refused.");
        var subjects = inputs.Providers.Entries.Values.Where(x => x.Input is ProviderInput.Workload).ToArray();
        if (subjects.Length == 0) throw new InvalidDataException("Internal preparation admission refused.");
        var selected = new Dictionary<ProviderInput.Workload, IReadOnlyList<ManifestLocalId>>();
        var key = new DurableOperationKey(ApplicationDeploymentId.New(), DeploymentGeneration.Create(1), OperationId.Create("admission"));
        foreach (var exact in subjects)
        {
            var subject = (ProviderInput.Workload)exact.Input;
            var contract = spec.Components[subject.Component].Workloads[subject.Id].Type.Value;
            var provider = Guid.Parse(exact.Instance.ToString());
            var environment = Guid.Parse(inputs.Environment.ToString());
            var instance = await db.ProviderInstances.AsNoTracking().SingleOrDefaultAsync(x => x.Id == provider && x.EnvironmentRecordId == environment, token);
            var revision = await db.ProviderConfigurationRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.ProviderInstanceId == provider &&
                x.EnvironmentRecordId == environment && x.RevisionNumber == exact.Configuration.Value && x.IsSealed, token);
            if (instance is null || revision is null || revision.ImplementationId != exact.Implementation.Value ||
                !await CodecAvailableAsync(db, revision, token) || exact.Placement is null) throw new InvalidDataException("Internal preparation admission refused.");
            var adoption = inputs.Acquisitions.WorkloadAdoption;
            var matches = handlers.Where(x => !x.UpdatesObject && !x.EstablishesIdentity &&
                x.AdoptionEffectRole == (adoption is null ? null : "target") && x.Contract.Subject == contract && x.Contract.ProviderKind == instance.ProviderKindId &&
                x.Contract.Configuration == revision.ConfigurationShapeId && x.Contract.Implementation == exact.Implementation.Value).ToArray();
            if (matches is not [var handler]) throw new InvalidDataException("Internal preparation admission refused.");
            var context = new InternalActionContext(key, inputs, subject, exact, PreparedConfiguration(instance.ProviderKindId, revision),
                applicationVersion, Guid.CreateVersion7(), Guid.CreateVersion7(), InternalPlacementInput.Decode(exact.Placement).Declaration);
            if (adoption is not null)
            {
                var (member, index) = adoption.RequireMember(subject);
                foreach (var item in member.Objects)
                {
                    _ = WorkloadAdoptionAction.Require(handlers.Where(x => !x.UpdatesObject && x.Contract.Subject == contract &&
                        x.Contract.ProviderKind == instance.ProviderKindId && x.Contract.Configuration == revision.ConfigurationShapeId &&
                        x.Contract.Implementation == exact.Implementation.Value), adoption.Source, item.Role);
                }
                context = context with
                {
                    Adoption = graph?.AdoptionProof.ElementAtOrDefault(index)
                    ?? throw new InvalidDataException("Archived adoption proof unavailable.")
                };
            }
            if (retained is not null) context = context with { RetainedAdoption = retained.RequireMember(subject).Member };
            var documents = handler.PreparationDocuments(context);
            if (documents.Distinct().Count() != documents.Count || documents.Any(id =>
                !inputs.Configuration!.Layouts.Single(x => x.Component == subject.Component).Documents.Any(d => d.Definition.Id == id)))
                throw new InvalidDataException("Invalid preparation document selection.");
            selected.Add(subject, documents);
        }
        if (selected.Count > ConfigurationApplicationLimits.MaxItems || selected.Values.Sum(x => (long)x.Count) > ConfigurationApplicationLimits.MaxItems)
            throw new InvalidDataException("Preparation selection exceeds its bound.");
        return selected;
    }

    internal async Task<DurableActionPayload[]> CaptureAdoptionAsync(ManifestCatalogDbContext db, DurablePlanningInputs inputs,
        string applicationVersion, IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token, DurableOperationGraph? graph = null)
    {
        var request = inputs.Acquisitions.WorkloadAdoption ?? throw new InvalidDataException("Adoption intent required.");
        var members = request.Members;
        var subjects = inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>().ToHashSet();
        if (!subjects.SetEquals(members.Select(x => new ProviderInput.Workload(ManifestLocalId.Create(x.Component), ManifestLocalId.Create(x.Workload)))))
            throw new InvalidDataException("Adoption declaration coverage mismatch.");
        var result = new List<DurableActionPayload>(members.Length);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            foreach (var member in members)
            {
                var subject = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
                var exact = inputs.Providers.Entries[subject];
                if (Guid.Parse(exact.Instance.ToString()) != member.Provider || exact.Configuration.Value != member.Configuration || exact.Placement is null)
                    throw new InvalidDataException("Adoption Provider scope mismatch.");
                var environment = Guid.Parse(inputs.Environment.ToString());
                var instance = await db.ProviderInstances.AsNoTracking().SingleAsync(x => x.Id == member.Provider && x.EnvironmentRecordId == environment, budget.Token);
                var revision = await db.ProviderConfigurationRevisions.AsNoTracking().SingleAsync(x => x.ProviderInstanceId == member.Provider &&
                    x.EnvironmentRecordId == environment && x.RevisionNumber == member.Configuration && x.IsSealed &&
                    x.ImplementationId == exact.Implementation.Value, budget.Token);
                if (!await CodecAvailableAsync(db, revision, budget.Token))
                    throw new InvalidDataException("Adoption Provider input unavailable.");
                var type = inputs.Providers.Declaration.Spec.Components[subject.Component].Workloads[subject.Id].Type.Value;
                var matching = handlers.Where(x => !x.UpdatesObject && x.AdoptionEffectRole is null && x is IInternalWorkloadAdoptionPlanner && x.Contract.Subject == type &&
                    x.Contract.ProviderKind == instance.ProviderKindId && x.Contract.Configuration == revision.ConfigurationShapeId &&
                    x.Contract.Implementation == revision.ImplementationId).ToArray();
                if (matching is not [IInternalWorkloadAdoptionPlanner planner])
                    throw new InvalidDataException("Adoption capability unavailable.");
                var key = new DurableOperationKey(ApplicationDeploymentId.New(), DeploymentGeneration.Create(1), OperationId.Create("adoption-preview"));
                var context = new InternalActionContext(key, inputs, subject, exact, PreparedConfiguration(instance.ProviderKindId, revision),
                    applicationVersion, Guid.Empty, Guid.Empty, InternalPlacementInput.Decode(exact.Placement).Declaration);
                result.Add(await planner.ObserveAdoptionAsync(context, request.Source, member, budget.Token));
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidDataException("Adoption observation budget expired."); }
        return result.ToArray();
    }

}
