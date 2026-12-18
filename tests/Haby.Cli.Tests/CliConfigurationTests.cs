using Haby.Operator.Contracts;
using Xunit;

namespace Haby.Cli.Tests;

public sealed class CliConfigurationTests
{
    private const string Valid = """
        formatVersion: 1
        currentContext: first
        instances:
          first:
            endpoint: http://127.0.0.1:7001
          second:
            endpoint: http://127.0.0.1:7002
        contexts:
          first:
            instance: first
            environmentId: dev-one
          second:
            instance: second
            environmentId: dev-two
        """;

    private sealed class Paths(string? selected, string fallback) : IConfigEnvironment
    {
        public string? GetConfigPath() => selected;
        public string GetDefaultPath() => fallback;
    }

    private sealed class Endpoint(string? address) : IEndpointSource
    {
        public string? GetAddress() => address;
        public string? GetSkipTlsValidation() => null;
    }

    private sealed class Factory : IRegistryClientFactory
    {
        public List<Uri> Addresses { get; } = [];
        public IRegistryClient Create(Uri address, bool skipTlsValidation, string? credential = null)
        {
            Addresses.Add(address);
            return new Client();
        }
    }

    private sealed class Client : IRegistryClient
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
        public Task<PreviewReconfigureReply> PreviewReconfigureAsync(PreviewReconfigureRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProfileAssignmentReply> ApplyProfileAssignmentAsync(ApplyProfileAssignmentRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProfileReply> GetProfileRevisionAsync(ProfileRevisionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ProviderConnectionStatusReply> GetProviderConnectionStatusAsync(ProviderConnectionStatusRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderAccessReply> CheckProviderAsync(CheckProviderRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderAccessReply> GetProviderAliasAsync(GetProviderAliasRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderAccessReply> SetProviderAliasAsync(SetProviderAliasRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderReply> ApplyProviderAsync(ApplyProviderRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderReply> GetProviderAsync(GetProviderRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ListProvidersReply> ListProvidersAsync(ListProvidersRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SecretReply> CreateSecretAsync(CreateSecretRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SecretReply> GetSecretAsync(GetSecretRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ListSecretsReply> ListSecretsAsync(ListSecretsRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<GetRevisionReply> GetRevisionAsync(GetRevisionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new GetRevisionReply { NotFound = request.Reference.Clone() });
        public Task<ValidateReply> ValidateAsync(EnvelopeRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<ImportReply> ImportAsync(EnvelopeRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
        public Task<PreviewDatabaseReply> PreviewDatabaseAsync(PreviewDatabaseRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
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
        public Task<RecoveryReply> InspectOperationRecoveryAsync(OperationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RecoveryReply> AssignExistingOperationAsync(AssignExistingOperationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProvisionRecoveryReply> InspectProvisionRecoveryAsync(OperationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProvisionRecoveryReply> AcceptProvisionRecoveryAsync(ProvisionRecoveryDecisionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProvisionRecoveryReply> AuthorizeProvisionRetryAsync(ProvisionRecoveryDecisionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<EnvironmentReply> CreateEnvironmentAsync(EnvironmentNameRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<EnvironmentReply> GetEnvironmentAsync(EnvironmentNameRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ListEnvironmentsReply> ListEnvironmentsAsync(ListEnvironmentsRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public void Dispose() { }
    }

    [Theory]
    [InlineData("formatVersion: 1\nformatVersion: 1\ninstances: {}\ncontexts: {}")]
    [InlineData("formatVersion: 1\nunknown: hidden\ninstances: {}\ncontexts: {}")]
    [InlineData("formatVersion: 1\ninstances: &saved {}\ncontexts: *saved")]
    [InlineData("formatVersion: 1\ninstances: {}\ncontexts: { <<: {} }")]
    [InlineData("formatVersion: 1\ninstances: !custom {}\ncontexts: {}")]
    [InlineData("formatVersion: 1\ninstances: {}\ncontexts: {}\n---\nformatVersion: 1")]
    [InlineData("formatVersion: true\ninstances: {}\ncontexts: {}")]
    [InlineData("formatVersion: 1\ninstances: []\ncontexts: {}")]
    [InlineData("formatVersion: 1\ncurrentContext: absent\ninstances: {}\ncontexts: {}")]
    [InlineData("formatVersion: 1\ninstances: {}\ncontexts: {bad: {instance: absent, environmentId: dev}}")]
    [InlineData("formatVersion: 1\ninstances: {bad: {endpoint: http://remote.example}}\ncontexts: {}")]
    [InlineData("formatVersion: 1\ninstances: {bad: {endpoint: http://localhost:1, extra: secret}}\ncontexts: {}")]
    [InlineData("formatVersion: 1\ninstances: {}\ncontexts: {bad: {instance: true, environmentId: dev}}")]
    [InlineData("formatVersion: 1\ninstances: {}\ncontexts: {bad: {instance: 42, environmentId: dev}}")]
    [InlineData("formatVersion: 1\ninstances: {x: {endpoint: http://localhost:1}}\ncontexts: {x: {instance: x, environmentId: [nested]}}")]
    public void Rejects_invalid_shape_without_echoing_values(string yaml)
    {
        var error = Assert.Throws<InvalidDataException>(() => CliConfigurationService.Parse(yaml));
        Assert.Equal("Invalid CLI configuration.", error.Message);
    }

    [Fact]
    public void Rejects_excessive_nesting_before_building_representation()
    {
        var yaml = "formatVersion: 1\ninstances: " + new string('[', 9) + "x" + new string(']', 9) + "\ncontexts: {}";
        Assert.Throws<InvalidDataException>(() => CliConfigurationService.Parse(yaml));
    }

    [Fact]
    public async Task Bounded_file_rejects_bad_encoding_oversize_and_cancellation()
    {
        var file = Path.GetTempFileName();
        try
        {
            var service = new CliConfigurationService(new Paths(null, file));
            await File.WriteAllBytesAsync(file, [0xC3, 0x28]);
            await Assert.ThrowsAsync<InvalidDataException>(() => service.LoadAsync(file, default));
            await File.WriteAllBytesAsync(file, new byte[CliConfigurationService.MaxBytes + 1]);
            await Assert.ThrowsAsync<InvalidDataException>(() => service.LoadAsync(file, default));
            await File.WriteAllTextAsync(file, Valid);
            using var source = new CancellationTokenSource();
            source.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.LoadAsync(file, source.Token));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Path_and_context_precedence_are_deterministic_and_offline_commands_are_safe()
    {
        var folder = Path.Combine(Path.GetTempPath(), "haby-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var defaultPath = Path.Combine(folder, "default.yaml");
        var envPath = Path.Combine(folder, "env.yaml");
        var overridePath = Path.Combine(folder, "override.yaml");
        try
        {
            await File.WriteAllTextAsync(defaultPath, Valid.Replace("7001", "7101"));
            await File.WriteAllTextAsync(envPath, Valid.Replace("7001", "7201"));
            await File.WriteAllTextAsync(overridePath, Valid);
            var factory = new Factory();
            using var output = new StringWriter();
            using var error = new StringWriter();
            var command = new CliApplication(new Endpoint("http://localhost:7999"), factory, output, error,
                configEnvironment: new Paths(envPath, defaultPath));
            Assert.Equal(0, await command.RunAsync(["config", "view", "--config", overridePath]));
            Assert.Contains("first: http://127.0.0.1:7001", output.ToString());
            Assert.Empty(factory.Addresses);
            output.GetStringBuilder().Clear();
            Assert.Equal(0, await command.RunAsync(["config", "current-context", "--context", "second"]));
            Assert.Equal("second" + Environment.NewLine, output.ToString());
            Assert.Equal(1, await command.RunAsync(["manifest", "revision", "get", "record", "1"]));
            Assert.Equal(7201, factory.Addresses.Last().Port);
            Assert.Equal(1, await command.RunAsync(["manifest", "revision", "get", "record", "1", "--context", "second"]));
            Assert.Equal(7002, factory.Addresses.Last().Port);
            Assert.Equal(1, await command.RunAsync(["manifest", "revision", "get", "record", "1", "--config", overridePath]));
            Assert.Equal(7001, factory.Addresses.Last().Port);
            Assert.Equal(3, factory.Addresses.Count);
            Assert.Equal(2, await command.RunAsync(["manifest", "revision", "get", "record", "1", "--context", "absent"]));
            Assert.Equal(3, factory.Addresses.Count);
            Assert.Contains("Invalid CLI configuration.", error.ToString());
            Assert.Equal(2, await command.RunAsync(["config", "view", "--config", Path.Combine(folder, "missing.yaml")]));
            Assert.DoesNotContain(folder, error.ToString());

            var defaultFactory = new Factory();
            var defaultCommand = new CliApplication(new Endpoint("http://localhost:7999"), defaultFactory,
                output, error, configEnvironment: new Paths(null, defaultPath));
            Assert.Equal(1, await defaultCommand.RunAsync(["manifest", "revision", "get", "record", "1"]));
            Assert.Equal(7101, defaultFactory.Addresses.Single().Port);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task Missing_default_uses_legacy_endpoint_and_help_ignores_bad_config()
    {
        var folder = Path.Combine(Path.GetTempPath(), "haby-config-" + Guid.NewGuid().ToString("N"));
        var factory = new Factory();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var cli = new CliApplication(new Endpoint("http://localhost:7999"), factory, output, error,
            configEnvironment: new Paths(null, Path.Combine(folder, "missing.yaml")));
        Assert.Equal(1, await cli.RunAsync(["manifest", "revision", "get", "record", "1"]));
        Assert.Equal(7999, factory.Addresses.Single().Port);
        Assert.Equal(0, await cli.RunAsync(["--help", "--config", Path.Combine(folder, "missing.yaml")]));
        Assert.Equal(0, await cli.RunAsync(["--version", "--config", Path.Combine(folder, "missing.yaml")]));
        Assert.Single(factory.Addresses);
    }
}
