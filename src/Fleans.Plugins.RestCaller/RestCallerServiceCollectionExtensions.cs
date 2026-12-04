using Fleans.ExternalTasks.Sdk;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Fleans.Plugins.RestCaller;

/// <summary>
/// Wires the REST caller plugin into a worker process (next to <c>AddFleansExternalTaskWorker</c>).
/// Registers a typed <see cref="HttpClient"/> for <see cref="RestCallerHandler"/>
/// (per-call timeout enforced via CancellationToken so the client itself stays
/// per-message-handler-pool-managed) and announces the plugin to the catalog.
/// </summary>
public static class RestCallerServiceCollectionExtensions
{
    /// <summary>
    /// Default ceiling on the response body the REST-call plugin will buffer into
    /// workflow state; a task's <c>maxResponseBytes</c> input can only lower it. 8 MiB is large enough for typical REST envelopes while
    /// keeping a single misbehaving upstream from filling the worker heap with a
    /// multi-GB response (the BCL default is 2 GiB). Operators with legitimate
    /// large-payload use cases can raise it with their own
    /// <c>AddHttpClient&lt;RestCallerHandler&gt;(c =&gt; c.MaxResponseContentBufferSize = …)</c>
    /// call registered <b>after</b> <see cref="AddRestCallerPlugin"/> — HttpClient configure
    /// actions run in registration order, so one registered before is overwritten.
    /// </summary>
    public const long DefaultMaxResponseContentBufferSize = 8L * 1024 * 1024;

    // The package version (VersionPrefix in Directory.Build.props), so processes can pin it. Every
    // release bumps it, which also covers the engine's rule that a parameter-schema change needs a
    // new version.
    private static readonly string PluginVersion =
        typeof(RestCallerHandler).Assembly.GetName().Version!.ToString(3);

    public static IServiceCollection AddRestCallerPlugin(this IServiceCollection services)
    {
        // Typed-client; HttpClient.Timeout = InfiniteTimeSpan because per-call timeout is
        // enforced by the handler via CancellationTokenSource.CancelAfter(timeoutSec).
        // MaxResponseContentBufferSize is the worker-wide body ceiling. The handler reads it and
        // enforces min(ceiling, maxResponseBytes) itself with a bounded stream read (it sends with
        // ResponseHeadersRead, so HttpClient does not apply the cap on its own).
        // RestCaller:AllowedHosts / AllowLoopback / AllowLinkLocal / AllowPrivateNetworks.
        // A host without configuration (a bare ServiceCollection) gets the defaults.
        services.AddOptions<RestCallerOptions>().Configure<IServiceProvider>((options, sp) =>
            sp.GetService<IConfiguration>()?.GetSection(RestCallerOptions.SectionName).Bind(options));

        services.AddHttpClient<RestCallerHandler>(client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.MaxResponseContentBufferSize = DefaultMaxResponseContentBufferSize;
            })
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                // A redirect would take the request to a host the task did not name (and the
                // allow-list did not see): a 3xx is returned to the process as it is.
                AllowAutoRedirect = false,
                // The address rules, applied to what the host name resolves to.
                ConnectCallback = new RestCallerAddressGuard(sp.GetRequiredService<IOptions<RestCallerOptions>>().Value).ConnectAsync,
            });

        // After AddHttpClient: the SDK's TryAdd keeps the typed client's registration of the handler.
        services.AddExternalTaskHandler<RestCallerHandler>(
            taskType: "rest-call",
            displayName: "REST Caller",
            parameterSchema: RestCallerSchema.Default,
            variables: ExternalTaskVariables.None,
            version: PluginVersion);

        return services;
    }
}
