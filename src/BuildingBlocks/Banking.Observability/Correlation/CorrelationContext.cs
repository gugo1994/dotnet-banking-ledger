using Microsoft.AspNetCore.Http;

namespace Banking.Observability;

/// <summary>Reads the correlation id for the operation currently being handled.</summary>
public interface ICorrelationContext
{
    /// <summary>Never null: a generated value is used when the caller did not supply one.</summary>
    string CorrelationId { get; }
}

/// <summary>
/// Correlation id resolution, in priority order: inbound HTTP header, the ambient
/// <see cref="System.Diagnostics.Activity"/> trace id, then a fresh value.
/// </summary>
/// <remarks>
/// <para>The correlation id is the thread that stitches one customer action together across
/// process boundaries:</para>
/// <code>
/// HTTP request -> command -> PostgreSQL transaction -> outbox row -> Kafka header
///              -> consumer -> notification row -> audit row
/// </code>
/// <para>Without it, "why did this customer get two SMS messages" is unanswerable. The W3C trace
/// id would do the job for traces, but it is lost the moment a message sits in the outbox for a
/// second, so the id is persisted explicitly on every row that matters.</para>
/// </remarks>
public sealed class HttpCorrelationContext(IHttpContextAccessor accessor) : ICorrelationContext
{
    public const string HeaderName = "X-Correlation-Id";

    public string CorrelationId
    {
        get
        {
            var context = accessor.HttpContext;
            if (context is not null &&
                context.Items.TryGetValue(HeaderName, out var stored) &&
                stored is string existing)
            {
                return existing;
            }

            return System.Diagnostics.Activity.Current?.TraceId.ToString()
                   ?? Guid.CreateVersion7().ToString("N");
        }
    }
}

/// <summary>Fixed correlation id, used by background workers and consumers.</summary>
/// <remarks>
/// A consumer inherits the correlation id from the message it is processing, so it constructs one
/// of these per message rather than reading an HTTP header that does not exist.
/// </remarks>
public sealed class StaticCorrelationContext(string correlationId) : ICorrelationContext
{
    public string CorrelationId { get; } = correlationId;
}
