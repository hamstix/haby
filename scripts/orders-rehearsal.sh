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
pg="$tag-pg"
cleanup() {
  local status=$? clean=0 name
  trap - EXIT INT TERM
  set +e
  if [[ -n ${server_pid:-} ]]; then
    if [[ $(readlink "/proc/$server_pid/exe") == "$work/haby-server" ]]; then
      kill "$server_pid"
      timeout 10 tail --pid="$server_pid" -f /dev/null
      if [[ $(readlink "/proc/$server_pid/exe") == "$work/haby-server" ]]; then kill -KILL "$server_pid"; fi
      wait "$server_pid"
    fi
    if kill -0 "$server_pid"; then clean=1; fi
  fi
  for name in "$cluster" "$pg"; do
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
  echo 'Orders rehearsal passed' >&3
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
phase postgres
PRIVATE="$work/private"
mkdir "$PRIVATE"
openssl rand -hex 32 | tr -d '\n' > "$PRIVATE/pg-password"
POSTGRES_PASSWORD=$(cat "$PRIVATE/pg-password") docker run -d --name "$pg" --label "orders.run=$tag" \
  --tmpfs /var/lib/postgresql/data -e POSTGRES_PASSWORD postgres:17.6-alpine@sha256:747d5ed1fdeeb124b880fbe3d7c6557d2c4064ae41d6b6297d417882effce4be
PG_HOST=$(docker inspect -f '{{.NetworkSettings.Networks.bridge.IPAddress}}' "$pg")
for i in {1..60}; do docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres && break; sleep 1; done
docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres
phase cluster
docker run -d --privileged --name "$cluster" --label "orders.run=$tag" -p 127.0.0.1:16443:6443 \
  rancher/k3s@sha256:10464930d9bad0c06aef9830e84cd4019c24ed44d5eab594efb7416119097248 server \
  --disable traefik --disable servicelb --disable metrics-server --disable coredns --disable local-storage \
  --egress-selector-mode disabled --tls-san 127.0.0.1 --write-kubeconfig-mode 600
kc() { docker exec "$cluster" /bin/kubectl --kubeconfig /etc/rancher/k3s/k3s.yaml --request-timeout=8s "$@"; }
for i in {1..90}; do kc get nodes -o name | grep -q '^node/' && break; sleep 2; done
kc --request-timeout=100s wait --for=condition=Ready nodes --all --timeout=90s
kc create namespace orders
KUBE_API=https://127.0.0.1:16443
tls=/var/lib/rancher/k3s/server/tls
docker exec "$cluster" cat "$tls/server-ca.crt" > "$PRIVATE/cluster-ca.crt"
docker exec "$cluster" cat "$tls/client-admin.crt" > "$PRIVATE/client.crt"
docker exec "$cluster" cat "$tls/client-admin.key" > "$PRIVATE/client.key"
run_image_step() {
  local code
  "$@" || { code=$?; echo "Image step $current exit $code" >&3; return "$code"; }
}
phase ctr-version
run_image_step timeout 20 docker exec "$cluster" /bin/ctr -n k8s.io version > "$work/ctr.version"
grep -Fxq 'Client:' "$work/ctr.version"
grep -Fxq 'Server:' "$work/ctr.version"
phase cri-ready
run_image_step timeout 20 docker exec "$cluster" /bin/crictl images -o json > "$work/cri.ready"
jq -e '.images | type=="array"' "$work/cri.ready"
echo 'Verified containerd client and server and CRI image service' >&3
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
  phase "copy-$image"
  run_image_step docker cp "$archive" "$cluster:$remote"
  phase "import-$image"
  run_image_step docker exec "$cluster" /bin/ctr -n k8s.io images import --local --platform linux/amd64 "$remote"
  phase "namespace-$image"
  run_image_step docker exec "$cluster" /bin/ctr -n k8s.io images list -q > "$work/$image.names"
  grep -Fxq "$ref" "$work/$image.names"
  phase "cri-$image"
  run_image_step docker exec "$cluster" /bin/crictl images -o json > "$work/$image.cri"
  jq -e --arg ref "$ref" --arg id "$expected" '
    [.images[] | select(any(.repoTags[]?; .==$ref))] | length==1 and .[0].id==$id' "$work/$image.cri"
  echo "Verified $image namespace and CRI tag with config $expected" >&3
done
phase delivery-tls
LISTEN_IP=$(docker inspect -f '{{.NetworkSettings.Networks.bridge.Gateway}}' "$cluster")
python3 - "$PG_HOST" "$LISTEN_IP" <<'PY'
import ipaddress, sys
pg, bridge = map(ipaddress.IPv4Address, sys.argv[1:])
assert pg != bridge and all(ip.is_private and not ip.is_loopback and not ip.is_unspecified for ip in [pg, bridge])
PY
ORIGIN="https://$LISTEN_IP:7443"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=Orders-CA \
  -addext basicConstraints=critical,CA:TRUE -keyout "$work/root.key" -out "$work/root.pem"
openssl req -new -newkey rsa:2048 -nodes -subj "/CN=$LISTEN_IP" -keyout "$work/host.key" -out "$work/host.csr"
openssl x509 -req -in "$work/host.csr" -CA "$work/root.pem" -CAkey "$work/root.key" -CAcreateserial \
  -out "$work/host.pem" -days 1 -extfile <(printf 'subjectAltName=IP:%s\nextendedKeyUsage=serverAuth\n' "$LISTEN_IP")
openssl rand -hex 32 > "$work/pfx-password"
openssl pkcs12 -export -out "$work/host.pfx" -inkey "$work/host.key" -in "$work/host.pem" -passout "file:$work/pfx-password"
KEY_FILE="$work/master"
openssl rand -out "$KEY_FILE" 32
chmod 400 "$KEY_FILE"
phase server
host() {
  Haby__PostgreSql__ConnectionString="Host=$PG_HOST;Port=5432;Database=postgres;Username=postgres;Password=$(cat "$PRIVATE/pg-password");SSL Mode=Disable" \
  Haby__SecretProtection__Mode=MasterKey Haby__SecretProtection__MasterKeyFile="$KEY_FILE" \
  Haby__Tls__CertificatePassword="$(cat "$work/pfx-password")" Haby__Port=7443 Haby__ListenAddress="$LISTEN_IP" Haby__Tls__CertificatePath="$work/host.pfx" \
  exec "$work/haby-server" "$@"
}
host &
server_pid=$!
ready() {
  timeout 5 openssl s_client -connect "$LISTEN_IP:7443" -CAfile "$work/root.pem" -verify_return_error \
    -verify_ip "$LISTEN_IP" -alpn h2 </dev/null > "$work/check" && grep -qx 'ALPN protocol: h2' "$work/check"
}
for i in {1..90}; do kill -0 "$server_pid"; ready && break; sleep 1; done
ready
phase issuance
(host operator-token-issue --display-name orders-check --token-output-file "$work/operator.token")
phase postgresql-provider
cat > "$work/operator.yaml" <<EOF
formatVersion: 1
currentContext: local
instances:
  local:
    endpoint: $ORIGIN
    tokenFile: $work/operator.token
contexts:
  local:
    instance: local
    environmentId: sandbox
EOF
ctl() {
  local code
  SSL_CERT_FILE="$work/root.pem" NO_PROXY="$LISTEN_IP" timeout 180 "$work/habyctl" --config "$work/operator.yaml" "$@" || {
    code=$?
    case "$1 $2" in
      'environment create'|'secret create'|'provider apply'|'provider check'|'provider alias'|\
      'resource-naming create'|'resource-naming select'|'placement validate'|'placement import'|'placement selection'|\
      'manifest validate'|'manifest import'|'plan create'|'plan get'|'plan check'|'plan commit'|'execute orders')
        echo "Command $1 $2 exit $code" >&3 ;;
    esac
    return "$code"
  }
}
ctl environment create sandbox
ctl secret create pg-admin --stdin < "$PRIVATE/pg-password"
ctl secret create cluster-certificate --stdin < "$PRIVATE/client.crt"
ctl secret create cluster-key --stdin < "$PRIVATE/client.key"
jq -n --arg host "$PG_HOST" '{
  apiVersion:"haby.dev/v1alpha1",kind:"Provider",metadata:{name:"pg-main",environment:"sandbox"},
  spec:{revision:1,providerKind:"postgresql/v1",configurationContract:"haby.postgresql.connection/v1",
    implementationId:"haby.postgresql.database/v1alpha1",
    properties:{host:$host,port:5432,maintenanceDatabase:"postgres",administratorUserName:"postgres",transportMode:"disable"},
    secretRefs:{"administrator-password":{secretName:"pg-admin",version:1}}}}' > "$work/pg.json"
