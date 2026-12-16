# ADR-006: Secret storage and encryption

- Status: Accepted
- Date: 2026-09-21
- Amended 2026-12-13. One installation-wide policy replaces the proposed
  envelope-only encrypted design. [#386](https://github.com/hamstix/haby/issues/386)
  tracks the encrypted implementation before production.

## Context

Haby provisions infrastructure resources and renders application configuration.
This work produces credentials such as database passwords, API tokens, private
keys and provider administrator credentials. Treating these values as ordinary
generated variables or embedding them in semi-final JSON documents makes them
easy to expose through database access, logs, plans, history, APIs and UI forms.

Haby must remain useful as a standalone open-source product without requiring a
separate secret-management system. Some installations will nevertheless require
Vault, OpenBao, a cloud KMS or another external secret store. The initial model
must permit those integrations without making an external system mandatory or
allowing vendor-specific concepts into the domain.

PostgreSQL remains Haby's source of truth. For secrets, this means it owns stable
identity, ownership, version and lifecycle metadata. It does not require every
secret payload or key-encryption key to remain in PostgreSQL forever.

## Decision

ADR-028 permits a future input-only Provider bootstrap credential block. It
must extract material into SecretStore and retain only SecretRefs in accepted
configuration. This does not permit secret-bearing persisted manifest history
or ordinary read responses. Implement the SecretRef-only path first.

### Secret values are separate domain objects

Haby represents confidential values through stable `Secret` and immutable
`SecretVersion` identities. Application manifests, generated values, managed
resource outputs, plans and configuration-document revisions contain a
`SecretRef`; they do not contain the plaintext value.

A Secret records at least:

- stable ID and environment scope;
- owner and purpose;
- sensitivity and content type;
- storage-backend reference;
- ownership policy;
- current version and lifecycle metadata.

### SecretRef identifies one immutable version

`SecretId` and `SecretVersionId` are distinct, strongly typed, Haby-issued
UUIDv7 identifiers. `SecretId` identifies a stable Secret within one Haby
installation; the Secret's metadata assigns it to exactly one Environment.
`SecretVersionId` identifies one immutable version and belongs to exactly one
Secret. Neither identifier is derived from a storage backend's path or native
version number.

`SecretRef` contains exactly `(SecretId, SecretVersionId)`. Its value equality
and hash code use both identifiers. A stored reference always pins an exact
version; it cannot mean `current`, `latest` or another mutable alias. Secret
rotation creates a new SecretVersion and therefore a different `SecretRef`.
Master-key rotation does not change the referenced SecretVersion or its `SecretRef`.

Environment, owner, purpose, storage backend, external path and secret material
are not fields of `SecretRef`. They remain in Secret and SecretVersion metadata
or behind the storage adapter. Before resolving a reference, Haby verifies that
the version belongs to the identified Secret, that the Secret belongs to the
Environment of the authorized operation, and that the operation may access it.
A missing version or any scope or authorization mismatch fails closed. An
external secret store maps Haby's stable identifiers to its own identifiers
without changing this domain contract.

Secret ownership is explicit:

- **Managed**: Haby may create versions, rotate and delete the value according
  to policy;
- **Referenced**: Haby may resolve an externally owned value but must not rotate
  or delete it;
- **Opaque external**: Haby passes a reference to a capable consumer and does
  not resolve the plaintext itself.

Plugin schemas declare secret fields, but a schema annotation alone is not the
storage mechanism. When a plugin generates a password or token, it writes the
value directly to the secret service and returns a `SecretRef`. It must not
return the plaintext through an ordinary generated-value contract.

### One protection policy per installation

The Host supports PostgreSQL Plaintext without an encryption key.
Anyone who can read the relevant rows or backups can recover the material.
Restrict both accordingly. Plaintext requires no encryption key.

MasterKey is the primary production mode. [ADR-077](0077-installation-secret-protection-and-recovery.md)
defines the supported activation and restore procedure. An installation may
explicitly choose Plaintext. Never switch modes implicitly on upgrade,
configuration failure, missing keys or decryption errors.

One setting and one implementation cover all Hosts using the catalog and all
recoverable values, including Provider credentials, generated and imported
logins, configuration and shared secrets, and private Plan candidates. Apply
the policy to direct persistence paths too. There are no per-kind, Environment,
Provider, Resource or Plan overrides. Hash-only token verifiers remain hashes.
Storage protection does not change authorization, delivery or redaction.

### Replaceable protection boundary

ISecretStore remains responsible for storage and resolution. A trusted Host
selects one protector at composition time. The public contract is:

```csharp
public interface ISecretProtector
{
    string FormatId { get; }
    int FormatVersion { get; }
    ValueTask<ProtectedPayload> ProtectAsync(
        SecretProtectionContext context, SecretMaterial material,
        CancellationToken cancellationToken);
    ValueTask<SecretMaterial> UnprotectAsync(
        SecretProtectionContext context, ProtectedPayload payload,
        CancellationToken cancellationToken);
}
```

ProtectedPayload carries a format identifier, version and bounded opaque bytes.
The selected implementation owns its encoding, key acquisition and algorithm.
A format marker checks compatibility. It cannot authorize switching protectors
or loading arbitrary code. All Hosts must agree on the installation policy.
Reject mismatches before writing. Unknown formats and failed authentication
must never return unprotected bytes.

SecretProtectionContext is a closed set of typed scopes derived by Haby from
trusted records. Include Environment, owner and purpose plus exact Secret and
SecretVersion identifiers for permanent values. For candidates bind Plan, group,
Resource, purpose and input slot. Keep scope outside caller control. Authenticate
scope and format with encrypted payloads. When the scope changes, verify the old
scope and protect the material under the new scope within the ownership transition.
Do not relabel ciphertext. Preserve the access checks of ADR-071 in both modes.

Downstream Hosts can replace the built-in encrypted implementation through
public trusted composition, including a different authenticated algorithm and
key integration. The generic contract exposes no raw keys, vendor types, EF
entities, algorithm-specific columns or per-call algorithm selection. No dynamic
discovery. A second test implementation must work without changing the engine,
schema, Resource adapters or CLI. Do not introduce unused interfaces in #380.

### Built-in MasterKey mode

Use a cryptographically random 256-bit master key with AES-256-GCM. Ensure
nonce uniqueness across writers and restarts for each key. Authenticate every
record and reject a failed tag before exposing material. Specify key usage limits
and recovery procedures before enabling encrypted writes. A separate data key
per row, key wrapping service and automatic rotation are outside the first scope.

Supply the master key separately, initially through a read-only mounted file.
Never store it in the catalog or its backups. Never generate a replacement on
startup. Back up the key separately and test a complete restore. Losing the
only usable key makes the encrypted secrets unrecoverable.

A policy or algorithm change requires an explicit installation-wide transition.
Changing settings alone must not leave new and old writes in different modes.
Retain format metadata for validation and controlled conversion. Preserve logical
identities and SecretRefs. Define conversion, interruption and recovery before
supporting a change on populated catalogs. No automatic catalog reset.

### Secret material remains controlled outside its selected storage mode

Haby resolves a SecretRef only for an authorized operation that requires the
value, such as provisioning a resource or materializing a configuration for an
authorized workload.

Outside an explicitly selected `Plaintext` storage payload, plaintext secret
material:

- is never written to logs, traces, exception details, plans or audit payloads;
- is never returned by ordinary read/list APIs;
- is not stored in a rendered configuration revision;
- is not placed in a persistent plaintext cache;
- is held in memory for the shortest practical time using byte-oriented buffers
  where the downstream protocol permits it;
- is redacted consistently by API, UI and plugin diagnostics.

A stored Configuration document contains SecretRefs. Its effective revision
fingerprint uses Secret IDs and SecretVersion IDs, not a hash of plaintext.
Materialization resolves those exact versions just in time for delivery.

The UI treats an existing value as write-only. Editing unrelated settings does
not round-trip or overwrite a secret. It shows presence, backend, version,
rotation status and provenance instead of the value. Any future reveal operation
requires a separate permission, explicit audit and a new decision.

### Key rotation and secret rotation are distinct

Changing a master key requires explicit re-protection of existing encrypted
payloads and verification before retiring the previous key. It preserves logical
secret identities. Automated key rotation is deferred.

Secret rotation creates a new SecretVersion and can require external resource
changes and workload rollout. It uses the normal plan, operation, audit and
reconciliation model.

Haby does not claim that a previous SecretVersion is still accepted by an
external system merely because the encrypted value remains available. Rollback
of configuration and rollback of an external credential are separate planned
operations.

### External stores are deferred implementations

Dynamic credentials with leases, renewal and revocation require a separate
issuer contract. Keep that lifecycle outside the storage and protection APIs.

The storage and protection contracts remain independent. Haby does
not require Vault, OpenBao or a cloud KMS for its first usable distribution.

External adapters are planned with standard provider integrations after the
local model has been exercised. OpenBao is the preferred open-source validation
target; HashiCorp Vault compatibility may be provided through a separately
tested adapter. Vendor names do not appear in the public core contracts.

Credentials used by Haby to authenticate to an external secret system are
bootstrap credentials. They must come from Runtime Identity, a mounted secret,
a client certificate or another source outside the target secret store. Haby
must not create a recursive dependency by storing that credential through the
same provider it unlocks.

## Consequences

### Positive

- A standalone Haby installation can use the `Plaintext` mode with PostgreSQL
  alone; `MasterKey` additionally requires separately supplied key
  material.
- In `MasterKey` mode, a database dump alone does not disclose secret
  plaintext without the master key.
- Plugins, manifests and configuration history exchange stable references
  instead of confidential values.
- External secret stores and KMS products can be added without changing the
  domain model or configuration-document format.
- Secret rotation participates in the same durable operation and audit model as
  resource provisioning.

### Negative

- `Plaintext` mode exposes secret material to readers of its database rows and
  backups. It must not be represented as equivalent to encrypted storage.
- In `MasterKey` mode, operators must back up, restore and rotate the key
  separately from PostgreSQL.
- Losing the only key permanently loses affected encrypted secrets.
- A compromised Haby process that is authorized to decrypt secrets can still read
  plaintext; storage encryption cannot protect against a fully compromised runtime.
- Just-in-time materialization makes secret-backend availability part of
  provisioning and workload startup.
- Searching, sorting or comparing secrets by plaintext is not supported.
- Secret replacement, key replacement and external credential rotation require
  explicit operational state and tests.

## Rejected alternatives

### Treat database or disk encryption as equivalent to encrypted mode

Database or disk encryption does not replace application-level encryption for
the threat of a database reader. It also does not remove the need for SecretRef
domain boundaries, redaction and controlled materialization. `Plaintext` is
accepted as a standard mode with its own explicitly documented exposure, not
as an encrypted mode under another name.

### Require Vault or OpenBao for every installation

This makes the first OSS deployment operationally heavier and introduces an
availability and bootstrap dependency before the secret model has been proven.

### Store the master key in the same PostgreSQL database

An attacker obtaining the database would obtain both encrypted values and the
material needed to decrypt them, defeating the main purpose of storage
encryption.

### Use one interface for storage, encryption and leased credentials

KV storage, cryptographic key protection and dynamically issued credentials have
different ownership, availability, rotation and revocation semantics. A single
interface would either leak vendor concepts or become too vague to enforce the
required invariants.

### Encrypt complete configuration JSON blobs

This prevents per-secret ownership, versioning, rotation, redaction and reuse.
It also forces unrelated configuration edits to decrypt and rewrite every
secret. Configuration documents therefore retain SecretRefs and are
materialized only at a controlled delivery boundary.

## Follow-up decisions

[ADR-077](0077-installation-secret-protection-and-recovery.md) defines concrete
activation and same-policy writable recovery. [#415](https://github.com/hamstix/haby/issues/415)
tracks explicit catalog re-protection and master-key rotation before production.

Separate ADRs are required before adding:
- a production external KV secret-store adapter;
- a Transit or cloud-KMS key-encryption provider;
- dynamic credentials and lease renewal;
- a plaintext secret-reveal API;
- a persistent decrypted cache or offline startup fallback.

## References

- [OWASP Cryptographic Storage Cheat Sheet](https://cheatsheetseries.owasp.org/cheatsheets/Cryptographic_Storage_Cheat_Sheet.html)
- [HashiCorp Vault Transit secrets engine](https://developer.hashicorp.com/vault/docs/secrets/transit)
- [OpenBao Transit secrets engine](https://openbao.org/docs/secrets/transit/)
- [OpenBao KV v2 secrets engine](https://openbao.org/docs/secrets/kv/kv-v2/)
