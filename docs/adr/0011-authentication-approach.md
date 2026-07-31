# ADR-0011: Symmetric dev JWTs now, external OIDC provider in production

**Status:** Accepted · **Date:** 2026-07-30

## Decision

Resource servers validate JWT bearer tokens. Locally, tokens are HS256-signed with a shared secret
supplied by configuration (`Jwt:SigningKey`), so the repository runs from one `docker compose up`
with no external identity provider.

Authorisation is **permission-based**, not role-based, at the endpoint:

```csharp
[Authorize(Policy = BankingPermissions.MoneyWithdraw)]   // "money:withdraw"
```

Roles (`customer`, `support`, `auditor`, `administrator`) map to permission sets in one place.

## Why permissions rather than roles at the endpoint

`[Authorize(Roles = "support,administrator")]` scatters the authorisation model across every
controller. "What can support actually do?" becomes a grep exercise, and adding a role means
editing every attribute. Declaring the *capability* an endpoint needs inverts that: the identity
service decides which roles carry which capabilities, and a token audit shows exactly what a
principal could do at the moment it was issued.

Administrators are **not** implicitly allowed everything — they receive an explicit permission set.

## Ownership checks are separate from permissions

`money:withdraw` says the caller may withdraw *in principle*. It does not say from *whose* account.
`ICurrentUser.CanActOnBehalfOf(customerId)` is checked in the Application handler, after the
account is loaded, because only then is the owner known. Doing it in an attribute is impossible
and doing it in the controller would put a business rule there.

## What production must replace

| Here | Production |
|---|---|
| HS256 shared secret | RS256/ES256 — resource servers hold only a **public** key and cannot mint tokens |
| Key in an env var | Key in a KMS/HSM, rotated, never in process memory longer than needed |
| Tokens minted by a script | A real OAuth2/OIDC provider (Entra ID, Keycloak, Auth0) with proper flows |
| No MFA | MFA mandatory for staff roles, step-up auth for high-value transfers |
| No token revocation list | Short-lived access tokens + refresh rotation + a revocation check |

`ClockSkew` is reduced from the 5-minute default to 30 seconds: a five-minute grace period on a
fifteen-minute access token is a very large window for a stolen token.

## Never logged

Passwords, raw tokens, secrets, full account numbers. Account numbers are masked at every process
boundary (`Masking.MaskAccountNumber` → `****************0004`).
