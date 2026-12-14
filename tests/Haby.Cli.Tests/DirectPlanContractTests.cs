using Haby.Operator.Contracts;
using Xunit;

namespace Haby.Cli.Tests;

public sealed class DirectPlanContractTests
{
    [Fact]
    public void Public_planning_accepts_exact_revision_without_staging_and_commits_only_by_plan_id()
    {
        var methods = ManifestOperator.Descriptor.Methods;
        var create = Assert.Single(methods, method => method.Name == "CreatePlan");
        Assert.Contains(create.InputType.Fields.InFieldNumberOrder(), field => field.Name == "reference");
        Assert.Contains(create.InputType.Fields.InFieldNumberOrder(), field => field.Name == "acquisitions");

        var commit = Assert.Single(methods, method => method.Name == "CommitPlan");
        Assert.Equal("plan_id", Assert.Single(commit.InputType.Fields.InFieldNumberOrder()).Name);
        Assert.Null(commit.OutputType.FindFieldByName("actual_generation"));
        Assert.All(new[] { DurablePlanSummary.Descriptor, DurableCommitSummary.Descriptor, DesiredGenerationSummary.Descriptor,
            CorrectivePlanReview.Descriptor }, summary => Assert.DoesNotContain(summary.Fields.InFieldNumberOrder(),
                field => field.Name.EndsWith("change_set_id", StringComparison.Ordinal)));
        Assert.All(new[] { create.OutputType, commit.OutputType }, reply =>
        {
            var statuses = reply.FindFieldByName("status").EnumType.Values;
            Assert.DoesNotContain(statuses, status => status.Name.Contains("CHANGE_SET", StringComparison.Ordinal) ||
                status.Name.EndsWith("_CLOSED", StringComparison.Ordinal));
        });
        Assert.DoesNotContain(methods, method => method.Name.Contains("ChangeSet", StringComparison.Ordinal) ||
            method.Name is "StageResourceImport" or "GetResourceImportRequest" or "ClosePlan");
    }
}
