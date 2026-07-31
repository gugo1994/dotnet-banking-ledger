using Banking.SharedKernel;
using NotificationService.Domain.Notifications;

namespace NotificationService.Domain.Preferences;

/// <summary>
/// What a customer wants to be told about, how, and when.
/// </summary>
/// <remarks>
/// <para>The aggregate is keyed by <see cref="CustomerId"/> - there is exactly one preference row
/// per customer, so the customer id IS the identity rather than a foreign key.</para>
///
/// <para><b>Contact endpoints live here, not on the Kafka events.</b> Integration events carry only
/// MASKED contact details (<c>a***e@bank.local</c>), because a topic is readable by every consumer,
/// replica and backup. The real address a message is sent to is supplied by the customer through
/// the preferences API and never leaves this service's database. A channel with no configured
/// endpoint produces a <c>Skipped</c> notification with a clear reason rather than a failure.</para>
///
/// <para><b>Default is deliberately conservative.</b> A brand-new customer is subscribed to
/// everything on e-mail only. Silently enabling SMS would cost the bank money per message and
/// enabling nothing would hide a fraud alert.</para>
/// </remarks>
public sealed class NotificationPreferences : AggregateRoot<CustomerId>
{
    /// <summary>Types every new customer is opted into until they say otherwise.</summary>
    private static readonly NotificationType[] DefaultSubscriptions =
    [
        NotificationType.DepositCompleted,
        NotificationType.WithdrawalCompleted,
        NotificationType.WithdrawalFailed,
        NotificationType.TransferSent,
        NotificationType.TransferReceived,
        NotificationType.TransferFailed,
        NotificationType.LowBalance,
        NotificationType.SuspiciousActivity,
    ];

    /// <summary>
    /// Types that ignore quiet hours.
    /// </summary>
    /// <remarks>
    /// A customer who asked not to be disturbed at 03:00 still wants to know that their card was
    /// declined or that someone is probing their account. Suppressing a fraud signal to honour a
    /// convenience preference is the wrong trade, and every real bank makes the same exception.
    /// </remarks>
    private static readonly NotificationType[] UrgentTypes =
    [
        NotificationType.WithdrawalFailed,
        NotificationType.TransferFailed,
        NotificationType.SuspiciousActivity,
    ];

    private readonly List<NotificationType> _subscriptions = [];

    private NotificationPreferences()
    {
        // EF Core materialisation.
        _timeZoneId = "UTC";
        _languageCode = "en";
    }

    private NotificationPreferences(CustomerId customerId, DateTime nowUtc)
        : base(customerId)
    {
        EnabledChannels = NotificationChannel.Email;
        _subscriptions.AddRange(DefaultSubscriptions);
        _lowBalanceThreshold = 0m;
        _currencyCode = null;
        _languageCode = "en";
        _timeZoneId = "UTC";
        QuietHours = QuietHours.Disabled;
        CreatedAtUtc = nowUtc;
        UpdatedAtUtc = nowUtc;
    }

    // Persisted via EF field access; no setters means no caller can bypass the validation below.
    private decimal _lowBalanceThreshold;
    private string? _currencyCode;
    private string _languageCode;
    private string _timeZoneId;

    public NotificationChannel EnabledChannels { get; private set; }

    public IReadOnlyList<NotificationType> Subscriptions => _subscriptions;

    /// <summary>Customer-chosen low-balance trigger. Zero means "use whatever the ledger decides".</summary>
    public Money? LowBalanceThreshold =>
        _currencyCode is null || _lowBalanceThreshold <= 0m
            ? null
            : Money.Create(_lowBalanceThreshold, Currency.FromCode(_currencyCode));

    public string PreferredLanguage => _languageCode;

    public string TimeZoneId => _timeZoneId;

    public QuietHours QuietHours { get; private set; }

    /// <summary>Real e-mail address. Never published to Kafka, never logged unmasked.</summary>
    public string? EmailAddress { get; private set; }

    public string? PhoneNumber { get; private set; }

