using Banking.EventContracts;
using Banking.Persistence;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NotificationService.Application.Abstractions;
using NotificationService.Application.Handlers;
using NotificationService.Application.Sending;
using NotificationService.Domain.Notifications;
using NotificationService.Domain.Preferences;
using NotificationService.Infrastructure.Messaging;
using NotificationService.Infrastructure.Persistence;
using NotificationService.Infrastructure.Repositories;
using NotificationService.Infrastructure.Senders;
using Xunit;

namespace IntegrationTests;

[Collection(NotificationCollection.Name)]
public sealed class NotificationPersistenceTests(NotificationPostgresFixture fixture)
{
    private void SkipIfNoDocker() => Assert.SkipWhen(!fixture.IsAvailable, fixture.SkipReason ?? "Docker unavailable");

    private static readonly IOptions<SimulatorOptions> FastSimulator =
        Options.Create(new SimulatorOptions { LatencyMilliseconds = 0 });

    /// <summary>
    /// Lets a test step over a retry backoff instead of sleeping through it.
    /// </summary>
    /// <remarks>
    /// The delivery service reads "now" from IClock for both the claim query and the backoff
    /// calculation, so advancing this is exactly equivalent to waiting - and turns an 8-second
    /// test into a 30-millisecond one.
    /// </remarks>
    private sealed class MutableClock : IClock
    {
        public DateTime UtcNow { get; set; } = DateTime.UtcNow;

        public void Advance(TimeSpan by) => UtcNow = UtcNow.Add(by);
    }

    private (NotificationDbContext Context, NotificationRepository Notifications,
             PreferencesRepository Preferences, NotificationUnitOfWork UnitOfWork, NotificationOutbox Outbox) Stack()
    {
        var context = fixture.CreateContext();
        return (context,
                new NotificationRepository(context),
                new PreferencesRepository(context, NotificationPostgresFixture.Clock),
                new NotificationUnitOfWork(context),
                new NotificationOutbox(context));
    }

    private static NotificationPreferences ConfiguredPreferences(
        CustomerId customerId,
        NotificationChannel channels = NotificationChannel.Email,
        string email = "alice@bank.local")
    {
        var now = DateTime.UtcNow;
        var preferences = NotificationPreferences.CreateDefault(customerId, now);
        preferences.UpdateChannels(channels, now);
        preferences.UpdateContacts(email, "+37491123456", "device-token-abcdef0123456789", now);
        return preferences;
    }

    private static NotificationDeliveryService Delivery(
        NotificationRepository notifications, NotificationOutbox outbox, NotificationUnitOfWork unitOfWork,
        IClock? clock = null) =>
        new(notifications, outbox, unitOfWork,
            [
                new SimulatedEmailSender(FastSimulator, NullLogger<SimulatedEmailSender>.Instance),
                new SimulatedSmsSender(FastSimulator, NullLogger<SimulatedSmsSender>.Instance),
                new SimulatedPushSender(FastSimulator, NullLogger<SimulatedPushSender>.Instance),
            ],
            clock ?? NotificationPostgresFixture.Clock,
            NullLogger<NotificationDeliveryService>.Instance);

