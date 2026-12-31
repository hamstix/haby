using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    internal static WorkloadComposition RequireReleaseComposition(WorkloadUpdateDocument update,
        IEnumerable<ProviderInput.Workload> previous, IEnumerable<ProviderInput.Workload> current)
    {
        var release = update.Release ?? throw new InvalidDataException("Release inventory unavailable.");
        var shared = update.Members.Select(item => Subject(item.Component, item.Workload)).ToArray();
        var added = release.Added.Select(item => Subject(item.Member.Component, item.Member.Workload)).ToArray();
        var removed = release.Removed.Select(item => Subject(item.Component, item.Workload)).ToArray();
        try
        {
            var result = WorkloadComposition.Compare(previous, shared.Concat(removed), current, shared.Concat(added));
            if (result.Shared.Length != shared.Length || result.Added.Length != added.Length || result.Removed.Length != removed.Length)
                throw new InvalidDataException("A release cannot replace a shared subject.");
            return result;
        }
        catch (WorkloadUpdateRefusedException)
        {
            throw new InvalidDataException("Release member inventory differs from the accepted transition.");
        }

        static ProviderInput.Workload Subject(string component, string workload) =>
            new(ManifestLocalId.Create(component), ManifestLocalId.Create(workload));
    }

    internal static bool UsesCurrentIdentityAction(WorkloadUpdateDocument update, ProviderInput.Workload subject)
    {
        if (update.Release is not { } release) return false;
        var shared = update.Members.Any(item => item.Component == subject.Component.Value && item.Workload == subject.Id.Value);
        var addition = release.Addition(subject);
        if (shared == (addition is not null) || addition is not null &&
            (addition.PrepareDocuments.Length == 0 || addition.Member.Objects.SingleOrDefault(item =>
                item.Role == "service-account")?.Action != AdoptionObjectAction.Create))
            throw new InvalidDataException("Release runtime identity is not an exact declared recipient.");
        return addition is not null;
    }

    internal async Task<PreparedRuntimeIdentity?> ObserveRetainedIdentityAsync(DurablePlanCommit accepted, ProviderInput.Workload subject,
        CancellationToken token, PublicationFailureTiming? timing = null)
    {
        Loaded original;
        RuntimeIdentityBindingRow binding;
        InternalActionResult saved;
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            var source = await InternalGenerationAuthority.RequireStageAsync(db, accepted, token);
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            if (graph.WorkloadUpdate is null) return null;
            await InternalGenerationAuthority.RequireCurrentStageAsync(db, source, token);
            if (UsesCurrentIdentityAction(graph.WorkloadUpdate.Document, subject)) return null;
            var managed = await db.ManagedWorkloads.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId && x.Component == subject.Component.Value && x.Workload == subject.Id.Value, token);
            var retained = managed is null ? null : await db.RuntimeIdentityBindings.AsNoTracking().SingleOrDefaultAsync(x => x.ManagedWorkloadId == managed.Id, token);
            if (retained is null)
            {
                if (graph.IncompleteSupersession?.InitialMembers.Any(item => item.Component == subject.Component.Value && item.Workload == subject.Id.Value) == true && (managed is null || !await db.OwnedObjects.AnyAsync(x => x.ManagedWorkloadId == managed.Id, token))) return null;
                throw new InvalidDataException("Confirmed runtime identity cannot be recreated.");
            }
            binding = retained;
            original = await RequireIdentityOriginCoreAsync(db, binding, OriginPurpose.HistoricalRead, token);
            saved = await TerminalAsync(db, original, token);
        }
        InternalActionResult observed;
        using (timing?.Measure(SubmissionPrefixTimingStage.IdentityProvider))
            observed = await original.Handler.ObserveAsync(original.Context, original.Intent.Payload, token);
        if (observed.Outcome != InternalActionOutcome.Confirmed || observed.Receipt is null ||
            !original.Handler.ValidateReceipt(original.Context, original.Intent.Payload, observed.Receipt, true) ||
            original.Handler.IdentityConfirmation(original.Context, original.Intent.Payload, observed.Receipt)?.ValidationPayload !=
                original.Handler.IdentityConfirmation(original.Context, original.Intent.Payload, saved.Receipt!)?.ValidationPayload)
            return new(subject, new(InternalActionOutcome.Refused, "retained-identity-unconfirmed"), binding.Id);
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            var source = await InternalGenerationAuthority.RequireStageAsync(db, accepted, token);
            await InternalGenerationAuthority.RequireCurrentStageAsync(db, source, token);
        }
        return new(subject, new(InternalActionOutcome.Confirmed, "retained-identity-confirmed"), binding.Id, InternalRuntimePublication.BindingState(binding));
    }

    private async Task<InternalActionContext> UpdateContextAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        InternalActionContext context, IInternalActionHandler handler, CancellationToken token, bool completedRead = false, int remaining = 256)
    {
        if (!handler.UpdatesObject) return context;
        if (remaining < 1) throw new InvalidDataException("Update context history exceeds bound.");
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        var inventory = graph.WorkloadUpdate?.Document ?? throw new InvalidDataException("Update inventory required.");
        var subject = context.Subject as ProviderInput.Workload ?? throw new InvalidDataException("Update Workload required.");
        var member = inventory.Members.Single(x => x.Component == subject.Component.Value && x.Workload == subject.Id.Value);
        if (member.RetainsDeployment) throw new InvalidDataException("Retained Workload has no update action.");
        if (member.ConfirmedExisting is { } confirmed)
        {
            if (inventory.SupersededIncomplete is null || handler is not IInternalWorkloadCorrectionPlanner)
                throw new InvalidDataException("Confirmed existing Workload transition unavailable.");
            var terminal = await AppliedMemberFacts.ReadConfirmedExistingAsync(db, source, member, member.OriginGeneration!.Value,
                 confirmed.OriginFingerprint ?? inventory.SupersededIncomplete.CheckpointFingerprint, handler.Contract.OutputContract, token);
            var intent = terminal.Intent;
            if (intent.SubjectContract != handler.Contract.Subject || intent.ProviderKind != handler.Contract.ProviderKind ||
                intent.ConfigurationContract != handler.Contract.Configuration || intent.Implementation != handler.Contract.Implementation || intent.InputFormat != handler.Contract.InputFormat)
                throw new InvalidDataException("Confirmed existing adapter differs.");
            var registeredOriginal = handlers.Where(candidate => candidate.Contract == new InternalActionContract(intent.SubjectContract, intent.ProviderKind,
                intent.ConfigurationContract, intent.Implementation, intent.ActionContract, intent.InputFormat, intent.OutputContract)).ToArray();
            if (registeredOriginal is not [IInternalWorkloadCorrectionPlanner adapter]) throw new InvalidDataException("Exact confirmed origin adapter unavailable.");
            var acquisition = inventory.Applied?.Kind != WorkloadAppliedBaselineKind.Workload
                ? null : PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies(await db.ManagedWorkloads.AsNoTracking()
                .Where(row => row.DeploymentId == source.DeploymentId).Take(513).ToArrayAsync(token));
            context = context with { ManagedIdentity = member.ManagedIdentity, RetainedAdoption = acquisition?.MemberFor(subject) };
            var physical = new CorrectivePhysicalWorkloadFact(new(context.Key.DeploymentId, DeploymentGeneration.Create(intent.Generation), OperationId.Create(intent.OperationId)),
                member.ManagedIdentity, intent.Marker, intent.Payload, terminal.Output.Payload);
            var physicalContext = context with
            {
                Key = physical.Operation,
                Marker = physical.Marker,
                Runtime = null,
                Update = null,
                MaintenanceTarget = member.Maintenance,
                ConfirmedFact = new(physical.Operation, member.ManagedIdentity, intent.Marker, intent.Payload, terminal.Output.Payload)
            };
            var captured = adapter.CapturePhysicalCorrection(physicalContext, context.Inputs, context.ApplicationVersion, physical, confirmed.DesiredDelta?.Document, confirmed.DesiredDelta?.Selection);
            if (captured.Confirmation != confirmed.Confirmation || captured.Delta != member.Delta ||
                (captured.Object is { } obj ? obj.Role != confirmed.Role || obj.Format != confirmed.Format || obj.Contract != confirmed.Contract ||
                    obj.Contract != terminal.Output.Contract || obj.Payload != terminal.Output.Payload : confirmed.Role is not null || confirmed.Format is not null))
                throw new InvalidDataException("Confirmed existing physical target differs.");
            AppliedMemberFacts.RequireCorrectivePhysicalMember(inventory.RetainedObjects, member.ManagedIdentity, terminal, captured.Object);
            var confirmedCompanions = handler is IInternalWorkloadUpdatePlanner named && named.UsesCompanionTransitions(context)
                ? await ReadConfirmedNamedUpdateCompanionsAsync(db, source, context, inventory, completedRead, token) : null;
            return context with
            {
                Update = new(physicalContext, member.Delta, intent.Payload, terminal.Output.Payload,
                new(inventory.ReplacedDesiredGeneration!.Value, graph.WorkloadUpdate!.Fingerprint, confirmed.Confirmation.Identity, physical, confirmed.DesiredDelta?.Document, confirmed.DesiredDelta?.Selection),
                CurrentCompanions: confirmedCompanions, Maintenance: member.Maintenance)
            };
        }
        var baseline = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == source.DeploymentId && row.Generation == inventory.BaselineGeneration, token);
        var roster = await AppliedMemberFacts.ReadRosterAsync(db, baseline, token, inventory.Release is not null ? source : null);
        var fact = roster.Facts.Single(row => row.ManagedWorkloadId == member.ManagedIdentity && row.Role == AppliedMemberFacts.PrimaryRole);
        var original = await AppliedMemberFacts.ReadActionAsync(db, fact, token);
        if (fact.FactGeneration != (member.OriginGeneration ?? inventory.BaselineGeneration) || fact.OperationId != member.Operation ||
            fact.AttemptId != member.Attempt || fact.ConfirmationId != member.Observation || original.Intent.Component != subject.Component.Value || original.Intent.LocalId != subject.Id.Value ||
            original.Intent.ManagedIdentity != member.ManagedIdentity || original.Intent.OutputContract != original.Output.Contract ||
            original.Intent.ProviderId.ToString() != context.Provider.Instance.ToString() || original.Intent.ConfigurationRevision != context.Provider.Configuration.Value ||
            member.TargetContract != handler.ManagedTarget(context)?.Contract || baseline.Generation >= source.Generation)
            throw new InvalidDataException("Original update action mismatch.");
        var version = await db.Revisions.AsNoTracking().Where(row => row.ApplicationRecordId == baseline.ApplicationRecordId && row.LocalRevisionNumber == baseline.RevisionNumber)
            .Select(row => row.ApplicationVersion).SingleAsync(token);
        var inputs = baseline.Inputs();
        var key = new DurableOperationKey(context.Key.DeploymentId, DeploymentGeneration.Create(fact.FactGeneration), OperationId.Create(fact.OperationId));
        var prior = context with
        {
            Key = key,
            Inputs = inputs,
            Provider = inputs.Providers.Entries[subject],
            ApplicationVersion = version,
            Marker = original.Intent.Marker,
            ManagedIdentity = member.ManagedIdentity,
            Runtime = null,
            Adoption = null,
            RetainedAdoption = null,
            Update = null,
            ConfirmedFact = await AppliedMemberFacts.PrimaryFactAsync(db, baseline, key, original, DurableOperationGraphCodec.Decode(baseline.GraphJson).WorkloadUpdate?.Document, token)
        };
        if (inventory.Release is not null)
        {
            var composition = RequireReleaseComposition(inventory, inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>(),
                context.Inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>());
            if (!composition.Shared.Contains(subject)) throw new InvalidDataException("Update is not a shared release member.");
            if (InternalResourceStage.ProvisionedRelease(context.Inputs, graph))
            {
                if (!InternalResourceStage.MatchesProvisionedRelease(inputs, DurableOperationGraphCodec.Decode(baseline.GraphJson),
                    context.Inputs, graph)) throw new InvalidDataException("Provisioned update differs from the accepted transition.");
                composition = composition with { ProvisionedTransition = true };
            }
            prior = prior with { ReleaseComposition = composition };
        }
        var retainedAcquisition = PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies(roster.Managed);
        if (retainedAcquisition is { } adopted)
        {
            var request = adopted.MemberFor(subject);
            prior = prior with { RetainedAdoption = request };
            context = context with { RetainedAdoption = request };
        }
        InternalWorkloadReplacementOrigin? replacement = null;
        if (inventory.ReplacedDesiredGeneration is { } replaced)
        {
            var plan = await db.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == source.PlanId, token);
            if (plan is null || !await UnusedWorkloadReplacement.IsAcceptedAsync(db, source, plan, token))
                throw new InvalidDataException("Update replacement provenance mismatch.");
            replacement = new(replaced);
        }
        prior = prior with
        {
            ReferenceRemovals = inventory.ReferenceRetirements?.Select(x => x.Resource).ToArray(),
            ReferenceReintroductions = inventory.ReferenceReintroductions?.Select(x => x.Resource).ToArray(),
            MaintenanceTarget = member.Maintenance
        };
        DurablePlanningInputs? appliedInputs = null;
        if (member.CurrentCompanions is { } companions)
        {
            var applied = await db.DeploymentGenerations.AsNoTracking().SingleAsync(item => item.DeploymentId == source.DeploymentId && item.Generation == inventory.BaselineGeneration, token);
            _ = await InitialRetirementCompletion.RequireProofAsync(db, applied, token);
            if (member.OriginGeneration is not null) appliedInputs = applied.Inputs();
            foreach (var companion in companions)
                await RequireExactCompanionOriginAsync(db, source, context, companion.Role[8..], companion, token);
        }
        return context with
        {
            ManagedIdentity = member.ManagedIdentity,
            Update = new(prior, member.Delta, original.Intent.Payload, original.Output.Payload, Replacement: replacement,
                RetainedThrough: member.OriginGeneration is null ? null : inventory.BaselineGeneration, AppliedInputs: appliedInputs, CurrentCompanions: member.CurrentCompanions, Maintenance: member.Maintenance)
        };
    }


    private static async Task<WorkloadUpdateObject[]> ReadConfirmedNamedUpdateCompanionsAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, InternalActionContext context, WorkloadUpdateDocument inventory, bool completedRead, CancellationToken token)
    {
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == source.DeploymentId, token);
        var applied = inventory.Applied is { Kind: WorkloadAppliedBaselineKind.Workload } prior ? prior :
            throw new InvalidDataException("Named companion prior Applied proof unavailable.");
        if (owner.AppliedGeneration == applied.Generation && owner.DesiredGeneration == source.Generation || owner.AppliedGeneration == source.Generation)
        {
            var baseline = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
            if (baseline?.Roster is not { } roster || (owner.AppliedGeneration == source.Generation
                ? baseline.Source.PlanId != source.PlanId || baseline.Source.Fingerprint != source.Fingerprint
                : baseline.Source.PlanId != applied.Plan || baseline.Source.Fingerprint != applied.Fingerprint ||
                    roster.Anchor.Id != applied.Completion || roster.Anchor.EvidenceFingerprint != applied.CompletionHash))
                throw new InvalidDataException("Named companion current Applied authority differs.");
            return await PostgreSqlDurableDeploymentPlanner.ReadConfirmedNamedCompanionsAsync(db, baseline, context, inventory, token);
        }
        if (!completedRead || owner.AppliedGeneration is not { } latestApplied || latestApplied <= source.Generation)
            throw new InvalidDataException("Named companion current owner changed.");

        // The accepted historical action may still reconstruct its exact frozen
        // dependency proof. This read never supplies current effect authority.
        var roles = PostgreSqlDurableDeploymentPlanner.NamedDependencyRoles(context);
        var selected = new List<WorkloadUpdateObject>();
        foreach (var role in roles)
        {
            var frozen = inventory.RetainedObjects.SingleOrDefault(item => item.ManagedIdentity == context.ManagedIdentity && item.Role == "Current/" + role)
                ?? inventory.RetainedObjects.SingleOrDefault(item => item.ManagedIdentity == context.ManagedIdentity && item.Role == role)
                ?? throw new InvalidDataException("Historical named companion evidence unavailable.");
            var companion = frozen with { Role = role };
            await RequireExactCompanionOriginAsync(db, source, context, role[8..], companion, token);
            selected.Add(companion);
        }
        return selected.ToArray();
    }

}
