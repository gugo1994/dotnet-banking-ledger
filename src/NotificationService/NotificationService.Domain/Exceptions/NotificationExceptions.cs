using Banking.SharedKernel;

namespace NotificationService.Domain.Exceptions;

/// <summary>
/// All derive from a CATEGORY in Banking.SharedKernel, so <c>Banking.AspNetCore</c>'s
/// ProblemDetails handler maps them to a status code without ever knowing these types exist.
/// </summary>
public sealed class NotificationNotFoundException : NotFoundException
{
    public NotificationNotFoundException(NotificationId notificationId)
        : base("notification_not_found", $"Notification {notificationId} was not found.")
        => WithDetail("notificationId", notificationId.ToString());
}

public sealed class PreferencesNotFoundException : NotFoundException
{
    public PreferencesNotFoundException(CustomerId customerId)
        : base("preferences_not_found", $"No notification preferences exist for customer {customerId}.")
        => WithDetail("customerId", customerId.ToString());
}

public sealed class InvalidNotificationStateException : ConflictException
{
    public InvalidNotificationStateException(NotificationId id, string from, string to)
        : base("invalid_notification_state", $"Notification {id} cannot move from {from} to {to}.")
    {
        WithDetail("notificationId", id.ToString());
        WithDetail("from", from);
        WithDetail("to", to);
    }
}
