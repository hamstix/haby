# ADR-078: Named Configuration Profile variants

- Status: Accepted for P4
- Date: 2026-12-17
- Scope: Operator selection, inspection and rollout
- Delivery: [#430](https://github.com/hamstix/haby/issues/430), [#428](https://github.com/hamstix/haby/issues/428), [#429](https://github.com/hamstix/haby/issues/429) and [#420](https://github.com/hamstix/haby/issues/420)

## Context

Operators need to enable diagnostic logging for one Application and return
to its ordinary settings. Revision numbers identify content but do not
communicate intent. Both normal and diagnostic settings can evolve.
Replacing the entire assignment to change one Profile risks losing unrelated
local choices.

## Decision

1. **Name behavior.** Select a variant within one Profile, for example
   `serilog normal`, `serilog debug` or `serilog verbose`. Use names for CLI
   selection, portable assignment and normal display. Discover available
   choices by Profile. Logging is an example of a generic capability.
2. **Pin content.** Resolve the selected name at explicit assignment and
   store the exact immutable reference. Preserve the selected name for
   diagnostics. Importing revised content never silently changes existing
   selections. Re-selecting a variant explicitly can adopt its new content.
   Reject missing, ambiguous or mismatched choices. Preserve exact identities
   for audit and automation. Plan, Commit, execution and replay never follow
   a moving name. Preserve the usual stale-input checks.
3. **Keep one winner per Profile ID.** Apply Environment, then Application,
   then Component precedence. A more specific selection replaces the whole
   Profile. Keep independent Profiles and existing document, path and slot
   conflict checks. Never overlay variants on the same JSON path.
4. **Edit one local decision.** Use selects a variant. Disable suppresses
   the Profile. Inherit removes only the local decision and follows the
   current parent. Keep declarative full replacement for automation. Reuse
   conditional writes, audit and conflict handling. Do not retry a conflict
   by overwriting another operator's edit.
5. **Explain before applying.** Show the effective variant and winning scope
   per Component, alongside Applied and desired state. Optional preview
   explains a proposed change, conflicts and unresolved checks without
   storing decisions, creating Plans, reading external Resources or revealing
   confidential values. Reuse the authoritative expander.
6. **Apply explicitly.** Editing assignments does not restart Workloads.
   Combine edits into one ordinary Application update under
   [ADR-079](0079-application-reconfiguration.md). Reuse Plan, Commit
   and generation execution with the same manifest and image. Publish new
   documents before rollout, restart only affected Workloads and retire
   access safely. An unchanged effective result requires no restart.
   Environment-wide changes use independent Application updates.
7. **Return deliberately.** Use inheritance only when that is the intended
   result. Show the previous local choice so an operator can restore an
   explicit variant or suppression. No automatic expiry, scheduled rollback
   or separate logging lifecycle in this scope.

## Target operator example

These commands describe the P4 interface. The P3 CLI supports full
assignment files and exact numeric references.

```powershell
habyctl profile effective --application orders
habyctl profile preview serilog debug --application orders
habyctl profile use serilog debug --application orders
habyctl reconfigure orders

# The Application previously inherited the Environment selection.
habyctl profile inherit serilog --application orders
habyctl reconfigure orders
```

With `normal` selected at Environment scope and one Component explicitly
using `normal`, only inheriting Components switch to `debug`. An unrelated
telemetry Profile remains unchanged. If the Environment changes meanwhile,
inheritance follows the new parent. An explicit local choice is independent
of that change.

## Contract boundaries

Extend [ADR-037](0037-environment-configuration-profiles-and-scoped-selection.md),
[ADR-038](0038-profile-json-contracts-and-explicit-secret-projections.md) and
[ADR-039](0039-scoped-profile-assignment-administration.md) for named input
and single-decision editing. Preserve immutable history and the current
authorization boundary. Use the existing catalog and assignment model
where possible. Decide the precise wire format, name publication rules,
concurrent selection checks and transition for unnamed Profiles in #430
before changing persistence. Do not infer behavior from revision numbers.
