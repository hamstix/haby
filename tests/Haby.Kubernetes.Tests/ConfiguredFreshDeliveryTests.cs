using System.Text;
using k8s.Models;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class ConfiguredFreshDeliveryTests
{
    [Theory]
    [InlineData(true, "fresh", true, "fresh", true)]
    [InlineData(false, "fresh", true, "fresh", false)]
    [InlineData(true, "old", true, "old", false)]
    [InlineData(true, "fresh", false, "fresh", false)]
    [InlineData(true, "fresh", true, "replaced", false)]
    [InlineData(true, "fresh", true, null, false)]
    public async Task Requests_alone_cannot_prove_fresh_delivery(bool requested, string uid, bool marker, string? confirmed, bool expected)
    {
        var result = await ConfiguredFreshDelivery.IsDeliveredAsync(requested, "old",
            _ => Task.FromResult<V1Pod?>(Pod(uid)), (_, _) => Task.FromResult(marker),
            (_, _) => Task.FromResult(confirmed is null ? null : Pod(confirmed)), CancellationToken.None);

        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task Startup_marker_requires_an_exact_line_and_bounded_output()
    {
        static MemoryStream Output(string value) => new(Encoding.UTF8.GetBytes(value));
        Assert.False(await ConfiguredFreshDelivery.ReadMarkerAsync(Output("private-primary-started-data"), CancellationToken.None));
        Assert.True(await ConfiguredFreshDelivery.ReadMarkerAsync(Output("primary-started\r\n"), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ConfiguredFreshDelivery.ReadMarkerAsync(Output(new string('x', 4097)), CancellationToken.None));
    }

    private static V1Pod Pod(string uid) => new() { Metadata = new() { Uid = uid } };
}
