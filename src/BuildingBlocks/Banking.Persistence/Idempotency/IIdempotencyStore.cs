namespace Banking.Persistence;

/// <summary>Result of reserving an idempotency key.</summary>
/// <remarks>
/// <c>readonly record struct</c>: a small immutable result, returned once per request - no reason
/// to allocate.
/// </remarks>
public readonly record struct IdempotencyOutcome(
    bool IsReplay,
    bool IsInProgress,
    int? StatusCode,
    string? ResponseBody);

/// <summary>
/// Persistence port for idempotency. Implemented per service over that service's DbContext.
/// </summary>
public interface IIdempotencyStore
{
    /// <summary>
    /// Reserves the key, or reports that it is already taken.
    /// </summary>
    /// <exception cref="Banking.SharedKernel.DomainException">
    /// The key exists with a DIFFERENT request hash - a client bug, surfaced as 409.
    /// </exception>
    Task<IdempotencyOutcome> BeginAsync(
        string endpoint, string key, string requestHash, string correlationId, CancellationToken cancellationToken);

    Task CompleteAsync(
        string endpoint, string key, int statusCode, string responseBody, Guid? resourceId, CancellationToken cancellationToken);

    Task FailAsync(
        string endpoint, string key, int statusCode, string responseBody, CancellationToken cancellationToken);
}
