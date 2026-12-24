#!/usr/bin/env bash
set -euo pipefail
skopeo --version

case "$1" in
  build)
    mkdir context
    tar -xzf assets/haby-server-linux-x64.tar.gz -C context haby-server
    # The Linux AMD64 .NET 10 Noble runtime-deps base has no .NET runtime or SDK.
    cat > context/Dockerfile <<'EOF'
FROM mcr.microsoft.com/dotnet/runtime-deps@sha256:008af12c19b7cceaddfe20dfdf29aec0ef2d65e8f70d540e418b8897969862b5
COPY --chmod=755 haby-server /usr/local/bin/haby-server
USER app
ENTRYPOINT ["/usr/local/bin/haby-server"]
EOF
    docker buildx build --platform linux/amd64 --provenance=false --sbom=false \
      --label "org.opencontainers.image.source=https://github.com/hamstix/haby" \
      --label "org.opencontainers.image.revision=$GITHUB_SHA" --label "org.opencontainers.image.version=$VERSION" \
      --output type=oci,dest=image.tar context
    skopeo inspect --raw oci-archive:image.tar > image-manifest.json
    jq -e '.schemaVersion == 2 and .config.digest and (.layers|length > 0)' image-manifest.json >/dev/null
    echo "digest=sha256:$(sha256sum image-manifest.json | cut -d' ' -f1)" >> "$GITHUB_OUTPUT"
    ;;
  verify)
    test "sha256:$(skopeo inspect --raw oci-archive:image.tar | sha256sum | cut -d' ' -f1)" = "$IMAGE_DIGEST"
    skopeo copy oci-archive:image.tar docker-daemon:haby-development:verified
    docker inspect haby-development:verified | jq -e '.[0] | .Os=="linux" and .Architecture=="amd64" and
      .Config.Labels["org.opencontainers.image.version"]==env.VERSION and
      .Config.Labels["org.opencontainers.image.revision"]==env.GITHUB_SHA' >/dev/null
    id=$(docker create haby-development:verified)
    trap 'docker rm "$id" >/dev/null' EXIT
    docker cp "$id:/usr/local/bin/haby-server" image-server
    cmp image-server server/haby-server
    node verifier/verify-development-host.mjs "$VERSION" "$(pg_config --bindir)" haby-development:verified
    ;;
  *) exit 2 ;;
esac