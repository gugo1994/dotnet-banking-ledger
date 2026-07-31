# 9. Concurrency and PostgreSQL

Two people withdrawing from one account at the same instant is not an edge case in banking — it
is Tuesday. This document explains exactly what this system does about it, and why.

## The failure everyone writes on their first attempt

```csharp
var account = await db.Accounts.FindAsync(id);   // reads balance 100
if (account.Balance >= 80) {                     // true
    account.Balance -= 80;                       // 20 in memory
    await db.SaveChangesAsync();                 // writes 20
}
```

Two requests run this simultaneously under PostgreSQL's default **Read Committed** isolation.
Both read 100. Both decide 80 is affordable. Both write 20. The account has paid out 160 from a
balance of 100, and the final balance says 20.

Read Committed does *not* prevent this. It only guarantees you never read uncommitted data — it
says nothing about the value changing between your read and your write.

## What this system does instead: `SELECT ... FOR UPDATE`

`AccountRepository.GetForUpdateAsync` takes a row lock before reading:

```csharp
// Take the lock first. Any concurrent transaction reaching this line for the same
// account blocks here until we commit or roll back.
await context.Database
    .SqlQuery<Guid>($"SELECT id FROM accounts WHERE id = {accountId.Value} FOR UPDATE")
    .ToListAsync(cancellationToken);

return await context.Accounts.Include(a => a.Holds)
    .FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
```

Now the second transaction blocks, then re-reads the **decreased** balance and correctly refuses.

**Verified against the running service** — 10 simultaneous withdrawals of 100.00 against a
balance of 700.00:

```
HTTP status counts:
      7 201
      3 422
final balance: 0.0
completed withdrawals: 7
failed withdrawals: 3
```

Seven succeeded, three were rejected for insufficient funds, and the balance landed exactly on
zero. Never negative, never over-paid.

## Why not just raise the isolation level?

| Approach | What it costs |
|---|---|
| `SERIALIZABLE` | PostgreSQL aborts transactions with SQLSTATE 40001 under contention. Every handler still needs retry logic, and throughput collapses on hot accounts. |
| `REPEATABLE READ` | Same abort problem, weaker guarantee. |
| **`READ COMMITTED` + `FOR UPDATE`** | **Precise**: locks exactly the rows that matter, for exactly as long as the transaction. Predictable latency, no retry storm. |

Explicit locking is chosen because the lock scope is *known* — we know precisely which accounts a
transfer touches. Serializable is for workloads where you cannot know that in advance.

## Deadlock avoidance in transfers

A transfer locks two rows. Alice→Bob and Bob→Alice arriving together would deadlock if each
locked its own source first:

```
T1: lock(Alice) ... wants lock(Bob)
T2: lock(Bob)   ... wants lock(Alice)     -> deadlock
```

PostgreSQL detects this in `deadlock_timeout` (500 ms here) and kills one transaction. But a
killed transaction is a failed customer payment. So it is made **impossible** rather than merely
recoverable — locks are always acquired in ascending account-id order:

```csharp
// DEADLOCK AVOIDANCE: always lock in ascending id order.
var ordered = accountIds.Select(a => a.Value).OrderBy(v => v).ToArray();
await context.Database
    .SqlQuery<Guid>($"SELECT id FROM accounts WHERE id = ANY({ordered}) ORDER BY id FOR UPDATE")
    .ToListAsync(cancellationToken);
```

Both transfers now queue behind the same first row. One waits; neither dies.

## Optimistic concurrency: `xmin` as the version token

Pessimistic locks protect the write path. Read-modify-write flows that do *not* lock are protected
by PostgreSQL's system column `xmin` — the id of the transaction that last wrote the row:

```csharp
builder.Property(a => a.Version)
    .HasColumnName("xmin").HasColumnType("xid")
    .ValueGeneratedOnAddOrUpdate()
    .IsConcurrencyToken();
```

EF Core appends `WHERE xmin = @original` to every UPDATE. Zero rows affected means somebody else
won, and EF throws `DbUpdateConcurrencyException`.

