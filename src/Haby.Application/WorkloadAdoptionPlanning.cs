using Haby.Domain;

namespace Haby.Application;

public enum WorkloadAcquisitionMode { Create = 1, AdoptOrCreate = 2 }
public enum AdoptionObjectAction { Adopt = 1, Create = 2, Update = 3, Replace = 4 }
public sealed record AdoptionObjectIntent(string Role, AdoptionObjectAction Action);
public sealed record WorkloadAdoptionMember(string Component, string Workload, Guid Provider, long Configuration,
    string Scope, AdoptionObjectIntent[] Objects);

public sealed class WorkloadAdoptionIntent : IEquatable<WorkloadAdoptionIntent>
{
    private readonly WorkloadAdoptionMember[] members;
    internal bool RequiresReplacement => members.Any(m => m.Objects.Any(o => o.Action == AdoptionObjectAction.Replace));
    internal ProviderInput.Workload[] Replacements => members.Where(m => m.Objects.Any(o => o.Action == AdoptionObjectAction.Replace))
        .Select(m => new ProviderInput.Workload(ManifestLocalId.Create(m.Component), ManifestLocalId.Create(m.Workload))).ToArray();
    internal bool RequiresDependencies => members.Any(member => member.Objects.Any(item =>
        item.Action != AdoptionObjectAction.Create || item.Role is not ("deployment" or "service-account")));

    internal bool CoversInitialSubjects(ProviderInput.Workload[] subjects, int proofCount) =>
        members.Length == proofCount && members.Length == subjects.Length &&
        !members.Where((member, index) => member.Component != subjects[index].Component.Value ||
            member.Workload != subjects[index].Id.Value || !member.Objects.Any(item => item.Role == "deployment")).Any();

    internal static string? HandoffRefusal(WorkloadAdoptionIntent? intent, bool companionHandoff, bool requested)
    {
        if (intent is { RequiresReplacement: true })
            return requested || companionHandoff ? "unsupported-shape" : null;
        if (intent is not null && intent.members.Any(member => !member.Objects.Any(item => item.Role == "deployment") ||
            member.Objects.Any(item => item.Action is not (AdoptionObjectAction.Create or AdoptionObjectAction.Adopt))))
            return "unsupported-shape";

        // Creating dependencies requires preparation, but transfers no existing object to Haby.
        var required = companionHandoff || intent?.members.Any(member =>
            member.Objects.Any(item => item.Action == AdoptionObjectAction.Adopt)) == true;
        if (required == requested) return null;
        return required ? "adoption-manager-handoff-required" : "unsupported-shape";
    }

    public WorkloadAdoptionMember[] Members => members.Select(x => x with { Objects = x.Objects.ToArray() }).ToArray();

    public WorkloadAdoptionIntent(WorkloadAdoptionMember[] members)
    {
        if (members is not { Length: > 0 and <= 32 })
            throw new ArgumentException("Invalid Workload adoption selection.");
        foreach (var member in members)
        {
            _ = ManifestLocalId.Create(member.Component);
            _ = ManifestLocalId.Create(member.Workload);
            if (member.Provider == Guid.Empty || member.Configuration <= 0 ||
                member.Scope is not { Length: > 0 and <= 63 } || member.Scope.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')) ||
                member.Objects is not { Length: > 0 and <= 16 } ||
                member.Objects.Any(x => !Enum.IsDefined(x.Action) || !WorkloadAdoptionAction.ValidRole(x.Role) ||
                    x.Action == AdoptionObjectAction.Replace && x.Role != "deployment") ||
                member.Objects.Select(x => x.Role).Distinct(StringComparer.Ordinal).Count() != member.Objects.Length)
                throw new ArgumentException("Invalid Workload adoption member.");
        }
        if (members.Select(x => (x.Component, x.Workload)).Distinct().Count() != members.Length)
            throw new ArgumentException("Duplicate Workload adoption member.");
        this.members = members.OrderBy(x => x.Component, StringComparer.Ordinal).ThenBy(x => x.Workload, StringComparer.Ordinal)
            .Select(x => x with { Objects = x.Objects.OrderBy(o => o.Role, StringComparer.Ordinal).ToArray() }).ToArray();
        if (RequiresReplacement && this.members.Any(m => !m.Objects.Any(o => o.Role == "deployment") ||
            m.Objects.Any(o => o.Action == AdoptionObjectAction.Update)))
            throw new ArgumentException("Replacement requires exact initial Workload actions.");
    }
    internal (WorkloadAdoptionMember Member, int Ordinal) RequireMember(ProviderInput subject)
    {
        if (subject is not ProviderInput.Workload workload)
            throw new InvalidDataException("Adoption action must target a Workload.");
        for (var index = 0; index < members.Length; index++)
            if (members[index].Component == workload.Component.Value && members[index].Workload == workload.Id.Value)
                return (members[index] with { Objects = members[index].Objects.ToArray() }, index);
        throw new InvalidDataException("Missing exact Workload adoption member.");
    }

