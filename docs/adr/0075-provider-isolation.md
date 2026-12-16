# ADR-075: Isolate Resource Provider inputs and simplify PostgreSQL

- Status: Accepted
- Date: 2026-12-16
- Delivery: [#410](https://github.com/hamstix/haby/issues/410) after #405 and before #408
- Extends [ADR-035](0035-provider-neutral-persistence-and-name-reservations.md) and [ADR-071](0071-direct-plans-and-workload-adoption.md).

## Context

A worker owns a PostgreSQL database and login. Its configuration also uses
an analytics connection exported by another Application. During #405 the
PostgreSQL adapter inspected all Bindings, while Commit expected every
renderer to have a local producer. Reuse could see a different view of the
same operation. Fixing those cases alone leaves other adapters exposed to
unrelated changes.

## Decision

**A Provider is responsible only for its own Resources and their direct
dependencies. Unrelated Resources and Bindings in the same Application must
not affect its decisions or behavior.**

1. Haby derives the smallest input for each operation in memory from data
   already resolved for that step. Keep the complete frozen Plan and its
   fingerprint in Haby.
2. Remove the full manifest and Application graph from Resource adapter
   contracts, including indirect access through planning inputs. Keep
   renderer options and document composition on the rendering path.
3. Pass the owned Resource or the smallest group that must be handled
   together, plus direct dependencies. A login may need its database.
   A grouped Import may need both members. Sharing a Provider alias or a
   document does not make two pairs dependent. Include only required owner
   identity, pinned Provider selection, naming, acquisition, authorized
   credential references and relevant operation evidence.
4. Apply one projection rule to Plan, Commit, Execute, Import and reuse.
   Use it for both original and proposed inputs, local operation edges and
   output verification. Each step retains its own freshness and authority
   checks. Never reuse a previous authorization as a current grant.
5. Remove PostgreSQL checks on the Application's total Resource or operation
   count, uniform Provider selection, Components, Workloads, Exports and
   unrelated Bindings. Keep typed relationship, naming, physical identity,
   privilege and evidence checks for the operation.
6. Trace callers of early PostgreSQL checkpoint, preview and recovery paths.
   Delete obsolete behavior and its tests once no supported guarantee relies
   on it. Put remaining PostgreSQL rules behind existing adapter registration.
   Preserve supported recovery, including uncertain effects and operator
   decisions under [ADR-072](0072-operator-assisted-provision-recovery.md).
7. Reuse the existing dispatch, graph and storage. Introduce no new framework,
   dependency engine, persisted projection or per-node database traversal.
8. Verify isolation with focused comparisons in a mixed Application. Add
   another Provider, unrelated local and exported Bindings and an independent
   pair under the same alias. Local admission, planned actions and reuse must
   stay equivalent. A missing or mismatched direct dependency must still fail.

## Managed UPDATE membership

A managed UPDATE may add several independent groups and retain several complete
groups in the same generation. It may retain the last group or add the first group
to a Resource-free generation. There is no required surviving group or original
creation order. Complete group membership and dependencies, exact original source
evidence, current authority, and scoped name reservations still apply. Retain keeps
physical resources and does not rotate credentials, transfer ownership or release
names. Reintroducing an unchanged retained group reuses its direct original proof.

Adapters validate the complete typed relationship inside each group. Haby checks
that the target has no references to retained Resources and that accepted
membership keeps exact scope, reservations and provenance. Deleting a Resource
or the Application is outside this decision. The Reference rollout remains
tracked separately in [#301](https://github.com/hamstix/haby/issues/301).

## Responsibility and verification

Haby validates the complete graph, resolves each Binding to its source and
enforces ownership, reservations, export access and delivery authority.
An invalid export or a physical name collision may block the whole Plan
even when local inputs are valid. A change to the whole Plan fingerprint
does not by itself require reacquiring a Resource.

Apply [ADR-069](0069-simple-designs-and-execution-cost.md#test-the-production-behavior)
to the old in-memory checkpoint simulator. Retire its separate gRPC service,
contracts and test provisioner. Verify database rejection through the production
PostgreSQL adapter and replay through the durable execution path. Preserve the
shared database fixture, execution journal checkpoints, backup and restore checks,
and operator recovery.

Keep the #405 Provision and protected Import scenarios through delivery of
both connections and update without repeated acquisition. Exercise restart
and recovery at the existing focused boundaries. Update the Provider guide
and remove superseded branches when replacing the contracts. Follow
[ADR-069](0069-simple-designs-and-execution-cost.md) when choosing the
smallest implementation.