The advantage over a hand-maintained `version` column: **PostgreSQL maintains `xmin` itself**.
There is no code path that can forget to increment it.

## Retry policy

`TransactionRetryPolicy` re-runs the **entire unit of work** — not just the commit — for:

| SQLSTATE | Meaning | Retryable? |
|---|---|---|
| `40001` | `serialization_failure` | yes — nothing was committed |
| `40P01` | `deadlock_detected` | yes — PostgreSQL already picked a victim |
| `23505` | `unique_violation` | **no** — deterministic; handled as an idempotency/inbox race |
| business rule failure | insufficient funds etc. | **no** — retrying gives the same answer |

Backoff is **full jitter**. Without jitter the two transactions that just deadlocked wake at the
same instant and deadlock again:

```csharp
var delay = TimeSpan.FromMilliseconds(
    Random.Shared.Next(BaseDelayMilliseconds, BaseDelayMilliseconds * (1 << attempt)));
```

After the budget is spent the caller gets `ConcurrencyConflictException` → HTTP 409, and may
safely retry with the same `Idempotency-Key`.

## Idempotency is enforced by a unique index, not by application code

```csharp
entity.HasIndex(x => new { x.Endpoint, x.IdempotencyKey })
      .IsUnique()
      .HasDatabaseName("ux_idempotency_endpoint_key");
```

A check-then-insert in application code has a race window between the check and the insert. Two
concurrent identical requests both pass the check. The unique index is what actually decides;
the pre-check merely avoids paying for a rolled-back transaction in the common case.

Both paths are exercised by `LedgerPersistenceTests.The_unique_index_is_what_makes_idempotency_keys_safe_under_concurrency`.

## Transaction boundaries

Every money-moving handler follows one shape:

```
retry policy
  └─ BEGIN (Read Committed)
       ├─ SELECT ... FOR UPDATE on every account, in id order
       ├─ domain validation + posting  (balanced entry + balance update)
       ├─ INSERT financial_transactions
       ├─ INSERT outbox_messages        <- the event joins the SAME transaction
       ├─ SaveChanges
       └─ COMMIT
```

**A rollback must also clear the change tracker.** Rolling back the database transaction does not
undo the in-memory mutation of a tracked aggregate, and a later `SaveChanges` on the same context
would flush it *outside* the transaction that was supposed to contain it. `LedgerUnitOfWork`
calls `ChangeTracker.Clear()` on any uncommitted dispose. This is not hypothetical — see
[13-failure-scenarios.md](13-failure-scenarios.md#the-change-tracker-leak).

## Indexes that make this affordable

| Index | Kind | Why |
|---|---|---|
| `ux_accounts_account_number` | unique | account numbers are customer-facing |
| `ix_accounts_active` | **partial** `WHERE status = 1` | operational queries skip closed history |
| `ix_outbox_pending` | **partial** `WHERE status = 0` | index holds only undelivered rows, so it stays tiny next to 50M published ones |
| `ix_holds_expiring` | **partial** `WHERE status = 1` | only active holds can expire |
| `ix_transactions_source_created` | composite, DESC | exactly matches the keyset `ORDER BY` |
| `ix_ledger_lines_posting_account` | composite | makes reconciliation an index range scan |
| `ux_idempotency_endpoint_key` | unique | the idempotency guarantee itself |

## Pagination that does not degrade

`OFFSET 100000 LIMIT 50` makes PostgreSQL read and discard 100 000 rows. Keyset pagination
compares against the last row's sort key instead:

```csharp
query = query.Where(t =>
    t.CreatedAtUtc < cursor.CreatedAtUtc ||
    (t.CreatedAtUtc == cursor.CreatedAtUtc && t.Id.Value.CompareTo(cursor.Id) < 0));
```

Constant cost at any depth, and — unlike offset — it cannot skip or repeat rows when new
transactions arrive between pages, which for a statement is a correctness issue, not a nicety.
The id is in the key because two transactions can share a timestamp.

`PageSize + 1` rows are fetched so "is there another page" needs no second `COUNT` query.
