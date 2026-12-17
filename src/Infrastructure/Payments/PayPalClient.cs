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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IOptions<PayPalOptions> _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt = DateTimeOffset.MinValue;

    private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(100)
    };

    public PayPalClient(IOptions<PayPalOptions> options,
        ILogger<PayPalClient> logger)
    {
        _options = options;
        _logger = logger;
    }

    public async Task<PayPalOrderResponse> CreateOrderAsync(PayPalOrderRequest request,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalOrderResponse>(HttpMethod.Post,
            "/v2/checkout/orders",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalOrderResponse> GetOrderAsync(string orderId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalOrderResponse>(HttpMethod.Get,
            $"/v2/checkout/orders/{Uri.EscapeDataString(orderId)}",
            null,
            null,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalOrderResponse> AuthorizeOrderAsync(string orderId,
        PayPalOrderPaymentSource? paymentSource,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new PayPalOrderAuthorizeRequest { PaymentSource = paymentSource };
        return await SendAsync<PayPalOrderResponse>(HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(orderId)}/authorize",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalAuthorizationResponse> GetAuthorizationAsync(string authorizationId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalAuthorizationResponse>(HttpMethod.Get,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken);
    }

    public async Task<PayPalAuthorizationResponse> ReauthorizeAsync(string authorizationId,
        PayPalReauthorizeRequest request,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalAuthorizationResponse>(HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalCaptureResponse> CaptureAuthorizationAsync(string authorizationId,
        PayPalCaptureRequest request,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalCaptureResponse>(HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalAuthorizationResponse?> VoidAuthorizationAsync(string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalAuthorizationResponse?>(HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalCaptureResponse> GetCaptureAsync(string captureId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalCaptureResponse>(HttpMethod.Get,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken);
    }

    public async Task<PayPalRefundResponse> RefundCaptureAsync(string captureId,
        PayPalRefundRequest request,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalRefundResponse>(HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalPaymentTokenResponse> CreateVaultPaymentTokenAsync(PayPalVaultPaymentTokenRequest request,
        string? requestId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalPaymentTokenResponse>(HttpMethod.Post,
            "/v3/vault/payment-tokens",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task DeleteVaultPaymentTokenAsync(string tokenId,
        CancellationToken cancellationToken = default)
    {
        await SendAsync<object?>(HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken);
    }

    public async Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(DateTimeOffset startDate,
        DateTimeOffset endDate,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var start = startDate.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var end = endDate.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var path = $"/v1/reporting/transactions?start_date={Uri.EscapeDataString(start)}"
            + $"&end_date={Uri.EscapeDataString(end)}"
            + $"&page={page}"
            + $"&page_size={pageSize}"
            + "&fields=transaction_info";

        return await SendAsync<PayPalTransactionSearchResponse>(HttpMethod.Get,
            path,
            null,
            null,
            preferRepresentation: false,
            cancellationToken);
    }

    private async Task<TResponse> SendAsync<TResponse>(HttpMethod method,
        string path,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(forceRefresh: attempt > 0, cancellationToken);
            var options = _options.Value;
            var baseUrl = options.ResolveBaseUrl();
            var httpClient = SharedHttpClient;
            using var request = new HttpRequestMessage(method, baseUrl + path);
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

            if (body is not null)
            {
                var json = JsonSerializer.Serialize(body, JsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var response = await httpClient.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                InvalidateToken();
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw BuildProviderException(response.StatusCode, responseBody);
            }

            if (response.StatusCode == HttpStatusCode.NoContent || string.IsNullOrWhiteSpace(responseBody))
            {
                return default!;
            }

            var result = JsonSerializer.Deserialize<TResponse>(responseBody, JsonOptions);
            if (result is null)
            {
                throw new PaymentProviderException("PayPal returned an empty response.", (int)response.StatusCode);
            }
            return result;
        }

        throw new PaymentProviderException("PayPal request could not be authenticated.", 401);
    }

    private async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && _accessToken is not null && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && _accessToken is not null && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
            {
                return _accessToken;
            }

            var options = _options.Value;
            if (string.IsNullOrWhiteSpace(options.ClientId) || string.IsNullOrWhiteSpace(options.ClientSecret))
            {
                throw new PaymentProviderException(
                    "PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret.",
                    500);
            }

            var baseUrl = options.ResolveBaseUrl();
            var httpClient = SharedHttpClient;
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1/oauth2/token");
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ClientId}:{options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            using var response = await httpClient.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildTokenException(response.StatusCode, responseBody);
            }

            var token = JsonSerializer.Deserialize<PayPalTokenResponse>(responseBody, JsonOptions);
            if (token is null || string.IsNullOrWhiteSpace(token.AccessToken))
            {
                throw new PaymentProviderException("PayPal did not return an access token.", (int)response.StatusCode);
            }

            _accessToken = token.AccessToken;
            var lifetime = Math.Max(30, token.ExpiresIn - 60);
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetime);
            _logger.LogInformation("Obtained PayPal access token valid for {LifetimeSeconds} seconds.", lifetime);
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateToken()
    {
        _accessToken = null;
        _accessTokenExpiresAt = DateTimeOffset.MinValue;
    }

    private static PaymentProviderException BuildProviderException(HttpStatusCode statusCode, string responseBody)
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
            // Ignore unparseable provider error bodies.
        }

        var name = error?.Name;
        var message = error?.Message;
        var firstIssue = error?.Details?.FirstOrDefault()?.Issue;
        var descriptions = error?.Details?
            .Select(d => string.IsNullOrWhiteSpace(d.Description) ? d.Issue : d.Description)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct()
            .ToList() ?? new List<string?>();

        var text = $"{name ?? "PayPalError"}: {message ?? "PayPal request failed"}";
        if (descriptions.Count > 0)
        {
            text += $" ({string.Join("; ", descriptions)})";
        }

        var status = (int)statusCode;
        var isDecline = status is 400 or 402 or 422;
        return new PaymentProviderException(text, status, name, error?.DebugId, firstIssue, isDecline);
    }

    private static PaymentProviderException BuildTokenException(HttpStatusCode statusCode, string responseBody)
    {
        string? error = null;
        string? description = null;
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.TryGetProperty("error", out var errorElement))
            {
                error = errorElement.GetString();
            }
            if (document.RootElement.TryGetProperty("error_description", out var descriptionElement))
            {
                description = descriptionElement.GetString();
            }
        }
        catch (Exception)
        {
            // Ignore unparseable token error bodies.
        }

        var message = "PayPal authentication failed";
        if (!string.IsNullOrWhiteSpace(error))
        {
            message += $": {error}";
        }
        if (!string.IsNullOrWhiteSpace(description))
        {
            message += $" - {description}";
        }

        return new PaymentProviderException(message, (int)statusCode, error);
    }
}
