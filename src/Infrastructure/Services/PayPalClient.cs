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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

public class PayPalClient : IPayPalClient
{
    private readonly HttpClient _httpClient;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(IOptions<PayPalSettings> settings, ILogger<PayPalClient> logger)
    {
        _settings = settings.Value;
        _logger = logger;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
    }

    public async Task<PayPalOrderResult> CreateOrderAsync(
        string referenceId,
        decimal amount,
        string currency,
        string customId,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new
        {
            intent = "AUTHORIZE",
            purchase_units = new object[]
            {
                new
                {
                    reference_id = referenceId,
                    amount = new
                    {
                        currency_code = currency,
                        value = CardNormalizer.FormatAmount(amount)
                    },
                    custom_id = customId,
                    invoice_id = invoiceId,
                    description = $"eShop order {referenceId}"
                }
            }
        };

        using var doc = await SendAsync(HttpMethod.Post, "/v2/checkout/orders", body, requestId, true, true, cancellationToken);
        var root = RequireRoot(doc, "create order");
        return new PayPalOrderResult
        {
            OrderId = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty
        };
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        string payPalOrderId,
        CardDetails? card,
        string? vaultId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        object cardSource;
        if (!string.IsNullOrWhiteSpace(vaultId))
        {
            cardSource = new Dictionary<string, object?>
            {
                ["vault_id"] = vaultId
            };
        }
        else
        {
            if (card == null)
            {
                throw new PaymentOperationException(400, "CARD_REQUIRED", "Card details are required for a one-off payment.");
            }

            var address = card.BillingAddress ?? new CardBillingAddress();
            var addressBody = new Dictionary<string, object?>
            {
                ["address_line_1"] = address.AddressLine1,
                ["admin_area_2"] = address.City,
                ["admin_area_1"] = address.State,
                ["postal_code"] = address.PostalCode,
                ["country_code"] = address.CountryCode
            };
            if (!string.IsNullOrWhiteSpace(address.AddressLine2))
            {
                addressBody["address_line_2"] = address.AddressLine2;
            }

            cardSource = new Dictionary<string, object?>
            {
                ["name"] = card.Name,
                ["number"] = card.Number,
                ["expiry"] = card.Expiry,
                ["security_code"] = card.SecurityCode,
                ["billing_address"] = addressBody
            };
        }

        var body = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = cardSource
            }
        };

        using var doc = await SendAsync(
            HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize",
            body,
            requestId,
            true,
            true,
            cancellationToken);

        var root = RequireRoot(doc, "authorize order");
        var authorization = GetAuthorizationElement(root);
        if (authorization == null)
        {
            var status = GetString(root, "status");
            if (string.Equals(status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) || HasPayerActionLink(root))
            {
                throw new PayPalApprovalRequiredException(
                    "PayPal requires the shopper to approve this card payment in a browser; the headless API cannot complete an interactive approval.");
            }

            throw new PayPalApiException(502, "UNEXPECTED_RESPONSE", "PayPal did not return an authorization for the order.");
        }

        var result = ParseAuthorization(authorization.Value, payPalOrderId);
        if (string.IsNullOrWhiteSpace(result.AuthorizationId))
        {
            throw new PayPalApiException(502, "UNEXPECTED_RESPONSE", "PayPal returned an authorization without an id.");
        }

        return result;
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new
        {
            amount = new
            {
                currency_code = currency,
                value = CardNormalizer.FormatAmount(amount)
            }
        };

        using var doc = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body,
            requestId,
            true,
            true,
            cancellationToken);

        var root = RequireRoot(doc, "reauthorize payment");
        var result = ParseAuthorization(root, null);
        if (string.IsNullOrWhiteSpace(result.AuthorizationId))
        {
            result.AuthorizationId = authorizationId;
        }

        return result;
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new
        {
            amount = new
            {
                currency_code = currency,
                value = CardNormalizer.FormatAmount(amount)
            },
            final_capture = true
        };

        using var doc = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body,
            requestId,
            true,
            true,
            cancellationToken);

        var root = RequireRoot(doc, "capture payment");
        var amountElement = GetProperty(root, "amount");
        var breakdown = GetProperty(root, "seller_receivable_breakdown");

        var result = new PayPalCaptureResult
        {
            CaptureId = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            Amount = ParseMoney(amountElement) ?? 0m,
            Currency = GetMoneyCurrency(amountElement) ?? string.Empty,
            Fee = ParseMoney(GetProperty(breakdown, "paypal_fee")),
            NetAmount = ParseMoney(GetProperty(breakdown, "net_amount")),
            CapturedAt = ParseDate(GetString(root, "create_time"))
        };

        if (string.IsNullOrWhiteSpace(result.CaptureId))
        {
            throw new PayPalApiException(502, "UNEXPECTED_RESPONSE", "PayPal returned a capture without an id.");
        }

        return result;
    }

    public async Task<PayPalAuthorizationResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        using var doc = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            requestId,
            true,
            true,
            cancellationToken);

        if (doc == null)
        {
            return new PayPalAuthorizationResult
            {
                AuthorizationId = authorizationId,
                Status = "VOIDED"
            };
        }

        var root = doc.RootElement;
        var result = ParseAuthorization(root, null);
        if (string.IsNullOrWhiteSpace(result.AuthorizationId))
        {
            result.AuthorizationId = authorizationId;
        }
        if (string.IsNullOrWhiteSpace(result.Status))
        {
            result.Status = "VOIDED";
        }

        return result;
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string? noteToPayer,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>();
        if (amount.HasValue)
        {
            body["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = CardNormalizer.FormatAmount(amount.Value)
            };
        }
        if (!string.IsNullOrWhiteSpace(noteToPayer))
        {
            body["note_to_payer"] = noteToPayer;
        }

        using var doc = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body,
            requestId,
            true,
            true,
            cancellationToken);

        var root = RequireRoot(doc, "refund payment");
        var amountElement = GetProperty(root, "amount");
        var payableBreakdown = GetProperty(root, "seller_payable_breakdown");

        var result = new PayPalRefundResult
        {
            RefundId = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            Amount = ParseMoney(amountElement) ?? 0m,
            Currency = GetMoneyCurrency(amountElement) ?? currency,
            TotalRefundedAmount = ParseMoney(GetProperty(payableBreakdown, "total_refunded_amount"))
        };

        if (string.IsNullOrWhiteSpace(result.RefundId))
        {
            throw new PayPalApiException(502, "UNEXPECTED_RESPONSE", "PayPal returned a refund without an id.");
        }

        return result;
    }

    public async Task<PayPalVaultedCard> SaveCardAsync(
        string merchantCustomerId,
        CardDetails card,
        CancellationToken cancellationToken = default)
    {
        var address = card.BillingAddress ?? new CardBillingAddress();
        var addressBody = new Dictionary<string, object?>
        {
            ["address_line_1"] = address.AddressLine1,
            ["admin_area_2"] = address.City,
            ["admin_area_1"] = address.State,
            ["postal_code"] = address.PostalCode,
            ["country_code"] = address.CountryCode
        };
        if (!string.IsNullOrWhiteSpace(address.AddressLine2))
        {
            addressBody["address_line_2"] = address.AddressLine2;
        }

        var setupBody = new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["merchant_customer_id"] = merchantCustomerId
            },
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = new Dictionary<string, object?>
                {
                    ["name"] = card.Name,
                    ["number"] = card.Number,
                    ["expiry"] = card.Expiry,
                    ["security_code"] = card.SecurityCode,
                    ["billing_address"] = addressBody
                }
            }
        };

        using var setupDoc = await SendAsync(
            HttpMethod.Post,
            "/v3/vault/setup-tokens",
            setupBody,
            $"eshop-vault-setup-{Guid.NewGuid():N}",
            true,
            true,
            cancellationToken);

        var setupRoot = RequireRoot(setupDoc, "create setup token");
        var setupTokenId = GetString(setupRoot, "id");
        var setupStatus = GetString(setupRoot, "status");
        if (string.IsNullOrWhiteSpace(setupTokenId))
        {
            throw new PayPalApiException(502, "UNEXPECTED_RESPONSE", "PayPal returned a setup token without an id.");
        }
        if (string.Equals(setupStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PayPalApprovalRequiredException(
                "PayPal requires the shopper to approve saving this card in a browser; the headless API cannot complete an interactive approval.");
        }
        if (!string.Equals(setupStatus, "APPROVED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PayPalApiException(409, "VAULT_NOT_APPROVED", $"PayPal setup token status is '{setupStatus}'; the card could not be vaulted without additional approval.");
        }

        var tokenBody = new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["merchant_customer_id"] = merchantCustomerId
            },
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["token"] = new Dictionary<string, object?>
                {
                    ["id"] = setupTokenId,
                    ["type"] = "SETUP_TOKEN"
                }
            }
        };

        using var tokenDoc = await SendAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            tokenBody,
            $"eshop-vault-token-{Guid.NewGuid():N}",
            true,
            true,
            cancellationToken);

        var tokenRoot = RequireRoot(tokenDoc, "create payment token");
        var paymentTokenId = GetString(tokenRoot, "id");
        if (string.IsNullOrWhiteSpace(paymentTokenId))
        {
            throw new PayPalApiException(502, "UNEXPECTED_RESPONSE", "PayPal returned a payment token without an id.");
        }

        var cardSource = GetProperty(GetProperty(tokenRoot, "payment_source"), "card");
        var customerId = GetString(GetProperty(tokenRoot, "customer"), "id");

        return new PayPalVaultedCard
        {
            PaymentTokenId = paymentTokenId,
            Brand = GetString(cardSource, "brand") ?? "UNKNOWN",
            Last4 = GetString(cardSource, "last_digits") ?? CardNormalizer.Last4(card.Number),
            Expiry = GetString(cardSource, "expiry") ?? card.Expiry,
            CardholderName = GetString(cardSource, "name") ?? card.Name,
            CustomerId = customerId
        };
    }

    public async Task DeletePaymentTokenAsync(
        string paymentTokenId,
        CancellationToken cancellationToken = default)
    {
        using var doc = await SendAsync(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(paymentTokenId)}",
            null,
            null,
            false,
            true,
            cancellationToken);
    }

    public async Task<List<PayPalTransaction>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var startUtc = from.ToUniversalTime();
        var endUtc = to.ToUniversalTime();
        if (endUtc <= startUtc)
        {
            return new List<PayPalTransaction>();
        }

        var results = new List<PayPalTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursor = startUtc;

        while (cursor < endUtc)
        {
            var chunkEnd = cursor.AddDays(30);
            if (chunkEnd > endUtc)
            {
                chunkEnd = endUtc;
            }

            var chunk = await FetchTransactionsChunkAsync(cursor, chunkEnd, cancellationToken);
            foreach (var transaction in chunk)
            {
                var key = string.Join("|",
                    transaction.TransactionId,
                    transaction.EventCode,
                    transaction.Status,
                    transaction.InitiationDate?.ToString("O", CultureInfo.InvariantCulture),
                    transaction.Amount.ToString("0.00", CultureInfo.InvariantCulture),
                    transaction.Currency);
                if (seen.Add(key))
                {
                    results.Add(transaction);
                }
            }

            cursor = chunkEnd;
        }

        return results;
    }

    private async Task<List<PayPalTransaction>> FetchTransactionsChunkAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken)
    {
        var transactions = new List<PayPalTransaction>();
        const int pageSize = 500;
        var page = 1;
        var totalPages = 0;

        while (true)
        {
            var startText = start.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            var endText = end.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            var path = $"/v1/reporting/transactions?start_date={Uri.EscapeDataString(startText)}&end_date={Uri.EscapeDataString(endText)}&fields=transaction_info&page_size={pageSize}&page={page}";

            using var doc = await SendAsync(HttpMethod.Get, path, null, null, false, true, cancellationToken);
            if (doc == null)
            {
                break;
            }

            var root = doc.RootElement;
            var countOnPage = 0;
            if (TryGetProperty(root, "transaction_details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in details.EnumerateArray())
                {
                    var transaction = ParseTransaction(item);
                    if (transaction != null)
                    {
                        transactions.Add(transaction);
                    }
                    countOnPage++;
                }
            }

            if (TryGetProperty(root, "total_pages", out var totalPagesElement) && totalPagesElement.ValueKind == JsonValueKind.Number)
            {
                totalPages = totalPagesElement.GetInt32();
            }

            if (totalPages > 0)
            {
                if (page >= totalPages)
                {
                    break;
                }
            }
            else if (countOnPage < pageSize)
            {
                break;
            }

            if (page >= 10000)
            {
                break;
            }

            page++;
        }

        return transactions;
    }

    private static PayPalTransaction? ParseTransaction(JsonElement item)
    {
        var info = GetProperty(item, "transaction_info");
        if (info == null)
        {
            return null;
        }

        var infoValue = info.Value;
        var amountElement = GetProperty(infoValue, "transaction_amount");
        var feeElement = GetProperty(infoValue, "fee_amount");
        var amount = ParseMoney(amountElement) ?? 0m;
        var fee = ParseMoney(feeElement);
        decimal? net = fee.HasValue ? amount - Math.Abs(fee.Value) : amount;

        return new PayPalTransaction
        {
            TransactionId = GetString(infoValue, "transaction_id") ?? string.Empty,
            PayPalReferenceId = GetString(infoValue, "paypal_reference_id"),
            PayPalReferenceIdType = GetString(infoValue, "paypal_reference_id_type"),
            EventCode = GetString(infoValue, "transaction_event_code"),
            Status = GetString(infoValue, "transaction_status"),
            Amount = amount,
            Currency = GetMoneyCurrency(amountElement) ?? string.Empty,
            FeeAmount = fee,
            NetAmount = net,
            InitiationDate = ParseDate(GetString(infoValue, "transaction_initiation_date")),
            InvoiceId = GetString(infoValue, "invoice_id"),
            CustomField = GetString(infoValue, "custom_field"),
            InstrumentType = GetString(infoValue, "instrument_type"),
            Note = GetString(infoValue, "transaction_note")
        };
    }

    private async Task<JsonDocument?> SendAsync(
        HttpMethod method,
        string pathAndQuery,
        object? body,
        string? requestId,
        bool preferRepresentation,
        bool includeAuthentication,
        CancellationToken cancellationToken)
    {
        if (includeAuthentication)
        {
            var token = await GetAccessTokenAsync(false, cancellationToken);
            var response = await SendOnceAsync(method, pathAndQuery, body, requestId, preferRepresentation, token, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                response.Dispose();
                token = await GetAccessTokenAsync(true, cancellationToken);
                response = await SendOnceAsync(method, pathAndQuery, body, requestId, preferRepresentation, token, cancellationToken);
            }

            return await ReadResponseAsync(response, method, pathAndQuery, cancellationToken);
        }

        var unauthenticatedResponse = await SendOnceAsync(method, pathAndQuery, body, requestId, preferRepresentation, null, cancellationToken);
        return await ReadResponseAsync(unauthenticatedResponse, method, pathAndQuery, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        HttpMethod method,
        string pathAndQuery,
        object? body,
        string? requestId,
        bool preferRepresentation,
        string? accessToken,
        CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(method, CombineUrl(GetBaseUrl(), pathAndQuery));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }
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
            var json = JsonSerializer.Serialize(body);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        try
        {
            return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new PayPalApiException(503, "PAYPAL_UNAVAILABLE", "PayPal could not be reached. Please retry the operation.", null, null, ex);
        }
        finally
        {
            request.Dispose();
        }
    }

    private async Task<JsonDocument?> ReadResponseAsync(
        HttpResponseMessage response,
        HttpMethod method,
        string pathAndQuery,
        CancellationToken cancellationToken)
    {
        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildApiException(response.StatusCode, content);
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            try
            {
                return JsonDocument.Parse(content);
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "PayPal returned invalid JSON for {Method} {Path} (status {StatusCode}).", method, pathAndQuery, (int)response.StatusCode);
                throw new PayPalApiException(502, "INVALID_RESPONSE", "PayPal returned an unreadable response.", null, null, ex);
            }
        }
    }

    private PayPalApiException BuildApiException(HttpStatusCode statusCode, string content)
    {
        string? name = null;
        string? message = null;
        string? debugId = null;
        var issues = new List<string>();

        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            name = GetString(root, "name");
            message = GetString(root, "message");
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
            message = "PayPal returned an error response.";
        }

        _logger.LogWarning(
            "PayPal API error {StatusCode} {ErrorName} debug_id={DebugId} issues={Issues}",
            (int)statusCode,
            name,
            debugId,
            string.Join(",", issues));

        return new PayPalApiException(
            (int)statusCode,
            name,
            message ?? $"PayPal request failed with status {(int)statusCode}.",
            debugId,
            issues);
    }

    private async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && !string.IsNullOrWhiteSpace(_accessToken) && _tokenExpiresAt > DateTimeOffset.UtcNow.AddSeconds(30))
            {
                return _accessToken!;
            }

            if (string.IsNullOrWhiteSpace(_settings.ClientId) || string.IsNullOrWhiteSpace(_settings.ClientSecret))
            {
                throw new PaymentOperationException(500, "PAYPAL_NOT_CONFIGURED", "PayPal credentials are not configured.");
            }

            var tokenUrl = CombineUrl(GetBaseUrl(), "/v1/oauth2/token");
            var request = new HttpRequestMessage(HttpMethod.Post, tokenUrl);
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ClientId}:{_settings.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                throw new PayPalApiException(503, "PAYPAL_UNAVAILABLE", "PayPal could not be reached. Please retry the operation.", null, null, ex);
            }
            finally
            {
                request.Dispose();
            }

            using (response)
            {
                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    throw BuildApiException(response.StatusCode, content);
                }

                using var doc = JsonDocument.Parse(content);
                var root = doc.RootElement;
                var token = GetString(root, "access_token");
                if (string.IsNullOrWhiteSpace(token))
                {
                    throw new PayPalApiException(502, "INVALID_TOKEN_RESPONSE", "PayPal did not return an access token.");
                }

                var expiresIn = 3600;
                if (TryGetProperty(root, "expires_in", out var expiresElement) && expiresElement.ValueKind == JsonValueKind.Number)
                {
                    expiresIn = expiresElement.GetInt32();
                }

                _accessToken = token;
                _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, expiresIn));
                return token!;
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            return _settings.BaseUrl!.TrimEnd('/');
        }

        var environment = (_settings.Environment ?? string.Empty).Trim().ToLowerInvariant();
        return environment switch
        {
            "live" or "production" => "https://api-m.paypal.com",
            "sandbox" => "https://api-m.sandbox.paypal.com",
            _ => throw new PaymentOperationException(500, "PAYPAL_NOT_CONFIGURED", "PayPal:Environment must be configured as 'sandbox' or 'live', or PayPal:BaseUrl must be set.")
        };
    }

    private static string CombineUrl(string baseUrl, string path)
    {
        return baseUrl.TrimEnd('/') + "/" + path.TrimStart('/');
    }

    private static JsonElement RequireRoot(JsonDocument? doc, string operation)
    {
        if (doc == null)
        {
            throw new PayPalApiException(502, "EMPTY_RESPONSE", $"PayPal returned an empty response for {operation}.");
        }
        return doc.RootElement;
    }

    private static JsonElement? GetAuthorizationElement(JsonElement root)
    {
        var purchaseUnits = GetProperty(root, "purchase_units");
        if (purchaseUnits == null || purchaseUnits.Value.ValueKind != JsonValueKind.Array || purchaseUnits.Value.GetArrayLength() == 0)
        {
            return null;
        }

        var firstUnit = purchaseUnits.Value[0];
        var payments = GetProperty(firstUnit, "payments");
        var authorizations = GetProperty(payments, "authorizations");
        if (authorizations == null || authorizations.Value.ValueKind != JsonValueKind.Array || authorizations.Value.GetArrayLength() == 0)
        {
            return null;
        }

        return authorizations.Value[0];
    }

    private static bool HasPayerActionLink(JsonElement root)
    {
        if (!TryGetProperty(root, "links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var link in links.EnumerateArray())
        {
            var rel = GetString(link, "rel");
            if (string.Equals(rel, "payer-action", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static PayPalAuthorizationResult ParseAuthorization(JsonElement authorization, string? payPalOrderId)
    {
        var amountElement = GetProperty(authorization, "amount");
        return new PayPalAuthorizationResult
        {
            AuthorizationId = GetString(authorization, "id") ?? string.Empty,
            Status = GetString(authorization, "status") ?? string.Empty,
            Amount = ParseMoney(amountElement) ?? 0m,
            Currency = GetMoneyCurrency(amountElement) ?? string.Empty,
            CreatedAt = ParseDate(GetString(authorization, "create_time")),
            ExpiresAt = ParseDate(GetString(authorization, "expiration_time")),
            PayPalOrderId = payPalOrderId
        };
    }

    private static bool TryGetProperty(JsonElement? element, string name, out JsonElement value)
    {
        value = default;
        if (element == null || element.Value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return element.Value.TryGetProperty(name, out value);
    }

    private static JsonElement? GetProperty(JsonElement? element, string name)
    {
        if (TryGetProperty(element, name, out var value))
        {
            return value;
        }
        return null;
    }

    private static string? GetString(JsonElement? element, string name)
    {
        if (TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }
        return null;
    }

    private static decimal? ParseMoney(JsonElement? money)
    {
        if (money == null || money.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var value = GetString(money, "value");
        if (value != null && decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? GetMoneyCurrency(JsonElement? money)
    {
        return GetString(money, "currency_code");
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }
}
