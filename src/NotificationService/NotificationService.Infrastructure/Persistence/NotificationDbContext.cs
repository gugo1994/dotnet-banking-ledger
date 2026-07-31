using Banking.Persistence;
using Microsoft.EntityFrameworkCore;
using NotificationService.Domain.Notifications;
using NotificationService.Domain.Preferences;
using NotificationService.Infrastructure.Persistence.Configurations;

namespace NotificationService.Infrastructure.Persistence;

/// <summary>
/// The NotificationService bounded context's database.
/// </summary>
/// <remarks>
/// <para>Its OWN database (<c>banking_notification</c>) with its OWN login role. It cannot read
/// the ledger's tables even if someone writes the SQL — that isolation is enforced by PostgreSQL
/// grants in <c>scripts/postgres-init.sql</c>, not by convention.</para>
/// <para>Carries the shared messaging tables so this service gets an inbox (to deduplicate
/// redelivered ledger events) and an outbox (to publish notification.sent / notification.failed)
/// with no bespoke code.</para>
/// </remarks>
public sealed class NotificationDbContext(DbContextOptions<NotificationDbContext> options)
    : DbContext(options), IMessagingDbContext
{
    public DbSet<Notification> Notifications => Set<Notification>();

    public DbSet<NotificationPreferences> Preferences => Set<NotificationPreferences>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.ApplyConfiguration(new NotificationConfiguration());
        modelBuilder.ApplyConfiguration(new NotificationPreferencesConfiguration());
        modelBuilder.AddMessagingTables();

        base.OnModelCreating(modelBuilder);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        configurationBuilder.Properties<decimal>().HavePrecision(19, 4);

        // Everything is UTC. `timestamptz` makes PostgreSQL reject a naive local timestamp rather
        // than silently reinterpreting it - which matters doubly here, where quiet hours are
        // evaluated by converting UTC into the customer's zone.
        configurationBuilder.Properties<DateTime>().HaveColumnType("timestamptz");

        base.ConfigureConventions(configurationBuilder);
    }
}
