# Immutable unresolved configuration documents

Issue #146 implements [ADR-041](../adr/0041-configuration-document-materialization-and-preview.md).
An operator can materialize one document, inspect its metadata and read its stored
redacted preview. This does not deliver application-ready configuration: the
connection-string value remains a typed confidential DeferredValue containing an
exact SecretRef. No secret material is read and no formatter is invoked.
The separate [authorized delivery path](148-authorized-configuration-delivery.md)
uses scoped credentials and transient resolution; operator get/preview keep the
same safe boundaries.

## Prepare the generation

Use the isolated [five-step operator rehearsal](120-five-step-operator-path.md)
and [Profile/Binding setup](144-postgresql-connection-rendering.md). Import the
exact Profile and assign it before calculating the Plan. The api Binding pins
timeout 200; worker inherits timeout 15. Both consume the same application-login
output and Password SecretRef. The Profile owns document `settings`, fileName
`appsettings.json`, ordinary Logging and the connection-string projection path.

Complete all five generation operations. Configuration commands never execute
provisioning, advance desired/applied state or regenerate a credential. A pending,
partially successful or uncertain current desired generation refuses selection;
there is no previous-applied fallback, including for static-only documents.

## Create, inspect and preview

Select the existing CLI context/registry. Replace `processor-service` with the
portable ApplicationId from the imported manifest, and `pilot` with the Environment
name. These commands require no catalog UUID. `configuration` is separate from
the local `config` command group.

```powershell
habyctl configuration materialize processor-service --environment pilot --component api --document settings --output json
habyctl configuration materialize processor-service --environment pilot --component worker --document settings --output json
habyctl configuration get processor-service --environment pilot --component api --document settings --output json
habyctl configuration preview processor-service --environment pilot --component api --document settings --output json
```

`--environment` overrides the configured context Environment; `--context` still
selects the registry. Without an explicit Environment, the selected context's
Environment is used. All three commands also support positive `--generation`.

The server resolves names and the generation once in a repeatable-read view,
checks the exact frozen Component/document layout, and thereafter uses only
DeploymentId + Generation + ComponentId + DocumentId. Every success reports that
resolved target and ConfigurationDocumentRevisionId. Concurrent changes can cause
refusal, but never retarget the request. The reply does not promise that its
generation remains current when received.

The first acceptance returns `created`. Equivalent repeats return `existing` with
the original revision identity, complete protected inputs/tree and actor/time.
Single-document calls use separate requests and transactions. The explicit
Application batch below shares one request while preserving separate transactions. Concurrent
acceptance uses a per-document transaction lock, a declarative unique key and
comparison with the complete winning artifact. Inconsistent candidates refuse
with `integrityConflict`; nothing is overwritten.

`get` exposes safe source/Plan, serializer, fingerprints, target and original audit.
It excludes the semantic tree, secret selectors and deferred arguments. `preview`
reads the stored artifact and returns one CLI result envelope whose `data.preview`
is the object `{document, redactedPaths}`, not an escaped JSON String. For example:

```json
{"document":{"Logging":{"Level":"Information"},"PostgreSQL":{"DefaultConnection":{"ConnectionString":"***REDACTED***"}}},"redactedPaths":["/PostgreSQL/DefaultConnection/ConnectionString"]}
```

Each complete confidential node becomes one marker. Canonical paths are sorted
and deduplicated; a confidential root has path `""`. A literal ordinary marker
creates no redacted path. Ordinary static settings, including accidentally embedded
credentials, remain visible: this is typed confidentiality, not heuristic secret
detection. JSON errors and malformed/foreign replies are rejected before stdout.
Exit codes are 0 for success, 1 for a bounded refusal, 2 for usage/invalid reply
and 3 for transport failure. Text output identifies the resolved target and prints
readable redacted JSON for preview.

Absent stored documents return `notFound` and perform no write. Preview never
materializes implicitly. Current omitted-generation reads still require the
fully applied desired selection. Explicit-generation historical reads need only
the stored generic codec/serializer, not an active renderer, formatter, SecretStore
or external Provider connection.

## Ordinary Resource-output projections

A registered formatterless renderer can project ordinary JSON data from an exact,
confirmed Resource output. Planning freezes the producer and Provider revision,
renderer and implementation, and effective Component options. Document
materialization saves the confirmed producer attempt and output association as well
as the semantic result. Components can use one output with different frozen options.

