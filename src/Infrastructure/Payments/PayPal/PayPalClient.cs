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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

public class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalClient> _logger;
    private readonly string _baseUrl;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(HttpClient httpClient, IOptions<PayPalSettings> settings, ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
        _baseUrl = ResolveBaseUrl(_settings);
    }

    private static string ResolveBaseUrl(PayPalSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            return settings.BaseUrl!.Trim().TrimEnd('/');
        }

        var environment = (settings.Environment ?? string.Empty).Trim().ToLowerInvariant();
        if (environment is "live" or "production")
        {
            return "https://api-m.paypal.com";
        }

        return "https://api-m.sandbox.paypal.com";
    }

    private string BuildUrl(string relativePath)
    {
        return $"{_baseUrl}/{relativePath.TrimStart('/')}";
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return _accessToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _accessToken!;
            }

            if (string.IsNullOrWhiteSpace(_settings.ClientId) || string.IsNullOrWhiteSpace(_settings.ClientSecret))
            {
                throw new PayPalApiException(
                    HttpStatusCode.InternalServerError,
                    "PayPal credentials are not configured. Configure PayPal:ClientId and PayPal:ClientSecret.",
                    "PAYPAL_CONFIGURATION_MISSING");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/v1/oauth2/token"));
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ClientId}:{_settings.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw CreateTokenException(response.StatusCode, content);
            }

            var tokenResponse = JsonSerializer.Deserialize<PayPalTokenResponse>(content, JsonOptions)
                ?? throw new PayPalApiException(HttpStatusCode.BadGateway, "PayPal returned an empty token response.", "INVALID_TOKEN_RESPONSE");

            if (string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                throw new PayPalApiException(HttpStatusCode.BadGateway, "PayPal token response did not contain an access token.", "INVALID_TOKEN_RESPONSE");
            }

            _accessToken = tokenResponse.AccessToken;
            var expiresIn = tokenResponse.ExpiresIn > 60 ? tokenResponse.ExpiresIn - 60 : Math.Max(tokenResponse.ExpiresIn, 30);
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private PayPalApiException CreateTokenException(HttpStatusCode statusCode, string content)
    {
        string? errorName = null;
        string? description = null;
        string? debugId = null;
        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var errorElement))
            {
                errorName = errorElement.GetString();
            }
            if (root.TryGetProperty("error_description", out var descriptionElement))
            {
                description = descriptionElement.GetString();
            }
            if (root.TryGetProperty("name", out var nameElement))
            {
                errorName ??= nameElement.GetString();
            }
            if (root.TryGetProperty("message", out var messageElement))
            {
                description ??= messageElement.GetString();
            }
            if (root.TryGetProperty("debug_id", out var debugElement))
            {
                debugId = debugElement.GetString();
            }
        }
        catch
        {
            // Do not include raw response content in errors.
        }

        var message = "PayPal authentication failed.";
        if (!string.IsNullOrWhiteSpace(description))
        {
            message += $" {description}";
        }

        _logger.LogWarning("PayPal token request failed with {StatusCode} {ErrorName} debug_id={DebugId}", statusCode, errorName, debugId);
        return new PayPalApiException(statusCode, message, errorName, debugId);
    }

    private async Task<string?> SendAsync(
        HttpMethod method,
        string relativePath,
        object? body,
        IDictionary<string, string>? headers,
        CancellationToken cancellationToken,
        bool acceptNotFound = false)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(cancellationToken);
            using var request = new HttpRequestMessage(method, BuildUrl(relativePath));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (headers != null)
            {
                foreach (var header in headers)
                {
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            if (body != null)
            {
                var json = JsonSerializer.Serialize(body, JsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _accessToken = null;
                _tokenExpiresAt = DateTimeOffset.MinValue;
                continue;
            }

            if (acceptNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw CreateApiException(method, relativePath, response.StatusCode, content);
            }

            return content;
        }

        throw new PayPalApiException(HttpStatusCode.Unauthorized, "PayPal rejected the request after token refresh.", "UNAUTHORIZED");
    }

    private PayPalApiException CreateApiException(HttpMethod method, string relativePath, HttpStatusCode statusCode, string content)
    {
        string? errorName = null;
        string? message = null;
        string? debugId = null;
        var issues = new List<string>();

        try
        {
            var error = JsonSerializer.Deserialize<PayPalErrorResponse>(content, JsonOptions);
            if (error != null)
            {
                errorName = error.Name;
                message = error.Message;
                debugId = error.DebugId;
                if (error.Details != null)
                {
                    foreach (var detail in error.Details)
                    {
                        var issue = detail.Issue ?? detail.Description;
                        if (!string.IsNullOrWhiteSpace(issue))
                        {
                            issues.Add(issue!);
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed error payloads; never echo raw content.
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = $"PayPal API request failed with HTTP {(int)statusCode}.";
        }

        _logger.LogWarning(
            "PayPal API {Method} {Path} failed with {StatusCode} {ErrorName} debug_id={DebugId} issues={Issues}",
            method,
            relativePath,
            statusCode,
            errorName,
            debugId,
            string.Join(",", issues));

        return new PayPalApiException(statusCode, message!, errorName, debugId, issues);
    }

    private static T Deserialize<T>(string? content, string operation)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new PayPalApiException(HttpStatusCode.BadGateway, $"PayPal returned an empty response for {operation}.", "EMPTY_RESPONSE");
        }

        var result = JsonSerializer.Deserialize<T>(content, JsonOptions);
        if (result == null)
        {
            throw new PayPalApiException(HttpStatusCode.BadGateway, $"PayPal returned an invalid response for {operation}.", "INVALID_RESPONSE");
        }
        return result;
    }

    public async Task<PayPalOrderResponse> CreateOrderAsync(PayPalCreateOrderRequest request, string? requestId, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>
        {
            ["Prefer"] = "return=representation"
        };
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            headers["PayPal-Request-Id"] = requestId!;
        }

        var content = await SendAsync(HttpMethod.Post, "/v2/checkout/orders", request, headers, cancellationToken);
        return Deserialize<PayPalOrderResponse>(content, "create order");
    }

    public async Task<PayPalOrderResponse> GetOrderAsync(string orderId, CancellationToken cancellationToken)
    {
        var content = await SendAsync(HttpMethod.Get, $"/v2/checkout/orders/{Uri.EscapeDataString(orderId)}", null, null, cancellationToken);
        return Deserialize<PayPalOrderResponse>(content, "get order");
    }

    public async Task<PayPalAuthorization> AuthorizeOrderAsync(string orderId, string? requestId, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>
        {
            ["Prefer"] = "return=representation"
        };
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            headers["PayPal-Request-Id"] = requestId!;
        }

        var content = await SendAsync(
            HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(orderId)}/authorize",
            new PayPalAuthorizeRequest(),
            headers,
            cancellationToken);

        var response = Deserialize<PayPalOrderResponse>(content, "authorize order");
        if (string.Equals(response.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase)
            || response.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true)
        {
            throw new PayPalApiException(
                HttpStatusCode.UnprocessableEntity,
                "PayPal requires shopper approval in a browser (payer action) to complete this card payment. This API does not support an approval round-trip.",
                "PAYER_ACTION_REQUIRED");
        }

        var authorization = response.PurchaseUnits?
            .SelectMany(pu => pu.Payments?.Authorizations ?? new List<PayPalAuthorization>())
            .FirstOrDefault();

        if (authorization != null)
        {
            return authorization;
        }

        throw new PayPalApiException(HttpStatusCode.BadGateway, "PayPal order authorization response did not include an authorization.", "MISSING_AUTHORIZATION");
    }

    public async Task<PayPalCapture> CaptureAuthorizationAsync(string authorizationId, PayPalCaptureRequest request, string? requestId, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>
        {
            ["Prefer"] = "return=representation"
        };
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            headers["PayPal-Request-Id"] = requestId!;
        }

        var content = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            request,
            headers,
            cancellationToken);
        return Deserialize<PayPalCapture>(content, "capture authorization");
    }

    public async Task<PayPalCapture> GetCaptureAsync(string captureId, CancellationToken cancellationToken)
    {
        var content = await SendAsync(HttpMethod.Get, $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}", null, null, cancellationToken);
        return Deserialize<PayPalCapture>(content, "get capture");
    }

    public async Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, PayPalReauthorizeRequest request, string? requestId, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>
        {
            ["Prefer"] = "return=representation"
        };
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            headers["PayPal-Request-Id"] = requestId!;
        }

        var content = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            request,
            headers,
            cancellationToken);
        return Deserialize<PayPalAuthorization>(content, "reauthorize authorization");
    }

    public async Task<PayPalAuthorization?> VoidAuthorizationAsync(string authorizationId, string? requestId, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>
        {
            ["Prefer"] = "return=representation"
        };
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            headers["PayPal-Request-Id"] = requestId!;
        }

        var content = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            headers,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        return Deserialize<PayPalAuthorization>(content, "void authorization");
    }

    public async Task<PayPalRefundResponse> RefundCaptureAsync(string captureId, PayPalRefundRequest request, string? requestId, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>
        {
            ["Prefer"] = "return=representation"
        };
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            headers["PayPal-Request-Id"] = requestId!;
        }

        var content = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            request,
            headers,
            cancellationToken);
        return Deserialize<PayPalRefundResponse>(content, "refund capture");
    }

    public async Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(PayPalPaymentTokenRequest request, string? requestId, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            headers["PayPal-Request-Id"] = requestId!;
        }

        var content = await SendAsync(HttpMethod.Post, "/v3/vault/payment-tokens", request, headers, cancellationToken);
        return Deserialize<PayPalPaymentTokenResponse>(content, "create payment token");
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        await SendAsync(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
            null,
            null,
            cancellationToken,
            acceptNotFound: true);
    }

    public async Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var start = fromUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var end = toUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var query = $"start_date={Uri.EscapeDataString(start)}&end_date={Uri.EscapeDataString(end)}&page_size={pageSize}&page={page}";
        var content = await SendAsync(HttpMethod.Get, $"/v1/reporting/transactions?{query}", null, null, cancellationToken);
        return Deserialize<PayPalTransactionSearchResponse>(content, "search transactions");
    }
}




