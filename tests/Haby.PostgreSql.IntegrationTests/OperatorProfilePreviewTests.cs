using System.Data.Common;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ApplicationConfigurationTests
{
    [Fact]
    public async Task Public_Profile_preview_explains_Applied_current_and_proposed_for_each_Component()
    {
        var normal = JsonNode.Parse(RenderingProfile)!;
        normal["metadata"]!["variant"] = "normal";
        normal["spec"]!["documents"]!["settings"]!["template"]!["sentinel"] = "private-profile-template";
        var scenario = await Prepare(full: true, render: true, renderingProfile: normal.ToJsonString(), configureManifest: envelope =>
        {
            var components = envelope["manifest"]!["spec"]!["components"]!;
            components["batch"] = components["worker"]!.DeepClone();
            components["worker"] = new JsonObject();
        });
        var trap = new InspectionReadTrap();
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], services =>
                services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(trap)));
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        var app = DocumentRequest(scenario).ApplicationId;
        var request = new InspectProfilesRequest { Environment = "pilot", ApplicationId = app };
        var firstPending = await client.InspectProfilesAsync(request);
        Assert.Equal(InspectProfilesStatus.NoBaseline, firstPending.Status);
        Assert.False(firstPending.HasAppliedGeneration);
        Assert.False(firstPending.HasAppliedRevision);
        Assert.True(firstPending.Pending);
        Assert.Equal((1L, 1L), (firstPending.DesiredGeneration, firstPending.DesiredRevision));
        Assert.All(firstPending.Components, component =>
        {
            Assert.Null(component.Applied);
            Assert.Equal(("normal", "environment", 1), Winner(component.Desired));
            Assert.Equal(("normal", "environment", 1), Winner(component.Current));
        });
        await AccessReady(scenario);
        await AccessExecute(scenario);
        await AssertComplete(scenario);
        await SelectConfigurationRevision(client, scenario, 2, profile => profile["metadata"]!["variant"] = "debug");
        var broken = normal.DeepClone();
        broken["metadata"]!["revision"] = 3;
        broken["metadata"]!["variant"] = "broken";
        broken["spec"]!["staticContributions"]!["overlap"] = JsonNode.Parse(
            """{"documentRef":"settings","path":"/Logging","value":{"Extra":true}}"""u8);
        broken["spec"]!["staticContributions"]!["missing"] = JsonNode.Parse(
            """{"documentRef":"ghost","path":"/Logging","value":{"Extra":true}}"""u8);
        Assert.Equal(ProfileStatus.Created, (await client.ImportProfileAsync(new()
            { Payload = ByteString.CopyFromUtf8(broken.ToJsonString()) })).Status);
        var overrideReply = await client.ApplyProfileAssignmentAsync(new()
        {
            Environment = "pilot",
            ApplicationVersion = "v1",
            ExpectedAbsence = true,
            Payload = ByteString.CopyFromUtf8($$$"""
                {"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfileAssignment","spec":{
                "target":{"kind":"component","applicationId":"{{{app}}}","componentRef":"worker"},
                "decisions":[{"kind":"use","profileRef":{"profileId":"connection-layout","variant":"normal"}}]}}
                """)
        });
        Assert.Equal(ProfileAssignmentStatus.Created, overrideReply.Status);

        var anonymous = new ManifestOperator.ManifestOperatorClient(channel);
        var denied = await Assert.ThrowsAsync<RpcException>(async () => await anonymous.InspectProfilesAsync(request));
        Assert.Equal(StatusCode.Unauthenticated, denied.StatusCode);
        trap.Active = true;
        var effective = await client.InspectProfilesAsync(request);
        Assert.Equal(1, trap.ScopeReads);
        Assert.Equal(1, trap.ExactProfileReads);
        Assert.Equal(InspectProfilesStatus.Found, effective.Status);
        Assert.Equal((1L, 1L, false), (effective.AppliedGeneration, effective.DesiredGeneration, effective.Pending));
        Assert.Equal(new[] { "api", "batch", "worker" }, effective.Components.Select(x => x.Component));
        foreach (var component in effective.Components)
        {
            Assert.Equal(("normal", "environment", 1), Winner(component.Applied));
            Assert.Equal(component.Component == "worker" ? ("normal", "component", 1) : ("debug", "environment", 2),
                Winner(component.Current));
            Assert.Null(component.Proposed);
        }
        Assert.Contains(effective.Components.Single(x => x.Component == "worker").Current.Selections,
            selection => !selection.Winning && selection.Variant == "debug" && selection.Scope == "environment");
        Assert.DoesNotContain("private-profile-template", effective.ToString());

        request.Edit = new() { ProfileId = "connection-layout", Variant = "normal" };
        var preview = await client.InspectProfilesAsync(request);
        Assert.Equal(2, trap.ScopeReads);
        Assert.Equal(2, trap.ExactProfileReads);
        Assert.Equal(1, trap.VariantReads);
        Assert.Equal(InspectProfilesStatus.Found, preview.Status);
        foreach (var component in preview.Components.Where(component => component.Component != "worker"))
        {
            Assert.Equal(("normal", "application", 1), Winner(component.Proposed));
            Assert.Equal("settings", Assert.Single(component.ProposedDocuments));
            Assert.Equal("refresh", component.ProposedAction);
            Assert.Contains("resource-output", component.Proposed.UnresolvedChecks);
        }
        var worker = preview.Components.Single(x => x.Component == "worker");
        Assert.Equal(("normal", "component", 1), Winner(worker.Proposed));
        Assert.Empty(worker.ProposedDocuments);
        Assert.Equal("current", worker.ProposedAction);
        Assert.DoesNotContain("private-profile-template", preview.ToString());

        request.Edit = new() { ProfileId = "connection-layout", Disable = true };
        var disabled = await client.InspectProfilesAsync(request);
        var brokenSlot = disabled.Components.Single(x => x.Component == "api");
        Assert.Contains(brokenSlot.Proposed.Diagnostics, diagnostic => diagnostic.Code == "profile.slot.not-found");
        Assert.Equal("blocked", brokenSlot.ProposedAction);
        Assert.True(Assert.Single(brokenSlot.Proposed.Selections, x => x.Winning).Disabled);
        request.Edit = new() { ProfileId = "connection-layout", ComponentRef = "worker", Inherit = true };
        var inherited = await client.InspectProfilesAsync(request);
        Assert.Equal(("debug", "environment", 2), Winner(inherited.Components.Single(x => x.Component == "worker").Proposed));
        request.Edit = new() { ProfileId = "connection-layout", Variant = "missing" };
        Assert.Equal(InspectProfilesStatus.VariantNotFound, (await client.InspectProfilesAsync(request)).Status);
        request.Edit.Variant = "broken";
        var invalid = await client.InspectProfilesAsync(request);
        var invalidApi = invalid.Components.Single(x => x.Component == "api");
        Assert.Equal("blocked", invalidApi.ProposedAction);
        Assert.Contains(invalidApi.Proposed.Diagnostics, diagnostic => diagnostic.Code == "profile.document.not-found" && diagnostic.Document == "ghost");
        Assert.Contains(invalidApi.Proposed.Diagnostics, diagnostic => diagnostic.Code == "render.projection.path-conflict" && diagnostic.Document == "settings");
        Assert.Single(invalid.Components, x => x.Component == "worker" && x.ProposedAction == "current");
        trap.Active = false;
        var unchangedOverride = await client.GetProfileAssignmentAsync(new()
        {
            Environment = "pilot", Target = new() { Kind = "component", ApplicationId = app, ComponentRef = "worker" }
        });
        Assert.Equal(overrideReply.Assignment.ConcurrencyToken, unchangedOverride.Assignment.ConcurrencyToken);
        await AssertComplete(scenario);
        var missing = await client.InspectProfilesAsync(new() { Environment = "pilot", ApplicationId = "uninstalled" });
        Assert.Equal(InspectProfilesStatus.NoBaseline, missing.Status);
        Assert.False(missing.HasAppliedGeneration);
        Assert.False(missing.Pending);
        var target = UpdateEnvelope(scenario, 2);
        target["manifest"]!["spec"]!["components"]!["pending-only"] = new JsonObject();
        target["manifest"]!["spec"]!["components"]!["worker"] = new JsonObject();
        var revision = await ImportUpdate(client, target);
        var plan = await UpdatePlan(client, revision, 1);
        Assert.Equal(2, (await client.CommitPlanAsync(new() { PlanId = plan.PlanId })).Commit.Generation);
        var scope = new ProfileAssignmentTarget { Kind = "environment" };
        var current = await client.GetProfileAssignmentAsync(new() { Environment = "pilot", Target = scope });
        var following = await client.ApplyProfileAssignmentAsync(new()
        {
            Environment = "pilot",
            ExpectedConcurrencyToken = current.Assignment.ConcurrencyToken,
            Payload = ByteString.CopyFromUtf8("""
                {"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfileAssignment","spec":{
                "target":{"kind":"environment"},"decisions":[{"kind":"use","profileRef":{"profileId":"connection-layout","variant":"normal"}}]}}
                """)
        });
        Assert.Equal(ProfileAssignmentStatus.Updated, following.Status);
        request.Edit = null;
        trap.Active = true;
        var generationReads = trap.GenerationReads;
        var pending = await client.InspectProfilesAsync(request);
        trap.Active = false;
        Assert.Equal(generationReads + 1, trap.GenerationReads);
        Assert.Equal((1L, 2L, true), (pending.AppliedGeneration, pending.DesiredGeneration, pending.Pending));
        var pendingApi = pending.Components.Single(x => x.Component == "api");
        Assert.Equal(("normal", "environment", 1), Winner(pendingApi.Applied));
        Assert.Equal(("debug", "environment", 2), Winner(pendingApi.Desired));
        Assert.Equal(("normal", "environment", 1), Winner(pendingApi.Current));
        Assert.Equal((1L, 2L), (pending.AppliedRevision, pending.DesiredRevision));
        var added = pending.Components.Single(x => x.Component == "pending-only");
        Assert.Equal(("debug", "environment", 2), Winner(added.Desired));
        Assert.Null(added.Applied);
        Assert.Null(added.Current);
        Assert.Null(added.Proposed);
        Assert.Null(pending.Components.Single(x => x.Component == "batch").Desired);
        await host.StopAsync();

        static (string Variant, string Scope, int Revision) Winner(ProfileInspectionState state)
        {
            var winner = Assert.Single(state.Selections, x => x.Winning);
            return (winner.Variant, winner.Scope, winner.Revision);
        }
    }

    [Fact]
    public async Task Public_reconfigure_impact_reports_pending_and_effective_profile_changes_without_writes()
    {
        var normal = JsonNode.Parse(RenderingProfile)!;
        normal["metadata"]!["variant"] = "normal";
        var scenario = await Prepare(full: true, render: true, renderingProfile: normal.ToJsonString(), configureManifest: envelope =>
        {
            var components = envelope["manifest"]!["spec"]!["components"]!;
            components["batch"] = components["worker"]!.DeepClone();
            components["worker"] = new JsonObject();
        });
        var trap = new InspectionReadTrap { Impact = true };
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], services =>
                services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(trap)));
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        var app = DocumentRequest(scenario).ApplicationId;
        var query = new PreviewReconfigureRequest { Environment = "pilot", All = true };
        var anonymous = new ManifestOperator.ManifestOperatorClient(channel);
        var denied = await Assert.ThrowsAsync<RpcException>(async () => await anonymous.PreviewReconfigureAsync(query));
        Assert.Equal(StatusCode.Unauthenticated, denied.StatusCode);
        var pending = Assert.Single((await client.PreviewReconfigureAsync(query)).Applications);
        Assert.Equal(app, pending.ApplicationId);
        Assert.Equal(ReconfigureImpactAction.Pending, pending.Action);
        Assert.False(pending.HasAppliedGeneration);
        Assert.Equal(1, pending.DesiredGeneration);
        await AccessReady(scenario);
        await AccessExecute(scenario);
        await AssertComplete(scenario);
        await SelectConfigurationRevision(client, scenario, 2, profile => profile["metadata"]!["variant"] = "debug");
        var overrideReply = await client.ApplyProfileAssignmentAsync(new()
        {
            Environment = "pilot",
            ApplicationVersion = "v1",
            ExpectedAbsence = true,
            Payload = ByteString.CopyFromUtf8($$$"""
                {"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfileAssignment","spec":{
                "target":{"kind":"component","applicationId":"{{{app}}}","componentRef":"worker"},
                "decisions":[{"kind":"use","profileRef":{"profileId":"connection-layout","variant":"normal"}}]}}
                """)
        });
        Assert.Equal(ProfileAssignmentStatus.Created, overrideReply.Status);
        trap.Active = true;
        var selected = await client.PreviewReconfigureAsync(new() { Environment = "pilot", Profile = "connection-layout" });
        trap.Active = false;
        Assert.Equal(ReconfigureImpactStatus.Found, selected.Status);
        var impact = Assert.Single(selected.Applications);
        Assert.Equal(app, impact.ApplicationId);
        Assert.Equal((1L, 1L), (impact.AppliedGeneration, impact.DesiredGeneration));
        Assert.Contains(impact.Components, item => item.Component == "batch" && item.Action != ReconfigureImpactAction.Current);
        var worker = Assert.Single(impact.Components, item => item.Component == "worker");
        Assert.Equal(ReconfigureImpactAction.Refresh, worker.Action);
        Assert.Empty(worker.Documents);
        Assert.Equal("component", Assert.Single(worker.CurrentProfiles, choice => choice.Winning).Scope);
        await AssertComplete(scenario);
        var duplicate = await client.PreviewReconfigureAsync(new() { Environment = "pilot", Applications = { app, app } });
        Assert.Equal(app, Assert.Single(duplicate.Applications).ApplicationId);
        var unrelated = await client.PreviewReconfigureAsync(new() { Environment = "pilot", Profile = "other" });
        Assert.Empty(unrelated.Applications);
        await host.StopAsync();
    }

    private sealed class InspectionReadTrap : DbCommandInterceptor
    {
        internal bool Active, Impact;
        internal int ScopeReads, ExactProfileReads, VariantReads, GenerationReads;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Active) return ValueTask.FromResult(result);
            var sql = command.CommandText.TrimStart();
            Assert.StartsWith("SELECT", sql, StringComparison.Ordinal);
            foreach (var forbidden in new[] { "secret_payloads", "generated_credential_slots", "operation_outputs", "configuration_documents", "provider_configuration_revisions" })
                if (!Impact || forbidden is not ("provider_configuration_revisions" or "operation_outputs")) Assert.DoesNotContain(forbidden, sql);
            if (sql.Contains("profile_assignments", StringComparison.Ordinal)) ScopeReads++;
            if (sql.Contains("FROM application_deployment_generations", StringComparison.Ordinal)) GenerationReads++;
            if (sql.Contains("CROSS JOIN LATERAL", StringComparison.Ordinal)) VariantReads++;
            if (sql.Contains("JOIN configuration_profile_revisions AS profile", StringComparison.Ordinal)) ExactProfileReads++;
            return ValueTask.FromResult(result);
        }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Assert.False(Active, "Inspection issued a non-query command.");
            return ValueTask.FromResult(result);
        }
    }
}
