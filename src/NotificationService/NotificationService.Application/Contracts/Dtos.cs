using System.Globalization;
using Banking.SharedKernel;
using NotificationService.Domain.Notifications;
using NotificationService.Domain.Preferences;

namespace NotificationService.Application.Contracts;

/// <summary>
/// The published API shapes.
/// </summary>
/// <remarks>
/// Records, and deliberately not the EF entities. <see cref="NotificationResponse"/> exposes
/// <c>RecipientMasked</c> and has no property capable of carrying the real address — the API
/// physically cannot leak it, rather than relying on every future endpoint author to remember.
/// </remarks>
public sealed record NotificationResponse(
    Guid NotificationId,
    Guid CustomerId,
    string Channel,
    string Type,
    string Status,
    string RecipientMasked,
    string Subject,
    string Body,
    string TemplateKey,
    int AttemptCount,
    string? FailureCode,
    string? FailureReason,
    string? SkipReason,
    string CorrelationId,
    Guid SourceEventId,
    DateTime CreatedAtUtc,
    DateTime? SentAtUtc,
    DateTime? FailedAtUtc,
    DateTime? NextAttemptAtUtc);

public sealed record NotificationPreferencesResponse(
    Guid CustomerId,
    IReadOnlyList<string> EnabledChannels,
    IReadOnlyList<string> SubscribedTypes,
    decimal? LowBalanceThreshold,
    string? LowBalanceCurrency,
    string PreferredLanguage,
    string TimeZoneId,
    bool QuietHoursEnabled,
    string? QuietHoursStart,
    string? QuietHoursEnd,
    string? EmailMasked,
    string? PhoneMasked,
    bool PushConfigured,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

public static class NotificationMapper
{
    public static NotificationResponse ToResponse(this Notification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return new NotificationResponse(
            notification.Id.Value,
            notification.CustomerId.Value,
            notification.Channel.ToString(),
            notification.Type.ToString(),
            notification.Status.ToString(),
            notification.RecipientMasked,
            notification.Subject,
            notification.Body,
            notification.TemplateKey,
            notification.AttemptCount,
            notification.FailureCode,
            notification.FailureReason,
            notification.SkipReason,
            notification.CorrelationId,
            notification.SourceEventId,
            notification.CreatedAtUtc,
            notification.SentAtUtc,
            notification.FailedAtUtc,
            notification.NextAttemptAtUtc);
    }

    public static NotificationPreferencesResponse ToResponse(this NotificationPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);

        var channels = Enum.GetValues<NotificationChannel>()
            .Where(c => c is not (NotificationChannel.None or NotificationChannel.All))
            .Where(c => preferences.EnabledChannels.HasFlag(c))
            .Select(c => c.ToString())
            .ToArray();

        return new NotificationPreferencesResponse(
            preferences.Id.Value,
            channels,
            preferences.Subscriptions.Select(t => t.ToString()).ToArray(),
            preferences.LowBalanceThreshold?.Amount,
            preferences.LowBalanceThreshold?.Currency.Code,
            preferences.PreferredLanguage,
            preferences.TimeZoneId,
            preferences.QuietHours.IsEnabled,
            preferences.QuietHours.IsEnabled ? preferences.QuietHours.Start.ToString("HH:mm", CultureInfo.InvariantCulture) : null,
            preferences.QuietHours.IsEnabled ? preferences.QuietHours.End.ToString("HH:mm", CultureInfo.InvariantCulture) : null,
            // Even the customer's own preferences endpoint returns the MASKED contact. The server
            // already knows the real value; echoing it back only creates another place it can leak.
            preferences.EmailAddress is null ? null : Masking.MaskEmail(preferences.EmailAddress),
            preferences.PhoneNumber is null ? null : Masking.MaskPhone(preferences.PhoneNumber),
            preferences.PushDeviceToken is not null,
            preferences.CreatedAtUtc,
            preferences.UpdatedAtUtc);
    }
}
