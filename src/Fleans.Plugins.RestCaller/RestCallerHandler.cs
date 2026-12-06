using System.Diagnostics;
using System.Dynamic;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Fleans.ExternalTasks.Sdk;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace Fleans.Plugins.RestCaller;

/// <summary>
/// Backs <c>&lt;serviceTask type="rest-call"&gt;</c>. Issues an HTTP request per the
/// resolved input parameters; populates <c>__response</c> with status / statusCode / ok /
/// body / headers; throws a typed <see cref="ExternalTaskFailedException"/> on
/// non-success per the v2 design's failure-code mapping.
/// </summary>
public sealed partial class RestCallerHandler : ExternalTaskHandler
{
    internal const string DefaultIdempotencyKeyHeader = "Idempotency-Key";

    // The header to carry the idempotency key, or null for none. Explicit = the task named it.
    private static (string? Name, bool Explicit) ResolveIdempotencyKeyHeader(string? configured, string method)
    {
        configured = configured?.Trim();
        if (string.Equals(configured, "none", StringComparison.OrdinalIgnoreCase)) return (null, true);
        if (!string.IsNullOrEmpty(configured)) return (configured, true);
        return (method is "GET" or "HEAD" or "OPTIONS" ? null : DefaultIdempotencyKeyHeader, false);
    }

