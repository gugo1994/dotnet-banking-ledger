# ADR-0012: Money as a `readonly record struct` over `decimal`

**Status:** Accepted · **Date:** 2026-07-30

## Decision

`Money` is an immutable `readonly record struct` holding a `decimal` amount and a `Currency`.

## Why not `double`/`float`

Binary floating point cannot represent 0.1. `0.1 + 0.2 != 0.3`. Summing a million transactions
drifts by cents, and cents that appear from nowhere are a regulatory incident. `decimal` is base-10
with an explicit scale, and maps to PostgreSQL `numeric` without loss.

## Why not `long` minor units (cents)

Tempting and used by some real systems. Rejected because the minor unit is currency-dependent
(JPY has 0 decimals, KWD has 3), so every operation would need the currency to interpret the
integer anyway — and a bare `long` invites accidental arithmetic with a non-money `long`.

## Why a struct, not a class

Small (one `decimal`, one string reference), immutable, value semantics: 10 USD from a deposit is
the same value as 10 USD from a transfer. Avoids an allocation per arithmetic step in ledger loops.

**The cost:** C# always allows `default(Money)`, and a struct cannot forbid its own zero value.
This is modelled explicitly — `IsUndefined` is checked by every operation, which throws rather
than treating an uninitialised value as zero of some arbitrary currency. This is the most common
mistake when moving a value object from class to struct.

## Scale rule (revised during development)

The check is **"would rounding to this currency's minor unit change the value?"**, not "how many
decimal places were typed".

- `10.005 USD` → rejected. Real precision loss.
- `1000.0000 USD` → accepted, normalised to `1000.00`. Trailing zeros lose nothing.

The first version used a syntactic digit count and **broke on every balance read back from the
database**: PostgreSQL `numeric(19,4)` returns scale-4 decimals, and `decimal` addition keeps the
larger operand's scale (`0.0000m + 1000.00m == 1000.0000m`). Found by running the service; see
[13-failure-scenarios.md](../13-failure-scenarios.md).

## Rounding

`MidpointRounding.ToEven` (banker's rounding). Always rounding .5 up introduces a systematic
upward bias that becomes real money over millions of postings.

`Allocate(n)` splits without losing minor units: `10.00 / 3` → `3.34, 3.33, 3.33`, not three
`3.33`s that sum to `9.99`.

## Deliberate limitation

`Money` models **settled, postable** amounts only. FX rates and interest accrual need 6+ decimal
places; such an engine would compute in a higher-precision type and round to `Money` at the
posting boundary.
