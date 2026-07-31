using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Banking.Observability;

/// <summary>
/// Accepts or mints a correlation id, puts it in the log scope, echoes it back on the response.
/// </summary>
/// <remarks>
/// <para>C# note: this is the classic middleware shape - a class whose constructor takes the
/// <c>RequestDelegate</c> "next" and whose <c>InvokeAsync</c> decides whether to call it. It is
/// resolved once at startup, so injected services must be singletons; per-request dependencies
/// arrive as extra <c>InvokeAsync</c> parameters instead.</para>
/// <para><c>BeginScope</c> matters: with a structured logging provider every log line written
/// downstream carries CorrelationId automatically, without one line of plumbing in the handlers.</para>
/// </remarks>
public sealed class CorrelationMiddleware(RequestDelegate next, ILogger<CorrelationMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var correlationId = ResolveCorrelationId(context);
        context.Items[HttpCorrelationContext.HeaderName] = correlationId;

        // Echo before the response starts: OnStarting fires just before headers are flushed,
        // which is the only safe point to add a header when the pipeline may write early.
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HttpCorrelationContext.HeaderName] = correlationId;
            return Task.CompletedTask;
        });

        using (logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = correlationId,
            ["TraceId"] = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? string.Empty,
        }))
        {
            System.Diagnostics.Activity.Current?.SetTag("banking.correlation_id", correlationId);
            await next(context);
        }
    }

    private static string ResolveCorrelationId(HttpContext context)
    {
        var header = context.Request.Headers[HttpCorrelationContext.HeaderName].ToString();

        // Bound the length and charset: this value ends up in logs, headers and Kafka. An
        // unbounded client-controlled string there is a log-injection vector.
        if (!string.IsNullOrWhiteSpace(header) && header.Length <= 128 && IsSafe(header))
        {
            return header;
        }

        return System.Diagnostics.Activity.Current?.TraceId.ToString()
               ?? Guid.CreateVersion7().ToString("N");
    }

    private static bool IsSafe(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':'))
            {
                return false;
            }
        }

        return true;
    }
}

public static class CorrelationMiddlewareExtensions
{
    public static IApplicationBuilder UseCorrelationId(this IApplicationBuilder app) =>
        app is null ? throw new ArgumentNullException(nameof(app)) : app.UseMiddleware<CorrelationMiddleware>();
}
