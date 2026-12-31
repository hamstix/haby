# Local alpha operator workflow

Current authentication prerequisite: follow [operator tokens](150-operator-access-tokens.md)
for local first issuance/recovery and selected-registry credential setup before
running any administrative commands below. Anonymous operator/reflection calls
are denied after upgrade, including on loopback. The examples below omit
credentials; add the instance's `tokenFile` or use the safe config setup command.

For installation-scoped Configuration Profile validation/import and exact safe
revision metadata, use the [Profile administration runbook](134-profile-operator-path.md).
This path performs no assignment, rendering or secret delivery.

The production Host now also admits the complete five-step database/login pair.
Use the [executable five-step rehearsal](120-five-step-operator-path.md) for
bootstrap, shared-login import, graph review, explicit execution and restart.
The standalone database examples below remain supported.

The operation-graph revision requires a **fresh catalog** under ADR-033. Startup
refuses pre-graph or unknown catalog schemas and never resets data. Stop the old
Host, retain a backup for inspection with its original build, and explicitly
initialize a separately named empty catalog before running this build. Do not
reuse a pre-graph catalog or infer that this deletes/owns external databases or
roles. Decide separately how previous test resources are handled. Current-build
restart and backup/restore retain graph, inputs, attempts and recovery decisions.
See [the graph design](104-durable-operation-graph.md).

Before upgrading to [direct Plans](../adr/0071-direct-plans-and-workload-adoption.md),
stop the old Host and back up the catalog. The retirement migration refuses legacy
ChangeSet and ImportRequest history, Plan closure records and legacy protected
credential stages, including orphan stages, before dropping their tables or links.
If it refuses, keep the backup and use the original build to inspect it. Explicitly
initialize a separately named empty catalog for the new build. Migration can
preserve Plan and acceptance state in a direct-only catalog that uses the current
durable input and proof format. Catalogs created by unpublished intermediate
builds with the retired proof fields require a separate fresh catalog. Both the
upgrade and a fresh catalog initialization leave external resources untouched.

For the direct Workload adoption cutover, stop the old Host before running
migrations. A catalog with a Plan or accepted desired generation using the
retired Workload adoption proof is refused before changes. Keep the backup
and previous build for inspection and initialize a separately named fresh
catalog for that installation. A catalog with no such proof can migrate in
place. The catalog cutover leaves existing Kubernetes objects untouched.

