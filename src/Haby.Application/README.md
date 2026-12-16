# Application layer

This project implements Haby's Provider-neutral application contracts and orchestration.
Providers interpret their own typed Resource inputs and evidence. Haby retains the
frozen Plan, full graph, generation authority and delivery policy.

The durable Plan and generation lifecycle is documented in [ADR-071](../../docs/adr/0071-direct-plans-and-workload-adoption.md).
The older in-memory desired-state checkpoint lives in the shared test fixtures.
