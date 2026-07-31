using Banking.SharedKernel;
using Microsoft.Extensions.Logging;
using NotificationService.Application.Abstractions;
using NotificationService.Application.Contracts;
using NotificationService.Domain.Notifications;
using NotificationService.Domain.Preferences;

namespace NotificationService.Application.Preferences;

/// <summary>Everything a customer can change about how they are notified.</summary>
/// <remarks>
/// A <c>record</c> command: an immutable statement of intent, carrying the correlation id
/// explicitly rather than reading it from an ambient HTTP context, so the Application layer stays
/// free of ASP.NET Core.
/// </remarks>
public sealed record UpdatePreferencesCommand(
    CustomerId CustomerId,
    IReadOnlyList<string> EnabledChannels,
    IReadOnlyList<string> SubscribedTypes,
    decimal? LowBalanceThreshold,
    string? LowBalanceCurrency,
    string PreferredLanguage,
    string TimeZoneId,
    bool QuietHoursEnabled,
    string? QuietHoursStart,
    string? QuietHoursEnd,
    string? EmailAddress,
    string? PhoneNumber,
    string? PushDeviceToken,
    string CorrelationId);

public interface IPreferencesUseCases
{
    Task<NotificationPreferencesResponse> GetAsync(CustomerId customerId, CancellationToken cancellationToken);

    Task<NotificationPreferencesResponse> UpdateAsync(UpdatePreferencesCommand command, CancellationToken cancellationToken);
}

public interface INotificationQueries
{
    Task<Page<NotificationResponse>> ListAsync(
        CustomerId customerId, PageRequest page, CancellationToken cancellationToken);
}

public sealed class PreferencesUseCases(
    IPreferencesRepository preferences,
    IUnitOfWork unitOfWork,
    ICurrentUser currentUser,
    IClock clock,
    ILogger<PreferencesUseCases> logger) : IPreferencesUseCases
{
    public async Task<NotificationPreferencesResponse> GetAsync(
        CustomerId customerId, CancellationToken cancellationToken)
    {
        EnsureCanAct(customerId);

        // GetOrCreate rather than 404: "you have never touched this screen" is not an error, and
        // returning the defaults tells the client exactly what is currently in force.
        var result = await preferences.GetOrCreateAsync(customerId, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return result.ToResponse();
    }

    public async Task<NotificationPreferencesResponse> UpdateAsync(
        UpdatePreferencesCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        EnsureCanAct(command.CustomerId);

        var nowUtc = clock.UtcNow;
        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var target = await preferences.GetOrCreateAsync(command.CustomerId, cancellationToken);

        target.UpdateChannels(ParseChannels(command.EnabledChannels), nowUtc);
        target.UpdateSubscriptions(ParseTypes(command.SubscribedTypes), nowUtc);
        target.UpdateLanguage(command.PreferredLanguage, nowUtc);
        target.UpdateQuietHours(ParseQuietHours(command), command.TimeZoneId, nowUtc);
        target.UpdateContacts(command.EmailAddress, command.PhoneNumber, command.PushDeviceToken, nowUtc);
        target.UpdateLowBalanceThreshold(ParseThreshold(command), nowUtc);

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);

        // Log the CHANGE, never the values: contact details are exactly what must not reach a log.
        logger.LogInformation("Notification preferences updated for customer {CustomerId}", command.CustomerId);
        return target.ToResponse();
    }

    private static NotificationChannel ParseChannels(IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var channels = NotificationChannel.None;

        foreach (var value in values)
        {
            if (!Enum.TryParse<NotificationChannel>(value, ignoreCase: true, out var channel)
                || channel is NotificationChannel.None or NotificationChannel.All)
            {
                throw new InputValidationException(
                    "invalid_channel",
                    $"'{value}' is not a valid channel. Valid values: Email, Sms, Push.");
            }

            channels |= channel;
        }

        return channels;
    }

    private static IEnumerable<NotificationType> ParseTypes(IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        foreach (var value in values)
        {
            if (!Enum.TryParse<NotificationType>(value, ignoreCase: true, out var type))
            {
                throw new InputValidationException(
                    "invalid_notification_type",
                    $"'{value}' is not a valid notification type. Valid values: " +
                    $"{string.Join(", ", Enum.GetNames<NotificationType>())}.");
            }

            yield return type;
        }
    }

    private static QuietHours ParseQuietHours(UpdatePreferencesCommand command)
    {
        if (!command.QuietHoursEnabled)
        {
            return QuietHours.Disabled;
        }

        if (!TimeOnly.TryParse(command.QuietHoursStart, System.Globalization.CultureInfo.InvariantCulture, out var start) ||
            !TimeOnly.TryParse(command.QuietHoursEnd, System.Globalization.CultureInfo.InvariantCulture, out var end))
        {
            throw new InputValidationException(
                "invalid_quiet_hours", "Quiet hours start and end must be times in HH:mm form.");
        }

        return QuietHours.Between(start, end);
    }

    private static Money? ParseThreshold(UpdatePreferencesCommand command)
    {
        if (command.LowBalanceThreshold is not { } amount)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(command.LowBalanceCurrency))
        {
            throw new InputValidationException(
                "missing_threshold_currency",
                "lowBalanceCurrency is required when lowBalanceThreshold is set. " +
                "A threshold without a currency cannot be compared to a balance.");
        }

        return Money.Create(amount, Currency.FromCode(command.LowBalanceCurrency));
    }

    private void EnsureCanAct(CustomerId customerId)
    {
        if (currentUser.IsAuthenticated && !currentUser.CanActOnBehalfOf(customerId))
        {
            throw new AccountOwnershipException();
        }
    }
}

public sealed class NotificationQueries(
    INotificationRepository notifications,
    ICurrentUser currentUser) : INotificationQueries
{
    public async Task<Page<NotificationResponse>> ListAsync(
        CustomerId customerId, PageRequest page, CancellationToken cancellationToken)
    {
        if (currentUser.IsAuthenticated && !currentUser.CanActOnBehalfOf(customerId))
        {
            throw new AccountOwnershipException();
        }

        var result = await notifications.ListForCustomerAsync(customerId, page, cancellationToken);
        return new Page<NotificationResponse>(
            result.Items.Select(n => n.ToResponse()).ToArray(),
            result.NextCursor);
    }
}
