using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Haby.Persistence.PostgreSql;

/// <summary>Immutable, installation-scoped acceptance guarded by PostgreSQL composite uniqueness.</summary>
public sealed class PostgreSqlConfigurationProfileStore(IDbContextFactory<ManifestCatalogDbContext> contexts)
    : IConfigurationProfileImportStore, IConfigurationProfileRevisionQuery, IConfigurationProfileVariantQuery
{
    public async ValueTask<ProfileCompareAndCreateResult> CompareAndCreateAsync(ConfigurationProfileRevision candidate,
        ImportAuditMetadata auditMetadata, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(auditMetadata);
        ArgumentNullException.ThrowIfNull(auditMetadata.ActorId);
        if (auditMetadata.ActorId.Length is 0 or > 256 || auditMetadata.ActorId.Any(char.IsControl))
            throw new ArgumentException("Invalid import actor.", nameof(auditMetadata));
        cancellationToken.ThrowIfCancellationRequested();
        var existing = await FindAsync(candidate.Reference, cancellationToken);
        if (existing is not null) return new(existing, false);
        var utc = auditMetadata.ImportedAt.ToUniversalTime();
        var row = new ProfileRevisionRow
        {
            ProfileId = candidate.Reference.ProfileId.Value,
            Revision = candidate.Reference.Revision,
            Variant = candidate.Variant?.Value,
            ModelVersion = ProfileSnapshotCodec.ModelVersion,
            SnapshotFormatVersion = ProfileSnapshotCodec.FormatVersion,
            Snapshot = ProfileSnapshotCodec.Encode(candidate),
            ActorId = auditMetadata.ActorId,
            // PostgreSQL timestamps have microsecond precision. Return the exact durable audit on first import too.
            ImportedAt = utc.AddTicks(-(utc.Ticks % 10))
        };
        var accepted = Rehydrate(row);
        try
        {
            await using var context = await contexts.CreateDbContextAsync(cancellationToken);
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            context.ProfileRevisions.Add(row);
            await context.SaveChangesAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // Once commit starts, wait for its confirmed outcome, including if the caller cancels.
            await transaction.CommitAsync(CancellationToken.None);
            return new(accepted, true);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_configuration_profile_revisions" })
        {
            // The losing transaction has been disposed/rolled back. Read the winner with an independent context.
            var winner = await FindAsync(candidate.Reference, cancellationToken)
                ?? throw new InvalidDataException("Accepted Profile revision is unavailable.");
            return new(winner, false);
        }
    }

    public async ValueTask<AcceptedConfigurationProfile?> FindAsync(ProfileRevisionRef reference,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await context.ProfileRevisions.AsNoTracking().SingleOrDefaultAsync(x =>
            x.ProfileId == reference.ProfileId.Value && x.Revision == reference.Revision, cancellationToken);
        return row is null ? null : Rehydrate(row);
    }

    public async ValueTask<IReadOnlyDictionary<ProfileId, ProfileRevisionRef>> ResolveAsync(
        IReadOnlyList<ProfileDecision.SelectVariant> choices, CancellationToken cancellationToken)
    {
        if (choices.Count == 0) return new Dictionary<ProfileId, ProfileRevisionRef>();
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        var resolved = await ReadVariantsAsync(context, choices, cancellationToken);
        return resolved.ToDictionary(profile => profile.Reference.ProfileId, profile => profile.Reference);
    }

    internal static async Task<ConfigurationProfileRevision[]> ReadVariantsAsync(ManifestCatalogDbContext context,
        IReadOnlyList<ProfileDecision.SelectVariant> choices, CancellationToken cancellationToken)
    {
        var matches = await VariantCandidates(context, choices).ToArrayAsync(cancellationToken);
        var requested = choices.ToDictionary(choice => choice.ProfileId);
        var resolved = new Dictionary<ProfileId, ConfigurationProfileRevision>(matches.Length);
        foreach (var row in matches)
        {
            var accepted = Rehydrate(row);
            var id = accepted.Reference.ProfileId;
            if (!requested.TryGetValue(id, out var choice) || accepted.Declaration.Variant != choice.Variant ||
                !resolved.TryAdd(id, accepted.Declaration))
                throw new InvalidDataException("Profile variant resolution is ambiguous or inconsistent.");
        }
        return [.. resolved.Values];
    }

    public async ValueTask<IReadOnlyDictionary<ProfileId, int>> ReadLatestAsync(
        IReadOnlyList<ProfileDecision.SelectVariant> choices, CancellationToken cancellationToken)
    {
        if (choices.Count == 0) return new Dictionary<ProfileId, int>();
        if (choices.Any(choice => choice.ExpectedRevision is not null))
            throw new ArgumentException("Latest Profile discovery takes only names.", nameof(choices));
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        var maxima = await VariantCandidates(context, choices)
            .Select(row => new { row.ProfileId, row.Revision }).ToArrayAsync(cancellationToken);
        return maxima.ToDictionary(row => ProfileId.Create(row.ProfileId), row => row.Revision);
    }

    private static IQueryable<ProfileRevisionRow> VariantCandidates(ManifestCatalogDbContext context,
        IReadOnlyList<ProfileDecision.SelectVariant> choices)
    {
        if (choices.Count > 64 || choices.Select(choice => choice.ProfileId).Distinct().Count() != choices.Count)
            throw new ArgumentException("Profile choices exceed the assignment scope.", nameof(choices));
        var ids = choices.Select(choice => choice.ProfileId.Value).ToArray();
        var variants = choices.Select(choice => choice.Variant.Value).ToArray();
        var expected = choices.Select(choice => choice.ExpectedRevision ?? 0).ToArray();
        return context.ProfileRevisions.FromSqlInterpolated($"""
            SELECT revision.*
            FROM unnest({ids}, {variants}, {expected}) AS choice(profile_id, variant, expected_revision)
            CROSS JOIN LATERAL (
                SELECT candidate.*
                FROM configuration_profile_revisions AS candidate
                WHERE candidate.profile_id = choice.profile_id AND candidate.variant = choice.variant
                    AND (choice.expected_revision = 0 OR candidate.revision = choice.expected_revision)
                ORDER BY candidate.revision DESC
                LIMIT 1
            ) AS revision
            """).AsNoTracking();
    }

    internal static async Task<ConfigurationProfileRevision[]> ReadExactAsync(ManifestCatalogDbContext context,
        IReadOnlyList<ProfileRevisionRef> references, CancellationToken cancellationToken)
    {
        if (references.Count == 0) return [];
        var ids = references.Select(reference => reference.ProfileId.Value).ToArray();
        var revisions = references.Select(reference => reference.Revision).ToArray();
        var rows = await context.ProfileRevisions.FromSqlInterpolated($"""
            SELECT profile.*
            FROM unnest({ids}, {revisions}) AS reference(profile_id, revision)
            JOIN configuration_profile_revisions AS profile
                ON profile.profile_id = reference.profile_id AND profile.revision = reference.revision
            """).AsNoTracking().ToArrayAsync(cancellationToken);
        if (rows.Length != references.Count) throw new InvalidDataException("Selected Profile revision is unavailable.");
        return rows.Select(row => Rehydrate(row).Declaration).ToArray();
    }

    internal static AcceptedConfigurationProfile Rehydrate(ProfileRevisionRow row)
    {
        if (row.ActorId is null || row.ActorId.Length is 0 or > 256 || row.ActorId.Any(char.IsControl))
            throw new InvalidDataException("Stored Profile audit is invalid.");
        var profile = ProfileSnapshotCodec.Decode(row.Snapshot, row.ProfileId, row.Revision,
            row.SnapshotFormatVersion, row.ModelVersion);
        if (profile.Variant?.Value != row.Variant) throw new InvalidDataException("Stored Profile name is inconsistent.");
        return new(profile, new(row.ActorId, row.ImportedAt));
    }
}