ctl provider apply --file "$work/pg.json"
ctl provider check pg-main --revision 1
ctl provider alias set postgresql.primary --provider pg-main --revision 1 --expect-absent
echo '{"mode":"exact"}' > "$work/naming.json"
ctl resource-naming create literal --revision 1 --file "$work/naming.json"
ctl resource-naming select postgresql.primary --policy literal --revision 1 --if-absent
phase kubernetes-provider
jq -n --arg api "$KUBE_API" --rawfile ca "$PRIVATE/cluster-ca.crt" '{
  apiVersion:"haby.dev/v1alpha1",kind:"Provider",metadata:{name:"cluster",environment:"sandbox"},
  spec:{revision:1,providerKind:"kubernetes/v1",configurationContract:"haby.kubernetes.connection/v1",
    implementationId:"haby.kubernetes/v1",
    properties:{endpoint:$api,serverCaPem:$ca,tls:{mode:"customCa",revocation:"noCheck"}},
    secretRefs:{"client-certificate":{secretName:"cluster-certificate",version:1},
                "client-private-key":{secretName:"cluster-key",version:1}}}}' > "$work/cluster.json"
ctl provider apply --file "$work/cluster.json"
ctl provider check cluster --revision 1
ctl provider alias set kubernetes.primary --provider cluster --revision 1 --expect-absent
phase placement
jq -n --rawfile ca "$work/root.pem" --arg origin "$ORIGIN" '{
  apiVersion:"haby.dev/v1alpha1",kind:"KubernetesPlacement",metadata:{name:"standard",revision:1},
  spec:{namespace:"orders",runtimeConfiguration:{endpoint:($origin+"/"),tls:{mode:"custom-ca",caPem:$ca},
    client:{totalTimeoutSeconds:30}}}}' > "$work/placement.json"
