# ADR-0013: No generic repository; locking semantics are part of the interface

**Status:** Accepted · **Date:** 2026-07-30

## Context

`IRepository<T>` with `GetById`/`Add`/`Remove` is the reflexive choice in .NET codebases.

## Decision

Purpose-built, non-generic repository interfaces. `IAccountRepository` exposes:

```csharp
Task<BankAccount?> FindAsync(AccountId id, CancellationToken ct);           // no lock: queries only
Task<BankAccount?> GetForUpdateAsync(AccountId id, CancellationToken ct);   // SELECT ... FOR UPDATE
Task<IReadOnlyList<BankAccount>> GetForUpdateAsync(                          // ordered, deadlock-free
    IReadOnlyCollection<AccountId> ids, CancellationToken ct);
```

## Why

A generic repository is caught between two failures:

- Expose `IQueryable<T>` and it hides nothing — it is a `DbSet` with extra steps, and EF Core's
  behaviour (tracking, split queries, translation limits) leaks through anyway.
- Expose only `GetById` and there is **nowhere for `GetForUpdateAsync` to live** — the single most
  safety-critical behaviour in this service.

Naming the locking semantics in the method name means a reviewer can see, at the call site,
whether a code path that is about to move money took a row lock. `GetById` cannot tell you that.

The same applies to `ListForAccountAsync`, whose keyset pagination is meaningless without knowing
the composite index behind it.

## Consequences

- More interfaces, each small and honest about what it does.
- No fake portability. These repositories are PostgreSQL-specific and say so; pretending otherwise
  while emitting `FOR UPDATE` would be worse.
