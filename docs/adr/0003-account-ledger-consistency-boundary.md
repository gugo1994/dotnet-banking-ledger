# ADR-0003: Accounts and the ledger share one bounded context

**Status:** Accepted · **Date:** 2026-07-30

## Context

An internal transfer must debit one account and credit another. Should "accounts" and "ledger" be
separate services?

## Decision

**No.** `AccountLedgerService` owns accounts, holds, journal entries, ledger lines and financial
transactions, in **one database and one transaction boundary**.

## Why

Split them and a transfer needs a saga:

```
debit source -> publish -> credit destination
                        -> if it fails, publish a compensating credit
```

Between those steps the money exists in neither account. The customer can observe it missing. The
compensation itself can fail, and now you need a compensation for the compensation. You have
traded a property the database gives you for free — atomicity — for a distributed state machine
that is strictly harder to get right and strictly harder to audit.

Kept together, the entire operation is:

```sql
BEGIN;
  SELECT ... FOR UPDATE (both accounts, in id order);
  UPDATE accounts SET ledger_balance = ... ;   -- both
  INSERT journal_entries + ledger_lines;       -- one balanced entry, both legs
  INSERT financial_transactions;
  INSERT outbox_messages;
COMMIT;
```

Money conservation is **structural**: both legs are lines of one `JournalEntry`, whose factory
refuses to construct an unbalanced entry. "Debit 100, credit 90" is not a bug that can be written.

## The rule this establishes

> Draw service boundaries where **transactional consistency is not required**. Never split a
> consistency requirement across a network.

Notifications, audit and the customer profile genuinely tolerate eventual consistency — a
notification arriving 200 ms later is fine. A half-completed transfer is not.

## Consequences

- `AccountLedgerService` is the largest service. Accepted.
- Cross-bank transfers (a different problem) *would* need a saga, and would be modelled as such.
