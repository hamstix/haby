using System.Text;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Kubernetes.Contracts;
using Haby.Manifest;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class ConfiguredDeploymentUpdateTargetTests
{
    [Fact]
    public async Task Actual_qualification_target_envelope_imports_with_registered_workload_contract()
    {
        const string source = "ghcr.io/hamstix/haby-runtime-consumer@sha256:";
        const string destination = "ghcr.io:443/hamstix/haby-runtime-consumer@sha256:";
        string[] digests =
        [
            "192203c5c93a3d21989b0b7b54a1e687fa03c35ea75b14fb11018aef99fd378a",
            "09444ca2df174bf85574fcb5a281820c730d933a0d8200e1467aa5a5330e27f9"
        ];
        foreach (var digest in digests)
        {
            var envelope = JsonNode.Parse("""
                {"applicationVersion":"1.0.0","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"orders"},
                "spec":{"components":{"api":{"documents":{"settings":{"fileName":"settings.json","format":"json","template":{}}},"workloads":{"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary",
                "properties":{"image":{"reference":"registry.example/app:v1"},"configuration":{"documents":["settings"]}}}}}}}}}
                """u8)!;
            var target = ConfiguredDeploymentUpdateTarget.PrepareEnvelope(envelope, source + digest);
            var store = new InMemoryManifestImportStore();
            var importer = new ImportApplicationManifest(store,
                new ManifestContractCatalog([], [KubernetesContract.Definition], [], []), TimeProvider.System);

            var result = await importer.ExecuteAsync(Encoding.UTF8.GetBytes(envelope.ToJsonString()), "qualification");

            Assert.IsType<ImportApplicationManifestResult.Succeeded>(result);
            Assert.Single(store.Revisions);
            Assert.Equal("configured-update-v2", envelope["applicationVersion"]!.GetValue<string>());
            Assert.Equal(destination + digest, target);
        }

        string[] refused =
        [
            "ghcr.io/hamstix/haby-runtime-consumer:latest",
            destination + digests[0],
            source + digests[0][..63],
            source + digests[0].ToUpperInvariant(),
            source + digests[0] + " ",
            "ghcr.io/foreign/haby-runtime-consumer@sha256:" + digests[0],
            "ghcr.io/hamstix/haby-runtime-consumer:tag@sha256:" + digests[0]
        ];
        foreach (var image in refused)
            Assert.Throws<InvalidOperationException>(() => ConfiguredDeploymentUpdateTarget.ImageReference(image));
    }
}
