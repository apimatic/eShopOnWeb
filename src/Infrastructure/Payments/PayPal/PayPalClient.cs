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
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

public class PayPalClient : IPayPalClient
{
    private const string SandboxBaseUrl = "https://api-m.sandbox.paypal.com";
    private const string LiveBaseUrl = "https://api-m.paypal.com";

    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _cachedToken;
    private DateTimeOffset _cachedTokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(
        HttpClient httpClient,
        IOptions<PayPalOptions> options,
        ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    private string BaseUrl
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
            {
                return _options.BaseUrl.TrimEnd('/');
            }

            var environment = (_options.Environment ?? string.Empty).Trim();
            if (environment.Equals("live", StringComparison.OrdinalIgnoreCase) ||
                environment.Equals("production", StringComparison.OrdinalIgnoreCase))
            {
                return LiveBaseUrl;
            }

            return SandboxBaseUrl;
        }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_cachedToken) &&
            DateTimeOffset.UtcNow < _cachedTokenExpiresAt.AddSeconds(-60))
        {
            return _cachedToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_cachedToken) &&
                DateTimeOffset.UtcNow < _cachedTokenExpiresAt.AddSeconds(-60))
            {
                return _cachedToken!;
            }

            if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
            {
                throw new InvalidOperationException(
                    "PayPal credentials are not configured. Provide PayPal:ClientId and PayPal:ClientSecret via configuration or the PAYPAL_CLIENT_ID and PAYPAL_CLIENT_SECRET environment variables.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/v1/oauth2/token");
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw CreateApiException(response.StatusCode, responseText);
            }

            var token = JsonSerializer.Deserialize<PayPalOAuthToken>(responseText, _jsonOptions);
            if (string.IsNullOrWhiteSpace(token?.AccessToken))
            {
                throw new InvalidOperationException("PayPal token endpoint did not return an access token.");
            }

            _cachedToken = token.AccessToken;
            var lifetimeSeconds = token.ExpiresIn > 0 ? token.ExpiresIn : 300;
            _cachedTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetimeSeconds);
            return _cachedToken!;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateCachedToken(string? token)
    {
        if (!string.IsNullOrEmpty(token) && _cachedToken == token)
        {
            _cachedToken = null;
            _cachedTokenExpiresAt = DateTimeOffset.MinValue;
        }
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var accessToken = await GetAccessTokenAsync(cancellationToken);
            using var request = new HttpRequestMessage(method, $"{BaseUrl}{relativePath}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            if (!string.IsNullOrWhiteSpace(requestId))
            {
                request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
            }

            if (preferRepresentation)
            {
                request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
            }

            if (body != null)
            {
                var json = JsonSerializer.Serialize(body, _jsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var responseText = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                InvalidateCachedToken(accessToken);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw CreateApiException(response.StatusCode, responseText);
            }

            if (string.IsNullOrWhiteSpace(responseText))
            {
                return default;
            }

            return JsonSerializer.Deserialize<T>(responseText, _jsonOptions);
        }

        throw new InvalidOperationException("PayPal request failed after re-authentication.");
    }

    private PayPalApiException CreateApiException(HttpStatusCode statusCode, string responseText)
    {
        PayPalErrorResponse? error = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(responseText))
            {
                error = JsonSerializer.Deserialize<PayPalErrorResponse>(responseText, _jsonOptions);
            }
        }
        catch (JsonException)
        {
            // Keep the generic error below.
        }

        var message = error?.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            message = string.IsNullOrWhiteSpace(responseText)
                ? $"PayPal request failed with HTTP {(int)statusCode}."
                : $"PayPal request failed with HTTP {(int)statusCode}.";
        }

        _logger.LogWarning(
            "PayPal API error {StatusCode} {ErrorName} debug_id={DebugId}: {Message}",
            (int)statusCode,
            error?.Name,
            error?.DebugId,
            message);

        return new PayPalApiException(
            (int)statusCode,
            message,
            error?.Name,
            error?.DebugId,
            error?.Details);
    }

    public Task<PayPalOrderResponse> CreateOrderAsync(
        PayPalCreateOrderRequest request,
        string? requestId,
        CancellationToken cancellationToken = default)
    {
        return SendAsync<PayPalOrderResponse>(
            HttpMethod.Post,
            "/v2/checkout/orders",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken)!;
    }

    public Task<PayPalOrderResponse> GetOrderAsync(string orderId, CancellationToken cancellationToken = default)
    {
        return SendAsync<PayPalOrderResponse>(
            HttpMethod.Get,
            $"/v2/checkout/orders/{Uri.EscapeDataString(orderId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken)!;
    }

    public Task<PayPalOrderResponse> AuthorizeOrderAsync(
        string orderId,
        PayPalOrderAuthorizeRequest request,
        string? requestId,
        CancellationToken cancellationToken = default)
    {
        return SendAsync<PayPalOrderResponse>(
            HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(orderId)}/authorize",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken)!;
    }

    public Task<PayPalAuthorization> ReauthorizePaymentAsync(
        string authorizationId,
        PayPalReauthorizeRequest request,
        string? requestId,
        CancellationToken cancellationToken = default)
    {
        return SendAsync<PayPalAuthorization>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken)!;
    }

    public Task<PayPalCapture> CaptureAuthorizationAsync(
        string authorizationId,
        PayPalCaptureRequest request,
        string? requestId,
        CancellationToken cancellationToken = default)
    {
        return SendAsync<PayPalCapture>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken)!;
    }

    public async Task<PayPalAuthorization?> VoidAuthorizationAsync(
        string authorizationId,
        string? requestId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalAuthorization>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public Task<PayPalRefund> RefundCaptureAsync(
        string captureId,
        PayPalRefundRequest request,
        string? requestId,
        CancellationToken cancellationToken = default)
    {
        return SendAsync<PayPalRefund>(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken)!;
    }

    public Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(
        PayPalCreatePaymentTokenRequest request,
        string? requestId,
        CancellationToken cancellationToken = default)
    {
        return SendAsync<PayPalPaymentTokenResponse>(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            request,
            requestId,
            preferRepresentation: false,
            cancellationToken)!;
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default)
    {
        await SendAsync<object>(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken);
    }

    public async Task<List<PayPalTransactionDetail>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var results = new List<PayPalTransactionDetail>();
        var start = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        if (end <= start)
        {
            end = start.AddSeconds(1);
        }

        var cursor = start;
        while (cursor < end)
        {
            var chunkEnd = cursor.AddDays(30);
            if (chunkEnd > end)
            {
                chunkEnd = end;
            }

            var page = 1;
            while (true)
            {
                var query = $"start_date={Uri.EscapeDataString(FormatPayPalDate(cursor))}" +
                            $"&end_date={Uri.EscapeDataString(FormatPayPalDate(chunkEnd))}" +
                            $"&page={page}&page_size=500";
                var response = await SendAsync<PayPalSearchResponse>(
                    HttpMethod.Get,
                    $"/v1/reporting/transactions?{query}",
                    null,
                    null,
                    preferRepresentation: false,
                    cancellationToken);

                var details = response?.TransactionDetails;
                if (details == null || details.Count == 0)
                {
                    break;
                }

                results.AddRange(details);

                var totalPages = response!.TotalPages ?? 0;
                if (totalPages > 0 && page >= totalPages)
                {
                    break;
                }

                if (totalPages == 0 && details.Count < 500)
                {
                    break;
                }

                page++;
                if (page > 100000)
                {
                    break;
                }
            }

            if (chunkEnd >= end)
            {
                break;
            }

            cursor = chunkEnd;
        }

        return results;
    }

    private static string FormatPayPalDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }
}
