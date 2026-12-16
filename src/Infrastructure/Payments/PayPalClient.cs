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
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalClient> _logger;

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(HttpClient httpClient, IOptions<PayPalOptions> options, ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    private string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return _options.BaseUrl.Trim().TrimEnd('/');
        }

        var environment = _options.Environment?.Trim();
        if (string.Equals(environment, "live", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(environment, "production", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.paypal.com";
        }

        return "https://api-m.sandbox.paypal.com";
    }

    private string BuildUrl(string relativePath)
    {
        return GetBaseUrl() + "/" + relativePath.TrimStart('/');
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
                throw new PaymentOperationException(503, "PAYPAL_NOT_CONFIGURED",
                    "PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("v1/oauth2/token"));
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogDebug("PayPal token request returned {StatusCode}", (int)response.StatusCode);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildException(response.StatusCode, body);
            }

            using var document = ParseDocument(body);
            var root = document.RootElement;
            var token = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new PayPalException(502, "INVALID_TOKEN_RESPONSE", "PayPal did not return an access token.");
            }

            var expiresIn = GetInt(root, "expires_in") ?? 3600;
            _accessToken = token;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, expiresIn - 60));
            return token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<JsonDocument> SendJsonAsync(HttpMethod method, string relativeUrl, object? body,
        string? requestId, bool preferRepresentation, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(forceRefresh: attempt > 0, cancellationToken);
            using var request = new HttpRequestMessage(method, BuildUrl(relativeUrl));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (!string.IsNullOrWhiteSpace(requestId))
            {
                request.Headers.TryAddWithoutValidation("PayPal-Request-Id", NormalizeRequestId(requestId));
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
            _logger.LogDebug("PayPal {Method} {Url} returned {StatusCode}", method, relativeUrl, (int)response.StatusCode);

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw BuildException(response.StatusCode, responseBody);
            }

            return ParseDocument(responseBody);
        }

        throw new PayPalException(502, "UNAUTHORIZED", "PayPal rejected the access token.");
    }

    public async Task<PayPalCreateOrderResult> CreateOrderAsync(decimal amount, string currency, string customId,
        string requestId, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["reference_id"] = "default",
                    ["custom_id"] = customId,
                    ["description"] = $"eShopOnWeb order {customId}",
                    ["amount"] = new Dictionary<string, object?>
                    {
                        ["currency_code"] = currency,
                        ["value"] = FormatAmount(amount, currency)
                    }
                }
            }
        };

        using var document = await SendJsonAsync(HttpMethod.Post, "v2/checkout/orders", body, requestId,
            preferRepresentation: true, cancellationToken);
        var root = document.RootElement;
        var orderId = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(orderId))
        {
            throw new PayPalException(502, "INVALID_RESPONSE", "PayPal did not return an order id.");
        }

        return new PayPalCreateOrderResult(orderId, GetString(root, "status") ?? string.Empty);
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(string payPalOrderId, PayPalCardSource source,
        string requestId, CancellationToken cancellationToken = default)
    {
        if (source.VaultId is not null)
        {
            var cardBody = new Dictionary<string, object?>
            {
                ["vault_id"] = source.VaultId,
                ["stored_credential"] = new Dictionary<string, object?>
                {
                    ["payment_initiator"] = "CUSTOMER",
                    ["payment_type"] = "ONE_TIME",
                    ["usage"] = "SUBSEQUENT"
                }
            };
            var body = new Dictionary<string, object?>
            {
                ["payment_source"] = new Dictionary<string, object?> { ["card"] = cardBody }
            };
            using var document = await SendJsonAsync(HttpMethod.Post,
                $"v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize", body, requestId,
                preferRepresentation: true, cancellationToken);
            return ParseAuthorizationResponse(document.RootElement, payPalOrderId);
        }

        var card = source.Card ?? throw new PaymentOperationException(400, "CARD_REQUIRED", "Card details are required.");
        var cardPayload = new Dictionary<string, object?>
        {
            ["name"] = card.Name,
            ["number"] = card.Number,
            ["expiry"] = card.Expiry,
            ["security_code"] = card.SecurityCode
        };
        if (card.BillingAddress is not null)
        {
            cardPayload["billing_address"] = BuildAddress(card.BillingAddress);
        }

        var directBody = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?> { ["card"] = cardPayload }
        };

        using var directDocument = await SendJsonAsync(HttpMethod.Post,
            $"v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize", directBody, requestId,
            preferRepresentation: true, cancellationToken);
        return ParseAuthorizationResponse(directDocument.RootElement, payPalOrderId);
    }

    private static PayPalAuthorizationResult ParseAuthorizationResponse(JsonElement root, string fallbackOrderId)
    {
        var orderId = GetString(root, "id") ?? fallbackOrderId;
        var orderStatus = GetString(root, "status") ?? string.Empty;

        if (string.Equals(orderStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
            HasLink(root, "approve"))
        {
            throw new PaymentOperationException(422, "PAYER_ACTION_REQUIRED",
                "PayPal requires the shopper to approve this card payment in a browser. This API does not support an approval round-trip.");
        }

        JsonElement? authorization = null;
        decimal? amount = null;
        string? currency = null;
        if (root.TryGetProperty("purchase_units", out var purchaseUnits) &&
            purchaseUnits.ValueKind == JsonValueKind.Array && purchaseUnits.GetArrayLength() > 0)
        {
            var purchaseUnit = purchaseUnits[0];
            if (purchaseUnit.TryGetProperty("amount", out var unitAmount))
            {
                amount = GetMoneyValue(unitAmount);
                currency = GetString(unitAmount, "currency_code");
            }

            if (purchaseUnit.TryGetProperty("payments", out var payments) &&
                payments.TryGetProperty("authorizations", out var authorizations) &&
                authorizations.ValueKind == JsonValueKind.Array && authorizations.GetArrayLength() > 0)
            {
                authorization = authorizations[0];
            }
        }

        if (authorization is null)
        {
            throw new PaymentOperationException(422, "PAYMENT_NOT_AUTHORIZED",
                $"PayPal did not return an authorization for the order (status: {orderStatus}).");
        }

        var auth = authorization.Value;
        var authId = GetString(auth, "id");
        var authStatus = GetString(auth, "status");
        if (string.Equals(authStatus, "DENIED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(authStatus, "FAILED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(orderStatus, "DENIED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(orderStatus, "FAILED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(422, "PAYMENT_DECLINED",
                $"PayPal did not authorize the card payment (authorization status: {authStatus ?? "unknown"}).");
        }

        if (string.IsNullOrWhiteSpace(authId))
        {
            throw new PayPalException(502, "INVALID_RESPONSE", "PayPal did not return an authorization id.");
        }

        if (auth.TryGetProperty("amount", out var authAmount))
        {
            amount = GetMoneyValue(authAmount) ?? amount;
            currency = GetString(authAmount, "currency_code") ?? currency;
        }

        return new PayPalAuthorizationResult(
            orderId,
            authId,
            orderStatus,
            authStatus,
            amount ?? 0m,
            currency ?? string.Empty,
            ParseDate(GetString(auth, "create_time")),
            ParseDate(GetString(auth, "expiration_time")));
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, decimal amount,
        string currency, string requestId, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount, currency)
            },
            ["final_capture"] = true
        };

        using var document = await SendJsonAsync(HttpMethod.Post,
            $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture", body, requestId,
            preferRepresentation: true, cancellationToken);
        var root = document.RootElement;
        var captureId = GetString(root, "id");
        var status = GetString(root, "status") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(captureId))
        {
            throw new PayPalException(502, "INVALID_RESPONSE", "PayPal did not return a capture id.");
        }

        if (string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(422, "CAPTURE_FAILED",
                $"PayPal did not capture the payment (status: {status}).");
        }

        var capturedAmount = 0m;
        var capturedCurrency = currency;
        if (root.TryGetProperty("amount", out var amountElement))
        {
            capturedAmount = GetMoneyValue(amountElement) ?? amount;
            capturedCurrency = GetString(amountElement, "currency_code") ?? currency;
        }

        decimal? gross = null;
        decimal? fee = null;
        decimal? net = null;
        if (root.TryGetProperty("seller_receivable_breakdown", out var breakdown))
        {
            if (breakdown.TryGetProperty("gross_amount", out var grossElement))
                gross = GetMoneyValue(grossElement);
            if (breakdown.TryGetProperty("paypal_fee", out var feeElement))
                fee = GetMoneyValue(feeElement);
            if (breakdown.TryGetProperty("net_amount", out var netElement))
                net = GetMoneyValue(netElement);
        }

        return new PayPalCaptureResult(
            captureId,
            status,
            capturedAmount,
            capturedCurrency,
            gross,
            fee,
            net,
            ParseDate(GetString(root, "create_time")));
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAuthorizationAsync(string authorizationId, decimal amount,
        string currency, string requestId, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount, currency)
            }
        };

        using var document = await SendJsonAsync(HttpMethod.Post,
            $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize", body, requestId,
            preferRepresentation: true, cancellationToken);
        var root = document.RootElement;
        var newAuthorizationId = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(newAuthorizationId))
        {
            newAuthorizationId = authorizationId;
        }

        var status = GetString(root, "status") ?? string.Empty;
        if (string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(422, "REAUTHORIZATION_FAILED",
                $"PayPal did not renew the authorization (status: {status}).");
        }

        decimal authorizedAmount = amount;
        string authorizedCurrency = currency;
        if (root.TryGetProperty("amount", out var amountElement))
        {
            authorizedAmount = GetMoneyValue(amountElement) ?? amount;
            authorizedCurrency = GetString(amountElement, "currency_code") ?? currency;
        }

        return new PayPalAuthorizationResult(
            string.Empty,
            newAuthorizationId,
            status,
            status,
            authorizedAmount,
            authorizedCurrency,
            ParseDate(GetString(root, "create_time")),
            ParseDate(GetString(root, "expiration_time")));
    }

    public async Task<PayPalVoidResult> VoidAuthorizationAsync(string authorizationId, string requestId,
        CancellationToken cancellationToken = default)
    {
        using var document = await SendJsonAsync(HttpMethod.Post,
            $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void", body: null, requestId,
            preferRepresentation: true, cancellationToken);
        var root = document.RootElement;
        var status = root.ValueKind == JsonValueKind.Object ? GetString(root, "status") : null;
        return new PayPalVoidResult(status);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(string captureId, decimal amount, string currency,
        string customId, string requestId, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount, currency)
            },
            ["custom_id"] = customId
        };

        using var document = await SendJsonAsync(HttpMethod.Post,
            $"v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund", body, requestId,
            preferRepresentation: true, cancellationToken);
        var root = document.RootElement;
        var refundId = GetString(root, "id");
        var status = GetString(root, "status") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(refundId))
        {
            throw new PayPalException(502, "INVALID_RESPONSE", "PayPal did not return a refund id.");
        }

        if (string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(422, "REFUND_FAILED",
                $"PayPal did not process the refund (status: {status}).");
        }

        decimal refundAmount = amount;
        string refundCurrency = currency;
        if (root.TryGetProperty("amount", out var amountElement))
        {
            refundAmount = GetMoneyValue(amountElement) ?? amount;
            refundCurrency = GetString(amountElement, "currency_code") ?? currency;
        }

        decimal? totalRefunded = null;
        if (root.TryGetProperty("seller_payable_breakdown", out var breakdown) &&
            breakdown.TryGetProperty("total_refunded_amount", out var totalElement))
        {
            totalRefunded = GetMoneyValue(totalElement);
        }

        return new PayPalRefundResult(
            refundId,
            status,
            refundAmount,
            refundCurrency,
            totalRefunded,
            ParseDate(GetString(root, "create_time")));
    }

    public async Task<PayPalSavedCardResult> CreatePaymentTokenFromCardAsync(PayPalCardDetails card, string requestId,
        CancellationToken cancellationToken = default)
    {
        var cardPayload = new Dictionary<string, object?>
        {
            ["number"] = card.Number,
            ["expiry"] = card.Expiry,
            ["name"] = card.Name
        };
        if (card.BillingAddress is not null)
        {
            cardPayload["billing_address"] = BuildAddress(card.BillingAddress);
        }

        var setupBody = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?> { ["card"] = cardPayload }
        };

        using var setupDocument = await SendJsonAsync(HttpMethod.Post, "v3/vault/setup-tokens", setupBody,
            requestId + "-setup", preferRepresentation: false, cancellationToken);
        var setupRoot = setupDocument.RootElement;
        var setupId = GetString(setupRoot, "id");
        var setupStatus = GetString(setupRoot, "status") ?? string.Empty;
        if (string.Equals(setupStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
            HasLink(setupRoot, "approve"))
        {
            throw new PaymentOperationException(422, "PAYER_ACTION_REQUIRED",
                "PayPal requires the shopper to approve saving this card in a browser. This API does not support an approval round-trip.");
        }

        if (!string.Equals(setupStatus, "APPROVED", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(setupStatus) &&
            !string.Equals(setupStatus, "CREATED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(422, "CARD_SETUP_FAILED",
                $"PayPal did not approve the card setup (status: {setupStatus}).");
        }

        if (string.IsNullOrWhiteSpace(setupId))
        {
            throw new PayPalException(502, "INVALID_RESPONSE", "PayPal did not return a setup token id.");
        }

        var tokenBody = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["token"] = new Dictionary<string, object?>
                {
                    ["id"] = setupId,
                    ["type"] = "SETUP_TOKEN"
                }
            }
        };

        using var tokenDocument = await SendJsonAsync(HttpMethod.Post, "v3/vault/payment-tokens", tokenBody,
            requestId + "-token", preferRepresentation: false, cancellationToken);
        var tokenRoot = tokenDocument.RootElement;
        var paymentTokenId = GetString(tokenRoot, "id");
        if (string.IsNullOrWhiteSpace(paymentTokenId))
        {
            throw new PayPalException(502, "INVALID_RESPONSE", "PayPal did not return a payment token id.");
        }

        var cardElement = TryGetCard(tokenRoot) ?? TryGetCard(setupRoot);
        var last4 = cardElement is { } c ? GetString(c, "last_digits") : null;
        var brand = cardElement is { } b ? GetString(b, "brand") : null;
        var expiry = cardElement is { } e ? GetString(e, "expiry") : null;
        var name = cardElement is { } n ? GetString(n, "name") : null;

        var digits = new string(card.Number.Where(char.IsDigit).ToArray());
        last4 ??= digits.Length >= 4 ? digits[^4..] : null;
        expiry ??= card.Expiry;

        return new PayPalSavedCardResult(paymentTokenId, setupId, last4, brand, expiry, name ?? card.Name);
    }

    public async Task DeletePaymentTokenAsync(string paymentTokenId, string requestId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var _ = await SendJsonAsync(HttpMethod.Delete,
                $"v3/vault/payment-tokens/{Uri.EscapeDataString(paymentTokenId)}", body: null, requestId,
                preferRepresentation: false, cancellationToken);
        }
        catch (PayPalException ex) when (ex.StatusCode == 404)
        {
            // Already removed from the PayPal vault: the desired end state is reached.
        }
    }

    public async Task<PayPalTransactionSearchResult> GetTransactionsPageAsync(DateTimeOffset startDate,
        DateTimeOffset endDate, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        var start = FormatPayPalDate(startDate);
        var end = FormatPayPalDate(endDate);
        var url = "v1/reporting/transactions" +
                  $"?start_date={Uri.EscapeDataString(start)}" +
                  $"&end_date={Uri.EscapeDataString(end)}" +
                  $"&fields=all&page_size={pageSize}&page={page}";

        var token = await GetAccessTokenAsync(forceRefresh: false, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl(url));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("PayPal-Enforce-ISO8601-Format", "true");

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            token = await GetAccessTokenAsync(forceRefresh: true, cancellationToken);
            using var retryRequest = new HttpRequestMessage(HttpMethod.Get, BuildUrl(url));
            retryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            retryRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            retryRequest.Headers.TryAddWithoutValidation("PayPal-Enforce-ISO8601-Format", "true");
            using var retryResponse = await _httpClient.SendAsync(retryRequest, cancellationToken);
            body = await retryResponse.Content.ReadAsStringAsync(cancellationToken);
            if (!retryResponse.IsSuccessStatusCode)
            {
                throw BuildException(retryResponse.StatusCode, body);
            }
        }
        else if (!response.IsSuccessStatusCode)
        {
            throw BuildException(response.StatusCode, body);
        }

        using var document = ParseDocument(body);
        var root = document.RootElement;
        var transactions = new List<PayPalTransaction>();

        if (root.TryGetProperty("transaction_details", out var details) &&
            details.ValueKind == JsonValueKind.Array)
        {
            foreach (var detail in details.EnumerateArray())
            {
                if (!detail.TryGetProperty("transaction_info", out var info) ||
                    info.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var transaction = new PayPalTransaction
                {
                    TransactionId = GetString(info, "transaction_id"),
                    PayPalReferenceId = GetString(info, "paypal_reference_id"),
                    PayPalReferenceIdType = GetString(info, "paypal_reference_id_type"),
                    EventCode = GetString(info, "transaction_event_code"),
                    InitiationDate = GetString(info, "transaction_initiation_date"),
                    UpdatedDate = GetString(info, "transaction_updated_date"),
                    Status = GetString(info, "transaction_status"),
                    InvoiceId = GetString(info, "invoice_id"),
                    CustomId = GetString(info, "custom_field"),
                    InstrumentType = GetString(info, "instrument_type"),
                    InstrumentSubType = GetString(info, "instrument_sub_type"),
                    TransactionNote = GetString(info, "transaction_note"),
                    TransactionSubject = GetString(info, "transaction_subject")
                };

                if (info.TryGetProperty("transaction_amount", out var amountElement))
                {
                    transaction.Amount = GetMoneyValue(amountElement);
                    transaction.Currency = GetString(amountElement, "currency_code");
                }

                if (info.TryGetProperty("fee_amount", out var feeElement))
                {
                    transaction.FeeAmount = GetMoneyValue(feeElement);
                }

                if (detail.TryGetProperty("payer_info", out var payerInfo) &&
                    payerInfo.ValueKind == JsonValueKind.Object)
                {
                    transaction.PayerEmail = GetString(payerInfo, "email_address");
                }

                transactions.Add(transaction);
            }
        }

        var responsePage = GetInt(root, "page") ?? page;
        var totalPages = GetInt(root, "total_pages") ?? 0;
        var totalItems = GetInt(root, "total_items") ?? transactions.Count;
        var hasNext = totalPages > responsePage;
        if (!hasNext && root.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
            {
                if (string.Equals(GetString(link, "rel"), "next", StringComparison.OrdinalIgnoreCase))
                {
                    hasNext = true;
                    break;
                }
            }
        }

        return new PayPalTransactionSearchResult(transactions, responsePage, totalPages, totalItems, hasNext);
    }

    private static Dictionary<string, object?> BuildAddress(PayPalAddress address)
    {
        var payload = new Dictionary<string, object?>
        {
            ["country_code"] = address.CountryCode
        };
        if (!string.IsNullOrWhiteSpace(address.AddressLine1)) payload["address_line_1"] = address.AddressLine1;
        if (!string.IsNullOrWhiteSpace(address.AddressLine2)) payload["address_line_2"] = address.AddressLine2;
        if (!string.IsNullOrWhiteSpace(address.AdminArea1)) payload["admin_area_1"] = address.AdminArea1;
        if (!string.IsNullOrWhiteSpace(address.AdminArea2)) payload["admin_area_2"] = address.AdminArea2;
        if (!string.IsNullOrWhiteSpace(address.AdminArea3)) payload["admin_area_3"] = address.AdminArea3;
        if (!string.IsNullOrWhiteSpace(address.PostalCode)) payload["postal_code"] = address.PostalCode;
        return payload;
    }

    private static JsonElement? TryGetCard(JsonElement root)
    {
        if (root.TryGetProperty("payment_source", out var paymentSource) &&
            paymentSource.TryGetProperty("card", out var card) &&
            card.ValueKind == JsonValueKind.Object)
        {
            return card;
        }
        return null;
    }

    private static bool HasLink(JsonElement root, string rel)
    {
        if (!root.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        return links.EnumerateArray().Any(link =>
            string.Equals(GetString(link, "rel"), rel, StringComparison.OrdinalIgnoreCase));
    }

    private static JsonDocument ParseDocument(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return JsonDocument.Parse("{}");
        }

        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new PayPalException(502, "INVALID_RESPONSE", "PayPal returned a non-JSON response.");
        }
    }

    private static PayPalException BuildException(HttpStatusCode statusCode, string body)
    {
        var name = string.Empty;
        var message = string.Empty;
        string? debugId = null;
        var issues = new List<string>();

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            name = GetString(root, "name") ?? GetString(root, "error") ?? string.Empty;
            message = GetString(root, "message") ?? GetString(root, "error_description") ?? string.Empty;
            debugId = GetString(root, "debug_id");

            if (root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in details.EnumerateArray())
                {
                    var issue = GetString(detail, "issue");
                    var description = GetString(detail, "description");
                    if (!string.IsNullOrWhiteSpace(issue))
                    {
                        issues.Add(string.IsNullOrWhiteSpace(description) ? issue : $"{issue}: {description}");
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to raw body handling.
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = body.Length > 1000 ? body[..1000] : body;
        }

        return new PayPalException((int)statusCode, name, message, issues, debugId);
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
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => value.ToString()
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

        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static decimal? GetMoneyValue(JsonElement money)
    {
        if (money.ValueKind != JsonValueKind.Object || !money.TryGetProperty("value", out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.GetDecimal();
        }

        if (value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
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

    private static string FormatPayPalDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    private static string FormatAmount(decimal amount, string currency)
    {
        var zeroDecimal = currency.Equals("JPY", StringComparison.OrdinalIgnoreCase) ||
                          currency.Equals("HUF", StringComparison.OrdinalIgnoreCase) ||
                          currency.Equals("TWD", StringComparison.OrdinalIgnoreCase);
        if (zeroDecimal)
        {
            return Math.Round(amount, 0, MidpointRounding.AwayFromZero)
                .ToString("0", CultureInfo.InvariantCulture);
        }

        return Math.Round(amount, 2, MidpointRounding.AwayFromZero)
            .ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static string NormalizeRequestId(string requestId)
    {
        if (requestId.Length <= 10000)
        {
            return requestId;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(requestId)));
        return "esh-" + hash;
    }
}
