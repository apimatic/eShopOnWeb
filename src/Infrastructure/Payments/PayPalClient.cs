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
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptions<PayPalOptions> _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private string? _tokenCacheKey;
    private DateTimeOffset _accessTokenExpiresAt = DateTimeOffset.MinValue;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = null
    };

    public PayPalClient(IHttpClientFactory httpClientFactory, IOptions<PayPalOptions> options, ILogger<PayPalClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
    }

    private string GetBaseUrl()
    {
        var configured = _options.Value.BaseUrl;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim().TrimEnd('/');
        }

        var environment = _options.Value.Environment?.Trim();
        if (string.Equals(environment, "live", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.paypal.com";
        }

        return "https://api-m.sandbox.paypal.com";
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"{GetBaseUrl()}|{_options.Value.ClientId}";
        var now = DateTimeOffset.UtcNow;
        if (!string.IsNullOrEmpty(_accessToken) && now < _accessTokenExpiresAt &&
            string.Equals(_tokenCacheKey, cacheKey, StringComparison.Ordinal))
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (!string.IsNullOrEmpty(_accessToken) && now < _accessTokenExpiresAt &&
                string.Equals(_tokenCacheKey, cacheKey, StringComparison.Ordinal))
            {
                return _accessToken;
            }

            var clientId = _options.Value.ClientId;
            var clientSecret = _options.Value.ClientSecret;
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                throw new PayPalApiException(500, "PayPal credentials are not configured (PayPal:ClientId / PayPal:ClientSecret).", "CONFIGURATION_ERROR");
            }

            var tokenUrl = GetBaseUrl() + "/v1/oauth2/token";
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenUrl);
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            var client = _httpClientFactory.CreateClient("PayPal");
            using var response = await client.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                ThrowPayPalError(response, body, "POST", "/v1/oauth2/token");
            }

            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var token = GetString(root, "access_token", "accessToken");
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new PayPalApiException(502, "PayPal token response did not include an access token.", "INVALID_TOKEN_RESPONSE");
            }

            var expiresIn = GetInt(root, "expires_in", "expiresIn") ?? 300;
            var lifetimeSeconds = expiresIn > 120 ? expiresIn - 60 : Math.Max(30, expiresIn / 2);
            _accessToken = token;
            _tokenCacheKey = cacheKey;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetimeSeconds);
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
        _tokenCacheKey = null;
        _accessTokenExpiresAt = DateTimeOffset.MinValue;
    }

    private async Task<PayPalHttpResponse> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        bool authenticated,
        bool allowNotFound,
        CancellationToken cancellationToken)
    {
        var json = body is null ? null : JsonSerializer.Serialize(body, JsonOptions);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = authenticated ? await GetAccessTokenAsync(cancellationToken) : null;
            using var request = new HttpRequestMessage(method, GetBaseUrl() + path);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (authenticated)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            if (!string.IsNullOrWhiteSpace(requestId))
            {
                request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
            }
            request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
            if (json is not null)
            {
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            var client = _httpClientFactory.CreateClient("PayPal");
            using var response = await client.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (authenticated && response.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0)
            {
                InvalidateToken();
                continue;
            }

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound && allowNotFound)
            {
                return new PayPalHttpResponse((int)response.StatusCode, responseBody);
            }

            if (!response.IsSuccessStatusCode)
            {
                ThrowPayPalError(response, responseBody, method.Method, path);
            }

            return new PayPalHttpResponse((int)response.StatusCode, responseBody);
        }

        throw new PayPalApiException(502, "PayPal request failed after retry.", "RETRY_EXHAUSTED");
    }

    private void ThrowPayPalError(HttpResponseMessage response, string body, string method, string path)
    {
        var status = (int)response.StatusCode;
        string? name = null;
        string? message = null;
        string? debugId = null;
        var issues = new List<string>();

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                name = GetString(root, "name", "error");
                message = GetString(root, "message", "error_description", "errorDescription");
                debugId = GetString(root, "debug_id", "debugId");
                if (root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var detail in details.EnumerateArray())
                    {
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
            catch (JsonException)
            {
                message = "PayPal returned a non-JSON error response.";
            }
        }

        message ??= $"PayPal request failed with HTTP {status}.";
        _logger.LogWarning("PayPal API call failed. Method={Method} Path={Path} Status={Status} Error={Error} DebugId={DebugId}",
            method, path, status, name, debugId);

        throw new PayPalApiException(status, message, name, debugId, issues);
    }

    public async Task<PayPalOrderResult> CreateOrderAsync(string amount, string currency, int orderId, string invoiceId, string requestId, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new List<Dictionary<string, object?>>
            {
                new()
                {
                    ["reference_id"] = $"order-{orderId}",
                    ["custom_id"] = invoiceId,
                    ["invoice_id"] = invoiceId,
                    ["description"] = $"eShopOnWeb order {orderId}",
                    ["amount"] = new Dictionary<string, object?>
                    {
                        ["currency_code"] = currency,
                        ["value"] = amount
                    }
                }
            }
        };

        var response = await SendAsync(HttpMethod.Post, "/v2/checkout/orders", body, requestId, true, false, cancellationToken);
        using var document = JsonDocument.Parse(response.Body);
        var root = document.RootElement;
        var id = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalApiException(502, "PayPal create order response did not include an order id.", "INVALID_CREATE_ORDER_RESPONSE");
        }

        return new PayPalOrderResult
        {
            Id = id,
            Status = GetString(root, "status")
        };
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(string payPalOrderId, IDictionary<string, object?> paymentSource, string requestId, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["payment_source"] = paymentSource
        };

        var path = $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize";
        var response = await SendAsync(HttpMethod.Post, path, body, requestId, true, false, cancellationToken);
        using var document = JsonDocument.Parse(response.Body);
        var root = document.RootElement;

        var result = new PayPalAuthorizationResult
        {
            PayPalOrderId = GetString(root, "id") ?? payPalOrderId,
            OrderStatus = GetString(root, "status")
        };

        if (string.Equals(result.OrderStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            result.PayerActionRequired = true;
        }

        if (root.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
            {
                var rel = GetString(link, "rel");
                if (!string.IsNullOrWhiteSpace(rel) &&
                    (rel.Equals("payer-action", StringComparison.OrdinalIgnoreCase) || rel.Equals("approve", StringComparison.OrdinalIgnoreCase)))
                {
                    result.PayerActionRequired = true;
                    result.PayerActionUrl = GetString(link, "href");
                }
            }
        }

        JsonElement authorization = default;
        var foundAuthorization = false;
        if (TryGetAny(root, out var purchaseUnits, "purchase_units", "purchaseUnits") && purchaseUnits.ValueKind == JsonValueKind.Array)
        {
            foreach (var purchaseUnit in purchaseUnits.EnumerateArray())
            {
                if (TryGetAny(purchaseUnit, out var payments, "payments") &&
                    TryGetAny(payments, out var authorizations, "authorizations") &&
                    authorizations.ValueKind == JsonValueKind.Array)
                {
                    foreach (var candidate in authorizations.EnumerateArray())
                    {
                        authorization = candidate;
                        foundAuthorization = true;
                        break;
                    }
                }
                if (foundAuthorization)
                {
                    break;
                }
            }
        }

        if (foundAuthorization)
        {
            result.AuthorizationId = GetString(authorization, "id");
            result.AuthorizationStatus = GetString(authorization, "status") ?? result.OrderStatus;
            result.ExpirationTime = GetDateTimeOffset(authorization, "expiration_time", "expirationTime");
        }

        if (string.IsNullOrWhiteSpace(result.AuthorizationId))
        {
            result.AuthorizationId = GetString(root, "authorization_id", "authorizationId");
        }

        return result;
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, string amount, string currency, string invoiceId, string requestId, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = amount
            },
            ["final_capture"] = true,
            ["invoice_id"] = invoiceId
        };

        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture";
        var response = await SendAsync(HttpMethod.Post, path, body, requestId, true, false, cancellationToken);
        using var document = JsonDocument.Parse(response.Body);
        var root = document.RootElement;
        var id = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalApiException(502, "PayPal capture response did not include a capture id.", "INVALID_CAPTURE_RESPONSE");
        }

        var (amountValue, amountCurrency) = ReadMoney(root, "amount");
        var (grossValue, grossCurrency) = ReadMoney(root, "seller_receivable_breakdown", "gross_amount");
        var (feeValue, _) = ReadMoney(root, "seller_receivable_breakdown", "paypal_fee");
        var (netValue, _) = ReadMoney(root, "seller_receivable_breakdown", "net_amount");

        return new PayPalCaptureResult
        {
            Id = id,
            Status = GetString(root, "status"),
            CapturedAmount = grossValue ?? amountValue,
            Currency = amountCurrency ?? grossCurrency ?? currency,
            PaypalFee = feeValue,
            NetAmount = netValue
        };
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAuthorizationAsync(string authorizationId, string amount, string currency, string requestId, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = amount
            }
        };

        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize";
        var response = await SendAsync(HttpMethod.Post, path, body, requestId, true, false, cancellationToken);
        using var document = JsonDocument.Parse(response.Body);
        var root = document.RootElement;

        return new PayPalAuthorizationResult
        {
            AuthorizationId = GetString(root, "id") ?? authorizationId,
            AuthorizationStatus = GetString(root, "status"),
            ExpirationTime = GetDateTimeOffset(root, "expiration_time", "expirationTime")
        };
    }

    public async Task<string?> VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken = default)
    {
        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void";
        var response = await SendAsync(HttpMethod.Post, path, null, requestId, true, false, cancellationToken);
        if (string.IsNullOrWhiteSpace(response.Body))
        {
            return "VOIDED";
        }

        using var document = JsonDocument.Parse(response.Body);
        return GetString(document.RootElement, "status") ?? "VOIDED";
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(string captureId, string? amount, string currency, string requestId, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(amount))
        {
            body["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = amount
            };
        }

        var path = $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund";
        var response = await SendAsync(HttpMethod.Post, path, body, requestId, true, false, cancellationToken);
        using var document = JsonDocument.Parse(response.Body);
        var root = document.RootElement;
        var id = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalApiException(502, "PayPal refund response did not include a refund id.", "INVALID_REFUND_RESPONSE");
        }

        var (amountValue, amountCurrency) = ReadMoney(root, "amount");
        var (grossValue, grossCurrency) = ReadMoney(root, "seller_payable_breakdown", "gross_amount");
        var (feeValue, _) = ReadMoney(root, "seller_payable_breakdown", "paypal_fee");
        var (netValue, _) = ReadMoney(root, "seller_payable_breakdown", "net_amount");
        var (totalRefunded, _) = ReadMoney(root, "seller_payable_breakdown", "total_refunded_amount");

        return new PayPalRefundResult
        {
            Id = id,
            Status = GetString(root, "status"),
            Amount = amountValue ?? grossValue,
            Currency = amountCurrency ?? grossCurrency ?? currency,
            PaypalFee = feeValue,
            NetAmount = netValue,
            TotalRefundedAmount = totalRefunded
        };
    }

    public async Task<PayPalSetupTokenResult> CreateSetupTokenAsync(CardDetailsInput card, string customerId, string requestId, CancellationToken cancellationToken = default)
    {
        var billingAddress = card.BillingAddress;
        var address = new Dictionary<string, object?>
        {
            ["country_code"] = string.IsNullOrWhiteSpace(billingAddress?.CountryCode) ? "US" : billingAddress!.CountryCode!.Trim().ToUpperInvariant(),
            ["address_line_1"] = string.IsNullOrWhiteSpace(billingAddress?.AddressLine1) ? "1 Main St" : billingAddress!.AddressLine1,
            ["admin_area_2"] = string.IsNullOrWhiteSpace(billingAddress?.City) ? "San Jose" : billingAddress!.City,
            ["admin_area_1"] = string.IsNullOrWhiteSpace(billingAddress?.State) ? "CA" : billingAddress!.State,
            ["postal_code"] = string.IsNullOrWhiteSpace(billingAddress?.PostalCode) ? "95131" : billingAddress!.PostalCode
        };
        if (!string.IsNullOrWhiteSpace(billingAddress?.AddressLine2))
        {
            address["address_line_2"] = billingAddress!.AddressLine2;
        }

        var body = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = new Dictionary<string, object?>
                {
                    ["name"] = card.Name,
                    ["number"] = card.Number,
                    ["expiry"] = card.Expiry,
                    ["security_code"] = card.SecurityCode,
                    ["billing_address"] = address
                }
            },
            ["customer"] = new Dictionary<string, object?>
            {
                ["merchant_customer_id"] = customerId
            }
        };

        var response = await SendAsync(HttpMethod.Post, "/v3/vault/setup-tokens", body, requestId, true, false, cancellationToken);
        using var document = JsonDocument.Parse(response.Body);
        var root = document.RootElement;
        var id = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalApiException(502, "PayPal setup token response did not include an id.", "INVALID_SETUP_TOKEN_RESPONSE");
        }

        return new PayPalSetupTokenResult
        {
            Id = id,
            Status = GetString(root, "status")
        };
    }

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(string setupTokenId, string customerId, string requestId, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["token"] = new Dictionary<string, object?>
                {
                    ["id"] = setupTokenId,
                    ["type"] = "SETUP_TOKEN"
                }
            },
            ["customer"] = new Dictionary<string, object?>
            {
                ["merchant_customer_id"] = customerId
            }
        };

        var response = await SendAsync(HttpMethod.Post, "/v3/vault/payment-tokens", body, requestId, true, false, cancellationToken);
        using var document = JsonDocument.Parse(response.Body);
        var root = document.RootElement;
        var id = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalApiException(502, "PayPal payment token response did not include an id.", "INVALID_PAYMENT_TOKEN_RESPONSE");
        }

        JsonElement card = default;
        var hasCard = false;
        if (TryGetAny(root, out var paymentSource, "payment_source", "paymentSource") &&
            TryGetAny(paymentSource, out var cardElement, "card") &&
            cardElement.ValueKind == JsonValueKind.Object)
        {
            card = cardElement;
            hasCard = true;
        }
        else if (TryGetAny(root, out var rootCard, "card") && rootCard.ValueKind == JsonValueKind.Object)
        {
            card = rootCard;
            hasCard = true;
        }

        return new PayPalPaymentTokenResult
        {
            Id = id,
            Brand = hasCard ? GetString(card, "brand") : GetString(root, "brand"),
            LastDigits = hasCard ? GetString(card, "last_digits", "lastDigits", "last4") : GetString(root, "last_digits", "lastDigits", "last4"),
            Expiry = hasCard ? GetString(card, "expiry") : GetString(root, "expiry"),
            CardholderName = hasCard ? GetString(card, "name") : GetString(root, "name")
        };
    }

    public async Task DeletePaymentTokenAsync(string paymentTokenId, CancellationToken cancellationToken = default)
    {
        var path = $"/v3/vault/payment-tokens/{Uri.EscapeDataString(paymentTokenId)}";
        await SendAsync(HttpMethod.Delete, path, null, null, true, true, cancellationToken);
    }

    public async Task<PayPalTransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        var startString = start.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var endString = end.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var path = $"/v1/reporting/transactions?start_date={Uri.EscapeDataString(startString)}&end_date={Uri.EscapeDataString(endString)}&fields=all&page={page}&page_size={pageSize}";
        var response = await SendAsync(HttpMethod.Get, path, null, null, true, false, cancellationToken);
        using var document = JsonDocument.Parse(response.Body);
        var root = document.RootElement;

        var result = new PayPalTransactionPage
        {
            Page = GetInt(root, "page") ?? page,
            TotalPages = GetInt(root, "total_pages", "totalPages") ?? 0,
            TotalItems = GetInt(root, "total_items", "totalItems") ?? 0
        };

        if (TryGetAny(root, out var details, "transaction_details", "transactionDetails") && details.ValueKind == JsonValueKind.Array)
        {
            foreach (var detail in details.EnumerateArray())
            {
                var info = detail;
                if (TryGetAny(detail, out var transactionInfo, "transaction_info", "transactionInfo"))
                {
                    info = transactionInfo;
                }

                var (amountValue, amountCurrency) = ReadMoney(info, "transaction_amount");
                var (feeValue, feeCurrency) = ReadMoney(info, "fee_amount");

                result.Transactions.Add(new PayPalTransactionInfo
                {
                    TransactionId = GetString(info, "transaction_id", "transactionId"),
                    PayPalReferenceId = GetString(info, "paypal_reference_id", "paypalReferenceId"),
                    ReferenceIdType = GetString(info, "paypal_reference_id_type", "paypalReferenceIdType"),
                    EventCode = GetString(info, "transaction_event_code", "transactionEventCode"),
                    Status = GetString(info, "transaction_status", "transactionStatus"),
                    Amount = amountValue,
                    Currency = amountCurrency,
                    Fee = feeValue,
                    FeeCurrency = feeCurrency,
                    InvoiceId = GetString(info, "invoice_id", "invoiceId"),
                    CustomId = GetString(info, "custom_field", "customField", "custom_id", "customId"),
                    TransactionDate = GetString(info, "transaction_initiation_date", "transactionInitiationDate"),
                    InstrumentType = GetString(info, "instrument_type", "instrumentType"),
                    InstrumentSubType = GetString(info, "instrument_sub_type", "instrumentSubType")
                });
            }
        }

        return result;
    }

    private static bool TryGetAny(JsonElement element, out JsonElement value, params string[] names)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in names)
            {
                if (element.TryGetProperty(name, out value))
                {
                    return true;
                }

                if (name.Contains('_'))
                {
                    var camel = ToCamelCase(name);
                    if (element.TryGetProperty(camel, out value))
                    {
                        return true;
                    }
                }
            }
        }

        value = default;
        return false;
    }

    private static string ToCamelCase(string value)
    {
        var builder = new StringBuilder(value.Length);
        var upperNext = false;
        foreach (var character in value)
        {
            if (character == '_')
            {
                upperNext = true;
                continue;
            }

            builder.Append(upperNext ? char.ToUpperInvariant(character) : character);
            upperNext = false;
        }

        return builder.ToString();
    }

    private static string? GetString(JsonElement element, params string[] names)
    {
        if (!TryGetAny(element, out var value, names))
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

    private static int? GetInt(JsonElement element, params string[] names)
    {
        if (!TryGetAny(element, out var value, names))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static DateTimeOffset? GetDateTimeOffset(JsonElement element, params string[] names)
    {
        var raw = GetString(element, names);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static (decimal? Value, string? Currency) ReadMoney(JsonElement root, params string[] path)
    {
        if (path.Length == 0 || !TryGetAny(root, out var current, path[0]))
        {
            return (null, null);
        }

        for (var i = 1; i < path.Length; i++)
        {
            if (current.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            var names = path[i].Split('|');
            if (!TryGetAny(current, out var next, names))
            {
                return (null, null);
            }
            current = next;
        }

        if (current.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        decimal? value = null;
        if (TryGetAny(current, out var valueElement, "value"))
        {
            if (valueElement.ValueKind == JsonValueKind.Number && valueElement.TryGetDecimal(out var number))
            {
                value = number;
            }
            else if (valueElement.ValueKind == JsonValueKind.String &&
                     decimal.TryParse(valueElement.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            {
                value = parsed;
            }
        }

        var currency = GetString(current, "currency_code", "currencyCode");
        return (value, currency);
    }

    private sealed record PayPalHttpResponse(int StatusCode, string Body);
}