Before enabling [release composition](#change-an-installed-release), stop
the previous Host, back up the catalog and apply the
`WithdrawInstalledWorkloads` migration. Use matching Host and CLI builds.
This build requires explicit evidence of the original Workload acquisition,
including direct Create. The migration cannot reconstruct missing evidence
from an earlier alpha catalog. Affected operations will fail closed. Keep
the previous build and backup for inspection. For an incompatible development
catalog, initialize a separate fresh catalog under
[ADR-033](../adr/0033-development-compatibility-and-catalog-resets.md).
A new catalog does not acquire or remove existing external objects.

The operator host and `habyctl` are an internal alpha interface for a single
Haby instance. The host listens only on IPv4 loopback with HTTP/2. TLS is
enabled by default and can be explicitly disabled for local debugging. Administrative
RPCs require an operator credential with the required authority, including on loopback.
This interface is intended for local use. Its protobuf contract may change before M4. It validates,
imports, reads immutable manifest revisions and previews one supported database
Resource against hypothetical request metadata. It also creates and reads durable
Plans, checks exact planning inputs and explicitly
commits desired state with Pending work. Explicit operation execution supports
standalone database creation or the accepted five-step database/login pair.
Manual assignment after uncertainty remains standalone database-create only.
Application material generation is an explicit internal graph action; secret
reveal and confidential configuration delivery remain unavailable.

The CLI accepts `--help` at the root and at every command level without an
endpoint. Command results go to standard output; syntax, local-file and
transport errors go to standard error. Its alpha exit codes are `0` for a
successful result, `1` for an expected registry rejection, `2` for invalid
syntax, local input or endpoint configuration, and `3` for transport failure
or cancellation. The current gRPC contract cannot classify an unset or
unknown outcome as a typed registry rejection; the CLI reports it as a safe
local error. The CLI can select a local registry through a named context.
The recursive `--output` / `-o` option accepts exactly `text` (the unchanged
default) or `json`, before or after nested command tokens. An unsupported value
is a usage error before configuration loading or RPC. Help and version remain
human-readable and do not load configuration or connect, even when JSON output
is requested.

### Alpha JSON result envelope

Every result from `manifest validate`, `manifest import`, `manifest revision get`,
`plan create|get|check|commit`,
`deployment generation get`,
`operation execute|get|inspect|accept|retry`, `config view` and `config current-context` emits one
complete JSON object and one newline to stdout with these ordered fields:

```json
{"formatVersion":1,"command":"manifest validate","outcome":"valid","data":{"applicationId":"example.service","applicationVersion":"v1","diagnosticsTruncated":false},"diagnostics":[]}
```

`formatVersion` is `1`; `command` is the canonical space-separated command;
`outcome` is its lower-camel-case typed result; `data` is the command-specific
object or `null`; and `diagnostics` is always an array. Optional data fields are
omitted when absent, except `currentContext`, which is `null` when unset.
Diagnostic objects contain only `code`, `path`, `message`,
`severity`, `relatedPaths` and optional `location` (`line`, `column`). Diagnostic
parameters are never emitted. Truncation is reported through
`data.diagnosticsTruncated` or, for a stored revision,
`data.revision.historicalWarningsTruncated`. A revision has a typed `reference`
with `applicationRecordId` and `revisionNumber`, plus revision metadata and
`historicalWarnings`. Conflict data includes `applicationId`,
`applicationVersion`, `existingRevision`, `changedPaths` and
`changedPathsTruncated`. The `wouldCreate` preview data sets `hypothetical: true`
and `canApply: false`; it is never a provisioning result. Every preview rejection
also carries those markers.

An expected rejection still emits the envelope to stdout and exits `1`:

```json
{"formatVersion":1,"command":"manifest revision get","outcome":"notFound","data":{"requestedReference":{"applicationRecordId":"missing","revisionNumber":1}},"diagnostics":[]}
```

The offline `config view -o json` result maps the validated configuration into
sorted arrays of named instances and contexts, without source YAML or comments:

```json
{"formatVersion":1,"command":"config view","outcome":"ok","data":{"formatVersion":1,"currentContext":"local-a","instances":[{"name":"local-a","endpoint":"https://localhost:7443"}],"contexts":[{"name":"local-a","instance":"local-a","environmentId":"development-a"}]},"diagnostics":[]}
```

Syntax, local configuration, transport, cancellation and unknown-server-outcome
failures keep stdout empty and use stderr with the existing exit codes `2` or
`3`. Text output and exit codes are unchanged. The JSON envelope is an alpha
operator format; it is not a stable M4 public API.

## Read-only local contexts

The first CLI configuration format is YAML with `formatVersion: 1`. Save this
secret-free example as `config.yaml`:

```yaml
formatVersion: 1
currentContext: local-a
instances:
  local-a:
    endpoint: https://localhost:7443
  local-b:
    endpoint: https://127.0.0.1:8443
contexts:
  local-a:
    instance: local-a
    environmentId: development-a
  local-b:
    instance: local-b
    environmentId: development-b
```

The `environmentId` is the logical EnvironmentId from ADR-016: a registry-local,
unique lowercase kebab-case key of at most 64 ASCII characters, such as `pilot`.
It is not the persisted UUIDv7 EnvironmentRecordId or a display name. The server
resolves it to an existing persisted Environment for `plan create`; it never
creates one or selects a default. Manifest RPCs do not receive this context field. The configuration supports redacted instance `token` or `tokenFile` credentials.
HTTPS endpoints may be remote; HTTP requires loopback or explicit instance
`allowInsecureHttp: true` for an isolated contour. No user information, path,
query or fragment is allowed. TLS validation remains enabled unless the explicit
local pilot exception below is selected.

The file path order is `--config`, then `HABYCTL_CONFIG`, then the per-user
default at `%APPDATA%\habyctl\config.yaml` on Windows or
`~/.config/habyctl/config.yaml` on Linux. A missing explicitly selected file
fails; a missing default file permits the legacy no-config behavior. The
context order is `--context`, then `currentContext`. A selected context uses its
named instance endpoint even if `HABY_OPERATOR_URL` is set. An unknown context
or instance fails without a fallback. Only with no selected context can
`HABY_OPERATOR_URL` provide the transitional endpoint. Invocation overrides do
not edit the file.

```powershell
dotnet run --project .\src\habyctl -- config view --config .\config.yaml
dotnet run --project .\src\habyctl -- config current-context --config .\config.yaml
dotnet run --project .\src\habyctl -- manifest revision get '<application-record-id>' 1 --config .\config.yaml --context local-b
```

The two `config` commands work offline. `config view` renders the validated
typed fields rather than the source YAML, so comments and formatting are not
reproduced. The reader accepts one UTF-8 mapping document of at most 64 KiB
and rejects unknown or duplicate fields, anchors, aliases, merge keys, custom
tags, malformed encoding and invalid references. This slice has no config
write commands. YamlDotNet 18.1.0 (MIT) provides the low-level YAML
representation model; Haby maps it explicitly into typed records, without
reflection-based object activation. The parser path was published and executed
as a Windows Native AOT spike before it was selected.

## Explicit Environment administration

With the loopback Host running and `config.yaml` from the example above,
create or rediscover an Environment through the registry API:

```powershell
dotnet run --project .\src\habyctl -- environment create pilot --config .\config.yaml --context local-a
dotnet run --project .\src\habyctl -- environment create pilot --config .\config.yaml --context local-a
dotnet run --project .\src\habyctl -- environment get pilot --config .\config.yaml --context local-a -o json
dotnet run --project .\src\habyctl -- environment list --page-size 1 --config .\config.yaml --context local-a -o json
```

The first create returns `created` with `name` and a separate `recordId`
(UUIDv7). The repeat returns `existing` with the same identity. Concurrent
creates, a retry after a lost response, and a retry after Host restart return
that same persisted identity. If `pilot` already exists, both creates return
`existing`. A get returns `found` with the same metadata, or `notFound` (exit
1) without creating anything. Invalid names return `invalidName` (exit 1):
use a leading lowercase letter followed by lowercase letters/digits and
single hyphen-separated segments, at most 64 ASCII characters. Names are
validated server-side without trimming or case conversion.

`environment create <name>` and `environment get <name>` always use the
explicit name. The selected local context chooses the registry endpoint;
its `environmentId` does not override the argument. Selecting a context,
viewing configuration, get and list never create an Environment. Creation
writes only Environment metadata: no secrets, Providers, deployments or
operations. Later planning resolves the logical name server-side to this
persisted identity; no direct CLI database access is involved.

List returns one page in ascending ordinal name order. The default page size
is 50; `--page-size` accepts 1..100 (wire value 0 selects the default).
If more results exist, text prints `nextCursor: env1:<last-name>` and JSON
includes `data.nextCursor`. Pass the returned token unchanged:

```powershell
# For example, if the previous page returned nextCursor "env1:pilot":
dotnet run --project .\src\habyctl -- environment list --page-size 1 --cursor 'env1:pilot' --config .\config.yaml --context local-a -o json
```

Follow each returned cursor until `nextCursor` is absent (or no continuation
line in text). An empty page is successful. Results are never silently
truncated: each page that has more rows includes its continuation. Page size
may change between calls. Cursors are versioned, bounded to 69 ASCII
characters and validated using the same name rules. Malformed cursors return
`invalidCursor`; out-of-range page sizes return `invalidPageSize` (exit 1).
A valid continuation name need not currently exist. Pagination is a live
traversal, not a snapshot: names created after the cursor can appear; names
created before it require restarting the list. Rename and delete are deferred.

The alpha RPCs are `CreateEnvironment`, `GetEnvironment` and
`ListEnvironments`. Their typed statuses distinguish success, invalid name,
not found, invalid cursor and invalid page size. Ordinary metadata contains
only logical names and persisted identities. JSON retains the existing
`formatVersion: 1` envelope and uses source-generated serialization metadata.

## Native AOT publish and loopback smoke gate

The CI gate publishes `src/habyctl` for `win-x64` on `windows-latest` and
`linux-x64` on `ubuntu-latest` with the SDK selected by `global.json`.
It treats publish warnings as errors, executes the resulting `habyctl` binary
with `--help` and `--version`, then runs only `CliLoopbackTests` with
`HABY_AOT_CLI_REQUIRED=1` and `HABY_AOT_CLI_PATH` pointing to that binary.
Those tests launch the executable as a subprocess for context selection,
text and JSON output, redaction, and gRPC calls to disposable loopback hosts.
The test fails if the required path is missing or does not name a file.
Neither the smoke gate nor these hosts need Docker, a persistent database,
credentials, or a non-loopback API.

Run the Windows gate from the repository root in PowerShell. Install the
.NET SDK selected by `global.json` and the Visual Studio C++ build tools
required by Native AOT first:

```powershell
dotnet publish .\src\habyctl\habyctl.csproj -c Release -r win-x64 --self-contained true -p:PublishAot=true -p:TreatWarningsAsErrors=true -o .\.artifacts\aot\win-x64
$env:HABY_AOT_CLI_PATH = (Resolve-Path .\.artifacts\aot\win-x64\habyctl.exe).Path
$env:HABY_AOT_CLI_REQUIRED = '1'
& $env:HABY_AOT_CLI_PATH --help
& $env:HABY_AOT_CLI_PATH --version
dotnet test .\tests\Haby.Cli.Tests\Haby.Cli.Tests.csproj -c Release --filter FullyQualifiedName~CliLoopbackTests -p:TreatWarningsAsErrors=true
```

Run the Linux gate from the repository root with the SDK selected by
`global.json`, `clang`, and the zlib development package installed (on Ubuntu,
`sudo apt-get install clang zlib1g-dev`):

```bash
dotnet publish ./src/habyctl/habyctl.csproj -c Release -r linux-x64 --self-contained true -p:PublishAot=true -p:TreatWarningsAsErrors=true -o ./.artifacts/aot/linux-x64
export HABY_AOT_CLI_PATH="$(realpath ./.artifacts/aot/linux-x64/habyctl)"
export HABY_AOT_CLI_REQUIRED=1
"$HABY_AOT_CLI_PATH" --help
"$HABY_AOT_CLI_PATH" --version
dotnet test ./tests/Haby.Cli.Tests/Haby.Cli.Tests.csproj -c Release --filter FullyQualifiedName~CliLoopbackTests -p:TreatWarningsAsErrors=true
```

Use an isolated local PostgreSQL catalog database and a principal with the
migration rights described in the [catalog guide](../../src/Haby.Persistence.PostgreSql/README.md).
Only one host instance should run against it. Back up the catalog before a
reviewed migration using that guide's procedure. Startup awaits migrations;
failure stops the process before it listens.

From PowerShell in the repository root, create and trust a local development
certificate, then export its password-protected PFX. Keep the PFX and password
outside the repository:

```powershell
dotnet dev-certs https --trust
dotnet dev-certs https --export-path "$env:TEMP\haby-local.pfx" --password '<local-password>'
```

Use a certificate whose subject alternative name covers `localhost`. The CLI
uses the operating system's normal certificate validation by default. For
local debugging with an untrusted certificate, set
`HABY_OPERATOR_SKIP_TLS_VALIDATION=true` in the CLI session. This explicitly
disables server certificate validation for that CLI process; unset it after
debugging. The CLI accepts only loopback endpoints. Configure the
host through environment variables. The connection string and PFX password are
local secrets; do not put them in shell history, checked-in settings,
screenshots or logs. The sample
below assumes they have already been supplied through the current session's
secret-management method:

```powershell
$env:Haby__PostgreSql__ConnectionString = '<isolated catalog connection>'
$env:Haby__Tls__CertificatePath = "$env:TEMP\haby-local.pfx"
$env:Haby__Tls__CertificatePassword = '<local-password>'
$env:Haby__Port = '7443'
dotnet run --project .\src\Haby.Operator.Host
```

The host serves operator-authenticated gRPC reflection on the same shared endpoint
in all environments, including Production. It describes both service contracts.
Set `Haby__Reflection__Enabled=false` to disable it; generated clients do not need it.

For local debugging without TLS, set `Haby__Tls__Enabled=false` before starting
the host. `Haby__Tls__CertificatePath` and `Haby__Tls__CertificatePassword` may
then be omitted. Use `HABY_OPERATOR_URL=http://localhost:7443` in the CLI
session. This uses cleartext HTTP/2 on loopback; keep TLS enabled for the
shadow pilot and any deployment beyond local debugging. An invalid
`Haby__Tls__Enabled` value stops startup. When TLS is enabled (the default),
the certificate path remains required and the password may be omitted for an
unencrypted PFX.

```powershell
$env:Haby__Tls__Enabled = 'false'
dotnet run --project .\src\Haby.Operator.Host

# In the CLI session:
$env:HABY_OPERATOR_URL = 'http://localhost:7443'
```

In another PowerShell session set the URL and use a local UTF-8 import envelope.
The client rejects files larger than 1,047,552 bytes before sending them. The
server enforces a 1 MiB gRPC receive-message limit:

```powershell
$env:HABY_OPERATOR_URL = 'https://localhost:7443'
dotnet run --project .\src\habyctl -- manifest validate .\manifest-envelope.json
dotnet run --project .\src\habyctl -- manifest import .\manifest-envelope.json
```

When debugging with an untrusted local certificate, set
`$env:HABY_OPERATOR_SKIP_TLS_VALIDATION = 'true'` before running the CLI commands.

For a small example, `manifest-envelope.json` can contain:

```json
{"applicationVersion":"v1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"example.service"},"spec":{}}}
```

The import prints an Application record ID and local revision number. Stop the
host, start it again with the same catalog, then inspect the exact revision:

```powershell
dotnet run --project .\src\habyctl -- manifest revision get '<application-record-id>' 1
```

The CLI prints identifiers, disposition, diagnostics and historical warnings.
It does not print the normalized declaration or configuration values. The host
records `haby-alpha-operator-host` as a technical audit actor because the alpha
endpoint cannot identify an individual caller. Keep the endpoint reachable only
from the intended developer console. A remote deployment, network policy and
application-level access control require separate review.

## Immutable database manifest rehearsal

Import this exact envelope as `manifest-envelope.json` with the command above:

```json
{"applicationVersion":"v1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"postgres-demo"},"spec":{"resources":{"database":{"type":"postgresql.database/v1alpha1","providerRef":"postgresql.primary","properties":{"name":"postgres_demo_db"}}}}}}
```

Keep the returned record ID and revision. After restart, use `manifest revision get`
for the exact revision and historical warnings. The database-only hypothetical
`WouldCreate` prediction and its local context file have been retired. A revision
read neither contacts a Provider nor creates a Plan, deployment or generation.
Verify physical absence independently in a disposable rehearsal. Actual planning
uses the registered Provider and a separately accepted ordinary Plan.

## Durable planning (single-database pilot)

Prerequisites are the migrated, single-instance loopback Host and the native CLI
above, plus an operator-prepared Environment and exact Provider configuration:

- The selected context must name an existing logical Environment ID in this registry.
- Trusted setup must prepare that Environment with `ISecretStore.CreateEnvironmentAsync`,
  the exact administrator SecretRef with `ISecretStore.CreateAsync`, and the Provider
  with `IProviderConfigurationStore.CreateInstanceAsync` and `AddRevisionAsync`.
  Choose the accepted secret-storage mode and database/backup controls before storing
  credentials. These are internal composition APIs, not operator RPCs or CLI commands.
- The declared Resource's alias must select a sealed, compatible exact revision through
  `IProviderAliasStore.ChangeAsync`. Normal alias switching performs mandatory read-only
  Provider preflight. Planning uses only the alias reader and codec; it never
  performs that network preflight or resolves secret material. Execution uses
  separate registered dependencies only after an explicit operation request.
- This slice adds no bootstrap API. A fresh empty catalog alone cannot produce a Plan.
  Have the maintainer prepare records through the existing trusted application/persistence
  APIs; do not insert catalog rows manually. The disposable rehearsal below provides
  executable test setup without requiring a persistent Provider database.

Use the single `postgresql.database/v1alpha1` Resource envelope shown above, with
no Components, exports or Parameters and only a valid literal database `name`.
An unsupported declaration returns `unsupportedShape`. Create intent explicitly
with `--expected-absence`. Select a context for each planning command.
`HABY_OPERATOR_URL` alone does not select one. The context selects the registry
for ID-based reads and checks, and records retain their own Environment.

With `config.yaml` selecting the prepared `pilot` Environment, run the published
executable (PowerShell, from the repository root):

```powershell
$cli = (Resolve-Path .\.artifacts\aot\win-x64\habyctl.exe).Path
$import = & $cli manifest import .\manifest-envelope.json --config .\config.yaml -o json | ConvertFrom-Json
$reference = $import.data.revision.reference
$planned = & $cli plan create $reference.applicationRecordId $reference.revisionNumber --expected-absence --config .\config.yaml -o json | ConvertFrom-Json
$planId = $planned.data.plan.planId
& $cli plan get $planId --config .\config.yaml
& $cli plan check $planId --config .\config.yaml -o json
```

Check each exit code before using a result in automation. Each successful
`plan create` produces an immutable Plan. To replace a stale Plan, propose
the exact revision and current precondition again. A changed alias makes an
old Plan stale, and the next Plan pins the newly resolved exact revision.

`plan create` and `plan get` include server-owned `intendedWork` alongside the
Plan identity, fingerprint, current status, Environment and exact pinned Provider
instance/configuration revision/implementation. The current pilot describes only
Create of one local `postgresql.database/v1alpha1` Resource, with an explicitly
typed, Provider-neutral target name. The server maps the validated PostgreSQL
database detail to this review target; the wire contract and CLI do not interpret
Provider-specific payloads. Common description contracts and dispatch are also
Provider-neutral: the composition root explicitly registers one pure action
describer for the exact pinned implementation. PostgreSQL shape interpretation
and its typed detail live in the PostgreSQL adapter. An absent or ambiguous exact
describer returns `actionDescriberUnavailable`; no other implementation is
substituted. It derives these fields from the Plan's exact
immutable ManifestRevision, using the same supported-shape/name rules as planning.
It never follows a changed alias to describe an old Plan. Restart over unchanged
trusted revision content preserves the same intended work. No new persisted snapshot or migration is involved.

Before committing, review the existing Plan (illustrative non-secret output for
the `postgres_demo_db` example; actual IDs and timestamps are also printed):

```text
current
Plan: <plan-id>
Environment: pilot; record: <environment-record-id>
Revision: <application-record-id> 1
Provider: postgresql.primary -> <provider-instance-id> revision 1; implementation: haby.postgresql.database/v1alpha1
Intended work only; no Provider preflight, proof of absence or execution guarantee. Commit validation still applies.
Intended action: Create; Resource: database; type: postgresql.database/v1alpha1; target: postgres_demo_db
```

The corresponding JSON fragment under `data.plan` is:

```json
{"intendedWork":{"status":"available","action":{"kind":"create","resourceId":"database","resourceType":"postgresql.database/v1alpha1","target":{"name":"postgres_demo_db"}}}}
```

A description read contacts no Provider, resolves no secrets and changes no catalog
state. A saved stale or expired Plan can still describe its original action.
Commit still checks current inputs and expiry. Missing revision input, decoding/identity/version failures,
unsupported shapes and inconsistent pinned inputs return bounded description statuses `revisionNotFound`, `inputCorrupt`,
`unsupportedShape` or `pinnedInputMismatch`, with no action, raw payload or exception.
The available Plan identity and current status remain visible. A CLI talking to an
older server reports `unavailable` when no description is supplied; unknown wire
outcomes fail closed. Review the intended database and pinned Provider, then use
the explicit commit command below. The server repeats atomic commit validation.

The catalog's persisted immutable ManifestRevision is a **trusted input**. Neither
the Plan fingerprint (which pins a revision reference) nor this read projection
proves historical content authenticity. Structural checks detect decoding,
identity, version and supported-shape failures; they do not detect every valid
content mutation. For example, directly replacing `sample_db` with another valid
name `other_db` in the trusted snapshot can produce an `available` description
with `other_db` for the same Plan. This trust-boundary behavior is exercised in
the real Host test, not claimed to be prevented. Protect catalog write access and
restore trusted backups. A cross-cutting integrity policy for import, planning,
commit and execution is a separate decision; this slice adds no checksum or
migration and does not mark legacy revisions unavailable for lacking a checksum.

A Plan expires 24 hours after creation. `plan get` returns the immutable
snapshot while it exists. `plan check` returns exit 0 only for `current`.
Expired, stale and unavailable inputs are typed refusals. The Host
automatically removes expired, unaccepted Plans and their private candidates.

Text and JSON expose the exact revision, Environment record and key, pinned
Provider configuration and implementation, fingerprint, creation and expiry.
JSON uses the versioned envelope with `data.plan`. The authenticated server
assigns the technical actor. Output excludes Provider payloads, protected
material and driver errors. An unknown server status is a safe local error.

### Review and run an Application by name

Each command uses the selected Environment and can run on a different
authorized machine. For example, register a corrected version of an
Application whose rollout is incomplete, then run:

```console
habyctl plan create orders --version 1.0.3 --supersede
habyctl plan commit orders
habyctl execute orders
```

Use `--supersede` only for an incomplete installation. Creating a Plan leaves
the old generation running. The Host can accept a replacement only after
confirming a safe handoff. Inspect any uncertain external operation first.

Name-based approval lists up to 32 unexpired, uncommitted candidates for
the current deployment precondition. If there are several, enter the exact
Plan ID. For ordinary approval review the selected Plan and type `yes`.
[Explicit Deployment replacement](../architecture/kubernetes-workload-placement-v1alpha1.md#explicit-replacement-during-initial-adoption-459)
instead requires `accept replacement` or the reviewed Plan ID with
`--accept-replacement`. The Host checks
the Plan again at Commit. Commit records Desired and does not execute it.
For unattended approval, JSON output, or more than 32 candidates, check and
commit the exact Plan ID. A hyphenated UUID argument to `plan commit` always
means a Plan ID. For an Application named like a UUID, use its reviewed Plan ID.

Each `execute orders` resolves the current accepted Desired on the Host.
It prints the version, Environment, deployment ID, generation and Plan ID to
stderr before advancing that exact target. The command can run Resource
actions, submit Workloads and observe readiness and retirement through
Applied. It returns without new effects for an already Applied target.
When all selected objects are new, including Services and headless Services,
run `execute orders` without a manager handoff. For ordinary adoption of
any existing object, manager handoff still requires explicit consent
through the supported Submit RPC. For an approved replacement Plan, the
exact handoffs in that Plan are already accepted at Commit. No second
handoff prompt or local receipt is needed.

After a lost Commit reply, use `plan commit <same-plan-id>` to reconcile it.
After an execution interruption, inspect `deployment generation get <deployment-id> <generation>`.
A new invocation by name can find a newer target. Use the exact generation
commands below when recovery must stay on the original generation. A pending
or uncertain result does not establish that an external action failed.
Only connection, authentication and context settings are local.

### Change an installed release

Import the complete target revision. Use the current generation as the Plan
precondition. Review the same Workload actions and object targets at Plan and
Commit, including the Provider, namespace, kind, physical name and any pinned
UID. Check each update's Deployment and delivery details. For example, a
single Plan can update `api/main`, create `consumer/main` and delete
`worker/main`. Renaming a Component means creating the new member and
deleting the old one. Resolve physical name collisions before approval.

A new Workload appears as **Create**. Review its individual objects too.
The default requires vacant names. To take over an existing object, use
`workloads.mode` set to `adopt-or-create` in the acquisition JSON and verify
the **Adopt** action and exact UID. Stop the previous manager before
confirming `adoption_manager_handoff` on the exact `SubmitGeneration` RPC.
The approval covers the frozen selection. A different live object requires
a new review.

After Commit, run the Resource stage for that generation. Submit prepares
the new delivery and advances the Workloads. If Submit reports
`release-readiness-pending`, inspect the replacements and submit the same
generation again when ready. A stopped or uncertain operation requires
inspection. Do not retry by name or issue a manual delete to clear it.
Wait checks readiness and confirms the previous recipients are gone before
closing obsolete access and recording Applied. Old access can remain valid
after Submit. Read the [Wait result](233-operator-readiness-observation.md)
before treating the change as complete.

Submit progress and Wait JSON include `removedWorkloads` only for planned
withdrawals. This counts Workloads, even if each has several objects. Use
`currentApplied` to confirm completion. A release removing the last Workload
can have zero current targets and a positive removal count. The Application
can keep Resources without a Workload. After Applied, adding the same name
creates a fresh identity and grants. Previous Stop or Scale state does not
carry over.

Resource policy applies separately. For example, the first Workload can
arrive alongside a new database while an existing database is reused. A
complete database and login group can remain reserved under Retain when
its consumer leaves. Reuse requires the exact association and current
rights. Removing a Reference closes local delivery without deleting the
external object. Keep coupled groups intact and preserve peer deliveries
and exports. Unsupported combinations stop at planning. Removing a
Component alone never authorizes purging storage.

### Explicit desired-state acceptance

With the same prepared Environment, sealed Provider configuration revision
and alias, create and check a Plan as above. Commit its exact Plan ID:

```powershell
$accepted = & $cli plan commit $planId --config .\config.yaml -o json | ConvertFrom-Json
$deploymentId = $accepted.data.commit.deploymentId
& $cli deployment generation get $deploymentId 1 --config .\config.yaml -o json
```

Commit atomically accepts a desired generation and its Pending work. It
leaves Applied unset for a first generation and performs no Provider
mutation. Execute the desired generation separately.

If the response is lost, repeat `plan commit` for the **same Plan ID**.
Replay returns its original acceptance, including the generation, actor and
timestamp. It creates no second generation or operation. Competing
ExpectedAbsence Plans can coexist before Commit. When one commits, the
other becomes stale. A stale Plan requires a fresh Plan with a matching
precondition. Acceptance refusals leave no partial desired state.

JSON uses `data.stateMeaning: "desiredStateOnly"`, `data.commit` or
`data.desiredGeneration`. The generation contains its exact immutable revision,
Environment, Provider identity/configuration revision and implementation references.
These are desired snapshots, not current operation or applied-state read models.
Neither output format claims infrastructure is applied or reveals Provider payload,
secret material or raw driver diagnostics. The actor is server-owned technical
attribution, not authenticated human identity.

### Explicit operation execution and read-only observation

The Host uses PostgreSQL `Plaintext` by default. Readers of the corresponding
database rows and backups can recover the material. Restrict catalog access and
protect backup copies. Fresh catalogs may select `MasterKey` for all recoverable
secrets, with a separately mounted key file. Follow the [installation and
restore procedure](../adr/0077-installation-secret-protection-and-recovery.md).
Secret creation and safe metadata discovery are documented in
[named administrative secrets](named-administrative-secrets.md). Named Provider
declarations and immutable revisions are available through
[provider apply/get/list and revision get](provider-declarations.md).
Secret reveal and operator alias switching remain unavailable; alias setup
still uses the trusted application APIs above. Execution resolves
the accepted exact Provider revision and its exact SecretVersion, even after an
alias switch. Unavailable pinned inputs cannot select a substitute.

After successful desired-state commit, read the exact OperationId from the
Plan or desired-generation `operations` metadata (`db-create` for Resource `db`
in this example). Commands require deployment, generation and OperationId:

```powershell
& $cli operation get $deploymentId 1 db-create --config .\config.yaml -o json
& $cli operation execute $deploymentId 1 db-create --config .\config.yaml -o json
& $cli operation get $deploymentId 1 db-create --config .\config.yaml
```

A context selects the registry. Since these commands use a complete persisted
identity, the transitional loopback `HABY_OPERATOR_URL` fallback also works when
no context is selected. Context Environment metadata does not reassign the
operation. Do not supply a password, connection string, Provider override or
actor; there are no such command arguments or request fields.

`ExecuteOperation` delegates to the singleton `IDurableOperationExecutor`.
Address a previously committed generation `1` by its exact `OperationId` from
Plan/generation `operations` metadata. For Resource `db`, production plans emit
`db-create` with action contract `postgresql.database.create/v1alpha1`.
Malformed/missing identity returns `invalidRequest`, a later generation returns
`unsupportedShape`, and
an absent operation returns `operationNotFound`. The adapter creates no journal
rows or execution decisions. Import, planning, commit and Host startup never
execute work. `GetOperation` calls the executor's existing read-only observation
path; it never checks the Provider, dispatches, recovers or adopts. In particular,
reading `Dispatching` leaves that marker untouched.

Both formats expose safe identity, state, bounded reason, exact non-secret
Provider references and timestamps. JSON uses source-generated DTOs under
`data.operation` and `data.attempts`; protobuf unknown fields and raw Provider
payloads are not serialized. The Host suppresses low-level EF Core/Npgsql diagnostics
that could expose raw driver errors or credential-dependent payloads. Unexpected
operation infrastructure failures return a value-free transport error, not a
success or a rollback claim. Execute returns its execution snapshot; use get for
the retained attempt history. Get succeeds (exit `0`) when a record exists even
if its state requires attention. Execute succeeds only for `succeeded` (exit `0`);
all typed execution rejections return exit `1`:

| Execute outcome | Meaning and next step |
| --- | --- |
| `succeeded` | Confirmed CREATE and independent existence check were recorded. AppliedGeneration advances only after all required nodes succeed. A repeated execute sends no second CREATE and preserves history. |
| `failed` | Definitive failure, including `conflict` on an existing database. No adoption or AppliedGeneration advancement. |
| `retryableFailure` | Exact dependency, secret or connectivity unavailable before dispatch. Inspect the bounded reason, restore the same pinned input and explicitly execute the same key again. |
| `needsAttention` | Uncertain external effect; repeated execute cannot send CREATE or claim success. Separate manual recovery is required. |
| `dispatchUncertain` | Dispatch-marker commit or terminal persistence could not be confirmed. Inspect the durable record; this response is no proof of non-execution. |

Transport errors, deadlines and cancellation return exit `3`; they do not prove
rollback and are never retried automatically by the CLI. Inspect with `operation
get` after an interrupted request. A persisted `Dispatching` marker is
uncertainty whether or not a matching database exists. Execute refuses to send
the same marked action again. Only aggregate validated evidence advances
AppliedGeneration; desired-generation history is unchanged by execution.

Manual assignment is available through the explicit recovery workflow below.
Do not edit journal rows or delete/recreate an operation to bypass the barrier.
The [active-pilot catalog restore rehearsal](active-pilot-restore-rehearsal.md)
covers operation, attempt and recovery history through a fresh Host after real
pg_dump/pg_restore. Broader pilot readiness remains separate. TLS/loopback isolation, one instance,
operator authentication and server-derived grant attribution follow ADR-043.

### Remove a Reference from a managed Workload

Import a revision that removes the local Reference and removes or retargets its
affected Bindings. For a Reference-only edit, keep peer Resources, unrelated
Bindings and the Workload target unchanged. For a combined change, also
review the [release actions](#change-an-installed-release). Create a Plan against the current Applied generation. The
Plan lists each exact Reference association it will retire. An active unmanaged
document grant consuming the association blocks the transition until the grant
expires or an administrator explicitly revokes it.

Commit the Plan and use the ordinary Execute, Submit and Wait commands. Old
managed recipients can still receive their authorized configuration until the
rollout proves they are absent, including terminating Pods. A failed or pending
rollout leaves the previous generation Applied. The final Applied transition
closes the removed association and preserves the peer Resources, historical
receipts and documents. The external Resource and its shared credential remain
in place.

Reintroducing the same scoped Reference requires explicit acquisition input and
a new read-only observation. It establishes a new association and fresh
delivery authority for current recipients. Historical grants and documents do
not gain access again. Upgrade the catalog before reintroducing a retired
Reference. The index migration preserves existing claims and records the new
claim under the new association. Downgrading the index after a reintroduction
would conflict with the preserved claim history.

### Explicit recovery of one uncertain operation

Use [ADR-072](../adr/0072-operator-assisted-provision-recovery.md) on the original
deployment, generation and operation. `operation inspect` reads the exact
uncertain attempt through the opted-in Provider's read-only interface.

```powershell
& $cli operation inspect $deploymentId $generation $operationId --config .\config.yaml -o json
```

Keep the environment record, attempt and observation ID from the reply.
`confirmed` identifies proof for that attempt. `exists` describes compatible
state with unknown origin. Finding a matching name, password or grant cannot
prove that Haby made it. `conflict` and `unknown` cannot be accepted.
An unsupported action has no exact recovery handler. Installing a codec or
changing an alias cannot enable recovery for it.

```powershell
& $cli operation accept $deploymentId $generation $operationId `
    --environment-record-id $environmentRecordId --expected-attempt-id $attemptId `
    --observation-id $observationId --basis operatorAccepted --acknowledge `
    --note-file .\recovery-note.txt --config .\config.yaml -o json
```

Use `--basis providerConfirmed` for a confirmed observation. Operator acceptance
requires explicit acknowledgement and a protected audit note. The UTF-8 note
must exclude credentials and driver text and fit 512 characters without
control characters. The CLI and server never echo it. Acceptance rechecks
identity, access and exact typed outputs against the original attempt and
records a receipt with its basis. Original uncertain attempt history survives.
Repeat the same decision to recover its receipt after a lost response.
For a typed recovery with outputs, run `deployment generation execute` with
the same deployment and generation to resume dependent work and check Applied.

When an absent observation offers `retryAuthorized`, use the same exact keys
to authorize one retry. Authorization has no external effect. Execute is a
separate explicit action.

```powershell
& $cli operation retry $deploymentId $generation $operationId `
    --environment-record-id $environmentRecordId --expected-attempt-id $attemptId `
    --observation-id $observationId --config .\config.yaml -o json
& $cli deployment generation execute $deploymentId $generation --config .\config.yaml
```

Absence alone is insufficient. PostgreSQL database Create offers no retry.
Its explicit `operatorAccepted` decision is limited to the exact standalone
database and supplies no dependent outputs. Use the same `operation inspect`
and `operation accept` sequence as other Providers. Inspect is read-only and
can contact the exact pinned Provider. `Absent`, `Unknown`, definitive conflict,
missing observation ID or any unsupported graph leave uncertainty unresolved.

Record the exact inspection Environment, operation, attempt and observation ID.
Independently investigate the pinned Provider, configuration, target identity
and uncertainty. Existence alone does not establish provenance. Proceed only
when the operator accepts responsibility for the compatible existing target.

Prepare a separate UTF-8 note file containing a short explanation with no
credentials, connection strings, tokens, Provider payloads or driver errors.
The CLI bounds the actual read to 2048 bytes. The server independently requires
1-512 characters for operator acceptance and rejects blank text, controls/bidi
and known credential patterns. These checks cannot prove arbitrary prose
secret-free. Excluding secrets remains the caller's responsibility. The note
is protected audit input and never echoed. Save the note without a trailing
newline.

There is no inherited consent, default acceptance, Provider override or actor
argument. The operator supplies the original inspection identifiers to `accept`;
the Host compares the exact observation and current authority and performs the
conditional decision transaction. A competing change fails closed. No Create
or new execution attempt is dispatched by acceptance. After a lost response,
inspect the known operation and repeat only the original complete decision with
its original observation ID. A current recorded receipt is returned without a
new Provider observation. For standalone PostgreSQL the exact aggregate proof
must still be present. The receipt contains no audit note.

### Disposable persistence and native executable rehearsal

After publishing as above, leave `HABY_AOT_CLI_PATH` set to the published executable
and `HABY_AOT_CLI_REQUIRED=1`. On Windows with WSLc, run:

```powershell
.\scripts\test-postgresql-wslc.ps1
```

On a Docker-compatible host, use the same environment variables and run the
integration project as described in [the PostgreSQL test guide](postgresql-integration-tests.md).
`OperatorHostIntegrationTests.Durable_planning_survives_Host_restart_pins_alias_inputs_and_never_contacts_Provider`
creates a disposable catalog, seeds accepted records through existing APIs, calls
the generated client, disposes the Host and starts a fresh instance over that
catalog, then exercises the direct planning commands through the native binary.
A TCP trap proves planning never connects to the Provider. Independent catalog reads assert
no desired generations, commits, operations, attempts, recovery decisions or target
database. Setup alone uses a deterministic preflight double for the offline fixture;
the production Host and planner are unchanged. Normal operator setup still requires
real preflight. Linux integration CI requires this native rehearsal; both Windows
and Linux AOT gates additionally exercise every planning command in text/JSON through
disposable gRPC loopback test services.

The commit rehearsal additionally races generated-client requests, retries with a
second Plan and changed alias, and rereads identical commit/generation snapshots
through a fresh TLS Host. Its Host catalog role is denied SELECT on secret_payloads;
independent assertions require exactly one generation/commit/Pending operation,
absent AppliedGeneration, zero attempts/dispatch and no target database or Provider
TCP contact. The native sequence imports, creates a Plan, commits, then
reads/retries through a fresh Host. Both Windows/Linux AOT loopback gates exercise
all three commands in text and JSON; Linux PostgreSQL CI requires the full native
persistence sequence. These tests use disposable catalogs, never personal databases.

`OperatorHostIntegrationTests` also exercises real production Host composition with
a disposable Provider: explicit generated-client and published native CLI execution,
independent database absence/presence and AppliedGeneration checks, concurrent
requests, restart and successful retry, conflict without adoption, unavailable
pinned secret access, read-only Dispatching observation, and deterministic test-only
crash/cancellation windows around the dispatch barrier. The native CLI smoke gates
exercise operation outcomes and safe text/source-generated JSON on Windows and Linux.
Fault hooks have no production configuration or RPC surface.

`OperatorRecoveryIntegrationTests` exercises deterministic uncertain-after-CREATE
recovery through production Host/generated client and the published native CLI,
concurrent decisions, restart/lost-response receipts with the Provider login
disabled, atomic rejection/failure, unavailable/absent targets, stale previews
and unsupported pinned implementations. Independent catalog reads verify one
retained uncertain attempt, one decision and applied-generation advancement;
assignment also succeeds with a pinned login lacking CREATEDB. Both native
loopback gates exercise recovery commands, consent, bounded UTF-8 input, safe
text/JSON and transport failures. The
[active-pilot restore checkpoint](active-pilot-restore-rehearsal.md) additionally
proves recovery-history preservation without Provider access or replay.

## Exact Provider checks and checked alias administration

After creating the Environment, prepare its exact administrative secret and
apply a reference-only declaration (see [Provider declarations](provider-declarations.md)):

```text
habyctl secret create pg-admin --environment pilot
habyctl provider apply --file provider.json
habyctl provider check pg-main --revision 1 --environment pilot
habyctl provider alias set postgresql.primary --provider pg-main --revision 1 --expect-absent --environment pilot
habyctl provider alias get postgresql.primary --environment pilot
```

Secret creation prompts without echo; retain the displayed request identity for
uncertain retries. For exact redirected input, explicitly use `--stdin`. The
Provider declaration must name that Secret and its explicit version. Apply is
offline validation and persistence; it does not test a connection or select an alias.

To select revision 2 conditionally:

```text
habyctl provider check pg-main --revision 2 --environment pilot
habyctl provider alias set postgresql.primary --provider pg-main --revision 2 --expected-provider pg-main --expected-revision 1 --environment pilot
```

Every set requires exactly one expectation: absence, or exact prior Provider and
revision. The server resolves all names in the requested Environment. Existing
unnamed instances use `--provider-instance-id` or `--expected-instance-id`
instead of the corresponding name flag, always with an explicit revision.
There is no force/latest selection. One alias per Provider instance is enforced.
Set repeats preflight even after a successful check. Network checks run outside
the short alias transaction; exact availability, CAS and successful-change audit
commit together. Unchanged requires expectation and proposal to match the current
binding. An obsolete expectation returns staleExpectation without another audit.

Preflight checks exact saved configuration and SecretRefs, connectivity,
authentication and read-only privilege evidence. It creates no probe databases,
users or other objects. It is point-in-time evidence, not a guarantee of future
provisioning success. A successful check is never stored as lasting validation.
Checks and alias changes preserve historical Plans, generations and revisions;
execution still uses its original exact inputs, including pre-transfer endpoints.

Text and `--output json` use the same outcomes and exit codes: success 0,
expected rejection 1, usage/configuration or invalid server response 2,
transport/cancellation 3. Safe preflight categories include revisionUnavailable,
handlerUnavailable, configurationUnavailable, secretUnavailable,
authenticationFailed, insufficientPrivilege, serverUnavailable and deadlineExceeded.
No driver diagnostics, connection strings, full configuration or material are returned.
After uncertain alias commit, get the current binding before constructing the next
expectation; cancellation or a lost response cannot promise rollback after commit.

See [PR design notes](provider-check-alias.md) for exact CLI/wire syntax and
current-build registration and historical compatibility rules.

## Installed Workload maintenance

The selected context supplies the Host and Environment. The Application must have
an Applied current generation. Select all managed Workloads, narrow to a Component,
or identify an unambiguous Workload by its local name.

```powershell
habyctl stop orders --component worker --workload main
habyctl start orders --component worker --workload main
habyctl restart orders --component worker
habyctl scale orders --component worker --replicas 5
```

Stop saves the live desired replica count and an exact stop reference. While held,
perform ordinary Plan, Commit, Execute, Submit and Wait for supported updates. The generation can be Applied with a verified Suspended Workload at zero.
No Pods or configuration delivery are claimed for that Workload. Sequence external
maintenance separately, then explicitly Start the current Applied generation.
The Start target defaults to the saved count. Changing the declared replica
count while stopped sets a new Start target only when the update is Applied.
Plan shows the verified zero and proposed Start target. A count-only change
leaves the Deployment untouched. Unchanged declarations preserve the target.

For example, declare three replicas, Scale to two and Stop. An image update
still declaring three leaves the Start target at two. Apply a declaration of
four to make Start restore four. Stop still reports the original two and the
same reference. Starting with a target of zero releases the hold at zero.
To target an exact hold for automation, pass both `--stop-ref`
and `--expected-generation` to Start.

Scale changes live desired replicas without changing the manifest or republishing
configuration. Zero is Stop. Positive Scale requires an unheld Workload and may
start an unheld zero Workload. Restart or an update requiring running Pods refuses
unheld zero; Scale positive or Stop explicitly before updating. An unchanged
inactive peer can remain at zero during a selective update, with Applied and
aggregate CurrentReady false (`applied-with-inactive-workload`). Manual maintenance
refuses HPA conflicts and unproven identity or authority. A matching positive Scale
has no Deployment write.

Each response reports an immutable request identity and per-member result. Resume
an uncertain or pending result with the same command, selectors and `--request-id`
printed by the CLI. The CLI observes explicitly pending rollout/recipient evidence
within a bounded 30-second window; unresolved or uncertain results require the same
request identity for recovery. A new request intentionally starts new maintenance.
Completed members are not affected again on replay. `-o json` reports the same
request and member outcomes as text.

See [ADR-080](../adr/0080-installed-application-lifecycle.md#5-keep-maintenance-state-in-haby-425).
