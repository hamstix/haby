# ADR-085: Declare Workload selectors and replace a Deployment explicitly on Adopt

- Status: Accepted for P4. Implementation tracked in [#458](https://github.com/hamstix/haby/issues/458) and [#459](https://github.com/hamstix/haby/issues/459).
- Date: 2026-12-20

## Context

An existing Deployment may select `app=orders,tier=backend` while its ClusterIP
and named headless Services both select `app=orders`. Compatible selectors can
already coexist under [ADR-080](0080-installed-application-lifecycle.md).
Removing `tier` from the Deployment selector requires a new Deployment because
the [Kubernetes selector is immutable](https://kubernetes.io/docs/concepts/workloads/controllers/deployment/#label-selector-updates).

In-place adoption can leave undeclared Pod inputs untouched. Rebuilding the
Pod template from only declared fields could silently drop environment
variables, volumes or mounts. A valid Placement can also be the wrong one
for the installation. Detect those errors while the original still runs.

## Decision

### Separate selection from ownership

Use one typed Kubernetes Workload declaration for fresh Provision and Adopt.
Support explicit user labels and a bounded nonempty equality selector.
Apply the common user labels to Deployment metadata and the Pod template.
Require every selector pair on the template. Use the same effective selector
for new companion Services by default. Preserve independently named Services,
their ports and compatible distinct selectors. No label name is hardcoded.
Reject reserved or conflicting labels. Omission retains safe generated
defaults on fresh installs and compatible immutable selectors on adoption.

For example, declare `app=orders` for the Deployment and Pods and select it
from both Services. The final template and selectors omit `tier`. Reserve
`haby.dev/owner` and `haby.dev/managed-workload` for Haby metadata on managed
objects and the canonical template. An explicit selector need not include
either. Retain the safe generated pair by default. A label never authorizes
takeover or configuration delivery. Verify exact ownership, UID and controller
chains under [ADR-049](0049-kubernetes-object-ownership-and-uncertain-writes.md).

Prove both that the requested selectors exclude foreign targets and that
other controllers cannot claim the new template. Check Services, controllers
including scaled-zero peers, ReplicaSets and Pods. Refuse incomplete, stale or
ambiguous inventories. Preserve unrelated metadata. Never require widening or
narrowing an existing compatible Service just to match the Deployment.

### Make the effective target inspectable before deletion

Use the existing read-only planning path and one target builder for comparison
and execution. Show the operator a redacted report before requesting consent.

| Check | Required evidence |
| --- | --- |
| Where | Environment, Provider alias and instance, verified cluster and namespace identity, selected Placement name, assignment source, revision and effective overrides, object names and live UIDs |
| What changes | Old and proposed selectors and labels, image, replicas, rollout settings, Service ports and targets, expected downtime, new Deployment UID and unchanged assets |
| Pod inputs | For every container and init container, compare names, literal or reference sources, keys, ordering where significant, optionality, volumes, mount paths, subpaths, modes, read-only flags, PVC identities and data dependencies |
| Runtime | ServiceAccount, bootstrap and token mounts, pull credentials, scheduling, resources, probes, security settings, sidecars and admission changes |
| Feasibility | Required permissions, dependency availability in the chosen namespace, exclusivity, autoscaler conflicts, owner references and cascading deletion risks |

Resolve Placement using [ADR-047](0047-kubernetes-workload-declarations-and-placement.md).
Show how defaults and overrides produced each relevant difference. Keep
Workload-owned inputs in the Workload. Fix the responsible declaration or
assignment and create a fresh Plan when a mismatch is found.

Compare the live and proposed templates **in both directions**, normalizing
only known server defaults and accounting for explicitly owned runtime fields.
An omitted live variable, changed value source, missing mount or different PVC
blocks replacement. Identify the container, field path and difference category
without printing secret values. Never persist raw live manifests or copy
unknown fields into the new object. Refuse unsupported or unverifiable inputs,
including `envFrom`, injected sidecars or ephemeral storage whose loss cannot be
excluded. Do not fetch secret payloads to populate a preview. An explicit
selector change cannot authorize unrelated input loss. For example, a legacy
ConfigMap file mounted with a subpath must still be declared. If document
delivery supersedes it, retire the mount in a separate verified change
before replacement, then plan again against the new live state. If that
transition is unsafe, preserve the mount or stop. Never delete its source.

Use non-persisting admission checks where applicable. A same-name create
cannot be rehearsed as if the occupied name were free. Distinguish verified
facts from limitations. Admission cannot guarantee future scheduling, image
pulls, volume attachment or readiness. A missing mandatory proof blocks
deletion. Never create a live trial Deployment to test Placement.

### Replace only during explicitly authorized Adopt

Ordinary UPDATE and default Adopt still refuse incompatible selector changes.
This is a narrow exception to in-place adoption under
[ADR-071](0071-direct-plans-and-workload-adoption.md). Do not add a force flag.

1. Bind consent to the exact Plan, target, source UID and resourceVersion,
   proposed selector and disclosed interruption. Verify get/list, create,
   delete and other required permissions using the executing identity.
   Do not grant Service or storage deletion for this operation.
2. Persist intent in the existing operation journal. Immediately before
   deletion recheck Placement, authority, dependency identities, live inputs,
   routing and exclusivity. Refuse drift. Ensure the old Deployment cannot
   garbage-collect preserved objects. Delete only that Deployment with UID
   and resourceVersion preconditions.
3. Wait for the old UID, its ReplicaSets and Pods to disappear. Recheck
   vacancy and dependencies. Create under the same name and namespace using
   the verified target. A concurrent foreign occupant is a conflict.
4. Verify the new UID and template, effective replica intent, readiness,
   authorized delivery and routing. Preserve Service names, UIDs, assigned
   IPs, headless behavior, ports, PVCs and data. A Service can temporarily
   have no ready endpoints. Retire obsolete access before reporting success.
5. On interruption or lost acknowledgement, inspect actual state against
   the durable operation and exact ownership evidence before continuing.
   Never repeat an uncertain delete, accept a name alone or silently roll back.
   If recreation cannot proceed, report the interruption and the supported
   recovery step. Never claim Applied while the replacement is unresolved.

## Verification

Compare fresh creation and replacement on disposable Kubernetes. Verify
equivalent selectors, effective labels, delivered settings, real mounted data
and traffic through ordinary and headless Services. Compare identities within
the same installation, allowing the deliberate Deployment UID change.
Exercise restart and lost replies. For wrong Placement, input loss, stale
identity, missing permission or conflicting selection before deletion, prove
zero destructive calls and an intact original Deployment.
