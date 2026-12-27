using System.Text;
using Haby.Kubernetes.Contracts;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class WorkloadLabelTests
{
    [Fact]
    public void App_only_selection_survives_manifest_planning_and_intent_roundtrip_without_becoming_ownership()
    {
        var implicitLabels = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/orders:v1"},"selector":{"app":"orders"}}
            """);
        var selected = DeploymentObjects.Create(DeploymentIntents.Prepare(implicitLabels, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid()));
        Assert.Equal("orders", selected.Metadata.Labels["app"]);
        Assert.Equal("orders", selected.Spec.Template.Metadata.Labels["app"]);
        Assert.Equal(KeyValuePair.Create("app", "orders"), Assert.Single(selected.Spec.Selector.MatchLabels));
        var workload = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/orders:v1"},
             "labels":{"example.org/team":"alpha","app":"orders"},"selector":{"app":"orders"}}
            """);
        var intent = DeploymentIntents.Prepare(workload, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        var encoded = DeploymentIntents.Encode(intent);
        var reloaded = DeploymentIntents.Decode(encoded);
        Assert.Equal(encoded, DeploymentIntents.Encode(reloaded));
        var deployment = DeploymentObjects.Create(reloaded);
        var app = Assert.Single(deployment.Spec.Selector.MatchLabels);
        Assert.Equal("app", app.Key);
        Assert.Equal("orders", app.Value);
        foreach (var labels in new[] { deployment.Metadata.Labels, deployment.Spec.Template.Metadata.Labels })
        {
            Assert.Equal(4, labels.Count);
            Assert.Equal("orders", labels["app"]);
            Assert.Equal("alpha", labels["example.org/team"]);
            Assert.Equal(intent.Owner.ToString("N"), labels[DeploymentIntents.OwnerKey]);
            Assert.Equal(intent.ManagedWorkload.ToString("N"), labels[DeploymentIntents.ManagedKey]);
        }
    }

    [Fact]
    public void Claimed_labels_and_selector_are_verified_independently_of_foreign_metadata()
    {
        var workload = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/orders:v1"},
             "labels":{"a.b/c-D":"A","A":"B","app":"orders"},"selector":{"app":"orders"}}
            """);
        var intent = DeploymentIntents.Prepare(workload, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        var encoded = DeploymentIntents.Encode(intent);
        Assert.Equal(encoded, DeploymentIntents.Encode(DeploymentIntents.Decode(encoded)));
        var live = KernelTests.Object(intent);
        live["metadata"]!["labels"]!["external"] = "untouched";
        var receipt = DeploymentObjects.Receipt(live, intent, ConfirmationSource.Response);
        Assert.Equal("untouched", live["metadata"]!["labels"]!["external"]!.GetValue<string>());
        foreach (var map in new[] { live["metadata"]!["labels"]!, live["spec"]!["template"]!["metadata"]!["labels"]!,
                     live["spec"]!["selector"]!["matchLabels"]! })
        {
            map["app"] = "wrong";
            Assert.Throws<WorkloadContractException>(() => DeploymentObjects.Receipt(live, intent, ConfirmationSource.Response));
            map["app"] = "orders";
        }
        EffectiveWorkload Next(EffectiveWorkload source) => workload with
        {
            Declaration = source.Declaration,
            ImageReference = source.ImageReference
        };
        var changedSelector = Assert.Throws<WorkloadContractException>(() => DeploymentIntents.Prepare(Next(PreparationTests.Resolve()),
            intent.Owner, intent.ManagedWorkload, 2, Guid.NewGuid(), receipt));
        Assert.Equal("immutable-selector", changedSelector.Code);
        foreach (var labels in new[] { """{"A":"B"}""", """{"a.b/c-D":"other","A":"B"}""", """{"a.b/c-D":"A","A":"B","other":"x"}""" })
        {
            var next = PreparationTests.Resolve($$$"""
                {"image":{"reference":"registry.example/orders:v2"},"labels":{{{labels}}},"selector":{"app":"orders"}}
                """);
            var changed = DeploymentIntents.Prepare(Next(next), intent.Owner, intent.ManagedWorkload, 2, Guid.NewGuid(), receipt);
            if (labels.Contains("other\":", StringComparison.Ordinal))
            {
                var disputed = live.DeepClone().AsObject();
                disputed["metadata"]!["labels"]!["other"] = "foreign";
                Assert.Throws<WorkloadContractException>(() => DeploymentObjects.EffectiveLabels(
                    k8s.KubernetesJson.Deserialize<k8s.Models.V1Deployment>(disputed.ToJsonString()), receipt.Projection, changed.Target));
            }
            var patch = DeploymentObjects.Patch(live, changed);
            foreach (var prefix in new[] { "/metadata/labels/", "/spec/template/metadata/labels/" })
            {
                var added = labels.Contains("other\":", StringComparison.Ordinal);
                var path = prefix + (added ? "other" : "a.b~1c-D");
                var edit = Assert.Single(patch, item => item!["path"]!.GetValue<string>() == path);
                Assert.Equal(added ? "add" : labels.Contains("a.b/", StringComparison.Ordinal) ? "replace" : "remove",
                    edit!["op"]!.GetValue<string>());
            }
            Assert.DoesNotContain(patch, item => item!["path"]!.GetValue<string>().Contains("external", StringComparison.Ordinal));
            Assert.Throws<WorkloadContractException>(() => DeploymentObjects.MatchesTarget(live, changed));
        }
        var same = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/orders:v2"},"labels":{"A":"B","a.b/c-D":"A"},"selector":{"app":"orders"}}
            """);
        var update = DeploymentIntents.Prepare(Next(same), intent.Owner, intent.ManagedWorkload, 2, Guid.NewGuid(), receipt);
        Assert.DoesNotContain(DeploymentObjects.Patch(live, update), op => op!["path"]!.GetValue<string>().Contains("labels", StringComparison.Ordinal));
    }

    [Fact]
    public void Omission_keeps_both_generated_selector_keys()
    {
        var intent = DeploymentIntents.Prepare(PreparationTests.Resolve(), Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        var selector = DeploymentObjects.Create(intent).Spec.Selector.MatchLabels;
        Assert.Equal(2, selector.Count);
        Assert.Equal(intent.Owner.ToString("N"), selector[DeploymentIntents.OwnerKey]);
        Assert.Equal(intent.ManagedWorkload.ToString("N"), selector[DeploymentIntents.ManagedKey]);
        Assert.DoesNotContain("\"selection\"", DeploymentIntents.Encode(intent), StringComparison.Ordinal);
        var labeled = DeploymentIntents.Prepare(PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/orders:v1"},"labels":{"other":"value"}}
            """), intent.Owner, intent.ManagedWorkload, 1, Guid.NewGuid());
        var deployment = DeploymentObjects.Create(labeled);
        Assert.Equal(selector, deployment.Spec.Selector.MatchLabels);
        Assert.Equal("value", deployment.Spec.Template.Metadata.Labels["other"]);
    }

    [Fact]
    public async Task Fresh_and_updated_custom_selection_recheck_both_directions_before_every_effect()
    {
        var workload = PreparationTests.Resolve("""
            {"image":{"reference":"registry.example/orders:v1"},"selector":{"app":"orders"},"labels":{"team":"shared"}}
            """);
        var intent = DeploymentIntents.Prepare(workload, Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        var live = KernelTests.Object(intent);
        var receipt = DeploymentObjects.Receipt(live, intent, ConfirmationSource.Response);
        var update = DeploymentIntents.Prepare(workload with { ImageReference = "registry.example/orders:v2" },
            intent.Owner, intent.ManagedWorkload, 2, Guid.NewGuid(), receipt);
        foreach (var active in new[] { intent, update })
        {
            foreach (var fault in new[] { "conflict", "forbidden", "valid" })
            {
                var api = new KernelTests.FakeApi((request, _) =>
                {
                    if (request.Method != HttpMethod.Get) return KernelTests.Reply(500);
                    if (request.RequestUri!.AbsolutePath.EndsWith("/services", StringComparison.Ordinal))
                    {
                        if (fault == "forbidden") return KernelTests.Reply(403);
                        if (fault == "conflict") return KernelTests.Reply(200, System.Text.Json.Nodes.JsonNode.Parse("""
                            {"metadata":{"resourceVersion":"9"},"items":[{"metadata":{"name":"peer","namespace":"test","uid":"peer-id"},
                             "spec":{"selector":{"team":"shared"}}}]}
                            """u8)!.AsObject());
                    }
                    var current = active.ExpectedUid is null ? null : live;
                    return AdoptionPlanningTests.Inventory(request, current) ??
                        (current is null ? KernelTests.Reply(404) : KernelTests.Reply(200, current));
                });
                var kernel = new DeploymentKernel(intent.Binding, _ => ValueTask.FromResult(new KernelClient(
                    new k8s.Kubernetes(new k8s.KubernetesClientConfiguration { Host = "https://fixture.invalid" }, api))));
                var result = await kernel.ExecuteAsync(active);
                Assert.Equal(fault == "valid" ? 1 : 0, result.WriteDispatches);
                Assert.Equal(result.WriteDispatches, api.Bodies.Count);
            }
        }
    }

    [Fact]
    public void Empty_duplicate_conflicting_and_reserved_selection_is_refused()
    {
        foreach (var extra in new[]
        {
            """ "labels":{} """, """ "selector":{} """, """ "labels":{"":"x"} """, """ "selector":{"app":""} """,
            """ "labels":{"app":"a","app":"a"} """, """ "selector":{"app":"a","app":"b"} """,
            """ "labels":{"app":"a"},"selector":{"app":"b"} """,
            """ "labels":{"wrong/key/format":"a"} """, """ "labels":{"app":"not valid"} """
        })
            Refuse(extra);
        foreach (var key in DeploymentIntents.Reserved)
        {
            Refuse("\"labels\":{\"" + key + "\":\"a\"}");
            Refuse("\"selector\":{\"" + key + "\":\"a\"}");
        }

        foreach (var key in new[] { new string('a', 64), "a.b/" + new string('z', 64), "invalid..key/name" })
            Assert.Equal("contract.schema", Assert.Throws<WorkloadContractException>(() =>
                KubernetesContract.DecodeWorkload(Encoding.UTF8.GetBytes("{\"image\":{\"reference\":\"registry.example/orders:v1\"},\"labels\":{\"" + key + "\":\"a\"}}"))).Code);

        var partial = string.Join(',', Enumerable.Range(1, 63).Select(index => $"\"key{index}\":\"ok\""));
        var labels = "\"labels\":{" + partial + "},";
        var selection = Decode(labels + """ "selector":{"key1":"ok","haby.dev/other":"ok"} """).Selection!;
        Assert.Equal(64, selection.Labels.Count);
        Assert.Equal(2, selection.Selector!.Count);
        Assert.Equal("labels.count", Refuse(labels + """ "selector":{"a":"ok","b":"ok"} """).Code);
        var oversized = string.Join(',', Enumerable.Range(1, 65).Select(index => $"\"key{index}\":\"ok\""));
        Assert.Equal("contract.schema", Refuse("\"labels\":{" + oversized + "}").Code);
        Assert.Equal("contract.duplicate", Refuse(""" "selector":{"x":"ok","x":"ok"} """).Code);
        Assert.Equal("selector.labels", Refuse(""" "labels":{"a":"x"},"selector":{"a":"y"} """).Code);

        static WorkloadContractException Refuse(string extra) => Assert.Throws<WorkloadContractException>(() => Decode(extra));
        static KubernetesWorkload Decode(string extra) =>
            KubernetesContract.DecodeWorkload(Encoding.UTF8.GetBytes("{\"image\":{\"reference\":\"registry.example/orders:v1\"}," + extra + "}"));
    }
}
