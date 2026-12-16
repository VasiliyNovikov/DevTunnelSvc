using Azure.Monitor.OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace DevTunnelSvc.Relay;

internal static class RelayMetrics
{
    internal const string MeterName = "DevTunnelSvc.Relay";

    internal static void Configure(WebApplicationBuilder builder)
    {
        var connection = builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"];
        if (string.IsNullOrWhiteSpace(connection)) return;

        // Request traces and logs can contain OAuth callbacks, viewer grants and tunnel names.
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(MeterName))
            .WithMetrics(metrics => Collect(metrics)
                .AddAzureMonitorMetricExporter(options => options.ConnectionString = connection));
    }

    internal static MeterProviderBuilder Collect(MeterProviderBuilder metrics) => metrics
        .AddMeter(MeterName, "System.Runtime", "Microsoft.AspNetCore.Hosting")
        .AddView("http.server.*", new MetricStreamConfiguration { TagKeys = ["http.response.status_code"] });
}
