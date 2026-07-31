# 8. Transactional Outbox and Idempotent Consumer

## The problem

You need to change the database **and** publish an event. There is no transaction spanning
PostgreSQL and Kafka, so you must pick a failure mode:

```mermaid
flowchart TD
    subgraph BAD1["Publish first"]
        A1[publish to Kafka] --> A2[write to database]
        A2 -->|crash here| A3["world heard about money<br/>that never moved"]
    end
    subgraph BAD2["Commit first, publish after"]
        B1[commit to database] --> B2[publish to Kafka]
        B1 -->|crash here| B3["event lost forever<br/>no notification, no audit"]
    end
```

Both are wrong. The outbox makes it a non-choice.

## The outbox

```mermaid
sequenceDiagram
    participant H as WithdrawHandler
    participant PG as PostgreSQL
    participant W as OutboxPublisherWorker
    participant K as Kafka

    H->>PG: BEGIN
    H->>PG: SELECT ... FOR UPDATE (account)
    H->>PG: UPDATE accounts (balance)
    H->>PG: INSERT journal_entries + ledger_lines
    H->>PG: INSERT financial_transactions
    H->>PG: INSERT outbox_messages
    H->>PG: COMMIT
    Note over PG: atomic by definition -<br/>one transaction, one commit

    loop every 500 ms
        W->>PG: claim batch (FOR UPDATE SKIP LOCKED)
        W->>K: publish (acks=all)
        K-->>W: partition + offset
        W->>PG: mark Published
    end
```

The event is written as a **row**, in the same transaction as the balance change. Commit is
atomic by definition. A separate worker then publishes it.

Delivery becomes **at-least-once** — never zero.

## How two workers avoid publishing the same row

Every instance of the service runs the worker. Claiming uses `FOR UPDATE SKIP LOCKED`:

```sql
SELECT id
FROM outbox_messages
WHERE (status = 0 AND next_attempt_at_utc <= $1)
   OR (status = 1 AND claimed_at_utc < $2)   -- steal claims from dead workers
ORDER BY occurred_at_utc
LIMIT $3
FOR UPDATE SKIP LOCKED;
```

Worker A locks the rows it selected. Worker B's identical query **skips** those locked rows
rather than blocking, and returns the next ones. Both make progress, neither sees the same row,
and there is no leader election, no distributed lock, and no advisory lock to leak.

The `status = 1 AND claimed_at_utc < ...` branch recovers rows whose worker was OOM-killed while
holding a claim. Without it, those events would never be delivered.

**Claim and publish are separate transactions on purpose.** Holding a row lock during a network
round trip to Kafka would serialise the whole system on broker latency.

## Why exactly-once does not exist here, and this code does not pretend otherwise

If the process dies **after** Kafka acknowledged the message but **before** the outbox row is
marked `Published`, the next cycle publishes it again. That is unavoidable without a distributed
transaction. `EnableIdempotence = true` on the producer deduplicates broker-side *retries within
one producer session* — it does not survive a process restart, and it says nothing about the
database side.

The honest description is **at-least-once delivery plus idempotent consumers**, which people
often call "effectively once".

## The inbox

Every consumer with a persistent side effect records what it has processed:

```csharp
// composite key: the same event must be processable once PER CONSUMER GROUP,
// because notification and audit both legitimately handle it.
entity.HasKey(x => new { x.ConsumerName, x.EventId });
```

`InboxTransactionRunner` runs the side effect and the inbox insert in **one local transaction**:

```
BEGIN
  ├─ INSERT inbox_messages (consumer, event_id)   <- first, so a duplicate fails fast
  ├─ run the handler (the business side effect)
  └─ COMMIT
```

- Handler throws → transaction rolls back → the inbox row disappears too → Kafka redelivers → a
  genuine retry.
- Handler succeeds → both commit together → the consumer commits the Kafka offset afterwards.
- Process dies in that last gap → redelivery finds the inbox row and **skips the side effect**.

**The pre-check is not the guarantee.** `AnyAsync` is a cheap fast path; two consumer instances
can both pass it before either inserts. The unique constraint is what makes it correct. Shipping
only the check gives you a bug that appears once a month under load.

Proven by `LedgerPersistenceTests.The_inbox_makes_a_duplicate_event_a_no_op`: three deliveries of
the same event id, exactly one side effect.

## Offsets are committed manually, after the database

```csharp
EnableAutoCommit = false,
EnableAutoOffsetStore = false,
```

Auto-commit acknowledges on a timer, so a crash can advance the offset past a message that was
never handled — silent data loss, the failure mode you least want in a bank. Here the offset is
committed only after the handler and the inbox row have committed to PostgreSQL.

## Retry, then dead-letter

Transient failures retry in-process with exponential backoff **plus jitter** (without jitter,
every instance in the group retries in lockstep and hammers the database together). A message
that still fails goes to the group's dead-letter topic with the reason in its headers, and only
then is the offset committed.

Blocking the partition forever on one poison message would stop every other customer's events
queued behind it.

A `JsonException` skips the retries entirely — a malformed payload will never parse, so retrying
it only delays everything behind it.

One DLQ **per consumer group**, not per topic: the thing that failed is a consumer, and whoever
triages wants "everything the notification service could not handle" in one place.

## Outbox row lifecycle

```
Pending ──claim──> InFlight ──published──> Published ──retention──> deleted
   ^                   │
   └──── failed ───────┘   (exponential backoff: 1s, 2s, 4s ... capped at 5 min)
                           after MaxRetries -> DeadLettered + LogCritical + metric
```

Published rows are deleted after `RetentionDays` (7) by a cleanup pass that runs at most hourly,
using `ExecuteDeleteAsync` — one `DELETE` statement rather than loading entities to delete them
one at a time.

## Verified live

```
          event_type          |              topic              | status | partition | offset
------------------------------+---------------------------------+--------+-----------+--------
 bank.account.opened          | bank.account.opened.v1          |      2 |         0 |      0
 bank.money.deposited         | bank.money.deposited.v1         |      2 |         1 |      0
 bank.money.withdrawal-failed | bank.money.withdrawal-failed.v1 |      2 |         2 |      0
```

`status = 2` is `Published`, with the broker partition and offset recorded for traceability.
