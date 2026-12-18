using System.Diagnostics;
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
    internal static ProfileAssignmentReply AssignmentReplyForTest() => AssignmentRegistry.Reply("production", ProfileAssignmentStatus.Found);
    private sealed class AssignmentRegistry : ManifestOperator.ManifestOperatorBase
    {
        internal static readonly string Token = Guid.NewGuid().ToString();
        internal int Reads, Validations, Writes;
        internal ProfileAssignmentTarget ValidationTarget { get; set; } = new() { Kind = "environment" };
        internal ProfileAssignmentTarget? ForeignReplyTarget { get; set; }
        internal ProfileAssignmentTarget EditTarget { get; set; } = new() { Kind = "environment" };
        public override Task<ProfileAssignmentReply> ValidateProfileAssignment(ProfilePayloadRequest request, ServerCallContext context)
        {
            Interlocked.Increment(ref Validations);
            Assert.Equal("sensitive-assignment-source", request.Payload.ToStringUtf8());
            return Task.FromResult(new ProfileAssignmentReply { Status = ProfileAssignmentStatus.Valid, Target = ValidationTarget.Clone() });
        }
        public override Task<ProfileAssignmentReply> GetProfileAssignment(GetProfileAssignmentRequest request, ServerCallContext context)
        {
            Interlocked.Increment(ref Reads);
            if (request.Environment is "edit" or "edit-conflict" or "edit-lost")
            {
                Assert.Equal(EditTarget, request.Target);
                var existing = EditReply(request.Environment, ProfileAssignmentStatus.Found);
                existing.Assignment.Decisions.Add(new ProfileAssignmentDecision { ProfileId = "layout", UseRevision = 3, Variant = "normal" });
                existing.Assignment.Decisions.Add(new ProfileAssignmentDecision { ProfileId = "telemetry", UseRevision = 4, Variant = "baseline" });
                existing.Assignment.Decisions.Add(new ProfileAssignmentDecision { ProfileId = "protected", UseRevision = 5 });
                existing.Assignment.Decisions.Add(new ProfileAssignmentDecision { ProfileId = "optional", Disable = true });
                return Task.FromResult(existing);
            }
            Assert.Equal("environment", request.Target.Kind);
            return Task.FromResult(request.Environment == "new" ? new ProfileAssignmentReply { Status = ProfileAssignmentStatus.NotFound } : Reply(request.Environment, ProfileAssignmentStatus.Found));
        }
        public override Task<ProfileAssignmentReply> ApplyProfileAssignment(ApplyProfileAssignmentRequest request, ServerCallContext context)
        {
            Interlocked.Increment(ref Writes);
            if (request.Environment is "edit" or "edit-conflict" or "edit-lost")
            {
                Assert.Equal(Token, request.ExpectedConcurrencyToken);
                using var json = JsonDocument.Parse(request.Payload.Memory);
                var spec = json.RootElement.GetProperty("spec"u8);
                var target = spec.GetProperty("target"u8);
                Assert.Equal(EditTarget.Kind, target.GetProperty("kind"u8).GetString());
                if (EditTarget.ApplicationId.Length > 0) Assert.Equal(EditTarget.ApplicationId, target.GetProperty("applicationId"u8).GetString());
                if (EditTarget.ComponentRef.Length > 0) Assert.Equal(EditTarget.ComponentRef, target.GetProperty("componentRef"u8).GetString());
                Assert.Equal(EditTarget.Kind == "component", request.HasApplicationVersion);
                if (request.HasApplicationVersion) Assert.Equal("2.4.0", request.ApplicationVersion);
                var result = EditReply(request.Environment, ProfileAssignmentStatus.Updated);
                foreach (var decision in spec.GetProperty("decisions"u8).EnumerateArray())
                {
                    if (decision.GetProperty("kind"u8).GetString() == "disable")
                    {
                        var disabled = decision.GetProperty("profileId"u8).GetString();
                        Assert.True(disabled is "layout" or "optional");
                        result.Assignment.Decisions.Add(new ProfileAssignmentDecision { ProfileId = disabled, Disable = true });
                        continue;
                    }
                    var reference = decision.GetProperty("profileRef"u8);
                    var id = reference.GetProperty("profileId"u8).GetString();
                    var variant = reference.TryGetProperty("variant"u8, out var name) ? name.GetString() : null;
                    if (id == "telemetry")
                    {
                        Assert.Equal("baseline", variant);
                        Assert.Equal(4, reference.GetProperty("revision"u8).GetInt32());
                        result.Assignment.Decisions.Add(new ProfileAssignmentDecision { ProfileId = id, UseRevision = 4, Variant = variant });
                    }
                    else if (id == "protected")
                    {
                        Assert.Null(variant);
                        Assert.Equal(5, reference.GetProperty("revision"u8).GetInt32());
                        result.Assignment.Decisions.Add(new ProfileAssignmentDecision { ProfileId = id, UseRevision = 5 });
                    }
                    else
                    {
                        Assert.Equal("layout", id);
                        if (variant == "normal") Assert.Equal(3, reference.GetProperty("revision"u8).GetInt32());
                        else
                        {
                            Assert.Equal("debug", variant);
                            Assert.False(reference.TryGetProperty("revision"u8, out _));
                        }
                        result.Assignment.Decisions.Add(new ProfileAssignmentDecision
                        { ProfileId = id, UseRevision = variant == "normal" ? 3 : 7, Variant = variant });
                    }
                }
                Assert.Single(result.Assignment.Decisions, x => x.ProfileId == "telemetry");
                Assert.Single(result.Assignment.Decisions, x => x.ProfileId == "protected");
                Assert.Single(result.Assignment.Decisions, x => x.ProfileId == "optional");
                if (request.Environment == "edit-lost") throw new RpcException(new(StatusCode.Unavailable, "private-driver-exception"));
                if (result.Assignment.Decisions.Any(x => x is { ProfileId: "layout", UseRevision: 3 }))
                    result.Status = ProfileAssignmentStatus.Unchanged;
                return Task.FromResult(request.Environment == "edit" ? result : new ProfileAssignmentReply { Status = ProfileAssignmentStatus.Conflict });
            }
            if (request.Payload.Span.StartsWith("{"u8))
            {
                Assert.Equal(Token, request.ExpectedConcurrencyToken);
                using var json = JsonDocument.Parse(request.Payload.Memory);
                var spec = json.RootElement.GetProperty("spec"u8);
                Assert.Equal("environment", spec.GetProperty("target"u8).GetProperty("kind"u8).GetString());
                var selected = Assert.Single(spec.GetProperty("decisions"u8).EnumerateArray()).GetProperty("profileRef"u8);
                Assert.Equal("layout", selected.GetProperty("profileId"u8).GetString());
                Assert.Equal("debug", selected.GetProperty("variant"u8).GetString());
                Assert.False(selected.TryGetProperty("revision"u8, out _));
                var named = Reply(request.Environment, ProfileAssignmentStatus.Updated);
                named.Assignment.Decisions.Add(new ProfileAssignmentDecision { ProfileId = "layout", UseRevision = 7, Variant = "debug" });
                return Task.FromResult(named);
            }
            Assert.Equal("sensitive-assignment-source", request.Payload.ToStringUtf8());
            if (ForeignReplyTarget is { } foreign)
            {
                Assert.Equal("2", request.ApplicationVersion);
                if (!request.ExpectedAbsence) Assert.Equal(Token, request.ExpectedConcurrencyToken);
                var reply = Reply(request.Environment, request.ExpectedAbsence ? ProfileAssignmentStatus.Created : ProfileAssignmentStatus.Updated);
                reply.Assignment.ConcurrencyToken = Guid.NewGuid().ToString();
                reply.Target = foreign.Clone();
                reply.Assignment.Target = foreign.Clone();
                if (foreign.Kind == "component") reply.Assignment.CheckedRevision = new()
                { ApplicationRecordId = "137aa6d4-084d-4f8e-8f50-a34206555a0b", RevisionNumber = 1 };
                return Task.FromResult(reply);
            }
            if (request.Environment == "lost") throw new RpcException(new(StatusCode.Unavailable, "private-driver-exception"));
            if (request.Environment == "malformed")
            {
                var reply = Reply(request.Environment, ProfileAssignmentStatus.Created);
                reply.Assignment.ConcurrencyToken = "invalid";
                return Task.FromResult(reply);
            }
            if (request.Environment == "new")
            {
                Assert.True(request.ExpectedAbsence);
                return Task.FromResult(Reply(request.Environment, ProfileAssignmentStatus.Created));
            }
            if (request.ExpectedAbsence || request.ExpectedConcurrencyToken != Token) return Task.FromResult(new ProfileAssignmentReply { Status = ProfileAssignmentStatus.Conflict });
            return Task.FromResult(Reply(request.Environment, ProfileAssignmentStatus.Unchanged));
        }
        private ProfileAssignmentReply EditReply(string environment, ProfileAssignmentStatus status)
        {
            var reply = Reply(environment, status);
            reply.Target = EditTarget.Clone();
            reply.Assignment.Target = EditTarget.Clone();
            if (EditTarget.Kind == "component")
                reply.Assignment.CheckedRevision = new() { ApplicationRecordId = "137aa6d4-084d-4f8e-8f50-a34206555a0b", RevisionNumber = 1 };
            return reply;
        }
        internal static ProfileAssignmentReply Reply(string environment, ProfileAssignmentStatus status) => new()
        {
            Status = status,
            Target = new() { Kind = "environment" },
            Assignment = new()
            {
                Target = new() { Kind = "environment" },
                Environment = environment,
                EnvironmentRecordId = "137aa6d4-084d-4f8e-8f50-a34206555a0b",
                ConcurrencyToken = Token,
                TechnicalActorId = "trusted-host",
                ChangedAtUtc = "2026-11-06T08:00:00.0000000+00:00"
            }
        };
    }

    [Theory]
    [InlineData("use", "edit", 0, "updated")]
    [InlineData("disable", "edit", 0, "updated")]
    [InlineData("inherit", "edit", 0, "updated")]
    [InlineData("restore", "edit", 0, "unchanged")]
    [InlineData("use", "edit-conflict", 1, "conflict")]
    [InlineData("use", "edit-lost", 3, null)]
    public async Task Single_Profile_edit_conditionally_replaces_only_the_named_decision(string action, string environment, int expectedExit, string? outcome)
    {
        var service = new AssignmentRegistry
        {
            EditTarget = action switch
            {
                "disable" => new() { Kind = "component", ApplicationId = "orders", ComponentRef = "api" },
                "inherit" => new() { Kind = "application", ApplicationId = "orders" },
                _ => new() { Kind = "environment" }
            }
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc(); builder.Services.AddSingleton(service);
        await using var host = builder.Build(); host.MapGrpcService<AssignmentRegistry>(); await host.StartAsync();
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
                    environmentId: {environment}
                """);
            string[] args = action switch
            {
                "use" => ["profile", "use", "layout", "debug"],
                "restore" => ["profile", "use", "layout", "normal", "--revision", "3"],
                "disable" => ["profile", "disable", "layout", "--application", "orders", "--component", "api", "--application-version", "2.4.0"],
                _ => ["profile", "inherit", "layout", "--application", "orders"]
            };
            var before = (service.Reads, service.Validations, service.Writes);
            CheckResult(await RunProfileCommandAsync([.. args, "--config", config, "-o", "json"], null), before);
            var binary = Environment.GetEnvironmentVariable("HABY_AOT_CLI_PATH");
            if (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1") Assert.False(string.IsNullOrWhiteSpace(binary));
            if (binary is not null)
            {
                before = (service.Reads, service.Validations, service.Writes);
                CheckResult(await RunProfileCommandAsync([.. args, "--config", config, "-o", "json"], binary), before);
            }
            if (action == "restore")
            {
                var (exit, output, error) = await RunProfileCommandAsync([.. args, "--config", config], null);
                Assert.Equal(0, exit);
                Assert.Equal("", error);
                Assert.Contains("Restore: habyctl profile use layout normal --revision 3 --environment edit", output);
            }
        }
        finally { File.Delete(config); await host.StopAsync(); }

        void CheckResult((int Exit, string Output, string Error) result, (int Reads, int Validations, int Writes) before)
        {
            var (exit, output, error) = result;
            Assert.Equal(expectedExit, exit);
            Assert.Equal((1, 0, 1), (service.Reads - before.Reads, service.Validations - before.Validations, service.Writes - before.Writes));
            if (outcome is null)
            {
                Assert.Equal("", output);
                Assert.Contains("Read the exact scope", error);
                Assert.DoesNotContain("private-driver-exception", error);
                return;
            }
            Assert.Equal("", error);
            using var reply = JsonDocument.Parse(output);
            Assert.Equal(outcome, reply.RootElement.GetProperty("outcome"u8).GetString());
            var data = reply.RootElement.GetProperty("data"u8);
            if (expectedExit != 0)
            {
                Assert.False(data.TryGetProperty("previous"u8, out _));
                return;
            }
            var prior = data.GetProperty("previous"u8);
            Assert.Equal("normal", prior.GetProperty("variant"u8).GetString());
            Assert.Equal(3, prior.GetProperty("revision"u8).GetInt32());
            var returned = data.GetProperty("assignment"u8).GetProperty("decisions"u8).EnumerateArray().ToArray();
            var unrelated = Assert.Single(returned, item => item.GetProperty("profileId"u8).GetString() == "telemetry");
            Assert.Equal(4, unrelated.GetProperty("useRevision"u8).GetInt32());
            Assert.Equal(5, Assert.Single(returned, item => item.GetProperty("profileId"u8).GetString() == "protected").GetProperty("useRevision"u8).GetInt32());
            Assert.True(Assert.Single(returned, item => item.GetProperty("profileId"u8).GetString() == "optional").GetProperty("disable"u8).GetBoolean());
            var local = returned.Where(item => item.GetProperty("profileId"u8).GetString() == "layout").ToArray();
            switch (action)
            {
                case "inherit": Assert.Empty(local); break;
                case "disable": Assert.True(Assert.Single(local).GetProperty("disable"u8).GetBoolean()); break;
                case "use": Assert.Equal(7, Assert.Single(local).GetProperty("useRevision"u8).GetInt32()); break;
                case "restore": Assert.Equal(3, Assert.Single(local).GetProperty("useRevision"u8).GetInt32()); break;
            }
        }
    }

    private static async Task<(int Exit, string Output, string Error)> RunProfileCommandAsync(string[] args, string? binary,
        byte[]? protectedInput = null)
    {
        if (binary is null)
        {
            using var output = new StringWriter(); using var error = new StringWriter();
            var cli = new CliApplication(new FixedEndpoint("http://localhost:1"), new GrpcRegistryClientFactory(), output, error,
                secretTerminal: protectedInput is null ? null : new SecretInputTests.Terminal(protectedInput));
            return (await cli.RunAsync(args), output.ToString(), error.ToString());
        }
        var start = new ProcessStartInfo(binary)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = protectedInput is not null
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        if (protectedInput is not null)
        {
            await process.StandardInput.BaseStream.WriteAsync(protectedInput);
            process.StandardInput.Close();
        }
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(true); throw; }
        return (process.ExitCode, await stdout, await stderr);
    }

    [Fact]
    public async Task Assignment_explicit_preconditions_reject_foreign_targets_before_output_including_published_binary()
    {
        var service = new AssignmentRegistry
        { ValidationTarget = new() { Kind = "component", ApplicationId = "assigned", ComponentRef = "api" } };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc(); builder.Services.AddSingleton(service);
        await using var host = builder.Build(); host.MapGrpcService<AssignmentRegistry>(); await host.StartAsync();
        var file = Path.GetTempFileName(); var config = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "sensitive-assignment-source");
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
            if (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1") Assert.False(string.IsNullOrWhiteSpace(binary));
            foreach (var native in binary is null ? new[] { false } : new[] { false, true })
                foreach (var format in new[] { "text", "json" })
                    foreach (var absent in new[] { true, false })
                        foreach (var foreign in new ProfileAssignmentTarget[]
                        {
                            new() { Kind = "component", ApplicationId = "assigned", ComponentRef = "worker" },
                            new() { Kind = "component", ApplicationId = "another", ComponentRef = "api" },
                            new() { Kind = "application", ApplicationId = "assigned" },
                            new() { Kind = "environment" }
                        })
                        {
                            service.ForeignReplyTarget = foreign;
                            var before = (service.Reads, service.Validations, service.Writes);
                            string[] precondition = absent ? ["--if-absent"] : ["--if-match", AssignmentRegistry.Token];
                            string[] args = ["profile", "assignment", "apply", file, "--application-version", "2",
                                .. precondition, "--config", config, "-o", format];
                            string stdout, stderr; int code;
                            if (native)
                            {
                                var start = new ProcessStartInfo(binary!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                                foreach (var arg in args) start.ArgumentList.Add(arg);
                                using var process = Process.Start(start)!;
                                var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
                                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                                try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(true); throw; }
                                code = process.ExitCode; stdout = await output; stderr = await error;
                            }
                            else
                            {
                                using var output = new StringWriter(); using var error = new StringWriter();
                                var cli = new CliApplication(new FixedEndpoint("http://localhost:1"), new GrpcRegistryClientFactory(), output, error);
                                code = await cli.RunAsync(args); stdout = output.ToString(); stderr = error.ToString();
                            }
                            Assert.Equal(3, code);
                            Assert.Equal("", stdout);
                            Assert.Contains("Assignment outcome is uncertain", stderr);
                            Assert.Contains("Read the exact scope", stderr);
                            Assert.DoesNotContain("sensitive-assignment-source", stderr);
                            Assert.Equal((0, 1, 1), (service.Reads - before.Reads, service.Validations - before.Validations, service.Writes - before.Writes));
                        }
        }
        finally { File.Delete(file); File.Delete(config); await host.StopAsync(); }
    }

    [Fact]
    public async Task Assignment_commands_and_published_binary_use_default_read_CAS_explicit_flags_and_no_retry()
    {
        var service = new AssignmentRegistry();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc(); builder.Services.AddSingleton(service);
        await using var host = builder.Build(); host.MapGrpcService<AssignmentRegistry>(); await host.StartAsync();
        var file = Path.GetTempFileName(); var config = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "sensitive-assignment-source");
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
            if (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1") Assert.False(string.IsNullOrWhiteSpace(binary));
            foreach (var native in binary is null ? new[] { false } : new[] { false, true })
                foreach (var format in new[] { "text", "json" })
                    foreach (var (command, outcome, exit, reads, validations, writes) in new (string[], string?, int, int, int, int)[]
                    {
                        (["validate", file], "valid", 0, 0, 1, 0),
                        (["get"], "found", 0, 1, 0, 0),
                        (["apply", file], "unchanged", 0, 1, 1, 1),
                        (["apply", file, "--environment", "new"], "created", 0, 1, 1, 1),
                        (["apply", file, "--if-absent"], "conflict", 1, 0, 1, 1),
                        (["apply", file, "--if-match", AssignmentRegistry.Token], "unchanged", 0, 0, 1, 1),
                        (["apply", "--profile", "layout", "--variant", "debug", "--if-match", AssignmentRegistry.Token], "updated", 0, 0, 0, 1),
                        (["apply", "--profile", "layout", "--variant", "debug"], null, 2, 0, 0, 0),
                        (["apply", file, "--if-match", Guid.NewGuid().ToString()], "conflict", 1, 0, 1, 1),
                        (["apply", file, "--if-absent", "--if-match", AssignmentRegistry.Token], null, 2, 0, 0, 0),
                        (["apply", file, "--if-match", "bad"], null, 2, 0, 0, 0),
                        (["get", "--component", "api"], null, 2, 0, 0, 0),
                        (["apply", file, "--environment", "lost", "--if-absent"], null, 3, 0, 1, 1),
                        (["apply", file, "--environment", "malformed", "--if-absent"], null, 3, 0, 1, 1)
                    })
                    {
                        var before = (service.Reads, service.Validations, service.Writes);
                        var args = new[] { "profile", "assignment" }.Concat(command).Concat(["--config", config, "-o", format]).ToArray();
                        string stdout, stderr; int code;
                        if (native)
                        {
                            var start = new ProcessStartInfo(binary!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                            foreach (var arg in args) start.ArgumentList.Add(arg);
                            using var process = Process.Start(start)!; var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
                            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                            try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(true); throw; }
                            code = process.ExitCode; stdout = await output; stderr = await error;
                        }
                        else
                        {
                            using var output = new StringWriter(); using var error = new StringWriter();
                            var cli = new CliApplication(new FixedEndpoint("http://localhost:1"), new GrpcRegistryClientFactory(), output, error);
                            code = await cli.RunAsync(args); stdout = output.ToString(); stderr = error.ToString();
                        }
                        Assert.Equal(exit, code);
                        Assert.Equal((reads, validations, writes), (service.Reads - before.Reads, service.Validations - before.Validations, service.Writes - before.Writes));
                        if (outcome is not null)
                        {
                            Assert.Equal("", stderr); Assert.Contains(outcome, stdout);
                            if (command.Contains("--variant")) Assert.Contains("debug", stdout);
                            if (format == "json") { using var json = JsonDocument.Parse(stdout); Assert.Equal(outcome, json.RootElement.GetProperty("outcome"u8).GetString()); }
                        }
                        else { Assert.Equal("", stdout); Assert.NotEqual("", stderr); }
                        if (exit == 3) { Assert.Contains("Read the exact scope", stderr); Assert.Contains("not which request", stderr); }
                        Assert.DoesNotContain("sensitive-assignment-source", stdout + stderr);
                        Assert.DoesNotContain("private-driver-exception", stdout + stderr);
                    }
        }
        finally { File.Delete(file); File.Delete(config); await host.StopAsync(); }
    }
}

public sealed class CliAssignmentPresentationTests
{
    [Fact]
    public void Assignment_malformed_replies_are_rejected_before_text_or_JSON_output()
    {
        using var output = new StringWriter(); var json = new CliJsonPresenter(output); var text = new CliTextPresenter(output);
        foreach (var mutation in new Action<ProfileAssignmentReply>[]
        {
            r => r.Status = ProfileAssignmentStatus.Unspecified,
            r => r.Status = (ProfileAssignmentStatus)999,
            r => r.Status = ProfileAssignmentStatus.Valid,
            r => r.Target = null,
            r => r.Assignment = null,
            r => r.Assignment.ConcurrencyToken = "bad",
            r => r.Assignment.TechnicalActorId = "bad\nactor",
            r => r.Assignment.ChangedAtUtc = "invalid",
            r => r.Assignment.EnvironmentRecordId = Guid.Empty.ToString(),
            r => r.Assignment.Target.Kind = "unknown",
            r => r.Assignment.CheckedRevision = new() { ApplicationRecordId = Guid.NewGuid().ToString(), RevisionNumber = 1 },
            r => r.Assignment.Decisions.Add(new ProfileAssignmentDecision() { ProfileId = "layout", Disable = false }),
            r => r.Assignment.Decisions.Add(new ProfileAssignmentDecision() { ProfileId = "layout", UseRevision = 0 }),
            r => { r.Assignment.Decisions.Add(new ProfileAssignmentDecision() { ProfileId = "layout", UseRevision = 1 }); r.Assignment.Decisions.Add(new ProfileAssignmentDecision() { ProfileId = "layout", Disable = true }); },
            r => r.ErrorCount = 1,
            r => r.Diagnostics.Add(new ProfileDiagnostic() { Code = "bad", Path = "" })
        })
        {
            var reply = CliLoopbackTests.AssignmentReplyForTest(); mutation(reply);
            Assert.Throws<InvalidDataException>(() => json.PrintAssignment("profile assignment get", reply));
            Assert.Throws<InvalidDataException>(() => text.PrintAssignment("profile assignment get", reply));
        }
        Assert.Equal("", output.ToString());
    }
}
