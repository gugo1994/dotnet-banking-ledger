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

## Defects found and fixed

Three defects were found by *using* the system — running it by hand and writing its documentation —
rather than by reading the code. All three are fixed with regression tests that fail without the fix.

**1 · Statement pagination could not serve page two.**
`TransactionRepository.ListForAccountAsync` expressed the keyset filter in LINQ as
`t.CreatedAtUtc == cursor.CreatedAtUtc && t.Id.Value.CompareTo(cursor.Id) < 0`. `Id` goes through
a value converter, so EF Core cannot translate `.Value.CompareTo(...)` and threw
`InvalidOperationException` at query time. Page one worked, so the endpoint looked healthy until a
client followed `nextCursor`.

Fixed with a PostgreSQL row-value comparison via `FromSql` — the canonical keyset form, and a
better match for the composite index than the LINQ version was:

```sql
WHERE (source_account_id = {id} OR destination_account_id = {id})
  AND (created_at_utc, id) < ({ts}, {cursorId})
ORDER BY created_at_utc DESC, id DESC
```

*Why it survived so long:* the original integration tests only ever requested page one.
Test: `Statement_pagination_can_actually_serve_page_two` walks three pages and asserts 8 distinct
rows, in order, with no overlap.

**2 · Three validators echoed the whole request object into their error messages.**
FluentValidation's lambda `WithMessage` overload receives **the instance being validated**, not the
property value, so `WithMessage(c => $"'{c}' ...")` produced:

```
"'AmountRequest { Amount = 10.00, Currency = XYZ, ExternalReference = , Description =  }'
 is not a supported ISO-4217 currency code."
```

Present in `MoneyRules.ValidCurrency` **and** in two `RuleForEach` messages in
`UpdatePreferencesRequestValidator`. Reflecting a caller's entire payload back inside an error
string is ugly here and genuinely risky on a request carrying anything sensitive.

Fixed with the `{PropertyValue}` placeholder. Tests assert the message *shape* (names the value,
never the type name), plus `No_validator_message_in_the_system_echoes_its_request_object`, which
sweeps every validator so a fourth instance cannot be added unnoticed.

**3 · The idempotency filter's missing-header message was unreachable.**
Controllers bound the header as a required `string`, and action filters run **after** model
binding — so MVC rejected a missing header with a generic "The idempotencyKey field is required"
and `IdempotencyFilter.MissingKeyProblem` was dead code.

Fixed by binding `string?` so the filter is the single owner of the rule. Because that would have
made OpenAPI advertise the header as optional — the opposite of what the server enforces — an
`IdempotencyOpenApiTransformer` marks it `required: true` and documents its purpose. Tests cover
both the response and the published contract.

Callers now get:

```json
{ "title": "Missing Idempotency-Key", "status": 400, "errorCode": "missing_idempotency_key",
  "detail": "State-changing financial endpoints require an 'Idempotency-Key' header containing
             a client-generated unique value (a UUID is ideal)." }
```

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
