using Haby.Application;
using Haby.Configuration.Contracts;
using System.Collections.Immutable;
using Haby.Kubernetes;
using Haby.Domain;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text;
using Haby.Manifest;
using Xunit;

namespace Haby.Kubernetes.Tests;

public sealed class DeploymentImageUpdateTests
{
    [Fact]
    public void Ordinary_label_update_is_admitted_but_an_explicit_different_selector_has_a_specific_refusal()
    {
        var original = InternalDeploymentPlacementTests.Contexts(false)[0];
        var created = DeploymentIntents.Prepare(InternalDeploymentAction.Resolve(original), Guid.Parse(original.Key.DeploymentId.ToString()),
            original.ManagedIdentity, original.Key.Generation.Value, original.Marker);
        var receipt = Receipt(created);
        DurablePlanningInputs Change(string field) => Target(original, root => Properties(root)[field] =
            new JsonObject { ["kind"] = "object", ["members"] = new JsonObject { ["team"] = Value("orders") } });
        DeploymentImageUpdateDocument Capture(string field) => DeploymentImageUpdate.Capture(original, Change(field), "v2",
            DeploymentIntents.Encode(created), DeploymentIntents.Encode(receipt));
        Assert.Equal(WorkloadUpdateRefusal.ImmutableSelectorMismatch, Assert.Throws<WorkloadUpdateRefusedException>(() => Capture("selector")).Reason);
        Assert.Throws<InvalidDataException>(() => DeploymentImageUpdate.Capture(original, Change("selector"), "v2",
            DeploymentIntents.Encode(created), DeploymentIntents.Encode(receipt with { Operation = Guid.NewGuid() })));
        var mixed = Target(original, root =>
        {
            Properties(root)["labels"] = new JsonObject { ["kind"] = "object", ["members"] = new JsonObject { ["team"] = Value("orders") } };
            Properties(root)["image"]!["members"]!["reference"] = Value("registry.example/app:v2");
        });
        Assert.Equal("ImageChanged", DeploymentImageUpdate.Capture(original, mixed, "v2",
            DeploymentIntents.Encode(created), DeploymentIntents.Encode(receipt)).Classification);
        Assert.Equal(receipt.Uid, Capture("labels").Uid);
        Assert.False(WorkloadUpdateInputs.Same(original.Inputs, Change("labels"), correctiveSettings: true));
    }

