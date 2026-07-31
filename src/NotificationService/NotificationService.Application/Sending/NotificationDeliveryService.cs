using Banking.SharedKernel;
using Microsoft.Extensions.Logging;
using NotificationService.Application.Abstractions;
using NotificationService.Domain.Notifications;

namespace NotificationService.Application.Sending;

public interface INotificationDeliveryService
{
    /// <summary>Attempts every notification currently due. Returns how many were attempted.</summary>
    Task<int> DeliverDueAsync(int batchSize, CancellationToken cancellationToken);
}

/// <summary>
/// Attempts delivery of due notifications and records the outcome.
/// </summary>
/// <remarks>
/// <para>Runs as a background worker, so it is decoupled from Kafka consumption entirely: a
/// provider outage delays delivery but never blocks the consumer, never rolls back an inbox row,
/// and never causes redelivery of the source event.</para>
///
/// <para><b>Each notification gets its own transaction.</b> One malformed address must not roll
/// back the successful sends batched beside it.</para>
///
/// <para><b>The provider call happens OUTSIDE the transaction</b> that records its result. Holding
/// a transaction open across a network call is how a slow SMS gateway becomes a database incident.
/// The cost is a small window in which the process could die after the provider accepted the
/// message but before the status was written — in which case the retry sends a duplicate. That is
/// the same at-least-once trade-off the outbox makes, and it is stated rather than hidden.</para>
/// </remarks>
public sealed class NotificationDeliveryService(
    INotificationRepository notifications,
    INotificationOutbox outbox,
    IUnitOfWork unitOfWork,
    IEnumerable<INotificationSender> senders,
    IClock clock,
    ILogger<NotificationDeliveryService> logger) : INotificationDeliveryService
{
    /// <summary>Attempts before a transient failure is treated as permanent.</summary>
    public const int MaxAttempts = 4;

    // Built once: the sender set is fixed at startup, and a dictionary makes routing O(1).
    private readonly Dictionary<NotificationChannel, INotificationSender> _senders =
        senders.ToDictionary(s => s.Channel);

    public async Task<int> DeliverDueAsync(int batchSize, CancellationToken cancellationToken)
    {
        var nowUtc = clock.UtcNow;

        // Claimed with FOR UPDATE SKIP LOCKED, so several instances can drain the queue together.
        var due = await notifications.ClaimDueForDeliveryAsync(batchSize, nowUtc, cancellationToken);
        if (due.Count == 0)
        {
            return 0;
        }

        foreach (var notification in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await AttemptAsync(notification.Id, cancellationToken);
        }

        return due.Count;
    }

    private async Task AttemptAsync(NotificationId notificationId, CancellationToken cancellationToken)
    {
        // Re-read inside its own transaction: the claim above ran in a different one.
        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var notification = await notifications.FindAsync(notificationId, cancellationToken);
        if (notification is null || notification.Status != NotificationStatus.Pending)
        {
            return;
        }

        if (!_senders.TryGetValue(notification.Channel, out var sender))
        {
            // No provider configured for this channel: permanent by definition, not a crash.
            notification.MarkSending(clock.UtcNow);
            notification.MarkAttemptFailed(
                FailureKind.Permanent, "no_sender_for_channel",
                $"No provider is registered for channel {notification.Channel}.",
                MaxAttempts, clock.UtcNow);

            outbox.EnqueueFailed(notification, willRetry: false, notification.CorrelationId, clock.UtcNow);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            await unitOfWork.CommitAsync(cancellationToken);
            return;
        }

        notification.MarkSending(clock.UtcNow);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);

        // ---- provider call, outside any transaction ----
        DeliveryResult result;
        try
        {
            result = await sender.SendAsync(notification, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A broken sender must not take the worker down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogError(ex, "Sender for {Channel} threw; treating as transient", notification.Channel);
            result = DeliveryResult.Transient("sender_exception", ex.Message);
        }

        await RecordOutcomeAsync(notificationId, result, cancellationToken);
    }

    private async Task RecordOutcomeAsync(
        NotificationId notificationId, DeliveryResult result, CancellationToken cancellationToken)
    {
        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var notification = await notifications.FindAsync(notificationId, cancellationToken);
        if (notification is null || notification.Status != NotificationStatus.Sending)
        {
            return;
        }

        var nowUtc = clock.UtcNow;

        if (result.Succeeded)
        {
            notification.MarkSent(nowUtc);

            // The outbox row joins THIS transaction: the status and the published fact commit
            // together, so nobody can observe a Sent notification whose event never went out.
            outbox.EnqueueSent(notification, notification.CorrelationId, nowUtc);

            BankingTelemetry.NotificationsSent.Add(1,
                new KeyValuePair<string, object?>("channel", notification.Channel.ToString()),
                new KeyValuePair<string, object?>("type", notification.Type.ToString()));

            logger.LogInformation(
                "Notification {NotificationId} delivered on {Channel} to {Recipient} (attempt {Attempt})",
                notification.Id, notification.Channel, notification.RecipientMasked, notification.AttemptCount);
        }
        else
        {
            var willRetry = notification.MarkAttemptFailed(
                result.Kind ?? FailureKind.Transient,
                result.FailureCode ?? "unknown",
                result.FailureReason ?? "unspecified",
                MaxAttempts,
                nowUtc);

            outbox.EnqueueFailed(notification, willRetry, notification.CorrelationId, nowUtc);

            if (willRetry)
            {
                BankingTelemetry.NotificationRetries.Add(1,
                    new KeyValuePair<string, object?>("channel", notification.Channel.ToString()),
                    new KeyValuePair<string, object?>("failure_code", result.FailureCode ?? "unknown"));

                logger.LogWarning(
                    "Notification {NotificationId} failed on {Channel} ({Code}); retry {Attempt}/{Max} at {NextAttempt:O}",
                    notification.Id, notification.Channel, result.FailureCode,
                    notification.AttemptCount, MaxAttempts, notification.NextAttemptAtUtc);
            }
            else
            {
                logger.LogError(
                    "Notification {NotificationId} permanently failed on {Channel} to {Recipient}: {Code} {Reason}",
                    notification.Id, notification.Channel, notification.RecipientMasked,
                    result.FailureCode, result.FailureReason);
            }
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);
    }
}
