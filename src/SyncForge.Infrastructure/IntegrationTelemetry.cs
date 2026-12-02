using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace SyncForge.Infrastructure;

public static class IntegrationTelemetry
{
    private const string Name = "SyncForge.Integration";
    internal static readonly ActivitySource Activity = new(Name);
    private static readonly Meter Meter = new(Name);
    internal static readonly Histogram<double> ProcessingDuration = Meter.CreateHistogram<double>("syncforge.processing.duration", "ms");

    public static IServiceCollection AddIntegrationTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        var export = Uri.TryCreate(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"], UriKind.Absolute, out var endpoint);
        services.AddOpenTelemetry().WithTracing(tracing =>
        {
            tracing.AddSource(Name);
            if (export) tracing.AddOtlpExporter(options => options.Endpoint = endpoint!);
        }).WithMetrics(metrics =>
        {
            metrics.AddMeter(Name);
            if (export) metrics.AddOtlpExporter(options => options.Endpoint = endpoint!);
        });
        return services;
    }
}
