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

public class PayPalClient : IPayPalClient, IDisposable
{
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalClient> _logger;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(PayPalSettings settings, ILogger<PayPalClient> logger)
    {
        _settings = settings;
        _logger = logger;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(45)
        };
    }

    private string BaseUrl
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_settings.BaseUrl))
            {
                return _settings.BaseUrl.Trim().TrimEnd('/');
            }

            return string.Equals(_settings.Environment?.Trim(), "live", StringComparison.OrdinalIgnoreCase)
                ? "https://api-m.paypal.com"
                : "https://api-m.sandbox.paypal.com";
        }
    }

    public async Task<PayPalAuthorizationResult> AuthorizeCardPaymentAsync(
        int orderId,
        decimal amount,
        string currency,
        PayPalCardDetails? card,
        string? vaultId,
        string createOrderRequestId,
        string authorizeRequestId,
        CancellationToken cancellationToken)
    {
        EnsureCredentialsConfigured();

        var invoiceId = BuildInvoiceId(orderId);
        var createBody = new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["reference_id"] = "default",
                    ["description"] = $"eShop order {orderId}",
                    ["custom_id"] = orderId.ToString(CultureInfo.InvariantCulture),
                    ["invoice_id"] = invoiceId,
                    ["amount"] = new Dictionary<string, object?>
                    {
                        ["currency_code"] = currency,
                        ["value"] = FormatAmount(amount)
                    }
                }
            }
        };

        using var createResponse = await SendAuthenticatedAsync(
            HttpMethod.Post,
            "/v2/checkout/orders",
            Serialize(createBody),
            createOrderRequestId,
            "return=representation",
            cancellationToken);
        using var createDocument = await ReadSuccessAsync(createResponse, cancellationToken);
        var createRoot = createDocument.RootElement;
        var payPalOrderId = GetString(createRoot, "id");
        if (string.IsNullOrWhiteSpace(payPalOrderId))
        {
            throw new PaymentOperationException(502, "PayPal did not return an order id while authorizing payment.");
        }

        var cardBody = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(vaultId))
        {
            cardBody["vault_id"] = vaultId;
        }
        else
        {
            if (card is null)
            {
                throw new PaymentOperationException(400, "Card details or a saved card are required.");
            }

            cardBody["name"] = card.Name;
            cardBody["number"] = card.Number;
            cardBody["expiry"] = card.Expiry;
            cardBody["security_code"] = card.SecurityCode;
            if (card.BillingAddress is not null)
            {
                cardBody["billing_address"] = BuildAddress(card.BillingAddress);
            }
        }

        var authorizeBody = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = cardBody
            }
        };

        HttpResponseMessage authorizeResponse;
        try
        {
            authorizeResponse = await SendAuthenticatedAsync(
                HttpMethod.Post,
                $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize",
                Serialize(authorizeBody),
                authorizeRequestId,
                "return=representation",
                cancellationToken);
        }
        catch (PayPalApiException ex) when (IsChallengeError(ex))
        {
            throw new PayPalChallengeRequiredException(
                "PayPal requires the shopper to approve this card payment in a browser (3-D Secure / payer action). The direct card payment flow cannot complete without that approval.");
        }

        using (authorizeResponse)
        using (var authorizeDocument = await ReadSuccessAsync(authorizeResponse, cancellationToken))
        {
            var root = authorizeDocument.RootElement;
            var orderStatus = GetString(root, "status");
            if (IsChallengeStatus(orderStatus) || HasActionLink(root))
            {
                throw new PayPalChallengeRequiredException(
                    "PayPal requires the shopper to approve this card payment in a browser (3-D Secure / payer action). The direct card payment flow cannot complete without that approval.");
            }

            var authorization = ParseAuthorizationFromOrder(root, payPalOrderId, currency, amount);
            if (string.IsNullOrWhiteSpace(authorization.AuthorizationId))
            {
                throw new PaymentOperationException(502, "PayPal did not return an authorization id.");
            }

            var authorizationStatus = authorization.Status.ToUpperInvariant();
            if (authorizationStatus is "DENIED" or "VOIDED" or "FAILED" or "EXPIRED")
            {
                throw new PaymentOperationException(422, $"PayPal declined the card authorization (status: {authorization.Status}).");
            }

            return authorization;
        }
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        EnsureCredentialsConfigured();
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            },
            ["final_capture"] = true
        };

        using var response = await SendAuthenticatedAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            Serialize(body),
            requestId,
            "return=representation",
            cancellationToken);
        using var document = await ReadSuccessAsync(response, cancellationToken);
        var root = document.RootElement;
        var capture = new PayPalCaptureResult
        {
            CaptureId = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty
        };

        if (TryGetProperty(root, "amount", out var amountElement))
        {
            capture.Currency = GetString(amountElement, "currency_code") ?? currency;
            capture.CapturedAmount = GetDecimal(amountElement, "value") ?? amount;
        }
        else
        {
            capture.Currency = currency;
            capture.CapturedAmount = amount;
        }

        if (TryGetProperty(root, "seller_receivable_breakdown", out var breakdown))
        {
            if (TryGetProperty(breakdown, "gross_amount", out var gross))
            {
                capture.CapturedAmount = GetDecimal(gross, "value") ?? capture.CapturedAmount;
            }

            if (TryGetProperty(breakdown, "paypal_fee", out var fee))
            {
                capture.PayPalFee = GetDecimal(fee, "value") ?? 0m;
            }

            if (TryGetProperty(breakdown, "net_amount", out var net))
            {
                capture.NetAmount = GetDecimal(net, "value") ?? 0m;
            }
        }

        return capture;
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        EnsureCredentialsConfigured();
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            }
        };

        using var response = await SendAuthenticatedAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            Serialize(body),
            requestId,
            "return=representation",
            cancellationToken);
        using var document = await ReadSuccessAsync(response, cancellationToken);
        return ParseAuthorizationObject(document.RootElement, authorizationId, null, currency, amount);
    }

    public async Task VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken)
    {
        EnsureCredentialsConfigured();
        using var response = await SendAuthenticatedAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            "{}",
            requestId,
            "return=representation",
            cancellationToken);
        using var _ = await ReadSuccessAsync(response, cancellationToken);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string requestId,
        string? note,
        CancellationToken cancellationToken)
    {
        EnsureCredentialsConfigured();
        var body = new Dictionary<string, object?>();
        if (amount.HasValue)
        {
            body["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount.Value)
            };
        }

        if (!string.IsNullOrWhiteSpace(note))
        {
            body["note_to_payer"] = note;
        }

        using var response = await SendAuthenticatedAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            Serialize(body),
            requestId,
            "return=representation",
            cancellationToken);
        using var document = await ReadSuccessAsync(response, cancellationToken);
        var root = document.RootElement;
        var result = new PayPalRefundResult
        {
            RefundId = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            Currency = currency
        };

        if (TryGetProperty(root, "amount", out var amountElement))
        {
            result.Currency = GetString(amountElement, "currency_code") ?? currency;
            result.Amount = GetDecimal(amountElement, "value") ?? amount ?? 0m;
        }
        else
        {
            result.Amount = amount ?? 0m;
        }

        return result;
    }

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        PayPalCardDetails card,
        string requestId,
        CancellationToken cancellationToken)
    {
        EnsureCredentialsConfigured();
        var cardBody = new Dictionary<string, object?>
        {
            ["name"] = card.Name,
            ["number"] = card.Number,
            ["expiry"] = card.Expiry,
            ["security_code"] = card.SecurityCode
        };
        if (card.BillingAddress is not null)
        {
            cardBody["billing_address"] = BuildAddress(card.BillingAddress);
        }

        var setupBody = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = cardBody
            }
        };

        string setupTokenId;
        string? setupLast4 = null;
        string? setupExpiry = null;
        string? setupName = null;
        string? setupStatus;

        using (var setupResponse = await SendAuthenticatedAsync(
            HttpMethod.Post,
            "/v3/vault/setup-tokens",
            Serialize(setupBody),
            TruncateRequestId($"{requestId}-setup"),
            "return=representation",
            cancellationToken))
        using (var setupDocument = await ReadSuccessAsync(setupResponse, cancellationToken))
        {
            var root = setupDocument.RootElement;
            setupTokenId = GetString(root, "id") ?? string.Empty;
            setupStatus = GetString(root, "status");
            if (TryGetProperty(root, "payment_source", out var paymentSource) &&
                TryGetProperty(paymentSource, "card", out var setupCard))
            {
                setupLast4 = GetString(setupCard, "last_digits");
                setupExpiry = GetString(setupCard, "expiry");
                setupName = GetString(setupCard, "name");
            }
        }

        if (string.IsNullOrWhiteSpace(setupTokenId))
        {
            throw new PaymentOperationException(502, "PayPal did not return a setup token id.");
        }

        if (!string.Equals(setupStatus, "APPROVED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PayPalChallengeRequiredException(
                "PayPal requires the shopper to approve saving this card in a browser. The direct card vaulting flow cannot complete without that approval.");
        }

        var tokenBody = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["token"] = new Dictionary<string, object?>
                {
                    ["id"] = setupTokenId,
                    ["type"] = "SETUP_TOKEN"
                }
            }
        };

        using var tokenResponse = await SendAuthenticatedAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            Serialize(tokenBody),
            TruncateRequestId($"{requestId}-token"),
            "return=representation",
            cancellationToken);
        using var tokenDocument = await ReadSuccessAsync(tokenResponse, cancellationToken);
        var tokenRoot = tokenDocument.RootElement;
        var result = new PayPalPaymentTokenResult
        {
            PaymentTokenId = GetString(tokenRoot, "id") ?? string.Empty,
            Last4 = setupLast4,
            Expiry = setupExpiry,
            CardholderName = setupName,
            Status = setupStatus
        };

        if (TryGetProperty(tokenRoot, "payment_source", out var tokenSource) &&
            TryGetProperty(tokenSource, "card", out var tokenCard))
        {
            result.Last4 = GetString(tokenCard, "last_digits") ?? result.Last4;
            result.Brand = GetString(tokenCard, "brand");
            result.Expiry = GetString(tokenCard, "expiry") ?? result.Expiry;
            result.CardholderName = GetString(tokenCard, "name") ?? result.CardholderName;
        }

        return result;
    }

    public async Task DeletePaymentTokenAsync(string paymentTokenId, CancellationToken cancellationToken)
    {
        EnsureCredentialsConfigured();
        using var response = await SendAuthenticatedAsync(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(paymentTokenId)}",
            null,
            null,
            null,
            cancellationToken);
        using var _ = await ReadSuccessAsync(response, cancellationToken);
    }

    public async Task<IReadOnlyList<PayPalTransaction>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        EnsureCredentialsConfigured();
        var start = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        var transactions = new List<PayPalTransaction>();
        var cursor = start;

        while (cursor <= end)
        {
            var chunkEnd = cursor.AddDays(31).AddSeconds(-1);
            if (chunkEnd > end)
            {
                chunkEnd = end;
            }

            var page = 1;
            const int pageSize = 500;
            while (true)
            {
                var query =
                    $"start_date={Uri.EscapeDataString(FormatPayPalDate(cursor))}" +
                    $"&end_date={Uri.EscapeDataString(FormatPayPalDate(chunkEnd))}" +
                    $"&fields=transaction_info&page={page}&page_size={pageSize}";
                using var response = await SendAuthenticatedAsync(
                    HttpMethod.Get,
                    $"/v1/reporting/transactions?{query}",
                    null,
                    null,
                    null,
                    cancellationToken);
                using var document = await ReadSuccessAsync(response, cancellationToken);
                var root = document.RootElement;
                var pageCount = 0;
                if (TryGetProperty(root, "transaction_details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var detail in details.EnumerateArray())
                    {
                        pageCount++;
                        if (TryGetProperty(detail, "transaction_info", out var info))
                        {
                            transactions.Add(ParseTransaction(info));
                        }
                    }
                }

                var totalPages = GetInt(root, "total_pages");
                if (pageCount == 0 || pageCount < pageSize)
                {
                    break;
                }

                if (totalPages.HasValue && page >= totalPages.Value)
                {
                    break;
                }

                page++;
                if (page > 10000)
                {
                    break;
                }
            }

            if (chunkEnd >= end)
            {
                break;
            }

            cursor = chunkEnd.AddSeconds(1);
        }

        return transactions;
    }

    private async Task<string> GetTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        EnsureCredentialsConfigured();
        if (!forceRefresh &&
            !string.IsNullOrWhiteSpace(_accessToken) &&
            DateTimeOffset.UtcNow < _accessTokenExpiresAt)
        {
            return _accessToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh &&
                !string.IsNullOrWhiteSpace(_accessToken) &&
                DateTimeOffset.UtcNow < _accessTokenExpiresAt)
            {
                return _accessToken!;
            }

            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ClientId}:{_settings.ClientSecret}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/v1/oauth2/token");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Content = new StringContent("grant_type=client_credentials", Encoding.UTF8, "application/x-www-form-urlencoded");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw await CreateApiExceptionAsync(response, cancellationToken);
            }

            using var document = await ReadJsonAsync(response, cancellationToken);
            var root = document.RootElement;
            var token = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new PaymentOperationException(502, "PayPal did not return an access token.");
            }

            var expiresIn = GetInt(root, "expires_in") ?? 300;
            _accessToken = token;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, expiresIn - 60));
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<HttpResponseMessage> SendAuthenticatedAsync(
        HttpMethod method,
        string relativePath,
        string? jsonBody,
        string? requestId,
        string? prefer,
        CancellationToken cancellationToken)
    {
        var token = await GetTokenAsync(false, cancellationToken);
        var response = await SendRawAsync(method, relativePath, jsonBody, token, requestId, prefer, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            token = await GetTokenAsync(true, cancellationToken);
            response = await SendRawAsync(method, relativePath, jsonBody, token, requestId, prefer, cancellationToken);
        }

        return response;
    }

    private async Task<HttpResponseMessage> SendRawAsync(
        HttpMethod method,
        string relativePath,
        string? jsonBody,
        string? bearerToken,
        string? requestId,
        string? prefer,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, $"{BaseUrl}{relativePath}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        if (!string.IsNullOrWhiteSpace(requestId))
        {
            request.Headers.TryAddWithoutValidation("PayPal-Request-Id", TruncateRequestId(requestId));
        }

        if (!string.IsNullOrWhiteSpace(prefer))
        {
            request.Headers.TryAddWithoutValidation("Prefer", prefer);
        }

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private async Task<JsonDocument> ReadSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            return JsonDocument.Parse("{}");
        }

        try
        {
            return JsonDocument.Parse(content);
        }
        catch (JsonException ex)
        {
            throw new PaymentOperationException(502, $"PayPal returned an unreadable response: {ex.Message}");
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonDocument.Parse(string.IsNullOrWhiteSpace(content) ? "{}" : content);
    }

    private async Task<PayPalApiException> CreateApiExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var statusCode = (int)response.StatusCode;
        var name = response.ReasonPhrase ?? "PAYPAL_ERROR";
        var message = $"PayPal returned HTTP {statusCode}.";
        string? debugId = null;
        var issues = new List<string>();

        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                using var document = JsonDocument.Parse(content);
                var root = document.RootElement;
                name = GetString(root, "name") ?? name;
                message = GetString(root, "message") ?? GetString(root, "error_description") ?? message;
                debugId = GetString(root, "debug_id");
                if (TryGetProperty(root, "details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var detail in details.EnumerateArray())
                    {
                        var issue = GetString(detail, "issue");
                        if (!string.IsNullOrWhiteSpace(issue))
                        {
                            issues.Add(issue);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                message = content.Length > 300 ? content[..300] : content;
            }
        }

        _logger.LogWarning("PayPal API error HTTP {StatusCode} {ErrorName}: {Message} (debug_id {DebugId}).", statusCode, name, message, debugId);
        return new PayPalApiException(statusCode, name, message, debugId, issues);
    }

    private void EnsureCredentialsConfigured()
    {
        if (string.IsNullOrWhiteSpace(_settings.ClientId) || string.IsNullOrWhiteSpace(_settings.ClientSecret))
        {
            throw new PaymentOperationException(500, "PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret (PAYPAL_CLIENT_ID / PAYPAL_CLIENT_SECRET).");
        }
    }

    private static PayPalAuthorizationResult ParseAuthorizationFromOrder(
        JsonElement orderRoot,
        string payPalOrderId,
        string currency,
        decimal amount)
    {
        if (TryGetProperty(orderRoot, "purchase_units", out var units) &&
            units.ValueKind == JsonValueKind.Array)
        {
            foreach (var unit in units.EnumerateArray())
            {
                if (TryGetProperty(unit, "payments", out var payments) &&
                    TryGetProperty(payments, "authorizations", out var authorizations) &&
                    authorizations.ValueKind == JsonValueKind.Array)
                {
                    foreach (var authorization in authorizations.EnumerateArray())
                    {
                        var result = ParseAuthorizationObject(authorization, string.Empty, payPalOrderId, currency, amount);
                        if (!string.IsNullOrWhiteSpace(result.AuthorizationId))
                        {
                            return result;
                        }
                    }
                }
            }
        }

        return new PayPalAuthorizationResult
        {
            PayPalOrderId = payPalOrderId,
            Currency = currency,
            Amount = amount
        };
    }

    private static PayPalAuthorizationResult ParseAuthorizationObject(
        JsonElement authorization,
        string fallbackAuthorizationId,
        string? payPalOrderId,
        string currency,
        decimal amount)
    {
        var result = new PayPalAuthorizationResult
        {
            PayPalOrderId = payPalOrderId ?? string.Empty,
            AuthorizationId = GetString(authorization, "id") ?? fallbackAuthorizationId,
            Status = GetString(authorization, "status") ?? string.Empty,
            Currency = currency,
            Amount = amount
        };

        if (TryGetProperty(authorization, "amount", out var amountElement))
        {
            result.Currency = GetString(amountElement, "currency_code") ?? currency;
            result.Amount = GetDecimal(amountElement, "value") ?? amount;
        }

        if (TryGetProperty(authorization, "status_details", out var statusDetails))
        {
            result.StatusReason = GetString(statusDetails, "reason");
        }

        var expiration = GetString(authorization, "expiration_time");
        if (!string.IsNullOrWhiteSpace(expiration) && DateTimeOffset.TryParse(expiration, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt))
        {
            result.ExpirationTime = expiresAt;
        }

        return result;
    }

    private static PayPalTransaction ParseTransaction(JsonElement info)
    {
        var transaction = new PayPalTransaction
        {
            TransactionId = GetString(info, "transaction_id"),
            ReferenceId = GetString(info, "paypal_reference_id"),
            ReferenceIdType = GetString(info, "paypal_reference_id_type"),
            EventCode = GetString(info, "transaction_event_code"),
            Status = GetString(info, "transaction_status"),
            InvoiceId = GetString(info, "invoice_id"),
            CustomField = GetString(info, "custom_field"),
            InstrumentType = GetString(info, "instrument_type"),
            InstrumentSubType = GetString(info, "instrument_sub_type")
        };

        if (TryGetProperty(info, "transaction_amount", out var amountElement))
        {
            transaction.Currency = GetString(amountElement, "currency_code") ?? string.Empty;
            transaction.Amount = GetDecimal(amountElement, "value") ?? 0m;
        }

        if (TryGetProperty(info, "fee_amount", out var feeElement))
        {
            transaction.FeeAmount = GetDecimal(feeElement, "value");
        }

        var initiation = GetString(info, "transaction_initiation_date");
        if (!string.IsNullOrWhiteSpace(initiation) && DateTimeOffset.TryParse(initiation, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var initiationDate))
        {
            transaction.InitiationDate = initiationDate;
        }

        return transaction;
    }

    private static Dictionary<string, object?> BuildAddress(PayPalBillingAddress address)
    {
        var result = new Dictionary<string, object?>
        {
            ["country_code"] = string.IsNullOrWhiteSpace(address.CountryCode) ? "US" : address.CountryCode
        };
        if (!string.IsNullOrWhiteSpace(address.AddressLine1)) result["address_line_1"] = address.AddressLine1;
        if (!string.IsNullOrWhiteSpace(address.AddressLine2)) result["address_line_2"] = address.AddressLine2;
        if (!string.IsNullOrWhiteSpace(address.City)) result["admin_area_2"] = address.City;
        if (!string.IsNullOrWhiteSpace(address.State)) result["admin_area_1"] = address.State;
        if (!string.IsNullOrWhiteSpace(address.PostalCode)) result["postal_code"] = address.PostalCode;
        return result;
    }

    private static bool IsChallengeError(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message} {string.Join(' ', ex.Issues)}".ToUpperInvariant();
        return text.Contains("PAYER_ACTION_REQUIRED") ||
               text.Contains("3DS") ||
               text.Contains("3-D SECURE") ||
               text.Contains("CHALLENGE") ||
               text.Contains("APPROVAL_REQUIRED") ||
               text.Contains("SCA_REQUIRED");
    }

    private static bool IsChallengeStatus(string? status)
    {
        return string.Equals(status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "APPROVED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasActionLink(JsonElement root)
    {
        if (!TryGetProperty(root, "links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var link in links.EnumerateArray())
        {
            var rel = GetString(link, "rel");
            if (string.Equals(rel, "approve", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rel, "payer-action", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rel, "redirect", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildInvoiceId(int orderId)
    {
        return $"ESHOP-{orderId}-{Guid.NewGuid():N}";
    }

    private static string FormatAmount(decimal amount)
    {
        return amount.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static string FormatPayPalDate(DateTimeOffset value)
    {
        return value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    private static string Serialize(object value)
    {
        return JsonSerializer.Serialize(value);
    }

    private static string TruncateRequestId(string value)
    {
        if (value.Length <= 108)
        {
            return value;
        }

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        return $"{value[..60]}-{hash[..32]}";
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
        if (!TryGetProperty(element, name, out var value))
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

    private static decimal? GetDecimal(JsonElement element, string name)
    {
        var raw = GetString(element, name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static int? GetInt(JsonElement element, string name)
    {
        var raw = GetString(element, name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _tokenLock.Dispose();
    }
}
