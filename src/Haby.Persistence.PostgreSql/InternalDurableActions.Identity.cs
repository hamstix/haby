using System.Text;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    private Task RequireConfigurationAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token) =>
        configurationPreparation?.RequireCompleteAsync(db, source, token) ?? throw new InvalidDataException("Complete configuration preparation authority unavailable.");

    internal static async Task<Guid> InstallationAsync(ManifestCatalogDbContext db, CancellationToken token)
    {
        // Different deployment locks cannot serialize installation-wide first initialization.
        var gate = "haby-installation-identity/v1";
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({gate}, 0))", token);
        var row = await db.InstallationIdentities.SingleOrDefaultAsync(x => x.Singleton == 1, token);
        if (row is not null) return row.Id;
        row = new() { Singleton = 1, Id = Guid.CreateVersion7() };
        db.InstallationIdentities.Add(row);
        return row.Id;
    }

    private static async Task<ManagedWorkloadRow> ManagedAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ProviderInput.Workload workload, InternalActionContext context, IInternalActionHandler handler, bool create, CancellationToken token)
    {
        var target = handler.ManagedTarget(context) ?? new("haby.logical-workload/v1", 1, "{}");
        Bound(target.Contract, 128); Bound(target.Payload, 16384);
        if (target.Format <= 0) throw new InvalidDataException("Invalid managed target format.");
        var provider = Guid.Parse(context.Provider.Instance.ToString());
        var row = await db.ManagedWorkloads.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId &&
            x.Component == workload.Component.Value && x.Workload == workload.Id.Value, token);
        var inputs = source.Inputs();
        var result = BindManaged(source, workload, target, provider, row, create, inputs.Acquisitions.WorkloadAdoption,
            DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document);
        if (row is null) db.ManagedWorkloads.Add(result);
        return result;
    }

    internal static ManagedWorkloadRow BindManaged(DeploymentGenerationRow source, ProviderInput.Workload workload,
        InternalManagedTarget target, Guid provider, ManagedWorkloadRow? row, bool create,
        WorkloadAdoptionIntent? acquisition, WorkloadUpdateDocument? update)
    {
        var approved = acquisition?.RequireMember(workload).Member;
        if (update?.Release is { } release)
        {
            var addition = release.Addition(workload);
            var shared = update.Members.SingleOrDefault(item => item.Component == workload.Component.Value && item.Workload == workload.Id.Value);
            if (acquisition is not null || (addition is null) == (shared is null) ||
                addition is not null && (addition.Target != target || addition.Member.Provider != provider) ||
                shared is not null && shared.ManagedIdentity != row?.Id)
                throw new InvalidDataException("Release Workload has no exact managed membership.");
            approved = addition?.Member;
        }
        if (row is null)
        {
            if (!create) throw new InvalidDataException("Stable managed Workload unavailable; explicit fresh catalog required.");
            if (update is not null && update.Release is null)
            {
                var initial = update.SupersededIncomplete?.InitialMembers.SingleOrDefault(item =>
                    item.Component == workload.Component.Value && item.Workload == workload.Id.Value);
                if (initial is not { ManagedIdentity: null, AdmittedGeneration: null, Operation: null, IntentHash: null } ||
                    initial.InitialTarget.Provider != provider || !initial.InitialTarget.MatchesSubject(initial.Component, initial.Workload) ||
                    update.Members.Any(item => item.Component == initial.Component && item.Workload == initial.Workload))
                    throw new InvalidDataException("A fresh initial Workload target is not proven.");
            }
            row = new()
            {
                Id = Guid.CreateVersion7(),
                DeploymentId = source.DeploymentId,
                EnvironmentId = source.EnvironmentRecordId,
                ApplicationId = source.ApplicationRecordId,
                Component = workload.Component.Value,
                Workload = workload.Id.Value,
                ProviderId = provider,
                TargetContract = target.Contract,
                TargetFormat = target.Format,
                TargetPayload = target.Payload,
                InitialAcquisitionJson = ResourceAcquisitionIntentCodec.EncodeWorkloadMember(approved)
            };
            if (approved is null) row.InitialAcquisitionJson = DirectCreateEvidence(row);
        }
        var initialAcquisition = InitialSelection(row);
        if (row.DeploymentId != source.DeploymentId || row.Component != workload.Component.Value || row.Workload != workload.Id.Value ||
            approved is not null && ResourceAcquisitionIntentCodec.EncodeWorkloadMember(approved) != row.InitialAcquisitionJson ||
            initialAcquisition is not null && (initialAcquisition.Component != row.Component || initialAcquisition.Workload != row.Workload || initialAcquisition.Provider != row.ProviderId))
            throw new InvalidDataException("Managed Workload acquisition differs from the accepted member.");
        if (row.EnvironmentId != source.EnvironmentRecordId || row.ApplicationId != source.ApplicationRecordId || row.ProviderId != provider ||
            row.TargetContract != target.Contract || row.TargetFormat != target.Format || row.TargetPayload != target.Payload)
            throw new InvalidDataException("Unsupported managed Workload target change.");
        return row;
    }
    // A direct initial Create and a selected Create share the same action receipt.
    // The immutable row records which admission path established this exact identity.
    private static string DirectCreateEvidence(ManagedWorkloadRow row)
    {
        static string Hash(string value) => ResourcesReadyCheckpointCodec.Hash(value);
        var key = FormattableString.Invariant(
            $"direct-create/v1|{row.Id:N}|{row.DeploymentId:N}|{row.EnvironmentId:N}|{row.ApplicationId:N}|{row.ProviderId:N}|{Hash(row.Component)}|{Hash(row.Workload)}|{Hash(row.TargetContract)}|{row.TargetFormat}|{Hash(row.TargetPayload)}");
        return "{\"directCreateV1\":\"" + Hash(key) + "\"}";
    }

    internal static WorkloadAdoptionMember? InitialSelection(ManagedWorkloadRow row)
    {
        if (row.InitialAcquisitionJson?.StartsWith("{\"directCreateV1\":", StringComparison.Ordinal) == true)
        {
            if (row.InitialAcquisitionJson != DirectCreateEvidence(row))
                throw new InvalidDataException("Direct Workload acquisition differs from its member.");
            return null;
        }
        return ResourceAcquisitionIntentCodec.DecodeWorkloadMember(row.InitialAcquisitionJson ?? throw new InvalidDataException())
            ?? throw new InvalidDataException("Missing installed Workload acquisition.");
    }

    private static void Bound(string value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum || Encoding.UTF8.GetByteCount(value) > maximum)
            throw new InvalidDataException("Invalid bounded identity evidence.");
    }
    private static InternalIdentityConfirmation Confirmation(Loaded loaded, string receipt)
    {
        var value = loaded.Handler.IdentityConfirmation(loaded.Context, loaded.Intent.Payload, receipt)
            ?? throw new InvalidDataException("Identity receipt projection unavailable.");
        Bound(value.Role, 128); Bound(value.InventoryContract, 128); Bound(value.ValidationContract, 128); Bound(value.InventoryPayload, 1_048_576);
        Bound(value.Authenticator, 128); Bound(value.Audience, 256); Bound(value.ValidationPayload, 1_048_576);
        if (value.Format <= 0 || loaded.Context.InstallationId == Guid.Empty) throw new InvalidDataException("Identity authority unavailable.");
        return value;
    }
    private static async Task AcceptIdentityAsync(ManifestCatalogDbContext db, Loaded loaded, string receipt, CancellationToken token)
    {
        if (!loaded.Handler.EstablishesIdentity) return;
        var value = Confirmation(loaded, receipt);
        if (await db.OwnedObjects.AnyAsync(x => x.ManagedWorkloadId == loaded.Intent.ManagedIdentity && x.Role == value.Role, token) ||
            await db.RuntimeIdentityBindings.AnyAsync(x => x.ManagedWorkloadId == loaded.Intent.ManagedIdentity, token))
            throw new InvalidDataException("Existing identity cannot be replaced by a new confirmation.");
        db.OwnedObjects.Add(new()
        {
            ManagedWorkloadId = loaded.Intent.ManagedIdentity,
            Role = value.Role,
            Contract = value.InventoryContract,
            Format = value.Format,
            Payload = value.InventoryPayload,
            DeploymentId = loaded.Intent.DeploymentId,
            Generation = loaded.Intent.Generation,
            OperationId = loaded.Intent.OperationId
        });
        db.RuntimeIdentityBindings.Add(new()
        {
            Id = Guid.CreateVersion7(),
            InstallationId = loaded.Context.InstallationId,
            EnvironmentId = Guid.Parse(loaded.Context.Provider.Environment.ToString()),
            ManagedWorkloadId = loaded.Intent.ManagedIdentity,
            ProviderId = loaded.Intent.ProviderId,
            ConfigurationRevision = loaded.Intent.ConfigurationRevision,
            Authenticator = value.Authenticator,
            Audience = value.Audience,
            Status = "Prepared",
            Role = value.Role,
            Contract = value.ValidationContract,
            Format = value.Format,
            ValidationPayload = value.ValidationPayload
        });
    }
    private static async Task ValidateIdentityAsync(ManifestCatalogDbContext db, Loaded loaded, string receipt, CancellationToken token)
    {
        if (!loaded.Handler.EstablishesIdentity) return;
        var value = Confirmation(loaded, receipt);
        var inventory = await db.OwnedObjects.AsNoTracking().SingleOrDefaultAsync(x => x.ManagedWorkloadId == loaded.Intent.ManagedIdentity && x.Role == value.Role, token);
        var binding = await db.RuntimeIdentityBindings.AsNoTracking().SingleOrDefaultAsync(x => x.ManagedWorkloadId == loaded.Intent.ManagedIdentity, token);
        if (inventory is null || binding is null || inventory.Contract != value.InventoryContract || inventory.Format != value.Format || inventory.Payload != value.InventoryPayload ||
            inventory.DeploymentId != loaded.Intent.DeploymentId || inventory.Generation != loaded.Intent.Generation || inventory.OperationId != loaded.Intent.OperationId ||
            binding.InstallationId != loaded.Context.InstallationId || binding.EnvironmentId.ToString() != loaded.Context.Provider.Environment.ToString() ||
            binding.ProviderId != loaded.Intent.ProviderId || binding.ConfigurationRevision != loaded.Intent.ConfigurationRevision || binding.Authenticator != value.Authenticator ||
            binding.Audience != value.Audience || binding.Role != value.Role || binding.Contract != value.ValidationContract || binding.Format != value.Format ||
            binding.ValidationPayload != value.ValidationPayload)
            throw new InvalidDataException("Immutable runtime identity evidence mismatch.");
        InternalRuntimePublication.ValidateBinding(binding);
    }

    // Validates the immutable original CREATE proof without network I/O. Current publication
    // authority is independently revalidated by the caller in the same transaction.
    internal Task RequireIdentityOriginAsync(ManifestCatalogDbContext db, RuntimeIdentityBindingRow binding, CancellationToken token) =>
        RequireIdentityOriginCoreAsync(db, binding, OriginPurpose.CompleteConfiguration, token);

    // Authentication proves original identity, not current document materializability.
    // Only this named internal entrypoint can select the private closed purpose.
    internal Task RequireAuthenticationIdentityOriginAsync(ManifestCatalogDbContext db, RuntimeIdentityBindingRow binding, CancellationToken token) =>
        RequireIdentityOriginCoreAsync(db, binding, OriginPurpose.AuthenticationIdentity, token);

    // The prospective account is not part of Applied. Only its own current Desired
    // introduction and terminal action can establish identity, never document access.
    private async Task<Loaded> RequireAddedIdentityAsync(ManifestCatalogDbContext db, DeploymentGenerationRow desired,
        DeploymentGenerationRow prior, WorkloadRelease release, DurableOperationKey key, RuntimeIdentityBindingRow binding,
        OriginPurpose purpose, CancellationToken token)
    {
        await using var snapshot = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token) : null;
        var stored = await db.RuntimeIdentityBindings.AsNoTracking().SingleOrDefaultAsync(row =>
            row.ManagedWorkloadId == binding.ManagedWorkloadId, token);
        if (stored is null || stored.Status != "Prepared" ||
            InternalRuntimePublication.BindingState(stored) != InternalRuntimePublication.BindingState(binding) ||
            stored.InstallationId != binding.InstallationId || stored.EnvironmentId != binding.EnvironmentId ||
            stored.ProviderId != binding.ProviderId || stored.ConfigurationRevision != binding.ConfigurationRevision ||
            stored.Authenticator != binding.Authenticator || stored.Audience != binding.Audience ||
            stored.Role != binding.Role || stored.Contract != binding.Contract || stored.Format != binding.Format ||
            stored.ValidationPayload != binding.ValidationPayload)
            throw new InvalidDataException("Pending account binding differs from the current identity.");
        var roster = await AppliedMemberFacts.ReadRosterAsync(db, prior, token, desired);
        if (!roster.PendingIds.Contains(stored.ManagedWorkloadId))
            throw new InvalidDataException("Runtime identity is outside the pending membership.");
        var loaded = purpose == OriginPurpose.AuthenticationIdentity
            ? await LoadAuthenticationIdentityAsync(db, key, token) : await LoadReadAsync(db, key, token);
        if (loaded.Operation.State != nameof(DurableOperationState.Succeeded) || !loaded.Handler.EstablishesIdentity ||
            loaded.Intent.ManagedIdentity != stored.ManagedWorkloadId || loaded.Context.InstallationId != stored.InstallationId ||
            loaded.Context.Subject is not ProviderInput.Workload subject || release.Addition(subject) is not { } addition ||
            addition.Member.Objects.SingleOrDefault(item => item.Role == "service-account")?.Action != AdoptionObjectAction.Create ||
            loaded.Intent.RequestId != RuntimeRequest(subject))
            throw new InvalidDataException("Confirmed pending account origin unavailable.");
        addition.RequireHandler("service-account", loaded.Handler);
        await TerminalAsync(db, loaded, token);
        return loaded;
    }

    private async Task<Loaded> RequireIdentityOriginCoreAsync(ManifestCatalogDbContext db, RuntimeIdentityBindingRow binding, OriginPurpose purpose, CancellationToken token)
    {
        var inventory = await db.OwnedObjects.AsNoTracking().SingleOrDefaultAsync(x => x.ManagedWorkloadId == binding.ManagedWorkloadId && x.Role == binding.Role, token)
            ?? throw new InvalidDataException("Runtime inventory unavailable.");
        var key = new DurableOperationKey(ApplicationDeploymentId.Parse(inventory.DeploymentId.ToString()),
            DeploymentGeneration.Create(inventory.Generation), OperationId.Create(inventory.OperationId));
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == inventory.DeploymentId, token);
        var pendingResourceOnly = false;
        if (owner.AppliedGeneration is { } applied)
        {
            var current = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == inventory.DeploymentId && row.Generation == applied, token);
            var inputs = current.Inputs();
            var currentGraph = DurableOperationGraphCodec.Decode(current.GraphJson);
            if (current.InternalEffects && inventory.Generation == applied + 1 && inventory.Generation == owner.DesiredGeneration)
            {
                var pending = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
                    row.DeploymentId == owner.Id && row.Generation == owner.DesiredGeneration, token);
                if (DurableOperationGraphCodec.Decode(pending.GraphJson).WorkloadUpdate?.Document.Release is { } release)
                    return await RequireAddedIdentityAsync(db, pending, current, release, key, binding, purpose, token);
            }
            var provisioned = currentGraph.Nodes.Count != 0 && InternalResourceStage.ProvisionedRelease(inputs, currentGraph);
            var returning = currentGraph.WorkloadUpdate?.Document is { Release: not null, ReferenceReintroductions.Length: > 0 };
            if (!current.InternalEffects)
            {
                if (applied >= inventory.Generation || inventory.Generation > owner.DesiredGeneration)
                    throw new InvalidDataException("Identity outside the pending first Workload.");
                var desired = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
                    row.DeploymentId == owner.Id && row.Generation == owner.DesiredGeneration, token);
                var target = DurableOperationGraphCodec.Decode(desired.GraphJson);
                var prior = target.Retirement?.Document.ResourceOnly ?? target.WorkloadUpdate?.Document.Applied;
                if (!desired.InternalEffects || prior is not { Kind: WorkloadAppliedBaselineKind.ResourceOnly } ||
                    await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(db, owner, token) != prior)
                    throw new InvalidDataException("Pending identity Resource-only baseline differs.");
                pendingResourceOnly = true;
            }
            else if (inputs.Providers.Declaration.Spec.Resources.Count == 0 || ResourceContinuity.IsOrdinaryResourceUpdate(currentGraph) ||
                currentGraph.WorkloadUpdate?.Document.Release is not null && ResourceContinuity.IsCompletedReferenceRetirement(currentGraph) ||
                provisioned || returning || currentGraph.HasIncompleteSupersession)
            {
                if (provisioned
                    ? !await ResourceContinuity.ValidateReleasedProvisionAsync(db, owner, currentGraph, token)
                    : returning
                    ? !await ResourceContinuity.ValidateReleasedReferenceReintroductionAsync(db, owner, currentGraph, token)
                    : (inputs.Providers.Declaration.Spec.Resources.Count != 0 || currentGraph.HasIncompleteSupersession ||
                        currentGraph.RetainedResources.Count > 0 || InternalResourceStage.FinalReferenceRetirement(currentGraph)) &&
                    !await ResourceContinuity.ValidateAsync(db, current.DeploymentId, currentGraph, token))
                    throw new InvalidDataException("Current Applied Resource identity authority differs.");
                var roster = await AppliedMemberFacts.ReadRosterAsync(db, current, token);
                var fact = roster.Facts.Single(row => row.ManagedWorkloadId == binding.ManagedWorkloadId && row.Role == binding.Role);
                var verified = await AppliedMemberFacts.ReadActionAsync(db, fact, token);
                if (fact.FactGeneration != inventory.Generation || fact.OperationId != inventory.OperationId || verified.Output.Payload != inventory.Payload ||
                    verified.Intent.ProviderId != binding.ProviderId || verified.Intent.ConfigurationRevision != binding.ConfigurationRevision || binding.EnvironmentId != owner.EnvironmentRecordId)
                    throw new InvalidDataException("Applied identity fact differs from the binding.");
                var confirmation = new ConfirmedWorkloadFact(key, binding.ManagedWorkloadId, verified.Intent.Marker, verified.Intent.Payload, verified.Output.Payload);
                var selected = await ReadActionContextPinsAsync(db, current, key, Subject(verified.Intent), verified.Intent.ActionContract,
                    verified.Intent.Marker, binding.ManagedWorkloadId, inputs, currentGraph, token, false, requireInstallation: true, confirmedIdentity: confirmation);
                if (!selected.Handler.EstablishesIdentity) throw new InvalidDataException("Exact identity registration unavailable.");
                var context = selected.Context;
                var acquisition = PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies(roster.Managed);
                if (acquisition?.MemberFor(context.Subject) is { } member)
                {
                    if (member.Provider != binding.ProviderId || member.Configuration != binding.ConfigurationRevision ||
                        member.Objects.SingleOrDefault(item => item.Role == selected.Handler.AdoptionIdentityRole)?.Action != AdoptionObjectAction.Create)
                        throw new InvalidDataException("Applied identity acquisition differs.");
                    context = context with { ConfirmedFact = confirmation, RetainedAdoption = member };
                }
                RequireActionContract(verified.Intent, context, selected.Handler);
                var loadedIdentity = new Loaded(verified.Intent, verified.Operation, context, selected.Handler);
                var result = await TerminalAsync(db, loadedIdentity, token);
                if (selected.Handler.IdentityConfirmation(context, verified.Intent.Payload, result.Receipt!) is not { } identity ||
                    identity.Role != binding.Role || identity.ValidationPayload != binding.ValidationPayload || identity.Audience != binding.Audience || identity.Authenticator != binding.Authenticator)
                    throw new InvalidDataException("Applied identity confirmation differs.");
                return loadedIdentity;
            }
        }
        if (owner.DesiredGeneration > inventory.Generation &&
            (owner.AppliedGeneration is null || owner.AppliedGeneration < owner.DesiredGeneration))
        {
            var desired = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
                row.DeploymentId == owner.Id && row.Generation == owner.DesiredGeneration, token);
            var graph = DurableOperationGraphCodec.Decode(desired.GraphJson);
            if (graph.HasIncompleteSupersession)
            {
                var update = graph.WorkloadUpdate?.Document;
                var member = update!.Members.Select(item => ((Guid?)item.ManagedIdentity, item.Component, item.Workload, item.PrepareDocuments))
                        .Concat(update.SupersededIncomplete!.InitialMembers.Select(item => (item.ManagedIdentity, item.Component, item.Workload, item.Documents)))
                        .SingleOrDefault(item => item.Item1 == binding.ManagedWorkloadId);
                if (member.Item1 is null) throw new InvalidDataException("Current corrective identity member unavailable.");
                if (member.Item4.Length > 0)
                {
                    var current = await DirectResourceAdmission.ReadPendingCorrectionAsync(db, owner, graph, token);
                    var frozen = update!.RetainedBindings.SingleOrDefault(item => item.Id == binding.Id && item.ManagedIdentity == binding.ManagedWorkloadId);
                    var owned = update!.RetainedObjects.SingleOrDefault(item => item.ManagedIdentity == binding.ManagedWorkloadId && item.Role == binding.Role);
                    if (current is null || !await ResourceContinuity.VerifyPendingCorrectionResourcesAsync(db, owner, graph, current, token) ||
                        frozen is null || frozen.Token != binding.ConcurrencyToken || binding.Status != "Prepared" ||
                        frozen.Contract != binding.Contract || frozen.Format != binding.Format || frozen.Payload != binding.ValidationPayload ||
                        owned is null || owned.OriginGeneration != inventory.Generation || owned.OriginOperation != inventory.OperationId ||
                        owned.Contract != inventory.Contract || owned.Format != inventory.Format || owned.Payload != inventory.Payload ||
                        binding.EnvironmentId != owner.EnvironmentRecordId)
                        throw new InvalidDataException("Current corrective identity authority differs.");
                    var verified = await AppliedMemberFacts.ReadActionAsync(db, owner.Id, inventory.Generation, inventory.OperationId,
                        binding.ManagedWorkloadId, inventory.Contract, token);
                    if (verified.Output.Payload != inventory.Payload || verified.Intent.ProviderId != binding.ProviderId ||
                        verified.Intent.ConfigurationRevision != binding.ConfigurationRevision ||
                        verified.Intent.Component != member.Item2 || verified.Intent.LocalId != member.Item3)
                        throw new InvalidDataException("Corrective identity terminal evidence differs.");
                    var selected = await ReadActionContextPinsAsync(db, desired, key, Subject(verified.Intent), verified.Intent.ActionContract,
                        verified.Intent.Marker, binding.ManagedWorkloadId, desired.Inputs(), graph, token, false, requireInstallation: true);
                    if (!selected.Handler.EstablishesIdentity || selected.Context.InstallationId != binding.InstallationId)
                        throw new InvalidDataException("Exact corrective identity registration unavailable.");
                    RequireActionContract(verified.Intent, selected.Context, selected.Handler);
                    var loadedIdentity = new Loaded(verified.Intent, verified.Operation, selected.Context, selected.Handler);
                    var result = await TerminalAsync(db, loadedIdentity, token);
                    if (selected.Handler.IdentityConfirmation(selected.Context, verified.Intent.Payload, result.Receipt!) is not { } identity ||
                        identity.Role != binding.Role || identity.ValidationPayload != binding.ValidationPayload ||
                        identity.Audience != binding.Audience || identity.Authenticator != binding.Authenticator)
                        throw new InvalidDataException("Corrective identity confirmation differs.");
                    return loadedIdentity;
                }
            }
        }
        if (pendingResourceOnly && inventory.Generation != owner.DesiredGeneration)
            throw new InvalidDataException("Exact retained identity required for supersession.");
        var historicalReference = purpose == OriginPurpose.AuthenticationIdentity;
        if (!historicalReference && await db.ApplicationDeployments.AsNoTracking().AnyAsync(row =>
            row.Id == inventory.DeploymentId && row.AppliedGeneration > inventory.Generation, token))
        {
            // Validate only immutable identity provenance for an already Completed predecessor.
            // Current preparation, permission and exact document associations are checked separately.
            var completed = await (from source in db.DeploymentGenerations.AsNoTracking()
                                   join checkpoint in db.GenerationStageCheckpoints.AsNoTracking()
                                       on new { source.DeploymentId, source.Generation } equals new { checkpoint.DeploymentId, checkpoint.Generation }
                                   where source.DeploymentId == inventory.DeploymentId && source.Generation == inventory.Generation &&
                                       checkpoint.Stage == InitialRetirementCompletion.Stage
                                   select source).SingleOrDefaultAsync(token);
            historicalReference = completed?.Inputs().Acquisitions.Resources.Any(resource => resource.Mode == ResourceAcquisitionMode.Reference) == true;
        }
        var loaded = historicalReference ? await LoadAuthenticationIdentityAsync(db, key, token) : await LoadReadAsync(db, key, token);
        if (loaded.Operation.State != nameof(DurableOperationState.Succeeded) || loaded.Intent.ManagedIdentity != binding.ManagedWorkloadId ||
            !loaded.Handler.EstablishesIdentity) throw new InvalidDataException("Confirmed identity origin unavailable.");
        await TerminalAsync(db, loaded, token);
        return loaded;
    }
}
