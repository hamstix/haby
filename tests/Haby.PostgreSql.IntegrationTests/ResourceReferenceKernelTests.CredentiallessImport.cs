using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ResourceReferenceKernelTests
{
    private static readonly ProviderAdapterKey CredentiallessProvider =
        new("credential-sample/v1", "credential-sample.configuration/v1", "credential-sample.impl/v1");

    [Fact]
    public Task Public_credentialless_import_keeps_exact_request_and_observes_existing_state_after_restart() =>
        CredentiallessImportAsync();

    [Fact]
    public Task Direct_credentialless_Plan_cannot_observe_after_current_SystemAccess_revocation() =>
        CredentiallessImportAsync(revokeBeforeExecute: true);

    private async Task CredentiallessImportAsync(bool revokeBeforeExecute = false)
    {
        var catalog = await CreateDatabaseAsync("credentialless_catalog_");
        var external = await CreateDatabaseAsync("credentialless_source_");
        await using (var setup = new NpgsqlConnection(external))
        {
            await setup.OpenAsync();
            await using var sql = new NpgsqlCommand("CREATE TABLE sample_owned (value integer NOT NULL); INSERT INTO sample_owned VALUES (42)", setup);
            await sql.ExecuteNonQueryAsync();
        }

        var sourceConnection = new NpgsqlConnectionStringBuilder(external);
        var bytes = Encoding.UTF8.GetBytes(sourceConnection.Password!);
        sourceConnection.Password = null;
        var boundary = new Boundary
        {
            CredentiallessAction = new(
            new(Type, CredentiallessProvider) { Mode = ResourceAcquisitionMode.Reference }, OperationContractId.Create("test.verify/v1"))
        };
        var providerRevision = ProviderConfigurationRevisionNumber.Create(1);
        var args = new[] { "--Haby:PostgreSql:ConnectionString=" + catalog, "--Haby:Tls:Enabled=false", "--Haby:Port=0" };
        SecretRef? system = null;
        EnvironmentRecordId? scope = null;
        ProviderInstanceId? instance = null;
        string? existing = null;
        var preparations = 0;
        var verified = 0;

        async Task<string?> Observe(ISharedCredentialSystemAccess access, EnvironmentRecordId environment,
            ProviderInstanceId provider, ProviderConfigurationRevisionNumber revision, CancellationToken token)
        {
            if (environment != scope || system is null || provider != instance || revision != providerRevision) return null;
            using var material = await access.ResolveAsync(new(environment, provider, revision, "credential", SharedCredentialUse.SystemAccess, system),
                128, token);
            return material is null ? null : await Snapshot(material, token);
        }

        async Task<string?> Snapshot(SecretMaterial material, CancellationToken token)
        {
            var password = material.CopyBytes();
            try
            {
                var connection = new NpgsqlConnectionStringBuilder(sourceConnection.ConnectionString) { Password = Encoding.UTF8.GetString(password) };
                await using var db = new NpgsqlConnection(connection.ConnectionString);
                await db.OpenAsync(token);
                await using var sql = new NpgsqlCommand("""
                    SELECT c.oid::text || ':' || c.relowner::text || ':' || COALESCE(c.relacl::text, '') || ':' || t.value::text
                    FROM pg_class c CROSS JOIN sample_owned t WHERE c.oid = 'sample_owned'::regclass
                    """, db);
                return (string?)await sql.ExecuteScalarAsync(token);
            }
            finally { CryptographicOperations.ZeroMemory(password); }
        }

        void Compose(IServiceCollection services)
        {
            services.AddSingleton(new ResourceTypeDefinition(Type, """{"type":"object","additionalProperties":false}"""));
            var codec = new OperatorProviderAccessTests.SharedSampleCodec();
            services.AddSingleton<IProviderConfigurationCodec>(codec);
            services.AddSingleton<IProviderDeclarationAdapter>(new OperatorProviderAccessTests.SharedSampleAdapter(codec));
            services.AddSingleton<IProviderPreflightHandler>(sp => new CredentiallessPreflight(codec, async (context, token) =>
            {
                var observed = await Observe(sp.GetRequiredService<ISharedCredentialSystemAccess>(), context.Environment, context.Provider, context.Revision, token);
                return observed is not null && observed == existing;
            }));
            services.AddSingleton<IResourceAcquisitionPreparer>(sp => new CredentiallessPreparer(async (request, token) =>
            {
                if (instance is null) return null;
                var observed = await Observe(sp.GetRequiredService<ISharedCredentialSystemAccess>(), request.Environment, instance, providerRevision, token);
                if (observed is null || observed != existing) return null;
                preparations++;
                return Fingerprint(observed);
            }));
            Handler HandlerFor(IServiceProvider p) => new(ResourceAcquisitionMode.Reference,
                p.GetRequiredService<IDurableOperationJournal>(), p.GetRequiredService<IExternalOperationOutputs>(),
                p.GetRequiredService<IResourceObservationAcceptance>(), p.GetRequiredService<IProviderConfigurationStore>(), boundary);
            services.AddSingleton<IDurableActionAdmissionHandler>(HandlerFor);
            services.AddSingleton<IDurableActionHandler>(HandlerFor);
            services.AddSingleton<IExternalOperationOutputContract>(new Evidence(ResourceAcquisitionMode.Reference, action: boundary.CredentiallessAction));
        }

        DurableCommitSummary commit;
        string executionId;
        string credential;
        try
        {
            await using var host = OperatorHostApplication.Build(args, Compose);
            await host.Services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            credential = OperatorTestCredentials.Credential(host.Urls.Single());
            var env = await client.CreateEnvironmentAsync(new() { Name = "pilot" });
            Assert.Equal(EnvironmentStatus.Created, env.Status);
            scope = EnvironmentRecordId.Parse(env.Environment.RecordId);
            var access = host.Services.GetRequiredService<ISharedCredentialSystemAccess>();
            var systemSecret = await client.CreateSecretAsync(new()
            {
                Environment = "pilot",
                Name = "system-access",
                Purpose = "SharedApplicationCredential",
                RequestId = Guid.NewGuid().ToString("D"),
                Material = ByteString.CopyFrom(bytes)
            });
            Assert.Equal(SecretStatus.Created, systemSecret.Status);
            system = new(SecretId.Parse(systemSecret.Secret.SecretId), SecretVersionId.Parse(systemSecret.Secret.Versions.Single().VersionId));
            using (var material = new SecretMaterial(bytes)) existing = await Snapshot(material, default);
            Assert.NotNull(existing);
            var declared = await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8("""
                {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"sample","environment":"pilot"},"spec":{
                "revision":1,"providerKind":"credential-sample/v1","configurationContract":"credential-sample.configuration/v1",
                "implementationId":"credential-sample.impl/v1","properties":{"Target":"verified-test-service","ImplementationId":"unused"},
                "secretRefs":{"credential":{"secretName":"system-access","version":1}}}}
                """) });
            Assert.Equal(ProviderStatus.Created, declared.Status);
            instance = ProviderInstanceId.Parse(declared.Provider.InstanceId);
            Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(new()
            { Environment = "pilot", Alias = "sample.primary", ExpectedAbsent = true, Target = new() { Name = "sample", Revision = 1 } })).Status);
            boundary.CredentiallessObservation = async (operation, token) =>
            {
                var observed = await Observe(access, operation.Environment, operation.ProviderInstance, operation.ConfigurationRevision, token);
                if (observed is null || observed != existing ||
                    Decode(operation.Node.Input)?.PhysicalFingerprint != Fingerprint(observed)) return false;
                verified++;
                return true;
            };
            var imported = await client.ImportAsync(new()
            {
                OriginalEnvelope = ByteString.CopyFromUtf8("""
                    {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"credentialless"},
                    "spec":{"resources":{"referenced":{"type":"test.capability/v1","providerRef":"sample.primary","properties":{}}}}}}
                    """)
            });
            Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
            var request = new CreatePlanRequest
            {
                EnvironmentId = "pilot",
                Reference = imported.Created.Revision.Reference,
                Precondition = PlanningPrecondition.ExpectedAbsence,
                Acquisitions = new()
                {
                    ReferenceGroups = { new PlanAcquisitionGroup
                {
                    Resources = { Referenced.Value }, Credentialless = true,
                    Input = new() { Format = CredentiallessPreparer.Format, Json = Payload("sample-owned").Json }
                } }
                }
            };
            var supplied = request.Clone(); supplied.Acquisitions.ProtectedInputs.Add(new PlanProtectedInput { Name = "unused", Material = ByteString.CopyFromUtf8("must-not-stage") });
            Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(supplied)).Status);
            var absent = request.Clone(); absent.Acquisitions.ReferenceGroups[0].ClearCredentialMode();
            Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(absent)).Status);
            var unsupported = request.Clone(); unsupported.Acquisitions.ReferenceGroups[0].Input.Format = "test.unsupported/v1";
            Assert.Equal(PlanningStatus.ReferenceNotSupported, (await client.CreatePlanAsync(unsupported)).Status);
            var other = await client.CreateEnvironmentAsync(new() { Name = "other" });
            Assert.Equal(EnvironmentStatus.Created, other.Status);
            var unbound = request.Clone(); unbound.EnvironmentId = "other";
            Assert.Equal(PlanningStatus.PlanInputUnavailable, (await client.CreatePlanAsync(unbound)).Status);
            Assert.Equal(0, preparations);
            var planned = await client.CreatePlanAsync(request);
            Assert.Equal(PlanningStatus.Planned, planned.Status);
            var plan = new PlanRequest { PlanId = planned.Plan.PlanId };
            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(plan)).Status);
            var accepted = await client.CommitPlanAsync(plan);
            Assert.Equal(CommitStatus.Committed, accepted.Status);
            commit = accepted.Commit;
            if (revokeBeforeExecute)
            {
                var revoked = await client.RevokeSharedCredentialUseAsync(new()
                {
                    Environment = "pilot", ProviderInstanceId = instance.ToString(), Revision = 1, Slot = "credential",
                    Use = "SystemAccess", SecretId = system.SecretId.ToString(), SecretVersionId = system.SecretVersionId.ToString()
                });
                Assert.Equal("Revoked", revoked.Status);
            }
            var executed = await client.ExecuteGenerationAsync(new()
            { DeploymentId = commit.DeploymentId, Generation = commit.Generation });
            if (revokeBeforeExecute)
            {
                Assert.NotEqual(GenerationExecutionStatus.Succeeded, executed.Status);
                Assert.Equal(0, verified);
                await using var stopped = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                Assert.Null((await stopped.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                Assert.Empty(await stopped.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
                Assert.Empty(await stopped.ProtectedApplicationCredentials.AsNoTracking().Select(x => x.Id).ToArrayAsync());
                return;
            }
            Assert.Equal(GenerationExecutionStatus.Succeeded, executed.Status);
            executionId = executed.ExecutionId;
            Assert.Equal(1, verified);
            Assert.Equal(existing, await Observe(access, scope, instance, providerRevision, default));
            await host.StopAsync();
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }

        await using var restarted = OperatorHostApplication.Build(args, Compose);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var fresh = GrpcChannel.ForAddress(restarted.Urls.Single());
        var replay = OperatorTestCredentials.Client(fresh, credential);
        var acceptedAgain = await replay.CommitPlanAsync(new PlanRequest { PlanId = commit.PlanId });
        Assert.Equal(CommitStatus.Committed, acceptedAgain.Status);
        Assert.Equal(commit, acceptedAgain.Commit);
        var repeated = await replay.ExecuteGenerationAsync(new() { DeploymentId = commit.DeploymentId, Generation = commit.Generation });
        Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, repeated.Status);
        Assert.Equal(executionId, repeated.ExecutionId);
        Assert.Equal(commit.Generation, repeated.Progress.AppliedGeneration);
        Assert.Equal(1, preparations);
        Assert.Equal(1, verified);
        await using var verify = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();

        var group = Assert.Single(await verify.DirectPlanImportGroups.AsNoTracking().ToArrayAsync());
        Assert.Equal(CredentiallessPreparer.Format, group.CredentiallessFormat);
        Assert.Null(group.CredentialResource);
        Assert.Contains(Fingerprint(existing!), group.Input, StringComparison.Ordinal);
        Assert.Single(await verify.Secrets.AsNoTracking().ToArrayAsync()); // Only the independently arranged SystemAccess secret.
        Assert.Empty(await verify.ProtectedApplicationCredentials.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.ProtectedCredentialOwners.AsNoTracking().ToArrayAsync());
        Assert.Single(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
        var management = await verify.ResourceManagement.AsNoTracking().SingleAsync();
        Assert.Equal(ResourceOrigin.Referenced, management.Origin);
        Assert.Equal(ResourceLifecycleAuthority.ConsumptionOnly, management.Authority);
    }

    private sealed class CredentiallessPreflight(OperatorProviderAccessTests.SharedSampleCodec codec,
        Func<ProviderPreflightContext, CancellationToken, Task<bool>> observe) : ProviderPreflightHandler<CredentialSampleConfiguration>(codec)
    {
        public override IReadOnlyList<ProviderAdapterKey> Keys { get; } = [CredentiallessProvider];

        public override async ValueTask<ProviderPreflightResult> CheckTypedAsync(ProviderPreflightContext context,
            CredentialSampleConfiguration configuration, CancellationToken token) =>
            new(configuration.Target == "verified-test-service" && await observe(context, token)
                ? ProviderPreflightOutcome.Ready : ProviderPreflightOutcome.ConfigurationUnavailable);
    }

    private static string Fingerprint(string observed) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(observed)));

    private sealed class CredentiallessPreparer(Func<ResourceAcquisitionPreparationRequest, CancellationToken, Task<string?>> observe) : IResourceAcquisitionPreparer
    {
        internal const string Format = "test.credentialless-import/v1";
        public string InputFormat => Format;
        public bool SupportsCredentialless => true;
        public async ValueTask<ResourceAcquisitionPreparationResult> PrepareAsync(ResourceAcquisitionPreparationRequest request,
            IReadOnlyDictionary<ManifestLocalId, NormalizedResource> resources, CancellationToken token)
        {
            var input = new DurableActionPayload("test.capability-input/v1", request.Input.Json);
            if (!resources.ContainsKey(Referenced) || Decode(input) is not { Identity: "sample-owned", PhysicalFingerprint: null })
                return new(ResourceAcquisitionPreparationStatus.InvalidInput);
            var fingerprint = await observe(request, token);
            if (fingerprint is null) return new(ResourceAcquisitionPreparationStatus.SecretUnavailable);
            return new(ResourceAcquisitionPreparationStatus.Prepared, new(request.RequestId, request.Environment, request.Revision,
                null, new([new(Referenced, Payload("sample-owned", physicalFingerprint: fingerprint))]))
            { Credentialless = true });
        }
    }
}
