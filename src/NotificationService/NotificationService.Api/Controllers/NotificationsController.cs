using Banking.AspNetCore;
using Banking.Observability;
using Banking.SharedKernel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NotificationService.Api.Requests;
using NotificationService.Application.Contracts;
using NotificationService.Application.Preferences;

namespace NotificationService.Api.Controllers;

/// <summary>
/// A customer's notification history.
/// </summary>
/// <remarks>
/// Read-only by design. Notifications are FACTS about what the bank told a customer; there is no
/// endpoint to edit or delete one, for the same reason the ledger has no endpoint to edit an entry.
/// Responses carry only the masked recipient.
/// </remarks>
[ApiController]
[Route("api/v1/customers/{customerId:guid}/notifications")]
[Produces("application/json")]
[Authorize]
public sealed class NotificationsController(INotificationQueries queries) : ControllerBase
{
    /// <summary>Lists notifications for a customer, newest first, keyset-paginated.</summary>
    /// <param name="customerId">Customer whose history to read.</param>
    /// <param name="cursor">Opaque token from the previous page's <c>nextCursor</c>. Omit for page one.</param>
    /// <param name="pageSize">1-200, default 25.</param>
    /// <response code="200">A page of notifications.</response>
    /// <response code="401">No or invalid bearer token.</response>
    /// <response code="403">Caller is neither this customer nor staff.</response>
    [HttpGet]
    [Authorize(Policy = BankingPermissions.NotificationsRead)]
    [ProducesResponseType<Page<NotificationResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<Page<NotificationResponse>>> ListAsync(
        Guid customerId,
        [FromQuery] string? cursor,
        [FromQuery] int? pageSize,
        CancellationToken cancellationToken) =>
        Ok(await queries.ListAsync(
            new CustomerId(customerId), PageRequest.Create(pageSize, cursor), cancellationToken));
}

/// <summary>Notification preferences: channels, subscriptions, thresholds, quiet hours, contacts.</summary>
[ApiController]
[Route("api/v1/customers/{customerId:guid}/notification-preferences")]
[Produces("application/json")]
[Authorize]
public sealed class NotificationPreferencesController(
    IPreferencesUseCases preferences,
    ICorrelationContext correlation) : ControllerBase
{
    /// <summary>
    /// Returns the customer's preferences, creating conservative defaults on first read.
    /// </summary>
    /// <remarks>
    /// Never 404s: "you have not configured this yet" is answered with the defaults currently in
    /// force, which is what a settings screen actually needs.
    /// </remarks>
    /// <response code="200">The preferences in force.</response>
    [HttpGet]
    [Authorize(Policy = BankingPermissions.NotificationsRead)]
    [ProducesResponseType<NotificationPreferencesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<NotificationPreferencesResponse>> GetAsync(
        Guid customerId, CancellationToken cancellationToken) =>
        Ok(await preferences.GetAsync(new CustomerId(customerId), cancellationToken));

    /// <summary>
    /// Replaces the customer's preferences.
    /// </summary>
    /// <remarks>
    /// No <c>Idempotency-Key</c> is required: this endpoint moves no money and is naturally
    /// idempotent — sending the same desired state twice leaves the same state. That is exactly
    /// the distinction the ledger's financial endpoints do NOT have, which is why they require one.
    /// </remarks>
    /// <response code="200">Updated preferences.</response>
    /// <response code="400">Validation failed (bad channel, language, time zone or contact).</response>
    /// <response code="403">Caller is neither this customer nor staff.</response>
    [HttpPut]
    [Authorize(Policy = BankingPermissions.NotificationsWrite)]
    [ProducesResponseType<NotificationPreferencesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<NotificationPreferencesResponse>> UpdateAsync(
        Guid customerId,
        [FromBody] UpdatePreferencesRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await preferences.UpdateAsync(
            new UpdatePreferencesCommand(
                new CustomerId(customerId),
                request.EnabledChannels,
                request.SubscribedTypes,
                request.LowBalanceThreshold,
                request.LowBalanceCurrency,
                request.PreferredLanguage,
                request.TimeZoneId,
                request.QuietHoursEnabled,
                request.QuietHoursStart,
                request.QuietHoursEnd,
                request.EmailAddress,
                request.PhoneNumber,
                request.PushDeviceToken,
                correlation.CorrelationId),
            cancellationToken));
    }
}
