using Banking.SharedKernel;
using Microsoft.Extensions.Logging.Abstractions;
using NotificationService.Application.Abstractions;
using NotificationService.Application.Sending;
using NotificationService.Domain.Exceptions;
using NotificationService.Domain.Notifications;
using NotificationService.Domain.Preferences;
using NotificationService.Domain.Templates;
using Xunit;

namespace UnitTests.Notifications;

public sealed class NotificationLifecycleTests
{
    private static readonly DateTime Now = new(2026, 7, 31, 12, 0, 0, DateTimeKind.Utc);
    private const int MaxAttempts = 4;

    private static Notification Pending(NotificationChannel channel = NotificationChannel.Email) =>
        Notification.Create(
            CustomerId.New(), channel, NotificationType.DepositCompleted,
            recipient: channel == NotificationChannel.Sms ? "+37491123456" : "alice@bank.local",
            templateKey: "depositcompleted.email.en", subject: "Deposit received",
            body: "500.00 USD credited.", sourceEventId: Guid.CreateVersion7(),
            correlationId: "corr-1", nowUtc: Now);

    [Fact]
    public void A_new_notification_is_pending_and_immediately_due()
    {
        var notification = Pending();

        Assert.Equal(NotificationStatus.Pending, notification.Status);
        Assert.Equal(Now, notification.NextAttemptAtUtc);
        Assert.Equal(0, notification.AttemptCount);
    }

    [Fact]
    public void A_successful_delivery_is_terminal_and_clears_the_retry_gate()
    {
        var notification = Pending();

        notification.MarkSending(Now);
        notification.MarkSent(Now);

        Assert.Equal(NotificationStatus.Sent, notification.Status);
        Assert.Equal(Now, notification.SentAtUtc);
        Assert.Null(notification.NextAttemptAtUtc);
        Assert.Equal(1, notification.AttemptCount);

        // Sent is terminal: a delivered SMS cannot be un-sent.
        Assert.Throws<InvalidNotificationStateException>(() => notification.MarkSending(Now));
    }

    [Fact]
    public void A_permanent_failure_gives_up_on_the_first_attempt()
    {
        var notification = Pending();
        notification.MarkSending(Now);

        var willRetry = notification.MarkAttemptFailed(
            FailureKind.Permanent, "invalid_recipient", "not an address", MaxAttempts, Now);

        Assert.False(willRetry);
        Assert.Equal(NotificationStatus.Failed, notification.Status);
        Assert.Equal(1, notification.AttemptCount);
        Assert.Null(notification.NextAttemptAtUtc);
    }

    [Fact]
    public void A_transient_failure_schedules_an_exponential_backoff_until_the_budget_is_spent()
    {
        var notification = Pending();
        var delays = new List<double>();

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            notification.MarkSending(Now);
            var willRetry = notification.MarkAttemptFailed(
                FailureKind.Transient, "provider_unavailable", "timeout", MaxAttempts, Now);

            if (attempt < MaxAttempts)
            {
                Assert.True(willRetry, $"attempt {attempt} should have been retried");
                Assert.Equal(NotificationStatus.Pending, notification.Status);
                delays.Add((notification.NextAttemptAtUtc!.Value - Now).TotalSeconds);
            }
            else
            {
                Assert.False(willRetry);
                Assert.Equal(NotificationStatus.Failed, notification.Status);
                Assert.Null(notification.NextAttemptAtUtc);
            }
        }

        // 2s, 4s, 8s - doubling, so a struggling provider is not hammered.
        Assert.Equal([2d, 4d, 8d], delays);
        Assert.Equal(MaxAttempts, notification.AttemptCount);
    }

    [Fact]
    public void A_skipped_notification_is_never_attempted()
    {
        var skipped = Notification.CreateSkipped(
            CustomerId.New(), NotificationChannel.Sms, NotificationType.DepositCompleted,
            "quiet_hours", Guid.CreateVersion7(), "corr-1", Now);

        Assert.Equal(NotificationStatus.Skipped, skipped.Status);
        Assert.Equal("quiet_hours", skipped.SkipReason);
        Assert.Null(skipped.NextAttemptAtUtc);   // never picked up by the delivery worker
        Assert.Throws<InvalidNotificationStateException>(() => skipped.MarkSending(Now));
    }

    [Fact]
    public void Recording_a_failure_without_an_attempt_in_flight_is_rejected()
    {
        var notification = Pending();

        Assert.Throws<InvalidNotificationStateException>(() => notification.MarkAttemptFailed(
            FailureKind.Transient, "x", "y", MaxAttempts, Now));
    }

    [Theory]
    [InlineData(NotificationChannel.Email, "alice@bank.local", "a***e@bank.local")]
    [InlineData(NotificationChannel.Sms, "+37491123456", "+374*****456")]
    public void The_masked_recipient_is_derived_per_channel(
        NotificationChannel channel, string recipient, string expectedMask)
    {
        var notification = Notification.Create(
            CustomerId.New(), channel, NotificationType.DepositCompleted, recipient,
            "k", "s", "b", Guid.CreateVersion7(), "corr", Now);

        Assert.Equal(expectedMask, notification.RecipientMasked);
        Assert.Equal(recipient, notification.Recipient);   // the real value stays available internally
    }
}

