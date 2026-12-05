using System.Dynamic;
using Fleans.ExternalTasks.Sdk;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleans.Plugins.RestCaller.Tests;

[TestClass]
public class RestCallerHandlerTests
{
    private static RestCallerHandler MakeHandler(HttpMessageHandler messageHandler) =>
        new(new HttpClient(messageHandler) { Timeout = Timeout.InfiniteTimeSpan },
            NullLogger<RestCallerHandler>.Instance, Microsoft.Extensions.Options.Options.Create(new RestCallerOptions { AllowLoopback = true }));

    private static ExternalTaskContext Ctx(Guid? activityInstance = null) =>
        new(WorkflowInstanceId: Guid.NewGuid(),
            WorkflowId: "wf",
            ProcessDefinitionId: null,
            ActivityInstanceId: activityInstance ?? Guid.NewGuid(),
            ActivityId: "ct1",
            TaskType: "rest-call");

    private static IDictionary<string, object?> Inputs(string url, string method = "GET",
        IDictionary<string, object?>? headers = null, string? body = null,
        IEnumerable<int>? successCodes = null, int timeoutSec = 10,
        string? idempotencyKeyHeader = null, int? maxResponseBytes = null) => new Dictionary<string, object?>
        {
            ["url"] = url,
            ["method"] = method,
            ["headers"] = headers,
            ["body"] = body,
            ["successCodes"] = successCodes?.Cast<object>().ToList(),
            ["timeoutSec"] = timeoutSec,
            ["idempotencyKeyHeader"] = idempotencyKeyHeader,
            ["maxResponseBytes"] = maxResponseBytes,
        };

    // --- Happy path ---

