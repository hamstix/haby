# ADR-061: Focused development, nightly regression and release qualification

- Status: Accepted; amended 2026-11-24 and 2026-11-30
- Original date: 2026-11-18
- Implementation: Policy acceptance is not workflow deployment. [Issue #297](https://github.com/hamstix/haby/issues/297) implements this amendment separately from frozen issue #263.
- Supersedes: The original full-qualification-before-every-merge requirement in this ADR and conflicting merge-gate wording in ADR-056 and development guides, after the safe mechanical transition below.

## Context

The 2026-11-30 amendment below is the latest accepted policy. Until its separate
implementation is deployed, distinguish existing workflow behavior from that policy.
After deployment it supersedes ALL per-PR PostgreSQL requirements below, including
targeted tests, fixed smoke and shared/sensitive/unknown-change full fallback.

Repeated complete PostgreSQL and installed qualification campaigns delay feedback
on narrow changes. A development merge and a release are different decisions.
During active development, main may contain a regression detected by nightly
qualification; merging does not declare that revision ready for installation.
The maintainer explicitly accepts this tradeoff. Main must remain buildable, and
known blocking defects must not be hidden or described as qualified behavior.

The original 2026-11-18 policy required complete exact-candidate qualification
before every merge. The accepted 2026-11-24 amendment replaces that requirement
with targeted real tests and smoke before merge, full nightly regression and full
qualification before release. Existing running workflows and repository rules
remain effective until the safe transition is implemented; this ADR grants no
bypass, forged success, retroactive approval or permission to ignore a failed run.

## Decisions

### 1. Development feedback

Run build, fast unit/contract tests, formatting and change validation during
ordinary development. Run focused tests for the changed behavior before broad
campaigns. Preserve the lightweight docs-only route. A repair should first prove
the relevant regression and adjacent behavior, not repeat the full suite merely
to discover whether a small correction worked.

Use deterministic fakes at existing application interfaces for pure rules and
orchestration. Do not mass-convert persistence tests to EF InMemory or SQLite.
PostgreSQL transactions, constraints, query behavior, migrations, locks and races
remain real-PostgreSQL obligations. Reorganizing the entire suite is not a
prerequisite to changing scheduling and gates.

### 2. Pre-merge qualification

Require fast checks, independent source review, the real integration scenarios
relevant to the change and a small fixed PostgreSQL smoke set. Bind results to
the exact candidate and tested base/tree. PostgreSQL-related changes cannot pass
on helper tests alone. Relevant public RPC, security, AOT or Kubernetes behavior
still requires appropriate focused evidence; this is not a waiver for other
changed integrations.

Choose scope from changed behavior and dependencies, not branch names or the
author's preferred tests. Changes to migrations, transaction/locking semantics,
secret authority or shared persistence require a broader relevant PostgreSQL set.
Document the selection and review it independently. Unknown impact requires
explicit broader selection; empty discovery, invalid filters, failed/missing
results or stale evidence never count as success. No universal promise that every
change can merge after the smallest selection.

Keep the smoke set small and representative of catalog initialization and one
ordinary durable public path. Version its concrete membership in the implementation
and use existing test identities and execution venues. Do not gradually duplicate
the entire regression suite under the name smoke.

### 3. Full nightly regression

Run the complete PostgreSQL regression, including existing functional and
infrastructure coverage, once nightly on a captured immutable main SHA. Preserve
all tests and honest case accounting. Use the existing full systemic qualification
entrypoints on the documented periodic schedule; do not create a second harness.
Nightly execution is not a prerequisite that every intervening PR must await.
A queued run identifies its tested SHA even if main advances while it executes.

Publish a concise result with tested SHA, failures, safe diagnostics and cleanup
status. Missing, canceled or incomplete nightly runs are not green. Preserve
first-failure evidence and distinguish code failure from venue failure. A failed
nightly is a prioritized repair input, not permission for repeated unchanged runs
until green. No retroactive green credit for older failed candidates.

### 4. Full qualification before release or installation

Before releasing or updating a real installation, run complete applicable
qualification on the exact candidate: PostgreSQL suites, published Native AOT
targets and required Kubernetes/system contours. Check candidate/base/tree and
artifact identity according to each existing gate's contract. A nightly result
may supply evidence only if it satisfies that exact candidate and complete scope;
a green run on an ancestor is insufficient. A changed candidate requires new
applicable release evidence. A pre-merge targeted pass is never labeled full
release qualification.

### 5. Responding to failures

Triage nightly failures in the next development cycle and prioritize focused
reproduction and correction. Confirmed data-integrity or authorization regressions
block affected changes and release/installation. Unrelated work is not automatically
frozen by every nightly failure. Record disposition and affected scope explicitly;
unknown failures stay unknown until evidence supports a cause. Release qualification
cannot ignore an applicable unresolved failure.

Do not delete or quarantine tests, relax assertions, increase budgets or replace
real database semantics merely to obtain green status. A justified test correction
remains a reviewed code change with focused evidence. An existing mandatory failed
candidate is not automatically approved by this policy amendment.

### 6. Safe mechanical gate transition

Implement distinct truthful merge and release qualification outcomes. Reuse the
current routing, selectors, artifact reporting and workflow control. Do not mark
an unexecuted full suite successful or reuse its full-qualified status to mean
smoke-only. Specify required check names, trusted workflow/ref boundaries, stale
SHA/base handling, permissions and failure behavior before switching protection.
Keep a mechanically enforced gate throughout the transition.

If remote required checks must change, present the exact proposed settings for
maintainer approval before mutation. This policy does not authorize changing
repository settings or bypassing branch protection. Architect approval remains
exact-SHA and independent from coordinator merge. After the new route is deployed,
its targeted merge requirements replace the former full-merge requirements;
full release checks remain separate. Update CONTRIBUTING, routing/agent guides and
coordinator instructions so they do not retain contradictory mandatory full-merge
rules. No permanent parallel legacy qualification scheme is required.

### 7. Bounded implementation and evidence

Deliver scheduling/selection/gate changes without a broad fixture rewrite or new
test platform. Demonstrate one representative targeted PR, nightly full execution
on pinned main and release qualification routing. Reuse already valid exact-source
artifacts where appropriate; do not run a Cartesian campaign of every workflow
combination. Test selectors, empty/invalid selection, sensitive-change expansion,
stale/failed/missing checks and safe report publication with cheap controls.

Report targeted feedback and full runtime separately, without promised speedup
percentages. Keep original safe failure observations and cleanup outcomes; obtain
artifacts once and avoid duplicate coordinator/reviewer audits. Existing local
Windows/WSL and Linux venues remain usable. Broad test optimization is not a new
blocker for functional delivery.

## Scope and sequencing

This amendment concerns validation policy, not product capability. It adds no
Provider, Workload lifecycle, CLI or compatibility requirement. Coordinate its
bounded implementation with active work; preserve the next functional priority
for pre-Commit import correction and do not revive the frozen #263 campaign as a
prerequisite. Docs acceptance alone declares neither P3 completion nor a release.

## Accepted amendment 2026-11-30: PostgreSQL outside individual-PR gates

### Decision and tradeoff

Remove PostgreSQL integration execution and its prerequisite status from ordinary
individual-PR CI and individual-PR merge qualification completely. There is no
targeted, smoke, sensitive-change or unknown-impact exception returning PostgreSQL
to these gates. Branch names, labels or discretionary filters are not the boundary;
the execution purpose (individual PR versus nightly/block/release) is explicit.

Keep build, fast/unit tests, contracts, serialization, validation, authorization and
orchestration tests. Use EF InMemory only for behavior it can represent; it does not
prove relational queries/constraints, PostgreSQL semantics, transactions or locking.
Prefer pure domain/application tests without EF where suitable. Do not undertake a
bulk test rewrite or remove real PostgreSQL regression coverage as a prerequisite.

Local focused PostgreSQL remains an optional developer diagnostic/regression tool,
not a mandatory merge gate. Preserve any actual observed failure and repair known
defects; this policy does not turn failed evidence into success. Other non-PostgreSQL
checks (including relevant Native AOT and Kubernetes qualification) remain unchanged.
The maintainer accepts that some PostgreSQL regressions may first appear nightly.

### Full qualification boundaries

Run the complete PostgreSQL regression nightly on captured main, after an explicitly
defined LARGE functional block, and before release/installation. For example,
issues #328 through #331 TOGETHER are one block; none of their individual PRs requires
the full or targeted PostgreSQL gate. Define block membership and final candidate
before declaring completion; do not redefine each issue/fix commit as a large block.
These are qualification boundaries, not per-PR gating disguised as block checks.

Full checks use exact candidate SHA/tree and honest executed-case accounting.
Canceled, missing or incomplete results are not passes. Triage nightly failures with
an owner; confirmed defects block release and affected functionality, not unrelated
development automatically. Integrity/security regressions require immediate action
on the affected path. Full release qualification remains unchanged.

### Two-hour limit and parallel failure handling

Test execution is bounded to 120 minutes from actual execution start, with existing
tighter limits retained and finite cleanup/evidence handling. Queue time is not test
execution time. Do not silently reset the limit through unchanged retries. Exceeding
it is SuspectedHang, not proof of a particular cause or permission to waive a gate.

When a mandatory parallel qualification for the SAME exact candidate fails, preserve
bounded available evidence and cancel remaining no-longer-useful test runs once.
Do not wait for their deadline. Preserve failure reporting/cleanup and distinguish
cancelled siblings from passed tests. Do not cancel unrelated SHA/nightly runs.
Verify uncertain cancellation before repeating a write. Coordinator continuation must
survive restart and not await repeated user permission for these agreed actions.

### Implementation and independent architect verification

Implement immediately after PR #333, in a separate scoped issue using the
[implementation/review card](../development/postgresql-block-qualification.md).
Do not silently change #333's current qualification in flight. Reconcile the
separately authorized two-hour/fail-fast change without duplicate implementations.

Update ordinary/reusable workflows, installed merge controls, report schemas, check
evaluation and all relevant guidance. No downstream reusable workflow, required
status, selector or unknown-change fallback may secretly require PostgreSQL for a
single PR. Keep mechanically enforced truthful non-PG gates; never report unexecuted
PostgreSQL as passed or reuse release-ready labels. Retain nightly/block/release
full routes and do not weaken unaffected checks.

If repository protection settings need mutation, prepare exact settings and obtain
explicit maintainer approval; this decision is not authorization to bypass protection.
The control change itself uses the safe existing transition rules until deployment.

After the coordinator reports implementation complete, the architect independently
checks actual merged workflows/control code and representative executed evidence:
an ordinary code PR and its installed merge qualification execute NO PostgreSQL,
including sensitive/unknown changes; full nightly/block/release paths remain intact.
Do not accept updated documentation or a developer claim alone. Record exact SHA,
tests, observed job routing, limits and any unperformed full execution distinctly.
