using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _cachedToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(HttpClient httpClient, IOptions<PayPalOptions> options, ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PayPalOrderResult> CreateOrderAsync(PayPalCreateOrderRequest request, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var purchaseUnit = new Dictionary<string, object?>
        {
            ["reference_id"] = "default",
            ["custom_id"] = request.CustomId,
            ["description"] = request.Description,
            ["amount"] = BuildMoney(request.Amount, request.Currency)
        };
        if (!string.IsNullOrWhiteSpace(request.InvoiceId))
        {
            purchaseUnit["invoice_id"] = request.InvoiceId;
        }

        var card = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(request.VaultId))
        {
            card["vault_id"] = request.VaultId;
            card["stored_credential"] = new Dictionary<string, object?>
            {
                ["payment_initiator"] = "CUSTOMER",
                ["payment_type"] = "ONE_TIME",
                ["usage"] = "SUBSEQUENT"
            };
        }
        else
        {
            card["name"] = request.CardholderName;
            card["number"] = request.CardNumber;
            card["expiry"] = request.CardExpiry;
            card["security_code"] = request.CardSecurityCode;
            var billingAddress = BuildBillingAddress(request.BillingAddress);
            if (billingAddress != null)
            {
                card["billing_address"] = billingAddress;
            }
        }

        var body = new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new[] { purchaseUnit },
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = card
            }
        };

        using var doc = await SendAsync(HttpMethod.Post, "/v2/checkout/orders", body, idempotencyKey, preferRepresentation: true, cancellationToken);
        if (doc == null)
        {
            throw new PaymentOperationException("PayPal returned an empty response when creating an order.", 502);
        }

        return ParseOrder(doc.RootElement);
    }

    public async Task<PayPalOrderResult> GetOrderAsync(string paypalOrderId, CancellationToken cancellationToken = default)
    {
        using var doc = await SendAsync(HttpMethod.Get, $"/v2/checkout/orders/{Uri.EscapeDataString(paypalOrderId)}", null, null, preferRepresentation: false, cancellationToken);
        if (doc == null)
        {
            throw new PaymentOperationException("PayPal returned an empty order response.", 502);
        }

        return ParseOrder(doc.RootElement);
    }

    public async Task<PayPalAuthorizationResult> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        using var doc = await SendAsync(HttpMethod.Get, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}", null, null, preferRepresentation: false, cancellationToken);
        if (doc == null)
        {
            throw new PaymentOperationException("PayPal returned an empty authorization response.", 502);
        }

        return ParseAuthorization(doc.RootElement);
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string idempotencyKey,
        string? invoiceId = null,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = BuildMoney(amount, currency),
            ["final_capture"] = true
        };
        if (!string.IsNullOrWhiteSpace(invoiceId))
        {
            body["invoice_id"] = invoiceId;
        }

        using var doc = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body,
            idempotencyKey,
            preferRepresentation: true,
            cancellationToken);

        if (doc == null)
        {
            throw new PaymentOperationException("PayPal returned an empty capture response.", 502);
        }

        var capture = ParseCapture(doc.RootElement);
        if (string.IsNullOrWhiteSpace(capture.Id))
        {
            throw new PaymentOperationException("PayPal did not return a capture ID.", 502);
        }

        if (capture.PayPalFee == null && capture.NetAmount == null)
        {
            try
            {
                var full = await GetCaptureAsync(capture.Id, cancellationToken);
                MergeCapture(capture, full);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unable to fetch capture details for {CaptureId}; using capture response as-is.", capture.Id);
            }
        }

        return capture;
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = BuildMoney(amount, currency)
        };

        using var doc = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body,
            idempotencyKey,
            preferRepresentation: true,
            cancellationToken);

        if (doc == null)
        {
            throw new PaymentOperationException("PayPal returned an empty reauthorization response.", 502);
        }

        var authorization = ParseAuthorization(doc.RootElement);
        if (string.IsNullOrWhiteSpace(authorization.Id))
        {
            throw new PaymentOperationException("PayPal did not return a reauthorization ID.", 502);
        }

        if (authorization.ExpiresAt == null)
        {
            try
            {
                var full = await GetAuthorizationAsync(authorization.Id, cancellationToken);
                MergeAuthorization(authorization, full);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unable to fetch reauthorization details for {AuthorizationId}.", authorization.Id);
            }
        }

        return authorization;
    }

    public async Task VoidAuthorizationAsync(string authorizationId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        using var doc = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            idempotencyKey,
            preferRepresentation: true,
            cancellationToken);
        // 204 No Content is the documented minimal response.
    }

    public async Task<PayPalCaptureResult> GetCaptureAsync(string captureId, CancellationToken cancellationToken = default)
    {
        using var doc = await SendAsync(HttpMethod.Get, $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}", null, null, preferRepresentation: false, cancellationToken);
        if (doc == null)
        {
            throw new PaymentOperationException("PayPal returned an empty capture details response.", 502);
        }

        return ParseCapture(doc.RootElement);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string idempotencyKey,
        string? invoiceId = null,
        string? customId = null,
        string? noteToPayer = null,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = BuildMoney(amount, currency)
        };
        if (!string.IsNullOrWhiteSpace(invoiceId))
        {
            body["invoice_id"] = invoiceId;
        }
        if (!string.IsNullOrWhiteSpace(customId))
        {
            body["custom_id"] = customId;
        }
        if (!string.IsNullOrWhiteSpace(noteToPayer))
        {
            body["note_to_payer"] = noteToPayer;
        }

        using var doc = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body,
            idempotencyKey,
            preferRepresentation: true,
            cancellationToken);

        if (doc == null)
        {
            throw new PaymentOperationException("PayPal returned an empty refund response.", 502);
        }

        return ParseRefund(doc.RootElement);
    }

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        PayPalCreatePaymentTokenRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var card = new Dictionary<string, object?>
        {
            ["name"] = request.CardholderName,
            ["number"] = request.CardNumber,
            ["expiry"] = request.CardExpiry,
            ["security_code"] = request.CardSecurityCode
        };
        var billingAddress = BuildBillingAddress(request.BillingAddress);
        if (billingAddress != null)
        {
            card["billing_address"] = billingAddress;
        }

        var paymentSource = new Dictionary<string, object?>
        {
            ["card"] = card
        };
        var body = new Dictionary<string, object?>
        {
            ["payment_source"] = paymentSource
        };
        if (!string.IsNullOrWhiteSpace(request.MerchantCustomerId))
        {
            body["customer"] = new Dictionary<string, object?>
            {
                ["merchant_customer_id"] = request.MerchantCustomerId
            };
        }

        using var doc = await SendAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            body,
            idempotencyKey,
            preferRepresentation: false,
            cancellationToken);

        if (doc == null)
        {
            throw new PaymentOperationException("PayPal returned an empty payment token response.", 502);
        }

        return ParsePaymentToken(doc.RootElement);
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default)
    {
        try
        {
            using var doc = await SendAsync(
                HttpMethod.Delete,
                $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
                null,
                null,
                preferRepresentation: false,
                cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.PayPalStatusCode == 404)
        {
            // Already gone in the vault; deleting locally still satisfies the request.
        }
    }

    public async Task<IReadOnlyList<PayPalTransaction>> GetTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (to < from)
        {
            throw new PaymentOperationException("The 'to' date must be greater than or equal to the 'from' date.", 400);
        }

        var transactions = new List<PayPalTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursor = from;
        const int pageSize = 500;

        while (true)
        {
            var chunkEnd = cursor.AddDays(30);
            if (chunkEnd > to)
            {
                chunkEnd = to;
            }

            var page = 1;
            while (true)
            {
                var query =
                    $"start_date={Uri.EscapeDataString(FormatDate(cursor))}" +
                    $"&end_date={Uri.EscapeDataString(FormatDate(chunkEnd))}" +
                    $"&fields=transaction_info&page_size={pageSize}&page={page}";

                using var doc = await SendAsync(
                    HttpMethod.Get,
                    $"/v1/reporting/transactions?{query}",
                    null,
                    null,
                    preferRepresentation: false,
                    cancellationToken,
                    enforceIso8601Format: true);

                if (doc == null)
                {
                    break;
                }

                var root = doc.RootElement;
                var count = 0;
                if (root.TryGetProperty("transaction_details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var detail in details.EnumerateArray())
                    {
                        count++;
                        var transaction = ParseTransaction(detail);
                        if (transaction == null)
                        {
                            continue;
                        }
                        if (string.IsNullOrWhiteSpace(transaction.TransactionId) || seen.Add(transaction.TransactionId))
                        {
                            transactions.Add(transaction);
                        }
                    }
                }

                var totalPages = GetInt(root, "total_pages") ?? 0;
                if (totalPages > 0)
                {
                    if (page >= totalPages)
                    {
                        break;
                    }
                    page++;
                }
                else
                {
                    if (count < pageSize)
                    {
                        break;
                    }
                    page++;
                }

                if (page > 10000)
                {
                    throw new PaymentOperationException("PayPal transaction search returned too many pages.", 502);
                }
            }

            if (chunkEnd >= to)
            {
                break;
            }
            cursor = chunkEnd;
        }

        return transactions;
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
        {
            throw new PaymentOperationException("PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret.", 500);
        }

        var now = DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(_cachedToken) && now < _tokenExpiresAt)
        {
            return _cachedToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (!string.IsNullOrWhiteSpace(_cachedToken) && now < _tokenExpiresAt)
            {
                return _cachedToken!;
            }

            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{GetBaseUrl()}/v1/oauth2/token");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogInformation("PayPal token request returned {StatusCode}", (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                throw BuildException((int)response.StatusCode, responseBody, "/v1/oauth2/token");
            }

            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            var accessToken = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw new PaymentOperationException("PayPal did not return an access token.", 502);
            }

            var expiresIn = GetInt(root, "expires_in") ?? 300;
            _cachedToken = accessToken;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(expiresIn - 60, 30));
            return _cachedToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<JsonDocument?> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        string? idempotencyKey,
        bool preferRepresentation,
        CancellationToken cancellationToken,
        bool enforceIso8601Format = false)
    {
        var accessToken = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(method, $"{GetBaseUrl()}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation("PayPal-Request-Id", idempotencyKey);
        }
        if (preferRepresentation)
        {
            request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
        }
        if (enforceIso8601Format)
        {
            request.Headers.TryAddWithoutValidation("PayPal-Enforce-ISO8601-Format", "true");
        }
        if (body != null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger.LogInformation("PayPal {Method} {Path} returned {StatusCode}", method, path, (int)response.StatusCode);

        if (!response.IsSuccessStatusCode)
        {
            throw BuildException((int)response.StatusCode, responseBody, path);
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(responseBody);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "PayPal returned non-JSON content for {Method} {Path}.", method, path);
            throw new PaymentOperationException("PayPal returned an invalid response.", 502);
        }
    }

    private PayPalApiException BuildException(int statusCode, string responseBody, string path)
    {
        string? name = null;
        string? message = null;
        string? debugId = null;
        var details = new List<PayPalErrorDetail>();

        try
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                using var doc = JsonDocument.Parse(responseBody);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    name = GetString(root, "name");
                    message = GetString(root, "message");
                    debugId = GetString(root, "debug_id");
                    if (root.TryGetProperty("details", out var detailsElement) && detailsElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in detailsElement.EnumerateArray())
                        {
                            details.Add(new PayPalErrorDetail
                            {
                                Field = GetString(item, "field"),
                                Value = GetString(item, "value"),
                                Issue = GetString(item, "issue"),
                                Description = GetString(item, "description"),
                                Location = GetString(item, "location")
                            });
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Keep generic message below.
        }

        message ??= $"PayPal request failed with HTTP status {statusCode}.";
        var exception = new PayPalApiException(statusCode, name, message, debugId, details);
        _logger.LogWarning(
            "PayPal API error on {Path}: HTTP {StatusCode} {Name} {Issue} debug_id={DebugId}",
            path,
            statusCode,
            name,
            exception.PrimaryIssue,
            debugId);
        return exception;
    }

    private string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return _options.BaseUrl!.TrimEnd('/');
        }

        var environment = (_options.Environment ?? string.Empty).Trim().ToLowerInvariant();
        return environment switch
        {
            "sandbox" => "https://api-m.sandbox.paypal.com",
            "live" or "production" => "https://api-m.paypal.com",
            _ => throw new PaymentOperationException("PayPal environment is not configured. Set PayPal:Environment to sandbox or live.", 500)
        };
    }

    private static Dictionary<string, object?> BuildMoney(decimal amount, string currency)
    {
        return new Dictionary<string, object?>
        {
            ["currency_code"] = currency,
            ["value"] = decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture)
        };
    }

    private static Dictionary<string, object?>? BuildBillingAddress(PayPalBillingAddress? address)
    {
        if (address == null)
        {
            return null;
        }

        var result = new Dictionary<string, object?>();
        AddIfPresent(result, "address_line_1", address.AddressLine1);
        AddIfPresent(result, "address_line_2", address.AddressLine2);
        AddIfPresent(result, "admin_area_2", address.City);
        AddIfPresent(result, "admin_area_1", address.State);
        AddIfPresent(result, "postal_code", address.ZipCode);
        AddIfPresent(result, "country_code", address.CountryCode);
        return result.Count > 0 ? result : null;
    }

    private static void AddIfPresent(Dictionary<string, object?> target, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            target[key] = value.Trim();
        }
    }

    private static string FormatDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    private static PayPalOrderResult ParseOrder(JsonElement root)
    {
        var result = new PayPalOrderResult
        {
            OrderId = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty
        };

        result.PayerActionRequired = string.Equals(result.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase);
        if (!result.PayerActionRequired && root.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
            {
                if (string.Equals(GetString(link, "rel"), "payer-action", StringComparison.OrdinalIgnoreCase))
                {
                    result.PayerActionRequired = true;
                    break;
                }
            }
        }

        if (root.TryGetProperty("payment_source", out var paymentSource) &&
            paymentSource.ValueKind == JsonValueKind.Object &&
            paymentSource.TryGetProperty("card", out var card) &&
            card.ValueKind == JsonValueKind.Object)
        {
            result.CardLast4 = GetString(card, "last_digits");
            result.CardBrand = GetString(card, "brand");
        }

        if (root.TryGetProperty("purchase_units", out var purchaseUnits) && purchaseUnits.ValueKind == JsonValueKind.Array)
        {
            foreach (var unit in purchaseUnits.EnumerateArray())
            {
                if (!unit.TryGetProperty("payments", out var payments) || payments.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (payments.TryGetProperty("authorizations", out var authorizations) && authorizations.ValueKind == JsonValueKind.Array)
                {
                    foreach (var authorization in authorizations.EnumerateArray())
                    {
                        result.Authorizations.Add(ParseAuthorization(authorization));
                    }
                }

                if (payments.TryGetProperty("captures", out var captures) && captures.ValueKind == JsonValueKind.Array)
                {
                    foreach (var capture in captures.EnumerateArray())
                    {
                        result.Captures.Add(ParseCapture(capture));
                    }
                }
            }
        }

        return result;
    }

    private static PayPalAuthorizationResult ParseAuthorization(JsonElement element)
    {
        var result = new PayPalAuthorizationResult
        {
            Id = GetString(element, "id") ?? string.Empty,
            Status = GetString(element, "status") ?? string.Empty,
            ExpiresAt = ParseDateTimeOffset(GetString(element, "expiration_time"))
        };

        if (element.TryGetProperty("amount", out var amount) && amount.ValueKind == JsonValueKind.Object)
        {
            result.Amount = ParseMoneyValue(amount);
            result.Currency = GetString(amount, "currency_code");
        }

        return result;
    }

    private static PayPalCaptureResult ParseCapture(JsonElement element)
    {
        var result = new PayPalCaptureResult
        {
            Id = GetString(element, "id") ?? string.Empty,
            Status = GetString(element, "status") ?? string.Empty
        };

        if (element.TryGetProperty("amount", out var amount) && amount.ValueKind == JsonValueKind.Object)
        {
            result.Amount = ParseMoneyValue(amount);
            result.Currency = GetString(amount, "currency_code");
        }

        if (element.TryGetProperty("seller_receivable_breakdown", out var breakdown) && breakdown.ValueKind == JsonValueKind.Object)
        {
            if (breakdown.TryGetProperty("gross_amount", out var gross) && gross.ValueKind == JsonValueKind.Object)
            {
                result.GrossAmount = ParseMoneyValue(gross);
                result.Currency ??= GetString(gross, "currency_code");
            }
            if (breakdown.TryGetProperty("paypal_fee", out var fee) && fee.ValueKind == JsonValueKind.Object)
            {
                result.PayPalFee = ParseMoneyValue(fee);
            }
            if (breakdown.TryGetProperty("net_amount", out var net) && net.ValueKind == JsonValueKind.Object)
            {
                result.NetAmount = ParseMoneyValue(net);
            }
        }

        return result;
    }

    private static PayPalRefundResult ParseRefund(JsonElement element)
    {
        var result = new PayPalRefundResult
        {
            Id = GetString(element, "id") ?? string.Empty,
            Status = GetString(element, "status") ?? string.Empty
        };

        if (element.TryGetProperty("amount", out var amount) && amount.ValueKind == JsonValueKind.Object)
        {
            result.Amount = ParseMoneyValue(amount);
            result.Currency = GetString(amount, "currency_code");
        }

        if (element.TryGetProperty("seller_payable_breakdown", out var breakdown) && breakdown.ValueKind == JsonValueKind.Object)
        {
            if (breakdown.TryGetProperty("gross_amount", out var gross) && gross.ValueKind == JsonValueKind.Object)
            {
                result.Amount ??= ParseMoneyValue(gross);
                result.Currency ??= GetString(gross, "currency_code");
            }
            if (breakdown.TryGetProperty("paypal_fee", out var fee) && fee.ValueKind == JsonValueKind.Object)
            {
                result.PayPalFee = ParseMoneyValue(fee);
            }
            if (breakdown.TryGetProperty("net_amount", out var net) && net.ValueKind == JsonValueKind.Object)
            {
                result.NetAmount = ParseMoneyValue(net);
            }
            if (breakdown.TryGetProperty("total_refunded_amount", out var total) && total.ValueKind == JsonValueKind.Object)
            {
                result.TotalRefundedAmount = ParseMoneyValue(total);
            }
        }

        return result;
    }

    private static PayPalPaymentTokenResult ParsePaymentToken(JsonElement root)
    {
        var result = new PayPalPaymentTokenResult
        {
            Id = GetString(root, "id") ?? string.Empty
        };

        if (root.TryGetProperty("payment_source", out var paymentSource) &&
            paymentSource.ValueKind == JsonValueKind.Object &&
            paymentSource.TryGetProperty("card", out var card) &&
            card.ValueKind == JsonValueKind.Object)
        {
            result.Last4 = GetString(card, "last_digits");
            result.Brand = GetString(card, "brand");
            result.Expiry = GetString(card, "expiry");
            result.CardholderName = GetString(card, "name");
        }

        if (string.IsNullOrWhiteSpace(result.Id))
        {
            throw new PaymentOperationException("PayPal did not return a payment token ID.", 502);
        }

        return result;
    }

    private static PayPalTransaction? ParseTransaction(JsonElement detail)
    {
        if (!detail.TryGetProperty("transaction_info", out var info) || info.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var transaction = new PayPalTransaction
        {
            TransactionId = GetString(info, "transaction_id") ?? string.Empty,
            PayPalReferenceId = GetString(info, "paypal_reference_id"),
            ReferenceIdType = GetString(info, "paypal_reference_id_type"),
            EventCode = GetString(info, "transaction_event_code"),
            Status = GetString(info, "transaction_status"),
            CustomId = GetString(info, "custom_field"),
            InvoiceId = GetString(info, "invoice_id"),
            InitiationDate = ParseDateTimeOffset(GetString(info, "transaction_initiation_date"))
        };

        if (info.TryGetProperty("transaction_amount", out var amount) && amount.ValueKind == JsonValueKind.Object)
        {
            transaction.Amount = ParseMoneyValue(amount) ?? 0m;
            transaction.Currency = GetString(amount, "currency_code") ?? string.Empty;
        }

        if (info.TryGetProperty("fee_amount", out var fee) && fee.ValueKind == JsonValueKind.Object)
        {
            transaction.FeeAmount = ParseMoneyValue(fee);
            transaction.FeeCurrency = GetString(fee, "currency_code");
        }

        return transaction;
    }

    private static void MergeCapture(PayPalCaptureResult target, PayPalCaptureResult source)
    {
        if (string.IsNullOrWhiteSpace(target.Status)) target.Status = source.Status;
        target.Amount ??= source.Amount;
        target.Currency ??= source.Currency;
        target.GrossAmount ??= source.GrossAmount;
        target.PayPalFee ??= source.PayPalFee;
        target.NetAmount ??= source.NetAmount;
    }

    private static void MergeAuthorization(PayPalAuthorizationResult target, PayPalAuthorizationResult source)
    {
        if (string.IsNullOrWhiteSpace(target.Status)) target.Status = source.Status;
        target.Amount ??= source.Amount;
        target.Currency ??= source.Currency;
        target.ExpiresAt ??= source.ExpiresAt;
    }

    private static decimal? ParseMoneyValue(JsonElement money)
    {
        var value = GetString(money, "value");
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static DateTimeOffset? ParseDateTimeOffset(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var property))
        {
            return null;
        }
        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Number => property.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static int? GetInt(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var property))
        {
            return null;
        }
        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var value))
        {
            return value;
        }
        if (property.ValueKind == JsonValueKind.String && int.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return null;
    }
}
