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
and supported Resources in one Plan and one Commit without a count limit per
release. Show the same action and exact target for each changed Component in
both reviews. For example, show `Update` for `api`, `Create` for `consumer` and
`Delete` for `worker`. Keep the change details from §1 for updated Workloads.
Adding the first or removing the last Workload is valid. The Application and
retained Resources can survive without a Workload. Treat a Component rename
as Create and Delete. Refuse unresolved physical name collisions.

Prepare new dependencies and documents, create or adopt new members, update
changed members and wait for required replacements. Retire only exact owned
objects explicitly listed in the Plan. Successful explicit Adopt transfers
full lifecycle ownership of a Resource or Workload under the same type-specific
retention or deletion policy as Haby-created objects. The current ownership,
identity, authorization and dependency guards apply equally to both origins.
Recorded provenance remains audit evidence. Observation, incomplete adoption
and Reference never transfer lifecycle ownership. Prior use-only attachments also confer no ownership.
Keep old delivery until recipients retire, then revoke obsolete access.
Protect peers, unmanaged recipients and
[export consumers](0073-declarative-resource-exports.md). If interrupted,
resume deletion from the existing operation journal. Verify uncertain effects
before proceeding. Keep the Component name reserved until deletion and access
revocation are confirmed.

Remove the installed Component record, its active bindings and its Stop and
Scale state, release its name and record Applied. A Component is either
installed or absent. Keep the operation journal and manifest versions for
audit. Do not keep a retired Component, a separate instance history or a
restore path.

Adding the same name later is an ordinary Create with a new identity and
fresh grants. Never reuse old access or let a replay of the earlier Delete
affect the new Component. Resources follow their own Retain or Delete policy
under §8. Removing a Component alone never authorizes purging its database.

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
2. Each serialized update preserves the original
   stop reference and saved count. Record the Workload as `Suspended`
   only after verifying the active hold, the same Deployment UID, the
   target Pod template, zero desired and actual replicas, and the absence
   of old Pods, including terminating ones. Persist this evidence for the
   exact Workload and generation. Zero replicas alone do not prove a hold.

   Once all other generation requirements are met, mark the generation
   `Applied`. It is the ordinary baseline for subsequent updates. For a
   suspended Workload, do not wait for running Pods or claim readiness
   or configuration delivery. Other Workloads retain their normal checks.
   Updates never start a suspended Workload. Failed updates, interrupted
   migrations and Host restarts leave the hold active.
3. The caller sequences independent Jobs or SQL and links its Start step to
   the original Stop. Haby owns the count and recovery of each operation.
   The caller owns release order, session recovery and the decision to start.
4. `habyctl start orders --component worker` resolves that active stop.
   Validate the same incarnation and current expected generation. Apply the
   current Start target once. It defaults to the count saved by Stop. For a
   positive target, wait for the updated Pods to become ready with the current
   authorized configuration. At zero, release the hold without claiming
   readiness or delivery. Replaying Start never triggers another restart.

Refuse missing or ambiguous evidence, competing writes, replacement, unexpected
scale drift and conflicting autoscaling. Resolve pending or uncertain operations
before Start. Refuse Restart while held. Outside a hold, `habyctl restart orders`
preserves image, configuration and scale, and waits for replacement readiness.
Reconcile an uncertain request before treating a repeat as a new restart.

#### Change the declared count while stopped (#422)

Accept a replica change during an active Stop. Keep the Deployment at zero
and preserve the original Stop reference and saved count. Show the live zero
and the proposed Start target in Plan. A count-only change needs no Kubernetes
write while held.

Compare successive manifest declarations. Once the update is Applied, a
changed count becomes the target for the next explicit Start and supersedes
any earlier Scale. An unchanged declaration preserves the current Start
target across updates, repeated Stop and Host recovery. A pending or failed
update cannot replace that target. Verify it from current protected state.

For example, declare three, Scale to two and Stop. An image update that still
declares three leaves the Start target at two. Changing the declaration to
four keeps the Deployment at zero until Start restores four. A later update
that still declares four preserves that target.

#### Selective updates with an inactive Workload

A selective update may leave an unaffected Workload at zero without an
active Stop. Verify the retained Deployment UID, unchanged template, zero
desired and actual replicas, and absence of Pods, including terminating
ones. Require evidence that the member needs no change. Leave it untouched.

When all other requirements are satisfied, report the generation as
`Applied` with aggregate `CurrentReady=false` and
`CompletionReason=applied-with-inactive-workload`. This reason adds no
durable state. Claim neither readiness nor configuration delivery for the
inactive member. Only an active Stop with matching evidence permits
`Suspended`.

Refuse a rollout that affects an unheld Workload at zero. The operator
can explicitly Stop it to update at zero or Scale it to a positive count.

#### Explicit operator scaling

Use the same maintenance path, selectors and per-Workload recovery for
`habyctl scale orders --replicas 5` and
`habyctl scale orders --component worker --replicas 5`.

1. Scale sets the live desired replica count without editing the Application
   manifest. A positive target can start a Deployment adopted at zero when
   there is no active hold.
2. Keep the last confirmed scale for the same Deployment across Stop/Start,
   image and configuration updates and Host restarts. A later Scale or an
   explicit change to the declared replica count supersedes it. Compare
   successive manifest values to distinguish a change from an unchanged default.
3. `--replicas 0` is Stop. Preserve the first saved count and stop reference.
   If a Deployment is already at zero without a hold, record the hold without
   rewriting its scale.
4. Refuse positive Scale while held, even during migrations. Require explicit
   Start first. Scale cannot release a hold.
5. Preserve the Deployment UID, image, Pod template and configuration. Do not
   repeat Resource effects or roll existing Pods to change the replica count.
6. Revalidate current authority for configured Workloads. New Pods obtain the
   existing document without republication. Wait for the target readiness.
7. Refuse manual Scale under an active HorizontalPodAutoscaler (HPA).
8. After validating the target and authority, an already satisfied scale
   requires no Deployment write. Reconcile uncertain results before retrying.

For example, adopt at zero with three declared replicas, scale to five, then
update the image. Stop and Start restore five. Scale to two and reconfigure
to keep two. A later manifest change from three to four sets four under #422.

#### Verify a retained Deployment after maintenance

An image update may have written six replicas. A later generation can retain
that Deployment and the operator can then scale it to three. Verify the
original update against six. Use three for the next update when the declared
count is unchanged. Stop, Start and Scale preserve the original action evidence.

First check whether the existing protected Applied member, terminal
`DeploymentIntent` and receipt together prove the original inputs. Match the
Workload, operation, attempt, UID, input fingerprint, effective replica count
and any stop reference. A value in the intent alone cannot prove that the
override was authorized. Reuse every value already verified by these records.

Only if a required link is missing, freeze the minimum missing evidence on
the existing member when retaining a verified Applied action. Carry it forward
only for the same action and physical identity. A new confirmed Deployment
write establishes its own evidence. Reject missing or inconsistent proof before
any effect. Check current authority, hold and live state separately on every
maintenance request. Follow ADR-083 without scanning earlier generations.
Keep the existing tables and public API.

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
