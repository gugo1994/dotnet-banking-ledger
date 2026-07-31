using NotificationService.Domain.Notifications;

namespace NotificationService.Application.Sending;

/// <summary>What a provider said about one delivery attempt.</summary>
/// <remarks>
/// <c>readonly record struct</c>: a small immutable result returned once per attempt.
/// The <see cref="Kind"/> is what decides whether the notification is retried, so classifying it
/// correctly is the sender's most important job - see <see cref="INotificationSender"/>.
/// </remarks>
public readonly record struct DeliveryResult(
    bool Succeeded,
    FailureKind? Kind,
    string? FailureCode,
    string? FailureReason,
    string? ProviderMessageId)
{
    public static DeliveryResult Success(string providerMessageId) =>
        new(true, null, null, null, providerMessageId);

    /// <summary>Provider hiccup: timeout, 503, rate limit. Worth trying again.</summary>
    public static DeliveryResult Transient(string code, string reason) =>
        new(false, FailureKind.Transient, code, reason, null);

    /// <summary>Malformed address, unsubscribed recipient, blocked number. Never worth retrying.</summary>
    public static DeliveryResult Permanent(string code, string reason) =>
        new(false, FailureKind.Permanent, code, reason, null);
}

/// <summary>
/// One delivery channel.
/// </summary>
/// <remarks>
/// <para><b>Composition, not inheritance.</b> There is no <c>NotificationSenderBase</c> that
/// e-mail, SMS and push inherit from. An SMS sender is not "a kind of" e-mail sender; the three
/// share an interface and nothing else. The dispatcher holds a collection of them and picks by
/// <see cref="Channel"/>, so adding WhatsApp is a new class and a DI registration - no existing
/// file changes. That is the whole argument for preferring composition here.</para>
///
/// <para><b>Implementations must classify failures, not just report them.</b> Returning
/// <c>Transient</c> for a malformed address means the system retries a message that can never
/// succeed, burning the budget and delaying real traffic; returning <c>Permanent</c> for a
/// timeout silently drops a message the customer should have received.</para>
///
/// <para>Implementations must NOT throw for ordinary delivery failure - that is what
/// <see cref="DeliveryResult"/> is for. An exception means the sender itself is broken.</para>
/// </remarks>
public interface INotificationSender
{
    /// <summary>Which channel this sender serves. Used to route, so it must be a single flag.</summary>
    NotificationChannel Channel { get; }

    Task<DeliveryResult> SendAsync(Notification notification, CancellationToken cancellationToken);
}
