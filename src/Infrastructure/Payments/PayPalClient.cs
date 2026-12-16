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
using Microsoft.eShopWeb.ApplicationCore.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient
{
    public const string HttpClientName = "PayPal";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly PayPalHttpClientProvider _httpClientProvider;
    private readonly PayPalAccessTokenProvider _tokenProvider;
    private readonly IOptions<PayPalOptions> _options;
    private readonly ILogger<PayPalClient> _logger;

    public PayPalClient(
        PayPalHttpClientProvider httpClientProvider,
        PayPalAccessTokenProvider tokenProvider,
        IOptions<PayPalOptions> options,
        ILogger<PayPalClient> logger)
    {
        _httpClientProvider = httpClientProvider;
        _tokenProvider = tokenProvider;
        _options = options;
        _logger = logger;
    }

    public async Task<PayPalCreateOrderResult> CreateOrderAsync(
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new
        {
            intent = "AUTHORIZE",
            purchase_units = new[]
            {
                new
                {
                    reference_id = "default",
                    description = $"eShop order {customId}",
                    custom_id = customId,
                    invoice_id = invoiceId,
                    amount = new
                    {
                        currency_code = currency,
                        value = Money.Format(amount, currency)
                    }
                }
            }
        };

        var json = await SendAsync(HttpMethod.Post, "/v2/checkout/orders", body, requestId, cancellationToken);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var id = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PayPalApiException(502, "INVALID_ORDER_RESPONSE", "PayPal did not return an order id.");
        }

        var status = GetString(root, "status") ?? "CREATED";
        return new PayPalCreateOrderResult
        {
            Id = id,
            Status = status,
            PayerActionRequired = status == "PAYER_ACTION_REQUIRED" || HasPayerActionLink(root)
        };
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        string paypalOrderId,
        PayPalCardDetails? card,
        string? vaultId,
        string requestId,
        CancellationToken cancellationToken)
    {
        object body;
        if (!string.IsNullOrWhiteSpace(vaultId))
        {
            body = new
            {
                payment_source = new
                {
                    card = new
                    {
                        vault_id = vaultId
                    }
                }
            };
        }
        else
        {
            if (card is null)
            {
                throw new ArgumentNullException(nameof(card));
            }

            body = new
            {
                payment_source = new
                {
                    card = new
                    {
                        name = card.Name,
                        number = card.Number,
                        expiry = card.Expiry,
                        security_code = card.SecurityCode,
                        billing_address = new
                        {
                            address_line_1 = card.BillingAddress.AddressLine1,
                            address_line_2 = card.BillingAddress.AddressLine2,
                            admin_area_2 = card.BillingAddress.AdminArea2,
                            admin_area_1 = card.BillingAddress.AdminArea1,
                            postal_code = card.BillingAddress.PostalCode,
                            country_code = card.BillingAddress.CountryCode
                        }
                    }
                }
            };
        }

        var path = $"/v2/checkout/orders/{Uri.EscapeDataString(paypalOrderId)}/authorize";
        var json = await SendAsync(HttpMethod.Post, path, body, requestId, cancellationToken);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var orderStatus = GetString(root, "status") ?? string.Empty;
        var result = new PayPalAuthorizationResult
        {
            OrderId = GetString(root, "id") ?? paypalOrderId,
            OrderStatus = orderStatus,
            PayerActionRequired = orderStatus == "PAYER_ACTION_REQUIRED" || HasPayerActionLink(root)
        };

        if (root.TryGetProperty("payment_source", out var paymentSource)
            && paymentSource.TryGetProperty("card", out var cardResponse))
        {
            result.CardBrand = GetString(cardResponse, "brand");
            result.CardLast4 = GetString(cardResponse, "last_digits");
        }

        if (TryGetFirstAuthorization(root, out var authorization))
        {
            result.AuthorizationId = GetString(authorization, "id") ?? string.Empty;
            result.AuthorizationStatus = GetString(authorization, "status") ?? string.Empty;
            result.ExpirationTime = GetDate(authorization, "expiration_time");
            result.Amount = GetMoneyValue(authorization, "amount");
            result.Currency = GetMoneyCurrency(authorization, "amount") ?? _options.Value.Currency;
            if (result.AuthorizationStatus == "PAYER_ACTION_REQUIRED")
            {
                result.PayerActionRequired = true;
            }
        }

        return result;
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new
        {
            amount = new
            {
                currency_code = currency,
                value = Money.Format(amount, currency)
            },
            final_capture = true,
            invoice_id = invoiceId,
            custom_id = customId
        };

        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture";
        var json = await SendAsync(HttpMethod.Post, path, body, requestId, cancellationToken);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var result = new PayPalCaptureResult
        {
            Id = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            Amount = GetMoneyValue(root, "amount"),
            Currency = GetMoneyCurrency(root, "amount") ?? currency,
            CreateTime = GetDate(root, "create_time")
        };

        if (root.TryGetProperty("seller_receivable_breakdown", out var breakdown))
        {
            var gross = GetMoneyValue(breakdown, "gross_amount");
            if (gross != 0m)
            {
                result.Amount = gross;
            }

            if (breakdown.TryGetProperty("paypal_fee", out var fee))
            {
                result.Fee = ParseMoneyElement(fee);
            }

            if (breakdown.TryGetProperty("net_amount", out var net))
            {
                result.Net = ParseMoneyElement(net);
            }
        }

        return result;
    }

    public async Task<PayPalReauthorizeResult> ReauthorizeAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new
        {
            amount = new
            {
                currency_code = currency,
                value = Money.Format(amount, currency)
            }
        };

        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize";
        var json = await SendAsync(HttpMethod.Post, path, body, requestId, cancellationToken);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        return new PayPalReauthorizeResult
        {
            AuthorizationId = GetString(root, "id") ?? authorizationId,
            Status = GetString(root, "status") ?? string.Empty,
            ExpirationTime = GetDate(root, "expiration_time"),
            Amount = root.TryGetProperty("amount", out _) ? GetMoneyValue(root, "amount") : null,
            Currency = GetMoneyCurrency(root, "amount") ?? currency
        };
    }

    public async Task<PayPalVoidResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var path = $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void";
        var json = await SendAsync(HttpMethod.Post, path, null, requestId, cancellationToken);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new PayPalVoidResult { AuthorizationId = authorizationId, Status = "VOIDED" };
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return new PayPalVoidResult
        {
            AuthorizationId = GetString(root, "id") ?? authorizationId,
            Status = GetString(root, "status") ?? "VOIDED"
        };
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string requestId,
        string customId,
        string invoiceId,
        string? note,
        CancellationToken cancellationToken)
    {
        var body = new
        {
            amount = new
            {
                currency_code = currency,
                value = Money.Format(amount, currency)
            },
            custom_id = customId,
            invoice_id = invoiceId,
            note_to_payer = note
        };

        var path = $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund";
        var json = await SendAsync(HttpMethod.Post, path, body, requestId, cancellationToken);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var result = new PayPalRefundResult
        {
            Id = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            Amount = GetMoneyValue(root, "amount"),
            Currency = GetMoneyCurrency(root, "amount") ?? currency,
            CreateTime = GetDate(root, "create_time")
        };

        if (root.TryGetProperty("seller_payable_breakdown", out var breakdown)
            && breakdown.TryGetProperty("total_refunded_amount", out var total))
        {
            result.TotalRefunded = ParseMoneyElement(total);
        }

        return result;
    }

    public async Task<PayPalVaultTokenResult> CreatePaymentTokenAsync(
        PayPalCardDetails card,
        string merchantCustomerId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new
        {
            customer = new
            {
                merchant_customer_id = merchantCustomerId
            },
            payment_source = new
            {
                card = new
                {
                    name = card.Name,
                    number = card.Number,
                    expiry = card.Expiry,
                    security_code = card.SecurityCode,
                    billing_address = new
                    {
                        address_line_1 = card.BillingAddress.AddressLine1,
                        address_line_2 = card.BillingAddress.AddressLine2,
                        admin_area_2 = card.BillingAddress.AdminArea2,
                        admin_area_1 = card.BillingAddress.AdminArea1,
                        postal_code = card.BillingAddress.PostalCode,
                        country_code = card.BillingAddress.CountryCode
                    }
                }
            }
        };

        var json = await SendAsync(HttpMethod.Post, "/v3/vault/payment-tokens", body, requestId, cancellationToken);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var result = new PayPalVaultTokenResult
        {
            Id = GetString(root, "id") ?? string.Empty,
            Expiry = card.Expiry,
            CardholderName = card.Name
        };

        if (root.TryGetProperty("payment_source", out var paymentSource)
            && paymentSource.TryGetProperty("card", out var cardResponse))
        {
            result.Brand = GetString(cardResponse, "brand") ?? string.Empty;
            result.Last4 = GetString(cardResponse, "last_digits") ?? string.Empty;
            result.Expiry = GetString(cardResponse, "expiry") ?? card.Expiry;
            result.CardholderName = GetString(cardResponse, "name") ?? card.Name;
        }

        if (string.IsNullOrWhiteSpace(result.Last4) && card.Number.Length >= 4)
        {
            result.Last4 = card.Number[^4..];
        }

        return result;
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        var path = $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}";
        await SendAsync(HttpMethod.Delete, path, null, null, cancellationToken);
    }

    public async Task<PayPalTransactionSearchResult> SearchTransactionsAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = new List<string>
        {
            $"start_date={Uri.EscapeDataString(FormatDate(start))}",
            $"end_date={Uri.EscapeDataString(FormatDate(end))}",
            $"page={page}",
            $"page_size={pageSize}",
            "fields=transaction_info"
        };

        var json = await SendAsync(HttpMethod.Get, $"/v1/reporting/transactions?{string.Join("&", query)}", null, null, cancellationToken);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var result = new PayPalTransactionSearchResult
        {
            TotalItems = GetInt(root, "total_items"),
            TotalPages = GetInt(root, "total_pages")
        };

        if (root.TryGetProperty("transaction_details", out var details) && details.ValueKind == JsonValueKind.Array)
        {
            foreach (var detail in details.EnumerateArray())
            {
                if (!detail.TryGetProperty("transaction_info", out var info))
                {
                    continue;
                }

                result.Transactions.Add(new PayPalTransaction
                {
                    TransactionId = GetString(info, "transaction_id") ?? string.Empty,
                    ReferenceId = GetString(info, "paypal_reference_id"),
                    ReferenceIdType = GetString(info, "paypal_reference_id_type"),
                    EventCode = GetString(info, "transaction_event_code"),
                    Status = GetString(info, "transaction_status"),
                    Amount = GetMoneyValue(info, "transaction_amount"),
                    Currency = GetMoneyCurrency(info, "transaction_amount") ?? string.Empty,
                    Fee = info.TryGetProperty("fee_amount", out var fee) ? ParseMoneyElement(fee) : null,
                    InitiationDate = GetDate(info, "transaction_initiation_date"),
                    InvoiceId = GetString(info, "invoice_id"),
                    CustomField = GetString(info, "custom_field"),
                    TransactionNote = GetString(info, "transaction_note"),
                    InstrumentType = GetString(info, "instrument_type"),
                    InstrumentSubType = GetString(info, "instrument_sub_type")
                });
            }
        }

        return result;
    }

    private async Task<string> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        CancellationToken cancellationToken)
    {
        var options = _options.Value;
        var baseUrl = options.ResolveBaseUrl();
        var url = $"{baseUrl}{path}";
        var payload = body is null ? null : JsonSerializer.Serialize(body, JsonOptions);
        var client = _httpClientProvider.Client;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await _tokenProvider.GetAccessTokenAsync(forceRefresh: attempt > 0, cancellationToken);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
            if (!string.IsNullOrWhiteSpace(requestId))
            {
                request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
            }

            if (payload is not null)
            {
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            }

            using var response = await client.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var error = BuildError(response.StatusCode, responseBody);
                _logger.LogError(
                    "PayPal request {Method} {Path} failed with status {StatusCode}, error {ErrorName}, debug_id {DebugId}",
                    method,
                    path,
                    (int)response.StatusCode,
                    error.ErrorName,
                    error.DebugId);
                throw error;
            }

            return responseBody;
        }

        throw new PayPalApiException(401, "AUTHENTICATION_FAILURE", "PayPal authentication failed.");
    }

    public static PayPalApiException BuildError(HttpStatusCode statusCode, string body)
    {
        var name = "PAYPAL_ERROR";
        var message = $"PayPal request failed with status {(int)statusCode}.";
        string? debugId = null;
        var issues = new List<string>();

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            name = GetString(root, "name") ?? name;
            message = GetString(root, "message") ?? message;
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
                    else if (!string.IsNullOrWhiteSpace(description))
                    {
                        issues.Add(description);
                    }
                }
            }
        }
        catch (JsonException)
        {
            if (!string.IsNullOrWhiteSpace(body))
            {
                message = body.Length > 500 ? body[..500] : body;
            }
        }

        return new PayPalApiException((int)statusCode, name, message, debugId, issues);
    }

    private static bool TryGetFirstAuthorization(JsonElement root, out JsonElement authorization)
    {
        authorization = default;
        if (!root.TryGetProperty("purchase_units", out var purchaseUnits) || purchaseUnits.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var unit in purchaseUnits.EnumerateArray())
        {
            if (unit.TryGetProperty("payments", out var payments)
                && payments.TryGetProperty("authorizations", out var authorizations)
                && authorizations.ValueKind == JsonValueKind.Array
                && authorizations.GetArrayLength() > 0)
            {
                authorization = authorizations[0];
                return true;
            }
        }

        return false;
    }

    private static bool HasPayerActionLink(JsonElement root)
    {
        if (!root.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var link in links.EnumerateArray())
        {
            if (string.Equals(GetString(link, "rel"), "payer-action", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static decimal ParseMoneyElement(JsonElement money)
    {
        if (money.ValueKind != JsonValueKind.Object)
        {
            return 0m;
        }

        return Money.Parse(GetString(money, "value"));
    }

    private static decimal GetMoneyValue(JsonElement parent, string propertyName)
    {
        return parent.TryGetProperty(propertyName, out var money) ? ParseMoneyElement(money) : 0m;
    }

    private static string? GetMoneyCurrency(JsonElement parent, string propertyName)
    {
        if (parent.TryGetProperty(propertyName, out var money)
            && money.TryGetProperty("currency_code", out var currency)
            && currency.ValueKind == JsonValueKind.String)
        {
            return currency.GetString();
        }

        return null;
    }

    private static string FormatDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    public static string? GetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    public static int? GetInt(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static DateTimeOffset? GetDate(JsonElement element, string propertyName)
    {
        var value = GetString(element, propertyName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }
}
