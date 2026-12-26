# ADR-084: Distribute development builds through GitHub Releases and GHCR

- Status: Accepted for P4. Implementation tracked in [#456](https://github.com/hamstix/haby/issues/456) and [#457](https://github.com/hamstix/haby/issues/457).
- Date: 2026-12-20
- Revised: 2026-12-24. Replaces the Actions-only distribution decision.

## Decision

Developers can try the Host and tools without compiling Haby. After
[#455](https://github.com/hamstix/haby/issues/455) and
[#425](https://github.com/hamstix/haby/issues/425), prepare a development
build from one verified main commit. Orders can follow the first build.

A maintainer explicitly selects each build for publication. GitHub Actions
builds and verifies it. Use a tagged GitHub **pre-release**, never mark it
as Latest, and publish the Linux AMD64 Host image to GHCR. A push or merge
alone cannot publish a build. Keep qualification evidence in Actions.
Public alpha, stable releases and package feed publication remain separate.

## Deliverables

| Release asset | Contents |
| --- | --- |
| `haby-server-linux-x64.tar.gz` | Self-contained single-file `haby-server` |
| `haby-server-win-x64.zip` | Self-contained single-file `haby-server.exe` |
| `haby-tools-linux-x64.tar.gz` | Native AOT `habyctl` and `habydev` |
| `haby-tools-win-x64.zip` | Native AOT `habyctl.exe` and `habydev.exe` |
| `haby-orders-source.tar.gz` | Orders source and build inputs from the selected commit, starting with #457 |
| `build-manifest.json` | Version, full source SHA, run and attempt, filenames, platforms and image identity |
| `checksums.sha256` | Checksums for the binary archives, Orders source archive and build manifest |

The first release, `v0.0.0-dev.7.1`, retains its six assets. Starting with
[#457](https://github.com/hamstix/haby/issues/457), each development bundle
includes the separate Orders source archive as its seventh asset. Record it
in the build manifest and use the same full source SHA as the binaries.
Include only the 27 reviewed files from that commit. These are the root
license and build inputs, the Orders walkthrough, Application manifest and
service sources, and the runtime Client and Contracts projects with their
lock files. Verify the exact paths and bytes against Git and build the
extracted sample with locked dependencies in a clean directory without
`.git`. This check compiles only the sample and its dependencies.

Keep the single-instance Host and stock PostgreSQL support. PostgreSQL runs
separately. Use the same Linux Host build for the container. Publish
`ghcr.io/hamstix/haby:<version>` and move `:dev` only after successful
verification. Record the image digest. Do not publish `:latest`.

## One build, one set of contracts

- Stamp one development version, for example `0.0.0-dev.42.1` for run
  number 42, attempt 1. Prefix the Git tag with `v`. Preserve the full
  development suffix in the Host, both tools and the image. Verify
  `habyctl --version` and `habydev --version` against the manifest.
  Keep ordinary CLI version output unchanged outside development builds.
- Include short release notes covering initial scope or changes since the
  previous build, known limitations, breaking CLI, RPC, manifest, Provider
  and catalog changes, and whether a fresh catalog is required.
- [ADR-033](0033-development-compatibility-and-catalog-resets.md) remains in
  force. Catalogs and contracts may change together between builds. Do not
  add compatibility layers for a development artifact. Preserve same-build
  restart, recovery and restore guarantees. Refuse incompatible storage
  explicitly. Never silently reset a catalog or assume that a fresh catalog
  removes externally provisioned resources.

## Verification and documentation

On clean runners verify the downloaded archives and checksums, executable
permissions, tool help and versions. Start each packaged Host and the
container against disposable catalogs. Check the actual shipped files and
image, including version identity, without a source checkout or installed
.NET SDK on the target. Never bundle credentials, certificates, generated
configuration or test state. Keep [PR and merge qualification](../development/postgresql-block-qualification.md)
unchanged. Preserve the separate full PostgreSQL release/install Final.

Keep the repository README to What is Haby, Features and Architecture,
with links for further reading. The website owns installation, getting
started, certificate generation and trust, Host settings, environment
variables, Docker Compose and developer tool instructions. Document manual
certificate setup. Defer `haby-server init`. Do not include a README,
sample configuration or schema in the four binary archives.

The [repository schema](../../schemas/application-manifest.v1alpha1.json)
remains canonical. The site publishes one current copy from verified source
at `https://haby.dev/schemas/application-manifest.v1alpha1.json`. Do not
create per-build schema copies on the site. Local validation must work
offline. For an older build consult the source SHA in its manifest.
Website availability does not gate the first build.

The Haby repository owns the runnable example under `examples/orders/`.
Use one service and public commands to configure the PostgreSQL Provider,
provision a database and dedicated login, bind and deliver configuration,
then verify a real write and read by that login in the expected database.
Update the service image and read the same record back. Use disposable
PostgreSQL and Kubernetes, document cleanup and identify any retained assets.
Keep administrative credentials outside the service. Reuse this example in
the [broader walkthrough](https://github.com/hamstix/haby/issues/427) where useful.

The website owns the teaching narrative. Link to the example at the tested SHA
and record the matching build. Until that path works, describe development
status and source-based setup. Publish download instructions only after
verification. Keep one executable copy of the example.

## Future public alpha

A public alpha requires a separate maintainer decision. Revisit it after
the Orders rehearsal and the lifecycle work in #422, #424, #426 and #427.
The proposed first alpha tag is `v0.1.0-alpha.1` as a GitHub prerelease with
versioned documentation, release notes, checksums and installation checks
on the exact candidate, including full PostgreSQL qualification. No alpha tag or
release is scheduled. Physical purge and the P5 Provider expansion are
outside the proposed quickstart scope. Production readiness remains separate.
