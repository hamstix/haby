# Scoped Profile assignment administration

Issue #136 implements [ADR-039](../adr/0039-scoped-profile-assignment-administration.md)
through the internal alpha gRPC Host and Native AOT `habyctl`. Use the existing
[isolated Host setup](alpha-operator-local.md) and [Profile import commands](134-profile-operator-path.md).
The trusted administrator consents to distributing every declared secret to the
receiving scope, including future inheriting Components. Assignment stores only
references; it does not look up named secrets or read material.

## Operator path

Create the Environment and import every exact Profile revision referenced by Use.
An Application target requires an imported Application, with no deployment.
Component apply additionally requires an explicit accepted ApplicationVersion
containing that Component. Import order and version ordering never select it.

Use the [Environment example](../examples/configuration-profiles/environment-assignment.json).
[Component replacement](../examples/configuration-profiles/component-assignment.json)
and [empty Application inheritance](../examples/configuration-profiles/inherit-assignment.json)
are also available. Alternatively save this portable declaration as `component.json`:

```json
{
  "apiVersion": "haby.dev/v1alpha1",
  "kind": "ConfigurationProfileAssignment",
  "spec": {
    "target": { "kind": "component", "applicationId": "processor-service", "componentRef": "api" },
    "decisions": [
      { "kind": "use", "profileRef": { "profileId": "serilog-defaults", "revision": 4 } },
      { "kind": "disable", "profileId": "optional-telemetry" }
    ]
  }
}
```

```powershell
habyctl profile assignment validate component.json
habyctl profile assignment apply component.json --environment production --application-version 2.4.0 -o json
habyctl profile assignment get --environment production --application processor-service --component api -o json
habyctl profile assignment get --environment production --application processor-service
habyctl profile assignment get --environment production
```

`--config`/`--context` select the registry and default Environment, with
`--environment` overriding the context Environment. Validate checks only portable
JSON without storage/reference lookups. Apply takes its target from JSON; get
uses explicit options. `--component` requires `--application`. ApplicationVersion
is required only for Component apply and rejected for other apply targets. Get
requires no version, including when later revisions omit the Component.

Apply replaces all local decisions, at most 64 unique ProfileIds, independent of
order. Use requires an exact readable Profile revision; Disable may name an absent
ID. Omission inherits. Use replaces the inherited whole Profile revision; Disable
suppresses it. Set `decisions` to `[]` to restore inheritance. This retains a
persisted empty record with its token/audit. There is no delete API.

## Selecting a named variant

A portable `use` decision can specify
`"profileRef":{"profileId":"logging","variant":"debug"}`. Haby resolves it
when the assignment is applied and stores both the exact immutable revision
and the variant name. Add `revision` to the same object to require an exact
revision of that variant. A mismatched revision or unknown name is refused.
Two choices for the same Profile are invalid at one scope.

To replace all local decisions with one variant from the CLI, supply an
explicit precondition:

```powershell
habyctl profile assignment apply --application orders --profile logging --variant debug --if-match <concurrency-token>
```

Use a declaration file to replace the entire scope with several decisions at
once. `profile assignment get` includes the selected name, exact revision and
whether a newer revision of that variant is available. To take newer content,
select the variant again explicitly. Plans and execution continue to use their
exact Profile pins. The existing top-level replacement, override and disable
semantics still apply.

## Editing one local decision

Select the Environment in the current context. Use `--application orders`
for the Application or add `--component api` to edit only that Component.
Component edits require `--application-version` for the same version check as
file apply. Leave both scope flags out to edit the Environment assignment.

```powershell
# Start with normal at Environment scope. Both files declare Profile ID serilog.
habyctl profile import serilog-normal.json
habyctl profile import serilog-debug.json
habyctl profile use serilog normal
habyctl profile variants serilog

# Inspect and preview before selecting debug for orders.
habyctl profile effective --application orders
habyctl profile preview serilog debug --application orders
habyctl profile use serilog debug --application orders
habyctl profile assignment get --application orders
habyctl reconfigure orders

# Restore inheritance when the previous choice was inherited.
habyctl profile inherit serilog --application orders
habyctl reconfigure orders -o json
```

