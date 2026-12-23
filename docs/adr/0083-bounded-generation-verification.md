# ADR-083: Bound the cost of verifying an installed generation

- Status: Accepted for P4. Implementation tracked in [#455](https://github.com/hamstix/haby/issues/455).
- Date: 2026-12-20 (revised 2026-12-22)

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
   A superseding Plan carries forward actual changes and unresolved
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

### One Workload plan for initial, completed and interrupted installations

This decision revises the separate planning route in [ADR-052](0052-corrective-generations-for-incomplete-workload-rollout.md)
and retains its admission, handoff and recovery guarantees. Use one Workload
transition format and one calculation of effects in the existing operation
graph. Do not introduce a separate corrective planner, Actual table, recovery
engine or additional lifecycle states.

1. Compare accepted Desired with the requested target to authorize the change.
   Compute actions against the last confirmed state of each object. Start with
   Applied where present and account for confirmed effects of active work.
   A first installation can have no Applied and still own a database and a
   Deployment. Keep their direct receipts. For an update never sent, retain
   the actual previous object even when the previous target image differs.
2. Keep, create or update each member according to that evidence and the
   authorized target. Creation of a pending initial member requires positive
   proof of no dispatch. Missing evidence, unknown ownership or a different
   UID cannot authorize creation or takeover. Validate live preconditions at
   the effect boundary, including current companions of an adopted Workload.
   Reconcile uncertain writes before continuing. Do not walk old generations.
3. For an incomplete Workload rollout use the existing CreatePlan operation.
   The operator explicitly requests replacement in the selected Environment.

   `habyctl plan create orders --version 1.0.3 --supersede`

   The flag takes no value. Require no operator-supplied deployment ID,
   revision or generation. Resolve the exact Application version and unique
   incomplete installation on the Host in the planning decision. Bind the
   installation identity, current Desired, optional Applied, progress and
   obligations to the Plan. Reject absent, ambiguous, completed or unauthorized
   targets and conflicting preconditions. Never fall back to a fresh install.
   Review the superseded target, retained results, proposed effects and
   outstanding access obligations in the ordinary Plan.
4. Supersession requires confirmed ResourcesReady, a safe execution boundary,
   no uncertain writes and no retirement in progress. Preserve ADR-052's
   limits on changes, including Resource and Workload identity sets. Preserve
   the distinct admission rules for incomplete acquisitions under ADR-071.
   Do not repeat acquisition, grant or credential creation. An unchanged
   effective target continues the accepted generation.
5. Commit rechecks the exact Plan under the existing lock. Reject a changed
   incarnation, target, progress, authority or materialized input. Atomically
   accept the next Desired and fence the previous executor against dispatch,
   publication, revocation and completion. Concurrent commits have one winner.
   Replaying a committed Plan returns its original result. A new generation
   follows the current Desired even across multiple incomplete transitions.
6. Carry direct references to live preparations, recipients, publications,
   bindings and unresolved obligations. Do not copy previous manifests or
   credentials. Finish through the common readiness and retirement checks.
   Keep the last Applied until actual completion, even for a zero-write plan.
   Superseded generations never become Applied. Retain the current integrity
   checks for observations, attempts and full membership until equivalent
   protection is demonstrated.
7. After transport loss, inspect durable progress for the exact accepted
   generation. Reconcile an unknown outcome before issuing any new effect.
   Resume only outstanding authorized work. Never change the target of an
   execution in progress or blindly retry an uncertain operation. Keep
   approval separate from execution. The Host enforces safety at each RPC.
8. Replace the old graph format and specialized review fields under ADR-033.
   Reserve retired wire identifiers and reject incompatible input explicitly.
   Remove obsolete handlers and duplicate tests after moving unique assertions
   to the common path. Prove parity for initial partial success, mixed updates,
   successive replacements, adopted objects, competing commits, response loss,
   restart, stale evidence and retirement. Compare commands, rows and code
   size on matched scenarios before and after each change.

### Safe handoff between generations

Creating a Plan with `--supersede` leaves the current executor running.
Commit can transfer control at the next safe action boundary. Under the
existing lock, recheck the reviewed facts and atomically change Desired
and fence the old executor. If progress invalidates the Plan, require
fresh review. A failed transfer leaves the current generation in control.
Callers that require sequential completion can wait for Applied themselves.

After `ResourcesReady`, allow handoff between confirmed Submit actions
or after `WorkloadsSubmitted` without waiting for Ready or Applied. Use
one rule across generation sequences. Account for every member, confirmed
effect and outstanding obligation, prove ownership and prevent further
old writes. Unsent work may remain. An in-flight or uncertain write
blocks transfer. Once retirement starts, finish it under the current
generation. Use the existing journal and locks without an execution
queue, background dispatcher, new state table or cancellation command.

### Resolving a blocked execution

- After a lost reply, repeat ordinary execution for the same accepted
  generation. Inspect the original attempt and actual target. Continue
  from confirmed success or retry only when the adapter can prove it is
  safe. If the result remains unknown, identify the affected object and
  the prerequisite for proceeding. No separate recovery command is needed.
- Fix manifest errors with a new Application revision. Correct Provider
  settings at the Provider. If frozen inputs must change, use the normal
  Plan and Commit path within its admission rules. Neither change resolves
  an unknown write, changes an accepted Plan or authorizes a different
  physical target.

### Evidence for a superseding Workload transition

Extend the existing `WorkloadTransition` in the canonical operation graph.
Keep the last Applied reference only when the installation has one. Verify
its completion and full membership independently. A first installation can
explicitly lack Applied. The successor follows the exact superseded Desired
even if several generations separate it from Applied. Pin its accepted Plan,
fingerprint and original `ResourcesReady` checkpoint ID and hash. Verify
the referenced facts directly without copying earlier inputs or graphs.

When Applied exists, its `WorkloadAppliedBaseline` records the accepted
Plan, fingerprint, checkpoint ID and hash. Select the proof by whether
that generation declared Workloads.

- `Workload` requires `RetirementCompleted` and the complete Applied member
  set, with or without Resources. For a Workload alone, confirm the empty
  Resource stage without provisioning anything.
- `ResourceOnly` pins the exact currently Applied generation, accepted Plan,
  application revision, fingerprint and its own `ResourcesReady` ID and hash.
  Check the Commit, complete Resource results and direct dependencies, current
  rights and absence of conflicting Workload declarations or ownership.
  The first Workload Plan carries this one anchor in its version-2 initial
  inventory. No generation sequence or history-depth limit applies. A fresh
  installation has no such anchor. Reject incompatible inventories under
  [ADR-033](0033-development-compatibility-and-catalog-resets.md).
  When superseding the first Workload rollout, verify the same anchor and
  the incomplete rollout's separate Resource checkpoint.
  Require direct terminal or positive no-dispatch evidence for each member.

An empty or missing roster cannot establish either kind or authorize
creation. Keep the prior Applied until the successor actually completes.

Each superseded member must have exactly one of two origins.

- `ConfirmedExisting` identifies the managed object and its confirmed
  physical state through the terminal operation, attempt, intent and
  receipt. An unsent update leaves that physical state unchanged.
- `PositiveNeverDispatchedInitial` requires admission evidence for the
  initial member and positive proof that dispatch never occurred. It
  cannot authorize recreating an Applied member. A missing receipt alone
  proves nothing about dispatch. Reconcile a lost reply before proceeding.

A successor may retain a prior Applied `ConfirmedExisting` member in this
same transition. For example, G2 never changed the G1 Deployment and G3
requests the G1 state again. Verify the Applied member and current terminal
evidence against the authenticated live UID and full target projection.
An image match or a missing dispatch record cannot establish equality.
Resolve uncertain effects first. Independently validate the transition
from Desired to target and recheck ownership, permissions and expected
Desired under the Commit lock.

Decide `RetainsDeployment` and `RetainsDelivery` independently. For retained
delivery, verify the exact artifact, receipt, bootstrap, recipients and
current grants. Account for each retained or obsolete publication. Skip
preparation and effects only for work proved unnecessary.

Prove parity for configured and unconfigured returns, a changed image,
revocation, physical drift, restart and replay. Then delete the special
return-to-Applied representation and its planning and validation branches.
Keep the regression tests on the common path. Add no new persisted state.

When an intermediate Desired dispatched no work during a partial first
installation, keep the original member and checkpoint distinct from the
Desired being replaced. For example, generation 3 can replace generation 2
while the confirmed object and Resource checkpoint still come from
generation 1. Pin only the original subject, Provider, configuration,
contract and Placement identities and revisions on the existing member.

At Commit, revalidate the full membership under the same lock and accept
it atomically with the expected Desired change. An adjacent generation
link alone cannot prove membership. Where existing constraints fall short,
guard link insertion in the database against the exact successor Plan,
Commit, fingerprint and verified source membership. Remove the earlier
Plan read only after proving equivalent rejection of missing, swapped
or forged evidence and equivalent recovery after restart.

Use one set of outstanding preparation and publication obligations.
Carry exact direct references until terminal evidence proves discharge
and no live dependency remains. Omission cannot prove revocation.
Recheck current rights, claims and ownership before acting. Include the
complete transition in the Plan fingerprint. Reject legacy, mixed or
incomplete encodings under ADR-033 without backfill or automatic reset.

### Three operator commands for one transition

For example, to replace an incomplete rollout in the selected Environment:

```console
habyctl plan create orders --version 1.0.3 --supersede
habyctl plan commit orders
habyctl execute orders
```

- **Create** shows the exact target and effects for review. Supersession
  requires explicit consent only when replacing incomplete work.
- **Commit** accepts the exact reviewed Plan and records Desired. It does
  not provision Resources or submit Kubernetes changes. A lost reply is
  resolved against that same Plan before execution.
- **Execute** advances the exact accepted generation through outstanding
  Resource work, Workload submission where required, and readiness and
  retirement through Applied. Report pending, blocked or uncertain progress
  truthfully. An already applied target returns its result without writes.

### Stateless operator CLI

`habyctl` retains only connection, authentication and context settings.
The Host owns Plans, commit receipts, Desired, Applied and execution progress.
Each command can run on a different authorized machine. Do not persist a
local Plan selection, receipt, cursor or execution journal.

- For `plan commit orders`, the Host finds eligible Plans for the exact
  Application in the selected Environment. If none qualify, explain why
  approval cannot proceed. If several qualify, require explicit selection.
  Never pick by creation time. Show the selected Plan and require confirmation
  even for a single candidate. Commit only its exact ID. Recheck freshness
  and authority on the Host. If the reply is lost, resolve that same ID
  against its durable receipt before considering another Plan.
- For `execute orders`, resolve the current accepted Desired on every call.
  Show the Environment, Application, version, installation and generation
  before effects. Bind all steps to that exact target. If the installation
  or generation changes mid-command, stop and report the conflict. A later
  invocation by name addresses the then-current Desired. It cannot infer
  which generation a different machine previously saw.
- Keep exact Plan and generation selectors for automation and recovery.
  Unattended approval requires an explicit Plan ID. Use the exact generation
  when a retry must never advance a different target.

After a lost Kubernetes response, inspect the recorded operation and verify
its outcome before dispatch. If submission succeeded, continue observation.
If the result cannot be established, report the unresolved operation without
issuing it again.

Share the existing reconfigure advancement and recovery logic. Preserve the
individual ExecuteGeneration, SubmitGeneration and WaitGeneration RPCs and the
scope of their low-level commands. Add no workflow store or new lifecycle states.
Test create, commit, execute and recovery in separate CLI processes with
independent configuration directories. Cover competing Plans, context changes,
stale targets, lost replies, restart and completed replay without duplicate effects.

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

### One execution with two durable checkpoints

1. Advance the accepted Plan on the same deployment, generation and
   `ExecutionId`. Select the next permitted action in the existing execution
   path. Keep specialized Resource and Kubernetes handlers. Reuse the journal
   without adding a phase table, controller or parallel workflow.
2. Allow the caller to stop at `ResourcesReady` for external checks or
   migrations and continue the same execution to `WorkloadsSubmitted`.
   Submit requires that admission and its confirmed Resource checkpoint.
   It cannot begin provisioning. With no Workload, complete under the existing
   Applied rules without Submit. With no Resource obligations, prove the
   empty set and record the checkpoint directly.
3. Require explicit handoff consent before taking over an existing Workload
   or companion. Commit, supersession and retry cannot grant it. Later
   updates to an already managed member need no repeat handoff.
4. Return the minimal verified progress after commit. Avoid reading it all
   again to translate a Boolean result. Share exact immutable facts within
   the same decision only. Never pass credentials, authorization decisions
   or database contexts between phases. Independent calls, restarts and
   uncertain commits resolve progress from authoritative direct references.
5. Load the selected members' attempts and results in a bounded batch.
   Resume outstanding effects in dependency order. Reconcile uncertain
   writes against the exact attempt and target before any redispatch.
   Preserve the required adoption barrier before changing the Pod template
   and the fresh per-effect checks below.
6. Record `WorkloadsSubmitted` and release execution ownership atomically.
   A client timeout cannot release it. Remove a redundant release check
   only after verifying every writer, crash recovery and lost replies.
   Keep recovery for any valid intermediate state.
7. Keep Wait independent of the submission deadline. Observe outstanding
   readiness, old Pod termination and retirement obligations. Submission
   alone proves no readiness. Validate mutable observations before Applied
   and return completed results on replay without resubmission.
8. Preserve the boundaries of `ExecuteGeneration`, `SubmitGeneration` and
   `WaitGeneration`. The operator command can call them in sequence.
   Measure completion, progress reads, Submit entry, first write checks
   and release separately. Any RPC expansion requires a separate decision
   based on measured reconstruction cost across calls.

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

### Verify an atomic Resource group once per decision

For a Resource group such as a database and its dedicated login, load the
current Applied roster, terminal operations, attempts, outputs, receipt and
identity claims in bounded sets. Verify the complete group before using any
member. Match every claim to its Provider, namespace, value, association and
sharing rules. Reject missing, duplicate, foreign or substituted evidence.
Keep member-specific checks. Pass the verified typed result to configuration,
credential, delivery and readiness code within the same consistent decision.

Protect immutable facts at acceptance. Recheck current membership, ownership,
grants, credential versions, revocation and concurrency at the required
boundaries. After external observation, bind the result to the same group
and recheck mutable inputs under the transition lock. Never authorize a
different transition with a previous result. Use the existing group and
receipt contracts without introducing a cache or a second lifecycle.

Separate catalog validation from live Provider observation.

- Verify initial Reference and Adopt, changes to the endpoint, credentials,
  physical Resource or Binding, and explicit live diagnostics. Reconcile
  uncertain effects before proceeding.
- For an image or logging change with unchanged Resource inputs, observe
  externally only when required by the trusted adapter contract or applicable
  policy. Preserve existing checks unless omission is explicitly supported.
  Callers cannot disable them. Without a live check, external drift may remain
  undetected until the next observation. Never report fresh Provider health
  from stored evidence.
- A replay of a completed result uses its protected evidence without another
  external Resource check or any new authorization to act.

Compare Provision, Adopt and Reference on one build with the same database
and dedicated login topology, Binding, renderer, Workload and image change.
Vary only acquisition. Report catalog commands and external observations
and writes separately. Isolate setup, Check, first Wait and completed replay.
Keep the database-only and resource-free controls separate. Exercise missing
claims, swapped members, revocation, password drift and a concurrent change
between observation and finalization.

### Reduce the work in five measured stages

A second local measurement of the same image change counted 220 commands
in Plan, 346 in Commit, 396 in Execute, 1,728 in Submit and 1,210 in one
completed Wait (3,900 total). Use this as the comparison point for the
following stages. Keep one lifecycle and the existing journal.

1. Decide Deployment changes and document replacement independently in
   the existing update inventory. An image change still requires rollout
   evidence. Keep an existing publication by exact reference only when
   selected content, rendering inputs, secret versions, resource outputs,
   recipient identity, binding, audience and bootstrap contract remain
   equivalent and authorized. Respect any version visible to the recipient.
   Replace changed delivery through the ordinary path. Refuse missing
   authority. Test old and new Pods, a changed secret and revoked access.
2. Establish exact membership at completion. Protect against later insertion,
   deletion, substitution and mutation. Read direct typed facts in bounded
   sets, including publication revision, admitted Resource dependencies
   and actual confirmed effects of a partial transition. Keep unresolved
   obligations explicit. Remove repeated catalog reconstruction only after
   proving equivalent rejection of missing, forged or inconsistent evidence.
3. Submit derives outstanding effects from accepted inputs and durable
   progress. Skip unchanged preparation and publication. Reconcile uncertain
   dispatch before continuing and return the verified durable result.
4. When no retirement, corrective or uncertain work remains, Wait validates
   fresh rollout evidence and completes in one final locked decision.
   Otherwise preserve durable progress, recheck each affected permission and
   shared use, and verify closure before advancing Applied. Cleanup timing
   must never determine whether a recipient can access a document.
5. Plan binds validated inputs once. Commit rechecks their integrity, live
   authority and expected state. Execute can confirm an empty resource stage
   directly only after excluding outstanding acquisition, reuse, shared,
   protected and retirement obligations.

After **each stage**, report all five counts, total and change from both the
previous stage and 3,900. Keep the same configured generation 2 to 3 image
transition and observation outcome. Report historical reads, commands outside
the measured RPCs and actual effects. Track rows or bytes, elapsed time and
code size separately. Mark unavailable measurements explicitly. Investigate
regressions before proceeding. Keep pending Wait and replay outside this sum.

### Simplify the path from acquisition to Applied

Apply these rules within the five stages above. Revisit earlier design
choices where a simpler path preserves their guarantees.

1. Delete unused readers. Move unique negative and recovery assertions from
   test-only duplicates to the production path before removing the duplicates.
2. Capture ordinary object transitions at completion. Require that immutable
   snapshot thereafter. Missing proof blocks progress. Never reconstruct it
   from mutable progress or repair it on the next Commit.
3. Select the facts for the actual state once, then apply common Resource
   checks once. A completed correction needs positive current completion and
   direct terminal evidence. Keep unfinished, replacement and recovery
   obligations explicit. A failed current lookup cannot authorize a fallback.
4. Pass verified membership, outputs and recipients through the same decision
   under the boundaries above. Keep material access separately authorized.
5. Load distinct action and object keys in batches. Check each role, attempt,
   receipt and required confirmation against its exact member.
6. Bound lock scope by active, pending and retained obligations. Preserve
   conflict detection for concurrent insertions, replacement and revocation.
   At fixed active width compare rows touched at depths 1, 10 and 100 with
   growing receipt and credential history in the depth rehearsal.
7. Identify which data cleanup can reclaim while preserving immutable proof.
   Verify immediate access denial with cleanup stopped and safe cleanup replay.
8. After each stage report additions, deletions and net lines for production,
   tests and migrations separately, SQL commands per RPC and rows returned,
   written and locked. Compare with the previous stage and original baseline
   on matching inputs. Identify estimates and missing counters explicitly.
   Command counts alone cannot establish row counts.

Before merging #455, the project architect must personally review the final
candidate from acquisition input through Plan, Commit, Execute, Submit, Wait
and Applied, including delivery, retirement, recovery and replay. Trace
surviving alternative paths to a required behavior or remove them. Record the
reviewed revision, measurements and explicit decision. Changes after review
require review of the affected paths on the new revision. Independent review
and normal qualification remain required.

### Remove duplicate representations after unifying Workload planning

Keep accepted provenance, completed Applied membership, physical progress,
Desired and current permissions distinct. Simplify their use inside the
existing stages without adding another state model or a shared cache.

1. Decode and validate each canonical Resource admission once per decision.
   Retain the original provider, dependency and output selections for replay.
2. Return verified Resource results directly from validation. Start with
   ordinary reuse. Preserve exact ordering, preparation and membership checks
   before removing the second result builder for that path.
3. Share bounded reads of selected operations, attempts and outputs between
   single-member and group verification. Index by exact keys and reject
   missing, duplicate or foreign facts.
4. Use those same facts for receipt validation. Remove redundant group fields
   and repeated credential metadata reads within the same authority boundary.
   Preserve group completeness, individual claims and live access checks.
5. Use one handoff decision rule in Plan, Check and Commit. Re-evaluate it
   at each boundary. After proving parity, replace the separate post-Ready
   variants with the common transition evidence. Keep pre-ResourcesReady
   admission, unfinished acquisition, dispatch uncertainty and retirement
   distinct. Apply ADR-033 to incompatible formats.
6. Read the immutable Applied roster and its selected Workload actions in
   batches. Verify every member against its terminal evidence. Mutable
   physical progress cannot substitute for completed membership.
7. Let Preview consume the common reads and retain only the verified keys
   needed for membership checks. Reject duplicates. Preserve Unknown for
   incomplete evidence. Preview never grants execution authority.
8. Compute result identity once through a common canonical function. Keep
   scope-specific checks at the caller. Isolate historical audit reads from
   current execution and remove unreachable fallback branches.

Use the stage comparisons above. Count DML rows separately from returned
rows. Report lock-taking queries separately from measured locked rows.
Record effects and replay alongside cost so skipped work cannot look like
an improvement.

### Stage 4: separate access retirement from physical cleanup

1. Extend the existing Host expiry worker. Collect expired uncommitted
   Plans and unused temporary data in bounded, restartable batches. Recheck
   eligibility under the existing locks so concurrent Hosts can sweep safely.
2. Remove the sweep from Plan after checking all supported Host compositions.
   Enforce expiry at use and Commit even if the worker has never run.
3. Authorize each delivery against the exact recipient, binding and document
   in Applied or explicitly admitted active transition progress. Desired
   alone grants nothing. At the final Applied compare-and-swap, retire
   obsolete access atomically by changing effective membership. Retained
   publications stay usable by exact reference across generations. Preserve
   live shared uses and pending or corrective obligations. Missing or
   inconsistent authority denies access.
4. Defer physical collection of obsolete permissions and documents. Recheck
   references before removal. Preserve anything required for current use,
   recovery, audit or restore. If eligibility is uncertain, keep the data.
   External resources and provider credentials follow their own lifecycle.
5. Honor explicit revocation of a grant, secret or binding immediately,
   including during rollout. Worker delay creates no access grace period.
   An obsolete permission row alone must never authorize delivery.
6. Use existing catalog facts and the existing worker. Add no queue,
   separate journal or new infrastructure.

Test with cleanup stopped through rollover and restart. Prove that expired
Plans cannot commit, obsolete delivery fails, retained delivery works and
explicit revocation wins. Exercise interrupted and concurrent sweeps against
live references and Commit. Report sweep cost separately from the five RPCs
and include a real publication replacement alongside the image-only case.

### Verify the complete path without rebuilding the same evidence

Keep full corruption detection on normal reads. Moving integrity checks
to audit or restore alone would require a separate decision.

1. Bind the accepted Plan and Commit to the exact generation once per
   consistent decision. Separate that binding from current authorization.
   Recheck mutable state after external work, writes and lock changes.
2. Load the complete bounded action and readiness sets in batches. Use
   the same verified rows for validation and canonical hashes. Preserve
   byte order, limits, freshness and rejection of missing or extra rows.
3. Use one update finalizer. Skip preliminary retirement work only when
   there is positively no retirement, uncertainty or unfinished obligation.
   Keep Ready, live observations, competing completion and the final Applied
   compare-and-swap. For retirement, batch the full checks first. Narrow
   individual steps only after proving concurrent changes to related uses
   cannot invalidate them. Keep per-permission receipts and safe resume.
4. Enforce stable identities, membership and terminal links at write time.
   Prefer existing keys and constraints. For each removed check demonstrate
   equivalent refusal, including direct catalog mutations. Keep adapter
   validation, fresh observations, current grants and explicit revocation.
5. Pass verified results directly to nested readers. A transaction ID
   cannot authorize reuse. Retire the completed-read dictionary once
   explicit results preserve rejection and recovery on every caller.
6. Delete redundant passes and loaders after parity. Keep one execution
   path and the tests that prove its guarantees. Preserve genuine partial
   progress and recovery even when retiring obsolete corrective terminology.

Start with Wait without retirement, then shared evidence loading, then
retirement with 0, 1 and 10 obsolete permissions. Revisit Plan through
Submit and repeat the whole-path audit before CLI work. Compare each step
with its predecessor and the original matched case. Include transactions,
external calls, effects and elapsed time alongside code, commands and rows.
Reject changes that only shift work to another phase or hide it in the
database. Explain any added complexity by a measured benefit or a specific
guarantee.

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
