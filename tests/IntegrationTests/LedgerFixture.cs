using AccountLedgerService.Application.Abstractions;
using AccountLedgerService.Infrastructure.Persistence;
using AccountLedgerService.Infrastructure.Repositories;
using Banking.Persistence;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;
using Xunit;

namespace IntegrationTests;

/// <summary>
/// Spins up a REAL PostgreSQL for the whole test class and applies the real migrations.
/// </summary>
/// <remarks>
/// <para><b>Why not the EF in-memory provider.</b> Everything these tests exist to prove -
/// <c>FOR UPDATE</c>, unique-index races, CHECK constraints, the immutability trigger, keyset
/// pagination, <c>numeric(19,4)</c> scale behaviour - is behaviour the in-memory provider does not
/// have. An in-memory test of a locking strategy tests nothing at all.</para>
/// <para><see cref="IAsyncLifetime"/> gives xUnit an async setup/teardown pair; the container is
/// created once per class and disposed afterwards.</para>
/// </remarks>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;

    public string ConnectionString { get; private set; } = string.Empty;

    /// <summary>False when no Docker daemon is reachable, so tests skip instead of failing.</summary>
    public bool IsAvailable { get; private set; }

    public string? SkipReason { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            _container = new PostgreSqlBuilder("postgres:17-alpine")
                .WithDatabase("banking_ledger_test")
                .WithUsername("ledger_test")
                .WithPassword("ledger_test_pwd")
                // Makes deadlocks surface quickly instead of hanging the test run.
                .WithCommand("-c", "deadlock_timeout=200ms", "-c", "log_lock_waits=on")
                .Build();

            await _container.StartAsync();
            ConnectionString = _container.GetConnectionString();

            await using var context = CreateContext();
            await context.Database.MigrateAsync();

            IsAvailable = true;
        }
#pragma warning disable CA1031 // Any startup failure means "no Docker here", not "test failed".
        catch (Exception ex)
#pragma warning restore CA1031
        {
            IsAvailable = false;
            SkipReason = $"Docker is not available for Testcontainers: {ex.Message}";
        }
    }

    public LedgerDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<LedgerDbContext>()
            .UseNpgsql(ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .Options);

    /// <summary>Builds the repository/unit-of-work stack over a fresh context.</summary>
    public (LedgerDbContext Context, IAccountRepository Accounts, IJournalRepository Journal,
            ITransactionRepository Transactions, IUnitOfWork UnitOfWork) CreateStack()
    {
        var context = CreateContext();
        return (context,
                new AccountRepository(context),
                new JournalRepository(context),
                new TransactionRepository(context),
                new LedgerUnitOfWork(context));
    }

    public static TransactionRetryPolicy RetryPolicy => new(NullLogger<TransactionRetryPolicy>.Instance);

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}
