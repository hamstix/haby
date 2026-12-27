# Kubernetes Workload and Placement v1alpha1

Issue #177, ADR-046/047/049/054/055, extended by #248. The original pure-contract
scope is retained in historical sections below. The bounded initial Deployment
executor supports effective ports/probes. #423 extends the ordinary Workload
lifecycle to independently named network objects; the exact scope is described
below. The original implementation status near the end is historical.

## Closed field matrix

Every object below is closed: unknown members and explicit null refuse. Optional
means absent, never null. Arrays are bounded, unique by their stated identity,
and replace as a whole; composite overrides also replace as a whole. Defaults
apply only in pure planning, never during extension-property normalization.
All integer numbers use exact mathematical semantics (1, 1.0 and 1e0 agree).
Strings are ordinal, without trimming, expansion, templating or conversion.

| Location | Fields, types and bounds | Required, defaults and semantics |
| --- | --- | --- |
| Core Workload | type, providerRef, placementRef, properties | Exact type kubernetes.workload/v1alpha1; providerRef required; placementRef optional local ID; obsolete profile refuses. |
| Workload properties | image, containerName, nameOverride, labels, selector, ports, env, probes, volumes, mounts, services, ingresses, routes, configuration, overrides | image required; containerName defaults app; other fields optional; one Deployment/main container only. |
| image composed | name (1..128 lower-case repository path), tag (1..128), tagFrom | name and exactly one of tag or tagFrom=applicationVersion. No repository alias. |
| image complete | reference (1..512) | Exclusive with name/tag/tagFrom; explicit registry/path and tag or sha256 digest required. |
| containerName | DNS label, 1..63 | Independent of image and object name; future managed rename refuses. |
| nameOverride | DNS subdomain, 1..253 | Replaces applicationId-componentId-workloadId completely; no truncation/hash/random fallback. Validate every selected kind separately. |
| Workload properties.labels and properties.selector | optional equality maps | Each supplied map contains 1..64 unique keys with nonempty string values. The union contains at most 64 distinct keys. |
| Workload properties.ports / Placement spec.ports | map, 0..32 named entries | Names 1..15 lower-case labels starting with a letter, without adjacent hyphens; each port has containerPort integer 1..65535 and optional protocol TCP/UDP (default TCP). |
| env | map, 0..128 variable names | Name [A-Za-z_][A-Za-z0-9_]*, max 128. Each value is exactly one of value string (0..4096), configMapKey or secretKey. |
| key reference | name, key, optional | Existing DNS-subdomain name; key 1..253 [A-Za-z0-9._-], excluding dot, dot-dot and every leading double dot; optional boolean defaults false. No ownership or envFrom. |
| Workload properties.probes / Placement spec.probes | startup, liveness, readiness | Independent whole-group inheritance/replacement under #248; explicit `{}` disables. Missing slots in an explicit group stay absent. |
| probe | httpGet or tcpSocket; initialDelaySeconds, periodSeconds, timeoutSeconds, successThreshold, failureThreshold | Exactly one action. Delay 0..3600 default 0; period 1..3600 default 10; timeout 1..3600 default 1; success 1..100 default 1; failure 1..100 default 3. Startup/liveness success must be 1. |
| httpGet | port, path, scheme | Named effective TCP port; absolute path 1..2048; scheme HTTP/HTTPS default HTTP. No arbitrary headers. |
| tcpSocket | port | Named effective TCP port. |
| volumes | map, 0..32 DNS-label entries | Each exactly one of configMap, secret, persistentVolumeClaim. |
| ConfigMap/Secret volume | name, optional | Existing DNS-subdomain name; optional defaults false. Entire referenced object mounted; no ownership. |
| PVC volume | name, readOnly | Existing claim; readOnly defaults false. |
| mounts | array, 0..64 | volume, mountPath required; readOnly defaults true for ConfigMap/Secret, false for PVC; optional subPath. Unique mountPath. |
| mount paths | mountPath 1..1024; subPath 1..1024 | Absolute normalized Linux mountPath other than /; relative subPath; no empty/dot/dot-dot segments, backslash or NUL. ConfigMap/Secret cannot be writable; readOnly PVC cannot be mounted writable. Haby runtime-token mounts are not user declarations. |
| services | map, 0..16 named entries | Each entry requires type ClusterIP or Headless and 1..32 named exposed ports; optional nameOverride. Port has port integer 1..65535 and optional targetPort naming an effective container port. Omitted targetPort defaults to the exposed port key. Protocol is inherited from the target. |
| ingresses | map, 0..16 named entries | Each entry requires 1..32 routes, with the same host/path fields and explicit serviceRef + exposed Service port key; TCP on a regular Service. Optional nameOverride. Named routes must be unique across the Workload. |
| routes (legacy singleton) | array, 0..32 | Unique (hostLabel,path); hostLabel DNS label; path absolute 1..2048, forbidding //, /./, /../, %2f/%2F and trailing /. or /..; port references effective TCP port; pathType Exact/Prefix defaults Prefix. |
| configuration | documents | Required nonempty unique array 1..128 Component-local IDs. No body, bearer credential, merge order or implicit all-documents. Absent block means no Haby retrieval/binding/token projection. |
| overrides | replicas, strategy, minReadySeconds, rolloutSeconds, resources, service, headlessService, ingress | Only these operational fields; no Provider, namespace, image, env or nodeSelector override. |
| Placement envelope | apiVersion, kind, metadata, spec | apiVersion haby.dev/v1alpha1, kind KubernetesPlacement; metadata name local ID and revision positive integer <=2147483647. Portable content carries no internal UUID. |
| Placement spec | namespace, registry, repositoryPrefix, nodeSelector, imagePullSecrets, ports, probes, replicas, strategy, minReadySeconds, rolloutSeconds, resources, service, headlessService, ingress | namespace required DNS label; no default namespace. Exact Environment/Provider binding supplied separately to pure resolution. |
| Placement runtimeConfiguration | endpoint, tls, client | Optional closed block; required for configured executable preparation. Endpoint/trust/settings freeze from the exact revision. See the [complete #223 field/range and bootstrap contract](../development/223-configured-deployment-bootstrap.md). No Workload override, Host fallback or credentials. |
| registry | address string 1..253 | Required for composed image only. Unambiguous lower-case dotted hostname/IP, localhost, or single-label host with explicit decimal port 1..65535. No URL scheme, path, credentials or implicit Docker Hub. |
| repositoryPrefix | string 1..128 | Lower-case repository path, optional; no leading/trailing slash. |
| nodeSelector | map 0..64 | Kubernetes qualified label keys (optional DNS prefix plus name); values 0..63 alphanumeric with interior -_.; absent empty. |
| imagePullSecrets | array 0..32 | Unique existing DNS-subdomain names; absent empty. |
| replicas | integer 1..10000 | Default 1; zero is not suspend. |
| strategy | type; maxSurge; maxUnavailable | Whole object replacement. Type RollingUpdate/Recreate required. RollingUpdate defaults each bound to 25%; Recreate forbids both. |
| surge/unavailable | integer 0..10000 or percent string 0%..100% | Both cannot be zero. No floating coercion. |
| minReadySeconds | integer 0..3600 | Default 0. |
| rolloutSeconds | integer 1..86400 | Default 600; observation budget, distinct from client/API deadlines. |
| resources | requests, limits | Optional whole objects; each optional cpu and memory strings. At least one field in each present object; requests <= limits for each shared dimension. |
| cpu | decimal cores or integer millicores | Positive <=10000 cores; at most three fractional core digits; no exponent or rounding. |
| memory | positive integer with optional Ki/Mi/Gi/Ti suffix | <= 1 PiB exact bytes; no decimal/double rounding. |
| service/headlessService | enabled boolean | Default disabled independently; if enabled use all effective named ports, service port equals containerPort. Ordinary Service is ClusterIP. Both may coexist. |
| ingress | enabled, className, domain, tlsSecret | enabled required; disabled forbids other fields. Enabled requires className DNS-subdomain and domain DNS hostname; optional existing TLS Secret. Whole policy replacement. Requires ordinary Service and nonempty valid routes; host = hostLabel.domain. No wildcard/template/annotations/shared routing. |

## Workload labels and selection (#458)

To select Pods with a single label, set these Workload properties.

```json
{
  "image": {"reference": "registry.example/orders:v1"},
  "selector": {"app": "orders"},
  "labels": {"example.org/team": "shipping"}
}
```

The Deployment and its Pod template get both user labels. The Deployment and
new companion Services select only `app=orders`. Omit `labels` to apply just
the selector pairs alongside ownership metadata. Repeating an identical pair
in both maps counts once. Different values for the same key refuse admission.
With only `labels` or neither map, fresh Deployments use the generated pair
and adoption retains the compatible existing immutable selector.

Keys are at most 253 characters including any lowercase DNS prefix and slash.
The key name after the optional prefix and each value are 1..63 characters,
start and end with ASCII letters or digits, and may also contain dots,
underscores and hyphens internally. Both maps reserve exactly `haby.dev/owner`,
`haby.dev/managed-workload`, `haby.dev/write-operation` and
`haby.dev/target-generation`. Haby sets the first two as labels on managed
objects and the canonical Pod template. Adding them during adoption triggers
a rollout even when the image stays the same. Labels alone never establish
ownership or authorize configuration delivery.

For routine Adopt, omit `selector` to preserve the compatible live selector.
If you declare it, match the installed Deployment selector exactly. For
ordinary UPDATE, keep the selector unchanged and edit only `labels` in a new
Application revision. Run the existing Plan, Commit and Execute flow. Adding,
changing or removing a declared label updates both metadata maps in place
and may roll the Pods. The Deployment keeps its UID, unrelated metadata
and any Pod labels required by its selector. A conflicting existing label,
a broken Service route or an overlapping peer stops the change. Plan and
the pre-write check both evaluate the resulting template.

For a proven Deployment selector mismatch, `plan create` returns the JSON
reason `immutableSelectorMismatch` with `planInputUnavailable` for Adopt or
`unsupportedShape` for UPDATE. Correct the declaration and plan again.
Other failures, including incomplete discovery, do not imply a selector
mismatch. Neither operation recreates the Deployment.

## Explicit replacement during initial adoption (#459)

Prefer omitting the selector when adopting an existing Deployment. If its
immutable selector must change, use the [replacement procedure](../adr/0085-workload-selectors-and-adoption-replacement.md)
only during initial adoption. For example, an installed Deployment selects
`app=orders,tier=backend`. Both Services select `app=orders`. Declare
`"selector":{"app":"orders"}` in the Workload. If a Service still requires
`tier=backend`, retain that pair in `labels` or stop. The old and proposed
Pod templates must satisfy the routes, including port targets. A peer can
conflict even at zero replicas.

List each Deployment to replace by its exact component and Workload in
`migration.json`. Use the same Plan for the remaining ordinary acquisitions.

```json
{"workloads":{"mode":"adopt-or-create","replaceDeployments":[{"component":"api","workload":"main"}]}}
```

```text
habyctl plan create orders --version 1.0.3 --expected-absence --acquisitions migration.json
habyctl plan get <plan-id>
habyctl plan check <plan-id>
habyctl plan commit orders
habyctl execute orders
```

Expected absence applies to Haby's deployment record. The selected Kubernetes
Deployment must exist. Review all members of the Plan (up to 32 Workloads),
including ordinary creation, object UIDs and management handoffs. Check the
authenticated endpoint, Provider revision, Environment, namespace UID, selected
Placement, assignment and overrides. Compare selectors, labels, images, replica
counts, rollout settings, Service ports, runtime access and Pod inputs.
An unverified Secret reference means Haby compared the reference without
reading the Secret. Verify availability separately. Preserve required files,
mount paths, subpaths, modes and bound PVCs. Correct missing declarations
or wrong assignments before making a new Plan.

The interactive prompt requires `accept replacement`. For unattended approval
use `habyctl plan commit <plan-id> --accept-replacement` after reviewing the
exact Plan. Both paths approve the listed management handoffs and downtime.
A changed Plan requires new approval. Commit records the decision. Execution
uses the current caller's rights and rechecks the cohort before external
changes and after dependency work. Allow namespace and dependency reads,
inventory including autoscalers, identity and access reviews, and the planned
writes including Deployment delete and create. Service and storage deletion
are outside this procedure.

Replacement is sequential and can interrupt traffic. Each deletion requires
the reviewed UID and resourceVersion. Haby waits for the old Deployment and
its descendants to disappear before creating a new UID at the same name.
Services retain their UIDs and addresses but can temporarily have no ready
endpoints. Admission, scheduling, image pulls, storage attachment and readiness
can still fail. There is no automatic rollback.

After interruption, inspect `habyctl deployment generation get <deployment-id> <generation>`
and compare the operation evidence with live identities and ownership. Never
repeat an uncertain deletion or remove a conflicting occupant. Resolve the
blocking condition and run `habyctl execute orders` from any authorized client
against the same accepted target. Confirmed work is retained. If the evidence
cannot establish a safe continuation, stop. Check readiness, Applied, mounted
data and traffic through both Services before declaring the migration complete.

## Named network objects (#423)

The presence of either named map selects the named roster. The other map defaults
to empty. Legacy Workload `routes` and `overrides.service` / `overrides.headlessService`
cannot be combined with named maps. Placement ingress policy still supplies the
class, domain, enabled flag and optional existing TLS Secret. Legacy singleton
syntax retains its original names and behavior when both named maps are absent.
The total roster, including Deployment and any runtime ServiceAccount, is bounded
at 16 objects per Workload.

For example, the following properties expose both ports through `primary`, while
separate headless Services each select one port. The Ingress refers to the Service
port named `http-local`.

```json
{
  "image": {"reference": "registry.example/app:v1"},
  "ports": {"http": {"containerPort": 5005}, "grpc": {"containerPort": 5006}},
  "services": {
    "primary": {"type": "ClusterIP", "ports": {
      "http-local": {"port": 80, "targetPort": "http"},
      "grpc-local": {"port": 5006, "targetPort": "grpc"}
    }},
    "http-discovery": {"type": "Headless", "ports": {"http": {"port": 5005}}},
    "grpc-discovery": {"type": "Headless", "ports": {"grpc": {"port": 5006}}}
  },
  "ingresses": {"external": {"routes": [
    {"hostLabel": "orders", "path": "/", "serviceRef": "primary", "port": "http-local"}
  ]}}
}
```

Named object's default physical name is the resolved Deployment name followed by
`-` and its logical key. An explicit `nameOverride` selects one existing or
required physical name in the same Placement namespace. It confers no ownership
or permission. Each name is validated independently and collisions refuse.

Create and explicit AdoptOrCreate use exact named observations. When you
supply labels or a selector, retain an existing Deployment selector, or
change named network objects on an existing Deployment, grant
permission to list Services, Deployments, ReplicaSets, Pods, StatefulSets,
DaemonSets, Jobs, CronJobs and ReplicationControllers in the namespace.
This includes Workloads without Services. Each list must be complete within
512 entries and 4 MiB. Every Service selector must match the intended Pod
template. Haby checks both directions, including other planned Workloads,
controllers at zero replicas and existing Services that would select these
Pods. A matching Pod must belong to the Deployment through its ReplicaSet.
A name or ownership label alone cannot establish identity. Missing, denied,
ambiguous or stale evidence stops the operation. Existing selectors and
assigned Service network identity are preserved.
NodePort remains limited to the previous singleton adoption contract; named
Services support ClusterIP and headless only.

When the named Deployment is absent but a Service already exists, its selector
must have complete vacant-namespace evidence before adoption and creation. No
matching Pod or competing controller template may exist, including a scaled-down
controller. Haby checks the same selector again before effects, then checks the
confirmed Deployment owner and identity for readiness.

For an installed Workload, edit the named `services` or `ingresses` maps in a
new revision and use ordinary `plan create --expected-generation`, `plan commit`,
`habyctl deployment generation execute`, `submit` and `wait`. Review the Plan's `workloadCompanions` entries in
JSON or text. Each changed member has a logical key, physical name and action.
An observed existing member also has its frozen object identity. A new absent
member defaults to Create. To acquire an existing unmanaged member, explicitly
select `workloads.mode: adopt-or-create` in the acquisitions input and use the
existing adoption manager handoff consent (`adoption_manager_handoff: true` on the
authenticated SubmitGeneration operator API). Foreign ownership or changed
physical evidence refuses. Successful Adopt transfers full lifecycle responsibility
under [ADR-080](../adr/0080-installed-application-lifecycle.md); observation alone and Resource
Import UseAndRetain or Reference do not transfer it.

An exact removed Service or Ingress appears as Retire, meaning physical deletion
under the authorized Plan and current identity/ownership/dependency checks.
Retirement of a created or adopted member uses the same UID/resourceVersion
preconditions and durable absence proof. Unchanged dependencies are retained;
Ingress routing relies on exact confirmed Service evidence. Haby preserves the
Deployment template, assigned Service network identity and any identical, authorized
configuration publication across network-only revisions. Lost replies recover
through observation of the original action instead of repeated mutation.

## Exact selection, identities and results

Explicit supplied selections are scoped by Environment and Provider alias. Choose
placementRef, otherwise Component assignment, Application assignment, Environment
default. Each selects one exact immutable revision, never partial merge or latest.
Foreign/missing revisions and Provider/configuration/implementation mismatches
refuse. Placement is namespace authority; an optional explicit expected namespace
constraint may reject incompatibility but never supplies a fallback namespace.

The common exact Provider set keys each declared Resource or Component/Workload
input separately and retains alias, Environment, Provider instance/configuration,
implementation and opaque typed versioned naming/Placement data. It cannot query
live aliases. Pure Workload output is detached immutable data, not a persisted
executable DeploymentPlan. Durable multi-Provider storage/Commit/runner integration
is the next seam; existing pilot admission remains closed.

Deployment and Ingress names are DNS subdomains <=253. Service names are DNS labels
starting with a letter, <=63; legacy headless adds -headless. Runtime ServiceAccount adds
-runtime (DNS subdomain <=253) only when configuration retrieval is requested.
Collisions use exact Provider instance, namespace, API group, kind and name; different
kinds may intentionally share a name. No external object existence is inferred.

Image path components use [a-z0-9]+ separated by single dot, underscore or hyphen;
slashes separate components. Tags use [A-Za-z0-9_][A-Za-z0-9_.-]{0,127}.
Complete references require an unambiguous registry token (localhost, a dotted host/IP, or a host with an explicit valid port), then /path:tag or /path@sha256:
followed by exactly 64 lowercase hex digits. Repository path is at most 255 characters, excluding registry, tag and digest. No tag-plus-digest alternative. Ambiguous forms such as team/orders:v1 and registry=registry refuse instead of silently selecting Docker Hub.
A static tag is a fixed string, not immutable bytes; a digest identifies content.
The actual selected ApplicationVersion is passed explicitly: an accepted version
such as 1.0+build can still be invalid as an image tag and must refuse.

For image.name orders, Placement registry registry.customer.local, prefix product
and actual ApplicationVersion 1.4.2, the result is
registry.customer.local/product/orders:1.4.2. containerName orders-service remains
orders-service regardless of that image or Placement. Complete references bypass
registry/prefix entirely. All reference checks use the normalized Application and
Component, after the real registered-schema parsing and snapshot round trip.

## Implemented API and dependency direction

`Haby.Kubernetes.Contracts` references Application (and transitively Domain and
Manifest). No common project references this adapter; Host explicitly registers
`KubernetesContract.Definition`. No Kubernetes client package is installed.
The two schemas in `schemas/` are embedded in the adapter. Import validates the
registered closed Workload schema. `KubernetesContract.Decode` interprets the
normalized extension value and checks semantic image/probe/mount/resource rules;
`DecodePlacement` validates portable Placement bytes. Both use generated JSON
metadata and explicit typed mapping, without reflection discovery or fallback.

`ExactProviderResolutionSet` requires one entry for every declared Resource and
Workload. Its `ExactAdapterInput` carries versioned immutable opaque non-secret
configuration data; the common layer never casts it to a Kubernetes payload.
`PlacementInputs` copies explicit revision/assignment collections. No persistence,
latest resolution, live aliases or endpoint lookups occur. `KubernetesWorkloadPlanner.Resolve`
requires the actual selected `ApplicationVersion` separately and returns immutable
`EffectiveWorkload` values, exact Provider/Placement inputs and proposed names.
Typed declarations are available for every field in the matrix. Reference checks
that require Component documents occur here; schema acceptance alone is not an
executable capability or permission to contact a cluster.

The pure API preserves absent extension fields in the normalized declaration.
Effective operational settings are separate values. Document order is retained
for declaration equality under ADR-015 but introduces no merge precedence; every
selected document is independently mandatory. Placement default arrays are not
an override surface: only the enumerated operational overrides are accepted.

## Catalog boundary

Current normalized model and snapshot format are **3**. Version 2 is refused, not
converted. Startup refuses catalogs containing older manifest model/format rows
before applying further migrations. Exact reads and nested configuration snapshot
reads also refuse unsupported versions. A current-format Workload containing the
obsolete `profile` member refuses even if version fields were edited. There is
no alias, silent field loss, automatic reset, backfill or external-resource cleanup.
Explicitly initialize a fresh development catalog under ADR-033; plan separately
how already-created databases, roles and external resources are retained.

The core snapshot uses generated JsonObject type metadata with explicit typed
mapping. Resource export accessProfile and Configuration Profiles are unchanged.
Historical diagnostic dictionaries remain their original content, including old
idKind text; the current parser emits workload-placement for placementRef.

## Historical completion boundary of #177

Portable import, schema/typed interpretation, normalization and snapshot retention,
explicit-context pure selection/default/override/image/name resolution are implemented.
The production durable planner still refuses all Workloads and unsupported multiple
Resource Provider aliases before desired-state acceptance. It does not consume the
new pure result. No AppliedGeneration, Resource provenance, credential, naming or
configuration-delivery guard is relaxed.

[Issue #181](../development/181-placement-revisions.md) adds immutable Placement
revision validation/import/exact read. Named/scoped selections and conditional
updates remain separate, followed by durable exact Provider sets and stage
checkpoints with explicit freshness. Those slices must deliberately
integrate this result into Plan storage/Commit/runner. Kubernetes access/preflight,
conditional objects, runtime identity/publication/TokenReview,
submission/readiness, retirement and corrective generations remain unimplemented.
Separate >=150-client/two-document qualification remains pending after P4 under
[ADR-055 section 17](../adr/0055-p3-implementation-closure-and-coordination.md#17-load-proof-and-test-cadence);
it does not gate P3 completion or current runtime-delivery acceptance.
Managed container/object renames and namespace/Provider relocation remain future
runtime refusals; the pure layer has no owned-object inventory and grants no adoption.

Object-name constraints follow the [Kubernetes name categories](https://kubernetes.io/docs/concepts/overview/working-with-objects/names/); Service validation does not depend on the optional relaxed-name feature gate.

## Review corrections and schema parity

Both portable schemas and typed decoding reject ambiguous registry tokens,
adjacent hyphens in named ports, prohibited selector-key prefixes, invalid
Exact/Prefix Ingress path sequences and repository paths longer than 255.
Positive controls retain localhost, explicit-port single-label registries,
`.config` selector keys, ordinary dotted keys and 255-character tagged/digest
paths. HTTP probes retain their separate path rule; Ingress-specific segment and
encoded-slash restrictions do not apply to them. Unknown fields still refuse.

These lexical restrictions follow upstream [registry recognition](https://github.com/distribution/reference/blob/main/normalize.go),
[repository-path bounds](https://github.com/distribution/reference/blob/main/reference.go),
[port/selector-key validation](https://github.com/kubernetes/apimachinery/blob/master/pkg/util/validation/validation.go)
and [Ingress path validation](https://github.com/kubernetes/kubernetes/blob/master/pkg/apis/networking/validation/validation.go).
They are pure contract checks, not real API or registry-access evidence.


## Accepted extension: Placement port and probe defaults (#248)

Accepted 2026-11-17. The original Workload-owned interface above remains the
historical first-slice scope. KubernetesPlacement may now declare optional `ports`
and `probes` using the same closed Workload grammar, bounds and defaults.
Resolve the two groups independently after exact scoped Placement selection:
absent Workload property inherits the selected Placement group; present property
replaces the whole group, including explicit `{}` to disable it. Explicit null
is invalid. Both absent means an empty effective group. There is no key, slot or
deep merge, automatic listener configuration or inferred health probe.

Preserve authored absence versus empty through normalization, equality/hash,
portable canonical export and stored snapshots. Import checks intrinsic shape,
name/range/action rules. Check probe and route references against effective ports
in pure planning: every reference must name an existing TCP port. Portable
Placement probes may refer to ports supplied by a Workload, and Workload probes
may refer to inherited ports. No external effect may precede that validation.

Plan pins the exact selected revision and effective groups; Commit, restart,
materialization, intent, receipt and readiness use those frozen inputs. Assignment
edits alone change no accepted generation. Future explicit Plans select new
defaults. Durable UPDATE and companion-object execution remain unsupported.
See the [operator guide](../development/248-placement-ports-probes-defaults.md).