    [Fact]
    public void Confirmed_UPDATE_can_be_the_original_producer_only_with_its_exact_prior_receipt()
    {
        var original = InternalDeploymentPlacementTests.Contexts(false)[0];
        var created = DeploymentIntents.Prepare(InternalDeploymentAction.Resolve(original), Guid.Parse(original.Key.DeploymentId.ToString()),
            original.ManagedIdentity, original.Key.Generation.Value, original.Marker);
        var createdReceipt = Receipt(created);
        var secondInputs = Target(original, root => Properties(root)["image"]!["members"]!["reference"] = Value("registry.example/app:v2"));
        var delta = DeploymentImageUpdate.Payload(DeploymentImageUpdate.Capture(original, secondInputs, "v2", DeploymentIntents.Encode(created), DeploymentIntents.Encode(createdReceipt)));
        var second = original with
        {
            Key = original.Key with { Generation = DeploymentGeneration.Create(original.Key.Generation.Value + 1) },
            Inputs = secondInputs,
            Provider = secondInputs.Providers.Entries[original.Subject],
            ApplicationVersion = "v2",
            Marker = Guid.NewGuid(),
            Update = new(original, delta, DeploymentIntents.Encode(created), DeploymentIntents.Encode(createdReceipt))
        };
        var updateIntent = new InternalDeploymentAction(null!, update: true).Prepare(second);
        var updated = DeploymentIntents.Decode(updateIntent);
        var updatedReceipt = Receipt(updated) with { KubernetesGeneration = 2 };
        var thirdInputs = Target(second, root => Properties(root)["image"]!["members"]!["reference"] = Value("registry.example/app:v3"));
        var captured = DeploymentImageUpdate.Capture(second, thirdInputs, "v3", updateIntent, DeploymentIntents.Encode(updatedReceipt));
        Assert.Equal("original-uid", captured.Uid); Assert.Equal("registry.example/app:v2", captured.PreviousImage); Assert.Equal("registry.example/app:v3", captured.TargetImage);
        Assert.Throws<InvalidDataException>(() => DeploymentImageUpdate.Capture(second with { Update = null }, thirdInputs, "v3", updateIntent, DeploymentIntents.Encode(updatedReceipt)));
        var foreign = second with { Update = second.Update! with { Receipt = DeploymentIntents.Encode(createdReceipt with { Uid = "foreign-uid" }) } };
        Assert.Throws<InvalidDataException>(() => DeploymentImageUpdate.Capture(foreign, thirdInputs, "v3", updateIntent, DeploymentIntents.Encode(updatedReceipt)));
    }
    [Theory]
    [InlineData("confirmed")]
    [InlineData("ordinary")]
    [InlineData("foreign-uid")]
    [InlineData("stale-desired")]
    [InlineData("invalid-inventory")]
    public void Corrective_update_keeps_original_confirmed_uid_and_ordinary_generation_guard(string fault)
    {
        var original = InternalDeploymentPlacementTests.Contexts(false)[0];
        var intent = DeploymentIntents.Prepare(InternalDeploymentAction.Resolve(original), Guid.Parse(original.Key.DeploymentId.ToString()),
            original.ManagedIdentity, original.Key.Generation.Value, original.Marker);
        var receipt = Receipt(intent);
        var target = Target(original, root => Properties(root)["image"]!["members"]!["reference"] = Value("registry.example/app:corrected"));
        var delta = DeploymentImageUpdate.Payload(DeploymentImageUpdate.Capture(original, target, "corrected", DeploymentIntents.Encode(intent), DeploymentIntents.Encode(receipt)));
        var expected = original.Key.Generation.Value + 1;
        var physical = new CorrectivePhysicalWorkloadFact(original.Key, original.ManagedIdentity, original.Marker, DeploymentIntents.Encode(intent), DeploymentIntents.Encode(receipt));
        InternalCorrectiveUpdateOrigin? correction = fault == "ordinary" ? null : new(fault == "stale-desired" ? expected + 1 : expected,
            fault == "invalid-inventory" ? new string('z', 64) : new string('a', 64), fault == "foreign-uid" ? "foreign" : receipt.Uid, physical);
        var current = original with
        {
            Key = original.Key with { Generation = DeploymentGeneration.Create(expected + 1) },
            Inputs = target,
            Provider = target.Providers.Entries[original.Subject],
            ApplicationVersion = "corrected",
            Marker = Guid.NewGuid(),
            Update = new(original, delta, DeploymentIntents.Encode(intent), DeploymentIntents.Encode(receipt), correction)
        };
        var handler = new InternalDeploymentAction(null!, update: true);
        if (fault != "confirmed") { Assert.Throws<InvalidDataException>(() => handler.Prepare(current)); return; }
        var prepared = DeploymentIntents.Decode(handler.Prepare(current));
        Assert.Equal(expected + 1, prepared.TargetGeneration);
        Assert.Equal("original-uid", prepared.ExpectedUid);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Accepted_deep_Profile_compares_image_updates_and_refuses_changed_nested_values(bool changed)
    {
        static ConfigurationProfileRevision Profile(string leaf)
        {
            var payload = Encoding.UTF8.GetBytes("""{"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfile","metadata":{"id":"deep","revision":1},"spec":{"documents":{"deep-settings":{"fileName":"deep.json","format":"json","template":""" + new string('[', 60) + leaf + new string(']', 60) + "}}}}");
            var accepted = ProfilePayloadParser.ParseProfile(payload);
            Assert.True(accepted.IsSuccess, string.Join(",", accepted.Diagnostics.Select(x => x.Code)));
            return accepted.Declaration!;
        }
        var token = AssignmentToken.New();
        DurablePlanningInputs Selected(DurablePlanningInputs inputs, ConfigurationProfileRevision profile)
        {
            var scopes = ConfigurationPlanningSnapshot.Targets(inputs.Providers.Declaration).Select(t =>
                new ConfigurationPlanningScope(t, t is ProfileAssignmentTarget.Environment ? token : null,
                    new(t, t is ProfileAssignmentTarget.Environment ? [new ProfileDecision.Use(profile.Reference)] : [])));
            var prepared = ConfigurationPlanningSnapshot.Prepare(inputs.Revision, inputs.Providers.Declaration, scopes, [profile]);
            Assert.True(prepared.Expansion.IsSuccess);
            return inputs with { Configuration = prepared.Snapshot! };
        }
        var context = InternalDeploymentPlacementTests.Contexts(false)[0];
        var baseline = Selected(context.Inputs, Profile("0"));
        var target = Selected(Target(context, root => Properties(root)["image"]!["members"]!["reference"] = Value("registry.example/app:v2")), Profile(changed ? "1" : "0"));
        var snapshot = ConfigurationPlanningSnapshotCodec.Encode(baseline.Configuration!);
        using var document = JsonDocument.Parse(snapshot, new JsonDocumentOptions { MaxDepth = 160 });
        static int Depth(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => 1 + value.EnumerateObject().Select(x => Depth(x.Value)).DefaultIfEmpty().Max(),
            JsonValueKind.Array => 1 + value.EnumerateArray().Select(Depth).DefaultIfEmpty().Max(),
            _ => 0
        };
        Assert.InRange(Depth(document.RootElement), 65, 160);
        Assert.Equal(baseline.Configuration, ConfigurationPlanningSnapshotCodec.Decode(snapshot, baseline.Revision));
        Assert.Equal(!changed, WorkloadUpdateInputs.Same(baseline, target));
    }
    [Fact]
    public void Same_version_frozen_parameter_change_preserves_the_workload_and_receipt()
    {
        var current = InternalDeploymentPlacementTests.Contexts(false, configured: true)[0];
        DurablePlanningInputs Frozen(bool enabled, string? container = null) => Target(current, root =>
        {
            root["spec"]!["parameters"]!["enabled"] = JsonNode.Parse("""{"kind":"boolean","description":null,"default":null}"""u8);
            root["spec"]!["components"]!["api"]!["documents"]!["settings"]!["parameterProjections"] =
                JsonNode.Parse("""[{"parameter":"enabled","path":"/Enabled"}]"""u8);
            if (container is not null) Properties(root)["containerName"] = Value(container);
        }, revisionNumber: current.Inputs.Revision.RevisionNumber.Value, assignments: new Dictionary<ApplicationParameterKey, ConfigurationValue>
        {
            [new(null, ManifestLocalId.Create("enabled"))] = new ConfigurationBoolean(enabled)
        });

        current = current with { Inputs = Frozen(false) };
        var target = Frozen(true);
        var before = InternalDeploymentAction.Resolve(current);
        var bootstrap = new RuntimeBootstrap(1, Guid.CreateVersion7().ToString("D"),
            ImmutableSortedDictionary<string, string>.Empty.Add("settings", Guid.CreateVersion7().ToString("D")),
            RuntimeBootstrap.TokenPath, before.Placement.Declaration.RuntimeConfiguration!);
        var runtime = new DeploymentRuntime(before.Objects.Single(x => x.Kind == "ServiceAccount").Name, "account-uid",
            $"urn:haby:{Guid.CreateVersion7():D}:{before.Provider.Instance}", RuntimeBootstrapCodec.Encode(bootstrap));
        var original = DeploymentIntents.Prepare(before, Guid.Parse(current.Key.DeploymentId.ToString()),
            current.ManagedIdentity, current.Key.Generation.Value, current.Marker, runtime: runtime);
        var intentJson = DeploymentIntents.Encode(original);
        var receiptJson = DeploymentIntents.Encode(Receipt(original));
        var captured = DeploymentImageUpdate.Capture(current, target, current.ApplicationVersion, intentJson, receiptJson);
        Assert.Equal("UnchangedImage", captured.Classification);
        Assert.Equal(captured.PreviousImage, captured.TargetImage);
        Assert.Equal("original-uid", captured.Uid);
        Assert.Equal(receiptJson, captured.PreviousReceipt);
        Assert.Throws<WorkloadUpdateRefusedException>(() =>
            DeploymentImageUpdate.Capture(current, Frozen(true, "different"), current.ApplicationVersion, intentJson, receiptJson));
        Assert.Throws<WorkloadUpdateRefusedException>(() =>
            DeploymentImageUpdate.Capture(current, target, "different-version", intentJson, receiptJson));
    }

    [Fact]
    public void Reordered_maps_and_a_new_source_revision_preserve_semantic_inputs()
    {
        var context = InternalDeploymentPlacementTests.Contexts(false)[0];
        var target = Target(context, root =>
        {
            var components = root["spec"]!["components"]!.AsObject();
            var reversed = components.Reverse().Select(x => (x.Key, Value: x.Value!.DeepClone())).ToArray();
            components.Clear();
            foreach (var item in reversed) components.Add(item.Key, item.Value);
        });
        Assert.NotEqual(context.Inputs.Revision, target.Revision);
        Assert.True(WorkloadUpdateInputs.Same(context.Inputs, target));
    }
    [Theory]
    [InlineData("reference", "registry.example/app:v2", "registry.example/app:v2")]
    [InlineData("tag", "release-2", "registry.example/app:release-2")]
    [InlineData("tagFrom", "applicationVersion", "registry.example/app:exact-v2")]
    public void Image_forms_resolve_the_exact_target_version(string form, string value, string expected)
    {
        var context = InternalDeploymentPlacementTests.Contexts(false)[0];
        // Complete references do not need a registry; composed forms select one exact Placement.
        context = WithRegistry(context);
        var target = Target(context, root =>
        {
            var image = form == "reference" ? new JsonObject { ["reference"] = Value(value) } :
                new JsonObject { ["name"] = Value("app"), [form] = Value(value) };
            Properties(root)["image"] = new JsonObject { ["kind"] = "object", ["members"] = image };
        });
        var intent = DeploymentIntents.Prepare(InternalDeploymentAction.Resolve(context), Guid.Parse(context.Key.DeploymentId.ToString()),
            context.ManagedIdentity, context.Key.Generation.Value, context.Marker);
        var receipt = Receipt(intent);
        var result = DeploymentImageUpdate.Capture(context, target, "exact-v2", DeploymentIntents.Encode(intent), DeploymentIntents.Encode(receipt));
        Assert.Equal("ImageChanged", result.Classification);
        Assert.Equal(expected, result.TargetImage);
        Assert.Equal("registry.example/app:v1", result.PreviousImage);
        Assert.Equal(receipt.Uid, result.Uid);
        Assert.True(WorkloadUpdateInputs.Same(context.Inputs, target));
    }

    [Theory]
    [InlineData("container")]
    [InlineData("replicas")]
    [InlineData("component-added")]
    [InlineData("workload-removed")]
    [InlineData("document")]
    [InlineData("provider")]
    public void Nonimage_or_membership_changes_are_not_silently_absorbed(string fault)
    {
        var context = InternalDeploymentPlacementTests.Contexts(false, configured: true)[0];
        if (fault == "provider")
        {
            var entries = context.Inputs.Providers.Entries.Values.Select(x => x with { Configuration = ProviderConfigurationRevisionNumber.Create(2) });
            Assert.False(WorkloadUpdateInputs.Same(context.Inputs, context.Inputs with { Providers = new(context.Inputs.Providers.Declaration, context.Inputs.Environment, entries) }));
            return;
        }
        var target = Target(context, root =>
        {
            var components = root["spec"]!["components"]!.AsObject();
            switch (fault)
            {
                case "container": Properties(root)["containerName"] = Value("different"); break;
                case "replicas": Properties(root)["overrides"] = new JsonObject { ["kind"] = "object", ["members"] = new JsonObject { ["replicas"] = new JsonObject { ["kind"] = "number", ["value"] = "2" } } }; break;
                case "component-added": components["extra"] = components["worker"]!.DeepClone(); break;
                case "workload-removed": components["worker"]!["workloads"]!.AsObject().Remove("main"); break;
                case "document": components["api"]!["documents"]!["settings"]!["file"] = "changed.json"; break;
            }
        }, rebuildProviders: true);
        Assert.False(WorkloadUpdateInputs.Same(context.Inputs, target));
    }

    [Fact]
    public void Corrective_image_capture_compares_exact_inputs_without_inventing_a_member_receipt()
    {
        var context = InternalDeploymentPlacementTests.Contexts(false)[0];
        var target = Target(context, root => Properties(root)["image"]!["members"]!["reference"] = Value("registry.example/app:corrected"));
        IInternalWorkloadCorrectionPlanner planner = new InternalDeploymentAction(null!);
        var captured = planner.CaptureCorrection(context.Inputs, context.ApplicationVersion, target, "corrected", (ProviderInput.Workload)context.Subject);
        Assert.Equal("registry.example/app:v1", captured.PreviousImage);
        Assert.Equal("registry.example/app:corrected", captured.TargetImage);
        var changed = Target(context, root => Properties(root)["containerName"] = Value("different"));
        Assert.Throws<InvalidDataException>(() => planner.CaptureCorrection(context.Inputs, context.ApplicationVersion, changed, "corrected", (ProviderInput.Workload)context.Subject));
    }

    [Fact]
    public void Frozen_deployment_review_distinguishes_template_scalar_and_incomplete_evidence()
    {
        var current = InternalDeploymentPlacementTests.Contexts(false)[0];
        var before = InternalDeploymentAction.Resolve(current);
        var intent = DeploymentIntents.Prepare(before, Guid.Parse(current.Key.DeploymentId.ToString()),
            current.ManagedIdentity, current.Key.Generation.Value, current.Marker);
        var target = Target(current, root => Properties(root)["overrides"] = new JsonObject
        {
            ["kind"] = "object",
            ["members"] = new JsonObject { ["minReadySeconds"] = new JsonObject { ["kind"] = "number", ["value"] = "2" } }
        });
        var subject = (ProviderInput.Workload)current.Subject;
        var after = InternalDeploymentAction.Resolve(target, current.ApplicationVersion, subject);
        DeploymentImageUpdateDocument Capture(DurablePlanningInputs inputs) =>
            DeploymentImageUpdate.Capture(current, inputs, current.ApplicationVersion, DeploymentIntents.Encode(intent), DeploymentIntents.Encode(Receipt(intent)));
        var delta = Capture(target);
        var member = new WorkloadUpdateMember(intent.Component, intent.Workload, intent.ManagedWorkload,
            "deployment", 1, "target", current.Key.OperationId.Value, Guid.NewGuid(), null, DeploymentImageUpdate.Payload(delta), []);
        var update = new WorkloadUpdateDocument(2, intent.Owner, intent.TargetGeneration + 1,
            new(intent.TargetGeneration, Guid.NewGuid(), new string('A', 64), Guid.NewGuid(), new string('B', 64), WorkloadAppliedBaselineKind.Workload),
            [member], [], [], [], []);
        WorkloadUpdateReview Review(WorkloadUpdateMember item) => KubernetesWorkloadPlanDescriber.Review(after, update with { Members = [item] }, item);
        Assert.Equal(new WorkloadUpdateReview(DeploymentChange.PatchInPlace, null), Review(member));
        Assert.Throws<InvalidDataException>(() => Review(member with { RetainsDeployment = true }));
        Assert.Throws<InvalidDataException>(() => Review(member with { Delta = DeploymentImageUpdate.Payload(delta with { Version = 2 }) }));
        Assert.Throws<InvalidDataException>(() => Review(member with { Delta = DeploymentImageUpdate.Payload(delta with { Uid = "foreign" }) }));
        Assert.Throws<InvalidDataException>(() => Review(member with
        {
            Delta = DeploymentImageUpdate.Payload(delta with { MinReadySeconds = null, Classification = "UnchangedImage" })
        }));
        Assert.Throws<InvalidDataException>(() => KubernetesWorkloadPlanDescriber.Review(after,
            update with { RetainedBindings = [new(Guid.NewGuid(), member.ManagedIdentity, Guid.NewGuid(), "unexpected", 1, "payload")] }, member));
        var template = Target(current, root => Properties(root)["labels"] = new JsonObject
        {
            ["kind"] = "object",
            ["members"] = new JsonObject { ["team"] = Value("orders") }
        });
        var changed = member with { Delta = DeploymentImageUpdate.Payload(Capture(template)) };
        Assert.Equal(new WorkloadUpdateReview(DeploymentChange.TemplateRollout, null), KubernetesWorkloadPlanDescriber.Review(
            InternalDeploymentAction.Resolve(template, current.ApplicationVersion, subject), update with { Members = [changed] }, changed));
    }

    [Fact]
    public void Ordinary_scale_keeps_the_configured_template_and_patches_only_the_replica_scalar_and_markers()
    {
        var current = InternalDeploymentPlacementTests.Contexts(false, configured: true)[0];
        var target = Target(current, root => Properties(root)["overrides"] = new JsonObject
        {
            ["kind"] = "object",
            ["members"] = new JsonObject { ["replicas"] = new JsonObject { ["kind"] = "number", ["value"] = "2" } }
        });
        var before = InternalDeploymentAction.Resolve(current);
        var after = InternalDeploymentAction.Resolve(target, current.ApplicationVersion, (ProviderInput.Workload)current.Subject);
        Assert.Equal(1, before.Settings.Replicas);
        Assert.Equal(2, after.Settings.Replicas);
        var bootstrap = new RuntimeBootstrap(1, Guid.CreateVersion7().ToString("D"),
            ImmutableSortedDictionary<string, string>.Empty.Add("settings", Guid.CreateVersion7().ToString("D")),
            RuntimeBootstrap.TokenPath, before.Placement.Declaration.RuntimeConfiguration!);
        var runtime = new DeploymentRuntime(before.Objects.Single(x => x.Kind == "ServiceAccount").Name, "account-uid",
            $"urn:haby:{Guid.CreateVersion7():D}:{before.Provider.Instance}", RuntimeBootstrapCodec.Encode(bootstrap));
        var original = DeploymentIntents.Prepare(before, Guid.Parse(current.Key.DeploymentId.ToString()),
            current.ManagedIdentity, current.Key.Generation.Value, current.Marker, runtime: runtime);
        var receipt = Receipt(original);
        var frozen = DeploymentImageUpdate.Capture(current, target, current.ApplicationVersion,
            DeploymentIntents.Encode(original), DeploymentIntents.Encode(receipt));
        Assert.Equal(receipt.Uid, frozen.Uid);
        Assert.Equal(frozen.PreviousImage, frozen.TargetImage);
        Assert.Equal("ReplicaChanged", frozen.Classification);
        Assert.Equal(new CorrectiveReplicaDelta(1, 2), frozen.Replicas);
        Assert.Null(frozen.Maintenance);
        var member = new WorkloadUpdateMember(original.Component, original.Workload, original.ManagedWorkload,
            "deployment", 1, "target", current.Key.OperationId.Value, Guid.NewGuid(), null, DeploymentImageUpdate.Payload(frozen), ["settings"]);
        var binding = new WorkloadUpdateBinding(Guid.Parse(bootstrap.BindingId), member.ManagedIdentity, Guid.NewGuid(), "binding", 1, "payload");
        var publication = new WorkloadUpdatePublication(Guid.NewGuid(), binding.Id, Guid.Parse(bootstrap.Documents["settings"]),
            Guid.NewGuid(), binding.Token, "request", Guid.NewGuid(), new string('A', 64));
        var prepare = new WorkloadUpdateDocument(2, original.Owner, original.TargetGeneration + 1,
            new(original.TargetGeneration, Guid.NewGuid(), new string('A', 64), Guid.NewGuid(), new string('B', 64), WorkloadAppliedBaselineKind.Workload),
            [member], [], [binding], [], [publication]);
        WorkloadUpdateReview Review(WorkloadUpdateDocument update) =>
            KubernetesWorkloadPlanDescriber.Review(after, update, Assert.Single(update.Members));
        Assert.Equal(new WorkloadUpdateReview(DeploymentChange.TemplateRollout, DeliveryChange.Prepare), Review(prepare));
        var reuse = prepare with
        {
            Members = [member with { PrepareDocuments = [], RetainsDelivery = true }],
            RetainedPublications = [publication],
            ObsoletePublications = []
        };
        Assert.Equal(new WorkloadUpdateReview(DeploymentChange.PatchInPlace, DeliveryChange.Reuse), Review(reuse));
        Assert.Throws<InvalidDataException>(() => Review(prepare with { ObsoletePublications = [] }));
        Assert.Throws<InvalidDataException>(() => Review(reuse with { RetainedPublications = [publication with { Revision = Guid.NewGuid() }] }));
        Assert.Throws<InvalidDataException>(() => Review(reuse with { RetainedPublications = [publication with { BindingToken = Guid.NewGuid() }] }));
        Assert.Throws<InvalidDataException>(() => Review(reuse with { RetainedPublications = [publication with { Permission = Guid.Empty }] }));
        var held = new WorkloadMaintenanceBaseline(Guid.NewGuid(), Guid.NewGuid(), receipt.Uid, original.TargetGeneration, 0);
        var heldDelta = DeploymentImageUpdate.Payload(frozen with { Maintenance = held });
        var stopped = member with { Maintenance = held, StartReplicas = 2, Delta = heldDelta, PrepareDocuments = [], RetainsDeployment = true };
        Assert.Equal(new WorkloadUpdateReview(DeploymentChange.NoChange, DeliveryChange.Reuse, 2), Review(reuse with { Members = [stopped] }));
        foreach (var invalid in new[] { stopped with { StartReplicas = null }, stopped with { StartReplicas = 3 },
            stopped with { Maintenance = held with { Request = Guid.NewGuid() } } })
            Assert.Throws<InvalidDataException>(() => Review(reuse with { Members = [invalid] }));
        Assert.Throws<InvalidDataException>(() => DeploymentImageUpdate.SupersedingReplicas(heldDelta, held with { Request = Guid.NewGuid() }));
        var scale = new WorkloadMaintenanceBaseline(Guid.NewGuid(), null, receipt.Uid, original.TargetGeneration, 3);
        var scaled = current with { MaintenanceTarget = scale };
        var superseding = DeploymentImageUpdate.Capture(scaled, target, current.ApplicationVersion,
            DeploymentIntents.Encode(original), DeploymentIntents.Encode(receipt));
        Assert.Equal(scale, superseding.Maintenance);
        Assert.Equal(new CorrectiveReplicaDelta(1, 2), superseding.Replicas);
        var adjusted = DeploymentIntents.PrepareWithSelection(after, original.Owner, original.ManagedWorkload,
            original.TargetGeneration + 1, Guid.NewGuid(), receipt, runtime, null, maintenance: scale, supersedesScale: true);
        var adjustedKey = current.Key with { Generation = DeploymentGeneration.Create(adjusted.TargetGeneration) };
        var fact = new ConfirmedWorkloadFact(adjustedKey, current.ManagedIdentity, adjusted.Operation, DeploymentIntents.Encode(adjusted),
            DeploymentIntents.Encode(Receipt(adjusted)))
        { Maintenance = scale };
        bool Matches(ConfirmedWorkloadFact proof) => DeploymentImageUpdate.MatchesConfirmedFact(
            current with { Key = adjustedKey, Marker = adjusted.Operation, Inputs = target, ConfirmedFact = proof },
            proof.Intent, proof.Receipt, after);
        Assert.False(Matches(fact));
        Assert.True(Matches(fact with { WrittenScaleSuperseded = true }));
        var forged = adjusted with { Target = adjusted.Target with { Replicas = 3 } };
        Assert.False(Matches(fact with
        {
            WrittenScaleSuperseded = true,
            Intent = DeploymentIntents.Encode(forged),
            Receipt = DeploymentIntents.Encode(Receipt(forged))
        }));
        Assert.Throws<WorkloadUpdateRefusedException>(() => DeploymentImageUpdate.Capture(
            scaled with { MaintenanceTarget = scale with { Uid = "foreign" } }, target, current.ApplicationVersion,
            DeploymentIntents.Encode(original), DeploymentIntents.Encode(receipt)));
        var next = DeploymentIntents.Prepare(after, original.Owner, original.ManagedWorkload,
            original.TargetGeneration + 1, Guid.NewGuid(), receipt, runtime);
        Assert.Equal(receipt.Uid, next.ExpectedUid);
        Assert.Equal(original.Target.Runtime, next.Target.Runtime);
        var patch = DeploymentObjects.Patch(KernelTests.Object(original, receipt.Uid), next);
        Assert.Equal(new[] { "/metadata/uid", "/metadata/resourceVersion" }, patch.Take(2).Select(item => item!["path"]!.GetValue<string>()));
        var fields = patch.Where(item => item!["op"]!.GetValue<string>() != "test" &&
            !item["path"]!.GetValue<string>().StartsWith("/metadata/annotations/", StringComparison.Ordinal));
        var scalar = Assert.Single(fields)!;
        Assert.Equal("/spec/replicas", scalar["path"]!.GetValue<string>());
        Assert.Equal(2, scalar["value"]!.GetValue<int>());
    }

    [Fact]
    public void Corrective_capture_accepts_supported_replica_change_with_same_image_and_identity()
    {
        var current = InternalDeploymentPlacementTests.Contexts(false)[0];
        var subject = (ProviderInput.Workload)current.Subject;
        var target = Target(current, root => Properties(root)["overrides"] = new JsonObject
        {
            ["kind"] = "object",
            ["members"] = new JsonObject { ["replicas"] = new JsonObject { ["kind"] = "number", ["value"] = "2" } }
        });
        var before = InternalDeploymentAction.Resolve(current);
        var after = InternalDeploymentAction.Resolve(target, current.ApplicationVersion, subject);
        Assert.Equal(1, before.Settings.Replicas);
        Assert.Equal(2, after.Settings.Replicas);
        Assert.Equal(before.ImageReference, after.ImageReference);
        Assert.Equal(before.Input, after.Input);
        Assert.Equal(before.Objects.ToArray(), after.Objects.ToArray());

        IInternalWorkloadCorrectionPlanner planner = new InternalDeploymentAction(null!);
        var captured = planner.CaptureCorrection(current.Inputs, current.ApplicationVersion, target, current.ApplicationVersion, subject);
        Assert.Equal(before.ImageReference, captured.PreviousImage);
        Assert.Equal(after.ImageReference, captured.TargetImage);
        Assert.Equal(new CorrectiveReplicaDelta(1, 2), captured.Replicas);
        Assert.False(WorkloadUpdateInputs.Same(current.Inputs, target));

        var successor = Target(current, root => Properties(root)["overrides"] = new JsonObject
        {
            ["kind"] = "object",
            ["members"] = new JsonObject { ["replicas"] = new JsonObject { ["kind"] = "number", ["value"] = "3" } }
        });
        var next = planner.CaptureCorrection(target, current.ApplicationVersion, successor, current.ApplicationVersion, subject);
        Assert.Equal(new CorrectiveReplicaDelta(2, 3), next.Replicas);

        var intent = DeploymentIntents.Prepare(before, Guid.Parse(current.Key.DeploymentId.ToString()),
            current.ManagedIdentity, current.Key.Generation.Value, current.Marker);
        var intentJson = DeploymentIntents.Encode(intent);
        var receiptJson = DeploymentIntents.Encode(Receipt(intent));
        var adapter = new InternalDeploymentAction(null!);
        var physical = new CorrectivePhysicalWorkloadFact(current.Key, current.ManagedIdentity, current.Marker, intentJson, receiptJson);
        var undispatched = current with { Inputs = target };
        var direct = adapter.CapturePhysicalCorrection(undispatched, successor, current.ApplicationVersion, physical);
        var update = JsonSerializer.Deserialize(direct.Delta.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument)!;
        Assert.Equal(new CorrectiveReplicaDelta(1, 3), update.Replicas);
        Assert.Equal("original-uid", update.Uid);
        Assert.Equal("ReplicaChanged", update.Classification);
        Assert.Equal(intentJson, update.PreviousIntent);
        Assert.Equal(receiptJson, update.PreviousReceipt);
        Assert.Equal(new CorrectiveConfirmedObject("original-uid", before.ImageReference), direct.Confirmation);
        Assert.Throws<InvalidDataException>(() => adapter.CapturePhysicalCorrection(undispatched, successor, current.ApplicationVersion,
            physical with { ManagedIdentity = Guid.NewGuid() }));
        Assert.Throws<InvalidDataException>(() => adapter.CapturePhysicalCorrection(undispatched, successor, current.ApplicationVersion,
            physical with { Receipt = DeploymentIntents.Encode(Receipt(intent) with { Operation = Guid.NewGuid() }) }));
        var ordinary = adapter.CaptureUpdate(current, successor, current.ApplicationVersion, intentJson, receiptJson);
        Assert.Equal(update.Replicas, JsonSerializer.Deserialize(ordinary.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument)!.Replicas);
    }

    [Fact]
    public void Ordinary_template_update_preserves_unowned_environment_and_proves_key_removal()
    {
        static JsonObject Map(params (string Name, JsonNode Value)[] pairs) => new()
        {
            ["kind"] = "object",
            ["members"] = new JsonObject(pairs.Select(pair => KeyValuePair.Create<string, JsonNode?>(pair.Name, pair.Value)))
        };
        static JsonObject Number(string text) => new() { ["kind"] = "number", ["value"] = text };
        var current = InternalDeploymentPlacementTests.Contexts(false)[0];
        current = current with
        {
            Inputs = Target(current, root => Properties(root)["env"] = Map(
            ("MODE", Map(("value", Value("first")))), ("REMOVE", Map(("value", Value("previous"))))))
        };
        var target = Target(current, root =>
        {
            var properties = Properties(root);
            properties["image"]!["members"]!["reference"] = Value("registry.example/app:v2");
            properties["env"] = Map(("MODE", Map(("configMapKey", Map(("name", Value("settings")), ("key", Value("mode")))))),
                ("NEW", Map(("secretKey", Map(("name", Value("reference")), ("key", Value("value")))))));
            properties["ports"] = Map(("web", Map(("containerPort", Number("8080")))));
            properties["probes"] = Map(("readiness", Map(("tcpSocket", Map(("port", Value("web")))))));
            properties["overrides"] = Map(("replicas", Number("2")), ("resources", Map(
                ("requests", Map(("cpu", Value("250m")), ("memory", Value("32Mi")))))));
        }, revisionNumber: 3);
        var spelled = current with { Inputs = target };
        var equivalent = Target(spelled, root =>
        {
            var values = Properties(root)["overrides"]!["members"]!["resources"]!["members"]!["requests"]!["members"]!;
            values["cpu"] = Value("0.25");
            values["memory"] = Value("32768Ki");
        }, revisionNumber: 4);
        var adapter = new InternalDeploymentAction(null!);
        Assert.True(adapter.SameDeploymentSettings(spelled, equivalent, current.ApplicationVersion));
        Assert.False(adapter.SameDeploymentSettings(current, equivalent, current.ApplicationVersion));
        var original = DeploymentIntents.Prepare(InternalDeploymentAction.Resolve(current), Guid.Parse(current.Key.DeploymentId.ToString()),
            current.ManagedIdentity, current.Key.Generation.Value, current.Marker);
        var receipt = Receipt(original);
        var next = InternalDeploymentAction.Resolve(target, "v2", (ProviderInput.Workload)current.Subject);
        var delta = DeploymentImageUpdate.Capture(current, target, "v2", DeploymentIntents.Encode(original), DeploymentIntents.Encode(receipt));
        Assert.Equal("ImageChanged", delta.Classification);
        var update = DeploymentIntents.Prepare(next, original.Owner, original.ManagedWorkload,
            original.TargetGeneration + 1, Guid.NewGuid(), receipt);
        var live = KernelTests.Object(original, receipt.Uid);
        var env = live["spec"]!["template"]!["spec"]!["containers"]![0]!["env"]!.AsArray();
        env.Insert(0, new JsonObject { ["name"] = "INJECTED", ["value"] = "preserved" });
        var foreign = env[0]!.DeepClone();
        env[0]!["name"] = "NEW";
        Assert.Throws<Haby.Kubernetes.Contracts.WorkloadContractException>(() => DeploymentObjects.Patch(live, update));
        env[0] = foreign.DeepClone();
        var removed = env[2]!.DeepClone();
        var patch = DeploymentObjects.Patch(live, update);
        ResourceRequirementsTests.Apply(live, patch);
        Assert.True(JsonNode.DeepEquals(foreign, env[0]));
        Assert.Equal(receipt.Uid, DeploymentObjects.Receipt(live, update, ConfirmationSource.Observation).Uid);
        Assert.Equal(3, env.Count);
        Assert.Equal("settings", env[1]!["valueFrom"]!["configMapKeyRef"]!["name"]!.GetValue<string>());
        Assert.Equal("reference", env[2]!["valueFrom"]!["secretKeyRef"]!["name"]!.GetValue<string>());
        env.Add(removed);
        Assert.Throws<Haby.Kubernetes.Contracts.WorkloadContractException>(() => DeploymentObjects.Receipt(live, update, ConfirmationSource.Observation));
    }

    [Fact]
    public void Ordinary_policy_edits_share_one_conditional_patch_without_a_template_rollout()
    {
        var current = InternalDeploymentPlacementTests.Contexts(false)[0];
        var target = Target(current, root => Properties(root)["overrides"] = new JsonObject
        {
            ["kind"] = "object",
            ["members"] = new JsonObject
            {
                ["minReadySeconds"] = new JsonObject { ["kind"] = "number", ["value"] = "3" },
                ["rolloutSeconds"] = new JsonObject { ["kind"] = "number", ["value"] = "90" },
                ["strategy"] = new JsonObject { ["kind"] = "object", ["members"] = new JsonObject { ["type"] = Value("Recreate") } }
            }
        });
        var before = InternalDeploymentAction.Resolve(current);
        var after = InternalDeploymentAction.Resolve(target, current.ApplicationVersion, (ProviderInput.Workload)current.Subject);
        var intent = DeploymentIntents.Prepare(before, Guid.Parse(current.Key.DeploymentId.ToString()),
            current.ManagedIdentity, current.Key.Generation.Value, current.Marker);
        var receipt = Receipt(intent);
        var delta = DeploymentImageUpdate.Capture(current, target, current.ApplicationVersion,
            DeploymentIntents.Encode(intent), DeploymentIntents.Encode(receipt));
        Assert.Equal(new CorrectiveMinReadySecondsDelta(0, 3), delta.MinReadySeconds);
        Assert.Equal(new CorrectiveRolloutSecondsDelta(600, 90), delta.RolloutSeconds);
        var update = DeploymentIntents.Prepare(after, intent.Owner, intent.ManagedWorkload,
            intent.TargetGeneration + 1, Guid.NewGuid(), receipt);
        var patch = DeploymentObjects.Patch(KernelTests.Object(intent, receipt.Uid), update);
        var edits = patch.Where(item => item!["op"]!.GetValue<string>() != "test")
            .Select(item => item!["path"]!.GetValue<string>()).Where(path => path.StartsWith("/spec/", StringComparison.Ordinal));
        Assert.Equal(new[] { "/spec/minReadySeconds", "/spec/progressDeadlineSeconds", "/spec/strategy/type", "/spec/strategy/rollingUpdate" }, edits);
        Assert.Equal(receipt.Uid, update.ExpectedUid);
    }

    [Fact]
    public void Corrective_capture_accepts_min_ready_seconds_only()
    {
        var current = InternalDeploymentPlacementTests.Contexts(false)[0];
        DurablePlanningInputs Setting(string seconds, bool changeContainer = false) => Target(current, root =>
        {
            var properties = Properties(root);
            properties["overrides"] = new JsonObject
            {
                ["kind"] = "object",
                ["members"] = new JsonObject { ["minReadySeconds"] = new JsonObject { ["kind"] = "number", ["value"] = seconds } }
            };
            if (changeContainer) properties["containerName"] = Value("different");
        });
        var target = Setting("1");
        var subject = (ProviderInput.Workload)current.Subject;
        var before = InternalDeploymentAction.Resolve(current);
        var after = InternalDeploymentAction.Resolve(target, current.ApplicationVersion, subject);
        Assert.Equal(0, before.Settings.MinReadySeconds ?? 0);
        Assert.Equal(1, after.Settings.MinReadySeconds);
        IInternalWorkloadCorrectionPlanner planner = new InternalDeploymentAction(null!);
        var captured = planner.CaptureCorrection(current.Inputs, current.ApplicationVersion, target, current.ApplicationVersion, subject);
        Assert.Equal(captured.PreviousImage, captured.TargetImage);
        Assert.Null(captured.Replicas);
        Assert.Equal(new CorrectiveMinReadySecondsDelta(0, 1), captured.MinReadySeconds);
        var intent = DeploymentIntents.Prepare(before, Guid.Parse(current.Key.DeploymentId.ToString()),
            current.ManagedIdentity, current.Key.Generation.Value, current.Marker);
        var intentJson = DeploymentIntents.Encode(intent);
        var receiptJson = DeploymentIntents.Encode(Receipt(intent));
        var adapter = new InternalDeploymentAction(null!);
        var physical = new CorrectivePhysicalWorkloadFact(current.Key, current.ManagedIdentity, current.Marker, intentJson, receiptJson);
        var delta = adapter.CapturePhysicalCorrection(current, target, current.ApplicationVersion, physical);
        var update = JsonSerializer.Deserialize(delta.Delta.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument)!;
        Assert.Equal(captured.MinReadySeconds, update.MinReadySeconds);
        Assert.Equal("original-uid", update.Uid);
        var ordinary = adapter.CaptureUpdate(current, target, current.ApplicationVersion, intentJson, receiptJson);
        Assert.Equal(captured.MinReadySeconds, JsonSerializer.Deserialize(ordinary.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument)!.MinReadySeconds);
        Assert.Null(planner.CaptureCorrection(target, current.ApplicationVersion, target, current.ApplicationVersion, subject).MinReadySeconds);
        Assert.Throws<InvalidDataException>(() =>
            planner.CaptureCorrection(current.Inputs, current.ApplicationVersion, Setting("1", changeContainer: true), current.ApplicationVersion, subject));
        Assert.False(CorrectiveMinReadySecondsDelta.IsValid(-1, 0));
        Assert.False(CorrectiveMinReadySecondsDelta.IsValid(0, 3601));
        Assert.False(CorrectiveMinReadySecondsDelta.IsValid(1, 1));
        Assert.False(WorkloadUpdateInputs.Same(current.Inputs, target));
    }

    [Fact]
    public void Corrective_capture_accepts_rollout_seconds_only()
    {
        var current = InternalDeploymentPlacementTests.Contexts(false)[0];
        DurablePlanningInputs Setting(string seconds, string? minReady = null) => Target(current, root =>
        {
            var members = new JsonObject { ["rolloutSeconds"] = new JsonObject { ["kind"] = "number", ["value"] = seconds } };
            if (minReady is not null) members["minReadySeconds"] = new JsonObject { ["kind"] = "number", ["value"] = minReady };
            Properties(root)["overrides"] = new JsonObject { ["kind"] = "object", ["members"] = members };
        });
        var target = Setting("599");
        var subject = (ProviderInput.Workload)current.Subject;
        var before = InternalDeploymentAction.Resolve(current);
        var after = InternalDeploymentAction.Resolve(target, current.ApplicationVersion, subject);
        Assert.Equal(600, before.Settings.RolloutSeconds ?? 600);
        Assert.Equal(599, after.Settings.RolloutSeconds);
        IInternalWorkloadCorrectionPlanner planner = new InternalDeploymentAction(null!);
        var captured = planner.CaptureCorrection(current.Inputs, current.ApplicationVersion, target, current.ApplicationVersion, subject);
        Assert.Equal(captured.PreviousImage, captured.TargetImage);
        Assert.Null(captured.Replicas);
        Assert.Null(captured.MinReadySeconds);
        Assert.Equal(new CorrectiveRolloutSecondsDelta(600, 599), captured.RolloutSeconds);
        var intent = DeploymentIntents.Prepare(before, Guid.Parse(current.Key.DeploymentId.ToString()),
            current.ManagedIdentity, current.Key.Generation.Value, current.Marker);
        var intentJson = DeploymentIntents.Encode(intent);
        var receiptJson = DeploymentIntents.Encode(Receipt(intent));
        var adapter = new InternalDeploymentAction(null!);
        var physical = new CorrectivePhysicalWorkloadFact(current.Key, current.ManagedIdentity, current.Marker, intentJson, receiptJson);
        var delta = adapter.CapturePhysicalCorrection(current, target, current.ApplicationVersion, physical);
        var update = JsonSerializer.Deserialize(delta.Delta.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument)!;
        Assert.Equal(captured.RolloutSeconds, update.RolloutSeconds);
        Assert.Equal("original-uid", update.Uid);
        var ordinary = adapter.CaptureUpdate(current, target, current.ApplicationVersion, intentJson, receiptJson);
        Assert.Equal(captured.RolloutSeconds, JsonSerializer.Deserialize(ordinary.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument)!.RolloutSeconds);
        Assert.Null(planner.CaptureCorrection(target, current.ApplicationVersion, target, current.ApplicationVersion, subject).RolloutSeconds);
        Assert.Throws<Haby.Kubernetes.Contracts.WorkloadContractException>(() => planner.CaptureCorrection(current.Inputs, current.ApplicationVersion,
            Setting("10", minReady: "10"), current.ApplicationVersion, subject));
        Assert.Throws<Haby.Kubernetes.Contracts.WorkloadContractException>(() => planner.CaptureCorrection(current.Inputs, current.ApplicationVersion,
            Setting("86401"), current.ApplicationVersion, subject));
        Assert.False(WorkloadUpdateInputs.Same(current.Inputs, target));
    }

    [Fact]
    public void Corrective_capture_accepts_an_exact_selected_document_template_literal_change()
    {
        var current = InternalDeploymentPlacementTests.Contexts(false, configured: true)[0];
        var target = Target(current, root =>
        {
            var template = root["spec"]!["components"]!["api"]!["documents"]!["settings"]!["template"]!;
            template["members"]!["enabled"] = new JsonObject { ["kind"] = "boolean", ["value"] = true };
        });
        var subject = (ProviderInput.Workload)current.Subject;
        var before = InternalDeploymentAction.Resolve(current);
        var after = InternalDeploymentAction.Resolve(target, current.ApplicationVersion, subject);
        Assert.Equal(before.ImageReference, after.ImageReference);
        Assert.Equal(new[] { "settings" }, after.Declaration.Documents.Select(x => x.Value));
        Assert.False(WorkloadUpdateInputs.Same(current.Inputs, target));

        IInternalWorkloadCorrectionPlanner planner = new InternalDeploymentAction(null!);
        var captured = planner.CaptureCorrection(current.Inputs, current.ApplicationVersion, target, current.ApplicationVersion, subject);
        Assert.Equal(captured.PreviousImage, captured.TargetImage);
        Assert.Null(captured.Replicas);
        Assert.Null(captured.MinReadySeconds);
        Assert.Null(captured.RolloutSeconds);
        var document = Assert.IsType<CorrectiveDocumentDelta>(captured.Document);
        Assert.Equal(("api", "main", "settings"), (document.Component, document.Workload, document.Document));
        Assert.Equal(ResourcesReadyCheckpointCodec.Hash("enabled"), document.PropertyFingerprint);
        Assert.Equal(ResourcesReadyCheckpointCodec.Hash("{}"), document.PreviousFingerprint);
        Assert.Equal(ResourcesReadyCheckpointCodec.Hash("""{"enabled":true}"""), document.TargetFingerprint);

        var unrelatedProviderInput = Target(current, root =>
        {
            var template = root["spec"]!["components"]!["api"]!["documents"]!["settings"]!["template"]!;
            template["members"]!["enabled"] = new JsonObject { ["kind"] = "boolean", ["value"] = true };
            Properties(root)["image"]!["members"]!["reference"]!["value"] = "registry.example/app:foreign";
        });
        Assert.Throws<InvalidDataException>(() =>
            planner.CaptureCorrection(current.Inputs, current.ApplicationVersion, unrelatedProviderInput, current.ApplicationVersion, subject));

        var bootstrap = new RuntimeBootstrap(1, Guid.CreateVersion7().ToString("D"),
            ImmutableSortedDictionary<string, string>.Empty.Add("settings", Guid.CreateVersion7().ToString("D")),
            RuntimeBootstrap.TokenPath, before.Placement.Declaration.RuntimeConfiguration!);
        var runtime = new DeploymentRuntime(before.Objects.Single(x => x.Kind == "ServiceAccount").Name, "account-uid",
            $"urn:haby:{Guid.CreateVersion7():D}:{before.Provider.Instance}", RuntimeBootstrapCodec.Encode(bootstrap));
        var priorIntent = DeploymentIntents.Prepare(before, Guid.Parse(current.Key.DeploymentId.ToString()),
            current.ManagedIdentity, current.Key.Generation.Value, current.Marker, runtime: runtime);
        var intentJson = DeploymentIntents.Encode(priorIntent);
        var receiptJson = DeploymentIntents.Encode(Receipt(priorIntent));
        var adapter = new InternalDeploymentAction(null!);
        var physical = new CorrectivePhysicalWorkloadFact(current.Key, current.ManagedIdentity, current.Marker, intentJson, receiptJson);
        var frozen = adapter.CapturePhysicalCorrection(current, target, "new-revision-same-image", physical, document);
        Assert.Equal("original-uid", JsonSerializer.Deserialize(frozen.Delta.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument)!.Uid);
        Assert.Throws<WorkloadUpdateRefusedException>(() => adapter.CaptureUpdate(current, target, current.ApplicationVersion, intentJson, receiptJson));
        Assert.Throws<InvalidDataException>(() => adapter.CapturePhysicalCorrection(current, target,
            current.ApplicationVersion, physical, document with { PropertyFingerprint = ResourcesReadyCheckpointCodec.Hash("other") }));
        var drifted = current with
        {
            Inputs = Target(current, root =>
            {
                var template = root["spec"]!["components"]!["api"]!["documents"]!["settings"]!["template"]!;
                template["members"]!["other"] = new JsonObject { ["kind"] = "boolean", ["value"] = false };
            })
        };
        Assert.Throws<InvalidDataException>(() =>
            adapter.CaptureCorrection(drifted.Inputs, drifted.ApplicationVersion, target, current.ApplicationVersion, subject));
    }

    [Fact]
    public void Corrective_Profile_scalar_requires_the_exact_confirmed_assignment_and_origin()
    {
        var seed = InternalDeploymentPlacementTests.Contexts(false, configured: true)[0];
        var subject = (ProviderInput.Workload)seed.Subject;
        var source = seed.Inputs.Configuration!;
        DurablePlanningInputs Profile(int version, ConfigurationValue value, string path = "/profileValue")
        {
            var profile = new ProfileRevisionRef(ProfileId.Create("fixture-profile"), version);
            var revised = ConfigurationPlanningSnapshot.PrepareCore(source.Revision, source.Manifest,
                source.Scopes.Select(scope => scope.Target is ProfileAssignmentTarget.Component component && component.ComponentRef == subject.Component
                    ? new ConfigurationPlanningScope(scope.Target, AssignmentToken.New(), new(scope.Target, [new ProfileDecision.Use(profile)]))
                    : scope),
                [new(profile, [], [new(ManifestLocalId.Create("value"), ManifestLocalId.Create("settings"), path, value)], [])],
                frozenPins: source.RenderPins, frozenSecrets: source.FrozenSecrets).Snapshot;
            return seed.Inputs with { Configuration = Assert.IsType<ConfigurationPlanningSnapshot>(revised) };
        }

        var current = seed with { Inputs = Profile(1, new ConfigurationString("old")) };
        var target = Profile(2, new ConfigurationString("new"));
        var resolved = InternalDeploymentAction.Resolve(current);
        var adapter = new InternalDeploymentAction(null!);
        var captured = adapter.CaptureCorrection(current.Inputs, current.ApplicationVersion, target, current.ApplicationVersion, subject);
        var delta = Assert.IsType<CorrectiveDocumentDelta>(captured.Document);
        var profile = Assert.IsType<CorrectiveProfileDocumentDelta>(delta.Profile);
        Assert.Equal(("fixture-profile", 1, 2), (profile.ProfileId, profile.PreviousRevision, profile.TargetRevision));
        Assert.Equal(ResourcesReadyCheckpointCodec.Hash("""{"profileValue":"new"}"""), delta.TargetFingerprint);
        var bootstrap = new RuntimeBootstrap(1, Guid.CreateVersion7().ToString("D"),
            ImmutableSortedDictionary<string, string>.Empty.Add("settings", Guid.CreateVersion7().ToString("D")),
            RuntimeBootstrap.TokenPath, resolved.Placement.Declaration.RuntimeConfiguration!);
        var runtime = new DeploymentRuntime(resolved.Objects.Single(x => x.Kind == "ServiceAccount").Name, "account-uid",
            $"urn:haby:{Guid.CreateVersion7():D}:{resolved.Provider.Instance}", RuntimeBootstrapCodec.Encode(bootstrap));
        var prior = DeploymentIntents.Prepare(resolved, Guid.Parse(current.Key.DeploymentId.ToString()),
            current.ManagedIdentity, current.Key.Generation.Value, current.Marker, runtime: runtime);
        var intentJson = DeploymentIntents.Encode(prior);
        var receiptJson = DeploymentIntents.Encode(Receipt(prior));
        var physical = new CorrectivePhysicalWorkloadFact(current.Key, current.ManagedIdentity, current.Marker, intentJson, receiptJson);
        var proof = adapter.CapturePhysicalCorrection(current, target, current.ApplicationVersion, physical, delta);
        Assert.Equal("original-uid", JsonSerializer.Deserialize(proof.Delta.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument)!.Uid);
        var ordinary = adapter.CaptureUpdate(current, target, current.ApplicationVersion, intentJson, receiptJson);
        var ordinaryUpdate = JsonSerializer.Deserialize(ordinary.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument)!;
        Assert.Equal("original-uid", ordinaryUpdate.Uid);
        Assert.Equal(ordinaryUpdate.PreviousImage, ordinaryUpdate.TargetImage);
        Assert.Equal("UnchangedImage", ordinaryUpdate.Classification);
        Assert.NotEqual(delta, adapter.CaptureCorrection(Profile(1, new ConfigurationString("old")), current.ApplicationVersion,
            target, current.ApplicationVersion, subject).Document);
        Assert.NotEqual(delta, adapter.CaptureCorrection(Profile(3, new ConfigurationString("another-confirmed-value")), current.ApplicationVersion,
            target, current.ApplicationVersion, subject).Document);
        Assert.Throws<InvalidDataException>(() => adapter.CaptureCorrection(current.Inputs, current.ApplicationVersion,
            Profile(2, new ConfigurationString("old")), current.ApplicationVersion, subject));
        Assert.Throws<InvalidDataException>(() => adapter.CaptureCorrection(current.Inputs, current.ApplicationVersion,
            Profile(2, new ConfigurationString("new"), "/renamed"), current.ApplicationVersion, subject));
    }

    [Fact]
    public void Corrective_capture_accepts_adding_one_existing_document_to_a_nonempty_selection()
    {
        var seed = InternalDeploymentPlacementTests.Contexts(false, configured: true)[0];
        var current = seed with
        {
            Inputs = Target(seed, root =>
            {
                var documents = root["spec"]!["components"]!["api"]!["documents"]!;
                documents["other"] = documents["settings"]!.DeepClone();
                documents["other"]!["file"] = "other.json";
            })
        };
        var target = Target(current, root =>
            Properties(root)["configuration"]!["members"]!["documents"]!["items"]!.AsArray().Add(Value("other")),
            revisionNumber: 3);
        IInternalWorkloadCorrectionPlanner planner = new InternalDeploymentAction(null!);
        var capture = planner.CaptureCorrection(current.Inputs, current.ApplicationVersion, target,
            current.ApplicationVersion, (ProviderInput.Workload)current.Subject);
        Assert.Equal(capture.PreviousImage, capture.TargetImage);
        Assert.Null(capture.Document);
        var delta = Assert.IsType<CorrectiveSelectionDelta>(capture.Selection);
        Assert.Equal(("api", "main", "other"), (delta.Component, delta.Workload, delta.Added));
        Assert.Null(delta.Removed);
        Assert.Equal(new[] { "settings" }, delta.Before);
        Assert.Equal(new[] { "other", "settings" }, delta.After);
        Assert.False(WorkloadUpdateInputs.Same(current.Inputs, target));
    }

    [Fact]
    public void Corrective_capture_accepts_removing_one_selected_document_from_the_same_configured_workload()
    {
        var seed = InternalDeploymentPlacementTests.Contexts(false, configured: true)[0];
        static JsonArray Selected(JsonNode root) =>
            Properties(root)["configuration"]!["members"]!["documents"]!["items"]!.AsArray();

        var current = seed with
        {
            Inputs = Target(seed, root =>
            {
                var documents = root["spec"]!["components"]!["api"]!["documents"]!;
                documents["other"] = documents["settings"]!.DeepClone();
                documents["other"]!["file"] = "other.json";
                Selected(root).Add(Value("other"));
            })
        };
        var target = Target(current, root => Selected(root).RemoveAt(1), revisionNumber: 3);
        var subject = (ProviderInput.Workload)current.Subject;
        var before = InternalDeploymentAction.Resolve(current);
        var after = InternalDeploymentAction.Resolve(target, current.ApplicationVersion, subject);
        Assert.Equal(before.ImageReference, after.ImageReference);
        Assert.Equal(new[] { "other", "settings" }, before.Declaration.Documents.Select(x => x.Value).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "settings" }, after.Declaration.Documents.Select(x => x.Value));
        static JsonNode Documents(DurablePlanningInputs inputs) =>
            JsonNode.Parse(NormalizedSnapshotCodec.Encode(inputs.Providers.Declaration))!["spec"]!["components"]!["api"]!["documents"]!;
        Assert.True(JsonNode.DeepEquals(Documents(current.Inputs), Documents(target)));
        Assert.False(WorkloadUpdateInputs.Same(current.Inputs, target));

        IInternalWorkloadCorrectionPlanner planner = new InternalDeploymentAction(null!);
        var captured = planner.CaptureCorrection(current.Inputs, current.ApplicationVersion, target, current.ApplicationVersion, subject);
        Assert.Equal(captured.PreviousImage, captured.TargetImage);
        Assert.Null(captured.Document);
        var removal = Assert.IsType<CorrectiveSelectionDelta>(captured.Selection);
        Assert.Equal(("api", "main", "other"), (removal.Component, removal.Workload, removal.Removed));
        Assert.Equal(new[] { "other", "settings" }, removal.Before);
        Assert.Equal(new[] { "settings" }, removal.After);

        var empty = Target(current, root => Properties(root).Remove("configuration"), revisionNumber: 3);
        Assert.Throws<InvalidDataException>(() =>
            planner.CaptureCorrection(current.Inputs, current.ApplicationVersion, empty, current.ApplicationVersion, subject));
        var changed = Target(current, root =>
        {
            Selected(root).RemoveAt(1);
            root["spec"]!["components"]!["api"]!["documents"]!["other"]!["file"] = "changed.json";
        }, revisionNumber: 3);
        Assert.Throws<InvalidDataException>(() =>
            planner.CaptureCorrection(current.Inputs, current.ApplicationVersion, changed, current.ApplicationVersion, subject));

        var documents = removal.Before.ToImmutableSortedDictionary(id => id, _ => Guid.CreateVersion7().ToString("D"));
        var bootstrap = new RuntimeBootstrap(1, Guid.CreateVersion7().ToString("D"), documents,
            RuntimeBootstrap.TokenPath, before.Placement.Declaration.RuntimeConfiguration!);
        var runtime = new DeploymentRuntime(before.Objects.Single(x => x.Kind == "ServiceAccount").Name, "account-uid",
            $"urn:haby:{Guid.CreateVersion7():D}:{before.Provider.Instance}", RuntimeBootstrapCodec.Encode(bootstrap));
        var original = DeploymentIntents.Prepare(before, Guid.Parse(current.Key.DeploymentId.ToString()),
            current.ManagedIdentity, current.Key.Generation.Value, current.Marker, runtime: runtime);
        var adapter = new InternalDeploymentAction(null!);
        var intentJson = DeploymentIntents.Encode(original);
        var receiptJson = DeploymentIntents.Encode(Receipt(original));
        var physical = new CorrectivePhysicalWorkloadFact(current.Key, current.ManagedIdentity, current.Marker, intentJson, receiptJson);
        var frozen = adapter.CapturePhysicalCorrection(current, target, current.ApplicationVersion, physical, selection: removal);
        Assert.Equal("original-uid", JsonSerializer.Deserialize(frozen.Delta.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument)!.Uid);
        Assert.Throws<WorkloadUpdateRefusedException>(() =>
            adapter.CaptureUpdate(current, target, current.ApplicationVersion, intentJson, receiptJson));
        Assert.Throws<InvalidDataException>(() => adapter.CapturePhysicalCorrection(current, target,
            current.ApplicationVersion, physical, selection: removal with { Removed = "settings" }));
        Assert.Null(adapter.CaptureCorrection(target, current.ApplicationVersion, target, current.ApplicationVersion, subject).Selection);
    }

