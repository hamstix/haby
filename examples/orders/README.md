# Orders

One configured Workload uses the dedicated login delivered by Haby. Image
`v1` writes order `demo` once and reads its UUID. Image `v2` opens a read-only
transaction and must find the same order. TCP readiness on port 8080 starts
after the identity check and the transaction commit. The service exposes no
order API. It logs one safe line per successful startup.

[Rehearsal 51917749506, attempt 1](https://github.com/hamstix/haby/actions/runs/51917749506)
used [Orders at 497f0731](https://github.com/hamstix/haby/tree/497f0731edef202050463cfa41008e17feec9a98/examples/orders)
and the released Linux AMD64 binaries for `0.0.0-dev.7.1`. Both generations
reached Applied. The Deployment kept its UID, the Pod and image changed,
and both startups reported the same UUID. The disposable resources were
removed. This covers one fresh installation and an image update. It does
not establish production suitability, recovery or a cluster upgrade path.

## Prepare a disposable target

Use an isolated Linux AMD64 runner with Bash, curl, GNU tar, timeout,
sha256sum, jq, OpenSSL, Docker with BuildKit and Buildx, and kubectl. The rehearsal ran on Ubuntu
24.04 with PostgreSQL 17.6 and a single K3s v1.35.0-k3s1 Docker node.
Use a fresh disposable runner that permits the privileged K3s container.
The [exact runner setup](https://github.com/hamstix/haby/blob/314db002a3fa381d0974b60e5e145a36e1343c9b/scripts/orders-rehearsal.sh)
pins both server images. It runs in Actions and destroys its own resources
on exit. Use the steps below for an interactive check.

- Use a new PostgreSQL 17 cluster with password authentication, an empty
  Haby catalog and no `orders` database. Haby needs a provisioning account
  (`postgres` here). The Host and Pods must reach the **same** server at
  `$PG_HOST:5432`. This example disables PostgreSQL TLS **only** on this
  isolated network. Never point it at a shared or production server.
- Use an empty `orders` namespace on a disposable Kubernetes cluster with
  projected ServiceAccount tokens. Pin a private kubeconfig and context.
  The Haby Provider identity needs authenticated SelfSubjectReview,
  TokenReview creation, management of Deployments and ServiceAccounts in
  this namespace and read access to Pods and ReplicaSets. A Provider check
  alone does not prove these rights. Do not give them to Orders.
- Set `cluster` to the dedicated K3s container name. The rehearsal used its
  Docker bridge gateway as `LISTEN_IP` and the PostgreSQL container's private
  address as `PG_HOST`. Check the Pod can reach the gateway on TCP 7443 and
  PostgreSQL on TCP 5432. Keep the Kubernetes API on the runner loopback.
- Prepare an HTTPS Host certificate with the private `LISTEN_IP` in an IP
  subject alternative name. Keep the PFX, password and CA signing key private.
  Give the operator only the public delivery CA certificate as `root.pem`
  for trust. The CLI and the Pod use this CA explicitly. The container's
  system trust store is unchanged. The Kubernetes API uses a separate CA.
- Use a separate operator-only workspace outside the checkout. Disable shell tracing.
  Set `PRIVATE` to an absolute, owner-only directory with the provisioning
  password in `pg-password` (exact bytes, no newline), Kubernetes client
  certificate and key in `client.crt` and `client.key`, and the Kubernetes API
  CA in `cluster-ca.crt` and delivery CA in `root.pem`. Set `KUBE_API` to the matching HTTPS API origin,
  `KUBECONFIG` to this cluster's private file and `CONTEXT` to its context.
  Keep credentials out of build contexts, images, logs and support bundles.

## Verify the download and build Orders

Choose **one** source below. Start in a private operator shell. Use a fresh
temporary directory outside the checkout. Only Orders and its runtime
dependencies are compiled.

```bash
set -euo pipefail
umask 077
work=$(mktemp -d)
ORIGIN="https://${LISTEN_IP:?}:7443"
cp "${PRIVATE:?}/root.pem" "$work/root.pem"
```

### Development releases with the Orders archive

Use the tag and checksums from **one** verified GitHub pre-release. Set
`version` to its version without the leading `v` and `CHECKSUMS_SHA256` to the
trusted SHA-256 digest of that release's checksum list. This route needs
no repository checkout or local .NET SDK. The archive contains the build
inputs and this walkthrough. The historical rehearsal below predates it.

```bash
[[ ${version:?} =~ ^0\.0\.0-dev\.[1-9][0-9]*\.[1-9][0-9]*$ ]]
[[ ${CHECKSUMS_SHA256:?} =~ ^[0-9a-f]{64}$ ]]
(
  cd "$work"
  for file in checksums.sha256 build-manifest.json haby-{server,tools}-linux-x64.tar.gz haby-orders-source.tar.gz; do
    curl -fsSLo "$file" "https://github.com/hamstix/haby/releases/download/v$version/$file"
  done
  echo "$CHECKSUMS_SHA256  checksums.sha256" | sha256sum -c -
  for file in build-manifest.json haby-{server,tools}-linux-x64.tar.gz haby-orders-source.tar.gz; do
    grep -F "  $file" checksums.sha256 | sha256sum -c -
  done
  jq -e --arg v "$version" '.version==$v and (.source|test("^[0-9a-f]{40}$")) and
    .sample.name=="haby-orders-source.tar.gz" and .sample.source==.source' build-manifest.json
  for archive in haby-*-linux-x64.tar.gz; do tar -xzf "$archive"; done
  for tool in haby-server habyctl habydev; do test "$(./"$tool" --version)" = "$version"; done
  mkdir sample
  tar -xzf haby-orders-source.tar.gz -C sample
)
```

### Reproduce the historical rehearsal

Use [development run 51821995041, attempt 1](https://github.com/hamstix/haby/actions/runs/51821995041).
The [release](https://github.com/hamstix/haby/releases/tag/v0.0.0-dev.7.1)
predates this sample. Its source SHA identifies the binaries. The Client,
Contracts and root build files are identical at both commits. Start at the
root of a Git repository containing the pinned sample commit.

```bash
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
sample=497f0731edef202050463cfa41008e17feec9a98
mkdir "$work/sample"
git archive "$sample" Directory.Build.props Directory.Packages.props global.json \
  src/Haby.Configuration.{Client,Contracts} examples/orders | tar -xf - -C "$work/sample"
```

### Build the two local images

Continue in the same shell after completing one download route. Build from
the clean extracted sample only. Do not copy any credentials into it.

```bash
cd "$work/sample"
for image in v1 v2; do
  if docker image inspect "orders.local/orders:$image" >/dev/null 2>&1; then exit 1; fi
  docker build --platform linux/amd64 --provenance=false --sbom=false \
    -f examples/orders/Dockerfile --target "$image" -t "orders.local/orders:$image" .
done
```

## Load both images locally

Use a fresh node with no stale tags. Invoke the packaged aliases directly
inside the K3s container. In this image, nesting `ctr` under `k3s` failed
even for the version check. Do not push images or change the pull policy.
Require both local tags in the Kubernetes namespace of containerd and match
their CRI identities to the exact saved image configurations.

```bash
timeout 20 docker exec "$cluster" /bin/ctr -n k8s.io version > "$work/ctr.version"
grep -Fxq 'Client:' "$work/ctr.version"
grep -Fxq 'Server:' "$work/ctr.version"
timeout 20 docker exec "$cluster" /bin/crictl images -o json > "$work/cri.ready"
jq -e '.images | type=="array"' "$work/cri.ready"
for image in v1 v2; do
  ref="orders.local/orders:$image"
  archive="$work/$image.tar"
  remote="/var/lib/rancher/k3s/$image.tar"
  docker save -o "$archive" "$ref"
  config=$(tar -xOf "$archive" manifest.json | jq -er --arg ref "$ref" '
    select(length==1 and .[0].RepoTags==[$ref]) | .[0].Config')
  [[ "$config" =~ ^blobs/sha256/([a-f0-9]{64})$ || "$config" =~ ^([a-f0-9]{64})\.json$ ]]
  expected="sha256:${BASH_REMATCH[1]}"
  tar -xOf "$archive" "$config" > "$work/$image.config"
  [[ "$expected" == "sha256:$(sha256sum "$work/$image.config" | cut -d' ' -f1)" ]]
  jq -e --arg v "$image" '.os=="linux" and .architecture=="amd64" and
    .config.Entrypoint==["dotnet","Orders.dll",$v]' "$work/$image.config"
  docker cp "$archive" "$cluster:$remote"
  docker exec "$cluster" /bin/ctr -n k8s.io images import --local --platform linux/amd64 "$remote"
  docker exec "$cluster" /bin/ctr -n k8s.io images list -q > "$work/$image.names"
  grep -Fxq "$ref" "$work/$image.names"
  docker exec "$cluster" /bin/crictl images -o json > "$work/$image.cri"
  jq -e --arg ref "$ref" --arg id "$expected" '
    [.images[] | select(any(.repoTags[]?; .==$ref))] | length==1 and .[0].id==$id' "$work/$image.cri"
done
```

## Start the packaged Host

Use a separate Host shell with the same absolute `work` path and `LISTEN_IP`.
Use the private PostgreSQL address above and the fresh `postgres` catalog. Set
`KEY_FILE` to the absolute path of a dedicated 32-byte cryptographically
random binary key mounted read-only for the Host identity. Keep it separate
from the database. The default Plaintext mode exposes recoverable secrets
to catalog and backup readers. Select MasterKey before the first migration.
Supply `Haby__PostgreSql__ConnectionString` for the fresh catalog,
`Haby__Tls__CertificatePath` for its PFX and
`Haby__Tls__CertificatePassword` through private environment injection.
Never pass this environment to Docker or Orders.

```bash
umask 077
export Haby__Port=7443 Haby__ListenAddress="$LISTEN_IP"
export Haby__SecretProtection__Mode=MasterKey Haby__SecretProtection__MasterKeyFile="${KEY_FILE:?}"
"$work/haby-server" &
server_pid=$!
```

Wait for startup, then verify the IP, certificate chain and HTTP/2
negotiation. Issue a token in that same Host shell only after this succeeds.
The local issuer cannot initialize a fresh MasterKey catalog on its own.

```bash
if timeout 5 openssl s_client -connect "$LISTEN_IP:7443" -CAfile "$work/root.pem" -verify_return_error \
    -verify_ip "$LISTEN_IP" -alpn h2 </dev/null > "$work/check" && grep -qx 'ALPN protocol: h2' "$work/check"; then
  "$work/haby-server" operator-token-issue --display-name orders-check --token-output-file "$work/operator.token"
else
  echo 'Host verification failed. Stop here and clean up.' >&2
fi
```

Continue in the operator shell only if token issuance succeeded.
Use a path without YAML special characters. Keep this the only operator.

```bash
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
ctl() { SSL_CERT_FILE="$work/root.pem" NO_PROXY="$LISTEN_IP" "$work/habyctl" --config "$work/operator.yaml" "$@"; }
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
```

Exact naming is required. The database is `orders`. The database owner is
the generated `haby_a_` login with 48 lowercase hex digits. The service
compares the delivered username to the session user, current user and actual
database owner, refusing cluster administration flags and role memberships.
The login owns this one database. It can change its schema.

The next commands assume a disposable API CA without a revocation service.
`noCheck` applies only to its revocation policy. Chain and hostname checks
remain mandatory. The Placement below supplies the public delivery
CA to the runtime via `custom-ca`. Never include the CA key here.

```bash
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
jq -n --rawfile ca "$work/root.pem" --arg origin "$ORIGIN" '{
  apiVersion:"haby.dev/v1alpha1",kind:"KubernetesPlacement",metadata:{name:"standard",revision:1},
  spec:{namespace:"orders",runtimeConfiguration:{endpoint:($origin+"/"),tls:{mode:"custom-ca",caPem:$ca},
    client:{totalTimeoutSeconds:30}}}}' > "$work/placement.json"
ctl placement validate "$work/placement.json"
ctl placement import "$work/placement.json" --provider-alias kubernetes.primary
ctl placement selection apply environment --provider-alias kubernetes.primary --placement standard --revision 1 --expected-absence
```

## Install, observe and update

Use the same Bash session. Validate and import the Application, then review
the Plan before committing. Verify the database and login targets, namespace
and image. The `settings` document receives `/Connection` from the local login
binding at startup. No application password belongs in this file.

```bash
app=examples/orders/application.json
ctl manifest validate "$app"
ctl manifest import "$app"
plan=$(ctl plan create orders --version v1 --expected-absence -o json | jq -er '.data.plan.planId')
ctl plan get "$plan"
ctl plan check "$plan"
```

Only after confirming that Plan, run the following. Expect the same Plan
ID and an Applied generation. The CLI writes its target to stderr. On a
failure or interrupted response stop and inspect the exact deployment with
`ctl deployment generation get <deployment-id> <generation>`. Do not
automatically repeat an uncertain operation.

```bash
advance() {
  ctl plan commit "$plan" -o json | jq -e --arg p "$plan" --argjson n "$1" \
    '.data.commit | .planId==$p and .generation==$n'
  ctl execute orders -o json | jq -e --arg p "$plan" --argjson n "$1" \
    '.outcome=="applied" and .data.planId==$p and .data.generation==$n'
}
k() { kubectl --kubeconfig "${KUBECONFIG:?}" --context "${CONTEXT:?}" -n orders "$@"; }
observe() {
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
```

The stock Host authenticates the projected Pod credential with Kubernetes
TokenReview before configuration delivery. The checks above verify the
projection and successful startup. They do not capture tokens or depend on
an API audit log.

Change only the Application version and image. Verify the same Resources
are reused and the new image is `orders.local/orders:v2`.

```bash
jq '.applicationVersion="v2" | .manifest.spec.components.api.workloads.main.properties.image.reference="orders.local/orders:v2"' \
  "$app" > "$work/v2.json"
ctl manifest validate "$work/v2.json"
ctl manifest import "$work/v2.json"
plan=$(ctl plan create orders --version v2 --expected-generation 1 -o json | jq -er '.data.plan.planId')
ctl plan get "$plan"
ctl plan check "$plan"
```

After review, require the same Deployment UID, a new Pod UID and image ID,
and the exact same order.

```bash
advance 2
observe v2
cmp "$work/v1.deploy" "$work/v2.deploy"
for field in 2 3; do
  test "$(cut -f"$field" "$work/v1.pod")" != "$(cut -f"$field" "$work/v2.pod")"
done
cmp "$work/v1.id" "$work/v2.id"
echo "Orders v1 to v2 kept demo $(cat "$work/v2.id")"
```

Record the source commit, binary run, platform, two image IDs and result.
Do not collect raw logs, credentials or database dumps.

## Cleanup

On success or failure, stop the Host in its shell with `kill "$server_pid"` after checking that
it is still your running background job. Destroy only the dedicated test cluster and PostgreSQL
instance, including their volumes, imported archives and containerd state.
Remove only the local tags `orders.local/orders:v1` and `orders.local/orders:v2`
created above. Leave the sample directory before deleting the private workspace.
Both Resources have `retain` policy. Removing a Pod, a namespace or the
catalog alone leaves the database, order and login on PostgreSQL. Remove
the private test credentials, operator token, temporary workspace and
catalog protection material when dismantling the test environment.
