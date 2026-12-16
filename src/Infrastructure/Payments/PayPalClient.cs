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
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(HttpClient httpClient, PayPalOptions options, ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
        _httpClient.Timeout = TimeSpan.FromSeconds(60);
    }

    private string BaseUrl => _options.ResolveBaseUrl();

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(CardInput card, string merchantCustomerId, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["merchant_customer_id"] = merchantCustomerId
            },
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = BuildCardObject(card)
            }
        };

        var element = await SendAsync(HttpMethod.Post, "/v3/vault/payment-tokens", body, NewRequestId(), null, cancellationToken);
        if (!element.HasValue)
        {
            throw new PayPalException(502, "EMPTY_RESPONSE", "PayPal returned an empty response when creating the payment token.");
        }

        var root = element.Value;
        var id = GetString(Prop(root, "id"));
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalException(502, "MISSING_PAYMENT_TOKEN", "PayPal did not return a payment token id.");
        }

        var sourceCard = Prop(Prop(root, "payment_source"), "card");
        return new PayPalPaymentTokenResult
        {
            Id = id,
            Brand = GetString(Prop(sourceCard, "brand")),
            Last4 = GetString(Prop(sourceCard, "last_digits")),
            Expiry = GetString(Prop(sourceCard, "expiry")),
            CardholderName = GetString(Prop(sourceCard, "name")),
            CustomerId = GetString(Prop(Prop(root, "customer"), "id"))
        };
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}", null, NewRequestId(), null, cancellationToken);
        }
        catch (PayPalException ex) when (ex.StatusCode == 404)
        {
            // The token is already gone on PayPal's side.
        }
    }

    public async Task<PayPalAuthorizationResult> CreateAuthorizedOrderAsync(string? vaultId, CardInput? card, decimal amount, string currency, int orderId, CancellationToken cancellationToken = default)
    {
        var cardObject = !string.IsNullOrWhiteSpace(vaultId)
            ? new Dictionary<string, object?> { ["vault_id"] = vaultId }
            : BuildCardObject(card ?? throw new ArgumentNullException(nameof(card)));

        var body = new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["reference_id"] = $"order-{orderId}",
                    ["invoice_id"] = $"ESHOP-{orderId}-{Guid.NewGuid():N}",
                    ["custom_id"] = $"eshop-order-{orderId}",
                    ["description"] = $"eShopOnWeb order {orderId}",
                    ["amount"] = new Dictionary<string, object?>
                    {
                        ["currency_code"] = currency,
                        ["value"] = FormatAmount(amount)
                    }
                }
            },
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = cardObject
            }
        };

        var element = await SendAsync(HttpMethod.Post, "/v2/checkout/orders", body, NewRequestId(), "return=representation", cancellationToken);
        if (!element.HasValue)
        {
            throw new PayPalException(502, "EMPTY_RESPONSE", "PayPal returned an empty response when creating the order.");
        }

        var root = element.Value;
        var paypalOrderId = GetString(Prop(root, "id"))
            ?? throw new PayPalException(502, "MISSING_ORDER_ID", "PayPal did not return an order id.");
        var orderStatus = GetString(Prop(root, "status")) ?? string.Empty;
        var authorization = FindAuthorization(root);

        if (authorization is null)
        {
            if (orderStatus == "PAYER_ACTION_REQUIRED" || HasApproveLink(root))
            {
                throw new PayPalException(422, "PAYER_ACTION_REQUIRED",
                    "PayPal requires the shopper to approve this payment in a browser; browser approval is not supported by this integration.");
            }

            if (orderStatus is "CREATED" or "APPROVED")
            {
                var authorizeBody = new Dictionary<string, object?>
                {
                    ["payment_source"] = new Dictionary<string, object?>
                    {
                        ["card"] = cardObject
                    }
                };
                var authorizeElement = await SendAsync(
                    HttpMethod.Post,
                    $"/v2/checkout/orders/{Uri.EscapeDataString(paypalOrderId)}/authorize",
                    authorizeBody,
                    NewRequestId(),
                    "return=representation",
                    cancellationToken);

                if (authorizeElement.HasValue)
                {
                    root = authorizeElement.Value;
                    orderStatus = GetString(Prop(root, "status")) ?? orderStatus;
                    authorization = FindAuthorization(root);
                }
            }
        }

        if (authorization is null)
        {
            if (orderStatus == "PAYER_ACTION_REQUIRED" || HasApproveLink(root))
            {
                throw new PayPalException(422, "PAYER_ACTION_REQUIRED",
                    "PayPal requires the shopper to approve this payment in a browser; browser approval is not supported by this integration.");
            }
            throw new PayPalException(422, "AUTHORIZATION_NOT_CREATED",
                $"PayPal did not create an authorization for the order (order status: {orderStatus}).");
        }

        return ParseAuthorization(authorization.Value, paypalOrderId, orderStatus, amount, currency);
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(string authorizationId, decimal amount, string currency, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            }
        };

        var element = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body,
            NewRequestId(),
            "return=representation",
            cancellationToken);

        if (!element.HasValue)
        {
            throw new PayPalException(502, "EMPTY_RESPONSE", "PayPal returned an empty response when reauthorizing the payment.");
        }

        var result = ParseAuthorization(element.Value, string.Empty, string.Empty, amount, currency);
        return result;
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, decimal amount, string currency, int orderId, CancellationToken cancellationToken = default)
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

        var element = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body,
            $"eshop-order-{orderId}-capture-{authorizationId}",
            "return=representation",
            cancellationToken);

        if (!element.HasValue)
        {
            throw new PayPalException(502, "EMPTY_RESPONSE", "PayPal returned an empty response when capturing the payment.");
        }

        var root = element.Value;
        var captureId = GetString(Prop(root, "id"))
            ?? throw new PayPalException(502, "MISSING_CAPTURE_ID", "PayPal did not return a capture id.");

        if (!HasBreakdown(root))
        {
            var getElement = await SendAsync(
                HttpMethod.Get,
                $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}",
                null,
                null,
                null,
                cancellationToken);
            if (getElement.HasValue)
            {
                root = getElement.Value;
            }
        }

        return ParseCapture(root, captureId, amount, currency);
    }

    public async Task VoidAuthorizationAsync(string authorizationId, int orderId, CancellationToken cancellationToken = default)
    {
        await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            new Dictionary<string, object?>(),
            $"eshop-order-{orderId}-void",
            "return=representation",
            cancellationToken);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(string captureId, decimal amount, string currency, int orderId, string idempotencyKey, string? reason, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            },
            ["custom_id"] = $"eshop-order-{orderId}"
        };

        if (!string.IsNullOrWhiteSpace(reason))
        {
            body["note_to_payer"] = reason.Length > 255 ? reason.Substring(0, 255) : reason;
        }

        var element = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body,
            BuildPayPalRequestId("refund", orderId, idempotencyKey),
            "return=representation",
            cancellationToken);

        if (!element.HasValue)
        {
            throw new PayPalException(502, "EMPTY_RESPONSE", "PayPal returned an empty response when refunding the payment.");
        }

        var root = element.Value;
        var refundId = GetString(Prop(root, "id"))
            ?? throw new PayPalException(502, "MISSING_REFUND_ID", "PayPal did not return a refund id.");
        var status = GetString(Prop(root, "status")) ?? "COMPLETED";
        var refundAmount = GetMoney(Prop(Prop(root, "amount"), "value"));
        var refundCurrency = GetString(Prop(Prop(root, "amount"), "currency_code"));

        if (!refundAmount.HasValue)
        {
            var getElement = await SendAsync(
                HttpMethod.Get,
                $"/v2/payments/refunds/{Uri.EscapeDataString(refundId)}",
                null,
                null,
                null,
                cancellationToken);
            if (getElement.HasValue)
            {
                root = getElement.Value;
                status = GetString(Prop(root, "status")) ?? status;
                refundAmount = GetMoney(Prop(Prop(root, "amount"), "value"));
                refundCurrency = GetString(Prop(Prop(root, "amount"), "currency_code")) ?? refundCurrency;
            }
        }

        return new PayPalRefundResult
        {
            Id = refundId,
            Status = status,
            Amount = refundAmount ?? amount,
            Currency = refundCurrency ?? currency
        };
    }

    public async Task<List<PayPalTransactionRecord>> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        var results = new List<PayPalTransactionRecord>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var cursor = from;
        while (true)
        {
            var windowEnd = cursor.AddDays(30);
            if (windowEnd > to)
            {
                windowEnd = to;
            }

            await FetchTransactionWindowAsync(cursor, windowEnd, results, seen, cancellationToken);

            if (windowEnd >= to)
            {
                break;
            }

            cursor = windowEnd;
        }

        return results;
    }

    private async Task FetchTransactionWindowAsync(DateTimeOffset start, DateTimeOffset end, List<PayPalTransactionRecord> results, HashSet<string> seen, CancellationToken cancellationToken)
    {
        var startString = FormatSearchDate(start);
        var endString = FormatSearchDate(end);

        for (var page = 1; page <= 1000; page++)
        {
            var path = $"/v1/reporting/transactions?start_date={Uri.EscapeDataString(startString)}&end_date={Uri.EscapeDataString(endString)}&fields=all&page_size=500&page={page}";
            var element = await SendAsync(HttpMethod.Get, path, null, null, null, cancellationToken);
            if (!element.HasValue)
            {
                break;
            }

            var root = element.Value;
            var count = 0;
            if (root.TryGetProperty("transaction_details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                count = details.GetArrayLength();
                foreach (var detail in details.EnumerateArray())
                {
                    var record = ParseTransaction(detail);
                    if (record is null)
                    {
                        continue;
                    }

                    var key = $"{record.TransactionId}|{record.EventCode}|{record.TransactionDate}";
                    if (seen.Add(key))
                    {
                        results.Add(record);
                    }
                }
            }

            var totalPages = GetInt(Prop(root, "total_pages")) ?? 0;
            if (count == 0 || (totalPages > 0 && page >= totalPages))
            {
                break;
            }

            if (totalPages == 0 && count < 500)
            {
                break;
            }
        }
    }

    private async Task<JsonElement?> SendAsync(HttpMethod method, string path, object? body, string? requestId, string? prefer, CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(method, $"{BaseUrl}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
        }
        if (!string.IsNullOrWhiteSpace(prefer))
        {
            request.Headers.TryAddWithoutValidation("Prefer", prefer);
        }

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PayPal request failed: {Method} {Path}", method, path);
            throw new PayPalException(502, "PAYPAL_UNAVAILABLE", "Unable to reach PayPal. Please try again.");
        }

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildException((int)response.StatusCode, content);
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            using var document = JsonDocument.Parse(content);
            return document.RootElement.Clone();
        }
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

            if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
            {
                throw new PayPalException(500, "PAYPAL_NOT_CONFIGURED", "PayPal credentials are not configured.");
            }

            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/v1/oauth2/token");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PayPal token request failed");
                throw new PayPalException(502, "PAYPAL_UNAVAILABLE", "Unable to reach PayPal to obtain an access token.");
            }

            using (response)
            {
                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    throw BuildException((int)response.StatusCode, content);
                }

                using var document = JsonDocument.Parse(content);
                var root = document.RootElement;
                var token = GetString(Prop(root, "access_token"));
                if (string.IsNullOrWhiteSpace(token))
                {
                    throw new PayPalException(502, "MISSING_ACCESS_TOKEN", "PayPal did not return an access token.");
                }

                var expiresIn = GetInt(Prop(root, "expires_in")) ?? 3600;
                _accessToken = token;
                _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60));
                return token;
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static PayPalException BuildException(int statusCode, string content)
    {
        string? issue = null;
        string? message = null;
        string? debugId = null;

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            debugId = GetString(Prop(root, "debug_id"));
            var name = GetString(Prop(root, "name"));
            var rootMessage = GetString(Prop(root, "message"));
            issue = name;

            if (root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in details.EnumerateArray())
                {
                    var detailIssue = GetString(Prop(detail, "issue"));
                    var detailDescription = GetString(Prop(detail, "description"));
                    if (!string.IsNullOrWhiteSpace(detailIssue))
                    {
                        issue = detailIssue;
                    }
                    if (!string.IsNullOrWhiteSpace(detailDescription))
                    {
                        message = detailDescription;
                        break;
                    }
                }
            }

            message ??= rootMessage;
        }
        catch (JsonException)
        {
            // Non-JSON error response.
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = string.IsNullOrWhiteSpace(content) ? $"PayPal returned HTTP {statusCode}." : content;
        }

        return new PayPalException(statusCode, issue, message, debugId, content);
    }

    private static PayPalAuthorizationResult ParseAuthorization(JsonElement authorization, string paypalOrderId, string orderStatus, decimal expectedAmount, string currency)
    {
        var authorizationId = GetString(Prop(authorization, "id"));
        if (string.IsNullOrWhiteSpace(authorizationId))
        {
            throw new PayPalException(502, "MISSING_AUTHORIZATION_ID", "PayPal did not return an authorization id.");
        }

        var status = GetString(Prop(authorization, "status")) ?? string.Empty;
        if (status is "DENIED" or "DECLINED" or "FAILED")
        {
            throw new PayPalException(422, "AUTHORIZATION_DENIED", $"PayPal did not authorize the payment (status: {status}).");
        }

        var amountElement = Prop(authorization, "amount");
        var authorizedAmount = GetMoney(Prop(amountElement, "value"));
        var authorizedCurrency = GetString(Prop(amountElement, "currency_code"));
        if (authorizedAmount.HasValue && authorizedAmount.Value != expectedAmount)
        {
            throw new PayPalException(502, "AMOUNT_MISMATCH",
                $"PayPal authorized {authorizedAmount.Value.ToString("0.00", CultureInfo.InvariantCulture)} {authorizedCurrency} but the order total is {expectedAmount.ToString("0.00", CultureInfo.InvariantCulture)} {currency}.");
        }

        return new PayPalAuthorizationResult
        {
            PayPalOrderId = paypalOrderId,
            OrderStatus = orderStatus,
            AuthorizationId = authorizationId,
            AuthorizationStatus = status,
            ExpirationTime = ParseDate(GetString(Prop(authorization, "expiration_time"))),
            Amount = authorizedAmount,
            Currency = authorizedCurrency
        };
    }

    private static PayPalCaptureResult ParseCapture(JsonElement capture, string fallbackId, decimal fallbackAmount, string fallbackCurrency)
    {
        var id = GetString(Prop(capture, "id")) ?? fallbackId;
        var status = GetString(Prop(capture, "status")) ?? "COMPLETED";
        if (status is "FAILED" or "DECLINED" or "DENIED")
        {
            throw new PayPalException(422, "CAPTURE_FAILED", $"PayPal did not capture the payment (status: {status}).");
        }

        var breakdown = Prop(capture, "seller_receivable_breakdown");
        var capturedAmount = GetMoney(Prop(Prop(breakdown, "gross_amount"), "value"))
            ?? GetMoney(Prop(Prop(capture, "amount"), "value"))
            ?? fallbackAmount;
        var fee = GetMoney(Prop(Prop(breakdown, "paypal_fee"), "value")) ?? 0m;
        var net = GetMoney(Prop(Prop(breakdown, "net_amount"), "value")) ?? (capturedAmount - fee);
        var currency = GetString(Prop(Prop(capture, "amount"), "currency_code"))
            ?? GetString(Prop(Prop(breakdown, "gross_amount"), "currency_code"))
            ?? fallbackCurrency;

        return new PayPalCaptureResult
        {
            Id = id,
            Status = status,
            CapturedAmount = capturedAmount,
            Fee = fee,
            NetAmount = net,
            Currency = currency,
            CapturedAt = ParseDate(GetString(Prop(capture, "create_time"))) ?? DateTimeOffset.UtcNow
        };
    }

    private static PayPalTransactionRecord? ParseTransaction(JsonElement detail)
    {
        var info = Prop(detail, "transaction_info");
        if (!info.HasValue)
        {
            return null;
        }

        var transactionId = GetString(Prop(info.Value, "transaction_id"));
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return null;
        }

        var amountElement = Prop(info.Value, "transaction_amount");
        var feeElement = Prop(info.Value, "fee_amount");
        var payerInfo = Prop(detail, "payer_info");

        return new PayPalTransactionRecord
        {
            TransactionId = transactionId,
            PayPalReferenceId = GetString(Prop(info.Value, "paypal_reference_id")),
            PayPalReferenceIdType = GetString(Prop(info.Value, "paypal_reference_id_type")),
            EventCode = GetString(Prop(info.Value, "transaction_event_code")),
            Status = GetString(Prop(info.Value, "transaction_status")),
            TransactionDate = GetString(Prop(info.Value, "transaction_initiation_date")),
            UpdatedDate = GetString(Prop(info.Value, "transaction_updated_date")),
            Amount = GetMoney(Prop(amountElement, "value")) ?? 0m,
            Currency = GetString(Prop(amountElement, "currency_code")) ?? string.Empty,
            Fee = GetMoney(Prop(feeElement, "value")),
            InvoiceId = GetString(Prop(info.Value, "invoice_id")),
            CustomField = GetString(Prop(info.Value, "custom_field")),
            InstrumentType = GetString(Prop(info.Value, "instrument_type")),
            PayerEmail = GetString(Prop(payerInfo, "email_address"))
        };
    }

    private static JsonElement? FindAuthorization(JsonElement root)
    {
        if (!root.TryGetProperty("purchase_units", out var purchaseUnits) || purchaseUnits.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var unit in purchaseUnits.EnumerateArray())
        {
            var payments = Prop(unit, "payments");
            var authorizations = Prop(payments, "authorizations");
            if (authorizations.HasValue && authorizations.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var authorization in authorizations.Value.EnumerateArray())
                {
                    return authorization;
                }
            }
        }

        return null;
    }

    private static bool HasApproveLink(JsonElement root)
    {
        if (!root.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var link in links.EnumerateArray())
        {
            var rel = GetString(Prop(link, "rel"));
            if (string.Equals(rel, "approve", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rel, "payer-action", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasBreakdown(JsonElement root)
    {
        var breakdown = Prop(root, "seller_receivable_breakdown");
        return breakdown.HasValue && Prop(breakdown, "gross_amount").HasValue;
    }

    private Dictionary<string, object?> BuildCardObject(CardInput card)
    {
        var billing = card.BillingAddress;
        var address = new Dictionary<string, object?>
        {
            ["address_line_1"] = string.IsNullOrWhiteSpace(billing?.AddressLine1) ? "1 Main St" : billing!.AddressLine1!,
            ["admin_area_2"] = string.IsNullOrWhiteSpace(billing?.City) ? "San Jose" : billing!.City!,
            ["admin_area_1"] = string.IsNullOrWhiteSpace(billing?.State) ? "CA" : billing!.State!,
            ["postal_code"] = string.IsNullOrWhiteSpace(billing?.PostalCode) ? "95131" : billing!.PostalCode!,
            ["country_code"] = string.IsNullOrWhiteSpace(billing?.CountryCode) ? "US" : billing!.CountryCode!.ToUpperInvariant()
        };
        if (!string.IsNullOrWhiteSpace(billing?.AddressLine2))
        {
            address["address_line_2"] = billing!.AddressLine2!;
        }

        return new Dictionary<string, object?>
        {
            ["name"] = string.IsNullOrWhiteSpace(card.CardholderName) ? "eShop Shopper" : card.CardholderName!.Trim(),
            ["number"] = NormalizeCardNumber(card.Number),
            ["expiry"] = NormalizeExpiry(card.Expiry),
            ["security_code"] = (card.SecurityCode ?? string.Empty).Trim(),
            ["billing_address"] = address
        };
    }

    private static string NormalizeCardNumber(string? number)
    {
        return new string((number ?? string.Empty).Where(char.IsDigit).ToArray());
    }

    private static string NormalizeExpiry(string? expiry)
    {
        var value = (expiry ?? string.Empty).Trim();
        var parts = value.Split(new[] { '-', '/', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2)
        {
            string year;
            string month;
            if (parts[0].Length == 4)
            {
                year = parts[0];
                month = parts[1];
            }
            else
            {
                month = parts[0];
                year = parts[1];
                if (year.Length == 2)
                {
                    year = "20" + year;
                }
            }

            if (int.TryParse(month, out var monthNumber) && monthNumber >= 1 && monthNumber <= 12 && year.Length == 4)
            {
                return $"{year}-{monthNumber:00}";
            }
        }

        return value;
    }

    private static string FormatAmount(decimal amount)
    {
        return amount.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static string FormatSearchDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    private static string BuildPayPalRequestId(string prefix, int orderId, string idempotencyKey)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(idempotencyKey))).ToLowerInvariant();
        var value = $"{prefix}-{orderId}-{hash}";
        return value.Length > 108 ? value.Substring(0, 108) : value;
    }

    private static string NewRequestId()
    {
        return Guid.NewGuid().ToString("N");
    }

    private static JsonElement? Prop(JsonElement? element, string? property)
    {
        if (!element.HasValue || element.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (property is null)
        {
            return element;
        }
        return element.Value.TryGetProperty(property, out var value) ? value : null;
    }

    private static string? GetString(JsonElement? element)
    {
        if (!element.HasValue)
        {
            return null;
        }
        return element.Value.ValueKind switch
        {
            JsonValueKind.String => element.Value.GetString(),
            JsonValueKind.Number => element.Value.GetRawText(),
            _ => null
        };
    }

    private static int? GetInt(JsonElement? element)
    {
        if (!element.HasValue)
        {
            return null;
        }
        if (element.Value.ValueKind == JsonValueKind.Number && element.Value.TryGetInt32(out var number))
        {
            return number;
        }
        if (element.Value.ValueKind == JsonValueKind.String && int.TryParse(element.Value.GetString(), out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private static decimal? GetMoney(JsonElement? element)
    {
        var raw = GetString(element);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static DateTimeOffset? ParseDate(string? value)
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



