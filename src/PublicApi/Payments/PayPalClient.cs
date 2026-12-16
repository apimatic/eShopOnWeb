using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(IHttpClientFactory httpClientFactory, IOptions<PayPalSettings> settings, ILogger<PayPalClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings.Value;
        _logger = logger;
    }

    public Task<PayPalOrderResponse> CreateOrderAsync(PayPalCreateOrderRequest request, string requestId, CancellationToken cancellationToken)
    {
        return SendAsync<PayPalOrderResponse>("CreateOrder", HttpMethod.Post, "/v2/checkout/orders", request, requestId, true, cancellationToken);
    }

    public Task<PayPalOrderResponse> GetOrderAsync(string payPalOrderId, CancellationToken cancellationToken)
    {
        var path = $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}";
        return SendAsync<PayPalOrderResponse>("GetOrder", HttpMethod.Get, path, null, null, false, cancellationToken);
    }

    public Task<PayPalOrderResponse> AuthorizeOrderAsync(string payPalOrderId, PayPalAuthorizeOrderRequest request, string requestId, CancellationToken cancellationToken)
    {
        var path = $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize";
        return SendAsync<PayPalOrderResponse>("AuthorizeOrder", HttpMethod.Post, path, request, requestId, true, cancellationToken);
    }

    public Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}";
        return SendAsync<PayPalAuthorization>("GetAuthorization", HttpMethod.Get, path, null, null, false, cancellationToken);
    }

    public Task<PayPalCapture> GetCaptureAsync(string captureId, CancellationToken cancellationToken)
    {
        var path = $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}";
        return SendAsync<PayPalCapture>("GetCapturedPayment", HttpMethod.Get, path, null, null, false, cancellationToken);
    }

    public Task<PayPalCapture> CaptureAuthorizationAsync(string authorizationId, PayPalCaptureRequest request, string requestId, CancellationToken cancellationToken)
    {
        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture";
        return SendAsync<PayPalCapture>("CaptureAuthorizedPayment", HttpMethod.Post, path, request, requestId, true, cancellationToken);
    }

    public Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, PayPalReauthorizeRequest request, string requestId, CancellationToken cancellationToken)
    {
        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize";
        return SendAsync<PayPalAuthorization>("ReauthorizePayment", HttpMethod.Post, path, request, requestId, true, cancellationToken);
    }

    public async Task VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken)
    {
        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void";
        await SendRawAsync("VoidPayment", HttpMethod.Post, path, null, requestId, true, cancellationToken);
    }

    public Task<PayPalRefund> RefundCaptureAsync(string captureId, PayPalRefundRequest request, string requestId, CancellationToken cancellationToken)
    {
        var path = $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund";
        return SendAsync<PayPalRefund>("RefundCapturedPayment", HttpMethod.Post, path, request, requestId, true, cancellationToken);
    }

    public Task<PayPalVaultPaymentTokenResponse> CreatePaymentTokenAsync(PayPalVaultPaymentTokenRequest request, string requestId, CancellationToken cancellationToken)
    {
        return SendAsync<PayPalVaultPaymentTokenResponse>("CreatePaymentToken", HttpMethod.Post, "/v3/vault/payment-tokens", request, requestId, false, cancellationToken);
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        var path = $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}";
        await SendRawAsync("DeletePaymentToken", HttpMethod.Delete, path, null, null, false, cancellationToken);
    }

    public async Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(string startDate, string endDate, int page, int pageSize, CancellationToken cancellationToken)
    {
        var path = $"/v1/reporting/transactions?start_date={Uri.EscapeDataString(startDate)}&end_date={Uri.EscapeDataString(endDate)}&fields=transaction_info&page_size={pageSize}&page={page}";
        var response = await SendAsync<PayPalTransactionSearchResponse>("SearchTransactions", HttpMethod.Get, path, null, null, false, cancellationToken);
        return response;
    }

    private async Task<T> SendAsync<T>(string operation, HttpMethod method, string path, object? body, string? requestId, bool preferRepresentation, CancellationToken cancellationToken) where T : class
    {
        var payload = await SendRawAsync(operation, method, path, body, requestId, preferRepresentation, cancellationToken);
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new PayPalApiException(operation, 502, "EMPTY_RESPONSE", "PayPal returned an empty response.", null, null);
        }
        return JsonSerializer.Deserialize<T>(payload, JsonOptions) ?? throw new PayPalApiException(operation, 502, "INVALID_RESPONSE", "PayPal returned an empty or invalid response.", null, null);
    }

    private async Task<string?> SendRawAsync(string operation, HttpMethod method, string path, object? body, string? requestId, bool preferRepresentation, CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        var httpClient = _httpClientFactory.CreateClient("PayPal");
        var baseUrl = _settings.GetBaseUrl();
        using var request = new HttpRequestMessage(method, $"{baseUrl}{path}");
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
        if (body != null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw BuildApiException(operation, response.StatusCode, responseBody);
        }
        return responseBody;
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return _accessToken!;
        }

        if (string.IsNullOrWhiteSpace(_settings.ClientId) || string.IsNullOrWhiteSpace(_settings.ClientSecret))
        {
            throw new InvalidOperationException("PayPal:ClientId and PayPal:ClientSecret must be configured.");
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _accessToken!;
            }

            var httpClient = _httpClientFactory.CreateClient("PayPal");
            var baseUrl = _settings.GetBaseUrl();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token");
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ClientId}:{_settings.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            using var response = await httpClient.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildApiException("oauth2.token", response.StatusCode, responseBody);
            }

            var tokenResponse = JsonSerializer.Deserialize<PayPalOAuthTokenResponse>(responseBody, JsonOptions);
            if (tokenResponse == null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                throw new PayPalApiException("oauth2.token", (int)response.StatusCode, "INVALID_TOKEN_RESPONSE", "PayPal returned no access token.", null, null);
            }

            _accessToken = tokenResponse.AccessToken;
            var lifetimeSeconds = Math.Max(30, tokenResponse.ExpiresIn - 60);
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetimeSeconds);
            return _accessToken!;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private PayPalApiException BuildApiException(string operation, System.Net.HttpStatusCode statusCode, string responseBody)
    {
        PayPalErrorResponse? error = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                error = JsonSerializer.Deserialize<PayPalErrorResponse>(responseBody, JsonOptions);
            }
        }
        catch (JsonException)
        {
            // Fall through to a generic message below.
        }

        var name = error?.Name ?? error?.Error;
        var message = error?.Message ?? error?.ErrorDescription;
        if (string.IsNullOrWhiteSpace(message))
        {
            message = string.IsNullOrWhiteSpace(responseBody) ? $"PayPal returned HTTP {(int)statusCode}." : "PayPal rejected the request.";
        }
        var issues = error?.Details?.Select(d => string.IsNullOrWhiteSpace(d.Issue) ? d.Description : d.Issue).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToList();

        _logger.LogWarning("PayPal operation {Operation} failed with HTTP {StatusCode}, error {ErrorName}, debug id {DebugId}.", operation, (int)statusCode, name, error?.DebugId);
        return new PayPalApiException(operation, (int)statusCode, name, message, error?.DebugId, issues);
    }
}



