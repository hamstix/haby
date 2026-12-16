using Xunit;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Persistence.PostgreSql.Tests;

public sealed class ApplicationExportDependencyTests
{
    [Fact]
    public void Proposed_dependency_refuses_direct_and_transitive_cycles()
    {
        var alpha = ApplicationId.Create("alpha");
        var beta = ApplicationId.Create("beta");
        var gamma = ApplicationId.Create("gamma");
        var delta = ApplicationId.Create("delta");
        (ApplicationId Consumer, ApplicationId Owner)[] accepted = [(beta, gamma), (gamma, alpha)];
        Assert.True(ApplicationExportDependencies.ClosesCycle(alpha, [alpha], accepted));
        Assert.True(ApplicationExportDependencies.ClosesCycle(alpha, [beta], accepted));
        Assert.True(ApplicationExportDependencies.ClosesCycle(alpha, [gamma], accepted));
        Assert.False(ApplicationExportDependencies.ClosesCycle(alpha, [delta], accepted));
    }
}
