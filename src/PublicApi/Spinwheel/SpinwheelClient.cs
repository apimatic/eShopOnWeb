using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Calls Spinwheel's REST API over plain HTTP (no SDK).
/// Settings are read on every call, so a rotated key or changed host is picked up without a restart,
/// and HttpClient instances come from IHttpClientFactory so connections and DNS are recycled over time.
/// </summary>
public class SpinwheelClient
{
    public const string HttpClientName = "Spinwheel";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<SpinwheelOptions> _options;
    private readonly ILogger<SpinwheelClient> _logger;

    public SpinwheelClient(IHttpClientFactory httpClientFactory, IOptionsMonitor<SpinwheelOptions> options, ILogger<SpinwheelClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
    }

    /// <summary>GET /v1/users?userId= (standard host). Returns the user with all of their liabilities.</summary>
    public async Task<SpinwheelUser> GetUserAsync(string userId, CancellationToken cancellationToken)
    {
        var user = await SendAsync<SpinwheelUser>(HttpMethod.Get, secure: false,
            $"/v1/users?userId={Uri.EscapeDataString(userId)}", body: null, cancellationToken);
        return user ?? throw new SpinwheelException(null, "Spinwheel returned no data for the user.");
    }

    /// <summary>
    /// PATCH /v1/users/{userId}/{liabilities}/{liabilityId}. Credit cards are updated on the secure host,
    /// every other liability type on the standard host, as the Spinwheel reference specifies per endpoint.
    /// </summary>
    public async Task UpdateLiabilityAsync(SpinwheelLiabilityKind kind, string userId, string liabilityId, object body,
        CancellationToken cancellationToken)
    {
        var collection = kind switch
        {
            SpinwheelLiabilityKind.CreditCard => "creditCards",
            SpinwheelLiabilityKind.StudentLoan => "studentLoans",
            SpinwheelLiabilityKind.AutoLoan => "autoLoans",
            SpinwheelLiabilityKind.HomeLoan => "homeLoans",
            SpinwheelLiabilityKind.PersonalLoan => "personalLoans",
            SpinwheelLiabilityKind.MiscellaneousLiability => "miscellaneousLiabilities",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        await SendAsync<JsonElement>(HttpMethod.Patch, secure: kind == SpinwheelLiabilityKind.CreditCard,
            $"/v1/users/{Uri.EscapeDataString(userId)}/{collection}/{Uri.EscapeDataString(liabilityId)}", body, cancellationToken);
    }

    /// <summary>POST /v1/users/{userId}/liabilities/refresh asking for a real-time balance on each credit card.</summary>
    public async Task<List<SpinwheelRefreshTransaction>> StartBalanceRefreshAsync(string userId, string extRequestId,
        IEnumerable<string> creditCardIds, CancellationToken cancellationToken)
    {
        var body = new
        {
            extRequestId,
            creditCards = creditCardIds.Select(id => new { id, capabilities = new[] { "REALTIME_BALANCE" } }).ToList()
        };
        var transactions = await SendAsync<List<SpinwheelRefreshTransaction>>(HttpMethod.Post, secure: false,
            $"/v1/users/{Uri.EscapeDataString(userId)}/liabilities/refresh", body, cancellationToken);
        return transactions ?? new List<SpinwheelRefreshTransaction>();
    }

    /// <summary>GET /v1/users/{userId}/liabilities/refresh/{extRequestId}.</summary>
    public async Task<List<SpinwheelRefreshTransaction>> GetRefreshStatusAsync(string userId, string extRequestId,
        CancellationToken cancellationToken)
    {
        var transactions = await SendAsync<List<SpinwheelRefreshTransaction>>(HttpMethod.Get, secure: false,
            $"/v1/users/{Uri.EscapeDataString(userId)}/liabilities/refresh/{Uri.EscapeDataString(extRequestId)}", body: null, cancellationToken);
        return transactions ?? new List<SpinwheelRefreshTransaction>();
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, bool secure, string pathAndQuery, object? body,
        CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            _logger.LogError("Spinwheel:ApiKey is not configured.");
            throw new SpinwheelException(null, "The debt manager is not connected to Spinwheel right now.");
        }

        var baseUrl = secure ? options.EffectiveSecureBaseUrl : options.EffectiveBaseUrl;
        var url = baseUrl.TrimEnd('/') + pathAndQuery;

        // Reads are safe to repeat, so one retry smooths over a dropped connection or a Spinwheel blip.
        var attempts = method == HttpMethod.Get ? 2 : 1;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendOnceAsync<T>(method, url, options.ApiKey, body, cancellationToken);
            }
            catch (SpinwheelException ex) when (attempt < attempts && (ex.StatusCode is null || ex.StatusCode >= 500))
            {
                _logger.LogWarning("Spinwheel {Method} {Path} failed ({Reason}); retrying.", method, StripQuery(pathAndQuery), ex.Reason);
                await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
            }
        }
    }

    private async Task<T?> SendOnceAsync<T>(HttpMethod method, string url, string apiKey, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        }

        var client = _httpClientFactory.CreateClient(HttpClientName);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Spinwheel {Method} {Path} timed out.", method, StripQuery(request.RequestUri));
            throw new SpinwheelException(null, "Spinwheel did not answer in time.", inner: ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Spinwheel {Method} {Path} could not be reached.", method, StripQuery(request.RequestUri));
            throw new SpinwheelException(null, "Spinwheel could not be reached.", inner: ex);
        }

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var reason = ExtractReason(content) ?? $"Spinwheel answered {(int)response.StatusCode} {response.ReasonPhrase}.";
                _logger.LogWarning("Spinwheel {Method} {Path} answered {Status}: {Reason}", method, StripQuery(request.RequestUri),
                    (int)response.StatusCode, reason);
                throw new SpinwheelException((int)response.StatusCode, reason, response.Headers.RetryAfter?.Delta);
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return default;
            }

            try
            {
                var envelope = JsonSerializer.Deserialize<SpinwheelEnvelope<T>>(content, JsonOptions);
                return envelope is null ? default : envelope.Data;
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Spinwheel {Method} {Path} returned a body that could not be read.", method, StripQuery(request.RequestUri));
                throw new SpinwheelException(null, "Spinwheel returned a response the debt manager could not read.", inner: ex);
            }
        }
    }

    /// <summary>
    /// Pulls a human-readable reason out of any of Spinwheel's error shapes:
    /// <c>{status:{code,desc,messages:[{desc}]}}</c>, <c>{status:403,error:"..."}</c> or <c>{error:{code}}</c>.
    /// </summary>
    public static string? ExtractReason(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
            {
                var messages = new List<string>();
                if (status.TryGetProperty("messages", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var message in list.EnumerateArray())
                    {
                        if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("desc", out var desc)
                            && desc.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(desc.GetString()))
                        {
                            messages.Add(desc.GetString()!);
                        }
                    }
                }

                if (messages.Count > 0)
                {
                    return string.Join(" ", messages);
                }

                if (status.TryGetProperty("desc", out var statusDesc) && statusDesc.ValueKind == JsonValueKind.String)
                {
                    return statusDesc.GetString();
                }
            }

            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    return error.GetString();
                }

                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                {
                    return code.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON; fall through.
        }

        return null;
    }

    private static string StripQuery(Uri? uri) => uri is null ? string.Empty : uri.GetLeftPart(UriPartial.Path);

    private static string StripQuery(string pathAndQuery)
    {
        var index = pathAndQuery.IndexOf('?');
        return index < 0 ? pathAndQuery : pathAndQuery[..index];
    }
}