    public string? PushDeviceToken { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime UpdatedAtUtc { get; private set; }

    public static NotificationPreferences CreateDefault(CustomerId customerId, DateTime nowUtc) =>
        new(customerId, nowUtc);

    /// <summary>Languages with templates. An unsupported request falls back rather than failing.</summary>
    public static IReadOnlyCollection<string> SupportedLanguages { get; } = ["en", "hy", "ru"];

    public void UpdateChannels(NotificationChannel channels, DateTime nowUtc)
    {
        EnabledChannels = channels;
        UpdatedAtUtc = nowUtc;
    }

    public void UpdateSubscriptions(IEnumerable<NotificationType> types, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(types);
        _subscriptions.Clear();
        _subscriptions.AddRange(types.Distinct());
        UpdatedAtUtc = nowUtc;
    }

    public void UpdateLowBalanceThreshold(Money? threshold, DateTime nowUtc)
    {
        if (threshold is { } value)
        {
            if (value.IsNegative)
            {
                throw new InputValidationException(
                    "invalid_threshold", "Low balance threshold cannot be negative.");
            }

            _lowBalanceThreshold = value.Amount;
            _currencyCode = value.Currency.Code;
        }
        else
        {
            _lowBalanceThreshold = 0m;
            _currencyCode = null;
        }

        UpdatedAtUtc = nowUtc;
    }

    public void UpdateLanguage(string languageCode, DateTime nowUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(languageCode);
        var normalised = languageCode.ToLowerInvariant();

        if (!SupportedLanguages.Contains(normalised))
        {
            throw new InputValidationException(
                "unsupported_language",
                $"Language '{languageCode}' is not supported. Supported: {string.Join(", ", SupportedLanguages)}.");
        }

        _languageCode = normalised;
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>Sets quiet hours and the zone they are expressed in.</summary>
    public void UpdateQuietHours(QuietHours quietHours, string timeZoneId, DateTime nowUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(timeZoneId);

        // Validate eagerly: an unresolvable zone discovered at send time would suppress or
        // release notifications unpredictably, long after the bad value was accepted.
        if (!TryResolveTimeZone(timeZoneId, out _))
        {
            throw new InputValidationException(
                "invalid_time_zone", $"'{timeZoneId}' is not a recognised IANA time zone id.");
        }

        QuietHours = quietHours;
        _timeZoneId = timeZoneId;
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>Sets the real delivery endpoints. Only ever called from the authenticated API.</summary>
    public void UpdateContacts(string? email, string? phone, string? pushToken, DateTime nowUtc)
    {
        EmailAddress = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        PhoneNumber = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
        PushDeviceToken = string.IsNullOrWhiteSpace(pushToken) ? null : pushToken.Trim();
        UpdatedAtUtc = nowUtc;
    }

    public bool IsSubscribedTo(NotificationType type) => _subscriptions.Contains(type);

    public static bool IsUrgent(NotificationType type) => UrgentTypes.Contains(type);

    /// <summary>The address for a channel, or null when the customer has not configured one.</summary>
    public string? RecipientFor(NotificationChannel channel) => channel switch
    {
        NotificationChannel.Email => EmailAddress,
        NotificationChannel.Sms => PhoneNumber,
        NotificationChannel.Push => PushDeviceToken,
        _ => null,
    };

    /// <summary>True when the window is active for this moment AND the type is not urgent.</summary>
    public bool IsSuppressedByQuietHours(NotificationType type, DateTime nowUtc)
    {
        if (IsUrgent(type))
        {
            return false;
        }

        return TryResolveTimeZone(_timeZoneId, out var zone) && QuietHours.Contains(nowUtc, zone);
    }

    /// <summary>
    /// Decides which channels this notification should actually go out on, and why not, for the rest.
    /// </summary>
    /// <returns>
    /// One entry per channel the customer has enabled. <c>Reason</c> is null when the channel is
    /// deliverable, otherwise it is the machine-readable skip reason recorded on the notification.
    /// </returns>
    public IReadOnlyList<ChannelDecision> DecideChannels(NotificationType type, DateTime nowUtc)
    {
        var decisions = new List<ChannelDecision>(3);

        if (!IsSubscribedTo(type))
        {
            // Not subscribed at all: one Skipped record per enabled channel would be noise, so a
            // single explanatory decision is returned with no channel.
            return [new ChannelDecision(NotificationChannel.None, null, "not_subscribed")];
        }

        var suppressed = IsSuppressedByQuietHours(type, nowUtc);

        foreach (var channel in new[] { NotificationChannel.Email, NotificationChannel.Sms, NotificationChannel.Push })
        {
            if (!EnabledChannels.HasFlag(channel))
            {
                continue;
            }

            var recipient = RecipientFor(channel);
            var reason = suppressed ? "quiet_hours"
                       : string.IsNullOrWhiteSpace(recipient) ? "no_recipient_configured"
                       : null;

            decisions.Add(new ChannelDecision(channel, recipient, reason));
        }

        return decisions.Count == 0
            ? [new ChannelDecision(NotificationChannel.None, null, "no_channels_enabled")]
            : decisions;
    }

    /// <summary>Resolves an IANA id, tolerating platforms whose tz database lacks it.</summary>
    public static bool TryResolveTimeZone(string? timeZoneId, out TimeZoneInfo zone)
    {
        zone = TimeZoneInfo.Utc;
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return true;
        }

        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return false;
        }
    }
}

/// <summary>One channel's verdict: send to <paramref name="Recipient"/>, or skip for <paramref name="SkipReason"/>.</summary>
/// <remarks><c>readonly record struct</c>: a tiny immutable decision returned by value, never stored.</remarks>
public readonly record struct ChannelDecision(
    NotificationChannel Channel,
    string? Recipient,
    string? SkipReason)
{
    public bool ShouldSend => SkipReason is null && Channel != NotificationChannel.None;
}
