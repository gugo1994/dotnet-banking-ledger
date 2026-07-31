using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using NotificationService.Application.Abstractions;
using NotificationService.Domain.Notifications;
using NotificationService.Domain.Preferences;
using NotificationService.Infrastructure.Persistence;

namespace NotificationService.Infrastructure.Repositories;

public sealed class NotificationRepository(NotificationDbContext context) : INotificationRepository
{
    public void Add(Notification notification) => context.Notifications.Add(notification);

    public Task<Notification?> FindAsync(NotificationId id, CancellationToken cancellationToken) =>
        context.Notifications.FirstOrDefaultAsync(n => n.Id == id, cancellationToken);

    /// <summary>
    /// Claims due notifications with <c>FOR UPDATE SKIP LOCKED</c>.
    /// </summary>
    /// <remarks>
    /// <para>Identical mechanism to the outbox publisher. Every instance of this service runs a
    /// delivery worker; <c>SKIP LOCKED</c> means instance B's query steps over the rows instance A
    /// has locked instead of blocking on them, so both drain the queue in parallel and neither
    /// ever sends the same message twice.</para>
    /// <para>Raw SQL because EF Core cannot express <c>FOR UPDATE SKIP LOCKED</c>. Only compile-time
    /// constants are interpolated into the statement; <c>{0}</c>/<c>{1}</c> stay literal and become
    /// real query parameters.</para>
    /// </remarks>
    public async Task<IReadOnlyList<Notification>> ClaimDueForDeliveryAsync(
        int batchSize, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var sql = $$"""
            SELECT id
            FROM notifications
            WHERE status = {{(int)NotificationStatus.Pending}}
              AND next_attempt_at_utc IS NOT NULL
              AND next_attempt_at_utc <= {0}
            ORDER BY next_attempt_at_utc
            LIMIT {1}
            FOR UPDATE SKIP LOCKED
            """;

        var ids = await context.Database
            .SqlQueryRaw<Guid>(sql, nowUtc, batchSize)
            .ToListAsync(cancellationToken);

        if (ids.Count == 0)
        {
            return [];
        }

        var typed = ids.Select(id => new NotificationId(id)).ToArray();
        return await context.Notifications
            .Where(n => typed.Contains(n.Id))
            .OrderBy(n => n.CreatedAtUtc)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Keyset-paginated history, newest first. Constant cost at any depth.
    /// </summary>
    /// <remarks>
    /// <para>Written as SQL rather than LINQ because the filter is a ROW-VALUE COMPARISON —
    /// <c>(created_at_utc, id) &lt; (@ts, @id)</c> — which is the canonical keyset form and maps
    /// exactly onto the composite index <c>ix_notifications_customer_created</c>.</para>
    /// <para>The LINQ spelling people reach for first,
    /// <c>a &lt; b || (a == b &amp;&amp; n.Id.Value.CompareTo(cursor.Id) &lt; 0)</c>, does NOT
    /// translate: <c>Id</c> goes through a value converter, so the provider cannot turn
    /// <c>.Value.CompareTo(...)</c> into SQL and throws at query time. It compiles, and it fails
    /// only when someone actually requests page two — which is why this has a test.</para>
    /// <para>Parameters are interpolated through <c>FromSql</c>, which turns each hole into a real
    /// query parameter rather than string concatenation.</para>
    /// </remarks>
    public async Task<Page<Notification>> ListForCustomerAsync(
        CustomerId customerId, PageRequest page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);

        var limit = page.PageSize + 1;   // one extra row answers "is there more" without a COUNT

        var query = page.Cursor is { } cursor
            ? context.Notifications.FromSql($"""
                SELECT * FROM notifications
                WHERE customer_id = {customerId.Value}
                  AND (created_at_utc, id) < ({cursor.CreatedAtUtc}, {cursor.Id})
                ORDER BY created_at_utc DESC, id DESC
                LIMIT {limit}
                """)
            : context.Notifications.FromSql($"""
                SELECT * FROM notifications
                WHERE customer_id = {customerId.Value}
                ORDER BY created_at_utc DESC, id DESC
                LIMIT {limit}
                """);

        var rows = await query.AsNoTracking().ToListAsync(cancellationToken);

        string? nextCursor = null;
        if (rows.Count > page.PageSize)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = new PageCursor(last.CreatedAtUtc, last.Id.Value).Encode();
        }

        return new Page<Notification>(rows, nextCursor);
    }

    public Task<int> CountRecentAsync(
        CustomerId customerId, NotificationType type, DateTime sinceUtc, CancellationToken cancellationToken) =>
        context.Notifications
            .AsNoTracking()
            .CountAsync(n => n.CustomerId == customerId
                          && n.Type == type
                          && n.CreatedAtUtc >= sinceUtc, cancellationToken);
}

public sealed class PreferencesRepository(NotificationDbContext context, IClock clock) : IPreferencesRepository
{
    public Task<NotificationPreferences?> FindAsync(CustomerId customerId, CancellationToken cancellationToken) =>
        context.Preferences.FirstOrDefaultAsync(p => p.Id == customerId, cancellationToken);

    public async Task<NotificationPreferences> GetOrCreateAsync(
        CustomerId customerId, CancellationToken cancellationToken)
    {
        var existing = await FindAsync(customerId, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        // Also checks the local change tracker: within one transaction a transfer between two of
        // the same customer's accounts plans twice, and the second call must see the row the
        // first one added but has not yet flushed.
        var pending = context.ChangeTracker.Entries<NotificationPreferences>()
            .FirstOrDefault(e => e.Entity.Id == customerId)?.Entity;
        if (pending is not null)
        {
            return pending;
        }

        var created = NotificationPreferences.CreateDefault(customerId, clock.UtcNow);
        context.Preferences.Add(created);
        return created;
    }

    public void Add(NotificationPreferences preferences) => context.Preferences.Add(preferences);
}
