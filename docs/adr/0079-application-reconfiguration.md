# ADR-079: Reconfigure installed Applications through ordinary Plans

- Status: Accepted for P4
- Date: 2026-12-17
- Scope: Operator intent, impact analysis, connection refresh, selective rollout and batch execution
- Related: [ADR-071](0071-direct-plans-and-workload-adoption.md), [ADR-073](0073-declarative-resource-exports.md), [ADR-078](0078-named-configuration-profile-variants.md)

## Context

A Provider moves to a new address, an operator replaces a credential or a
Profile changes a default timeout. Some Components inherit the change.
Others override it or use the Provider only for management. Operators need
to see the difference and apply changes without rebuilding images, editing
manifests or resubmitting credentials for confirmed Resources.

## Decision

### 1. One explicit operation

Administrative edits change desired inputs. They never trigger an automatic
rollout. An operator can combine several edits into a single Application
update. Keep the existing detailed Plan and execution commands.

The following examples define the intended P4 CLI. Use the selected context
and Environment. Choose one selector per call. Require an explicit selection
for writes, including `--all` for the whole Environment.

```powershell
habyctl profile use serilog debug --application orders
habyctl reconfigure orders
habyctl reconfigure orders billing reports
habyctl reconfigure --provider postgres-main
habyctl reconfigure --profile serilog
habyctl reconfigure --all --preview
habyctl reconfigure --all -o json
```

Selectors choose Applications. Each selected Application reconciles all
applicable desired configuration for its installed manifest. Show additional
pending input changes in the impact result. Do not silently include unrelated
Applications. Report an unmet prerequisite outside the selection.

Keep normal text output short. Show the Application, action, safe reason,
affected Workloads and final status as appropriate. Provide structured JSON
and a summary for automation. Partial failure must be visible to callers.
Preview is optional. Defer convenience switches for automatic apply and
non-waiting operation until justified. No scheduler, watcher or background job.

### 2. Compare effective state

Use the exact Applied ManifestRevision and image with the current authorized
inputs. Include Provider revisions, relevant SecretRefs, effective Profile
choices, parameters, export dependencies, applicable Environment settings and
versioned renderer defaults. Retain the identity and provenance of confirmed
Resources. A change to a renderer default must have an explicit versioned
contract. Never reinterpret an old generation using new defaults.

First find potential dependencies in the existing catalog. Then compare
effective documents, typed values, exact protected references, delivery
permissions and required contracts per Component and Workload. Consider
direct consumers, inherited and overridden choices, and exported connections.
**A changed dependency triggers recomputation. During reconfiguration,
restart only Workloads whose effective delivered configuration changes.**

Apply this rule to shared Provider settings and each named application
secret in a Binding. Compare the values after defaults, overrides and
projections, including exact authorized secret references and versions.
A Provider revision alone may require a metadata refresh. If a timeout
changes from 15 to 30, restart recipients that inherit it. Preserve Pods
whose timeout is explicitly set to 15 or whose documents omit the field.
If one of two required secrets is revoked, block delivery of the entire
affected document. Never treat missing authority as an unchanged value.

