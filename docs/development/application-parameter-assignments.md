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
values. The last applicable layer wins: Application default, Component
default, operator Application assignment, then operator Component assignment.
After resetting a Component assignment, list or get the parameter again to see
the layer it inherited.

## Apply pending settings to a generation

List and get show pending settings. A Plan freezes the typed values, origins and
assignment dependencies for the selected manifest revision. Check and Commit
refuse a stale Plan if an applicable assignment was added, changed or reset.
After acceptance, execution and configuration delivery use the frozen values.
A later assignment write takes effect only through another Plan.

To apply a parameter-only change to an Applied deployment, select the same
Application version and use that revision's record ID and revision number.
Read the current desired and Applied generations first. For an ordinary
configuration-only successor, they must identify the same Applied baseline.
Keep the same Environment selected in the CLI context throughout.

```powershell
habyctl deployment generation get $deploymentId $appliedGeneration
habyctl plan create $applicationRecordId $revisionNumber --expected-generation $appliedGeneration -o json
habyctl plan check $planId -o json
habyctl plan commit $planId -o json
habyctl deployment generation execute $deploymentId $acceptedGeneration
```

Use the Plan ID returned by create and the generation returned by Commit. An
exact no-op can return the existing generation. If Check or Commit reports
stale inputs, inspect the current assignments and deployment, then create and
check a fresh Plan. If Plan reports a missing consumed value, set a compatible
value or import a manifest with a valid default. If a changed declaration makes
a retained assignment incompatible or obsolete, correct it or explicitly reset
that exact key before planning again. Resetting a removed Component or parameter
requires the same assignment precondition as any other write.

For a configured Workload, Execute prepares ResourcesReady. Submit the same
accepted generation and wait for Applied. A parameter-only Workload update
retains the manifest, image and Resource bindings while publishing the new
document through the existing rollout and retirement flow.

```powershell
habyctl deployment generation submit $deploymentId $acceptedGeneration
habyctl deployment generation wait $deploymentId $acceptedGeneration --request-id $requestId
```

For a Resource-only generation, materialize and preview the exact Applied
generation, Component and document. An operator preview is redacted. A consumer
uses the separate document access grant. For a Workload, use the existing runtime
identity and its published document revision. A valid runtime credential conveys
only the existing document permissions and no operator authority.

```powershell
habyctl configuration materialize example --component worker --document settings --generation $acceptedGeneration -o json
habyctl configuration preview example --component worker --document settings --generation $acceptedGeneration -o json
```

A previously materialized document retains its values. Access still depends on
the applicable grant or runtime permission and its revocation state. Imported
versions reuse compatible operator choices, and changed defaults apply only
where no higher layer wins. Parameters are ordinary document data. They are
unsuitable for credentials, Provider inputs and Workload properties.

See [staged Workload execution](staged-resource-acquisition.md),
[configuration materialization and preview](146-configuration-materialization-preview.md)
and [authorized delivery](148-authorized-configuration-delivery.md). Apply the
catalog migration to create the assignment table when upgrading from a catalog
version without assignment storage.
