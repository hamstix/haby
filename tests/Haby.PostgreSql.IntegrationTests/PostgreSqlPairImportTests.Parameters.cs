using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ParameterOrigin = Haby.Operator.Contracts.ApplicationParameterOrigin;
using ApplicationParameterStatus = Haby.Operator.Contracts.ApplicationParameterStatus;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    [Fact]
    public async Task Public_parameter_plans_freeze_inputs_for_pending_import_and_retained_resources()
    {
        var pair = await ExistingPair();
        await using var passwordGuard = await PasswordGuard(pair);
        var unchanged = await Snapshot(pair);
        var (catalog, _, seed) = await PrepareCatalog(PostgreSqlTransportMode.Disable, null, null);
        var args = new[] { "--Haby:PostgreSql:ConnectionString=" + catalog, "--Haby:Tls:Enabled=false", "--Haby:Port=0" };
        await using var host = OperatorHostApplication.Build(args);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        var saved = await host.Services.GetRequiredService<IManifestRevisionQuery>().FindAsync(seed, default);
        var envelope = Declaration(saved!.Declaration.ApplicationId.Value);
        envelope["applicationVersion"] = "v2";
        var spec = envelope["manifest"]!["spec"]!;
        spec["parameters"] = JsonNode.Parse("""{"name":{"type":"string","default":"configured"}}"""u8);
        spec["components"]!["worker"]!["documents"]!["settings"]!["parameterProjections"] =
            JsonNode.Parse("""[{"parameterRef":"name","path":"/Name"}]"""u8);
        spec["parameters"]!["batch"] = JsonNode.Parse(
            """{"type":"object","default":{"size":4,"keep":true,"flags":[true,null]}}"""u8);
        var components = spec["components"]!;
        components["api"] = JsonNode.Parse("""
            {"parameterDefaults":{"name":"api-default"},"documents":{"settings":{
                "format":"json","fileName":"api.json","template":{},"parameterProjections":[
                    {"parameterRef":"name","path":"/Name"},{"parameterRef":"batch","path":"/Batch"}]}}}
            """u8);
        components["scheduler"] = JsonNode.Parse("""
            {"documents":{"settings":{"format":"json","fileName":"scheduler.json","template":{},"parameterProjections":[
                {"parameterRef":"name","path":"/Name"},{"parameterRef":"batch","path":"/Batch"}]}}}
            """u8);
        var receipt = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, receipt.OutcomeCase);

        async Task<DurablePlanSummary> Plan(CreatePlanRequest request)
        {
            PlanningReply reply;
            try { reply = await client.CreatePlanAsync(request); }
            finally { request.Acquisitions?.ProtectedInputs.Clear(); }
            Assert.Equal(PlanningStatus.Planned, reply.Status);
            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = reply.Plan.PlanId })).Status);
            return reply.Plan;
        }

        var pending = await Plan(DirectImportPlan(receipt.Created.Revision.Reference, pair));
        var factory = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using (var verify = await factory.CreateDbContextAsync())
        {
            var stored = await verify.DurablePlans.AsNoTracking().SingleAsync(row => row.Id == Guid.Parse(pending.PlanId));
            Assert.Equal(new ConfigurationString("configured"), Assert.Single(stored.Inputs().Configuration!.Parameters!.Values, x => x.Component.Value == "worker").Value);
            Assert.Equal(2, stored.Inputs().Acquisitions.Resources.Count(x => x.Mode == ResourceAcquisitionMode.ImportUseAndRetain));
            Assert.DoesNotContain(pair.Password, stored.ConfigurationJson, StringComparison.Ordinal);
            Assert.Empty(await verify.ProtectedCredentialOwners.AsNoTracking().ToArrayAsync());
        }

        var first = await Plan(DirectImportPlan(new()
        {
            ApplicationRecordId = seed.ApplicationRecordId.ToString(),
            RevisionNumber = seed.RevisionNumber.Value
        }, pair));
        var baseline = await client.CommitPlanAsync(new() { PlanId = first.PlanId });
        Assert.Equal(CommitStatus.Committed, baseline.Status);
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new()
        { DeploymentId = baseline.Commit.DeploymentId, Generation = baseline.Commit.Generation })).Status);
        Assert.Equal(PlanningStatus.PlanStale, (await client.CheckPlanAsync(new() { PlanId = pending.PlanId })).Status);

        CreatePlanRequest Reuse(long generation, RevisionReference? reference = null) => new()
        {
            EnvironmentId = "pilot",
            Reference = reference ?? receipt.Created.Revision.Reference,
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = generation
        };
        var reuse = await Plan(Reuse(baseline.Commit.Generation));
        var next = await client.CommitPlanAsync(new() { PlanId = reuse.PlanId });
        Assert.Equal(CommitStatus.Committed, next.Status);
        Assert.Equal(baseline.Commit.DeploymentId, next.Commit.DeploymentId);
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new()
        { DeploymentId = next.Commit.DeploymentId, Generation = next.Commit.Generation })).Status);
        await using (var verify = await factory.CreateDbContextAsync())
        {
            var stored = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == next.Commit.Generation);
            var frozen = stored.Inputs();
            Assert.Equal(new ConfigurationString("configured"), Assert.Single(frozen.Configuration!.Parameters!.Values, x => x.Component.Value == "worker").Value);
            var graph = DurableOperationGraphCodec.Decode(stored.GraphJson);
            Assert.Empty(graph.Nodes);
            Assert.Equal(2, graph.ReusedResources.Count);
            Assert.All(graph.ReusedResources, item => Assert.Equal(baseline.Commit.Generation, item.SourceGeneration));
            Assert.Single(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
            Assert.Equal(2, await verify.DurableOperationAttempts.AsNoTracking().CountAsync());
            Assert.Equal(next.Commit.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        }
        ConfigurationDocumentRequest Select(long generation, string component = "worker") => new()
        {
            Environment = "pilot",
            ApplicationId = saved.Declaration.ApplicationId.Value,
            ComponentId = component,
            DocumentId = "settings",
            Generation = generation
        };

        var old = await client.MaterializeConfigurationAsync(Select(next.Commit.Generation));
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, old.Status);
        var noop = await Plan(Reuse(next.Commit.Generation));
        var stillNext = await client.CommitPlanAsync(new() { PlanId = noop.PlanId });
        Assert.Equal(CommitStatus.Committed, stillNext.Status);
        Assert.Equal(next.Commit.Generation, stillNext.Commit.Generation);

        var changes = new ApplicationParameterWriteContext
        {
            Scope = new() { Environment = "pilot", ApplicationId = saved.Declaration.ApplicationId.Value, ApplicationVersion = "v2" },
            ExpectedAbsence = true
        };
        async Task Inspect(ManifestOperator.ManifestOperatorClient reader, string component, string expected, ParameterOrigin origin)
        {
            var value = await reader.GetApplicationParameterAsync(new()
            {
                Selection = new() { Scope = changes.Scope, Component = component },
                Parameter = "name"
            });
            Assert.Equal(ApplicationParameterStatus.Found, value.Status);
            var inspection = Assert.Single(value.Parameters);
            Assert.True(inspection.HasEffectiveLayer);
            var layer = inspection.Layers[inspection.EffectiveLayer];
            Assert.Equal(origin, layer.Origin);
            using var json = JsonDocument.Parse(layer.ValueJson.Memory);
            Assert.Equal(expected, json.RootElement.GetString());
        }

        await Inspect(client, "api", "api-default", ParameterOrigin.ComponentDefault);
        var beforeOverrides = await Plan(Reuse(next.Commit.Generation));
        var assigned = await client.ApplyApplicationParametersAsync(new()
        {
            Context = changes,
            AssignmentsJson = ByteString.CopyFromUtf8("""
                {"parameters":{"name":"assigned"},"components":{
                    "api":{"parameters":{"name":"api-override","batch":{"size":9,"flags":[false,null]}}},
                    "worker":{"parameters":{"name":"worker-override"}}}}
                """)
        });
        Assert.Equal(ApplicationParameterStatus.Created, assigned.Status);
        Assert.Equal(PlanningStatus.PlanStale, (await client.CheckPlanAsync(new() { PlanId = beforeOverrides.PlanId })).Status);
        Assert.Equal(CommitStatus.PlanStale, (await client.CommitPlanAsync(new() { PlanId = beforeOverrides.PlanId })).Status);
        await Inspect(client, "api", "api-override", ParameterOrigin.ComponentAssignment);
        await Inspect(client, "worker", "worker-override", ParameterOrigin.ComponentAssignment);
        await Inspect(client, "scheduler", "assigned", ParameterOrigin.ApplicationAssignment);
        changes.ExpectedConcurrencyToken = assigned.Assignment.ConcurrencyToken;
        var reset = await client.ResetApplicationParameterAsync(new() { Context = changes, Component = "worker", Parameter = "name" });
        Assert.Equal(ApplicationParameterStatus.Updated, reset.Status);
        await Inspect(client, "worker", "assigned", ParameterOrigin.ApplicationAssignment);
        var successor = await Plan(Reuse(next.Commit.Generation));
        var accepted = await client.CommitPlanAsync(new() { PlanId = successor.PlanId });
        Assert.Equal(CommitStatus.Committed, accepted.Status);
        Assert.Equal(next.Commit.DeploymentId, accepted.Commit.DeploymentId);
        Assert.Equal(next.Commit.Generation + 1, accepted.Commit.Generation);

        changes.ExpectedConcurrencyToken = reset.Assignment.ConcurrencyToken;
        var pendingValue = await client.SetApplicationParameterAsync(new()
        {
            Context = changes,
            Parameter = "name",
            ValueJson = ByteString.CopyFromUtf8("\"pending-next\"")
        });
        Assert.Equal(ApplicationParameterStatus.Updated, pendingValue.Status);
        await host.StopAsync();

        await using var restarted = OperatorHostApplication.Build(args);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var restartedChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
        var restartedClient = OperatorTestCredentials.Client(restartedChannel);
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await restartedClient.ExecuteGenerationAsync(new()
        { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation })).Status);
        var latest = await restartedClient.MaterializeConfigurationAsync(Select(accepted.Commit.Generation));
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, latest.Status);
        Assert.NotEqual(old.Artifact.RevisionId, latest.Artifact.RevisionId);
        var oldPreview = await restartedClient.PreviewConfigurationAsync(Select(next.Commit.Generation));
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Found, oldPreview.Status);
        using (var json = JsonDocument.Parse(oldPreview.PreviewJson.Memory))
            Assert.Equal("configured", json.RootElement.GetProperty("document"u8).GetProperty("Name"u8).GetString());

        var access = await restartedClient.CreateConfigurationAccessAsync(new() { Selector = Select(accepted.Commit.Generation) });
        Assert.Equal(ConfigurationAccessStatus.Created, access.Status);
        var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(restartedChannel);
        var request = new DeliverConfigurationRequest { RevisionId = latest.Artifact.RevisionId };
        Assert.Equal(StatusCode.PermissionDenied, (await Assert.ThrowsAsync<RpcException>(async () =>
            await delivery.DeliverAsync(request, OperatorTestCredentials.Headers(restarted.Urls.Single())))).StatusCode);
        var headers = new Metadata { { "authorization", "Bearer " + access.Credential } };
        var delivered = await delivery.DeliverAsync(request, headers);
        using (var json = JsonDocument.Parse(delivered.Json.Memory))
            Assert.Equal("assigned", json.RootElement.GetProperty("Name"u8).GetString());
        await restartedClient.RevokeConfigurationAccessAsync(new() { GrantId = access.Grant.GrantId });
        Assert.Equal(StatusCode.PermissionDenied, (await Assert.ThrowsAsync<RpcException>(async () =>
            await delivery.DeliverAsync(request, headers))).StatusCode);

        async Task<RevisionReference> ImportRevision(string version, string batchDefinition)
        {
            var nextEnvelope = envelope.DeepClone();
            nextEnvelope["applicationVersion"] = version;
            var parameters = nextEnvelope["manifest"]!["spec"]!["parameters"]!;
            parameters["name"]!["default"] = "new-manifest-default";
            parameters["batch"] = JsonNode.Parse(batchDefinition);
            var imported = await restartedClient.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(nextEnvelope.ToJsonString()) });
            Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
            return imported.Created.Revision.Reference;
        }

        foreach (var (version, declaration, expected) in new[]
        {
            ("v3-missing", """{"type":"object"}""", "parameter.value.required"),
            ("v3-incompatible", """{"type":"string","default":"other-type"}""", "parameter.assignment.incompatible")
        })
        {
            var candidate = await ImportRevision(version, declaration);
            var refused = await restartedClient.CreatePlanAsync(Reuse(accepted.Commit.Generation, candidate));
            Assert.Equal(PlanningStatus.ConfigurationRefused, refused.Status);
            Assert.Null(refused.Plan);
            Assert.Contains(expected, refused.ConfigurationErrorCodes);
        }

        var revised = await ImportRevision("v3", """{"type":"object","default":{"size":12,"keep":true,"flags":[true,null]}}""");
        changes.Scope.ApplicationVersion = "v3";
        await Inspect(restartedClient, "api", "api-override", ParameterOrigin.ComponentAssignment);
        await Inspect(restartedClient, "scheduler", "pending-next", ParameterOrigin.ApplicationAssignment);
        var revisedPlan = await restartedClient.CreatePlanAsync(Reuse(accepted.Commit.Generation, revised));
        Assert.Equal(PlanningStatus.Planned, revisedPlan.Status);
        var revisedPlanId = new PlanRequest { PlanId = revisedPlan.Plan.PlanId };
        Assert.Equal(PlanningStatus.Current, (await restartedClient.CheckPlanAsync(revisedPlanId)).Status);
        var revisedCommit = await restartedClient.CommitPlanAsync(revisedPlanId);
        Assert.Equal(CommitStatus.Committed, revisedCommit.Status);
        Assert.Equal(accepted.Commit.DeploymentId, revisedCommit.Commit.DeploymentId);
        Assert.Equal(accepted.Commit.Generation + 1, revisedCommit.Commit.Generation);
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await restartedClient.ExecuteGenerationAsync(new()
        {
            DeploymentId = revisedCommit.Commit.DeploymentId,
            Generation = revisedCommit.Commit.Generation
        })).Status);

        foreach (var (component, name, size, replaced) in new[]
        {
            ("api", "api-override", 9, true),
            ("scheduler", "pending-next", 12, false)
        })
        {
            var selection = Select(revisedCommit.Commit.Generation, component);
            var materialized = await restartedClient.MaterializeConfigurationAsync(selection);
            Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, materialized.Status);
            var grant = await restartedClient.CreateConfigurationAccessAsync(new() { Selector = selection });
            Assert.Equal(ConfigurationAccessStatus.Created, grant.Status);
            var document = await delivery.DeliverAsync(new() { RevisionId = materialized.Artifact.RevisionId },
                new Metadata { { "authorization", "Bearer " + grant.Credential } });
            using var json = JsonDocument.Parse(document.Json.Memory);
            Assert.Equal(name, json.RootElement.GetProperty("Name"u8).GetString());
            var batch = json.RootElement.GetProperty("Batch"u8);
            Assert.Equal(size, batch.GetProperty("size"u8).GetInt32());
            Assert.Equal(!replaced, batch.TryGetProperty("keep"u8, out _));
            var flags = batch.GetProperty("flags"u8);
            Assert.Equal(2, flags.GetArrayLength());
            Assert.Equal(!replaced, flags[0].GetBoolean());
            Assert.Equal(JsonValueKind.Null, flags[1].ValueKind);
        }

        await using (var verify = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            var stored = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == accepted.Commit.Generation);
            Assert.Equal(new ConfigurationString("assigned"), Assert.Single(stored.Inputs().Configuration!.Parameters!.Values, x => x.Component.Value == "worker").Value);
            Assert.Empty(DurableOperationGraphCodec.Decode(stored.GraphJson).Nodes);
            Assert.Single(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
            Assert.Equal(2, await verify.DurableOperationAttempts.AsNoTracking().CountAsync());
            var revisedStored = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == revisedCommit.Commit.Generation);
            var graph = DurableOperationGraphCodec.Decode(revisedStored.GraphJson);
            Assert.Empty(graph.Nodes);
            Assert.Equal(2, graph.ReusedResources.Count);
            Assert.All(graph.ReusedResources, item => Assert.Equal(baseline.Commit.Generation, item.SourceGeneration));
            Assert.Equal(revisedCommit.Commit.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        }
        Assert.True(unchanged == await Snapshot(pair), "Parameter planning changed the imported external Resource.");
        Assert.True(await PasswordUnchanged(passwordGuard, pair), "Parameter planning changed the existing password verifier.");
    }
}
