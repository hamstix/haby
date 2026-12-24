# Haby delivery roadmap

P3 established the basic deployment workflow. P4 now supports configuration
updates for installed Applications. The remaining P4 backlog covers changes
to running installations and lifecycle qualification. Standard Providers stay in P5.

| Stage | Outcome | Status |
| --- | --- | --- |
| [P1](https://github.com/hamstix/haby/milestone/2) and [P2](https://github.com/hamstix/haby/milestone/3) | Resource provisioning and Application configuration | Baseline delivered |
| [P3](https://github.com/hamstix/haby/milestone/4) | Workload lifecycle, including the P3.5 simplifications | Baseline delivered |
| [P4](https://github.com/hamstix/haby/milestone/6) | Application lifecycle and configuration updates | Configuration updates delivered, lifecycle backlog open |
| [P5](https://github.com/hamstix/haby/milestone/5) | Standard Providers | Deferred |

This is a work plan. The [operator guide](docs/development/alpha-operator-local.md)
and [architecture decisions](docs/adr/) describe supported operations and
constraints. The [previous roadmap](https://github.com/hamstix/haby/blob/addea8ae1d0ec61c150f31feaaadeb67bdea0ceb/ROADMAP.md)
preserves the detailed delivery history. Earlier references to the standard
Provider milestone as P4 now refer to P5.

## P3 - Workload lifecycle

The baseline covers independent immutable Plans, Commit, generation execution,
configuration delivery and bounded Workload updates. It includes direct
adoption, Resource reuse, explicit exports, typed parameters, developer
configuration pull and installation-wide secret protection. The P3.5 work
is part of this baseline.

[Reference retirement](https://github.com/hamstix/haby/pull/417) uses the
ordinary manifest update for supported Workloads. The old recipient keeps
access until safe retirement. A later reintroduction creates a new association
without reviving prior grants. Unconfirmed unmanaged recipients remain blocked.

Deployment updates support selected changes such as image replacement and
parameter-driven configuration refresh. The existing acquisition path can
select ordinary and headless Services independently, as well as an optional
Ingress. P4 addresses changes to these objects after deployment.

## P4 - Application lifecycle and configuration updates

[Open P4 backlog](https://github.com/hamstix/haby/milestone/6).
The seven configuration tasks are complete. The remaining lifecycle decisions
are accepted for implementation. Their commands are planned until delivered.

### 1. Refresh affected Applications

The [batch implementation](https://github.com/hamstix/haby/pull/437) completes this block.
See [ADR-078](docs/adr/0078-named-configuration-profile-variants.md)
and [ADR-079](docs/adr/0079-application-reconfiguration.md) for the accepted contracts.

| Order | Issue | Operator outcome |
| --- | --- | --- |
| 1 | [#430](https://github.com/hamstix/haby/issues/430) Named variants | Select `serilog debug` while Haby pins immutable content. |
| 2 | [#429](https://github.com/hamstix/haby/issues/429) One local decision | Use, disable or inherit a Profile without losing unrelated decisions. |
| 3 | [#428](https://github.com/hamstix/haby/issues/428) Effective Profiles | Explain the winning scope and preview a change against Applied and desired state. |
| 4 | [#420](https://github.com/hamstix/haby/issues/420) Single Application | Run `habyctl reconfigure orders` with the same manifest and image. Roll out only affected Workloads. |
| 5 | [#419](https://github.com/hamstix/haby/issues/419) Connections | Adopt a confirmed endpoint or authorized credential change while preserving Resource identity. |
| 6 | [#418](https://github.com/hamstix/haby/issues/418) Impact | Use `habyctl reconfigure --all --preview` to distinguish dependencies from actual changes. |
| 7 | [#421](https://github.com/hamstix/haby/issues/421) Batch | Select names, a Provider, a Profile or the Environment. Apply owners before consumers and retry only outstanding work. |

Editing settings does not start a rollout. Combine edits and apply explicitly.
Keep the existing [declarative assignment path](docs/development/136-scoped-profile-assignments.md)
for automation. Use one ordinary Plan per Application. Preserve unchanged
recipients and skip unnecessary restarts for overridden defaults and
management-only changes. Keep the CLI short and the Host authoritative.
Batch catalog reads and measure repeated work before adding infrastructure.

### 2. Operate an existing installation

[First-install lookup](https://github.com/hamstix/haby/issues/439) and
[named Services and Ingresses](https://github.com/hamstix/haby/issues/423)
are complete. The remaining work follows [ADR-080](docs/adr/0080-installed-application-lifecycle.md),
[ADR-081](docs/adr/0081-resource-acquisition.md) and [ADR-082](docs/adr/0082-provider-neutral-operator-cli.md).

Keep the Resource-to-Binding model across acquisition and reconfiguration.
Omitted first acquisition requests Provision. Adopt and Reference are always
explicit per Resource or exact group, including access-only types. One
ProviderInstance may serve different modes concurrently. Reuse existing
choices on updates. Replace use-only Resource Import with Reference under
[ADR-033](docs/adr/0033-development-compatibility-and-catalog-resets.md).
Verify database provisioning with a shared application login and no account changes.

[Resource acquisition](https://github.com/hamstix/haby/issues/445),
[Provider-neutral CLI](https://github.com/hamstix/haby/issues/448) and
[conditional shared secrets](https://github.com/hamstix/haby/issues/450) are complete.
[ADR-083](docs/adr/0083-bounded-generation-verification.md) takes priority
across the lifecycle. Make Applied and Desired self-contained. Track partial
effects in the existing journal and share unchanged facts by direct reference.
Ordinary operations and restart must work without reading historical generations.
  Within #455 use one Workload planner for initial, completed and interrupted
  installations. Calculate outstanding effects from confirmed state. Support
  `habyctl plan create orders --version 1.0.3 --supersede` without manual IDs.
  Repeating execution after transport loss must reconcile the same accepted
  generation. Retire the separate Corrective Update path after parity checks.
  Reduce repeated validation in Submit and Wait. Target 500 commands
for the single configured Workload image change defined in ADR-083 and set
regression thresholds from measurements. Keep #425 on hold until this work lands,
then verify Scale against the same history and width controls.

| Order | Work | Acceptance boundary |
| --- | --- | --- |
| 1 | [#455](https://github.com/hamstix/haby/issues/455) Bounded generation verification | Verify current state and direct dependencies without replaying completed history. Measure per-RPC cost across equivalent updates before resuming #425. |
| 2 | [#425](https://github.com/hamstix/haby/issues/425) Stop, Start, Restart and Scale | Save live desired replicas once. Update at zero, allow external migrations and explicitly resume the updated version with the same stop reference. |
| 3 | [#456](https://github.com/hamstix/haby/issues/456) First development build | Verify Linux and Windows x64 server and tool archives, then publish selected development builds as GitHub pre-releases and Linux AMD64 images on GHCR. |
| 4 | [#457](https://github.com/hamstix/haby/issues/457) Orders quickstart | Install the downloaded build, provision a PostgreSQL database and login, verify a real write and read, then update the image and confirm data survives. |
| 5 | [#458](https://github.com/hamstix/haby/issues/458) Workload labels and selectors | Declare the same labels and selectors for fresh and adopted Workloads. Prove exclusive selection and preserve Service routing. |
| 6 | [#459](https://github.com/hamstix/haby/issues/459) Explicit Deployment replacement on Adopt | Verify effective Placement and every live Pod input before deletion. Preserve Services and mounted data across a confirmed same-name replacement. |
| 7 | [#422](https://github.com/hamstix/haby/issues/422) Deployment changes | Separate scaling and policy edits from template rollouts. Preserve UID and unchanged configuration delivery. |
| 8 | [#424](https://github.com/hamstix/haby/issues/424) Release composition | Add, change and retire members together, including the first and last Workload. Preserve peers and retire obsolete access safely. |
| 9 | [#426](https://github.com/hamstix/haby/issues/426) Uninstall and reinstall | Preview effects, protect consumers, retain data and reconnect with fresh grants. |
| 10 | [#427](https://github.com/hamstix/haby/issues/427) Operator walkthrough | Run one public CLI scenario on disposable PostgreSQL and Kubernetes, including interruption and recovery. No purge prerequisite. |
| 11 | [#440](https://github.com/hamstix/haby/issues/440) Resource deletion policy and purge | Default to Retain. Guard explicit purge and supported automatic deletion against live use and concurrent claims. |
| 12 | [#441](https://github.com/hamstix/haby/issues/441) PostgreSQL deletion and Provider guide | Implement verified physical deletion for eligible provisioned and adopted assets and document the adapter contract. |

[ADR-085](docs/adr/0085-workload-selectors-and-adoption-replacement.md)
limits replacement to explicit Adopt. Ordinary updates still refuse immutable
selector changes. An incomplete Placement or missing environment variable,
volume or mount blocks deletion.

Use the [Kubernetes ownership rules](docs/adr/0049-kubernetes-object-ownership-and-uncertain-writes.md)
and [readiness and retirement rules](docs/adr/0051-workload-readiness-wait-and-retirement.md).
Keep one representative end-to-end path with focused negative tests. The
supported field inventory and evidence must distinguish declaration parsing,
initial acquisition and subsequent updates.

## P5 - Standard Providers

Select capabilities from concrete adoption requirements. Candidates include
RabbitMQ credentials and topology, HTTP/auth configuration and targeted
PostgreSQL extensions. Redis remains downstream. Existing adapter maintenance
and Provider-neutral fixes can proceed without starting a new standard Provider.

Each supported mode needs typed inputs and outputs, authorized credentials,
configuration rendering, restart and failure semantics, and real-client
evidence. Follow the [Provider guide](docs/development/provider-authoring.md).
Configuration-only integrations need no artificial provisioning effect.

## Development builds and future releases

[ADR-084](docs/adr/0084-development-builds.md) covers explicitly selected
development builds. Publish four archives, a build manifest and checksums
through GitHub Releases as pre-releases. Distribute the matching Linux
image through GHCR. The website hosts installation instructions and one
current Application schema. The first build can precede both the website
and Orders. Include Orders once available and link to its verified revision.

The catalog and contracts can change between builds under
[ADR-033](docs/adr/0033-development-compatibility-and-catalog-resets.md).
No public alpha is scheduled. Revisit it separately after #457, #422, #424,
#426 and #427, with exact release and installation qualification.

## Release requirements and deferred work

- **Before production**, deliver [#415](https://github.com/hamstix/haby/issues/415)
  for populated storage-mode migration and master-key rotation. Preserve
  [same-policy backup recovery](docs/adr/0077-installation-secret-protection-and-recovery.md).
  Administrative key changes and Application credential updates are separate.
- Keep documented installation, upgrade and recovery procedures, supported
  versions, audit, redaction, operational diagnostics and distribution checks.
  The manual cleanup tracked historically under [#174](https://github.com/hamstix/haby/issues/174)
  is separate from delivered functionality.
- Follow the [PostgreSQL qualification policy](docs/development/postgresql-block-qualification.md)
  and [suite selection](docs/development/297-nightly-postgresql.md). Retain
  all applicable non-PostgreSQL PR and Merge gates. Reserve full PostgreSQL
  for nightly, declared blocks and exact release/install Final qualification.
- Keep the separate post-P4 real-cluster mass-start rehearsal under
  [#217](https://github.com/hamstix/haby/issues/217). Exercise at least 150
  concurrent clients with two mandatory documents each. Verify healthy
  startup deadlines and constrained overload, bounded queues, concurrency,
  memory, credential lifetimes, cancellation and TokenReview counts. Record
  exact revision, settings, payloads, latency, retries and omissions. Repeat
  after material runtime changes. Ordinary CI cannot substitute for this run.
- Deferred backlog includes shell completion, single-command apply, broader
  Resource reconciliation and rotation, scaling and availability, versioned
  SDK and API contracts, additional document formats, administration UI,
  external secret stores and optional publication integrations.

See [CONTRIBUTING](CONTRIBUTING.md), the [agent workflow](docs/development/agent-coding-workflow.md),
[Application contract](docs/architecture/application-manifest-v1alpha1.md)
and [design and execution cost guidance](docs/adr/0069-simple-designs-and-execution-cost.md).