Ordinary renderer results permit only JSON scalars, arrays and objects. Typed
secret references, projected secrets and deferred values are refused at any depth.
JSON member names and strings remain literal data. A document can combine ordinary
output with distinct confidential projections that declare their formatter.
Existing projection limits, conflict checks, confidential preview and revocation
rules apply to the combined document.

Static and runtime delivery use the saved artifact under their existing exact document
authorization. An ordinary projection needs no formatter, resolution binding or
secret material. Delivery does not run the renderer or make a Provider probe.

The frozen pin uses two null formatter fields for an ordinary projection.
Confidential pins retain their existing fields and representation. Materializing
or delivering artifacts with ordinary output requires a Host that recognizes
that form. Existing confidential artifacts stay readable; no schema migration or
catalog reset is needed.

## Explicit Application materialization

Issue #156 implements ADR-044's convenience slice:

```powershell
habyctl configuration materialize processor-service --all --environment pilot --output json
# Exact retry after inspecting the returned target:
habyctl configuration materialize processor-service --all --environment pilot --generation 1 --output json
```

`--all` is mutually exclusive with `--component` and `--document`; get/preview and
single-document materialize retain their existing syntax. Context, Environment
override and selected registry credentials work as above. There is exactly one
generated `MaterializeApplicationConfiguration` operator-admin RPC per invocation.
No CLI selector call, document loop or automatic retry is made.

The server selects DeploymentId/generation once in a repeatable-read view and
checks the existing complete/applied gate, including for an explicit generation
and for an empty inventory. It enumerates every declared document from that saved
effective layout, including static-only documents, ordered ordinally by ComponentId
then DocumentId. Components without documents contribute nothing. Current Profile
assignments, aliases and defaults cannot change this inventory. Missing, corrupt
or ineligible selections refuse before processing and never fall back.

Application orchestration uses `IConfigurationApplicationInventory` and the existing
`IConfigurationDocumentStore`. It copies the selected inventory, preflights bounded
existing metadata, then calls the same exact-target materializer sequentially.
Each document retains its own eligibility/evidence checks, immutable key, original
audit and transaction. Concurrent batch/batch or batch/single calls converge through
the existing per-document acceptance rules. There is no batch lock, transaction,
receipt, rollback or background continuation.

A normally completed `succeeded` result contains `data.target`, `selectedCount` and
the complete ordered `items` array. Each item has its exact target, `created` or
`existing`, and the successful revision's safe metadata. An eligible zero-document
inventory returns `succeeded` with count zero and no writes. The first refused item
returns its bounded status, retains earlier successful artifacts and stops work;
all remaining entries have `notAttempted` and no artifact. Top-level `failed` means
the batch did not complete, including when the first item failed. Selection or
preflight refusals have no item report. Exit 0 is complete success; 1 is refusal or
partial failure; invalid replies/usage use 2 and transport failure uses 3.

Cancellation is propagated through reads/rendering/acceptance. No subsequent item
starts after cancellation, while the existing confirmed-commit boundary remains
intact. Cancellation, deadline, process termination or response loss can leave an
accepted prefix without a report. A missing reply never proves rollback. Inspect
the catalog through exact document commands and explicitly repeat **the same
generation**. The retry returns existing identities/original audit before attempting
remaining documents in the same order. A fresh call without `--generation` may
select a different current generation and is not an exact retry. There is no durable
batch history to recover a lost report.

The unary metadata-only contract permits at most **512 items**. Before any write,
reserve **16 KiB + 12 KiB per item**, at most **6,307,840 bytes**, under the unchanged
8 MiB configuration transport/output ceiling. All saved filenames and existing
artifact metadata are bounded first: filename 255 and actor 256 UTF-16 code units,
existing typed identity bounds, fixed fingerprints/serializer/format and UTC audit.
The JSON item's string fields occupy fewer than 1,600 UTF-16 units; even six-byte
escaping plus 1,024 bytes for member names, punctuation and numbers fits 12 KiB.
The protobuf item has fewer than 1,800 string units; three-byte UTF-8 plus 1,024
bytes for framing/numbers also fits 12 KiB. Fixed selector/target/envelope/newline
space fits 16 KiB. The maximum-metadata CLI test independently encodes 512 items
with worst-case escaping, maximum IDs/revision number and verifies the complete
UTF-8 envelope against the reservation. Over-limit inventories refuse before
writes; results are never truncated or paginated. Import/global budgets stay fixed.

Before stdout, the CLI validates the selector, exact generation, complete count,
unique ordinal pairs/revisions, target ownership, status sequence, metadata shape
and complete encoded output budget. Malformed replies produce no partial JSON or
text. The response contains no trees, previews, secret references/arguments/material
or resolved connection strings.

