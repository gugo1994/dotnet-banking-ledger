# 22. Execution Walkthrough: Withdrawal API → Notification Record

The complete path a single HTTP request takes across two services, two databases and Kafka.
Every step below names the real file and the real table.

```mermaid
sequenceDiagram
    autonumber
    participant C as Client
    participant LA as Ledger API
    participant LDB as banking_ledger
    participant OW as Outbox worker
    participant K as Kafka
    participant NC as Notification consumer
    participant NDB as banking_notification
    participant DW as Delivery worker
    participant P as Provider (simulated)

    C->>LA: POST /accounts/{id}/withdrawals<br/>Idempotency-Key, Bearer token
    LA->>LDB: BEGIN; SELECT ... FOR UPDATE
    LA->>LDB: balance update + journal entry<br/>+ transaction + OUTBOX row
    LA->>LDB: COMMIT
    LA-->>C: 201 Created
    OW->>LDB: claim (FOR UPDATE SKIP LOCKED)
    OW->>K: bank.money.withdrawn.v1
    OW->>LDB: mark Published
    K->>NC: deliver (key = accountId)
    NC->>NDB: BEGIN; INSERT inbox row
    NC->>NDB: plan notifications (Pending)
    NC->>NDB: COMMIT
    NC->>K: commit offset
    DW->>NDB: claim due (SKIP LOCKED); mark Sending
    DW->>P: send
    P-->>DW: accepted
    DW->>NDB: BEGIN; mark Sent + OUTBOX row; COMMIT
```

---

## Stage 1 — HTTP arrives at the ledger

```
POST /api/v1/accounts/019fb886.../withdrawals
Authorization: Bearer <jwt>
Idempotency-Key: 8f14e45f-ea6d-4a1b-9c3e-2b7a1d9e5c40
{ "amount": 450.00, "currency": "USD" }
```

| Step | Where | What happens |
|---|---|---|
| 1 | `CorrelationMiddleware` | Reads `X-Correlation-Id` or mints one. **This value is the thread through every remaining stage.** |
| 2 | `ProblemDetailsExceptionHandler` | Registered around everything downstream. |
| 3 | JWT bearer | Validates issuer, audience, signature, lifetime (30 s skew). |
| 4 | `[Authorize(Policy = "money:withdraw")]` | `PermissionHandler` checks the `perm` claim. |
| 5 | `ValidationFilter` | Runs `AmountRequestValidator`: amount > 0, ≤ 1 000 000, ISO currency. |
| 6 | `IdempotencyFilter` | Hashes the bound arguments, INSERTs into `idempotency_records`. A replay short-circuits here and **never reaches the ledger**. |
| 7 | `WithdrawalsController.WithdrawAsync` | Maps request → `WithdrawCommand`. Nothing else. |

## Stage 2 — The ledger transaction

`WithdrawHandler.ExecuteAsync`, wrapped in `TransactionRetryPolicy`:

```
BEGIN (Read Committed)
  ├─ SELECT id FROM accounts WHERE id = @id FOR UPDATE     <- serialises concurrent withdrawals
  ├─ account.EnsureOperational / EnsureCompatible / EnsureSufficientFunds
  ├─ TransactionPosting.Withdraw(...)
  │     ├─ JournalEntry.Create([DEBIT deposit 450, CREDIT cash 450])   <- refuses to be unbalanced
  │     ├─ account.ApplyDebit(450)                                     <- internal; only this path
  │     └─ raises MoneyWithdrawn (+ LowBalanceDetected if it crossed)
  ├─ INSERT journal_entries + ledger_lines
  ├─ INSERT financial_transactions
  ├─ DomainEventDispatcher → INSERT outbox_messages        <- SAME transaction. This is the outbox.
  └─ COMMIT
```

The response returns **201 Created** here. Kafka has not been touched — the broker is not on the
critical path of a payment.

Domain event → integration event translation (`DomainEventDispatcher`) is where the account number
becomes `****************0015`. The full number never leaves the ledger service.

## Stage 3 — Outbox → Kafka

`OutboxPublisherWorker<LedgerDbContext>`, every 500 ms:

```sql
SELECT id FROM outbox_messages
WHERE status = 0 AND next_attempt_at_utc <= now()
ORDER BY occurred_at_utc
LIMIT 50
FOR UPDATE SKIP LOCKED;
```

Publishes with `acks=all`, message **key = accountId** (per-account ordering), then marks the row
`Published` with the broker partition and offset. A crash between publish and mark means a
duplicate — which the next stage is built to absorb.

