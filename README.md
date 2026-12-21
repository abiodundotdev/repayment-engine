# repayment-engine

A **loan servicing microservice** in C# on .NET 10. Once a loan is disbursed, this service owns everything that happens until it is closed: the repayment schedule, how each payment is split, late fees, arrears (days past due), early-settlement quotes and settlement. Payments arrive over REST or from **Kafka** (`payments.received`), and every status change (for example a loan falling into arrears, or being settled) is published to Kafka for collections, origination and reporting.

Money logic is where lending systems get audited, so every rule here is explicit, tested and explained below.

## What it does

| Capability | How |
|---|---|
| Repayment schedules | Reducing-balance (annuity, equal monthly payments) or flat-rate, with banker's rounding and the last instalment absorbing the rounding cent |
| Payment allocation | Oldest instalment first; within an instalment: late fees, then interest, then principal |
| Overpayments | Held as customer credit, never silently kept |
| Late fees | One-off fee per instalment, charged only after a grace period (default 3 days); a daily job applies them |
| Arrears | Days past due measured from the oldest unpaid instalment; status `Current`, `InArrears` or `Settled` |
| Early settlement | Quote = remaining principal + interest accrued day by day in the current period + overdue interest + unpaid fees; later interest is waived |
| Idempotent payments | One row per (loan, provider reference); a retried payment returns the original allocation |
| Concurrency | Optimistic locking on a `Version` token, so a payment and the late-fee job can't overwrite each other |

## Allocation order

```mermaid
flowchart TD
    P[Incoming payment] --> O{Oldest unpaid instalment}
    O --> F[1. Late fee]
    F --> I[2. Interest]
    I --> PR[3. Principal]
    PR --> N{Money left?}
    N -- yes --> O
    N -- no instalments left --> C[Customer credit]
```

Clearing fees and interest before principal is the common regulatory "waterfall". Working oldest-first means a customer who pays something always reduces their arrears first.

## Design decisions

**Rich domain model.** `Loan` and `Instalment` hold the rules, so the API layer only loads, calls and saves. The domain project has no dependencies, which keeps the money rules easy to read and test.

**Decimal everywhere, banker's rounding.** No floating-point money. Rounding to even (`MidpointRounding.ToEven`) stops rounding errors drifting in one direction across thousands of loans. The annuity formula uses `Math.Pow` once, and its result is rounded straight back into `decimal`.

**Schedules that sum exactly.** The last instalment takes whatever principal is left, so the schedule always repays the principal to the cent.

**Fair early settlement.** Interest for the current period accrues by the day (`days elapsed / days in period`), and interest on future periods is waived on settlement. Flat-rate loans charge the current period in full, as flat-rate products normally do.

**Batch job that survives conflicts.** `LateFeeJob` (a hosted `BackgroundService` on a `PeriodicTimer`, also callable at `POST /jobs/late-fees`) saves each loan on its own. A loan that changes mid-run is skipped until the next run instead of failing the batch, and because each instalment records that its fee was assessed, running the job twice charges nothing twice.

**Persistence.** EF Core with PostgreSQL. Instalments are an owned collection in their own table (key: loan id + instalment number), enums are stored as strings, and every money column has explicit precision.

**Errors.** Rule violations return `422` as RFC 7807 problem details.

## API

| Method | Path | Purpose |
|---|---|---|
| `POST` | `/loans` | Disburse a loan and generate its schedule |
| `GET` | `/loans/{id}` | Loan, status, days past due and the full schedule |
| `POST` | `/loans/{id}/payments` | Apply a payment (`reference`, `amount`, `paidOn`); returns the allocation |
| `GET` | `/loans/{id}/payoff-quote?asOf=` | Early-settlement quote |
| `POST` | `/loans/{id}/settlement` | Settle for at least the quoted amount |
| `POST` | `/jobs/late-fees?asOf=` | Run the late-fee and arrears job now |
| `GET` | `/health/live`, `/health/ready` | Liveness; readiness (database and Kafka) |

```bash
curl -X POST localhost:8080/loans -H 'Content-Type: application/json' \
  -d '{"borrowerId":"b-1","principal":120000,"annualRate":0.24,"months":12,"disbursedOn":"2026-01-15","method":"ReducingBalance","currency":"NGN"}'

curl -X POST localhost:8080/loans/<id>/payments -H 'Content-Type: application/json' \
  -d '{"reference":"TRX-881","amount":11347.10,"paidOn":"2026-02-15"}'
```


## Kafka

