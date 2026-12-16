# Pull local development configuration

`habydev pull` downloads configuration from the current Applied generation to
local JSON files. Start the service normally after the pull. Local edits last
until the next pull.

**Every successful pull replaces all selected files in full.** Commit only the
mapping and ignore rules. Application credentials can appear in the downloaded
files.

## Administrator

Issue a grant only for an Environment where the recipient may read every
Application's deliverable configuration, including application secrets. The
grant has one permission, `ConfigurationDeveloperRead`, and has a UTC expiry.
Apply the current Host catalog migrations before issuing a grant.

```text
habyctl developer access create development --expires-at 2027-01-15T12:00:00Z --token-output-file /private/development.token
habyctl developer access revoke 018f4567-89ab-7cde-8123-456789abcdef
```

Keep the output file private and outside Git. Transfer the credential through
your protected channel and give the recipient the Environment name and HTTPS
endpoint separately. The command prints a grant ID for revocation. Revocation
and expiry stop subsequent access. Handle downloaded copies and rotation of
disclosed application credentials separately.

An Applied generation must have saved configuration documents. Workload
execution can prepare them as part of publication. For a configuration-only
Application, use the existing operator `configuration materialize` workflow.
The developer pull reads those artifacts and never prepares new documents.

## Developer

Install the tool for Windows x64 or Linux x64 and create `~/.haby/dev.yaml`.
Use an HTTPS endpoint trusted on your machine. The token path is relative to
the directory containing `dev.yaml`, unless given as an absolute path.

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

Use separate instances for different credentials. Enter the token at the
hidden prompt or use `habydev login --stdin --context sandbox` with protected
standard input. Logout removes the local token. The administrator revokes
server access separately.

Commit one `.haby/development.json` at the Git root. Use the manifest's
Application and Component IDs. Each directory is relative to the worktree root
and each mapped file is relative to that Component's directory.

```json
{
  "application": "events",
  "components": {
    "main": { "directory": "src/Coordinator" },
    "runner": { "directory": "src/Runner" },
    "compiler": {
      "directory": "src/Compiler",
      "documents": {
        "settings": "appsettings.Development.json",
        "logging": "logging.Development.json"
      }
    }
  }
}
```

Without a document map, Haby writes `settings` to
`appsettings.Development.json`. An explicit map replaces that default.
Component directories must exist. Ignore every destination before the first
pull, for example `**/appsettings.Development.json` and
`/src/Compiler/logging.Development.json`. Tracked destinations and filesystem
aliases are refused. On Windows, use the actual directory and file spelling.

```text
dotnet tool install --global Haby.Developer
habydev login --context sandbox
habydev pull
habydev pull --component runner
habydev pull --all --context sandbox
habydev pull events --component runner --document settings --output src/Runner/appsettings.Development.json
habydev logout --context sandbox
```

From the root, pull selects all mapped Components. From a nested directory it
selects the one Component that contains that directory. Use `--component` or
`--all` when the location does not identify one Component. The explicit
single-document form works without a map and uses a worktree-relative output.
When retrieval fails, previous files remain intact. A filesystem error during
replacement reports the failing path and how many files were already replaced.

## Coding agents

Use the repository map and the developer's existing context. Select only the
requested Components, and pull again only when asked to refresh local files.
Inspect exit status and reported paths without printing configuration or
credentials. Treat the downloaded files as confidential inputs.
