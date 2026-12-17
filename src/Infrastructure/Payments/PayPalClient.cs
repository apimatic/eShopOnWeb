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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly IMemoryCache _cache;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    public PayPalClient(HttpClient httpClient, IOptions<PayPalOptions> options, IMemoryCache cache)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _cache = cache;
    }

    private sealed record CachedToken(string AccessToken, DateTimeOffset ExpiresAt);

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var baseUrl = _options.ResolveBaseUrl();
        var (clientId, clientSecret) = _options.RequireCredentials();
        var cacheKey = $"paypal-token:{baseUrl}:{clientId.GetHashCode()}";

        if (_cache.TryGetValue(cacheKey, out CachedToken? cached) &&
            cached is not null &&
            cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return cached.AccessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (_cache.TryGetValue(cacheKey, out cached) &&
                cached is not null &&
                cached.ExpiresAt > DateTimeOffset.UtcNow)
            {
                return cached.AccessToken;
            }

            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw BuildApiException(response.StatusCode, body);
            }

            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var token = root.GetProperty("access_token").GetString()
                ?? throw new PayPalApiException((int)response.StatusCode, "TOKEN_ERROR", "PayPal did not return an access token.", null, Array.Empty<PayPalErrorDetail>());
            var expiresIn = root.TryGetProperty("expires_in", out var expiresElement)
                ? expiresElement.GetInt32()
                : 3600;

            var lifetime = TimeSpan.FromSeconds(Math.Max(30, expiresIn - 120));
            _cache.Set(cacheKey, new CachedToken(token, DateTimeOffset.UtcNow.Add(lifetime)), lifetime);
            return token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public async Task<PayPalOrderDto> CreateOrderAuthorizeAsync(
        string referenceId,
        decimal amount,
        string currency,
        PayPalCardRequestDto card,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new PayPalCreateOrderRequestDto
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new List<PayPalPurchaseUnitRequestDto>
            {
                new()
                {
                    ReferenceId = "default",
                    Amount = new PayPalMoneyDto
                    {
                        CurrencyCode = currency,
                        Value = MoneyFormat.Format(amount, currency)
                    },
                    Description = $"eShop order {referenceId}",
                    CustomId = referenceId,
                    InvoiceId = referenceId
                }
            },
            PaymentSource = new PayPalPaymentSourceRequestDto
            {
                Card = card
            }
        };

        return await SendAsync<PayPalOrderDto>(
            HttpMethod.Post,
            "/v2/checkout/orders",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalOrderDto> AuthorizeOrderAsync(
        string payPalOrderId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalOrderDto>(
            HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize",
            null,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalOrderDto> GetOrderAsync(
        string payPalOrderId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalOrderDto>(
            HttpMethod.Get,
            $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}",
            null,
            requestId: null,
            preferRepresentation: false,
            cancellationToken);
    }

    public async Task<PayPalAuthorizationDto> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalAuthorizationDto>(
            HttpMethod.Get,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}",
            null,
            requestId: null,
            preferRepresentation: false,
            cancellationToken);
    }

    public async Task<PayPalAuthorizationDto> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new PayPalReauthorizeRequestDto
        {
            Amount = new PayPalMoneyDto
            {
                CurrencyCode = currency,
                Value = MoneyFormat.Format(amount, currency)
            }
        };

        return await SendAsync<PayPalAuthorizationDto>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalCaptureDto> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new PayPalCaptureRequestDto
        {
            Amount = new PayPalMoneyDto
            {
                CurrencyCode = currency,
                Value = MoneyFormat.Format(amount, currency)
            },
            FinalCapture = true
        };

        return await SendAsync<PayPalCaptureDto>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalAuthorizationDto?> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PayPalAuthorizationDto>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalRefundDto> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string? noteToPayer,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        PayPalRefundRequestDto body;
        if (amount.HasValue)
        {
            body = new PayPalRefundRequestDto
            {
                Amount = new PayPalMoneyDto
                {
                    CurrencyCode = currency,
                    Value = MoneyFormat.Format(amount.Value, currency)
                },
                NoteToPayer = noteToPayer
            };
        }
        else
        {
            body = new PayPalRefundRequestDto
            {
                NoteToPayer = noteToPayer
            };
        }

        return await SendAsync<PayPalRefundDto>(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalPaymentTokenDto> CreatePaymentTokenAsync(
        string customerId,
        PayPalCardRequestDto card,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new PayPalPaymentTokenRequestDto
        {
            Customer = new PayPalCustomerRequestDto { Id = customerId },
            PaymentSource = new PayPalPaymentSourceRequestDto { Card = card }
        };

        return await SendAsync<PayPalPaymentTokenDto>(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            body,
            requestId,
            preferRepresentation: false,
            cancellationToken);
    }

    public async Task DeletePaymentTokenAsync(
        string paymentTokenId,
        CancellationToken cancellationToken = default)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        var baseUrl = _options.ResolveBaseUrl();
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            $"{baseUrl}/v3/vault/payment-tokens/{Uri.EscapeDataString(paymentTokenId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            throw BuildApiException(response.StatusCode, body);
        }
    }

    public async Task<List<PayPalTransactionInfoDto>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var results = new List<PayPalTransactionInfoDto>();
        var utcFrom = from.ToUniversalTime();
        var utcTo = to.ToUniversalTime();

        var windowStart = utcFrom;
        while (windowStart <= utcTo)
        {
            var windowEnd = windowStart.AddDays(30);
            if (windowEnd > utcTo)
            {
                windowEnd = utcTo;
            }

            await SearchTransactionWindowAsync(windowStart, windowEnd, results, cancellationToken);

            if (windowEnd >= utcTo)
            {
                break;
            }

            windowStart = windowEnd.AddSeconds(1);
        }

        return results;
    }

    private async Task SearchTransactionWindowAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        List<PayPalTransactionInfoDto> results,
        CancellationToken cancellationToken)
    {
        const int pageSize = 500;
        var page = 1;
        var totalPages = 1;

        while (page <= totalPages)
        {
            var query =
                $"?start_date={Uri.EscapeDataString(start.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))}" +
                $"&end_date={Uri.EscapeDataString(end.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))}" +
                $"&fields=all&page_size={pageSize}&page={page}";

            var response = await SendAsync<PayPalSearchResponseDto>(
                HttpMethod.Get,
                $"/v1/reporting/transactions{query}",
                null,
                requestId: null,
                preferRepresentation: false,
                cancellationToken);

            var details = response?.TransactionDetails ?? new List<PayPalTransactionDetailDto>();
            foreach (var detail in details)
            {
                if (detail.TransactionInfo is not null)
                {
                    results.Add(detail.TransactionInfo);
                }
            }

            if (response?.TotalPages is int reportedPages && reportedPages > 0)
            {
                totalPages = reportedPages;
            }
            else if (details.Count >= pageSize)
            {
                totalPages = page + 1;
            }
            else
            {
                totalPages = page;
            }

            page++;
        }
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        var baseUrl = _options.ResolveBaseUrl();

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

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw BuildApiException(response.StatusCode, responseBody);
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
    }

    private static PayPalApiException BuildApiException(HttpStatusCode statusCode, string responseBody)
    {
        PayPalErrorResponseDto? error = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                error = JsonSerializer.Deserialize<PayPalErrorResponseDto>(responseBody, JsonOptions);
            }
        }
        catch (JsonException)
        {
            error = null;
        }

        var details = error?.Details ?? new List<PayPalErrorDetail>();
        var name = error?.Name ?? $"HTTP_{(int)statusCode}";
        var message = error?.Message ?? $"PayPal returned HTTP {(int)statusCode}.";
        return new PayPalApiException((int)statusCode, name, message, error?.DebugId, details);
    }
}

internal static class MoneyFormat
{
    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "HUF", "JPY", "TWD", "KRW"
    };

    private static readonly HashSet<string> ThreeDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BHD", "JOD", "KWD", "OMR", "TND"
    };

    public static string Format(decimal amount, string currency)
    {
        var rounded = Round(amount, currency);
        if (ZeroDecimalCurrencies.Contains(currency))
        {
            return rounded.ToString("0", CultureInfo.InvariantCulture);
        }

        if (ThreeDecimalCurrencies.Contains(currency))
        {
            return rounded.ToString("0.000", CultureInfo.InvariantCulture);
        }

        return rounded.ToString("0.00", CultureInfo.InvariantCulture);
    }

    public static decimal Round(decimal amount, string currency)
    {
        var decimals = ZeroDecimalCurrencies.Contains(currency)
            ? 0
            : ThreeDecimalCurrencies.Contains(currency) ? 3 : 2;
        return Math.Round(amount, decimals, MidpointRounding.AwayFromZero);
    }

    public static decimal Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0m;
        }

        return decimal.Parse(value, NumberStyles.Number, CultureInfo.InvariantCulture);
    }

    public static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }
}
