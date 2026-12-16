# ADR-069: Simple designs and execution cost

- Status: Accepted
- Date: 2026-12-06

## Context

A small change to a validator can remove database calls while leaving the operator waiting just as long. Conversely, rebuilding the same dependency graph at every step can make an otherwise correct deployment too slow to use. Both the implementation and the time it takes to complete the operation matter.

## Decision

Choose the simplest design that meets the accepted behavior, including authorization, recovery and consistency. Consider the cost of the normal execution path while implementing it. Address avoidable repeated work in the slice where it is found when the fix is local and its correctness is clear.

For example, when multiple operations need the same evidence in one consistent check, read the bounded set of relevant rows once and validate its members in memory. Respect the agreed freshness boundary at the next external action. A new cache, database structure or common framework needs a concrete problem that the simpler design cannot solve.

When performance motivates a change, compare the affected public operation before and after on the same representative scenario. Report elapsed time and the work that explains it, such as database calls. A reduction in calls alone does not establish a latency improvement.

## Test the production behavior

**Test infrastructure must not implement a parallel version of Haby business logic.**
Exercise the production code that makes the decision. For example, a test of Commit
idempotency must call the actual Commit implementation. A second planner, executor,
desired-state store or operator API that decides the outcome can pass while the
shipped path fails.

Use the smallest test that reaches the behavior. Tests may supply fixtures, clocks,
controlled external adapters and fault injection. When retiring a simulator, map
each supported guarantee to an existing production-path test or move the missing
assertion there first. Remove tests that only describe the retired implementation.

## Scope of follow-up work

Correct a performance regression that breaks the slice's accepted behavior or explicit budget before completing the slice. When a broader optimization has independent scope, record the measured baseline, user impact and next concrete step in a follow-up and return to the functional task. A workload-specific performance goal becomes a merge criterion only when explicitly accepted for that slice.
