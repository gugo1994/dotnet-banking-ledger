using Banking.EventContracts;
using Banking.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace NotificationService.Infrastructure.Messaging;

/// <summary>
/// One consumer per topic, all sharing <see cref="KafkaConsumerService{TPayload}"/>.
/// </summary>
/// <remarks>
/// <para>Each subclass supplies CONFIGURATION only — topic, consumer group, dead-letter topic —
/// while the base owns the entire poll / deduplicate / retry / DLQ / manual-offset loop. That is
/// inheritance used for what it is good at: a genuine "is-a" relationship where the derived type
/// adds no behaviour.</para>
///
/// <para><b>All six share one consumer group</b> (<c>notification-service</c>). A consumer group is
/// a unit of offset bookkeeping per topic-partition, so sharing it across topics is correct and
/// keeps operational dashboards readable — "notification-service lag" is one number per topic
/// rather than six unrelated groups.</para>
///
/// <para><b>One DLQ for the whole service</b> (<c>bank.dlq.notification.v1</c>). The thing that
/// failed is a consumer; whoever triages wants everything this service could not handle in one
/// place, not scattered across six per-topic queues.</para>
/// </remarks>
public sealed class MoneyDepositedConsumer(
    IOptions<KafkaOptions> kafkaOptions,
    IServiceScopeFactory scopeFactory,
    IEventPublisher deadLetterPublisher,
    ILogger<MoneyDepositedConsumer> logger)
    : KafkaConsumerService<MoneyDepositedPayload>(
        new ConsumerSubscription(Topics.MoneyDeposited, Topics.ConsumerGroups.Notification, Topics.DlqNotification),
        kafkaOptions, scopeFactory, deadLetterPublisher, logger);

public sealed class MoneyWithdrawnConsumer(
    IOptions<KafkaOptions> kafkaOptions,
    IServiceScopeFactory scopeFactory,
    IEventPublisher deadLetterPublisher,
    ILogger<MoneyWithdrawnConsumer> logger)
    : KafkaConsumerService<MoneyWithdrawnPayload>(
        new ConsumerSubscription(Topics.MoneyWithdrawn, Topics.ConsumerGroups.Notification, Topics.DlqNotification),
        kafkaOptions, scopeFactory, deadLetterPublisher, logger);

public sealed class WithdrawalFailedConsumer(
    IOptions<KafkaOptions> kafkaOptions,
    IServiceScopeFactory scopeFactory,
    IEventPublisher deadLetterPublisher,
    ILogger<WithdrawalFailedConsumer> logger)
    : KafkaConsumerService<WithdrawalFailedPayload>(
        new ConsumerSubscription(Topics.WithdrawalFailed, Topics.ConsumerGroups.Notification, Topics.DlqNotification),
        kafkaOptions, scopeFactory, deadLetterPublisher, logger);

public sealed class TransferCompletedConsumer(
    IOptions<KafkaOptions> kafkaOptions,
    IServiceScopeFactory scopeFactory,
    IEventPublisher deadLetterPublisher,
    ILogger<TransferCompletedConsumer> logger)
    : KafkaConsumerService<TransferCompletedPayload>(
        new ConsumerSubscription(Topics.TransferCompleted, Topics.ConsumerGroups.Notification, Topics.DlqNotification),
        kafkaOptions, scopeFactory, deadLetterPublisher, logger);

public sealed class TransferFailedConsumer(
    IOptions<KafkaOptions> kafkaOptions,
    IServiceScopeFactory scopeFactory,
    IEventPublisher deadLetterPublisher,
    ILogger<TransferFailedConsumer> logger)
    : KafkaConsumerService<TransferFailedPayload>(
        new ConsumerSubscription(Topics.TransferFailed, Topics.ConsumerGroups.Notification, Topics.DlqNotification),
        kafkaOptions, scopeFactory, deadLetterPublisher, logger);

public sealed class BalanceLowConsumer(
    IOptions<KafkaOptions> kafkaOptions,
    IServiceScopeFactory scopeFactory,
    IEventPublisher deadLetterPublisher,
    ILogger<BalanceLowConsumer> logger)
    : KafkaConsumerService<BalanceLowPayload>(
        new ConsumerSubscription(Topics.BalanceLow, Topics.ConsumerGroups.Notification, Topics.DlqNotification),
        kafkaOptions, scopeFactory, deadLetterPublisher, logger);
