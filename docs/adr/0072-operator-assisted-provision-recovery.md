# ADR-072: Operator-assisted recovery of uncertain Provision effects

- Accepted on 2026-12-14 for [#340](https://github.com/hamstix/haby/issues/340), P3.5.
- Extends [ADR-071](0071-direct-plans-and-workload-adoption.md) for dispatched Provision operations.
- Generalizes the recovery entry point in [ADR-025](0025-pilot-durable-postgresql-create-recovery.md) while preserving its PostgreSQL restrictions.

## Decision

An external service can commit a change and lose the reply. A matching name,
password or grant alone cannot establish who made the change. Let an authorized
operator resolve the original uncertain attempt through the existing execution
journal. Keep the same Plan, generation and operation.

For example, database creation succeeded but the reply to user creation was
lost. If the Provider verifies the existing account and can produce the required
outputs, the operator may accept it. Execute can then proceed to the grant
without creating the database or account again.

## Three operations

Expose Host operations through the API-only CLI. The examples identify the
operation conceptually. Use the existing operation key and bind decisions to
the exact attempt shown to the operator.

```powershell
habyctl operation inspect <operation-id>
habyctl operation accept <operation-id>
habyctl operation retry <operation-id>
```

Inspection is read-only. Report the observed identity, reason and supported
actions without secret material. Only offer actions the exact Provider supports.

| Inspection | Meaning | Permitted decision |
| --- | --- | --- |
| Confirmed | Evidence ties the effect to this operation and attempt. | Accept with a ProviderConfirmed receipt. |
| Exists | State is compatible and origin is unknown. | Explicitly acknowledge responsibility and accept as OperatorAccepted. |
| Absent | The effect is absent now. | Authorize one retry only with a separate Provider safety guarantee. |
| Conflict | Identity, ownership, access or required state conflicts. | Refuse. |
| Unknown | Evidence or access is insufficient to evaluate the state. | Refuse. |

Acceptance resolves uncertainty about origin only. Verify current compatibility,
required access, reservations and standard typed outputs. Never override known
foreign ownership, substitute credentials, invent a successful CREATE response
or grant new deletion, rotation or delivery rights. A dependent operation can
advance only with its required evidence. Preserve the original uncertain attempt
and record the actor, time, decision basis and exact target in the audit.

Retry requires proof that an earlier request cannot still take effect or that
the same external idempotency key prevents duplicate effects. A negative lookup
alone is insufficient. Only ordinary Execute can dispatch the authorized retry.
Inspection, acceptance and retry authorization never mutate external state.

## Implementation boundary

Providers opt in by operation type and exact implementation. One typed inspection
supplies external facts and the supported decisions. Haby derives the trusted
scope from the persisted attempt, frozen inputs, names, Provider revision and
credential references. Refuse missing, ambiguous or unavailable support.
Never fall back to another adapter or resolve a moving alias.

Revalidate the selected action against the exact inspected target, current
authority and attempt. Keep external calls outside catalog transactions.
Use the existing journal to atomically record the decision with its outputs
or retry authorization. Serialize competing decisions for that attempt. On
restart or repeated requests return the existing decision for an exact replay,
reject stale or incompatible decisions and never authorize a second dispatch
from the same decision. Keep secret values out of evidence and diagnostics.

Route PostgreSQL database assignment through the same contract. Retain the
explicit acknowledgement, protected reason, exact target checks and standalone
database restriction. The existing assignment supplies no dependent outputs.
Do not infer safe retry from PostgreSQL database absence.

Keep observation-only Reference and Import separate. No extra recovery Plan,
parallel executor, automatic compensation, generic evidence language or force
flag. Apply [ADR-069](0069-simple-designs-and-execution-cost.md) to the public
example and tests. Verify lost replies, both acceptance bases, refusal, replay
and safe retry through public dispatch. Document compatibility and unsupported
cases alongside the [Provider guide](../development/provider-authoring.md).
