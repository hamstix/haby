using System.Text.Json;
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

        var resolve = Assert.Single(methods, method => method.Name == "ResolveApplicationTarget");
        Assert.Equal(["environment_id", "application_id", "purpose"], resolve.InputType.Fields.InFieldNumberOrder().Select(field => field.Name));
        var commit = Assert.Single(methods, method => method.Name == "CommitPlan");
        Assert.Equal(["plan_id", "replacement_approval"], commit.InputType.Fields.InFieldNumberOrder().Select(field => field.Name));
        Assert.NotNull(DurablePlanSummary.Descriptor.FindFieldByName("replacement_approval"));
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
    [Fact]
    public void Plan_output_shows_frozen_workload_objects_and_target_changes()
    {
        var reply = new PlanningReply { Status = PlanningStatus.Planned, Plan = new() { Reference = new() } };
        reply.Plan.WorkloadAdoption.Add(new AcquisitionPayload()
        {
            Format = "haby.kubernetes.adoption-plan/v2",
            Json = """{"Objects":[{"Name":"installed-api","Action":1,"Uid":"existing"}],"Changes":["image","configuration-bootstrap"]}"""
        });
        using var json = new StringWriter();
        using var text = new StringWriter();
        Assert.Equal(0, new CliJsonPresenter(json).PrintPlanning("plan create", reply));
        Assert.Equal(0, new CliTextPresenter(text).PrintPlanning("plan create", reply));
        using var output = JsonDocument.Parse(json.ToString());
        var acquisition = output.RootElement.GetProperty("data").GetProperty("plan").GetProperty("workloadAcquisitions")[0];
        var preview = acquisition.GetProperty("preview");
        Assert.Equal("installed-api", preview.GetProperty("Objects")[0].GetProperty("Name").GetString());
        Assert.Contains("configuration-bootstrap", text.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("no Provider preflight", text.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replacement_candidates_require_distinct_exact_subjects_and_explicit_adoption()
    {
        var path = Path.GetTempFileName();
        try
        {
            const string item = """{"component":"orders","workload":"api"}""";
            foreach (var list in new[] { "[]", "[null]", $"[{item},{item}]", """[{"component":"orders"}]""",
                """[{"component":"orders","workload":"*"}]""", "[" + string.Join(',', Enumerable.Range(1, 33).Select(i => item.Replace("api", $"api{i}"))) + "]" })
            {
                await File.WriteAllTextAsync(path, $$"""{"workloads":{"mode":"adopt-or-create","replaceDeployments":{{list}} } }""");
                await Assert.ThrowsAsync<InvalidDataException>(() => CliResourceAcquisitions.ReadDirectAsync(path, default));
            }
            await File.WriteAllTextAsync(path, $$"""{"workloads":{"mode":"create","replaceDeployments":[{{item}}] } }""");
            await Assert.ThrowsAsync<InvalidDataException>(() => CliResourceAcquisitions.ReadDirectAsync(path, default));
            await File.WriteAllTextAsync(path, $$"""{"workloads":{"mode":"adopt-or-create","replaceDeployments":[{{item}}] } }""");
            var result = await CliResourceAcquisitions.ReadDirectAsync(path, default);
            var candidate = Assert.Single(result.Workloads.ReplaceDeployments);
            Assert.Equal(("orders", "api"), (candidate.Component, candidate.Workload));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("{}", null)]
    [InlineData("""{"workloads":{"mode":"create"}}""", WorkloadAcquisitionMode.Create)]
    [InlineData("""{"workloads":{"mode":"adopt-or-create"}}""", WorkloadAcquisitionMode.AdoptOrCreate)]
    public async Task Acquisitions_file_carries_only_the_workload_policy(string document, WorkloadAcquisitionMode? mode)
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, document);
            var acquisitions = await CliResourceAcquisitions.ReadDirectAsync(path, default);
            Assert.Equal(mode, acquisitions.Workloads?.Mode);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("""{"workloads":{}}""")]
    [InlineData("""{"workloads":{"mode":"adopt"}}""")]
    [InlineData("""{"workloads":{"mode":"adopt-or-create","objects":[]}}""")]
    public async Task Acquisitions_file_refuses_unknown_workload_policies_and_object_overrides(string document)
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, document);
            await Assert.ThrowsAsync<InvalidDataException>(() => CliResourceAcquisitions.ReadDirectAsync(path, default));
        }
        finally { File.Delete(path); }
    }
}
