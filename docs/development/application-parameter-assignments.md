# Application parameter assignments

Import an Application manifest before setting parameters. The selected
Application version supplies the exact definitions and Component names used for
validation. Assignments belong to the selected Environment and Application,
and may target one Component. They continue to exist across manifest versions.

Use an authenticated operator context. Select a different Environment with
`--environment`. List the settings and their origins, or get all layers for
one parameter. Use `-o json` for machine-readable values, layers, the current
assignment token and the last-change audit.

```powershell
habyctl parameter list --application example --application-version 1 -o json
habyctl parameter get timeout --application example --application-version 1 --component worker -o json
```

A write uses one explicit precondition. Use `--if-absent` for the first write to
an Environment and Application. After that, obtain the current
`assignment.concurrencyToken` with list or get and pass it to `--if-match`.
The token covers all Application and Component assignments in that
Environment and Application. Concurrent changes to different Components in
the same Application can conflict. Read the current settings before applying
a new change. The CLI issues each write once. After a lost response, inspect
the current token and settings before deciding whether to submit again.

For set, the JSON file contains a single literal value such as `120`.
An object value replaces the entire previous object. Use reset to remove a
stored assignment, including an obsolete key or a key in a removed Component.

```powershell
habyctl parameter set timeout value.json --application example --application-version 1 --if-absent
habyctl parameter reset timeout --application example --application-version 2 --component worker --if-match $token
```

An apply file can change Application and Component assignments together.
Omitted keys keep their previous values. A malformed or incompatible value
rejects the whole write. Use a separate explicit reset to remove a key.
Literal strings and objects remain data.

```json
{
  "parameters": { "timeout": 120, "batch": { "Size": 500 } },
  "components": { "worker": { "parameters": { "timeout": 600 } } }
}
```

```powershell
habyctl parameter apply settings.json --application example --application-version 1 --if-match $token
```

The Host records only explicit assignments with the imported revision, actor,
time and new token for each accepted change. List and get resolve the selected
manifest defaults and pending overrides, including incompatible and obsolete
values. Assignment administration leaves accepted generations and delivered
configuration intact. Plan capture and document projection are subsequent
ADR-070 slices. Apply the catalog migration to create the assignment table.