For [#450](https://github.com/hamstix/haby/issues/450), compare the Applied
selection with the proposed selection under [ADR-081](0081-resource-acquisition.md).
Each uses its own frozen Provider revision. Replay retains the original
selection and checks current authorization. Reject stale Plans. Reuse the
existing batch reads and avoid a Provider lookup per Binding.

For example, switching from anonymous access to password authentication adds
one required slot. Switching back removes the field and its dependency from
the new generation. Later password rotation must leave this recipient alone.
Preview reports impact without reading secret values. Only explicit
reconfiguration applies changes, with no reacquisition or automatic restart
on a Provider edit.

| Analysis result | Disposition |
| --- | --- |
| Current | No effective change or required pin update. Preserve ordinary no-op semantics. |
| Refresh | Record changed dependencies or authority through an ordinary generation where necessary, without restarting unaffected Workloads. |
| Restart | Publish changed configuration and roll out only affected Workloads. |
| Blocked | Report the unmet prerequisite or unsupported transition. |
| Pending | Show existing unfinished work and the available continuation. |
| Unknown | Explain which check requires normal planning or fresh observation. |

These are computed results. Do not persist a second deployment state machine.
Preview performs no external Resource observation, assignment write, durable
Plan creation or secret disclosure. Where a live check is required, defer it
to normal planning. Never present an unknown result as unchanged or safe.
Respect authorization for both diagnostics and execution. Compare protected
values by exact references and versions, never plaintext or hashes of plaintext.
A new secret version may require rollout even when the bytes happen to match.

### 3. Refresh connections within the existing identity

Keep the same logical ProviderInstance and Resource ownership. Apply
[ADR-030](0030-provider-declarations-and-logical-identity.md) for a changed
endpoint. Use the existing explicit operator confirmation against the exact
previous revision, then retain the adapter's required identity, compatibility,
access and ownership checks. No generic proof of physical cluster identity
is required. Block ambiguous or contradictory evidence.

| Change | Behavior |
| --- | --- |
| Management credential only | Use authorized new management access for subsequent operations. Avoid rollout when delivered inputs are unchanged. |
| Shared application credential | Recheck sharing authority and update affected connections. |
| Referenced credential changed externally | Accept a newly supplied version only through explicit authorized reconfiguration using the same typed acquisition selection and protected input for one existing Reference group. Derive and bind the exact Applied generation, verify the same identity and require ordinary Commit freshness. Never repeat acquisition or retry a stale generation automatically. |
| Provider endpoint | Reuse the confirmed Resource only after the identity and continuity checks. |
| Default timeout | Skip Workloads whose effective override leaves the result unchanged. |

Haby owns input resolution, freshness and authorization. The adapter receives
only its typed original and target inputs and immediate dependencies under
[ADR-075](0075-provider-isolation.md). Preserve earlier receipts, documents,
secret versions and lifecycle authority. Never repeat Provision or acquisition
of confirmed Resources. Revalidation may require read-only observation.

Exclude data movement, automatic external password rotation, silent target
switches, cluster relocation, namespace or Placement changes and automatic
compensation. Installation master-key rotation is separate work in #415.

### 4. One generation per Application

Use the existing Plan, Commit, Execute, submission, readiness and retirement
paths. Introduce no special Plan, generation, durable queue or parallel
recovery algorithm. Configuration-only installations use the same path
without Kubernetes actions.

Publish the required documents and authorize recipients before rollout.
Keep stable identities and UIDs. Do not patch unchanged Workloads solely
because another Component changed. Preserve the exact confirmed state and
authorized delivery of unchanged Pods without widening access or bypassing
revocation. Retire obsolete documents and grants only at safe completion.
Use the normal no-op path when no state needs to advance.

Skip uninstalled Applications during batch discovery. For active execution,
wait or report the blocker. Resume eligible work through existing contracts.
Apply existing supersession rules to incomplete generations without external
effects. Preserve forward correction and block uncertain writes until resolved.
Never silently cancel a generation, retry a mutation or roll back.

### 5. Independent batch execution

The Host owns authoritative analysis and per-Application operations.
`habyctl` selects Applications, orders dependencies, bounds concurrency,
waits and reports outcomes. Use no BatchJob, cross-Application transaction
or ChangeSet. Keep the selected source revisions in memory for the invocation.
Require the Host to check relevant expectations during planning and Commit.
Report stale inputs instead of silently adopting a newer target. A preview
is advisory and never authorizes a later write.

Apply an export owner first. Only after Applied, plan consumers against its
confirmed output, using the expected successful owner result for that step.
An independent owner change must not slip into a running batch. A failed
owner blocks dependent work. Continue unrelated Applications. Do not restart
consumers after image-only owner updates with unchanged output and authority.
Respect the existing rules for incompatible export replacement.

After interruption, use catalog evidence to identify completed, resumable
or blocked operations. Re-running the selection must not restart already
current Applications. Preserve successful independent results and report
each failure or stale selection.

### 6. Cost and acceptance

Follow [ADR-069](0069-simple-designs-and-execution-cost.md) and
[ADR-076](0076-direct-import-validation.md). Batch dependency reads, reuse
resolved inputs within a single consistent calculation and preserve fresh
checks at authority boundaries. Do not create speculative Plans, copy
documents for comparison, or maintain a new dependency graph, reverse index
or invalidation service without measured need.

Exercise a logging change and return to inheritance, an overridden timeout,
management-only and application credential changes, an endpoint change,
an owner and consumer, concurrent edits, partial failure and restart.
Include two Workloads with only one affected. Verify continued delivery to
the untouched recipient and no unnecessary external writes. Use focused
controls for query counts, repeated resolution and Pod patches. Compare
like-for-like request counts and elapsed time on representative single and
batch paths. Keep one representative end-to-end rollout.

## Delivery order

[#430](https://github.com/hamstix/haby/issues/430) named variants,
[#429](https://github.com/hamstix/haby/issues/429) one decision,
[#428](https://github.com/hamstix/haby/issues/428) effective selection,
[#420](https://github.com/hamstix/haby/issues/420) one Application,
[#419](https://github.com/hamstix/haby/issues/419) connection changes,
[#418](https://github.com/hamstix/haby/issues/418) impact across Applications,
[#421](https://github.com/hamstix/haby/issues/421) batch execution.
