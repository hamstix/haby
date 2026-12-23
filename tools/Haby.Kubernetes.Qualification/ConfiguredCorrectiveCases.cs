using Google.Protobuf;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Grpc.Core;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Kubernetes.Contracts;
using Haby.Manifest;
using Haby.Operator.Contracts;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Haby.PostgreSql.IntegrationTests;
using k8s;
using k8s.Models;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using InitialDocumentDiagnostics = ConfiguredCorrectiveDiagnostics.InitialDocument;

internal static class ConfiguredCorrectiveCases
{
    private const int InitialReplicas = 1;
    private const int CorrectedReplicas = 2;
    private const int InitialMinReadySeconds = 0;
    private const int CorrectedMinReadySeconds = 1;
    private const int InitialRolloutSeconds = 600;
    private const int CorrectedRolloutSeconds = 599;
    private const string BadImage = "registry.invalid/haby/absent:never";

    internal static bool MatchesRolloutProjection(V1Deployment live, DeploymentReceipt receipt, int replicas, int minReadySeconds, int rolloutSeconds, bool requireReady) =>
        live.Metadata.Uid == receipt.Uid && live.Metadata.DeletionTimestamp is null &&
        live.Spec.Replicas == replicas && receipt.Projection.Replicas == replicas &&
        (live.Spec.MinReadySeconds ?? 0) == minReadySeconds && receipt.Projection.MinReadySeconds == minReadySeconds &&
        (live.Spec.ProgressDeadlineSeconds ?? 600) == rolloutSeconds && receipt.Projection.ProgressDeadlineSeconds == rolloutSeconds &&
        (!requireReady || live.Metadata.Generation is > 0 && live.Metadata.Generation >= receipt.KubernetesGeneration &&
            live.Status is { } status && status.ObservedGeneration == live.Metadata.Generation && status.ReadyReplicas == replicas &&
            status.AvailableReplicas == replicas);

    internal static bool MatchesRolloutPlan(JsonElement member, DeploymentReceipt previous, string image) =>
        member.GetProperty("componentId"u8).GetString() == "api" &&
        member.GetProperty("workloadId"u8).GetString() == "main" &&
        member.GetProperty("confirmedObjectIdentity"u8).GetString() == previous.Uid &&
        previous.Projection.Image == BadImage && member.GetProperty("previousImage"u8).GetString() == previous.Projection.Image &&
        member.GetProperty("targetImage"u8).GetString() == image &&
        member.GetProperty("previousReplicas"u8).GetInt32() == InitialReplicas &&
        member.GetProperty("targetReplicas"u8).GetInt32() == CorrectedReplicas &&
        previous.Projection.MinReadySeconds == InitialMinReadySeconds &&
        member.TryGetProperty("previousMinReadySeconds"u8, out var previousMinReady) && previousMinReady.GetInt32() == InitialMinReadySeconds &&
        member.TryGetProperty("targetMinReadySeconds"u8, out var targetMinReady) && targetMinReady.GetInt32() == CorrectedMinReadySeconds &&
        previous.Projection.ProgressDeadlineSeconds == InitialRolloutSeconds &&
        member.TryGetProperty("previousRolloutSeconds"u8, out var previousRollout) && previousRollout.GetInt32() == InitialRolloutSeconds &&
        member.TryGetProperty("targetRolloutSeconds"u8, out var targetRollout) && targetRollout.GetInt32() == CorrectedRolloutSeconds;

    private const string DocumentProperty = "CorrectiveLiteral";
    private const string ProfileProperty = "CorrectiveProfileLiteral";
    private const string ProfileId = "corrective-runtime-profile";
    private const string PreviousLiteral = "original";
    private const string TargetLiteral = "corrected";

    internal static bool MatchesDocumentPlan(JsonElement member, DeploymentReceipt previous, string image,
        string beforeTemplate, string afterTemplate, string property = DocumentProperty) =>
        member.GetProperty("componentId"u8).GetString() == "api" &&
        member.GetProperty("workloadId"u8).GetString() == "main" &&
        member.GetProperty("confirmedObjectIdentity"u8).GetString() == previous.Uid &&
        previous.Projection.Image == image && member.GetProperty("previousImage"u8).GetString() == image &&
        member.GetProperty("targetImage"u8).GetString() == image &&
        !member.TryGetProperty("previousReplicas"u8, out _) &&
        !member.TryGetProperty("previousMinReadySeconds"u8, out _) &&
        !member.TryGetProperty("previousRolloutSeconds"u8, out _) &&
        member.TryGetProperty("documentDelta"u8, out var delta) &&
        delta.GetProperty("documentId"u8).GetString() == "settings" &&
        delta.GetProperty("propertyFingerprint"u8).GetString() == ResourcesReadyCheckpointCodec.Hash(property) &&
        delta.GetProperty("previousFingerprint"u8).GetString() == beforeTemplate &&
        delta.GetProperty("targetFingerprint"u8).GetString() == afterTemplate && beforeTemplate != afterTemplate;

    internal static bool MatchesProfilePlan(JsonElement member, DeploymentReceipt previous, string image, string before, string after) =>
        MatchesDocumentPlan(member, previous, image, before, after, ProfileProperty) &&
        member.GetProperty("documents"u8).EnumerateArray().Select(x => x.GetString()).SequenceEqual(["other", "settings"]) &&
        !member.TryGetProperty("selectionRemoval"u8, out _) && !member.TryGetProperty("selectionAddition"u8, out _) &&
        member.GetProperty("documentDelta"u8).TryGetProperty("profile"u8, out var profile) &&
        profile.GetProperty("profileId"u8).GetString() == ProfileId &&
        profile.GetProperty("previousRevision"u8).GetInt32() == 1 && profile.GetProperty("targetRevision"u8).GetInt32() == 2;

    internal static bool MatchesSelectionPlan(JsonElement member, DeploymentReceipt previous, string image) =>
        member.GetProperty("componentId"u8).GetString() == "api" &&
        member.GetProperty("workloadId"u8).GetString() == "main" &&
        member.GetProperty("confirmedObjectIdentity"u8).GetString() == previous.Uid &&
        previous.Projection.Image == image && member.GetProperty("previousImage"u8).GetString() == image &&
        member.GetProperty("targetImage"u8).GetString() == image &&
        !member.TryGetProperty("previousReplicas"u8, out _) &&
        !member.TryGetProperty("previousMinReadySeconds"u8, out _) &&
        !member.TryGetProperty("previousRolloutSeconds"u8, out _) &&
        !member.TryGetProperty("documentDelta"u8, out _) &&
        member.GetProperty("documents"u8).EnumerateArray().Select(x => x.GetString()).SequenceEqual(["settings"]) &&
        member.TryGetProperty("selectionRemoval"u8, out var selection) &&
        selection.GetProperty("removedDocumentId"u8).GetString() == "other" &&
        selection.GetProperty("before"u8).EnumerateArray().Select(x => x.GetString()).SequenceEqual(["other", "settings"]) &&
        selection.GetProperty("after"u8).EnumerateArray().Select(x => x.GetString()).SequenceEqual(["settings"]);

