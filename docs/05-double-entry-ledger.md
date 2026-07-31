# 5. The Double-Entry Ledger

> This is the most important document in the repository. Everything else is plumbing around it.

## Why double entry at all

A balance column is a **cache**. It answers "how much is there now" and nothing else. It cannot
answer "why", it cannot be audited, and when it is wrong there is no way to discover that it is
wrong — let alone by how much or since when.

A ledger is an **append-only list of facts**. The balance is derived from it. When the cache and
the ledger disagree, the ledger is right and you have a bug you can actually find.

## Reading debits and credits from the bank's side

This is the single biggest source of confusion for developers new to banking:

```
Debit  increases ASSET     accounts,  decreases LIABILITY accounts
Credit decreases ASSET     accounts,  increases LIABILITY accounts
```

A customer's current account is a **liability of the bank** — the bank owes that money back. So:

| Operation  | Debit                        | Credit                       |
|------------|------------------------------|------------------------------|
| Deposit    | `ASSET:CASH`                 | `LIAB:DEPOSIT:{accountId}`   |
| Withdrawal | `LIAB:DEPOSIT:{accountId}`   | `ASSET:CASH`                 |
| Transfer   | `LIAB:DEPOSIT:{source}`      | `LIAB:DEPOSIT:{destination}` |
| Fee        | `LIAB:DEPOSIT:{accountId}`   | `INCOME:FEES`                |

That is why your bank statement says "credit" when money **arrives**: the statement is printed
from the bank's ledger, not yours.

Note the transfer row: cash is untouched. An internal transfer does not change how much money the
bank holds, only **who it owes it to**.

## The invariant, and where it is enforced

> Every journal entry has total debits == total credits, in a single currency, with at least two
> lines, and every line amount strictly positive.

It is checked in `JournalEntry.Create` — the *only* way to construct one. There is no code path
that produces an unbalanced entry, because there is no constructor that accepts one.

```csharp
var entry = JournalEntry.Create(
    transactionId, reference, description, postingDateUtc, effectiveDateUtc,
    [
        (PostingAccount.Cash(),                        PostingDirection.Debit,  amount),
        (PostingAccount.CustomerDeposit(account.Id),   PostingDirection.Credit, amount),
    ]);
// throws UnbalancedJournalEntryException before returning if the two sides differ
```

**Amounts are always positive; the sign lives in the direction.** Storing signed amounts is the
classic mistake — it makes "sum of debits" ambiguous and hides sign-flip bugs behind arithmetic
that still adds up.

Verified live against the running service:

```
 transaction_reference | debits    | credits   | verdict
-----------------------+-----------+-----------+----------
 DEP-20260730-F415BA   | 1000.0000 | 1000.0000 | BALANCED
 TRF-20260730-6C810A   |  250.0000 |  250.0000 | BALANCED
 WDR-20260730-9809B7   |  100.0000 |  100.0000 | BALANCED
```

## Two dates, on purpose

- **`PostingDateUtc`** — when the bank booked the entry (system time).
- **`EffectiveDateUtc`** — the value date the money is treated as having moved.

They differ for backdated corrections, weekend settlement and cut-off times, and interest is
calculated on the effective date. Collapsing them into one column is a mistake you discover during
your first month-end close.

## Corrections: reversal, never edit

```mermaid
flowchart LR
    A["JournalEntry #1<br/>DEBIT deposit 200<br/>CREDIT cash 200"] -->|"mistake found"| B["JournalEntry #2<br/>CREDIT deposit 200<br/>DEBIT cash 200<br/><i>reverses #1</i>"]
    A -.->|"never modified"| A
    B --> C["net effect on account: 0<br/>both entries remain visible"]
```

`JournalEntry.CreateReversal` produces the mirror image and records `ReversesJournalEntryId`.
The original is never touched.

Regulators require that a statement printed today for last month matches the one printed last
month. Editing history breaks that; compensating entries preserve it.

**This is enforced by the database, not only by the code.** Migration
`LedgerImmutabilityTriggers` installs a `BEFORE UPDATE OR DELETE` trigger on `journal_entries`
and `ledger_lines`:

```
banking=> UPDATE journal_entries SET description = 'tampered' WHERE id = '...';
ERROR:  Table journal_entries is append-only. Post a compensating reversal entry
        instead of attempting UPDATE.
```

"Our code never does that" is not an audit answer. A trigger is.

## The materialised balance, and how drift is detected

Summing every line for a 20-year-old account on each withdrawal is not viable, so
`accounts.ledger_balance` caches it. Two things make that safe:

1. **It is updated in the same transaction as the lines that caused the change.** The only way to
   move a balance is `TransactionPosting`, whose methods build the journal entry and call the
   `internal` `ApplyCredit`/`ApplyDebit` in the same breath. The Application layer physically
   cannot change a balance — the methods are not visible to it.

2. **Reconciliation re-derives the balance from the ledger and alarms on any difference.**

```sql
SELECT a.ledger_balance AS materialised,
       COALESCE(SUM(CASE WHEN l.direction = 2 THEN l.amount ELSE -l.amount END), 0) AS derived
FROM accounts a
LEFT JOIN ledger_lines l
  ON l.posting_account_reference = a.id AND l.posting_account_kind = 1
GROUP BY a.id, a.ledger_balance;
```

`ReconciliationWorker` runs this every 15 minutes; a mismatch emits `LogCritical` and increments
`banking.reconciliation.mismatches`, which should page someone.

**This is not theoretical — it caught a real bug during development.** See
[13-failure-scenarios.md](13-failure-scenarios.md#the-change-tracker-leak).

## Holds write no ledger entry

A hold reserves funds; it moves nothing. Ledger balance is untouched, available balance drops.
The journal entry appears at **capture**, which is when the money actually moves. Posting at
placement time would inflate turnover figures and double-count on capture.

| | Ledger balance | Available balance | Journal entry |
|---|---|---|---|
| Place hold  | unchanged | decreases | no  |
| Release hold| unchanged | increases | no  |
| Capture hold| decreases | net decrease | **yes** |

## What this ledger deliberately does not model

Honest limitations, so nobody mistakes this for a core banking platform:

- **No multi-currency entries.** One entry, one currency. A real FX posting needs a rate, a
  spread and a pair of positions; that is a system of its own.
- **No accounting periods or closing.** No period-end lock, no trial balance, no P&L rollup.
- **No interest accrual.** That needs day-count conventions and higher intermediate precision
  than `Money` allows on purpose.
- **No chart-of-accounts hierarchy.** Five posting-account kinds, flat.
- **No settlement or nostro/vostro accounting.** "Cash" is a single synthetic account.
