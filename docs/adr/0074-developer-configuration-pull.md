# ADR-074: Pull Applied configuration for local development

- Status: Accepted, implementation pending
- Date: 2026-12-16
- Tracking: [#408](https://github.com/hamstix/haby/issues/408)
- Order: after [Provider isolation](0075-provider-isolation.md) (#410), before installation-wide secret protection (#386) and Reference retirement (#301)

## Decision

Ship `habydev` as a small Native AOT .NET Tool (`Haby.Developer`).
Support Windows x64 and Linux x64 first. A developer or coding agent explicitly
pulls a snapshot, edits the local files and starts the service normally. The
service needs no Haby client or credentials. Local edits last until the next pull.

This implements the separate developer identity anticipated by
[ADR-012](0012-runtime-identity-authentication.md) without a session protocol.
Keep [ADR-042](0042-authorized-configuration-delivery.md) runtime grants and
the redacted `habyctl` configuration reads unchanged. Reuse the Host and its
delivery pipeline. Do not introduce a new server, renderer, startup hook,
watcher, UI, JSON merge, network address translation or fallback to Consul.

## Two files, two owners

**Developer machine.** Use `~/.haby/dev.yaml` in the user's home directory,
independent of the working directory. Reuse the named instance and context
conventions of `habyctl`. Keep developer credentials separate from operator
credentials. The following example illustrates the local file shape.

```yaml
formatVersion: 1
currentContext: sandbox
instances:
  lab:
    endpoint: https://registry.example.invalid
    tokenFile: tokens/lab-development
contexts:
  sandbox:
    instance: lab
    environmentId: development
```

Resolve relative token paths from the user configuration directory. Store
tokens in user-private files outside source control. Use distinct instance
entries when the same endpoint needs different credentials. Never accept
endpoint, token, token path or context overrides from repository content.

**Repository.** Commit one `.haby/development.json` at the Git root. It names
the Application once. Component keys are manifest IDs. Directories are
relative to the repository root. Document file names are relative to the
Component directory.

```json
{
  "application": "events",
  "components": {
    "main": { "directory": "src/Events.Coordinator" },
    "runner": { "directory": "src/Events.Runner" },
    "compiler": {
      "directory": "src/Events.Compiler",
      "documents": {
        "settings": "appsettings.Development.json",
        "logging": "logging.Development.json"
      }
    }
  }
}
```

Omitting `documents` means exactly `settings` → `appsettings.Development.json`.
An explicit map replaces that default. The project owns the mapping. Haby
does not infer it from project names, solution files or package metadata.

## Developer workflow

The following commands describe the target CLI.

```text
dotnet tool install --global Haby.Developer
habydev login --context sandbox
habydev pull
habydev pull --component runner
habydev pull --all --context sandbox
habydev logout --context sandbox
```

- Login selects a named context and accepts the developer token through
  protected input, never a command-line secret. Logout removes the local
  credential for that context. Server-side revocation is independent.
- Pull uses the selected context unless explicitly overridden. Fail on
  missing context or mapping. Search upward only within the current Git
  worktree. At its root pull all mapped Components. Within a Component
  directory or its descendants pull that Component only. For an ambiguous
  or unmatched subdirectory require `--component` or `--all`.
- Those selectors are mutually exclusive. Explicit selection overrides
  location. Also support an explicit single document without a mapping,
  still subject to the same Git and destination checks, for example
  `habydev pull events --component runner --document settings --output src/Events.Runner/appsettings.Development.json`.
  Here the output is relative to the worktree root.
- A successful pull always replaces the selected files in full. There is
  no `--force`, `--dry-run`, interactive overwrite prompt or backup. Agents
  should avoid refreshing a developer's existing edits unless requested.

## Host authorization and delivery

An administrator explicitly issues, expires or revokes a developer token
through `habyctl`. Give it one permission, `ConfigurationDeveloperRead`, for
one Environment. No Environment grants it by default. Use only where access
to **all Applications' deliverable documents and their application secrets**
in that Environment is appropriate. Local Development mode grants nothing.
The credential cannot administer Haby, deploy, read arbitrary secrets,
assume a Pod identity or mint other credentials.

The Host authenticates this credential separately. Resolve requested names
against one current Applied generation of the Application. Use its existing
exact document revisions and frozen values, including parameters, Profile
values, Resource outputs and authorized exports. Never select a pending,
historical or client-chosen generation. Fail if there is no Applied result
or a requested document is unavailable. Do not implicitly materialize,
execute a Provider action or fall back to another generation.

Reuse current document, association, Provider and secret-use checks before
resolving confidential material. A developer token replaces neither shared
delivery authorization nor revocation checks. Return complete JSON only to
the authorized client. A pull must not mix generations. If the selection
changes during separate reads, fail before replacing any file. Keep audit
metadata for the developer identity, target, generation and outcome only.
Revocation prevents subsequent access. It cannot recall downloaded files or
rotate credentials already disclosed.

## Local file safety

1. Before retrieving any document, check **all** selected paths using Git
   in the actual worktree. Every destination must be ignored and untracked,
   even when it does not yet exist. Reject tracked files even if an ignore
   pattern also matches. Fail if Git or the worktree cannot be verified.
   Report the offending path and suggested ignore rule. No bypass flag.
2. Reject absolute or escaping paths, symlink or junction escapes, duplicate
   destinations and writes into Git metadata. Never use an existing file as
   a writable handle through an alias. Validate paths again before replacing.
3. Fetch and validate all selected documents before touching existing files.
   On download or authorization failure leave all previous files intact.
   Use private temporary files beside their destinations, atomic replacement
   per file and cleanup on failure. Report partial filesystem failures by
   path. Cross-file transactions are out of scope.
4. Print only safe status, identity, generation and path information. Never
   print document contents, secret values or tokens, even on errors or in
   verbose logs. Do not offer a stdout document mode.

## Acceptance

- Exercise a real public Host pull for three Components. Verify typed values
  and confidential delivery, unchanged local startup, selection of the next
  Applied generation and denial after expiry, revocation or wrong scope.
- Test root, nested and explicit selection, multiple documents, local edits
  overwritten, tracked and non-ignored files, path escapes, ambiguous maps,
  failed retrieval and sanitized output with focused tests.
- Pack and install the Native AOT tool on Windows and Linux. Verify the
  installed binary with a disposable Git worktree. Publish operator,
  developer and coding-agent instructions with the overwrite warning.