No schema migration, artifact format change or catalog reset is needed. The current
production pilot remains generation 1. Generation updates under ADR-045, access
issuance, secret resolution, post-execute hooks and Workloads remain separate work.

## Repeat, restart and restore proof

Save the successful `data.target` and `data.artifact`, especially revisionId,
fingerprint, frozenInputFingerprint, sourceRevision, planId, actor and createdAtUtc.
Record the object-valued preview. Retry and inspect with the returned generation:

```powershell
habyctl configuration materialize processor-service --environment pilot --component api --document settings --generation 1 --output json
habyctl configuration get processor-service --environment pilot --component api --document settings --generation 1 --output json
habyctl configuration preview processor-service --environment pilot --component api --document settings --generation 1 --output json
```

Verify `existing` and unchanged original identity/audit. Restart the current-build
Host against the same catalog, then repeat all three commands and compare results.
Use the protected catalog backup/restore procedure from the
[restore rehearsal](active-pilot-restore-rehearsal.md), restoring only into a
separate empty disposable database. Start a fresh current-build Host against the
restored catalog and compare the same exact revision, fingerprints, preview and
audit. Never publish the archive or protected internal payloads.

A canceled/lost materialize response does not prove rollback. Inspect or explicitly
repeat the exact returned generation; there is no automatic CLI retry. If the
generation was not received, investigate before retrying. A new omitted-generation
request may select a different target and is not an original request receipt.

## Storage and limits

The additive `MaterializeConfigurationDocuments` migration extends the current
ADR-040 catalog, including catalogs with existing Plans/generations. It adds a
generic table with an exact-generation foreign key and unique document key. It
does not backfill, reset or reinterpret any prior artifact. Earlier alpha reset
boundaries remain in force. The document API does not add generation-2 admission.

The closed versioned internal codec uses explicit tagged nodes for every JSON kind,
SecretReference and DeferredValue. Ordinary magic-looking objects remain ordinary,
even inside deferred arguments. Exact arbitrary-precision numbers, ordinal keys
and the `haby.configuration-json/v1` escaping policy are preserved. A deterministic
versioned SHA-256 fingerprint covers the complete payload, including frozen source
inputs, output/confirmed-attempt associations, semantic tree, original audit and
identities. This is consistency metadata, not tamper resistance against privileged
catalog editing. No material-derived hash is computed.

Before saving, the complete tree is limited to 64 semantic container levels, the
complete internal payload to 4 MiB UTF-8 and the complete redacted preview envelope
to 4 MiB UTF-8. Internal node wrappers have a separate 512-level codec budget.
Bounded traversal, source-length checks and capped output streams limit work before
acceptance. The configuration response channel allows 8 MiB for protobuf and the
outer CLI envelope; ordinary request/import limits and other CLI commands retain
their existing limits. Oversize/refused/corrupt requests publish no partial artifact
or stdout document. Unsupported codecs or corruption fail visibly and never repair
from current defaults.

## Evidence and remaining scope

`ConfigurationDocumentCodecTests` measures exact/one-over encoded budgets, Unicode,
escaping, 64/65 levels, exact numbers, all node kinds, magic objects and invalid
internal formats. `ConfigurationDocumentLoopbackTests` runs managed and published
Native AOT clients, exact 4 MiB preview transport and 8 MiB CLI envelope (including
the platform newline), one-byte-over refusal, object-valued JSON, overrides,
refusal exits and malformed/foreign replies before output.

The disposable PostgreSQL suite exercises actual generated client/Host five-step
execution, api/worker, an eight-candidate synchronized race, immutable repeat,
one-time selector under a synchronized competing desired change, evidence/gate
failures, precommit cancellation/confirmed commit, renderer-free restart and real
`pg_dump`/`pg_restore`. A second synthetic queue renderer crosses the same common
composition/persistence seam, reuses one fragment for two projections, never calls
its trap formatter and detects inconsistent concurrent candidates. The selector
test relaxes only its disposable fixture's generation-1 check to simulate a future
desired value; production generation admission is unchanged.

Authorized confidential retrieval, transient material resolution/formatting,
delivery endpoints, direct Profile secret projections, Liquid/parameters, YAML/text,
automatic rollout/retry and document cleanup/history commands
remain separate work. CI and measured full-suite results must be reported for the
actual final commit; these test descriptions alone are not execution evidence.
