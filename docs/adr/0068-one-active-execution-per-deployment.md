# ADR-068: One active execution per deployment

> P3.5 amendment ([ADR-071](0071-direct-plans-and-workload-adoption.md), accepted, implementation pending). Synchronize replacement with the same Deployment execution admission. Superseded generations cannot resume or advance.

- Status: Accepted; implementation pending
- Date: 2026-12-05
- Extends [ADR-065](0065-explicit-resource-stage-before-workload-advance.md) and [ADR-066](0066-workload-adoption-and-explicit-resource-authority.md).

## Decision

An authenticated Execute admits one durable execution of an exact Plan and generation for a deployment (Environment and Application). In a short transaction, verify operator authority, the desired generation and eligibility, then atomically claim the deployment and record the execution identity and initiating actor. Concurrent admissions must yield a single winner. An authenticated exact duplicate returns the existing execution; a competing execution receives an explicit in-progress conflict. Other deployments proceed independently.

Import and planning may proceed while the execution is active. A Commit that would replace its desired generation must report a conflict until the claim is released. The claim survives Host restart and the ResourcesReady handoff. The explicit Workload Submit required by ADR-065 continues the same execution. It remains an authenticated operator RPC, including any required adoption handoff. Revoking the initiating operator token denies subsequent RPCs with that token. It does not cancel accepted server work. Another authorized administrator can continue the same execution. The execution identity is an identifier, never a bearer credential.

## Workload effects and recovery

Separate immutable generation facts from current permission to perform an action. Verify the frozen Resource history once for the execution and pass the verified facts to its steps; after losing the in-memory result, reconstruct it once from authoritative evidence. This decision grants no new issuance authority to a catalog writer. Resource membership or historical success alone cannot authorize secret use, delivery or Provider access.

At each mutating step, verify the active execution, exact operation and immediate dependencies, current required Resource/Provider authority, and attempt state. Bind the dispatch marker to the attempt before external I/O. Preserve Kubernetes identity, UID and ownership checks. After the call, conditionally record its outcome for that attempt. Never hold a database transaction across a network request. Concurrent continuations of the same execution must not duplicate dispatch.

A confirmed Submitted transition and release of the claim must be atomic, or equivalently recoverable without a second effect. Wait observes readiness separately and retains the existing generation fences for Applied. For an execution with no Workloads the terminal Resource outcome provides its normal release boundary. A definitive terminal stop may release the claim; a resumable stop, uncertain outcome, client disconnect or timeout alone cannot release it. Recovery observes or resumes the original attempt. Cancellation and forced takeover APIs are outside this decision.

## Provider validation inputs

Deployment Load is the first implementation site. At the start of one logical Provider validation step, capture the complete operation outputs and reservations in its existing scope from one consistent database snapshot. All validators in that step receive the same captured inputs. A concurrent reservation committed after capture becomes visible to the next step. Each new validation captures its own inputs. Use exact scope predicates and preserve the full input collections available to the validators.

Enforce external-name exclusivity atomically when writing the reservation. Immediately before each external action, independently check the active execution, attempt state, required authority and applicable UID and ownership. The snapshot grants no authority across steps and requires no Submit-wide lock.

Verify on PostgreSQL that an independent writer commits a scoped reservation between two validators in one step: both see the original set and the next step sees the committed reservation. Repeat the full public Submit measurement on the same scenario, including confirmation and fresh response, against the combined baseline of 13,108 completed SQL commands and 18.353 seconds.

## Admission of each external action

Take one fresh, consistent catalog snapshot of the authority predicates required for the exact external action. Check the active execution, eligible attempt and required permissions. In the same short transaction, conditionally record the dispatch marker for that attempt. Only the successful owner of a committed marker may dispatch. A superseded or duplicate attempt cannot acquire a second dispatch right. Preserve the existing lock order and release database locks before external I/O.

A revocation committed before the snapshot denies the action. A revocation committed after the snapshot permits the already admitted attempt to proceed; the next action takes a fresh snapshot and observes that revocation. A failed admission transaction grants nothing. Do not share an admission decision across actions, retries or the entire Submit. An uncertain dispatched attempt follows observation and recovery. Kubernetes UID and ownership checks, authentication of new RPCs, and authorization at actual secret use or delivery retain their existing boundaries.

