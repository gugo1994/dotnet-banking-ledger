using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using NotificationService.Infrastructure.Persistence;
using Testcontainers.PostgreSql;
using Xunit;

namespace IntegrationTests;

/// <summary>
/// Real PostgreSQL for the NotificationService schema.
/// </summary>
/// <remarks>
/// Separate from <see cref="PostgresFixture"/> because the two services own separate DATABASES —
/// sharing one container here would quietly undermine the isolation the architecture claims.
/// Everything these tests prove (FOR UPDATE SKIP LOCKED claiming, the partial due-index, the
/// inbox unique constraint, jsonb/CSV conversions) is behaviour the in-memory provider does not have.
/// </remarks>
public sealed class NotificationPostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;

    public string ConnectionString { get; private set; } = string.Empty;

    public bool IsAvailable { get; private set; }

    public string? SkipReason { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            _container = new PostgreSqlBuilder("postgres:17-alpine")
                .WithDatabase("banking_notification_test")
                .WithUsername("notification_test")
                .WithPassword("notification_test_pwd")
                .Build();

            await _container.StartAsync();
            ConnectionString = _container.GetConnectionString();

            await using var context = CreateContext();
            await context.Database.MigrateAsync();

            IsAvailable = true;
        }
#pragma warning disable CA1031 // Startup failure means "no Docker here", not "test failed".
        catch (Exception ex)
#pragma warning restore CA1031
        {
            IsAvailable = false;
            SkipReason = $"Docker is not available for Testcontainers: {ex.Message}";
        }
    }

    public NotificationDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<NotificationDbContext>()
            .UseNpgsql(ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .Options);

    public static IClock Clock => SystemClock.Instance;

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

[CollectionDefinition(Name)]
public sealed class NotificationCollection : ICollectionFixture<NotificationPostgresFixture>
{
    public const string Name = "notification-postgres";
}