    public bool Equals(WorkloadAdoptionIntent? other) => other is not null &&
        members.Length == other.members.Length && members.Zip(other.members).All(x =>
            x.First.Component == x.Second.Component && x.First.Workload == x.Second.Workload && x.First.Provider == x.Second.Provider &&
            x.First.Configuration == x.Second.Configuration && x.First.Scope == x.Second.Scope &&
            x.First.Objects.SequenceEqual(x.Second.Objects));
    public override bool Equals(object? obj) => obj is WorkloadAdoptionIntent intent && Equals(intent);
    public override int GetHashCode() => members.Length;
}

internal static class WorkloadAdoptionAction
{
    internal const string Delete = "replacement-delete";
    internal static bool Replaces(WorkloadAdoptionMember member) =>
        member.Objects.Any(item => item.Role == "deployment" && item.Action == AdoptionObjectAction.Replace);
    internal static bool IsDependency(string role) => role != "deployment";
    internal static string Kind(string role) => role.Split(':', 2)[0];
    internal static IEnumerable<AdoptionObjectIntent> CreatedDependencies(WorkloadAdoptionMember member, string role)
    {
        if (role is "target" or Delete)
            return member.Objects.Where(item => item.Action == AdoptionObjectAction.Create && IsDependency(item.Role));
        if (Kind(role) is not ("service" or "headless" or "ingress")) return [];
        if (member.Objects.SingleOrDefault(item => item.Role == role)?.Action != AdoptionObjectAction.Create)
            throw new InvalidDataException("Creation dependency scope differs.");
        // Submit consumes the frozen roster in order. Only earlier Service effects have
        // terminal evidence at this point, even when later Services select the same Pods.
        return member.Objects.TakeWhile(item => item.Role != role)
            .Where(item => item.Action == AdoptionObjectAction.Create && Kind(item.Role) is "service" or "headless");
    }

    internal static string Member(string role) => role.Contains(':') ? role : "";
    internal static bool ValidRole(string role)
    {
        if (role is "target" or Delete || role is not { Length: > 0 and <= 80 }) return false;
        var parts = role.Split(':');
        return parts.Length == 1 ? role.Length <= 32 && role.All(c => char.IsAsciiLetterLower(c) || c == '-') :
            parts.Length == 2 && parts[0] is { Length: > 0 and <= 16 } kind && kind.All(c => char.IsAsciiLetterLower(c) || c == '-') && parts[1] is { Length: > 0 and <= 63 } key &&
            key.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') && key[0] != '-' && key[^1] != '-';
    }
    internal static string Request(ProviderInput.Workload subject, string role) => "adopt-" + Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("v1|" + subject.Component.Value + "|" + subject.Id.Value + "|" + role)));

    internal static IInternalActionHandler Require(IEnumerable<IInternalActionHandler> registrations, string role)
    {
        var actions = registrations.Where(x => x.AdoptionEffectRole == Kind(role) ||
            x.EstablishesIdentity && x.AdoptionIdentityRole == role).ToArray();
        return actions is [var action] ? action : throw new InvalidDataException("Exact adoption action unavailable.");
    }
}

// Live selection evidence is scoped to one observation pass. Only Member and Proof enter the Plan.
internal interface IWorkloadSelectionSnapshot
{
    void RequireDisjoint(IWorkloadSelectionSnapshot peer);
}

internal sealed record ObservedWorkloadAcquisition(WorkloadAdoptionMember Member, DurableActionPayload Proof,
    IWorkloadSelectionSnapshot? Selection = null)
{
    internal void RequireDisjoint(ObservedWorkloadAcquisition peer)
    {
        if (Member.Scope != peer.Member.Scope || Selection is null && peer.Selection is null) return;
        if (Selection is null || peer.Selection is null) throw new InvalidDataException("Incomplete selection evidence.");
        Selection.RequireDisjoint(peer.Selection);
        peer.Selection.RequireDisjoint(Selection);
    }
}

// Only validated, terminal journal outcomes for this exact subject and invocation.
internal sealed record ReplacementProgress(InternalActionContext Context, IReadOnlyDictionary<string, string> Receipts);

internal interface IReplacementObserver
{
    ValueTask<ObservedWorkloadAcquisition> ObserveProgressAsync(ReplacementProgress progress, CancellationToken token);
}

internal interface IInternalWorkloadAdoptionPlanner
{
    ValueTask<ObservedWorkloadAcquisition> ObserveAcquisitionAsync(InternalActionContext context, WorkloadAcquisitionMode mode, CancellationToken token);
}
