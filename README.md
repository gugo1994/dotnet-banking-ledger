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
| **PostgreSQL schema** — 10 tables, partial + composite indexes, CHECK constraints, immutability triggers | ✅ applied to a real database |
| **Outbox → Kafka** | ✅ verified: events published with partition/offset recorded |
| **Idempotency** | ✅ verified: replay returns stored response, no second ledger effect |
| **Concurrency** | ✅ verified: 10 parallel withdrawals against 700.00 → exactly 7 succeed, balance 0.00 |
| **Tests** | ✅ **98 passing** — 81 unit, 9 architecture, 8 integration (real PostgreSQL via Testcontainers) |
| **IdentityService** | ⚠️ **project scaffolded, not implemented.** Auth is enforced end to end via JWT bearer + permission policies; tokens are minted for local testing by `scripts/dev-token.py`. |
| **CustomerService / NotificationService / AuditService** | ⚠️ **projects scaffolded, not implemented.** Their event contracts, topics, DLQs and the ledger-side consumer exist. |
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
```

- API reference (Scalar): <http://localhost:8083/scalar/v1>
- OpenAPI document: <http://localhost:8083/openapi/v1.json>
- Health: `/health/live`, `/health/ready`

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
  IdentityService/           Domain | Application | Infrastructure | Api      <- scaffolded
  CustomerService/           Domain | Application | Infrastructure | Api      <- scaffolded
  NotificationService/       Domain | Application | Infrastructure | Api      <- scaffolded
  AuditService/              Domain | Application | Infrastructure | Api      <- scaffolded
  ApiGateway/Banking.ApiGateway                                               <- scaffolded
tests/
  UnitTests            81 tests  domain rules, Money arithmetic, state machine
  ArchitectureTests     9 tests  dependency direction enforced by reflection
  IntegrationTests      8 tests  real PostgreSQL: locking, triggers, races, inbox
  EndToEndTests                  scaffolded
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
| [docs/adr/](docs/adr/) | Architecture Decision Records |
| [docs/STATUS.md](docs/STATUS.md) | What is built, what is not, and how to continue |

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
