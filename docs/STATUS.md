# Project Status — what is built, what is not

Written to be accurate rather than flattering. Everything marked ✅ was **executed**, not just
written.

## Verified working

| Area | Evidence |
|---|---|
| Solution builds clean | 31 projects, `TreatWarningsAsErrors=true`, 0 warnings |
| Unit tests | 81 passing — Money arithmetic, ledger balancing, account rules, holds, transaction state machine |
| Architecture tests | 9 passing — layer dependencies enforced by reflection over assembly references |
| Integration tests | 8 passing against **real PostgreSQL** (Testcontainers) |
| Migrations | 2 migrations applied to a live database; 10 tables, sequence, partial indexes, CHECK constraints, immutability triggers |
| Ledger service | Runs; `/health/ready` reports Postgres + Kafka healthy |
| Full banking flow | `./scripts/demo.sh` — open ×2, deposit, transfer, withdraw, balances correct |
| Double entry | Every journal entry balances (verified by SQL over the live database) |
| Reconciliation | Materialised balance == sum of ledger lines for all accounts |
| Idempotency | Replay → 201 + `Idempotency-Replayed: true`, no second ledger effect; key reuse with a different body → 409 |
| Concurrency | 10 parallel withdrawals of 100.00 against 700.00 → exactly 7×201, 3×422, final balance 0.00 |
| Outbox → Kafka | Events published with broker partition/offset recorded on the row |
| Ledger immutability | Direct `UPDATE`/`DELETE` from `psql` rejected by trigger |
| Docker infrastructure | Postgres 17 + Kafka 4.1 (KRaft) up; 23 topics created; 5 databases with isolated roles |
| Dependency CVE | `Microsoft.OpenApi` 2.0.0 advisory failed the restore and was fixed by pinning 2.7.5 |

## Implemented in full

- **`Banking.SharedKernel`** — `Money`, `Currency`, strongly typed ids, five-category domain
  exception hierarchy, `IClock`, masking, keyset paging, telemetry definitions.
- **`Banking.EventContracts`** — envelope, 23 topics, event types, 16 payload records.
- **`Banking.Observability`** — correlation middleware and context, OpenTelemetry traces/metrics/logs.
- **`Banking.Kafka`** — producer (`acks=all`, idempotent), generic consumer host with manual
  offsets, jittered retry, DLQ, health check.
- **`Banking.Persistence`** — outbox entity + `SKIP LOCKED` publisher worker + retention, inbox +
  transactional runner, idempotency records, retry policy, EF messaging schema.
- **`Banking.AspNetCore`** — ProblemDetails exception handler, `[Idempotent]` filter, JWT +
  permission policies, FluentValidation filter, health endpoints.
- **`AccountLedgerService`** — all four layers. 8 use-case handlers, query service, 3 repositories,
  unit of work, domain event dispatcher, idempotency store, reconciliation service + worker,
  customer-projection consumer, 5 controllers, 2 migrations.

## Not implemented

These projects exist, compile, and have their contracts/topics defined, but contain only a
placeholder `Program.cs`:

| Service | What exists | What is missing |
|---|---|---|
| **IdentityService** | JWT validation, permission policies and `ICurrentUser` are complete and enforced on every endpoint. `scripts/dev-token.py` mints tokens for local use. | The issuing side: register/login/refresh/logout endpoints, password hashing, refresh-token rotation and revocation, user/role storage. |
| **CustomerService** | `CustomerCreated`/`CustomerUpdated` contracts and topics; the ledger's consumer for them is implemented and tested. | The service itself: customer aggregate, CRUD endpoints, outbox publication. |
| **NotificationService** | Topics, DLQ, `INotificationSender` design in the docs. | Domain, preferences, channel senders, template rendering, consumers. |
| **AuditService** | Topics, DLQ. | Immutable audit store, consumers, read-only query endpoints. |
| **ApiGateway** | YARP referenced, compose entry present. | Route configuration, auth forwarding, rate limiting. |
| **EndToEndTests** | Project scaffolded. | Cross-service scenarios (blocked on the services above). |

Documentation delivered: `05-double-entry-ledger`, `08-outbox-inbox`, `09-concurrency`,
`13-failure-scenarios`, 8 ADRs, this file, and the README. The remaining numbered documents from
the original plan (`01`–`04`, `06`, `07`, `10`–`12`, `14`, `15`) are not written.

## How to continue

The four remaining services follow a template that `AccountLedgerService` establishes completely.
For each one:

1. **Domain** — aggregate + value objects + domain events. No EF, no Kafka. Unit test it first.
2. **Application** — command records, one handler interface + class per use case, port interfaces
   in `Abstractions`.
3. **Infrastructure** — `DbContext` (call `AddMessagingTables()` to get outbox/inbox/idempotency),
   `IEntityTypeConfiguration<T>` per aggregate, repositories, `IDomainEventDispatcher` mapping
   domain events → `Banking.EventContracts` payloads, `IDesignTimeDbContextFactory` so
   `dotnet ef` works without booting the app, then `AddXInfrastructure(configuration)`.
4. **Api** — `Program.cs` copied from `AccountLedgerService.Api` (the middleware order there is
   the contract), request records + FluentValidation validators, thin controllers.
5. Register `OutboxPublisherWorker<TContext>` and any `KafkaConsumerService<TPayload>` subclasses
   as hosted services.
6. Add the project to `ArchitectureTests` — the layering rules then apply to it automatically.

Consumers need `IInboxTransactionRunner` registered as
`InboxTransactionRunner<YourDbContext>` and one `IIntegrationEventHandler<TPayload>` per event.

## Known limitations

- The ledger models a single currency per journal entry; no FX, no accounting periods, no interest
  accrual, no nostro/vostro settlement.
- Migrations are applied at service startup. Fine for local Docker; production wants a separate
  migration job so N replicas do not race and a failed migration stops a deploy rather than
  crash-looping a pod.
- Single Kafka broker, replication factor 1. Production needs ≥3 with `min.insync.replicas=2`.
- HS256 shared-secret JWTs (see ADR-0011).
- No load testing has been done. Throughput characteristics are unmeasured.
