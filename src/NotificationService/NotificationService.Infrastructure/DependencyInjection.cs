using Banking.EventContracts;
using Banking.Kafka;
using Banking.Persistence;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NotificationService.Application.Abstractions;
using NotificationService.Application.Handlers;
using NotificationService.Application.Preferences;
using NotificationService.Application.Sending;
using NotificationService.Infrastructure.Messaging;
using NotificationService.Infrastructure.Persistence;
using NotificationService.Infrastructure.Repositories;
using NotificationService.Infrastructure.Senders;

namespace NotificationService.Infrastructure;

/// <summary>Composition root for this service's infrastructure.</summary>
public static class DependencyInjection
{
    public static IServiceCollection AddNotificationInfrastructure(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var connectionString = configuration.GetConnectionString("NotificationDb")
            ?? throw new InvalidOperationException("ConnectionStrings:NotificationDb is not configured.");

        services.AddDbContextFactory<NotificationDbContext>(Configure, lifetime: ServiceLifetime.Scoped);
        services.AddDbContext<NotificationDbContext>(Configure);

        void Configure(DbContextOptionsBuilder options) =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__ef_migrations_history"));

        // ---- ports -> adapters ----
        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<IPreferencesRepository, PreferencesRepository>();
        services.AddScoped<IUnitOfWork, NotificationUnitOfWork>();
        services.AddScoped<INotificationOutbox, NotificationOutbox>();
        services.AddScoped<IInboxTransactionRunner, InboxTransactionRunner<NotificationDbContext>>();
        services.AddSingleton<TransactionRetryPolicy>();
        services.AddScoped<ITransactionRetryPolicy, RetryPolicyAdapter>();
        services.AddSingleton<IClock>(SystemClock.Instance);

        // ---- use cases ----
        services.AddScoped<INotificationPlanner, NotificationPlanner>();
        services.AddScoped<INotificationDeliveryService, NotificationDeliveryService>();
        services.AddScoped<IPreferencesUseCases, PreferencesUseCases>();
        services.AddScoped<INotificationQueries, NotificationQueries>();

        // ---- channels ----
        // Registered against the INTERFACE, so NotificationDeliveryService receives them as an
        // IEnumerable<INotificationSender> and routes by Channel. Adding a fourth channel is one
        // class plus one line here; no existing file changes.
        services.Configure<SimulatorOptions>(configuration.GetSection(SimulatorOptions.SectionName));
        services.AddScoped<INotificationSender, SimulatedEmailSender>();
        services.AddScoped<INotificationSender, SimulatedSmsSender>();
        services.AddScoped<INotificationSender, SimulatedPushSender>();

        // ---- integration event handlers ----
        services.AddScoped<IIntegrationEventHandler<MoneyDepositedPayload>, MoneyDepositedHandler>();
        services.AddScoped<IIntegrationEventHandler<MoneyWithdrawnPayload>, MoneyWithdrawnHandler>();
        services.AddScoped<IIntegrationEventHandler<WithdrawalFailedPayload>, WithdrawalFailedHandler>();
        services.AddScoped<IIntegrationEventHandler<TransferCompletedPayload>, TransferCompletedHandler>();
        services.AddScoped<IIntegrationEventHandler<TransferFailedPayload>, TransferFailedHandler>();
        services.AddScoped<IIntegrationEventHandler<BalanceLowPayload>, BalanceLowHandler>();

        // ---- messaging ----
        services.Configure<KafkaOptions>(configuration.GetSection(KafkaOptions.SectionName));
        services.Configure<OutboxOptions>(configuration.GetSection(OutboxOptions.SectionName));
        services.Configure<DeliveryWorkerOptions>(configuration.GetSection(DeliveryWorkerOptions.SectionName));
        services.AddSingleton<IEventPublisher, KafkaEventPublisher>();

        services.AddHostedService<OutboxPublisherWorker<NotificationDbContext>>();
        services.AddHostedService<NotificationDeliveryWorker>();
        services.AddHostedService<MoneyDepositedConsumer>();
        services.AddHostedService<MoneyWithdrawnConsumer>();
        services.AddHostedService<WithdrawalFailedConsumer>();
        services.AddHostedService<TransferCompletedConsumer>();
        services.AddHostedService<TransferFailedConsumer>();
        services.AddHostedService<BalanceLowConsumer>();

        // ---- health ----
        services.AddHealthChecks()
            .AddCheck("postgres", new PostgresHealthCheck(connectionString), tags: ["ready"])
            .AddCheck<KafkaHealthCheck>("kafka", tags: ["ready"]);

        return services;
    }

    /// <summary>Applies pending migrations at startup. See the ledger service for the caveat.</summary>
    public static async Task MigrateNotificationDatabaseAsync(
        this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        using var scope = services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
        await context.Database.MigrateAsync(cancellationToken);
    }
}
