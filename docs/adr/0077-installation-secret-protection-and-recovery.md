# ADR-077. Installation secret protection and writable recovery

## Status

Accepted for [#386](https://github.com/hamstix/haby/issues/386). Follows [ADR-006](0006-secret-storage-and-encryption.md).

## Installation policy

Select a single mode for the catalog. The catalog binds the mode, implementation
format, format version and installation identity. All recoverable Haby secret
material uses this policy, including operator administrative secrets, generated
application credentials and protected Plan candidates. A candidate is encrypted
for its exact Plan, group, owning Resource, input slot, purpose and reference.
Confirmation decrypts under that scope and protects the permanent version under
its permanent owner, purpose and reference in the same journal transaction.
Hash-only token verifiers keep their existing storage.

* `Plaintext` remains the default. Supported existing catalogs upgrade to the
  same policy and keep their material and references. Database readers with
  payload access and readers of catalog backups can recover the material.
* For a fresh catalog, select `MasterKey` before applying catalog migrations.
  Generate a dedicated 32-byte cryptographically random binary file, mount it
  read-only with access limited to the Host identity, and back it up separately.
  Set `Haby__SecretProtection__Mode=MasterKey` and
  `Haby__SecretProtection__MasterKeyFile` to the absolute mounted path.
  Give local operator issuance the same policy and key file; issuance stores only
  the operator token verifier.
* A trusted Host can register one alternative `ISecretProtector` through the
  existing composition entry point in MasterKey mode. Omit the built-in key-file
  setting for that Host. The implementation must authenticate the complete typed
  context, enforce bounded payloads, supply its own format identifier and
  version, and support the installation's writer and recovery guarantees.
  A downstream local administrative entry point supplies the same registration
  callback to `LocalOperatorIssuance.RunComposedAsync` and uses the existing
  issuance arguments and protected output handling. That call starts no listener.

On startup, a stored installation key proof authenticates the key and context
before requests or background writers start. A mode, format or key mismatch
refuses startup. Material authorization still uses the existing owner, reference,
authority, lifecycle and expiry checks. Encryption does not create access.
Metadata-only readers need no secret payload SELECT. Stock Hosts and trusted
composed services are the supported MasterKey writers. Catalog administrators and
arbitrary SQL writers with access to the Host or its key are outside this model.

The built-in protector uses AES-256-GCM with a full 16-byte tag. Each new Host
protector obtains a random 256-bit writer epoch. HKDF-SHA-256 derives the
installation-specific AES key using that epoch as salt and a format-versioned
domain. Within that key domain, the protector allocates a unique monotonically
increasing invocation number in each 96-bit nonce and refuses at its limit of
2^32 - 1 invocations. Failed persistence still consumes the invocation. The
epoch, nonce and tag are stored with the encrypted bytes. Haby authenticates the
format and complete storage scope as associated data. A copied or restored
database contains no live writer epoch allocator or root key.

## Writable recovery from a backup

1. Stop and fence all original Host writers and dependent jobs. Keep the original
   catalog and backups for verification; use a separately named restore target.
2. Restore the selected complete catalog backup and recover the matching root
   key from the separate key backup, or restore the same reviewed alternative
   protection integration. Protect access to both sources and keep them separate.
3. Start newly launched Hosts with the restored catalog and the same protection
   selection. Do not copy running process state or resume a suspended old Host.
   Startup must verify the saved key proof. The first new write uses a new writer
   epoch, including when the restored backup predates successful intervening writes.
4. Verify a known authorized historical read, a new protected write and read, and
   the same durable results after another restart before returning traffic. Reconcile
   external effects using the ordinary operational recovery procedure.

A lost root key cannot recover the backed-up material. If new catalog
initialization is interrupted before the policy is bound, inspect and preserve the
failed target and initialize a separately named empty target for MasterKey.
Catalog mode conversion, master-key rotation and their explicit migration
procedures are required before production in [#415](https://github.com/hamstix/haby/issues/415).
