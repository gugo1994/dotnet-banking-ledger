# Banking System — an educational production-style core-banking backend

> **This is an educational project, not a certified core banking platform.** It is built to
> production *patterns* — double-entry ledger, transactional outbox, idempotent consumers,
> explicit locking, immutable audit — so that the reasoning is realistic. It has not been
> security-audited, load-tested, or reviewed by anyone who runs a real bank. Do not process real
> money with it.

Built for a Node.js backend developer learning C#/.NET: every non-obvious type carries a comment
explaining *why it is a class, a record, or a readonly record struct*, and why the pattern around
it exists.

---

## Status — what actually works

Honesty matters more than a complete-looking checklist. Everything below marked ✅ was **built and
executed**, not merely written.

| Component | State |
|---|---|
| **Shared Kernel** — `Money`, `Currency`, strongly typed ids, domain exception hierarchy, masking, keyset paging | ✅ complete, 30 unit tests |
| **Account + Ledger domain** — `BankAccount`, `JournalEntry`, `LedgerLine`, `Hold`, `FinancialTransaction`, state machine, `TransactionPosting` | ✅ complete, 51 unit tests |
| **Building blocks** — EventContracts, Kafka producer/consumer, Outbox, Inbox, Idempotency, Observability, ProblemDetails, auth | ✅ complete |
| **AccountLedgerService** — Application handlers, EF Core mappings, 2 migrations, repositories, controllers, reconciliation | ✅ **complete and verified running** |
| **NotificationService** — 6 Kafka consumers, inbox dedup, preferences, quiet hours, templates, 3 channels, retry/DLQ, outbox | ✅ **complete and verified running** |
| **PostgreSQL schema** — 10 tables, partial + composite indexes, CHECK constraints, immutability triggers | ✅ applied to a real database |
| **Outbox → Kafka** | ✅ verified: events published with partition/offset recorded |
| **Idempotency** | ✅ verified: replay returns stored response, no second ledger effect |
| **Concurrency** | ✅ verified: 10 parallel withdrawals against 700.00 → exactly 7 succeed, balance 0.00 |
| **Tests** | ✅ **98 passing** — 81 unit, 9 architecture, 8 integration (real PostgreSQL via Testcontainers) |
| **IdentityService** | ⚠️ **project scaffolded, not implemented.** Auth is enforced end to end via JWT bearer + permission policies; tokens are minted for local testing by `scripts/dev-token.py`. |
| **CustomerService / AuditService** | ⚠️ **projects scaffolded, not implemented.** Their event contracts, topics, DLQs and the ledger-side consumer exist. |
| **ApiGateway (YARP)** | ⚠️ scaffolded, not implemented |
| **Docker Compose full stack** | ⚠️ infrastructure (Postgres, Kafka, topics, OTel/Jaeger/Prometheus profiles) verified up; service images not yet built |

See [docs/STATUS.md](docs/STATUS.md) for exactly what remains and how to continue.

---

## Quick start

```bash
# 1. infrastructure
cp .env.example .env
docker compose up -d postgres kafka
docker compose up kafka-init            # creates all 23 topics explicitly

# 2. build and test
dotnet restore
dotnet build
dotnet test                             # 98 tests

# 3. apply migrations
export PATH="$PATH:$HOME/.dotnet/tools"
dotnet tool install --global dotnet-ef --version 10.0.10
export LEDGER_DB_CONNECTION="Host=localhost;Port=55432;Database=banking_ledger;Username=ledger_svc;Password=dev_ledger_pwd"
dotnet ef database update \
  --project src/AccountLedgerService/AccountLedgerService.Infrastructure \
  --startup-project src/AccountLedgerService/AccountLedgerService.Api

# 4. run the ledger service
ConnectionStrings__LedgerDb="Host=localhost;Port=55432;Database=banking_ledger;Username=ledger_svc;Password=dev_ledger_pwd" \
Kafka__BootstrapServers="localhost:29092" \
Jwt__SigningKey="dev-only-signing-key-change-me-0123456789abcdef0123456789abcdef" \
Jwt__Issuer="https://localhost/banking-identity" Jwt__Audience="banking-api" \
ASPNETCORE_HTTP_PORTS=8083 \
dotnet run --project src/AccountLedgerService/AccountLedgerService.Api

# 5. the full demo flow (opens accounts, deposits, transfers, withdraws, replays, reconciles)
./scripts/demo.sh

# --- or run both services at once (ledger :8083 + notification :8084) ---
./scripts/run-local.sh          # start;  ./scripts/run-local.sh stop  to stop
dotnet test tests/EndToEndTests # cross-service flow; skips cleanly if they are not running
```

