using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(HttpClient httpClient, PayPalSettings settings, ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings;
        _logger = logger;
    }

    private string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            return _settings.BaseUrl.TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(_settings.Environment))
        {
            throw new InvalidOperationException("PayPal:Environment is not configured.");
        }

        if (_settings.Environment.Equals("live", StringComparison.OrdinalIgnoreCase) ||
            _settings.Environment.Equals("production", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.paypal.com";
        }

        if (_settings.Environment.Equals("sandbox", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.sandbox.paypal.com";
        }

        throw new InvalidOperationException($"Unsupported PayPal:Environment value '{_settings.Environment}'.");
    }

    private void ValidateCredentials()
    {
        if (string.IsNullOrWhiteSpace(_settings.ClientId) || string.IsNullOrWhiteSpace(_settings.ClientSecret))
        {
            throw new InvalidOperationException("PayPal:ClientId and PayPal:ClientSecret must be configured.");
        }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _accessTokenExpiresAt.AddSeconds(-30))
        {
            return _accessToken;
        }

        ValidateCredentials();
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _accessTokenExpiresAt.AddSeconds(-30))
            {
                return _accessToken;
            }

            var baseUrl = GetBaseUrl();
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ClientId}:{_settings.ClientSecret}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Content = new StringContent("grant_type=client_credentials", Encoding.UTF8, "application/x-www-form-urlencoded");

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                ThrowPayPalError(response.StatusCode, body);
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var token = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new PayPalApiException((int)response.StatusCode, null, "PayPal token response did not contain an access_token.", null, null, body);
            }

            var expiresIn = GetInt(root, "expires_in") ?? 0;
            _accessToken = token;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn > 0 ? expiresIn : 300);
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public Task<PayPalAuthorizationResult> AuthorizeWithCardAsync(
        CardDetails card,
        decimal amount,
        string currency,
        string referenceId,
        string customId,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var cardSource = new Dictionary<string, object?>
        {
            ["name"] = card.CardholderName,
            ["number"] = card.Number,
            ["expiry"] = card.Expiry,
            ["security_code"] = card.SecurityCode,
            ["billing_address"] = BuildAddress(card.BillingAddress)
        };

        return AuthorizeAsync(new Dictionary<string, object?> { ["card"] = cardSource }, amount, currency, referenceId, customId, invoiceId, requestId, cancellationToken);
    }

    public Task<PayPalAuthorizationResult> AuthorizeWithVaultAsync(
        string vaultId,
        decimal amount,
        string currency,
        string referenceId,
        string customId,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var cardSource = new Dictionary<string, object?>
        {
            ["vault_id"] = vaultId
        };

        return AuthorizeAsync(new Dictionary<string, object?> { ["card"] = cardSource }, amount, currency, referenceId, customId, invoiceId, requestId, cancellationToken);
    }

    private async Task<PayPalAuthorizationResult> AuthorizeAsync(
        Dictionary<string, object?> paymentSource,
        decimal amount,
        string currency,
        string referenceId,
        string customId,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["reference_id"] = referenceId,
                    ["amount"] = BuildMoney(amount, currency),
                    ["custom_id"] = customId,
                    ["invoice_id"] = invoiceId
                }
            },
            ["payment_source"] = paymentSource
        };

        var root = await SendJsonAsync(HttpMethod.Post, "/v2/checkout/orders", body, requestId, true, cancellationToken);
        var orderId = GetString(root, "id") ?? string.Empty;
        var orderStatus = GetString(root, "status");
        var requiresPayerAction = string.Equals(orderStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
                                  HasLink(root, "payer-action");

        string? authorizationId = null;
        string? authorizationStatus = null;
        DateTimeOffset? expirationTime = null;

        if (root.TryGetProperty("purchase_units", out var units) && units.ValueKind == JsonValueKind.Array && units.GetArrayLength() > 0)
        {
            var unit = units[0];
            if (unit.TryGetProperty("payments", out var payments) &&
                payments.TryGetProperty("authorizations", out var auths) &&
                auths.ValueKind == JsonValueKind.Array && auths.GetArrayLength() > 0)
            {
                var auth = auths[0];
                authorizationId = GetString(auth, "id");
                authorizationStatus = GetString(auth, "status");
                expirationTime = GetDateTimeOffset(auth, "expiration_time");
            }
        }

        string? cardBrand = null;
        string? cardLast4 = null;
        if (root.TryGetProperty("payment_source", out var ps) &&
            ps.TryGetProperty("card", out var cardResponse))
        {
            cardBrand = GetString(cardResponse, "brand");
            cardLast4 = GetString(cardResponse, "last_digits");
        }

        return new PayPalAuthorizationResult(orderId, authorizationId, authorizationStatus, expirationTime, orderStatus, cardBrand, cardLast4, requiresPayerAction);
    }

    public async Task<PayPalAuthorizationDetails> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        var root = await SendJsonAsync(HttpMethod.Get, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}", null, null, false, cancellationToken);
        return ParseAuthorization(root);
    }

    public async Task<PayPalAuthorizationDetails> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = BuildMoney(amount, currency)
        };
        var root = await SendJsonAsync(HttpMethod.Post, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize", body, requestId, true, cancellationToken);
        return ParseAuthorization(root);
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = BuildMoney(amount, currency),
            ["final_capture"] = true
        };
        var root = await SendJsonAsync(HttpMethod.Post, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture", body, requestId, true, cancellationToken);
        return ParseCapture(root, amount, currency);
    }

    public async Task<PayPalCaptureResult> GetCaptureAsync(string captureId, CancellationToken cancellationToken = default)
    {
        var root = await SendJsonAsync(HttpMethod.Get, $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}", null, null, false, cancellationToken);
        return ParseCapture(root, 0m, _settings.Currency);
    }

    public async Task VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken = default)
    {
        await SendJsonAsync(HttpMethod.Post, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void", new Dictionary<string, object?>(), requestId, true, cancellationToken);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string requestId,
        string? noteToPayer,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>();
        if (amount.HasValue)
        {
            body["amount"] = BuildMoney(amount.Value, currency);
        }
        if (!string.IsNullOrWhiteSpace(noteToPayer))
        {
            body["note_to_payer"] = noteToPayer;
        }

        var root = await SendJsonAsync(HttpMethod.Post, $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund", body, requestId, true, cancellationToken);
        var refundAmount = ReadMoney(root, "amount", amount ?? 0m, currency);
        var breakdown = root.TryGetProperty("seller_payable_breakdown", out var b) ? b : default;
        var fee = breakdown.ValueKind == JsonValueKind.Object ? ReadMoney(breakdown, "paypal_fee", 0m, currency) : 0m;
        var net = breakdown.ValueKind == JsonValueKind.Object ? ReadMoney(breakdown, "net_amount", 0m, currency) : 0m;
        decimal? totalRefunded = null;
        if (breakdown.ValueKind == JsonValueKind.Object && breakdown.TryGetProperty("total_refunded_amount", out _))
        {
            totalRefunded = ReadMoney(breakdown, "total_refunded_amount", 0m, currency);
        }

        return new PayPalRefundResult(
            GetString(root, "id") ?? string.Empty,
            GetString(root, "status") ?? string.Empty,
            refundAmount,
            ReadCurrency(root, "amount", currency),
            fee,
            net,
            totalRefunded);
    }

    public async Task<PayPalTokenResult> CreateSetupTokenAsync(
        string merchantCustomerId,
        CardDetails card,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var cardSource = new Dictionary<string, object?>
        {
            ["name"] = card.CardholderName,
            ["number"] = card.Number,
            ["expiry"] = card.Expiry,
            ["security_code"] = card.SecurityCode,
            ["billing_address"] = BuildAddress(card.BillingAddress)
        };

        var body = new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?> { ["merchant_customer_id"] = merchantCustomerId },
            ["payment_source"] = new Dictionary<string, object?> { ["card"] = cardSource }
        };

        var root = await SendJsonAsync(HttpMethod.Post, "/v3/vault/setup-tokens", body, requestId, false, cancellationToken);
        var status = GetString(root, "status") ?? string.Empty;
        var cardResponse = GetNested(root, "payment_source", "card");
        return new PayPalTokenResult(
            GetString(root, "id") ?? string.Empty,
            status,
            cardResponse.HasValue ? GetString(cardResponse.Value, "brand") : null,
            cardResponse.HasValue ? GetString(cardResponse.Value, "last_digits") : null,
            cardResponse.HasValue ? GetString(cardResponse.Value, "expiry") : null,
            cardResponse.HasValue ? GetString(cardResponse.Value, "name") : null,
            string.Equals(status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) || HasLink(root, "payer-action") || HasLink(root, "approve"));
    }

    public async Task<PayPalTokenResult> CreatePaymentTokenAsync(
        string merchantCustomerId,
        string setupTokenId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?> { ["merchant_customer_id"] = merchantCustomerId },
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["token"] = new Dictionary<string, object?>
                {
                    ["id"] = setupTokenId,
                    ["type"] = "SETUP_TOKEN"
                }
            }
        };

        var root = await SendJsonAsync(HttpMethod.Post, "/v3/vault/payment-tokens", body, requestId, false, cancellationToken);
        var cardResponse = GetNested(root, "payment_source", "card");
        return new PayPalTokenResult(
            GetString(root, "id") ?? string.Empty,
            "VAULTED",
            cardResponse.HasValue ? GetString(cardResponse.Value, "brand") : null,
            cardResponse.HasValue ? GetString(cardResponse.Value, "last_digits") : null,
            cardResponse.HasValue ? GetString(cardResponse.Value, "expiry") : null,
            cardResponse.HasValue ? GetString(cardResponse.Value, "name") : null,
            false);
    }

    public async Task DeletePaymentTokenAsync(string paymentTokenId, CancellationToken cancellationToken = default)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        var baseUrl = GetBaseUrl();
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{baseUrl}/v3/vault/payment-tokens/{Uri.EscapeDataString(paymentTokenId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }
        if (!response.IsSuccessStatusCode)
        {
            ThrowPayPalError(response.StatusCode, body);
        }
    }

    public async Task<PayPalTransactionSearchResult> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var start = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        if (end <= start)
        {
            return new PayPalTransactionSearchResult(Array.Empty<PayPalTransaction>(), 0);
        }

        var transactions = new List<PayPalTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var reportedTotal = 0;
        var cursor = start;
        var stop = false;

        while (cursor <= end && !stop)
        {
            var windowEnd = cursor.AddDays(30).AddSeconds(-1);
            if (windowEnd > end)
            {
                windowEnd = end;
            }

            var page = 1;
            int totalPages;
            do
            {
                var query = new StringBuilder();
                query.Append("/v1/reporting/transactions?");
                query.Append("start_date=").Append(Uri.EscapeDataString(FormatDate(cursor)));
                query.Append("&end_date=").Append(Uri.EscapeDataString(FormatDate(windowEnd)));
                query.Append("&fields=transaction_info");
                query.Append("&page_size=500");
                query.Append("&page=").Append(page);

                JsonElement root;
                try
                {
                    root = await SendJsonAsync(HttpMethod.Get, query.ToString(), null, null, false, cancellationToken);
                }
                catch (PayPalApiException ex) when (IsStartDateUnavailable(ex))
                {
                    // PayPal has not yet refreshed reporting data for this window (usually the most recent hours).
                    // Stop here and return whatever earlier windows contained.
                    stop = true;
                    break;
                }

                var totalItems = GetInt(root, "total_items") ?? 0;
                totalPages = GetInt(root, "total_pages") ?? 0;
                if (page == 1)
                {
                    reportedTotal += totalItems;
                }

                if (root.TryGetProperty("transaction_details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var detail in details.EnumerateArray())
                    {
                        if (!detail.TryGetProperty("transaction_info", out var info))
                        {
                            continue;
                        }

                        var transaction = ParseTransaction(info);
                        if (string.IsNullOrWhiteSpace(transaction.TransactionId))
                        {
                            continue;
                        }

                        var key = $"{transaction.TransactionId}|{transaction.TransactionEventCode}|{transaction.PayPalReferenceId}|{transaction.InitiationDate:O}|{transaction.Amount.ToString(CultureInfo.InvariantCulture)}";
                        if (seen.Add(key))
                        {
                            transactions.Add(transaction);
                        }
                    }
                }

                if (totalPages <= 0)
                {
                    break;
                }
                page++;
            } while (page <= totalPages);

            if (windowEnd >= end)
            {
                break;
            }
            cursor = windowEnd.AddSeconds(1);
        }

        return new PayPalTransactionSearchResult(transactions, reportedTotal);
    }

    private PayPalAuthorizationDetails ParseAuthorization(JsonElement root)
    {
        var amount = root.TryGetProperty("amount", out var money) ? money : default;
        return new PayPalAuthorizationDetails(
            GetString(root, "id") ?? string.Empty,
            GetString(root, "status") ?? string.Empty,
            GetDateTimeOffset(root, "expiration_time"),
            amount.ValueKind == JsonValueKind.Object ? GetString(amount, "value") : null,
            amount.ValueKind == JsonValueKind.Object ? GetString(amount, "currency_code") : null);
    }

    private PayPalCaptureResult ParseCapture(JsonElement root, decimal fallbackAmount, string fallbackCurrency)
    {
        var amount = ReadMoney(root, "amount", fallbackAmount, fallbackCurrency);
        var currency = ReadCurrency(root, "amount", fallbackCurrency);
        var gross = amount;
        var fee = 0m;
        var net = amount;
        if (root.TryGetProperty("seller_receivable_breakdown", out var breakdown) && breakdown.ValueKind == JsonValueKind.Object)
        {
            gross = ReadMoney(breakdown, "gross_amount", amount, currency);
            fee = ReadMoney(breakdown, "paypal_fee", 0m, currency);
            net = ReadMoney(breakdown, "net_amount", amount - fee, currency);
        }

        return new PayPalCaptureResult(
            GetString(root, "id") ?? string.Empty,
            GetString(root, "status") ?? string.Empty,
            amount,
            currency,
            gross,
            fee,
            net);
    }

    private static PayPalTransaction ParseTransaction(JsonElement info)
    {
        var amount = 0m;
        var currency = string.Empty;
        if (info.TryGetProperty("transaction_amount", out var ta) && ta.ValueKind == JsonValueKind.Object)
        {
            amount = ParseDecimal(GetString(ta, "value"));
            currency = GetString(ta, "currency_code") ?? string.Empty;
        }

        var fee = 0m;
        if (info.TryGetProperty("fee_amount", out var fa) && fa.ValueKind == JsonValueKind.Object)
        {
            fee = ParseDecimal(GetString(fa, "value"));
        }

        return new PayPalTransaction(
            GetString(info, "transaction_id") ?? string.Empty,
            GetString(info, "paypal_reference_id"),
            GetString(info, "paypal_reference_id_type"),
            GetString(info, "transaction_event_code"),
            GetDateTimeOffset(info, "transaction_initiation_date"),
            GetString(info, "transaction_status"),
            amount,
            currency,
            fee,
            GetString(info, "invoice_id"),
            GetString(info, "custom_field"),
            GetString(info, "transaction_subject"));
    }

    private async Task<JsonElement> SendJsonAsync(
        HttpMethod method,
        string relativeUrl,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        var baseUrl = GetBaseUrl();
        using var request = new HttpRequestMessage(method, $"{baseUrl}{relativeUrl}");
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

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            ThrowPayPalError(response.StatusCode, responseBody);
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            using var empty = JsonDocument.Parse("{}");
            return empty.RootElement.Clone();
        }

        using var doc = JsonDocument.Parse(responseBody);
        return doc.RootElement.Clone();
    }

    private void ThrowPayPalError(HttpStatusCode statusCode, string responseBody)
    {
        string? name = null;
        string? message = null;
        string? debugId = null;
        string? details = null;

        try
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                using var doc = JsonDocument.Parse(responseBody);
                var root = doc.RootElement;
                name = GetString(root, "name");
                message = GetString(root, "message");
                debugId = GetString(root, "debug_id");
                if (root.TryGetProperty("details", out var detailsArray) && detailsArray.ValueKind == JsonValueKind.Array)
                {
                    var parts = new List<string>();
                    foreach (var detail in detailsArray.EnumerateArray())
                    {
                        var issue = GetString(detail, "issue");
                        var description = GetString(detail, "description");
                        var field = GetString(detail, "field");
                        parts.Add(string.Join(" - ", new[] { issue, description, field }.Where(s => !string.IsNullOrWhiteSpace(s))));
                    }
                    details = string.Join("; ", parts);
                }
            }
        }
        catch (JsonException)
        {
            // Keep the generic message below when PayPal returns a non-JSON body.
        }

        if (!string.IsNullOrWhiteSpace(debugId))
        {
            _logger.LogWarning("PayPal API error {StatusCode} {ErrorName} debug_id={DebugId}", (int)statusCode, name, debugId);
        }
        else
        {
            _logger.LogWarning("PayPal API error {StatusCode} {ErrorName}", (int)statusCode, name);
        }

        var combined = message;
        if (!string.IsNullOrWhiteSpace(details))
        {
            combined = string.IsNullOrWhiteSpace(combined) ? details : $"{combined} ({details})";
        }
        if (string.IsNullOrWhiteSpace(combined))
        {
            combined = $"PayPal request failed with HTTP {(int)statusCode}.";
        }

        throw new PayPalApiException((int)statusCode, name, combined, debugId, details, responseBody);
    }

    private static Dictionary<string, object?> BuildMoney(decimal amount, string currency)
    {
        return new Dictionary<string, object?>
        {
            ["currency_code"] = currency,
            ["value"] = FormatAmount(amount)
        };
    }

    private static Dictionary<string, object?> BuildAddress(PayPalAddress address)
    {
        var result = new Dictionary<string, object?>
        {
            ["country_code"] = address.CountryCode
        };
        if (!string.IsNullOrWhiteSpace(address.AddressLine1)) result["address_line_1"] = address.AddressLine1;
        if (!string.IsNullOrWhiteSpace(address.AddressLine2)) result["address_line_2"] = address.AddressLine2;
        if (!string.IsNullOrWhiteSpace(address.City)) result["admin_area_2"] = address.City;
        if (!string.IsNullOrWhiteSpace(address.State)) result["admin_area_1"] = address.State;
        if (!string.IsNullOrWhiteSpace(address.PostalCode)) result["postal_code"] = address.PostalCode;
        return result;
    }

    private static string FormatAmount(decimal amount)
    {
        return amount.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static string FormatDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    private static decimal ParseDecimal(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0m;
        }
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var result) ? result : 0m;
    }

    private static decimal ReadMoney(JsonElement parent, string propertyName, decimal fallback, string fallbackCurrency)
    {
        if (parent.TryGetProperty(propertyName, out var money) && money.ValueKind == JsonValueKind.Object)
        {
            return ParseDecimal(GetString(money, "value"));
        }
        return fallback;
    }

    private static string ReadCurrency(JsonElement parent, string propertyName, string fallback)
    {
        if (parent.TryGetProperty(propertyName, out var money) && money.ValueKind == JsonValueKind.Object)
        {
            return GetString(money, "currency_code") ?? fallback;
        }
        return fallback;
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static int? GetInt(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private static DateTimeOffset? GetDateTimeOffset(JsonElement element, string propertyName)
    {
        var value = GetString(element, propertyName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }

    private static JsonElement? GetNested(JsonElement element, string first, string second)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(first, out var firstElement) &&
            firstElement.ValueKind == JsonValueKind.Object &&
            firstElement.TryGetProperty(second, out var secondElement))
        {
            return secondElement;
        }
        return null;
    }

    private static bool HasLink(JsonElement root, string rel)
    {
        if (!root.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return false;
        }
        foreach (var link in links.EnumerateArray())
        {
            if (string.Equals(GetString(link, "rel"), rel, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsStartDateUnavailable(PayPalApiException exception)
    {
        return string.Equals(exception.ErrorName, "INVALID_REQUEST", StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(exception.Message) &&
               exception.Message.Contains("Data for the given start date is not available", StringComparison.OrdinalIgnoreCase);
    }
}
