namespace Haby.Operator.Contracts;

/// <summary>Closed completion states; historical application is distinct from fresh confirmation.</summary>
public static class GenerationCompletionWire
{
    public static void Validate(bool currentReady, bool replayed, bool currentApplied, bool originalApplied,
        string? retirement, long? applied, string reason)
    {
        if (reason is not ("not-ready" or "applied" or "applied-suspended" or "applied-with-inactive-workload" or "inventory-conflict" or "prerequisite-incomplete" or
                "old-recipients-present" or "recipient-evidence-incomplete" or "reference-retirement-blocked" or
                "generation-superseded" or "current-authority-unavailable" or "unsupported-inventory" or "commit-unconfirmed") ||
            retirement is not null && (!Guid.TryParseExact(retirement, "D", out var id) || id == Guid.Empty) || applied is <= 0 ||
            currentApplied && ((!currentReady && reason is not ("applied-suspended" or "applied-with-inactive-workload")) || replayed || !originalApplied || retirement is null || applied is null || reason is not ("applied" or "applied-suspended" or "applied-with-inactive-workload")) ||
            originalApplied && (retirement is null || applied is null || reason is not ("applied" or "applied-suspended" or "applied-with-inactive-workload")) ||
            reason is "applied-suspended" or "applied-with-inactive-workload" && (currentReady || !originalApplied))
            throw new InvalidDataException("Invalid completion result.");
    }
    public static string NextAction(string reason) => reason switch
    {
        "applied" => "Use a new wait request for fresh readiness; replay is historical.",
        "applied-with-inactive-workload" => "Unheld inactive Workloads remain at zero. Use explicit positive scale to start them; held Workloads require start.",
        "applied-suspended" => "Check the current hold and Applied Start target before explicit start. A zero target releases the hold at zero. Replay is historical.",
        "not-ready" => "Inspect unfinished readiness; explicitly renew an expired observation attempt if needed.",
        "inventory-conflict" => "Inspect accepted inventory; nonempty retirement is unsupported by this build.",
        "prerequisite-incomplete" => "Inspect exact prerequisite evidence; completion cannot prepare or repair it.",
        "old-recipients-present" => "Inspect old recipients. After they leave, use a fresh wait request for the same generation.",
        "recipient-evidence-incomplete" => "Inspect recipient identities and observation access. Do not assume old recipients have left.",
        "reference-retirement-blocked" => "Inspect the referenced resource, active grants and consumers before retrying retirement.",
        "generation-superseded" => "Inspect the current accepted generation and observation attempt.",
        "current-authority-unavailable" => "Inspect current runtime authority; completion cannot restore revoked access.",
        "unsupported-inventory" => "Use a newly accepted Plan with supported frozen inventory; never backfill history.",
        "commit-unconfirmed" => "Inspect durable request history; do not assume rollback or replay external effects.",
        _ => throw new InvalidDataException("Unknown completion reason.")
    };
}
