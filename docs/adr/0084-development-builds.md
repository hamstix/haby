# ADR-084: Distribute development builds through GitHub Actions

- Status: Accepted for P4. Implementation tracked in [#456](https://github.com/hamstix/haby/issues/456) and [#457](https://github.com/hamstix/haby/issues/457).
- Date: 2026-12-20

## Decision

Developers should be able to try a matching Host and tools without compiling
Haby. Produce the first downloadable development build from verified main
immediately after [#455](https://github.com/hamstix/haby/issues/455) and
[#425](https://github.com/hamstix/haby/issues/425) have both landed. Use
GitHub Actions artifacts. The first build can proceed before Orders is ready.

This decision authorizes development distribution only. There is no public
alpha, release tag, package feed publication or stable download channel.
Artifacts can expire. Record the source commit and run so a developer can
identify the build even after its downloads are gone.

## One build, one set of contracts

- Ship the single-instance Linux x64 Host with stock PostgreSQL support,
  Linux x64 and Windows x64 builds of habyctl and habydev, the matching
  [Application schema](../../schemas/application-manifest.v1alpha1.json),
  installation prerequisites, instructions and SHA-256 checksums. Include
  the matching Orders example once available.
- Use one development version across components, for example
  `0.0.0-dev.<run-number>.<attempt>`. Record the full commit SHA, workflow
  run and attempt, target platform and filenames in a build manifest. Match
  installed tool versions to the bundle. Keep qualification evidence separate.
- Include short build notes covering initial scope or changes since the
  previous build, known limitations, breaking CLI, RPC, manifest, Provider
  and catalog changes, and whether a fresh catalog is required. Verify
  documented commands against the packaged CLI. A schema name such as
  `haby.dev/v1alpha1` alone does not identify a compatible build.
- [ADR-033](0033-development-compatibility-and-catalog-resets.md) remains in
  force. Catalogs and contracts may change together between builds. Do not
  add compatibility layers for a development artifact. Preserve same-build
  restart, recovery and restore guarantees. Refuse incompatible storage
  explicitly. Never silently reset a catalog or assume that a fresh catalog
  removes externally provisioned resources.

## Verify the download

Use clean environments to verify the downloaded archives, checksums,
permissions, installation, tool help and versions, and Host startup with a
disposable catalog. Record the run, exact revision and observed results.
Never include credentials, generated configuration or test state in a bundle.
Keep [PR and merge qualification](../development/postgresql-block-qualification.md)
unchanged. Run the separate installation rehearsal against the actual artifacts.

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
The proposed first tag is `v0.1.0-alpha.1` as a GitHub prerelease with
versioned documentation, release notes, checksums and installation checks
on the exact candidate, including full PostgreSQL qualification. No tag or
release is scheduled. Physical purge and the P5 Provider expansion are
outside the proposed quickstart scope. Production readiness remains separate.
