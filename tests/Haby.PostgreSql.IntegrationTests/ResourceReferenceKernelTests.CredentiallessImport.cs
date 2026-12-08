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
using ImportStatus = Haby.Operator.Contracts.ResourceImportRequestStatus;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ResourceReferenceKernelTests
{
    private static readonly ProviderAdapterKey CredentiallessProvider =
        new("credential-sample/v1", "credential-sample.configuration/v1", "credential-sample.impl/v1");

    [Fact]
    public async Task Public_credentialless_import_keeps_exact_request_and_observes_existing_state_after_restart()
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
            new(Type, CredentiallessProvider) { Mode = ResourceAcquisitionMode.ImportUseAndRetain }, OperationContractId.Create("test.verify/v1"))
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
            services.AddSingleton<IResourceImportPreparer>(sp => new CredentiallessPreparer(async (request, token) =>
            {
                if (instance is null) return null;
                var observed = await Observe(sp.GetRequiredService<ISharedCredentialSystemAccess>(), request.Environment, instance, providerRevision, token);
                if (observed is null || observed != existing) return null;
                preparations++;
                return Fingerprint(observed);
            }));
            Handler HandlerFor(IServiceProvider p) => new(ResourceAcquisitionMode.ImportUseAndRetain,
                p.GetRequiredService<IDurableOperationJournal>(), p.GetRequiredService<IExternalOperationOutputs>(),
                p.GetRequiredService<IResourceObservationAcceptance>(), p.GetRequiredService<IProviderConfigurationStore>(), boundary);
            services.AddSingleton<IDurableActionAdmissionHandler>(HandlerFor);
            services.AddSingleton<IDurableActionHandler>(HandlerFor);
            services.AddSingleton<IExternalOperationOutputContract>(new Evidence(ResourceAcquisitionMode.ImportUseAndRetain, action: boundary.CredentiallessAction));
        }

        CreateResourceImportChangeSetRequest request;
        CreateChangeSetRequest linked;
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
            request = new()
            {
                RequestId = Guid.NewGuid().ToString("D"),
                EnvironmentRecordId = env.Environment.RecordId,
                Reference = imported.Created.Revision.Reference,
                InputFormat = CredentiallessPreparer.Format,
                InputJson = ByteString.CopyFromUtf8(Payload("sample-owned").Json),
                Credentialless = true
            };
            var supplied = request.Clone(); supplied.CredentialMaterial = ByteString.CopyFromUtf8("must-not-stage");
            Assert.Equal(ImportStatus.InvalidInput, (await client.StageResourceImportAsync(supplied)).Status);
            var absent = request.Clone(); absent.Credentialless = false;
            Assert.Equal(ImportStatus.InvalidInput, (await client.StageResourceImportAsync(absent)).Status);
            var unsupported = request.Clone(); unsupported.InputFormat = "test.unsupported/v1";
            Assert.Equal(ImportStatus.ImportNotSupported, (await client.StageResourceImportAsync(unsupported)).Status);
            var other = await client.CreateEnvironmentAsync(new() { Name = "other" });
            Assert.Equal(EnvironmentStatus.Created, other.Status);
            var unbound = request.Clone(); unbound.EnvironmentRecordId = other.Environment.RecordId;
            Assert.Equal(ImportStatus.SecretUnavailable, (await client.StageResourceImportAsync(unbound)).Status);
            Assert.Equal(ImportStatus.NotFound, (await client.GetResourceImportRequestAsync(new() { RequestId = request.RequestId })).Status);
            Assert.Equal(0, preparations);
            var staged = await client.StageResourceImportAsync(request);
            Assert.Equal(ImportStatus.Pending, staged.Status);
            Assert.True(staged.Request.Credentialless);
            Assert.Empty(staged.Request.CredentialResourceId);
            linked = new()
            {
                EnvironmentId = "pilot",
                Reference = request.Reference,
                Precondition = PlanningPrecondition.ExpectedAbsence,
                Acquisitions = new()
            };
            linked.Acquisitions.Resources.Add(new ResourceAcquisitionMember
            { Resource = Referenced.Value, Mode = AcquisitionMode.ImportUseAndRetain, ImportRequestId = request.RequestId });
            var foreign = linked.Clone(); foreign.EnvironmentId = "other";
            Assert.Equal(PlanningStatus.ImportNotSupported, (await client.CreateChangeSetAsync(foreign)).Status);
            var change = await client.CreateChangeSetAsync(linked);
            Assert.Equal(PlanningStatus.Created, change.Status);
            var plan = await client.CreatePlanAsync(new() { ChangeSetId = change.ChangeSet.ChangeSetId });
            Assert.Equal(PlanningStatus.Planned, plan.Status);
            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId })).Status);
            var accepted = await client.CommitDesiredStateAsync(new() { ChangeSetId = change.ChangeSet.ChangeSetId, PlanId = plan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, accepted.Status);
            commit = accepted.Commit;
            var executed = await client.ExecuteGenerationAsync(new()
            { DeploymentId = commit.DeploymentId, Generation = commit.Generation });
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
        var lookup = await replay.GetResourceImportRequestAsync(new() { RequestId = request.RequestId });
        Assert.Equal(ImportStatus.Created, lookup.Status);
        Assert.True(lookup.Request.Credentialless);
        Assert.Empty(lookup.Request.CredentialResourceId);
        Assert.Equal(commit.ChangeSetId, lookup.Request.ChangeSetId);
        var changed = request.Clone(); changed.InputJson = ByteString.CopyFromUtf8(Payload("different").Json);
        Assert.Equal(ImportStatus.Conflict, (await replay.StageResourceImportAsync(changed)).Status);
        Assert.Equal(ImportStatus.Created, (await replay.StageResourceImportAsync(request)).Status);
        Assert.Equal(commit.ChangeSetId, (await replay.CreateChangeSetAsync(linked)).ChangeSet.ChangeSetId);
        var repeated = await replay.ExecuteGenerationAsync(new() { DeploymentId = commit.DeploymentId, Generation = commit.Generation });
        Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, repeated.Status);
        Assert.Equal(executionId, repeated.ExecutionId);
        Assert.Equal(commit.Generation, repeated.Progress.AppliedGeneration);
        Assert.Equal(1, preparations);
        Assert.Equal(1, verified);
        await using var verify = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var row = await verify.OperatorImportRequestRecords.AsNoTracking().SingleAsync();
        Assert.True(row.Credentialless);
        Assert.Equal(CredentiallessPreparer.Format, row.CredentiallessInputFormat);
        Assert.Null(row.CredentialResource);
        Assert.Null(row.StagedCredential);
        Assert.Single(await verify.Secrets.AsNoTracking().ToArrayAsync()); // Only the independently arranged SystemAccess secret.
        Assert.Empty(await verify.ProtectedApplicationCredentials.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.ProtectedCredentialOwners.AsNoTracking().ToArrayAsync());
        Assert.Single(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
        Assert.Contains(Fingerprint(existing!), row.Input, StringComparison.Ordinal);
        var management = await verify.ResourceManagement.AsNoTracking().SingleAsync();
        Assert.Equal(ResourceOrigin.Imported, management.Origin);
        Assert.Equal(ResourceLifecycleAuthority.UseAndRetain, management.Authority);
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

    private sealed class CredentiallessPreparer(Func<ResourceImportPreparationRequest, CancellationToken, Task<string?>> observe) : IResourceImportPreparer
    {
        internal const string Format = "test.credentialless-import/v1";
        public string InputFormat => Format;
        public bool SupportsCredentialless => true;
        public bool MatchesPreparedRequest(ResourceImportPreparationRequest request, OperatorImportRequestBinding binding) =>
            Decode(binding.Input.Resources.Single().Input) is { PhysicalFingerprint: not null } prepared &&
            request.Input.Json == Payload(prepared.Identity).Json;
        public async ValueTask<ResourceImportPreparationResult> PrepareAsync(ResourceImportPreparationRequest request,
            NormalizedManifestSpec spec, CancellationToken token)
        {
            var input = new DurableActionPayload("test.capability-input/v1", request.Input.Json);
            if (!spec.Resources.ContainsKey(Referenced) || Decode(input) is not { Identity: "sample-owned", PhysicalFingerprint: null })
                return new(ResourceImportPreparationStatus.InvalidInput);
            var fingerprint = await observe(request, token);
            if (fingerprint is null) return new(ResourceImportPreparationStatus.SecretUnavailable);
            return new(ResourceImportPreparationStatus.Prepared, new(request.RequestId, request.Environment, request.Revision,
                null, new([new(Referenced, Payload("sample-owned", physicalFingerprint: fingerprint))]))
            { Credentialless = true });
        }
    }
}
