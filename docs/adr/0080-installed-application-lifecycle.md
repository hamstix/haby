# ADR-080: Update, suspend and retire installed Applications

- Status: Accepted for P4
- Date: 2026-12-18
- Scope: Decisions for the [remaining P4 work](../../ROADMAP.md#2-operate-an-existing-installation). Command examples are target interfaces.

## Context

A release can add a worker, change an endpoint and retire a component while
other consumers continue to run. Maintenance can also require the new image
to be installed before a migration, with all old instances gone and no new
instances running. Operators need to resume either operation after interruption.

## Decisions

### 1. Use the ordinary Deployment update (#422)

Compare the installed and proposed effective states in one Application Plan.
Allow operational changes at the same Application version and image. Combine
changes into one conditional update per affected Deployment. Follow
[ADR-049](0049-kubernetes-object-ownership-and-uncertain-writes.md) for created
and adopted objects, preserving UID and fields outside Haby's ownership.

| Change | Plan outcome |
| --- | --- |
| No effective difference | No Kubernetes write |
| Replicas, rollout strategy, minimum readiness or supported Deployment metadata only | Patch in place without changing the Pod template |
| Image, CPU/memory requests or limits, probes, environment variables, container ports, Pod template metadata or effective configuration | One template rollout, observe Kubernetes readiness |
| Rename, namespace move, selector change, incompatible reference or uncertain ownership | Refuse before mutation |

Keep the bounded [Workload declaration](0047-kubernetes-workload-declarations-and-placement.md).
Validate references from existing companions even when their inventory is fixed.
When scaling from one to two, revalidate the exact publication, bindings,
bootstrap and delivery authority. If unchanged, retain the first Pod's access
and let the new replica obtain the same document without republishing it.
Reusing a document must never suppress a required replica patch. Refuse stale
or revoked authority. Exercise drift, lost replies and replay.

### 2. Address network objects independently (#423)

A Workload can have zero or more named ClusterIP and headless Services and
zero or more named Ingresses. Each Service selects its own subset of declared
container ports. Default the target to the matching port name and allow an
explicit target when names differ. Validate the target and protocol.

| Service | Exposed port | Container target |
| --- | --- | --- |
| primary | http-local 80 | http 5005 |
| primary | grpc-local 5006 | grpc 5006 |
| http-discovery (headless) | http 5005 | http 5005 |
| grpc-discovery (headless) | grpc 5006 | grpc 5006 |

An Ingress names its Service and port and respects placement. Protect external
TLS material and shared routes. NodePort, LoadBalancer and Gateway API are
outside this decision.

Plan Create, Adopt, Update, Retire or no change per object. A single release
may adopt two Services and create a third. Plan only observes Kubernetes.
Recheck identity, absence and ownership before explicit execution. Preserve
UIDs and assigned network identity. Refuse implicit replacement. A network-only
edit does not restart Pods.

Preserve a compatible existing selector such as a Service matching only
`app` against a Deployment matching `app` and `tier` only if the intended
Pod template matches and exclusive selection can be established. Check other
controllers and matching Pods. An empty Pod list alone proves nothing.
Refuse ambiguous or changed evidence. Never silently widen a selector.

### 3. Change the release composition (#424)

Allow mixed additions, updates and removals of Components, Workloads, Bindings
and supported Resources in one Plan without a count limit per release.
Adding the first or removing the last Workload is valid. The Application and
retained Resources can survive without a Workload. Treat a rename as addition
and retirement. Refuse unresolved physical name collisions.

Prepare new dependencies and documents, create or adopt new members, update
changed members and wait for required replacements. Retire only exact owned
objects explicitly listed in the Plan. Successful explicit Adopt transfers
full lifecycle ownership of a Resource or Workload under the same type-specific
retention or deletion policy as Haby-created objects. The current ownership,
identity, authorization and dependency guards apply equally to both origins.
Recorded provenance remains audit evidence. Observation, incomplete adoption
and Reference never transfer lifecycle ownership. Prior use-only attachments also confer no ownership.
Keep old delivery until recipients retire, then revoke obsolete
access and record Applied. Protect peers, unmanaged recipients and
[export consumers](0073-declarative-resource-exports.md). Preserve prior
effects for recovery and issue fresh grants on reintroduction.

### 4. Check first installation before staging credentials (#439)

Provide an authorized read-only Host lookup by exact `EnvironmentRecordId`
and `ApplicationRecordId`. Read only catalog metadata. Return Present with the
deployment ID and desired generation even when pending. Report Absent only
after confirming scope and absence. Unknown scope, denial or read failure must
stop staging without disclosing inaccessible records.

The result reserves nothing. Keep staged evidence temporary and reclaimable.
Require `ExpectedAbsence` at Plan and again atomically at Commit. A competing
installation invalidates the first-install attempt.

### 5. Keep maintenance state in Haby (#425)

Use one public operation path for operators and release tools. The selected
context identifies the Host and Environment. Support Application targets,
`--component` and explicit `--workload` disambiguation. Operate once per
Workload regardless of how many Services expose it.

1. `habyctl stop orders --component worker` records the live desired
   `Deployment.spec.replicas` before setting zero. Save five if the manifest
   says three but the operator scaled to five. Never count ready Pods.
   Persist a stop reference bound to the installation, Component, Workload,
   Deployment UID and origin generation. Wait for old instances to terminate.
   Repeated Stop and recovery preserve the original count and reference.
2. An ordinary serialized image or configuration update carries the same
   reference across generations. Verify the updated template, effective zero
   and absence of old Pods. Do not wait for running Pods or claim delivery.
   Failed updates, interrupted migrations and Host restart leave the hold active.
3. The caller sequences independent Jobs or SQL and links its Start step to
   the original Stop. Haby owns the count and recovery of each operation.
   The caller owns release order, session recovery and the decision to start.
4. `habyctl start orders --component worker` resolves that active stop.
   Validate the same incarnation and current expected generation. Restore the
   saved count once and wait for readiness with current authorized configuration.
   An original zero stays zero. Starting a Deployment adopted at zero with no
   prior positive count requires explicit intent and a known target.
   Replaying Start reconciles the result without another restart.

Refuse missing or ambiguous evidence, competing writes, replacement, scale
changes, conflicting autoscaling and Restart while held. Resolve pending or
uncertain operations before Start. Outside a hold, `habyctl restart orders`
preserves image, configuration and scale, and waits for replacement readiness.
Reconcile an uncertain request before treating a repeat as a new restart.

### 6. Uninstall and reinstall with retained data (#426)

Show exact objects, consumers, access and Resource dispositions with
`habyctl uninstall orders --preview`. Require authorization and confirmation
for `habyctl uninstall orders`. Report blocking consumers without cascading.
Remove only proven owned Workloads, network objects and dedicated ServiceAccounts.
Revoke obsolete delivery, detach References and preserve external Secrets,
PVCs, imported assets, retained databases and logins, history and audit.

Support `habyctl resource list --application orders` and
`habyctl resource list --retained`. Resume interrupted cleanup by observing
completed effects. Reinstall against verified retained identities with fresh
grants. Until the separate deletion work lands, retain physical Resources.

### 7. Make the operator guide the acceptance scenario (#427)

Use one disposable installation with real PostgreSQL and Kubernetes, a small
versioned Application and one independent consumer. Keep a reproducible
`examples/lifecycle/` walkthrough with manifests and a small verification
script. Use public commands for adoption with existing data, creation,
configuration refresh, mixed update, stopped update, recovery, removal and
reinstall. Verify delivery, old access retirement, network continuity,
retained data and cleanup. Exercise failures separately where possible.

Reuse the existing harness. No catalog edits, second planner, release journal
or recovery engine in the example. Follow [the PostgreSQL qualification
policy](../development/postgresql-block-qualification.md). This scenario
does not depend on physical deletion.

### 8. Implement physical deletion last (#440 and #441)

First define the Provider-neutral policy and guarded commands. Then implement
the stock PostgreSQL adapter and update the Provider guide. Keep physical
checks in the adapter under [ADR-075](0075-provider-isolation.md).

- Default to Retain, including unknown types, databases and database logins.
  A Provider may explicitly support Delete for a type such as a disposable
  messaging user. An installation may tighten it to Retain.
- Only verified provisioned or explicitly adopted assets qualify under
  [ADR-081](0081-resource-acquisition.md). Delete may run automatically only
  after confirmed retirement. Retain needs explicit purge. Neither path can
  destroy a referenced or otherwise externally managed object.
- Preview a retained target with `habyctl resource purge orders main-db --preview`.
  Allow a single target or an explicit group such as
  `habyctl resource purge orders main-db main-login`, and `habyctl uninstall orders --purge`
  for eligible assets. Show exact effects and blockers. Require destructive
  authority and confirmation. `--yes` skips only the interactive question.
- Before each effect, recheck all Applications' Applied and pending desired
  uses, live exports, outstanding grants, in-flight operations, direct
  dependencies, ownership and physical identity. Block uncertainty. Historical
  revisions and unused uploads alone are not live references.
- Serialize admission against new dependencies through completion. Reject
  stale Plans at Commit. Record each effect and reconcile uncertain outcomes
  before retry. The Provider checks external blockers and confirms the result.
  The catalog cannot prove absence of consumers outside Haby.
