using System.Data.Common;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public async Task Public_desired_lookup_distinguishes_authorized_absence_and_exact_desired_installation()
    {
        var setup = await PrepareCommitAsync(isolateTarget: true);
        await using var catalogServices = Services(setup.Connection, setup.Time);
        var other = await catalogServices.GetRequiredService<ISecretStore>().CreateEnvironmentAsync(EnvironmentId.Create("other"), default);
        var probe = new DesiredLookupProbe();
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + setup.Connection,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], services => services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(probe)));
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        var request = new DesiredDeploymentLookupRequest
        {
            EnvironmentRecordId = setup.Environment.ToString(),
            ApplicationRecordId = setup.Revision.ApplicationRecordId.ToString()
        };
        await using var catalog = await catalogServices.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var secretCount = await catalog.ProtectedCredentialOwners.CountAsync();
        AssertNoIdentity(await Lookup(request), DesiredDeploymentLookupStatus.Absent);
        Assert.Empty(await catalog.ApplicationDeployments.AsNoTracking().ToArrayAsync());
        Assert.Empty(await catalog.DurablePlans.AsNoTracking().ToArrayAsync());
        Assert.Equal(secretCount, await catalog.ProtectedCredentialOwners.CountAsync());
        AssertNoIdentity(await Lookup(new() { EnvironmentRecordId = EnvironmentRecordId.New().ToString(), ApplicationRecordId = request.ApplicationRecordId }), DesiredDeploymentLookupStatus.ScopeUnavailable);
        AssertNoIdentity(await Lookup(new() { EnvironmentRecordId = request.EnvironmentRecordId, ApplicationRecordId = ApplicationRecordId.New().ToString() }), DesiredDeploymentLookupStatus.ScopeUnavailable);
        AssertNoIdentity(await client.LookupDesiredDeploymentAsync(new() { EnvironmentRecordId = "pilot", ApplicationRecordId = request.ApplicationRecordId }), DesiredDeploymentLookupStatus.InvalidRequest);
        var anonymous = new ManifestOperator.ManifestOperatorClient(channel);
        var denied = await Assert.ThrowsAsync<RpcException>(async () => await anonymous.LookupDesiredDeploymentAsync(request));
        Assert.Equal(StatusCode.Unauthenticated, denied.StatusCode);

        // The metadata lookup reserves nothing. Two ordinary Plans can both have observed absence.
        CreatePlanRequest Proposal() => new()
        {
            EnvironmentId = "pilot",
            Reference = new() { ApplicationRecordId = request.ApplicationRecordId, RevisionNumber = setup.Revision.RevisionNumber.Value },
            Precondition = PlanningPrecondition.ExpectedAbsence
        };
        var first = await client.CreatePlanAsync(Proposal());
        var competing = await client.CreatePlanAsync(Proposal());
        Assert.Equal(PlanningStatus.Planned, first.Status);
        Assert.Equal(PlanningStatus.Planned, competing.Status);
        AssertNoIdentity(await Lookup(request), DesiredDeploymentLookupStatus.Absent);
        var logical = new ApplicationTargetRequest
        {
            EnvironmentId = "pilot", ApplicationId = await catalog.Applications.Select(x => x.ApplicationId).SingleAsync(),
            Purpose = ApplicationTargetPurpose.ReviewPlans
        };
        var forbidden = await Assert.ThrowsAsync<RpcException>(async () => await anonymous.ResolveApplicationTargetAsync(logical));
        Assert.Equal(StatusCode.Unauthenticated, forbidden.StatusCode);
        var choices = await client.ResolveApplicationTargetAsync(logical);
        Assert.Equal(ApplicationTargetStatus.Found, choices.Status);
        Assert.Equal(request.EnvironmentRecordId, choices.EnvironmentRecordId);
        Assert.Equal(request.ApplicationRecordId, choices.ApplicationRecordId);
        Assert.Null(choices.Desired);
        Assert.Equal(new[] { first.Plan.PlanId, competing.Plan.PlanId }.Order(), choices.Plans.Select(x => x.PlanId).Order());
        Assert.All(choices.Plans, option => Assert.Equal(first.Plan.Reference.RevisionNumber, option.RevisionNumber));
        var elsewhere = logical.Clone();
        elsewhere.EnvironmentId = "other";
        Assert.Empty((await client.ResolveApplicationTargetAsync(elsewhere)).Plans);
        elsewhere.Purpose = ApplicationTargetPurpose.Unspecified;
        Assert.Equal(ApplicationTargetStatus.InvalidRequest, (await client.ResolveApplicationTargetAsync(elsewhere)).Status);
        logical.Purpose = ApplicationTargetPurpose.ExecuteDesired;
        Assert.Empty((await client.ResolveApplicationTargetAsync(logical)).Plans);
        var accepted = await client.CommitPlanAsync(new() { PlanId = first.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, accepted.Status);
        var generation = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
        AssertPresent(await Lookup(request), generation);
        Assert.Null((await catalog.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        var current = await client.ResolveApplicationTargetAsync(logical);
        Assert.Equal(ApplicationTargetStatus.Found, current.Status);
        Assert.Empty(current.Plans);
        Assert.Equal(first.Plan.PlanId, current.Desired.PlanId);
        Assert.Equal(generation.DeploymentId, current.Desired.DeploymentId);
        Assert.Equal(generation.Generation, current.Desired.Generation);
        Assert.False(current.Desired.HasAppliedGeneration);
        var review = logical.Clone();
        review.Purpose = ApplicationTargetPurpose.ReviewPlans;
        Assert.Empty((await client.ResolveApplicationTargetAsync(review)).Plans);
        AssertNoIdentity(await Lookup(new() { EnvironmentRecordId = other.ToString(), ApplicationRecordId = request.ApplicationRecordId }), DesiredDeploymentLookupStatus.Absent);
        var stale = await client.CommitPlanAsync(new() { PlanId = competing.Plan.PlanId });
        Assert.Equal(CommitStatus.PlanStale, stale.Status);
        Assert.Equal(CommitPlanStaleReason.DeploymentPreconditionChanged, stale.StaleReason);
        Assert.Equal(PlanningStatus.PlanStale, (await client.CreatePlanAsync(Proposal())).Status);
        Assert.Single(await catalog.ApplicationDeployments.AsNoTracking().ToArrayAsync());
        Assert.Single(await catalog.DeploymentPlanCommits.AsNoTracking().ToArrayAsync());
        Assert.Empty(await catalog.DurableOperationAttempts.AsNoTracking().ToArrayAsync());

        var executed = await client.ExecuteGenerationAsync(generation);
        Assert.Equal(GenerationExecutionStatus.Succeeded, executed.Status);
        Assert.Equal(generation.Generation, (await catalog.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        AssertPresent(await Lookup(request), generation);
        Assert.Equal(secretCount, await catalog.ProtectedCredentialOwners.CountAsync());

        // The exact desired head row may be inconsistent; never turn that into absence.
        var id = Guid.Parse(generation.DeploymentId);
        await catalog.ApplicationDeployments.Where(row => row.Id == id).ExecuteUpdateAsync(set => set.SetProperty(row => row.DesiredGeneration, generation.Generation + 1));
        try
        {
            AssertNoIdentity(await Lookup(request), DesiredDeploymentLookupStatus.Unavailable);
            var corrupt = await client.ResolveApplicationTargetAsync(logical);
            Assert.Equal(ApplicationTargetStatus.Unavailable, corrupt.Status);
            Assert.Null(corrupt.Desired);
        }
        finally { await catalog.ApplicationDeployments.Where(row => row.Id == id).ExecuteUpdateAsync(set => set.SetProperty(row => row.DesiredGeneration, generation.Generation)); }

        probe.Failure = true;
        try { AssertNoIdentity(await Lookup(request), DesiredDeploymentLookupStatus.Unavailable); }
        finally { probe.Failure = false; }
        using var cancel = new CancellationTokenSource();
        probe.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = client.LookupDesiredDeploymentAsync(request, cancellationToken: cancel.Token);
        await probe.Pause.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        var cancelled = await Assert.ThrowsAsync<RpcException>(async () => await interrupted);
        Assert.Equal(StatusCode.Cancelled, cancelled.StatusCode);
        probe.Pause = null;
        AssertPresent(await Lookup(request), generation);

        async Task<DesiredDeploymentLookupReply> Lookup(DesiredDeploymentLookupRequest scope)
        {
            var before = probe.Reads;
            var result = await client.LookupDesiredDeploymentAsync(scope);
            Assert.Equal(before + 1, probe.Reads);
            Assert.Equal(0, probe.UnexpectedProjection);
            return result;
        }
        static void AssertNoIdentity(DesiredDeploymentLookupReply reply, DesiredDeploymentLookupStatus expected)
        {
            Assert.Equal(expected, reply.Status);
            Assert.False(reply.HasDeploymentId);
            Assert.False(reply.HasDesiredGeneration);
        }
        static void AssertPresent(DesiredDeploymentLookupReply reply, GenerationRequest expected)
        {
            Assert.Equal(DesiredDeploymentLookupStatus.Present, reply.Status);
            Assert.Equal(expected.DeploymentId, reply.DeploymentId);
            Assert.Equal(expected.Generation, reply.DesiredGeneration);
        }
    }

    private sealed class DesiredLookupProbe : DbCommandInterceptor
    {
        internal int Reads, UnexpectedProjection;
        internal bool Failure;
        internal TaskCompletionSource? Pause;
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // Identify only the new exact lookup shape. No secret values or SQL parameters are recorded.
            if (command.CommandText.Contains("application_deployments", StringComparison.Ordinal) &&
                command.CommandText.Contains("application_deployment_generations", StringComparison.Ordinal) &&
                command.CommandText.Contains("LEFT JOIN", StringComparison.Ordinal) &&
                command.CommandText.Contains("CROSS JOIN", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Reads);
                if (!command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.Ordinal) ||
                    new[] { "payload", "provider_inputs_json", "graph_json", "configuration_json", "secret" }.Any(field => command.CommandText.Contains(field, StringComparison.OrdinalIgnoreCase)))
                    Interlocked.Increment(ref UnexpectedProjection);
                if (Failure) throw new IOException("synthetic desired lookup read failure");
                if (Pause is { } pause)
                {
                    pause.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
            }
            return result;
        }
    }
}
