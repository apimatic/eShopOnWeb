using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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

namespace Microsoft.eShopWeb.Infrastructure.Services.PayPal;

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
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(HttpClient httpClient, IOptions<PayPalOptions> options, ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PayPalOrderCreated> CreateOrderAsync(
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string description,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new
        {
            intent = "AUTHORIZE",
            purchase_units = new[]
            {
                new
                {
                    reference_id = $"order-{customId}",
                    invoice_id = invoiceId,
                    custom_id = customId,
                    description,
                    amount = new
                    {
                        currency_code = currency,
                        value = FormatAmount(amount)
                    }
                }
            }
        };

        var response = await SendApiAsync(
            HttpMethod.Post,
            "/v2/checkout/orders",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        using var doc = ParseJson(response);
        var root = doc.RootElement;
        return new PayPalOrderCreated
        {
            OrderId = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty
        };
    }

    public async Task<PayPalAuthorization> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalPaymentSource paymentSource,
        decimal amount,
        string currency,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        object cardSource;
        if (paymentSource.IsVault)
        {
            cardSource = new
            {
                vault_id = paymentSource.VaultId
            };
        }
        else
        {
            var card = paymentSource.Card ?? throw new InvalidOperationException("Card details are required for a one-off card payment.");
            cardSource = new
            {
                number = card.Number,
                expiry = card.Expiry,
                security_code = card.SecurityCode,
                name = card.Name,
                billing_address = BuildAddress(card.BillingAddress)
            };
        }

        var body = new
        {
            payment_source = new
            {
                card = cardSource
            }
        };

        var response = await SendApiAsync(
            HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        using var doc = ParseJson(response);
        var parsed = ParseOrderAuthorization(doc.RootElement);
        parsed.OrderId ??= payPalOrderId;

        if (string.IsNullOrWhiteSpace(parsed.Id) && !parsed.PayerActionRequired)
        {
            var orderResponse = await SendApiAsync(
                HttpMethod.Get,
                $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}",
                null,
                null,
                preferRepresentation: false,
                cancellationToken);
            using var orderDoc = ParseJson(orderResponse);
            var refreshed = ParseOrderAuthorization(orderDoc.RootElement);
            refreshed.OrderId ??= payPalOrderId;
            if (string.IsNullOrWhiteSpace(refreshed.CardBrand))
            {
                refreshed.CardBrand = parsed.CardBrand;
            }
            if (string.IsNullOrWhiteSpace(refreshed.CardLast4))
            {
                refreshed.CardLast4 = parsed.CardLast4;
            }
            return refreshed;
        }

        return parsed;
    }

    public async Task<PayPalAuthorization> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken = default)
    {
        var response = await SendApiAsync(
            HttpMethod.Get,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken);
        using var doc = ParseJson(response);
        return ParseAuthorization(doc.RootElement);
    }

    public async Task<PayPalAuthorization> ReauthorizeAsync(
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
                value = FormatAmount(amount)
            }
        };
        var response = await SendApiAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);
        using var doc = ParseJson(response);
        return ParseAuthorization(doc.RootElement);
    }

    public async Task<PayPalCapture> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new
        {
            amount = new
            {
                currency_code = currency,
                value = FormatAmount(amount)
            },
            final_capture = true,
            invoice_id = invoiceId
        };
        var response = await SendApiAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);
        using var doc = ParseJson(response);
        var capture = ParseCapture(doc.RootElement);
        if (string.IsNullOrWhiteSpace(capture.Currency) || capture.Amount == 0m)
        {
            if (!string.IsNullOrWhiteSpace(capture.Id))
            {
                return await GetCaptureAsync(capture.Id, cancellationToken);
            }
        }
        return capture;
    }

    public async Task<PayPalCapture> GetCaptureAsync(
        string captureId,
        CancellationToken cancellationToken = default)
    {
        var response = await SendApiAsync(
            HttpMethod.Get,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken);
        using var doc = ParseJson(response);
        return ParseCapture(doc.RootElement);
    }

    public async Task<PayPalAuthorization> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var response = await SendApiAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(response))
        {
            return new PayPalAuthorization
            {
                Id = authorizationId,
                Status = "VOIDED"
            };
        }

        using var doc = ParseJson(response);
        var auth = ParseAuthorization(doc.RootElement);
        if (string.IsNullOrWhiteSpace(auth.Id))
        {
            auth.Id = authorizationId;
        }
        if (string.IsNullOrWhiteSpace(auth.Status))
        {
            auth.Status = "VOIDED";
        }
        return auth;
    }

    public async Task<PayPalRefund> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string requestId,
        string? note,
        CancellationToken cancellationToken = default)
    {
        var body = new
        {
            amount = new
            {
                currency_code = currency,
                value = FormatAmount(amount)
            },
            note_to_payer = string.IsNullOrWhiteSpace(note) ? null : note
        };
        var response = await SendApiAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);
        using var doc = ParseJson(response);
        return ParseRefund(doc.RootElement);
    }

    public async Task<PayPalPaymentToken> SaveCardAsync(
        PayPalCardDetails card,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var setupBody = new
        {
            payment_source = new
            {
                card = new
                {
                    number = card.Number,
                    expiry = card.Expiry,
                    name = card.Name,
                    billing_address = BuildAddress(card.BillingAddress)
                }
            }
        };

        var setupResponse = await SendApiAsync(
            HttpMethod.Post,
            "/v3/vault/setup-tokens",
            setupBody,
            $"{requestId}-setup",
            preferRepresentation: false,
            cancellationToken);
        using var setupDoc = ParseJson(setupResponse);
        var setupRoot = setupDoc.RootElement;
        var setupId = GetString(setupRoot, "id") ?? string.Empty;
        var setupStatus = GetString(setupRoot, "status") ?? string.Empty;
        if (string.Equals(setupStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PayPalPayerActionRequiredException(
                "PayPal requires the shopper to complete a browser card verification challenge before this card can be saved.");
        }
        if (string.IsNullOrWhiteSpace(setupId))
        {
            throw new PayPalApiException(502, "SETUP_TOKEN_MISSING", "PayPal did not return a setup token identifier.");
        }

        var tokenBody = new
        {
            payment_source = new
            {
                token = new
                {
                    id = setupId,
                    type = "SETUP_TOKEN"
                }
            }
        };
        var tokenResponse = await SendApiAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            tokenBody,
            $"{requestId}-token",
            preferRepresentation: false,
            cancellationToken);
        using var tokenDoc = ParseJson(tokenResponse);
        var tokenRoot = tokenDoc.RootElement;
        var vaultId = GetString(tokenRoot, "id") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(vaultId))
        {
            throw new PayPalApiException(502, "PAYMENT_TOKEN_MISSING", "PayPal did not return a payment token identifier.");
        }

        string? brand = null;
        string? last4 = null;
        string? expiry = null;
        string? name = null;
        if (tokenRoot.TryGetProperty("payment_source", out var paymentSource)
            && paymentSource.ValueKind == JsonValueKind.Object
            && paymentSource.TryGetProperty("card", out var cardResponse)
            && cardResponse.ValueKind == JsonValueKind.Object)
        {
            brand = GetString(cardResponse, "brand");
            last4 = GetString(cardResponse, "last_digits");
            expiry = GetString(cardResponse, "expiry");
            name = GetString(cardResponse, "name");
        }

        var digits = new string(card.Number.Where(char.IsDigit).ToArray());
        return new PayPalPaymentToken
        {
            VaultId = vaultId,
            Brand = string.IsNullOrWhiteSpace(brand) ? DetectBrand(digits) : brand!,
            Last4 = string.IsNullOrWhiteSpace(last4)
                ? (digits.Length <= 4 ? digits : digits.Substring(digits.Length - 4))
                : last4!,
            Expiry = string.IsNullOrWhiteSpace(expiry) ? card.Expiry : expiry!,
            CardholderName = string.IsNullOrWhiteSpace(name) ? card.Name : name!
        };
    }

    public async Task DeletePaymentTokenAsync(
        string vaultId,
        CancellationToken cancellationToken = default)
    {
        await SendApiAsync(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(vaultId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken);
    }

    public async Task<IReadOnlyList<PayPalTransaction>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        if (toUtc < fromUtc)
        {
            throw new ArgumentException("The end date must be on or after the start date.", nameof(to));
        }

        var now = DateTimeOffset.UtcNow;
        var results = new List<PayPalTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursor = fromUtc;

        while (cursor <= toUtc)
        {
            if (cursor > now)
            {
                break;
            }

            var remaining = toUtc - cursor;
            var windowEnd = remaining <= TimeSpan.FromDays(31)
                ? toUtc
                : cursor.AddDays(30);

            await FetchTransactionWindowAsync(cursor, windowEnd, results, seen, cancellationToken);

            if (windowEnd >= toUtc)
            {
                break;
            }
            cursor = windowEnd.AddSeconds(1);
        }

        return results;
    }

    private async Task FetchTransactionWindowAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        List<PayPalTransaction> results,
        HashSet<string> seen,
        CancellationToken cancellationToken)
    {
        var startText = Uri.EscapeDataString(start.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var endText = Uri.EscapeDataString(end.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));

        var page = 1;
        int? reportedTotalPages = null;
        const int pageSize = 500;

        while (page <= 1000)
        {
            var path = $"/v1/reporting/transactions?start_date={startText}&end_date={endText}&fields=all&page_size={pageSize}&page={page}";
            var response = await SendApiAsync(
                HttpMethod.Get,
                path,
                null,
                null,
                preferRepresentation: false,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(response))
            {
                break;
            }

            using var doc = ParseJson(response);
            var root = doc.RootElement;
            var detailCount = 0;

            if (root.TryGetProperty("transaction_details", out var details)
                && details.ValueKind == JsonValueKind.Array)
            {
                detailCount = details.GetArrayLength();
                foreach (var detail in details.EnumerateArray())
                {
                    if (!detail.TryGetProperty("transaction_info", out var info) || info.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    var transaction = ParseTransaction(info);
                    var dedupeKey = $"{transaction.TransactionId}|{transaction.EventCode}|{transaction.InitiationDate:O}";
                    if (seen.Add(dedupeKey))
                    {
                        results.Add(transaction);
                    }
                }
            }

            if (root.TryGetProperty("total_pages", out var totalPagesElement)
                && totalPagesElement.TryGetInt32(out var totalPagesValue)
                && totalPagesValue > 0)
            {
                reportedTotalPages = totalPagesValue;
            }

            if (detailCount == 0)
            {
                break;
            }

            if (reportedTotalPages.HasValue)
            {
                if (page >= reportedTotalPages.Value)
                {
                    break;
                }
            }
            else if (detailCount < pageSize)
            {
                break;
            }

            page++;
        }
    }

    private async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && !string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
        {
            return _accessToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && !string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
            {
                return _accessToken!;
            }

            if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
            {
                throw new InvalidOperationException("PayPal:ClientId and PayPal:ClientSecret must be configured.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{GetBaseUrl()}/v1/oauth2/token");
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildApiException(response.StatusCode, content, "/v1/oauth2/token");
            }

            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            var token = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new PayPalApiException(502, "TOKEN_MISSING", "PayPal did not return an access token.");
            }
            var expiresIn = 300;
            if (root.TryGetProperty("expires_in", out var expiresElement))
            {
                if (expiresElement.ValueKind == JsonValueKind.Number && expiresElement.TryGetInt32(out var number))
                {
                    expiresIn = number;
                }
                else if (expiresElement.ValueKind == JsonValueKind.String && int.TryParse(expiresElement.GetString(), out var parsed))
                {
                    expiresIn = parsed;
                }
            }

            _accessToken = token;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, expiresIn - 60));
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<string?> SendApiAsync(
        HttpMethod method,
        string relativePath,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(forceRefresh: attempt > 0, cancellationToken);
            using var request = new HttpRequestMessage(method, $"{GetBaseUrl()}{relativePath}");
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
            if (body is not null)
            {
                var json = JsonSerializer.Serialize(body, JsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw BuildApiException(response.StatusCode, content, relativePath);
            }

            return string.IsNullOrWhiteSpace(content) ? null : content;
        }

        throw new PayPalApiException(401, "UNAUTHORIZED", "PayPal rejected the access token.");
    }

    private string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return _options.BaseUrl.Trim().TrimEnd('/');
        }

        var environment = _options.Environment?.Trim().ToLowerInvariant();
        return environment switch
        {
            "sandbox" => "https://api-m.sandbox.paypal.com",
            "live" or "production" => "https://api-m.paypal.com",
            _ => throw new InvalidOperationException(
                "PayPal:Environment must be configured as 'sandbox' or 'live' when PayPal:BaseUrl is not set.")
        };
    }

    private PayPalApiException BuildApiException(HttpStatusCode statusCode, string content, string path)
    {
        var name = "PAYPAL_API_ERROR";
        var message = $"PayPal request to {path} failed with HTTP {(int)statusCode}.";
        string? debugId = null;
        var details = new List<string>();

        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                using var doc = JsonDocument.Parse(content);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    name = GetString(root, "name") ?? name;
                    message = GetString(root, "message") ?? GetString(root, "error_description") ?? message;
                    debugId = GetString(root, "debug_id");
                    if (root.TryGetProperty("details", out var detailsElement) && detailsElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in detailsElement.EnumerateArray())
                        {
                            var issue = GetString(item, "issue");
                            var description = GetString(item, "description");
                            if (!string.IsNullOrWhiteSpace(issue) && !string.IsNullOrWhiteSpace(description))
                            {
                                details.Add($"{issue}: {description}");
                            }
                            else if (!string.IsNullOrWhiteSpace(issue))
                            {
                                details.Add(issue!);
                            }
                            else if (!string.IsNullOrWhiteSpace(description))
                            {
                                details.Add(description!);
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
                message = $"PayPal request to {path} failed with HTTP {(int)statusCode}.";
            }
        }

        _logger.LogWarning(
            "PayPal API error on {Path}: HTTP {StatusCode} {Name} {Message} (debug_id {DebugId})",
            path,
            (int)statusCode,
            name,
            message,
            debugId);

        return new PayPalApiException((int)statusCode, name, message, debugId, details);
    }

    private static JsonDocument ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return JsonDocument.Parse("{}");
        }
        return JsonDocument.Parse(json);
    }

    private static PayPalAuthorization ParseOrderAuthorization(JsonElement root)
    {
        var orderId = GetString(root, "id");
        var orderStatus = GetString(root, "status") ?? string.Empty;
        string? brand = null;
        string? last4 = null;

        if (root.TryGetProperty("payment_source", out var paymentSource)
            && paymentSource.ValueKind == JsonValueKind.Object
            && paymentSource.TryGetProperty("card", out var card)
            && card.ValueKind == JsonValueKind.Object)
        {
            brand = GetString(card, "brand");
            last4 = GetString(card, "last_digits");
        }

        PayPalAuthorization? authorization = null;
        if (root.TryGetProperty("purchase_units", out var purchaseUnits)
            && purchaseUnits.ValueKind == JsonValueKind.Array
            && purchaseUnits.GetArrayLength() > 0)
        {
            var unit = purchaseUnits[0];
            if (unit.TryGetProperty("payments", out var payments)
                && payments.ValueKind == JsonValueKind.Object
                && payments.TryGetProperty("authorizations", out var authorizations)
                && authorizations.ValueKind == JsonValueKind.Array
                && authorizations.GetArrayLength() > 0)
            {
                authorization = ParseAuthorization(authorizations[0]);
                authorization.OrderId = orderId;
                authorization.CardBrand = brand;
                authorization.CardLast4 = last4;
            }
        }

        authorization ??= new PayPalAuthorization
        {
            OrderId = orderId,
            Status = orderStatus,
            CardBrand = brand,
            CardLast4 = last4
        };

        if (string.Equals(orderStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            authorization.PayerActionRequired = true;
            authorization.PayerActionUrl = FindLink(root, "payer-action") ?? FindLink(root, "approve");
        }

        return authorization;
    }

    private static PayPalAuthorization ParseAuthorization(JsonElement element)
    {
        var auth = new PayPalAuthorization
        {
            Id = GetString(element, "id") ?? string.Empty,
            Status = GetString(element, "status") ?? string.Empty,
            Amount = ParseMoneyValue(element, "amount") ?? 0m,
            Currency = ParseMoneyCurrency(element, "amount") ?? string.Empty,
            ExpirationTime = ParseDate(GetString(element, "expiration_time"))
        };
        if (element.TryGetProperty("amount", out var amountElement) && amountElement.ValueKind == JsonValueKind.Object)
        {
            auth.Currency = GetString(amountElement, "currency_code") ?? auth.Currency;
        }
        return auth;
    }

    private static PayPalCapture ParseCapture(JsonElement element)
    {
        var capture = new PayPalCapture
        {
            Id = GetString(element, "id") ?? string.Empty,
            Status = GetString(element, "status") ?? string.Empty,
            Amount = ParseMoneyValue(element, "amount") ?? 0m,
            Currency = ParseMoneyCurrency(element, "amount") ?? string.Empty
        };

        if (element.TryGetProperty("seller_receivable_breakdown", out var breakdown)
            && breakdown.ValueKind == JsonValueKind.Object)
        {
            capture.Amount = ParseMoneyValue(breakdown, "gross_amount") ?? capture.Amount;
            capture.Currency = ParseMoneyCurrency(breakdown, "gross_amount") ?? capture.Currency;
            capture.PayPalFee = ParseMoneyValue(breakdown, "paypal_fee") ?? 0m;
            capture.NetAmount = ParseMoneyValue(breakdown, "net_amount") ?? 0m;
        }

        return capture;
    }

    private static PayPalRefund ParseRefund(JsonElement element)
    {
        var refund = new PayPalRefund
        {
            Id = GetString(element, "id") ?? string.Empty,
            Status = GetString(element, "status") ?? string.Empty,
            Amount = ParseMoneyValue(element, "amount") ?? 0m,
            Currency = ParseMoneyCurrency(element, "amount") ?? string.Empty
        };
        refund.TotalRefundedAmount = refund.Amount;

        if (element.TryGetProperty("seller_payable_breakdown", out var breakdown)
            && breakdown.ValueKind == JsonValueKind.Object)
        {
            refund.TotalRefundedAmount = ParseMoneyValue(breakdown, "total_refunded_amount") ?? refund.Amount;
        }

        return refund;
    }

    private static PayPalTransaction ParseTransaction(JsonElement info)
    {
        var transaction = new PayPalTransaction
        {
            TransactionId = GetString(info, "transaction_id") ?? string.Empty,
            PayPalReferenceId = GetString(info, "paypal_reference_id"),
            ReferenceIdType = GetString(info, "paypal_reference_id_type"),
            EventCode = GetString(info, "transaction_event_code"),
            InitiationDate = ParseDate(GetString(info, "transaction_initiation_date")),
            UpdatedDate = ParseDate(GetString(info, "transaction_updated_date")),
            Status = GetString(info, "transaction_status"),
            Amount = ParseMoneyValue(info, "transaction_amount"),
            Currency = ParseMoneyCurrency(info, "transaction_amount"),
            FeeAmount = ParseMoneyValue(info, "fee_amount"),
            FeeCurrency = ParseMoneyCurrency(info, "fee_amount"),
            InvoiceId = GetString(info, "invoice_id"),
            CustomField = GetString(info, "custom_field"),
            InstrumentType = GetString(info, "instrument_type"),
            InstrumentSubType = GetString(info, "instrument_sub_type"),
            Subject = GetString(info, "transaction_subject"),
            Note = GetString(info, "transaction_note")
        };
        return transaction;
    }

    private static object? BuildAddress(PayPalAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        return new
        {
            address_line_1 = string.IsNullOrWhiteSpace(address.AddressLine1) ? null : address.AddressLine1,
            address_line_2 = string.IsNullOrWhiteSpace(address.AddressLine2) ? null : address.AddressLine2,
            admin_area_1 = string.IsNullOrWhiteSpace(address.AdminArea1) ? null : address.AdminArea1,
            admin_area_2 = string.IsNullOrWhiteSpace(address.AdminArea2) ? null : address.AdminArea2,
            postal_code = string.IsNullOrWhiteSpace(address.PostalCode) ? null : address.PostalCode,
            country_code = string.IsNullOrWhiteSpace(address.CountryCode) ? "US" : address.CountryCode
        };
    }

    private static string? FindLink(JsonElement root, string rel)
    {
        if (!root.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        foreach (var link in links.EnumerateArray())
        {
            var linkRel = GetString(link, "rel");
            if (string.Equals(linkRel, rel, StringComparison.OrdinalIgnoreCase))
            {
                return GetString(link, "href");
            }
        }
        return null;
    }

    private static string FormatAmount(decimal amount)
    {
        return Math.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var value))
        {
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null
            };
        }
        return null;
    }

    private static decimal? ParseMoneyValue(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(propertyName, out var money)
            && money.ValueKind == JsonValueKind.Object)
        {
            var value = GetString(money, "value");
            if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }
        return null;
    }

    private static string? ParseMoneyCurrency(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(propertyName, out var money)
            && money.ValueKind == JsonValueKind.Object)
        {
            return GetString(money, "currency_code");
        }
        return null;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private static string DetectBrand(string digits)
    {
        if (digits.StartsWith("4", StringComparison.Ordinal))
        {
            return "VISA";
        }
        if (digits.StartsWith("5", StringComparison.Ordinal) || digits.StartsWith("2", StringComparison.Ordinal))
        {
            return "MASTERCARD";
        }
        if (digits.StartsWith("34", StringComparison.Ordinal) || digits.StartsWith("37", StringComparison.Ordinal))
        {
            return "AMEX";
        }
        if (digits.StartsWith("6", StringComparison.Ordinal))
        {
            return "DISCOVER";
        }
        return "CARD";
    }
}
