using System.Security.Cryptography;
using System.Text;

namespace Banking.Persistence;

/// <summary>
/// The stored outcome of a state-changing request, keyed by its <c>Idempotency-Key</c> header.
/// </summary>
/// <remarks>
/// <para><b>Why the client must supply the key.</b> Only the client knows whether a retry is "the
/// same payment again" or "a second identical payment". A customer who really does want to send
/// 50 EUR twice sends two different keys. The server cannot infer that from the body.</para>
///
/// <para><b>Why the request hash is stored too.</b> Reusing one key for a DIFFERENT body is a
/// client bug (or an attack) and must be a hard 409, not a silent replay of the wrong response.
/// Comparing a SHA-256 of the canonical request body catches it without storing the body itself.</para>
///
/// <para><b>What makes it correct under concurrency:</b> a UNIQUE index on
/// <c>(Endpoint, IdempotencyKey)</c>. Two simultaneous identical requests both try to INSERT;
/// PostgreSQL lets exactly one win and the loser gets a unique-violation, which the handler turns
/// into "wait for the winner and return its response". Checking-then-inserting in application code
/// would leave a race window between the check and the insert.</para>
/// </remarks>
public sealed class IdempotencyRecord
{
    private IdempotencyRecord()
    {
        IdempotencyKey = string.Empty;
        Endpoint = string.Empty;
        RequestHash = string.Empty;
        CorrelationId = string.Empty;
    }

    public IdempotencyRecord(
        string idempotencyKey,
        string endpoint,
        string requestHash,
        string correlationId,
        DateTime nowUtc,
        TimeSpan retention)
    {
        Id = Guid.CreateVersion7();
        IdempotencyKey = idempotencyKey;
        Endpoint = endpoint;
        RequestHash = requestHash;
        CorrelationId = correlationId;
        CreatedAtUtc = nowUtc;
        ExpiresAtUtc = nowUtc.Add(retention);
        Status = IdempotencyStatus.InProgress;
    }

    public Guid Id { get; private set; }

    public string IdempotencyKey { get; private set; }

    /// <summary>
    /// Logical endpoint, e.g. "POST /api/v1/accounts/{accountId}/withdrawals".
    /// Part of the uniqueness key so the same UUID may safely be reused on a different endpoint.
    /// </summary>
    public string Endpoint { get; private set; }

    /// <summary>SHA-256 of the canonical request body.</summary>
    public string RequestHash { get; private set; }

    public string CorrelationId { get; private set; }

    public IdempotencyStatus Status { get; private set; }

    /// <summary>HTTP status of the stored response.</summary>
    public int? ResponseStatusCode { get; private set; }

    /// <summary>The exact body returned the first time, replayed verbatim on a duplicate.</summary>
    public string? ResponseBody { get; private set; }

    /// <summary>Set for financial endpoints so a replay can be tied back to the transaction.</summary>
    public Guid? ResourceId { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime? CompletedAtUtc { get; private set; }

    /// <summary>Retention horizon. A cleanup job deletes expired rows (24h by default).</summary>
    public DateTime ExpiresAtUtc { get; private set; }

    public void Complete(int statusCode, string responseBody, Guid? resourceId, DateTime nowUtc)
    {
        Status = IdempotencyStatus.Completed;
        ResponseStatusCode = statusCode;
        ResponseBody = responseBody;
        ResourceId = resourceId;
        CompletedAtUtc = nowUtc;
    }

    /// <summary>
    /// Marks a failed attempt. Business failures ARE recorded and replayed: if a withdrawal was
    /// rejected for insufficient funds, retrying with the same key must return the same rejection,
    /// not re-evaluate it against a balance that has since changed.
    /// </summary>
    public void Fail(int statusCode, string responseBody, DateTime nowUtc)
    {
        Status = IdempotencyStatus.Failed;
        ResponseStatusCode = statusCode;
        ResponseBody = responseBody;
        CompletedAtUtc = nowUtc;
    }

    /// <summary>SHA-256, hex, lowercase. Stable across processes - unlike string.GetHashCode().</summary>
    public static string ComputeRequestHash(string canonicalRequest) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)));
}

public enum IdempotencyStatus
{
    /// <summary>Reserved by a request that has not finished yet. A concurrent duplicate waits.</summary>
    InProgress = 0,
    Completed = 1,
    Failed = 2,
}
