using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Haby.PostgreSql;

/// <summary>One exact database admission, explicitly composing standalone and pair planning.</summary>
public sealed class PostgreSqlDatabaseCreateAdmission : DurableActionAdmissionHandler<PostgreSqlDatabaseActionInput>, IDurableResourcePlanComposer, IDurableResourceReusePolicy, IDurableResourceAdditionPolicy, IDurableResourceRetentionPolicy, IDurableResourceNamingCompatibility, IResourceNamingPolicyHandler
{
    public bool SupportsNaming(ResourceNamingPolicy policy) => PostgreSqlResourceNaming.Supports(policy);

    public bool RequiresBoundedMembershipTransition => true;

    public ProviderResourceReservation? PlannedName(ResourceOperationInputs inputs) =>
        PostgreSqlResourceNaming.ProvisionName(inputs);

    public bool SameNames(ResourceOperationInputs original, ResourceOperationInputs proposed) =>
        PostgreSqlResourceNaming.SameNames(original.Owned.Declaration,
            original.Owned.Provider.ResourceNaming().Policy, proposed.Owned.Provider.ResourceNaming().Policy);

    public bool CanReuse(ResourceOperationInputs accepted, ResourceOperationInputs target,
        PreparedProviderConfiguration configuration)
    {
        if (accepted.Members.Count != 1 || target.Members.Count != 1)
            return pair.CanReuse(accepted, target, configuration);
        var before = accepted.Owned.Declaration;
        var after = target.Owned.Declaration;
        return before.Type == after.Type && before.ProviderRef == after.ProviderRef &&
            before.Properties.Equals(after.Properties) && before.DeletionPolicy == after.DeletionPolicy;
    }

    public bool CanAdd(ResourceOperationInputs target, IReadOnlySet<ManifestLocalId> existingMembers,
        PreparedProviderConfiguration configuration) => target.Members.Count == 1
        ? existingMembers.Count == 0 && Validate(target)
        : pair.CanAdd(target, existingMembers, configuration);

    public bool CanRetain(ResourceOperationInputs original, IReadOnlySet<ManifestLocalId> remainingMembers,
        PreparedProviderConfiguration configuration) => original.Members.Count == 1
        ? remainingMembers.Count == 0 && original.Owned.Declaration.DeletionPolicy == ResourceDeletionPolicy.Retain
        : pair.CanRetain(original, remainingMembers, configuration);

    public override DurableActionExecutionKey Key => PostgreSqlDatabaseCreateAction.RegistrationKey;
    public override PostgreSqlDatabaseActionInput? Prepare(NormalizedResource resource, DurableActionInputReferences inputs) =>
        PostgreSqlDatabaseCreateValidation.Name(resource) is { } name && PostgreSqlResourceNaming.Database(name, inputs.Naming.Policy) is { } physical ? new(physical) : null;
    public override IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs)
    {
        var provider = inputs.Owned.Provider;
        var references = new DurableActionInputReferences(provider.Environment, provider.Instance, provider.Configuration, provider.Implementation.Value);
        var input = Prepare(inputs.Owned.Declaration, references with { Naming = provider.ResourceNaming() })
            ?? throw new InvalidDataException("Invalid database input.");
        return [new(OperationId.Create(inputs.Resource.Value + "-create"), inputs.Resource, Key, references,
            new(PostgreSqlDatabaseCreateAction.Format, JsonSerializer.Serialize(input, PostgreSqlActionJsonContext.Default.PostgreSqlDatabaseActionInput)), [])
            { RequiresExternalOutput = true, RequiredOutput = new(PostgreSqlDatabaseOutputContract.Contract, PostgreSqlDatabaseOutputContract.Key) }];
    }

    private readonly PostgreSqlPairResourceAdmission pair = new(PostgreSqlDatabaseContract.Id);
    public bool Validate(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) =>
        inputs.Members.Count == 1 ? Validate(inputs) : pair.Validate(inputs, configuration);
    public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) =>
        inputs.Members.Count == 1 ? Plan(inputs) : pair.Plan(inputs, configuration);
    public bool ValidateGraph(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration,
        IReadOnlyList<DurableOperationNode> nodes) => inputs.Members.Count == 1
        ? new DurableOperationGraph(Plan(inputs)).Equals(new DurableOperationGraph(nodes))
        : pair.ValidateGraph(inputs, configuration, nodes);
}

