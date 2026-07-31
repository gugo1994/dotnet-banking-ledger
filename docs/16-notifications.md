# 16. Notification Service

Consumes ledger events from Kafka and turns them into customer messages over e-mail, SMS and push.

## Events consumed

| Topic | Notification type(s) | Notes |
|---|---|---|
| `bank.money.deposited.v1` | `DepositCompleted` | |
| `bank.money.withdrawn.v1` | `WithdrawalCompleted` | |
| `bank.money.withdrawal-failed.v1` | `WithdrawalFailed`, `SuspiciousActivity` | 3 declines in 10 min raises the second |
| `bank.transfer.completed.v1` | `TransferSent` **and** `TransferReceived` | one event, both parties, different wording |
| `bank.transfer.failed.v1` | `TransferFailed` | **sender only** |
| `bank.balance.low.v1` | `LowBalance` | re-filtered against the customer's own threshold |

All six share consumer group `notification-service` and dead-letter topic
`bank.dlq.notification.v1`. One DLQ per *consumer*, not per topic: whoever triages wants
everything this service could not handle in one place.

## Events published

`bank.notification.sent.v1` and `bank.notification.failed.v1`, through the Transactional Outbox,
keyed by **customer id** so one customer's notification events stay ordered. `causationId` points
at the ledger event that triggered them.

## Why a transfer produces two notification types

`NotificationType` is deliberately **not** the same enum as the integration event type. One event
means different things to the two parties, each side's own preferences apply independently, and a
customer subscribes to "transfers", not to `bank.transfer.completed.v1`. A new topic therefore
never forces a schema change on stored preferences.

A failed transfer notifies only the **sender**: telling the destination about money that never
arrived leaks that somebody tried to pay them and is not actionable.

## Preferences

| Setting | Default | Notes |
|---|---|---|
| Channels | `Email` only | Conservative on cost; SMS is billed per segment |
| Subscriptions | all types | Never silent about a fraud signal |
| Low-balance threshold | none | Optional; requires a currency to be comparable |
| Language | `en` | `en`, `hy`, `ru`; unsupported falls back rather than throwing |
| Quiet hours | disabled | Stored as **local** wall-clock + IANA zone |
| Contacts | none | Set only through the authenticated API |

### Contacts live here, and only here

Integration events carry **masked** contact details (`a***e@bank.local`) because a topic is
readable by every consumer, replica and backup. The real address the provider needs is supplied by
the customer through `PUT /notification-preferences` and never leaves this service's database — not
even to a downstream consumer inside the bank.

Consequence: a channel with no configured endpoint produces a `Skipped` notification with reason
`no_recipient_configured` rather than a failure. That is a real state you will see on a fresh
system, and it is correct.

### Quiet hours are evaluated in the customer's zone

"Do not text me between 22:00 and 07:00" is a statement about the customer's clock. Everything is
stored in UTC, so the preference carries an IANA zone id and the comparison converts at evaluation
time. Storing the window pre-converted to UTC breaks twice a year at the DST transition.

Wrap-around (start > end) is the normal case and is handled explicitly.

**Urgent types ignore quiet hours**: `WithdrawalFailed`, `TransferFailed`, `SuspiciousActivity`.
A customer who asked not to be disturbed still wants to know their card was declined.

## Skips are recorded, never silent

"Why didn't I get a text?" is a real support question. Every suppressed notification is stored with
a reason:

| `skip_reason` | Meaning |
|---|---|
| `not_subscribed` | Customer opted out of this type |
| `no_channels_enabled` | Customer switched everything off |
| `quiet_hours` | Inside the window, and the type is not urgent |
| `no_recipient_configured` | Channel enabled but no address set |

## Planning and delivery are separate

```
Kafka event ──► inbox txn ──► notifications (Pending)      fast, database only
                                     │
              delivery worker ◄──────┘   claims with FOR UPDATE SKIP LOCKED
                     │
                     ├─ txn: mark Sending
                     ├─ provider call        ← OUTSIDE any transaction
                     └─ txn: mark Sent/Failed + outbox row
```

The consumer handler must be fast and touch only the database. Holding a transaction open across a
call to an SMS gateway is how a slow provider becomes database connection exhaustion, and how a
provider timeout becomes a rolled-back inbox row and an infinite redelivery loop.

It also makes retry free: a transient failure sets `next_attempt_at_utc` into the future and the
worker picks the row up when its time comes. No in-memory retry state, so a pod restart loses
nothing.

## Failure classification is the sender's most important job

```csharp
DeliveryResult.Success(providerMessageId)
DeliveryResult.Transient("provider_unavailable", "...")   // retry: 2s, 4s, 8s, then give up
DeliveryResult.Permanent("invalid_recipient", "...")      // never retry
```

