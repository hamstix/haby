using Haby.Kubernetes;

internal static class DeploymentKernelK28Fixture
{
    internal static DeploymentIntent Create(DeploymentIntent prior) => prior with
    {
        Name = "k28-independent",
        Owner = Guid.NewGuid(),
        ManagedWorkload = Guid.NewGuid(),
        TargetGeneration = 1,
        Operation = Guid.NewGuid(),
        ExpectedUid = null,
        LastConfirmed = null,
        Target = prior.Target with { Image = "registry.k8s.io/pause:3.9", Replicas = 1 }
    };

    internal static DeploymentIntent Patch(DeploymentIntent fixture, string uid) => fixture with
    {
        ExpectedUid = uid,
        LastConfirmed = fixture.Target,
        TargetGeneration = fixture.TargetGeneration + 1,
        Operation = Guid.NewGuid(),
        Target = fixture.Target with { Image = "registry.k8s.io/pause:3.10" }
    };
}
