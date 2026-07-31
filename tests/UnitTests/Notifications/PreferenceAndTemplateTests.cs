using Banking.SharedKernel;
using NotificationService.Domain.Notifications;
using NotificationService.Domain.Preferences;
using NotificationService.Domain.Templates;
using Xunit;

namespace UnitTests.Notifications;

public sealed class QuietHoursTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    [Fact]
    public void A_disabled_window_never_contains_anything()
    {
        Assert.False(QuietHours.Disabled.Contains(new DateTime(2026, 7, 31, 3, 0, 0, DateTimeKind.Utc), Utc));
        Assert.False(default(QuietHours).IsEnabled);
    }

    [Theory]
    [InlineData(23, true)]   // inside, before midnight
    [InlineData(2, true)]    // inside, after midnight
    [InlineData(6, true)]    // inside, just before the end
    [InlineData(7, false)]   // end is exclusive
    [InlineData(12, false)]  // clearly outside
    [InlineData(22, true)]   // start is inclusive
    public void A_window_that_crosses_midnight_wraps_correctly(int hourUtc, bool expected)
    {
        // 22:00 -> 07:00 is the normal shape of quiet hours, so wrap-around is the common case.
        var quietHours = QuietHours.Between(new TimeOnly(22, 0), new TimeOnly(7, 0));

        var moment = new DateTime(2026, 7, 31, hourUtc, 0, 0, DateTimeKind.Utc);

        Assert.Equal(expected, quietHours.Contains(moment, Utc));
    }

    [Theory]
    [InlineData(12, false)]
    [InlineData(13, true)]
    [InlineData(14, false)]
    public void A_same_day_window_does_not_wrap(int hourUtc, bool expected)
    {
        var quietHours = QuietHours.Between(new TimeOnly(13, 0), new TimeOnly(14, 0));

        Assert.Equal(expected, quietHours.Contains(
            new DateTime(2026, 7, 31, hourUtc, 0, 0, DateTimeKind.Utc), Utc));
    }

    [Fact]
    public void The_window_is_evaluated_in_the_customers_time_zone_not_in_utc()
    {
        // 22:00-07:00 LOCAL in Yerevan (UTC+4). 19:00 UTC is 23:00 there - inside the window -
        // while the same 19:00 is plainly outside it in UTC. Storing the window pre-converted to
        // UTC would break twice a year at the DST boundary; storing the zone does not.
        var quietHours = QuietHours.Between(new TimeOnly(22, 0), new TimeOnly(7, 0));
        Assert.True(NotificationPreferences.TryResolveTimeZone("Asia/Yerevan", out var yerevan));

        var nineteenHundredUtc = new DateTime(2026, 7, 31, 19, 0, 0, DateTimeKind.Utc);

        Assert.True(quietHours.Contains(nineteenHundredUtc, yerevan));
        Assert.False(quietHours.Contains(nineteenHundredUtc, TimeZoneInfo.Utc));
    }

    [Fact]
    public void A_zero_length_window_is_rejected()
    {
        var ex = Assert.Throws<InputValidationException>(
            () => QuietHours.Between(new TimeOnly(9, 0), new TimeOnly(9, 0)));

        Assert.Equal("invalid_quiet_hours", ex.ErrorCode);
    }
}

public sealed class NotificationPreferenceTests
{
    private static readonly DateTime Now = new(2026, 7, 31, 12, 0, 0, DateTimeKind.Utc);

    private static NotificationPreferences Configured(
        NotificationChannel channels = NotificationChannel.Email,
        string? email = "alice@bank.local",
        string? phone = "+37491123456",
        string? push = "device-token-abcdef0123456789")
    {
        var preferences = NotificationPreferences.CreateDefault(CustomerId.New(), Now);
        preferences.UpdateChannels(channels, Now);
        preferences.UpdateContacts(email, phone, push, Now);
        return preferences;
    }

    [Fact]
    public void A_new_customer_defaults_to_email_only_and_every_event_type()
    {
        var preferences = NotificationPreferences.CreateDefault(CustomerId.New(), Now);

        // Conservative on cost (no SMS by default) but never silent on safety.
        Assert.Equal(NotificationChannel.Email, preferences.EnabledChannels);
        foreach (var type in Enum.GetValues<NotificationType>())
        {
            Assert.True(preferences.IsSubscribedTo(type), $"{type} should be subscribed by default");
        }
    }