Returning `Transient` for a malformed address burns the budget on something that can never
succeed; returning `Permanent` for a timeout silently drops a message. Both are worse than the
delivery failure itself.

`NotificationDeliveryService.MaxAttempts` is 4.

## Channels use composition

```csharp
public interface INotificationSender
{
    NotificationChannel Channel { get; }
    Task<DeliveryResult> SendAsync(Notification notification, CancellationToken ct);
}
```

`NotificationDeliveryService` receives `IEnumerable<INotificationSender>` and routes by `Channel`.
An SMS sender is not "a kind of" e-mail sender — the three share an interface and nothing else.
Adding WhatsApp is one class plus one DI line; no existing file changes.

`SimulatedSenderBase` is the one justified abstract class here: the three simulated providers
genuinely *are* simulated providers and share latency simulation, the deterministic failure hooks
and the delivery log. The outside world still only sees the interface.

### Simulated providers

| Trigger | Result |
|---|---|
| Address contains `transient-fail` | forced transient failure |
| Address contains `permanent-fail` | forced permanent failure |
| Invalid address for the channel | permanent `invalid_recipient` |
| `Notifications:Simulator:TransientFailureRate` | random chaos, **0 by default** |
| `Notifications:Simulator:OutputDirectory` | writes a readable transcript per delivery |

Deterministic triggers are what let the integration tests assert retry-versus-give-up without
waiting on a coin flip.

## Masking

- Account numbers arrive **already masked** from the publishing service and are used verbatim.
  This service never sees a full account number.
- `NotificationFacts` — the only type a template can read — has no field for an unmasked number.
  A template cannot leak what it was never given.
- `Notification.RecipientMasked` is derived per channel and is the only form in logs, API
  responses and Kafka payloads.
- Even the customer's own preferences endpoint returns the masked contact. The server already
  knows the real value; echoing it back only creates another place it can leak.

Enforced by `DesignRuleTests.Notification_api_responses_never_expose_an_unmasked_recipient`.

## Routes

| Method | Route | Permission |
|---|---|---|
| `GET` | `/api/v1/customers/{customerId}/notifications` | `notifications:read` |
| `GET` | `/api/v1/customers/{customerId}/notification-preferences` | `notifications:read` |
| `PUT` | `/api/v1/customers/{customerId}/notification-preferences` | `notifications:write` |

All require a bearer token and pass an ownership check: a customer sees only their own data;
`support` and `administrator` may act on behalf of others.

**No `Idempotency-Key` is required.** These endpoints move no money and are naturally idempotent —
sending the same desired state twice leaves the same state. That is exactly the distinction the
ledger's financial endpoints do *not* have.

The notification list is read-only. A notification is a FACT about what the bank told a customer;
there is no endpoint to edit or delete one, for the same reason the ledger has none.

## Schema

| Table | Purpose |
|---|---|
| `notifications` | one row per channel per event |
| `notification_preferences` | one row per customer |
| `inbox_messages` | deduplicates redelivered ledger events |
| `outbox_messages` | publishes sent/failed events |
| `idempotency_records` | present via the shared messaging schema; unused today |

Indexes worth knowing:

- `ix_notifications_due` — **partial**, `WHERE status = 0`. The delivery worker's claim query stays
  an index range scan even with millions of `Sent` rows.
- `ix_notifications_customer_created` — composite, DESC, matching the keyset `ORDER BY` exactly.
- `ix_notifications_customer_type_created` — repeated-failure detection.
- `ix_notifications_correlation`, `ix_notifications_source_event` — incident forensics.

### Two schema details that bite

**The subscription set is a sorted CSV column, not a child table.** It is small, always read whole,
never queried by element, and readable in `psql` during an incident. It needs an EF
`ValueComparer` — without one EF compares the list **by reference** and never notices a change.
Covered by `Changing_the_subscription_set_is_detected_by_the_value_comparer`.

**`payload` is `jsonb`, and PostgreSQL normalises jsonb on storage** (key order and whitespace).
`"willRetry":true` comes back as `"willRetry": true`, so asserting on raw JSON *text* against a
jsonb column is a trap. Parse it.

## Known limitations

- **The customer's low-balance threshold can only narrow, not widen.** The ledger decides when to
  publish `bank.balance.low.v1` using its own per-account threshold; this service then re-filters
  against the customer's. A customer threshold *higher* than the ledger's produces no extra events,
  because the event was never published. Closing this needs the ledger to consume preference
  changes — deliberately not built.
- No notification batching or digest ("you had 12 transactions today").
- No provider webhooks, so `Sent` means *the provider accepted it*, not that it was read.
- No per-channel rate limiting; a burst of ledger events produces a burst of messages.
- Templates are compiled in, not stored. Changing wording is a deploy.
