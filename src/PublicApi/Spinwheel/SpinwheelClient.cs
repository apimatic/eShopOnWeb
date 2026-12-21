using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Calls Spinwheel's REST API over plain HTTP. Created by IHttpClientFactory, so connections are pooled and
/// recycled (DNS changes are picked up) however long the app runs. Settings are read on every call, so a
/// rotated key or changed host takes effect without a restart.
/// </summary>
public class SpinwheelClient
{
    private static readonly TimeSpan[] RetryDelays = { TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(1200) };

    private readonly HttpClient _http;
    private readonly IOptionsMonitor<SpinwheelOptions> _options;
    private readonly ILogger<SpinwheelClient> _logger;

    public SpinwheelClient(HttpClient http, IOptionsMonitor<SpinwheelOptions> options, ILogger<SpinwheelClient> logger)
    {
        _http = http;
        _options = options;
        _logger = logger;
    }

    /// <summary>GET /v1/users?userId= : the user's profile, including every liability and its capabilities.</summary>
    public async Task<JsonObject> GetUserAsync(string userId, CancellationToken cancellationToken)
    {
        var data = await SendAsync(HttpMethod.Get, secure: false, $"/v1/users?userId={Uri.EscapeDataString(userId)}",
            body: null, retryable: true, cancellationToken);
        return data as JsonObject
            ?? throw new SpinwheelException(null, "Spinwheel returned a user profile the app could not read.");
    }

    /// <summary>PATCH /v1/users/{userId}/{liabilities}/{debtId} with the given body.</summary>
    public Task UpdateDebtAsync(DebtKind kind, string userId, string debtId, JsonObject body, CancellationToken cancellationToken)
    {
        // Setting the same details twice leaves the same result, so a retry after a lost answer is safe.
        return SendAsync(HttpMethod.Patch, kind.SecureHost,
            $"/v1/users/{Uri.EscapeDataString(userId)}/{kind.ProfileArray}/{Uri.EscapeDataString(debtId)}",
            body, retryable: true, cancellationToken);
    }

    /// <summary>POST /v1/users/{userId}/liabilities/refresh for real-time balances on the given credit cards.</summary>
    public async Task<JsonArray> RequestBalanceRefreshAsync(string userId, string extRequestId,
        IEnumerable<string> creditCardIds, CancellationToken cancellationToken)
    {
        var cards = new JsonArray();
        foreach (var id in creditCardIds)
        {
            cards.Add(new JsonObject
            {
                ["id"] = id,
                ["capabilities"] = new JsonArray("REALTIME_BALANCE")
            });
        }

        var body = new JsonObject { ["extRequestId"] = extRequestId, ["creditCards"] = cards };

        // Not retried here: whether a lost request started the refresh is found out by polling its extRequestId.
        var data = await SendAsync(HttpMethod.Post, secure: false,
            $"/v1/users/{Uri.EscapeDataString(userId)}/liabilities/refresh", body, retryable: false, cancellationToken);
        return data as JsonArray ?? new JsonArray();
    }

    /// <summary>GET /v1/users/{userId}/liabilities/refresh/{extRequestId}; null when Spinwheel has no such refresh.</summary>
    public async Task<JsonArray?> GetBalanceRefreshAsync(string userId, string extRequestId, CancellationToken cancellationToken)
    {
        try
        {
            var data = await SendAsync(HttpMethod.Get, secure: false,
                $"/v1/users/{Uri.EscapeDataString(userId)}/liabilities/refresh/{Uri.EscapeDataString(extRequestId)}",
                body: null, retryable: true, cancellationToken);
            return data as JsonArray ?? new JsonArray();
        }
        catch (SpinwheelException ex) when (ex.IsNotFound)
        {
            return null;
        }
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, bool secure, string pathAndQuery, JsonObject? body,
        bool retryable, CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new SpinwheelException(null,
                "The debt manager is not configured with a Spinwheel API key (Spinwheel:ApiKey).", "NOT_CONFIGURED");
        }