    private static readonly HashSet<string> AllowedMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"
    };

    // TypeNameHandling.None — response bodies are untrusted external data; allowing $type
    // would be a real CVE. Default Newtonsoft setting is None; we set it explicitly to keep
    // a future contributor from "helpfully" enabling TypeNameHandling.All.
    private static readonly JsonSerializerSettings ResponseDeserializerSettings = new()
    {
        TypeNameHandling = TypeNameHandling.None,
    };

    private const string DefaultRequestContentType = "application/json";
    private const int FailureBodyTruncate = 1024;

    private readonly HttpClient _http;
    private readonly ILogger<RestCallerHandler> _logger;
    private readonly RestCallerAddressGuard _guard;

    public RestCallerHandler(HttpClient http, ILogger<RestCallerHandler> logger, IOptions<RestCallerOptions> options)
    {
        _http = http;
        _logger = logger;
        _guard = new RestCallerAddressGuard(options.Value);
    }

    public override async Task<IDictionary<string, object?>> ExecuteAsync(
        IDictionary<string, object?> resolvedInputs,
        ExpandoObject variables,
        ExternalTaskContext context,
        CancellationToken cancellationToken)
    {
        var url = ReadString(resolvedInputs, "url")
            ?? throw new ExternalTaskFailedException("400", "url is required");
        var method = (ReadString(resolvedInputs, "method") ?? "GET").ToUpperInvariant();
        if (!AllowedMethods.Contains(method))
            throw new ExternalTaskFailedException("400", $"unsupported method '{method}'");

        Uri uri;
        try { uri = new Uri(url); }
        catch (UriFormatException ex)
        {
            throw new ExternalTaskFailedException("400", $"invalid url '{url}': {ex.Message}");
        }

        // The worker's RestCaller options decide which targets a process may reach; the address
        // of a host name is checked again when the connection is opened.
        if (_guard.Rejection(uri) is { } rejection)
        {
            LogTargetBlocked(method, Loggable(uri), rejection);
            throw new ExternalTaskFailedException("400", $"url is not allowed: {rejection}");
        }
        // Logs and failure messages carry the URL without its query string and user info, where
        // tokens tend to travel.
        var target = Loggable(uri);

        var timeoutSec = ReadInteger(resolvedInputs, "timeoutSec")
            ?? throw new ExternalTaskFailedException("400", "timeoutSec is required");
        if (timeoutSec is < 1 or > 300)
            throw new ExternalTaskFailedException("400", $"timeoutSec must be in [1, 300]; got {timeoutSec}");

        var headers = ReadMap(resolvedInputs, "headers");
        var body = ReadString(resolvedInputs, "body");
        var successCodes = ReadIntegerList(resolvedInputs, "successCodes");
        var idempotencyKeyHeader = ReadString(resolvedInputs, "idempotencyKeyHeader");

        // Per-task body cap may only LOWER the worker ceiling (the typed client's
        // MaxResponseContentBufferSize, 8 MiB unless the host overrides it) — never raise it.
        var ceiling = _http.MaxResponseContentBufferSize;
        var requestedMax = ReadInteger(resolvedInputs, "maxResponseBytes");
        if (requestedMax is < 1)
            throw new ExternalTaskFailedException("400", $"maxResponseBytes must be >= 1; got {requestedMax}");
        var maxResponseBytes = requestedMax is { } m ? Math.Min(m, ceiling) : ceiling;

        // Delivery is at-least-once, so a request that changes something carries an idempotency key
        // by default (fleans#752): `Idempotency-Key`, unless the task names another header or
        // `none`. Reads (GET, HEAD, OPTIONS) send none unless asked. A header the task names
        // explicitly wins over a user-supplied one of the same name; the default never replaces a
        // key the workflow already sends in `headers`.
        var (keyHeader, keyHeaderExplicit) = ResolveIdempotencyKeyHeader(idempotencyKeyHeader, method);
        if (keyHeader is not null && (keyHeaderExplicit || !headers.ContainsKey(keyHeader)))
        {
            headers[keyHeader] = context.ActivityInstanceId.ToString();
            LogIdempotencyKeySet(keyHeader, context.ActivityInstanceId);
        }

        using var request = new HttpRequestMessage(new HttpMethod(method), uri);

        // Set body + Content-Type before adding other headers so a user-supplied Content-Type override wins.
        var contentTypeHeader = headers.FirstOrDefault(kv =>
            string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase));
        // Validate a user-supplied Content-Type up front: the header loop below skips it, and
        // StringContent's media-type parser would otherwise throw an unhandled FormatException.
        if (contentTypeHeader.Key is not null)
            ValidateHeader(contentTypeHeader.Key, contentTypeHeader.Value);
        if (!string.IsNullOrEmpty(body))
        {
            var contentType = contentTypeHeader.Key is null ? DefaultRequestContentType : contentTypeHeader.Value;
            try
            {
                request.Content = new StringContent(body, Encoding.UTF8, contentType);
            }
            catch (FormatException)
            {
                throw new ExternalTaskFailedException("400",
                    $"header 'Content-Type' value '{contentType}' is not a valid media type");
            }
        }

        foreach (var (name, value) in headers)
        {
            if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                continue;  // already handled via StringContent
            ValidateHeader(name, value);
            if (!request.Headers.TryAddWithoutValidation(name, value))
                request.Content?.Headers.TryAddWithoutValidation(name, value);
        }

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var bodyLength = body?.Length ?? 0;
        LogSendingRequest(method, target, headers.Count, bodyLength, timeoutSec, context.ActivityInstanceId);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            // ResponseHeadersRead: HttpClient.MaxResponseContentBufferSize is fixed per client and only
            // enforced under ResponseContentRead, so the body is bounded by ReadBodyAsync instead — that
            // is what lets maxResponseBytes vary per task. Never read response.Content outside
            // ReadBodyAsync: an unbuffered read here has no size limit.
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token);
            var statusCode = (int)response.StatusCode;
            var isSuccess = successCodes is { Count: > 0 }
                ? successCodes.Contains(statusCode)
                : statusCode is >= 200 and <= 299;

            // HEAD / 204 / 205 / 304 carry no body, but may still declare a Content-Length.
            var rawBody = method == "HEAD" || statusCode is 204 or 205 or 304
                ? string.Empty
                : await ReadBodyAsync(response.Content, maxResponseBytes, isSuccess, statusCode, method, target, linkedCts.Token);
            // Logged after the body read so the elapsed time includes the transfer.
            LogResponseReceived(method, target, statusCode,
                response.Content.Headers.ContentLength ?? -1, stopwatch.ElapsedMilliseconds);

            return BuildResponse(response, rawBody, isSuccess, target, method);
        }
        // The body is read outside SendAsync, where a cancelled socket read surfaces as
        // IOException / HttpRequestException rather than OperationCanceledException — so classify
        // by which token fired, not by exception type.
        catch (Exception ex) when (IsTransportOrCancel(ex) && cancellationToken.IsCancellationRequested)
        {
            // The activity itself was cancelled: propagate as cancellation, never as a failure.
            if (ex is OperationCanceledException) throw;
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (Exception ex) when (IsTransportOrCancel(ex) && timeoutCts.IsCancellationRequested)
        {
            LogTimeout(method, target, timeoutSec, stopwatch.ElapsedMilliseconds);
            throw new ExternalTaskFailedException("504", $"timeout after {timeoutSec}s calling {target}");
        }
        catch (Exception ex) when (ex is RestCallerBlockedException || ex.InnerException is RestCallerBlockedException)
        {
            // The host name resolved to an address the worker's options do not allow.
            var reason = (ex as RestCallerBlockedException ?? (RestCallerBlockedException)ex.InnerException!).Message;
            LogTargetBlocked(method, target, reason);
            throw new ExternalTaskFailedException("400", $"url is not allowed: {reason}");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            LogNetworkError(ex, method, target, stopwatch.ElapsedMilliseconds);
            throw new ExternalTaskFailedException("502", $"network error calling {target}: {ex.Message}");
        }
    }

    private static string Loggable(Uri uri) => $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";

    private static bool IsTransportOrCancel(Exception ex) =>
        ex is OperationCanceledException or HttpRequestException or IOException;

    /// <summary>
    /// Buffers the response body up to <paramref name="maxBytes"/> and decodes it exactly as
    /// <c>ReadAsStringAsync</c> does. Over the limit, a success response fails with <c>502</c>; a
    /// non-success response keeps its status code (so boundary error events still route on it) and
    /// gets a placeholder body for the failure message.
    /// </summary>
    private async Task<string> ReadBodyAsync(
        HttpContent content, long maxBytes, bool isSuccess, int statusCode, string method, string target, CancellationToken ct)
    {
        try
        {
            // Rejects a declared Content-Length over the limit before reading, and stops a
            // chunked body as soon as it crosses the limit.
            await content.LoadIntoBufferAsync(maxBytes, ct);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            LogResponseTooLarge(method, target, statusCode, content.Headers.ContentLength ?? maxBytes + 1, maxBytes);
            var message = $"response body from {target} exceeds limit of {maxBytes} bytes";
            if (isSuccess)
                throw new ExternalTaskFailedException("502", message);
            return $"({message})";
        }
        return await content.ReadAsStringAsync(ct);
    }

    private IDictionary<string, object?> BuildResponse(
        HttpResponseMessage response, string rawBody, bool isSuccess, string target, string method)
    {
        var statusCode = (int)response.StatusCode;
        var contentTypeStr = response.Content.Headers.ContentType?.ToString();
        var bodyShape = TryParseJsonBody(rawBody, response.Content.Headers.ContentType);

        var responseHeaders = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var h in response.Headers)
            responseHeaders[h.Key] = string.Join(",", h.Value);
        foreach (var h in response.Content.Headers)
            responseHeaders[h.Key] = string.Join(",", h.Value);

        var responseExpando = new ExpandoObject();
        var responseDict = (IDictionary<string, object?>)responseExpando;
        responseDict["status"] = statusCode;
        responseDict["statusCode"] = statusCode;
        responseDict["ok"] = response.IsSuccessStatusCode;
        responseDict["body"] = bodyShape;
        responseDict["headers"] = responseHeaders;
        responseDict["contentType"] = contentTypeStr;

        if (!isSuccess)
        {
            LogNonSuccessStatus(method, target, statusCode);
            var truncated = rawBody.Length <= FailureBodyTruncate
                ? rawBody
                : rawBody[..FailureBodyTruncate] + "…";
            throw new ExternalTaskFailedException(statusCode.ToString(),
                $"HTTP {statusCode} from {target}: {truncated}");
        }

        return new Dictionary<string, object?> { ["__response"] = responseExpando };
    }

    private object? TryParseJsonBody(string rawBody, MediaTypeHeaderValue? contentType)
    {
        if (string.IsNullOrEmpty(rawBody)) return rawBody;
        if (contentType?.MediaType is null) return rawBody;

        var media = contentType.MediaType;
        var isJson = string.Equals(media, "application/json", StringComparison.OrdinalIgnoreCase)
            || media.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
        if (!isJson) return rawBody;

        try { return JsonConvert.DeserializeObject<ExpandoObject>(rawBody, ResponseDeserializerSettings); }
        catch (JsonException ex)
        {
            LogJsonParseFailed(ex, contentType.MediaType ?? "(none)");
            return rawBody;
        }
    }

    // --- helpers for resolvedInputs coercion ---

    /// <summary>
    /// Rejects header names/values that contain CR or LF. Modern .NET handlers strip
    /// these at send time and raise HttpRequestException, but rejecting here makes
    /// the failure deterministic and produces a 400 ExternalTaskFailedException
    /// instead of a 502 network error wrapper. Header names additionally must conform
    /// to RFC 7230 token grammar — `TryAddWithoutValidation` lets through bytes that
    /// silently break the upstream parser; reject up-front so workflow authors get a
    /// clear error.
    /// </summary>
    private static void ValidateHeader(string name, string value)
    {
        if (string.IsNullOrEmpty(name))
            throw new ExternalTaskFailedException("400", "header name cannot be empty");

        if (ContainsCrOrLf(name))
            throw new ExternalTaskFailedException("400",
                $"header name '{name}' contains CR or LF");

        foreach (var c in name)
        {
            // RFC 7230 token: !#$%&'*+-.^_`|~ and DIGIT / ALPHA. Excludes control chars,
            // whitespace, separators (:,;()<>@\"/[]?={}). Conservative on purpose —
            // headers that don't fit this grammar would be rejected by the SocketsHttpHandler
            // anyway; failing early avoids ambiguous 502 wrappers.
            var ok = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
                  || c is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-'
                       or '.' or '^' or '_' or '`' or '|' or '~';
            if (!ok)
                throw new ExternalTaskFailedException("400",
                    $"header name '{name}' contains invalid character '{c}' " +
                    "(RFC 7230 token grammar required)");
        }

        if (ContainsCrOrLf(value))
            throw new ExternalTaskFailedException("400",
                $"header '{name}' value contains CR or LF");
    }

    private static bool ContainsCrOrLf(string s)
    {
        for (var i = 0; i < s.Length; i++)
            if (s[i] is '\r' or '\n') return true;
        return false;
    }

    private static string? ReadString(IDictionary<string, object?> inputs, string key)
        => inputs.TryGetValue(key, out var v) ? v?.ToString() : null;

    private static int? ReadInteger(IDictionary<string, object?> inputs, string key)
    {
        if (!inputs.TryGetValue(key, out var v) || v is null) return null;
        if (v is string str && string.IsNullOrWhiteSpace(str)) return null;  // blank editor field = absent
        return ToWholeNumber(v)
            ?? throw new ExternalTaskFailedException("400",
                $"input '{key}' must be an integer; got {v} ({v.GetType().Name})");
    }

    private static IReadOnlyList<int>? ReadIntegerList(IDictionary<string, object?> inputs, string key)
    {
        if (!inputs.TryGetValue(key, out var v) || v is null) return null;
        if (v is System.Collections.IEnumerable enumerable && v is not string)
        {
            var result = new List<int>();
            foreach (var item in enumerable)
            {
                if (item is null) continue;
                result.Add(ToWholeNumber(item)
                    ?? throw new ExternalTaskFailedException("400",
                        $"input '{key}' must be a list of integers; got entry {item} ({item.GetType().Name})"));
            }
            return result;
        }
        throw new ExternalTaskFailedException("400",
            $"input '{key}' must be a list of integers; got {v.GetType().Name}");
    }

    // Matches the engine's whole-number rule (it rejects 1.5 and true with PLUGIN_INPUTS_INVALID):
    // an integer, a number with no fractional part, or integer text. Null when it is none of those
    // or does not fit an int.
    private static int? ToWholeNumber(object v)
    {
        switch (v)
        {
            case bool:
                return null;
            case string text:
                return int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed : null;
            case float or double or decimal:
                var d = Convert.ToDecimal(v, CultureInfo.InvariantCulture);
                return d == decimal.Truncate(d) && d is >= int.MinValue and <= int.MaxValue ? (int)d : null;
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
                catch (OverflowException) { return null; }
            default:
                return null;
        }
    }

    private static Dictionary<string, string> ReadMap(IDictionary<string, object?> inputs, string key)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!inputs.TryGetValue(key, out var v) || v is null) return map;

        if (v is IDictionary<string, object?> dict)
        {
            foreach (var (k, value) in dict)
            {
                if (value is null) continue;            // skip null per design (don't send empty header)
                if (value is string or bool or int or long or double or decimal)
                    map[k] = value.ToString()!;
                // complex values (nested object/list) are intentionally skipped + warned below
            }
            return map;
        }

        throw new ExternalTaskFailedException("400",
            $"input '{key}' must be a map of strings; got {v.GetType().Name}");
    }

    // --- structured logging via [LoggerMessage] source generators ---
    // Bodies are NEVER logged: they may contain secrets or PII. Counts and lengths only.

    [LoggerMessage(EventId = 9340, Level = LogLevel.Information,
        Message = "REST plugin sending {Method} {Url} (headers={HeaderCount}, body={BodyLength}B, timeout={TimeoutSec}s, activityInstanceId={ActivityInstanceId})")]
    private partial void LogSendingRequest(string method, string url, int headerCount, int bodyLength, int timeoutSec, Guid activityInstanceId);

    [LoggerMessage(EventId = 9341, Level = LogLevel.Information,
        Message = "REST plugin received {StatusCode} for {Method} {Url} ({ContentLength}B, {ElapsedMs}ms)")]
    private partial void LogResponseReceived(string method, string url, int statusCode, long contentLength, long elapsedMs);

    [LoggerMessage(EventId = 9342, Level = LogLevel.Warning,
        Message = "REST plugin timed out after {TimeoutSec}s calling {Method} {Url} (elapsed={ElapsedMs}ms)")]
    private partial void LogTimeout(string method, string url, int timeoutSec, long elapsedMs);

    [LoggerMessage(EventId = 9343, Level = LogLevel.Warning,
        Message = "REST plugin network error on {Method} {Url} (elapsed={ElapsedMs}ms)")]
    private partial void LogNetworkError(Exception ex, string method, string url, long elapsedMs);

    [LoggerMessage(EventId = 9344, Level = LogLevel.Warning,
        Message = "REST plugin received non-success status {StatusCode} from {Method} {Url} — failing the activity (configure successCodes input to whitelist this code)")]
    private partial void LogNonSuccessStatus(string method, string url, int statusCode);

    [LoggerMessage(EventId = 9345, Level = LogLevel.Debug,
        Message = "REST plugin set idempotency-key header '{HeaderName}' = activityInstanceId={ActivityInstanceId}")]
    private partial void LogIdempotencyKeySet(string headerName, Guid activityInstanceId);

    [LoggerMessage(EventId = 9346, Level = LogLevel.Warning,
        Message = "REST plugin failed to deserialize response body as JSON despite Content-Type='{ContentType}'; body returned as raw string")]
    private partial void LogJsonParseFailed(Exception ex, string contentType);

    [LoggerMessage(EventId = 9347, Level = LogLevel.Warning,
        Message = "REST plugin response {StatusCode} from {Method} {Url}: body of at least {BodyBytes}B exceeds limit {MaxBytes}B — body not read (success status fails with 502, otherwise the status code is kept)")]
    private partial void LogResponseTooLarge(string method, string url, int statusCode, long bodyBytes, long maxBytes);

    [LoggerMessage(EventId = 9348, Level = LogLevel.Warning,
        Message = "REST plugin refused {Method} {Url}: {Reason}")]
    private partial void LogTargetBlocked(string method, string url, string reason);
}
