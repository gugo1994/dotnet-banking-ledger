using Banking.EventContracts;
using Banking.SharedKernel;
using Microsoft.Extensions.Logging;
using NotificationService.Application.Abstractions;
using NotificationService.Application.Sending;
using NotificationService.Domain.Notifications;
using NotificationService.Domain.Templates;

namespace NotificationService.Application.Handlers;

/// <summary>
/// The anti-corruption layer on the way IN.
/// </summary>
/// <remarks>
/// <para>Each handler translates one versioned wire contract into a
/// <see cref="NotificationRequest"/> and hands it to the planner. Nothing downstream of this file
/// knows that Kafka exists, what a topic is called, or what shape v1 of a payload had — which is
/// what makes a v2 payload a change to one small class instead of a change to the domain.</para>
///
/// <para><b>Every handler runs inside the inbox transaction</b> opened by
/// <c>KafkaConsumerService</c>. So each one must be fast, must touch only the database, and must
/// throw rather than swallow — throwing is how a handler says "roll back and let Kafka redeliver".</para>
///
/// <para><b>Account numbers arrive already masked</b> from the publishing service and are used
/// verbatim. This service never sees, stores or renders a full account number.</para>
/// </remarks>
public sealed class MoneyDepositedHandler(
    INotificationPlanner planner,
    ILogger<MoneyDepositedHandler> logger) : IIntegrationEventHandler<MoneyDepositedPayload>
{
    public async Task HandleAsync(
        IntegrationEvent<MoneyDepositedPayload> integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var payload = integrationEvent.Payload;

        var planned = await planner.PlanAsync(new NotificationRequest(
            CustomerId.Parse(payload.CustomerId),
            NotificationType.DepositCompleted,
            new NotificationFacts(
                payload.AccountNumberMasked,
                payload.Amount,
                payload.Currency,
                BalanceAfter: payload.AvailableBalanceAfter,
                Reference: NullIfEmpty(payload.Reference)),
            integrationEvent.EventId,
            integrationEvent.CorrelationId),
            cancellationToken);

        logger.LogInformation("Deposit event {EventId} planned {Count} notification(s)",
            integrationEvent.EventId, planned.Count);
    }

    internal static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

public sealed class MoneyWithdrawnHandler(
    INotificationPlanner planner,
    ILogger<MoneyWithdrawnHandler> logger) : IIntegrationEventHandler<MoneyWithdrawnPayload>
{
    public async Task HandleAsync(
        IntegrationEvent<MoneyWithdrawnPayload> integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var payload = integrationEvent.Payload;

        var planned = await planner.PlanAsync(new NotificationRequest(
            CustomerId.Parse(payload.CustomerId),
            NotificationType.WithdrawalCompleted,
            new NotificationFacts(
                payload.AccountNumberMasked,
                payload.Amount,
                payload.Currency,
                BalanceAfter: payload.AvailableBalanceAfter,
                Reference: MoneyDepositedHandler.NullIfEmpty(payload.Reference)),
            integrationEvent.EventId,
            integrationEvent.CorrelationId),
            cancellationToken);

        logger.LogInformation("Withdrawal event {EventId} planned {Count} notification(s)",
            integrationEvent.EventId, planned.Count);
    }
}

/// <summary>
/// A declined withdrawal, plus repeated-failure detection.
/// </summary>
/// <remarks>
/// Three or more declines within the window produce an extra
/// <see cref="NotificationType.SuspiciousActivity"/> message. It is deliberately a SEPARATE
/// notification rather than different wording on the third decline: it is urgent (so it ignores
/// quiet hours), a customer may be subscribed to it while unsubscribed from routine declines,
/// and fraud analysts need to query it as its own type.
/// </remarks>
public sealed class WithdrawalFailedHandler(
    INotificationPlanner planner,
    INotificationRepository notifications,
    IClock clock,
    ILogger<WithdrawalFailedHandler> logger) : IIntegrationEventHandler<WithdrawalFailedPayload>
{
    /// <summary>Declines within this window that trigger the suspicious-activity alert.</summary>
    public const int SuspiciousThreshold = 3;

    private static readonly TimeSpan SuspiciousWindow = TimeSpan.FromMinutes(10);

    public async Task HandleAsync(
        IntegrationEvent<WithdrawalFailedPayload> integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var payload = integrationEvent.Payload;
        var customerId = CustomerId.Parse(payload.CustomerId);

        await planner.PlanAsync(new NotificationRequest(
            customerId,
            NotificationType.WithdrawalFailed,
            new NotificationFacts(
                payload.AccountNumberMasked,
                payload.Amount,
                payload.Currency,
                FailureReason: payload.FailureDescription),
            integrationEvent.EventId,
            integrationEvent.CorrelationId),
            cancellationToken);

        // Counted AFTER planning so the current decline is included in the tally.
        var recentFailures = await notifications.CountRecentAsync(
            customerId, NotificationType.WithdrawalFailed,
            clock.UtcNow.Subtract(SuspiciousWindow), cancellationToken);

        if (recentFailures < SuspiciousThreshold)
        {
            return;
        }

        logger.LogWarning(
            "{Count} failed withdrawals for customer {CustomerId} within {Window} - raising suspicious activity alert",
            recentFailures, customerId, SuspiciousWindow);

        await planner.PlanAsync(new NotificationRequest(
            customerId,
            NotificationType.SuspiciousActivity,
            new NotificationFacts(payload.AccountNumberMasked, payload.Amount, payload.Currency),
            integrationEvent.EventId,
            integrationEvent.CorrelationId),
            cancellationToken);
    }
}

/// <summary>
/// A completed transfer notifies BOTH parties, with different wording.
/// </summary>
/// <remarks>
/// One event, two customers, two notification types (<c>TransferSent</c> / <c>TransferReceived</c>).
/// Each side's own preferences apply independently — the sender may have SMS on while the
/// recipient has everything off. This is precisely why <c>NotificationType</c> is not the same
/// enum as the integration event type.
/// </remarks>
public sealed class TransferCompletedHandler(
    INotificationPlanner planner,
    ILogger<TransferCompletedHandler> logger) : IIntegrationEventHandler<TransferCompletedPayload>
{
    public async Task HandleAsync(
        IntegrationEvent<TransferCompletedPayload> integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var payload = integrationEvent.Payload;

        // Outgoing side.
        await planner.PlanAsync(new NotificationRequest(
            CustomerId.Parse(payload.SourceCustomerId),
            NotificationType.TransferSent,
            new NotificationFacts(
                payload.SourceAccountNumberMasked,
                payload.Amount,
                payload.Currency,
                BalanceAfter: payload.SourceBalanceAfter,
                CounterpartyAccountMasked: payload.DestinationAccountNumberMasked,
                Reference: MoneyDepositedHandler.NullIfEmpty(payload.Reference)),
            integrationEvent.EventId,
            integrationEvent.CorrelationId),
            cancellationToken);

        // Incoming side. Same customer moving money between their own accounts is common, and
        // getting both messages is correct - two different accounts changed.
        await planner.PlanAsync(new NotificationRequest(
            CustomerId.Parse(payload.DestinationCustomerId),
            NotificationType.TransferReceived,
            new NotificationFacts(
                payload.DestinationAccountNumberMasked,
                payload.Amount,
                payload.Currency,
                BalanceAfter: payload.DestinationBalanceAfter,
                CounterpartyAccountMasked: payload.SourceAccountNumberMasked,
                Reference: MoneyDepositedHandler.NullIfEmpty(payload.Reference)),
            integrationEvent.EventId,
            integrationEvent.CorrelationId),
            cancellationToken);

        logger.LogInformation("Transfer event {EventId} planned notifications for both parties",
            integrationEvent.EventId);
    }
}

/// <summary>
/// A failed transfer notifies only the SENDER.
/// </summary>
/// <remarks>
/// The destination customer must not be told about money that never arrived — it would leak that
/// somebody attempted to pay them, and it is not information they can act on. Note that
/// <c>TransferFailedPayload.SourceCustomerId</c> may be empty on some ledger failure paths; the
/// handler treats that as "nobody to notify" rather than throwing, because a malformed
/// notification must never block the ledger's event stream.
/// </remarks>
public sealed class TransferFailedHandler(
    INotificationPlanner planner,
    ILogger<TransferFailedHandler> logger) : IIntegrationEventHandler<TransferFailedPayload>
{
    public async Task HandleAsync(
        IntegrationEvent<TransferFailedPayload> integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var payload = integrationEvent.Payload;

        if (!Guid.TryParse(payload.SourceCustomerId, out var customerGuid) || customerGuid == Guid.Empty)
        {
            logger.LogWarning(
                "Transfer-failed event {EventId} carries no source customer id; nothing to notify",
                integrationEvent.EventId);
            return;
        }

        await planner.PlanAsync(new NotificationRequest(
            new CustomerId(customerGuid),
            NotificationType.TransferFailed,
            new NotificationFacts(
                AccountNumberMasked: Masking.MaskAccountNumber(payload.SourceAccountId),
                payload.Amount,
                payload.Currency,
                FailureReason: payload.FailureDescription),
            integrationEvent.EventId,
            integrationEvent.CorrelationId),
            cancellationToken);
    }
}

/// <summary>
/// Low available balance.
/// </summary>
/// <remarks>
/// The ledger raises this when the balance crosses ITS configured threshold downward. The customer
/// may have set a HIGHER threshold of their own, so this handler re-checks against the stored
/// preference: the ledger decides when it is worth asking, the customer decides whether they care.
/// A lower customer threshold cannot resurrect an event the ledger never published — documented
/// in docs/16-notifications.md as a known limitation.
/// </remarks>
public sealed class BalanceLowHandler(
    INotificationPlanner planner,
    IPreferencesRepository preferences,
    ILogger<BalanceLowHandler> logger) : IIntegrationEventHandler<BalanceLowPayload>
{
    public async Task HandleAsync(
        IntegrationEvent<BalanceLowPayload> integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var payload = integrationEvent.Payload;
        var customerId = CustomerId.Parse(payload.CustomerId);

        var customerPreferences = await preferences.GetOrCreateAsync(customerId, cancellationToken);
        var effectiveThreshold = payload.Threshold;

        if (customerPreferences.LowBalanceThreshold is { } preferred &&
            string.Equals(preferred.Currency.Code, payload.Currency, StringComparison.Ordinal))
        {
            if (payload.AvailableBalance >= preferred.Amount)
            {
                logger.LogInformation(
                    "Low-balance event {EventId} below the ledger threshold but above the customer's " +
                    "own threshold; not notifying", integrationEvent.EventId);
                return;
            }

            effectiveThreshold = preferred.Amount;
        }

        await planner.PlanAsync(new NotificationRequest(
            customerId,
            NotificationType.LowBalance,
            new NotificationFacts(
                payload.AccountNumberMasked,
                payload.AvailableBalance,
                payload.Currency,
                Threshold: effectiveThreshold),
            integrationEvent.EventId,
            integrationEvent.CorrelationId),
            cancellationToken);
    }
}
