# PostgreSQL existing pair acquisition

This card records [#267](https://github.com/hamstix/haby/issues/267), accepted on
2026-11-23 at main `1f87cdfd877f3834321a33a2fed0569322ee735f`. Its historical
Import request and ChangeSet APIs are retired by [ADR-081](../adr/0081-resource-acquisition.md)
and [ADR-071](../adr/0071-direct-plans-and-workload-adoption.md). The historical
qualification applies to that reviewed revision. See the
[archived original card](https://github.com/hamstix/haby/blob/6e93b1f07acd2095195d744983d2deb8d7a7e683/docs/development/267-postgresql-import.md)
for the original sequence and detailed evidence boundaries.

## Protected intake and planning

Stock PostgreSQL exposes the same atomic database/login pair through explicit
Reference or Adopt. Register the trusted stock contribution with
`AddPostgreSqlExistingPairAcquisition` and select the pair in the ordinary
[Direct Plan acquisition request](staged-resource-acquisition.md#public-operator-sequence).
Use the closed `haby.postgresql.existing-pair-names/v1` names input, selecting the
exact two Resource local IDs and the declared application-password slot. The
operator supplies material through the separate protected input. Haby resolves
the exact accepted revision, validates the selected group and observes the
physical identities through bounded read-only administrator sessions. The frozen
prepared input carries the exact selected Provider revision, OIDs and identity;
client-supplied prepared evidence is refused. No material belongs in the manifest,
Plan, argv, diagnostics or public output.

Reference remains consumption-only; Adopt requires explicit managed parity and
accepts the same lifecycle authority and retention policy as Provision only when
successful. Neither mode repairs the database or rotates supplied credentials.

## Read-only verification and acceptance

The accepted group uses the exact durable observation attempts, markers and
credential owner. Execution authenticates the supplied application credential and
rechecks external identity, ownership and effective permissions. Only the complete
confirmed group publishes the normal database/connection output and immutable
receipt. Lost replies and restart use the original accepted state. Configuration
materialization and authorized delivery require the exact confirmed output,
credential and active authority. Ordinary correction of an unconfirmed candidate
is governed by the existing Direct Plan precondition and expiry rules.

## Transport and catalog compatibility

Stock Provider declarations support VerifyFull through ordinary OS trust or
explicit Disable for disposable local use. All Provider administration, observation,
application verification and recovery use the exact typed transport policy. Binding
options cannot override it. The isolated test certificates do not grant production
trust. Unsupported historical catalog formats require an explicitly initialized
fresh catalog under [ADR-033](../adr/0033-development-compatibility-and-catalog-resets.md).
No automatic reset, backfill, credential conversion or external mutation occurs.
Use the current [catalog preparation and cutover guide](staged-resource-acquisition.md).

## Evidence boundaries

The original card established owned PostgreSQL read-only acquisition, authentication,
data access, cancellation/recovery, identity and credential drift refusal, protected
material ownership, atomic receipt/output publication and authorized delivery. It
also described separate controlled Kubernetes Workload preparation and hosted
Linux Native CLI qualification. Those historical results have their own reviewed
source identities. Current Reference, Adopt, retirement, reintroduction and
shared-delivery qualification use the current code and applicable gates. Focused
local tests do not establish live Kubernetes, Native AOT or full catalog readiness.

## Refresh an Applied connection

After selecting a newer exact Provider revision, use `habyctl reconfigure <application>`.
A management-only change that leaves the delivered configuration unchanged does
not require a Pod replacement. Endpoint changes use the verified same-physical
identity and authority checks supported by the adapter. When administrators have
already changed the password of an Applied protected Reference login, use the
same nonsecret acquisition file selecting the exact existing pair and slot:

```powershell
habyctl reconfigure orders --acquisitions existing-pair.json --stdin
```

Supply the existing new password on the protected stream. The Host resolves the
exact current Applied generation, matches the typed names against the frozen
prepared input, and read-only verifies the candidate against the same physical
pair. Its exact reference is promoted only when the Plan commits. An expired
or stale Plan requires a fresh explicit request; reconfigure does not retry it.
Historical receipts, credential references and documents retain their original
contents. Replacement supports one existing protected Reference group with
consumption-only authority; Adopt and Provision use
their ordinary verified continuity policies. Shared ApplicationDelivery uses the
exact independently authorized selected slots. A consumer explicitly refreshes
after the owner is Applied. Haby never rotates credentials or moves data as part
of reconfiguration.