    [Fact]
    public async Task Preferences_round_trip_including_the_csv_subscription_set_and_quiet_hours()
    {
        SkipIfNoDocker();
        var customerId = CustomerId.New();
        var now = DateTime.UtcNow;

        await using (var context = fixture.CreateContext())
        {
            var preferences = ConfiguredPreferences(customerId, NotificationChannel.Email | NotificationChannel.Sms);
            preferences.UpdateSubscriptions([NotificationType.LowBalance, NotificationType.TransferSent], now);
            preferences.UpdateQuietHours(QuietHours.Between(new TimeOnly(22, 0), new TimeOnly(7, 0)), "Asia/Yerevan", now);
            preferences.UpdateLowBalanceThreshold(Money.Create(150.50m, Currency.Usd), now);
            preferences.UpdateLanguage("hy", now);
            context.Preferences.Add(preferences);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var verify = fixture.CreateContext();
        var reloaded = await verify.Preferences.SingleAsync(p => p.Id == customerId, TestContext.Current.CancellationToken);

        Assert.Equal(NotificationChannel.Email | NotificationChannel.Sms, reloaded.EnabledChannels);
        Assert.Equal(2, reloaded.Subscriptions.Count);
        Assert.Contains(NotificationType.LowBalance, reloaded.Subscriptions);
        Assert.True(reloaded.QuietHours.IsEnabled);
        Assert.Equal(new TimeOnly(22, 0), reloaded.QuietHours.Start);
        Assert.Equal("Asia/Yerevan", reloaded.TimeZoneId);
        Assert.Equal(Money.Create(150.50m, Currency.Usd), reloaded.LowBalanceThreshold);
        Assert.Equal("hy", reloaded.PreferredLanguage);
    }

    [Fact]
    public async Task Changing_the_subscription_set_is_detected_by_the_value_comparer()
    {
        SkipIfNoDocker();
        var customerId = CustomerId.New();

        await using (var context = fixture.CreateContext())
        {
            context.Preferences.Add(ConfiguredPreferences(customerId));
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (var context = fixture.CreateContext())
        {
            var preferences = await context.Preferences.SingleAsync(p => p.Id == customerId, TestContext.Current.CancellationToken);
            preferences.UpdateSubscriptions([NotificationType.LowBalance], DateTime.UtcNow);
            // Without a ValueComparer EF compares the LIST BY REFERENCE and saves nothing here.
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var verify = fixture.CreateContext();
        var reloaded = await verify.Preferences.SingleAsync(p => p.Id == customerId, TestContext.Current.CancellationToken);
        Assert.Equal([NotificationType.LowBalance], reloaded.Subscriptions);
    }

    [Fact]
    public async Task A_delivered_notification_is_marked_sent_and_publishes_an_outbox_row_atomically()
    {
        SkipIfNoDocker();
        var customerId = CustomerId.New();
        var (context, notifications, preferences, unitOfWork, outbox) = Stack();
        await using var _ = context;

        preferences.Add(ConfiguredPreferences(customerId));
        var planner = new NotificationPlanner(preferences, notifications,
            NotificationPostgresFixture.Clock, NullLogger<NotificationPlanner>.Instance);

        await planner.PlanAsync(new NotificationRequest(
            customerId, NotificationType.DepositCompleted,
            new NotificationService.Domain.Templates.NotificationFacts("****0015", 500m, "USD", BalanceAfter: 500m),
            Guid.CreateVersion7(), "corr-itest"), TestContext.Current.CancellationToken);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // The container is shared across the class, so the BATCH count includes other tests'
        // rows. The meaningful assertion is what happened to this customer's notification.
        await Delivery(notifications, outbox, unitOfWork)
            .DeliverDueAsync(50, TestContext.Current.CancellationToken);

        await using var verify = fixture.CreateContext();
        var stored = await verify.Notifications.SingleAsync(n => n.CustomerId == customerId, TestContext.Current.CancellationToken);
        Assert.Equal(NotificationStatus.Sent, stored.Status);
        Assert.Equal(1, stored.AttemptCount);
        Assert.NotNull(stored.SentAtUtc);

        // The outbox row committed in the SAME transaction as the status change.
        var published = await verify.OutboxMessages
            .Where(m => m.Topic == Topics.NotificationSent && m.AggregateId == customerId.ToString())
            .ToListAsync(TestContext.Current.CancellationToken);
        var message = Assert.Single(published);
        Assert.Equal(customerId.ToString(), message.AggregateId);   // keyed by customer for ordering
        Assert.Contains("a***e@bank.local", message.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("alice@bank.local", message.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_transient_failure_is_retried_with_backoff_then_becomes_permanent()
    {
        SkipIfNoDocker();
        var customerId = CustomerId.New();
        var (context, notifications, preferences, unitOfWork, outbox) = Stack();
        await using var _ = context;

        // The simulated senders treat "transient-fail" in the address as a forced outage, which
        // is what makes this assertion deterministic instead of a coin flip.
        preferences.Add(ConfiguredPreferences(customerId, email: "transient-fail@bank.local"));
        var planner = new NotificationPlanner(preferences, notifications,
            NotificationPostgresFixture.Clock, NullLogger<NotificationPlanner>.Instance);

        await planner.PlanAsync(new NotificationRequest(
            customerId, NotificationType.DepositCompleted,
            new NotificationService.Domain.Templates.NotificationFacts("****0015", 10m, "USD"),
            Guid.CreateVersion7(), "corr-itest"), TestContext.Current.CancellationToken);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var clock = new MutableClock();
        var delivery = Delivery(notifications, outbox, unitOfWork, clock);

        for (var attempt = 1; attempt <= NotificationDeliveryService.MaxAttempts; attempt++)
        {
            await delivery.DeliverDueAsync(50, TestContext.Current.CancellationToken);

            await using var check = fixture.CreateContext();
            var row = await check.Notifications.SingleAsync(
                n => n.CustomerId == customerId, TestContext.Current.CancellationToken);

            Assert.Equal(attempt, row.AttemptCount);

            if (attempt < NotificationDeliveryService.MaxAttempts)
            {
                Assert.Equal(NotificationStatus.Pending, row.Status);
                Assert.NotNull(row.NextAttemptAtUtc);

                // Step past the backoff so the next claim picks the row up again.
                clock.Advance(TimeSpan.FromMinutes(10));
            }
            else
            {
                Assert.Equal(NotificationStatus.Failed, row.Status);
                Assert.Null(row.NextAttemptAtUtc);
            }
        }

        await using var verify = fixture.CreateContext();
        var failedEvents = await verify.OutboxMessages
            .Where(m => m.Topic == Topics.NotificationFailed && m.AggregateId == customerId.ToString())
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(NotificationDeliveryService.MaxAttempts, failedEvents.Count);

        // Parsed, not substring-matched: the column is `jsonb`, and PostgreSQL NORMALISES jsonb
        // on storage (key order and whitespace), so `"willRetry":true` comes back as
        // `"willRetry": true`. Asserting on raw JSON text against a jsonb column is a trap.
        var willRetryFlags = failedEvents
            .Select(m => System.Text.Json.JsonDocument.Parse(m.PayloadJson))
            .Select(doc => doc.RootElement.GetProperty("payload").GetProperty("willRetry").GetBoolean())
            .ToList();

        // The first three attempts schedule a retry; the last one gives up.
        Assert.Equal([true, true, true, false], willRetryFlags);
    }

    [Fact]
    public async Task A_permanent_failure_is_not_retried_at_all()
    {
        SkipIfNoDocker();
        var customerId = CustomerId.New();
        var (context, notifications, preferences, unitOfWork, outbox) = Stack();
        await using var _ = context;

        preferences.Add(ConfiguredPreferences(customerId, email: "not-an-email-address"));
        var planner = new NotificationPlanner(preferences, notifications,
            NotificationPostgresFixture.Clock, NullLogger<NotificationPlanner>.Instance);

        await planner.PlanAsync(new NotificationRequest(
            customerId, NotificationType.DepositCompleted,
            new NotificationService.Domain.Templates.NotificationFacts("****0015", 10m, "USD"),
            Guid.CreateVersion7(), "corr-itest"), TestContext.Current.CancellationToken);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await Delivery(notifications, outbox, unitOfWork).DeliverDueAsync(10, TestContext.Current.CancellationToken);

        await using var verify = fixture.CreateContext();
        var row = await verify.Notifications.SingleAsync(n => n.CustomerId == customerId, TestContext.Current.CancellationToken);

        Assert.Equal(NotificationStatus.Failed, row.Status);
        Assert.Equal(1, row.AttemptCount);            // gave up immediately
        Assert.Equal("invalid_recipient", row.FailureCode);
        Assert.Null(row.NextAttemptAtUtc);
    }

    [Fact]
    public async Task The_inbox_stops_a_redelivered_ledger_event_from_notifying_twice()
    {
        SkipIfNoDocker();
        var customerId = CustomerId.New();
        var eventId = Guid.CreateVersion7();

        await using (var seed = fixture.CreateContext())
        {
            seed.Preferences.Add(ConfiguredPreferences(customerId));
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var integrationEvent = IntegrationEvent.Create(
            EventTypes.MoneyDeposited, 1, Guid.NewGuid().ToString(),
            new MoneyDepositedPayload(
                Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), customerId.ToString(),
                "****************0015", 500m, "USD", 500m, 500m, "DEP-1", DateTime.UtcNow),
            "corr-dedupe", DateTime.UtcNow);

        // Same event id delivered three times, exactly as Kafka would after a rebalance.
        async Task<bool> DeliverAsync()
        {
            await using var context = fixture.CreateContext();
            var notifications = new NotificationRepository(context);
            var preferences = new PreferencesRepository(context, NotificationPostgresFixture.Clock);
            var planner = new NotificationPlanner(preferences, notifications,
                NotificationPostgresFixture.Clock, NullLogger<NotificationPlanner>.Instance);
            var handler = new MoneyDepositedHandler(planner, NullLogger<MoneyDepositedHandler>.Instance);

            var runner = new InboxTransactionRunner<NotificationDbContext>(
                context, NullLogger<InboxTransactionRunner<NotificationDbContext>>.Instance);

            return await runner.RunOnceAsync(
                integrationEvent.EventId, integrationEvent.EventType, Topics.ConsumerGroups.Notification,
                ct => handler.HandleAsync(integrationEvent, ct),
                TestContext.Current.CancellationToken);
        }

        Assert.True(await DeliverAsync());    // first delivery: handled
        Assert.False(await DeliverAsync());   // redelivery: skipped by the inbox
        Assert.False(await DeliverAsync());

        await using var verify = fixture.CreateContext();
        var count = await verify.Notifications.CountAsync(n => n.CustomerId == customerId, TestContext.Current.CancellationToken);
        Assert.Equal(1, count);   // one notification, not three
    }

    [Fact]
    public async Task Claiming_uses_skip_locked_so_two_workers_never_take_the_same_row()
    {
        SkipIfNoDocker();
        var customerId = CustomerId.New();

        await using (var seed = fixture.CreateContext())
        {
            seed.Preferences.Add(ConfiguredPreferences(customerId, NotificationChannel.All));
            for (var i = 0; i < 6; i++)
            {
                seed.Notifications.Add(Notification.Create(
                    customerId, NotificationChannel.Email, NotificationType.DepositCompleted,
                    "alice@bank.local", "k", "s", "b", Guid.CreateVersion7(), "corr", DateTime.UtcNow));
            }

            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // Both transactions are held OPEN at the same time. That is the whole point: SKIP LOCKED
        // only steps over rows locked by an UNCOMMITTED transaction, so a test that commits the
        // first claim before making the second proves nothing.
        await using var contextA = fixture.CreateContext();
        await using var contextB = fixture.CreateContext();
        await using var transactionA = await contextA.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using var transactionB = await contextB.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);

        var dueAt = DateTime.UtcNow.AddMinutes(1);
        var claimedByA = await new NotificationRepository(contextA)
            .ClaimDueForDeliveryAsync(3, dueAt, TestContext.Current.CancellationToken);
        var claimedByB = await new NotificationRepository(contextB)
            .ClaimDueForDeliveryAsync(3, dueAt, TestContext.Current.CancellationToken);

        var idsA = claimedByA.Select(n => n.Id.Value).ToArray();
        var idsB = claimedByB.Select(n => n.Id.Value).ToArray();

        Assert.Equal(3, idsA.Length);
        Assert.Equal(3, idsB.Length);
        Assert.Empty(idsA.Intersect(idsB));            // disjoint: no row claimed twice
        Assert.Equal(6, idsA.Union(idsB).Count());     // and between them they drained the queue

        await transactionA.CommitAsync(TestContext.Current.CancellationToken);
        await transactionB.CommitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Notification_history_is_keyset_paginated_newest_first()
    {
        SkipIfNoDocker();
        var customerId = CustomerId.New();

        await using (var seed = fixture.CreateContext())
        {
            var baseTime = DateTime.UtcNow.AddHours(-1);
            for (var i = 0; i < 7; i++)
            {
                seed.Notifications.Add(Notification.Create(
                    customerId, NotificationChannel.Email, NotificationType.DepositCompleted,
                    "alice@bank.local", "k", $"subject {i}", "b",
                    Guid.CreateVersion7(), "corr", baseTime.AddMinutes(i)));
            }

            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var context = fixture.CreateContext();
        var repository = new NotificationRepository(context);

        var first = await repository.ListForCustomerAsync(
            customerId, PageRequest.Create(3, null), TestContext.Current.CancellationToken);
        Assert.Equal(3, first.Items.Count);
        Assert.True(first.HasMore);
        Assert.Equal("subject 6", first.Items[0].Subject);   // newest first

        var second = await repository.ListForCustomerAsync(
            customerId, PageRequest.Create(3, first.NextCursor), TestContext.Current.CancellationToken);
        Assert.Equal(3, second.Items.Count);
        Assert.Equal("subject 3", second.Items[0].Subject);

        // No overlap between pages - the property offset pagination cannot guarantee.
        Assert.Empty(first.Items.Select(i => i.Id).Intersect(second.Items.Select(i => i.Id)));
    }
}
