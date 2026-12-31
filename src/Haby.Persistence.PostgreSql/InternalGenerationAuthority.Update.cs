using Haby.Application;
using Microsoft.EntityFrameworkCore;

using GroupProofs = System.Collections.Generic.Dictionary<(System.Guid Deployment, long Generation, string Group), Haby.Persistence.PostgreSql.ResourceObservationReceiptIntegrity.VerifiedDirectGroup>;

namespace Haby.Persistence.PostgreSql;

internal static partial class InternalGenerationAuthority
{
    private static async Task<DeploymentGenerationRow> RequireUpdateReadAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, CancellationToken token, GroupProofs? groupProofs = null)
    {
        var verified = await RequireCoreAsync(db, SourceReceipt(source), true, token, true, groupProofs: groupProofs);
        if (verified.GraphJson != source.GraphJson || verified.Fingerprint != source.Fingerprint || verified.PlanId != source.PlanId ||
            verified.ConfigurationJson != source.ConfigurationJson || verified.ProviderInputsJson != source.ProviderInputsJson || !source.InternalEffects)
            throw new InvalidDataException("Update read source mismatch.");
        await RequireCompletionOrCorrectiveDescendantAsync(db, verified, token);
        return verified;
    }

    internal static async Task RequireCurrentStageAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token,
        DurableOperationGraph? validatedGraph = null)
    {
        var graph = validatedGraph ?? DurableOperationGraphCodec.Decode(source.GraphJson);
        if (db.Database.CurrentTransaction is not null)
        {
            if (graph.WorkloadUpdate?.Document.Release is not null)
                await WorkloadSubmitInvocation.RequireReleaseExecutionAsync(db, source, graph, token);
            else if (!await PostgreSqlDeploymentExecutionAdmission.AllowsMutationAsync(db, source.DeploymentId, source.Generation, token))
                throw new InvalidDataException("Execution no longer authorizes a current stage transition.");
        }
        await RequireCurrentStageRightsAsync(db, source, token, graph);
    }

    // Planning may verify the exact current rights under its owner lock without
    // claiming the executor's active admission. Mutating callers retain the guard above.
    internal static async Task RequireCurrentStageRightsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token,
        DurableOperationGraph? validatedGraph = null)
    {
        var owner = await db.ApplicationDeployments.AsNoTracking().Where(x => x.Id == source.DeploymentId && x.DesiredGeneration == source.Generation)
            .Select(x => new { x.AppliedGeneration }).SingleOrDefaultAsync(token);
        if (owner is null)
            throw new InvalidDataException("Superseded generation cannot authorize current effects.");
        var graph = validatedGraph ?? DurableOperationGraphCodec.Decode(source.GraphJson);
        var inventory = graph.WorkloadUpdate?.Document;
        if (inventory is null) return;
        if (inventory.SupersededIncomplete is not null && inventory.Applied is { Kind: WorkloadAppliedBaselineKind.Workload } prior &&
            owner.AppliedGeneration != source.Generation)
        {
            if (owner.AppliedGeneration != prior.Generation) throw new InvalidDataException("Superseding maintenance baseline differs.");
            await InternalDurableActions.RequireMaintenanceBaselinesAsync(db, source.DeploymentId, prior.Generation, inventory.Members, token);
        }
        var bindingIds = inventory.RetainedBindings.Select(item => item.Id).Distinct().ToArray();
        var bindings = bindingIds.Length == 0 ? [] : await db.RuntimeIdentityBindings.AsNoTracking().Where(row => bindingIds.Contains(row.Id))
            .Take(bindingIds.Length + 1).ToArrayAsync(token);
        if (bindings.Length != bindingIds.Length) throw new InvalidDataException("Retained runtime binding inventory unavailable.");
        var bindingById = bindings.ToDictionary(row => row.Id);
        foreach (var retained in inventory.RetainedBindings)
        {
            if (!bindingById.TryGetValue(retained.Id, out var binding) || InternalRuntimePublication.BindingState(binding).Status != "Prepared" || binding.ConcurrencyToken != retained.Token ||
                (inventory.SupersededIncomplete is not null || inventory.Release is not null) && (binding.ManagedWorkloadId != retained.ManagedIdentity || binding.Contract != retained.Contract ||
                    binding.Format != retained.Format || binding.ValidationPayload != retained.Payload))
                throw new InvalidDataException("Retained runtime binding no longer authorizes preparation.");
        }
        var publications = inventory.RetainedPublications.Concat(inventory.ObsoletePublications).ToArray();
        var permissionIds = publications.Select(item => item.Permission).Distinct().ToArray();
        var permissions = permissionIds.Length == 0 ? [] : await db.RuntimeConfigurationPermissions.AsNoTracking().Where(row => permissionIds.Contains(row.Id))
            .Take(permissionIds.Length + 1).ToArrayAsync(token);
        if (permissions.Length != permissionIds.Length) throw new InvalidDataException("Retained runtime permission inventory unavailable.");
        var permissionById = permissions.ToDictionary(row => row.Id);
        foreach (var retained in publications)
        {
            if (!permissionById.TryGetValue(retained.Permission, out var permission) || InternalRuntimePublication.PermissionState(permission) is not { Status: "Published" } ||
                permission.ConcurrencyToken != retained.PermissionToken || permission.BindingId != retained.Binding || permission.RevisionId != retained.Revision ||
                retained.OriginHash is not null && (permission.LastRequest != retained.Request || ResourcesReadyCheckpointCodec.Hash(permission.OriginPayload) != retained.OriginHash))
                throw new InvalidDataException("Retained runtime permission no longer authorizes preparation.");
        }
    }

    private static async Task RequireUpdateBaselineAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ApplicationDeploymentRow owner, DurableOperationGraph graph, WorkloadUpdateDocument update, CancellationToken token,
        bool readOnly, bool exactInheritedAcquisitions, GroupProofs? groupProofs = null)
    {
        var inputs = source.Inputs();
        if (update.ReplacedDesiredGeneration is not null)
        {
            var replacement = await db.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == source.PlanId, token);
            if (replacement is null || update.ReplacedDesiredGeneration != source.Generation - 1 ||
                update.BaselineGeneration != update.ReplacedDesiredGeneration - 1 ||
                !await UnusedWorkloadReplacement.IsAcceptedAsync(db, source, replacement, token))
                throw new InvalidDataException("Update replacement provenance mismatch.");
        }
        var provisioned = InternalResourceStage.ProvisionedRelease(inputs, graph);
        if (graph.Retirement is not null || update.Deployment != source.DeploymentId || update.TargetGeneration != source.Generation ||
            update.TargetGeneration != (update.ReplacedDesiredGeneration ?? update.BaselineGeneration) + 1 || (!readOnly && owner.AppliedGeneration != update.BaselineGeneration || readOnly && owner.AppliedGeneration != update.BaselineGeneration && owner.AppliedGeneration < source.Generation) ||
            graph.Baseline?.Generation != update.BaselineGeneration || graph.Baseline.Deployment.ToString() != source.DeploymentId.ToString() ||
            graph.Baseline.Fingerprint != update.Fingerprint || !provisioned && graph.RetainedResources.Count != 0 ||
            !provisioned && !InternalResourceStage.HasReferenceReintroductions(inputs, graph) &&
                (graph.Nodes.Count != 0 || graph.ReusedResources.Count != inputs.Providers.Declaration.Spec.Resources.Count) ||
            !provisioned && graph.ReusedResources.Any(x => x.Reintroduced) ||
            (graph.ReusedResources.Count > 0 || graph.RetainedResources.Count > 0 || InternalResourceStage.FinalReferenceRetirement(graph) ||
                update.ReferenceReintroductions is { Length: > 0 }) &&
            !await ResourceContinuity.ValidateAsync(db, source.DeploymentId, graph, token,
                referenceHistory: readOnly && owner.AppliedGeneration > source.Generation, groupProofs: groupProofs))
            throw new InvalidDataException("Update baseline authority mismatch.");
        var baseline = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == source.DeploymentId && x.Generation == update.BaselineGeneration, token);
        baseline = await RequireReadAsync(db, baseline, token, groupProofs);
        if (provisioned && (!InternalResourceStage.MatchesProvisionedRelease(baseline.Inputs(),
                DurableOperationGraphCodec.Decode(baseline.GraphJson), inputs, graph) ||
            !await ResourceContinuity.ValidateCurrentAdmissionsAsync(db, source, inputs, graph, token) ||
            await db.CurrentResourceManagement.AsNoTracking().CountAsync(row => row.Deployment == owner.Id &&
                row.SourceGeneration == source.Generation && row.Environment == owner.EnvironmentRecordId &&
                row.Application == owner.ApplicationRecordId, token) != graph.Nodes.Select(node => node.ResourceId).Distinct().Count()))
            throw new InvalidDataException("Provisioned release baseline differs.");
        if (exactInheritedAcquisitions && !baseline.Inputs().Acquisitions.Resources.SequenceEqual(inputs.Acquisitions.Resources))
        {
            // New Provision operations have no inherited acquisition. Every surviving
            // protected group must still match its original admission exactly.
            var returned = graph.ReusedResources.Where(item => item.Reintroduced).ToArray();
            var retained = graph.RetainedResources.Select(item => item.Resource).ToHashSet();
            var inherited = baseline.Inputs().Acquisitions.Resources;
            var fresh = graph.Nodes.Select(node => node.ResourceId).ToHashSet();
            if (!provisioned || fresh.Count != 0 && (returned.Length != 0 || retained.Count != 0) ||
                returned.Length != 0 && retained.Count != 0 ||
                inherited.Any(item => retained.Contains(item.Resource) && item.Mode != ResourceAcquisitionMode.Provision) ||
                !inherited.Where(item => !retained.Contains(item.Resource)).SequenceEqual(inputs.Acquisitions.Resources
                    .Where(item => !fresh.Contains(item.Resource) && !returned.Any(resource => resource.Resource == item.Resource))))
                throw new InvalidDataException("Inherited protected acquisition authority mismatch.");
            var returnedIds = returned.Select(item => item.ManagementId).ToArray();
            var heads = await db.CurrentResourceManagement.AsNoTracking().Where(row => row.Deployment == owner.Id &&
                returnedIds.Contains(row.Id)).ToArrayAsync(token);
            var active = await DirectResourceAdmission.ReadBatchAsync(db, heads, token);
            if (active.Count != returnedIds.Length || returned.Any(item =>
                !ResourceContinuity.MatchesReturnedAcquisition(active[item.ManagementId], inputs, graph, item)))
                throw new InvalidDataException("Returned acquisition differs from its original group.");
        }
        // RequireReadAsync already validated the complete initial completion proof.
        var roster = await AppliedMemberFacts.ReadRosterAsync(db, baseline, token,
            update.Release is not null ? source : null);
        var completion = roster.Anchor;
        var proof = System.Text.Json.JsonSerializer.Deserialize(completion.EvidenceJson, InitialCompletionMetadata.Default.InitialCompletionProof)!;
        if (baseline.PlanId != update.Plan || baseline.Fingerprint != update.Fingerprint ||
            baseline.EnvironmentRecordId != source.EnvironmentRecordId || baseline.ApplicationRecordId != source.ApplicationRecordId ||
            proof.Id != update.Completion || completion.EvidenceFingerprint != update.CompletionHash)
            throw new InvalidDataException("Original update completion proof mismatch.");
        var managed = roster.Managed;
        var subjects = inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>().ToArray();
        var removed = update.Release?.Removed ?? [];
        if (managed.Length != update.Members.Length + removed.Length ||
            subjects.Length != update.Members.Length + (update.Release?.Added.Length ?? 0))
            throw new InvalidDataException("Complete update member inventory required.");
        var baselineUpdate = DurableOperationGraphCodec.Decode(baseline.GraphJson).WorkloadUpdate?.Document;
        var facts = roster.Facts.Where(fact => fact.Role == AppliedMemberFacts.PrimaryRole).ToDictionary(fact => fact.ManagedWorkloadId);
        var retiring = removed.Select(item => item.ManagedIdentity).ToHashSet();
        var introduced = baselineUpdate?.Release?.Added ?? [];
        var previousAdditions = introduced.ToDictionary(item => (item.Member.Component, item.Member.Workload));
        var selected = managed.Where(item => retiring.Contains(item.Id) || previousAdditions.ContainsKey((item.Component, item.Workload)))
            .Select(item => item.Id).ToHashSet();
        var actions = await AppliedMemberFacts.ReadActionsAsync(db, roster.Facts.Where(fact =>
            fact.Role == AppliedMemberFacts.PrimaryRole || selected.Contains(fact.ManagedWorkloadId)).ToArray(), token);
        if (removed.Length != 0 || introduced.Length != 0)
        {
            var checkpoint = introduced.Length == 0 ? Guid.Empty :
                (await DurableAggregateCompletion.ReadStoredCheckpointAsync(db, baseline, token))?.Proof.Id ??
                throw new InvalidDataException("Applied release lacks its Resource checkpoint.");
            InternalDurableActions.RequireReleaseOrigins(baseline, roster, removed, introduced, actions, checkpoint);
        }
        foreach (var member in update.Members)
        {
            var stable = managed.SingleOrDefault(x => x.Id == member.ManagedIdentity && x.Component == member.Component && x.Workload == member.Workload);
            var subject = subjects.SingleOrDefault(x => x.Component.Value == member.Component && x.Id.Value == member.Workload);
            if (stable is null || subject is null || stable.EnvironmentId != source.EnvironmentRecordId || stable.ApplicationId != source.ApplicationRecordId ||
                stable.TargetContract != member.TargetContract || stable.TargetFormat != member.TargetFormat || stable.TargetPayload != member.TargetPayload ||
                stable.ProviderId.ToString() != inputs.Providers.Entries[subject].Instance.ToString()) throw new InvalidDataException("Update managed target mismatch.");
            if (member.ConfirmedExisting is not null) throw new InvalidDataException("Unexpected incomplete Workload member.");
            var carried = baselineUpdate?.Members.SingleOrDefault(x => x.ManagedIdentity == member.ManagedIdentity);
            if (baselineUpdate is not null && carried is null && baselineUpdate.Release?.Addition(subject) is null &&
                baselineUpdate.SupersededIncomplete?.InitialMembers.SingleOrDefault(item => item.Component == member.Component && item.Workload == member.Workload &&
                    (item.ManagedIdentity is null || item.ManagedIdentity == member.ManagedIdentity)) is null)
                throw new InvalidDataException("Applied initial member was not in the accepted transition.");
            var expectedOrigin = carried is { RetainsDeployment: true }
                ? carried.OriginGeneration ?? baselineUpdate!.BaselineGeneration : baseline.Generation;
            var origin = member.OriginGeneration ?? baseline.Generation;
            var written = carried is { RetainsDeployment: true } ? carried.RetainedMaintenanceRequest : carried?.Maintenance?.Request;
            var bridge = carried?.RetainedReplicas;
            if (member.RetainsDeployment && (member.WrittenScaleSuperseded != (carried?.WrittenScaleSuperseded ?? false) ||
                member.RetainedReplicas != bridge && (member.RetainedReplicas is not { } changed ||
                    member.Maintenance is not { } scale || scale is { StopReference: null, EffectiveReplicas: 0 } || changed.Request != scale.Request ||
                    bridge is not null && bridge.OriginalDeclared != changed.OriginalDeclared)))
                throw new InvalidDataException("Retained replica authority differs.");
            if (origin != expectedOrigin || member.RetainsDeployment && member.RetainedMaintenanceRequest != written ||
                carried is { RetainsDeployment: true } &&
                (carried.Operation != member.Operation || carried.Attempt != member.Attempt || carried.Observation != member.Observation))
                throw new InvalidDataException("Update retained action origin mismatch.");
            if (!facts.TryGetValue(member.ManagedIdentity, out var fact) || fact.FactGeneration != origin || fact.OperationId != member.Operation ||
                fact.AttemptId != member.Attempt || fact.ConfirmationId != member.Observation ||
                !actions.TryGetValue((member.ManagedIdentity, AppliedMemberFacts.PrimaryRole), out var action) ||
                action.Intent.Component != member.Component || action.Intent.LocalId != member.Workload)
                throw new InvalidDataException("Update original action proof mismatch.");
            if (carried is { RetainsDeployment: true })
                AppliedMemberFacts.RequireRetainedOrigin(baselineUpdate!, carried, action);
            else if (action.Intent.InputFingerprint != baseline.Fingerprint)
                throw new InvalidDataException("Update writer fingerprint differs.");
            if (member.RetainsDeployment)
                AppliedMemberFacts.RequireRetainedOrigin(update, member, action);
        }
        var objects = await db.OwnedObjects.AsNoTracking().Where(x => x.DeploymentId == source.DeploymentId).ToArrayAsync(token);
        // Only the explicit release roster has authenticated these current terminal objects.
        if (roster.PendingIds.Length != 0) objects = objects.Where(item => !roster.PendingIds.Contains(item.ManagedWorkloadId)).ToArray();
        if (update.RetainedObjects.Any(x => !objects.Any(o => o.ManagedWorkloadId == x.ManagedIdentity && o.Role == x.Role &&
            o.Contract == x.Contract && o.Format == x.Format && o.Payload == x.Payload && o.Generation == x.OriginGeneration && o.OperationId == x.OriginOperation)))
            throw new InvalidDataException("Original owned object inventory mismatch.");
        var ids = managed.Select(x => x.Id).ToArray();
        var bindings = await db.RuntimeIdentityBindings.AsNoTracking().Where(x => ids.Contains(x.ManagedWorkloadId)).ToArrayAsync(token);
        if (update.RetainedBindings.Any(x => !bindings.Any(b => b.Id == x.Id && b.ManagedWorkloadId == x.ManagedIdentity &&
            b.Contract == x.Contract && b.Format == x.Format && b.ValidationPayload == x.Payload))) throw new InvalidDataException("Original binding inventory mismatch.");
        if (objects.Length != update.RetainedObjects.Length || bindings.Length != update.RetainedBindings.Length)
            throw new InvalidDataException("Owned object or binding inventory differs.");
        var publications = update.RetainedPublications.Concat(update.ObsoletePublications).ToArray();
        var retainedIds = update.Members.Where(x => x.RetainsDeployment || x.RetainsDelivery).Select(x => x.ManagedIdentity).ToHashSet();
        var retainedBindings = update.RetainedBindings.Where(x => retainedIds.Contains(x.ManagedIdentity)).Select(x => x.Id).ToHashSet();
        var baselinePublications = proof.Publications.Select(x => new WorkloadUpdatePublication(x.Permission, x.Binding,
            x.Revision, x.PermissionToken, x.BindingToken, x.Request, x.Receipt, x.ReceiptHash))
            .Concat(baselineUpdate?.RetainedPublications ?? []).ToArray();
        if (baselinePublications.Length != publications.Length || publications.Select(x => x.Permission).Distinct().Count() != publications.Length ||
            update.RetainedPublications.Any(x => !retainedBindings.Contains(x.Binding)) ||
            update.ObsoletePublications.Any(x => retainedBindings.Contains(x.Binding)) || !publications.ToHashSet().SetEquals(baselinePublications))
            throw new InvalidDataException("Complete old publication inventory required.");
    }
}