```json
{
  "eventId": "019fb887-b733-73f0-aa62-683deb6c4078",
  "eventType": "bank.money.withdrawn",
  "eventVersion": 1,
  "correlationId": "22809a5c2b9672e5423ef53008e0a5de",
  "aggregateId": "019fb886-fba8-7482-8616-71caa5ec0487",
  "payload": {
    "amount": 450.00, "currency": "USD",
    "accountNumberMasked": "****************0015",
    "availableBalanceAfter": 50.00
  }
}
```

## Stage 4 — Notification consumer + inbox

`MoneyWithdrawnConsumer` (a 6-line subclass of `KafkaConsumerService<MoneyWithdrawnPayload>`):

```
Consume(500ms)
  └─ InboxTransactionRunner.RunOnceAsync(eventId, "notification-service")
       BEGIN
         ├─ INSERT inbox_messages (consumer_name, event_id)   <- unique key; duplicate fails here
         ├─ MoneyWithdrawnHandler.HandleAsync
         │    └─ NotificationPlanner.PlanAsync
         │         ├─ preferences.GetOrCreate(customerId)
         │         ├─ DecideChannels: subscribed? channel enabled? quiet hours? recipient set?
         │         ├─ NotificationTemplates.Render(type, channel, language, facts)
         │         └─ INSERT notifications (Pending)  x N channels
         └─ COMMIT
  └─ consumer.Commit(offset)     <- ONLY after the database commit
```

**The offset is committed last, deliberately.** A crash in that gap causes redelivery, and the
inbox recognises the `EventId` and skips. That is at-least-once + idempotent consumer — the
combination people call "effectively once". The handler does no provider I/O; it must not hold a
transaction open across a network call.

## Stage 5 — Delivery worker

`NotificationDeliveryWorker` → `NotificationDeliveryService.DeliverDueAsync`:

```sql
SELECT id FROM notifications
WHERE status = 0 AND next_attempt_at_utc <= @now
ORDER BY next_attempt_at_utc
LIMIT 25
FOR UPDATE SKIP LOCKED;          -- index: ix_notifications_due (PARTIAL, WHERE status = 0)
```

Per notification, in three phases so the provider call sits **outside** any transaction:

```
txn 1:  mark Sending, attempt_count++            (commit)
        INotificationSender.SendAsync(...)       <- no transaction held
txn 2:  mark Sent | schedule retry | mark Failed
        + INSERT outbox_messages (notification.sent / notification.failed)
        (commit)
```

`DeliveryResult` classification drives everything after:

| Result | Effect |
|---|---|
| `Success` | `Sent` (terminal), `bank.notification.sent.v1` enqueued |
| `Transient` | back to `Pending`, `next_attempt_at_utc = now + 2^n s` (capped 300 s), up to 4 attempts |
| `Permanent` | `Failed` immediately — a malformed address will not fix itself |

## Stage 6 — The stored record

```
 type                | channel | status | attempts | recipient
---------------------+---------+--------+----------+------------------
 WithdrawalCompleted | Email   | Sent   |        1 | a***e@bank.local
 WithdrawalCompleted | Sms     | Sent   |        1 | +374*****456
 WithdrawalCompleted | Push    | Sent   |        1 | *********6789
```

Body, as delivered:

> `450.00 USD was debited from your account ****************0015. Your available balance is now 50.00 USD.`

Visible through `GET /api/v1/customers/{customerId}/notifications`, which returns
`recipientMasked` and has **no field capable of carrying the real address** — enforced by
`DesignRuleTests.Notification_api_responses_never_expose_an_unmasked_recipient`.

## What the correlation id bought

One id ties the whole chain together across two databases and a broker:

```sql
-- in banking_ledger
SELECT reference, status FROM financial_transactions WHERE correlation_id = '22809a5c...';
-- in banking_notification
SELECT type, channel, status FROM notifications      WHERE correlation_id = '22809a5c...';
```

`causationId` on the notification's own outbox rows points back at the ledger's `EventId`, so the
graph is walkable in both directions: correlation gives you the tree, causation gives you the edges.

## Where it can fail, and what happens

| Failure point | Outcome |
|---|---|
| Before the ledger COMMIT | Nothing happened. 4xx/5xx to the client, no event. |
| After COMMIT, before publish | Outbox row sits `Pending`; the worker retries. Nothing is lost. |
| After publish, before mark-published | Duplicate publish → the inbox absorbs it. |
| Consumer throws | Inbox row rolls back with the work; Kafka redelivers; 3 attempts then DLQ. |
| After DB commit, before offset commit | Redelivery → inbox skip. No duplicate notification. |
| Provider transient outage | Retry with backoff, 4 attempts, then `Failed` + event with `willRetry: false`. |
| Provider permanent rejection | `Failed` on attempt 1. No retry. |
| Kafka down entirely | Ledger keeps accepting withdrawals; outbox backlog grows; `/health/ready` fails. |
| Notification service down | Events wait in Kafka (30-day retention); consumed on restart from the committed offset. |
