using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(
        HttpClient httpClient,
        IOptions<PayPalOptions> options,
        ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PayPalOrderResponse> CreateOrderAsync(
        PayPalCreateOrderRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        return await SendAsync<PayPalOrderResponse>(
            HttpMethod.Post,
            "/v2/checkout/orders",
            request,
            requestId,
            prefer: "return=representation",
            cancellationToken);
    }

    public async Task<PayPalOrderResponse> AuthorizeOrderAsync(
        string orderId,
        PayPalAuthorizeOrderRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        return await SendAsync<PayPalOrderResponse>(
            HttpMethod.Post,
            $"/v2/checkout/orders/{Escape(orderId)}/authorize",
            request,
            requestId,
            prefer: "return=representation",
            cancellationToken);
    }

    public async Task<PayPalOrderResponse> GetOrderAsync(
        string orderId,
        CancellationToken cancellationToken)
    {
        return await SendAsync<PayPalOrderResponse>(
            HttpMethod.Get,
            $"/v2/checkout/orders/{Escape(orderId)}",
            body: null,
            requestId: null,
            prefer: null,
            cancellationToken);
    }

    public async Task<PayPalAuthorization> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken)
    {
        return await SendAsync<PayPalAuthorization>(
            HttpMethod.Get,
            $"/v2/payments/authorizations/{Escape(authorizationId)}",
            body: null,
            requestId: null,
            prefer: null,
            cancellationToken);
    }

    public async Task<PayPalAuthorization> ReauthorizeAsync(
        string authorizationId,
        PayPalReauthorizeRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        return await SendAsync<PayPalAuthorization>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Escape(authorizationId)}/reauthorize",
            request,
            requestId,
            prefer: "return=representation",
            cancellationToken);
    }

    public async Task<PayPalCapture> CaptureAuthorizationAsync(
        string authorizationId,
        PayPalCaptureRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        return await SendAsync<PayPalCapture>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Escape(authorizationId)}/capture",
            request,
            requestId,
            prefer: "return=representation",
            cancellationToken);
    }

    public async Task<PayPalCapture> GetCaptureAsync(
        string captureId,
        CancellationToken cancellationToken)
    {
        return await SendAsync<PayPalCapture>(
            HttpMethod.Get,
            $"/v2/payments/captures/{Escape(captureId)}",
            body: null,
            requestId: null,
            prefer: null,
            cancellationToken);
    }

    public async Task VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken)
    {
        await SendAsync<object>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Escape(authorizationId)}/void",
            body: null,
            requestId,
            prefer: "return=representation",
            cancellationToken,
            allowEmptyResponse: true);
    }

    public async Task<PayPalRefundResponse> RefundCaptureAsync(
        string captureId,
        PayPalRefundRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        return await SendAsync<PayPalRefundResponse>(
            HttpMethod.Post,
            $"/v2/payments/captures/{Escape(captureId)}/refund",
            request,
            requestId,
            prefer: "return=representation",
            cancellationToken);
    }

    public async Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(
        PayPalCreatePaymentTokenRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        return await SendAsync<PayPalPaymentTokenResponse>(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            request,
            requestId,
            prefer: null,
            cancellationToken);
    }

    public async Task DeletePaymentTokenAsync(
        string tokenId,
        CancellationToken cancellationToken)
    {
        await SendAsync<object>(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Escape(tokenId)}",
            body: null,
            requestId: null,
            prefer: null,
            cancellationToken,
            allowEmptyResponse: true);
    }

    public async Task<PayPalTransactionSearchResponse> SearchTransactionsPageAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var start = from.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var end = to.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var path = "/v1/reporting/transactions" +
                   $"?start_date={Uri.EscapeDataString(start)}" +
                   $"&end_date={Uri.EscapeDataString(end)}" +
                   $"&page={page.ToString(CultureInfo.InvariantCulture)}" +
                   $"&page_size={pageSize.ToString(CultureInfo.InvariantCulture)}" +
                   "&fields=all&balance_affecting_records_only=N";

        return await SendAsync<PayPalTransactionSearchResponse>(
            HttpMethod.Get,
            path,
            body: null,
            requestId: null,
            prefer: null,
            cancellationToken);
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        string? prefer,
        CancellationToken cancellationToken,
        bool allowEmptyResponse = false)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(forceRefresh: attempt > 0, cancellationToken);
            using var request = BuildRequest(method, path, body, requestId, prefer, token);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                continue;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                if (allowEmptyResponse && string.IsNullOrWhiteSpace(content))
                {
                    return default!;
                }

                if (allowEmptyResponse && response.StatusCode == HttpStatusCode.NoContent)
                {
                    return default!;
                }

                if (string.IsNullOrWhiteSpace(content))
                {
                    return default!;
                }

                var result = JsonSerializer.Deserialize<T>(content, JsonOptions);
                if (result is null)
                {
                    throw new PayPalApiException(
                        response.StatusCode,
                        "INVALID_RESPONSE",
                        "PayPal returned an empty or invalid response body.",
                        null,
                        Array.Empty<string>());
                }

                return result;
            }

            throw BuildException(response.StatusCode, content);
        }

        throw new InvalidOperationException("PayPal request failed after retry.");
    }

    private HttpRequestMessage BuildRequest(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        string? prefer,
        string accessToken)
    {
        var baseUrl = _options.ResolveBaseUrl();
        var request = new HttpRequestMessage(method, baseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(requestId))
        {
            request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
        }

        if (!string.IsNullOrWhiteSpace(prefer))
        {
            request.Headers.TryAddWithoutValidation("Prefer", prefer);
        }

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh &&
            !string.IsNullOrWhiteSpace(_accessToken) &&
            DateTimeOffset.UtcNow < _accessTokenExpiresAt)
        {
            return _accessToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh &&
                !string.IsNullOrWhiteSpace(_accessToken) &&
                DateTimeOffset.UtcNow < _accessTokenExpiresAt)
            {
                return _accessToken!;
            }

            if (string.IsNullOrWhiteSpace(_options.ClientId) ||
                string.IsNullOrWhiteSpace(_options.ClientSecret))
            {
                throw new InvalidOperationException(
                    "PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret.");
            }

            var baseUrl = _options.ResolveBaseUrl();
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1/oauth2/token");
            var basic = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new StringContent(
                "grant_type=client_credentials",
                Encoding.UTF8,
                "application/x-www-form-urlencoded");

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildException(response.StatusCode, content);
            }

            var tokenResponse = JsonSerializer.Deserialize<PayPalTokenResponse>(content, JsonOptions);
            if (string.IsNullOrWhiteSpace(tokenResponse?.AccessToken))
            {
                throw new PayPalApiException(
                    response.StatusCode,
                    "INVALID_TOKEN_RESPONSE",
                    "PayPal did not return an access token.",
                    null,
                    Array.Empty<string>());
            }

            _accessToken = tokenResponse.AccessToken;
            var lifetimeSeconds = tokenResponse.ExpiresIn > 0 ? tokenResponse.ExpiresIn : 300;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, lifetimeSeconds - 60));
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private PayPalApiException BuildException(HttpStatusCode statusCode, string content)
    {
        string name = "PAYPAL_ERROR";
        string message = "PayPal request failed.";
        string? debugId = null;
        var issues = new List<string>();

        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                var error = JsonSerializer.Deserialize<PayPalErrorResponse>(content, JsonOptions);
                if (error is not null)
                {
                    name = string.IsNullOrWhiteSpace(error.Name) ? name : error.Name!;
                    message = string.IsNullOrWhiteSpace(error.Message) ? message : error.Message!;
                    debugId = error.DebugId;
                    if (error.Details is not null)
                    {
                        foreach (var detail in error.Details)
                        {
                            if (!string.IsNullOrWhiteSpace(detail.Issue))
                            {
                                issues.Add(string.IsNullOrWhiteSpace(detail.Description)
                                    ? detail.Issue!
                                    : $"{detail.Issue}: {detail.Description}");
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Keep the generic message; never include raw response content in errors.
            }
        }

        _logger.LogWarning(
            "PayPal API error {Status} {Name} debug_id={DebugId}",
            (int)statusCode,
            name,
            debugId);

        throw new PayPalApiException(statusCode, name, message, debugId, issues);
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);
    private sealed class PayPalTokenResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }
    }
}