public sealed class PostgreSqlDatabaseCreateAction(PostgreSqlDurableOperationExecutor executor)
    : DurableActionHandler<PostgreSqlDatabaseActionInput>
{
    public static OperationContractId Contract { get; } = OperationContractId.Create("postgresql.database.create/v1alpha1");
    public static DurableActionExecutionKey RegistrationKey { get; } = new(
        new(PostgreSqlDatabaseContract.Id, new("postgresql/v1", "haby.postgresql.connection/v1",
            PostgreSqlDatabaseCheckpointCapability.ImplementationId)), Contract);
    public override bool RequiresExternalOutput => true;
    public override ExternalOperationOutputIdentity OutputIdentity => new(PostgreSqlDatabaseOutputContract.Contract, PostgreSqlDatabaseOutputContract.Key);
    public override DurableActionExecutionKey Key => RegistrationKey;

    public override IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs) =>
        [PrepareNode(OperationId.Create(inputs.Resource.Value + "-create"), inputs)];
    public const string Format = "haby.postgresql.database-create/v1";
    public override string InputFormat => Format;
    public override JsonTypeInfo<PostgreSqlDatabaseActionInput> InputTypeInfo => PostgreSqlActionJsonContext.Default.PostgreSqlDatabaseActionInput;
    public override PostgreSqlDatabaseActionInput? Prepare(NormalizedResource resource, DurableActionInputReferences inputs) =>
        PostgreSqlDatabaseCreateValidation.Name(resource) is { } name && PostgreSqlResourceNaming.Database(name, inputs.Naming.Policy) is { } physical ? new(physical) : null;

    public override ValueTask<DurableExecutionResult> ExecuteTypedAsync(DurableOperation operation,
        PostgreSqlDatabaseActionInput? input, CancellationToken cancellationToken) =>
        executor.ExecuteUnderLockAsync(operation.Key, input is null ? null : new(operation.Environment,
            operation.ProviderInstance, operation.ConfigurationRevision, operation.ImplementationId, input.DatabaseName), cancellationToken);
}

internal static class PostgreSqlDatabaseCreateValidation
{
    internal static PostgreSqlDatabaseCreateInput? Prepare(NormalizedResource resource, DurableActionInputReferences inputs) =>
        Name(resource) is { } name
            ? new(inputs.Environment, inputs.ProviderInstance, inputs.ConfigurationRevision, inputs.ImplementationId, name)
            : null;

    private static readonly System.Text.RegularExpressions.Regex SafeDatabase = new(@"\A[a-z][a-z0-9_]{0,62}\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking);
    internal static string? Name(NormalizedResource resource) =>
        resource.Type == PostgreSqlDatabaseContract.Id && resource.Properties.Members.Count == 1 &&
        resource.Properties.Members.TryGetValue("name", out var value) && value is ConfigurationString name &&
        SafeDatabase.IsMatch(name.Value) ? name.Value : null;
}

public static class DurableActionServiceCollectionExtensions
{
    public static IServiceCollection AddPostgreSqlDatabaseCreateAction(this IServiceCollection services)
    {
        services.AddSingleton(PostgreSqlDatabaseContract.Definition);
        services.AddSingleton(PostgreSqlApplicationLoginContract.Definition);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDurableActionAdmissionHandler, PostgreSqlDatabaseCreateAdmission>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IExternalOperationOutputContract, PostgreSqlDatabaseOutputContract>());
        services.TryAddSingleton<DurableActionRegistry>();
        services.TryAddSingleton<DurableActionAdmission>();
        services.TryAddSingleton<DurableOperationSerialization>();
        return services;
    }
}

public sealed record PostgreSqlDatabaseActionInput(string DatabaseName);
[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PostgreSqlDatabaseActionInput))]
internal partial class PostgreSqlActionJsonContext : JsonSerializerContext;
