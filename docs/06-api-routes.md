# 6. API Routes

Two services expose HTTP today. Machine-readable contracts live in
[`api/account-ledger.openapi.json`](../api/account-ledger.openapi.json) and
[`api/notification.openapi.json`](../api/notification.openapi.json) — **exported from the running
services**, not hand-written, so they cannot drift from the implementation.

| Service | Port | Interactive reference |
|---|---|---|
| Account & Ledger | 8083 | <http://localhost:8083/scalar/v1> |
| Notification | 8084 | <http://localhost:8084/scalar/v1> |

---

## Conventions that apply to every route

### Versioning

`/api/v1/...` — the version is in the URL path. Visible in logs, curl-able by hand, cacheable
without a `Vary` header. A future v2 gets a new controller and leaves v1 untouched (ADR-0008).

### Authentication

Every route requires `Authorization: Bearer <jwt>`. Tokens are HS256-signed in development; mint
one with `python3 scripts/dev-token.py <customerId>`.

### Authorisation is two independent checks

1. **Permission** — declared on the endpoint, e.g. `[Authorize(Policy = "money:withdraw")]`,
   satisfied by a `perm` claim.
2. **Ownership** — checked in the Application handler *after* the resource is loaded, because only
   then is the owner known. A customer may act on their own data; `support` and `administrator`
   may act on anyone's.

A token with `money:withdraw` still gets **403** withdrawing from somebody else's account.

| Permission | Grants |
|---|---|
| `accounts:read` | read accounts and balances |
| `accounts:open` | open an account |
| `accounts:manage-status` | activate / block / close |
| `transactions:read` | read transactions and statements |
| `money:deposit` / `money:withdraw` / `money:transfer` | move money |
| `holds:manage` | place / release / capture holds |
| `notifications:read` / `notifications:write` | notification history and preferences |

### Idempotency

**Every state-changing financial route requires `Idempotency-Key`.** Omitting it is
`400 missing_idempotency_key`:

> State-changing financial endpoints require an 'Idempotency-Key' header containing a
> client-generated unique value (a UUID is ideal).

The header binds as optional so that `IdempotencyFilter` — not MVC model binding — owns the rule
and can return that explanation. An OpenAPI transformer marks it `required: true` in the published
document, so the contract still matches what the server enforces.

| Situation | Result |
|---|---|
| First use | executed normally |
| Same key, same body | stored response replayed, `Idempotency-Replayed: true`, **no second effect** |
| Same key, different body | `409 idempotency_key_reuse` |
| Same key, still in flight | `409` + `Retry-After: 1` |
| Same key, previous attempt *failed* | the **same failure** is replayed, not re-evaluated |

That last row is the one people get wrong. A withdrawal declined for insufficient funds must return
that decline on retry, not be re-tried against a balance that has since been topped up.

Notification routes require **no** key: they move no money and are naturally idempotent — sending
the same desired state twice leaves the same state.

### Correlation

Send `X-Correlation-Id` or one is generated. It is echoed on the response and follows the request
through the ledger transaction, the outbox row, the Kafka header, the notification consumer and the
stored notification. It appears in every error body.

### Errors

RFC 9457 `application/problem+json`, from one handler, for everything:

```json
{
  "type": "https://banking.local/problems/insufficient-funds",
  "title": "Business rule violated",
  "status": 422,
  "detail": "Account 019fb886... has 50.00 USD available but 450.00 USD was requested.",
  "instance": "/api/v1/accounts/019fb886.../withdrawals",
  "errorCode": "insufficient_funds",
  "correlationId": "22809a5c2b9672e5423ef53008e0a5de",
  "shortfall": 400.00,
  "availableAmount": 50.00,
  "currency": "USD"
}
```

Mapping is by exception **category**, so a new domain error needs no web-layer change:

| Category | Status | Examples |
|---|---|---|
| `NotFoundException` | 404 | `account_not_found`, `transaction_not_found` |
| `ConflictException` | 409 | `account_not_operational`, `idempotency_key_reuse`, `concurrency_conflict` |
| `BusinessRuleViolationException` | 422 | `insufficient_funds`, `currency_mismatch`, `same_account_transfer` |
| `InputValidationException` | 400 | `invalid_money`, `unsupported_currency`, `missing_idempotency_key` |
| FluentValidation (boundary) | 400 | `validation_failed`, with a per-field `errors` map |
| `ForbiddenOperationException` | 403 | `not_account_owner` |

No stack traces, no SQL, no schema details outside Development. The correlation id in the body is
what support quotes to find the real detail in the logs.

### Pagination

