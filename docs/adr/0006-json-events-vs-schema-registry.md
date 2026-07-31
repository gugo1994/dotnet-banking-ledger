# ADR-0006: Versioned JSON contracts now, Schema Registry later

**Status:** Accepted · **Date:** 2026-07-30

## Decision

Integration events are JSON, wrapped in `IntegrationEvent<TPayload>`, on topics whose names carry
a version suffix (`bank.money.deposited.v1`).

## Why JSON here

Readable in `kafka-console-consumer` with no tooling, which matters enormously for a teaching
repository. Zero extra infrastructure. `System.Text.Json` needs no code generation.

## Compatibility rules

- **Additive change** (new optional/nullable property): bump `EventVersion` inside the envelope,
  same topic. `JsonUnmappedMemberHandling.Skip` means old consumers ignore it.
- **Breaking change** (remove, rename, retype): **new topic**, `...v2`. Old consumers keep reading
  v1 and never see a message they cannot parse. This is why the version is in the *topic name* and
  not only in the envelope — an incompatible change becomes invisible rather than poisonous.

## Migration to Schema Registry (Avro/Protobuf)

What a production system would gain: schemas enforced at *publish* time rather than discovered at
consume time, compatibility checks in CI, 5–10× smaller payloads, and generated types for
non-.NET consumers.

Migration path:
1. Register the current JSON schemas in a Schema Registry, compatibility mode `BACKWARD`.
2. Add a serializer to `Banking.Kafka` behind the existing `IEventPublisher` interface — the
   outbox stores an opaque payload string, so nothing above it changes.
3. Publish dual-format to `...v2` topics during a transition window.
4. Move consumers, then retire v1.

The `IEventPublisher` / `IIntegrationEventHandler<T>` seam exists precisely so this is a
serializer swap, not a rewrite.