        var url = Combine(secure ? options.EffectiveSecureBaseUrl : options.EffectiveBaseUrl, pathAndQuery);
        var logPath = pathAndQuery.Split('?')[0];

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body != null)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }

            SpinwheelException failure;
            try
            {
                using var response = await _http.SendAsync(request, cancellationToken);
                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                var status = (int)response.StatusCode;

                if (response.IsSuccessStatusCode)
                {
                    _logger.LogDebug("Spinwheel {Method} {Path} answered {Status}", method, logPath, status);
                    return ParseData(text);
                }

                failure = ParseError(status, text);
                _logger.LogWarning("Spinwheel {Method} {Path} answered {Status} {Code}: {Reason}",
                    method, logPath, status, failure.Code, failure.Reason);

                if (!retryable || !IsTransient(status) || attempt >= RetryDelays.Length)
                {
                    throw failure;
                }
            }
            catch (HttpRequestException ex)
            {
                failure = new SpinwheelException(null, "Spinwheel could not be reached.", "UNREACHABLE", ex);
                _logger.LogWarning(ex, "Spinwheel {Method} {Path} could not be reached", method, logPath);
                if (!retryable || attempt >= RetryDelays.Length) throw failure;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                failure = new SpinwheelException(null, "Spinwheel did not answer in time.", "TIMEOUT", ex);
                _logger.LogWarning("Spinwheel {Method} {Path} timed out", method, logPath);
                if (!retryable || attempt >= RetryDelays.Length) throw failure;
            }

            await Task.Delay(RetryDelays[attempt], cancellationToken);
        }
    }

    private static bool IsTransient(int status) =>
        status == (int)HttpStatusCode.RequestTimeout ||
        status == (int)HttpStatusCode.TooManyRequests ||
        status == (int)HttpStatusCode.BadGateway ||
        status == (int)HttpStatusCode.ServiceUnavailable ||
        status == (int)HttpStatusCode.GatewayTimeout ||
        status == (int)HttpStatusCode.InternalServerError;

    /// <summary>Appends the path to the configured base URL without otherwise changing the base URL.</summary>
    internal static string Combine(string baseUrl, string pathAndQuery) =>
        baseUrl.EndsWith('/') ? baseUrl + pathAndQuery.TrimStart('/') : baseUrl + pathAndQuery;

    private static JsonNode? ParseData(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new SpinwheelException(null, "Spinwheel returned an answer the app could not read.", "UNREADABLE", ex);
        }

        return root is JsonObject obj && obj.ContainsKey("data") ? obj["data"] : root;
    }

    /// <summary>
    /// Spinwheel errors come in three shapes: {"status":{"code","desc","messages":[{"desc"}]}},
    /// {"status":403,"error":"..."} and {"error":{"code":"..."}}.
    /// </summary>
    internal static SpinwheelException ParseError(int status, string text)
    {
        string? code = null;
        string? reason = null;
        try
        {
            if (JsonNode.Parse(text) is JsonObject root)
            {
                if (root["status"] is JsonObject envelope)
                {
                    code = AsString(envelope["desc"]);
                    var messages = (envelope["messages"] as JsonArray)?
                        .Select(m => AsString(m?["desc"]))
                        .Where(m => !string.IsNullOrWhiteSpace(m))
                        .ToList();
                    reason = messages is { Count: > 0 } ? string.Join("; ", messages) : code;
                }
                else if (root["error"] is JsonObject errorObject)
                {
                    code = AsString(errorObject["code"]);
                    reason = AsString(errorObject["message"]) ?? code;
                }
                else if (AsString(root["error"]) is { } flat)
                {
                    reason = flat;
                    code = AsString(root["desc"]);
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON; fall back to the HTTP status below.
        }

        return new SpinwheelException(status, string.IsNullOrWhiteSpace(reason) ? $"Spinwheel answered HTTP {status}." : reason!, code);
    }

    private static string? AsString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;
}
