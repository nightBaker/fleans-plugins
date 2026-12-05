using System.Dynamic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Fleans.ExternalTasks.Sdk;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Fleans.Plugins.RestCaller.Tests;

/// <summary>
/// Which targets the worker lets a process call (<see cref="RestCallerOptions"/>), through the
/// handler as <c>AddRestCallerPlugin</c> registers it and a real listener on loopback.
/// </summary>
[TestClass]
public class RestCallerTargetRestrictionTests
{
    [TestMethod]
    [DataRow("http://127.0.0.1:{0}/", DisplayName = "Loopback literal")]
    [DataRow("http://localhost:{0}/", DisplayName = "Name that resolves to loopback")]
    public async Task Loopback_IsRefusedByDefault_AndNothingIsSent(string urlFormat)
    {
        // Arrange
        using var server = new OneShotServer("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        var handler = Handler();

        // Act
        var ex = await Assert.ThrowsAsync<ExternalTaskFailedException>(
            () => Execute(handler, string.Format(urlFormat, server.Port)));

        // Assert
        Assert.AreEqual("400", ex.Code);
        Assert.Contains("loopback", ex.Message);
        Assert.AreEqual(0, server.Connections);
    }

    [TestMethod]
    public async Task Loopback_IsCalled_WhenTheWorkerAllowsIt()
    {
        // Arrange
        using var server = new OneShotServer("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        var handler = Handler(("RestCaller:AllowLoopback", "true"));

        // Act
        var result = await Execute(handler, $"http://localhost:{server.Port}/");

        // Assert
        dynamic response = result["__response"]!;
        Assert.AreEqual(200, response.statusCode);
        Assert.AreEqual(1, server.Connections);
    }

    [TestMethod]
    public async Task Redirect_IsNotFollowed()
    {
        // Arrange — the redirect points at a second listener, which must stay untouched.
        using var second = new OneShotServer("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        using var first = new OneShotServer(
            $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{second.Port}/\r\nContent-Length: 0\r\n\r\n");
        var handler = Handler(("RestCaller:AllowLoopback", "true"));

        // Act
        var ex = await Assert.ThrowsAsync<ExternalTaskFailedException>(
            () => Execute(handler, $"http://127.0.0.1:{first.Port}/"));

        // Assert
        Assert.AreEqual("302", ex.Code);
        Assert.AreEqual(0, second.Connections);
    }

    [TestMethod]
    [DataRow("http://169.254.169.254/latest/meta-data/", "link-local", DisplayName = "Cloud metadata address")]
    [DataRow("http://[fd00:ec2::254]/latest/meta-data/", "metadata", DisplayName = "Metadata address in a private IPv6 range")]
    [DataRow("http://100.100.100.200/latest/meta-data/", "metadata", DisplayName = "Metadata address in the shared address space")]
    [DataRow("http://[::ffff:127.0.0.1]/", "loopback", DisplayName = "IPv4-mapped loopback")]
    [DataRow("http://0.0.0.0/", "loopback", DisplayName = "Unspecified address")]
    [DataRow("file:///etc/hostname", "scheme", DisplayName = "Not http(s)")]
    public async Task BlockedTarget_FailsWith400(string url, string expectedReason)
    {
        // Arrange
        var handler = Handler();

        // Act
        var ex = await Assert.ThrowsAsync<ExternalTaskFailedException>(() => Execute(handler, url));

        // Assert
        Assert.AreEqual("400", ex.Code);
        Assert.Contains(expectedReason, ex.Message);
    }

    [TestMethod]
    [DataRow("http://api.example.com/", true)]
    [DataRow("http://API.example.com/", true)]
    [DataRow("http://a.internal.example/", true)]
    [DataRow("http://internal.example/", false, DisplayName = "A suffix entry does not match the bare domain")]
    [DataRow("http://api.example.com.evil.test/", false)]
    [DataRow("http://10.0.0.5/", false)]
    public void AllowedHosts_LimitsTheHostsAUrlMayName(string url, bool allowed)
    {
        // Arrange
        var guard = new RestCallerAddressGuard(new RestCallerOptions { AllowedHosts = ["api.example.com", "*.internal.example"] });

        // Act
        var rejection = guard.Rejection(new Uri(url));

        // Assert
        Assert.AreEqual(allowed, rejection is null, rejection);
    }

    [TestMethod]
    [DataRow("10.1.2.3", true)]
    [DataRow("172.20.0.1", true)]
    [DataRow("192.168.1.1", true)]
    [DataRow("100.64.0.1", true)]
    [DataRow("fd00::1", true)]
    [DataRow("172.32.0.1", false)]
    [DataRow("93.184.216.34", false)]
    public void PrivateNetworks_AreAllowedByDefault_AndRefusedWhenTurnedOff(string address, bool isPrivate)
    {
        // Arrange
        var byDefault = new RestCallerAddressGuard(new RestCallerOptions());
        var strict = new RestCallerAddressGuard(new RestCallerOptions { AllowPrivateNetworks = false });

        // Act & Assert
        Assert.IsNull(byDefault.Rejection(IPAddress.Parse(address)));
        Assert.AreEqual(isPrivate, strict.Rejection(IPAddress.Parse(address)) is not null);
    }

    private static RestCallerHandler Handler(params (string Key, string Value)[] settings)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build());
        services.AddRestCallerPlugin();
        return services.BuildServiceProvider().GetRequiredService<RestCallerHandler>();
    }

    private static Task<IDictionary<string, object?>> Execute(RestCallerHandler handler, string url) =>
        handler.ExecuteAsync(
            new Dictionary<string, object?> { ["url"] = url, ["timeoutSec"] = 5 },
            new ExpandoObject(),
            new ExternalTaskContext(
                WorkflowInstanceId: Guid.NewGuid(),
                WorkflowId: "wf",
                ProcessDefinitionId: null,
                ActivityInstanceId: Guid.NewGuid(),
                ActivityId: "ct1",
                TaskType: "rest-call"),
            CancellationToken.None);

    /// <summary>Answers every connection with one canned response and counts the connections.</summary>
    private sealed class OneShotServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private int _connections;

        public OneShotServer(string response)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        using var client = await _listener.AcceptTcpClientAsync();
                        Interlocked.Increment(ref _connections);
                        var stream = client.GetStream();
                        var buffer = new byte[4096];
                        _ = await stream.ReadAsync(buffer);
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                    }
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException)
                {
                    // Disposed.
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Connections => Volatile.Read(ref _connections);

        public void Dispose() => _listener.Stop();
    }
}
