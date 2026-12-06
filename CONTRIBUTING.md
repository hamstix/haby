# Contributing to Haby

Thank you for helping improve Haby. This guide describes the development workflow for maintainers, occasional contributors and first-time contributors.

## Before you start

- Read [ROADMAP.md](ROADMAP.md) before starting architectural or cross-cutting work.
- Search existing issues and pull requests before opening a duplicate.
- Open an issue before implementing a breaking API, storage or plugin-contract change.
- Keep the public repository product-neutral. Product-specific integrations belong in downstream plugins or distributions.
- Never commit credentials, tokens, connection strings containing secrets or production configuration.

Haby is being modernized incrementally. A pull request should complete one coherent step without mixing unrelated modernization work.

## Branching model

Haby follows GitHub Flow. The default branch must remain buildable and potentially releasable. There is no long-lived `develop` branch.

Create a short-lived branch from the current default branch. Use lowercase names with a type and a concise kebab-case description:

```text
docs/oss-revival-roadmap
chore/m0-reproducible-baseline
build/dotnet-10-migration
fix/42-scope-variable-deletion
feat/57-plugin-manifest
refactor/remove-private-dependencies
codex/docs-ci-routing
codex/feat-252-image-update-planning
codex/fix-123-retry-boundary
codex/ci-253-docs-only-routing
```

Recommended branch types:

- `feat/` for user-visible capabilities;
- `fix/` for defects;
- `refactor/` for behavior-preserving restructuring;
- `test/` for test-only changes;
- `build/` for SDK, dependency and build-system changes;
- `ci/` for automation;
- `docs/` for documentation;
- `chore/` for repository maintenance that fits no narrower type.

Do not create milestone-sized branches such as `develop`, `rewrite` or `oss-revival`.
Coding-agent branches conventionally use `codex/docs-<topic>`,
`codex/feat-<issue>-<topic>`, `codex/fix-<issue>-<topic>` or
`codex/ci-<issue>-<topic>`. Branch spelling never authorizes skipping checks.

## Development workflow

Maintainers coordinating coding agents should also follow the
[agent-assisted development workflow](docs/development/agent-coding-workflow.md).
It defines slice readiness, branch ownership, independent review, pull-request
gates and the initial M2.1 execution wave.

1. Synchronize the default branch and create a topic branch.
2. Reproduce the current behavior before editing it.
3. For a defect, add a focused failing test before changing production code.
4. Implement the smallest coherent change that satisfies the issue. Consider the cost of the normal execution path as described in [ADR-069](docs/adr/0069-simple-designs-and-execution-cost.md).
5. Run the relevant focused tests while iterating.
6. Run the full applicable validation before opening the pull request.
7. Open a draft pull request early when design feedback would reduce rework.
8. Update documentation when behavior, public contracts or operator procedures change.

Do not hide baseline failures. Clearly distinguish existing failures, environment restrictions and failures introduced by the change.

## Build and validation

Use the .NET 10 SDK selected by `global.json`. The solution contains the current
Domain, Manifest, Application and PostgreSQL projects and their fast tests. It
does not contain an installable server or UI. Run the solution-level workflow:

```powershell
$env:HABY_TEST_SOURCE_ROOT = (Get-Location).Path
dotnet restore .\HamstixHaby.slnx
dotnet build .\HamstixHaby.slnx --no-restore
dotnet test .\HamstixHaby.slnx --no-build
dotnet format .\HamstixHaby.slnx --verify-no-changes --severity warn
git diff --check
```

