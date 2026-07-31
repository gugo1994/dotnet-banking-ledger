# ADR-0008: Controller-based APIs with URL-path versioning

**Status:** Accepted · **Date:** 2026-07-30

## Decision

MVC controllers (not Minimal APIs), with the version in the route: `/api/v1/accounts`.

## Why controllers

Minimal APIs are excellent and would work. Controllers are chosen because:

- **Filters compose cleanly.** `[Idempotent]` is an action filter that must run *around* the
  action, inspect bound arguments to hash the request, and capture the result to store it.
  That is natural in the MVC filter pipeline and awkward as endpoint filter plumbing.
- **Attribute-based authorisation** (`[Authorize(Policy = ...)]`) sits directly on the operation.
- It is what a bank's existing .NET estate looks like, which matters for a learning project.

## Why URL-path versioning

Visible in logs, curl-able by hand, and cacheable without a `Vary` header — unlike header or
media-type versioning. A future v2 gets a new controller and leaves v1 untouched.

`Asp.Versioning.*` is deliberately **not** referenced: with a single live version, literal
`[Route("api/v1/...")]` expresses the same thing with one fewer dependency. The package earns its
place when v2 appears and the two must be served side by side.

## What a controller is allowed to do

Bind and validate HTTP input, map it to a command, call **one** handler, map the result to a
status code. Nothing else — no `DbContext`, no business rule, no Kafka, no transaction. This is
enforced by `DesignRuleTests.Controllers_do_not_take_a_DbContext_dependency`.
