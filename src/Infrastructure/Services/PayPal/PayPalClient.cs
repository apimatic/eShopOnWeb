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
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.PayPal;

public class PayPalClient : IPayPalClient
{
    private static readonly HttpClient Http = new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(60)
    };

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

    private readonly PayPalOptions _options;
    private readonly SemaphoreSlim _tokenLock = new SemaphoreSlim(1, 1);
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(IOptions<PayPalOptions> options)
    {
        _options = options.Value;
    }

    private string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return _options.BaseUrl.TrimEnd('/');
        }

        var environment = (_options.Environment ?? "sandbox").Trim().ToLowerInvariant();
        return environment == "live" || environment == "production"
            ? "https://api-m.paypal.com"
            : "https://api-m.sandbox.paypal.com";
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt.AddSeconds(-60))
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt.AddSeconds(-60))
            {
                return _accessToken;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{GetBaseUrl()}/v1/oauth2/token");
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var apiException = await CreateApiExceptionAsync(response, cancellationToken);
                throw new PaymentException(
                    502,
                    "PAYPAL_AUTH_FAILED",
                    $"Unable to obtain a PayPal access token: {apiException.Message}",
                    apiException);
            }

            var tokenResponse = await JsonSerializer.DeserializeAsync<TokenResponseDto>(
                await response.Content.ReadAsStreamAsync(cancellationToken),
                JsonOptions,
                cancellationToken);

            if (tokenResponse == null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                throw new PaymentException(502, "PAYPAL_AUTH_FAILED", "PayPal returned an empty access token.");
            }

            _accessToken = tokenResponse.AccessToken;
            var expiresIn = tokenResponse.ExpiresIn > 0 ? tokenResponse.ExpiresIn : 3600;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateToken()
    {
        _accessToken = null;
        _tokenExpiresAt = DateTimeOffset.MinValue;
    }

    private async Task<HttpResponseMessage> SendJsonAsync(
        HttpMethod method,
        string relativeUrl,
        object? body,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(cancellationToken);
            using var request = new HttpRequestMessage(method, $"{GetBaseUrl()}{relativeUrl}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                request.Headers.TryAddWithoutValidation("PayPal-Request-Id", idempotencyKey);
            }

            if (body != null)
            {
                var json = body as string ?? JsonSerializer.Serialize(body, JsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                InvalidateToken();
                continue;
            }

            return response;
        }

        throw new PaymentException(502, "PAYPAL_AUTH_FAILED", "Unable to authenticate with PayPal.");
    }

    private async Task<T> ReadSuccessAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class, new()
    {
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw await CreateApiExceptionAsync(response, cancellationToken);
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var result = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
            if (result == null)
            {
                throw new PaymentException(502, "PAYPAL_INVALID_RESPONSE", "PayPal returned an empty response.");
            }

            return result;
        }
    }

    private async Task<PayPalApiException> CreateApiExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errorName = response.ReasonPhrase ?? "PAYPAL_ERROR";
        var message = errorName;
        string? debugId = null;
        var issues = new List<string>();

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (TryGetProperty(root, "name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String)
            {
                errorName = nameElement.GetString() ?? errorName;
            }

            if (TryGetProperty(root, "message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String)
            {
                message = messageElement.GetString() ?? message;
            }

            if (TryGetProperty(root, "debug_id", out var debugElement) && debugElement.ValueKind == JsonValueKind.String)
            {
                debugId = debugElement.GetString();
            }

            if (TryGetProperty(root, "details", out var detailsElement) && detailsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in detailsElement.EnumerateArray())
                {
                    var issue = TryGetProperty(detail, "issue", out var issueElement) && issueElement.ValueKind == JsonValueKind.String
                        ? issueElement.GetString()
                        : null;
                    var description = TryGetProperty(detail, "description", out var descElement) && descElement.ValueKind == JsonValueKind.String
                        ? descElement.GetString()
                        : null;
                    if (!string.IsNullOrWhiteSpace(issue) && !string.IsNullOrWhiteSpace(description))
                    {
                        issues.Add($"{issue}: {description}");
                    }
                    else if (!string.IsNullOrWhiteSpace(description))
                    {
                        issues.Add(description);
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
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = $"PayPal request failed with HTTP {(int)response.StatusCode}.";
        }

        var combinedMessage = issues.Count > 0 ? $"{message} ({string.Join("; ", issues)})" : message;
        return new PayPalApiException((int)response.StatusCode, errorName, combinedMessage, issues, debugId);
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string FormatAmount(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static Dictionary<string, object?> Money(decimal amount, string currency) => new()
    {
        ["currency_code"] = currency,
        ["value"] = FormatAmount(amount)
    };

    private static decimal? ParseMoney(MoneyDto? money)
    {
        if (money == null || string.IsNullOrWhiteSpace(money.Value))
        {
            return null;
        }

        return decimal.TryParse(money.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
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

    private static Dictionary<string, object?> BuildCardDictionary(PayPalCardDetails card, bool includeSecurityCode)
    {
        var cardBody = new Dictionary<string, object?>
        {
            ["number"] = card.Number,
            ["expiry"] = card.Expiry
        };

        if (!string.IsNullOrWhiteSpace(card.CardholderName))
        {
            cardBody["name"] = card.CardholderName;
        }

        if (includeSecurityCode && !string.IsNullOrWhiteSpace(card.SecurityCode))
        {
            cardBody["security_code"] = card.SecurityCode;
        }

        if (card.BillingAddress != null)
        {
            var address = new Dictionary<string, object?>();
            if (!string.IsNullOrWhiteSpace(card.BillingAddress.AddressLine1))
            {
                address["address_line_1"] = card.BillingAddress.AddressLine1;
            }

            if (!string.IsNullOrWhiteSpace(card.BillingAddress.AddressLine2))
            {
                address["address_line_2"] = card.BillingAddress.AddressLine2;
            }

            if (!string.IsNullOrWhiteSpace(card.BillingAddress.City))
            {
                address["admin_area_2"] = card.BillingAddress.City;
            }

            if (!string.IsNullOrWhiteSpace(card.BillingAddress.State))
            {
                address["admin_area_1"] = card.BillingAddress.State;
            }

            if (!string.IsNullOrWhiteSpace(card.BillingAddress.PostalCode))
            {
                address["postal_code"] = card.BillingAddress.PostalCode;
            }

            if (!string.IsNullOrWhiteSpace(card.BillingAddress.CountryCode))
            {
                address["country_code"] = card.BillingAddress.CountryCode;
            }

            if (address.Count > 0)
            {
                cardBody["billing_address"] = address;
            }
        }

        return cardBody;
    }

    private static Dictionary<string, object?>? BuildCardSource(PayPalCardDetails? card, string? vaultId)
    {
        if (!string.IsNullOrWhiteSpace(vaultId))
        {
            return new Dictionary<string, object?>
            {
                ["vault_id"] = vaultId
            };
        }

        if (card != null)
        {
            return BuildCardDictionary(card, includeSecurityCode: true);
        }

        return null;
    }

    public async Task<PayPalCreateOrderResult> CreateOrderAsync(
        string referenceId,
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string idempotencyKey,
        PayPalCardDetails? card,
        string? vaultId,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["reference_id"] = referenceId,
                    ["invoice_id"] = invoiceId,
                    ["custom_id"] = customId,
                    ["amount"] = Money(amount, currency)
                }
            }
        };

        var cardSource = BuildCardSource(card, vaultId);
        if (cardSource != null)
        {
            body["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = cardSource
            };
        }

        using var response = await SendJsonAsync(HttpMethod.Post, "/v2/checkout/orders", body, idempotencyKey, cancellationToken);
        var dto = await ReadSuccessAsync<OrderResponseDto>(response, cancellationToken);
        if (string.IsNullOrWhiteSpace(dto.Id))
        {
            throw new PaymentException(502, "PAYPAL_INVALID_RESPONSE", "PayPal did not return an order id.");
        }

        var result = new PayPalCreateOrderResult
        {
            OrderId = dto.Id,
            Status = dto.Status
        };

        var authorization = dto.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (authorization != null && !string.IsNullOrWhiteSpace(authorization.Id))
        {
            result.Authorization = new PayPalAuthorizationResult
            {
                AuthorizationId = authorization.Id!,
                Status = authorization.Status,
                ExpiresAt = ParseDate(authorization.ExpirationTime),
                Amount = ParseMoney(authorization.Amount),
                Currency = authorization.Amount?.CurrencyCode,
                OrderStatus = dto.Status,
                CardLast4 = dto.PaymentSource?.Card?.LastDigits,
                CardBrand = dto.PaymentSource?.Card?.Brand
            };
        }
        else if (string.Equals(dto.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentException(
                422,
                "PAYPAL_APPROVAL_REQUIRED",
                "PayPal requires the shopper to approve this payment in a browser, which this API does not support.");
        }

        return result;
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardDetails? card,
        string? vaultId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var cardBody = BuildCardSource(card, vaultId);
        if (cardBody == null)
        {
            throw new PaymentException(400, "PAYMENT_SOURCE_REQUIRED", "Card details or a saved payment method are required.");
        }

        var body = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = cardBody
            }
        };

        using var response = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize",
            body,
            idempotencyKey,
            cancellationToken);

        var dto = await ReadSuccessAsync<OrderResponseDto>(response, cancellationToken);
        var authorization = dto.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (authorization == null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            if (string.Equals(dto.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentException(
                    422,
                    "PAYPAL_APPROVAL_REQUIRED",
                    "PayPal requires the shopper to approve this payment in a browser, which this API does not support.");
            }

            throw new PaymentException(502, "PAYPAL_INVALID_RESPONSE", "PayPal did not return an authorization.");
        }

        return new PayPalAuthorizationResult
        {
            AuthorizationId = authorization.Id!,
            Status = authorization.Status,
            ExpiresAt = ParseDate(authorization.ExpirationTime),
            Amount = ParseMoney(authorization.Amount),
            Currency = authorization.Amount?.CurrencyCode,
            OrderStatus = dto.Status,
            CardLast4 = dto.PaymentSource?.Card?.LastDigits,
            CardBrand = dto.PaymentSource?.Card?.Brand
        };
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
            ["amount"] = Money(amount, currency)
        };

        using var response = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body,
            idempotencyKey,
            cancellationToken);

        var dto = await ReadSuccessAsync<AuthorizationDto>(response, cancellationToken);
        if (string.IsNullOrWhiteSpace(dto.Id))
        {
            throw new PaymentException(502, "PAYPAL_INVALID_RESPONSE", "PayPal did not return a reauthorization id.");
        }

        return new PayPalAuthorizationResult
        {
            AuthorizationId = dto.Id!,
            Status = dto.Status,
            ExpiresAt = ParseDate(dto.ExpirationTime),
            Amount = ParseMoney(dto.Amount),
            Currency = dto.Amount?.CurrencyCode
        };
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = Money(amount, currency),
            ["final_capture"] = true
        };

        using var response = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body,
            idempotencyKey,
            cancellationToken);

        var dto = await ReadSuccessAsync<CaptureDto>(response, cancellationToken);
        if (string.IsNullOrWhiteSpace(dto.Id))
        {
            throw new PaymentException(502, "PAYPAL_INVALID_RESPONSE", "PayPal did not return a capture id.");
        }

        var result = MapCapture(dto);
        if (!result.CapturedAmount.HasValue || !result.PayPalFee.HasValue || !result.NetAmount.HasValue)
        {
            try
            {
                var details = await GetCaptureAsync(dto.Id!, cancellationToken);
                if (details != null)
                {
                    result.CapturedAmount ??= details.CapturedAmount;
                    result.GrossAmount ??= details.GrossAmount;
                    result.PayPalFee ??= details.PayPalFee;
                    result.NetAmount ??= details.NetAmount;
                    result.Currency ??= details.Currency;
                    result.Status ??= details.Status;
                }
            }
            catch (Exception)
            {
                // Keep the capture result we have; the capture itself succeeded.
            }
        }

        return result;
    }

    private async Task<PayPalCaptureResult?> GetCaptureAsync(string captureId, CancellationToken cancellationToken)
    {
        using var response = await SendJsonAsync(
            HttpMethod.Get,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}",
            null,
            null,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var dto = await JsonSerializer.DeserializeAsync<CaptureDto>(stream, JsonOptions, cancellationToken);
        return dto == null ? null : MapCapture(dto);
    }

    private static PayPalCaptureResult MapCapture(CaptureDto dto)
    {
        var breakdown = dto.SellerReceivableBreakdown;
        return new PayPalCaptureResult
        {
            CaptureId = dto.Id ?? string.Empty,
            Status = dto.Status,
            CapturedAmount = ParseMoney(dto.Amount) ?? ParseMoney(breakdown?.GrossAmount),
            Currency = dto.Amount?.CurrencyCode ?? breakdown?.GrossAmount?.CurrencyCode,
            GrossAmount = ParseMoney(breakdown?.GrossAmount),
            PayPalFee = ParseMoney(breakdown?.PaypalFee),
            NetAmount = ParseMoney(breakdown?.NetAmount)
        };
    }

    public async Task VoidAuthorizationAsync(
        string authorizationId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            idempotencyKey,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = Money(amount, currency)
        };

        using var response = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body,
            idempotencyKey,
            cancellationToken);

        var dto = await ReadSuccessAsync<RefundDto>(response, cancellationToken);
        if (string.IsNullOrWhiteSpace(dto.Id))
        {
            throw new PaymentException(502, "PAYPAL_INVALID_RESPONSE", "PayPal did not return a refund id.");
        }

        return new PayPalRefundResult
        {
            RefundId = dto.Id!,
            Status = dto.Status,
            Amount = ParseMoney(dto.Amount),
            Currency = dto.Amount?.CurrencyCode,
            TotalRefundedAmount = ParseMoney(dto.SellerPayableBreakdown?.TotalRefundedAmount)
        };
    }

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        PayPalCardDetails card,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = BuildCardDictionary(card, includeSecurityCode: true)
            }
        };

        using var response = await SendJsonAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            body,
            Guid.NewGuid().ToString("N"),
            cancellationToken);

        var dto = await ReadSuccessAsync<PaymentTokenResponseDto>(response, cancellationToken);
        if (string.IsNullOrWhiteSpace(dto.Id))
        {
            throw new PaymentException(502, "PAYPAL_INVALID_RESPONSE", "PayPal did not return a payment token id.");
        }

        return new PayPalPaymentTokenResult
        {
            TokenId = dto.Id!,
            Last4 = dto.PaymentSource?.Card?.LastDigits,
            Brand = dto.PaymentSource?.Card?.Brand,
            Expiry = dto.PaymentSource?.Card?.Expiry,
            CardholderName = dto.PaymentSource?.Card?.Name,
            CustomerId = dto.Customer?.Id
        };
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default)
    {
        using var response = await SendJsonAsync(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
            null,
            null,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<PayPalTransactionResult>> ListTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, PayPalTransactionResult>(StringComparer.Ordinal);
        var cursor = from;
        const int chunkDays = 31;

        while (cursor < to)
        {
            var chunkEnd = cursor.AddDays(chunkDays);
            if (chunkEnd > to)
            {
                chunkEnd = to;
            }

            var page = 1;
            while (true)
            {
                var startDate = FormatDate(cursor);
                var endDate = FormatDate(chunkEnd);
                var url = $"/v1/reporting/transactions?start_date={Uri.EscapeDataString(startDate)}&end_date={Uri.EscapeDataString(endDate)}&fields=all&page_size=500&page={page}";

                using var response = await SendJsonAsync(HttpMethod.Get, url, null, null, cancellationToken);
                var dto = await ReadSuccessAsync<TransactionsResponseDto>(response, cancellationToken);
                var details = dto.TransactionDetails ?? new List<TransactionDetailDto>();

                foreach (var detail in details)
                {
                    var mapped = MapTransaction(detail);
                    if (!string.IsNullOrWhiteSpace(mapped.TransactionId))
                    {
                        results[mapped.TransactionId] = mapped;
                    }
                }

                bool isLastPage;
                if (dto.TotalPages.HasValue)
                {
                    isLastPage = page >= dto.TotalPages.Value;
                }
                else if (dto.TotalItems.HasValue)
                {
                    var computedPages = (int)Math.Ceiling(dto.TotalItems.Value / 500.0);
                    isLastPage = page >= computedPages;
                }
                else
                {
                    isLastPage = details.Count < 500;
                }

                if (isLastPage || details.Count == 0)
                {
                    break;
                }

                page++;
                if (page > 10000)
                {
                    break;
                }
            }

            if (chunkEnd >= to)
            {
                break;
            }

            cursor = chunkEnd;
        }

        return results.Values
            .OrderBy(t => t.TransactionDate ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private static string FormatDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static PayPalTransactionResult MapTransaction(TransactionDetailDto detail)
    {
        var info = detail.TransactionInfo ?? new TransactionInfoDto();
        var amount = ParseMoney(info.TransactionAmount) ?? 0m;
        var fee = ParseMoney(info.FeeAmount);
        return new PayPalTransactionResult
        {
            TransactionId = info.TransactionId ?? string.Empty,
            Status = info.TransactionStatus,
            EventCode = info.TransactionEventCode,
            ReferenceId = info.PaypalReferenceId,
            ReferenceType = info.PaypalReferenceIdType,
            Amount = amount,
            Currency = info.TransactionAmount?.CurrencyCode,
            Fee = fee,
            Net = fee.HasValue ? amount - fee.Value : amount,
            TransactionDate = ParseDate(info.TransactionInitiationDate),
            InvoiceId = info.InvoiceId,
            CustomId = info.CustomField,
            Subject = info.TransactionSubject,
            PayerEmail = detail.PayerInfo?.EmailAddress
        };
    }

    private sealed class TokenResponseDto
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }
    }

    private sealed class MoneyDto
    {
        [JsonPropertyName("currency_code")]
        public string? CurrencyCode { get; set; }

        [JsonPropertyName("value")]
        public string? Value { get; set; }
    }

    private sealed class OrderResponseDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("payment_source")]
        public PaymentSourceDto? PaymentSource { get; set; }

        [JsonPropertyName("purchase_units")]
        public List<PurchaseUnitDto>? PurchaseUnits { get; set; }
    }

    private sealed class PaymentSourceDto
    {
        [JsonPropertyName("card")]
        public CardResponseDto? Card { get; set; }
    }

    private sealed class CardResponseDto
    {
        [JsonPropertyName("last_digits")]
        public string? LastDigits { get; set; }

        [JsonPropertyName("brand")]
        public string? Brand { get; set; }

        [JsonPropertyName("expiry")]
        public string? Expiry { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    private sealed class PurchaseUnitDto
    {
        [JsonPropertyName("payments")]
        public PaymentsDto? Payments { get; set; }
    }

    private sealed class PaymentsDto
    {
        [JsonPropertyName("authorizations")]
        public List<AuthorizationDto>? Authorizations { get; set; }

        [JsonPropertyName("captures")]
        public List<CaptureDto>? Captures { get; set; }
    }

    private sealed class AuthorizationDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("amount")]
        public MoneyDto? Amount { get; set; }

        [JsonPropertyName("expiration_time")]
        public string? ExpirationTime { get; set; }
    }

    private sealed class CaptureDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("amount")]
        public MoneyDto? Amount { get; set; }

        [JsonPropertyName("seller_receivable_breakdown")]
        public SellerReceivableBreakdownDto? SellerReceivableBreakdown { get; set; }
    }

    private sealed class SellerReceivableBreakdownDto
    {
        [JsonPropertyName("gross_amount")]
        public MoneyDto? GrossAmount { get; set; }

        [JsonPropertyName("paypal_fee")]
        public MoneyDto? PaypalFee { get; set; }

        [JsonPropertyName("net_amount")]
        public MoneyDto? NetAmount { get; set; }
    }

    private sealed class RefundDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("amount")]
        public MoneyDto? Amount { get; set; }

        [JsonPropertyName("seller_payable_breakdown")]
        public SellerPayableBreakdownDto? SellerPayableBreakdown { get; set; }
    }

    private sealed class SellerPayableBreakdownDto
    {
        [JsonPropertyName("total_refunded_amount")]
        public MoneyDto? TotalRefundedAmount { get; set; }
    }

    private sealed class PaymentTokenResponseDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("customer")]
        public CustomerDto? Customer { get; set; }

        [JsonPropertyName("payment_source")]
        public PaymentSourceDto? PaymentSource { get; set; }
    }

    private sealed class CustomerDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }
    }

    private sealed class TransactionsResponseDto
    {
        [JsonPropertyName("transaction_details")]
        public List<TransactionDetailDto>? TransactionDetails { get; set; }

        [JsonPropertyName("total_pages")]
        public int? TotalPages { get; set; }

        [JsonPropertyName("total_items")]
        public int? TotalItems { get; set; }
    }

    private sealed class TransactionDetailDto
    {
        [JsonPropertyName("transaction_info")]
        public TransactionInfoDto? TransactionInfo { get; set; }

        [JsonPropertyName("payer_info")]
        public PayerInfoDto? PayerInfo { get; set; }
    }

    private sealed class TransactionInfoDto
    {
        [JsonPropertyName("transaction_id")]
        public string? TransactionId { get; set; }

        [JsonPropertyName("transaction_status")]
        public string? TransactionStatus { get; set; }

        [JsonPropertyName("transaction_event_code")]
        public string? TransactionEventCode { get; set; }

        [JsonPropertyName("transaction_amount")]
        public MoneyDto? TransactionAmount { get; set; }

        [JsonPropertyName("fee_amount")]
        public MoneyDto? FeeAmount { get; set; }

        [JsonPropertyName("transaction_initiation_date")]
        public string? TransactionInitiationDate { get; set; }

        [JsonPropertyName("paypal_reference_id")]
        public string? PaypalReferenceId { get; set; }

        [JsonPropertyName("paypal_reference_id_type")]
        public string? PaypalReferenceIdType { get; set; }

        [JsonPropertyName("invoice_id")]
        public string? InvoiceId { get; set; }

        [JsonPropertyName("custom_field")]
        public string? CustomField { get; set; }

        [JsonPropertyName("transaction_subject")]
        public string? TransactionSubject { get; set; }
    }

    private sealed class PayerInfoDto
    {
        [JsonPropertyName("email_address")]
        public string? EmailAddress { get; set; }
    }
}