Architecture/source tests require that explicit absolute checkout root. In bash,
use `export HABY_TEST_SOURCE_ROOT="$PWD"`. Data-only schema/corpus tests read copied
test assets instead of searching output ancestors. See the
[suite/gate and qualification guide](docs/development/197-suite-routing.md) for
`full`/`functional`/`infrastructure-qualification`, Host group limits, complete
accounting and the Windows-to-hosted workflow. After installed #337 transition, individual-PR Build and trusted Merge qualification
never execute or require the PostgreSQL integration job: no smoke, targeted or
shared/sensitive/unknown fallback. Both published Native AOT targets and all other
applicable non-PostgreSQL contours remain required. Full PostgreSQL runs nightly,
at declared large-block completion and before release/installation on the exact
candidate SHA/tree. Local focused PostgreSQL is optional diagnostic evidence.
Until deployment, existing installed controls remain authoritative; preserve all
failed/cancelled evidence and do not bypass settings.
See [selection and transition](docs/development/297-nightly-postgresql.md). The accepted #253 exception routes proven ordinary documentation through
mandatory lightweight `validate`: routing controls, added whitespace checks and
practical local Markdown link validation, without SDK setup or solution execution.
The explicit allowlist is root `README.md`, `ROADMAP.md`, `CONTRIBUTING.md`,
`AGENTS.md` and `docs/**/*.md`, excluding example/schema/fixture subtrees and any
functional inputs. Complete PR and push ranges determine routing; branch names
do not. Failed or incomplete classification fails `validate`. See the
[routing policy and evidence limits](docs/development/197-suite-routing.md#documentation-only-build-routing).

Run narrower project or filtered tests first when that gives faster feedback, but do not substitute them for applicable solution validation in the final report.

Linux CI runs `scripts/ensure-native-aot-prerequisites.sh` before Native AOT publication.
It compiles, links with bfd and zlib, and executes a temporary C probe using the
installed clang. Only a failed probe triggers a bounded apt installation and a
mandatory second probe. The resolved compiler path and bfd selection are passed
explicitly to `dotnet publish`; verbose probe output records the selected linker.
This avoids unnecessary package-mirror access on provisioned runners. It does not
replace warnings-as-errors publication, published-binary tests or measured PostgreSQL
tests. `scripts/test-native-aot-prerequisites.sh` checks fallback/failure propagation
with isolated fake tools; CI and an actual local Linux probe provide real-tool evidence.

When hosted runners are unavailable under the approved temporary P3 protocol,
follow the [local validation runbook](docs/development/local-validation.md). It
requires exact-source Windows/Linux evidence and preserves all applicable gates.

Integration tests that need external infrastructure must be explicitly identifiable and documented. Unit tests must not silently depend on a developer's PostgreSQL, Kubernetes, RabbitMQ or other local service.
The separate PostgreSQL integration suite and its runtime requirements are
described in [the PostgreSQL integration-test guide](docs/development/postgresql-integration-tests.md).
The primary full gate is the [hosted Linux Docker entrypoint](docs/development/193-hosted-postgresql-entrypoint.md).
Windows contributors can inspect its Actions job/artifacts without running a duplicate full PostgreSQL suite locally; Windows-specific and published Native AOT checks remain required.
Follow the [fixture isolation and resource-group guide](docs/development/195-postgresql-isolation.md): only audited catalog-only classes share a server, every catalog case owns its database, and Docker fixture concurrency defaults to four bounded collection lanes/groups.

For tests that exercise persisted EF Core behavior, use separate `DbContext` instances for arranging data, invoking the system under test and verifying the result. Dispose each context before opening the next one, and prefer `AsNoTracking()` for verification queries when tracking behavior is not under test. This prevents the change tracker, identity map and navigation fix-up from hiding query or persistence defects. A test may intentionally share a context only when the unit-of-work or tracking behavior itself is the subject of the test; make that intent explicit in the test name or setup.

## Code and architecture expectations

**Keep it simple.** Choose the simplest design that meets the accepted requirements
and reuse existing paths. Add abstractions, persisted models or modes only when a
demonstrated need calls for them. Preserve security, data integrity and the safety
of external effects.

- Keep domain and application logic independent from hosting, persistence, UI and plugin implementations.
- Do not introduce Provider-specific tables, columns, enums or branches in shared APIs or the catalog model. Shared entities use typed generic fields; adapters own specific configuration and its interpretation. Opaque reservation namespaces/values use the common persistence boundary. Do not redesign the catalog as EAV or arbitrary JSON to hide Provider-specific structure.
- Prefer explicit contracts and dependency injection over global state or runtime service location.
- Preserve cancellation tokens through I/O and long-running operations.
- Provisioning operations must be designed for idempotency and safe retries.
- Do not log secrets or return them in diagnostic error details.
- Validate externally supplied templates and configuration before applying side effects.
- Avoid unrelated formatting, renaming or dependency updates in a focused pull request.
- Add public documentation for public APIs and plugin extension points.
- Write source code, public documentation, issue titles, pull-request titles and commit messages in English.

## Commits

Use Conventional Commit subjects in English:

```text
docs: add OSS revival roadmap
build: establish reproducible .NET 10 baseline
test: cover configuration variable isolation
fix: scope variable deletion to configuration unit
feat: add plugin manifest contract
```

Keep local commits reviewable, but do not spend time manufacturing a perfect branch history. Pull requests are squash-merged, so the pull-request title becomes the permanent commit subject on the default branch.

Do not combine unrelated changes into one commit merely because they were developed in the same session.

## Pull requests

Each pull request should describe:

- the problem and why it matters;
- the chosen solution and important trade-offs;
- tests and validation performed;
- known limitations or follow-up work;
- compatibility or migration impact;
- the linked issue, using `Closes #123` when appropriate.

Use a Conventional Commit title. Keep the pull request limited to one reviewable outcome. Architectural changes should include or reference an Architecture Decision Record before broad implementation begins.

Maintainers use squash merge to keep the default branch linear. Do not force-push after review has started unless rebasing or removing sensitive data makes it necessary; notify reviewers when previously reviewed commits change materially.

## Documentation and decisions

During active development, [ADR-033](docs/adr/0033-development-compatibility-and-catalog-resets.md)
allows coordinated breaking schema/API/Provider changes and reset-required
catalogs. Do not add legacy adapters or historical migration tests solely for
intermediate alpha builds. Document reset requirements and keep current-build
restart, retry, recovery and backup/restore guarantees. Never silently reset a
persistent catalog or assume resetting Haby removes external resources.

User and contributor documentation belongs in Markdown files in the repository. Significant architectural decisions should be captured in `docs/adr/` once that directory is introduced.

Documentation should explain current behavior, not only intended behavior. Planned features belong in [ROADMAP.md](ROADMAP.md).

## Dependency and UI policy

- Prefer actively maintained dependencies with permissive licenses suitable for open-source and commercial downstream use.
- Record a dependency's purpose; avoid overlapping libraries that solve the same problem.
- Use MudBlazor for generic administration UI components once the UI milestone begins.
- Build local UI components only for recurring Haby domain semantics, not as wrappers around every library primitive.
- Keep product-specific client compatibility and private integrations outside this repository.

## Licensing

By contributing, you agree that your contribution is provided under the repository's Apache License 2.0. Add third-party code only when its license is compatible and preserve any required notices.
