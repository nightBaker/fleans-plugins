using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Fleans.Plugins.CamundaExternalTask.Tests;

[TestClass]
public class PluginOneLinerTests
{
    private SqliteConnection _keepAlive = null!;
    private WebApplication? _app;

    [TestInitialize]
    public void Setup()
    {
        _keepAlive = new SqliteConnection(ConnectionString);
        _keepAlive.Open();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        _keepAlive.Dispose();
    }

    private string ConnectionString { get; } = $"DataSource=file:{Guid.NewGuid():N}?mode=memory&cache=shared";

    [TestMethod]
    public async Task One_line_serves_the_api_next_to_the_hosts_own_endpoints()
    {
        // Arrange
        var http = await StartHost();

        // Act
        var api = await http.SendAsync(FetchRequest());
        var own = await http.GetAsync("/health");

        // Assert
        Assert.AreEqual(HttpStatusCode.OK, api.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, own.StatusCode);
        Assert.AreEqual("ok", await own.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task Basic_auth_from_configuration_protects_the_api()
    {
        // Arrange
        var http = await StartHost(("CamundaExternalTasks:BasicAuth:Username", "demo"),
            ("CamundaExternalTasks:BasicAuth:Password", "s3cret"));
        var authorized = FetchRequest();
        authorized.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("demo:s3cret")));

        // Act
        var anonymous = await http.SendAsync(FetchRequest());
        var withCredentials = await http.SendAsync(authorized);

        // Assert
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, withCredentials.StatusCode);
    }

    [TestMethod]
    [DataRow("CamundaExternalTasks:Provider", "Oracle")]
    [DataRow("CamundaExternalTasks:BasicAuth:Username", "demo")]
    public void Invalid_configuration_fails_at_startup(string key, string value)
    {
        var builder = Builder((key, value));

        Assert.ThrowsExactly<InvalidOperationException>(() => builder.AddCamundaExternalTaskPlugin());
    }

    [TestMethod]
    public void Anonymous_api_with_an_engine_token_fails_at_startup()
    {
        // Arrange — the engine has authentication on, the Camunda API has none.
        var builder = Builder(("Fleans:ExternalTaskWorker:AccessToken", "token"));

        // Act & Assert
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.AddCamundaExternalTaskPlugin());
        Assert.Contains("CamundaExternalTasks:AllowAnonymous", ex.Message);
    }

    [TestMethod]
    public void Anonymous_api_with_engine_client_credentials_fails_at_startup()
    {
        // Arrange — the host gets its engine token with a client-credentials grant; the Camunda API has no auth.
        var builder = Builder(
            ("Fleans:ExternalTaskWorker:ClientCredentials:TokenEndpoint", "https://idp.example/token"),
            ("Fleans:ExternalTaskWorker:ClientCredentials:ClientId", "plugins-host"),
            ("Fleans:ExternalTaskWorker:ClientCredentials:ClientSecret", "s3cret"));

        // Act & Assert
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.AddCamundaExternalTaskPlugin());
        Assert.Contains("CamundaExternalTasks:AllowAnonymous", ex.Message);
    }

    [TestMethod]
    public async Task Anonymous_api_with_an_engine_token_provider_set_in_code_fails_at_startup()
    {
        // Arrange — no token in configuration: the host sets a token provider in code.
        var builder = Builder();
        builder.AddCamundaExternalTaskPlugin();
        builder.Services.Configure<Fleans.ExternalTasks.Sdk.ExternalTaskWorkerOptions>(
            o => o.AccessTokenProvider = _ => ValueTask.FromResult<string?>("token"));
        _app = builder.Build();

        // Act & Assert
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _app.StartAsync());
        Assert.Contains("CamundaExternalTasks:AllowAnonymous", ex.Message);
    }

    [TestMethod]
    [DataRow("CamundaExternalTasks:AllowAnonymous", "true", null, null, DisplayName = "Explicit opt-out")]
    [DataRow("CamundaExternalTasks:BasicAuth:Username", "demo", "CamundaExternalTasks:BasicAuth:Password", "s3cret",
        DisplayName = "Basic authentication")]
    public void Engine_token_with_basic_auth_or_opt_out_starts(string key, string value, string? key2, string? value2)
    {
        // Arrange
        var settings = new List<(string, string)> { ("Fleans:ExternalTaskWorker:AccessToken", "token"), (key, value) };
        if (key2 is not null)
            settings.Add((key2, value2!));
        var builder = Builder(settings.ToArray());

        // Act
        builder.AddCamundaExternalTaskPlugin();

        // Assert — no exception; the host builds.
        Assert.IsNotNull(builder.Build());
    }

    [TestMethod]
    public void Missing_connection_string_fails_at_startup()
    {
        var builder = WebApplication.CreateBuilder();

        Assert.ThrowsExactly<InvalidOperationException>(() => builder.AddCamundaExternalTaskPlugin());
    }

    private async Task<HttpClient> StartHost(params (string Key, string Value)[] settings)
    {
        var builder = Builder(settings);
        builder.AddCamundaExternalTaskPlugin();
        _app = builder.Build();
        _app.MapGet("/health", () => "ok");
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private WebApplicationBuilder Builder(params (string Key, string Value)[] settings)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["ConnectionStrings:camunda-external-tasks"] = ConnectionString;
        builder.Configuration["CamundaExternalTasks:Provider"] = "Sqlite";
        foreach (var (key, value) in settings)
            builder.Configuration[key] = value;
        builder.Services.AddSingleton(Substitute.For<IFleansEngineClient>());
        return builder;
    }

    private static HttpRequestMessage FetchRequest() =>
        new(HttpMethod.Post, "/engine-rest/external-task/fetchAndLock")
        {
            Content = JsonContent.Create(new { workerId = "w1", maxTasks = 1, topics = new[] { new { topicName = "t", lockDuration = 1000 } } })
        };
}