ctl placement validate "$work/placement.json"
ctl placement import "$work/placement.json" --provider-alias kubernetes.primary
ctl placement selection apply environment --provider-alias kubernetes.primary --placement standard --revision 1 --expected-absence
phase plan-v1
app=examples/orders/application.json
ctl manifest validate "$app"
ctl manifest import "$app"
plan=$(ctl plan create orders --version v1 --expected-absence -o json | jq -er '.data.plan.planId')
ctl plan get "$plan"
ctl plan check "$plan"
advance() {
  phase "commit-v$1"
  ctl plan commit "$plan" -o json | jq -e --arg p "$plan" --argjson n "$1" \
    '.data.commit | .planId==$p and .generation==$n'
  phase "execute-v$1"
  ctl execute orders -o json | jq -e --arg p "$plan" --argjson n "$1" \
    '.outcome=="applied" and .data.planId==$p and .data.generation==$n'
}
k() { kc -n orders "$@"; }
observe() {
  phase "observe-$1"
  local pod
  k get deployments -o json | jq -er --arg image "orders.local/orders:$1" '
    select(.items|length==1) | .items[0] |
    select(.spec.template.spec.containers[0].image==$image) | .metadata.uid | select(length>0)' > "$work/$1.deploy"
  k get pods -o json | jq -er --arg image "orders.local/orders:$1" '
    [.items[] | select(.metadata.deletionTimestamp==null and .spec.containers[0].image==$image
      and .status.containerStatuses[0].ready==true)] | select(length==1) | .[0] |
    [.metadata.name,.metadata.uid,.status.containerStatuses[0].imageID] |
    select(all(.[]; type=="string" and length>0)) | @tsv' > "$work/$1.pod"
  pod=$(cut -f1 "$work/$1.pod")
  k get pod "$pod" -o json | jq -e '
    .spec | .automountServiceAccountToken==false and (.serviceAccountName|length>0) and
    any(.volumes[]; .name=="haby-runtime-token" and
      any(.projected.sources[]; .serviceAccountToken.path=="token" and (.serviceAccountToken.audience|length>0))) and
    any(.containers[0].volumeMounts[]; .name=="haby-runtime-token" and .readOnly and .mountPath=="/var/run/haby/runtime") and
    any(.containers[0].env[]; .name=="HABY_RUNTIME_BOOTSTRAP" and (.value|length>0))'
  k logs "$pod" -c app | sed -nE "s/^orders $1 database=orders dedicated-login=verified demo=([0-9a-f-]{36})$/\\1/p" > "$work/$1.id"
  test "$(wc -l < "$work/$1.id")" -eq 1
}
advance 1
observe v1
phase plan-v2
jq '.applicationVersion="v2" | .manifest.spec.components.api.workloads.main.properties.image.reference="orders.local/orders:v2"' \
  "$app" > "$work/v2.json"
ctl manifest validate "$work/v2.json"
ctl manifest import "$work/v2.json"
plan=$(ctl plan create orders --version v2 --expected-generation 1 -o json | jq -er '.data.plan.planId')
ctl plan get "$plan"
ctl plan check "$plan"
advance 2
observe v2
cmp "$work/v1.deploy" "$work/v2.deploy"
for field in 2 3; do
  test "$(cut -f"$field" "$work/v1.pod")" != "$(cut -f"$field" "$work/v2.pod")"
done
cmp "$work/v1.id" "$work/v2.id"
phase verify
uuid=$(cat "$work/v2.id")
[[ $uuid =~ ^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$ ]]
for v in v1 v2; do
  image=$(cut -f3 "$work/$v.pod" | sha256sum | cut -d' ' -f1)
  [[ $image =~ ^[0-9a-f]{64}$ ]]
  echo "$v Applied, projected credential and stock TokenReview delivery verified by startup; observed image ID SHA256 $image" >&3
done
echo "Verified same Deployment, new Pod and image, orders dedicated login, same demo UUID $uuid" >&3
