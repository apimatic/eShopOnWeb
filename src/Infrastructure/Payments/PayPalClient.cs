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
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new SemaphoreSlim(1, 1);
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(HttpClient httpClient, IOptions<PayPalOptions> options, ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public Task<PayPalAuthorizationResult> AuthorizeWithCardAsync(
        PayPalCardDetails card,
        decimal amount,
        string currency,
        string orderReference,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new[]
            {
                new
                {
                    ReferenceId = orderReference,
                    CustomId = orderReference,
                    InvoiceId = invoiceId,
                    Amount = new { CurrencyCode = currency, Value = FormatAmount(amount) }
                }
            },
            PaymentSource = new
            {
                Card = new
                {
                    Number = card.Number,
                    Expiry = card.Expiry,
                    Name = card.Name,
                    SecurityCode = string.IsNullOrWhiteSpace(card.SecurityCode) ? null : card.SecurityCode,
                    BillingAddress = new
                    {
                        AddressLine1 = card.BillingAddress.AddressLine1,
                        AddressLine2 = card.BillingAddress.AddressLine2,
                        AdminArea1 = card.BillingAddress.AdminArea1,
                        AdminArea2 = card.BillingAddress.AdminArea2,
                        PostalCode = card.BillingAddress.PostalCode,
                        CountryCode = card.BillingAddress.CountryCode
                    }
                }
            }
        };

        return CreateOrderAndAuthorizeAsync(payload, currency, requestId, cancellationToken);
    }

    public Task<PayPalAuthorizationResult> AuthorizeWithVaultIdAsync(
        string vaultId,
        decimal amount,
        string currency,
        string orderReference,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new[]
            {
                new
                {
                    ReferenceId = orderReference,
                    CustomId = orderReference,
                    InvoiceId = invoiceId,
                    Amount = new { CurrencyCode = currency, Value = FormatAmount(amount) }
                }
            },
            PaymentSource = new
            {
                Card = new
                {
                    VaultId = vaultId
                }
            }
        };

        return CreateOrderAndAuthorizeAsync(payload, currency, requestId, cancellationToken);
    }

    private async Task<PayPalAuthorizationResult> CreateOrderAndAuthorizeAsync(
        object payload,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        var (status, body) = await SendJsonAsync(
            HttpMethod.Post,
            "/v2/checkout/orders",
            payload,
            requestId,
            prefer: "return=representation",
            cancellationToken: cancellationToken);

        if (!IsSuccess(status))
        {
            throw CreateProviderException(status, body, "PayPal order creation failed");
        }

        using var document = ParseJson(body);
        var root = document.RootElement;
        var payPalOrderId = GetString(root, "id") ?? throw new PaymentProviderException("PayPal did not return an order id.", 502);
        EnsureNoPayerAction(root, "card payment");

        if (!TryReadAuthorization(root, out var authorization))
        {
            var authorizeStatus = "CREATED";
            var (authHttpStatus, authBody) = await SendJsonAsync(
                HttpMethod.Post,
                $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize",
                new { },
                NormalizeRequestId($"{requestId}-auth"),
                prefer: "return=representation",
                cancellationToken: cancellationToken);

            if (!IsSuccess(authHttpStatus))
            {
                throw CreateProviderException(authHttpStatus, authBody, "PayPal authorization failed");
            }

            using var authDocument = ParseJson(authBody);
            var authRoot = authDocument.RootElement;
            EnsureNoPayerAction(authRoot, "card payment");

            if (!TryReadAuthorization(authRoot, out authorization))
            {
                throw new PaymentProviderException(
                    $"PayPal order {authorizeStatus} did not include an authorization. Please verify the card and try again.",
                    422,
                    "AUTHORIZATION_NOT_CREATED");
            }

            if (authorization.Amount <= 0)
            {
                authorization = authorization with { Amount = ParseDecimal(root, "purchase_units", "amount", "value") ?? authorization.Amount };
            }
        }

        if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentProviderException("PayPal denied the card payment.", 422, "PAYMENT_DENIED");
        }

        var cardBrand = GetString(root, "payment_source", "card", "brand");
        var cardLast4 = GetString(root, "payment_source", "card", "last_digits");

        return new PayPalAuthorizationResult(
            payPalOrderId,
            authorization.AuthorizationId,
            authorization.Status,
            authorization.CreatedAt,
            authorization.ExpiresAt,
            cardBrand,
            cardLast4,
            authorization.Amount > 0 ? authorization.Amount : ParseDecimal(root, "purchase_units", "amount", "value") ?? 0m,
            authorization.Currency ?? currency);
    }

    private static bool TryReadAuthorization(JsonElement root, out ParsedAuthorization authorization)
    {
        authorization = default;
        if (!root.TryGetProperty("purchase_units", out var purchaseUnits) ||
            purchaseUnits.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var unit in purchaseUnits.EnumerateArray())
        {
            if (!unit.TryGetProperty("payments", out var payments) || payments.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!payments.TryGetProperty("authorizations", out var authorizations) ||
                authorizations.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var auth in authorizations.EnumerateArray())
            {
                var id = GetString(auth, "id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                authorization = new ParsedAuthorization(
                    id,
                    GetString(auth, "status"),
                    ParseDate(GetString(auth, "create_time")),
                    ParseDate(GetString(auth, "expiration_time")),
                    ParseDecimal(auth, "amount", "value") ?? 0m,
                    GetString(auth, "amount", "currency_code"));
                return true;
            }
        }

        return false;
    }

    public async Task<PayPalAuthorizationInfo?> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken = default)
    {
        var (status, body) = await SendJsonAsync(
            HttpMethod.Get,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}",
            null,
            null,
            null,
            cancellationToken);

        if (status == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!IsSuccess(status))
        {
            throw CreateProviderException(status, body, "PayPal authorization lookup failed");
        }

        using var document = ParseJson(body);
        var root = document.RootElement;
        var id = GetString(root, "id") ?? authorizationId;

        return new PayPalAuthorizationInfo(
            id,
            GetString(root, "status"),
            ParseDate(GetString(root, "create_time")),
            ParseDate(GetString(root, "expiration_time")),
            ParseDecimal(root, "amount", "value"),
            GetString(root, "amount", "currency_code"));
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            Amount = new { CurrencyCode = currency, Value = FormatAmount(amount) },
            FinalCapture = true
        };

        var (status, body) = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            payload,
            requestId,
            prefer: "return=representation",
            cancellationToken: cancellationToken);

        if (!IsSuccess(status))
        {
            throw CreateProviderException(status, body, "PayPal capture failed");
        }

        using var document = ParseJson(body);
        var root = document.RootElement;
        var captureId = GetString(root, "id") ?? throw new PaymentProviderException("PayPal did not return a capture id.", 502);
        var capturedAmount = ParseDecimal(root, "amount", "value")
            ?? ParseDecimal(root, "seller_receivable_breakdown", "gross_amount", "value")
            ?? amount;
        var currencyCode = GetString(root, "amount", "currency_code")
            ?? GetString(root, "seller_receivable_breakdown", "gross_amount", "currency_code")
            ?? currency;
        var fee = ParseDecimal(root, "seller_receivable_breakdown", "paypal_fee", "value") ?? 0m;
        var net = ParseDecimal(root, "seller_receivable_breakdown", "net_amount", "value") ?? (capturedAmount - fee);

        return new PayPalCaptureResult(
            captureId,
            GetString(root, "status"),
            capturedAmount,
            fee,
            net,
            currencyCode);
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            Amount = new { CurrencyCode = currency, Value = FormatAmount(amount) }
        };

        var (status, body) = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            payload,
            requestId,
            prefer: "return=representation",
            cancellationToken: cancellationToken);

        if (!IsSuccess(status))
        {
            throw CreateProviderException(status, body, "PayPal reauthorization failed");
        }

        using var document = ParseJson(body);
        var root = document.RootElement;
        var newId = GetString(root, "id") ?? throw new PaymentProviderException("PayPal did not return a reauthorization id.", 502);

        return new PayPalAuthorizationResult(
            string.Empty,
            newId,
            GetString(root, "status"),
            ParseDate(GetString(root, "create_time")),
            ParseDate(GetString(root, "expiration_time")),
            null,
            null,
            ParseDecimal(root, "amount", "value") ?? amount,
            GetString(root, "amount", "currency_code") ?? currency);
    }

    public async Task VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var (status, body) = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            new { },
            requestId,
            prefer: "return=representation",
            cancellationToken: cancellationToken);

        if (!IsSuccess(status))
        {
            throw CreateProviderException(status, body, "PayPal authorization void failed");
        }
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string idempotencyKey,
        string? customId,
        CancellationToken cancellationToken = default)
    {
        object payload;
        if (amount.HasValue)
        {
            payload = new
            {
                Amount = new { CurrencyCode = currency, Value = FormatAmount(amount.Value) },
                CustomId = customId
            };
        }
        else
        {
            payload = new
            {
                CustomId = customId
            };
        }

        var (status, body) = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            payload,
            NormalizeRequestId($"{captureId}-{idempotencyKey}"),
            prefer: "return=representation",
            cancellationToken: cancellationToken);

        if (!IsSuccess(status))
        {
            throw CreateProviderException(status, body, "PayPal refund failed");
        }

        using var document = ParseJson(body);
        var root = document.RootElement;
        var refundId = GetString(root, "id") ?? throw new PaymentProviderException("PayPal did not return a refund id.", 502);

        return new PayPalRefundResult(
            refundId,
            GetString(root, "status"),
            ParseDecimal(root, "amount", "value") ?? amount ?? 0m,
            GetString(root, "amount", "currency_code") ?? currency,
            ParseDecimal(root, "seller_payable_breakdown", "total_refunded_amount", "value"));
    }

    public async Task<PayPalVaultSetupResult> CreateVaultSetupTokenAsync(
        PayPalCardDetails card,
        string? customerId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            Customer = string.IsNullOrWhiteSpace(customerId) ? null : new { Id = customerId },
            PaymentSource = new
            {
                Card = new
                {
                    Number = card.Number,
                    Expiry = card.Expiry,
                    Name = card.Name,
                    BillingAddress = new
                    {
                        AddressLine1 = card.BillingAddress.AddressLine1,
                        AddressLine2 = card.BillingAddress.AddressLine2,
                        AdminArea1 = card.BillingAddress.AdminArea1,
                        AdminArea2 = card.BillingAddress.AdminArea2,
                        PostalCode = card.BillingAddress.PostalCode,
                        CountryCode = card.BillingAddress.CountryCode
                    }
                }
            }
        };

        var (status, body) = await SendJsonAsync(
            HttpMethod.Post,
            "/v3/vault/setup-tokens",
            payload,
            requestId,
            null,
            cancellationToken);

        if (!IsSuccess(status))
        {
            throw CreateProviderException(status, body, "PayPal card vault setup failed");
        }

        using var document = ParseJson(body);
        var root = document.RootElement;
        EnsureNoPayerAction(root, "saving this card");
        var setupId = GetString(root, "id") ?? throw new PaymentProviderException("PayPal did not return a setup token id.", 502);

        return new PayPalVaultSetupResult(
            setupId,
            GetString(root, "customer", "id"),
            GetString(root, "payment_source", "card", "last_digits"),
            GetString(root, "payment_source", "card", "brand"),
            GetString(root, "payment_source", "card", "expiry"),
            GetString(root, "payment_source", "card", "name"));
    }

    public async Task<PayPalVaultTokenResult> CreateVaultPaymentTokenAsync(
        string setupTokenId,
        string? customerId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            Customer = string.IsNullOrWhiteSpace(customerId) ? null : new { Id = customerId },
            PaymentSource = new
            {
                Token = new
                {
                    Id = setupTokenId,
                    Type = "SETUP_TOKEN"
                }
            }
        };

        var (status, body) = await SendJsonAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            payload,
            requestId,
            null,
            cancellationToken);

        if (!IsSuccess(status))
        {
            throw CreateProviderException(status, body, "PayPal payment token creation failed");
        }

        using var document = ParseJson(body);
        var root = document.RootElement;
        var tokenId = GetString(root, "id") ?? throw new PaymentProviderException("PayPal did not return a payment token id.", 502);

        return new PayPalVaultTokenResult(
            tokenId,
            GetString(root, "customer", "id"),
            GetString(root, "payment_source", "card", "last_digits"),
            GetString(root, "payment_source", "card", "brand"),
            GetString(root, "payment_source", "card", "expiry"),
            GetString(root, "payment_source", "card", "name"));
    }

    public async Task DeleteVaultPaymentTokenAsync(
        string vaultId,
        CancellationToken cancellationToken = default)
    {
        var (status, body) = await SendJsonAsync(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(vaultId)}",
            null,
            null,
            null,
            cancellationToken);

        if (status == HttpStatusCode.NotFound || IsSuccess(status))
        {
            return;
        }

        throw CreateProviderException(status, body, "PayPal payment token deletion failed");
    }

    public async Task<IReadOnlyList<PayPalTransactionInfo>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (from > to)
        {
            throw new PaymentValidationException("The reconciliation 'from' date-time must be before or equal to 'to'.");
        }

        var results = new Dictionary<string, PayPalTransactionInfo>(StringComparer.Ordinal);
        var cursor = from.ToUniversalTime();
        var end = to.ToUniversalTime();

        while (cursor <= end)
        {
            var chunkEnd = cursor.AddDays(30) < end ? cursor.AddDays(30) : end;
            var page = 1;

            while (true)
            {
                var query =
                    $"?start_date={Uri.EscapeDataString(FormatPayPalDate(cursor))}" +
                    $"&end_date={Uri.EscapeDataString(FormatPayPalDate(chunkEnd))}" +
                    $"&fields=all&page_size=500&page={page}";

                var (status, body) = await SendJsonAsync(
                    HttpMethod.Get,
                    $"/v1/reporting/transactions{query}",
                    null,
                    null,
                    null,
                    cancellationToken);

                if (!IsSuccess(status))
                {
                    if ((status == HttpStatusCode.NotFound || status == HttpStatusCode.BadRequest) &&
                        body.Contains("not available", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    throw CreateProviderException(status, body, "PayPal transaction search failed");
                }

                using var document = ParseJson(body);
                var root = document.RootElement;
                var received = 0;

                if (root.TryGetProperty("transaction_details", out var details) &&
                    details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var detail in details.EnumerateArray())
                    {
                        received++;
                        if (!detail.TryGetProperty("transaction_info", out var info) ||
                            info.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var transaction = ParseTransaction(info);
                        var key = transaction.TransactionId
                            ?? $"{transaction.PayPalReferenceId}:{transaction.TransactionEventCode}:{transaction.InitiationDate:O}:{transaction.TransactionAmount}";
                        results[key] = transaction;
                    }
                }

                var totalPages = GetInt(root, "total_pages") ?? 0;
                if (received == 0 || totalPages <= page)
                {
                    break;
                }

                page++;
            }

            if (chunkEnd >= end)
            {
                break;
            }

            cursor = chunkEnd.AddSeconds(1);
        }

        return results.Values
            .OrderBy(t => t.InitiationDate ?? DateTimeOffset.MinValue)
            .ThenBy(t => t.TransactionId)
            .ToList();
    }

    private static PayPalTransactionInfo ParseTransaction(JsonElement info)
    {
        return new PayPalTransactionInfo(
            GetString(info, "transaction_id"),
            GetString(info, "paypal_reference_id"),
            GetString(info, "paypal_reference_id_type"),
            GetString(info, "transaction_event_code"),
            ParseDate(GetString(info, "transaction_initiation_date")),
            ParseDate(GetString(info, "transaction_updated_date")),
            ParseDecimal(info, "transaction_amount", "value"),
            GetString(info, "transaction_amount", "currency_code"),
            ParseDecimal(info, "fee_amount", "value"),
            GetString(info, "fee_amount", "currency_code"),
            GetString(info, "transaction_status"),
            GetString(info, "invoice_id"),
            GetString(info, "custom_field"),
            GetString(info, "transaction_subject"),
            GetString(info, "instrument_type"),
            GetString(info, "instrument_sub_type"));
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _accessToken;
            }

            _options.Validate();
            var baseUrl = _options.ResolveBaseUrl();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token");
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.ParseAdd("application/json");
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("PayPal OAuth token request failed with status {StatusCode}", (int)response.StatusCode);
                throw CreateProviderException(response.StatusCode, body, "PayPal authentication failed");
            }

            using var document = ParseJson(body);
            var root = document.RootElement;
            var token = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new PaymentProviderException("PayPal authentication did not return an access token.", 502);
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

    private async Task<(HttpStatusCode Status, string Body)> SendJsonAsync(
        HttpMethod method,
        string path,
        object? payload,
        string? requestId,
        string? prefer,
        CancellationToken cancellationToken)
    {
        _options.Validate();
        var baseUrl = _options.ResolveBaseUrl();
        using var request = new HttpRequestMessage(method, $"{baseUrl}{path}");
        var token = await GetAccessTokenAsync(cancellationToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");

        if (!string.IsNullOrWhiteSpace(requestId))
        {
            request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
        }

        if (!string.IsNullOrWhiteSpace(prefer))
        {
            request.Headers.TryAddWithoutValidation("Prefer", prefer);
        }

        if (payload != null)
        {
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        else if (method == HttpMethod.Post || method == HttpMethod.Put || method == HttpMethod.Patch)
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        return (response.StatusCode, responseBody);
    }

    private static void EnsureNoPayerAction(JsonElement root, string operation)
    {
        var status = GetString(root, "status");
        if (string.Equals(status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentChallengeRequiredException(
                $"PayPal requires the shopper to approve {operation} in a browser (for example, a 3D Secure challenge). " +
                "This server-side integration cannot complete a browser approval round-trip.");
        }

        if (root.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
            {
                var rel = GetString(link, "rel");
                if (string.Equals(rel, "payer-action", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(rel, "approve", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PaymentChallengeRequiredException(
                        $"PayPal requires the shopper to approve {operation} in a browser (for example, a 3D Secure challenge). " +
                        "This server-side integration cannot complete a browser approval round-trip.");
                }
            }
        }
    }

    private static PaymentProviderException CreateProviderException(HttpStatusCode status, string body, string context)
    {
        string? name = null;
        string? message = null;
        string? issue = null;
        string? description = null;
        string? debugId = null;

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            name = GetString(root, "name");
            message = GetString(root, "message");
            debugId = GetString(root, "debug_id");
            if (root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                var first = details.EnumerateArray().FirstOrDefault();
                if (first.ValueKind == JsonValueKind.Object)
                {
                    issue = GetString(first, "issue");
                    description = GetString(first, "description");
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed provider error body.
        }

        var statusCode = (int)status;
        if (status == HttpStatusCode.UnprocessableEntity)
        {
            statusCode = 422;
        }
        else if (status == HttpStatusCode.BadRequest)
        {
            statusCode = 400;
        }
        else if (status == HttpStatusCode.Conflict)
        {
            statusCode = 409;
        }
        else if (status == HttpStatusCode.NotFound)
        {
            statusCode = 404;
        }
        else if (statusCode >= 500)
        {
            statusCode = 502;
        }

        var detail = !string.IsNullOrWhiteSpace(description)
            ? description
            : (!string.IsNullOrWhiteSpace(message) ? message : null);
        var summary = issue ?? name ?? status.ToString();
        var fullMessage = string.IsNullOrWhiteSpace(detail)
            ? $"{context}: {summary}."
            : $"{context}: {summary} - {detail}";

        return new PaymentProviderException(fullMessage, statusCode, issue, debugId);
    }

    private static bool IsSuccess(HttpStatusCode status) => (int)status >= 200 && (int)status < 300;

    private static JsonDocument ParseJson(string body)
    {
        try
        {
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        }
        catch (JsonException)
        {
            throw new PaymentProviderException("PayPal returned a response that was not valid JSON.", 502);
        }
    }

    private static string FormatAmount(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static string FormatPayPalDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string NormalizeRequestId(string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId))
        {
            return Guid.NewGuid().ToString("N");
        }

        if (requestId.Length <= 100 && requestId.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'))
        {
            return requestId;
        }

        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(requestId));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string? GetString(JsonElement element, params string[] path)
    {
        var current = element;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.Number => current.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static decimal? ParseDecimal(JsonElement element, params string[] path)
    {
        var value = GetString(element, path);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static int? GetInt(JsonElement element, params string[] path)
    {
        var value = GetString(element, path);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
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

    private readonly record struct ParsedAuthorization(
        string AuthorizationId,
        string? Status,
        DateTimeOffset? CreatedAt,
        DateTimeOffset? ExpiresAt,
        decimal Amount,
        string? Currency);
}
