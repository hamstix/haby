#!/usr/bin/env bash
set -euo pipefail

node scripts/development-publication.mjs
image=ghcr.io/hamstix/haby
tag="v$VERSION"
repo=repos/hamstix/haby
auth="$RUNNER_TEMP/registry-auth.json"
trap 'rm -f -- "$auth"' EXIT
printf '%s' "$GH_TOKEN" | skopeo login --authfile "$auth" --username "$GITHUB_ACTOR" --password-stdin ghcr.io
publish_image() {
  skopeo copy --preserve-digests --authfile "$auth" oci-archive:image.tar "docker://$image:$1"
  test "sha256:$(skopeo inspect --authfile "$auth" --raw "docker://$image:$1" | sha256sum | cut -d' ' -f1)" = "$IMAGE_DIGEST"
}

{
  cat scripts/development-release-notes.md
  printf '\nSource %s, run %s, attempt %s.\n\nImage `%s@%s`.\n' "$GITHUB_SHA" "$GITHUB_RUN_ID" "$GITHUB_RUN_ATTEMPT" "$image" "$IMAGE_DIGEST"
} > "$RUNNER_TEMP/notes.md"
gh release create "$tag" --draft --prerelease --latest=false --target "$GITHUB_SHA" \
  --title "Haby $VERSION" --notes-file "$RUNNER_TEMP/notes.md" assets/*
id=$(gh release view "$tag" --json databaseId --jq '.databaseId')
gh api "$repo/releases/$id" > draft.json
node --input-type=module <<'JS'
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { createHash } from 'node:crypto';
const draft = JSON.parse(readFileSync('draft.json'));
assert.ok(draft.draft && draft.prerelease && draft.target_commitish === process.env.GITHUB_SHA && draft.tag_name === 'v' + process.env.VERSION);
assert.deepEqual(draft.assets.map(a => a.name).sort(), readdirSync('assets').sort());
for (const asset of draft.assets) {
  assert.equal(asset.state, 'uploaded');
  assert.equal(asset.digest, 'sha256:' + createHash('sha256').update(readFileSync('assets/' + asset.name)).digest('hex'));
}
JS
node scripts/development-publication.mjs
publish_image "$VERSION"
gh api --method PATCH "$repo/releases/$id" -F draft=false -F prerelease=true -f make_latest=false \
  | jq -e '.draft == false and .prerelease == true and .tag_name == ("v" + env.VERSION)'
test "$(gh api "$repo/commits/$tag" --jq .sha)" = "$GITHUB_SHA"
node scripts/development-publication.mjs
publish_image dev