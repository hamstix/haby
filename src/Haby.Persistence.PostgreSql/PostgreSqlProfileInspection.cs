using System.Data;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Persistence.PostgreSql;

public sealed class PostgreSqlProfileInspection(IDbContextFactory<ManifestCatalogDbContext> contexts, ConfigurationRenderingCatalog rendering)
{
    public async Task<ProfileInspectionResult> InspectAsync(EnvironmentId environment, ApplicationId application,
        ProfileInspectionEdit? edit, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var view = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var deployment = await (from owner in db.ApplicationDeployments.AsNoTracking()
                                join app in db.Applications.AsNoTracking() on owner.ApplicationRecordId equals app.Id
                                join env in db.Environments.AsNoTracking() on owner.EnvironmentRecordId equals env.Id
                                where app.ApplicationId == application.Value && env.EnvironmentId == environment.Value
                                select owner).SingleOrDefaultAsync(token);
        if (deployment is null) return new(ProfileInspectionStatus.NoBaseline);
        var appliedGeneration = deployment.AppliedGeneration;
        var desiredGeneration = deployment.DesiredGeneration;
        var sources = await db.DeploymentGenerations.AsNoTracking().Where(row => row.DeploymentId == deployment.Id &&
                (row.Generation == appliedGeneration || row.Generation == desiredGeneration))
            .Select(row => new
            {
                row.ApplicationRecordId,
                row.EnvironmentRecordId,
                row.EnvironmentKey,
                row.Presence,
                row.Generation,
                row.RevisionNumber,
                Configuration = row.ConfigurationJson.Length <= ConfigurationDocumentCodec.MaxBytes ? row.ConfigurationJson : null
            })
            .ToArrayAsync(token);
        var applied = appliedGeneration is { } generation ? ReadSnapshot(generation) : null;
        var desired = appliedGeneration == desiredGeneration ? applied : ReadSnapshot(desiredGeneration);
        var baseline = applied ?? desired;
        if (baseline is null) return Result(ProfileInspectionStatus.NoBaseline);
        if (edit?.Component is { } component && !baseline.Manifest.Spec.Components.ContainsKey(component))
            return Result(ProfileInspectionStatus.ComponentNotFound);
        var metadata = new EnvironmentMetadata(EnvironmentRecordId.Parse(deployment.EnvironmentRecordId.ToString()), environment);
        var current = await ConfigurationPlanningCapture.ReadInspectionScopesAsync(db, metadata, baseline.Manifest, token);
        ConfigurationProfileRevision? selected = null;
        IReadOnlyList<ConfigurationPlanningScope>? proposed = null;
        if (edit is not null)
        {
            var decision = edit.Decision;
            if (decision is ProfileDecision.SelectVariant choice)
            {
                selected = (await PostgreSqlConfigurationProfileStore.ReadVariantsAsync(db, [choice], token)).SingleOrDefault();
                if (selected is null) return Result(ProfileInspectionStatus.VariantNotFound);
                decision = new ProfileDecision.Use(selected.Reference, choice.Variant);
            }
            ProfileAssignmentTarget target = edit.Component is null ? new ProfileAssignmentTarget.Application(application) :
                new ProfileAssignmentTarget.Component(application, edit.Component);
            proposed = [.. current.Select(scope => scope.Target != target ? scope : scope with
            {
                Declaration = new(target, scope.Declaration.Decisions.Where(item => item.ProfileId != edit.Profile)
                    .Concat(decision is null ? [] : [decision]))
            })];
        }
        var references = current.SelectMany(scope => scope.Declaration.Decisions).OfType<ProfileDecision.Use>()
            .Select(decision => decision.Reference).Where(reference => reference != selected?.Reference).Distinct().ToArray();
        var profiles = await PostgreSqlConfigurationProfileStore.ReadExactAsync(db, references, token);
        return Result(applied is null ? ProfileInspectionStatus.NoBaseline : ProfileInspectionStatus.Found,
            ProfileInspection.Compare(baseline, applied, desired, current, proposed,
                selected is null ? profiles : [.. profiles, selected], rendering));

        ConfigurationPlanningSnapshot? ReadSnapshot(long generation)
        {
            var source = sources.SingleOrDefault(row => row.Generation == generation);
            if (source is null || source.ApplicationRecordId != deployment.ApplicationRecordId ||
                source.EnvironmentRecordId != deployment.EnvironmentRecordId || source.EnvironmentKey != environment.Value)
                throw new InvalidDataException("Profile inspection source is unavailable.");
            if (source.Presence == nameof(DesiredPresence.Absent)) return null;
            if (source.Presence != nameof(DesiredPresence.Present) || source.Configuration is null)
                throw new InvalidDataException("Profile inspection configuration is unavailable.");
            var revision = ManifestRevisionRef.Create(ApplicationRecordId.Parse(source.ApplicationRecordId.ToString()),
                ManifestRevisionNumber.Create(source.RevisionNumber));
            var snapshot = ConfigurationPlanningSnapshotCodec.Decode(source.Configuration, revision);
            if (snapshot.Manifest.ApplicationId != application) throw new InvalidDataException("Profile inspection owner mismatch.");
            return snapshot;
        }

        ProfileInspectionResult Result(ProfileInspectionStatus status, IReadOnlyList<ProfileInspectionComponent>? components = null) =>
            new(status, appliedGeneration, desiredGeneration, desiredGeneration > (appliedGeneration ?? 0), components,
                applied?.Revision.RevisionNumber.Value, desired?.Revision.RevisionNumber.Value);
    }
}
