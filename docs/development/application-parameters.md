# Application parameters before P4

[ADR-070](../adr/0070-application-parameters.md) is accepted. Implementation
resumes with [declaration support](application-parameter-declarations.md) (#373)
under the direct Plan model in [ADR-071](../adr/0071-direct-plans-and-workload-adoption.md).
The remaining cards follow in dependency order.

The cards describe one end-to-end feature. Keep unsupported execution closed until its inputs can be carried through delivery.

## A. Extend Application parameter definitions, Component defaults and JSON projections

Start from the current v1alpha1 schema, generated manifest contracts, normalizer, structural comparison, diff and snapshot codec. Add object parameters, Component parameterDefaults and JSON document parameterProjections. Retain four scalar types and constraints. Validate names, duplicate keys, type, literal defaults, closed string substitutions, references, pointer syntax and statically knowable collisions at import. Defer missing effective values and Profile-dependent conflicts to Plan. Preserve identity of accepted versions. Document any fresh-catalog requirement under ADR-033.

Prove import, semantic equality, diff and snapshot round-trip with the three consumers in ADR-070, empty and nested objects, nested arrays, exact numbers and invalid declarations. Verify an existing parameter-free manifest still works. Review for accidental interpretation of literal strings or secret-like JSON, lost fields and unintended execution admission. No operator storage or new template engine.

## B. Manage versioned Application and Component parameter assignments through Host and habyctl

See [operator assignment commands](application-parameter-assignments.md).

Depends on A. Store operator overrides independently for a single Environment/Application and optional Component. Validate writes against a concrete imported revision. Preserve logical assignments across versions. Expose authorized list/get/set/reset/apply through generated contracts and the API-only CLI. Support JSON files, explicit reset including obsolete assignments, atomic partial-batch writes, and origin-aware inspection using the same pure resolver as C. Reuse existing operator concurrency and audit conventions. No deployment effects.

Test operator authorization, independent Environments and Components, all four priorities, object replacement, invalid batch rollback, concurrent stale writes, reset and restart. Include real persisted read-back and published CLI coverage where applicable. Review for cross-scope writes, default copying, lost updates and an accidental implicit reset. Document syntax and examples.

## C. Resolve and freeze parameter inputs once per Plan

A direct Plan freezes typed values and their origins for Components with
parameter projections. It records the applicable Application and Component
assignments, including absence, and the exact Environment and manifest revision.
Check and Commit detect changed inputs for those consumers. A valid assignment to
an unused key or inactive Component preserves the same Plan inputs. Orphaned or
incompatible assignments still require an explicit reset or correction.
The first-insert and update writer shares the exact Environment/Application
transaction lock with Check and Commit, including scopes with no current row.

Accepted inputs survive restart and later assignment changes. Card D consumes
these frozen inputs in the existing execution and delivery paths.

Depends on B. Use the same resolver for planning and inspection. Load the scoped assignments in one bounded set. Evaluate the two allowed substitutions, validate consuming Components and capture typed values, origins and exact dependencies in existing planning inputs. Cover Check, locked Commit, restart and stale additions, changes and resets. Include paths with newly imported and reused Resources. Keep incomplete execution closed until D.

Prove precedence and diagnostics with fast tests. Demonstrate that increasing the number of parameters does not issue one assignment query per parameter. Test a real competing write between Plan and Commit and persisted snapshot equality. Review missing-assignment freshness, inactive consumers, stable no-op behavior, and the absence of mutable reads after acceptance. No parameter-driven changes to Resource or Workload properties.

## D. Compose frozen parameter projections and support configuration-only updates
The current document composer inserts frozen typed parameter values alongside
Profile contributions and Binding outputs. Plan checks their paths together.
Ordinary parameter values remain literal data and confidential Binding values
still require the existing delivery authorization.

For an Applied generation, use the same ApplicationVersion in a fresh Plan with
the expected current generation. A parameter-only Workload update preserves
the manifest, image, Provider pins and Resource acquisitions while publishing
a new document revision through the existing rollout and retirement flow.
Operator assignments only affect subsequent Plans. Previously accepted inputs
and materialized documents retain their original values, with access governed
by the existing delivery and retirement rules.

Depends on C. Integrate with JSON layout, conflict checks, materialization, preview and authorized delivery. Replace parameter-presence refusals only for supported paths with complete frozen inputs. Reuse existing generation, admission, publication and retirement rules. Allow changed effective configuration for the same ApplicationVersion from an Applied baseline. Preserve Resource identities, provenance and credentials.

Test distinct Component values, object replacement, coexistence with a Profile and ordinary/confidential Bindings, overlapping paths, immutable old documents, restart, denied delivery and a configuration-only deployment. Review guard distribution across planning, Provider adapters and persistence. No parameter expansion inside Profiles, arbitrary JSON, credentials or new execution engine.

## E. Qualify the public Application parameter lifecycle and publish operator guidance

Depends on D. Exercise import, inspect, override, Plan/Check, Commit, Execute, authorized delivery and update through the existing public path. Demonstrate three consumers, per-Component reset, changed manifest defaults with retained operator choices, missing/incompatible values, stale Plan refusal, same-version configuration update and reuse of confirmed Resources. Document operator recovery and the distinction between pending settings and delivered revisions.

Use focused fast tests for combinations and existing integration fixtures for the critical path. Verify a deployed consumer receives the intended document without broadening access. Review actual evidence for emitted JSON types, unchanged Resource identity, restart and release boundaries. Report the exact qualified commits and any remaining gaps. No new test framework or duplicate full regression per PR.

## Common author and independent review requirements

Follow CONTRIBUTING, ADR-033, ADR-035 and ADR-069. Deliver a scoped draft PR with implementation, focused tests, documentation, measured evidence where specified, and explicit compatibility and unperformed checks. Keep upstream examples generic. Preserve exact numeric values, cancellation, source generation and Native AOT. Apply current CI policy including separate full PostgreSQL gates. The independent reviewer inspects the exact full HEAD, diff, negative cases and actual checks, reports blockers and evidence gaps, and repeats affected review after changes. Merge requires a separate architect decision for the current SHA.
