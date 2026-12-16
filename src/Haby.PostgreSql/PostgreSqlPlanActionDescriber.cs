using System.Text.Json;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;

namespace Haby.PostgreSql;

/// <summary>Pure review of a PostgreSQL operation's declared targets.</summary>
public sealed class PostgreSqlPlanActionDescriber : IPlanActionDescriber
{
    public string ImplementationId => PostgreSqlDatabaseCheckpointCapability.ImplementationId;

    public PlannedOperationTarget? DescribeTarget(DurableOperationNode node)
    {
        if (PostgreSqlApplicationLoginAction.Decode(node) is { } login) return new(node.Id, login.RoleName);
        if (node.Action != PostgreSqlDatabaseCreateAction.RegistrationKey ||
            node.Input.Format != PostgreSqlDatabaseCreateAction.Format) return null;
        var input = JsonSerializer.Deserialize(node.Input.Json, PostgreSqlActionJsonContext.Default.PostgreSqlDatabaseActionInput);
        return input?.DatabaseName is { } name && PostgreSqlDatabaseGateway.SafeDatabase.IsMatch(name)
            ? new(node.Id, name) : null;
    }

    public DurablePlanDescription Describe(ManifestLocalId resource, NormalizedResource declaration,
        IReadOnlyList<DurableOperationNode> nodes)
    {
        if (PostgreSqlDatabaseCreateValidation.Name(declaration) is null || nodes is not [var node])
            return new(PlanDescriptionStatus.UnsupportedShape);
        if (node.Id.Value != resource.Value + "-create") return new(PlanDescriptionStatus.PinnedInputMismatch);
        try
        {
            return DescribeTarget(node) is { } target
                ? new(PlanDescriptionStatus.Available, new IntendedPlanAction(IntendedActionKind.Create,
                    resource, declaration.Type, new IntendedResourceTarget(target.Name)))
                : new(PlanDescriptionStatus.PinnedInputMismatch);
        }
        catch (JsonException) { return new(PlanDescriptionStatus.InputCorrupt); }
    }
}
