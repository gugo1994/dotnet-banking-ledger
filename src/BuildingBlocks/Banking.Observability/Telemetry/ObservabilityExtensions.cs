using Banking.SharedKernel;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Banking.Observability;

/// <summary>
/// One call wires traces, metrics and structured logs for a service.
/// </summary>
/// <remarks>
/// <para>All three signals go out over OTLP to a collector, which fans them out (Jaeger for
/// traces, Prometheus for metrics). The application never knows which backend is behind it -
/// that is the entire point of OTLP, and it is why there is no Serilog/Jaeger/Prometheus SDK
/// referenced here.</para>
/// <para>Exporting is a no-op when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is unset, so tests and
/// <c>dotnet run</c> work without any collector running.</para>
/// </remarks>
public static class ObservabilityExtensions
{
    public static IServiceCollection AddBankingObservability(
        this IServiceCollection services,
        IConfiguration configuration,
        string serviceName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddHttpContextAccessor();
        services.AddScoped<ICorrelationContext, HttpCorrelationContext>();

        var otlpEndpoint = configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        var exportEnabled = !string.IsNullOrWhiteSpace(otlpEndpoint);

        var resource = ResourceBuilder.CreateDefault()
            .AddService(serviceName, serviceVersion: "1.0.0", serviceInstanceId: Environment.MachineName)
            .AddAttributes([new KeyValuePair<string, object>("deployment.environment",
                configuration["ASPNETCORE_ENVIRONMENT"] ?? "Development")]);

        services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(serviceName, serviceVersion: "1.0.0"))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(BankingTelemetry.ActivitySourceName)
                    .AddSource("Npgsql")
                    .AddAspNetCoreInstrumentation(o =>
                    {
                        o.RecordException = true;
                        // Health probes fire every few seconds and would dominate the trace budget.
                        o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health");
                    })
                    .AddHttpClientInstrumentation();

                if (exportEnabled)
                {
                    tracing.AddOtlpExporter();
                }
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(BankingTelemetry.MeterName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();

                if (exportEnabled)
                {
                    metrics.AddOtlpExporter();
                }
            });

        services.AddLogging(logging =>
        {
            logging.ClearProviders();
            logging.AddSimpleConsole(o =>
            {
                o.SingleLine = false;
                o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
                o.UseUtcTimestamp = true;
            });

            logging.AddOpenTelemetry(o =>
            {
                o.SetResourceBuilder(resource);
                o.IncludeFormattedMessage = true;
                o.IncludeScopes = true;         // carries the correlation-id scope into every record
                o.ParseStateValues = true;
                if (exportEnabled)
                {
                    o.AddOtlpExporter();
                }
            });
        });

        return services;
    }
}