List routes are **keyset**-paginated: `?pageSize=25&cursor=<opaque>`. The response carries
`nextCursor` (null on the last page). Cost is constant at any depth, and pages cannot skip or
repeat rows when new records arrive between them. There is no "jump to page 37" — statements are
browsed sequentially. Max `pageSize` is 200. Do not parse the cursor; the sort key may change.

### Money

`amount` is a JSON number with at most the currency's minor-unit precision (2 for USD, 0 for JPY,
3 for KWD). `10.005` in USD is **rejected**, not silently rounded (`400 invalid_money`).
`currency` is an ISO-4217 code; an unsupported one is caught at the boundary as
`400 validation_failed` with `errors: { "Currency": ["'XYZ' is not a supported ISO-4217 currency
code."] }`.

---

## Account & Ledger — `:8083`

### `POST /api/v1/accounts` — open an account

`accounts:open` · **Idempotency-Key required**

```json
{ "customerId": "4c2761fe-...", "currency": "USD",
  "overdraftLimit": 0, "lowBalanceThreshold": 100.00, "activateImmediately": true }
```

| Field | Rules |
|---|---|
| `customerId` | required; must be **known and Active** in the ledger's local customer projection |
| `currency` | required; supported ISO-4217 |
| `overdraftLimit` | ≥ 0, ≤ 100 000; default 0 (**no overdraft**) |
| `lowBalanceThreshold` | ≥ 0; crossing it *downward* publishes `bank.balance.low.v1` |
| `activateImmediately` | default `true`; otherwise the account starts `PendingActivation` |

**201** with `Location`. **404 `customer_not_known`** if the customer projection has not arrived
yet — it is fed asynchronously by `bank.customer.created.v1`, so retry shortly after registration.

### `GET /api/v1/accounts/{accountId}`

`accounts:read` → **200** / **404**. Returns `accountNumberMasked` (`****************0015`) —
the full number is never exposed by any route.

### `GET /api/v1/accounts/{accountId}/balance`

`accounts:read`. **Three different numbers, and they are not interchangeable:**

```json
{ "ledgerBalance": 500.00, "availableBalance": 380.00, "heldAmount": 120.00,
  "overdraftLimit": 0, "spendableBalance": 380.00, "asOfUtc": "2026-08-04T10:00:00Z" }
```

- `ledgerBalance` — sum of posted ledger lines. What the books say. **Statements print this.**
- `availableBalance` — ledger minus active holds. What the customer can see to spend.
- `spendableBalance` — available plus overdraft. **Withdrawals are checked against this.**

### `GET /api/v1/accounts/{accountId}/transactions`

`transactions:read` · `?cursor=&pageSize=` → keyset page, newest first. Includes **failed**
transactions — a decline is a fact the customer may need.

### `PATCH /api/v1/accounts/{accountId}/status`

`accounts:manage-status` · no Idempotency-Key (naturally idempotent)

```json
{ "status": "Blocked", "reason": "AML review case 12345" }
```

`reason` is required (3–200 chars): it lands in the audit trail, and an empty reason makes that
trail useless. Legal transitions:

```
PendingActivation → Active | Closed
Active            → Blocked | Closed        (Closed requires zero balance AND no active holds)
Blocked           → Active | Closed
Closed            → (terminal)
```

Anything else is **409**. A **blocked account refuses deposits too** — accepting funds you cannot
pay out is worse than rejecting them.

### `POST /api/v1/accounts/{accountId}/deposits`

`money:deposit` · **Idempotency-Key required**

```json
{ "amount": 1000.00, "currency": "USD", "externalReference": "ATM-4471", "description": "cash in" }
```

**201** with the completed transaction. Ledger effect: DEBIT cash, CREDIT the customer's deposit
account. No funds check — a deposit may legitimately clear an overdraft.
**409** if the account is not Active; **422** on currency mismatch.

### `POST /api/v1/accounts/{accountId}/withdrawals`

`money:withdraw` · **Idempotency-Key required** — the most safety-critical route in the system.

Checked against **spendable** balance while holding `SELECT … FOR UPDATE` on the account row, so
concurrent withdrawals cannot jointly overdraw (verified: 10 parallel × 100.00 against 700.00 →
exactly 7 succeed).

A **422 decline is still recorded**: a `Failed` transaction row is persisted and
`bank.money.withdrawal-failed.v1` is published, so the customer is notified and repeated declines
raise a suspicious-activity alert. Retrying with the same key replays the decline.

### `POST /api/v1/transfers`

`money:transfer` · **Idempotency-Key required**

```json
{ "sourceAccountId": "…", "destinationAccountId": "…", "amount": 250.00, "currency": "USD" }
```

