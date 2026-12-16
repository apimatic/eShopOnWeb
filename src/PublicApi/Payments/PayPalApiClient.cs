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

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PayPalApiClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA", "PYG",
        "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
    };

    private readonly PayPalOptions _options;
    private readonly HttpClient _httpClient;
    private readonly ILogger<PayPalApiClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalApiClient(IOptions<PayPalOptions> options, ILogger<PayPalApiClient> logger)
    {
        _options = options.Value;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
        {
            throw new InvalidOperationException("PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret.");
        }

        var baseUrl = ResolveBaseUrl(_options);
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri(baseUrl, UriKind.Absolute),
            Timeout = TimeSpan.FromSeconds(100)
        };
    }

    public string Currency
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_options.Currency))
            {
                throw new InvalidOperationException("PayPal:Currency is not configured.");
            }

            return _options.Currency.Trim().ToUpperInvariant();
        }
    }

    public string FormatAmount(decimal amount)
    {
        var currency = Currency;
        if (ZeroDecimalCurrencies.Contains(currency))
        {
            return Math.Round(amount, 0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
        }

        return Math.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    }

    public async Task<PayPalCreateOrderResponse> CreateOrderAsync(
        int orderId,
        string paymentReference,
        decimal amount,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new PayPalCreateOrderRequest
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new List<PayPalPurchaseUnitRequest>
            {
                new()
                {
                    ReferenceId = paymentReference,
                    CustomId = paymentReference,
                    Description = $"eShop order {orderId}",
                    Amount = ToMoney(amount)
                }
            }
        };

        using var document = await SendAsync(
            HttpMethod.Post,
            "v2/checkout/orders",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var response = Deserialize<PayPalCreateOrderResponse>(document);
        if (response == null || string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(HttpStatusCode.BadGateway, "PayPal did not return an order id.");
        }

        return response;
    }

    public async Task<PayPalAuthorizeOrderResponse> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardRequest card,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new PayPalAuthorizeOrderRequest
        {
            PaymentSource = new PayPalPaymentSourceRequest { Card = card }
        };

        using var document = await SendAsync(
            HttpMethod.Post,
            $"v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var response = Deserialize<PayPalAuthorizeOrderResponse>(document);
        if (response == null)
        {
            throw new PaymentOperationException(HttpStatusCode.BadGateway, "PayPal did not return an authorization response.");
        }

        return response;
    }

    public async Task<PayPalAuthorizationResponse> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new PayPalReauthorizeRequest { Amount = ToMoney(amount) };

        using var document = await SendAsync(
            HttpMethod.Post,
            $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var response = Deserialize<PayPalAuthorizationResponse>(document);
        if (response == null)
        {
            throw new PaymentOperationException(HttpStatusCode.BadGateway, "PayPal did not return a reauthorization response.");
        }

        return response;
    }

    public async Task<PayPalAuthorizationResponse> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken)
    {
        using var document = await SendAsync(
            HttpMethod.Get,
            $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}",
            body: null,
            requestId: null,
            preferRepresentation: false,
            cancellationToken).ConfigureAwait(false);

        var response = Deserialize<PayPalAuthorizationResponse>(document);
        if (response == null)
        {
            throw new PaymentOperationException(HttpStatusCode.BadGateway, "PayPal did not return an authorization response.");
        }

        return response;
    }

    public async Task<PayPalCaptureResponse> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new PayPalCaptureRequest
        {
            Amount = ToMoney(amount),
            FinalCapture = true
        };

        using var document = await SendAsync(
            HttpMethod.Post,
            $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var response = Deserialize<PayPalCaptureResponse>(document);
        if (response == null || string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(HttpStatusCode.BadGateway, "PayPal did not return a capture response.");
        }

        return response;
    }

    public async Task<PayPalAuthorizationResponse> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken)
    {
        using var document = await SendAsync(
            HttpMethod.Post,
            $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            body: null,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var response = Deserialize<PayPalAuthorizationResponse>(document);
        if (response == null)
        {
            throw new PaymentOperationException(HttpStatusCode.BadGateway, "PayPal did not return a void response.");
        }

        return response;
    }

    public async Task<PayPalRefundResponse> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string customId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new PayPalRefundRequest
        {
            Amount = ToMoney(amount),
            CustomId = customId
        };

        using var document = await SendAsync(
            HttpMethod.Post,
            $"v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var response = Deserialize<PayPalRefundResponse>(document);
        if (response == null || string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(HttpStatusCode.BadGateway, "PayPal did not return a refund response.");
        }

        return response;
    }

    public async Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(
        string merchantCustomerId,
        PayPalCardRequest card,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new PayPalCreatePaymentTokenRequest
        {
            PaymentSource = new PayPalPaymentSourceRequest { Card = card },
            Customer = new PayPalCustomerRequest { MerchantCustomerId = merchantCustomerId }
        };

        using var document = await SendAsync(
            HttpMethod.Post,
            "v3/vault/payment-tokens",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var response = Deserialize<PayPalPaymentTokenResponse>(document);
        if (response == null || string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(HttpStatusCode.BadGateway, "PayPal did not return a payment token id.");
        }

        return response;
    }

    public async Task DeletePaymentTokenAsync(string paymentTokenId, CancellationToken cancellationToken)
    {
        await SendAsync(
            HttpMethod.Delete,
            $"v3/vault/payment-tokens/{Uri.EscapeDataString(paymentTokenId)}",
            body: null,
            requestId: null,
            preferRepresentation: false,
            cancellationToken,
            allowNotFound: true).ConfigureAwait(false);
    }

    public async Task<List<PayPalTransactionInfo>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var start = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        if (start >= end)
        {
            throw new PaymentOperationException(HttpStatusCode.BadRequest, "'from' must be earlier than 'to'.");
        }

        var results = new List<PayPalTransactionInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursor = start;

        while (cursor < end)
        {
            var chunkEnd = cursor.AddDays(30);
            if (chunkEnd > end)
            {
                chunkEnd = end;
            }

            await SearchTransactionsChunkAsync(cursor, chunkEnd, results, seen, cancellationToken).ConfigureAwait(false);

            if (chunkEnd >= end)
            {
                break;
            }

            cursor = chunkEnd;
        }

        return results;
    }

    private async Task SearchTransactionsChunkAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        List<PayPalTransactionInfo> results,
        HashSet<string> seen,
        CancellationToken cancellationToken)
    {
        var page = 1;
        const int pageSize = 500;

        while (page <= 1000)
        {
            var query = string.Join("&", new[]
            {
                $"start_date={Uri.EscapeDataString(FormatRfc3339(start))}",
                $"end_date={Uri.EscapeDataString(FormatRfc3339(end))}",
                "fields=transaction_info",
                "balance_affecting_records_only=N",
                $"page_size={pageSize}",
                $"page={page}"
            });

            using var document = await SendAsync(
                HttpMethod.Get,
                $"v1/reporting/transactions?{query}",
                body: null,
                requestId: null,
                preferRepresentation: false,
                cancellationToken).ConfigureAwait(false);

            var response = Deserialize<PayPalTransactionSearchResponse>(document);
            var details = response?.TransactionDetails ?? new List<PayPalTransactionDetail>();

            foreach (var detail in details)
            {
                var info = detail.TransactionInfo;
                if (info == null)
                {
                    continue;
                }

                var key = string.Join("|", new[]
                {
                    info.TransactionId ?? string.Empty,
                    info.TransactionEventCode ?? string.Empty,
                    info.TransactionInitiationDate ?? string.Empty,
                    info.TransactionAmount?.Value ?? string.Empty
                });

                if (seen.Add(key))
                {
                    results.Add(info);
                }
            }

            if (details.Count == 0)
            {
                break;
            }

            if (response?.TotalPages.HasValue == true && response.TotalPages.Value > 0)
            {
                if (page >= response.TotalPages.Value)
                {
                    break;
                }
            }
            else if (details.Count < pageSize)
            {
                break;
            }

            page++;
        }
    }

    private async Task<JsonDocument?> SendAsync(
        HttpMethod method,
        string relativePath,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

            using var request = new HttpRequestMessage(method, relativePath);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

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

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                InvalidateAccessToken();
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                throw BuildException((int)response.StatusCode, content);
            }

            _logger.LogInformation("PayPal {Method} {Path} succeeded with status {StatusCode}", method, relativePath, (int)response.StatusCode);

            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            return JsonDocument.Parse(content);
        }

        throw new PaymentOperationException(HttpStatusCode.BadGateway, "PayPal request failed after authentication retry.");
    }

    private PayPalApiException BuildException(int statusCode, string content)
    {
        string errorName = "PAYPAL_ERROR";
        string message = "The PayPal request failed.";
        string? debugId = null;
        var issues = new List<string>();

        try
        {
            var error = string.IsNullOrWhiteSpace(content)
                ? null
                : JsonSerializer.Deserialize<PayPalErrorResponse>(content, JsonOptions);

            if (error != null)
            {
                errorName = error.Name ?? errorName;
                message = error.Message ?? message;
                debugId = error.DebugId;
                if (error.Details != null)
                {
                    foreach (var detail in error.Details)
                    {
                        var issue = detail.Issue ?? string.Empty;
                        var description = detail.Description ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(issue) && !string.IsNullOrWhiteSpace(description))
                        {
                            issues.Add($"{issue}: {description}");
                        }
                        else if (!string.IsNullOrWhiteSpace(issue))
                        {
                            issues.Add(issue);
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            message = "The PayPal request failed with an unreadable error response.";
        }

        _logger.LogWarning(
            "PayPal request failed with status {StatusCode}, error {ErrorName}, issues {Issues}, debugId {DebugId}",
            statusCode,
            errorName,
            string.Join(", ", issues),
            debugId);

        return new PayPalApiException(statusCode, errorName, message, issues, debugId);
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(_accessToken) && now < _accessTokenExpiresAt)
        {
            return _accessToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (!string.IsNullOrWhiteSpace(_accessToken) && now < _accessTokenExpiresAt)
            {
                return _accessToken!;
            }

            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, "v1/oauth2/token");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw BuildException((int)response.StatusCode, content);
            }

            var tokenResponse = JsonSerializer.Deserialize<PayPalTokenResponse>(content, JsonOptions);
            if (tokenResponse == null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                throw new PaymentOperationException(HttpStatusCode.BadGateway, "PayPal did not return an access token.");
            }

            _accessToken = tokenResponse.AccessToken;
            var lifetimeSeconds = Math.Max(0, tokenResponse.ExpiresIn - 60);
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetimeSeconds);
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateAccessToken()
    {
        _accessToken = null;
        _accessTokenExpiresAt = DateTimeOffset.MinValue;
    }

    private PayPalMoney ToMoney(decimal amount)
    {
        return new PayPalMoney
        {
            CurrencyCode = Currency,
            Value = FormatAmount(amount)
        };
    }

    private static T? Deserialize<T>(JsonDocument? document)
    {
        if (document == null)
        {
            return default;
        }

        return document.RootElement.Deserialize<T>(JsonOptions);
    }

    private static string FormatRfc3339(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    private static string ResolveBaseUrl(PayPalOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            return options.BaseUrl.TrimEnd('/') + "/";
        }

        var environment = options.Environment?.Trim() ?? string.Empty;
        if (environment.Equals("sandbox", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.sandbox.paypal.com/";
        }

        if (environment.Equals("live", StringComparison.OrdinalIgnoreCase) ||
            environment.Equals("production", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.paypal.com/";
        }

        throw new InvalidOperationException("PayPal:Environment must be 'sandbox' or 'live', or PayPal:BaseUrl must be configured.");
    }

    public static decimal? ParseMoney(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (decimal.TryParse(value, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _tokenLock.Dispose();
    }
}
