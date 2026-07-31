using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NotificationService.Application.Sending;
using NotificationService.Domain.Notifications;

namespace NotificationService.Infrastructure.Senders;

/// <summary>Knobs for the simulated providers. Bound from the "Notifications:Simulator" section.</summary>
public sealed class SimulatorOptions
{
    public const string SectionName = "Notifications:Simulator";

    /// <summary>Artificial provider latency, so the async paths are actually exercised.</summary>
    public int LatencyMilliseconds { get; set; } = 15;

    /// <summary>Probability (0.0-1.0) of an injected transient failure. 0 keeps demos deterministic.</summary>
    public double TransientFailureRate { get; set; }

    /// <summary>Writes each simulated delivery to this directory when set. Useful for demos.</summary>
    public string? OutputDirectory { get; set; }
}

/// <summary>
/// Shared plumbing for the simulated providers.
/// </summary>
/// <remarks>
/// <para><b>This is the one place an abstract base class is justified.</b> The three senders have a
/// genuine "is-a simulated provider" relationship: they share latency simulation, the deterministic
/// failure hooks and the structured delivery log, and differ only in how they validate an address
/// and what they call the thing they sent. Everything the OUTSIDE world sees is still the
/// <see cref="INotificationSender"/> interface, so the composition story is unaffected — the
/// dispatcher holds a collection of the interface and never knows this base exists.</para>
///
/// <para><b>Deterministic failure triggers.</b> Rather than only a random failure rate (untestable),
/// a recipient containing <c>transient-fail</c> or <c>permanent-fail</c> forces that outcome. That
/// is what lets the integration tests assert retry-versus-give-up behaviour without waiting for a
/// coin flip.</para>
/// </remarks>
public abstract partial class SimulatedSenderBase(
    IOptions<SimulatorOptions> options,
    ILogger logger) : INotificationSender
{
    protected SimulatorOptions Options { get; } = options.Value;

    public abstract NotificationChannel Channel { get; }

    /// <summary>Channel-specific address validation. A bad address is a PERMANENT failure.</summary>
    protected abstract bool IsValidRecipient(string recipient);

    public async Task<DeliveryResult> SendAsync(Notification notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var recipient = notification.Recipient;

        // 1. Validation first: never spend a network call on an address that cannot work.
        if (string.IsNullOrWhiteSpace(recipient) || !IsValidRecipient(recipient))
        {
            return DeliveryResult.Permanent(
                "invalid_recipient",
                $"'{notification.RecipientMasked}' is not a valid {Channel} address.");
        }

        // 2. Deterministic hooks, so tests can force either failure kind.
        if (recipient.Contains("permanent-fail", StringComparison.OrdinalIgnoreCase))
        {
            return DeliveryResult.Permanent("provider_rejected", "Simulated permanent provider rejection.");
        }

        if (recipient.Contains("transient-fail", StringComparison.OrdinalIgnoreCase))
        {
            return DeliveryResult.Transient("provider_unavailable", "Simulated transient provider outage.");
        }

        await Task.Delay(Options.LatencyMilliseconds, cancellationToken);

        // 3. Optional randomised chaos, off by default.
        if (Options.TransientFailureRate > 0 && Random.Shared.NextDouble() < Options.TransientFailureRate)
        {
            return DeliveryResult.Transient("provider_timeout", "Simulated random provider timeout.");
        }

        var providerMessageId = $"{Channel.ToString().ToLowerInvariant()}-{Guid.CreateVersion7():N}";

        // The delivery log carries the MASKED recipient only. A simulated provider is still a
        // place a real address could leak into a log aggregator.
        logger.LogInformation(
            "[SIMULATED {Channel}] to={Recipient} subject=\"{Subject}\" providerMessageId={ProviderMessageId} bodyLength={Length}",
            Channel, notification.RecipientMasked, notification.Subject, providerMessageId, notification.Body.Length);

        await WriteTranscriptAsync(notification, providerMessageId, cancellationToken);
        return DeliveryResult.Success(providerMessageId);
    }

    /// <summary>Optionally writes a human-readable transcript so a demo can show real output.</summary>
    private async Task WriteTranscriptAsync(
        Notification notification, string providerMessageId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(Options.OutputDirectory))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Options.OutputDirectory);
            var path = Path.Combine(
                Options.OutputDirectory,
                $"{notification.CreatedAtUtc:yyyyMMddHHmmssfff}-{Channel}-{notification.Id.Value:N}.txt");

            var transcript = string.Create(CultureInfo.InvariantCulture, $"""
                channel:    {Channel}
                to:         {notification.RecipientMasked}
                type:       {notification.Type}
                template:   {notification.TemplateKey}
                subject:    {notification.Subject}
                messageId:  {providerMessageId}
                correlation:{notification.CorrelationId}

                {notification.Body}
                """);

            await File.WriteAllTextAsync(path, transcript, cancellationToken);
        }
#pragma warning disable CA1031 // A transcript is a convenience; never fail a delivery over it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogWarning(ex, "Could not write simulated delivery transcript");
        }
    }
}

/// <summary>Simulated e-mail provider (stands in for SES/SendGrid/Postmark).</summary>
public sealed partial class SimulatedEmailSender(
    IOptions<SimulatorOptions> options,
    ILogger<SimulatedEmailSender> logger) : SimulatedSenderBase(options, logger)
{
    public override NotificationChannel Channel => NotificationChannel.Email;

    protected override bool IsValidRecipient(string recipient) => EmailPattern().IsMatch(recipient);

    // Deliberately permissive: full RFC 5322 validation rejects addresses that work in practice.
    // The provider is the real authority; this only catches obvious garbage.
    [GeneratedRegex(@"^[^@\s]+@[^@\s.]+(\.[^@\s.]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();
}

/// <summary>Simulated SMS provider (stands in for Twilio/Vonage).</summary>
public sealed partial class SimulatedSmsSender(
    IOptions<SimulatorOptions> options,
    ILogger<SimulatedSmsSender> logger) : SimulatedSenderBase(options, logger)
{
    public override NotificationChannel Channel => NotificationChannel.Sms;

    // E.164: leading +, country code, 7-15 digits total. Anything else is permanently undeliverable.
    protected override bool IsValidRecipient(string recipient) => PhonePattern().IsMatch(recipient);

    [GeneratedRegex(@"^\+[1-9]\d{6,14}$", RegexOptions.CultureInvariant)]
    private static partial Regex PhonePattern();
}

/// <summary>Simulated push provider (stands in for APNs/FCM).</summary>
public sealed class SimulatedPushSender(
    IOptions<SimulatorOptions> options,
    ILogger<SimulatedPushSender> logger) : SimulatedSenderBase(options, logger)
{
    public override NotificationChannel Channel => NotificationChannel.Push;

    // Device tokens are opaque; only length and charset can be checked locally.
    protected override bool IsValidRecipient(string recipient) =>
        recipient.Length >= 16 && recipient.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':');
}
