# <img src="docs/assets/haby-mark.svg" width="48" height="48" alt="" align="absmiddle"> Haby

## What is Haby?

Haby is an open source tool for deploying applications and managing their
configuration. An Application manifest describes the workloads to run, the
resources they need and how to deliver configuration to each workload.

Haby is under active development. Catalogs and contracts can change between builds.

## Features

- Review a deployment plan, commit it and execute it through `habyctl`.
- Provision resources, adopt existing ones or reference them for access only.
- Deploy Kubernetes workloads and manage their replica counts.
- Deliver configuration to workloads and pull it locally with `habydev`.

## Architecture

A single Haby Host stores deployment state in PostgreSQL. Provider adapters
manage external resources and workloads. Bindings connect resource outputs
to the configuration each workload receives. For example, an application
can use a dedicated PostgreSQL database and login without receiving the
administrator's credentials.

[Haby website](https://haby.dev/) (in development) · [Roadmap](ROADMAP.md) · [Contributing](CONTRIBUTING.md) · [Apache 2.0](LICENSE)
