using Grpc.Core;
using Haby.Operator.Contracts;
using System.CommandLine;
using System.Text.Json;
using Xunit;

namespace Haby.Cli.Tests;

public sealed class CliCommandTests
{
    [Theory]
    [InlineData(false, "text")]
    [InlineData(true, "json")]
    public async Task Provider_status_resolves_all_or_one_only_through_the_API_and_preserves_failure_exit(bool one, string format)
    {
        var factory = new FakeFactory(); using var output = new StringWriter(); using var error = new StringWriter();
        var cli = new CliApplication(new Endpoint("http://localhost"), factory, output, error, configEnvironment: new MissingConfig());
        var arguments = new List<string> { "provider", "status" };
        if (one) arguments.Add("primary");
        arguments.AddRange(["--environment", "staging", "-o", format]);
        Assert.Equal(1, await cli.RunAsync(arguments.ToArray()));
        Assert.Equal("staging", factory.Client.ConnectionRequest!.Environment);
        Assert.Equal(one, factory.Client.ConnectionRequest.HasName);
        if (one) Assert.Equal("primary", factory.Client.ConnectionRequest.Name);
        Assert.Contains("authenticationFailed", output.ToString());
        Assert.Contains("019a2b70-1234-7123-8123-123456789abc", output.ToString());
        Assert.Empty(error.ToString());
        if (format == "json") { using var json = JsonDocument.Parse(output.ToString()); Assert.Equal("provider status", json.RootElement.GetProperty("command").GetString()); }
    }

    [Fact]
    public async Task Superseding_plan_rejects_retired_or_conflicting_selectors_before_client_creation()
    {
        var factory = new FakeFactory(); using var output = new StringWriter(); using var error = new StringWriter();
        var cli = new CliApplication(new Endpoint("http://localhost"), factory, output, error, configEnvironment: new MissingConfig());
        Assert.Equal(CliApplication.UsageError, await cli.RunAsync(["plan", "create", "019a2b70-1234-7123-8123-123456789abc", "1",
            "--corrective-deployment", "019a2b70-1234-7123-8123-123456789abc", "--expected-absence"]));
        Assert.Equal(CliApplication.UsageError, await cli.RunAsync(["plan", "create", "orders", "--version", "1.0.3", "--supersede", "--expected-generation", "2"]));
        Assert.Equal(CliApplication.UsageError, await cli.RunAsync(["plan", "create", "orders", "--version", "1.0.3", "--supersede", "--expected-absence"]));
        Assert.Equal(CliApplication.UsageError, await cli.RunAsync(["plan", "create", "orders", "--version", "1.0.3", "--supersede", "--stdin"]));
        Assert.Equal(0, factory.Created);
    }

    [Fact]
    public async Task Provision_retry_passes_exact_provider_observation_to_the_API_without_executing()
    {
        var factory = new FakeFactory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var cli = new CliApplication(new Endpoint("http://localhost"), factory, output, error, configEnvironment: new MissingConfig());
        const string deployment = "019a2b70-1234-7123-8123-123456789abc";
        const string environment = "019a2b70-1235-7123-8123-123456789abc";
        const string attempt = "019a2b70-1236-7123-8123-123456789abc";
        var stamp = new string('a', 64);
        Assert.Equal(0, await cli.RunAsync(["operation", "retry", deployment, "7", "account-create",
            "--environment-record-id", environment, "--expected-attempt-id", attempt, "--observation-id", stamp, "-o", "json"]));
        var sent = Assert.IsType<ProvisionRecoveryDecisionRequest>(factory.Client.ProvisionDecision);
        Assert.Equal(new OperationRequest { DeploymentId = deployment, Generation = 7, OperationId = "account-create" }, sent.Key);
        Assert.Equal(environment, sent.EnvironmentRecordId);
        Assert.Equal(attempt, sent.ExpectedAttemptId);
        Assert.Equal(stamp, sent.ObservationId);
        Assert.Equal(ProvisionDecisionBasis.RetryAuthorized, sent.Basis);
        Assert.Equal(1, factory.Created);
        using var reply = JsonDocument.Parse(output.ToString());
        Assert.Equal("operation retry", reply.RootElement.GetProperty("command").GetString());
        Assert.Equal("retryAuthorized", reply.RootElement.GetProperty("data").GetProperty("receipt").GetProperty("basis").GetString());
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("--expected-generation 0")]
    [InlineData("--expected-generation -1")]
    [InlineData("--expected-absence --expected-generation 1")]
    public async Task Update_preconditions_are_positive_explicit_and_exclusive_before_client_creation(string flags)
    {
        var factory = new FakeFactory(); using var output = new StringWriter(); using var error = new StringWriter();
        var cli = new CliApplication(new Endpoint(null), factory, output, error);
        var args = new[] { "plan", "create", "019a2b70-1234-7123-8123-123456789abc", "1" }.Concat(flags.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        Assert.Equal(CliApplication.UsageError, await cli.RunAsync(args)); Assert.Equal(0, factory.Created);
    }

    private sealed class Endpoint(string? address) : IEndpointSource
    {
        public string? GetAddress() => address;
        public string? GetSkipTlsValidation() => null;
    }

    private sealed class MissingConfig : IConfigEnvironment
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(),
            "haby-cli-missing-" + Guid.NewGuid().ToString("N"), "config.yaml");

