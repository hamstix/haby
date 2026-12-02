using System.Globalization;
using System.Text.Json;
using Haby.Application;

internal sealed record ConfiguredWaitProof(Guid Deployment, long Generation, Guid Submitted, Guid SavedReady,
    Guid Retirement, ConfiguredWaitProof.Member ReadyMember)
{
    internal sealed record Member(string Subject, Guid Attempt, DateTimeOffset Deadline);

    internal static Member ReadRenewal(JsonElement reply, RolloutMember previous)
    {
        var data = ReadFreshData(reply, "deployment generation resume", "resumed");
        var renewal = ReadMember(data, previous.Subject, "NotObserved");
        if (data.GetProperty("currentReady"u8).GetBoolean() || data.GetProperty("currentApplied"u8).GetBoolean() ||
            previous.Attempt is null || renewal.Attempt == previous.Attempt || previous.Deadline is null || renewal.Deadline <= previous.Deadline)
            throw new InvalidOperationException("Configured renewal proof is not a new unobserved attempt.");
        return renewal;
    }

    internal static ConfiguredWaitProof ReadWait(JsonElement reply, Guid deployment, long generation, Member renewal)
    {
        var data = ReadFreshData(reply, "deployment generation wait", "observed");
        var member = ReadMember(data, renewal.Subject, "Ready");
        if (deployment == Guid.Empty || generation <= 0 ||
            data.GetProperty("appliedGeneration"u8).GetInt64() != generation ||
            !data.GetProperty("currentReady"u8).GetBoolean() || !data.GetProperty("currentApplied"u8).GetBoolean() ||
            !data.GetProperty("retirementCompleted"u8).GetBoolean() || member != renewal)
            throw new InvalidOperationException("Configured wait proof does not match the renewed generation and attempt.");
        return new(deployment, generation, ReadId(data, "submittedId"u8), ReadId(data, "savedReadyId"u8),
            ReadId(data, "retirementId"u8), member);
    }

    private static JsonElement ReadFreshData(JsonElement reply, string command, string outcome)
    {
        var data = reply.GetProperty("data"u8);
        if (reply.GetProperty("command"u8).GetString() != command || reply.GetProperty("outcome"u8).GetString() != outcome ||
            data.GetProperty("replayed"u8).GetBoolean())
            throw new InvalidOperationException("Configured readiness proof was not from the expected fresh command.");
        return data;
    }

    private static Member ReadMember(JsonElement data, string subject, string outcome)
    {
        var members = data.GetProperty("members"u8);
        if (data.GetProperty("total"u8).GetInt32() != 1 || members.GetArrayLength() != 1)
            throw new InvalidOperationException("Configured readiness proof requires one exact member.");
        var member = members[0];
        if (member.GetProperty("subject"u8).GetString() != subject || member.GetProperty("outcome"u8).GetString() != outcome ||
            !DateTimeOffset.TryParseExact(member.GetProperty("deadlineUtc"u8).GetString(), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var deadline) || deadline.Offset != TimeSpan.Zero)
            throw new InvalidOperationException("Configured readiness member identity or deadline is invalid.");
        return new(subject, ReadId(member, "attemptId"u8), deadline);
    }

    private static Guid ReadId(JsonElement value, ReadOnlySpan<byte> name)
    {
        if (!value.TryGetProperty(name, out var identifier) || !Guid.TryParseExact(identifier.GetString(), "D", out var id) || id == Guid.Empty)
            throw new InvalidOperationException("Configured readiness proof identity is invalid.");
        return id;
    }
}
