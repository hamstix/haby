# Remove PostgreSQL from individual-PR gates

Authority: [ADR-061 amendment 2026-12-01](../adr/0061-focused-development-and-final-qualification.md).
Implement issue #337 immediately under the December 1 priority override; PR #333
is not a prerequisite. Preserve its failed/cancelled evidence without retry. This
is a CI/control policy change, not product functionality or a fixture rewrite.

## Code-agent task

Inventory ordinary Build, reusable build callers, installed merge versus Final
controls, scheduled/manual regression, relevance selection, required status reporting,
branch-protection assumptions, scripts and coordinator instructions. Identify every
route that can execute or require PostgreSQL for an individual PR, including smoke,
targeted and full fallback. Remove those per-PR requirements consistently; do not
just add a skip label or change branch filters. Retain unchanged non-PG checks.

Use explicit execution-purpose routing: ordinary PR/merge runs no PostgreSQL;
nightly, agreed large-block completion and release retain complete PostgreSQL with
exact candidate identity and complete case accounting. Existing code/test/migration/
shared/unknown changes do not override the no-PG-per-PR rule. Invalid or untrusted
requests still fail control validation, rather than selecting arbitrary scope.
Full regression tests remain in the repository, discoverable and scheduled.

Keep local selected real-PG execution available as an optional diagnostic. Add fast
tests at the cheapest useful layer; InMemory is not relational/transaction proof.
No mandatory bulk port of PostgreSQL tests. Preserve existing failure evidence.

Coordinate the two-hour/fail-fast work already authorized: retain tighter deadlines,
120-minute actual-test limit, bounded cleanup, same-candidate mandatory failure
cancellation and restart-safe continuation. Do not build a new orchestration platform.
Check cancellation cannot stop unrelated runs or hide the first failure. Update
ADR/development/CONTRIBUTING references and examples so old smoke/fallback mandates
are clearly superseded. Remote rule mutations require a concrete maintainer approval;
never bypass protection or claim an unexecuted PostgreSQL job passed.

## Acceptance and validation

1. An ordinary code PR executes fast/build/non-PG applicable gates and NO PostgreSQL.
2. Installed individual-PR merge qualification also executes/requires NO PostgreSQL.
3. Cheap routing tests cover persistence/migration/security/shared/unknown changes,
   normal/reusable callers, empty/invalid selection and stale source: no PG fallback.
4. Non-PG failure, missing mandatory checks and stale candidate/base still refuse
   merge. Status/report semantics distinguish unexecuted PG from successful PG.
5. Full nightly, large-block and release routes remain correctly pinned and complete;
   no changed tests disappear from discovery. Large block example is #328-331 combined,
   not one full campaign per issue or diagnostic commit.
6. Two-hour and failed-peer control tests use short simulated clocks/status fixtures;
   never wait two hours to test a timeout. Owned cleanup and original failure survive.
7. Inspect actual representative ordinary workflow and installed merge results for
   the deployed control, not only routing unit tests. Do not run redundant full
   database campaigns solely to prove their absence from per-PR routing. Preserve
   actual full-route evidence and explicitly label any full execution not performed.

Run focused control/routing tests and relevant existing script checks, formatting
and diff-check. Produce scoped draft PR with full SHA/tree, changed-gate inventory,
before/after routing, exact evidence, protection impact and rollout instructions.
No new runtime feature, weaker assertions, hidden test quarantine or broad speedup
project. Keep current source-generated/AOT and Provider-neutral architecture rules.

## Independent reviewer task

Read actual full-SHA diff and all reachable workflow/control consumers against
ADR-061, issue, AGENTS, CONTRIBUTING and ROADMAP. Trace ordinary code PR -> reusable
workflow -> installed merge -> status evaluator; explicitly search for smoke/relevance/
full fallback still requiring PG. Check protected ref/permissions/identity boundaries,
truthful skips, unchanged non-PG enforcement, retained nightly/block/release routes,
timeout and cross-run cancellation scope. Inspect actual current-SHA CI evidence.

Read-only source/GitHub: no edits, commits, comments, push or merge. Create incremental
external report `D:/Projects/hamstix/tmp/code-reviews/PR<number>_postgresql-block-gates.md`.
Actionable P0-P3 findings require file/line, violated rule, concrete scenario and
minimal correction/test. Separate source evidence, executions and unperformed checks;
green CI or docs alone is insufficient. Do not duplicate coordinator-owned campaigns
or downloads. Final readiness names exact SHA and remaining blockers.

## Coordinator completion and architect follow-up

Coordinator must send the architect the actual merged SHA, changed workflows/controls,
independent report and representative ordinary/installed-merge run URLs with observed
job routing and full-route retention evidence. Architect independently verifies the
implementation after the completion report; record this follow-up in persistent
coordination state so restart cannot lose it. Acceptance of these docs does not close
the implementation issue or mean the current pipeline already follows this policy.
