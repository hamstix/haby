# ADR-082: Keep habyctl independent of adapters

- Status: Accepted for P4. Implementation tracked in [#445](https://github.com/hamstix/haby/issues/445) and [#448](https://github.com/hamstix/haby/issues/448).
- Date: 2026-12-19

## Decision

Adding a Provider, ResourceType or Workload adapter that implements existing
Haby contracts must require no change to the source or binary of `habyctl`.
An operator should learn one way to perform an operation across adapters.

- The CLI selects context and target, checks the common document structure,
  transports protected inputs separately and presents safe results. Keep
  generic options for scope, policy, purpose and concurrency.
- The Host authenticates, authorizes, resolves the exact target and adapter,
  verifies freshness and owns the durable record of each operation.
- The registered adapter interprets its versioned input, verifies physical
  identity and implements supported effects, observation and recovery.
  Unsupported requests fail explicitly before effects.

Keep adapter payloads inside existing typed contracts. Do not load plugins
in the CLI, generate per-adapter commands or add a general command dispatcher.

## One acquisition document

Under [ADR-081](0081-resource-acquisition.md), `plan create` and
`reconfigure` share the strict `--acquisitions` JSON parser. For example,
the command to update a protected Reference is
`habyctl reconfigure orders --acquisitions resources.json --stdin`.
The file names the input. Supply secret material only through protected stdin.
Remove the login-specific option without an alias.

On an installed Application the Host binds one replacement to the current
Applied generation and verifies the exact recorded Reference group, input
identity and credential slot. Reject stale or unverifiable inputs, extra
groups, Provision and Adopt. Never rerun acquisition or retry a conflict.
This restriction concerns replacement, not the number of shared secrets a
Binding may select under [ADR-079](0079-application-reconfiguration.md).

## Retire the remaining special cases

1. Retire `manifest revision preview` and `PreviewDatabase`. The old
   hypothetical database name and capability prediction is no longer supported.
   Rehearsals use exact revision and historical-warning reads, independent
   physical absence and unchanged catalog checks. Keep manifest import and
   configuration preview. Creating a persisted Plan is not part of a read-only
   restore comparison.
2. Consolidate `operation recovery inspect` and `operation recovery assign-existing`
   into [ADR-072](0072-operator-assisted-provision-recovery.md) operations.
   Before removal prove equivalent authorization, explicit acknowledgement,
   audit note, target and dependency checks and recovery from a lost reply on
   the same journal. An ambiguous outcome never authorizes an automatic retry.
   Current-build standalone outputless recovery replays an exact recorded
   observation only with the original aggregate completion proof. Isolated
   restore uses ordinary operation reads and recorded receipt inspection; it
   does not request live observation of unresolved uncertainty. Migrated
   historical receipts that lack an original observation stamp remain readable
   as audit evidence; an actionable decision or replay stamp cannot be derived
   from them.
3. Only the Host and registered adapter understand `KubernetesPlacement` and
   its schema. Bind responses to the exact reference, kind and version using
   trusted contract metadata. Keep size, structure, duplicate field and
   disclosure checks. The CLI displays metadata only; preserve original
   portable files for reimport. Authorized exact typed RPC retrieval and
   reimport remain available for catalog-only recovery.

## Verification

Exercise a second placement kind with the same client binary, reject invalid
replies and verify managed and Native AOT behavior. Map callers and safety
tests before deleting superseded paths under
[ADR-033](0033-development-compatibility-and-catalog-resets.md). If a required
guarantee is missing, record the gap and preserve the working path until covered.
