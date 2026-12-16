using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalErrorDetail = Microsoft.eShopWeb.ApplicationCore.Exceptions.PayPalErrorDetail;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private const string TokenPath = "/v1/oauth2/token";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly IOptionsMonitor<PayPalOptions> _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(
        IOptionsMonitor<PayPalOptions> options,
        ILogger<PayPalClient> logger)
    {
        _options = options;
        _logger = logger;
    }

    public Task<PayPalOrderResponse> CreateOrderAsync(PayPalCreateOrderRequest request, string requestId, CancellationToken cancellationToken)
        => SendJsonAsync<PayPalOrderResponse>(HttpMethod.Post, "/v2/checkout/orders", request, requestId, false, cancellationToken);

    public Task<PayPalOrderResponse> AuthorizeOrderAsync(string paypalOrderId, PayPalAuthorizeOrderRequest request, string requestId, CancellationToken cancellationToken)
        => SendJsonAsync<PayPalOrderResponse>(HttpMethod.Post, $"/v2/checkout/orders/{Uri.EscapeDataString(paypalOrderId)}/authorize", request, requestId, true, cancellationToken);

    public Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
        => SendJsonAsync<PayPalAuthorization>(HttpMethod.Get, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}", null, null, true, cancellationToken);

    public Task<PayPalCapture> CaptureAuthorizationAsync(string authorizationId, PayPalCaptureRequest request, string requestId, CancellationToken cancellationToken)
        => SendJsonAsync<PayPalCapture>(HttpMethod.Post, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture", request, requestId, true, cancellationToken);

    public Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, PayPalReauthorizeRequest request, string requestId, CancellationToken cancellationToken)
        => SendJsonAsync<PayPalAuthorization>(HttpMethod.Post, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize", request, requestId, true, cancellationToken);

    public async Task<PayPalAuthorization?> VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken)
    {
        using var response = await SendWithAuthAsync(HttpMethod.Post, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void", null, requestId, true, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(content)
            ? null
            : JsonSerializer.Deserialize<PayPalAuthorization>(content, JsonOptions);
    }

    public Task<PayPalCapture> GetCaptureAsync(string captureId, CancellationToken cancellationToken)
        => SendJsonAsync<PayPalCapture>(HttpMethod.Get, $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}", null, null, true, cancellationToken);

    public Task<PayPalRefund> RefundCaptureAsync(string captureId, PayPalRefundRequest request, string requestId, CancellationToken cancellationToken)
        => SendJsonAsync<PayPalRefund>(HttpMethod.Post, $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund", request, requestId, true, cancellationToken);

    public Task<PayPalRefund> GetRefundAsync(string refundId, CancellationToken cancellationToken)
        => SendJsonAsync<PayPalRefund>(HttpMethod.Get, $"/v2/payments/refunds/{Uri.EscapeDataString(refundId)}", null, null, true, cancellationToken);

    public Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(PayPalCreatePaymentTokenRequest request, string requestId, CancellationToken cancellationToken)
        => SendJsonAsync<PayPalPaymentTokenResponse>(HttpMethod.Post, "/v3/vault/payment-tokens", request, requestId, false, cancellationToken);

    public Task<PayPalPaymentTokenResponse> GetPaymentTokenAsync(string tokenId, CancellationToken cancellationToken)
        => SendJsonAsync<PayPalPaymentTokenResponse>(HttpMethod.Get, $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}", null, null, false, cancellationToken);

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        using var response = await SendWithAuthAsync(HttpMethod.Delete, $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}", null, null, false, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent || response.StatusCode == HttpStatusCode.OK)
        {
            return;
        }

        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken cancellationToken)
    {
        var startValue = Uri.EscapeDataString(FormatRfc3339(start));
        var endValue = Uri.EscapeDataString(FormatRfc3339(end));
        var path = $"/v1/reporting/transactions?start_date={startValue}&end_date={endValue}&page={page}&page_size={pageSize}&fields=transaction_info";
        return await SendJsonAsync<PayPalTransactionSearchResponse>(HttpMethod.Get, path, null, null, false, cancellationToken);
    }

    private async Task<T> SendJsonAsync<T>(HttpMethod method, string path, object? body, string? requestId, bool preferRepresentation, CancellationToken cancellationToken)
    {
        using var response = await SendWithAuthAsync(method, path, body, requestId, preferRepresentation, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new PayPalApiException((int)response.StatusCode, "EMPTY_RESPONSE", "PayPal returned an empty response body.");
        }

        var result = JsonSerializer.Deserialize<T>(content, JsonOptions);
        if (result is null)
        {
            throw new PayPalApiException((int)response.StatusCode, "INVALID_RESPONSE", "PayPal returned an unreadable response body.");
        }

        return result;
    }

    private async Task<HttpResponseMessage> SendWithAuthAsync(HttpMethod method, string path, object? body, string? requestId, bool preferRepresentation, CancellationToken cancellationToken)
    {
        var client = _httpClient;
        var url = BuildUrl(path);
        var payload = body is null ? null : JsonSerializer.Serialize(body, JsonOptions);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(cancellationToken);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrWhiteSpace(requestId))
            {
                request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
            }
            if (preferRepresentation)
            {
                request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
            }
            if (payload is not null)
            {
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            }

            var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                InvalidateToken(token);
                continue;
            }

            _logger.LogInformation("PayPal {Method} {Path} returned {StatusCode}", method.Method, SanitizePath(path), (int)response.StatusCode);
            return response;
        }

        throw new PayPalApiException(502, "AUTHENTICATION_FAILED", "Unable to authenticate with PayPal.");
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
            {
                return _accessToken;
            }

            var options = GetValidatedOptions();
            var client = _httpClient;
            var url = BuildUrl(TokenPath);
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ClientId}:{options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new StringContent("grant_type=client_credentials", Encoding.UTF8, "application/x-www-form-urlencoded");

            using var response = await client.SendAsync(request, cancellationToken);
            _logger.LogInformation("PayPal token request returned {StatusCode}", (int)response.StatusCode);
            await EnsureSuccessAsync(response, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var tokenResponse = JsonSerializer.Deserialize<PayPalTokenResponse>(content, JsonOptions);
            if (string.IsNullOrWhiteSpace(tokenResponse?.AccessToken))
            {
                throw new PayPalApiException((int)response.StatusCode, "INVALID_TOKEN_RESPONSE", "PayPal returned no access token.");
            }

            var expiresIn = tokenResponse.ExpiresIn > 0 ? tokenResponse.ExpiresIn : 32400;
            _accessToken = tokenResponse.AccessToken;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, expiresIn - 120));
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateToken(string? token)
    {
        if (token is not null && string.Equals(_accessToken, token, StringComparison.Ordinal))
        {
            _accessToken = null;
            _accessTokenExpiresAt = DateTimeOffset.MinValue;
        }
    }

    private PayPalOptions GetValidatedOptions()
    {
        var options = _options.CurrentValue;
        if (string.IsNullOrWhiteSpace(options.ClientId) || string.IsNullOrWhiteSpace(options.ClientSecret))
        {
            throw new PaymentOperationException(500, "PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret (or PAYPAL_CLIENT_ID / PAYPAL_CLIENT_SECRET).");
        }

        return options;
    }

    private string BuildUrl(string path)
    {
        var options = _options.CurrentValue;
        string baseUrl;
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            baseUrl = options.BaseUrl.Trim();
        }
        else
        {
            var environment = options.Environment?.Trim().ToLowerInvariant();
            baseUrl = environment is "live" or "production"
                ? "https://api-m.paypal.com"
                : "https://api-m.sandbox.paypal.com";
        }

        return baseUrl.TrimEnd('/') + (path.StartsWith('/') ? path : "/" + path);
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        PayPalErrorResponse? error = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(content))
            {
                error = JsonSerializer.Deserialize<PayPalErrorResponse>(content, JsonOptions);
            }
        }
        catch (JsonException)
        {
            // Fall through to a generic error built from the HTTP status.
        }

        var name = string.IsNullOrWhiteSpace(error?.Name) ? $"HTTP_{(int)response.StatusCode}" : error!.Name!;
        var message = string.IsNullOrWhiteSpace(error?.Message) ? response.ReasonPhrase ?? "PayPal request failed." : error!.Message!;
        var details = error?.Details?
            .Select(d => new PayPalErrorDetail
            {
                Field = d.Field,
                Issue = d.Issue,
                Description = d.Description
            })
            .ToList();

        throw new PayPalApiException((int)response.StatusCode, name, message, error?.DebugId, details);
    }

    private static string FormatRfc3339(DateTimeOffset value)
        => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string SanitizePath(string path)
    {
        var question = path.IndexOf('?');
        return question >= 0 ? path.Substring(0, question) : path;
    }

    private sealed class PayPalTokenResponse
    {
        [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
        [JsonPropertyName("token_type")] public string? TokenType { get; set; }
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
    }
}
