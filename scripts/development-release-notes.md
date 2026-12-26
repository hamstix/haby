## Orders quickstart

This build adds a separate `haby-orders-source.tar.gz` to the downloads.
The earlier `v0.0.0-dev.7.1` release has no Orders archive.
Use the walkthrough at `examples/orders/README.md` inside that archive.
It builds the Orders service and its runtime dependencies. Use this same
release's prebuilt Host and tools. PostgreSQL and Kubernetes run separately.
Verify all files against `checksums.sha256` and check `sample.source` against
the full source SHA in `build-manifest.json`.

## Compatibility and limits

The sample adds no CLI, RPC, manifest, Provider or catalog changes. Use a
fresh disposable catalog for the walkthrough. Keep existing data, installation
keys and backups with their matching build. Removing a catalog does not
remove external resources.

The binaries target Linux AMD64 and Windows x64. The Orders walkthrough
targets disposable Linux AMD64 environments. Its recorded Kubernetes
rehearsal used `0.0.0-dev.7.1`. Source packaging checks do not repeat that
rehearsal. This development build carries no production support, stable
compatibility promise or automatic upgrade path.
