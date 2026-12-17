using System.Net;
using System.Text.Json;
using Grpc.Core;
using Haby.Operator.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.Cli.Tests;

public sealed partial class CliLoopbackTests
{
    [Fact]
    public async Task Profile_inspection_explains_winners_documents_and_unknown_checks_in_text_and_JSON()
    {
        var service = new ProfileInspectionRegistry();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(service);
        await using var host = builder.Build();
        host.MapGrpcService<ProfileInspectionRegistry>();
        await host.StartAsync();
        var config = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(config, $"""
                formatVersion: 1
                currentContext: chosen
                instances:
                  local:
                    endpoint: {host.Urls.Single()}
                contexts:
                  chosen:
                    instance: local
                    environmentId: production
                """);
            var binary = Environment.GetEnvironmentVariable("HABY_AOT_CLI_PATH");
            if (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1") Assert.False(string.IsNullOrEmpty(binary));
            foreach (var executable in binary is null ? new string?[] { null } : [null, binary])
            {
                var before = service.Reads;
                var effective = await RunProfileCommandAsync(["profile", "effective", "--application", "orders", "--config", config], executable);
                Assert.Equal(0, effective.Exit);
                Assert.Empty(effective.Error);
                Assert.Contains("Applied generation 1; desired generation 2 (pending)", effective.Output);
                Assert.Contains("use the applied manifest (revision 1)", effective.Output);
                Assert.Contains("Desired", effective.Output);
                Assert.Contains("Current and proposed: outside the analysis manifest", effective.Output);
                Assert.Contains("logging normal (revision 1) from environment (shadowed)", effective.Output);
                Assert.Contains("Unresolved: resource-output", effective.Output);
                var preview = await RunProfileCommandAsync(["profile", "preview", "logging", "debug", "--application", "orders",
                    "--component", "api", "--config", config, "-o", "json"], executable);
                Assert.Equal(0, preview.Exit);
                Assert.Empty(preview.Error);
                using var result = JsonDocument.Parse(preview.Output);
                var data = result.RootElement.GetProperty("data"u8);
                Assert.True(data.GetProperty("pending"u8).GetBoolean());
                Assert.Equal(2, data.GetProperty("desiredRevision"u8).GetInt64());
                Assert.Equal("applied", data.GetProperty("assignmentBasis"u8).GetString());
                var roster = data.GetProperty("components"u8).EnumerateArray().ToArray();
                var component = Assert.Single(roster, item => item.GetProperty("component"u8).GetString() == "api");
                var pendingOnly = Assert.Single(roster, item => item.GetProperty("component"u8).GetString() == "pending-only");
                Assert.True(pendingOnly.TryGetProperty("desired"u8, out _));
                Assert.False(pendingOnly.TryGetProperty("current"u8, out _));
                Assert.Equal("blocked", component.GetProperty("proposedAction"u8).GetString());
                Assert.Equal("settings", Assert.Single(component.GetProperty("proposedDocuments"u8).EnumerateArray()).GetString());
                Assert.Contains(component.GetProperty("proposed"u8).GetProperty("diagnostics"u8).EnumerateArray(),
                    item => item.GetProperty("code"u8).GetString() == "profile.slot.not-found");
                var usage = await RunProfileCommandAsync(["profile", "preview", "logging", "debug", "--disable",
                    "--application", "orders", "--config", config], executable);
                Assert.Equal(2, usage.Exit);
                service.ForeignApplication = true;
                var foreign = await RunProfileCommandAsync(["profile", "effective", "--application", "orders", "--config", config, "-o", "json"], executable);
                service.ForeignApplication = false;
                Assert.Equal(3, foreign.Exit);
                Assert.Empty(foreign.Output);
                Assert.DoesNotContain("private-application", foreign.Error);
                Assert.Equal(before + 3, service.Reads);
            }
        }
        finally
        {
            File.Delete(config);
            await host.StopAsync();
        }
    }

    private sealed class ProfileInspectionRegistry : ManifestOperator.ManifestOperatorBase
    {
        internal int Reads;
        internal volatile bool ForeignApplication;

        public override Task<InspectProfilesReply> InspectProfiles(InspectProfilesRequest request, ServerCallContext context)
        {
            Interlocked.Increment(ref Reads);
            Assert.Equal("production", request.Environment);
            Assert.Equal("orders", request.ApplicationId);
            var ordinary = new ProfileInspectionSelection { ProfileId = "logging", Scope = "environment", Winning = true, Revision = 1, Variant = "normal" };
            var selected = new ProfileInspectionSelection { ProfileId = "logging", Scope = "application", Winning = true, Revision = 2, Variant = "debug" };
            var shadow = ordinary.Clone();
            shadow.Winning = false;
            var component = new ProfileComponentInspection
            {
                Component = "api",
                Applied = new() { Selections = { ordinary }, Documents = { "settings" } },
                Desired = new() { Selections = { selected }, Documents = { "settings" } },
                Current = new() { Selections = { shadow, selected }, Documents = { "settings" }, UnresolvedChecks = { "resource-output" } },
                CurrentAction = "unknown"
            };
            if (request.Edit is { } edit)
            {
                Assert.Equal(("logging", "debug", "api"), (edit.ProfileId, edit.Variant, edit.ComponentRef));
                var proposed = selected.Clone();
                proposed.Scope = "component";
                component.Proposed = new()
                {
                    Selections = { shadow, proposed },
                    Documents = { "settings" },
                    Diagnostics = { new ProfileInspectionDiagnostic { Code = "profile.slot.not-found" } }
                };
                component.ProposedAction = "blocked";
                component.ProposedDocuments.Add("settings");
            }
            return Task.FromResult(new InspectProfilesReply
            {
                Status = InspectProfilesStatus.Found,
                Environment = "production",
                ApplicationId = ForeignApplication ? "private-application" : "orders",
                AppliedGeneration = 1,
                DesiredGeneration = 2,
                AppliedRevision = 1,
                DesiredRevision = 2,
                Pending = true,
                Components = { component, new ProfileComponentInspection { Component = "pending-only", Desired = new() } }
            });
        }
    }
}
