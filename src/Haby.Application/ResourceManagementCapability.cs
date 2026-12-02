using Haby.Domain;

namespace Haby.Application;

/// <summary>Metadata-only admission for one non-deletion management capability on an exact import adapter.</summary>
public interface IResourceManagementCapability
{
    DurableActionAdmissionKey ImportAdapter { get; }
    OperationContractId Capability { get; }
    bool Supports(ManifestLocalId resource, NormalizedResource declaration, DurableActionInputReferences provider,
        PreparedProviderConfiguration configuration);
}

/// <summary>Durable confirmation alongside the original attachment, separate from acquisition authority.</summary>
public sealed record ResourceManagementGrant(string Resource, string Capability, Guid ManagementId, Guid PlanId, string Actor);
