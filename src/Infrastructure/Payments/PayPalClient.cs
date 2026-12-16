using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Options;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private static readonly HttpClient HttpClient = new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(60)
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(PayPalOptions options, ILogger<PayPalClient> logger)
    {
        _options = options;
        _logger = logger;
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(PayPalAuthorizeRequest request, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var purchaseUnit = new Dictionary<string, object?>
        {
            ["reference_id"] = request.ReferenceId ?? request.InvoiceId ?? "default",
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = request.Currency,
                ["value"] = FormatAmount(request.Amount)
            }
        };
        if (!string.IsNullOrWhiteSpace(request.InvoiceId))
        {
            purchaseUnit["invoice_id"] = request.InvoiceId;
        }
        if (!string.IsNullOrWhiteSpace(request.CustomId))
        {
            purchaseUnit["custom_id"] = request.CustomId;
        }

        var card = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(request.Card.VaultId))
        {
            card["vault_id"] = request.Card.VaultId;
        }
        else
        {
            card["number"] = request.Card.Number;
            card["expiry"] = request.Card.Expiry;
            card["security_code"] = request.Card.SecurityCode;
            card["name"] = request.Card.Name;
            if (request.Card.BillingAddress != null)
            {
                var address = new Dictionary<string, object?>();
                AddIfPresent(address, "address_line_1", request.Card.BillingAddress.AddressLine1);
                AddIfPresent(address, "address_line_2", request.Card.BillingAddress.AddressLine2);
                AddIfPresent(address, "admin_area_1", request.Card.BillingAddress.AdminArea1);
                AddIfPresent(address, "admin_area_2", request.Card.BillingAddress.AdminArea2);
                AddIfPresent(address, "postal_code", request.Card.BillingAddress.PostalCode);
                AddIfPresent(address, "country_code", request.Card.BillingAddress.CountryCode);
                card["billing_address"] = address;
            }
        }

        var body = new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new[] { purchaseUnit },
            ["payment_source"] = new Dictionary<string, object?> { ["card"] = card }
        };

        using var created = await SendJsonAsync(HttpMethod.Post, "v2/checkout/orders", body,
            idempotencyKey, preferRepresentation: true, cancellationToken);
        var order = created?.RootElement ?? throw new PayPalApiException(502, "EMPTY_RESPONSE", "PayPal returned an empty create-order response.");
        var result = ParseAuthorizationFromOrder(order);
        result.PayPalOrderId = GetString(order, "id") ?? result.PayPalOrderId;
        result.OrderStatus = GetString(order, "status") ?? result.OrderStatus;
        if (string.IsNullOrWhiteSpace(result.Currency))
        {
            result.Currency = request.Currency;
        }
        if (result.Amount <= 0m)
        {
            result.Amount = request.Amount;
        }

        if (string.IsNullOrWhiteSpace(result.AuthorizationId))
        {
            var orderStatus = result.OrderStatus;
            if (string.Equals(orderStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PayPalApiException(422, "PAYER_ACTION_REQUIRED",
                    "PayPal requires shopper approval/authentication in a browser before this card payment can be authorized.",
                    new[] { "PAYER_ACTION_REQUIRED" });
            }

            if (string.Equals(orderStatus, "CREATED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(orderStatus, "APPROVED", StringComparison.OrdinalIgnoreCase))
            {
                var authorizeBody = new Dictionary<string, object?>();
                using var authorized = await SendJsonAsync(HttpMethod.Post,
                    $"v2/checkout/orders/{Uri.EscapeDataString(result.PayPalOrderId)}/authorize",
                    authorizeBody, $"{idempotencyKey}-auth", preferRepresentation: true, cancellationToken);
                var authOrder = authorized?.RootElement ?? throw new PayPalApiException(502, "EMPTY_RESPONSE", "PayPal returned an empty authorize response.");
                result = ParseAuthorizationFromOrder(authOrder);
                result.PayPalOrderId = GetString(authOrder, "id") ?? result.PayPalOrderId;
                result.OrderStatus = GetString(authOrder, "status") ?? result.OrderStatus;
            }
        }

        if (string.IsNullOrWhiteSpace(result.AuthorizationId))
        {
            throw new PayPalApiException(502, "AUTHORIZATION_MISSING",
                "PayPal did not return an authorization for the order.", new[] { "AUTHORIZATION_MISSING" });
        }

        return result;
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, decimal amount, string currency, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            },
            ["final_capture"] = true
        };

        using var doc = await SendJsonAsync(HttpMethod.Post,
            $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body, idempotencyKey, preferRepresentation: true, cancellationToken);
        if (doc == null)
        {
            throw new PayPalApiException(502, "EMPTY_RESPONSE", "PayPal returned an empty capture response.");
        }

        return ParseCapture(doc.RootElement, amount, currency);
    }

    public async Task<PayPalCaptureResult> GetCaptureAsync(string captureId, CancellationToken cancellationToken = default)
    {
        using var doc = await SendJsonAsync(HttpMethod.Get,
            $"v2/payments/captures/{Uri.EscapeDataString(captureId)}",
            null, null, preferRepresentation: true, cancellationToken);
        if (doc == null)
        {
            throw new PayPalApiException(502, "EMPTY_RESPONSE", "PayPal returned an empty capture response.");
        }

        return ParseCapture(doc.RootElement, 0m, string.Empty);
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            }
        };

        using var doc = await SendJsonAsync(HttpMethod.Post,
            $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body, idempotencyKey, preferRepresentation: true, cancellationToken);
        var root = doc?.RootElement ?? throw new PayPalApiException(502, "EMPTY_RESPONSE", "PayPal returned an empty reauthorize response.");

        return new PayPalAuthorizationResult
        {
            AuthorizationId = GetString(root, "id") ?? string.Empty,
            AuthorizationStatus = GetString(root, "status") ?? string.Empty,
            Amount = ParseMoneyAmount(root, "amount") ?? amount,
            Currency = ParseMoneyCurrency(root, "amount") ?? currency,
            CreatedAt = ParseDate(root, "create_time"),
            ExpiresAt = ParseDate(root, "expiration_time")
        };
    }

    public async Task VoidAuthorizationAsync(string authorizationId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        await SendJsonAsync(HttpMethod.Post,
            $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            new Dictionary<string, object?>(), idempotencyKey, preferRepresentation: true, cancellationToken);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(string captureId, decimal amount, string currency, string idempotencyKey, string? customId, string? note, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            }
        };
        var refundCustomId = string.IsNullOrWhiteSpace(customId) ? idempotencyKey : customId;
        if (!string.IsNullOrWhiteSpace(refundCustomId))
        {
            body["custom_id"] = refundCustomId.Length > 127 ? refundCustomId[..127] : refundCustomId;
        }
        if (!string.IsNullOrWhiteSpace(note))
        {
            body["note_to_payer"] = note.Length > 255 ? note[..255] : note;
        }

        using var doc = await SendJsonAsync(HttpMethod.Post,
            $"v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body, idempotencyKey, preferRepresentation: true, cancellationToken);
        var root = doc?.RootElement ?? throw new PayPalApiException(502, "EMPTY_RESPONSE", "PayPal returned an empty refund response.");

        decimal? totalRefunded = null;
        if (TryGetProperty(root, "seller_payable_breakdown", out var breakdown) &&
            TryGetProperty(breakdown, "total_refunded_amount", out var totalAmount))
        {
            totalRefunded = ParseMoney(totalAmount);
        }

        return new PayPalRefundResult
        {
            RefundId = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            Amount = ParseMoneyAmount(root, "amount") ?? amount,
            Currency = ParseMoneyCurrency(root, "amount") ?? currency,
            TotalRefundedAmount = totalRefunded,
            CreatedAt = ParseDate(root, "create_time")
        };
    }

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(PayPalCardDetails card, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var cardBody = new Dictionary<string, object?>
        {
            ["name"] = card.Name,
            ["number"] = card.Number,
            ["expiry"] = card.Expiry,
            ["security_code"] = card.SecurityCode
        };
        if (card.BillingAddress != null)
        {
            var address = new Dictionary<string, object?>();
            AddIfPresent(address, "address_line_1", card.BillingAddress.AddressLine1);
            AddIfPresent(address, "address_line_2", card.BillingAddress.AddressLine2);
            AddIfPresent(address, "admin_area_1", card.BillingAddress.AdminArea1);
            AddIfPresent(address, "admin_area_2", card.BillingAddress.AdminArea2);
            AddIfPresent(address, "postal_code", card.BillingAddress.PostalCode);
            AddIfPresent(address, "country_code", card.BillingAddress.CountryCode);
            cardBody["billing_address"] = address;
        }

        var body = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?> { ["card"] = cardBody }
        };

        using var doc = await SendJsonAsync(HttpMethod.Post, "v3/vault/payment-tokens", body,
            idempotencyKey, preferRepresentation: true, cancellationToken);
        var root = doc?.RootElement ?? throw new PayPalApiException(502, "EMPTY_RESPONSE", "PayPal returned an empty payment-token response.");

        var result = new PayPalPaymentTokenResult
        {
            TokenId = GetString(root, "id") ?? string.Empty
        };
        if (TryGetProperty(root, "customer", out var customer))
        {
            result.CustomerId = GetString(customer, "id");
        }

        if (TryGetProperty(root, "payment_source", out var source) &&
            TryGetProperty(source, "card", out var cardResponse))
        {
            result.Brand = GetString(cardResponse, "brand");
            result.Last4 = GetString(cardResponse, "last_digits");
            result.Expiry = GetString(cardResponse, "expiry");
            result.CardholderName = GetString(cardResponse, "name");
        }

        return result;
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default)
    {
        await SendJsonAsync(HttpMethod.Delete,
            $"v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
            null, null, preferRepresentation: false, cancellationToken);
    }

    public async Task<IReadOnlyList<PayPalTransaction>> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        var transactions = new List<PayPalTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var start = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        var cursor = start;

        while (cursor < end)
        {
            var windowEnd = cursor.AddDays(30);
            if (windowEnd > end)
            {
                windowEnd = end;
            }

            var page = 1;
            var totalPages = 1;
            while (page <= totalPages)
            {
                var query =
                    $"v1/reporting/transactions?start_date={Uri.EscapeDataString(FormatPayPalDate(cursor))}" +
                    $"&end_date={Uri.EscapeDataString(FormatPayPalDate(windowEnd))}" +
                    $"&fields=all&page_size=500&page={page}";

                using var doc = await SendJsonAsync(HttpMethod.Get, query, null, null, false, cancellationToken, "true");
                if (doc == null)
                {
                    break;
                }

                var root = doc.RootElement;

                var totalItems = GetInt(root, "total_items") ?? 0;
                var totalPagesValue = GetInt(root, "total_pages") ?? 0;
                var detailsCount = 0;

                if (TryGetProperty(root, "transaction_details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var detail in details.EnumerateArray())
                    {
                        detailsCount++;
                        var tx = ParseTransaction(detail);
                        var key = $"{tx.TransactionId}|{tx.EventCode}|{tx.InitiatedAt:O}|{tx.Amount.ToString(CultureInfo.InvariantCulture)}|{tx.ReferenceId}|{tx.Status}";
                        if (seen.Add(key))
                        {
                            transactions.Add(tx);
                        }
                    }
                }

                if (totalPagesValue > 0)
                {
                    totalPages = totalPagesValue;
                }
                else if (detailsCount > 0 && detailsCount >= 500 && totalItems > page * 500)
                {
                    totalPages = page + 1;
                }
                else
                {
                    totalPages = page;
                }

                page++;
            }

            cursor = windowEnd;
        }

        return transactions;
    }

    private async Task<JsonDocument?> SendJsonAsync(
        HttpMethod method,
        string path,
        object? body,
        string? idempotencyKey,
        bool preferRepresentation,
        CancellationToken cancellationToken,
        string? enforceIso8601 = null)
    {
        var token = await GetAccessTokenAsync(forceRefresh: false, cancellationToken);
        var response = await SendOnceAsync(method, path, body, idempotencyKey, preferRepresentation, token, enforceIso8601, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            token = await GetAccessTokenAsync(forceRefresh: true, cancellationToken);
            response = await SendOnceAsync(method, path, body, idempotencyKey, preferRepresentation, token, enforceIso8601, cancellationToken);
        }

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildPayPalException(response.StatusCode, content);
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            return JsonDocument.Parse(content);
        }
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        HttpMethod method,
        string path,
        object? body,
        string? idempotencyKey,
        bool preferRepresentation,
        string token,
        string? enforceIso8601,
        CancellationToken cancellationToken)
    {
        var baseUrl = _options.ResolveBaseUrl();
        var url = $"{baseUrl}/{path.TrimStart('/')}";
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation("PayPal-Request-Id", idempotencyKey);
        }
        if (preferRepresentation)
        {
            request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
        }
        if (!string.IsNullOrWhiteSpace(enforceIso8601))
        {
            request.Headers.TryAddWithoutValidation("PayPal-Enforce-ISO8601-Format", enforceIso8601);
        }

        if (body != null)
        {
            var json = JsonSerializer.Serialize(body);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        try
        {
            return await HttpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "PayPal request failed: {Method} {Path}", method.Method, path);
            throw new PayPalApiException(503, "PAYPAL_UNAVAILABLE", "PayPal could not be reached. Please retry the operation.");
        }
    }

    private async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && !string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return _accessToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && !string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _accessToken!;
            }

            var clientId = _options.ClientId?.Trim();
            var clientSecret = _options.ClientSecret?.Trim();
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                throw new PaymentOperationException(500, "PAYPAL_NOT_CONFIGURED",
                    "PayPal:ClientId and PayPal:ClientSecret must be configured.");
            }

            var baseUrl = _options.ResolveBaseUrl();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token");
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new StringContent("grant_type=client_credentials", Encoding.UTF8, "application/x-www-form-urlencoded");

            HttpResponseMessage response;
            try
            {
                response = await HttpClient.SendAsync(request, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "PayPal token request failed");
                throw new PayPalApiException(503, "PAYPAL_UNAVAILABLE", "PayPal could not be reached to obtain an access token.");
            }

            using (response)
            {
                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    throw BuildPayPalException(response.StatusCode, content);
                }

                using var doc = JsonDocument.Parse(content);
                var root = doc.RootElement;
                var token = GetString(root, "access_token");
                if (string.IsNullOrWhiteSpace(token))
                {
                    throw new PayPalApiException(502, "INVALID_TOKEN_RESPONSE", "PayPal did not return an access token.");
                }

                var expiresIn = GetInt(root, "expires_in") ?? 300;
                _accessToken = token;
                _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, expiresIn - 60));
                return _accessToken;
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static PayPalApiException BuildPayPalException(System.Net.HttpStatusCode statusCode, string content)
    {
        string? name = null;
        string? message = null;
        string? debugId = null;
        var issues = new List<string>();

        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                using var doc = JsonDocument.Parse(content);
                var root = doc.RootElement;
                name = GetString(root, "name") ?? GetString(root, "error");
                message = GetString(root, "message") ?? GetString(root, "error_description");
                debugId = GetString(root, "debug_id");
                if (TryGetProperty(root, "details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var detail in details.EnumerateArray())
                    {
                        var issue = GetString(detail, "issue");
                        if (!string.IsNullOrWhiteSpace(issue))
                        {
                            issues.Add(issue!);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Keep the status code as the source of truth if PayPal returned non-JSON content.
            }
        }

        return new PayPalApiException((int)statusCode, name,
            message ?? $"PayPal returned HTTP {(int)statusCode}.",
            issues, debugId);
    }

    private static PayPalAuthorizationResult ParseAuthorizationFromOrder(JsonElement order)
    {
        var result = new PayPalAuthorizationResult
        {
            PayPalOrderId = GetString(order, "id") ?? string.Empty,
            OrderStatus = GetString(order, "status") ?? string.Empty
        };

        if (TryGetProperty(order, "purchase_units", out var units) &&
            units.ValueKind == JsonValueKind.Array)
        {
            foreach (var unit in units.EnumerateArray())
            {
                if (!TryGetProperty(unit, "payments", out var payments)) continue;
                if (!TryGetProperty(payments, "authorizations", out var authorizations)) continue;
                if (authorizations.ValueKind != JsonValueKind.Array) continue;

                foreach (var auth in authorizations.EnumerateArray())
                {
                    var id = GetString(auth, "id");
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    result.AuthorizationId = id!;
                    result.AuthorizationStatus = GetString(auth, "status") ?? string.Empty;
                    result.Amount = ParseMoneyAmount(auth, "amount") ?? 0m;
                    result.Currency = ParseMoneyCurrency(auth, "amount") ?? string.Empty;
                    result.CreatedAt = ParseDate(auth, "create_time");
                    result.ExpiresAt = ParseDate(auth, "expiration_time");
                    return result;
                }
            }
        }

        return result;
    }

    private static PayPalCaptureResult ParseCapture(JsonElement capture, decimal fallbackAmount, string fallbackCurrency)
    {
        var result = new PayPalCaptureResult
        {
            CaptureId = GetString(capture, "id") ?? string.Empty,
            Status = GetString(capture, "status") ?? string.Empty,
            Amount = ParseMoneyAmount(capture, "amount") ?? fallbackAmount,
            Currency = ParseMoneyCurrency(capture, "amount") ?? fallbackCurrency,
            CapturedAt = ParseDate(capture, "create_time")
        };

        if (TryGetProperty(capture, "seller_receivable_breakdown", out var breakdown))
        {
            result.PayPalFee = ParseMoneyAmount(breakdown, "paypal_fee") ?? 0m;
            result.NetAmount = ParseMoneyAmount(breakdown, "net_amount") ?? 0m;
            if (result.Amount <= 0m)
            {
                result.Amount = ParseMoneyAmount(breakdown, "gross_amount") ?? fallbackAmount;
            }
        }

        return result;
    }

    private static PayPalTransaction ParseTransaction(JsonElement detail)
    {
        var result = new PayPalTransaction();
        if (!TryGetProperty(detail, "transaction_info", out var info))
        {
            return result;
        }

        result.TransactionId = GetString(info, "transaction_id");
        result.ReferenceId = GetString(info, "paypal_reference_id");
        result.ReferenceIdType = GetString(info, "paypal_reference_id_type");
        result.EventCode = GetString(info, "transaction_event_code");
        result.Status = GetString(info, "transaction_status");
        result.InvoiceId = GetString(info, "invoice_id");
        result.CustomField = GetString(info, "custom_field");
        result.InstrumentType = GetString(info, "instrument_type");
        result.InstrumentSubType = GetString(info, "instrument_sub_type");
        result.InitiatedAt = ParseDate(info, "transaction_initiation_date");
        result.UpdatedAt = ParseDate(info, "transaction_updated_date");

        if (TryGetProperty(info, "transaction_amount", out var amount))
        {
            result.Amount = ParseMoney(amount);
            result.Currency = GetString(amount, "currency_code");
        }
        if (TryGetProperty(info, "fee_amount", out var fee))
        {
            result.FeeAmount = ParseMoney(fee);
            result.FeeCurrency = GetString(fee, "currency_code");
        }

        if (TryGetProperty(detail, "payer_info", out var payer))
        {
            result.PayerEmail = GetString(payer, "email_address");
            if (TryGetProperty(payer, "payer_name", out var payerName))
            {
                result.PayerName = GetString(payerName, "alternate_full_name");
                if (string.IsNullOrWhiteSpace(result.PayerName))
                {
                    var given = GetString(payerName, "given_name");
                    var surname = GetString(payerName, "surname");
                    result.PayerName = string.Join(" ", new[] { given, surname }.Where(v => !string.IsNullOrWhiteSpace(v)));
                }
            }
        }

        return result;
    }

    private static string FormatAmount(decimal amount) =>
        amount.ToString("F2", CultureInfo.InvariantCulture);

    private static string FormatPayPalDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static void AddIfPresent(Dictionary<string, object?> dict, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            dict[key] = value;
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static int? GetInt(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed)) return parsed;
        return null;
    }

    private static decimal ParseMoney(JsonElement money)
    {
        if (money.ValueKind != JsonValueKind.Object) return 0m;
        var raw = GetString(money, "value");
        if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        return 0m;
    }

    private static decimal? ParseMoneyAmount(JsonElement parent, string propertyName)
    {
        if (!TryGetProperty(parent, propertyName, out var money)) return null;
        return ParseMoney(money);
    }

    private static string? ParseMoneyCurrency(JsonElement parent, string propertyName)
    {
        if (!TryGetProperty(parent, propertyName, out var money)) return null;
        return GetString(money, "currency_code");
    }

    private static DateTimeOffset? ParseDate(JsonElement parent, string propertyName)
    {
        var raw = GetString(parent, propertyName);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value))
        {
            return value;
        }

        return null;
    }
}