    [Fact]
    public void An_unsubscribed_type_produces_a_single_not_subscribed_decision()
    {
        var preferences = Configured(NotificationChannel.All);
        preferences.UpdateSubscriptions([NotificationType.LowBalance], Now);

        var decisions = preferences.DecideChannels(NotificationType.DepositCompleted, Now);

        var decision = Assert.Single(decisions);
        Assert.Equal("not_subscribed", decision.SkipReason);
        Assert.False(decision.ShouldSend);
    }

    [Fact]
    public void Only_enabled_channels_are_considered()
    {
        var preferences = Configured(NotificationChannel.Email | NotificationChannel.Push);

        var decisions = preferences.DecideChannels(NotificationType.DepositCompleted, Now);

        Assert.Equal(2, decisions.Count);
        Assert.DoesNotContain(decisions, d => d.Channel == NotificationChannel.Sms);
        Assert.All(decisions, d => Assert.True(d.ShouldSend));
    }

    [Fact]
    public void A_channel_with_no_configured_contact_is_skipped_not_failed()
    {
        // Integration events carry only MASKED contacts, so a customer who has never opened the
        // preferences screen has no address. That is a skip with a reason, not a delivery failure.
        var preferences = Configured(NotificationChannel.All, email: null);

        var decisions = preferences.DecideChannels(NotificationType.DepositCompleted, Now);

        var email = decisions.Single(d => d.Channel == NotificationChannel.Email);
        Assert.Equal("no_recipient_configured", email.SkipReason);
        Assert.True(decisions.Single(d => d.Channel == NotificationChannel.Sms).ShouldSend);
    }

    [Fact]
    public void Quiet_hours_suppress_routine_notifications()
    {
        var preferences = Configured(NotificationChannel.All);
        preferences.UpdateQuietHours(QuietHours.Between(new TimeOnly(22, 0), new TimeOnly(7, 0)), "UTC", Now);
        var threeAm = new DateTime(2026, 7, 31, 3, 0, 0, DateTimeKind.Utc);

        var decisions = preferences.DecideChannels(NotificationType.DepositCompleted, threeAm);

        Assert.All(decisions, d => Assert.Equal("quiet_hours", d.SkipReason));
    }

    [Theory]
    [InlineData(NotificationType.WithdrawalFailed)]
    [InlineData(NotificationType.TransferFailed)]
    [InlineData(NotificationType.SuspiciousActivity)]
    public void Urgent_notifications_ignore_quiet_hours(NotificationType type)
    {
        // A customer who asked not to be disturbed still wants to know their card was declined.
        var preferences = Configured(NotificationChannel.All);
        preferences.UpdateQuietHours(QuietHours.Between(new TimeOnly(22, 0), new TimeOnly(7, 0)), "UTC", Now);
        var threeAm = new DateTime(2026, 7, 31, 3, 0, 0, DateTimeKind.Utc);

        var decisions = preferences.DecideChannels(type, threeAm);

        Assert.All(decisions, d => Assert.True(d.ShouldSend, $"{d.Channel} should still send"));
        Assert.True(NotificationPreferences.IsUrgent(type));
    }

    [Fact]
    public void Disabling_every_channel_is_allowed_and_recorded()
    {
        var preferences = Configured(NotificationChannel.None);

        var decision = Assert.Single(preferences.DecideChannels(NotificationType.DepositCompleted, Now));

        Assert.Equal("no_channels_enabled", decision.SkipReason);
    }

    [Fact]
    public void A_low_balance_threshold_requires_a_currency_to_be_comparable()
    {
        var preferences = Configured();
        Assert.Null(preferences.LowBalanceThreshold);

        preferences.UpdateLowBalanceThreshold(Money.Create(100m, Currency.Usd), Now);
        Assert.Equal(Money.Create(100m, Currency.Usd), preferences.LowBalanceThreshold);

        preferences.UpdateLowBalanceThreshold(null, Now);
        Assert.Null(preferences.LowBalanceThreshold);
    }

