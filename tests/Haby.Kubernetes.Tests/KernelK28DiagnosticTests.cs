using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class KernelK28DiagnosticTests
{
    [Fact]
    public void Snapshot_has_one_fixed_line_of_closed_categories_counts_and_matches()
    {
        var line = DeploymentKernelK28Diagnostics.Format(KernelOutcome.Uncertain, "dispatch-uncertain",
            KernelOutcome.Confirmed, "observation-confirmed", 2, 1, 1, 2, 0, 0, true, true);
        Assert.Equal("Q243 kernel k28 Uncertain dispatch-uncertain Confirmed observation-confirmed 2 1 1 2 0 0 true true", line);
        Assert.Equal(15, line.Split(' ').Length);
        Assert.DoesNotContain('\r', line); Assert.DoesNotContain('\n', line);
    }

    [Theory]
    [InlineData("password=private")]
    [InlineData("https://private.invalid")]
    [InlineData("403")]
    [InlineData("raw-uid-00000000-0000-0000-0000-000000000001")]
    [InlineData("{\"metadata\":{\"uid\":\"private\"}}")]
    [InlineData("dispatch-uncertain\nprivate-stack")]
    public void Unknown_or_private_code_text_is_never_retained(string input)
    {
        var line = DeploymentKernelK28Diagnostics.Format(KernelOutcome.Uncertain, input,
            KernelOutcome.NotConfirmed, input, 1, 0, 0, 1, 0, 0, false, false);
        Assert.Equal("Q243 kernel k28 Uncertain unknown NotConfirmed unknown 1 0 0 1 0 0 false false", line);
        Assert.DoesNotContain(input, line);
        Assert.InRange(line.Length, 1, DeploymentKernelK28Diagnostics.MaximumLineLength);
    }

    [Fact]
    public void Unknown_enums_and_out_of_bound_counts_have_closed_fallbacks()
    {
        var line = DeploymentKernelK28Diagnostics.Format((KernelOutcome)int.MaxValue, null,
            (KernelOutcome)(-1), new string('x', 10000), -1, int.MaxValue, 4, -2, 99, 4, false, false);
        Assert.Equal("Q243 kernel k28 unknown unknown unknown unknown u u u u u u false false", line);
    }

    [Fact]
    public void Longest_categories_and_unknown_counts_stay_inside_existing_channel_bound()
    {
        var line = DeploymentKernelK28Diagnostics.Format(KernelOutcome.ObservationUnavailable, "observation-unavailable",
            KernelOutcome.ObservationUnavailable, "observation-unavailable", -1, -1, -1, -1, -1, -1, false, false);
        Assert.InRange(line.Length, 1, 160);
        Assert.Equal(160, DeploymentKernelK28Diagnostics.MaximumLineLength);
        Assert.Equal(line.Length, System.Text.Encoding.UTF8.GetByteCount(line));
        Assert.DoesNotContain('\r', line); Assert.DoesNotContain('\n', line);
    }
}
