using System.Text.Json;
using Banking.EventContracts;
using Banking.Kafka;
using Microsoft.EntityFrameworkCore;

namespace Banking.Persistence;

/// <summary>
/// Turns a typed integration event into an outbox row on the current DbContext.
/// </summary>
/// <remarks>
/// Nothing is written to the database here - the row is only ADDED to the change tracker. It is
/// persisted by the same <c>SaveChangesAsync</c> that persists the balance change, inside the same
/// transaction. That is the entire trick, and it is why this type takes a DbContext rather than
/// opening its own.
/// </remarks>
public sealed class OutboxWriter(DbContext context)
{
    /// <summary>Enqueues an event. Call inside the business transaction, before SaveChanges.</summary>
    /// <param name="topic">Versioned topic from <see cref="Topics"/>.</param>
    /// <param name="aggregateId">Kafka partition key - the account or customer id.</param>
    public OutboxMessage Enqueue<TPayload>(
        string topic,
        string eventType,
        int eventVersion,
        string aggregateId,
        TPayload payload,
        string correlationId,
        DateTime occurredAtUtc,
        string? causationId = null)
        where TPayload : notnull
    {
        var integrationEvent = IntegrationEvent.Create(
            eventType, eventVersion, aggregateId, payload, correlationId, occurredAtUtc, causationId);

        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [EventHeaders.EventId] = integrationEvent.EventId.ToString(),
            [EventHeaders.EventType] = eventType,
            [EventHeaders.EventVersion] = eventVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [EventHeaders.CorrelationId] = correlationId,
            [EventHeaders.OccurredAt] = occurredAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };

        if (causationId is not null)
        {
            headers[EventHeaders.CausationId] = causationId;
        }

        var message = new OutboxMessage(
            integrationEvent.EventId,
            eventType,
            eventVersion,
            topic,
            aggregateId,
            EventSerializer.Serialize(integrationEvent),
            JsonSerializer.Serialize(headers, EventSerializer.Options),
            correlationId,
            causationId,
            occurredAtUtc);

        context.Set<OutboxMessage>().Add(message);
        return message;
    }
}
