using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Banking.SharedKernel;

/// <summary>
/// The service's <see cref="ActivitySource"/> and <see cref="Meter"/>, plus every custom metric.
/// </summary>
/// <remarks>
/// <para>One static holder means metric names and tag keys are defined once. Metric names follow
/// OpenTelemetry conventions: <c>{namespace}.{object}.{unit-or-verb}</c>, lower snake with dots.</para>
///
/// <para><b>Cardinality discipline:</b> tags are low-cardinality only (currency, transaction type,
/// result). Never account id or customer id - that turns one time series into millions and takes
/// the metrics backend down. High-cardinality identifiers belong on SPANS, not metrics.</para>
/// </remarks>
public static class BankingTelemetry
{
    public const string ActivitySourceName = "Banking";
    public const string MeterName = "Banking";

    public static readonly ActivitySource Source = new(ActivitySourceName, "1.0.0");

    private static readonly Meter Meter = new(MeterName, "1.0.0");

    /// <summary>Completed financial transactions, tagged by type and currency.</summary>
    public static readonly Counter<long> TransactionsCompleted =
        Meter.CreateCounter<long>("banking.transactions.completed", "{transaction}",
            "Financial transactions that reached Completed.");

    /// <summary>Failed transactions, tagged by type and failure_code. Drives the error-rate alert.</summary>
    public static readonly Counter<long> TransactionsFailed =
        Meter.CreateCounter<long>("banking.transactions.failed", "{transaction}",
            "Financial transactions that reached Failed.");

    /// <summary>End-to-end duration of a posting, from handler entry to commit.</summary>
    public static readonly Histogram<double> TransactionDuration =
        Meter.CreateHistogram<double>("banking.transactions.duration", "ms",
            "Wall-clock duration of a financial posting including the database transaction.");

    /// <summary>Requests served from the idempotency store instead of being re-executed.</summary>
    public static readonly Counter<long> IdempotentReplays =
        Meter.CreateCounter<long>("banking.idempotency.replays", "{request}",
            "Requests answered from a stored idempotent response.");

    /// <summary>Serialization-failure / deadlock retries. A rising rate means lock contention.</summary>
    public static readonly Counter<long> TransactionRetries =
        Meter.CreateCounter<long>("banking.database.retries", "{retry}",
            "Database transactions retried after a serialization failure or deadlock.");

    public static readonly Counter<long> OutboxPublished =
        Meter.CreateCounter<long>("banking.outbox.published", "{message}",
            "Outbox messages acknowledged by Kafka.");

    public static readonly Counter<long> OutboxPublishFailures =
        Meter.CreateCounter<long>("banking.outbox.publish_failures", "{message}",
            "Outbox publish attempts that Kafka rejected.");

    /// <summary>Backlog gauge. Set from the outbox worker each cycle; alert when it grows.</summary>
    public static readonly Counter<long> OutboxDeadLettered =
        Meter.CreateCounter<long>("banking.outbox.dead_lettered", "{message}",
            "Outbox messages abandoned after exhausting their retry budget.");

    public static readonly Counter<long> EventsConsumed =
        Meter.CreateCounter<long>("banking.consumer.events", "{event}",
            "Integration events handled, tagged by topic, group and result.");

    /// <summary>Events dropped by the inbox because they had already been processed.</summary>
    public static readonly Counter<long> InboxDuplicates =
        Meter.CreateCounter<long>("banking.inbox.duplicates", "{event}",
            "Events skipped because the inbox already contained their EventId.");

    public static readonly Counter<long> ConsumerDeadLettered =
        Meter.CreateCounter<long>("banking.consumer.dead_lettered", "{event}",
            "Events routed to a dead-letter topic after exhausting retries.");

    public static readonly Counter<long> NotificationsSent =
        Meter.CreateCounter<long>("banking.notifications.sent", "{notification}",
            "Notifications a channel provider accepted.");

    public static readonly Counter<long> NotificationRetries =
        Meter.CreateCounter<long>("banking.notifications.retries", "{attempt}",
            "Notification delivery retries after a transient provider failure.");

    /// <summary>Non-zero means the materialised balance disagrees with the ledger. Page someone.</summary>
    public static readonly Counter<long> ReconciliationMismatches =
        Meter.CreateCounter<long>("banking.reconciliation.mismatches", "{account}",
            "Accounts whose materialised balance did not match the sum of their ledger lines.");

    /// <summary>Starts a span. Returns null when nothing is listening, which costs almost nothing.</summary>
    public static Activity? StartActivity(string name, ActivityKind kind = ActivityKind.Internal) =>
        Source.StartActivity(name, kind);
}
