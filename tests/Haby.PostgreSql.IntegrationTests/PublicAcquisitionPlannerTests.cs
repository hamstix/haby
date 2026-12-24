using Haby.Application;
using Haby.Domain;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ResourceReferenceKernelTests
{
    [Fact]
    public async Task Public_acquisition_planner_refuses_direct_invalid_sets_and_Import_without_partial_rows()
    {
        var connection = await CreateDatabaseAsync("public_acquisition");
        var boundary = new Boundary();
        var item = await ProposeAsync(connection, boundary, mixed: false, secondReference: true);
        await using var services = Services(connection, boundary);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        int before;
        await using (var read = await contexts.CreateDbContextAsync()) before = await read.DurablePlans.CountAsync();
        await using (var missing = Services(connection, boundary, referenceEvidence: false))
        {
            var unsupported = await missing.GetRequiredService<PostgreSqlDurableDeploymentPlanner>().CreateDirectPlanAsync(item.Plan.Inputs.Environment,
                item.Plan.Inputs.Revision, new DeploymentPrecondition.ExpectedAbsence(), "operator", [], default,
                requestedAcquisitions: item.Plan.Inputs.Acquisitions, mode: DeploymentAdmissionMode.ResourceOnly);
            Assert.Equal(DurablePlanStatus.ReferenceNotSupported, unsupported.Status);
        }
        foreach (var (intent, status) in new (ResourceAcquisitionIntent, DurablePlanStatus)[]
        {
            // Omitted members default to Provision. This Provider offers only Reference.
            (new([]), DurablePlanStatus.ProviderCapabilityMismatch),
            (new(item.Plan.Inputs.Acquisitions.Resources.Select(x => x with
            { Input = new("test.capability-input/v1", new string('\u20ac', 65536)), SharingRequest = new("test.sharing/v1", new string('\u0001', 65536)) })), DurablePlanStatus.InvalidInput),
            (new([new(Referenced, ResourceAcquisitionMode.Reference, Payload("service"))]), DurablePlanStatus.ProviderCapabilityMismatch),
            (new(item.Plan.Inputs.Acquisitions.Resources.Select(x => x.Resource == Referenced
                ? x with { Input = new("unknown/v1", "{}") } : x)), DurablePlanStatus.UnsupportedShape),
            (new([new(ManifestLocalId.Create("foreign"), ResourceAcquisitionMode.Reference, Payload("service"))]), DurablePlanStatus.InvalidInput)
        })
        {
            var result = await planner.CreateDirectPlanAsync(item.Plan.Inputs.Environment,
                item.Plan.Inputs.Revision, new DeploymentPrecondition.ExpectedAbsence(), "operator", [], default,
                requestedAcquisitions: intent, mode: DeploymentAdmissionMode.ResourceOnly);
            Assert.Equal(status, result.Status);
            Assert.Null(result.Plan);
            await using var verify = await contexts.CreateDbContextAsync();
            Assert.Equal(before, await verify.DurablePlans.CountAsync());
            Assert.Empty(await verify.OperationOutputs.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
        }
    }
}
