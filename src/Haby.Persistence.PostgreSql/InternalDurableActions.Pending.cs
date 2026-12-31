using System.Security.Cryptography;
using System.Text;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    internal static string RuntimeRequest(ProviderInput.Workload subject) =>
        "runtime-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subject.Component.Value + "/" + subject.Id.Value)));

    internal static string DeploymentRequest(ProviderInput.Workload subject) =>
        "submit-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("v1|" + subject.Component.Value + "|" + subject.Id.Value)));

    private static string AdditionRequest(ProviderInput.Workload subject, string role) => role switch
    {
        "deployment" => DeploymentRequest(subject),
        "service-account" => RuntimeRequest(subject),
        _ => WorkloadAdoptionAction.Request(subject, role)
    };

    // Only the anchored identities enter the Applied view. Every other row must have a current
    // action. Conversely, an orphan operation or intent never licenses an empty pending roster.
    internal static ManagedWorkloadRow[] SelectAppliedMembers(DeploymentGenerationRow source, Guid checkpoint,
        (WorkloadAddition Addition, Guid Placement)[] additions, Guid[] installedIds, ManagedWorkloadRow[] rows,
        DurableActionIntentRow[] intents, DurableOperationRow[] operations)
    {
        var installed = installedIds.ToHashSet();
        if (installed.Count != installedIds.Length || installed.Contains(Guid.Empty) ||
            rows.Length > installed.Count + additions.Length || rows.Select(row => row.Id).Distinct().Count() != rows.Length ||
            rows.Select(row => (row.Component, row.Workload)).Distinct().Count() != rows.Length)
            throw Invalid();
        var applied = rows.Where(row => installed.Contains(row.Id)).ToArray();
        if (applied.Length != installed.Count) throw Invalid();
        var byId = rows.ToDictionary(row => row.Id);
        var expected = new Dictionary<string, (WorkloadAddition Addition, Guid Placement, string Role)>(StringComparer.Ordinal);
        var subjects = new HashSet<(string, string)>();
        foreach (var (addition, placement) in additions)
        {
            var member = addition.Member;
            if (placement == Guid.Empty || !subjects.Add((member.Component, member.Workload))) throw Invalid();
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
            foreach (var item in member.Objects)
                if (!expected.TryAdd("effect-" + AdditionRequest(subject, item.Role), (addition, placement, item.Role))) throw Invalid();
        }
        if (applied.Any(row => subjects.Contains((row.Component, row.Workload)))) throw Invalid();
        var actions = new Dictionary<string, DurableOperationRow>(StringComparer.Ordinal);
        foreach (var operation in operations)
            if (expected.ContainsKey(operation.OperationId) && !actions.TryAdd(operation.OperationId, operation)) throw Invalid();
        var witnessed = new HashSet<Guid>();
        var markers = new HashSet<Guid>();
        foreach (var intent in intents)
        {
            if (!byId.TryGetValue(intent.ManagedIdentity, out var row) || row.Component != intent.Component || row.Workload != intent.LocalId)
                throw Invalid();
            if (installed.Contains(row.Id))
            {
                if (expected.ContainsKey(intent.OperationId)) throw Invalid();
                continue;
            }
            if (!expected.TryGetValue(intent.OperationId, out var entry) ||
                !actions.Remove(intent.OperationId, out var operation) || !markers.Add(intent.Marker)) throw Invalid();
            RequireAddedWitness(source, checkpoint, entry.Addition, entry.Placement, entry.Role, row, intent, operation);
            witnessed.Add(row.Id);
        }
        if (actions.Count != 0 || installed.Count + witnessed.Count != rows.Length) throw Invalid();
        return applied;

        static InvalidDataException Invalid() => new("Pending Workload inventory differs from the accepted release.");
    }

    // The full header census already authenticated every pending operation. Only
    // successful attempts may have materialized objects; no grant follows from membership.
    internal static async Task RequirePendingObjectsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow desired,
        WorkloadRelease release, Guid[] pending, DurableActionIntentRow[] intents, DurableOperationRow[] operations, CancellationToken token)
    {
        var pendingIntents = intents.Where(item => pending.Contains(item.ManagedIdentity)).ToDictionary(item => item.OperationId);
        var keys = operations.Where(item => pendingIntents.ContainsKey(item.OperationId) && item.State == nameof(DurableOperationState.Succeeded))
            .Select(item => (item.Generation, item.OperationId)).ToArray();
        var terminal = await AppliedMemberFacts.ReadSelectedActionsAsync(db, desired.DeploymentId, keys, token);
        var objects = await db.OwnedObjects.AsNoTracking().Where(item => pending.Contains(item.ManagedWorkloadId))
            .Take(keys.Length + 1).ToArrayAsync(token);
        var bindings = await db.RuntimeIdentityBindings.AsNoTracking().Where(item => pending.Contains(item.ManagedWorkloadId))
            .Take(pending.Length + 1).ToArrayAsync(token);
        if (objects.Length != keys.Length || terminal.Count != keys.Length || bindings.Length > pending.Length) throw Invalid();
        var byRole = objects.ToDictionary(item => (item.ManagedWorkloadId, item.Role));
        var identities = bindings.ToDictionary(item => item.ManagedWorkloadId);
        var installation = bindings.Length == 0 ? Guid.Empty :
            await db.InstallationIdentities.AsNoTracking().Where(item => item.Singleton == 1).Select(item => item.Id).SingleAsync(token);
        foreach (var action in terminal.Values)
        {
            var intent = action.Intent;
            RequireActionIntentShape(intent);
            if (Subject(intent) is not ProviderInput.Workload subject || release.Addition(subject) is not { } addition ||
                addition.Member.Objects.SingleOrDefault(item => AdditionRequest(subject, item.Role) == intent.RequestId) is not { } selected)
                throw Invalid();
            var role = selected.Role switch
            {
                "deployment" => "deployment",
                "service-account" => "runtime-identity",
                _ => "adopted-" + selected.Role
            };
            if (!byRole.Remove((intent.ManagedIdentity, role), out var owned) || owned.DeploymentId != desired.DeploymentId ||
                owned.Generation != desired.Generation || owned.OperationId != intent.OperationId || owned.Format < 1 ||
                owned.Contract != action.Output.Contract || owned.Payload != action.Output.Payload) throw Invalid();
            if (role == "runtime-identity" && (!identities.Remove(intent.ManagedIdentity, out var binding) ||
                binding.Role != role || binding.InstallationId != installation || installation == Guid.Empty ||
                binding.ProviderId != intent.ProviderId || binding.ConfigurationRevision != intent.ConfigurationRevision ||
                binding.EnvironmentId != desired.EnvironmentRecordId || InternalRuntimePublication.BindingState(binding).Status != "Prepared"))
                throw Invalid();
        }
        if (identities.Count != 0 || byRole.Count != 0) throw Invalid();

        static InvalidDataException Invalid() => new("Pending Workload materialization differs from the accepted action.");
    }

    internal static void RequireAdditionAdmission(DeploymentGenerationRow source, Guid checkpoint, WorkloadAddition addition,
        ProviderInput.Workload subject, Guid placement, ManagedWorkloadRow row, DurableActionIntentRow intent, DurableOperationRow operation)
    {
        if (addition.Member.Component != subject.Component.Value || addition.Member.Workload != subject.Id.Value ||
            placement == Guid.Empty || addition.Member.Objects.Where(item => AdditionRequest(subject, item.Role) == intent.RequestId)
                .ToArray() is not [var action])
            throw new InvalidDataException("Acquisition request is outside the accepted addition.");
        RequireActionIntent(intent, source, checkpoint);
        RequireAddedWitness(source, checkpoint, addition, placement, action.Role, row, intent, operation);
    }

    // This proves membership of an in-progress addition, never completion, ownership or a runtime grant.
    internal static void RequireAddedWitness(DeploymentGenerationRow source, Guid checkpoint, WorkloadAddition addition,
        Guid placement, string role,
        ManagedWorkloadRow row, DurableActionIntentRow intent, DurableOperationRow operation)
    {
        var member = addition.Member;
        if (!source.InternalEffects || source.DeploymentId == Guid.Empty || source.Generation <= 0 ||
            row.Id == Guid.Empty || row.DeploymentId != source.DeploymentId || row.ApplicationId != source.ApplicationRecordId ||
            row.EnvironmentId != source.EnvironmentRecordId || row.Component != member.Component || row.Workload != member.Workload ||
            row.ProviderId != member.Provider || row.TargetContract != addition.Target.Contract ||
            row.TargetFormat != addition.Target.Format || row.TargetPayload != addition.Target.Payload ||
            row.InitialAcquisitionJson != ResourceAcquisitionIntentCodec.EncodeWorkloadMember(member))
            throw new InvalidDataException("Pending Workload differs from the accepted addition.");

        var subject = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
        if (member.Objects.Where(item => item.Role == role).ToArray() is not [var item] ||
            item.Action is not (AdoptionObjectAction.Create or AdoptionObjectAction.Adopt) ||
            role == "service-account" && item.Action != AdoptionObjectAction.Create)
            throw new InvalidDataException("Pending Workload action is outside the accepted acquisition.");
        var index = Array.IndexOf(member.Objects, item);
        var contract = new InternalActionContract(intent.SubjectContract, intent.ProviderKind, intent.ConfigurationContract,
            intent.Implementation, intent.ActionContract, intent.InputFormat, intent.OutputContract);
        if (addition.ActionPins.Length != member.Objects.Length || addition.ActionPins[index] != WorkloadAddition.Pin(role, contract, intent.ObservationRecovery))
            throw new InvalidDataException("Pending Workload action differs from the accepted handler.");
        var request = AdditionRequest(subject, role);
        RequireActionHeader(intent);
        if (intent.InputFingerprint != source.Fingerprint || intent.CheckpointId != checkpoint ||
            intent.DeploymentId != source.DeploymentId || intent.Generation != source.Generation ||
            intent.SubjectKind != "Workload" || intent.Component != member.Component || intent.LocalId != member.Workload ||
            intent.ManagedIdentity != row.Id || intent.RequestId != request || intent.ActionMember != WorkloadAdoptionAction.Member(role) ||
            intent.ProviderId != member.Provider || intent.ConfigurationRevision != member.Configuration || intent.PlacementId != placement ||
            operation.DeploymentId != source.DeploymentId || operation.Generation != source.Generation ||
            operation.OperationId != intent.OperationId || operation.CreatedAt != intent.CreatedAt ||
            !Enum.TryParse<DurableOperationState>(operation.State, out var state) || !Enum.IsDefined(state) || state.ToString() != operation.State)
            throw new InvalidDataException("Pending Workload lacks a matching current intent and operation.");
    }
}
