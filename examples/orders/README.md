# Orders

One configured Workload uses the dedicated login delivered by Haby. Image
`v1` writes order `demo` once and reads its UUID. Image `v2` opens a read-only
transaction and must find the same order. TCP readiness on port 8080 starts
after the identity check and the transaction commit. The service exposes no
order API. It logs one safe line per successful startup.

**Rehearsal status**. The Windows packaged tools, setup through manifest
import and the database logic have separate local checks. The complete Linux
and Kubernetes path below still needs a disposable rehearsal. Do not treat
it as a verified installation guide.

## Prepare a disposable target

Use one private Linux AMD64 test network, Bash, Git, curl, GNU tar,
sha256sum, jq, Docker and kubectl. Start from this example's clean source
commit at the repository root. Keep its two runtime projects at that
commit. Only the sample and these dependencies are compiled.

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
- Prepare the Host's private IP in `LISTEN_IP` and an HTTPS origin such as
  `https://delivery.example.test:7443` in `ORIGIN`, resolvable by the CLI and
  Pods. Use a matching certificate chaining to a root trusted by both the
  CLI machine and the unmodified runtime image. A private CA installed only
  on the operator machine will fail. Keep the HTTP/2 Host and catalog private.
- Use a separate operator-only workspace outside the checkout. Disable shell tracing.
  Set `PRIVATE` to an absolute, owner-only directory with the provisioning
  password in `pg-password` (exact bytes, no newline), Kubernetes client
  certificate and key in `client.crt` and `client.key`, and the Kubernetes API
  CA in `cluster-ca.crt`. Set `KUBE_API` to the matching HTTPS API origin,
  `KUBECONFIG` to this cluster's private file and `CONTEXT` to its context.
  Keep credentials out of build contexts, images, logs and support bundles.

## Verify the download and build Orders

Use [development run 51821995041, attempt 1](https://github.com/hamstix/haby/actions/runs/51821995041).
The [release](https://github.com/hamstix/haby/releases/tag/v0.0.0-dev.7.1)
predates this sample. Its source SHA identifies the binaries.

```bash
set -euo pipefail
umask 077
work=$(mktemp -d)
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
git rev-parse HEAD
for image in v1 v2; do
  git archive HEAD Directory.Build.props Directory.Packages.props global.json \
    src/Haby.Configuration.{Client,Contracts} examples/orders |
    docker build -f examples/orders/Dockerfile --target "$image" -t "orders.local/orders:$image" -
done
```

Load both images under those exact tags into every test node's image store
using the cluster's local image loader. Use fresh nodes with no stale tags.
No registry push is needed. Keep the two image IDs for comparison.

## Start the packaged Host

Use a separate Host shell with the same `work` path and `LISTEN_IP`. Set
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

Wait until the Host is listening. Issue a token in that same Host shell.
The local issuer cannot initialize a fresh MasterKey catalog on its own.

```bash
"$work/haby-server" operator-token-issue --display-name orders-check --token-output-file "$work/operator.token"
```

Back in the operator shell, configure the target.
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
ctl() { "$work/habyctl" --config "$work/operator.yaml" "$@"; }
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
remain mandatory. The delivery endpoint uses system trust.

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
jq -n --arg origin "$ORIGIN" '{
  apiVersion:"haby.dev/v1alpha1",kind:"KubernetesPlacement",metadata:{name:"standard",revision:1},
  spec:{namespace:"orders",runtimeConfiguration:{endpoint:($origin+"/"),tls:{mode:"system"},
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
  k logs "$pod" -c app | sed -nE "s/^orders $1 database=orders dedicated-login=verified demo=([0-9a-f-]{36})$/\\1/p" > "$work/$1.id"
  test "$(wc -l < "$work/$1.id")" -eq 1
}
advance 1
observe v1
```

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
echo "Orders v1 → v2 kept demo $(cat "$work/v2.id")"
```

Record the source commit, binary run, platform, two image IDs and result.
Do not collect raw logs, credentials or database dumps.

## Cleanup

Stop the Host in its shell with `kill "$server_pid"` after checking that
it is still your running background job. Destroy only the dedicated test cluster and PostgreSQL
instance, including their volumes, and remove both local Orders images.
Both Resources have `retain` policy. Removing a Pod, a namespace or the
catalog alone leaves the database, order and login on PostgreSQL. Remove
the private test credentials, operator token, temporary workspace and
catalog protection material when dismantling the test environment.
