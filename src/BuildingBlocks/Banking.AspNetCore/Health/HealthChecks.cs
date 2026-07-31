using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Banking.AspNetCore;

/// <summary>
/// Liveness vs readiness, and why conflating them causes outages.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>/health/live</b> - "is this process wedged?". Must NOT touch the database or Kafka.
/// If liveness depended on PostgreSQL, a database blip would make Kubernetes restart every pod at
/// once, turning a recoverable dependency failure into a full outage.</item>
/// <item><b>/health/ready</b> - "should traffic be routed here?". Checks the dependencies the
/// service genuinely cannot serve without. A failing readiness probe removes the pod from the
/// load balancer but leaves it running, so it can rejoin when the dependency recovers.</item>
/// </list>
/// </remarks>
public static class HealthEndpointExtensions
{
    public const string ReadyTag = "ready";

    /// <summary>Maps /health/live and /health/ready with a compact JSON body.</summary>
    public static IEndpointRouteBuilder MapBankingHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
        {
            // No registered check is tagged "live": liveness passes as long as the process
            // can execute the pipeline at all.
            Predicate = _ => false,
        }).AllowAnonymous();

        endpoints.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(ReadyTag),
            ResponseWriter = WriteResponse,
        }).AllowAnonymous();

        return endpoints;
    }

    private static Task WriteResponse(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        var payload = new
        {
            status = report.Status.ToString(),
            durationMs = report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(e => new
            {
                name = e.Key,
                status = e.Value.Status.ToString(),
                description = e.Value.Description,
                durationMs = e.Value.Duration.TotalMilliseconds,
            }),
        };

        return context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions.Web));
    }
}
