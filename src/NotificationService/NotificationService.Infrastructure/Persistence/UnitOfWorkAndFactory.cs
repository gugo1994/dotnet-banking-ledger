using Banking.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage;
using NotificationService.Application.Abstractions;

namespace NotificationService.Infrastructure.Persistence;

/// <summary>EF Core transaction boundary, scoped per request / per worker cycle.</summary>
public sealed class NotificationUnitOfWork(NotificationDbContext context) : IUnitOfWork
{
    private IDbContextTransaction? _transaction;
    private bool _committed;

    public async Task<IAsyncDisposable> BeginTransactionAsync(CancellationToken cancellationToken)
    {
        // Re-entrant: the consumer host's inbox runner may already have opened a transaction that
        // the handler (and therefore the planner) runs inside. Nesting a second one would throw.
        if (context.Database.CurrentTransaction is not null)
        {
            return new NoOpScope();
        }

        _committed = false;
        _transaction = await context.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted, cancellationToken);

        return new TransactionScope(this);
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken) => context.SaveChangesAsync(cancellationToken);

    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        if (_transaction is not null)
        {
            await _transaction.CommitAsync(cancellationToken);
            _committed = true;
        }
    }

    private async ValueTask DisposeTransactionAsync()
    {
        if (_transaction is null)
        {
            return;
        }

        var wasCommitted = _committed;
        await _transaction.DisposeAsync();
        _transaction = null;
        _committed = false;

        if (!wasCommitted)
        {
            // Rolling back the DATABASE transaction does not roll back the CHANGE TRACKER, and a
            // later SaveChanges on this context would flush the orphaned in-memory mutations
            // outside the transaction meant to contain them. The ledger service hit exactly this
            // and produced a balance with no ledger lines behind it - see
            // docs/13-failure-scenarios.md#the-change-tracker-leak.
            context.ChangeTracker.Clear();
        }
    }

    private sealed class TransactionScope(NotificationUnitOfWork owner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => owner.DisposeTransactionAsync();
    }

    /// <summary>Returned when an ambient transaction already exists; its owner will commit it.</summary>
    private sealed class NoOpScope : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Adapts the infrastructure retry policy to the Application-layer port.</summary>
public sealed class RetryPolicyAdapter(TransactionRetryPolicy inner) : ITransactionRetryPolicy
{
    public Task<T> ExecuteAsync<T>(
        string operationName, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken) =>
        inner.ExecuteAsync(operationName, action, cancellationToken);
}

/// <summary>
/// Builds a context for <c>dotnet ef</c> without booting the API's composition root.
/// </summary>
/// <remarks>
/// Without this, scaffolding a migration would demand a JWT signing key, a Kafka broker and a live
/// database — none of which a developer adding a column has any reason to have running.
/// </remarks>
public sealed class NotificationDbContextFactory : IDesignTimeDbContextFactory<NotificationDbContext>
{
    private const string DesignTimeFallback =
        "Host=localhost;Port=5432;Database=banking_notification;Username=notification_svc;Password=dev_notification_pwd";

    public NotificationDbContext CreateDbContext(string[] args)
    {
        var connectionString =
            Environment.GetEnvironmentVariable("NOTIFICATION_DB_CONNECTION") ?? DesignTimeFallback;

        var options = new DbContextOptionsBuilder<NotificationDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .Options;

        return new NotificationDbContext(options);
    }
}
