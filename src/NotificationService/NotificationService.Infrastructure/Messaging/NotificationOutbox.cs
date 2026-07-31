using Banking.EventContracts;
using Banking.Persistence;
using NotificationService.Application.Abstractions;
using NotificationService.Domain.Notifications;
using NotificationService.Infrastructure.Persistence;

namespace NotificationService.Infrastructure.Messaging;

/// <summary>
/// Publishes notification outcomes through the Transactional Outbox.
/// </summary>
/// <remarks>
/// <para>The anti-corruption layer on the way OUT: the domain entity becomes a versioned
/// <c>Banking.EventContracts</c> payload carrying only the MASKED recipient. The real address
/// never leaves this service, not even to a downstream consumer inside the bank.</para>
/// <para>Nothing is published here. The row is added to the DbContext and committed by the
/// delivery transaction, so the notification's status and the event announcing it land together
/// or not at all.</para>
/// </remarks>
public sealed class NotificationOutbox(NotificationDbContext context) : INotificationOutbox
{
    private const int V1 = 1;

    public void EnqueueSent(Notification notification, string correlationId, DateTime occurredAtUtc)
    {
        ArgumentNullException.ThrowIfNull(notification);

        new OutboxWriter(context).Enqueue(
            Topics.NotificationSent,
            EventTypes.NotificationSent,
            V1,
            // Keyed by CUSTOMER, so one customer's notification events stay ordered relative to
            // each other on the topic. Keying by notification id would scatter them.
            notification.CustomerId.ToString(),
            new NotificationSentPayload(
                notification.Id.ToString(),
                notification.CustomerId.ToString(),
                notification.Channel.ToString(),
                notification.Type.ToString(),
                notification.RecipientMasked,
                occurredAtUtc),
            correlationId,
            occurredAtUtc,
            // The event that triggered this notification directly caused this one. CorrelationId
            // gives the tree; CausationId gives the edges.
            causationId: notification.SourceEventId.ToString());
    }

    public void EnqueueFailed(Notification notification, bool willRetry, string correlationId, DateTime occurredAtUtc)
    {
        ArgumentNullException.ThrowIfNull(notification);

        new OutboxWriter(context).Enqueue(
            Topics.NotificationFailed,
            EventTypes.NotificationFailed,
            V1,
            notification.CustomerId.ToString(),
            new NotificationFailedPayload(
                notification.Id.ToString(),
                notification.CustomerId.ToString(),
                notification.Channel.ToString(),
                notification.Type.ToString(),
                notification.RecipientMasked,
                notification.FailureCode ?? "unknown",
                notification.FailureReason ?? "unspecified",
                notification.AttemptCount,
                willRetry,
                occurredAtUtc),
            correlationId,
            occurredAtUtc,
            causationId: notification.SourceEventId.ToString());
    }
}
