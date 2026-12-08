using Fleans.ExternalTasks.Sdk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Fleans.Plugins.CamundaExternalTask;

public static class CamundaExternalTaskPluginExtensions
{
    /// <summary>
    /// Adds the whole Camunda external-task plugin to a worker process in one call, configured from
    /// <paramref name="builder"/>'s configuration:
    /// <list type="bullet">
    /// <item><c>ConnectionStrings:camunda-external-tasks</c> (required) and
    /// <c>CamundaExternalTasks:Provider</c> = <c>Postgres</c> (default) | <c>Sqlite</c> — the external-task table;</item>
    /// <item><c>CamundaExternalTasks:Incidents</c> — see <see cref="CamundaExternalTaskOptions.Incidents"/>;</item>
    /// <item><c>CamundaExternalTasks:BasicAuth:Username</c> / <c>:Password</c> — both or neither;</item>
    /// <item><c>CamundaExternalTasks:AllowAnonymous</c> — <c>true</c> serves the API without basic
    /// authentication even though the engine has authentication on (see below).</item>
    /// </list>
    /// With <c>Fleans:ExternalTaskWorker:AccessToken</c> or <c>:ClientCredentials</c> set (or a token or token provider set in
    /// code on <see cref="ExternalTaskWorkerOptions"/>), the plugin reports to the engine with
    /// that token's rights, so an anonymous <c>/engine-rest</c> would hand them to anyone who reaches
    /// the port: startup fails unless basic authentication or <c>AllowAnonymous</c> is configured.
    /// The <c>/engine-rest</c> API is mapped when the host's pipeline is built. Hosts that need more
    /// control use <see cref="CamundaExternalTaskServiceCollectionExtensions.AddCamundaExternalTasks"/>
    /// and <see cref="CamundaExternalTaskEndpoints.MapCamundaExternalTaskApi"/> directly.
    /// </summary>
    public static IHostApplicationBuilder AddCamundaExternalTaskPlugin(this IHostApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var connectionString = configuration.GetConnectionString("camunda-external-tasks")
            ?? throw new InvalidOperationException("ConnectionStrings:camunda-external-tasks is required.");
        var provider = configuration["CamundaExternalTasks:Provider"] ?? "Postgres";
        Action<DbContextOptionsBuilder> configureDb =
            provider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase) ? o => o.UseSqlite(connectionString)
            : provider.Equals("Postgres", StringComparison.OrdinalIgnoreCase) ? o => o.UseNpgsql(connectionString)
            : throw new InvalidOperationException(
                $"CamundaExternalTasks:Provider must be 'Postgres' or 'Sqlite' (got '{provider}').");

        var username = configuration["CamundaExternalTasks:BasicAuth:Username"];
        var password = configuration["CamundaExternalTasks:BasicAuth:Password"];
        if (string.IsNullOrEmpty(username) != string.IsNullOrEmpty(password))
            throw new InvalidOperationException(
                "Set both CamundaExternalTasks:BasicAuth:Username and CamundaExternalTasks:BasicAuth:Password, or neither.");

        var allowAnonymous = string.Equals(
            configuration["CamundaExternalTasks:AllowAnonymous"], "true", StringComparison.OrdinalIgnoreCase);
        var anonymous = string.IsNullOrEmpty(username) && !allowAnonymous;
        if (anonymous && (!string.IsNullOrEmpty(configuration["Fleans:ExternalTaskWorker:AccessToken"])
            || configuration.GetSection("Fleans:ExternalTaskWorker:ClientCredentials").Exists()))
            throw new InvalidOperationException(AnonymousWithEngineToken);

        builder.Services.AddCamundaExternalTasks(configureDb,
            o => o.Incidents = configuration.GetValue("CamundaExternalTasks:Incidents", false));
        builder.Services.AddSingleton<IStartupFilter>(new ApiStartupFilter(username, password, anonymous));
        return builder;
    }

    private const string AnonymousWithEngineToken =
        "The Camunda external-task API would be anonymous while the plugin reports to the engine with " +
        "Fleans:ExternalTaskWorker:AccessToken or :ClientCredentials: anyone who reaches /engine-rest could read task variables " +
        "and complete tasks with that token's rights. Set CamundaExternalTasks:BasicAuth:Username and " +
        ":Password, or CamundaExternalTasks:AllowAnonymous=true when another layer authenticates callers.";

    // Maps the API after the host's own pipeline, so a request the host doesn't handle falls
    // through to it.
    private sealed class ApiStartupFilter(string? username, string? password, bool anonymous) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            // The token can also be set in code (AccessToken or AccessTokenProvider), which the
            // configuration check at registration cannot see: look at the options the worker uses.
            var worker = app.ApplicationServices.GetService<IOptions<ExternalTaskWorkerOptions>>()?.Value;
            if (anonymous && (!string.IsNullOrEmpty(worker?.AccessToken) || worker?.AccessTokenProvider is not null))
                throw new InvalidOperationException(AnonymousWithEngineToken);

            next(app);
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                var api = endpoints.MapCamundaExternalTaskApi();
                if (!string.IsNullOrEmpty(username))
                    api.RequireBasicAuthentication(username, password!);
            });
        };
    }
}
