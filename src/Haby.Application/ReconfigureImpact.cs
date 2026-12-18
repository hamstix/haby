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
    ReconfigureImpactAction Action, IReadOnlyList<string> Reasons, IReadOnlyList<ReconfigureComponentImpact> Components);
