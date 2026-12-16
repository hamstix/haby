using Haby.Domain;
using Haby.Manifest;

namespace Haby.Application;

/// <summary>Pure capability identity for the single checkpoint implementation.</summary>
public sealed class PostgreSqlDatabaseCheckpointCapability : ICheckpointProviderCapability
{
    public const string ImplementationId = "haby.postgresql.database/v1alpha1";
    public bool Supports(ProviderResolution selection, ResourceTypeId contract) =>
        contract == PostgreSqlDatabaseContract.Id && selection.ImplementationId == ImplementationId;
}
