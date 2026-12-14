using Haby.Domain;

namespace Haby.Application;

public enum WorkloadAcquisitionMode { Create = 1, AdoptOrCreate = 2 }
public enum AdoptionObjectAction { Adopt = 1, Create = 2, Update = 3 }
public sealed record AdoptionObjectIntent(string Role, AdoptionObjectAction Action);
public sealed record WorkloadAdoptionMember(string Component, string Workload, Guid Provider, long Configuration,
    string Scope, AdoptionObjectIntent[] Objects);

public sealed class WorkloadAdoptionIntent : IEquatable<WorkloadAdoptionIntent>
{
    private readonly WorkloadAdoptionMember[] members;
    internal bool RequiresDependencies => members.Any(member => member.Objects.Any(item =>
        item.Action != AdoptionObjectAction.Create || item.Role is not ("deployment" or "service-account")));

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
                member.Objects.Any(x => !Enum.IsDefined(x.Action) || x.Role is not { Length: > 0 and <= 32 } ||
                    x.Role.Any(c => !(char.IsAsciiLetterLower(c) || c == '-'))) ||
                member.Objects.Select(x => x.Role).Distinct(StringComparer.Ordinal).Count() != member.Objects.Length)
                throw new ArgumentException("Invalid Workload adoption member.");
        }
        if (members.Select(x => (x.Component, x.Workload)).Distinct().Count() != members.Length)
            throw new ArgumentException("Duplicate Workload adoption member.");
        this.members = members.OrderBy(x => x.Component, StringComparer.Ordinal).ThenBy(x => x.Workload, StringComparer.Ordinal)
            .Select(x => x with { Objects = x.Objects.OrderBy(o => o.Role, StringComparer.Ordinal).ToArray() }).ToArray();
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
    internal static bool IsDependency(string role) => role != "deployment";

    internal static IInternalActionHandler Require(IEnumerable<IInternalActionHandler> registrations, string role)
    {
        var actions = registrations.Where(x => x.AdoptionEffectRole == role ||
            x.EstablishesIdentity && x.AdoptionIdentityRole == role).ToArray();
        return actions is [var action] ? action : throw new InvalidDataException("Exact adoption action unavailable.");
    }
}

internal sealed record ObservedWorkloadAcquisition(WorkloadAdoptionMember Member, DurableActionPayload Proof);

internal interface IInternalWorkloadAdoptionPlanner
{
    ValueTask<ObservedWorkloadAcquisition> ObserveAcquisitionAsync(InternalActionContext context, WorkloadAcquisitionMode mode, CancellationToken token);
}