Everything also runs in containers:

```bash
docker compose up -d --build account-ledger-service notification-service
```

- **API testing resources**: [`api/`](api/) — OpenAPI exports, `.http` files, Postman collection, curl walkthrough
- Ledger API reference (Scalar): <http://localhost:8083/scalar/v1>
- Notification API reference: <http://localhost:8084/scalar/v1>
- Health on both: `/health/live`, `/health/ready`

> The host Postgres port is **55432**, not 5432, because 5432 is commonly already bound. Change
> `POSTGRES_PORT` in `.env` if you prefer.

---

## What the demo proves

```
1) deposit 1000.00 -> A            Deposit           Completed  DEP-20260730-F415BA
2) transfer 250.00 A -> B          InternalTransfer  Completed  TRF-20260730-6C810A
3) withdraw 100.00 from B          Withdrawal        Completed  WDR-20260730-9809B7

4) balances
   A: ledger 750.0 | available 750.0
   B: ledger 150.0 | available 150.0

double-entry check
 DEP-20260730-F415BA | 1000.0000 | 1000.0000 | BALANCED
 TRF-20260730-6C810A |  250.0000 |  250.0000 | BALANCED
 WDR-20260730-9809B7 |  100.0000 |  100.0000 | BALANCED

reconciliation (materialised balance vs sum of ledger lines)
 750.0000 | 750.0000 | CONSISTENT
 150.0000 | 150.0000 | CONSISTENT

idempotent replay of the deposit -> HTTP 201, Idempotency-Replayed: true, balance still 750.0
same key + different body        -> HTTP 409 idempotency_key_reuse

concurrency: 10 parallel withdrawals of 100.00 against 700.00
  7 x 201, 3 x 422, final balance 0.0
```

And, across the service boundary (`dotnet test tests/EndToEndTests` with both services up):

```
DepositCompleted    Email  Sent  -> d***r@bank.local
  600.00 USD was credited to your account ****************0019. Your available balance is now 600.00 USD.
TransferSent        Sms    Sent  -> +374*****888
  Sent 175.00 USD to ****************0020. Bal 425.00 USD.
TransferReceived    Email  Sent  -> d***r@bank.local
  175.00 USD arrived in ****************0020 from ****************0019. ...

transient provider failure -> retried 4x with 2s/4s/8s backoff, then Failed
permanent provider failure -> Failed on attempt 1, never retried
duplicate Kafka delivery   -> inbox skips it; one notification, not two
```

---

## Repository layout

```
src/
  BuildingBlocks/
    Banking.SharedKernel     Money, Currency, ids, exception categories, telemetry, masking, paging
    Banking.EventContracts   versioned wire contracts (primitives only, no domain types)
    Banking.Observability    correlation middleware, OpenTelemetry wiring
    Banking.Kafka            producer, generic consumer host, retry + DLQ, health check
    Banking.Persistence      outbox, inbox, idempotency, retry policy, EF messaging schema
    Banking.AspNetCore       ProblemDetails handler, Idempotency filter, auth, validation, health
  AccountLedgerService/      Domain | Application | Infrastructure | Api      <- fully implemented
  NotificationService/       Domain | Application | Infrastructure | Api      <- fully implemented
  IdentityService/           Domain | Application | Infrastructure | Api      <- scaffolded
  CustomerService/           Domain | Application | Infrastructure | Api      <- scaffolded
  AuditService/              Domain | Application | Infrastructure | Api      <- scaffolded
  ApiGateway/Banking.ApiGateway                                               <- scaffolded
tests/
  UnitTests           124 tests  domain rules, Money, state machines, preferences, templates
  ArchitectureTests    11 tests  dependency direction enforced by reflection
  IntegrationTests     16 tests  real PostgreSQL: locking, triggers, races, inbox, retry
  EndToEndTests         1 test   ledger HTTP -> Kafka -> notification, across both services
docs/                            architecture, ledger, concurrency, outbox, failures, ADRs
scripts/                         postgres-init.sql, kafka-init.sh, dev-token.py, demo.sh
```