/// <summary>
/// Planner tests use hand-written in-memory fakes rather than a mocking framework: the ports are
/// two methods wide, and a fake that records what it was given reads better than a mock DSL.
/// </summary>
public sealed class NotificationPlannerTests
{
    private static readonly DateTime Now = new(2026, 7, 31, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FakeClock : IClock
    {
        public DateTime UtcNow { get; set; } = Now;
    }

    private sealed class FakeNotificationRepository : INotificationRepository
    {
        public List<Notification> Added { get; } = [];

        public void Add(Notification notification) => Added.Add(notification);

        public Task<Notification?> FindAsync(NotificationId id, CancellationToken cancellationToken) =>
            Task.FromResult(Added.Find(n => n.Id == id));

        public Task<IReadOnlyList<Notification>> ClaimDueForDeliveryAsync(
            int batchSize, DateTime nowUtc, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Notification>>(Added);

        public Task<Page<Notification>> ListForCustomerAsync(
            CustomerId customerId, PageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(new Page<Notification>(Added, null));

        public Task<int> CountRecentAsync(
            CustomerId customerId, NotificationType type, DateTime sinceUtc, CancellationToken cancellationToken) =>
            Task.FromResult(Added.Count(n => n.Type == type));
    }

    private sealed class FakePreferencesRepository(NotificationPreferences preferences) : IPreferencesRepository
    {
        public Task<NotificationPreferences?> FindAsync(CustomerId customerId, CancellationToken cancellationToken) =>
            Task.FromResult<NotificationPreferences?>(preferences);

        public Task<NotificationPreferences> GetOrCreateAsync(CustomerId customerId, CancellationToken cancellationToken) =>
            Task.FromResult(preferences);

        public void Add(NotificationPreferences value) { }
    }

    private static (NotificationPlanner Planner, FakeNotificationRepository Repository) Build(
        NotificationChannel channels, bool quietNow = false, string? email = "alice@bank.local")
    {
        var preferences = NotificationPreferences.CreateDefault(CustomerId.New(), Now);
        preferences.UpdateChannels(channels, Now);
        preferences.UpdateContacts(email, "+37491123456", "device-token-abcdef0123456789", Now);

        if (quietNow)
        {
            // A window that certainly contains 12:00 UTC.
            preferences.UpdateQuietHours(QuietHours.Between(new TimeOnly(11, 0), new TimeOnly(13, 0)), "UTC", Now);
        }

        var repository = new FakeNotificationRepository();
        var planner = new NotificationPlanner(
            new FakePreferencesRepository(preferences), repository,
            new FakeClock(), NullLogger<NotificationPlanner>.Instance);

        return (planner, repository);
    }

    private static NotificationRequest Request(NotificationType type = NotificationType.DepositCompleted) =>
        new(CustomerId.New(), type,
            new NotificationFacts("****************0015", 500m, "USD", BalanceAfter: 500m),
            Guid.CreateVersion7(), "corr-1");

    [Fact]
    public async Task One_event_fans_out_to_one_notification_per_enabled_channel()
    {
        var (planner, repository) = Build(NotificationChannel.All);

        var created = await planner.PlanAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal(3, created.Count);
        Assert.Equal(3, repository.Added.Count);
        Assert.All(created, n => Assert.Equal(NotificationStatus.Pending, n.Status));
        Assert.Equal(
            [NotificationChannel.Email, NotificationChannel.Sms, NotificationChannel.Push],
            created.Select(n => n.Channel));
    }

    [Fact]
    public async Task The_body_is_rendered_at_plan_time_so_history_is_reproducible()
    {
        var (planner, _) = Build(NotificationChannel.Email);

        var notification = Assert.Single(await planner.PlanAsync(Request(), TestContext.Current.CancellationToken));

        // Stored, not regenerated on read: a support agent must see what the customer saw, even
        // after the template has since changed.
        Assert.Contains("500.00 USD", notification.Body, StringComparison.Ordinal);
        Assert.Contains("****************0015", notification.Body, StringComparison.Ordinal);
        Assert.Equal("depositcompleted.email.en", notification.TemplateKey);
    }

    [Fact]
    public async Task Quiet_hours_still_produce_a_recorded_skip_rather_than_silence()
    {
        var (planner, repository) = Build(NotificationChannel.Email, quietNow: true);

        var created = await planner.PlanAsync(Request(), TestContext.Current.CancellationToken);

        var skipped = Assert.Single(created);
        Assert.Equal(NotificationStatus.Skipped, skipped.Status);
        Assert.Equal("quiet_hours", skipped.SkipReason);
        Assert.Single(repository.Added);   // "why didn't I get a text?" is answerable
    }

    [Fact]
    public async Task An_urgent_type_is_planned_even_during_quiet_hours()
    {
        var (planner, _) = Build(NotificationChannel.Email, quietNow: true);

        var created = await planner.PlanAsync(
            Request(NotificationType.WithdrawalFailed), TestContext.Current.CancellationToken);

        Assert.Equal(NotificationStatus.Pending, Assert.Single(created).Status);
    }

    [Fact]
    public async Task A_channel_without_a_contact_is_skipped_with_a_reason()
    {
        var (planner, _) = Build(NotificationChannel.Email, email: null);

        var created = await planner.PlanAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal("no_recipient_configured", Assert.Single(created).SkipReason);
    }

    [Fact]
    public async Task The_source_event_id_and_correlation_id_are_carried_onto_every_notification()
    {
        var (planner, _) = Build(NotificationChannel.All);
        var request = Request();

        var created = await planner.PlanAsync(request, TestContext.Current.CancellationToken);

        // This is what makes "which Kafka event caused this message?" a single indexed lookup.
        Assert.All(created, n =>
        {
            Assert.Equal(request.SourceEventId, n.SourceEventId);
            Assert.Equal("corr-1", n.CorrelationId);
        });
    }
}
