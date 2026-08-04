using FluentValidation;
using NotificationService.Domain.Notifications;
using NotificationService.Domain.Preferences;

namespace NotificationService.Api.Requests;

/// <summary>
/// Full replacement of a customer's notification preferences.
/// </summary>
/// <remarks>
/// PUT semantics, not PATCH: preferences are small and read as a whole, and a partial update makes
/// "unsubscribe from everything" ambiguous with "don't change my subscriptions". The client sends
/// the complete desired state.
/// </remarks>
public sealed record UpdatePreferencesRequest(
    IReadOnlyList<string> EnabledChannels,
    IReadOnlyList<string> SubscribedTypes,
    string PreferredLanguage = "en",
    string TimeZoneId = "UTC",
    decimal? LowBalanceThreshold = null,
    string? LowBalanceCurrency = null,
    bool QuietHoursEnabled = false,
    string? QuietHoursStart = null,
    string? QuietHoursEnd = null,
    string? EmailAddress = null,
    string? PhoneNumber = null,
    string? PushDeviceToken = null);

public sealed class UpdatePreferencesRequestValidator : AbstractValidator<UpdatePreferencesRequest>
{
    private static readonly string[] ValidChannels = ["Email", "Sms", "Push"];

    public UpdatePreferencesRequestValidator()
    {
        RuleFor(x => x.EnabledChannels).NotNull()
            .Must(c => c.Count <= 3).WithMessage("At most three channels can be specified.");

        // {PropertyValue} - NOT a lambda. The lambda overload receives the parent instance, so
        // `WithMessage(c => $"'{c}'...")` renders the entire UpdatePreferencesRequest into the
        // error string. Inside RuleForEach the placeholder resolves to the offending ELEMENT.
        RuleForEach(x => x.EnabledChannels)
            .Must(c => ValidChannels.Contains(c, StringComparer.OrdinalIgnoreCase))
            .WithMessage($"'{{PropertyValue}}' is not a valid channel. Valid values: {string.Join(", ", ValidChannels)}.");

        RuleFor(x => x.SubscribedTypes).NotNull();
        RuleForEach(x => x.SubscribedTypes)
            .Must(t => Enum.TryParse<NotificationType>(t, ignoreCase: true, out _))
            .WithMessage($"'{{PropertyValue}}' is not a valid notification type. Valid values: " +
                         $"{string.Join(", ", Enum.GetNames<NotificationType>())}.");

        RuleFor(x => x.PreferredLanguage).NotEmpty()
            .Must(l => NotificationPreferences.SupportedLanguages.Contains(l.ToLowerInvariant()))
            .WithMessage($"Supported languages: {string.Join(", ", NotificationPreferences.SupportedLanguages)}.");

        // Validated at the boundary AND again in the aggregate. The API check gives a good error
        // message; the domain check is what actually guarantees the invariant.
        RuleFor(x => x.TimeZoneId).NotEmpty().MaximumLength(64)
            .Must(tz => NotificationPreferences.TryResolveTimeZone(tz, out _))
            .WithMessage(tz => $"'{tz.TimeZoneId}' is not a recognised IANA time zone id.");

        RuleFor(x => x.LowBalanceThreshold)
            .GreaterThanOrEqualTo(0m).When(x => x.LowBalanceThreshold.HasValue);

        RuleFor(x => x.LowBalanceCurrency)
            .NotEmpty()
            .When(x => x.LowBalanceThreshold.HasValue)
            .WithMessage("lowBalanceCurrency is required when lowBalanceThreshold is set.");

        RuleFor(x => x.LowBalanceCurrency)
            .Must(c => c is null || Banking.SharedKernel.Currency.TryFromCode(c, out _))
            .WithMessage(x => $"'{x.LowBalanceCurrency}' is not a supported ISO-4217 currency code.");

        When(x => x.QuietHoursEnabled, () =>
        {
            RuleFor(x => x.QuietHoursStart).NotEmpty()
                .Must(BeATime).WithMessage("quietHoursStart must be a time in HH:mm form.");
            RuleFor(x => x.QuietHoursEnd).NotEmpty()
                .Must(BeATime).WithMessage("quietHoursEnd must be a time in HH:mm form.")
                .NotEqual(x => x.QuietHoursStart)
                .WithMessage("Quiet hours start and end must differ.");
        });

        RuleFor(x => x.EmailAddress).EmailAddress().MaximumLength(320)
            .When(x => !string.IsNullOrWhiteSpace(x.EmailAddress));

        RuleFor(x => x.PhoneNumber).Matches(@"^\+[1-9]\d{6,14}$")
            .WithMessage("phoneNumber must be in E.164 form, e.g. +37491123456.")
            .When(x => !string.IsNullOrWhiteSpace(x.PhoneNumber));

        RuleFor(x => x.PushDeviceToken).MinimumLength(16).MaximumLength(512)
            .When(x => !string.IsNullOrWhiteSpace(x.PushDeviceToken));
    }

    private static bool BeATime(string? value) =>
        TimeOnly.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out _);
}
