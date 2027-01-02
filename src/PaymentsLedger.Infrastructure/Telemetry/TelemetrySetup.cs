using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace PaymentsLedger.Infrastructure.Telemetry;

public static class TelemetrySetup
{
    private const string EndpointSetting = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>
    /// Collects traces and metrics. They are sent in the background, and only if a collector is configured. When
    /// it does not answer they are dropped, so payments never wait for it.
    /// </summary>
    public static OpenTelemetryBuilder AddTelemetry(
        this IServiceCollection services, IConfiguration configuration, string serviceName)
    {
        var telemetry = services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing => tracing
                // A merchant may send its own trace context, but does not decide whether we record the payment.
                .SetSampler(new ParentBasedSampler(
                    new IdleWorkFilter(), remoteParentNotSampled: new AlwaysOnSampler()))
                .AddSource(Tracing.Source.Name)
                .AddHttpClientInstrumentation()
                .AddNpgsql())
            .WithMetrics(metrics => metrics.AddMeter(PaymentMetrics.MeterName));

        if (!string.IsNullOrWhiteSpace(configuration[EndpointSetting]))
        {
            // UseOtlpExporter would send the logs too, and they may contain anything.
            telemetry.WithTracing(tracing => tracing.AddOtlpExporter())
                .WithMetrics(metrics => metrics.AddOtlpExporter());
        }

        services.AddHostedService<CounterStart>();

        return telemetry;
    }

    /// <summary>
    /// A query without a parent comes from a service looking for work. There are several every second, and they
    /// would hide the traces of payments.
    /// </summary>
    private sealed class IdleWorkFilter : Sampler
    {
        public override SamplingResult ShouldSample(in SamplingParameters samplingParameters) =>
            new(samplingParameters.Kind != ActivityKind.Client);
    }

    private sealed class CounterStart(PaymentMetrics metrics) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            metrics.StartAtZero();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
