# ADR-076: Validate effective Binding options before direct Import observations

- Status: Accepted
- Date: 2026-12-16
- Delivery: [#412](https://github.com/hamstix/haby/issues/412) after #408 and before #386
- Extends [ADR-071](0071-direct-plans-and-workload-adoption.md) and [ADR-075](0075-provider-isolation.md).

## Context

At 8493ea23, CreatePlan prepares direct Imports before validating renderer
options. A Profile may declare a queue that refers to an exchange missing
from the Binding's exchange list. Each fragment passes its own checks.
The merged options fail. Reading a broker first wastes a round trip and
a broker outage can hide the configuration error.

## Decision

Perform checks that depend only on declarations and trusted catalog inputs
before external observations. Apply this rule to direct Import renderer
options in CreatePlan.

1. Preserve request validation, authorization and trusted Application identity.
   Resolve the affected Bindings through Haby's existing Profile expansion.
2. Validate every affected Import group before the first external Import
   observation. A bad later group must prevent reads for earlier groups too.
3. Use the existing renderer's partial and complete option checks. Check
   Profile and Binding fragments, renderer defaults and the effective result
   with the existing precedence and diagnostics.
4. Reuse the resolved inputs within the same immutable planning scope.
   Keep the existing freshness checks. Never reuse stale decisions or hold
   a catalog transaction or lock across external calls.
5. For valid inputs, keep one normal observation flow per group during
   planning. Preserve exact member, Provider revision, authority, evidence
   and response checks. Verify producer and Output compatibility once the
   required graph is available.
6. Keep adapters scoped to their Resources and direct dependencies. Haby
   owns sequencing. Adapters keep their existing public contracts and
   never enumerate Bindings or resolve Profiles to enforce this order.
7. Use the existing CreatePlan path without a new persisted stage, entity,
   table, RPC, CLI command or separate validation service.
8. Cover the public path with a compact regression using recording adapters
   and an isolated disposable catalog. Reuse existing negative controls.

## Acceptance

Invalid Binding options and a conflict visible only after merging return
`ConfigurationRefused` with `render.options.invalid`. The reply and catalog
contain no new Plan. No external Import observation takes place. Pure
renderer calls do not count as external observations.

The valid control returns `Planned` and persists the ordinary exact result.
Count each group's expected call sequence, which may include several reads.
Adding an independent valid group leaves the first group's options and
observation count unchanged. Preserve refusals for unknown members, wrong
owners, changed Provider revisions, denied access and incompatible Outputs.
