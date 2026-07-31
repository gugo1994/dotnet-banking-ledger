using Banking.SharedKernel;
using NotificationService.Domain.Exceptions;

namespace NotificationService.Domain.Notifications;

/// <summary>
/// One message, on one channel, to one customer.
/// </summary>
/// <remarks>
/// <para><b>One row per channel, not one per event.</b> An event that fans out to e-mail and push
/// creates two notifications. They succeed and fail independently: an SMS provider outage must not
/// mark the e-mail as failed, and the customer support answer to "did you tell me?" has to be
/// per-channel.</para>
///
/// <para><b>The recipient is stored twice, on purpose.</b> <see cref="Recipient"/> is the real
/// address the provider needs; <see cref="RecipientMasked"/> is the only form allowed to appear in
/// a log line, an API response, or a Kafka payload. Having both means no call site has to remember
/// to mask - the masked form is already sitting there.</para>
///
/// <para>A class, not a record: it is an entity with identity and a lifecycle, and two
/// notifications with identical text are still two different messages.</para>
/// </remarks>
public sealed class Notification : AggregateRoot<NotificationId>
{
    private Notification()
    {
        // EF Core materialisation.
        _recipient = string.Empty;
        Subject = string.Empty;
        Body = string.Empty;
        CorrelationId = string.Empty;
        TemplateKey = string.Empty;
    }

    private Notification(
        NotificationId id,
        CustomerId customerId,
        NotificationChannel channel,
        NotificationType type,
        string recipient,
        string templateKey,
        string subject,
        string body,
        Guid sourceEventId,
        string correlationId,
        DateTime nowUtc)
        : base(id)
    {
        CustomerId = customerId;
        Channel = channel;
        Type = type;
        _recipient = recipient;
        TemplateKey = templateKey;
        Subject = subject;
        Body = body;
        SourceEventId = sourceEventId;
        CorrelationId = correlationId;
        Status = NotificationStatus.Pending;
        CreatedAtUtc = nowUtc;
        NextAttemptAtUtc = nowUtc;
    }

    private string _recipient;

    public CustomerId CustomerId { get; private set; }

    public NotificationChannel Channel { get; private set; }

    public NotificationType Type { get; private set; }

    /// <summary>The real delivery address. Never logged, never published.</summary>
    public string Recipient => _recipient;

    /// <summary>The only representation permitted outside this service.</summary>
    public string RecipientMasked => Channel switch
    {
        NotificationChannel.Email => Masking.MaskEmail(_recipient),
        NotificationChannel.Sms => Masking.MaskPhone(_recipient),
        // A push token is an opaque device secret: show only enough to correlate a support call.
        NotificationChannel.Push => Masking.MaskAccountNumber(_recipient),
        _ => string.Empty,
    };

    public string TemplateKey { get; private set; }

    public string Subject { get; private set; }

    /// <summary>Rendered body. Already contains only masked account identifiers.</summary>
    public string Body { get; private set; }

    public NotificationStatus Status { get; private set; }

    /// <summary>The Kafka <c>EventId</c> that caused this. Ties a notification back to its trigger.</summary>
    public Guid SourceEventId { get; private set; }

    /// <summary>Propagated from the originating HTTP request, all the way from the ledger.</summary>
    public string CorrelationId { get; private set; }

    public int AttemptCount { get; private set; }

    public string? FailureCode { get; private set; }

    public string? FailureReason { get; private set; }

    /// <summary>Why a Skipped notification was not sent (preferences, quiet hours, no address).</summary>
    public string? SkipReason { get; private set; }

    /// <summary>Backoff gate. The retry worker only picks up rows whose time has come.</summary>
    public DateTime? NextAttemptAtUtc { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime? SentAtUtc { get; private set; }

    public DateTime? FailedAtUtc { get; private set; }

    public static Notification Create(
        CustomerId customerId,
        NotificationChannel channel,
        NotificationType type,
        string recipient,
        string templateKey,
        string subject,
        string body,
        Guid sourceEventId,
        string correlationId,
        DateTime nowUtc) =>
        new(NotificationId.New(), customerId, channel, type, recipient,
            templateKey, subject, body, sourceEventId, correlationId, nowUtc);

    /// <summary>Records a notification that was deliberately never attempted.</summary>
    public static Notification CreateSkipped(
        CustomerId customerId,
        NotificationChannel channel,
        NotificationType type,
        string skipReason,
        Guid sourceEventId,
        string correlationId,
        DateTime nowUtc)
    {
        var notification = new Notification(
            NotificationId.New(), customerId, channel, type,
            recipient: string.Empty, templateKey: "none", subject: string.Empty, body: string.Empty,
            sourceEventId, correlationId, nowUtc);

        notification.Status = NotificationStatus.Skipped;
        notification.SkipReason = skipReason;
        notification.NextAttemptAtUtc = null;
        return notification;
    }

    public void MarkSending(DateTime nowUtc)
    {
        EnsureTransition(NotificationStatus.Sending);
        Status = NotificationStatus.Sending;
        AttemptCount++;
        NextAttemptAtUtc = null;
        _ = nowUtc;
    }

    public void MarkSent(DateTime nowUtc)
    {
        EnsureTransition(NotificationStatus.Sent);
        Status = NotificationStatus.Sent;
        SentAtUtc = nowUtc;
        FailureCode = null;
        FailureReason = null;
        NextAttemptAtUtc = null;
    }

    /// <summary>
    /// Records a failed attempt and decides whether there will be another one.
    /// </summary>
    /// <remarks>
    /// <para>A <see cref="FailureKind.Permanent"/> failure goes straight to <c>Failed</c> - a
    /// malformed address will be just as malformed in thirty seconds. A transient one returns to
    /// <c>Pending</c> with an exponential backoff (2s, 4s, 8s ... capped at 5 minutes) until the
    /// budget is spent.</para>
    /// <para>Returns <c>true</c> when a retry was scheduled, so the caller knows whether to set
    /// <c>WillRetry</c> on the published <c>notification.failed</c> event.</para>
    /// </remarks>
    public bool MarkAttemptFailed(FailureKind kind, string failureCode, string reason, int maxAttempts, DateTime nowUtc)
    {
        EnsureTransitionFromSending();

        FailureCode = failureCode;
        FailureReason = Truncate(reason, 500);

        var willRetry = kind == FailureKind.Transient && AttemptCount < maxAttempts;
        if (willRetry)
        {
            Status = NotificationStatus.Pending;
            var delaySeconds = Math.Min(Math.Pow(2, AttemptCount), 300);
            NextAttemptAtUtc = nowUtc.AddSeconds(delaySeconds);
            return true;
        }

        Status = NotificationStatus.Failed;
        FailedAtUtc = nowUtc;
        NextAttemptAtUtc = null;
        return false;
    }

    private void EnsureTransitionFromSending()
    {
        if (Status != NotificationStatus.Sending)
        {
            throw new InvalidNotificationStateException(Id, Status.ToString(), "attempt-failed");
        }
    }

    private void EnsureTransition(NotificationStatus target)
    {
        var allowed = (Status, target) switch
        {
            (NotificationStatus.Pending, NotificationStatus.Sending) => true,
            (NotificationStatus.Sending, NotificationStatus.Sent) => true,
            (NotificationStatus.Sending, NotificationStatus.Failed) => true,
            (NotificationStatus.Sending, NotificationStatus.Pending) => true,
            _ => false,
        };

        if (!allowed)
        {
            throw new InvalidNotificationStateException(Id, Status.ToString(), target.ToString());
        }
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
