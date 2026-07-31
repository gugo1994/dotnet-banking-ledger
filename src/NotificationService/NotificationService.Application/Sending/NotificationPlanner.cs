using Banking.SharedKernel;
using Microsoft.Extensions.Logging;
using NotificationService.Application.Abstractions;
using NotificationService.Domain.Notifications;
using NotificationService.Domain.Templates;

namespace NotificationService.Application.Sending;

/// <summary>A request to tell one customer about one thing.</summary>
public sealed record NotificationRequest(
    CustomerId CustomerId,
    NotificationType Type,
    NotificationFacts Facts,
    Guid SourceEventId,
    string CorrelationId);

public interface INotificationPlanner
{
    /// <summary>Creates the notification rows this event should produce. Does NOT send them.</summary>
    Task<IReadOnlyList<Notification>> PlanAsync(NotificationRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Turns "this happened" into "these messages should exist", applying the customer's preferences.
/// </summary>
/// <remarks>
/// <para><b>Planning and sending are deliberately separate.</b> This runs inside the consumer's
/// inbox transaction, so it must be fast and must touch nothing but the database. It creates rows
/// in <c>Pending</c> (or <c>Skipped</c>) and returns. <see cref="NotificationDeliveryService"/>
/// does the provider I/O later, on its own schedule.</para>
///
/// <para>Doing both in the handler would hold a database transaction open across a network call to
/// an SMS gateway — which is how a slow provider turns into database connection exhaustion, and
/// how a provider timeout turns into a rolled-back inbox row and an infinite redelivery loop.</para>
///
/// <para><b>Skips are recorded, not discarded.</b> "Why didn't I get a text?" is a real support
/// question, and <c>Skipped + quiet_hours</c> answers it in one query.</para>
/// </remarks>
public sealed class NotificationPlanner(
    IPreferencesRepository preferences,
    INotificationRepository notifications,
    IClock clock,
    ILogger<NotificationPlanner> logger) : INotificationPlanner
{
    public async Task<IReadOnlyList<Notification>> PlanAsync(
        NotificationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var nowUtc = clock.UtcNow;
        var customerPreferences = await preferences.GetOrCreateAsync(request.CustomerId, cancellationToken);
        var decisions = customerPreferences.DecideChannels(request.Type, nowUtc);

        var created = new List<Notification>(decisions.Count);

        foreach (var decision in decisions)
        {
            if (!decision.ShouldSend)
            {
                var skipped = Notification.CreateSkipped(
                    request.CustomerId,
                    decision.Channel,
                    request.Type,
                    decision.SkipReason ?? "unknown",
                    request.SourceEventId,
                    request.CorrelationId,
                    nowUtc);

                notifications.Add(skipped);
                created.Add(skipped);

                logger.LogInformation(
                    "Notification {Type}/{Channel} for customer {CustomerId} skipped: {Reason}",
                    request.Type, decision.Channel, request.CustomerId, decision.SkipReason);
                continue;
            }

            // Rendered at PLAN time so the stored body is exactly what was sent, even if the
            // template changes later. A support agent reading a two-year-old notification must
            // see what the customer saw, not what today's template would produce.
            var message = NotificationTemplates.Render(
                request.Type, decision.Channel, customerPreferences.PreferredLanguage, request.Facts);

            var notification = Notification.Create(
                request.CustomerId,
                decision.Channel,
                request.Type,
                decision.Recipient!,
                message.TemplateKey,
                message.Subject,
                message.Body,
                request.SourceEventId,
                request.CorrelationId,
                nowUtc);

            notifications.Add(notification);
            created.Add(notification);
        }

        return created;
    }
}
