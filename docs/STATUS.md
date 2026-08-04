# Project Status — what is built, what is not

Written to be accurate rather than flattering. Everything marked ✅ was **executed**, not just
written.

## Verified working

| Area | Evidence |
|---|---|
| Solution builds clean | 31 projects, `TreatWarningsAsErrors=true`, 0 warnings |
| Unit tests | 124 passing — Money arithmetic, ledger balancing, account rules, holds, transaction state machine, notification preferences, quiet hours, templates, notification lifecycle, planner |
| Architecture tests | 11 passing — layer dependencies enforced by reflection over assembly references |
| Integration tests | 16 passing against **real PostgreSQL** (Testcontainers) |
| End-to-end test | 1 passing against both running services — ledger HTTP → outbox → Kafka → notification consumer → inbox → delivery → stored record |
| Migrations | 3 migrations applied to live databases; ledger 10 tables + notification 5 tables, sequence, partial indexes, CHECK constraints, immutability triggers |
| Ledger service | Runs; `/health/ready` reports Postgres + Kafka healthy |
| Full banking flow | `./scripts/demo.sh` — open ×2, deposit, transfer, withdraw, balances correct |
| Double entry | Every journal entry balances (verified by SQL over the live database) |
| Reconciliation | Materialised balance == sum of ledger lines for all accounts |
| Idempotency | Replay → 201 + `Idempotency-Replayed: true`, no second ledger effect; key reuse with a different body → 409 |
| Concurrency | 10 parallel withdrawals of 100.00 against 700.00 → exactly 7×201, 3×422, final balance 0.00 |
| Outbox → Kafka | Events published with broker partition/offset recorded on the row |
| Ledger immutability | Direct `UPDATE`/`DELETE` from `psql` rejected by trigger |
| Docker infrastructure | Postgres 17 + Kafka 4.1 (KRaft) up; 23 topics created; 5 databases with isolated roles |
| Notification pipeline | ✅ verified live: deposit + withdrawal through the ledger API produced 9 delivered notifications across 3 channels for 2 customers |
| Notification retry | ✅ verified live: transient failure retried 4× with 2s/4s/8s backoff then `Failed`; permanent failure gave up on attempt 1; valid address sent first time |
| Notification masking | ✅ verified: bodies contain `****************0015`, API returns `a***e@bank.local` / `+374*****456`, Kafka payloads carry only masked recipients |
| Notification outbox | ✅ verified: `bank.notification.sent.v1` / `.failed.v1` published with partition/offset, `causationId` chained to the ledger event |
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
- **`NotificationService`** — all four layers. 2 aggregates (`Notification`,
  `NotificationPreferences`), quiet-hours value object, multi-language template renderer,
  6 Kafka consumers with inbox deduplication, planner, delivery service with transient/permanent
  failure classification and exponential backoff, 3 simulated channel senders behind
  `INotificationSender`, outbox publication of `notification.sent`/`notification.failed`,
  2 controllers, 1 migration. Verified live end to end (see below).

## Not implemented

These projects exist, compile, and have their contracts/topics defined, but contain only a
placeholder `Program.cs`. NotificationService is no longer among them — it is fully implemented.

| Service | What exists | What is missing |
|---|---|---|
| **IdentityService** | JWT validation, permission policies and `ICurrentUser` are complete and enforced on every endpoint. `scripts/dev-token.py` mints tokens for local use. | The issuing side: register/login/refresh/logout endpoints, password hashing, refresh-token rotation and revocation, user/role storage. |
| **CustomerService** | `CustomerCreated`/`CustomerUpdated` contracts and topics; the ledger's consumer for them is implemented and tested. | The service itself: customer aggregate, CRUD endpoints, outbox publication. |
| **AuditService** | Topics, DLQ. | Immutable audit store, consumers, read-only query endpoints. |
| **ApiGateway** | YARP referenced, compose entry present. | Route configuration, auth forwarding, rate limiting. |
| **EndToEndTests** | Ledger → Kafka → NotificationService flow implemented and passing. | Scenarios needing identity, customer or audit (registration, login, audit assertions). |

Documentation delivered: `05-double-entry-ledger`, `08-outbox-inbox`, `09-concurrency`,
`13-failure-scenarios`, `16-notifications`, `22-walkthrough-withdrawal-to-notification`, 8 ADRs,
this file, and the README. The remaining numbered documents from the original plan (`01`–`04`,
`06`, `07`, `10`–`12`, `14`, `15`) are not written.

## Known defects (not fixed)

**`TransactionRepository.ListForAccountAsync` in AccountLedgerService cannot serve page two.**
The keyset filter is written as
`t.CreatedAtUtc == cursor.CreatedAtUtc && t.Id.Value.CompareTo(cursor.Id) < 0`, and EF Core cannot
translate `.Value.CompareTo(...)` on a value-converted id — the query throws
`InvalidOperationException` at execution time. Page one works, so the endpoint looks healthy until
a client follows `nextCursor`.

Found while building the identical query for notifications, which hit the same wall. The fix is the
one now used in `NotificationRepository.ListForCustomerAsync`: a PostgreSQL row-value comparison via
`FromSql`,

```sql
WHERE customer_id = {id} AND (created_at_utc, id) < ({ts}, {cursorId})
ORDER BY created_at_utc DESC, id DESC
```

Left untouched because the brief was explicit about not modifying the verified ledger service.
It needs the fix plus a regression test that actually requests a second page — the existing ledger
integration tests only ever request page one, which is why it was never caught.

---

**`MoneyRules.ValidCurrency` renders the whole request object into its error message.**
`AccountLedgerService.Api/Requests/Requests.cs`:

```csharp
.WithMessage(c => $"'{c}' is not a supported ISO-4217 currency code.");
```

The `WithMessage` overload that takes a lambda is handed **the instance being validated**, not the
property value, so `c` is the `AmountRequest`. A client posting `"currency":"XYZ"` gets back:

```
"'AmountRequest { Amount = 10.00, Currency = XYZ, ExternalReference = , Description =  }'
 is not a supported ISO-4217 currency code."
```

Echoing the caller's whole payload back inside an error string is ugly, and the habit is dangerous
on any request that carries something sensitive. Fix: `.WithMessage("'{PropertyValue}' is not a
supported ISO-4217 currency code.")`, which FluentValidation substitutes per-property.

Found while writing `api/README.md` — the sample output was wrong, and the code was the reason.

---

**The `Idempotency-Key` filter's missing-header message is unreachable.**
Controllers bind the header as a required parameter
(`[FromHeader(Name = "Idempotency-Key")] string idempotencyKey`), so MVC model binding rejects a
missing header with `400 validation_failed` *before* `IdempotencyFilter.OnActionExecutionAsync`
runs. `IdempotencyFilter.MissingKeyProblem` — which explains what the header is for and that a UUID
is ideal — is therefore dead code.

Not harmful, but the useful message never reaches anyone. Fix: bind the parameter as `string?` and
let the filter own the check, so there is exactly one place that decides what "missing key" means.
Documented behaviour in `docs/06-api-routes.md` matches what the server actually returns today.

## How to continue

The three remaining services follow a template that `AccountLedgerService` and
`NotificationService` establish completely.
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
