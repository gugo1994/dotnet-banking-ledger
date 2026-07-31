using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Banking.Persistence;

/// <summary>
/// READINESS check: can this service reach its own database?
/// </summary>
/// <remarks>
/// Registered with the tag "ready" so it appears on /health/ready and NOT on /health/live.
/// Liveness must never depend on an external system - if it did, a database blip would make the
/// orchestrator restart every pod simultaneously and turn a recoverable failure into an outage.
/// </remarks>
public sealed class PostgresHealthCheck(string connectionString) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = new NpgsqlCommand("SELECT 1", connection);
            _ = await command.ExecuteScalarAsync(cancellationToken);

            return HealthCheckResult.Healthy("PostgreSQL reachable");
        }
        catch (NpgsqlException ex)
        {
            // The exception message may contain host/user details: keep it out of the HTTP body.
            return HealthCheckResult.Unhealthy("PostgreSQL unreachable", ex);
        }
    }
}
