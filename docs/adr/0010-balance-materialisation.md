# ADR-0010: Cache the balance, reconcile it continuously

**Status:** Accepted · **Date:** 2026-07-30

## Context

The ledger is the source of truth. Deriving a balance means `SUM` over every line an account has
ever had — not viable on the write path for a 20-year-old account.

## Decision

Cache the balance in `accounts.ledger_balance`, and make two things structurally true:

1. **It changes only in the same transaction as the lines that caused the change.**
   `BankAccount.ApplyCredit`/`ApplyDebit` are `internal`, so only `TransactionPosting` — which
   builds the balanced journal entry in the same method — can call them. The Application layer
   *cannot* write a balance.

2. **A background job re-derives it from the ledger and alarms on any difference.**
   `ReconciliationWorker` runs every 15 minutes; a mismatch emits `LogCritical` and increments
   `banking.reconciliation.mismatches`.

## Why not a materialised view or a trigger

- A materialised view needs refreshing, and a stale balance on the withdrawal path is exactly the
  bug we are avoiding.
- A trigger maintaining the balance moves a core business rule into SQL, where it cannot be unit
  tested and is invisible to anyone reading the domain model.

## Why reconciliation is not optional

The invariant holds through *normal* operation. Caches drift through the things you did not plan:
a manual `UPDATE` during an incident, a botched migration, a restore from a mid-transaction
backup, a bug in a future code path.

**This is not hypothetical.** Reconciliation caught a real defect during development — an account
showing 1000.00 with zero ledger lines, caused by an EF Core change-tracker leak after a rolled
back transaction. Full write-up in
[13-failure-scenarios.md](../13-failure-scenarios.md#the-change-tracker-leak).

Without reconciliation that would have been silent corruption. That is the whole argument.
