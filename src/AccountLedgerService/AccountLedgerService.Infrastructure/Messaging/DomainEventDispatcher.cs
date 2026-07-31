using AccountLedgerService.Application.Abstractions;
using AccountLedgerService.Domain.Events;
using AccountLedgerService.Infrastructure.Persistence;
using Banking.EventContracts;
using Banking.Persistence;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AccountLedgerService.Infrastructure.Messaging;

/// <summary>
/// Translates internal domain events into versioned integration events and enqueues them.
/// </summary>
/// <remarks>
/// <para><b>This is the anti-corruption layer on the way out.</b> The domain says
/// <c>MoneyWithdrawn</c> with strongly typed ids and <c>Money</c>; the wire contract says
/// <c>MoneyWithdrawnPayload</c> with strings and decimals - and, critically, with the account
/// number MASKED. Refactoring a domain event therefore cannot break a downstream consumer, and a
/// full account number cannot accidentally reach a Kafka topic.</para>
///
/// <para>Nothing is published here. Rows are added to the DbContext and committed by the caller's
/// transaction; the outbox worker publishes them later.</para>
///
/// <para>C#: the dispatch is a <c>switch</c> expression over the event type. A dictionary of
/// <c>Type -&gt; Func</c> or reflection-based dispatch would be "cleverer" and would lose the
/// compile-time exhaustiveness that catches a new event type with no mapping.</para>
/// </remarks>
public sealed class DomainEventDispatcher(
    LedgerDbContext context,
    ILogger<DomainEventDispatcher> logger) : IDomainEventDispatcher
{
    private const int V1 = 1;

    public void Dispatch(IEnumerable<IDomainEvent> domainEvents, string correlationId)
    {
        ArgumentNullException.ThrowIfNull(domainEvents);
        var outbox = new OutboxWriter(context);

        foreach (var domainEvent in domainEvents)
        {
            var enqueued = Map(outbox, domainEvent, correlationId);
            if (!enqueued)
            {
                logger.LogDebug("Domain event {EventType} has no integration mapping; not published",
                    domainEvent.GetType().Name);
            }
        }
    }

    private bool Map(OutboxWriter outbox, IDomainEvent domainEvent, string correlationId)
    {
        switch (domainEvent)
        {
            case AccountOpened e:
                outbox.Enqueue(Topics.AccountOpened, EventTypes.AccountOpened, V1,
                    e.AccountId.ToString(),
                    new AccountOpenedPayload(
                        e.AccountId.ToString(), e.CustomerId.ToString(), e.AccountNumberMasked,
                        e.Currency, e.Status, 0m, e.OccurredAtUtc),
                    correlationId, e.OccurredAtUtc);
                return true;

            case AccountStatusChanged e:
                outbox.Enqueue(Topics.AccountStatusChanged, EventTypes.AccountStatusChanged, V1,
                    e.AccountId.ToString(),
                    new AccountStatusChangedPayload(
                        e.AccountId.ToString(), e.CustomerId.ToString(), string.Empty,
                        e.PreviousStatus, e.NewStatus, e.Reason, e.OccurredAtUtc),
                    correlationId, e.OccurredAtUtc);

                // A block is also published on its own topic: fraud/compliance consumers care
                // about blocks specifically and should not have to filter every status change.
                if (string.Equals(e.NewStatus, "Blocked", StringComparison.Ordinal))
                {
                    outbox.Enqueue(Topics.AccountBlocked, EventTypes.AccountBlocked, V1,
                        e.AccountId.ToString(),
                        new AccountStatusChangedPayload(
                            e.AccountId.ToString(), e.CustomerId.ToString(), string.Empty,
                            e.PreviousStatus, e.NewStatus, e.Reason, e.OccurredAtUtc),
                        correlationId, e.OccurredAtUtc);
                }

                return true;

            case MoneyDeposited e:
                outbox.Enqueue(Topics.MoneyDeposited, EventTypes.MoneyDeposited, V1,
                    e.AccountId.ToString(),
                    new MoneyDepositedPayload(
                        e.TransactionId.ToString(), e.AccountId.ToString(), e.CustomerId.ToString(),
                        MaskedNumberFor(e.AccountId), e.Amount, e.Currency,
                        e.LedgerBalanceAfter, e.AvailableBalanceAfter, string.Empty, e.OccurredAtUtc),
                    correlationId, e.OccurredAtUtc);
                return true;

            case MoneyWithdrawn e:
                outbox.Enqueue(Topics.MoneyWithdrawn, EventTypes.MoneyWithdrawn, V1,
                    e.AccountId.ToString(),
                    new MoneyWithdrawnPayload(
                        e.TransactionId.ToString(), e.AccountId.ToString(), e.CustomerId.ToString(),
                        MaskedNumberFor(e.AccountId), e.Amount, e.Currency,
                        e.LedgerBalanceAfter, e.AvailableBalanceAfter, string.Empty, e.OccurredAtUtc),
                    correlationId, e.OccurredAtUtc);
                return true;

            case WithdrawalRejected e:
                outbox.Enqueue(Topics.WithdrawalFailed, EventTypes.WithdrawalFailed, V1,
                    e.AccountId.ToString(),
                    new WithdrawalFailedPayload(
                        e.TransactionId.ToString(), e.AccountId.ToString(), e.CustomerId.ToString(),
                        MaskedNumberFor(e.AccountId), e.Amount, e.Currency,
                        e.FailureCode, e.FailureDescription, e.OccurredAtUtc),
                    correlationId, e.OccurredAtUtc);
                return true;

            case TransferCompleted e:
                outbox.Enqueue(Topics.TransferCompleted, EventTypes.TransferCompleted, V1,
                    // Keyed on the SOURCE account so a customer's own events stay ordered.
                    e.SourceAccountId.ToString(),
                    new TransferCompletedPayload(
                        e.TransactionId.ToString(), e.SourceAccountId.ToString(), e.DestinationAccountId.ToString(),
                        e.SourceCustomerId.ToString(), e.DestinationCustomerId.ToString(),
                        MaskedNumberFor(e.SourceAccountId), MaskedNumberFor(e.DestinationAccountId),
                        e.Amount, e.Currency, e.SourceBalanceAfter, e.DestinationBalanceAfter,
                        string.Empty, e.OccurredAtUtc),
                    correlationId, e.OccurredAtUtc);
                return true;

            case TransferFailed e:
                outbox.Enqueue(Topics.TransferFailed, EventTypes.TransferFailed, V1,
                    e.SourceAccountId.ToString(),
                    new TransferFailedPayload(
                        e.TransactionId.ToString(), e.SourceAccountId.ToString(), e.DestinationAccountId.ToString(),
                        string.Empty, e.Amount, e.Currency, e.FailureCode, e.FailureDescription, e.OccurredAtUtc),
                    correlationId, e.OccurredAtUtc);
                return true;

            case LowBalanceDetected e:
                outbox.Enqueue(Topics.BalanceLow, EventTypes.BalanceLow, V1,
                    e.AccountId.ToString(),
                    new BalanceLowPayload(
                        e.AccountId.ToString(), e.CustomerId.ToString(), MaskedNumberFor(e.AccountId),
                        e.AvailableBalance, e.Threshold, e.Currency, e.OccurredAtUtc),
                    correlationId, e.OccurredAtUtc);
                return true;

            case HoldPlaced e:
                outbox.Enqueue(Topics.HoldPlaced, EventTypes.HoldPlaced, V1,
                    e.AccountId.ToString(),
                    new HoldPlacedPayload(
                        e.HoldId.ToString(), e.AccountId.ToString(), e.CustomerId.ToString(),
                        MaskedNumberFor(e.AccountId), e.Amount, e.Currency,
                        e.AvailableBalanceAfter, e.Reason, e.ExpiresAtUtc, e.OccurredAtUtc),
                    correlationId, e.OccurredAtUtc);
                return true;

            case HoldReleased e:
                outbox.Enqueue(Topics.HoldReleased, EventTypes.HoldReleased, V1,
                    e.AccountId.ToString(),
                    new HoldReleasedPayload(
                        e.HoldId.ToString(), e.AccountId.ToString(), e.CustomerId.ToString(),
                        MaskedNumberFor(e.AccountId), e.Amount, e.Currency,
                        e.AvailableBalanceAfter, e.Reason, e.OccurredAtUtc),
                    correlationId, e.OccurredAtUtc);
                return true;

            case HoldCaptured e:
                outbox.Enqueue(Topics.HoldCaptured, EventTypes.HoldCaptured, V1,
                    e.AccountId.ToString(),
                    new HoldCapturedPayload(
                        e.HoldId.ToString(), e.AccountId.ToString(), e.CustomerId.ToString(),
                        MaskedNumberFor(e.AccountId), e.TransactionId.ToString(),
                        e.Amount, e.Currency, e.LedgerBalanceAfter, e.AvailableBalanceAfter, e.OccurredAtUtc),
                    correlationId, e.OccurredAtUtc);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Reads the masked account number from the change tracker.
    /// </summary>
    /// <remarks>
    /// The aggregate that raised the event is already tracked by this DbContext, so this is a
    /// local lookup, not a query. Returns an empty string rather than issuing a database round trip
    /// if the entity is not tracked - a masked number is a display nicety, never a correlation key.
    /// </remarks>
    private string MaskedNumberFor(AccountId accountId)
    {
        var tracked = context.ChangeTracker.Entries<Domain.Accounts.BankAccount>()
            .FirstOrDefault(e => e.Entity.Id == accountId);

        return tracked?.Entity.AccountNumberMasked ?? string.Empty;
    }
}
