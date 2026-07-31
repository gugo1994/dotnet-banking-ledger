using Confluent.Kafka;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Banking.Kafka;

/// <summary>Readiness check that the broker is reachable and its metadata is readable.</summary>
public sealed class KafkaHealthCheck(IOptions<KafkaOptions> options) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var config = options.Value;
        if (!config.Enabled)
        {
            return Task.FromResult(HealthCheckResult.Healthy("Kafka disabled by configuration"));
        }

        try
        {
            using var admin = new AdminClientBuilder(
                new AdminClientConfig
                {
                    BootstrapServers = config.BootstrapServers,
                    ClientId = $"{config.ClientId}-health",
                }).Build();

            var metadata = admin.GetMetadata(TimeSpan.FromSeconds(5));
            return Task.FromResult(metadata.Brokers.Count > 0
                ? HealthCheckResult.Healthy($"Kafka reachable ({metadata.Brokers.Count} broker(s))")
                : HealthCheckResult.Unhealthy("Kafka returned no brokers"));
        }
        catch (KafkaException ex)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("Kafka unreachable", ex));
        }
    }
}