Both legs are lines of **one journal entry in one PostgreSQL transaction** — no saga, no
compensation window, money conservation is structural. Accounts are locked in ascending id order so
opposing transfers queue instead of deadlocking.

**422** for `same_account_transfer`, `currency_mismatch` (both accounts must be in the transfer
currency), or `insufficient_funds`. On failure the **sender only** is notified.

### Holds — `POST …/holds`, `…/holds/{holdId}/release`, `…/holds/{holdId}/capture`

`holds:manage` · **Idempotency-Key required on all three**

The card-authorisation model:

| Operation | Ledger balance | Available balance | Journal entry |
|---|---|---|---|
| place | unchanged | ↓ | **no** |
| release | unchanged | ↑ | **no** |
| capture | ↓ | net ↓ | **yes** |

Placing a hold moves nothing — it only constrains what may be spent. The entry appears at
**capture**, which is when money actually moves. Capturing **less** than was held is normal (a
restaurant authorises 120, captures 104); the difference is released automatically. Capturing more
is **422**. `expiresAtUtc` must be future and ≤ 30 days.

### `GET /api/v1/deposits|withdrawals|transfers/{id}`

`transactions:read` → the transaction, including `failureCode`/`failureDescription` when it failed.

### `GET /internal/accounts?customerId=`

Service-to-service only; not exposed through the public gateway.

---

## Notification — `:8084`

### `GET /api/v1/customers/{customerId}/notifications`

`notifications:read` · `?cursor=&pageSize=` → keyset page, newest first.

**Read-only by design.** A notification is a *fact* about what the bank told a customer; there is
no edit or delete route, for the same reason the ledger has none. `recipientMasked` is the only
recipient form returned — the response record has no field capable of carrying the real address.

`status` is `Pending` | `Sending` | `Sent` | `Failed` | `Skipped`. A `Skipped` row always carries a
`skipReason` (`not_subscribed`, `no_channels_enabled`, `quiet_hours`, `no_recipient_configured`) —
"why didn't I get a text?" is answerable in one query.

### `GET|PUT /api/v1/customers/{customerId}/notification-preferences`

`notifications:read` / `notifications:write` · no Idempotency-Key

`GET` never 404s: it returns the defaults currently in force (e-mail only, every type subscribed).

`PUT` replaces the whole document — partial updates make "unsubscribe from everything" ambiguous
with "don't change my subscriptions".

```json
{
  "enabledChannels": ["Email", "Sms"],
  "subscribedTypes": ["DepositCompleted", "WithdrawalCompleted", "LowBalance"],
  "preferredLanguage": "en",
  "timeZoneId": "Asia/Yerevan",
  "lowBalanceThreshold": 100.00,
  "lowBalanceCurrency": "USD",
  "quietHoursEnabled": true,
  "quietHoursStart": "22:00",
  "quietHoursEnd": "07:00",
  "emailAddress": "alice@bank.local",
  "phoneNumber": "+37491123456",
  "pushDeviceToken": "device-token-abcdef0123456789"
}
```

| Field | Rules |
|---|---|
| `enabledChannels` | subset of `Email`, `Sms`, `Push`; empty is allowed |
| `subscribedTypes` | `DepositCompleted`, `WithdrawalCompleted`, `WithdrawalFailed`, `TransferSent`, `TransferReceived`, `TransferFailed`, `LowBalance`, `SuspiciousActivity` |
| `preferredLanguage` | `en`, `hy`, `ru` |
| `timeZoneId` | IANA id — quiet hours are **local** wall-clock, converted at evaluation time |
| `lowBalanceCurrency` | **required** when a threshold is set; a threshold without a currency cannot be compared |
| `quietHours*` | `HH:mm`; crossing midnight (22:00→07:00) is the normal case |
| `emailAddress` / `phoneNumber` | valid address / E.164 |

**Contact details are supplied here and nowhere else.** Integration events carry only masked forms,
because a Kafka topic is readable by every consumer, replica and backup. A channel with no
configured endpoint yields `Skipped: no_recipient_configured` — expected on a fresh system.

**Quiet hours do not suppress urgent types** (`WithdrawalFailed`, `TransferFailed`,
`SuspiciousActivity`). Someone who asked not to be disturbed still wants to know their card was
declined. The response returns contacts **masked**: the server already knows the real value, and
echoing it back only creates another place it can leak.

---

## Not implemented

`/api/v1/auth/*`, `/api/v1/customers` (CRUD) and `/api/v1/audit-records` belong to IdentityService,
CustomerService and AuditService, which are scaffolded but not built — see
[STATUS.md](STATUS.md). Use `scripts/dev-token.py` for tokens in the meantime.