| Topic | Direction | Key | Events |
|---|---|---|---|
| `payments.received` | consumed | loan id | `PaymentReceived` (reference, loan, amount, currency, date) from the payment platform |
| `loan.status-changed` | produced (outbox) | loan id | `LoanStatusChanged`: Current, InArrears or Settled, with the previous status, days past due, amount overdue and the origination application id. Published when the status changes or days past due crosses an arrears band (1, 8, 31, 61, 91), so a daily job never floods the topic |
| `loan.payments-applied` | produced (outbox) | loan id | `PaymentApplied`: how each payment was split (fees, interest, principal, unapplied) |
| `payments.received.DLT` | produced on failure | loan id | unknown loans, currency mismatches, payments to settled loans, malformed messages |

- **One code path.** REST and Kafka payments both go through `PaymentService`, so the allocation rules cannot drift between them.
- **Safe redelivery.** A redelivered payment is recognised by its reference and returned as a duplicate.
- **Dead letters for operations.** A payment that cannot be applied, for example to a settled loan (an overpayment to refund), goes to the dead-letter topic with the reason instead of retrying forever.
- **Outbox with the change.** Events are written to the outbox in the same transaction as the loan change and published in order per loan.
- **Shared Kafka layer.** The consumer and producer (`Infrastructure/Kafka.cs`) are the same in every service: commit after processing, retry with back-off, dead-letter topic, `traceparent` propagation, and SASL settings for managed Kafka.

## Concurrency control

| Race | Protection |
|---|---|
| Two payments land on one loan at the same moment and both read the same balance | **Optimistic concurrency.** The loan's `Version` is an EF Core concurrency token, incremented by every money change. The second commit fails with `DbUpdateConcurrencyException`; `PaymentService` then reloads the loan and re-applies its payment to the fresh balance (up to 5 attempts with jitter). Each payment is allocated exactly once against the correct balance. |
| The same payment delivered twice (webhook retry, Kafka redelivery, parallel requests) | Unique index on `(loan_id, reference)`. The loser of the insert race finds the stored payment and returns it as a duplicate. |
| The nightly late-fee job and a payment on the same loan | Same concurrency token. The job skips a loan that changed mid-run and charges it on the next run, so one conflict never fails the batch. |
| Ordering | Kafka keys payments and status events by loan id, so one consumer handles a loan's payments in order. |

## Observability

| Signal | How |
|---|---|
| Traces | OpenTelemetry, exported over OTLP to the collector and on to Jaeger. ASP.NET Core, HttpClient, EF Core and Kafka produce/consume spans; the W3C trace context is written to Kafka message headers and read back by consumers, so one trace follows a message across services. |
| Metrics | System.Diagnostics.Metrics meters exported over OTLP: ASP.NET Core, runtime and the business counters listed above, available in Prometheus through the collector. |
| Logs | Structured JSON console logs with trace and span ids (scopes included). |
| Health | `/health/live` and `/health/ready` (database and Kafka checks), used by the Kubernetes probes. |
| Application Insights | Set `APPLICATIONINSIGHTS_CONNECTION_STRING` and traces, metrics and logs are also exported to Azure Monitor. |
| Dashboards and alerts | Grafana dashboard and Prometheus SLO burn-rate alerts (see SLOs, alerting and on-call). |

## Azure

The service runs on Kafka by default and on **Azure Service Bus** when configured: the same handlers, outbox and idempotency rules, a different broker. `deploy/azure` holds the **Terraform** for a full Azure environment.

| Piece | Azure resource | Notes |
|---|---|---|
| Messaging | Azure Service Bus (Standard) topics and subscriptions | Duplicate detection on every topic (MessageId = event id, so an outbox re-publish is dropped); subscriptions dead-letter after 5 deliveries |
| Compute | AKS with workload identity, zone-spread autoscaling node pool | The pod signs in to Service Bus with a managed identity; local auth is disabled, so there are no connection strings to leak |
| Database | Azure Database for PostgreSQL Flexible Server 16 | Private access only, 14-day backups |
| Telemetry | Application Insights (workspace-based) on Log Analytics | Traces, metrics and logs exported through the Azure Monitor OpenTelemetry exporter |

How the transport switch works (`src/RepaymentEngine.Api/Infrastructure/ServiceBus.cs`):
- `ServiceBus:FullyQualifiedNamespace` (Azure, managed identity through `DefaultAzureCredential`) or `ServiceBus:ConnectionString` (local emulator) turns Service Bus on; with neither set, Kafka stays in charge.
- Publishing: `ServiceBusEventProducer` sets MessageId to the event id and the partition key to the aggregate id, so one aggregate's messages stay in order.
- Consuming: peek-lock with explicit settlement. A handled message is completed; an unreadable or invalid one is dead-lettered at once with the reason; a transient failure (database down, timeout) is abandoned, so Service Bus redelivers it and dead-letters it after `MaxDeliveryCount`.
- Tests cover each settlement outcome and the switch itself (`ServiceBusTransportTests`).

