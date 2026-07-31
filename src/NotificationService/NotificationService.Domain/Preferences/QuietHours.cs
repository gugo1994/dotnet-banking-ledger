using System.Globalization;
using Banking.SharedKernel;

namespace NotificationService.Domain.Preferences;

/// <summary>
/// A window during which non-urgent notifications are suppressed.
/// </summary>
/// <remarks>
/// <para><c>readonly record struct</c>: two small immutable values compared by value.</para>
///
/// <para><b>Stored as local wall-clock time, evaluated against UTC.</b> "Do not text me between
/// 22:00 and 07:00" is a statement about the customer's clock, not about UTC. Everything in this
/// system is stored in UTC, so the preference carries an IANA time-zone id and the comparison
/// converts at evaluation time. Storing the window pre-converted to UTC would silently break
/// twice a year at the daylight-saving transition.</para>
///
/// <para><b>Wrap-around is the normal case.</b> Quiet hours almost always cross midnight
/// (22:00 → 07:00), so <c>start &gt; end</c> is expected and handled explicitly rather than
/// treated as invalid input.</para>
/// </remarks>
public readonly record struct QuietHours
{
    // Parameter names must MATCH THE PROPERTY NAMES: EF Core binds a complex type's constructor
    // by name when materialising it, and `enabled` would not bind to `IsEnabled`.
    private QuietHours(TimeOnly start, TimeOnly end, bool isEnabled)
    {
        Start = start;
        End = end;
        IsEnabled = isEnabled;
    }

    public TimeOnly Start { get; }

    public TimeOnly End { get; }

    public bool IsEnabled { get; }

    /// <summary>No quiet hours: everything is delivered whenever it happens.</summary>
    public static QuietHours Disabled => default;

    public static QuietHours Between(TimeOnly start, TimeOnly end)
    {
        if (start == end)
        {
            throw new InputValidationException(
                "invalid_quiet_hours",
                "Quiet hours start and end must differ. Use a disabled window to allow all hours.");
        }

        return new QuietHours(start, end, isEnabled: true);
    }

    /// <summary>
    /// True when <paramref name="utcNow"/> falls inside the window in the given time zone.
    /// </summary>
    /// <param name="utcNow">Always UTC - this system stores nothing else.</param>
    /// <param name="timeZone">Resolved IANA zone; the caller has already validated it.</param>
    public bool Contains(DateTime utcNow, TimeZoneInfo timeZone)
    {
        if (!IsEnabled)
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(timeZone);

        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), timeZone));

        // Wrap-around window (22:00 -> 07:00) is inside when EITHER side matches;
        // a same-day window (13:00 -> 14:00) needs BOTH.
        return Start > End
            ? local >= Start || local < End
            : local >= Start && local < End;
    }

    public override string ToString() =>
        IsEnabled
            ? string.Create(CultureInfo.InvariantCulture, $"{Start:HH\\:mm}-{End:HH\\:mm}")
            : "disabled";
}
