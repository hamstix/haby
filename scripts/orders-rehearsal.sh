#!/usr/bin/env bash
set -euo pipefail
umask 077
exec 3>&1 >/dev/null 2>&1
phase() { current=$1; echo "Orders phase $current" >&3; }
phase source
test "$(git rev-parse HEAD)" = 497f0731edef202050463cfa41008e17feec9a98
test "$(git rev-parse HEAD^{tree})" = 950dfe52d20bcbf522d459f2a35ea579b5cca410
test -z "$(git status --porcelain)"
test "$(git rev-parse HEAD:src/Haby.Kubernetes/KubernetesRuntimeAuthenticator.cs)" = 872b90891f28ae2145a5450f924cfed0896acb12
test "$(git rev-parse HEAD:src/Haby.Configuration.Client)" = b4d842d56ddfe7c3ae72eaa2a31e67860b0542c1
echo 'Orders source 497f0731edef202050463cfa41008e17feec9a98' >&3
work=$(mktemp -d "$RUNNER_TEMP/orders.XXXXXXXX")
tag="orders-$GITHUB_RUN_ID-$GITHUB_RUN_ATTEMPT"
cluster="$tag-k3s"
cleanup() {
  local status=$? clean=0 name
  trap - EXIT INT TERM
  set +e
  for name in "$cluster"; do
    if [[ $(docker inspect -f '{{index .Config.Labels "orders.run"}}' "$name") == "$tag" ]]; then
      timeout 25 docker rm -fv "$name" || clean=1
    fi
  done
  remaining=$(docker ps -aq --filter "label=orders.run=$tag") || clean=1
  [[ -z "$remaining" ]] || clean=1
  for image in v1 v2; do
    if [[ -f "$work/$image.built" ]]; then docker image rm "orders.local/orders:$image" || clean=1; fi
  done
  if [[ "$work" == "$RUNNER_TEMP"/orders.???????? ]]; then rm -rf -- "$work" || clean=1; else clean=1; fi
  if ((clean)); then echo 'Cleanup incomplete' >&3; exit 1; fi
  echo 'Owned processes, containers and private files removed' >&3
  if ((status)); then echo "Orders failed phase $current" >&3; exit "$status"; fi
  echo 'Orders import diagnostic passed' >&3
}
trap cleanup EXIT
trap 'exit 130' INT TERM
phase checksums
version=0.0.0-dev.7.1
(
  cd "$work"
  for file in checksums.sha256 build-manifest.json haby-{server,tools}-linux-x64.tar.gz; do
    curl -fsSLo "$file" "https://github.com/hamstix/haby/releases/download/v$version/$file"
  done
  echo '356b7f807f6b35319a464b40e8c658876bb584719e2931d54822ee0111ff6756  checksums.sha256' | sha256sum -c -
  sha256sum -c --ignore-missing checksums.sha256
  jq -e --arg v "$version" '.version==$v and .run=="51821995041" and .attempt=="1" and
    .source=="484479ae0dd0fc71d9c6addf2082035d27c41e24"' build-manifest.json
  for archive in haby-*-linux-x64.tar.gz; do tar -xzf "$archive"; done
  for tool in haby-server habyctl habydev; do test "$(./"$tool" --version)" = "$version"; done
)
echo 'Verified release 0.0.0-dev.7.1 run 51821995041:1 checksums and all executable versions' >&3
phase orders-images
for image in v1 v2; do
  if docker image inspect "orders.local/orders:$image"; then exit 1; fi
  git archive HEAD Directory.Build.props Directory.Packages.props global.json \
    src/Haby.Configuration.{Client,Contracts} examples/orders |
    docker build --platform linux/amd64 --provenance=false --sbom=false -f examples/orders/Dockerfile --target "$image" -t "orders.local/orders:$image" -
  touch "$work/$image.built"
done
phase cluster
docker run -d --privileged --name "$cluster" --label "orders.run=$tag" -p 127.0.0.1:16443:6443 \
  rancher/k3s@sha256:10464930d9bad0c06aef9830e84cd4019c24ed44d5eab594efb7416119097248 server \
  --disable traefik --disable servicelb --disable metrics-server --disable coredns --disable local-storage \
  --egress-selector-mode disabled --tls-san 127.0.0.1 --write-kubeconfig-mode 600