    internal static bool MatchesAdditionPlan(JsonElement member, DeploymentReceipt previous, string image) =>
        member.GetProperty("componentId"u8).GetString() == "api" &&
        member.GetProperty("workloadId"u8).GetString() == "main" &&
        member.GetProperty("confirmedObjectIdentity"u8).GetString() == previous.Uid &&
        previous.Projection.Image == image && member.GetProperty("previousImage"u8).GetString() == image &&
        member.GetProperty("targetImage"u8).GetString() == image &&
        !member.TryGetProperty("previousReplicas"u8, out _) &&
        !member.TryGetProperty("previousMinReadySeconds"u8, out _) &&
        !member.TryGetProperty("previousRolloutSeconds"u8, out _) &&
        !member.TryGetProperty("documentDelta"u8, out _) &&
        !member.TryGetProperty("selectionRemoval"u8, out _) &&
        member.GetProperty("documents"u8).EnumerateArray().Select(x => x.GetString()).SequenceEqual(["other", "settings"]) &&
        member.TryGetProperty("selectionAddition"u8, out var selection) &&
        selection.GetProperty("addedDocumentId"u8).GetString() == "other" &&
        selection.GetProperty("before"u8).EnumerateArray().Select(x => x.GetString()).SequenceEqual(["settings"]) &&
        selection.GetProperty("after"u8).EnumerateArray().Select(x => x.GetString()).SequenceEqual(["other", "settings"]);