    [TestMethod]
    public async Task Get_HappyPath_PopulatesResponse()
    {
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"hello":"world"}""");
        });

        var handler = MakeHandler(new HttpClientHandler());
        var result = await handler.ExecuteForTest(Inputs($"{mock.BaseUrl}/api"), new ExpandoObject(), Ctx());

        var response = (IDictionary<string, object?>)result["__response"]!;
        Assert.AreEqual(200, response["statusCode"]);
        Assert.AreEqual(true, response["ok"]);
        var body = (IDictionary<string, object?>)response["body"]!;
        Assert.AreEqual("world", body["hello"]);
    }

    [TestMethod]
    public async Task Post_BodyAndHeaders_RoundTripToServer()
    {
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 201;
            await ctx.Response.WriteAsync("created");
        });

        var headers = new Dictionary<string, object?>
        {
            ["X-Foo"] = "bar",
            ["X-Empty"] = null,                 // null skipped
            ["X-Number"] = 42,                  // int coerced
        };

        var handler = MakeHandler(new HttpClientHandler());
        await handler.ExecuteForTest(
            Inputs($"{mock.BaseUrl}/things", method: "POST", headers: headers, body: """{"a":1}"""),
            new ExpandoObject(), Ctx());

        var rec = mock.Requests.Single();
        Assert.AreEqual("POST", rec.Method);
        Assert.AreEqual("/things", rec.Path);
        Assert.AreEqual("bar", rec.Headers["X-Foo"]);
        Assert.AreEqual("42", rec.Headers["X-Number"]);
        Assert.IsFalse(rec.Headers.ContainsKey("X-Empty"));
        Assert.AreEqual("application/json; charset=utf-8", rec.Headers["Content-Type"]);
        Assert.AreEqual("""{"a":1}""", rec.Body);
    }

    [TestMethod]
    public async Task Body_WithoutContentTypeHeader_DefaultsToJson()
    {
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("");
        });

        var handler = MakeHandler(new HttpClientHandler());
        await handler.ExecuteForTest(
            Inputs($"{mock.BaseUrl}/api", method: "POST", body: """{"x":1}"""),
            new ExpandoObject(), Ctx());

        Assert.AreEqual("application/json; charset=utf-8", mock.Requests.Single().Headers["Content-Type"]);
    }

    [TestMethod]
    public async Task Body_WithUserContentType_UserHeaderWins()
    {
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("");
        });

        var headers = new Dictionary<string, object?> { ["Content-Type"] = "text/plain" };
        var handler = MakeHandler(new HttpClientHandler());
        await handler.ExecuteForTest(
            Inputs($"{mock.BaseUrl}/api", method: "POST", headers: headers, body: "raw"),
            new ExpandoObject(), Ctx());

        Assert.IsTrue(mock.Requests.Single().Headers["Content-Type"].StartsWith("text/plain", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task IdempotencyKeyHeader_SendsActivityInstanceId()
    {
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("");
        });

        var activityInstanceId = Guid.NewGuid();
        var handler = MakeHandler(new HttpClientHandler());
        await handler.ExecuteForTest(
            Inputs($"{mock.BaseUrl}/api", idempotencyKeyHeader: "X-Request-Id"),
            new ExpandoObject(), Ctx(activityInstanceId));

        Assert.AreEqual(activityInstanceId.ToString(), mock.Requests.Single().Headers["X-Request-Id"]);
    }

    [TestMethod]
    public async Task IdempotencyKey_OverridesUserSuppliedHeader()
    {
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("");
        });

        var activityInstanceId = Guid.NewGuid();
        var headers = new Dictionary<string, object?> { ["X-Request-Id"] = "user-supplied" };
        var handler = MakeHandler(new HttpClientHandler());
        await handler.ExecuteForTest(
            Inputs($"{mock.BaseUrl}/api", headers: headers, idempotencyKeyHeader: "X-Request-Id"),
            new ExpandoObject(), Ctx(activityInstanceId));

        Assert.AreEqual(activityInstanceId.ToString(), mock.Requests.Single().Headers["X-Request-Id"]);
    }

    [TestMethod]
    [DataRow("POST", true)]
    [DataRow("PUT", true)]
    [DataRow("PATCH", true)]
    [DataRow("DELETE", true)]
    [DataRow("post", true)]
    [DataRow("GET", false)]
    [DataRow("HEAD", false)]
    [DataRow("OPTIONS", false)]
    public async Task IdempotencyKey_WithoutSetting_SendsDefaultHeaderOnlyOnMethodsThatChangeSomething(
        string method, bool expected)
    {
        // Arrange
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("");
        });
        var activityInstanceId = Guid.NewGuid();
        var handler = MakeHandler(new HttpClientHandler());

        // Act
        await handler.ExecuteForTest(
            Inputs($"{mock.BaseUrl}/api", method: method), new ExpandoObject(), Ctx(activityInstanceId));

        // Assert
        var headers = mock.Requests.Single().Headers;
        if (expected)
            Assert.AreEqual(activityInstanceId.ToString(), headers["Idempotency-Key"]);
        else
            Assert.IsFalse(headers.ContainsKey("Idempotency-Key"));
    }

    [TestMethod]
    public async Task IdempotencyKey_Default_KeepsAKeyTheWorkflowSendsInHeaders()
    {
        // Arrange — no idempotencyKeyHeader input; the workflow sends its own key (any casing).
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("");
        });
        var headers = new Dictionary<string, object?> { ["idempotency-key"] = "order-123" };
        var handler = MakeHandler(new HttpClientHandler());

        // Act
        await handler.ExecuteForTest(
            Inputs($"{mock.BaseUrl}/api", method: "POST", body: "{}", headers: headers),
            new ExpandoObject(), Ctx(Guid.NewGuid()));

        // Assert
        Assert.AreEqual("order-123", mock.Requests.Single().Headers["Idempotency-Key"]);
    }

    [TestMethod]
    public async Task IdempotencyKey_None_SendsNoKeyOnPost()
    {
        // Arrange
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("");
        });
        var activityInstanceId = Guid.NewGuid();
        var handler = MakeHandler(new HttpClientHandler());

        // Act
        await handler.ExecuteForTest(
            Inputs($"{mock.BaseUrl}/api", method: "POST", body: "{}", idempotencyKeyHeader: " none "),
            new ExpandoObject(), Ctx(activityInstanceId));

        // Assert — no header at all carries the key, not even one named "none".
        CollectionAssert.DoesNotContain(mock.Requests.Single().Headers.Values.ToList(), activityInstanceId.ToString());
    }

    [TestMethod]
    public async Task IdempotencyKey_HeaderNameIsTrimmed()
    {
        // Arrange
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("");
        });
        var activityInstanceId = Guid.NewGuid();
        var handler = MakeHandler(new HttpClientHandler());

        // Act
        await handler.ExecuteForTest(
            Inputs($"{mock.BaseUrl}/api", method: "POST", body: "{}", idempotencyKeyHeader: "X-Request-Id "),
            new ExpandoObject(), Ctx(activityInstanceId));

        // Assert
        Assert.AreEqual(activityInstanceId.ToString(), mock.Requests.Single().Headers["X-Request-Id"]);
    }

    // --- successCodes ---

    [TestMethod]
    public async Task SuccessCodes_404Listed_ActivityCompletes()
    {
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 404;
            await ctx.Response.WriteAsync("not found");
        });

        var handler = MakeHandler(new HttpClientHandler());
        var result = await handler.ExecuteForTest(
            Inputs($"{mock.BaseUrl}/x", successCodes: new[] { 200, 404 }),
            new ExpandoObject(), Ctx());

        var response = (IDictionary<string, object?>)result["__response"]!;
        Assert.AreEqual(404, response["statusCode"]);
        Assert.AreEqual(false, response["ok"]);
    }

    [TestMethod]
    public async Task SuccessCodes_DefaultExcludes404_ActivityFails()
    {
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 404;
            await ctx.Response.WriteAsync("not found");
        });

        var handler = MakeHandler(new HttpClientHandler());
        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(Inputs($"{mock.BaseUrl}/x"), new ExpandoObject(), Ctx()));
        Assert.AreEqual("404", ex.Code);
    }

    // --- failure codes ---

    [TestMethod]
    public async Task NetworkError_FailsWith502()
    {
        var handler = MakeHandler(new ThrowingHandler(new HttpRequestException("connection refused")));
        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(Inputs("http://nonexistent.invalid/"), new ExpandoObject(), Ctx()));
        Assert.AreEqual("502", ex.Code);
    }

    [TestMethod]
    public async Task Timeout_FailsWith504()
    {
        var handler = MakeHandler(new SlowHandler(TimeSpan.FromSeconds(5)));
        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(
                Inputs("http://example.com/", timeoutSec: 1),
                new ExpandoObject(), Ctx()));
        Assert.AreEqual("504", ex.Code);
    }

    [TestMethod]
    public async Task Timeout_WhileReadingBody_FailsWith504()
    {
        // Headers arrive at once, the body stalls past timeoutSec. A cancelled socket read surfaces
        // as IOException (wrapped in HttpRequestException), not OperationCanceledException.
        var handler = MakeHandler(new StalledBodyHandler());
        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(
                Inputs("http://example.com/", timeoutSec: 1),
                new ExpandoObject(), Ctx()));
        Assert.AreEqual("504", ex.Code);
    }

    [TestMethod]
    public async Task Cancellation_WhileReadingBody_PropagatesAsCancellation()
    {
        // The activity being cancelled mid-body must not be recorded as a 502 failure.
        var handler = MakeHandler(new StalledBodyHandler());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            handler.ExecuteForTest(
                Inputs("http://example.com/", timeoutSec: 30),
                new ExpandoObject(), Ctx(), cts.Token));
    }

    [TestMethod]
    public async Task BadUrl_FailsWith400()
    {
        var handler = MakeHandler(new HttpClientHandler());
        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(Inputs("not a url"), new ExpandoObject(), Ctx()));
        Assert.AreEqual("400", ex.Code);
    }

    [TestMethod]
    public async Task UnsupportedMethod_FailsWith400()
    {
        var handler = MakeHandler(new HttpClientHandler());
        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(Inputs("http://example.com/", method: "TRACE"), new ExpandoObject(), Ctx()));
        Assert.AreEqual("400", ex.Code);
    }

    [TestMethod]
    public async Task TimeoutOutOfRange_FailsWith400()
    {
        var handler = MakeHandler(new HttpClientHandler());
        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(Inputs("http://example.com/", timeoutSec: 0), new ExpandoObject(), Ctx()));
        Assert.AreEqual("400", ex.Code);
    }

    [TestMethod]
    [DataRow(1.5)]
    [DataRow(true)]
    [DataRow("10s")]
    public async Task TimeoutNotAWholeNumber_FailsWith400(object timeoutSec)
    {
        var handler = MakeHandler(new HttpClientHandler());
        var inputs = Inputs("http://example.com/");
        inputs["timeoutSec"] = timeoutSec;

        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(inputs, new ExpandoObject(), Ctx()));

        Assert.AreEqual("400", ex.Code);
        StringAssert.Contains(ex.Message, "timeoutSec");
    }

    [TestMethod]
    public async Task SuccessCodes_FractionalEntry_FailsWith400()
    {
        var handler = MakeHandler(new HttpClientHandler());
        var inputs = Inputs("http://example.com/");
        inputs["successCodes"] = new List<object?> { 200L, 201.5 };

        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(inputs, new ExpandoObject(), Ctx()));

        Assert.AreEqual("400", ex.Code);
        StringAssert.Contains(ex.Message, "successCodes");
    }

    [TestMethod]
    [DataRow(10L)]
    [DataRow(10.0)]
    [DataRow(" 10 ")]
    public async Task MaxResponseBytes_WholeNumberForms_AreAccepted(object maxResponseBytes)
    {
        var handler = MakeCappedHandler(new FixedBodyHandler(System.Text.Encoding.UTF8.GetBytes("hello")));
        var inputs = Inputs("http://example.com/");
        inputs["maxResponseBytes"] = maxResponseBytes;

        var result = await handler.ExecuteForTest(inputs, new ExpandoObject(), Ctx());

        var response = (IDictionary<string, object?>)result["__response"]!;
        Assert.AreEqual("hello", response["body"]);
    }

    // --- Header validation (CRLF + RFC 7230 token grammar) ---

    [TestMethod]
    public async Task HeaderValueContainingCrLf_FailsWith400()
    {
        var handler = MakeHandler(new HttpClientHandler());
        var headers = new Dictionary<string, object?>
        {
            ["X-Test"] = "value\r\nHost: evil.example.com"
        };
        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(
                Inputs("http://example.com/", headers: headers), new ExpandoObject(), Ctx()));
        var state = ex;
        Assert.AreEqual("400", state.Code);
        Assert.IsTrue(state.Message.Contains("CR or LF"),
            $"Expected CR/LF rejection message, got: {state.Message}");
    }

    [TestMethod]
    public async Task HeaderNameContainingCrLf_FailsWith400()
    {
        var handler = MakeHandler(new HttpClientHandler());
        var headers = new Dictionary<string, object?>
        {
            ["X-Bad\r\nInjected"] = "value"
        };
        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(
                Inputs("http://example.com/", headers: headers), new ExpandoObject(), Ctx()));
        Assert.AreEqual("400", ex.Code);
    }

    [TestMethod]
    public async Task HeaderNameWithInvalidTokenChar_FailsWith400()
    {
        var handler = MakeHandler(new HttpClientHandler());
        // Space and `:` and `=` and `<` are all outside RFC 7230 token grammar.
        var headers = new Dictionary<string, object?>
        {
            ["X-Has Space"] = "v"
        };
        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(
                Inputs("http://example.com/", headers: headers), new ExpandoObject(), Ctx()));
        var state = ex;
        Assert.AreEqual("400", state.Code);
        Assert.IsTrue(state.Message.Contains("invalid character"),
            $"Expected token-grammar rejection, got: {state.Message}");
    }

    [TestMethod]
    public async Task HeaderNameWithValidTokenChars_Accepted()
    {
        // Sanity-check: legitimate header names with the full RFC 7230 token alphabet still work.
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("ok");
        });

        var handler = MakeHandler(new HttpClientHandler());
        var headers = new Dictionary<string, object?>
        {
            ["X-Custom-Header_42!"] = "v"
        };
        await handler.ExecuteForTest(
            Inputs($"{mock.BaseUrl}/", headers: headers), new ExpandoObject(), Ctx());

        var rec = mock.Requests.Single();
        Assert.AreEqual("v", rec.Headers["X-Custom-Header_42!"]);
    }

    [TestMethod]
    public async Task ContentTypeContainingCrLf_FailsWith400()
    {
        // Content-Type skips the per-header loop (it's applied via StringContent), so it needs
        // its own up-front validation — otherwise the media-type parser throws FormatException.
        var handler = MakeHandler(new HttpClientHandler());
        var headers = new Dictionary<string, object?>
        {
            ["Content-Type"] = "application/json\r\nX-Injected: 1"
        };
        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(
                Inputs("http://example.com/", method: "POST", headers: headers, body: "{}"),
                new ExpandoObject(), Ctx()));
        var state = ex;
        Assert.AreEqual("400", state.Code);
        Assert.IsTrue(state.Message.Contains("CR or LF"),
            $"Expected CR/LF rejection message, got: {state.Message}");
    }

    [TestMethod]
    public async Task ContentTypeNotAMediaType_FailsWith400()
    {
        var handler = MakeHandler(new HttpClientHandler());
        var headers = new Dictionary<string, object?>
        {
            ["Content-Type"] = "not a media type"
        };
        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(
                Inputs("http://example.com/", method: "POST", headers: headers, body: "{}"),
                new ExpandoObject(), Ctx()));
        Assert.AreEqual("400", ex.Code);
    }

    // --- Response body cap ---

    // HttpClient configured like the DI registration so the cap is actually in force.
    private static RestCallerHandler MakeCappedHandler(HttpMessageHandler messageHandler) =>
        new(new HttpClient(messageHandler)
            {
                Timeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = RestCallerServiceCollectionExtensions.DefaultMaxResponseContentBufferSize
            },
            NullLogger<RestCallerHandler>.Instance, Microsoft.Extensions.Options.Options.Create(new RestCallerOptions { AllowLoopback = true }));

    private sealed class FixedBodyHandler(byte[] payload, bool declareLength = true,
        System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = declareLength ? new ByteArrayContent(payload) : new UnknownLengthContent(payload)
            });
    }

    /// <summary>Response that declares a Content-Length but carries no body (HEAD, 204, 304).</summary>
    private sealed class DeclaredLengthNoBodyHandler(System.Net.HttpStatusCode status, long declaredLength) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var content = new ByteArrayContent([]);
            content.Headers.ContentLength = declaredLength;
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }

    /// <summary>Simulates a chunked response: no Content-Length, so the cap needs the bounded read.</summary>
    private sealed class UnknownLengthContent(byte[] payload) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
            => stream.WriteAsync(payload, 0, payload.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [TestMethod]
    public async Task ResponseBodyExceedingBufferCap_FailsWith502()
    {
        // Body > the worker ceiling (the client's MaxResponseContentBufferSize) is rejected by
        // ReadBodyAsync's bounded LoadIntoBufferAsync → "502".
        var oversized = new byte[RestCallerServiceCollectionExtensions.DefaultMaxResponseContentBufferSize + 1];
        var handler = MakeCappedHandler(new FixedBodyHandler(oversized));

        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(Inputs("http://example.com/"), new ExpandoObject(), Ctx()));

        Assert.AreEqual("502", ex.Code);
    }

    [TestMethod]
    public async Task ChunkedResponseBodyExceedingBufferCap_FailsWith502()
    {
        var oversized = new byte[RestCallerServiceCollectionExtensions.DefaultMaxResponseContentBufferSize + 1];
        var handler = MakeCappedHandler(new FixedBodyHandler(oversized, declareLength: false));

        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(Inputs("http://example.com/"), new ExpandoObject(), Ctx()));

        Assert.AreEqual("502", ex.Code);
    }

    [TestMethod]
    public async Task MaxResponseBytes_LowersCap_DeclaredLengthFailsWith502()
    {
        var handler = MakeCappedHandler(new FixedBodyHandler(new byte[101]));

        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(Inputs("http://example.com/", maxResponseBytes: 100), new ExpandoObject(), Ctx()));

        var state = ex;
        Assert.AreEqual("502", state.Code);
        Assert.Contains("exceeds limit of 100 bytes", state.Message);
    }

    [TestMethod]
    public async Task MaxResponseBytes_LowersCap_ChunkedBodyFailsWith502()
    {
        var handler = MakeCappedHandler(new FixedBodyHandler(new byte[101], declareLength: false));

        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(Inputs("http://example.com/", maxResponseBytes: 100), new ExpandoObject(), Ctx()));

        var state = ex;
        Assert.AreEqual("502", state.Code);
        Assert.Contains("exceeds limit of 100 bytes", state.Message);
    }

    [TestMethod]
    public async Task MaxResponseBytes_BodyWithinCap_Succeeds()
    {
        var payload = System.Text.Encoding.UTF8.GetBytes("hello");
        var handler = MakeCappedHandler(new FixedBodyHandler(payload, declareLength: false));

        var result = await handler.ExecuteForTest(
            Inputs("http://example.com/", maxResponseBytes: payload.Length), new ExpandoObject(), Ctx());

        var response = (IDictionary<string, object?>)result["__response"]!;
        Assert.AreEqual("hello", response["body"]);
    }

    [TestMethod]
    public async Task MaxResponseBytes_AboveCeiling_IsClampedToCeiling()
    {
        // A per-task value can only lower the worker ceiling — asking for more still fails at ceiling + 1.
        var oversized = new byte[RestCallerServiceCollectionExtensions.DefaultMaxResponseContentBufferSize + 1];
        var handler = MakeCappedHandler(new FixedBodyHandler(oversized, declareLength: false));

        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(Inputs("http://example.com/", maxResponseBytes: int.MaxValue),
                new ExpandoObject(), Ctx()));

        Assert.AreEqual("502", ex.Code);
    }

    [TestMethod]
    public async Task RaisedClientCeiling_AllowsBodyAboveDefault()
    {
        // A host that raises MaxResponseContentBufferSize (AddHttpClient<RestCallerHandler> after
        // AddRestCallerPlugin) raises the ceiling the handler enforces.
        var handler = new RestCallerHandler(
            new HttpClient(new FixedBodyHandler(new byte[9 * 1024 * 1024], declareLength: false))
            {
                Timeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = 16L * 1024 * 1024
            },
            NullLogger<RestCallerHandler>.Instance, Microsoft.Extensions.Options.Options.Create(new RestCallerOptions { AllowLoopback = true }));

        var result = await handler.ExecuteForTest(Inputs("http://example.com/"), new ExpandoObject(), Ctx());

        Assert.IsTrue(result.ContainsKey("__response"));
    }

    [TestMethod]
    public async Task MaxResponseBytes_NotPositive_FailsWith400()
    {
        var handler = MakeCappedHandler(new FixedBodyHandler([]));

        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(Inputs("http://example.com/", maxResponseBytes: 0), new ExpandoObject(), Ctx()));

        Assert.AreEqual("400", ex.Code);
    }

    [TestMethod]
    public async Task MaxResponseBytes_EmptyString_UsesCeiling()
    {
        // A blank editor field resolves to "" — treated as absent, not as a malformed integer.
        var handler = MakeCappedHandler(new FixedBodyHandler(System.Text.Encoding.UTF8.GetBytes("hello")));
        var inputs = Inputs("http://example.com/");
        inputs["maxResponseBytes"] = "";

        var result = await handler.ExecuteForTest(inputs, new ExpandoObject(), Ctx());

        var response = (IDictionary<string, object?>)result["__response"]!;
        Assert.AreEqual("hello", response["body"]);
    }

    [TestMethod]
    public async Task Head_DeclaredLengthAboveCap_Succeeds()
    {
        // HEAD declares the GET body's length but carries no body — the cap must not apply.
        var handler = MakeCappedHandler(new DeclaredLengthNoBodyHandler(System.Net.HttpStatusCode.OK, 50L * 1024 * 1024));

        var result = await handler.ExecuteForTest(
            Inputs("http://example.com/", method: "HEAD", maxResponseBytes: 100), new ExpandoObject(), Ctx());

        var response = (IDictionary<string, object?>)result["__response"]!;
        Assert.AreEqual(200, response["status"]);
    }

    [TestMethod]
    public async Task NonSuccessStatus_BodyAboveCap_KeepsStatusCode()
    {
        // A 404 with a body over a low per-task cap must still fail with "404" so a boundary
        // error event keyed on that code fires — not with the cap's "502".
        var handler = MakeCappedHandler(new FixedBodyHandler(new byte[1024], status: System.Net.HttpStatusCode.NotFound));

        var ex = await Assert.ThrowsExactlyAsync<ExternalTaskFailedException>(() =>
            handler.ExecuteForTest(Inputs("http://example.com/", maxResponseBytes: 256), new ExpandoObject(), Ctx()));

        var state = ex;
        Assert.AreEqual("404", state.Code);
        Assert.Contains("exceeds limit of 256 bytes", state.Message);
    }

    [TestMethod]
    public async Task ResponseBodyAtBufferCap_Succeeds()
    {
        var atLimit = new byte[RestCallerServiceCollectionExtensions.DefaultMaxResponseContentBufferSize];
        var handler = MakeCappedHandler(new FixedBodyHandler(atLimit));

        var result = await handler.ExecuteForTest(Inputs("http://example.com/"), new ExpandoObject(), Ctx());

        Assert.IsNotNull(result);
    }

    // --- JSON content-type detection ---

    [TestMethod]
    public async Task ResponseContentType_VendorPlusJson_DeserializesAsJson()
    {
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/vnd.api+json";
            await ctx.Response.WriteAsync("""{"k":1}""");
        });

        var handler = MakeHandler(new HttpClientHandler());
        var result = await handler.ExecuteForTest(Inputs($"{mock.BaseUrl}/x"), new ExpandoObject(), Ctx());
        var response = (IDictionary<string, object?>)result["__response"]!;
        var body = (IDictionary<string, object?>)response["body"]!;
        Assert.AreEqual(1L, body["k"]);
    }

    [TestMethod]
    public async Task ResponseContentType_NotJson_KeepsBodyAsString()
    {
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/x-json-trace";   // looks JSON-ish but isn't application/json or +json
            await ctx.Response.WriteAsync("""{"k":1}""");
        });

        var handler = MakeHandler(new HttpClientHandler());
        var result = await handler.ExecuteForTest(Inputs($"{mock.BaseUrl}/x"), new ExpandoObject(), Ctx());
        var response = (IDictionary<string, object?>)result["__response"]!;
        Assert.AreEqual("""{"k":1}""", response["body"]);
    }

    // --- security ---

    [TestMethod]
    public async Task ResponseBody_WithMaliciousTypeHandle_DoesNotInstantiate()
    {
        // If TypeNameHandling were enabled, this $type field would attempt to construct a FileInfo —
        // a real CVE class. The default (and our explicit setting) is None: $type is a plain string field.
        await using var mock = await MockServer.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"$type":"System.IO.FileInfo, System","Path":"/etc/passwd"}""");
        });

        var handler = MakeHandler(new HttpClientHandler());
        var result = await handler.ExecuteForTest(Inputs($"{mock.BaseUrl}/x"), new ExpandoObject(), Ctx());
        var response = (IDictionary<string, object?>)result["__response"]!;
        var body = (IDictionary<string, object?>)response["body"]!;
        Assert.AreEqual("System.IO.FileInfo, System", body["$type"]);   // plain string, no type instantiation
        Assert.AreEqual("/etc/passwd", body["Path"]);
    }

    // --- helpers ---

    private sealed class ThrowingHandler(Exception ex) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw ex;
    }

    /// <summary>Returns headers immediately; the body never arrives until the read is cancelled.</summary>
    private sealed class StalledBodyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StalledContent() });
    }

    private sealed class StalledContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken ct)
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { throw new IOException("socket read aborted"); }  // like SocketsHttpHandler
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class SlowHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(delay, ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }
}

/// <summary>Short form of <c>ExecuteAsync</c> with a default token.</summary>
internal static class RestCallerHandlerTestExtensions
{
    public static Task<IDictionary<string, object?>> ExecuteForTest(
        this RestCallerHandler handler,
        IDictionary<string, object?> resolvedInputs,
        ExpandoObject variables,
        ExternalTaskContext context,
        CancellationToken ct = default)
        => handler.ExecuteAsync(resolvedInputs, variables, context, ct);
}