Dependency direction is **enforced by tests**, not by convention:
`Domain → nothing · Application → Domain · Infrastructure → Application · Api → Infrastructure`.

---

## Documentation

| Document | What it covers |
|---|---|
| [05-double-entry-ledger.md](docs/05-double-entry-ledger.md) | **Start here.** Debits/credits from the bank's side, the balancing invariant, reversals, immutability triggers, reconciliation |
| [09-concurrency.md](docs/09-concurrency.md) | The lost-update race, `FOR UPDATE`, lock ordering, `xmin`, retry policy, indexes, keyset pagination |
| [08-outbox-inbox.md](docs/08-outbox-inbox.md) | Why dual writes are unsafe, `SKIP LOCKED` claiming, why exactly-once does not exist here |
| [13-failure-scenarios.md](docs/13-failure-scenarios.md) | Real bugs found while building this, and every designed-for failure mode |
| [06-api-routes.md](docs/06-api-routes.md) | Every route: auth, validation, status codes, idempotency, error shapes |
| [16-notifications.md](docs/16-notifications.md) | Notification service: events, preferences, quiet hours, channels, retry, masking |
| [22-walkthrough-withdrawal-to-notification.md](docs/22-walkthrough-withdrawal-to-notification.md) | **The full cross-service execution path**, stage by stage |
| [docs/adr/](docs/adr/) | Architecture Decision Records |
| [api/](api/) | OpenAPI exports, `.http` files, Postman collection, runnable curl walkthrough |
| [docs/STATUS.md](docs/STATUS.md) | What is built, what is not, defects found and fixed, and how to continue |

---

## Key design decisions

- **`decimal`, never `double`.** `Money` is a `readonly record struct` over `decimal` + `Currency`,
  rejects cross-currency arithmetic, and refuses any amount that could not be represented in the
  currency's minor unit without changing its value.
- **Accounts and the ledger share one bounded context.** A transfer's debit and credit are two
  lines of one journal entry in one PostgreSQL transaction — no saga, no compensation window.
  ([ADR-0003](docs/adr/0003-account-ledger-consistency-boundary.md))
- **The ledger is append-only, enforced by a database trigger.** Corrections are compensating
  entries.
- **Balances are cached but reconciled.** A background job re-derives them from the ledger every
  15 minutes and pages on any drift. It has already caught one real bug.
- **No generic repository.** `IAccountRepository.GetForUpdateAsync` names its locking semantics,
  because that is the most safety-critical behaviour in the service.
- **Idempotency is a database unique index**, not application logic.
- **Notifications are planned inside the consumer transaction and delivered outside it.** Holding a
  database transaction open across a call to an SMS gateway is how a slow provider becomes a
  database incident. ([docs/16](docs/16-notifications.md))
- **Contact details never travel on Kafka.** Events carry masked forms only; the real address lives
  in one table in one service and is set through the authenticated API.
- **Warnings are errors.** A transitive CVE in `Microsoft.OpenApi` failed the restore during
  development and was fixed by pinning the patched version, not by suppressing the audit.

---

## Security notes

Every credential in this repository is a **development-only** value and is marked as such.
`.env` is git-ignored; `.env.example` holds obvious placeholders.

Local JWTs are HS256 with a shared secret so the repo runs from one `docker compose up`. A real
bank uses a dedicated OAuth2/OIDC provider issuing asymmetrically signed tokens, so resource
servers hold only a public key and cannot mint credentials. Passwords, tokens, secrets and full
account numbers are never logged; account numbers are masked at every process boundary
(`****************0004`).

---

## Requirements

- .NET SDK 10.0.100+ (developed on 10.0.302, runtime 10.0.10)
- Docker (PostgreSQL 17, Kafka 4.1 in KRaft mode)
- `dotnet-ef` 10.0.10 for migrations