        public string? GetConfigPath() => null;
        public string GetDefaultPath() => _path;
    }

    private sealed class FakeFactory : IRegistryClientFactory
    {
        public int Created { get; private set; }
        public FakeClient Client { get; } = new();
        public IRegistryClient Create(Uri address, bool skipTlsValidation, string? credential = null)
        {
            Assert.Equal("localhost", address.Host);
            Assert.False(skipTlsValidation);
            Created++;
            return Client;
        }
    }

    private sealed class FakeClient : IRegistryClient
    {
        public Task<GenerationReadinessReply> WaitGenerationAsync(GenerationWaitRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<GenerationBatchReadinessReply> WaitGenerationBatchAsync(GenerationBatchWaitRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<GenerationReadinessReply> ResumeGenerationAsync(GenerationResumeRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<PlacementSelectionReply> ApplyPlacementSelectionAsync(ApplyPlacementSelectionRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<PlacementSelectionReply> GetPlacementSelectionAsync(GetPlacementSelectionRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<PlacementReply> ValidatePlacementAsync(PlacementPayloadRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<PlacementReply> ImportPlacementAsync(PlacementPayloadRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<PlacementReply> GetPlacementRevisionAsync(PlacementRevisionRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ResourceNamingReply> CreateResourceNamingAsync(CreateResourceNamingRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ResourceNamingReply> GetResourceNamingAsync(ResourceNamingRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ResourceNamingReply> GetResourceNamingSelectionAsync(ResourceNamingSelectionRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ResourceNamingReply> SelectResourceNamingAsync(SelectResourceNamingRequest request, CancellationToken token) => throw new NotSupportedException();

        public Task<OperatorAccessReply> CreateOperatorAccessAsync(CreateOperatorAccessRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<OperatorAccessReply> GetOperatorAccessAsync(OperatorAccessRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ListProfilesReply> ListProfilesAsync(ListProfilesRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ListProfileRevisionsReply> ListProfileRevisionsAsync(ListProfileRevisionsRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ListOperatorAccessReply> ListOperatorAccessAsync(ListOperatorAccessRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<OperatorAccessReply> RevokeOperatorAccessAsync(OperatorAccessRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<DeveloperAccessReply> CreateDeveloperAccessAsync(CreateDeveloperAccessRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<DeveloperAccessReply> RevokeDeveloperAccessAsync(RevokeDeveloperAccessRequest request, CancellationToken token) => throw new NotSupportedException();

        public Task<ConfigurationAccessReply> CreateConfigurationAccessAsync(CreateConfigurationAccessRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ConfigurationAccessReply> GetConfigurationAccessAsync(ConfigurationAccessRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ConfigurationAccessReply> RevokeConfigurationAccessAsync(ConfigurationAccessRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ConfigurationApplicationReply> MaterializeApplicationConfigurationAsync(ConfigurationApplicationRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ConfigurationDocumentReply> MaterializeConfigurationAsync(ConfigurationDocumentRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ConfigurationDocumentReply> GetConfigurationAsync(ConfigurationDocumentRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ConfigurationDocumentReply> PreviewConfigurationAsync(ConfigurationDocumentRequest request, CancellationToken token) => throw new NotSupportedException();

        public Task<ProfileReply> ValidateProfileAsync(ProfilePayloadRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProfileReply> ImportProfileAsync(ProfilePayloadRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ApplicationParameterInspectionReply> ListApplicationParametersAsync(ApplicationParameterListRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ApplicationParameterInspectionReply> GetApplicationParameterAsync(ApplicationParameterGetRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ApplicationParameterWriteReply> SetApplicationParameterAsync(ApplicationParameterSetRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ApplicationParameterWriteReply> ResetApplicationParameterAsync(ApplicationParameterResetRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ApplicationParameterWriteReply> ApplyApplicationParametersAsync(ApplicationParameterApplyRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ProfileAssignmentReply> ValidateProfileAssignmentAsync(ProfilePayloadRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProfileAssignmentReply> GetProfileAssignmentAsync(GetProfileAssignmentRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InspectProfilesReply> InspectProfilesAsync(InspectProfilesRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WorkloadMaintenanceReply> MaintainWorkloadsAsync(WorkloadMaintenanceRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<PreviewReconfigureReply> PreviewReconfigureAsync(PreviewReconfigureRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProfileAssignmentReply> ApplyProfileAssignmentAsync(ApplyProfileAssignmentRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProfileReply> GetProfileRevisionAsync(ProfileRevisionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ProviderConnectionStatusRequest? ConnectionRequest;
        public Task<ProviderConnectionStatusReply> GetProviderConnectionStatusAsync(ProviderConnectionStatusRequest request, CancellationToken cancellationToken)
        {
            ConnectionRequest = request;
            var reply = new ProviderConnectionStatusReply { Status = ProviderConnectionStatusCode.Observed };
            reply.Items.Add(new ProviderConnectionObservation
            {
                InstanceId = "019a2b70-1234-7123-8123-123456789abc",
                Name = "primary",
                Alias = "selected",
                Revision = 7,
                ObservedAt = DateTimeOffset.UtcNow.ToString("O"),
                Outcome = ProviderConnectionOutcomeCode.AuthenticationFailed
            });
            return Task.FromResult(reply);
        }
        public Task<ProviderAccessReply> CheckProviderAsync(CheckProviderRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderAccessReply> GetProviderAliasAsync(GetProviderAliasRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderAccessReply> SetProviderAliasAsync(SetProviderAliasRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderReply> ApplyProviderAsync(ApplyProviderRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderReply> GetProviderAsync(GetProviderRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ListProvidersReply> ListProvidersAsync(ListProvidersRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SecretReply> CreateSecretAsync(CreateSecretRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SecretReply> GetSecretAsync(GetSecretRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ListSecretsReply> ListSecretsAsync(ListSecretsRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public string? Called { get; private set; }
        public CancellationToken ReceivedToken { get; private set; }
        public GetRevisionRequest? GetRequest { get; private set; }
        public bool ThrowRpc { get; set; }
        public bool WaitForCancellation { get; set; }
        public bool ReturnSuccess { get; set; }
        public bool ReturnUnsetOutcome { get; set; }
        public ValidateReply? ValidateResult { get; set; }
        public ImportReply? ImportResult { get; set; }
        public GetRevisionReply? GetResult { get; set; }
        public Task<CommitReply> CommitPlanAsync(PlanRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlanningReply> CreatePlanAsync(CreatePlanRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<PlanningReply> GetPlanAsync(PlanRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<PlanningReply> CheckPlanAsync(PlanRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<WorkloadSubmissionReply> SubmitGenerationAsync(GenerationRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<GenerationExecutionReply> ExecuteGenerationAsync(GenerationRequest request, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<CommitReply> GetGenerationAsync(GenerationRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<OperationReply> ExecuteOperationAsync(OperationRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<OperationReply> GetOperationAsync(OperationRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<ProvisionRecoveryReply> InspectProvisionRecoveryAsync(OperationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProvisionRecoveryReply> AcceptProvisionRecoveryAsync(ProvisionRecoveryDecisionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ProvisionRecoveryDecisionRequest? ProvisionDecision { get; private set; }
        public Task<ProvisionRecoveryReply> AuthorizeProvisionRetryAsync(ProvisionRecoveryDecisionRequest request, CancellationToken cancellationToken)
        {
            ProvisionDecision = request;
            return Task.FromResult(new ProvisionRecoveryReply
            {
                Status = ProvisionRecoveryOutcome.Recorded,
                Receipt = new() { Key = request.Key, AttemptId = request.ExpectedAttemptId, Basis = request.Basis }
            });
        }
        public Task<EnvironmentReply> CreateEnvironmentAsync(EnvironmentNameRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<EnvironmentReply> GetEnvironmentAsync(EnvironmentNameRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ListEnvironmentsReply> ListEnvironmentsAsync(ListEnvironmentsRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public void Dispose() { }

        public Task<ValidateReply> ValidateAsync(EnvelopeRequest request, CancellationToken cancellationToken)
        {
            Record("validate", cancellationToken);
            Assert.Equal("{}", request.OriginalEnvelope.ToStringUtf8());
            if (ValidateResult is not null) return Task.FromResult(ValidateResult);
            if (ReturnUnsetOutcome) return Task.FromResult(new ValidateReply());
            return Task.FromResult(ReturnSuccess
                ? new ValidateReply
                {
                    Valid = new ValidManifest
                    { ApplicationId = "app", ApplicationVersion = "1", Warnings = new DiagnosticReport() }
                }
                : new ValidateReply { InvalidManifest = new InvalidManifest { Report = new DiagnosticReport() } });
        }

        public Task<ImportReply> ImportAsync(EnvelopeRequest request, CancellationToken cancellationToken)
        {
            Record("import", cancellationToken);
            Assert.Equal("{}", request.OriginalEnvelope.ToStringUtf8());
            if (ImportResult is not null) return Task.FromResult(ImportResult);
            return Task.FromResult(new ImportReply { InvalidRequest = new InvalidRequest { Report = new DiagnosticReport() } });
        }

        public async Task<GetRevisionReply> GetRevisionAsync(GetRevisionRequest request, CancellationToken cancellationToken)
        {
            Record("get", cancellationToken);
            GetRequest = request;
            if (WaitForCancellation) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (ThrowRpc) throw new RpcException(new Status(StatusCode.Unavailable, "secret-server-detail"));
            if (GetResult is not null) return GetResult;
            return new GetRevisionReply { NotFound = request.Reference.Clone() };
        }

        private void Record(string command, CancellationToken token)
        {
            Called = command;
            ReceivedToken = token;
        }
    }

    private static CliApplication Create(FakeFactory factory, StringWriter output, StringWriter error,
        string? address = "http://localhost:7443") => new(new Endpoint(address), factory, output, error,
            configEnvironment: new MissingConfig());

    [Fact]
    public async Task Build_time_registration_adds_command_without_registry_connection()
    {
        var factory = new FakeFactory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var cli = new CliApplication(new Endpoint(null), factory, output, error, root =>
        {
            var command = new Command("local-check", "Run a local check.");
            command.SetAction(_ => { output.WriteLine("ready"); return 0; });
            root.Subcommands.Add(command);
        });

        Assert.Equal(CliApplication.Success, await cli.RunAsync(["local-check"]));
        Assert.Equal("ready" + Environment.NewLine, output.ToString());
        Assert.Equal(0, factory.Created);
    }

    [Fact]
    public async Task Scale_requires_explicit_replica_count_and_exposes_Workload_selection()
    {
        var factory = new FakeFactory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var cli = Create(factory, output, error, null);
        Assert.Equal(CliApplication.Success, await cli.RunAsync(["scale", "orders", "--component", "worker", "--workload", "main", "--replicas", "5", "--help"]));
        Assert.Contains("--replicas", output.ToString());
        Assert.Contains("--component", output.ToString());
        Assert.Equal(CliApplication.UsageError, await cli.RunAsync(["scale", "orders"]));
        Assert.Equal(0, factory.Created);
    }

    [Fact]
    public async Task Stop_exposes_documented_Workload_selection_without_transport()
    {
        var factory = new FakeFactory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var cli = Create(factory, output, error, null);
        Assert.Equal(CliApplication.Success, await cli.RunAsync(["stop", "orders", "--component", "worker", "--workload", "main", "--help"]));
        Assert.Contains("--component", output.ToString());
        Assert.Contains("--workload", output.ToString());
        Assert.Equal(0, factory.Created);
        Assert.Equal("", error.ToString());
    }
    [Theory]
    [InlineData("--help")]
    [InlineData("manifest --help")]
    [InlineData("manifest revision --help")]
    [InlineData("manifest revision get --help")]
    public async Task Help_needs_no_endpoint_or_client(string command)
    {
        var factory = new FakeFactory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(CliApplication.Success, await Create(factory, output, error, null).RunAsync(command.Split(' ')));
        Assert.Contains("--help", output.ToString());
        Assert.Equal(0, factory.Created);
        Assert.Equal("", error.ToString());
    }

    [Theory]
    [InlineData("manifest validate")]
    [InlineData("manifest")]
    [InlineData("manifest revision")]
    [InlineData("manifest revision get id")]
    [InlineData("manifest revision get id invalid")]
    [InlineData("manifest revision get id 0")]
    [InlineData("manifest revision preview id 1")]
    [InlineData("manifest unknown")]
    public async Task Invalid_syntax_does_not_create_client(string command)
    {
        var factory = new FakeFactory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(CliApplication.UsageError, await Create(factory, output, error).RunAsync(command.Split(' ')));
        Assert.Equal(0, factory.Created);
        Assert.NotEqual("", error.ToString());
    }

    [Fact]
    public async Task Manifest_commands_preserve_rejected_outcomes_and_retire_database_preview()
    {
        var path = Path.Combine(Path.GetTempPath(), "haby-cli-" + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllTextAsync(path, "{}");
            var factory = new FakeFactory();
            using var output = new StringWriter();
            using var error = new StringWriter();
            var cli = Create(factory, output, error);
            Assert.Equal(CliApplication.Rejected, await cli.RunAsync(["manifest", "validate", path]));
            Assert.Equal("validate", factory.Client.Called);
            Assert.Equal(CliApplication.Rejected, await cli.RunAsync(["manifest", "import", path]));
            Assert.Equal("import", factory.Client.Called);
            Assert.Equal(CliApplication.Rejected, await cli.RunAsync(["manifest", "revision", "get", "record", "7"]));
            Assert.Equal("get", factory.Client.Called);
            Assert.Equal("record", factory.Client.GetRequest!.Reference.ApplicationRecordId);
            Assert.Equal(7, factory.Client.GetRequest.Reference.RevisionNumber);
            await File.WriteAllTextAsync(path, """{"preview":true,"environmentId":"test","providers":[{"alias":"main","instanceId":"local","configurationRevision":1,"implementationId":"database"}]}""");
            Assert.Equal(CliApplication.UsageError, await cli.RunAsync(["manifest", "revision", "preview", "record", "7", path]));
            Assert.Equal("get", factory.Client.Called);
            Assert.Equal(3, factory.Created);
            Assert.Contains("InvalidManifest", output.ToString());
            Assert.Contains("InvalidRequest", output.ToString());
            Assert.Contains("NotFound", output.ToString());
            Assert.DoesNotContain("RevisionNotFound", output.ToString());
            Assert.NotEmpty(error.ToString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Cancellation_reaches_client_and_rpc_error_is_redacted()
    {
        var factory = new FakeFactory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var cancellation = new CancellationTokenSource();
        var cli = Create(factory, output, error);
        Assert.Equal(CliApplication.Rejected, await cli.RunAsync(["manifest", "revision", "get", "record", "1"], cancellation.Token));
        Assert.True(factory.Client.ReceivedToken.CanBeCanceled);
        factory.Client.WaitForCancellation = true;
        var pending = cli.RunAsync(["manifest", "revision", "get", "record", "1"], cancellation.Token);
        cancellation.Cancel();
        Assert.Equal(CliApplication.TransportError, await pending);
        Assert.True(factory.Client.ReceivedToken.IsCancellationRequested);
        factory.Client.WaitForCancellation = false;
        factory.Client.ThrowRpc = true;
        Assert.Equal(CliApplication.TransportError, await cli.RunAsync(["manifest", "revision", "get", "record", "1"]));
        Assert.Contains("RPC failed: Unavailable", error.ToString());
        Assert.DoesNotContain("secret-server-detail", error.ToString());
    }

    [Fact]
    public async Task Success_and_local_file_failure_have_distinct_exit_codes()
    {
        var path = Path.Combine(Path.GetTempPath(), "haby-cli-" + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllTextAsync(path, "{}");
            var factory = new FakeFactory();
            factory.Client.ReturnSuccess = true;
            using var output = new StringWriter();
            using var error = new StringWriter();
            var cli = Create(factory, output, error);
            Assert.Equal(CliApplication.Success, await cli.RunAsync(["manifest", "validate", path]));
            Assert.Contains("Valid app 1", output.ToString());
            File.Delete(path);
            Assert.Equal(CliApplication.UsageError, await cli.RunAsync(["manifest", "validate", path]));
            Assert.DoesNotContain(path, error.ToString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Unset_server_outcome_is_a_safe_local_error()
    {
        var path = Path.Combine(Path.GetTempPath(), "haby-cli-" + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllTextAsync(path, "{}");
            var factory = new FakeFactory();
            factory.Client.ReturnUnsetOutcome = true;
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(CliApplication.UsageError,
                await Create(factory, output, error).RunAsync(["manifest", "validate", path]));
            Assert.Equal("", output.ToString());
            Assert.Contains("Operation failed", error.ToString());
            Assert.DoesNotContain(path, error.ToString());
            error.GetStringBuilder().Clear();
            Assert.Equal(CliApplication.UsageError,
                await Create(factory, output, error).RunAsync(["manifest", "validate", path, "-o", "json"]));
            Assert.Equal("", output.ToString());
            Assert.Contains("Operation failed", error.ToString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task File_reads_observe_cancellation()
    {
        var path = Path.Combine(Path.GetTempPath(), "haby-cli-" + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllTextAsync(path, "{}");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => CliApplication.ReadEnvelopeAsync(path, cancellation.Token));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Invalid_endpoint_is_usage_error_without_client()
    {
        var factory = new FakeFactory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(CliApplication.UsageError,
            await Create(factory, output, error, "http://remote.example").RunAsync(["manifest", "revision", "get", "id", "1"]));
        Assert.Equal(0, factory.Created);
        Assert.Contains("loopback", error.ToString());
    }

    [Theory]
    [InlineData("-o nope manifest revision get id 1")]
    [InlineData("manifest -o nope revision get id 1")]
    [InlineData("manifest revision get id 1 --output nope")]
    public async Task Unsupported_output_fails_before_config_or_client(string command)
    {
        var factory = new FakeFactory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var cli = Create(factory, output, error, null);
        Assert.Equal(2, await cli.RunAsync(command.Split(' ')));
        Assert.Equal("", output.ToString());
        Assert.NotEqual("", error.ToString());
        Assert.Equal(0, factory.Created);
    }

    [Theory]
    [InlineData("-o json manifest revision get record 1")]
    [InlineData("manifest -o json revision get record 1")]
    [InlineData("manifest revision get record 1 --output json")]
    public async Task Json_option_is_recursive_and_emits_one_envelope(string command)
    {
        var factory = new FakeFactory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await Create(factory, output, error).RunAsync(command.Split(' ')));
        using var document = JsonDocument.Parse(output.ToString());
        Assert.Equal("manifest revision get", document.RootElement.GetProperty("command").GetString());
        Assert.Equal("notFound", document.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("", error.ToString());
        Assert.Equal(1, factory.Created);
    }

    [Fact]
    public async Task Json_transport_and_local_failures_keep_stdout_empty_and_redact_details()
    {
        var factory = new FakeFactory();
        factory.Client.ThrowRpc = true;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var cli = Create(factory, output, error);
        Assert.Equal(3, await cli.RunAsync(["manifest", "revision", "get", "record", "1", "-o", "json"]));
        Assert.Equal("", output.ToString());
        Assert.DoesNotContain("secret-server-detail", error.ToString());
        Assert.Equal(2, await cli.RunAsync(["manifest", "revision", "get", "record", "0", "-o", "json"]));
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public async Task Version_stays_human_readable_with_json_option_and_missing_config()
    {
        var factory = new FakeFactory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, await Create(factory, output, error, null).RunAsync(
            ["--version", "--config", "missing.yaml", "-o", "json"]));
        Assert.Equal(0, factory.Created);
        Assert.Equal(typeof(CliApplication).Assembly.GetName().Version!.ToString(), output.ToString().Trim());
        Assert.Equal("", error.ToString());
    }

    [Fact]
    public async Task Every_result_command_routes_success_and_rejection_through_json_mode()
    {
        var path = Path.Combine(Path.GetTempPath(), "haby-json-routing-" + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllTextAsync(path, "{}");
            var factory = new FakeFactory();
            using var output = new StringWriter();
            using var error = new StringWriter();
            var cli = Create(factory, output, error);

            async Task Verify(string[] args, int exit, string command, string outcome)
            {
                output.GetStringBuilder().Clear();
                Assert.Equal(exit, await cli.RunAsync(args));
                var json = output.ToString();
                Assert.Equal(1, json.Count(character => character == '\n'));
                using var document = JsonDocument.Parse(json);
                Assert.Equal(command, document.RootElement.GetProperty("command").GetString());
                Assert.Equal(outcome, document.RootElement.GetProperty("outcome").GetString());
                Assert.Equal(5, document.RootElement.EnumerateObject().Count());
                Assert.Equal("", error.ToString());
            }

            factory.Client.ValidateResult = new ValidateReply
            {
                Valid = new ValidManifest
                { ApplicationId = "app", ApplicationVersion = "v1", Warnings = new DiagnosticReport() }
            };
            await Verify(["manifest", "validate", path, "-o", "json"], 0, "manifest validate", "valid");
            factory.Client.ValidateResult = new ValidateReply
            {
                InvalidManifest = new InvalidManifest
                { Report = new DiagnosticReport() }
            };
            await Verify(["manifest", "validate", path, "-o", "json"], 1, "manifest validate", "invalidManifest");

            factory.Client.ImportResult = new ImportReply
            {
                Created = new ImportAccepted
                { Revision = new RevisionSummary { Reference = new RevisionReference(), HistoricalWarnings = new DiagnosticReport() } }
            };
            await Verify(["manifest", "import", path, "-o", "json"], 0, "manifest import", "created");
            factory.Client.ImportResult = new ImportReply
            {
                InvalidRequest = new InvalidRequest
                { Report = new DiagnosticReport() }
            };
            await Verify(["manifest", "import", path, "-o", "json"], 1, "manifest import", "invalidRequest");

            factory.Client.GetResult = new GetRevisionReply
            {
                Found = new RevisionSummary
                { Reference = new RevisionReference(), HistoricalWarnings = new DiagnosticReport() }
            };
            await Verify(["manifest", "revision", "get", "record", "1", "-o", "json"],
                0, "manifest revision get", "found");
            factory.Client.GetResult = new GetRevisionReply
            {
                NotFound = new RevisionReference
                { ApplicationRecordId = "record", RevisionNumber = 1 }
            };
            await Verify(["manifest", "revision", "get", "record", "1", "-o", "json"],
                1, "manifest revision get", "notFound");

            await Verify(["config", "view", "-o", "json"], 0, "config view", "ok");
            await Verify(["config", "current-context", "-o", "json"], 0, "config current-context", "ok");
        }
        finally { File.Delete(path); }
    }
}
