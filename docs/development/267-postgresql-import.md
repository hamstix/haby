# PostgreSQL existing pair import

> **Historical planning examples.** The current Host and CLI use direct Plans
> under [ADR-071](../adr/0071-direct-plans-and-workload-adoption.md). Use the
> [current planning and commit guide](alpha-operator-local.md#durable-planning-single-database-pilot)
> and the [acquisition guide](staged-resource-acquisition.md#public-operator-sequence)
> for current commands and request shapes.

This bounded implementation of [#267](https://github.com/hamstix/haby/issues/267)
implements [ADR-062](../adr/0062-existing-resource-import-and-attachment.md)
through internal services and the authenticated API-only operator surface. It
accepts one existing database/application login pair and supplies the ordinary
database and connection outputs. Issue #267 was accepted on 2026-11-23 at main
`1f87cdfd877f3834321a33a2fed0569322ee735f`. Qualification remains bound to the
reviewed source and published artifacts; no new post-merge runtime is claimed.
This bounded completion does not declare P3 complete.
Reference, Provider status and stronger lifecycle authority remain separate issues.

## Protected intake and planning

Trusted compositions registering `AddPostgreSqlExistingPairImport` can use
`PrepareResourceImport` with the closed `haby.postgresql.import-names/v1` input.
The adapter observes exact database/login/schema OIDs through bounded read-only
administrator sessions and returns nonsecret intent pinned to the selected exact
Provider revision. Pure admission and Execute check that pin; Execute still
authenticates the supplied application password and rechecks external identities.
Preparation neither stages a password nor confirms an association. The trusted
internal payload is not proof of server origin for the public create API;
the public wrapper below prepares names server-side and freezes the binding.

Trusted compositions can opt into `AddPostgreSqlOperatorImportRequests` for the
generic request foundation. `OperatorImportRequests.CreateAsync` accepts an
adapter-validated nonsecret binding and separate password material. It commits
an immutable Pending binding before private staging, then creates a new ChangeSet
and its request link in one catalog transaction. This trusted foundation performs
no external preparation itself; the public wrapper below supplies server preparation.

The binding fixes the request UUID, Environment, accepted Application revision,
designated credential Resource and complete import intent. Conflicting bindings
are refused before staging. Every Create replay, including an already linked
request, verifies the same exact password bytes through private intake. An outage
during that comparison cannot acknowledge a verified replay. Concurrent creation
and recovery after a lost commit response return the original linked ChangeSet.

`GetAsync` reads only safe request metadata: binding identities, original actor
and time, and optional ChangeSet/completing actor/time. It accepts no password and
returns no material, digest or private stage reference. Pending means no linked
ChangeSet; it does not assert staging succeeded. Before the initial binding is
durable, NotFound remains possible. The original actor is immutable; successful
linkage records the completing actor once. Later reads/replays change neither.
Trusted callers remain responsible for authentication, authorization, deriving
actors from authenticated identity and validating the adapter's closed input.

The credential-owner reservation remains in effect from successful ordinary
staging, even before Commit. Closing a Plan does not free that owner. An ordinary
new UUID for the same owner conflicts, and changed bytes under the old UUID conflict.
Explicit correction uses the separate candidate path described below. The additive
catalog migrations retain existing stages, import intents and receipt history.

The trusted internal caller stages the password with
`IProtectedApplicationCredentialIntake.StageAsync`, an immutable request ID and
the exact Environment/Application/Resource owner. The returned opaque stage and
SecretVersion reference enter `ResourceImportIntent`; the material does not.
Use `PostgreSqlImportContracts.Encode` for the closed existing-pair input: exact
Resource IDs, database/login/schema names and their observed OIDs, including the
public schema OID. Plan and Check perform no external verification.

The same owner/request/material retry returns the same reference. Changed input
conflicts without exporting a password digest or comparison API. Material is
strict UTF-8, NUL-free, bounded to 65,536 bytes and never normalized. Pending
material persists privately for restart; it cannot resolve as an application
Secret or publish usable outputs. Lost responses never cause stage deletion.
There is no standalone public credential-intake endpoint or automatic cleanup;
the authenticated import-create wrapper below composes this private intake.

The current storage backend is PostgreSQL plaintext under ADR-006, including the
private stage. Protected intake describes the trusted access boundary; it does
not claim encryption at rest. Deployment protection and a future encrypted backend
remain independent requirements. Do not put passwords in manifests, typed import
payloads, Plans, logs, receipts or diagnostics.

## Explicit unconfirmed correction

A new request may name `OperatorImportCorrectionTarget`: the previous request,
an explicit expected absence of Commit or exact Deployment/generation, and a
closed reason (`CredentialRejected`, `InputCorrection` or `ExplicitRetry`). The
Environment, Application and designated credential Resource remain the same.
The revision also remains the same except for explicit pre-Commit `InputCorrection`
with expected absence: it may select another already-imported immutable revision
of that same Application. Other reasons and post-Commit correction do not gain
cross-revision support. It stages a new immutable private credential candidate with a new SecretVersion;
staging and planning transfer no ownership and expose no usable application Secret.
Retries must retain the same request, binding and exact credential bytes.

Commit serializes admission, execution markers and confirmation through the same
Environment/Application import gate. It refuses confirmed receipts, usable outputs,
Applied association, active or uncertain attempts across either coupled Resource,
and stale ownership or desired state. An expected absence never silently becomes a
post-Commit correction. Before Commit it accepts one initial generation; after a
failed unconfirmed generation it appends the next generation. Ownership and current
Resource-management heads move by compare-and-swap in the same transaction as the
new Commit and immutable actor/time/reason supersession audit. A fault rolls back
the entire change; a lost response is recovered through the original ChangeSet ID.

Previous request, stage, ChangeSet, generation and management history remain intact.
Safe request metadata reports `Superseded` and the successor request. Historical
generation progress reports its successor generation and cannot claim that the
selected superseded generation became Applied. Old Commit replay remains truthful;
old execution, late verifier publication and old credential resolution are fenced.
No external password, ownership, grant or data mutation is authorized. Confirmed
imports cannot be corrected through this path.

The migration seeds current owner/head pointers from existing immutable rows and
does not rewrite history. Downgrade refuses any correction request or supersession
before changing the schema. The authenticated public surface composes these guards;
it cannot accept a caller-supplied trusted binding or override them.

## Operator create and recovery

Use the existing [operator-admin credential](150-operator-access-tokens.md) and
selected CLI context. `CreateResourceImportChangeSet` accepts a nonempty request
UUID, exact Environment record/revision, closed names input and separate credential
bytes. `GetResourceImportRequest` returns safe request metadata only. Neither accepts
an actor or grants authority from UUID knowledge. Ordinary `CreateSecret` purposes
are unchanged; this path does not create an administrative application-password API.
The initial import revision has the complete pair and no declared Workloads;
preparation refuses an unsupported mixed shape before Provider access or staging.

The CLI names document contains no password, OIDs or Provider endpoint:

```json
{
  "format": "haby.postgresql.import-names/v1",
  "input": {
    "databaseName": "existing_database",
    "loginName": "existing_login",
    "schema": "public"
  }
}
```

```text
habyctl changeset import create <application-record-id> <revision> --environment <name> --input names.json
habyctl changeset import get <request-id>
habyctl plan create <change-set-id>
habyctl plan check <plan-id>
habyctl changeset commit <change-set-id> --plan <plan-id>
habyctl deployment generation execute <deployment-id> <generation>
```

Create prompts for a hidden password. `--password-stdin` instead reads exact bytes
to EOF: 1..65,536 bytes, strict UTF-8 and no NUL. No trimming, BOM or newline removal
occurs. Redirected input requires that explicit flag. Password arguments, password
fields in the names document and password files are not supported. Choose an
Environment through the selected context or `--environment`; the mutually exclusive
`--environment-record-id` uses an exact record without a name lookup.

The optional `--request-id` generates one UUID per invocation when absent. JSON
results contain `data.requestId`. Keep that exact ID and original input/password
for replay after an uncertain result; the returned safe ticket gives the exact
lookup command and replay identity. A NotFound read does not prove an in-flight
Create rolled back. A new invocation with no supplied ID is a new request.

New requests prepare names on the server before freezing the immutable binding.
Bound retries compare the original names and correction target against that stored
binding without contacting or retargeting the Provider. Changed names, revision,
Environment, correction target or password cannot silently acknowledge a replay.
Client-prepared OID/pin payloads are unsupported. Safe get exports no input payload,
password hash, private stage or SecretVersion reference.

Explicit correction adds `--corrects-request <old-request-id>` and
`--correction-reason credential-rejected|input-correction|explicit-retry`, plus
exactly one target: `--expected-uncommitted`, or
`--expected-deployment <deployment-id> --expected-generation <generation>`.
Use a new request ID and the corrected password. Plan/Check/Commit/Execute remain
separate commands. No target is silently replaced with current state, and closing
a Plan alone does not release ownership. Confirmed imports refuse correction.

### Correcting a staged request to a new Application revision

If v1 was staged but its declaration failed Plan (for example, an unresolved
configuration slot), import the corrected v2 declaration normally. Keep the old
request ID and use a fresh request ID for the explicit correction:

```text
habyctl manifest import application-v2.json
habyctl changeset import create <same-application-record-id> <v2-revision> --environment <same-environment> --input names.json --request-id <new-request-id> --corrects-request <old-request-id> --correction-reason input-correction --expected-uncommitted
habyctl plan create <new-change-set-id>
habyctl plan check <new-plan-id>
habyctl changeset commit <new-change-set-id> --plan <new-plan-id>
habyctl deployment generation execute <deployment-id> <generation>
habyctl changeset import get <old-request-id>
```

The generated RPC sequence is `Import`, then `CreateResourceImportChangeSet` with
`reference=v2`, a fresh `request_id`, `correction.previous_request_id=old`,
`reason=InputCorrection` and `expected_absence=true`, plus the separate protected
credential bytes. `GetResourceImportRequest` preserves the old v1 reference and
reports its successor only after the new Commit. Replaying the old UUID with v2
is a conflict; retry each UUID with its own exact revision and input.

The new revision and complete import shape still undergo normal validation; a
failed successor Plan transfers nothing. Closing an ordinary abandoned ChangeSet's
Plan is separate from protected import ownership: closing a staged import Plan,
using an unrelated UUID, or importing v2 alone never releases its reservation.
No manual old-Plan closure is required, and a failed Plan may not exist at all.
A predecessor Commit that wins before the successor remains authoritative, so the
expected-uncommitted successor must be reviewed as stale rather than retargeted.

## Read-only verification and acceptance

Execution uses the exact saved ProviderInstance/revision and the staged credential.
Bounded nonpooled read-only sessions query qualified PostgreSQL catalogs and
authenticate the supplied login against the exact database. The verifier checks
database/login/schema/public-schema identity, actual owners, safe login attributes,
effective CONNECT and CREATE on the database, and USAGE and CREATE on the declared
schema. The selected login must own the database. A public schema owned by postgres
or another observed role can qualify through effective permissions, including
existing PUBLIC grants. Existing object ownership is not scanned as a new contract;
unsupported declared requirements refuse rather than imply arbitrary migration
authority.

Verification issues no DDL, GRANT, ownership changes, password rotation or repair.
It observes again after authentication and refuses relevant drift. It cannot make
PostgreSQL observations and catalog acceptance a distributed atomic transaction.
OIDs identify the accepted observations within the logical ProviderInstance; they
are not eternal identities or proof of a physical cluster behind an endpoint.

One common catalog transaction confirms the entire pair, generic reservations,
Resource-owned ApplicationLogin SecretVersion with Imported provenance, both
ordinary outputs, actual dispatched attempts and one immutable receipt. No partial
pair becomes usable. Exact replay reads the original receipt. Reservations cover
both names and OIDs within a catalog/ProviderInstance, including aliases of that
instance; independent catalogs or duplicate logical instances are not a global
registry.

Imported credentials use the normal renderers and authorized configuration delivery.
The import output names come from the accepted typed identities. Fresh Provision
keeps deterministic naming, generated credential shape and its stricter ACL/owner
publication rules. No successful CREATE or generated credential is fabricated.

## Reuse and drift

Later generations consuming imported Resources require the exact original import
adapter's `IDurableResourceReuseVerifier`. Missing capability returns InputUnavailable.
Provider I/O runs outside catalog locks/transactions. A short catalog transaction
then rechecks the captured generation, authority, receipt, credential references,
Provider revision, operation/attempt state and cancellation before progress.
Changed captured inputs discard that verification.

The verification scope belongs to one invocation/attempt, including a generation
with zero new external nodes. Resume or a new attempt verifies again. Identity,
owner, required privilege or credential drift returns Conflict; connectivity has a
distinct retryable outcome, and cancellation remains cancellation. Irrelevant ACL
changes that preserve the contract do not conflict merely because raw ACL text
differs. Historical receipts remain unchanged. Completed-generation observation and
ordinary delivery do not acquire a continuous Provider health probe.

The same explicit internal-stage acquisition applies to standard later workload
deployment and bounded image updates. Configuration preparation and action intent
acceptance verify outside their catalog transactions; action execution rechecks
the exact intent/attempt before dispatch and confirmation. Readiness publication
and both internal completion paths acquire/recheck before progress, including a
fresh check before the update Applied compare-and-swap. A saved ResourcesReady
checkpoint cannot replace this verification. All three Applied transition owners
retain their existing runtime, readiness, retirement and catalog authority checks.

Proof ownership is explicit, with exact catalog-scope, generation and
operation/attempt inputs. There is no global registry, AsyncLocal activation or
ambient authority. Each public consequential journal, output or credential
completion entry acquires its own fresh verification before catalog locks.
Internal owners forward their lexical local proof through private transition
and completion calls. An ordinary child task cannot borrow a parent's live proof;
a valid independent call can succeed after its own new verification. Disposal
revokes a proof, and owning catalog checks remain mandatory. Public interfaces
and operation-key identity are unchanged.

UseAndRetain still forbids repair, rotation, deletion and authority transfer.
Only unchanged pair reuse or supported retain-on-removal is admitted. A new manifest
does not turn import authority into Provision authority.

## Transport and catalog compatibility

Fresh PostgreSQL Provider declarations accept only `transportMode: verify-full`
(the default) or explicit `transportMode: disable`. Saved configuration shape and
payload version 2 freeze that mode. The Provider kind, shape identifier and manifest
API version are unchanged. All Provider administrator/preflight/effect/recovery and
import application authentication connections use the same typed policy. Binding
options cannot override it. There is no Prefer/Allow fallback. VerifyFull uses stock
driver chain, name and validity checks with OS trust; production configuration has
no custom CA-file or certificate-validation bypass. Disable is explicit plaintext,
not a certificate-validation claim. An internal test-only CA-file seam exercises
stock validation against owned TLS fixtures.

Older PostgreSQL payloads are unavailable to operations requiring their decoding;
metadata/history and Host startup remain available. No blanket Provider-revision
startup guard is used. The protected-input/receipt migration refuses catalogs with
prior import intent or imported authority before schema mutation: those intermediate
alpha imports need an explicitly initialized fresh catalog under ADR-033. Supported
unrelated Providers migrate normally. No reset, backfill or external deletion occurs.

## Evidence boundaries

`PostgreSqlPairImportTests` use owned disposable PostgreSQL databases/logins and
exercise read-only import, restart/lost responses, ordinary delivery, actual data
access, transport validation, conflicts, unchanged reuse, drift, captured-input
races and cancellation. Catalog tests separately cover private staging, atomic
publication, malformed evidence, receipt tampering and unrelated Provider startup.
The common connectivity retry test deliberately stubs the transport outcome; it is
not evidence of a real network outage. Fast executor tests prove reuse refusal
precedes a dependent handler, attempt and external effect. Focused runs are not a
substitute for exact-revision CI, installed-final evidence or operational rehearsal.

The generated-client Workload cases start from an Applied Resource-only import
of a real PostgreSQL pair. An ordinary Plan adds the first configured Workload
with the same imported Resource bindings. After Host restart, Execute prepares
ResourcesReady for that exact committed generation, then Submit and Wait drive
the Workload. The checks cover a later image update on the same Deployment UID,
refusal of a replacement import group, drift before dispatch and at both Applied
boundaries, cancellation and restart without duplicate effects. Kubernetes I/O
uses controlled adapter fixtures, so this evidence is limited to the public Host
and PostgreSQL path.

The public operator rehearsal covers pre-Commit and failed-execution correction,
production Host authentication, a lost response after durable Create, restart and
same-request replay, explicit Plan/Check/Commit/Execute, rejected confirmed correction,
authorized runtime delivery and a real query using the delivered connection. It
asserts unchanged external identities, owners, ACLs, data and password, and absence
of mutation statements or credential leakage from verification.

Hosted Linux PostgreSQL gates require the published Native AOT CLI and explicitly
set `HABY_IMPORT_REHEARSAL_ISOLATED_PROFILE=1`. Only that disposable qualification
profile temporarily trusts fresh public test CAs; both Host and PostgreSQL clients
retain stock chain/name verification, and cleanup removes only those test roots.
The Native AOT requirement fails closed without the isolated profile. Development
runs use explicit test CA chain/name validation and the existing adapter test trust
seam, without editing the user's trust store; they provide generated-client API
evidence and no published CLI credit. An isolated Linux probe can instead supply
`HABY_IMPORT_REHEARSAL_CLI_PATH` for an explicitly managed published CLI; that does
not qualify Native AOT. Focused local and managed evidence never replaces required
hosted gates or installed-final qualification.

## Refresh an Applied connection

After selecting a newer configuration revision of the same Provider instance with an
alias compare-and-swap, run `habyctl reconfigure <application>`. For a changed endpoint,
explicitly confirm logical identity against the previous Provider revision when applying
it. The refresh compares the endpoint with the exact Applied revision and verifies the
existing physical database, login, ownership and access through read-only observation.
A management-only revision leaves the delivered connection unchanged. An endpoint change
updates affected documents and Workloads through the ordinary generation path.

When PostgreSQL administrators have already changed the password of an Applied protected
imported login, select that exact generation and the Resource local ID:

```powershell
habyctl reconfigure orders --replace-imported-login app-login --expected-applied-generation 12
```

Enter the existing new password at the hidden prompt. For automation, add `--stdin` and
supply its exact bytes over a protected stream. A newline on that stream is part of the
credential. The Host verifies the candidate against the same physical pair and promotes
its exact reference only when the ordinary Plan commits. An uncommitted candidate expires
with its Plan. A stale Plan requires a fresh explicit request. Historical receipts,
credential references and documents retain their original contents.

The stock refresh route supports already confirmed retained PostgreSQL Import. A stock
provisioned login has a different physical receipt contract and refuses revision refresh.
A private imported login retains Resource-owned delivery scope. An adapter that already
opts into Application exports can refresh shared delivery only under the exact new
ApplicationDelivery authorization. Explicitly reconfigure the consumer after the owner has
Applied. Existing consumer documents retain their exact prior authorization until revoked
or retired. Haby does not rotate passwords, acquire Resources again, or move data.
