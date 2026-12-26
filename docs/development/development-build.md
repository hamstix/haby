# Development build control

[ADR-084](../adr/0084-development-builds.md) defines the public assets and limits.
This workflow is separate from PR validation, merge qualification and the
existing release/install Final. None of those events publishes a build.

## Select and verify

Use **Development build** on `main` and supply the full current main commit.
An administrator or maintainer must select the build. Leave publication off
for a rehearsal. Every invocation builds a new version from its own run number
and attempt. A separate invocation cannot promote an earlier run's bytes.

The workflow calls the existing build with release purpose, including the
full PostgreSQL suite, and the Kubernetes API and workload checks. It checks
the required job results and exact evidence for the selected commit. The
download rehearsals run on fresh Linux and Windows runners without checking
out the repository. The runners provide PostgreSQL binaries and Node. The
target programs receive an isolated search path and runtime root. Linux
also requires Buildx, Docker and Skopeo. The image uses the same server bytes
as the Linux archive. Qualification records stay in Actions.

The bundle job creates `haby-orders-source.tar.gz` from the 27 approved Git
blobs at the selected commit. It compares all extracted files to those blobs,
then restores locked dependencies and publishes the sample in a fresh
directory outside the checkout. This builds only Orders and its runtime
dependencies. The manifest's `sample.source` must match `source`. Both download
jobs verify the source archive checksum alongside the four binary archives.
The earlier `v0.0.0-dev.7.1` release has six assets and remains unchanged.

Check the seven application and infrastructure gate groups plus PostgreSQL,
both download jobs, cleanup and the exact asset manifest. Review the
[development notes](../../scripts/development-release-notes.md) before each new
build. Update them for changes since the preceding published version.

## Publication and interruptions

Select publication explicitly only for an approved build. Confirm a first
package only after independently verifying that `ghcr.io/hamstix/haby` does
not exist and that this repository can create it. A lookup failure alone is
insufficient. Check package visibility separately. The workflow does not
change visibility or grant access.

Publication is limited to the first attempt of the selected run. The publisher
checks the current main SHA, release identity, archive hashes and image digest,
uploads a draft, verifies its seven assets, publishes the versioned image, marks
the release as a pre-release and verifies the tag commit before moving
`:dev`. It never uses `:latest`.

GitHub Releases and GHCR cannot commit atomically. If a step fails or its
reply is lost, stop. Record the run and attempt, commit, version, draft or
release ID, tag target, asset digests, versioned image digest and current
`:dev` digest. Compare them with the retained manifest and the last verified
build before a maintainer decides how to recover. Do not retry publication,
overwrite a tag, retarget a release or promote an unverified image. For a
new build use a new explicit selection. Record the final release URL and
container digest only after verifying the published result.