Use independent PostgreSQL transactions to cover revocation before capture, revocation after capture followed by a second action requiring the same grant, and concurrent duplicate admission. Verify actual dispatch counts and committed attempt state. Measure the complete public Submit against the preceding local candidate (11,730 completed SQL commands); use matching instrumentation and report elapsed time and SQL separately.

## Pristine Pending ordinary UPDATE routing

An authenticated continuation of the same active execution can use its exact accepted
ordinary UPDATE intent and pristine Pending state to route a first dispatch. The
read binds the actor and intent and requires no attempt or dispatch marker. A restarted
Host establishes the same conditions with fresh catalog reads.

Read-only Resource and Provider verification may occur before the full action-context
check on this route. A Resource failure can now be reported before a context refusal
that would have surfaced earlier on the ordinary path. Recheck pristine state before
the probe and retain the independent post-probe capture. Full owner-locked validation,
current credential and runtime authority, and exact attempt admission and marker
commit are required before any effect. Marked, uncertain and observation-only actions
continue through existing confirmation or recovery. A state change during routing
grants no dispatch and does not trigger an automatic retry.

## Post-response Deployment confirmation

After Kubernetes responds, capture the complete Resource and Provider validation inputs needed for the exact dispatched Deployment attempt at the start of one pre-persistence check. Use one fresh, internally consistent catalog snapshot. All nested validators in that check use those captured inputs. Preserve exact dependency receipts, typed results and owned UID checks. The snapshot is specific to this check and is obtained after the response. Separate Read Committed statements do not by themselves establish a consistent snapshot.

Reservation and revocation commits visible at capture are visible to all validators in that check. Commits after capture need not be visible within that check. The later independent Confirm.Before check, current execution and attempt fences, and conditional persistence retain their existing semantics. Verify the fresh post-write read separately. No transaction or lock spans the Kubernetes call.

Verify independent writer commits before and after the cutoff, stale or mismatched attempt refusal, and response loss and Host restart without duplicate effects. Measure the same public Submit through its fresh response and verify persisted Applied separately.

## Reference authorization during Wait

Each logical readiness step of Wait takes one fresh, consistent snapshot of the Resource and Provider evidence it needs. All Reference authorization checks for that step use that snapshot. A matching revocation committed before capture prevents publication of Ready. If it commits after capture, the step may publish Ready without another Reference check. The next step, retry or resumed Wait takes a new snapshot.

Publishing Ready still requires the current deployment, generation and observation attempt to match at the conditional write. Existing Kubernetes identity, readiness evidence and retirement requirements apply. Ready records a readiness observation and grants no right to fetch configuration. Each delivery request independently checks its exact credential authority and rejects a revoked grant, including when Ready was recorded using an earlier snapshot.

Verify the cutoff using an independent revocation transaction on each side of capture. Cover the case where the current attempt reaches Ready but subsequent delivery is denied, and the case where an obsolete attempt cannot publish Ready.

## Consumed outputs of a workload configuration draft

After rendering an internal workload configuration document, collect its consumed output
associations in one fresh read-only catalog snapshot. The snapshot binds all outputs to
their exact frozen producer, successful attempt, and output. It belongs to one document
draft. Another document, retry, or restart takes its own snapshot.

A draft carries no authority to persist or deliver the document. Acceptance continues to
take the document and deployment locks and independently checks the current generation,
admission, consumed output associations, and applicable Reference shared-use authorization
before writing. Configuration delivery still checks authorization independently on each request.

## Verification

Exercise concurrent and duplicate Execute, competing Commit, independent deployments, restart at ResourcesReady, revoked initiating token during accepted work, refusal on a new RPC with that token, continuation by an authorized operator, and a lost Kubernetes response. Verify current credential revocation and UID conflicts still prevent unauthorized effects. Check that release cannot race confirmation or allow two dispatches.

Repeat the existing full public Submit measurement on the same initial mixed Workload, real PostgreSQL and controlled adapter, including confirmation and the fresh reply. Compare completed SQL commands, full history traversal counts and wall time over comparable runs. Track work moved into Execute separately and report the full path to Applied. The performance objectives are fewer than 1,000 catalog commands and under five seconds for Submit; they are not measured results.
