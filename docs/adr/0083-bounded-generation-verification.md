# ADR-083: Bound the cost of verifying an installed generation

- Status: Accepted for P4. Implementation tracked in [#455](https://github.com/hamstix/haby/issues/455).
- Date: 2026-12-20 (revised 2026-12-21)

## Context

An installed Application can have hundreds of completed generations. Scaling
one Workload after a hundred updates should require the same evidence as
scaling it after one equivalent update, given the same current dependencies.

Today an update can load its baseline, verify the baseline's predecessor and
repeat completion, observation and ownership reads for each member. Several
phases of one operation can repeat that walk. Diagnostics on the maintenance
branch found similar growth in ordinary Submit and Wait. The measured
generations also differed in content, so they do not isolate the cost of
history alone.

## Decision

Keep two self-contained views of the installation and the progress of the
active transition. Use the existing generation pointers, typed records and
operation journal. The amount of work may depend on the current membership,
change and live dependencies. It must be independent of history depth.

1. **Applied** describes the last fully confirmed installation. It includes
   the effective membership, physical identities, bindings, configuration,
   recipients and evidence needed to use or change them.
2. **Desired** describes the complete accepted target. Plan derives it from
   current state and effective inputs. Commit checks the expected generation
   and concurrency token and persists the target and required operations
   together. Pending results cannot count as confirmed.
3. **Progress** records actual effects, pending work and uncertain outcomes in
   the existing journal. A partially changed cluster can differ from both
   views. After interruption, reconcile uncertain effects before dispatch.
   A corrective transition carries forward actual changes and unresolved
   obligations, including access that still needs retirement.
4. Plan, Commit, Execute, Submit, Wait, reconfiguration, maintenance and
   ordinary restart or replay must read **zero historical generation records**
   beyond the current views and active transition. Never reopen an old Plan,
   Commit or checkpoint to reconstruct a current fact, even by a single hop.
5. Share unchanged immutable facts by exact direct reference. For example,
   a Deployment first adopted in generation 1 can keep its confirmed UID and
   receipt at generation 100. Its current membership identifies that evidence
   directly. Reading it requires no generation 1 context. Keep such facts live
   while referenced. Avoid copying documents or secret material per generation.
6. Establish completeness on write. Validate exact membership, inputs, typed
   results and ownership. Protect the links and immutable evidence in the
   database. A status or digest alone is insufficient. At completion, verify
   readiness obligations and retirement evidence, then atomically advance
   Applied, finalize catalog access and claims, and record completion under
   the expected state. Never overwrite the confirmed baseline mid-transition.
7. Recheck mutable authority and external preconditions at each decision.
   Preserve current grants, credential version and revocation checks, shared
   uses, claims, holds, effective scale, UID, resource version and autoscaler
   checks. Preserve the distinctions in
   [ADR-080](0080-installed-application-lifecycle.md) between Applied,
   readiness and delivery.
8. Keep history for audit, explicit investigation and restore verification.
   A future rollback would plan a new target against current state. This
   decision introduces neither rollback nor history deletion.
9. Map each removed read to its invariant, write boundary, protection and
   refusal test. Remove superseded traversal and redundant tests once coverage
   is accounted for. Batch related reads within one consistent decision.
   Do not add a snapshot service, global cache or second journal.
10. Follow [ADR-033](0033-development-compatibility-and-catalog-resets.md).
    Refuse incompatible catalogs and fence incompatible writers. Never
    fabricate missing evidence, reset persistent data silently or fall back
    to historical traversal. Preserve current-build restore and recovery.

## Bound the cost of the current decision

A single configured Workload image change from generation 2 to 3 reached
Applied without detected reads of superseded generations. The public Host
still issued 5,799 database commands. Submit and Wait accounted for 4,732.
In Wait alone, each of eight baseline lookup families appeared 68 times.
Eliminating history traversal therefore addresses only part of the cost.

### Load and verify once

- Separate catalog reads from validation. Load the exact facts needed by the
  decision, then compare identities, membership and results in memory.
  Independent entry points must establish the same evidence.
- Pass checked inputs through the existing submission or observation path.
  Bind them to the installation, generation, accepted inputs, stage and
  purpose. Nested calls consume those facts without authenticating the
  enclosing stage again. Never accept a caller-supplied skip flag.
- For an empty resource graph, check that the accepted inputs permit an
  empty stage and that the exact ResourcesReady checkpoint matches. Missing
  evidence, pending acquisition or unaccounted reuse must still block progress.
- Return the verified recipients and resource checkpoint from configuration
  validation. Reuse them for publication within the same decision. Keep
  metadata checks independent of access to secret material.
- Read action intents, operations, attempts, receipts and confirmations by
  bounded sets of exact keys. Preserve optional confirmation and uncertain
  outcome rules. Reject missing, duplicate and foreign rows. Fetch independent
  collections separately when joining them would multiply results.

### Preserve decision boundaries

Submit validates the target, records dispatch intent, performs the external
action and confirms the outcome under fresh authority. Wait observes pending
members and records progress. A pending response should not reconstruct all
confirmed work. Before publishing Applied, validate the entire required set,
including retained members, readiness obligations and access retirement.

Immutable facts may be shared only while their identity and protection hold.
A transaction ID alone cannot establish this. Recheck mutable authority,
locks, expected generation, attempts, resource versions and relevant live
permissions at each required boundary. Invalidate affected decisions after
writes, lock changes, external calls or retries. Never hold a database
transaction across Kubernetes I/O. Preserve request identity, cancellation,
deadlines, restart and uncertain outcome reconciliation.

Remove redundant readers, caches, special cases and duplicate tests once
their guarantees have equivalent coverage. Prefer the existing typed
records and journal. Keep diagnostic stack tracing out of production.

### Initial command objectives

For one configured Workload, no application Resources and only an image
change, count each distinct EF command ID within its public RPC. The local
baseline used PostgreSQL and a controlled Kubernetes endpoint. It includes
one successful Wait and excludes setup, polling, replay and assertions.

| RPC | Observed commands | Initial objective |
| --- | ---: | ---: |
| Plan | 229 | 50 |
| Commit | 370 | 75 |
| Execute | 468 | 75 |
| Submit | 2,456 | 150 |
| Wait | 2,276 | 150 |
| Total | 5,799 | 500 |

These objectives guide implementation. Calibrate regression thresholds
after the first measured simplification. Report remaining gaps explicitly.
Measure pending Wait, replay and resource-bearing cases separately. Include
rows or payload bytes, elapsed time without profiling overhead and production
and test line deltas. Preserve all integrity and recovery checks regardless
of the command budget.

## Acceptance

- Establish a failing baseline on the public Host with real PostgreSQL.
  Start with an image-only update. Detect historical reads even when they
  return no rows. Verify that current identities and receipts are actually
  checked. Cover restart after partial effects and corrective updates.
  Compare equivalent image transitions at history depths 1 and 10, keeping
  topology, configuration, target change and observation outcome fixed.
  Separately compare 1 and 10 members at fixed depth. Include a simple lookup
  as a control. Verify Scale on the maintenance branch after integration.
- Count distinct database commands inside each RPC. Exclude fixture work,
  unrelated requests and assertions. Separate first execution, pending
  observation, completed observation and replay. Measure historical rows or
  payload volume as well as command count. A single query returning the whole
  history still violates the decision.
- Set regression budgets from measured results. Record before and after counts,
  elapsed observations and remaining costs. Use a bounded 100-generation
  rehearsal to check the trend separately from the fast regression path.
  Keep instrumentation test-only and report aggregates without SQL or values.
- Exercise stale and corrupt evidence, revocation, concurrent updates,
  interruption and replay after restart. Verify no duplicate external effects,
  no unauthorized delivery and no false Applied or Ready result. Retain the
  existing independent qualification and restore checks.
