using AccountLedgerService.Application.Abstractions;
using Banking.EventContracts;
using Banking.Kafka;
using Banking.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AccountLedgerService.Infrastructure.Messaging;

/// <summary>
/// Keeps the ledger's local customer projection in step with CustomerService.
/// </summary>
/// <remarks>
/// The handler writes only to the ledger's own database. It never calls back into CustomerService,
/// and CustomerService has no idea this projection exists - which is what makes the two services
/// independently deployable.
/// </remarks>
public sealed class CustomerCreatedHandler(
    ICustomerDirectory directory,
    ILogger<CustomerCreatedHandler> logger) : IIntegrationEventHandler<CustomerCreatedPayload>
{
    public async Task HandleAsync(
        IntegrationEvent<CustomerCreatedPayload> integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var payload = integrationEvent.Payload;
        var customerId = CustomerId.Parse(payload.CustomerId);

        await directory.UpsertAsync(customerId, payload.Status, payload.CreatedAtUtc, cancellationToken);

        logger.LogInformation("Customer projection updated for {CustomerId} ({Status})",
            customerId, payload.Status);
    }
}

/// <summary>
/// Wires <see cref="CustomerCreatedHandler"/> to <c>bank.customer.created.v1</c>.
/// </summary>
/// <remarks>
/// C#: a thin subclass exists only to bind the generic base to one topic and consumer group.
/// This is composition-friendly inheritance - the base owns the whole poll/retry/DLQ loop and the
/// subclass supplies configuration, not behaviour.
/// </remarks>
public sealed class CustomerCreatedConsumer(
    IOptions<KafkaOptions> kafkaOptions,
    IServiceScopeFactory scopeFactory,
    IEventPublisher deadLetterPublisher,
    ILogger<CustomerCreatedConsumer> logger)
    : KafkaConsumerService<CustomerCreatedPayload>(
        new ConsumerSubscription(Topics.CustomerCreated, Topics.ConsumerGroups.Ledger, Topics.DlqLedger),
        kafkaOptions, scopeFactory, deadLetterPublisher, logger);
