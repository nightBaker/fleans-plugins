using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Fleans.Plugins.Host;

/// <summary>
/// OpenTelemetry for the host: traces of every task the plugins run (the SDK's
/// <c>fleans.task.execute</c> span, tagged with the process, its version and the task type, a child
/// of the engine's <c>fleans.task.dispatch</c> span — nightBaker/fleans#1072), the HTTP calls the
/// plugins make under it, and ASP.NET Core / HttpClient / runtime metrics. Exported over OTLP only
/// when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set; the standard <c>OTEL_*</c> variables apply.
/// </summary>
public static class Telemetry
{
    /// <summary><c>ExternalTaskDiagnostics.ActivitySourceName</c> in Fleans.ExternalTasks.Sdk.</summary>
    public const string ExternalTasksSource = "Fleans.ExternalTasks";

    public const string DefaultServiceName = "fleans-plugins";

    public static WebApplicationBuilder AddPluginsTelemetry(this WebApplicationBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
            return builder;

        var otel = builder.Services.AddOpenTelemetry();
        if (string.IsNullOrWhiteSpace(builder.Configuration["OTEL_SERVICE_NAME"]))
            otel.ConfigureResource(resource => resource.AddService(DefaultServiceName));

        otel.WithTracing(tracing => tracing
                .AddSource(ExternalTasksSource)
                .AddAspNetCoreInstrumentation(o => o.Filter = context => context.Request.Path != "/health")
                // The worker's own gRPC calls to the engine (the hours-long Subscribe stream, the
                // outcome reports) are protocol plumbing, not calls a plugin makes.
                .AddHttpClientInstrumentation(o => o.FilterHttpRequestMessage = request => !IsGrpc(request)))
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation())
            .UseOtlpExporter();
        return builder;
    }

    internal static bool IsGrpc(HttpRequestMessage request) =>
        request.Content?.Headers.ContentType?.MediaType?.StartsWith("application/grpc", StringComparison.Ordinal) == true;
}
