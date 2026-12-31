using System.Text.Json;
using Haby.Cli;
using Haby.Operator.Contracts;
using Xunit;

namespace Haby.Cli.Tests;

public sealed partial class CliLoopbackTests
{
    [Fact]
    public void Removed_workload_progress_distinguishes_the_plan_from_confirmed_retirement()
    {
        var submit = new WorkloadSubmissionReply
        {
            Outcome = "submitted",
            Progress = new()
            {
                DeploymentId = Guid.NewGuid().ToString(),
                Generation = 2,
                DesiredGeneration = 2,
                Submission = "submitted",
                ResourcesReadyId = Guid.NewGuid().ToString(),
                SubmittedId = Guid.NewGuid().ToString()
            }
        };
        var wait = new GenerationReadinessReply
        {
            Outcome = "observed",
            Stop = "Complete",
            SubmittedId = submit.Progress.SubmittedId,
            SavedReadyId = Guid.NewGuid().ToString(),
            CurrentReady = true,
            OriginalRequestReady = true,
            CompletionReason = "recipient-evidence-incomplete"
        };
        void Invalid()
        {
            Assert.Throws<InvalidDataException>(() => SubmissionPresentation.Exit(submit));
            Assert.Throws<InvalidDataException>(() => ObservationPresentation.Exit(false, wait));
        }
        Invalid();
        foreach (var count in new[] { -1, 0, 513, int.MaxValue })
        {
            submit.Progress.RemovedWorkloads = wait.RemovedWorkloads = count;
            Invalid();
        }
        submit.Progress.RemovedWorkloads = wait.RemovedWorkloads = 1;
        var text = new StringWriter();
        var output = new CliTextPresenter(text);
        Assert.Equal(CliApplication.Success, output.PrintSubmission(submit));
        Assert.Equal(CliApplication.Rejected, output.PrintObservation(false, wait));
        Assert.Contains("Planned Workload removals: 1", text.ToString());
        Assert.DoesNotContain("Completed Workload removals", text.ToString());
        Assert.Throws<InvalidDataException>(() => ObservationPresentation.Exit(true, wait));
        wait.CurrentApplied = wait.OriginalRequestApplied = true;
        wait.CompletionReason = "applied";
        wait.AppliedGeneration = 2;
        Assert.Throws<InvalidDataException>(() => ObservationPresentation.Exit(false, wait));
        wait.RetirementCompleted = true;
        wait.RetirementId = Guid.NewGuid().ToString();
        Assert.Equal(CliApplication.Success, output.PrintObservation(false, wait));
        Assert.Contains("Completed Workload removals: 1", text.ToString());
        var json = new StringWriter();
        new CliJsonPresenter(json).PrintObservation(false, wait);
        using var result = JsonDocument.Parse(json.ToString());
        Assert.Equal(1, result.RootElement.GetProperty("data"u8).GetProperty("removedWorkloads"u8).GetInt32());
        json = new StringWriter();
        new CliJsonPresenter(json).PrintSubmission(submit);
        using var submitted = JsonDocument.Parse(json.ToString());
        Assert.Equal(1, submitted.RootElement.GetProperty("data"u8).GetProperty("progress"u8).GetProperty("removedWorkloads"u8).GetInt32());
        wait.Replayed = true;
        wait.CurrentReady = wait.CurrentApplied = false;
        text = new StringWriter();
        Assert.Equal(CliApplication.Rejected, new CliTextPresenter(text).PrintObservation(false, wait));
        Assert.Contains("Previously completed Workload removals: 1", text.ToString());
        wait.Stop = "Interrupted";
        Assert.Throws<InvalidDataException>(() => ObservationPresentation.Exit(false, wait));
        wait.Stop = "Complete";
        wait.Total = 1;
        wait.Members.Add(new GenerationReadinessMember
        {
            Subject = "Workload/api/main",
            Budget = "Active",
            Outcome = "Ready",
            Code = "ready"
        });
        Assert.Throws<InvalidDataException>(() => ObservationPresentation.Exit(false, wait));
        wait.Members[0].AttemptId = Guid.NewGuid().ToString();
        wait.Members[0].DeadlineUtc = DateTimeOffset.UtcNow.ToString("O");
        Assert.Equal(CliApplication.Rejected, ObservationPresentation.Exit(false, wait));
        wait.Members.Clear();
        wait.Total = 0;
        wait.ClearRemovedWorkloads();
        Assert.Throws<InvalidDataException>(() => ObservationPresentation.Exit(false, wait));
        Assert.Throws<InvalidDataException>(() => ObservationPresentation.Exit(false, new()
        {
            Outcome = "observed",
            CompletionReason = "not-ready"
        }));
        submit.Progress.RemovedWorkloads = wait.RemovedWorkloads = 512;
        submit.Progress.RetainedWorkloads = wait.RetainedWorkloads = 1;
        Invalid();
    }
}
