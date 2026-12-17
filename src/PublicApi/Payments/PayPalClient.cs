using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public interface IPayPalClient
{
    Task<PayPalOrderResponse> CreateOrderAsync(
        decimal amount,
        string currency,
        string referenceId,
        string invoiceId,
        string customId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizeOutcome> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardPaymentSource paymentSource,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalOrderResponse> GetOrderAsync(
        string payPalOrderId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorization> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorization> ReauthorizeAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalCapture> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorization?> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalRefund> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string idempotencyKey,
        string? invoiceId,
        string? customId,
        string? noteToPayer,
        CancellationToken cancellationToken = default);

    Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(
        PayPalCardDetails card,
        string merchantCustomerId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task DeletePaymentTokenAsync(
        string tokenId,
        CancellationToken cancellationToken = default);

    Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(
        DateTimeOffset startDate,
        DateTimeOffset endDate,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);
}

public static class PayPalAmountFormatter
{
    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
    };

    private static readonly HashSet<string> ThreeDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BHD", "IQD", "JOD", "KWD", "LYD", "OMR", "TND"
    };

    public static string Format(decimal amount, string currency)
    {
        if (ZeroDecimalCurrencies.Contains(currency))
        {
            return decimal.Round(amount, 0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
        }

        if (ThreeDecimalCurrencies.Contains(currency))
        {
            return decimal.Round(amount, 3, MidpointRounding.AwayFromZero).ToString("0.000", CultureInfo.InvariantCulture);
        }

        return decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    }
}

public class PayPalClient : IPayPalClient
{
    private readonly HttpClient _httpClient;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private string? _cachedToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(
        HttpClient httpClient,
        IOptions<PayPalSettings> settings,
        ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<PayPalOrderResponse> CreateOrderAsync(
        decimal amount,
        string currency,
        string referenceId,
        string invoiceId,
        string customId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["reference_id"] = referenceId,
                    ["invoice_id"] = invoiceId,
                    ["custom_id"] = customId,
                    ["amount"] = new Dictionary<string, object?>
                    {
                        ["currency_code"] = currency,
                        ["value"] = PayPalAmountFormatter.Format(amount, currency)
                    }
                }
            }
        };

        var json = await SendAsync(HttpMethod.Post, "/v2/checkout/orders", body, requestId, "return=representation", cancellationToken);
        return Deserialize<PayPalOrderResponse>(json);
    }

    public async Task<PayPalAuthorizeOutcome> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardPaymentSource paymentSource,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var card = new Dictionary<string, object?>();

        if (!string.IsNullOrWhiteSpace(paymentSource.VaultId))
        {
            card["vault_id"] = paymentSource.VaultId;
        }
        else if (paymentSource.Card is not null)
        {
            card["name"] = paymentSource.Card.Name;
            card["number"] = paymentSource.Card.Number;
            card["expiry"] = paymentSource.Card.Expiry;
            card["security_code"] = paymentSource.Card.SecurityCode;

            if (paymentSource.Card.BillingAddress is not null)
            {
                var address = paymentSource.Card.BillingAddress;
                var billing = new Dictionary<string, object?>
                {
                    ["country_code"] = address.CountryCode
                };

                if (!string.IsNullOrWhiteSpace(address.AddressLine1)) billing["address_line_1"] = address.AddressLine1;
                if (!string.IsNullOrWhiteSpace(address.AddressLine2)) billing["address_line_2"] = address.AddressLine2;
                if (!string.IsNullOrWhiteSpace(address.City)) billing["admin_area_2"] = address.City;
                if (!string.IsNullOrWhiteSpace(address.State)) billing["admin_area_1"] = address.State;
                if (!string.IsNullOrWhiteSpace(address.PostalCode)) billing["postal_code"] = address.PostalCode;

                card["billing_address"] = billing;
            }
        }

        var body = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = card
            }
        };

        var path = $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize";
        var json = await SendAsync(HttpMethod.Post, path, body, requestId, "return=representation", cancellationToken);
        var response = Deserialize<PayPalOrderResponse>(json);

        var outcome = new PayPalAuthorizeOutcome
        {
            PayPalOrderId = response.Id ?? payPalOrderId,
            OrderStatus = response.Status,
            Card = response.PaymentSource?.Card
        };

        var payerActionLink = response.Links?.FirstOrDefault(l =>
            string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase));
        if (string.Equals(response.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
            payerActionLink is not null)
        {
            outcome.RequiresPayerAction = true;
            outcome.PayerActionUrl = payerActionLink?.Href;
        }

        outcome.Authorization = response.PurchaseUnits?
            .SelectMany(pu => pu.Payments?.Authorizations ?? new List<PayPalAuthorization>())
            .FirstOrDefault();

        if (outcome.Authorization is null && !outcome.RequiresPayerAction)
        {
            var refreshed = await GetOrderAsync(payPalOrderId, cancellationToken);
            outcome.OrderStatus = refreshed.Status ?? outcome.OrderStatus;
            outcome.Card = refreshed.PaymentSource?.Card ?? outcome.Card;
            outcome.Authorization = refreshed.PurchaseUnits?
                .SelectMany(pu => pu.Payments?.Authorizations ?? new List<PayPalAuthorization>())
                .FirstOrDefault();
        }

        return outcome;
    }

    public async Task<PayPalOrderResponse> GetOrderAsync(
        string payPalOrderId,
        CancellationToken cancellationToken = default)
    {
        var path = $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}";
        var json = await SendAsync(HttpMethod.Get, path, null, null, null, cancellationToken);
        return Deserialize<PayPalOrderResponse>(json);
    }

    public async Task<PayPalAuthorization> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken = default)
    {
        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}";
        var json = await SendAsync(HttpMethod.Get, path, null, null, null, cancellationToken);
        return Deserialize<PayPalAuthorization>(json);
    }

    public async Task<PayPalAuthorization> ReauthorizeAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = PayPalAmountFormatter.Format(amount, currency)
            }
        };

        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize";
        var json = await SendAsync(HttpMethod.Post, path, body, requestId, "return=representation", cancellationToken);
        return Deserialize<PayPalAuthorization>(json);
    }

    public async Task<PayPalCapture> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = PayPalAmountFormatter.Format(amount, currency)
            },
            ["final_capture"] = true,
            ["invoice_id"] = invoiceId,
            ["custom_id"] = customId
        };

        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture";
        var json = await SendAsync(HttpMethod.Post, path, body, requestId, "return=representation", cancellationToken);
        return Deserialize<PayPalCapture>(json);
    }

    public async Task<PayPalAuthorization?> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void";
        var json = await SendAsync(HttpMethod.Post, path, null, requestId, "return=representation", cancellationToken);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return Deserialize<PayPalAuthorization>(json);
    }

    public async Task<PayPalRefund> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string idempotencyKey,
        string? invoiceId,
        string? customId,
        string? noteToPayer,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = PayPalAmountFormatter.Format(amount, currency)
            }
        };

        if (!string.IsNullOrWhiteSpace(invoiceId)) body["invoice_id"] = invoiceId;
        if (!string.IsNullOrWhiteSpace(customId)) body["custom_id"] = customId;
        if (!string.IsNullOrWhiteSpace(noteToPayer)) body["note_to_payer"] = noteToPayer;

        var path = $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund";
        var json = await SendAsync(HttpMethod.Post, path, body, NormalizeRequestId(idempotencyKey), "return=representation", cancellationToken);
        return Deserialize<PayPalRefund>(json);
    }

    public async Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(
        PayPalCardDetails card,
        string merchantCustomerId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var cardBody = new Dictionary<string, object?>
        {
            ["name"] = card.Name,
            ["number"] = card.Number,
            ["expiry"] = card.Expiry,
            ["security_code"] = card.SecurityCode
        };

        if (card.BillingAddress is not null)
        {
            var address = card.BillingAddress;
            var billing = new Dictionary<string, object?>
            {
                ["country_code"] = address.CountryCode
            };

            if (!string.IsNullOrWhiteSpace(address.AddressLine1)) billing["address_line_1"] = address.AddressLine1;
            if (!string.IsNullOrWhiteSpace(address.AddressLine2)) billing["address_line_2"] = address.AddressLine2;
            if (!string.IsNullOrWhiteSpace(address.City)) billing["admin_area_2"] = address.City;
            if (!string.IsNullOrWhiteSpace(address.State)) billing["admin_area_1"] = address.State;
            if (!string.IsNullOrWhiteSpace(address.PostalCode)) billing["postal_code"] = address.PostalCode;

            cardBody["billing_address"] = billing;
        }

        var body = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = cardBody
            },
            ["customer"] = new Dictionary<string, object?>
            {
                ["merchant_customer_id"] = merchantCustomerId
            }
        };

        var json = await SendAsync(HttpMethod.Post, "/v3/vault/payment-tokens", body, requestId, null, cancellationToken);
        return Deserialize<PayPalPaymentTokenResponse>(json);
    }

    public async Task DeletePaymentTokenAsync(
        string tokenId,
        CancellationToken cancellationToken = default)
    {
        var path = $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}";
        await SendAsync(HttpMethod.Delete, path, null, null, null, cancellationToken);
    }

    public async Task<PayPalTransactionSearchResponse> SearchTransactionsAsync(
        DateTimeOffset startDate,
        DateTimeOffset endDate,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var start = Uri.EscapeDataString(startDate.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        var end = Uri.EscapeDataString(endDate.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        var path = $"/v1/reporting/transactions?start_date={start}&end_date={end}&page={page}&page_size={pageSize}&fields=all";
        var json = await SendAsync(HttpMethod.Get, path, null, null, null, cancellationToken);
        return Deserialize<PayPalTransactionSearchResponse>(json);
    }

    private async Task<string> SendAsync(
        HttpMethod method,
        string relativePath,
        object? body,
        string? requestId,
        string? prefer,
        CancellationToken cancellationToken,
        bool allowRetryOnUnauthorized = true)
    {
        _settings.EnsureCredentials();
        var baseUrl = _settings.GetBaseUrl();
        var token = await GetAccessTokenAsync(baseUrl, cancellationToken);

        using var request = new HttpRequestMessage(method, baseUrl + relativePath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(requestId))
        {
            request.Headers.TryAddWithoutValidation("PayPal-Request-Id", NormalizeRequestId(requestId));
        }

        if (!string.IsNullOrWhiteSpace(prefer))
        {
            request.Headers.TryAddWithoutValidation("Prefer", prefer);
        }

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, _jsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized && allowRetryOnUnauthorized)
        {
            InvalidateToken(token);
            return await SendAsync(method, relativePath, body, requestId, prefer, cancellationToken, false);
        }

        if (!response.IsSuccessStatusCode)
        {
            var exception = CreateApiException(response.StatusCode, content);
            _logger.LogWarning(
                "PayPal request {Method} {Path} failed with {StatusCode} ({ErrorName}, debug_id {DebugId})",
                method.Method,
                relativePath,
                (int)response.StatusCode,
                exception.Name,
                exception.DebugId);
            throw exception;
        }

        return content;
    }

    private async Task<string> GetAccessTokenAsync(string baseUrl, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_cachedToken) && _tokenExpiresAt > DateTimeOffset.UtcNow.AddSeconds(30))
        {
            return _cachedToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrEmpty(_cachedToken) && _tokenExpiresAt > DateTimeOffset.UtcNow.AddSeconds(30))
            {
                return _cachedToken;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1/oauth2/token");
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ClientId}:{_settings.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw CreateApiException(response.StatusCode, content);
            }

            var tokenResponse = Deserialize<PayPalTokenResponse>(content);
            if (string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                throw new PaymentOperationException(502, "PAYPAL_TOKEN_ERROR", "PayPal did not return an access token.");
            }

            _cachedToken = tokenResponse.AccessToken;
            var lifetime = tokenResponse.ExpiresIn > 0 ? tokenResponse.ExpiresIn : 300;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetime);
            return _cachedToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateToken(string? token)
    {
        if (token is null || string.Equals(token, _cachedToken, StringComparison.Ordinal))
        {
            _cachedToken = null;
            _tokenExpiresAt = DateTimeOffset.MinValue;
        }
    }

    private T Deserialize<T>(string json) where T : new()
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new T();
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, _jsonOptions) ?? new T();
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Unable to parse PayPal response.");
            throw new PaymentOperationException(502, "PAYPAL_INVALID_RESPONSE", "PayPal returned an unexpected response.");
        }
    }

    private static PayPalApiException CreateApiException(HttpStatusCode statusCode, string content)
    {
        PayPalErrorResponse? error = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(content))
            {
                error = JsonSerializer.Deserialize<PayPalErrorResponse>(content, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
            }
        }
        catch (JsonException)
        {
        }

        var issues = new List<string>();
        if (error?.Details is not null)
        {
            foreach (var detail in error.Details)
            {
                if (!string.IsNullOrWhiteSpace(detail.Issue))
                {
                    issues.Add(detail.Issue);
                }
                else if (!string.IsNullOrWhiteSpace(detail.Description))
                {
                    issues.Add(detail.Description);
                }
            }
        }

        var name = error?.Name ?? $"HTTP_{(int)statusCode}";
        var message = error?.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            message = string.IsNullOrWhiteSpace(content)
                ? $"PayPal returned HTTP {(int)statusCode}."
                : content.Length > 500 ? content[..500] : content;
        }

        return new PayPalApiException(statusCode, name, message, error?.DebugId, issues);
    }

    private static string NormalizeRequestId(string requestId)
    {
        if (requestId.Length <= 108)
        {
            return requestId;
        }

        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(requestId));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
