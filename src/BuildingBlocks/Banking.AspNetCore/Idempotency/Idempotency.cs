using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Banking.Observability;
using Banking.Persistence;
using Banking.SharedKernel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Banking.AspNetCore;

/// <summary>Requires and enforces the <c>Idempotency-Key</c> header on a state-changing endpoint.</summary>
/// <remarks>
/// C#: an <see cref="Attribute"/> that is also a filter. <see cref="ServiceFilterAttribute"/>-free
/// because <see cref="TypeFilterAttribute"/> lets the filter itself be resolved from DI while the
/// attribute stays a plain marker - so <c>[Idempotent]</c> on a controller action is all the
/// author has to write.
/// </remarks>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class IdempotentAttribute() : TypeFilterAttribute(typeof(IdempotencyFilter));

/// <summary>
/// Makes a financial POST safe to retry.
/// </summary>
/// <remarks>
/// <para><b>The flow.</b> Reserve (INSERT, unique index on endpoint+key) -> run the action ->
/// store the response. A retry with the same key and the same body replays the stored response
/// byte for byte, WITHOUT touching the ledger. A retry with the same key and a different body is a
/// 409, because it means the client reused a key by mistake.</para>
///
/// <para><b>Failures are stored too.</b> If a withdrawal was rejected for insufficient funds, the
/// retry must return that same rejection. Re-evaluating it against a balance that has since been
/// topped up would turn "retry" into "second attempt", which is exactly what the header exists to
/// prevent.</para>
///
/// <para><b>Concurrent duplicates.</b> The second request sees status InProgress and receives 409
/// with <c>Retry-After</c> rather than waiting on a lock. Polling is cheap; holding a request
/// thread and a database connection open is not.</para>
/// </remarks>
public sealed class IdempotencyFilter(
    IIdempotencyStore store,
    ILogger<IdempotencyFilter> logger) : IAsyncActionFilter
{
    public const string HeaderName = "Idempotency-Key";
    private const int MaxKeyLength = 128;

    // CONTRACT WITH CONTROLLERS.
    //
    // Actions bind the header as `string?`, NOT `string`. That is deliberate: action filters run
    // AFTER model binding, so a required non-nullable parameter makes MVC reject a missing header
    // with a generic "The idempotencyKey field is required" before this filter ever runs - and the
    // explanation below, which actually tells the caller what the header is for, becomes dead code.
    //
    // With an optional binding this filter is the single owner of the rule, and an action body is
    // safe to dereference the key with `!`: OnActionExecutionAsync short-circuits and never calls
    // next() when the header is absent.

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var http = context.HttpContext;
        var key = http.Request.Headers[HeaderName].ToString();

        if (string.IsNullOrWhiteSpace(key))
        {
            context.Result = MissingKeyProblem(http);
            return;
        }

        if (key.Length > MaxKeyLength)
        {
            throw new InputValidationException(
                "idempotency_key_too_long", $"{HeaderName} must be at most {MaxKeyLength} characters.");
        }

        var endpoint = $"{http.Request.Method} {context.ActionDescriptor.AttributeRouteInfo?.Template ?? http.Request.Path}";
        var requestHash = ComputeHash(context.ActionArguments);
        var correlationId = http.Items.TryGetValue(HttpCorrelationContext.HeaderName, out var v)
            ? v as string ?? string.Empty
            : string.Empty;

        var outcome = await store.BeginAsync(endpoint, key, requestHash, correlationId, http.RequestAborted);

        if (outcome.IsInProgress)
        {
            http.Response.Headers.RetryAfter = "1";
            context.Result = new ObjectResult(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "Request in progress",
                Detail = "An identical request with this Idempotency-Key is still being processed.",
                Extensions = { ["errorCode"] = "idempotent_request_in_progress", ["correlationId"] = correlationId },
            })
            { StatusCode = StatusCodes.Status409Conflict };
            return;
        }

        if (outcome.IsReplay)
        {
            BankingTelemetry.IdempotentReplays.Add(1, new KeyValuePair<string, object?>("endpoint", endpoint));
            logger.LogInformation("Replaying stored response for {Endpoint} key {Key}", endpoint, key);

            http.Response.Headers["Idempotency-Replayed"] = "true";
            context.Result = new ContentResult
            {
                Content = outcome.ResponseBody,
                ContentType = "application/json",
                StatusCode = outcome.StatusCode ?? StatusCodes.Status200OK,
            };
            return;
        }

        var executed = await next();

        var statusCode = ResolveStatusCode(executed);
        var body = SerialiseResult(executed);

        if (executed.Exception is not null && !executed.ExceptionHandled)
        {
            // The exception middleware will produce the ProblemDetails. Record the failure so a
            // retry returns the same outcome instead of re-running the operation.
            var failureStatus = executed.Exception is DomainException
                ? StatusCodes.Status422UnprocessableEntity
                : StatusCodes.Status500InternalServerError;

            await store.FailAsync(endpoint, key, failureStatus,
                JsonSerializer.Serialize(new { error = executed.Exception.Message }), http.RequestAborted);
            return;
        }

        var resourceId = TryExtractResourceId(executed);
        await store.CompleteAsync(endpoint, key, statusCode, body, resourceId, http.RequestAborted);
    }

    private static ObjectResult MissingKeyProblem(HttpContext http) =>
        new(new ProblemDetails
        {
            Status = StatusCodes.Status400BadRequest,
            Title = "Missing Idempotency-Key",
            Detail = $"State-changing financial endpoints require an '{HeaderName}' header " +
                     "containing a client-generated unique value (a UUID is ideal).",
            Extensions = { ["errorCode"] = "missing_idempotency_key" },
        })
        { StatusCode = StatusCodes.Status400BadRequest };

    /// <summary>
    /// Hashes the bound action arguments rather than the raw body, so formatting differences
    /// (whitespace, property order) do not make an identical request look different.
    /// </summary>
    private static string ComputeHash(IDictionary<string, object?> actionArguments)
    {
        var builder = new StringBuilder();

        // Ordered so that argument order can never change the hash.
        foreach (var (name, value) in actionArguments.OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            if (value is null)
            {
                builder.Append(name).Append("=null;");
                continue;
            }

            // MVC binds ambient parameters into ActionArguments too. A CancellationToken is not
            // part of the request's identity and is not serialisable (it exposes a native
            // WaitHandle), so ambient types are skipped rather than hashed.
            if (IsAmbient(value))
            {
                continue;
            }

            builder.Append(name).Append('=').Append(JsonSerializer.Serialize(value, JsonOptions.Web)).Append(';');
        }

        return IdempotencyHash.Compute(builder.ToString());
    }

    /// <summary>Framework-supplied arguments that describe the call, not the request.</summary>
    private static bool IsAmbient(object value) =>
        value is CancellationToken or HttpContext or ClaimsPrincipal;

    private static int ResolveStatusCode(ActionExecutedContext executed) => executed.Result switch
    {
        ObjectResult o when o.StatusCode.HasValue => o.StatusCode.Value,
        StatusCodeResult s => s.StatusCode,
        CreatedAtActionResult => StatusCodes.Status201Created,
        _ => StatusCodes.Status200OK,
    };

    private static string SerialiseResult(ActionExecutedContext executed) => executed.Result switch
    {
        ObjectResult { Value: not null } o => JsonSerializer.Serialize(o.Value, JsonOptions.Web),
        _ => "null",
    };

    /// <summary>Best-effort extraction of an "id"-ish property, purely for traceability.</summary>
    private static Guid? TryExtractResourceId(ActionExecutedContext executed)
    {
        if (executed.Result is not ObjectResult { Value: { } value })
        {
            return null;
        }

        foreach (var property in value.GetType().GetProperties())
        {
            if (property.Name.EndsWith("Id", StringComparison.Ordinal) &&
                property.GetValue(value) is { } raw &&
                Guid.TryParse(raw.ToString(), CultureInfo.InvariantCulture, out var id))
            {
                return id;
            }
        }

        return null;
    }
}

/// <summary>SHA-256 of the canonical request. Extracted so tests can compute the same value.</summary>
public static class IdempotencyHash
{
    public static string Compute(string canonicalRequest) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(canonicalRequest)));
}

internal static class JsonOptions
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}
