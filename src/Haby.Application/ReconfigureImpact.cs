using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Application;

public enum ReconfigureImpactAction { Current, Refresh, Restart, Pending, Blocked, Unknown }
public sealed record ReconfigureImpactSelection(EnvironmentId Environment, IReadOnlyList<ApplicationId> Applications,
    bool All, ProviderAlias? Provider, ProfileId? Profile);
public sealed record ReconfigureComponentImpact(ManifestLocalId Component, ReconfigureImpactAction Action,
    IReadOnlyList<string> Documents, IReadOnlyList<string> Workloads, IReadOnlyList<string> Reasons, IReadOnlyList<ProfileInspectionSelection> Applied,
    IReadOnlyList<ProfileInspectionSelection> Current);
public sealed record ReconfigureApplicationImpact(ApplicationId Application, long? AppliedGeneration, long DesiredGeneration,
    ReconfigureImpactAction Action, IReadOnlyList<string> Reasons, IReadOnlyList<ReconfigureComponentImpact> Components)
{
    public ApplicationDeploymentId? Deployment { get; init; }
    public ManifestRevisionRef? TargetRevision { get; init; }
    public string? SelectionToken { get; init; }
    public IReadOnlyList<ReconfigureOwner> Owners { get; init; } = [];
}

public sealed record ReconfigureOwner(ApplicationId Application, ApplicationDeploymentId Deployment, long AppliedGeneration, bool RequiresRefresh);
internal sealed record ReconfigurePlanExpectation(ApplicationDeploymentId Deployment, long AppliedGeneration, ManifestRevisionRef Revision,
    string SelectionToken, IReadOnlyList<ReconfigureOwner> Owners);