The assignment edit updates the desired inputs. `habyctl reconfigure orders`
uses the installed Applied manifest and ordinary Plan, Commit and generation
commands in the selected Environment. Review `profile effective` or
`profile preview` before applying. Reconfigure reports an existing pending
generation so you can inspect its progress using the ordinary generation
commands.

Use the read-only impact preview to select deployed Applications before rollout:

```sh
habyctl reconfigure --all --preview
habyctl reconfigure orders shipping --preview
habyctl reconfigure --provider database.primary --preview
habyctl reconfigure --profile serilog --preview -o json
```

The preview compares confirmed installed inputs with current selections in the
selected Environment. It reports affected Components, documents and Workloads
where known, including the winning Profile scope. `Current` means no known
change, `Refresh` records changed inputs without a known restart, and `Restart`
identifies changed documents consumed by a Workload. `Pending` refers to an
existing accepted generation, `Blocked` to unavailable or incompatible inputs,
and `Unknown` identifies a comparison needing ordinary verification. Preview
never creates a Plan, observes external Resources or changes desired state.
Provider connection changes still require ordinary Plan and Commit verification
of the exact physical target. Apply an explicit selection with either names,
`--provider`, `--profile` or `--all`:

```sh
habyctl reconfigure orders shipping
habyctl reconfigure --provider database.primary
habyctl reconfigure --profile serilog -o json
```

The CLI keeps the selected installed generations and current configuration
expectations in memory. It applies ordinary Plans independently, waits for
confirmed Applied owner generations before planning their selected consumers,
and continues unrelated Applications if another fails. An unmet owner outside
the selection is reported without adding it to the update. A changed input is
stale rather than silently selecting a new target. The output shows each
Application's intended action and result, including partial success; an
outstanding result causes a nonzero exit. Re-run the explicit selection to
continue outstanding work. Current Applications are left unchanged, and an
unfinished generation advances only when ordinary persisted progress proves a
safe next stage. Uncertain effects require inspection. Protected imported-login
replacement remains an explicit single-Application command.

Changed effective documents are published before Workload rollout. Existing
Deployment UIDs and authorized delivery to unchanged Pods are preserved.
Unchanged effective documents keep their publication, including when a new
assignment pin requires recording a generation without patching Workloads.
Obsolete publication is retired after the affected rollout reaches readiness
and old recipients have left. Configuration-only Applications complete
through Execute. An exact unchanged Plan retains the installed generation.

Reconfigure reports one stable text or JSON result with the Application,
status, affected Workloads and known Plan or deployment identifiers. After an
interrupted or unavailable response, use those identifiers to inspect the
ordinary Plan and generation state before deciding how to continue.

`profile effective` shows the exact Applied and desired Profile pins
alongside current assignments for each Component. `profile preview` also shows a hypothetical
local edit. Add `--component api` to preview a Component override, or use
`--disable` or `--inherit` in place of a variant. A pending generation or
missing Applied baseline is explicit. The report labels the manifest used for
Current and Proposed. It uses the Applied manifest when available, or the
desired manifest before first Apply. A Component outside that manifest has
no Current or Proposed result. Current changes compare with Applied.
Proposed changes compare with the current assignment calculation.

The report includes Profile names, revisions, winning and shadowed scopes,
affected document IDs and diagnostic codes. It contains no configuration
values. An unresolved check requires normal planning or fresh observation.
For example, the report can identify a changed document while Workload use
and rollout remain unknown.
Neither command writes assignments, creates a Plan or contacts an external
Resource.

Each edit reads the exact local scope and replaces it conditionally. Unrelated
Profiles keep their exact pins, and other scopes keep their decisions.
`disable` suppresses the Profile. `inherit` removes only its local decision and
follows whatever the parent selects now. A successful edit reports the previous
local choice. If it was explicit, restore the exact pinned revision or
suppression at the same scope:

```powershell
habyctl profile use serilog normal --revision 3 --application orders
habyctl profile disable serilog --application orders
```

For an unnamed historical choice, omit the variant and keep `--revision`.
JSON reports the previous choice as `data.previous`. A `conflict` requires
readback and reconciliation before another edit. After a lost response, use
`profile assignment get` at the same scope to check the current decision.

## Concurrency and uncertain outcomes

Default apply asks the server to validate the portable declaration, reads exact
local state, then sends ExpectedAbsence or its returned concurrency token. To use
an already inspected precondition explicitly:

```powershell
habyctl profile assignment apply component.json --environment production --application-version 2.4.0 --if-absent
habyctl profile assignment apply component.json --environment production --application-version 2.4.0 --if-match <concurrency-token>
```

The flags are mutually exclusive and bypass the Get used to acquire a
precondition. File apply first uses server-side portable validation to obtain
its authoritative target. Accepted replies must match that target and Environment
before any output, including with explicit flags. The server still performs all
authoritative checks. A matching token with equal decisions returns `unchanged`,
retaining token, actor, UTC time and checked revision.
A real replacement returns `updated` with a fresh token and last-change audit.
Initial acceptance returns `created`, including an empty declaration. ExpectedAbsence
against an existing row and any stale token return `conflict`, even for equal content.
There is no automatic conflict retry. Inspect and deliberately reconcile conflicts.

Cancellation or a lost response does not prove rollback. Read the exact scope and
compare decisions. Equality proves current state, not which request wrote it or
an original request receipt. Do not blindly resubmit. The store checks cancellation
before commit, then waits for commit confirmation without caller cancellation;
confirmed outcomes are preserved. Full request receipts/history are deferred.

Get returns `found` with local target/decisions, stable Environment record identity,
opaque token and last-change audit, or `notFound` for absent local state. Component
audit includes the exact ManifestRevisionRef checked on the last actual change.
A different valid validation version on Unchanged does not rewrite that audit.
Missing Environment/Application/version/Component/Profile references and invalid
context are distinct typed refusals. Corrupt, unsupported or unavailable storage
fails safely as infrastructure failure, never absence, empty success or repair.

Text/JSON use existing exits: 0 success, 1 expected refusal/conflict/absence,
2 usage/configuration/file failure, 3 transport/server failure. JSON results are
one format-version-1 stdout envelope; usage/transport failures use stderr.
Reply validation completes before output. Source bytes retain BOM, which the
server rejects. Existing file/message/depth limits apply. Results and diagnostics
contain no Profile values/options/templates, secret selectors, snapshots or material.

## Persistence and evidence

`configuration_profile_assignments` has a unique composite scope key using the
stable Environment record ID and exact logical target. Strict internal snapshot
format/model 1 stores normalized decisions. EF concurrency-token predicates and
transactions enforce full-set compare-and-swap, including an atomic check for
Unchanged. A same-token no-op update serializes that check without changing audit.
Only the named unique-key violation and EF concurrency failures become conflicts;
other failures propagate to the safe Host boundary. No functions/triggers or
Provider-specific fields are added. The additive migration upgrades current main
ending in `20261105151707_PersistConfigurationProfileRevisions`; no reset is required.
Startup never deletes persistent data. Use matching alpha Host/CLI builds.

Tests exercise generated client -> actual Host -> Application -> disposable
PostgreSQL for all three targets, out-of-order exact versions, stable Unchanged
audit, reference refusal, missing secrets without secret reads, restart and real
`pg_dump`/`pg_restore`. Synchronized store tests cover insertion/update races,
precondition-before-equality, a paused Unchanged contender losing to a committed
changed writer, non-recycled tokens, empty state and cancellation/
lost commit responses with independent contexts. Persisted decisions and exact
Profile reads feed the existing expander and two synthetic output families through
the real composer. These are test families, not another production Provider.
Published CLI tests exercise text/JSON, context override, versions, preconditions,
conflict, BOM, exits and no automatic retry. The required Windows/Linux AOT jobs
include assignment command checks; PostgreSQL CI runs the native binary against
the actual Host. Run CONTRIBUTING's solution validation, EF pending-model check
and the complete disposable PostgreSQL suite; Windows can use the WSLc helper.

Planning snapshots/fingerprints are integrated by [issue #142](142-frozen-profile-planning.md).
Rollout/generation mutation, effective preview,
rendering, materialization, secret resolution/delivery/authorization, selectors,
list/delete/history/receipts remain separate work. Exact Profile get now returns
normalized declaration content in JSON under issue #138; assignment replies do not.
Secret-bearing effective expansion still refuses with
`profile.secret-projections.unsupported` and null layouts. Assignment does not
verify cross-Profile document/slot/path compatibility or execute Provider effects.
