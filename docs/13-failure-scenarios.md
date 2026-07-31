# 13. Failure Scenarios

Real failures found or deliberately designed for, and what the system does about each.

---

## The change-tracker leak

**This is a real defect that was found by running the system, not by reading it.** It is
documented in full because the bug is subtle, the symptom is severe, and the detection mechanism
is the whole reason the reconciliation job exists.

### Symptom

Routine reconciliation after a manual test run:

```
                  id                  | materialised | derived_from_ledger
--------------------------------------+--------------+---------------------
 019fb474-f6fc-7fce-ba4d-44117d1b6500 |    1000.0000 |                   0
```

An account with a balance of 1000.00 and **no ledger lines behind it**. Money created from
nothing — the single worst class of bug a banking system can have.

### Root cause

A deposit failed partway through, *after* the aggregate's balance had been mutated in memory:

1. `TransactionPosting.Deposit` called `account.ApplyCredit(...)` → `_ledgerBalance` = 1000 in memory.
2. It then raised `MoneyDeposited`, which reads `account.LedgerBalance`, which threw.
3. The handler's `await using` disposed the transaction → **PostgreSQL rolled back correctly**.
4. `IdempotencyFilter` then recorded the failure via `IdempotencyStore.FailAsync`, which called
   `SaveChangesAsync()` on the **same DbContext**.

Step 4 is the bug. **Rolling back the database transaction does not roll back the EF Core change
tracker.** The `BankAccount` was still tracked as `Modified` with its in-memory balance of 1000,
so that `SaveChanges` — running outside any transaction — flushed it. The journal entry was never
inserted, because that had only been *added* to the tracker inside the rolled-back scope and the
handler never reached `SaveChanges`.

### Fix

Two changes, both defensive:

1. **`LedgerUnitOfWork` clears the change tracker on any uncommitted dispose.** A rollback is now
   total: the context forgets everything the failed unit of work touched.

   ```csharp
   if (!wasCommitted)
   {
       context.ChangeTracker.Clear();
   }
   ```

2. **`IdempotencyStore` owns a separate `DbContext`** created from `IDbContextFactory`. Its writes
   deliberately commit outside the business transaction, so they must never be able to flush
   entities belonging to it.

### Regression test

`LedgerPersistenceTests.A_rolled_back_transaction_leaves_no_trace_in_the_change_tracker` reproduces
the exact sequence against a real PostgreSQL and asserts the balance is untouched and only the
opening deposit's ledger line exists.

### The lesson

Reconciliation is not paperwork. It is the mechanism that turns "money appeared from nowhere" from
an undetected corruption into a caught bug. Any system that maintains a cached balance needs a job
that re-derives it and screams when they differ.

---

## Two simultaneous withdrawals that together exceed the balance

**Handled by** `SELECT ... FOR UPDATE` in `AccountRepository.GetForUpdateAsync`.

The second transaction blocks until the first commits, then re-reads the decreased balance and
correctly raises `InsufficientFundsException` → 422.

Verified with 10 concurrent withdrawals of 100.00 against 700.00: exactly 7 succeeded, 3 were
rejected, final balance 0.00. Tests: `Two_concurrent_withdrawals_cannot_together_exceed_the_balance`,
`Ten_concurrent_withdrawals_settle_to_exactly_the_right_balance`.

---

## Duplicate request with the same Idempotency-Key

**Handled by** the `idempotency_records` table and its unique index on `(endpoint, key)`.

- Same key, same body → the stored response is replayed verbatim with `Idempotency-Replayed: true`.
  **No ledger effect.** Verified live: balance stayed at 750.00 after a replayed 1000.00 deposit.
- Same key, different body → `409 idempotency_key_reuse`. A client bug must not silently receive
  the answer to a different question.
- Same key, concurrent → the loser of the unique-index race gets `409` with `Retry-After: 1`.

**Failures are stored too.** A withdrawal rejected for insufficient funds returns the same
rejection on retry, rather than being re-evaluated against a balance that has since been topped up.

---

## Deadlock between two opposing transfers

