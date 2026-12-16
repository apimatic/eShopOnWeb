using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<PayPalOptions> _optionsMonitor;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(HttpClient httpClient, IOptionsMonitor<PayPalOptions> optionsMonitor, ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _optionsMonitor = optionsMonitor;
        _logger = logger;
    }

    public string BaseUrl
    {
        get
        {
            var options = _optionsMonitor.CurrentValue;
            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                return options.BaseUrl!.TrimEnd('/');
            }

            var environment = options.Environment?.Trim().ToLowerInvariant();
            return environment is "live" or "production"
                ? "https://api-m.paypal.com"
                : "https://api-m.sandbox.paypal.com";
        }
    }

    public string Currency => _optionsMonitor.CurrentValue.Currency ?? throw new PayPalConfigurationException("PayPal:Currency is not configured.");

    public async Task<PayPalOrderResponse> CreateOrderAsync(PayPalOrderRequest request, string requestId, CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalOrderRequest, PayPalOrderResponse>(
            HttpMethod.Post,
            "/v2/checkout/orders",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayPalOrderResponse> AuthorizeOrderAsync(string orderId, PayPalAuthorizeOrderRequest? request, string requestId, CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalAuthorizeOrderRequest, PayPalOrderResponse>(
            HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(orderId)}/authorize",
            request ?? new PayPalAuthorizeOrderRequest(),
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayPalAuthorizationResponse> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        return await SendAsync<object, PayPalAuthorizationResponse>(
            HttpMethod.Get,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayPalAuthorizationResponse> ReauthorizeAuthorizationAsync(string authorizationId, PayPalReauthorizeRequest request, string requestId, CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalReauthorizeRequest, PayPalAuthorizationResponse>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayPalCaptureResponse> CaptureAuthorizationAsync(string authorizationId, PayPalCaptureRequest request, string requestId, CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalCaptureRequest, PayPalCaptureResponse>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayPalAuthorizationResponse?> VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken = default)
    {
        return await SendAsync<object, PayPalAuthorizationResponse>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayPalRefundResponse> RefundCaptureAsync(string captureId, PayPalRefundRequest request, string requestId, CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalRefundRequest, PayPalRefundResponse>(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(PayPalPaymentTokenRequest request, string requestId, CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalPaymentTokenRequest, PayPalPaymentTokenResponse>(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            request,
            requestId,
            preferRepresentation: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task DeletePaymentTokenAsync(string paymentTokenId, CancellationToken cancellationToken = default)
    {
        await SendAsync<object, object>(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(paymentTokenId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(DateTimeOffset startDate, DateTimeOffset endDate, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        var start = Uri.EscapeDataString(startDate.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var end = Uri.EscapeDataString(endDate.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var path = $"/v1/reporting/transactions?start_date={start}&end_date={end}&page_size={pageSize}&page={page}&fields=all";
        return await SendAsync<object, PayPalTransactionSearchResponse>(
            HttpMethod.Get,
            path,
            null,
            null,
            preferRepresentation: false,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResponse> SendAsync<TRequest, TResponse>(
        HttpMethod method,
        string path,
        TRequest? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SendCoreAsync<TRequest, TResponse>(method, path, body, requestId, preferRepresentation, token, cancellationToken).ConfigureAwait(false);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            InvalidateToken();
            token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            return await SendCoreAsync<TRequest, TResponse>(method, path, body, requestId, preferRepresentation, token, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<TResponse> SendCoreAsync<TRequest, TResponse>(
        HttpMethod method,
        string path,
        TRequest? body,
        string? requestId,
        bool preferRepresentation,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var uri = BaseUrl + path;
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

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PaymentOperationException(504, "PayPal API request timed out.", "PAYPAL_TIMEOUT");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "PayPal HTTP request failed for {Method} {Path}", method, path);
            throw new PaymentOperationException(502, "Unable to reach PayPal.", "PAYPAL_UNREACHABLE");
        }

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw BuildApiException(response.StatusCode, content);
            }

            _logger.LogInformation("PayPal {Method} {Path} returned {StatusCode}", method, path, (int)response.StatusCode);

            if (response.StatusCode == HttpStatusCode.NoContent || string.IsNullOrWhiteSpace(content))
            {
                return default!;
            }

            try
            {
                var result = JsonSerializer.Deserialize<TResponse>(content, JsonOptions);
                if (result is null)
                {
                    throw new PaymentOperationException(502, "PayPal returned an empty response.", "PAYPAL_EMPTY_RESPONSE");
                }
                return result;
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Unable to deserialize PayPal response for {Method} {Path}", method, path);
                throw new PaymentOperationException(502, "PayPal returned an invalid response.", "PAYPAL_INVALID_RESPONSE");
            }
        }
    }

    private PayPalApiException BuildApiException(HttpStatusCode statusCode, string content)
    {
        string? name = null;
        string? message = null;
        string? issue = null;
        string? description = null;
        string? debugId = null;

        try
        {
            var error = JsonSerializer.Deserialize<PayPalErrorResponse>(content, JsonOptions);
            if (error is not null)
            {
                name = error.Name ?? error.OAuthError;
                message = error.Message ?? error.OAuthErrorDescription;
                debugId = error.DebugId;
                var detail = error.Details is { Count: > 0 } ? error.Details[0] : null;
                issue = detail?.Issue;
                description = detail?.Description;
            }
        }
        catch (JsonException)
        {
            // The response is not the documented JSON error shape.
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = $"PayPal API returned HTTP {(int)statusCode}.";
        }

        var combined = !string.IsNullOrWhiteSpace(description) && !string.Equals(description, message, StringComparison.OrdinalIgnoreCase)
            ? $"{message} {description}"
            : message;

        return new PayPalApiException(
            statusCode,
            name ?? "PAYPAL_ERROR",
            combined,
            issue,
            description,
            debugId);
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return _accessToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _accessToken!;
            }

            var options = _optionsMonitor.CurrentValue;
            if (string.IsNullOrWhiteSpace(options.ClientId) || string.IsNullOrWhiteSpace(options.ClientSecret))
            {
                throw new PayPalConfigurationException("PayPal:ClientId and PayPal:ClientSecret must be configured.");
            }

            var tokenUri = BaseUrl + "/v1/oauth2/token";
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenUri);
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ClientId}:{options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new PaymentOperationException(504, "PayPal authentication request timed out.", "PAYPAL_TIMEOUT");
            }
            catch (HttpRequestException)
            {
                throw new PaymentOperationException(502, "Unable to reach PayPal for authentication.", "PAYPAL_UNREACHABLE");
            }

            using (response)
            {
                var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw BuildApiException(response.StatusCode, content);
                }

                PayPalTokenResponse? tokenResponse;
                try
                {
                    tokenResponse = JsonSerializer.Deserialize<PayPalTokenResponse>(content, JsonOptions);
                }
                catch (JsonException)
                {
                    throw new PaymentOperationException(502, "PayPal returned an invalid authentication response.", "PAYPAL_INVALID_RESPONSE");
                }

                if (string.IsNullOrWhiteSpace(tokenResponse?.AccessToken))
                {
                    throw new PaymentOperationException(502, "PayPal authentication did not return an access token.", "PAYPAL_AUTH_FAILED");
                }

                _accessToken = tokenResponse!.AccessToken;
                var lifetimeSeconds = tokenResponse.ExpiresIn > 60 ? tokenResponse.ExpiresIn - 60 : Math.Max(tokenResponse.ExpiresIn, 1);
                _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetimeSeconds);
                return _accessToken!;
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateToken()
    {
        _accessToken = null;
        _tokenExpiresAt = DateTimeOffset.MinValue;
    }
}
