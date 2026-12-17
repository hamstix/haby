using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;
using Haby.Manifest;

namespace Haby.Application;

public sealed record AssignmentToken
{
    private AssignmentToken(Guid value) => Value = value;
    public Guid Value { get; }
    public static AssignmentToken New() => new(Guid.CreateVersion7());
    public static AssignmentToken Parse(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty
        ? new(id) : throw new ArgumentException("Invalid assignment token.");
    public override string ToString() => Value.ToString("D");
}
public abstract record AssignmentPrecondition
{
    private AssignmentPrecondition() { }
    public sealed record ExpectedAbsence : AssignmentPrecondition;
    public sealed record ExpectedConcurrencyToken(AssignmentToken Token) : AssignmentPrecondition;
}
public sealed record AssignmentAudit(string TechnicalActorId, DateTimeOffset ChangedAtUtc, ManifestRevisionRef? CheckedRevision);
public sealed record PersistedProfileAssignment(EnvironmentMetadata Environment, ConfigurationProfileAssignment Declaration,
    AssignmentToken Token, AssignmentAudit Audit);
public enum AssignmentOutcome
{
    Valid, InvalidDeclaration, Created, Updated, Unchanged, Found, NotFound, Conflict,
    InvalidContext, EnvironmentNotFound, ApplicationNotFound, ApplicationVersionNotFound, ComponentNotFound, ProfileRevisionNotFound
}
public sealed record AssignmentResult(AssignmentOutcome Outcome, PersistedProfileAssignment? Assignment = null,
    ProfileWireResult<ConfigurationProfileAssignment>? Report = null)
{
    public IReadOnlySet<ProfileId>? NewerVariants { get; init; }
}

/// <summary>Exact accepted scope validation, with no latest-version selection.</summary>
public interface IProfileAssignmentScopeQuery
{
    ValueTask<bool> ApplicationExistsAsync(ApplicationId application, CancellationToken cancellationToken);
    ValueTask<ManifestRevision?> FindVersionAsync(ApplicationId application, ApplicationVersion version, CancellationToken cancellationToken);
}
/// <summary>Atomic unique-scope CAS. Reads must refuse corrupt/unsupported storage.</summary>
public interface IProfileAssignmentStore
{
    ValueTask<PersistedProfileAssignment?> FindAsync(EnvironmentMetadata environment, ProfileAssignmentTarget target, CancellationToken cancellationToken);
    ValueTask<AssignmentResult> ApplyAsync(EnvironmentMetadata environment, ConfigurationProfileAssignment declaration,
        AssignmentPrecondition precondition, AssignmentAudit audit, CancellationToken cancellationToken);
}

/// <summary>Trusted assignment administration; deliberately has no SecretStore or Provider dependency.</summary>
public sealed class ProfileAssignmentAdministration(IEnvironmentCatalog environments, IProfileAssignmentScopeQuery scopes,
    IConfigurationProfileRevisionQuery profiles, IProfileAssignmentStore assignments, TimeProvider clock,
    IConfigurationProfileVariantQuery? variants = null)
{
    public static ProfileWireResult<ConfigurationProfileAssignment> Validate(ReadOnlyMemory<byte> payload, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return ProfilePayloadParser.ParseAssignment(payload);
    }

    public async ValueTask<AssignmentResult> GetAsync(string environment, ProfileAssignmentTarget target, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        EnvironmentId name;
        try { name = EnvironmentId.Create(environment); }
        catch (ArgumentException) { return new(AssignmentOutcome.InvalidContext); }
        var scope = await environments.GetAsync(name, token);
        if (scope is null) return new(AssignmentOutcome.EnvironmentNotFound);
        var found = await assignments.FindAsync(scope, target, token);
        return found is null ? new(AssignmentOutcome.NotFound) :
            await WithFreshnessAsync(new(AssignmentOutcome.Found, found), token);
    }

    public async ValueTask<AssignmentResult> ApplyAsync(ReadOnlyMemory<byte> payload, string environment, string? applicationVersion,
        AssignmentPrecondition precondition, string actor, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(precondition);
        if (precondition is AssignmentPrecondition.ExpectedConcurrencyToken { Token: null }) throw new ArgumentException("Missing token.");
        if (string.IsNullOrEmpty(actor) || actor.Length > 256 || actor.Any(char.IsControl)) throw new ArgumentException("Invalid actor.");
        var parsed = Validate(payload, token);
        if (!parsed.IsSuccess) return new(AssignmentOutcome.InvalidDeclaration, Report: parsed);
        var declaration = parsed.Declaration!;
        EnvironmentId name;
        ApplicationVersion? version = null;
        try
        {
            name = EnvironmentId.Create(environment);
            if (declaration.Target is ProfileAssignmentTarget.Component)
            {
                if (applicationVersion is null) return new(AssignmentOutcome.InvalidContext);
                version = ApplicationVersion.Create(applicationVersion);
            }
            else if (applicationVersion is not null) return new(AssignmentOutcome.InvalidContext);
        }
        catch (ArgumentException) { return new(AssignmentOutcome.InvalidContext); }
        var scope = await environments.GetAsync(name, token);
        if (scope is null) return new(AssignmentOutcome.EnvironmentNotFound);
        ManifestRevisionRef? checkedRevision = null;
        var application = declaration.Target switch
        {
            ProfileAssignmentTarget.Application a => a.ApplicationId,
            ProfileAssignmentTarget.Component c => c.ApplicationId,
            _ => null
        };
        if (application is not null && !await scopes.ApplicationExistsAsync(application, token)) return new(AssignmentOutcome.ApplicationNotFound);
        if (declaration.Target is ProfileAssignmentTarget.Component component)
        {
            var revision = await scopes.FindVersionAsync(component.ApplicationId, version!, token);
            if (revision is null) return new(AssignmentOutcome.ApplicationVersionNotFound);
            if (!revision.Declaration.Spec.Components.ContainsKey(component.ComponentRef)) return new(AssignmentOutcome.ComponentNotFound);
            checkedRevision = revision.Reference;
        }
        var named = declaration.Decisions.OfType<ProfileDecision.SelectVariant>().ToArray();
        var resolved = named.Length == 0 || variants is null ? null : await variants.ResolveAsync(named, token);
        var pinned = new List<ProfileDecision>(declaration.Decisions.Count);
        foreach (var decision in declaration.Decisions)
        {
            switch (decision)
            {
                case ProfileDecision.SelectVariant selected:
                    if (resolved is null || !resolved.TryGetValue(selected.ProfileId, out var exact) || exact.ProfileId != selected.ProfileId ||
                        selected.ExpectedRevision is { } revisionNumber && exact.Revision != revisionNumber)
                        return new(AssignmentOutcome.ProfileRevisionNotFound);
                    pinned.Add(new ProfileDecision.Use(exact, selected.Variant));
                    break;
                case ProfileDecision.Use explicitUse:
                    if (await profiles.FindAsync(explicitUse.Reference, token) is not { } accepted)
                        return new(AssignmentOutcome.ProfileRevisionNotFound);
                    pinned.Add(new ProfileDecision.Use(explicitUse.Reference, accepted.Declaration.Variant));
                    break;
                case ProfileDecision.Disable:
                    pinned.Add(decision);
                    break;
            }
        }
        return await assignments.ApplyAsync(scope, new(declaration.Target, pinned), precondition,
            new(actor, clock.GetUtcNow(), checkedRevision), token);
    }

    private async ValueTask<AssignmentResult> WithFreshnessAsync(AssignmentResult result, CancellationToken token)
    {
        if (variants is null || result.Assignment is not { } assignment) return result;
        var named = assignment.Declaration.Decisions.OfType<ProfileDecision.Use>().Where(x => x.Variant is not null).ToArray();
        if (named.Length == 0) return result;
        var latest = await variants.ReadLatestAsync(named.Select(use => new ProfileDecision.SelectVariant(use.ProfileId, use.Variant!)).ToArray(), token);
        return result with
        {
            NewerVariants = named.Where(use => latest.TryGetValue(use.ProfileId, out var revision) && revision > use.Reference.Revision)
                .Select(use => use.ProfileId).ToHashSet()
        };
    }
}
