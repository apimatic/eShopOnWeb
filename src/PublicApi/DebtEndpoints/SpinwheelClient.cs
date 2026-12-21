using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// A failed call to Spinwheel. <see cref="UpstreamStatus"/> is 0 when no answer was received.
/// </summary>
public class SpinwheelException : Exception
{
    public int UpstreamStatus { get; }
    public SpinwheelException(int upstreamStatus, string message) : base(message)
    {
        UpstreamStatus = upstreamStatus;
    }

    /// <summary>Whether retrying later may succeed.</summary>
    public bool IsTransient => UpstreamStatus == 0 || UpstreamStatus == 429 || UpstreamStatus >= 500;

    /// <summary>The 4xx the app answers with when it cannot carry out the request because of this failure.</summary>
    public DebtException ToDebtException()
    {
        return UpstreamStatus switch
        {
            400 => new DebtException(400, $"Spinwheel rejected the request: {Message}"),
            404 => new DebtException(404, $"Spinwheel does not know this resource: {Message}"),
            429 => new DebtException(429, "Spinwheel is rate limiting requests, try again shortly."),
            401 or 403 => new DebtException(424, $"Spinwheel refused the request: {Message}"),
            _ => new DebtException(424, $"Spinwheel could not be reached or failed: {Message}")
        };
    }
}

/// <summary>
/// Thin HTTP client for the Spinwheel API (no SDK). Settings are read on every call so that
/// a long-running process always uses the current configuration.
/// </summary>
public class SpinwheelClient
{
    public const string DEFAULT_BASE_URL = "https://sandbox-api.spinwheel.io";
    public const string DEFAULT_SECURE_BASE_URL = "https://secure-sandbox-api.spinwheel.io";

    private readonly HttpClient _http;
    private readonly IOptionsMonitor<SpinwheelSettings> _settings;

    public SpinwheelClient(HttpClient http, IOptionsMonitor<SpinwheelSettings> settings)
    {
        _http = http;
        _settings = settings;
    }

    public Task<JsonNode> GetUserAsync(string userId, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, secure: false, $"/v1/users?userId={Uri.EscapeDataString(userId)}", null, ct);

    public Task<JsonNode> PatchAsync(string path, bool secure, JsonNode body, CancellationToken ct) =>
        SendAsync(HttpMethod.Patch, secure, path, body, ct);

    public Task<JsonNode> RequestRefreshAsync(string userId, JsonNode body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, secure: false, $"/v1/users/{Uri.EscapeDataString(userId)}/liabilities/refresh", body, ct);

    public Task<JsonNode> GetRefreshStatusAsync(string userId, string extRequestId, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, secure: false,
            $"/v1/users/{Uri.EscapeDataString(userId)}/liabilities/refresh/{Uri.EscapeDataString(extRequestId)}", null, ct);

    private async Task<JsonNode> SendAsync(HttpMethod method, bool secure, string path, JsonNode? body, CancellationToken ct)
    {
        var settings = _settings.CurrentValue;
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Spinwheel:ApiKey is not configured.");
        }

        var configuredBase = secure ? settings.SecureBaseUrl : settings.BaseUrl;
        var baseUrl = string.IsNullOrWhiteSpace(configuredBase)
            ? (secure ? DEFAULT_SECURE_BASE_URL : DEFAULT_BASE_URL)
            : configuredBase;

        using var request = new HttpRequestMessage(method, baseUrl.TrimEnd('/') + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        string text;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            using (response)
            {
                text = await response.Content.ReadAsStringAsync(ct);
                return Parse(response.StatusCode, text);
            }
        }
        catch (HttpRequestException ex)
        {
            throw new SpinwheelException(0, ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SpinwheelException(0, "Spinwheel did not answer in time.");
        }
    }

    private static JsonNode Parse(HttpStatusCode status, string text)
    {
        JsonNode? json = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                json = JsonNode.Parse(text);
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // not JSON, handled below
        }

        if ((int)status is >= 200 and < 300)
        {
            return json ?? new JsonObject();
        }

        throw new SpinwheelException((int)status, DescribeError(json) ?? $"HTTP {(int)status}");
    }

    /// <summary>Builds a reason from Spinwheel's error shapes: status envelope, flat error, or error code.</summary>
    private static string? DescribeError(JsonNode? json)
    {
        if (json is not JsonObject obj)
        {
            return null;
        }

        var parts = new System.Collections.Generic.List<string>();
        if (obj["status"] is JsonObject st)
        {
            if (st["desc"]?.GetValueKind() == System.Text.Json.JsonValueKind.String) parts.Add(st["desc"]!.GetValue<string>());
            if (st["messages"] is JsonArray msgs)
            {
                foreach (var m in msgs)
                {
                    if (m?["desc"] is JsonValue d && d.TryGetValue<string>(out var s)) parts.Add(s);
                }
            }
        }
        else if (obj["error"] is JsonValue ev && ev.TryGetValue<string>(out var es))
        {
            parts.Add(es);
        }
        else if (obj["error"]?["code"] is JsonValue cv && cv.TryGetValue<string>(out var cs))
        {
            parts.Add(cs);
        }
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }
}