    internal static async Task<DeploymentReceipt> Run(ServiceProvider services, ManifestOperator.ManifestOperatorClient client,
        string environment, JsonNode template, string image, PostgreSqlFixture fixture,
        ConfiguredCorrectiveAdapterObservation correctiveObservation, Kubernetes admin, ConfiguredLifecycle lifetime,
        Func<string, string[], bool, Task<JsonDocument>> runCli, ConfigurationDelivery.ConfigurationDeliveryClient? runtime = null,
        bool inspectFailedSubmit = false, bool selectionOnly = false,
        (InternalWorkloadConfiguration Configuration, DeploymentReceipt Foreign)? addition = null, bool profileOnly = false)
    {
        Task<JsonDocument> cli(string outcome, string[] arguments) => runCli(outcome, arguments, false);
        var token = lifetime.Functional.Token;
        var documentOnly = runtime is not null;
        if ((selectionOnly || addition is not null || profileOnly) && !documentOnly ||
            selectionOnly && addition is not null || profileOnly && (selectionOnly || addition is not null)) throw new InvalidOperationException("Document selection requires runtime delivery.");
        var providerAlias = profileOnly ? "postgresql.corrective-profile" : addition is not null ? "postgresql.corrective-addition" : selectionOnly ? "postgresql.corrective-selection" :
            documentOnly ? "postgresql.corrective-document" : "postgresql.corrective";
        using var diagnostics = new ConfiguredCorrectiveDiagnostics();
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        EnvironmentRecordId environmentRecord;
        await using (var setup = await contexts.CreateDbContextAsync(token))
            environmentRecord = EnvironmentRecordId.Parse((await setup.Environments.AsNoTracking().SingleAsync(x => x.EnvironmentId == environment, token)).Id.ToString());
        // The SAME already-owned disposable PostgreSQL server and catalog are used.
        // This mirrors the existing standard Provision fixture; no new server or mode.
        var systemRole = "haby319_system_" + Guid.NewGuid().ToString("N");
        var systemPassword = "haby-test-" + Guid.NewGuid().ToString("N");
        await using (var administrator = new NpgsqlConnection(fixture.ConnectionString))
        {
            await administrator.OpenAsync(token);
            await new NpgsqlCommand($"CREATE ROLE \"{systemRole}\" LOGIN CREATEDB PASSWORD '{systemPassword}'", administrator).ExecuteNonQueryAsync(token);
        }
        var secrets = services.GetRequiredService<ISecretStore>();
        var passwordReference = new SecretRef(SecretId.New(), SecretVersionId.New());
        var passwordBytes = Encoding.UTF8.GetBytes(systemPassword);
        try
        {
            await secrets.CreateAsync(new(new SecretOwner.Environment(environmentRecord), SecretPurpose.ProviderAdministrator),
                passwordReference, passwordBytes, token);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(passwordBytes); }
        var system = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Username = systemRole, Password = systemPassword };
        var providerConfiguration = new PostgreSqlProviderConfiguration(PostgreSqlProviderConfiguration.CurrentShapeVersion,
            system.Host!, system.Port, system.Database!, system.Username!, passwordReference,
            PostgreSqlDatabaseCheckpointCapability.ImplementationId, PostgreSqlTransportMode.Disable);
        var providers = services.GetRequiredService<IProviderConfigurationStore>();
        var provider = await providers.CreateInstanceAsync(environmentRecord, providerConfiguration, token);
        var providerRevision = ProviderConfigurationRevisionNumber.Create(1);
        await providers.AddRevisionAsync(environmentRecord, provider, providerRevision, providerConfiguration, token);
        diagnostics.Complete();
        diagnostics.Enter(ConfiguredCorrectiveDiagnostics.Phase.Preflight);
        var binding = new ProviderAliasBinding(provider, providerRevision);
        if ((await services.GetRequiredService<IProviderAliasStore>().ChangeAsync(environmentRecord,
            ProviderAlias.Create(providerAlias), null, binding, "qualification", token)).Outcome != ProviderAliasChangeOutcome.Changed ||
            (await services.GetRequiredService<IProviderRevisionPreflight>().CheckAsync(environmentRecord, binding, token)).Outcome != ProviderPreflightOutcome.Ready)
        { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.Preflight); throw new InvalidOperationException("Configured standard Provision fixture unavailable."); }
        diagnostics.Complete();
        diagnostics.Enter(ConfiguredCorrectiveDiagnostics.Phase.InitialPlanCommit);
        var databaseName = "haby319_" + Guid.NewGuid().ToString("N");
        var envelope = ConfiguredSurgeFixture.CopyForOverlappingRollout(template);
        envelope["manifest"]!["metadata"]!["id"] = "corrective-" + Guid.NewGuid().ToString("N")[..12];
        envelope["applicationVersion"] = "configured-initial-bad-image";
        envelope["manifest"]!["spec"]!["resources"] = new JsonObject
        {
            ["db"] = new JsonObject
            {
                ["type"] = "postgresql.database/v1alpha1",
                ["providerRef"] = providerAlias,
                ["properties"] = new JsonObject { ["name"] = databaseName }
            }
        };
        var workload = envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!;
        workload["image"]!["reference"] = documentOnly ? image : BadImage;
        JsonNode Settings() => envelope["manifest"]!["spec"]!["components"]!["api"]!["documents"]!["settings"]!["template"]!;
        if (documentOnly && !profileOnly) Settings()[DocumentProperty] = PreviousLiteral;
        if (selectionOnly || addition is not null) Settings()["HabyExampleStartupProfile"] = "previous-source-settings";
        JsonArray Documents() => workload["configuration"]!["documents"]!.AsArray();
        if (addition is not null)
        {
            if (!Documents().Select(x => x?.GetValue<string>()).SequenceEqual(["settings", "other"]))
                throw new InvalidOperationException("Configured selection addition stimulus differs.");
            Documents().RemoveAt(1);
        }
        string TemplateFingerprint() => ResourcesReadyCheckpointCodec.Hash(WorkloadUpdateInputs.Canonical(Settings()));
        string ProfileFingerprint(string value)
        {
            var template = Settings().DeepClone();
            template[ProfileProperty] = value;
            return ResourcesReadyCheckpointCodec.Hash(WorkloadUpdateInputs.Canonical(template));
        }
        var beforeTemplate = profileOnly ? ProfileFingerprint(PreviousLiteral) : documentOnly ? TemplateFingerprint() : "";
        var literalProperty = profileOnly ? ProfileProperty : DocumentProperty;
        workload["overrides"]!["replicas"] = InitialReplicas;
        workload["overrides"]!["minReadySeconds"] = InitialMinReadySeconds;
        workload["overrides"]!["rolloutSeconds"] = InitialRolloutSeconds;
        var importer = new ImportApplicationManifest(services.GetRequiredService<IManifestImportStore>(),
            new ManifestContractCatalog([PostgreSqlDatabaseContract.Definition], [KubernetesContract.Definition], [], []),
            services.GetRequiredService<TimeProvider>());
        async Task<ManifestRevisionRef> Import()
        {
            var result = await importer.ExecuteAsync(Encoding.UTF8.GetBytes(envelope.ToJsonString()), "qualification", token);
            return result is ImportApplicationManifestResult.Succeeded succeeded ? succeeded.ManifestRevisionRef :
                throw new InvalidOperationException("Configured corrective manifest refused.");
        }
        Task<string> SelectProfile(ManifestRevisionRef manifestRevision, int revision, string value, string? expectedToken) =>
            AssignProfileAsync(client, environment, envelope, manifestRevision, ProfileId, revision, new JsonObject
            {
                ["literal"] = new JsonObject { ["documentRef"] = "settings", ["path"] = "/" + ProfileProperty, ["value"] = value }
            }, expectedToken, token);
        var firstRevision = await Import();
        var profileToken = profileOnly ? await SelectProfile(firstRevision, 1, PreviousLiteral, null) : null;
        var plan = await client.CreatePlanAsync(new()
        {
            EnvironmentId = environment,
            Reference = new() { ApplicationRecordId = firstRevision.ApplicationRecordId.ToString(), RevisionNumber = firstRevision.RevisionNumber.Value },
            Precondition = PlanningPrecondition.ExpectedAbsence
        }, cancellationToken: token);
        if (plan.Status != PlanningStatus.Planned) { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.InitialPlan); throw new InvalidOperationException("Configured corrective initial plan refused."); }
        var committed = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId }, cancellationToken: token);
        if (committed.Status != CommitStatus.Committed) { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.InitialCommit); throw new InvalidOperationException("Configured corrective initial acceptance refused."); }
        var original = committed.Commit;
        var originalRequest = new GenerationRequest { DeploymentId = original.DeploymentId, Generation = original.Generation };
        diagnostics.Complete();
        diagnostics.Enter(ConfiguredCorrectiveDiagnostics.Phase.ExecuteResource);
        var resourceExecution = await client.ExecuteGenerationAsync(originalRequest, cancellationToken: token);
        if (resourceExecution.Status != GenerationExecutionStatus.ResourcesReady ||
            !Guid.TryParse(resourceExecution.ExecutionId, out var executionId) || executionId == Guid.Empty ||
            resourceExecution.Progress?.ResourcesReady is null || !resourceExecution.Progress.RequiresSeparateWorkloadAdvance ||
            resourceExecution.Progress.DeploymentId != original.DeploymentId || resourceExecution.Progress.Generation != original.Generation ||
            resourceExecution.Progress.Total == 0 || resourceExecution.Progress.Completed != resourceExecution.Progress.Total ||
            resourceExecution.Progress.HasAppliedGeneration || resourceExecution.Progress.ResourcesReady.ActiveResources != 1)
        { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.ResourceProof); throw new InvalidOperationException("Actual initial Resource stage did not confirm without Applied."); }
        diagnostics.Complete();
        diagnostics.Enter(ConfiguredCorrectiveDiagnostics.Phase.BadSubmitWait);
        var initialDocument = documentOnly ? new InitialDocumentDiagnostics(token) : null;
        uint originalDatabaseOid;
        Guid id;
        DeploymentReceipt previous;
        string resourceProof;
        string? originalRevision = null;
        string? removedRevision = null;
        DeliverRuntimeConfigurationRequest? addedRequest = null;
        Metadata? priorHeaders = null;
        try
        {
            initialDocument?.Enter(InitialDocumentDiagnostics.Step.DatabaseOid);
            originalDatabaseOid = await ReadDatabaseOid();
            initialDocument?.Enter(InitialDocumentDiagnostics.Step.Submit);
            var initialSubmission = await client.SubmitGenerationAsync(originalRequest, cancellationToken: token);
            initialDocument?.SubmitReply(initialSubmission.Outcome);
            if (initialSubmission.Outcome != "submitted")
            { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.BadSubmit); throw new InvalidOperationException("Configured bad-image submission refused."); }
            // Observe the successful old Pod directly. No operator Wait enters retirement or sets Applied.
            var failed = documentOnly ? null : await client.WaitGenerationAsync(new()
            {
                DeploymentId = original.DeploymentId,
                Generation = original.Generation,
                RequestId = "configured-bad-image-pending",
                Settings = new() { MaximumRounds = 1 }
            }, cancellationToken: token);
            initialDocument?.Enter(InitialDocumentDiagnostics.Step.DurableReadback);
            id = Guid.Parse(original.DeploymentId);
            await using (var db = await contexts.CreateDbContextAsync(token))
            {
                if (failed is { CurrentReady: true } or { CurrentApplied: true } ||
                    (await db.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == id, token)).AppliedGeneration is not null)
                { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.BadWait); throw new InvalidOperationException("Bad-image first installation unexpectedly completed."); }
                var action = await db.ActionIntents.AsNoTracking().SingleAsync(x => x.DeploymentId == id && x.Generation == original.Generation &&
                    x.ActionContract == InternalDeploymentAction.Create, token);
                previous = DeploymentIntents.DecodeReceipt((await db.OperationOutputs.AsNoTracking().SingleAsync(x => x.DeploymentId == id &&
                    x.Generation == original.Generation && x.OperationId == action.OperationId, token)).Payload);
                resourceProof = (await db.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.DeploymentId == id &&
                    x.Generation == original.Generation && x.Stage == ResourcesReadyCheckpoint.Stage, token)).EvidenceJson;
            }
            initialDocument?.Enter(InitialDocumentDiagnostics.Step.DeploymentReadback);
            var before = await admin.AppsV1.ReadNamespacedDeploymentAsync(previous.Name, previous.Namespace, cancellationToken: token);
            if (!MatchesRolloutProjection(before, previous, InitialReplicas, InitialMinReadySeconds, InitialRolloutSeconds, requireReady: false))
            { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.BadWait); throw new InvalidOperationException("Configured corrective initial rollout projection differs."); }
            if (documentOnly)
            {
                var priorDelivery = await RuntimeDelivery(previous, initialDocument);
                initialDocument?.Enter(InitialDocumentDiagnostics.Step.Delivery);
                originalRevision = priorDelivery.Request.RevisionId;
                if (addition is not null)
                {
                    var oldBootstrap = RuntimeBootstrapCodec.Decode(previous.Projection.Runtime!.Bootstrap);
                    if (!oldBootstrap.Documents.Keys.SequenceEqual(["settings"]) || oldBootstrap.Documents["settings"] != originalRevision)
                        throw new InvalidOperationException("Configured original addition selection differs.");
                    priorHeaders = priorDelivery.Headers;
                }
                await RequireLiteral(priorDelivery.Request, priorDelivery.Headers, PreviousLiteral, literalProperty);
                if (selectionOnly)
                {
                    var oldBootstrap = RuntimeBootstrapCodec.Decode(previous.Projection.Runtime!.Bootstrap);
                    if (!oldBootstrap.Documents.Keys.SequenceEqual(["other", "settings"]))
                        throw new InvalidOperationException("Configured original selection differs.");
                    removedRevision = oldBootstrap.Documents["other"];
                    var old = await runtime!.DeliverRuntimeAsync(new() { BindingId = oldBootstrap.BindingId, RevisionId = removedRevision },
                        priorDelivery.Headers, cancellationToken: token);
                    using var json = JsonDocument.Parse(old.Json.Memory);
                    if (old.RevisionId != removedRevision || json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.EnumerateObject().Any())
                        throw new InvalidOperationException("Configured old removed document delivery differs.");
                }
            }
        }
        catch (Exception error) when (initialDocument is not null)
        {
            initialDocument.Failed(error);
            throw;
        }
        diagnostics.Complete();
        diagnostics.Enter(ConfiguredCorrectiveDiagnostics.Phase.CorrectivePlanCommit);
        if (!profileOnly)
            envelope["applicationVersion"] = documentOnly ? "configured-corrected-document" : "configured-corrected-image";
        if (profileOnly) await SelectProfile(firstRevision, 2, TargetLiteral, profileToken!);
        else if (selectionOnly)
        {
            var documents = Documents();
            if (documents.Count != 2 || documents[0]?.GetValue<string>() != "settings" || documents[1]?.GetValue<string>() != "other")
                throw new InvalidOperationException("Configured selection stimulus differs.");
            documents.RemoveAt(1);
        }
        else if (addition is not null) Documents().Add("other");
        else if (documentOnly) Settings()[DocumentProperty] = TargetLiteral;
        else
        {
            workload["image"]!["reference"] = image;
            workload["overrides"]!["replicas"] = CorrectedReplicas;
            workload["overrides"]!["minReadySeconds"] = CorrectedMinReadySeconds;
            workload["overrides"]!["rolloutSeconds"] = CorrectedRolloutSeconds;
        }
        var afterTemplate = profileOnly ? ProfileFingerprint(TargetLiteral) : documentOnly ? TemplateFingerprint() : "";
        bool MatchesPlan(JsonElement member) => selectionOnly ? MatchesSelectionPlan(member, previous, image) :
            addition is not null ? MatchesAdditionPlan(member, previous, image) :
            profileOnly ? MatchesProfilePlan(member, previous, image, beforeTemplate, afterTemplate) :
            documentOnly ? MatchesDocumentPlan(member, previous, image, beforeTemplate, afterTemplate) : MatchesRolloutPlan(member, previous, image);
        var fixedRevision = profileOnly ? firstRevision : await Import();
        using var plannedCorrection = await cli("planned", ["plan", "create", fixedRevision.ApplicationRecordId.ToString(),
            fixedRevision.RevisionNumber.Value.ToString(CultureInfo.InvariantCulture), "--supersede"]);
        var correctivePlan = plannedCorrection.RootElement.GetProperty("data"u8).GetProperty("plan"u8);
        var planId = correctivePlan.GetProperty("planId"u8).GetString()!;
        var proof = correctivePlan.GetProperty("correction"u8);
        var members = proof.GetProperty("members"u8);
        if (proof.GetProperty("deploymentId"u8).GetString() != original.DeploymentId ||
            proof.GetProperty("expectedIncompleteDesiredGeneration"u8).GetInt64() != original.Generation ||
            proof.TryGetProperty("lastAppliedGeneration"u8, out _) || members.GetArrayLength() != 1 ||
            !MatchesPlan(members[0]))
        { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.CorrectivePlan); throw new InvalidOperationException("Configured corrective plan scope differs."); }
        using var checkedCorrection = await cli("current", ["plan", "check", planId]);
        var checkedPlan = checkedCorrection.RootElement.GetProperty("data"u8).GetProperty("plan"u8);
        var checkedMembers = checkedPlan.GetProperty("correction"u8).GetProperty("members"u8);
        if (checkedPlan.GetProperty("planId"u8).GetString() != planId || checkedMembers.GetArrayLength() != 1 ||
            !MatchesPlan(checkedMembers[0]))
        { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.CorrectivePlan); throw new InvalidOperationException("Configured corrective checked Plan differs."); }
        using var accepted = await cli("committed", ["plan", "commit", planId]);
        var acceptedCommit = accepted.RootElement.GetProperty("data"u8).GetProperty("commit"u8);
        var acceptedGeneration = acceptedCommit.GetProperty("generation"u8).GetInt64();
        var generationArgument = acceptedGeneration.ToString(CultureInfo.InvariantCulture);
        if (acceptedCommit.GetProperty("deploymentId"u8).GetString() != original.DeploymentId ||
            acceptedCommit.GetProperty("planId"u8).GetString() != planId ||
            acceptedGeneration != original.Generation + 1)
        { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.CorrectiveCommit); throw new InvalidOperationException("Configured corrective acceptance scope differs."); }
        diagnostics.Complete();
        diagnostics.Enter(ConfiguredCorrectiveDiagnostics.Phase.SubmitWait);
        using (var adapterScope = correctiveObservation.Open(ApplicationDeploymentId.Parse(original.DeploymentId), acceptedGeneration,
            new(ManifestLocalId.Create("api"), ManifestLocalId.Create("main"))))
        using (var waitDiagnostics = new ConfiguredCorrectiveWaitDiagnostics(token, adapterScope))
        {
            var awaitSite = ConfiguredCorrectiveWaitDiagnostics.AwaitSite.Unknown;
            try
            {
                using var executed = await ConfiguredNativeCli.RunCorrective(ConfiguredNativeCli.CorrectiveInvocation.Execute,
                    () => cli("resourcesReady", ["deployment", "generation", "execute", original.DeploymentId, generationArgument]));
                var progress = executed.RootElement.GetProperty("data"u8).GetProperty("progress"u8);
                if (progress.GetProperty("deploymentId"u8).GetString() != original.DeploymentId ||
                    progress.GetProperty("generation"u8).GetInt64() != acceptedGeneration ||
                    progress.TryGetProperty("appliedGeneration"u8, out _) ||
                    !progress.GetProperty("requiresSeparateWorkloadAdvance"u8).GetBoolean() ||
                    progress.GetProperty("resourcesReady"u8).GetProperty("checkpointId"u8).GetString() !=
                        ResourcesReadyCheckpointCodec.Decode(resourceProof).Id.ToString("D"))
                { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.CorrectiveSubmit); throw new InvalidOperationException("Configured corrective admission scope differs."); }
                if (addition is { } add)
                {
                    var execution = Guid.Parse(executed.RootElement.GetProperty("data"u8).GetProperty("executionId"u8).GetString()!);
                    var commit = new DurablePlanCommit(DeploymentPlanId.Parse(planId),
                        ApplicationDeploymentId.Parse(original.DeploymentId), DeploymentGeneration.Create(acceptedGeneration),
                        DateTimeOffset.Parse(acceptedCommit.GetProperty("committedAtUtc"u8).GetString()!, CultureInfo.InvariantCulture),
                        acceptedCommit.GetProperty("technicalActorId"u8).GetString()!);
                    using var scope = new DeploymentExecutionScope(commit.DeploymentId, commit.Generation, execution);
                    var prepared = await add.Configuration.PrepareAsync(commit, commit.ActorId, token);
                    if (prepared.Cancelled || prepared.Failed is not null || prepared.Failure is not null || prepared.Prepared.Count != 2)
                        throw new InvalidOperationException("Configured unpublished addition preparation differs.");
                    var other = prepared.Prepared.Single(x => x.Workload == new ProviderInput.Workload(ManifestLocalId.Create("api"),
                        ManifestLocalId.Create("main")) && x.Document.Value == "other");
                    addedRequest = new()
                    {
                        BindingId = RuntimeBootstrapCodec.Decode(previous.Projection.Runtime!.Bootstrap).BindingId,
                        RevisionId = other.Revision.ToString()
                    };
                    await RequireDenial(addedRequest, priorHeaders!, StatusCode.PermissionDenied);
                }
                using var submission = await ConfiguredNativeCli.RunCorrective(
                    documentOnly ? ConfiguredNativeCli.CorrectiveInvocation.Submit : ConfiguredNativeCli.CorrectiveInvocation.LegacySubmit,
                    () => runCli("submitted", ["deployment", "generation", "submit", original.DeploymentId, generationArgument], !documentOnly),
                    documentOnly || !inspectFailedSubmit ? null : () => ConfiguredCorrectiveSubmitProof.CaptureAsync(lifetime, inspection =>
                        ConfiguredCorrectiveSubmitProof.ReadAsync(contexts, id, acceptedGeneration,
                            Guid.Parse(planId), ResourcesReadyCheckpointCodec.Decode(resourceProof).Id, previous.Uid, inspection)));
                var submitted = submission.RootElement.GetProperty("data"u8).GetProperty("progress"u8);
                var submittedId = submitted.GetProperty("submittedId"u8).GetString();
                if (submitted.GetProperty("deploymentId"u8).GetString() != original.DeploymentId ||
                    submitted.GetProperty("generation"u8).GetInt64() != acceptedGeneration)
                { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.CorrectiveSubmit); throw new InvalidOperationException("Configured corrective submission scope differs."); }
                waitDiagnostics.Submitted();
                if (addedRequest is not null)
                {
                    var bindingId = Guid.Parse(addedRequest.BindingId);
                    var revisionId = Guid.Parse(addedRequest.RevisionId);
                    await using var catalog = await contexts.CreateDbContextAsync(token);
                    var publish = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(x =>
                        x.BindingId == bindingId && x.RevisionId == revisionId, token);
                    var origin = RuntimePublicationCodec.Origin(publish.OriginPayload);
                    if (publish.Status != "Published" || origin.Deployment != id || origin.Generation != acceptedGeneration ||
                        origin.Component != "api" || origin.Workload != "main" || origin.Document != "other")
                        throw new InvalidOperationException("Configured exact addition publication is missing.");
                    await RequireAddedDocument(addedRequest, priorHeaders!);
                }
                if (selectionOnly)
                {
                    var revision = Guid.Parse(removedRevision!);
                    var bindingId = Guid.Parse(RuntimeBootstrapCodec.Decode(previous.Projection.Runtime!.Bootstrap).BindingId);
                    await using var catalog = await contexts.CreateDbContextAsync(token);
                    var oldPermission = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(x =>
                        x.BindingId == bindingId && x.RevisionId == revision, token);
                    if (oldPermission.Status != "Published" || RuntimePublicationCodec.Origin(oldPermission.OriginPayload).Generation != original.Generation)
                        throw new InvalidOperationException("Configured removed document grant retired before readiness.");
                }
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(30));
                waitDiagnostics.Link(deadline.Token);
                var iteration = 0;
                while (true)
                {
                    awaitSite = ConfiguredCorrectiveWaitDiagnostics.AwaitSite.WaitRpc;
                    var ready = await client.WaitGenerationAsync(new()
                    {
                        DeploymentId = original.DeploymentId,
                        Generation = acceptedGeneration,
                        RequestId = "configured-corrected-" + iteration++,
                        Settings = new() { MaximumRounds = 1 }
                    }, cancellationToken: deadline.Token);
                    awaitSite = ConfiguredCorrectiveWaitDiagnostics.AwaitSite.Unknown;
                    waitDiagnostics.Reply(ready.CurrentReady, ready.CurrentApplied, ready.RetirementCompleted, ready.CompletionReason, ready.Members);
                    if (ready.CurrentReady && ready.CurrentApplied && ready.RetirementCompleted)
                    {
                        if (ready.SubmittedId != submittedId || !ready.HasAppliedGeneration || ready.AppliedGeneration != acceptedGeneration)
                            throw new InvalidOperationException("Configured corrective readiness scope differs.");
                        break;
                    }
                    awaitSite = ConfiguredCorrectiveWaitDiagnostics.AwaitSite.PollDelay;
                    await Task.Delay(100, deadline.Token);
                }
            }
            catch (Exception error)
            {
                waitDiagnostics.Failed(error, awaitSite);
                if (awaitSite is ConfiguredCorrectiveWaitDiagnostics.AwaitSite.WaitRpc or ConfiguredCorrectiveWaitDiagnostics.AwaitSite.PollDelay)
                {
                    var runtimeFingerprint = adapterScope.CloseSample()?.RuntimeFingerprint;
                    var snapshot = runtimeFingerprint is not null && acceptedCommit.GetProperty("deploymentId"u8).GetString() == original.DeploymentId
                        ? await ConfiguredCorrectivePodSnapshot.CaptureAsync(admin, previous, image, runtimeFingerprint, lifetime) : default;
                    waitDiagnostics.PodSnapshot(snapshot);
                }
                throw;
            }
        }
        diagnostics.Complete();
        diagnostics.Enter(ConfiguredCorrectiveDiagnostics.Phase.Retirement);
        await using var verify = await contexts.CreateDbContextAsync(token);
        var current = await verify.ManagedObjectStates.AsNoTracking().SingleAsync(x => x.DeploymentId == id && x.Generation == acceptedGeneration, token);
        var receipt = DeploymentIntents.DecodeReceipt(current.Payload);
        var runtimeBinding = await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync(x => x.ManagedWorkloadId == current.ManagedWorkloadId, token);
        var source = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == id && x.Generation == acceptedGeneration, token);
        var transition = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document;
        var originalResourceProof = transition?.SupersededIncomplete is { } pending
            ? await DirectResourceAdmission.ReadIncompleteCheckpointAsync(verify, id, transition.ReplacedDesiredGeneration!.Value, pending, token) : null;
        var after = await admin.AppsV1.ReadNamespacedDeploymentAsync(receipt.Name, receipt.Namespace, cancellationToken: token);
        if (receipt.Uid != previous.Uid || receipt.Projection.Image != image ||
            !MatchesRolloutProjection(after, receipt, documentOnly ? InitialReplicas : CorrectedReplicas,
                documentOnly ? InitialMinReadySeconds : CorrectedMinReadySeconds,
                documentOnly ? InitialRolloutSeconds : CorrectedRolloutSeconds, requireReady: true) ||
            originalResourceProof?.Row.EvidenceJson != resourceProof ||
            await verify.GenerationStageCheckpoints.AnyAsync(x => x.DeploymentId == id && x.Generation == original.Generation && x.Stage == "RetirementCompleted", token) ||
            await verify.ResourceManagement.CountAsync(x => x.Deployment == id && x.Resource == "db" && x.SourceGeneration == original.Generation, token) != 1 ||
            await ReadDatabaseOid() != originalDatabaseOid)
        { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.RetirementProof); throw new InvalidOperationException("Configured corrective identity, provenance or retirement mismatch."); }
        var permissions = await verify.RuntimeConfigurationPermissions.AsNoTracking().Where(x => x.BindingId == runtimeBinding.Id).ToArrayAsync(token);
        if (permissions.Any(x => RuntimePublicationCodec.Origin(x.OriginPayload).Generation == original.Generation && x.Status != "Revoked"))
        { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.RetirementProof); throw new InvalidOperationException("Configured corrective old permissions were not retired."); }
        diagnostics.Complete();
        diagnostics.Enter(ConfiguredCorrectiveDiagnostics.Phase.OidProof);
        var resourceSource = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == id && x.Generation == original.Generation, token);
        var resourceOperations = DurableOperationGraphCodec.Decode(resourceSource.GraphJson).Nodes.Select(x => x.Id.Value).ToArray();
        var effects = await verify.DurableOperations.AsNoTracking().Where(x => x.DeploymentId == id && x.Generation == original.Generation && resourceOperations.Contains(x.OperationId)).ToArrayAsync(token);
        if (resourceOperations.Length == 0 || effects.Length != resourceOperations.Length || effects.Any(x => x.AttemptNumber != 1 || x.State != "Succeeded") ||
            await verify.DurableOperationAttempts.CountAsync(x => x.DeploymentId == id && x.Generation == original.Generation && resourceOperations.Contains(x.OperationId), token) != resourceOperations.Length ||
            ResourcesReadyCheckpointCodec.Decode(resourceProof).Resources.Count != 1)
        { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.OriginalEffects); throw new InvalidOperationException("Original Resource effect was replayed or lost."); }
        var resourceContracts = await verify.OperationOutputs.AsNoTracking().Where(x => x.DeploymentId == id && x.Generation == original.Generation &&
            resourceOperations.Contains(x.OperationId)).Select(x => x.Contract).Distinct().ToArrayAsync(token);
        if (resourceContracts.Length == 0 || await verify.OperationOutputs.AnyAsync(x => x.DeploymentId == id && x.Generation == acceptedGeneration && resourceContracts.Contains(x.Contract), token) ||
            await verify.GenerationStageCheckpoints.AnyAsync(x => x.DeploymentId == id && x.Generation == acceptedGeneration && x.Stage == ResourcesReadyCheckpoint.Stage, token))
        { diagnostics.Reject(ConfiguredCorrectiveDiagnostics.Result.CopiedProof); throw new InvalidOperationException("Correction copied Resource outputs or checkpoint instead of direct original proof."); }
        diagnostics.Complete();
        if (!documentOnly)
        {
            Console.WriteLine("PASS configured-R08-real-Resources-first-install-correction-exact-UID-no-replay-retirement-Applied");
            return receipt;
        }
        var delivery = await RuntimeDelivery(receipt);
        var prior = RuntimeBootstrapCodec.Decode(previous.Projection.Runtime!.Bootstrap);
        if (delivery.Request.BindingId != prior.BindingId || delivery.Request.RevisionId == originalRevision ||
            receipt.Projection.Runtime!.ServiceAccountUid != previous.Projection.Runtime.ServiceAccountUid ||
            (await verify.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == id, token)).AppliedGeneration != acceptedGeneration)
            throw new InvalidOperationException("Configured document correction authority or Applied differs.");
        if (selectionOnly)
        {
            var bootstrap = RuntimeBootstrapCodec.Decode(receipt.Projection.Runtime!.Bootstrap);
            var successorPermissions = permissions.Where(x =>
                RuntimePublicationCodec.Origin(x.OriginPayload).Generation == acceptedGeneration).ToArray();
            if (!bootstrap.Documents.Keys.SequenceEqual(["settings"]) || bootstrap.Documents["settings"] != delivery.Request.RevisionId ||
                successorPermissions is not [var permission] || permission.Status != "Published" ||
                permission.RevisionId != Guid.Parse(delivery.Request.RevisionId) ||
                RuntimePublicationCodec.Origin(permission.OriginPayload).Document != "settings")
                throw new InvalidOperationException("Configured successor document selection differs.");
            await RequireDenied(removedRevision!);
        }
        if (addition is { } addProof)
        {
            var bootstrap = RuntimeBootstrapCodec.Decode(receipt.Projection.Runtime!.Bootstrap);
            var successorPermissions = permissions.Where(x =>
                RuntimePublicationCodec.Origin(x.OriginPayload).Generation == acceptedGeneration).ToArray();
            if (!bootstrap.Documents.Keys.SequenceEqual(["other", "settings"]) ||
                bootstrap.Documents["settings"] != delivery.Request.RevisionId ||
                bootstrap.Documents["other"] != addedRequest!.RevisionId || addedRequest.BindingId != bootstrap.BindingId ||
                successorPermissions.Length != 2 || successorPermissions.Any(permission =>
                    permission.Status != "Published" || permission.BindingId != Guid.Parse(bootstrap.BindingId) ||
                    !bootstrap.Documents.TryGetValue(RuntimePublicationCodec.Origin(permission.OriginPayload).Document, out var revision) ||
                    permission.RevisionId != Guid.Parse(revision)))
                throw new InvalidOperationException("Configured successor addition selection differs.");
            await RequireAddedDocument(addedRequest, delivery.Headers);
            var foreign = await RuntimeDelivery(addProof.Foreign);
            if (foreign.Request.BindingId == addedRequest.BindingId)
                throw new InvalidOperationException("Configured foreign delivery binding matched.");
            await RequireLiteral(foreign.Request, foreign.Headers, TargetLiteral);
            await RequireDenial(addedRequest, foreign.Headers, StatusCode.Unauthenticated);
        }
        if (profileOnly)
        {
            var bootstrap = RuntimeBootstrapCodec.Decode(receipt.Projection.Runtime!.Bootstrap);
            if (source.ApplicationRecordId != Guid.Parse(firstRevision.ApplicationRecordId.ToString()) ||
                source.RevisionNumber != firstRevision.RevisionNumber.Value ||
                !prior.Documents.Keys.SequenceEqual(["other", "settings"]) ||
                !bootstrap.Documents.Keys.SequenceEqual(prior.Documents.Keys) ||
                bootstrap.Documents["settings"] != delivery.Request.RevisionId ||
                bootstrap.Documents["other"] == prior.Documents["other"])
                throw new InvalidOperationException("Configured Profile bootstrap selection or revision differs.");
        }
        await RequireLiteral(delivery.Request, delivery.Headers, selectionOnly || addition is not null ? PreviousLiteral : TargetLiteral, literalProperty);
        await RequireDenied(originalRevision!);

        Task RequireDenied(string revision) =>
            RequireDenial(new() { BindingId = delivery.Request.BindingId, RevisionId = revision }, delivery.Headers, StatusCode.PermissionDenied);

        async Task RequireDenial(DeliverRuntimeConfigurationRequest request, Metadata headers, StatusCode status)
        {
            try
            {
                await runtime!.DeliverRuntimeAsync(request, headers, cancellationToken: token);
                throw new InvalidOperationException("Configured document correction retained obsolete delivery authority.");
            }
            catch (RpcException error) when (error.StatusCode == status) { }
        }
        return receipt;

        async Task<(DeliverRuntimeConfigurationRequest Request, Metadata Headers)> RuntimeDelivery(DeploymentReceipt deployment,
            InitialDocumentDiagnostics? initial = null)
        {
            initial?.Enter(InitialDocumentDiagnostics.Step.RecipientBootstrap);
            var prepared = deployment.Projection.Runtime ?? throw new InvalidOperationException("Configured document runtime missing.");
            var bootstrap = RuntimeBootstrapCodec.Decode(prepared.Bootstrap);
            var selector = $"{DeploymentIntents.OwnerKey}={deployment.Owner:N},{DeploymentIntents.ManagedKey}={deployment.ManagedWorkload:N}";
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(30));
            initial?.Enter(InitialDocumentDiagnostics.Step.ReadyPod, wait.Token);
            while (true)
            {
                var sets = await admin.AppsV1.ListNamespacedReplicaSetAsync(deployment.Namespace, labelSelector: selector, limit: 32, cancellationToken: wait.Token);
                var pods = await admin.CoreV1.ListNamespacedPodAsync(deployment.Namespace, labelSelector: selector, limit: 32, cancellationToken: wait.Token);
                if (!string.IsNullOrEmpty(sets.Metadata.ContinueProperty) || !string.IsNullOrEmpty(pods.Metadata.ContinueProperty))
                    throw new InvalidOperationException("Configured document recipient listing exceeds bound.");
                var owned = sets.Items.Where(x => x.Metadata.OwnerReferences?.Any(y =>
                    y.Controller == true && y.Kind == "Deployment" && y.Uid == deployment.Uid) == true &&
                    x.Spec.Template.Spec.Containers.Any(c => c.Name == deployment.Projection.Container &&
                        c.Env?.Any(e => e.Name == RuntimeBootstrap.Variable && e.Value == prepared.Bootstrap) == true))
                    .Select(x => x.Metadata.Uid).ToHashSet(StringComparer.Ordinal);
                var pod = pods.Items.FirstOrDefault(x => x.Metadata.DeletionTimestamp is null &&
                    x.Metadata.OwnerReferences?.Any(y => y.Controller == true && y.Kind == "ReplicaSet" && owned.Contains(y.Uid)) == true &&
                    x.Spec.ServiceAccountName == prepared.ServiceAccount &&
                    x.Status?.Conditions?.Any(y => y.Type == "Ready" && y.Status == "True") == true);
                if (pod is not null)
                {
                    initial?.Enter(InitialDocumentDiagnostics.Step.PodToken, wait.Token);
                    var issued = await admin.CoreV1.CreateNamespacedServiceAccountTokenAsync(new Authenticationv1TokenRequest
                    {
                        Spec = new()
                        {
                            Audiences = [prepared.Audience], ExpirationSeconds = 600,
                            BoundObjectRef = new() { ApiVersion = "v1", Kind = "Pod", Name = pod.Metadata.Name, Uid = pod.Metadata.Uid }
                        }
                    }, prepared.ServiceAccount, deployment.Namespace, cancellationToken: wait.Token);
                    return (new() { BindingId = bootstrap.BindingId, RevisionId = bootstrap.Documents["settings"] },
                        new() { { "authorization", "Bearer " + issued.Status.Token } });
                }
                await Task.Delay(100, wait.Token);
            }
        }

        async Task RequireAddedDocument(DeliverRuntimeConfigurationRequest request, Metadata headers)
        {
            var reply = await runtime!.DeliverRuntimeAsync(request, headers, cancellationToken: token);
            using var json = JsonDocument.Parse(reply.Json.Memory);
            if (reply.RevisionId != request.RevisionId || json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.EnumerateObject().Any())
                throw new InvalidOperationException("Configured added document delivery differs.");
        }

        async Task RequireLiteral(DeliverRuntimeConfigurationRequest request, Metadata headers, string expected, string property = DocumentProperty)
        {
            var reply = await runtime!.DeliverRuntimeAsync(request, headers, cancellationToken: token);
            using var json = JsonDocument.Parse(reply.Json.Memory);
            if (reply.RevisionId != request.RevisionId || json.RootElement.GetProperty(property).GetString() != expected)
                throw new InvalidOperationException("Configured document delivery differs.");
        }

        async Task<uint> ReadDatabaseOid()
        {
            await using var read = new NpgsqlConnection(fixture.ConnectionString);
            await read.OpenAsync(token);
            await using var command = new NpgsqlCommand("SELECT oid FROM pg_database WHERE datname = @database AND pg_get_userbyid(datdba) = @owner", read);
            command.Parameters.AddWithValue("database", databaseName); command.Parameters.AddWithValue("owner", systemRole);
            return await command.ExecuteScalarAsync(token) is uint oid ? oid : throw new InvalidOperationException("Actual owned database evidence unavailable.");
        }
    }

    internal static async Task<string> AssignProfileAsync(ManifestOperator.ManifestOperatorClient client, string environment,
        JsonNode envelope, ManifestRevisionRef manifestRevision, string profileId, int revision,
        JsonObject contributions, string? expectedToken, CancellationToken token)
    {
        var profile = new JsonObject
        {
            ["apiVersion"] = "haby.dev/v1alpha1",
            ["kind"] = "ConfigurationProfile",
            ["metadata"] = new JsonObject { ["id"] = profileId, ["revision"] = revision },
            ["spec"] = new JsonObject
            {
                ["staticContributions"] = contributions
            }
        };
        var imported = await client.ImportProfileAsync(new() { Payload = ByteString.CopyFromUtf8(profile.ToJsonString()) }, cancellationToken: token);
        if (imported.Status != ProfileStatus.Created)
            throw new InvalidOperationException("Configured Profile revision refused.");
        var application = envelope["manifest"]!["metadata"]!["id"]!.GetValue<string>();
        var assignment = new JsonObject
        {
            ["apiVersion"] = "haby.dev/v1alpha1",
            ["kind"] = "ConfigurationProfileAssignment",
            ["spec"] = new JsonObject
            {
                ["target"] = new JsonObject { ["kind"] = "component", ["applicationId"] = application, ["componentRef"] = "api" },
                ["decisions"] = new JsonArray(new JsonObject
                { ["kind"] = "use", ["profileRef"] = new JsonObject { ["profileId"] = profileId, ["revision"] = revision } })
            }
        };
        var request = new ApplyProfileAssignmentRequest { Environment = environment,
            ApplicationVersion = envelope["applicationVersion"]!.GetValue<string>(), Payload = ByteString.CopyFromUtf8(assignment.ToJsonString()) };
        if (expectedToken is null) request.ExpectedAbsence = true;
        else request.ExpectedConcurrencyToken = expectedToken;
        var result = await client.ApplyProfileAssignmentAsync(request, cancellationToken: token);
        if (result.Status != (expectedToken is null ? ProfileAssignmentStatus.Created : ProfileAssignmentStatus.Updated) ||
            result.Assignment is not { } state || state.Target.Kind != "component" || state.Target.ApplicationId != application ||
            state.Target.ComponentRef != "api" || state.Decisions.Count != 1 || state.Decisions[0].ProfileId != profileId ||
            state.Decisions[0].UseRevision != revision || string.IsNullOrEmpty(state.ConcurrencyToken) || state.ConcurrencyToken == expectedToken ||
            state.CheckedRevision?.ApplicationRecordId != manifestRevision.ApplicationRecordId.ToString() ||
            state.CheckedRevision.RevisionNumber != manifestRevision.RevisionNumber.Value)
            throw new InvalidOperationException("Configured component assignment CAS differs.");
        return state.ConcurrencyToken;
    }
}
