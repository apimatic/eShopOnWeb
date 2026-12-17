using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptions<PayPalOptions> _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(IHttpClientFactory httpClientFactory,
        IOptions<PayPalOptions> options,
        ILogger<PayPalClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
    }

    public string Currency
    {
        get
        {
            var currency = _options.Value.Currency;
            if (string.IsNullOrWhiteSpace(currency))
            {
                throw new InvalidOperationException("PayPal:Currency is not configured.");
            }
            return currency.Trim();
        }
    }

    private string ResolveBaseUrl()
    {
        var configured = _options.Value.BaseUrl;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim().TrimEnd('/');
        }

        var environment = _options.Value.Environment?.Trim();
        if (string.IsNullOrWhiteSpace(environment))
        {
            throw new InvalidOperationException("PayPal:Environment is not configured.");
        }

        if (string.Equals(environment, "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.sandbox.paypal.com";
        }

        if (string.Equals(environment, "live", StringComparison.OrdinalIgnoreCase)
            || string.Equals(environment, "production", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.paypal.com";
        }

        throw new InvalidOperationException($"Unsupported PayPal:Environment value '{environment}'. Use 'sandbox' or 'live'.");
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
            {
                return _accessToken;
            }

            var clientId = _options.Value.ClientId;
            var clientSecret = _options.Value.ClientSecret;
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                throw new InvalidOperationException("PayPal:ClientId and PayPal:ClientSecret must be configured.");
            }

            var tokenUri = ResolveBaseUrl() + "/v1/oauth2/token";
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenUri);
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{clientId}:{clientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            var client = _httpClientFactory.CreateClient("PayPal");
            using var response = await client.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildException(response.StatusCode, text);
            }

            var token = JsonSerializer.Deserialize<PayPalTokenResponse>(text, JsonOptions);
            if (token is null || string.IsNullOrWhiteSpace(token.AccessToken))
            {
                throw new InvalidOperationException("PayPal token endpoint returned an empty access token.");
            }

            _accessToken = token.AccessToken;
            var lifetime = token.ExpiresIn > 120 ? token.ExpiresIn - 60 : Math.Max(token.ExpiresIn, 1);
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetime);
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<(HttpStatusCode Status, string Body)> SendRawAsync(
        HttpMethod method,
        string relativeUrl,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        var uri = ResolveBaseUrl() + relativeUrl;
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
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
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        var client = _httpClientFactory.CreateClient("PayPal");
        using var response = await client.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);

        _logger.LogInformation("PayPal {Method} {Path} responded {StatusCode}",
            method.Method,
            relativeUrl.Split('?')[0],
            (int)response.StatusCode);

        if (!response.IsSuccessStatusCode)
        {
            throw BuildException(response.StatusCode, text);
        }

        return (response.StatusCode, text);
    }

    private async Task<T> SendJsonAsync<T>(HttpMethod method,
        string relativeUrl,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        var (_, text) = await SendRawAsync(method, relativeUrl, body, requestId, preferRepresentation, cancellationToken);
        var result = JsonSerializer.Deserialize<T>(text, JsonOptions);
        if (result is null)
        {
            throw new InvalidOperationException($"PayPal returned an empty response for {method.Method} {relativeUrl.Split('?')[0]}.");
        }
        return result;
    }

    private static PayPalApiException BuildException(HttpStatusCode statusCode, string body)
    {
        PayPalErrorResponse? error = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(body))
            {
                error = JsonSerializer.Deserialize<PayPalErrorResponse>(body, JsonOptions);
            }
        }
        catch (JsonException)
        {
            // Fall back to the raw body below.
        }

        var issues = new List<string>();
        if (error?.Details is not null)
        {
            foreach (var detail in error.Details)
            {
                var issue = detail.Issue;
                if (!string.IsNullOrWhiteSpace(detail.Description))
                {
                    issue = string.IsNullOrWhiteSpace(issue) ? detail.Description : $"{issue}: {detail.Description}";
                }
                if (!string.IsNullOrWhiteSpace(issue))
                {
                    issues.Add(issue!);
                }
            }
        }

        var message = error?.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            message = string.IsNullOrWhiteSpace(body) ? $"PayPal request failed with HTTP {(int)statusCode}." : body;
        }
        if (issues.Count > 0)
        {
            message = $"{message} ({string.Join("; ", issues)})";
        }

        return new PayPalApiException((int)statusCode, error?.Name, message!, issues, error?.DebugId);
    }

    public async Task<PayPalOrderResponse> CreateOrderAsync(PayPalCreateOrderRequest request, string requestId, CancellationToken cancellationToken)
    {
        return await SendJsonAsync<PayPalOrderResponse>(HttpMethod.Post, "/v2/checkout/orders", request, requestId, true, cancellationToken);
    }

    public async Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        return await SendJsonAsync<PayPalAuthorization>(HttpMethod.Get,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}",
            null,
            null,
            false,
            cancellationToken);
    }

    public async Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, string amountValue, string currency, string requestId, CancellationToken cancellationToken)
    {
        var body = new PayPalReauthorizeRequest
        {
            Amount = new PayPalMoney { CurrencyCode = currency, Value = amountValue }
        };
        return await SendJsonAsync<PayPalAuthorization>(HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body,
            requestId,
            true,
            cancellationToken);
    }

    public async Task<PayPalCapture> CaptureAuthorizationAsync(string authorizationId, string amountValue, string currency, string requestId, CancellationToken cancellationToken)
    {
        var body = new PayPalCaptureRequest
        {
            Amount = new PayPalMoney { CurrencyCode = currency, Value = amountValue },
            FinalCapture = true
        };
        return await SendJsonAsync<PayPalCapture>(HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body,
            requestId,
            true,
            cancellationToken);
    }

    public async Task<PayPalCapture> GetCaptureAsync(string captureId, CancellationToken cancellationToken)
    {
        return await SendJsonAsync<PayPalCapture>(HttpMethod.Get,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}",
            null,
            null,
            false,
            cancellationToken);
    }

    public async Task<PayPalAuthorization?> VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken)
    {
        var (status, text) = await SendRawAsync(HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            new { },
            requestId,
            true,
            cancellationToken);
        if (status == HttpStatusCode.NoContent || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        return JsonSerializer.Deserialize<PayPalAuthorization>(text, JsonOptions);
    }

    public async Task<PayPalRefund> RefundCaptureAsync(string captureId,
        string amountValue,
        string currency,
        string requestId,
        string? customId,
        string? noteToPayer,
        CancellationToken cancellationToken)
    {
        var body = new PayPalRefundRequest
        {
            Amount = new PayPalMoney { CurrencyCode = currency, Value = amountValue },
            CustomId = customId,
            NoteToPayer = noteToPayer
        };
        return await SendJsonAsync<PayPalRefund>(HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body,
            requestId,
            true,
            cancellationToken);
    }

    public async Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(PayPalCreatePaymentTokenRequest request, string requestId, CancellationToken cancellationToken)
    {
        return await SendJsonAsync<PayPalPaymentTokenResponse>(HttpMethod.Post,
            "/v3/vault/payment-tokens",
            request,
            requestId,
            false,
            cancellationToken);
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        await SendRawAsync(HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
            null,
            null,
            false,
            cancellationToken);
    }

    public async Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(DateTimeOffset startDate,
        DateTimeOffset endDate,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var start = Uri.EscapeDataString(FormatReportDate(startDate));
        var end = Uri.EscapeDataString(FormatReportDate(endDate));
        var url = $"/v1/reporting/transactions?start_date={start}&end_date={end}&fields=transaction_info&page_size={pageSize}&page={page}";
        return await SendJsonAsync<PayPalTransactionSearchResponse>(HttpMethod.Get, url, null, null, false, cancellationToken);
    }

    public static string FormatReportDate(DateTimeOffset value)
    {
        return value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
    }
}
