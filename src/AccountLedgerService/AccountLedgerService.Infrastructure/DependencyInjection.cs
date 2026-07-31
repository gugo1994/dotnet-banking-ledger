using AccountLedgerService.Application.Abstractions;
using AccountLedgerService.Application.Accounts;
using AccountLedgerService.Application.Holds;
using AccountLedgerService.Application.Money;
using AccountLedgerService.Application.Queries;
using AccountLedgerService.Infrastructure.Messaging;
using AccountLedgerService.Infrastructure.Persistence;
using AccountLedgerService.Infrastructure.Reconciliation;
using AccountLedgerService.Infrastructure.Repositories;
using Banking.EventContracts;
using Banking.Kafka;
using Banking.Persistence;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AccountLedgerService.Infrastructure;

/// <summary>
/// The composition root for this service's infrastructure.
/// </summary>
/// <remarks>
/// <para><b>Lifetimes, and why each one.</b></para>
/// <list type="bullet">
/// <item><c>AddDbContext</c> is SCOPED: a DbContext is a unit of work and is not thread-safe.
/// Making it a singleton is the classic way to leak memory and corrupt the change tracker.</item>
/// <item>Repositories, handlers and stores are SCOPED because they hold that DbContext.</item>
/// <item>The Kafka producer is a SINGLETON: it is thread-safe, expensive to construct, and holds
/// broker connections that should be shared.</item>
/// <item>Background services are SINGLETONS by definition and therefore take
/// <c>IServiceScopeFactory</c> rather than any scoped dependency.</item>
/// </list>
/// </remarks>
public static class DependencyInjection
{
    public static IServiceCollection AddLedgerInfrastructure(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var connectionString = configuration.GetConnectionString("LedgerDb")
            ?? throw new InvalidOperationException("ConnectionStrings:LedgerDb is not configured.");

        // Registered TWICE on purpose:
        //  - AddDbContext      -> the scoped, per-request unit of work used by handlers.
        //  - AddDbContextFactory -> short-lived contexts for work that must NOT share the
        //    request's change tracker (idempotency bookkeeping, which commits independently
        //    of the business transaction).
        services.AddDbContextFactory<LedgerDbContext>(ConfigureLedgerDb, lifetime: ServiceLifetime.Scoped);
        services.AddDbContext<LedgerDbContext>(ConfigureLedgerDb);

        void ConfigureLedgerDb(DbContextOptionsBuilder options)
        {
            options.UseNpgsql(connectionString, npgsql =>
            {
                npgsql.MigrationsHistoryTable("__ef_migrations_history");

                // NOTE: EnableRetryOnFailure is deliberately NOT used. Its execution strategy
                // conflicts with the explicit BeginTransaction calls in the handlers, and retrying
                // a half-completed money movement blindly is exactly what we do not want.
                // Retries are handled by TransactionRetryPolicy, which re-runs the whole unit of work.
            });

            // Queries never mutate; tracking them wastes memory and time. Handlers that DO mutate
            // opt back in per query (the FOR UPDATE reads are tracked).
            options.UseQueryTrackingBehavior(QueryTrackingBehavior.TrackAll);
        }

        // ---- ports -> adapters ----
        services.AddScoped<IAccountRepository, AccountRepository>();
        services.AddScoped<IJournalRepository, JournalRepository>();
        services.AddScoped<ITransactionRepository, TransactionRepository>();
        services.AddScoped<IUnitOfWork, LedgerUnitOfWork>();
        services.AddScoped<IDomainEventDispatcher, DomainEventDispatcher>();
        services.AddScoped<ICustomerDirectory, CustomerDirectory>();
        services.AddScoped<IIdempotencyStore, IdempotencyStore>();
        services.AddScoped<IReconciliationService, ReconciliationService>();
        services.AddScoped<IInboxTransactionRunner, InboxTransactionRunner<LedgerDbContext>>();

        services.AddSingleton<TransactionRetryPolicy>();
        services.AddScoped<ITransactionRetryPolicy, RetryPolicyAdapter>();
        services.AddSingleton<IClock>(SystemClock.Instance);

        // ---- use cases ----
        services.AddScoped<IOpenAccountHandler, OpenAccountHandler>();
        services.AddScoped<IChangeAccountStatusHandler, ChangeAccountStatusHandler>();
        services.AddScoped<IDepositHandler, DepositHandler>();
        services.AddScoped<IWithdrawHandler, WithdrawHandler>();
        services.AddScoped<ITransferHandler, TransferHandler>();
        services.AddScoped<IPlaceHoldHandler, PlaceHoldHandler>();
        services.AddScoped<IReleaseHoldHandler, ReleaseHoldHandler>();
        services.AddScoped<ICaptureHoldHandler, CaptureHoldHandler>();
        services.AddScoped<ILedgerQueries, LedgerQueries>();

        // ---- messaging ----
        services.Configure<KafkaOptions>(configuration.GetSection(KafkaOptions.SectionName));
        services.Configure<OutboxOptions>(configuration.GetSection(OutboxOptions.SectionName));
        services.AddSingleton<IEventPublisher, KafkaEventPublisher>();
        services.AddScoped<IIntegrationEventHandler<CustomerCreatedPayload>, CustomerCreatedHandler>();

        services.AddHostedService<OutboxPublisherWorker<LedgerDbContext>>();
        services.AddHostedService<CustomerCreatedConsumer>();
        services.AddHostedService<ReconciliationWorker>();

        // ---- health ----
        services.AddHealthChecks()
            .AddCheck("postgres", new PostgresHealthCheck(connectionString), tags: ["ready"])
            .AddCheck<KafkaHealthCheck>("kafka", tags: ["ready"]);

        return services;
    }

    /// <summary>
    /// Applies pending migrations at startup.
    /// </summary>
    /// <remarks>
    /// Fine for a teaching repository and for local Docker. In production this belongs in a
    /// separate init job or a migration pipeline step: N replicas racing to migrate the same
    /// database on rollout is a real hazard, and a failed migration should stop a DEPLOY, not
    /// crash-loop a pod.
    /// </remarks>
    public static async Task MigrateLedgerDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        using var scope = services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<LedgerDbContext>();
        await context.Database.MigrateAsync(cancellationToken);
    }
}
