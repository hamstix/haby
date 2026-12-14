using Haby.Domain;

namespace Haby.Application;

public enum DeploymentExecutionAdmissionStatus { Admitted, Existing, Conflict, Unavailable }

public sealed record DeploymentExecutionAdmission(DeploymentExecutionAdmissionStatus Status, Guid? ExecutionId = null, bool Active = false);

public sealed record DeploymentExecutionContinuation(Guid Id, bool Active);

/// <summary>Short durable admission for the authenticated operator orchestration boundary.</summary>
public interface IDeploymentExecutionAdmission
{
    ValueTask<DeploymentExecutionAdmission> AdmitAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation,
        string actor, CancellationToken token);

    ValueTask<DeploymentExecutionContinuation?> FindAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation, CancellationToken token);

    ValueTask ReleaseObservedSubmissionAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation,
        Guid executionId, Guid submittedId, CancellationToken token);
}

/// <summary>Trusted RPC-scoped identity; never a caller-supplied credential.</summary>
internal sealed class DeploymentExecutionScope : IDisposable
{
    private static readonly AsyncLocal<DeploymentExecutionScope?> current = new();
    private readonly DeploymentExecutionScope? previous;

    internal DeploymentExecutionScope(ApplicationDeploymentId deployment, DeploymentGeneration generation, Guid id)
    {
        DeploymentId = Guid.Parse(deployment.ToString());
        Generation = generation.Value;
        Id = id;
        previous = current.Value;
        current.Value = this;
    }

    internal static DeploymentExecutionScope? Current => current.Value;
    internal Guid DeploymentId { get; }
    internal long Generation { get; }
    internal Guid Id { get; }
    internal VerifiedResourceHistory? ResourceHistory { get; set; }

    public void Dispose() => current.Value = previous;
}

internal sealed record VerifiedResourceHistory(Guid PlanId, Guid? ChangeSetId, string Evidence, ResourcesReadyCheckpoint Proof);