kc() { docker exec "$cluster" /bin/kubectl --kubeconfig /etc/rancher/k3s/k3s.yaml --request-timeout=8s "$@"; }
for i in {1..90}; do kc get nodes -o name | grep -q '^node/' && break; sleep 2; done
kc --request-timeout=100s wait --for=condition=Ready nodes --all --timeout=90s
run_image_step() {
  local code
  "$@" || { code=$?; echo "Image step $current exit $code" >&3; return "$code"; }
}
phase ctr-version
run_image_step docker exec "$cluster" k3s ctr -n k8s.io version
for image in v1 v2; do
  ref="orders.local/orders:$image"
  archive="$work/$image.tar"
  remote="/var/lib/rancher/k3s/$image.tar"
  phase "save-$image"
  run_image_step docker save -o "$archive" "$ref"
  phase "archive-$image"
  config=$(tar -xOf "$archive" manifest.json | jq -er --arg ref "$ref" '
    select(length==1 and .[0].RepoTags==[$ref]) | .[0].Config')
  [[ "$config" =~ ^blobs/sha256/([a-f0-9]{64})$ || "$config" =~ ^([a-f0-9]{64})\.json$ ]]
  expected="sha256:${BASH_REMATCH[1]}"
  tar -xOf "$archive" "$config" > "$work/$image.config"
  [[ "$expected" == "sha256:$(sha256sum "$work/$image.config" | cut -d' ' -f1)" ]]
  jq -e --arg v "$image" '.os=="linux" and .architecture=="amd64" and
    .config.Entrypoint==["dotnet","Orders.dll",$v]' "$work/$image.config"
  phase "layers-$image"
  python3 -I - "$archive" "$ref" "$expected" <<'PY'
import gzip, hashlib, json, re, sys, tarfile

path, ref, expected = sys.argv[1:]
def check(ok):
    if not ok:
        raise ValueError()
def digest(stream):
    return "sha256:" + hashlib.file_digest(stream, "sha256").hexdigest()
def member(name):
    entry = tar.getmember(name)
    check(entry.isfile())
    return tar.extractfile(entry)
def data(name):
    check(tar.getmember(name).size < 4194304)
    return json.load(member(name))
def descriptor(d):
    check(re.fullmatch(r"sha256:[0-9a-f]{64}", d["digest"]))
    key = "blobs/" + d["digest"].replace(":", "/")
    check(tar.getmember(key).size == d["size"] and digest(member(key)) == d["digest"])
    return key
def inspect_index(index, depth=0):
    check(depth < 3 and index["schemaVersion"] == 2)
    item, = index["manifests"]
    if "platform" in item:
        check(item["platform"]["os"] == "linux" and item["platform"]["architecture"] == "amd64")
    body = data(descriptor(item))
    if "manifests" in body:
        return inspect_index(body, depth + 1)
    check(body["schemaVersion"] == 2 and item.get("mediaType") in (
        "application/vnd.oci.image.manifest.v1+json", "application/vnd.docker.distribution.manifest.v2+json"))
    check(descriptor(body["config"]) == image["Config"])
    check([descriptor(layer) for layer in body["layers"]] == image["Layers"])
with tarfile.open(path, "r:") as tar:
    names = tar.getnames()
    check(len(names) == len(set(names)))
    image, = data("manifest.json")
    check(image["RepoTags"] == [ref] and digest(member(image["Config"])) == expected)
    if "index.json" in names:
        inspect_index(data("index.json"))
    ids = data(image["Config"])["rootfs"]["diff_ids"]
    check(ids and len(ids) == len(image["Layers"]))
    for key, wanted in zip(image["Layers"], ids):
        layer = member(key)
        if layer.peek(2)[:2] == b"\x1f\x8b":
            layer = gzip.GzipFile(fileobj=layer)
        check(digest(layer) == wanted)
PY
  echo "Verified $image archive descriptors and layer identities" >&3
  phase "copy-$image"
  run_image_step docker cp "$archive" "$cluster:$remote"
  phase "bytes-$image"
  remote_hash=$(docker exec "$cluster" cat "$remote" | sha256sum | cut -d' ' -f1)
  [[ "$remote_hash" == "$(sha256sum "$archive" | cut -d' ' -f1)" ]]
  phase "import-$image"
  if docker exec "$cluster" k3s ctr -n k8s.io images import --local --platform linux/amd64 "$remote" 2>&1 |
      { head -c 32768 > "$work/import"; cat >/dev/null; }; then
    echo "Verified $image local import" >&3
  else
    code=$?
    category=unknown
    if grep -q '^unpacking ' "$work/import"; then category=unpack-marker
    elif grep -Eiq 'flag provided|unknown (command|flag)|not defined|usage:|executable file not found' "$work/import"; then category=cli
    elif grep -Eiq 'dial unix|connection refused|cannot connect|context deadline exceeded' "$work/import"; then category=daemon
    elif grep -Eiq 'platform' "$work/import"; then category=platform
    elif grep -Eiq 'not found|no such file|missing' "$work/import"; then category=not-found-signal
    elif grep -Eiq 'invalid tar|unrecognized image|unexpected eof|invalid archive|unsupported media' "$work/import"; then category=archive-signal
    elif grep -Eiq 'permission denied|not permitted' "$work/import"; then category=permission
    fi
    echo "Image step $current $category exit $code" >&3
    exit "$code"
  fi
  phase "namespace-$image"
  run_image_step docker exec "$cluster" k3s ctr -n k8s.io images list -q > "$work/$image.names"
  grep -Fxq "$ref" "$work/$image.names"
  phase "cri-$image"
  run_image_step docker exec "$cluster" k3s crictl images -o json > "$work/$image.cri"
  jq -e --arg ref "$ref" --arg id "$expected" '
    [.images[] | select(any(.repoTags[]?; .==$ref))] | length==1 and .[0].id==$id' "$work/$image.cri"
  echo "Verified $image namespace and CRI tag with config $expected" >&3
done
