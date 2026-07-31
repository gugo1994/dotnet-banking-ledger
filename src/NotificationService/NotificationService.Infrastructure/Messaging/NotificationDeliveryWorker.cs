using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NotificationService.Application.Sending;

namespace NotificationService.Infrastructure.Messaging;

public sealed class DeliveryWorkerOptions
{
    public const string SectionName = "Notifications:Delivery";

    public int BatchSize { get; set; } = 25;

    public int PollIntervalMilliseconds { get; set; } = 500;

    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Drains the pending-notification queue.
/// </summary>
/// <remarks>
/// <para>Separating delivery from Kafka consumption is the design decision that makes this service
/// resilient: a dead SMS provider delays messages but never blocks the consumer, never rolls back
/// an inbox row, and never causes the ledger's events to be redelivered.</para>
/// <para>It is also what makes RETRY natural. A transient failure sets <c>next_attempt_at_utc</c>
/// into the future; this loop picks the row up again when its time comes. No in-memory retry
/// state, so a pod restart loses nothing.</para>
/// <para>C#: a <see cref="BackgroundService"/> is a SINGLETON, so it takes
/// <see cref="IServiceScopeFactory"/> and creates a scope per cycle rather than capturing a scoped
/// DbContext — the single most common EF-Core-in-a-worker bug.</para>
/// </remarks>
public sealed class NotificationDeliveryWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<DeliveryWorkerOptions> options,
    ILogger<NotificationDeliveryWorker> logger) : BackgroundService
{
    private readonly DeliveryWorkerOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            logger.LogWarning("Notification delivery worker disabled by configuration");
            return;
        }

        logger.LogInformation("Notification delivery worker started (batch {Batch})", _options.BatchSize);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var delivery = scope.ServiceProvider.GetRequiredService<INotificationDeliveryService>();

                var attempted = await delivery.DeliverDueAsync(_options.BatchSize, stoppingToken);

                // Idle backoff only: a full batch means come straight back for more.
                if (attempted < _options.BatchSize)
                {
                    await Task.Delay(_options.PollIntervalMilliseconds, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // The worker must survive any single-cycle failure.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.LogError(ex, "Notification delivery cycle failed; backing off");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }

        logger.LogInformation("Notification delivery worker stopped");
    }
}
