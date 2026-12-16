using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.Infrastructure.PayPal;

public class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly PayPalSettings _settings;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt;

    public PayPalClient(PayPalSettings settings)
    {
        _settings = settings;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(100)
        };
    }

    public async Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(PayPalCreatePaymentTokenRequest request,
        string? requestId, CancellationToken cancellationToken = default)
    {
        var text = await SendRawAsync(HttpMethod.Post, "/v3/vault/payment-tokens", request, requestId,
            "create payment token", false, cancellationToken);
        return Deserialize<PayPalPaymentTokenResponse>(text, "create payment token");
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default)
    {
        await SendRawAsync(HttpMethod.Delete, $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
            null, null, "delete payment token", false, cancellationToken);
    }

    public async Task<PayPalOrderResponse> CreateOrderAsync(PayPalCreateOrderRequest request, string? requestId,
        CancellationToken cancellationToken = default)
    {
        var text = await SendRawAsync(HttpMethod.Post, "/v2/checkout/orders", request, requestId,
            "create order", true, cancellationToken);
        return Deserialize<PayPalOrderResponse>(text, "create order");
    }

    public async Task<PayPalOrderResponse> GetOrderAsync(string payPalOrderId,
        CancellationToken cancellationToken = default)
    {
        var text = await SendRawAsync(HttpMethod.Get,
            $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}", null, null, "get order", false,
            cancellationToken);
        return Deserialize<PayPalOrderResponse>(text, "get order");
    }

    public async Task<PayPalOrderResponse> AuthorizeOrderAsync(string payPalOrderId,
        PayPalAuthorizeOrderRequest request, string? requestId, CancellationToken cancellationToken = default)
    {
        var text = await SendRawAsync(HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize", request, requestId,
            "authorize order", true, cancellationToken);
        return Deserialize<PayPalOrderResponse>(text, "authorize order");
    }

    public async Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId,
        CancellationToken cancellationToken = default)
    {
        var text = await SendRawAsync(HttpMethod.Get,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}", null, null,
            "get authorization", false, cancellationToken);
        return Deserialize<PayPalAuthorization>(text, "get authorization");
    }

    public async Task<PayPalCapture> CaptureAuthorizationAsync(string authorizationId,
        PayPalCaptureAuthorizationRequest request, string? requestId, CancellationToken cancellationToken = default)
    {
        var text = await SendRawAsync(HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture", request, requestId,
            "capture authorization", true, cancellationToken);
        return Deserialize<PayPalCapture>(text, "capture authorization");
    }

    public async Task<PayPalAuthorization> ReauthorizePaymentAsync(string authorizationId,
        PayPalReauthorizeRequest request, string? requestId, CancellationToken cancellationToken = default)
    {
        var text = await SendRawAsync(HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize", request, requestId,
            "reauthorize payment", true, cancellationToken);
        return Deserialize<PayPalAuthorization>(text, "reauthorize payment");
    }

    public async Task VoidAuthorizationAsync(string authorizationId, string? requestId,
        CancellationToken cancellationToken = default)
    {
        await SendRawAsync(HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void", null, requestId,
            "void authorization", false, cancellationToken);
    }

    public async Task<PayPalRefundResponse> RefundCaptureAsync(string captureId, PayPalRefundRequest request,
        string? requestId, CancellationToken cancellationToken = default)
    {
        var text = await SendRawAsync(HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund", request, requestId,
            "refund capture", true, cancellationToken);
        return Deserialize<PayPalRefundResponse>(text, "refund capture");
    }

    public async Task<PayPalTransactionSearchResult> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        const int pageSize = 500;
        var result = new PayPalTransactionSearchResult();
        var end = to.ToUniversalTime();
        var cursor = from.ToUniversalTime();

        while (cursor <= end)
        {
            var windowEnd = cursor.AddDays(30);
            if (windowEnd > end)
            {
                windowEnd = end;
            }

            var page = 1;
            var totalPages = int.MaxValue;
            while (page <= totalPages)
            {
                var query =
                    $"start_date={Uri.EscapeDataString(FormatDate(cursor))}" +
                    $"&end_date={Uri.EscapeDataString(FormatDate(windowEnd))}" +
                    $"&fields=transaction_info&page_size={pageSize}&page={page}";
                var text = await SendRawAsync(HttpMethod.Get, $"/v1/reporting/transactions?{query}", null, null,
                    "transaction search", false, cancellationToken);
                var response = Deserialize<PayPalTransactionSearchResponse>(text, "transaction search");
                var details = response.TransactionDetails ?? new List<PayPalTransactionDetail>();
                result.Transactions.AddRange(details);

                if (response.TotalPages.HasValue && response.TotalPages.Value > 0)
                {
                    totalPages = response.TotalPages.Value;
                }
                else if (response.TotalItems.HasValue && response.TotalItems.Value > 0)
                {
                    totalPages = (int)Math.Ceiling(response.TotalItems.Value / (double)pageSize);
                }
                else if (details.Count < pageSize)
                {
                    break;
                }
                else
                {
                    totalPages = page + 1;
                }

                page++;
            }

            if (windowEnd >= end)
            {
                break;
            }
            cursor = windowEnd.AddSeconds(1);
        }

        return result;
    }

    private static string FormatDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    private async Task<string> SendRawAsync(HttpMethod method, string path, object? body, string? requestId,
        string operation, bool includePrefer, CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        var url = $"{GetBaseUrl()}{path}";

        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
        }
        if (includePrefer)
        {
            request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
        }
        if (body != null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new PayPalApiException(502, operation, "NETWORK_ERROR", ex.Message, null);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw ParseApiException(operation, (int)response.StatusCode, text);
            }
            return text;
        }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _accessToken;
            }

            if (string.IsNullOrWhiteSpace(_settings.ClientId) || string.IsNullOrWhiteSpace(_settings.ClientSecret))
            {
                throw new InvalidOperationException(
                    "PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret.");
            }

            var credentials = Convert.ToBase64String(
                Encoding.ASCII.GetBytes($"{_settings.ClientId}:{_settings.ClientSecret}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{GetBaseUrl()}/v1/oauth2/token");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                throw new PayPalApiException(502, "authentication", "NETWORK_ERROR", ex.Message, null);
            }

            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    throw ParseTokenException((int)response.StatusCode, text);
                }

                var token = Deserialize<OAuthTokenResponse>(text, "authentication");
                if (string.IsNullOrWhiteSpace(token.AccessToken))
                {
                    throw new PayPalApiException(502, "authentication", "INVALID_RESPONSE",
                        "PayPal did not return an access token.", null);
                }

                var lifetime = token.ExpiresIn > 60 ? token.ExpiresIn - 60 : Math.Max(1, token.ExpiresIn);
                _accessToken = token.AccessToken;
                _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetime);
                return _accessToken;
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            return _settings.BaseUrl!.TrimEnd('/');
        }

        var environment = (_settings.Environment ?? string.Empty).Trim().ToLowerInvariant();
        return environment switch
        {
            "sandbox" => "https://api-m.sandbox.paypal.com",
            "live" or "production" => "https://api-m.paypal.com",
            _ => throw new InvalidOperationException(
                "PayPal:Environment must be 'sandbox' or 'live' (or PayPal:BaseUrl must be set).")
        };
    }

    private static T Deserialize<T>(string text, string operation)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new PayPalApiException(502, operation, "EMPTY_RESPONSE",
                "PayPal returned an empty response.", null);
        }

        try
        {
            var value = JsonSerializer.Deserialize<T>(text, JsonOptions);
            if (value is null)
            {
                throw new PayPalApiException(502, operation, "INVALID_RESPONSE",
                    "PayPal returned an empty JSON document.", null);
            }
            return value;
        }
        catch (JsonException ex)
        {
            throw new PayPalApiException(502, operation, "INVALID_RESPONSE",
                $"Could not parse PayPal response: {ex.Message}", null);
        }
    }

    private static PayPalApiException ParseApiException(string operation, int statusCode, string text)
    {
        PayPalErrorResponse? error = null;
        try
        {
            error = JsonSerializer.Deserialize<PayPalErrorResponse>(text, JsonOptions);
        }
        catch (JsonException)
        {
            // Ignore malformed error bodies; never echo raw bodies that could contain sensitive data.
        }

        return new PayPalApiException(statusCode, operation, error?.Name, error?.Message, error?.DebugId,
            error?.Details);
    }

    private static PayPalApiException ParseTokenException(int statusCode, string text)
    {
        string? name = null;
        string? message = null;
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.TryGetProperty("error", out var error))
            {
                name = error.GetString();
            }
            if (document.RootElement.TryGetProperty("error_description", out var description))
            {
                message = description.GetString();
            }
        }
        catch (JsonException)
        {
            // Ignore malformed error bodies.
        }

        return new PayPalApiException(statusCode, "authentication", name, message, null);
    }

    private class OAuthTokenResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("token_type")]
        public string? TokenType { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }

        [JsonPropertyName("scope")]
        public string? Scope { get; set; }
    }
}
