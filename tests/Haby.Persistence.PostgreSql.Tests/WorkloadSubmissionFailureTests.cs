using Haby.Application;
using Haby.Domain;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Haby.Persistence.PostgreSql.Tests;

public sealed class WorkloadSubmissionFailureTests
{
    [Fact]
    public async Task Submit_maps_direct_wrapped_serialization_failure_without_retry()
    {
        static PostgresException SerializationFailure(string sqlState = PostgresErrorCodes.SerializationFailure) =>
            new("private-storage-diagnostic", "ERROR", "ERROR", sqlState);
        var failure = new InvalidOperationException("private-storage-wrapper", SerializationFailure());
        var contexts = new FailingCatalog(failure);
        Assert.Equal(new WorkloadSubmissionResult("unavailable", Reason: "storage-unavailable", RequiresInspection: true),
            await Submit(contexts));
        Assert.Equal(1, contexts.Calls);

        foreach (var other in new InvalidOperationException[]
        {
            new("private-unrelated-failure"),
            new("private-different-SQLSTATE", SerializationFailure(PostgresErrorCodes.DeadlockDetected)),
            new("private-deeper-wrapper", failure),
            new DerivedInvalidOperation(SerializationFailure())
        })
        {
            var unrelated = new FailingCatalog(other);
            Assert.Same(other, await Assert.ThrowsAnyAsync<InvalidOperationException>(async () => await Submit(unrelated)));
            Assert.Equal(1, unrelated.Calls);
        }

        var raw = new FailingCatalog(SerializationFailure());
        Assert.Equal(new WorkloadSubmissionResult("unavailable", Reason: "storage-unavailable", RequiresInspection: true),
            await Submit(raw));
        Assert.Equal(1, raw.Calls);
    }

    private static ValueTask<WorkloadSubmissionResult> Submit(FailingCatalog contexts) =>
        new PostgreSqlWorkloadSubmission(contexts, null!, null!,
            new InternalRuntimeIdentityPreparation(contexts, null!, null!, "fixture"), null!,
            new DurableOperationSerialization(), new WorkloadSubmissionOptions(), "fixture")
            .SubmitAsync(ApplicationDeploymentId.Parse(Guid.CreateVersion7().ToString()), DeploymentGeneration.Create(1), "operator", default);

    private sealed class DerivedInvalidOperation(Exception inner) : InvalidOperationException("private-derived-wrapper", inner);

    private sealed class FailingCatalog(Exception failure) : IDbContextFactory<ManifestCatalogDbContext>
    {
        internal int Calls { get; private set; }

        public ManifestCatalogDbContext CreateDbContext() => throw new NotSupportedException();

        public Task<ManifestCatalogDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromException<ManifestCatalogDbContext>(failure);
        }
    }
}
