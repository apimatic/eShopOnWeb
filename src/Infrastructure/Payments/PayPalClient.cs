using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private static readonly HttpClient SharedHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    private readonly IOptionsMonitor<PayPalOptions> _optionsMonitor;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt = DateTimeOffset.MinValue;

    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "HUF", "JPY", "TWD"
    };

    public PayPalClient(IOptionsMonitor<PayPalOptions> optionsMonitor, ILogger<PayPalClient> logger)
    {
        _optionsMonitor = optionsMonitor;
        _logger = logger;
    }

    private PayPalOptions Options => _optionsMonitor.CurrentValue;

    private string BaseUrl
    {
        get
        {
            var options = Options;
            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                return options.BaseUrl.TrimEnd('/');
            }

            return string.Equals(options.Environment, "live", StringComparison.OrdinalIgnoreCase)
                ? "https://api-m.paypal.com"
                : "https://api-m.sandbox.paypal.com";
        }
    }

    public async Task<PayPalOrderResult> CreateOrderAsync(decimal amount, string currency, int orderId, string invoiceId, string requestId, CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new JsonArray
            {
                new JsonObject
                {
                    ["reference_id"] = orderId.ToString(CultureInfo.InvariantCulture),
                    ["custom_id"] = $"eshop-order-{orderId}",
                    ["invoice_id"] = invoiceId,
                    ["description"] = $"eShopOnWeb order {orderId}",
                    ["amount"] = new JsonObject
                    {
                        ["currency_code"] = currency,
                        ["value"] = FormatAmount(amount, currency)
                    }
                }
            }
        };

        var root = await SendAsync(HttpMethod.Post, "/v2/checkout/orders", payload, requestId, true, cancellationToken);
        var id = GetString(root, "id");
        var status = GetString(root, "status") ?? "CREATED";
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalApiException(502, "INVALID_RESPONSE", "PayPal did not return an order id.", null, Array.Empty<string>());
        }
        return new PayPalOrderResult(id, status);
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(string paypalOrderId, PayPalCardInput? card, PayPalSavedCardInput? savedCard, string requestId, CancellationToken cancellationToken = default)
    {
        JsonObject paymentSource;
        if (savedCard is not null)
        {
            var cardNode = new JsonObject
            {
                ["vault_id"] = savedCard.VaultId,
                ["stored_credential"] = new JsonObject
                {
                    ["payment_initiator"] = "CUSTOMER",
                    ["payment_type"] = "UNSCHEDULED",
                    ["usage"] = "SUBSEQUENT"
                }
            };
            if (!string.IsNullOrWhiteSpace(savedCard.CardholderName))
            {
                cardNode["name"] = savedCard.CardholderName;
            }
            paymentSource = new JsonObject { ["card"] = cardNode };
        }
        else if (card is not null)
        {
            var cardNode = new JsonObject
            {
                ["name"] = card.Name,
                ["number"] = OnlyDigits(card.Number),
                ["expiry"] = NormalizeExpiry(card.Expiry),
                ["security_code"] = card.SecurityCode
            };
            if (card.BillingAddress is not null)
            {
                var address = new JsonObject
                {
                    ["country_code"] = string.IsNullOrWhiteSpace(card.BillingAddress.CountryCode) ? "US" : card.BillingAddress.CountryCode
                };
                if (!string.IsNullOrWhiteSpace(card.BillingAddress.Line1)) address["address_line_1"] = card.BillingAddress.Line1;
                if (!string.IsNullOrWhiteSpace(card.BillingAddress.Line2)) address["address_line_2"] = card.BillingAddress.Line2;
                if (!string.IsNullOrWhiteSpace(card.BillingAddress.City)) address["admin_area_2"] = card.BillingAddress.City;
                if (!string.IsNullOrWhiteSpace(card.BillingAddress.State)) address["admin_area_1"] = card.BillingAddress.State;
                if (!string.IsNullOrWhiteSpace(card.BillingAddress.PostalCode)) address["postal_code"] = card.BillingAddress.PostalCode;
                cardNode["billing_address"] = address;
            }
            paymentSource = new JsonObject { ["card"] = cardNode };
        }
        else
        {
            throw new ArgumentException("A card or saved card is required.", nameof(card));
        }

        var payload = new JsonObject { ["payment_source"] = paymentSource };
        var root = await SendAsync(HttpMethod.Post, $"/v2/checkout/orders/{Uri.EscapeDataString(paypalOrderId)}/authorize", payload, requestId, true, cancellationToken);

        if (string.Equals(GetString(root, "status"), "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) || HasPayerActionLink(root))
        {
            throw new PayPalChallengeException("PayPal requires payer approval in a browser (3DS or payer-action challenge) before this card payment can be authorized.");
        }

        var authorization = GetFirstAuthorization(root);
        if (authorization is null)
        {
            throw new PayPalApiException(502, "INVALID_RESPONSE", "PayPal did not return an authorization for the order.", null, Array.Empty<string>());
        }

        return new PayPalAuthorizationResult(
            GetString(authorization.Value, "id") ?? string.Empty,
            GetString(authorization.Value, "status") ?? "CREATED",
            ParseDateTime(GetString(authorization.Value, "expiration_time")));
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject
        {
            ["amount"] = new JsonObject
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount, currency)
            }
        };

        var root = await SendAsync(HttpMethod.Post, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize", payload, requestId, true, cancellationToken);
        var id = GetString(root, "id");
        var status = GetString(root, "status") ?? "CREATED";
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalApiException(502, "INVALID_RESPONSE", "PayPal did not return a reauthorized payment id.", null, Array.Empty<string>());
        }
        return new PayPalAuthorizationResult(id, status, ParseDateTime(GetString(root, "expiration_time")));
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, decimal amount, string currency, int orderId, string invoiceId, string requestId, CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject
        {
            ["amount"] = new JsonObject
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount, currency)
            },
            ["final_capture"] = true,
            ["invoice_id"] = invoiceId
        };

        var root = await SendAsync(HttpMethod.Post, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture", payload, requestId, true, cancellationToken);
        var id = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalApiException(502, "INVALID_RESPONSE", "PayPal did not return a capture id.", null, Array.Empty<string>());
        }

        var status = GetString(root, "status") ?? "COMPLETED";
        var amountElement = GetProperty(root, "amount");
        var capturedAmount = ParseMoneyValue(amountElement) ?? amount;
        var captureCurrency = ParseMoneyCurrency(amountElement) ?? currency;

        decimal fee = 0m;
        decimal net = capturedAmount;
        if (root.TryGetProperty("seller_receivable_breakdown", out var breakdown) && breakdown.ValueKind == JsonValueKind.Object)
        {
            if (breakdown.TryGetProperty("paypal_fee", out var feeElement))
            {
                fee = ParseMoneyValue(feeElement) ?? 0m;
            }
            if (breakdown.TryGetProperty("net_amount", out var netElement))
            {
                net = ParseMoneyValue(netElement) ?? (capturedAmount - fee);
            }
            else
            {
                net = capturedAmount - fee;
            }
        }

        return new PayPalCaptureResult(id, status, capturedAmount, captureCurrency, fee, net);
    }

    public async Task<string> VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken = default)
    {
        var root = await SendAsync(HttpMethod.Post, $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void", null, requestId, true, cancellationToken);
        if (root.ValueKind == JsonValueKind.Object)
        {
            return GetString(root, "status") ?? "VOIDED";
        }
        return "VOIDED";
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(string captureId, decimal? amount, string currency, string invoiceId, string idempotencyKey, string? note, CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject
        {
            ["custom_id"] = SafeCustomId($"eshop-refund-{invoiceId}-{idempotencyKey}")
        };
        if (amount.HasValue)
        {
            payload["amount"] = new JsonObject
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount.Value, currency)
            };
        }
        if (!string.IsNullOrWhiteSpace(note))
        {
            payload["note_to_payer"] = note;
        }

        var requestId = BuildRequestId($"refund-{invoiceId}", idempotencyKey);
        var root = await SendAsync(HttpMethod.Post, $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund", payload, requestId, true, cancellationToken);
        var id = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalApiException(502, "INVALID_RESPONSE", "PayPal did not return a refund id.", null, Array.Empty<string>());
        }

        var amountElement = GetProperty(root, "amount");
        var refundedAmount = ParseMoneyValue(amountElement) ?? amount ?? 0m;
        var refundCurrency = ParseMoneyCurrency(amountElement) ?? currency;
        return new PayPalRefundResult(id, GetString(root, "status") ?? "COMPLETED", refundedAmount, refundCurrency);
    }

    public async Task<PayPalSetupTokenResult> CreateSetupTokenAsync(string buyerId, PayPalCardInput card, string requestId, CancellationToken cancellationToken = default)
    {
        var cardNode = new JsonObject
        {
            ["name"] = card.Name,
            ["number"] = OnlyDigits(card.Number),
            ["expiry"] = NormalizeExpiry(card.Expiry),
            ["security_code"] = card.SecurityCode
        };
        if (card.BillingAddress is not null)
        {
            var address = new JsonObject
            {
                ["country_code"] = string.IsNullOrWhiteSpace(card.BillingAddress.CountryCode) ? "US" : card.BillingAddress.CountryCode
            };
            if (!string.IsNullOrWhiteSpace(card.BillingAddress.Line1)) address["address_line_1"] = card.BillingAddress.Line1;
            if (!string.IsNullOrWhiteSpace(card.BillingAddress.Line2)) address["address_line_2"] = card.BillingAddress.Line2;
            if (!string.IsNullOrWhiteSpace(card.BillingAddress.City)) address["admin_area_2"] = card.BillingAddress.City;
            if (!string.IsNullOrWhiteSpace(card.BillingAddress.State)) address["admin_area_1"] = card.BillingAddress.State;
            if (!string.IsNullOrWhiteSpace(card.BillingAddress.PostalCode)) address["postal_code"] = card.BillingAddress.PostalCode;
            cardNode["billing_address"] = address;
        }

        var payload = new JsonObject
        {
            ["customer"] = new JsonObject { ["merchant_customer_id"] = CustomerId(buyerId) },
            ["payment_source"] = new JsonObject { ["card"] = cardNode }
        };

        var root = await SendAsync(HttpMethod.Post, "/v3/vault/setup-tokens", payload, requestId, false, cancellationToken);
        var id = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalApiException(502, "INVALID_RESPONSE", "PayPal did not return a setup token id.", null, Array.Empty<string>());
        }
        var status = GetString(root, "status") ?? "CREATED";
        var cardResponse = GetNestedProperty(root, "payment_source", "card");
        return new PayPalSetupTokenResult(
            id,
            status,
            cardResponse.HasValue ? GetString(cardResponse.Value, "brand") : null,
            cardResponse.HasValue ? GetString(cardResponse.Value, "last_digits") : null,
            cardResponse.HasValue ? GetString(cardResponse.Value, "expiry") : null,
            cardResponse.HasValue ? GetString(cardResponse.Value, "name") : null);
    }

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(string buyerId, string setupTokenId, string requestId, CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject
        {
            ["customer"] = new JsonObject { ["merchant_customer_id"] = CustomerId(buyerId) },
            ["payment_source"] = new JsonObject
            {
                ["token"] = new JsonObject
                {
                    ["id"] = setupTokenId,
                    ["type"] = "SETUP_TOKEN"
                }
            }
        };

        var root = await SendAsync(HttpMethod.Post, "/v3/vault/payment-tokens", payload, requestId, false, cancellationToken);
        var id = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalApiException(502, "INVALID_RESPONSE", "PayPal did not return a payment token id.", null, Array.Empty<string>());
        }
        var cardResponse = GetNestedProperty(root, "payment_source", "card");
        return new PayPalPaymentTokenResult(
            id,
            cardResponse.HasValue ? GetString(cardResponse.Value, "brand") : null,
            cardResponse.HasValue ? GetString(cardResponse.Value, "last_digits") : null,
            cardResponse.HasValue ? GetString(cardResponse.Value, "expiry") : null,
            cardResponse.HasValue ? GetString(cardResponse.Value, "name") : null);
    }

    public async Task DeletePaymentTokenAsync(string paymentTokenId, CancellationToken cancellationToken = default)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, $"/v3/vault/payment-tokens/{Uri.EscapeDataString(paymentTokenId)}", null, null, false, cancellationToken, allowNotFound: true);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == 404)
        {
        }
    }

    public async Task<IReadOnlyList<PayPalTransactionInfo>> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        var results = new List<PayPalTransactionInfo>();
        var start = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        if (end < start)
        {
            throw new ArgumentException("The end of the reconciliation range must be on or after the start.");
        }

        var chunkStart = start;
        while (true)
        {
            var chunkEnd = chunkStart.AddDays(31).AddSeconds(-1);
            if (chunkEnd > end)
            {
                chunkEnd = end;
            }
            if (chunkEnd < chunkStart)
            {
                chunkEnd = chunkStart;
            }

            await SearchChunkAsync(chunkStart, chunkEnd, results, cancellationToken);

            if (chunkEnd >= end)
            {
                break;
            }
            chunkStart = chunkEnd.AddSeconds(1);
        }

        return results;
    }

    private async Task SearchChunkAsync(DateTimeOffset start, DateTimeOffset end, List<PayPalTransactionInfo> results, CancellationToken cancellationToken)
    {
        var startString = start.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var endString = end.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var page = 1;
        const int pageSize = 100;
        var chunkCollected = 0;

        while (true)
        {
            var path = $"/v1/reporting/transactions?start_date={Uri.EscapeDataString(startString)}&end_date={Uri.EscapeDataString(endString)}&fields=transaction_info&page_size={pageSize}&page={page}";
            var root = await SendAsync(HttpMethod.Get, path, null, null, false, cancellationToken);

            var pageCount = 0;
            if (root.TryGetProperty("transaction_details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in details.EnumerateArray())
                {
                    pageCount++;
                    if (!detail.TryGetProperty("transaction_info", out var info) || info.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    results.Add(ParseTransaction(info));
                }
            }

            chunkCollected += pageCount;

            int? totalPages = null;
            if (root.TryGetProperty("total_pages", out var totalPagesElement) && totalPagesElement.ValueKind == JsonValueKind.Number && totalPagesElement.TryGetInt32(out var tp))
            {
                totalPages = tp;
            }
            int? totalItems = null;
            if (root.TryGetProperty("total_items", out var totalItemsElement) && totalItemsElement.ValueKind == JsonValueKind.Number && totalItemsElement.TryGetInt32(out var ti))
            {
                totalItems = ti;
            }

            if (pageCount == 0)
            {
                break;
            }

            if (totalPages.HasValue)
            {
                if (page >= totalPages.Value)
                {
                    break;
                }
            }
            else if (totalItems.HasValue)
            {
                if (chunkCollected >= totalItems.Value)
                {
                    break;
                }
            }
            else if (pageCount < pageSize)
            {
                break;
            }

            page++;
            if (page > 10000)
            {
                break;
            }
        }
    }

    private static PayPalTransactionInfo ParseTransaction(JsonElement info)
    {
        var transactionId = GetString(info, "transaction_id") ?? string.Empty;
        var referenceId = GetString(info, "paypal_reference_id");
        var referenceIdType = GetString(info, "paypal_reference_id_type");
        var eventCode = GetString(info, "transaction_event_code");
        var status = GetString(info, "transaction_status");
        decimal amount = 0m;
        string currency = string.Empty;
        if (info.TryGetProperty("transaction_amount", out var amountElement))
        {
            amount = ParseMoneyValue(amountElement) ?? 0m;
            currency = ParseMoneyCurrency(amountElement) ?? string.Empty;
        }
        decimal? fee = null;
        if (info.TryGetProperty("fee_amount", out var feeElement))
        {
            fee = ParseMoneyValue(feeElement);
        }
        var initiation = ParseDateTime(GetString(info, "transaction_initiation_date"));
        var invoiceId = GetString(info, "invoice_id");
        var customField = GetString(info, "custom_field");
        var instrument = GetString(info, "instrument_type");
        return new PayPalTransactionInfo(transactionId, referenceId, referenceIdType, eventCode, status, amount, currency, fee, initiation, invoiceId, customField, instrument);
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, JsonNode? payload, string? requestId, bool preferRepresentation, CancellationToken cancellationToken, bool allowNotFound = false)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(forceRefresh: attempt > 0, cancellationToken);
            var client = SharedHttpClient;
            using var request = new HttpRequestMessage(method, $"{BaseUrl}{path}");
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
            if (payload is not null)
            {
                request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                InvalidateToken();
                continue;
            }

            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
            {
                return default;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw BuildException(response.StatusCode, body);
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                return default;
            }

            using var document = JsonDocument.Parse(body);
            return document.RootElement.Clone();
        }

        throw new PayPalApiException(401, "UNAUTHORIZED", "PayPal rejected the access token after a refresh attempt.", null, Array.Empty<string>());
    }

    private PayPalApiException BuildException(HttpStatusCode statusCode, string body)
    {
        string name = "PAYPAL_ERROR";
        string message = "PayPal request failed.";
        string? debugId = null;
        var issues = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                name = GetString(root, "name") ?? name;
                message = GetString(root, "message") ?? message;
                debugId = GetString(root, "debug_id");
                if (root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var detail in details.EnumerateArray())
                    {
                        if (detail.ValueKind != JsonValueKind.Object) continue;
                        var issue = GetString(detail, "issue");
                        var description = GetString(detail, "description");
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
        }

        _logger.LogWarning("PayPal API call failed with status {StatusCode} name {Name} debug_id {DebugId} issues {Issues}", (int)statusCode, name, debugId, string.Join("; ", issues));
        return new PayPalApiException((int)statusCode, name, message, debugId, issues);
    }

    private async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && _accessToken is not null && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && _accessToken is not null && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
            {
                return _accessToken;
            }

            var options = Options;
            if (string.IsNullOrWhiteSpace(options.ClientId) || string.IsNullOrWhiteSpace(options.ClientSecret))
            {
                throw new InvalidOperationException("PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret.");
            }

            var client = SharedHttpClient;
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/v1/oauth2/token");
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ClientId}:{options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            using var response = await client.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildException(response.StatusCode, body);
            }

            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var token = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new PayPalApiException(502, "INVALID_RESPONSE", "PayPal did not return an access token.", null, Array.Empty<string>());
            }

            var expiresIn = 300;
            if (root.TryGetProperty("expires_in", out var expiresElement))
            {
                if (expiresElement.ValueKind == JsonValueKind.Number && expiresElement.TryGetInt32(out var seconds))
                {
                    expiresIn = seconds;
                }
                else if (expiresElement.ValueKind == JsonValueKind.String && int.TryParse(expiresElement.GetString(), out var parsed))
                {
                    expiresIn = parsed;
                }
            }

            _accessToken = token;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, expiresIn - 60));
            return token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateToken()
    {
        _accessToken = null;
        _accessTokenExpiresAt = DateTimeOffset.MinValue;
    }

    private static bool HasPayerActionLink(JsonElement root)
    {
        if (!root.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return false;
        }
        foreach (var link in links.EnumerateArray())
        {
            if (link.ValueKind == JsonValueKind.Object &&
                string.Equals(GetString(link, "rel"), "payer-action", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static JsonElement? GetFirstAuthorization(JsonElement root)
    {
        if (!root.TryGetProperty("purchase_units", out var purchaseUnits) || purchaseUnits.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        foreach (var unit in purchaseUnits.EnumerateArray())
        {
            if (!unit.TryGetProperty("payments", out var payments) || payments.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            if (!payments.TryGetProperty("authorizations", out var authorizations) || authorizations.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var authorization in authorizations.EnumerateArray())
            {
                if (authorization.ValueKind == JsonValueKind.Object)
                {
                    return authorization;
                }
            }
        }
        return null;
    }

    private static JsonElement? GetNestedProperty(JsonElement root, string first, string second)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(first, out var firstElement) &&
            firstElement.ValueKind == JsonValueKind.Object &&
            firstElement.TryGetProperty(second, out var secondElement) &&
            secondElement.ValueKind == JsonValueKind.Object)
        {
            return secondElement;
        }
        return null;
    }

    private static JsonElement? GetProperty(JsonElement root, string name)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var element))
        {
            return element;
        }
        return null;
    }

    private static string? GetString(JsonElement root, string name)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var element))
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                return element.GetString();
            }
            if (element.ValueKind == JsonValueKind.Number)
            {
                return element.GetRawText();
            }
        }
        return null;
    }

    private static decimal? ParseMoneyValue(JsonElement? element)
    {
        if (!element.HasValue) return null;
        var value = GetString(element.Value, "value");
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private static string? ParseMoneyCurrency(JsonElement? element)
    {
        if (!element.HasValue) return null;
        return GetString(element.Value, "currency_code");
    }

    private static DateTimeOffset? ParseDateTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private static string FormatAmount(decimal amount, string currency)
    {
        var decimals = ZeroDecimalCurrencies.Contains(currency) ? 0 : 2;
        return Math.Round(amount, decimals, MidpointRounding.AwayFromZero).ToString(decimals == 0 ? "F0" : "F2", CultureInfo.InvariantCulture);
    }

    private static string NormalizeExpiry(string expiry)
    {
        var value = expiry.Trim();
        if (value.Length == 7 && value[4] == '-' && int.TryParse(value[..4], out _) && int.TryParse(value[5..], out _))
        {
            return value;
        }
        var parts = value.Split(new[] { '/', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out var first) && int.TryParse(parts[1], out var second))
        {
            if (first > 12)
            {
                return $"{first:D4}-{second:D2}";
            }
            var year = second < 100 ? 2000 + second : second;
            return $"{year:D4}-{first:D2}";
        }
        return value;
    }

    private static string OnlyDigits(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsDigit(ch)) builder.Append(ch);
        }
        return builder.ToString();
    }

    private static string CustomerId(string buyerId)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(buyerId));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"eshop-{hex[..32]}";
    }

    private static string SafeCustomId(string value)
    {
        var trimmed = value.Length > 127 ? value[..127] : value;
        var builder = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.' || ch == ',' ? ch : '-');
        }
        return builder.ToString();
    }

    private static string BuildRequestId(string prefix, string idempotencyKey)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(idempotencyKey))).ToLowerInvariant();
        var requestId = $"{prefix}-{hash[..32]}";
        return requestId.Length > 108 ? requestId[..108] : requestId;
    }
}



