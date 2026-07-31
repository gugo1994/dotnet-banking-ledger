using System.Diagnostics;
using Banking.Observability;
using Banking.SharedKernel;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Banking.AspNetCore;

/// <summary>
/// Turns every unhandled exception into an RFC 9457 <c>application/problem+json</c> response.
/// </summary>
/// <remarks>
/// <para>C#: <see cref="IExceptionHandler"/> is the modern replacement for a hand-written
/// try/catch middleware. Registered with <c>AddExceptionHandler</c> + <c>UseExceptionHandler</c>,
/// it participates in DI properly and returning <c>true</c> means "handled, stop here".</para>
///
/// <para><b>Mapping is by exception CATEGORY, not by concrete type.</b> This class has never heard
/// of <c>InsufficientFundsException</c>; it only knows the five abstract categories in the shared
/// kernel. New domain errors therefore need no change here - dependency inversion applied to the
/// error path.</para>
///
/// <para><b>What is deliberately NOT in the response.</b> No stack trace, no SQL, no exception type
/// for unexpected errors. An attacker who can make your API leak "duplicate key value violates
/// unique constraint ux_accounts_number" has just learned your schema. Outside Development the
/// unknown-error branch returns a fixed, boring message; the real detail goes to the log,
/// correlated by the same id the caller receives.</para>
/// </remarks>
public sealed class ProblemDetailsExceptionHandler(
    IHostEnvironment environment,
    ILogger<ProblemDetailsExceptionHandler> logger) : IExceptionHandler
{
    private const string ProblemTypeBase = "https://banking.local/problems/";

    /// <summary>499 "client closed request" - nginx's convention, absent from <see cref="StatusCodes"/>.</summary>
    private const int ClientClosedRequest = 499;

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var correlationId = httpContext.Items.TryGetValue(HttpCorrelationContext.HeaderName, out var value)
            ? value as string ?? "unknown"
            : "unknown";

        var problem = Map(exception, correlationId);

        problem.Extensions["correlationId"] = correlationId;
        problem.Extensions["traceId"] = Activity.Current?.TraceId.ToString() ?? httpContext.TraceIdentifier;
        problem.Instance = httpContext.Request.Path;

        if (exception is DomainException domain)
        {
            // Business failures are expected traffic, not incidents: log at Warning so the
            // error-rate alert is not permanently red because customers mistype amounts.
            logger.LogWarning(exception,
                "Domain error {ErrorCode} on {Method} {Path} (correlation {CorrelationId})",
                domain.ErrorCode, httpContext.Request.Method, httpContext.Request.Path, correlationId);
        }
        else
        {
            logger.LogError(exception,
                "Unhandled exception on {Method} {Path} (correlation {CorrelationId})",
                httpContext.Request.Method, httpContext.Request.Path, correlationId);
        }

        httpContext.Response.StatusCode = problem.Status ?? StatusCodes.Status500InternalServerError;
        httpContext.Response.ContentType = "application/problem+json";
        await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);
        return true;
    }

    private ProblemDetails Map(Exception exception, string correlationId)
    {
        // C#: a switch EXPRESSION with type patterns. Terser than a chain of `is` checks and the
        // compiler warns if a case can never be reached.
        return exception switch
        {
            NotFoundException e => Problem(StatusCodes.Status404NotFound, "Resource not found", e),
            ConflictException e => Problem(StatusCodes.Status409Conflict, "Conflict", e),
            BusinessRuleViolationException e => Problem(StatusCodes.Status422UnprocessableEntity, "Business rule violated", e),
            ForbiddenOperationException e => Problem(StatusCodes.Status403Forbidden, "Operation not permitted", e),
            InputValidationException e => Problem(StatusCodes.Status400BadRequest, "Invalid request", e),
            DomainException e => Problem(StatusCodes.Status400BadRequest, "Request rejected", e),

            // A cancelled request is the client hanging up, not a server fault.
            OperationCanceledException => new ProblemDetails
            {
                Status = ClientClosedRequest,
                Title = "Request cancelled",
                Type = ProblemTypeBase + "request-cancelled",
            },

            TimeoutException => new ProblemDetails
            {
                Status = StatusCodes.Status504GatewayTimeout,
                Title = "Upstream timeout",
                Detail = "A dependency did not respond in time. The request may safely be retried.",
                Type = ProblemTypeBase + "timeout",
            },

            _ => new ProblemDetails
            {
                Status = StatusCodes.Status500InternalServerError,
                Title = "Internal server error",
                Detail = environment.IsDevelopment()
                    ? exception.ToString()
                    : $"An unexpected error occurred. Quote correlation id {correlationId} to support.",
                Type = ProblemTypeBase + "internal-error",
            },
        };
    }

    private static ProblemDetails Problem(int status, string title, DomainException exception)
    {
        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = exception.Message,
            Type = ProblemTypeBase + exception.ErrorCode.Replace('_', '-'),
        };

        problem.Extensions["errorCode"] = exception.ErrorCode;

        // Details are curated per-exception and already masked - see the exception definitions.
        foreach (var (key, value) in exception.Details)
        {
            problem.Extensions[key] = value;
        }

        return problem;
    }
}
