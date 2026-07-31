# ADR-0001: Separate deployable services, one PostgreSQL instance

**Status:** Accepted · **Date:** 2026-07-30

## Context

The system needs identity, customers, accounts + ledger, notifications and audit. The obvious
choices are a modular monolith or independently deployable services.

## Decision

**Separate deployable services**, each with its **own database and its own login role**, hosted on
a single PostgreSQL instance locally.

## Why

A modular monolith would honestly be the better *engineering* choice at this size — one
transaction boundary, one deployment, no network in the middle. It is rejected here for a specific
reason: the project's purpose is to teach the problems that *only* appear across process
boundaries. Outbox, inbox, at-least-once delivery, correlation propagation and eventual
consistency are all trivially avoidable in a monolith, and all unavoidable in a bank.

Database-per-service is enforced at the engine level, not by convention: `scripts/postgres-init.sql`
creates one login role per service with no rights on the others. A service *cannot* read another's
tables even if someone writes the SQL.

## Consequences

- More moving parts than the domain strictly needs.
- Eventual consistency between services must be designed for explicitly (see ADR-0003 for where
  the line is drawn).
- One PostgreSQL instance locally is a deliberate simplification: cheap on a laptop, and the role
  separation preserves the isolation property that matters. Production would use separate clusters.
