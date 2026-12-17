using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private static readonly ConcurrentDictionary<string, CachedToken> TokenCache = new();
    private static readonly SemaphoreSlim TokenLock = new(1, 1);
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = null
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;

    public PayPalClient(HttpClient httpClient, PayPalOptions options)
    {
        _httpClient = httpClient;
        _options = options;
    }

    public async Task<PayPalOrderResult> CreateOrderAsync(string amount, string currency, string customId,
        string invoiceId, PayPalCardDetails? card, string? vaultId, string? storedCredentialUsage,
        string requestId, CancellationToken cancellationToken = default)
    {
        var cardRequest = new CardRequest();
        if (!string.IsNullOrWhiteSpace(vaultId))
        {
            cardRequest.VaultId = vaultId;
            cardRequest.StoredCredential = new StoredCredentialDto
            {
                PaymentInitiator = "CUSTOMER",
                PaymentType = "ONE_TIME",
                Usage = string.IsNullOrWhiteSpace(storedCredentialUsage) ? "SUBSEQUENT" : storedCredentialUsage
            };
        }
        else if (card != null)
        {
            cardRequest.Name = card.Name;
            cardRequest.Number = card.Number;
            cardRequest.Expiry = card.Expiry;
            cardRequest.SecurityCode = card.SecurityCode;
            cardRequest.BillingAddress = MapBillingAddress(card.BillingAddress);
        }

        var body = new OrderRequest
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new List<PurchaseUnitRequest>
            {
                new()
                {
                    Amount = new MoneyDto { CurrencyCode = currency, Value = amount },
                    CustomId = customId,
                    InvoiceId = invoiceId
                }
            },
            PaymentSource = new PaymentSourceRequest { Card = cardRequest }
        };

        using var document = await SendJsonAsync(HttpMethod.Post, "/v2/checkout/orders", body, requestId,
            cancellationToken);
        var root = document!.RootElement;
        var result = new PayPalOrderResult
        {
            OrderId = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty
        };

        if (root.TryGetProperty("payment_source", out var paymentSource)
            && paymentSource.TryGetProperty("card", out var cardResponse))
        {
            result.CardholderName = GetString(cardResponse, "name");
            result.Last4 = GetString(cardResponse, "last_digits");
            result.Brand = GetString(cardResponse, "brand");
            result.Expiry = GetString(cardResponse, "expiry");
        }

        if (root.TryGetProperty("purchase_units", out var purchaseUnits)
            && purchaseUnits.ValueKind == JsonValueKind.Array
            && purchaseUnits.GetArrayLength() > 0)
        {
            var purchaseUnit = purchaseUnits[0];
            if (purchaseUnit.TryGetProperty("payments", out var payments)
                && payments.TryGetProperty("authorizations", out var authorizations)
                && authorizations.ValueKind == JsonValueKind.Array
                && authorizations.GetArrayLength() > 0)
            {
                result.Authorization = ParseAuthorization(authorizations[0]);
            }
        }

        if (root.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
            {
                var rel = GetString(link, "rel");
                if (string.Equals(rel, "approve", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rel, "payer-action", StringComparison.OrdinalIgnoreCase))
                {
                    result.ApprovalLink = GetString(link, "href");
                    break;
                }
            }
        }

        return result;
    }

    public async Task<PayPalAuthorizationInfo> GetAuthorizationAsync(string authorizationId,
        CancellationToken cancellationToken = default)
    {
        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}";
        using var document = await SendJsonAsync(HttpMethod.Get, path, null, null, cancellationToken);
        return ParseAuthorization(document!.RootElement);
    }

    public async Task<PayPalAuthorizationInfo> ReauthorizeAsync(string authorizationId, string amount,
        string currency, string requestId, CancellationToken cancellationToken = default)
    {
        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize";
        var body = new ReauthorizeRequest
        {
            Amount = new MoneyDto { CurrencyCode = currency, Value = amount }
        };
        using var document = await SendJsonAsync(HttpMethod.Post, path, body, requestId, cancellationToken);
        return ParseAuthorization(document!.RootElement);
    }

    public async Task<PayPalCaptureInfo> CaptureAuthorizationAsync(string authorizationId, string amount,
        string currency, string requestId, CancellationToken cancellationToken = default)
    {
        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture";
        var body = new CaptureRequest
        {
            Amount = new MoneyDto { CurrencyCode = currency, Value = amount },
            FinalCapture = true
        };
        using var document = await SendJsonAsync(HttpMethod.Post, path, body, requestId, cancellationToken);
        var root = document!.RootElement;

        var result = new PayPalCaptureInfo
        {
            Id = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            Amount = GetDecimal(root, "amount", "value") ?? 0m,
            Currency = GetString(root, "amount", "currency_code") ?? currency,
            InvoiceId = GetString(root, "invoice_id"),
            CustomId = GetString(root, "custom_id")
        };

        if (root.TryGetProperty("seller_receivable_breakdown", out var breakdown))
        {
            result.GrossAmount = GetDecimal(breakdown, "gross_amount", "value");
            result.PayPalFee = GetDecimal(breakdown, "paypal_fee", "value");
            result.NetAmount = GetDecimal(breakdown, "net_amount", "value");
        }

        return result;
    }

    public async Task<PayPalVoidInfo> VoidAuthorizationAsync(string authorizationId, string requestId,
        CancellationToken cancellationToken = default)
    {
        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void";
        using var document = await SendJsonAsync(HttpMethod.Post, path, new { }, requestId, cancellationToken);
        if (document == null)
        {
            return new PayPalVoidInfo { Id = authorizationId, Status = "VOIDED" };
        }

        var root = document.RootElement;
        return new PayPalVoidInfo
        {
            Id = GetString(root, "id") ?? authorizationId,
            Status = GetString(root, "status") ?? "VOIDED"
        };
    }

    public async Task<PayPalRefundInfo> RefundCaptureAsync(string captureId, string amount, string currency,
        string requestId, string? customId, string? noteToPayer, CancellationToken cancellationToken = default)
    {
        var path = $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund";
        var body = new RefundRequest
        {
            Amount = new MoneyDto { CurrencyCode = currency, Value = amount },
            CustomId = customId,
            NoteToPayer = noteToPayer
        };
        using var document = await SendJsonAsync(HttpMethod.Post, path, body, requestId, cancellationToken);
        var root = document!.RootElement;

        var result = new PayPalRefundInfo
        {
            Id = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            Amount = GetDecimal(root, "amount", "value") ?? 0m,
            Currency = GetString(root, "amount", "currency_code") ?? currency,
            CustomId = GetString(root, "custom_id")
        };

        if (root.TryGetProperty("seller_payable_breakdown", out var breakdown))
        {
            result.TotalRefundedAmount = GetDecimal(breakdown, "total_refunded_amount", "value");
        }

        return result;
    }

    public async Task<PayPalPaymentTokenInfo> CreatePaymentTokenAsync(PayPalCardDetails card,
        string requestId, CancellationToken cancellationToken = default)
    {
        var body = new PaymentTokenRequest
        {
            PaymentSource = new PaymentTokenSourceRequest
            {
                Card = new CardRequest
                {
                    Name = card.Name,
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = MapBillingAddress(card.BillingAddress)
                }
            }
        };

        using var document = await SendJsonAsync(HttpMethod.Post, "/v3/vault/payment-tokens", body,
            requestId, cancellationToken);
        var root = document!.RootElement;
        var result = new PayPalPaymentTokenInfo
        {
            Id = GetString(root, "id") ?? string.Empty
        };

        if (root.TryGetProperty("payment_source", out var paymentSource)
            && paymentSource.TryGetProperty("card", out var cardResponse))
        {
            result.CardholderName = GetString(cardResponse, "name");
            result.Last4 = GetString(cardResponse, "last_digits");
            result.Brand = GetString(cardResponse, "brand");
            result.Expiry = GetString(cardResponse, "expiry");
        }

        return result;
    }

    public async Task DeletePaymentTokenAsync(string tokenId, string requestId,
        CancellationToken cancellationToken = default)
    {
        var path = $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}";
        using var document = await SendJsonAsync(HttpMethod.Delete, path, null, requestId, cancellationToken);
    }

    public async Task<PayPalTransactionSearchResult> SearchTransactionsAsync(DateTimeOffset from,
        DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        var transactions = new Dictionary<string, PayPalTransactionInfo>(StringComparer.OrdinalIgnoreCase);
        var endUtc = to.ToUniversalTime();
        var chunkStart = from.ToUniversalTime();

        while (chunkStart <= endUtc)
        {
            var chunkEnd = chunkStart.AddDays(30);
            if (chunkEnd > endUtc)
            {
                chunkEnd = endUtc;
            }

            await FetchTransactionChunkAsync(chunkStart, chunkEnd, transactions, cancellationToken);

            if (chunkEnd >= endUtc)
            {
                break;
            }
            chunkStart = chunkEnd;
        }

        return new PayPalTransactionSearchResult
        {
            Transactions = transactions.Values
                .OrderBy(t => t.InitiationDate ?? DateTimeOffset.MinValue)
                .ThenBy(t => t.TransactionId)
                .ToList()
        };
    }

    private async Task FetchTransactionChunkAsync(DateTimeOffset start, DateTimeOffset end,
        Dictionary<string, PayPalTransactionInfo> transactions, CancellationToken cancellationToken)
    {
        const int pageSize = 500;
        var page = 1;
        while (true)
        {
            var startText = start.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var endText = end.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var path = "/v1/reporting/transactions" +
                $"?start_date={Uri.EscapeDataString(startText)}" +
                $"&end_date={Uri.EscapeDataString(endText)}" +
                $"&page_size={pageSize}&page={page}&fields=all";

            using var document = await SendJsonAsync(HttpMethod.Get, path, null, null, cancellationToken);
            if (document == null)
            {
                break;
            }

            var root = document.RootElement;
            int? totalPages = null;
            if (root.TryGetProperty("total_pages", out var totalPagesElement)
                && totalPagesElement.ValueKind == JsonValueKind.Number)
            {
                totalPages = totalPagesElement.GetInt32();
            }

            var count = 0;
            if (root.TryGetProperty("transaction_details", out var details)
                && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in details.EnumerateArray())
                {
                    count++;
                    var info = detail.TryGetProperty("transaction_info", out var transactionInfo)
                        ? transactionInfo
                        : detail;
                    var parsed = ParseTransaction(info);
                    if (!string.IsNullOrWhiteSpace(parsed.TransactionId))
                    {
                        transactions[parsed.TransactionId] = parsed;
                    }
                }
            }

            if (count == 0)
            {
                break;
            }
            if (totalPages.HasValue)
            {
                if (page >= totalPages.Value) break;
            }
            else if (count < pageSize)
            {
                break;
            }

            page++;
            if (page > 1000)
            {
                break;
            }
        }
    }

    private async Task<JsonDocument?> SendJsonAsync(HttpMethod method, string path, object? body,
        string? requestId, CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(method, Combine(path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json");
            if (!string.IsNullOrWhiteSpace(requestId))
            {
                request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
            }
            if (method == HttpMethod.Post)
            {
                request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
            }
            if (body != null)
            {
                var json = JsonSerializer.Serialize(body, SerializerOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                InvalidateToken();
                token = await GetAccessTokenAsync(cancellationToken);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw BuildException(response.StatusCode, text);
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            return JsonDocument.Parse(text);
        }

        throw new PaymentOperationException("PayPal request failed after refreshing the access token.", 502);
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
        {
            throw new PaymentOperationException(
                "PayPal:ClientId and PayPal:ClientSecret must be configured for PayPal calls.", 500);
        }

        var baseUrl = ResolveBaseUrl();
        var cacheKey = $"{baseUrl}|{_options.ClientId}";
        if (TokenCache.TryGetValue(cacheKey, out var cached)
            && cached.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(30))
        {
            return cached.AccessToken;
        }

        await TokenLock.WaitAsync(cancellationToken);
        try
        {
            if (TokenCache.TryGetValue(cacheKey, out cached)
                && cached.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(30))
            {
                return cached.AccessToken;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, Combine("/v1/oauth2/token"));
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.ParseAdd("application/json");
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildException(response.StatusCode, text);
            }

            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            var accessToken = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw new PaymentOperationException("PayPal token endpoint did not return an access token.", 502);
            }

            var expiresIn = 300;
            if (root.TryGetProperty("expires_in", out var expiresElement)
                && expiresElement.ValueKind == JsonValueKind.Number)
            {
                expiresIn = expiresElement.GetInt32();
            }

            TokenCache[cacheKey] = new CachedToken(accessToken,
                DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, expiresIn - 60)));
            return accessToken;
        }
        finally
        {
            TokenLock.Release();
        }
    }

    private static void InvalidateToken()
    {
        TokenCache.Clear();
    }

    private string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return _options.BaseUrl.TrimEnd('/');
        }
        if (string.IsNullOrWhiteSpace(_options.Environment))
        {
            throw new PaymentOperationException(
                "PayPal:BaseUrl or PayPal:Environment must be configured for PayPal calls.", 500);
        }

        return _options.Environment.Trim().ToLowerInvariant() switch
        {
            "sandbox" => "https://api-m.sandbox.paypal.com",
            "live" or "production" => "https://api-m.paypal.com",
            _ => throw new PaymentOperationException(
                $"Unsupported PayPal:Environment '{_options.Environment}'. Use 'sandbox' or 'live'.", 500)
        };
    }

    private string Combine(string path)
    {
        var baseUrl = ResolveBaseUrl();
        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }
        return baseUrl + path;
    }

    private static BillingAddressDto? MapBillingAddress(PayPalBillingAddress? address)
    {
        if (address == null) return null;
        return new BillingAddressDto
        {
            AddressLine1 = address.AddressLine1,
            AddressLine2 = address.AddressLine2,
            AdminArea1 = address.AdminArea1,
            AdminArea2 = address.AdminArea2,
            PostalCode = address.PostalCode,
            CountryCode = address.CountryCode
        };
    }

    private static PayPalAuthorizationInfo ParseAuthorization(JsonElement element)
    {
        return new PayPalAuthorizationInfo
        {
            Id = GetString(element, "id") ?? string.Empty,
            Status = GetString(element, "status") ?? string.Empty,
            ExpirationTime = GetDateTimeOffset(element, "expiration_time"),
            Amount = GetDecimal(element, "amount", "value"),
            Currency = GetString(element, "amount", "currency_code")
        };
    }

    private static PayPalTransactionInfo ParseTransaction(JsonElement info)
    {
        return new PayPalTransactionInfo
        {
            TransactionId = GetString(info, "transaction_id") ?? string.Empty,
            PayPalReferenceId = GetString(info, "paypal_reference_id"),
            PayPalReferenceIdType = GetString(info, "paypal_reference_id_type"),
            EventCode = GetString(info, "transaction_event_code"),
            Status = GetString(info, "transaction_status"),
            InitiationDate = GetDateTimeOffset(info, "transaction_initiation_date"),
            UpdatedDate = GetDateTimeOffset(info, "transaction_updated_date"),
            Amount = GetDecimal(info, "transaction_amount", "value"),
            Currency = GetString(info, "transaction_amount", "currency_code"),
            FeeAmount = GetDecimal(info, "fee_amount", "value"),
            FeeCurrency = GetString(info, "fee_amount", "currency_code"),
            InvoiceId = GetString(info, "invoice_id"),
            CustomField = GetString(info, "custom_field"),
            InstrumentType = GetString(info, "instrument_type"),
            InstrumentSubType = GetString(info, "instrument_sub_type")
        };
    }

    private static PayPalApiException BuildException(HttpStatusCode statusCode, string body)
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
            message = GetString(root, "message") ?? GetString(root, "error_description");
            debugId = GetString(root, "debug_id");
            if (root.TryGetProperty("details", out var details)
                && details.ValueKind == JsonValueKind.Array
                && details.GetArrayLength() > 0)
            {
                var first = details[0];
                issue = GetString(first, "issue");
                description = GetString(first, "description");
            }
        }
        catch (JsonException)
        {
            message = body;
        }

        return new PayPalApiException(
            statusCode,
            Redact(name) ?? statusCode.ToString(),
            Redact(message) ?? Redact(body) ?? statusCode.ToString(),
            Redact(issue),
            Redact(description),
            Redact(debugId));
    }

    private static string? Redact(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return Regex.Replace(value, @"\b\d{13,19}\b", "****");
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty(propertyName, out var property)) return null;
        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Number => property.GetRawText(),
            _ => null
        };
    }

    private static string? GetString(JsonElement element, string objectName, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty(objectName, out var nested)) return null;
        return GetString(nested, propertyName);
    }

    private static decimal? GetDecimal(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty(propertyName, out var property)) return null;
        return ParseDecimal(property);
    }

    private static decimal? GetDecimal(JsonElement element, string objectName, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty(objectName, out var nested)) return null;
        return GetDecimal(nested, propertyName);
    }

    private static decimal? ParseDecimal(JsonElement property)
    {
        if (property.ValueKind == JsonValueKind.Number)
        {
            return property.TryGetDecimal(out var numeric) ? numeric : null;
        }
        if (property.ValueKind == JsonValueKind.String
            && decimal.TryParse(property.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture,
                out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private static DateTimeOffset? GetDateTimeOffset(JsonElement element, string propertyName)
    {
        var text = GetString(element, propertyName);
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private sealed record CachedToken(string AccessToken, DateTimeOffset ExpiresAt);

    private class OrderRequest
    {
        [JsonPropertyName("intent")] public string Intent { get; set; } = "AUTHORIZE";
        [JsonPropertyName("purchase_units")] public List<PurchaseUnitRequest> PurchaseUnits { get; set; } = new();
        [JsonPropertyName("payment_source")] public PaymentSourceRequest? PaymentSource { get; set; }
    }

    private class PurchaseUnitRequest
    {
        [JsonPropertyName("amount")] public MoneyDto Amount { get; set; } = new();
        [JsonPropertyName("custom_id")] public string? CustomId { get; set; }
        [JsonPropertyName("invoice_id")] public string? InvoiceId { get; set; }
    }

    private class MoneyDto
    {
        [JsonPropertyName("currency_code")] public string CurrencyCode { get; set; } = string.Empty;
        [JsonPropertyName("value")] public string Value { get; set; } = string.Empty;
    }

    private class PaymentSourceRequest
    {
        [JsonPropertyName("card")] public CardRequest? Card { get; set; }
    }

    private class PaymentTokenSourceRequest
    {
        [JsonPropertyName("card")] public CardRequest? Card { get; set; }
    }

    private class PaymentTokenRequest
    {
        [JsonPropertyName("payment_source")] public PaymentTokenSourceRequest PaymentSource { get; set; } = new();
    }

    private class CardRequest
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("number")] public string? Number { get; set; }
        [JsonPropertyName("expiry")] public string? Expiry { get; set; }
        [JsonPropertyName("security_code")] public string? SecurityCode { get; set; }
        [JsonPropertyName("billing_address")] public BillingAddressDto? BillingAddress { get; set; }
        [JsonPropertyName("vault_id")] public string? VaultId { get; set; }
        [JsonPropertyName("stored_credential")] public StoredCredentialDto? StoredCredential { get; set; }
    }

    private class BillingAddressDto
    {
        [JsonPropertyName("address_line_1")] public string? AddressLine1 { get; set; }
        [JsonPropertyName("address_line_2")] public string? AddressLine2 { get; set; }
        [JsonPropertyName("admin_area_1")] public string? AdminArea1 { get; set; }
        [JsonPropertyName("admin_area_2")] public string? AdminArea2 { get; set; }
        [JsonPropertyName("postal_code")] public string? PostalCode { get; set; }
        [JsonPropertyName("country_code")] public string? CountryCode { get; set; }
    }

    private class StoredCredentialDto
    {
        [JsonPropertyName("payment_initiator")] public string PaymentInitiator { get; set; } = "CUSTOMER";
        [JsonPropertyName("payment_type")] public string PaymentType { get; set; } = "ONE_TIME";
        [JsonPropertyName("usage")] public string Usage { get; set; } = "SUBSEQUENT";
    }

    private class ReauthorizeRequest
    {
        [JsonPropertyName("amount")] public MoneyDto Amount { get; set; } = new();
    }

    private class CaptureRequest
    {
        [JsonPropertyName("amount")] public MoneyDto Amount { get; set; } = new();
        [JsonPropertyName("final_capture")] public bool FinalCapture { get; set; } = true;
    }

    private class RefundRequest
    {
        [JsonPropertyName("amount")] public MoneyDto Amount { get; set; } = new();
        [JsonPropertyName("custom_id")] public string? CustomId { get; set; }
        [JsonPropertyName("note_to_payer")] public string? NoteToPayer { get; set; }
    }
}