Deploy:

```bash
cd deploy/azure
terraform init
terraform apply -var subscription_id=<id> -var postgres_password=<secret>
# then: annotate deploy/azure/service-account.yaml with the workload_identity_client_id output and set
# ServiceBus__FullyQualifiedNamespace and APPLICATIONINSIGHTS_CONNECTION_STRING on the deployment
```

## SLOs, alerting and on-call

| SLO | Target | Alert |
|---|---|---|
| Availability | 99.9% of requests succeed (non-5xx) over 30 days | `ErrorBudgetFastBurn` pages when the error budget burns 14.4x too fast over 1 hour and 5 minutes; `ErrorBudgetSlowBurn` opens a ticket at 6x over 6 hours and 30 minutes |
| Latency | 95% of requests within 500 ms | `LatencyP95High` after 10 minutes above |

- Rules: `deploy/observability/alerts.yml` (multi-window burn-rate alerts, as in the Google SRE workbook), loaded by Prometheus in Docker Compose.
- Dashboard: **Grafana** at http://localhost:3000 after `docker compose up`, provisioned from `deploy/observability/grafana` (request rate, 5xx ratio against the budget, p95 latency by route, business events).
- Runbook: [`docs/runbook.md`](docs/runbook.md) gives the first steps for each alert, how to find a failing request's trace, how to roll back and how to replay dead-lettered messages safely.

## Production readiness

- **Graceful shutdown:** in-flight requests and messages finish before the process stops; consumers commit and leave the group cleanly.
- **Containers:** multi-stage Dockerfile, non-root user, read-only root filesystem, all Linux capabilities dropped.
- **Kubernetes:** Deployment with liveness and readiness probes, resource requests and limits, a PodDisruptionBudget, and a HorizontalPodAutoscaler (`deploy/k8s`).
- **Configuration:** everything environment-specific comes from environment variables or a Secret; nothing sensitive is committed.
- **Database migrations:** EF Core model with explicit precision, unique indexes and concurrency tokens.
- **Infrastructure as code:** Terraform for Azure in `deploy/azure`, checked with `terraform fmt` and `terraform validate` in CI.
- **CI:** build and test on every push and pull request, Docker image build, CodeQL code scanning, and Dependabot for dependency, Action and base-image updates.
- **Repository hygiene:** `SECURITY.md`, `CHANGELOG.md`, `Makefile`, `.editorconfig`, `.dockerignore`, MIT licence.

## Run it

```bash
make up        # or: docker compose up --build
```

| Service | Address |
|---|---|
| This service | http://localhost:8080 (OpenAPI at `/openapi/v1.json`) |
| Kafka (from the host) | localhost:9094 |
| Kafka UI | http://localhost:8090 |
| Jaeger (traces) | http://localhost:16686 |
| Prometheus (metrics) | http://localhost:9090 |

Compose also starts PostgreSQL where the service needs it, creates the Kafka topics with 6 partitions each, and runs an OpenTelemetry collector.

```bash
dotnet test
```

## Tests

- **Schedules:** exact principal repayment, equal annuity instalments, flat interest, input validation.
- **Servicing:** allocation order, late fees only after grace and only once, days past due, overpayment credit, settlement with interest waiver, short settlements rejected.
- **API:** allocation, persistence and idempotency end to end, a late-fee job that is safe to rerun, quote then settle.
- **Concurrency:** six payments posted to one loan at the same moment are each applied exactly once, against the right balance.
- **Kafka:** payments from `payments.received` applied once despite redelivery; unknown loans and currency mismatches dead-lettered; arrears published to `loan.status-changed` keyed by loan id, once per arrears band.

## Project layout

```
src/RepaymentEngine.Domain    schedule calculator, Loan and Instalment rules (no dependencies)
src/RepaymentEngine.Api       endpoints, PaymentService, EF Core mapping, late-fee job, outbox, Kafka producer and consumer
tests/RepaymentEngine.Tests   xUnit domain and API tests
deploy/k8s                    Deployment, Service, HorizontalPodAutoscaler, PodDisruptionBudget
deploy/observability          OpenTelemetry Collector and Prometheus config
.github/workflows             build, test with coverage, Docker build, CodeQL
```

## Licence

MIT