    [Fact]
    public void An_unsupported_language_or_time_zone_is_rejected_at_the_aggregate()
    {
        var preferences = Configured();

        Assert.Throws<InputValidationException>(() => preferences.UpdateLanguage("klingon", Now));
        Assert.Throws<InputValidationException>(
            () => preferences.UpdateQuietHours(QuietHours.Disabled, "Mars/Olympus_Mons", Now));
        Assert.Throws<InputValidationException>(
            () => preferences.UpdateLowBalanceThreshold(Money.Create(-1m, Currency.Usd), Now));
    }
}

public sealed class NotificationTemplateTests
{
    private static readonly NotificationFacts Facts = new(
        AccountNumberMasked: "****************0015",
        Amount: 500m,
        Currency: "USD",
        BalanceAfter: 1250.50m,
        CounterpartyAccountMasked: "****************0099",
        Reference: "DEP-20260731-ABCDEF");

    [Fact]
    public void An_sms_body_fits_one_segment_while_email_carries_the_detail()
    {
        var email = NotificationTemplates.Render(
            NotificationType.DepositCompleted, NotificationChannel.Email, "en", Facts);
        var sms = NotificationTemplates.Render(
            NotificationType.DepositCompleted, NotificationChannel.Sms, "en", Facts);

        // A 160-character segment costs money; sending the e-mail body over SMS triples the bill.
        Assert.True(sms.Body.Length <= 160, $"SMS body was {sms.Body.Length} characters");
        Assert.True(email.Body.Length > sms.Body.Length);
        Assert.Contains("Reference", email.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Reference", sms.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Rendered_text_contains_only_the_masked_account_number()
    {
        foreach (var type in Enum.GetValues<NotificationType>())
        {
            foreach (var channel in new[] { NotificationChannel.Email, NotificationChannel.Sms, NotificationChannel.Push })
            {
                var message = NotificationTemplates.Render(type, channel, "en", Facts);

                // The template is only ever GIVEN the masked form, so it cannot leak the real one.
                Assert.DoesNotContain("AM82BANK", message.Body, StringComparison.OrdinalIgnoreCase);
                Assert.False(string.IsNullOrWhiteSpace(message.Subject), $"{type}/{channel} has no subject");
                Assert.False(string.IsNullOrWhiteSpace(message.Body), $"{type}/{channel} has no body");
            }
        }
    }

    [Fact]
    public void Amounts_are_formatted_with_the_currencys_own_precision()
    {
        var usd = NotificationTemplates.Render(
            NotificationType.DepositCompleted, NotificationChannel.Email, "en",
            Facts with { Amount = 1000m, Currency = "USD", BalanceAfter = null });
        var jpy = NotificationTemplates.Render(
            NotificationType.DepositCompleted, NotificationChannel.Email, "en",
            Facts with { Amount = 1000m, Currency = "JPY", BalanceAfter = null });

        Assert.Contains("1000.00 USD", usd.Body, StringComparison.Ordinal);
        Assert.Contains("1000 JPY", jpy.Body, StringComparison.Ordinal);   // JPY has no minor unit
    }

    [Theory]
    [InlineData("hy")]
    [InlineData("ru")]
    public void Supported_languages_change_the_subject(string language)
    {
        var english = NotificationTemplates.Render(
            NotificationType.DepositCompleted, NotificationChannel.Email, "en", Facts);
        var localised = NotificationTemplates.Render(
            NotificationType.DepositCompleted, NotificationChannel.Email, language, Facts);

        Assert.NotEqual(english.Subject, localised.Subject);
        Assert.EndsWith(language, localised.TemplateKey, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unsupported_language_falls_back_to_english_rather_than_throwing()
    {
        // A customer with an exotic locale must still be told their card was declined.
        var message = NotificationTemplates.Render(
            NotificationType.WithdrawalFailed, NotificationChannel.Email, "xx", Facts);

        Assert.Equal("Withdrawal declined", message.Subject);
        Assert.EndsWith("en", message.TemplateKey, StringComparison.Ordinal);
    }
}
