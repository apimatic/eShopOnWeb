using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.PayPal;

public class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly PayPalTokenCache _tokenCache;
    private readonly ILogger<PayPalClient> _logger;

    public PayPalClient(HttpClient httpClient, IOptions<PayPalOptions> options, PayPalTokenCache tokenCache, ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _tokenCache = tokenCache;
        _logger = logger;
    }

    public Task<PayPalOrderResponse> CreateOrderAsync(PayPalCreateOrderRequest request, string requestId, CancellationToken cancellationToken = default)
        => SendRequiredAsync<PayPalOrderResponse>(HttpMethod.Post, "/v2/checkout/orders", request, requestId, true, cancellationToken);

    public Task<PayPalAuthorizeOrderResponse> AuthorizeOrderAsync(string orderId, PayPalAuthorizeOrderRequest request, string requestId, CancellationToken cancellationToken = default)
        => SendRequiredAsync<PayPalAuthorizeOrderResponse>(HttpMethod.Post, $"/v2/checkout/orders/{Uri.EscapeDataString(orderId)}/authorize", request, requestId, true, cancellationToken);

    public Task<PayPalCaptureResponse> CaptureAuthorizationAsync(string authorizationId, PayPalCaptureRequest request, string requestId, CancellationToken cancellationToken = default)
        => SendRequiredAsync<PayPalCaptureResponse>(HttpMethod.Post, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture", request, requestId, true, cancellationToken);

    public Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, PayPalReauthorizeRequest request, string requestId, CancellationToken cancellationToken = default)
        => SendRequiredAsync<PayPalAuthorization>(HttpMethod.Post, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize", request, requestId, true, cancellationToken);

    public async Task<PayPalAuthorization?> VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken = default)
        => await SendAsync<PayPalAuthorization>(HttpMethod.Post, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void", null, requestId, false, cancellationToken);

    public Task<PayPalCaptureResponse> GetCaptureAsync(string captureId, CancellationToken cancellationToken = default)
        => SendRequiredAsync<PayPalCaptureResponse>(HttpMethod.Get, $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}", null, null, false, cancellationToken);

    public Task<PayPalRefundResponse> RefundCaptureAsync(string captureId, PayPalRefundRequest request, string requestId, CancellationToken cancellationToken = default)
        => SendRequiredAsync<PayPalRefundResponse>(HttpMethod.Post, $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund", request, requestId, true, cancellationToken);

    public Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(PayPalCreatePaymentTokenRequest request, string requestId, CancellationToken cancellationToken = default)
        => SendRequiredAsync<PayPalPaymentTokenResponse>(HttpMethod.Post, "/v3/vault/payment-tokens", request, requestId, false, cancellationToken);

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default)
    {
        await SendAsync<object>(HttpMethod.Delete, $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}", null, null, false, cancellationToken);
    }

    public Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(string startDate, string endDate, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        var path = $"/v1/reporting/transactions?start_date={Uri.EscapeDataString(startDate)}&end_date={Uri.EscapeDataString(endDate)}&fields=transaction_info&balance_affecting_records_only=N&page={page}&page_size={pageSize}";
        return SendRequiredAsync<PayPalTransactionSearchResponse>(HttpMethod.Get, path, null, null, false, cancellationToken);
    }

    private async Task<T> SendRequiredAsync<T>(HttpMethod method, string path, object? body, string? requestId, bool preferRepresentation, CancellationToken cancellationToken)
    {
        var result = await SendAsync<T>(method, path, body, requestId, preferRepresentation, cancellationToken);
        if (result is null)
        {
            throw new PayPalApiException(500, "EMPTY_RESPONSE", "PayPal returned an empty response.");
        }
        return result;
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, string? requestId, bool preferRepresentation, CancellationToken cancellationToken)
    {
        var accessToken = await GetAccessTokenAsync(cancellationToken);
        var baseUrl = _options.ResolveBaseUrl();
        var uri = new Uri(baseUrl + path);

        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(requestId))
        {
            request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
        }

        if (preferRepresentation)
        {
            request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
        }

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var error = BuildError(response.StatusCode, responseBody, response.ReasonPhrase);
            _logger.LogWarning("PayPal {Method} {Path} failed with HTTP {StatusCode}: {ErrorName} ({DebugId})",
                method.Method, path, (int)response.StatusCode, error.ErrorName, error.DebugId);
            throw error;
        }

        if (response.StatusCode == HttpStatusCode.NoContent || string.IsNullOrWhiteSpace(responseBody))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to deserialize PayPal response for {Method} {Path}", method.Method, path);
            throw new PayPalApiException((int)response.StatusCode, "INVALID_RESPONSE", "PayPal returned a response that could not be parsed.");
        }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (_tokenCache.TryGetToken(out var cached))
        {
            return cached;
        }

        await _tokenCache.Semaphore.WaitAsync(cancellationToken);
        try
        {
            if (_tokenCache.TryGetToken(out cached))
            {
                return cached;
            }

            if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
            {
                throw new InvalidOperationException("PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret.");
            }

            var baseUrl = _options.ResolveBaseUrl();
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUrl + "/v1/oauth2/token"));
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var error = BuildError(response.StatusCode, responseBody, response.ReasonPhrase);
                _logger.LogWarning("PayPal token request failed with HTTP {StatusCode}: {ErrorName}",
                    (int)response.StatusCode, error.ErrorName);
                throw error;
            }

            PayPalOAuthTokenResponse? tokenResponse;
            try
            {
                tokenResponse = JsonSerializer.Deserialize<PayPalOAuthTokenResponse>(responseBody, JsonOptions);
            }
            catch (JsonException)
            {
                throw new PayPalApiException((int)response.StatusCode, "INVALID_RESPONSE", "PayPal returned an invalid token response.");
            }

            if (string.IsNullOrWhiteSpace(tokenResponse?.AccessToken))
            {
                throw new PayPalApiException((int)response.StatusCode, "INVALID_RESPONSE", "PayPal token response did not include an access token.");
            }

            _tokenCache.SetToken(tokenResponse.AccessToken!, tokenResponse.ExpiresIn);
            return tokenResponse.AccessToken!;
        }
        finally
        {
            _tokenCache.Semaphore.Release();
        }
    }

    private static PayPalApiException BuildError(HttpStatusCode statusCode, string responseBody, string? reasonPhrase)
    {
        var code = (int)statusCode;
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return new PayPalApiException(code, statusCode.ToString(), reasonPhrase ?? "PayPal request failed.");
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<PayPalErrorResponse>(responseBody, JsonOptions);
            if (parsed is not null)
            {
                var name = parsed.Name ?? parsed.Error ?? statusCode.ToString();
                var message = parsed.Message ?? parsed.ErrorDescription ?? reasonPhrase ?? "PayPal request failed.";
                var issues = parsed.Details?
                    .Select(d =>
                    {
                        if (!string.IsNullOrWhiteSpace(d.Issue) && !string.IsNullOrWhiteSpace(d.Description))
                        {
                            return $"{d.Issue}: {d.Description}";
                        }
                        return d.Issue ?? d.Description ?? d.Field;
                    })
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .ToList();
                return new PayPalApiException(code, name, message, parsed.DebugId, issues);
            }
        }
        catch (JsonException)
        {
            // fall through to raw message
        }

        return new PayPalApiException(code, statusCode.ToString(), responseBody.Length > 500 ? responseBody.Substring(0, 500) : responseBody);
    }
}
