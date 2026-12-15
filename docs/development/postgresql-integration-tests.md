# PostgreSQL checkpoint integration tests

[Operator authentication](150-operator-access-tokens.md) adds complete registered
method denial, actual Host-process first issuance, concurrent local recovery,
server-derived actors, purpose isolation, protected/disabled reflection,
restart/dump/restore and published Native AOT credential/lifecycle evidence.
Real Host fixtures explicitly issue and retain credentials through the production
port; no anonymous Host switch is available. Existing measured unfiltered gates
and safe artifact allowlists remain unchanged.

[Configuration document materialization](146-configuration-materialization-preview.md)
adds actual Host/generated-client/published CLI, immutable concurrent acceptance,
exact-generation selection, codec/size gates, renderer-free reads and current-build
restart/dump/restore evidence. Confidential delivery remains pending.

For full-suite per-case timing, safe CI artifacts, repeatable measurement commands
and source-bound performance evidence, see [issue #140 measurements](140-postgresql-integration-performance.md).

[Scoped Profile assignments](136-scoped-profile-assignments.md) add actual
Host/generated-client/all-scope CAS, restart/restore, exact validation versions,
secret-free acceptance and published Native AOT CLI evidence.

[Profile operator administration](134-profile-operator-path.md) adds generated
gRPC/actual Host/PostgreSQL validation/import/exact-read, restart, cancellation,
safe failure and published Native AOT CLI evidence, without assignment or delivery.

[Profile revision persistence](132-profile-revision-persistence.md) adds real
immutable acceptance/reload, synchronized equal/unequal insert races, cancellation
and rollback, saved Profile/Application expansion, corrupt-read refusal and full
`pg_dump`/`pg_restore` evidence. These tests use the same disposable runtime and
independent DbContexts. They add no Profile operator endpoint or secret delivery.

Subsequent [issue #120 activation](120-five-step-operator-path.md) enables the full
production Host/operator path. Earlier-slice production-gate statements below
describe their implementation baseline.

The [issue #118 ownership/access evidence](118-postgresql-owner-access.md) adds
complete real five-node execution, actual EF application migrations as the
generated login, rollback/uncertainty and full graph/material dump/restore tests.
Production Host pair activation remains a following slice.

This guide records the test-runtime contract for the PostgreSQL checkpoint. See
[ADR-022](../adr/0022-postgresql-database-checkpoint-execution.md) for the
Resource and execution semantics.

## Runtime choices

| Host | Container launch | Test connection |
| --- | --- | --- |
| Linux CI | `Testcontainers.PostgreSql` over a Docker-compatible API | Container-generated administrative connection |
| Linux developer machine with Docker-compatible runtime | `Testcontainers.PostgreSql` | Container-generated administrative connection |
| Windows 11 with Docker-compatible runtime | `Testcontainers.PostgreSql` | Container-generated administrative connection |
| Windows 11 with built-in `wslc` only | Repository PowerShell helper launches one disposable `wslc` PostgreSQL container | Explicit ephemeral external-connection mode, using the same integration assertions |

`wslc` is a WSL container CLI, not a Docker CLI or a verified Docker API
endpoint. Do not set `DOCKER_HOST` to a guessed `wslc` socket or assume that
Testcontainers can drive it. Testcontainers' documented configuration expects
a Docker-compatible endpoint or context. The WSLc path starts its container
separately and supplies only its temporary connection to the tests.

Official references: [WSL containers](https://learn.microsoft.com/en-us/windows/wsl/wsl-container),
[WSLc getting started](https://learn.microsoft.com/en-us/windows/wsl/tutorials/wsl-containers),
[Testcontainers requirements](https://dotnet.testcontainers.org/) and
[Testcontainers custom Docker configuration](https://dotnet.testcontainers.org/custom_configuration/).

## Windows 11 with WSLc

From the same PowerShell environment that will run `dotnet test`, check:

```powershell
Get-Command wslc
wslc version
wslc run --rm hello-world
```

Microsoft states a minimum WSL version of 2.9.3. Version output alone does not
prove that a local agent's terminal can access `wslc` or start a container.
A missing command,
access-denied result or failed `hello-world` run is an environment blocker,
not a failed PostgreSQL provider test. The agent should report it; it must not
install a new runtime or switch to a personal PostgreSQL instance silently.

Run `scripts/test-postgresql-wslc.ps1` from the repository root. It:

1. Verify `wslc` and the .NET SDK in its own process environment.
2. Choose a unique test-owned container name, an available loopback host port
   and a fresh temporary administrative password. Never use a fixed container
   name, host port 5432 or a stored credential.
3. Start one PostgreSQL image pinned by the test suite, with its port published
   only on `127.0.0.1`, and wait until Npgsql can connect. The command shape is
   `wslc run -d --rm --name <test-owned-name> -p 127.0.0.1:<port>:5432 -e POSTGRES_PASSWORD=<temporary-value> <pinned-postgres-image>`;
   verify exact option support with `wslc run --help` on the host before use.
4. Enable a distinct opt-in external-ephemeral mode and pass the temporary
   connection and test-owned container name to the same integration test
   project used in CI. The test must reject a supplied connection string
   without the explicit opt-in marker. The container name lets the backup
   drill run `pg_dump` and `pg_restore` inside that disposable container.
5. In `finally`, stop **only** the container this invocation created, clear
   temporary environment variables, and report cleanup failure separately.
   Do not run broad prune commands or touch other containers.

The helper must not print the temporary password or connection string. It may
collect container logs on failure only after checking that they do not expose
secrets. A failed test does not authorize leaving the test container running
indefinitely. An explicitly requested diagnostic mode may preserve it with
the exact container name reported to the operator.

The helper exercises the same real-PostgreSQL assertions as CI. Direct `dotnet test` from Windows without
a Docker-compatible endpoint or the helper is not evidence of a provider bug.

## Linux and Docker-compatible runtimes

Use the [suite/gate guide](197-suite-routing.md) for current full/partial selection,
explicit source root and copied assets, heavy Host limits and qualification triggers.

See [fixture isolation and resource groups](195-postgresql-isolation.md) for the
current class/case migration map, server bound and owned cleanup requirements.

The primary complete gate is the [hosted Linux entrypoint](193-hosted-postgresql-entrypoint.md):
publish the native CLI, set the required-native variables, then run
`pwsh -File scripts/test-postgresql-measured.ps1 -Docker -ResultsDirectory .artifacts/postgresql-measurement`.
It adds bounded prerequisites, one exact-owned server create/remove check,
case/theory coverage mapping and safe actionable diagnostics. The existing
WSLc/default measured mode is unchanged. Direct project execution below remains
useful for focused diagnostics, but does not replace the complete hosted gate.

Verify the runtime from the shell that will run tests:

```sh
docker info
dotnet --info
```

The separate `tests/Haby.PostgreSql.IntegrationTests` project uses `Testcontainers.PostgreSql` by
default. It starts and disposes its own container; no developer database,
hard-coded host port, checked-in password or manually created role is needed.
CI runs this project in a dedicated required job and fails visibly when its
Docker-compatible runtime is unavailable. Ordinary solution unit tests remain
independent of containers; they do not silently skip an integration assertion.

Run the integration project directly on a Docker-compatible host:

```sh
dotnet test ./tests/Haby.PostgreSql.IntegrationTests/Haby.PostgreSql.IntegrationTests.csproj --artifacts-path ./.artifacts
```

The external mode requires `HABY_POSTGRESQL_EPHEMERAL_EXTERNAL=1`,
`HABY_POSTGRESQL_EPHEMERAL_CONNECTION` and
`HABY_POSTGRESQL_EPHEMERAL_CONTAINER`. Supplying only a connection string fails.
Use this mode only with the helper's disposable PostgreSQL container.

## Dependency review for Slice 12

The provider uses [Npgsql 10.0.3](https://www.nuget.org/packages/Npgsql/10.0.3)
under the PostgreSQL license. Its .NET 10 dependency is
`Microsoft.Extensions.Logging.Abstractions` (resolved as 10.0.0, MIT). The
separate test project uses [Testcontainers.PostgreSql 4.16.0](https://www.nuget.org/packages/Testcontainers.PostgreSql/)
under MIT; it depends on Testcontainers 4.16.0 (MIT). The resolved container
dependency tree includes Docker.DotNet.Enhanced and its Handler.Abstractions,
LegacyHttp, NativeHttp, NPipe, Unix and X509 packages (all 4.3.3, MIT),
SSH.NET 2026.0.0 (MIT), BouncyCastle.Cryptography 2.7.0 (MIT), and
SharpZipLib 1.4.2 (MIT). NuGet's resolved-package advisory check reported no
vulnerable package; the required PR dependency-review job checks licenses and
advisories again in CI. No WSLc library package is used.

## Test ownership and safety

- The integration fixture creates only uniquely named test databases in its
  disposable PostgreSQL instance and verifies existence through an independent
  connection or catalog query.
- The integration suite covers confirmed retry, a pre-existing database
  conflict, invalid names and visible failures with real Npgsql. The fast
  Application tests cover ambiguous post-dispatch outcomes through Haby's
  execution boundary without treating them as success.
- It never targets a maintainer's persistent PostgreSQL by default. A separate
  manual smoke-test mode requires an explicit opt-in and an isolated target.
- Npgsql is real in the provider integration test. Fast orchestration tests may
  fake only Haby's own execution interface.

## gRPC checkpoint (Slice 13)

The integration-test assembly contains a private `.proto`, generated client and
server, and an ephemeral Kestrel host bound to an OS-assigned loopback HTTP/2
port. The client sends the original UTF-8 envelope and calls Import,
Plan, CommitDesiredState and ExecuteCommittedGeneration
separately. The test queries `pg_database` through an independent Npgsql
connection before and after execution. The existing CI `postgresql-integration`
job and Windows WSLc helper run this same test project. No production server or
public gRPC contract is introduced.

The test host owns the administrative connection and exact in-memory Provider
configuration. Import, planning and desired-state commit execute no SQL.
Execution alone calls the PostgreSQL provisioner. The test verifies equivalent
import identity, commit and execution retries, invalid input without a revision
or database, and an existing-database conflict that leaves AppliedGeneration
unset. State disappears with the host.

Dependency review (new packages only):

| Package | Version | Purpose | License |
| --- | --- | --- | --- |
| `Grpc.AspNetCore.Server` | 2.84.0 | Private test RPC host | Apache-2.0 |
| `Grpc.Net.Client` | 2.84.0 | Real generated test client transport | Apache-2.0 |
| `Grpc.Tools` | 2.84.0 | Build-time protobuf and gRPC generation, private assets | Apache-2.0 |
| `Google.Protobuf` | 3.36.2 | Generated message serialization | BSD-3-Clause |

The resolved new runtime dependencies are `Grpc.Core.Api` and `Grpc.Net.Common`
2.84.0, both Apache-2.0. The ASP.NET Core shared framework supplies Kestrel;
no TestHost or extra container package is needed. CI dependency review remains
the advisory and license gate for the final package graph.

This test validates the accepted boundaries for one database Resource, not
durable operations, PostgreSQL-backed Haby state, authorization, stable public
APIs, generated credentials, SecretVersions, configuration publication,
deprovisioning or Kubernetes integration.

## Immutable manifest catalog (Slice 14)

The same separate integration project and disposable PostgreSQL runtime now
exercise the EF Core manifest catalog. Each catalog test creates a distinct
database inside the test-owned container. Tests apply the initial migration,
import through `ImportApplicationManifest`, dispose the first service provider,
then read through a fresh provider against the same database. They also check
database uniqueness, rollback on a failed revision insert, concurrent imports,
stored snapshot and warning failures, and startup migration failure. The
solution's `Haby.Persistence.PostgreSql.Tests` project checks snapshot codec
round-trip and corrupt input without PostgreSQL. The in-memory checkpoint host
remains a separate test boundary.

The runtime packages are `Microsoft.EntityFrameworkCore` 10.0.13 (MIT),
`Microsoft.EntityFrameworkCore.Relational` 10.0.13 (MIT), and
`Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.3 (PostgreSQL license) for catalog
persistence. `Microsoft.EntityFrameworkCore.Design` 10.0.13 (MIT) is a private
design-time dependency for migrations. The initial migration is checked in.
The existing Npgsql and Testcontainers packages are reused; no new container
or network transport dependency is introduced. See the catalog project's README
for startup migration, backup and snapshot compatibility requirements.

The shadow-preview integration test imports a revision, restarts the alpha host,
requests preview through the generated client, and independently checks that
the requested target database is absent. It also checks repeated preview,
typed failures, historical warnings and the absence of deployment or operation
tables in the catalog. It uses the same disposable PostgreSQL runtime.

The restore integration test stops its source host, runs the PostgreSQL image's
`pg_dump` and `pg_restore` utilities, restores into a separate empty database,
compares Application and revision counts plus migration IDs, then reads the
same immutable revision, warnings and hypothetical preview through a fresh
host. The archive exists only inside the disposable container and is removed
after the test. The operator procedure is in
[the shadow-pilot rehearsal](shadow-pilot-rehearsal.md).

The [active-pilot restore rehearsal](active-pilot-restore-rehearsal.md) extends
this real dump/restore proof to Pending, Dispatching, NeedsAttention, confirmed
success and manually assigned success. It compares complete read responses and
private content digests through independent contexts, resolves pinned secrets
internally, and verifies protected audit preservation. The fresh restored Host
must perform zero Provider reads/dispatches, including on assignment retry.
Its private container-only archive and utility-error redaction prevent protected
data from reaching artifacts; cleanup preserves an original test failure.

## Environment administration (issue #87)

The same disposable PostgreSQL suite exercises explicit create/get/list through
production Host composition and the generated alpha gRPC client. A synchronized
16-request race must produce exactly one Created outcome and one persisted
UUIDv7 identity; retries through the compatibility SecretStore helper and a
fresh Host must return that identity. Independent DbContexts verify persisted
metadata and zero rows in secret, Provider, deployment, planning and operation
tables. A direct duplicate insert still proves the database unique constraint.
Ordinal pagination is checked with more than 100 distinct names, maximum-length
names, sizes 1/2/50/100, exact boundaries, unknown continuation positions and
typed invalid cursor/page-size outcomes. Arrange, act and assert contexts are
separate; verification queries do not rely on tracked entities.

When `HABY_AOT_CLI_REQUIRED=1`, the suite also launches the published CLI against
the restarted Host for create retry, get/list, local context reads, text/JSON
output and expected rejections. Selecting a context with an absent Environment
must leave it absent. The existing Native AOT matrix also covers the new command
tree and continuation output through disposable loopback generated services.

## PostgreSQL execution boundary (issue #90)

`Haby.Application` owns durable operation keys/states, journal/query contracts,
the public executor and safe execution results. `Haby.PostgreSql` owns
`PostgreSqlDatabaseCreateInput`, `IPostgreSqlDatabaseCreateTarget`,
`PostgreSqlDatabaseAbsenceOutcome` and `PostgreSqlDatabaseCreateDispatchOutcome`.
The input retains the exact Environment, Provider instance, configuration revision,
implementation and database name. The adapter resolves the exact configuration's
SecretRef; execution and recovery never follow the current Provider alias.
The existing singleton executor commits the durable dispatch marker between the
absence read and SQL dispatch. ADR-025 recovery remains explicitly specialized.
No persistence schema or wire contract changes are needed for this source move.

Within this adapter, an existing database or a definitive duplicate response maps
to Conflict; a definitive PostgreSQL rejection maps to ServerRejected. Those
shared reasons remain general conflict/rejection categories. Under
[ADR-032](../adr/0032-dependent-operation-plans-and-exact-dispatch.md),
new adapter-local DatabaseNameInvalid and unsupported-shape failures map to
InputInvalid; broad pinned-input failures map to InputUnavailable. Definitive
versus transient classification, cancellation and dispatch ordering are unchanged.
HandlerUnavailable is a bounded request refusal from exact action dispatch, not a
persisted reason inferred from resolver failures. Missing Pending/Preparing support
leaves the journal and attempts unchanged. Terminal histories remain readable and
Dispatching still becomes NeedsAttention without Provider calls. The frozen graph node pins the adapter-owned `postgresql.database.create/v1alpha1` contract. Plan, Check and atomic Commit share
exact admission and adapter-owned validation; production still registers only the
database action. See the [implementation design](102-exact-action-admission.md) for
keys, ownership and the typed test-only queue boundary.

The graph revision replaces the earlier ResourceId + Create/reason compatibility
rehearsals with current-model checks under ADR-033. See
[issue 104 design](104-durable-operation-graph.md). `ExactActionAdmissionTests`
uses a typed counting queue action with three mandatory steps for one Resource
through actual Plan -> Check -> Commit -> execution, including ordinal dependencies,
stop-all, explicit resume, cancellation, failure, missing/restored support,
post-marker restart and uncertainty, direct-call refusal and concurrent calls.
Independent contexts verify partial/final AppliedGeneration, acceptance rollback
and atomic finalization rollback. Production still emits only database Create.

`GraphRecoveryRestoreTests` retains an uncertain real PostgreSQL database node
with an incomplete test sibling through real pg_dump/pg_restore. Manual assignment
refuses the multi-node graph before and after restore; no receipt, output, sibling
effect or aggregate completion is manufactured. Existing standalone Host/generated
RPC/published Native AOT CLI recovery scenarios retain immutable receipts and the
original Uncertain attempt without database output. `OperatorPairRecoveryTests`
uses the real production five-node Host and a real CREATE with lost confirmation
to prove inspection offers no assignment, direct assignment and transactional
journal calls refuse, and state/attempt/output/audit remain unchanged after restart.
Fresh-schema/model checks replace superseded upgrade/downgrade matrices. Startup
refuses unsupported catalogs safely and never resets persistent data.

## Generated credential slots (issue #108)

`GeneratedCredentialSlotTests` uses a queue-user Resource owner without Provider
registration or a database Resource. It verifies eight synchronized candidates,
exact reference and bytes after restart/lost responses, one immutable creation
audit, owner/profile isolation, invalid/missing/corrupt material refusal,
precommit rollback/cancellation and administrative/Provider isolation. The
current-build real dump/restore test repeats the same slot after restore and
checks unchanged material and audit. Fast guard tests remain infrastructure-free.
The [internal contract](108-generated-credential-slots.md) describes typed scope,
commit cancellation, retained unused material and the fresh-catalog requirement.

## Protected Import replay denials

The additive Import test's `replay-negatives` case prepares one real catalog
and authenticated public Host. Four separate requests then omit a group, omit
a member, omit the requested Reference, or alter a retained binding. Each
uses newly constructed protected inputs, must refuse, and independently
checks the exact saved Plan, credentials, generations and operation state,
plus the unchanged imported database and login. The success, partial and
competing Commit cases still prepare independent catalogs.

| Prior discovery case | Replacement case |
| --- | --- |
| `omit-group` `adab20dda8f4d89ed24b49f3b4e55a4c0495403cc6f315f8b43cb9dfb80c5afb` | `2d6ba2b9d8c0d03b9a06208bc878255d031e906db2bcb7872e984becc7d27e95` |
| `omit-member` `2a97ec7acb93fbb8f69afb2ef43866ba52ecb715167ef3f1a06855eafd68da12` | `2d6ba2b9d8c0d03b9a06208bc878255d031e906db2bcb7872e984becc7d27e95` |
| `omit-reference` `cfd0852f8550b3d917c85604e40d919bacb7dc789d540c5278e8a9ccee450838` | `2d6ba2b9d8c0d03b9a06208bc878255d031e906db2bcb7872e984becc7d27e95` |
| `extra-retained` `84eeb1b79e62da1be4250c7227da4828a961a11ebf7b814dfa863757aa6f3f85` | `2d6ba2b9d8c0d03b9a06208bc878255d031e906db2bcb7872e984becc7d27e95` |

## UPDATE recipient retirement

The configured `multiple-old-pods` case keeps the previous generation Applied
and retirement blocked as old recipients drop from two to one. It verifies
retirement and Applied once the last recipient is gone, including stable proofs
on repeated Wait and no second Workload write. It covers the earlier
`old-pod` case `dd47583b5c6f0688b47c1165a10c79ce758c437efefd230789e2ac8f4035af91`
under retained case `5a35610fcc954f54b9883bed554cccb9b40a1e12d2c1a1cc17204353d2afd40c`.
Readiness, concurrent Wait, cancellation, revocation and interrupted-retirement
cases retain their independent databases and fault boundaries.