**Prevented** by locking accounts in ascending id order, so both transfers request the same row
first and one simply waits.

**If one happens anyway** (a code path that locks out of order), PostgreSQL detects it within
`deadlock_timeout` (500 ms in the compose file) and kills a victim with SQLSTATE `40P01`.
`TransactionRetryPolicy` classes that as retryable and re-runs the whole unit of work with
jittered backoff.

---

## Duplicate Kafka event delivery

**Handled by** the inbox. `(ConsumerName, EventId)` is a composite primary key; the side effect
and the inbox row commit together. A redelivery finds the row and skips the work.

Test: `The_inbox_makes_a_duplicate_event_a_no_op` — three deliveries, one side effect.

---

## Consumer crashes after the database commit but before the offset commit

**Expected and safe.** Kafka redelivers on rebalance; the inbox recognises the `EventId` and skips.
This is precisely the window that makes exactly-once impossible and the inbox necessary.

The reverse ordering — committing the offset first — would lose the message entirely on a crash,
which is why `EnableAutoCommit = false`.

---

## Outbox worker dies holding a claim

**Handled by** stale-claim reclaim. Rows in `InFlight` whose `claimed_at_utc` is older than
`StaleClaimMinutes` (5) are picked up by any worker. Without this they would sit undelivered
forever.

---

## Kafka is completely unavailable

- **Writes keep working.** Business transactions commit; outbox rows accumulate as `Pending`.
  This is the outbox's second benefit: the broker is not on the critical path of a payment.
- The worker retries with exponential backoff to a 5-minute cap.
- After `MaxRetries` (10) a row is `DeadLettered` with `LogCritical` and the
  `banking.outbox.dead_lettered` metric.
- `/health/ready` reports unhealthy, so the pod is removed from the load balancer while staying
  alive to recover.

**Monitor the outbox backlog.** A growing `Pending` count is the earliest signal that events are
not flowing.

---

## PostgreSQL is unavailable

- `/health/ready` fails → traffic is routed away.
- `/health/live` **still passes**, deliberately. If liveness depended on the database, a blip
  would restart every pod simultaneously and turn a recoverable failure into an outage.

---

## Poison message on a topic

Retried `MaxConsumerRetries` (3) times with jittered backoff, then written to the consumer group's
DLQ with `x-dead-letter-reason`, `x-dead-letter-source-topic` and `x-dead-letter-attempts` headers.
Only then is the offset committed, so the partition keeps moving.

A `JsonException` skips the retries — an unparseable payload will never parse.

**If even the DLQ write fails**, the consumer logs `LogCritical` and commits anyway. Not committing
would block the partition indefinitely for every other customer; the message remains recoverable
from the source topic within its retention window. This is a deliberate, documented trade-off.

---

## Direct database tampering

A `psql` session with valid credentials attempting to rewrite history:

```
banking=> UPDATE journal_entries SET description = 'tampered' WHERE id = '...';
ERROR:  Table journal_entries is append-only. Post a compensating reversal entry
        instead of attempting UPDATE.
```

Blocked by trigger, not by application code. Test:
`The_database_refuses_to_update_or_delete_a_posted_ledger_line`.

---

## Currency mismatch mid-flight

`Money`'s operators throw `CurrencyMismatchException` rather than coercing. There is no implicit
conversion anywhere in the type, so a cross-currency bug is a compile-time-shaped runtime failure
at the first arithmetic operation, not a silently wrong balance.

---

## `decimal` scale drift (found live)

PostgreSQL `numeric(19,4)` returns scale-4 decimals, and `decimal` addition **keeps the larger
operand's scale**: `0.0000m + 1000.00m == 1000.0000m`. An early version of `Money.Create` rejected
any amount with more decimal places than the currency allows, which rejected every balance read
back from the database.

Fixed by checking **whether rounding would change the value**, not how many digits were typed:
`10.005 USD` is still rejected (real precision loss); `1000.0000 USD` is accepted and normalised.
Regression tests: `Create_accepts_trailing_zeros_because_no_precision_is_lost`,
`Arithmetic_normalises_scale_so_balances_do_not_grow_trailing_zeros`.
