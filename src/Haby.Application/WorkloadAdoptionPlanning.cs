using Haby.Domain;

namespace Haby.Application;

public enum AdoptionConfigurationSource { PreviousSource = 1, HabyDelivery = 2 }
public enum AdoptionObjectAction { Adopt = 1, Create = 2 }
public sealed record AdoptionObjectIntent(string Role, AdoptionObjectAction Action);
public sealed record WorkloadAdoptionMember(string Component, string Workload, Guid Provider, long Configuration,
    string Scope, AdoptionObjectIntent[] Objects);

public sealed class WorkloadAdoptionIntent : IEquatable<WorkloadAdoptionIntent>
{
    public AdoptionConfigurationSource Source { get; }
    private readonly WorkloadAdoptionMember[] members;
    public WorkloadAdoptionMember[] Members => members.Select(x => x with { Objects = x.Objects.ToArray() }).ToArray();

    public WorkloadAdoptionIntent(AdoptionConfigurationSource source, WorkloadAdoptionMember[] members)
    {
        if (!Enum.IsDefined(source) || members is not { Length: > 0 and <= 32 })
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
        Source = source;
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

    public bool Equals(WorkloadAdoptionIntent? other) => other is not null && Source == other.Source &&
        members.Length == other.members.Length && members.Zip(other.members).All(x =>
            x.First.Component == x.Second.Component && x.First.Workload == x.Second.Workload && x.First.Provider == x.Second.Provider &&
            x.First.Configuration == x.Second.Configuration && x.First.Scope == x.Second.Scope &&
            x.First.Objects.SequenceEqual(x.Second.Objects));
    public override bool Equals(object? obj) => obj is WorkloadAdoptionIntent intent && Equals(intent);
    public override int GetHashCode() => HashCode.Combine(Source, members.Length);
}

internal static class WorkloadAdoptionAction
{
    internal static IInternalActionHandler Require(IEnumerable<IInternalActionHandler> registrations,
        AdoptionConfigurationSource source, string role)
    {
        var exact = registrations.ToArray();
        if (source == AdoptionConfigurationSource.HabyDelivery)
        {
            var runtime = exact.Where(x => x.EstablishesIdentity && x.AdoptionIdentityRole == role).ToArray();
            if (runtime is [var identity]) return identity;
            if (runtime.Length > 1) throw new InvalidDataException("Ambiguous adoption identity action.");
        }
        var actions = exact.Where(x => x.AdoptionEffectRole == role && (x.AdoptionEffectSource is null || x.AdoptionEffectSource == source)).ToArray();
        return actions is [var action] ? action : throw new InvalidDataException("Exact adoption action unavailable.");
    }
}

internal interface IInternalWorkloadAdoptionPlanner
{
    ValueTask<DurableActionPayload> ObserveAdoptionAsync(InternalActionContext context, AdoptionConfigurationSource source,
        WorkloadAdoptionMember request, CancellationToken token);
}
