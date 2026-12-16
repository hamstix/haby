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
        inputs.Validate();
        var spec = inputs.Providers.Declaration.Spec;
        if (spec.Exports.Count != 0 || spec.Parameters.Count != 0 && inputs.Configuration?.Parameters is null) throw new InvalidDataException("Internal preparation admission refused.");
        var subjects = inputs.Providers.Entries.Values.Where(x => x.Input is ProviderInput.Workload).ToArray();
        if (subjects.Length == 0) throw new InvalidDataException("Internal preparation admission refused.");
        var retained = graph is not null && graph.Correction is null
            ? await ReadRetainedWorkloadDependenciesAsync(db, graph.Baseline, token) : null;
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
            var adoption = inputs.Acquisitions.WorkloadDependencies;
            var matches = handlers.Where(x => !x.UpdatesObject && !x.EstablishesIdentity &&
                x.AdoptionEffectRole == (adoption is null ? null : "target") && x.Contract.Subject == contract && x.Contract.ProviderKind == instance.ProviderKindId &&
                x.Contract.Configuration == revision.ConfigurationShapeId && x.Contract.Implementation == exact.Implementation.Value).ToArray();
            if (matches is not [var handler]) throw new InvalidDataException("Internal preparation admission refused.");
            var context = new InternalActionContext(key, inputs, subject, exact, PreparedConfiguration(instance.ProviderKindId, revision),
                applicationVersion, Guid.CreateVersion7(), Guid.CreateVersion7(), InternalPlacementInput.Decode(exact.Placement).Declaration);
            if (adoption is not null)
            {
                var (member, index) = adoption.RequireMember(subject);
                foreach (var item in member.Objects.Where(x => WorkloadAdoptionAction.IsDependency(x.Role)))
                {
                    _ = WorkloadAdoptionAction.Require(handlers.Where(x => !x.UpdatesObject && x.Contract.Subject == contract &&
                        x.Contract.ProviderKind == instance.ProviderKindId && x.Contract.Configuration == revision.ConfigurationShapeId &&
                        x.Contract.Implementation == exact.Implementation.Value), item.Role);
                }
                context = context with
                {
                    Adoption = graph?.AdoptionProof.ElementAtOrDefault(index)
                    ?? throw new InvalidDataException("Archived adoption proof unavailable.")
                };
            }
            else if (retained is not null)
                context = context with { RetainedAdoption = retained.RequireMember(subject).Member };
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

    private static async Task<WorkloadAdoptionIntent?> ReadRetainedWorkloadDependenciesAsync(ManifestCatalogDbContext db,
        ResourceReuseBaseline? baseline, CancellationToken token)
    {
        for (var remaining = 256; baseline is not null && remaining > 0; remaining--)
        {
            var deployment = Guid.Parse(baseline.Deployment.ToString());
            var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment &&
                row.Generation == baseline.Generation && row.Fingerprint == baseline.Fingerprint, token);
            var prior = DurableOperationGraphCodec.Decode(source.GraphJson);
            if (prior.Acquisitions.WorkloadDependencies is { } retained) return retained;
            if (prior.WorkloadUpdate is null) return null;
            if (prior.Baseline is not { } ancestor || ancestor.Deployment != baseline.Deployment || ancestor.Generation >= baseline.Generation)
                throw new InvalidDataException("Retained Workload dependency origin differs.");
            baseline = ancestor;
        }
        if (baseline is not null) throw new InvalidDataException("Retained Workload dependency history exceeds bound.");
        return null;
    }

    private sealed record AdoptionObservation(IInternalWorkloadAdoptionPlanner Planner, InternalActionContext Context);

    private async Task<AdoptionObservation[]> PrepareAdoptionObservationsAsync(ManifestCatalogDbContext db,
        DurablePlanningInputs inputs, string applicationVersion, IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token)
    {
        var subjects = inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>().OrderBy(x => x.Component.Value, StringComparer.Ordinal)
            .ThenBy(x => x.Id.Value, StringComparer.Ordinal).ToArray();
        if (subjects.Length is < 1 or > 32)
            throw new InvalidDataException("Adoption declaration coverage mismatch.");
        var prepared = new List<AdoptionObservation>(subjects.Length);
        foreach (var subject in subjects)
        {
            var exact = inputs.Providers.Entries[subject];
            var provider = Guid.Parse(exact.Instance.ToString());
            if (exact.Placement is null)
                throw new InvalidDataException("Adoption Provider scope mismatch.");
            var environment = Guid.Parse(inputs.Environment.ToString());
            var instance = await db.ProviderInstances.AsNoTracking().SingleAsync(x => x.Id == provider && x.EnvironmentRecordId == environment, token);
            var revision = await db.ProviderConfigurationRevisions.AsNoTracking().SingleAsync(x => x.ProviderInstanceId == provider &&
                x.EnvironmentRecordId == environment && x.RevisionNumber == exact.Configuration.Value && x.IsSealed &&
                x.ImplementationId == exact.Implementation.Value, token);
            if (!await CodecAvailableAsync(db, revision, token))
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
            prepared.Add(new(planner, context));
        }
        return prepared.ToArray();
    }

    private static async Task<ObservedWorkloadAcquisition[]> ObserveAdoptionAsync(AdoptionObservation[] prepared,
        WorkloadAcquisitionMode mode, CancellationToken token)
    {
        var result = new ObservedWorkloadAcquisition[prepared.Length];
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            for (var index = 0; index < prepared.Length; index++)
            {
                var observation = prepared[index];
                result[index] = await observation.Planner.ObserveAcquisitionAsync(observation.Context, mode, budget.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidDataException("Adoption observation budget expired."); }
        return result;
    }

}