    private static JsonObject Value(string text) => new() { ["kind"] = "string", ["value"] = text };
    private static JsonObject Properties(JsonNode root) => root["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["members"]!.AsObject();
    private static DurablePlanningInputs Target(InternalActionContext context, Action<JsonNode> change, bool rebuildProviders = false,
        long revisionNumber = 2, IReadOnlyDictionary<ApplicationParameterKey, ConfigurationValue>? assignments = null)
    {
        var root = JsonNode.Parse(NormalizedSnapshotCodec.Encode(context.Inputs.Providers.Declaration))!;
        change(root);
        var manifest = NormalizedSnapshotCodec.Decode(root.ToJsonString(), context.Inputs.Providers.Declaration.InputApiVersion,
            context.Inputs.Providers.Declaration.NormalizedModelVersion, context.Inputs.Providers.Declaration.ApplicationId.Value, NormalizedSnapshotCodec.FormatVersion);
        var reference = ManifestRevisionRef.Create(context.Inputs.Revision.ApplicationRecordId, ManifestRevisionNumber.Create(revisionNumber));
        var scopes = ConfigurationPlanningSnapshot.Targets(manifest).Select(t => new ConfigurationPlanningScope(t, null, new(t, [])));
        var parameters = assignments is null ? null : ParameterPlanningSnapshot.Resolve(manifest, context.Inputs.EnvironmentKey, assignments).Snapshot;
        var configuration = ConfigurationPlanningSnapshot.PrepareCore(reference, manifest, scopes, [], parameters: parameters).Snapshot!;
        var entries = context.Inputs.Providers.Entries.Values.ToArray();
        if (rebuildProviders)
            entries = manifest.Spec.Components.SelectMany(c => c.Value.Workloads.Select(w =>
                entries[0] with { Input = new ProviderInput.Workload(c.Key, w.Key) })).ToArray();
        return context.Inputs with { Revision = reference, Configuration = configuration, Providers = new(manifest, context.Inputs.Environment, entries) };
    }
    private static InternalActionContext WithRegistry(InternalActionContext context)
    {
        var entries = context.Inputs.Providers.Entries.Values.Select(x =>
        {
            var pin = InternalPlacementInput.Decode(x.Placement!);
            var portable = JsonNode.Parse(pin.Declaration.Payload)!;
            portable["spec"]!["registry"] = "registry.example";
            var declaration = new Haby.Kubernetes.Contracts.KubernetesPlacementCodec().Decode(System.Text.Encoding.UTF8.GetBytes(portable.ToJsonString()));
            return x with { Placement = InternalPlacementInput.Encode(pin.Id, declaration) };
        }).ToArray();
        var inputs = context.Inputs with { Providers = new(context.Inputs.Providers.Declaration, context.Inputs.Environment, entries) };
        return context with { Inputs = inputs, Provider = entries.Single(x => x.Input == context.Subject) };
    }
    private static DeploymentReceipt Receipt(DeploymentIntent intent) => new(4, intent.Binding, intent.Namespace, intent.Name, intent.Owner,
        intent.ManagedWorkload, intent.TargetGeneration, intent.Operation, "original-uid", 1, intent.Target, ConfirmationSource.Response);
    [Fact]
    public void Frozen_update_preserves_original_receipt_and_classifies_equal_image_without_a_transition()
    {
        var context = InternalDeploymentPlacementTests.Contexts(false)[0];
        var prior = DeploymentIntents.Prepare(InternalDeploymentAction.Resolve(context),
            Guid.Parse(context.Key.DeploymentId.ToString()), context.ManagedIdentity, context.Key.Generation.Value, context.Marker);
        var receipt = new DeploymentReceipt(4, prior.Binding, prior.Namespace, prior.Name, prior.Owner,
            prior.ManagedWorkload, prior.TargetGeneration, prior.Operation, "original-uid", 1, prior.Target, ConfirmationSource.Response);
        var frozen = DeploymentImageUpdate.Capture(context, context.Inputs, "v2",
            DeploymentIntents.Encode(prior), DeploymentIntents.Encode(receipt));
        Assert.Equal("UnchangedImage", frozen.Classification);
        Assert.Equal("original-uid", frozen.Uid);
        Assert.Equal(DeploymentIntents.Encode(receipt), frozen.PreviousReceipt);
        Assert.Equal(receipt.TargetGeneration, DeploymentIntents.DecodeReceipt(frozen.PreviousReceipt).TargetGeneration);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("managed")]
    [InlineData("image")]
    [InlineData("generation")]
    public void Foreign_or_inconsistent_original_receipt_refuses(string fault)
    {
        var context = InternalDeploymentPlacementTests.Contexts(false)[0];
        var prior = DeploymentIntents.Prepare(InternalDeploymentAction.Resolve(context), Guid.Parse(context.Key.DeploymentId.ToString()),
            context.ManagedIdentity, context.Key.Generation.Value, context.Marker);
        var receipt = new DeploymentReceipt(4, prior.Binding, prior.Namespace, prior.Name,
            fault == "owner" ? Guid.NewGuid() : prior.Owner, fault == "managed" ? Guid.NewGuid() : prior.ManagedWorkload,
            fault == "generation" ? prior.TargetGeneration + 1 : prior.TargetGeneration, prior.Operation,
            "original-uid", 1, fault == "image" ? prior.Target with { Image = "registry.example/foreign:v1" } : prior.Target, ConfirmationSource.Response);
        Assert.Throws<InvalidDataException>(() => DeploymentImageUpdate.Capture(context, context.Inputs, "v2", DeploymentIntents.Encode(prior), DeploymentIntents.Encode(receipt)));
    }
}
