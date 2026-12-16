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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.Infrastructure.PayPal;

public class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalSettings _settings;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(HttpClient httpClient, PayPalSettings settings)
    {
        _httpClient = httpClient;
        _settings = settings;
    }

    public async Task<PayPalCreateOrderResult> CreateAuthorizedOrderAsync(
        decimal amount,
        string currency,
        string customId,
        string invoiceId,
        PayPalCardDetails? card,
        string? vaultId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        object cardSource;
        if (!string.IsNullOrWhiteSpace(vaultId))
        {
            cardSource = new
            {
                Card = new
                {
                    VaultId = vaultId,
                    StoredCredential = new
                    {
                        PaymentInitiator = "CUSTOMER",
                        PaymentType = "ONE_TIME",
                        Usage = "SUBSEQUENT"
                    }
                }
            };
        }
        else if (card is not null)
        {
            cardSource = new { Card = BuildCardRequest(card) };
        }
        else
        {
            throw new PaymentValidationException("Card details or a vault token are required.");
        }

        var body = new
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new[]
            {
                new
                {
                    Amount = new
                    {
                        CurrencyCode = currency,
                        Value = PaymentHelpers.FormatMoney(amount)
                    },
                    CustomId = customId,
                    InvoiceId = invoiceId,
                    Description = $"eShopOnWeb order {customId}"
                }
            },
            PaymentSource = cardSource
        };

        using var document = await SendForJsonAsync(
            HttpMethod.Post,
            "/v2/checkout/orders",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        if (document is null)
        {
            throw new PaymentProviderException("PayPal returned an empty response when creating an order.");
        }

        return ParseOrder(document.RootElement);
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        string payPalOrderId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        using var document = await SendForJsonAsync(
            HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize",
            new Dictionary<string, object?>(),
            requestId,
            preferRepresentation: true,
            cancellationToken);

        if (document is null)
        {
            throw new PaymentProviderException("PayPal returned an empty response when authorizing an order.");
        }

        var order = ParseOrder(document.RootElement);
        if (order.Authorization is null)
        {
            throw new PaymentProviderException(
                $"PayPal order {payPalOrderId} did not return an authorization (status {order.Status}).",
                422);
        }

        return order.Authorization;
    }

    public async Task<PayPalCreateOrderResult?> GetOrderAsync(
        string payPalOrderId,
        CancellationToken cancellationToken = default)
    {
        using var document = await SendForJsonAsync(
            HttpMethod.Get,
            $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken);

        return document is null ? null : ParseOrder(document.RootElement);
    }

    public async Task<PayPalAuthorizationResult> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken = default)
    {
        using var document = await SendForJsonAsync(
            HttpMethod.Get,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken);

        if (document is null)
        {
            throw new PaymentProviderException("PayPal returned an empty authorization response.");
        }

        var authorization = ParseAuthorization(document.RootElement);
        if (string.IsNullOrWhiteSpace(authorization.Id))
        {
            authorization.Id = authorizationId;
        }
        return authorization;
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
            Amount = new
            {
                CurrencyCode = currency,
                Value = PaymentHelpers.FormatMoney(amount)
            }
        };

        using var document = await SendForJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        if (document is null)
        {
            throw new PaymentProviderException("PayPal returned an empty response when reauthorizing a payment.");
        }

        var authorization = ParseAuthorization(document.RootElement);
        if (string.IsNullOrWhiteSpace(authorization.Id))
        {
            authorization.Id = authorizationId;
        }
        return authorization;
    }

    public async Task<PayPalAuthorizationResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        using var document = await SendForJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        if (document is null)
        {
            return new PayPalAuthorizationResult
            {
                Id = authorizationId,
                Status = "VOIDED"
            };
        }

        var authorization = ParseAuthorization(document.RootElement);
        if (string.IsNullOrWhiteSpace(authorization.Id))
        {
            authorization.Id = authorizationId;
        }
        if (string.IsNullOrWhiteSpace(authorization.Status))
        {
            authorization.Status = "VOIDED";
        }
        return authorization;
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string customId,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new
        {
            Amount = new
            {
                CurrencyCode = currency,
                Value = PaymentHelpers.FormatMoney(amount)
            },
            FinalCapture = true,
            CustomId = customId,
            InvoiceId = invoiceId
        };

        using var document = await SendForJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        if (document is null)
        {
            throw new PaymentProviderException("PayPal returned an empty response when capturing a payment.");
        }

        return ParseCapture(document.RootElement);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string requestId,
        string customId,
        string? note,
        CancellationToken cancellationToken = default)
    {
        var body = new
        {
            Amount = new
            {
                CurrencyCode = currency,
                Value = PaymentHelpers.FormatMoney(amount)
            },
            CustomId = customId,
            NoteToPayer = string.IsNullOrWhiteSpace(note) ? null : note
        };

        using var document = await SendForJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        if (document is null)
        {
            throw new PaymentProviderException("PayPal returned an empty response when refunding a payment.");
        }

        return ParseRefund(document.RootElement);
    }

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        string merchantCustomerId,
        PayPalCardDetails card,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new
        {
            Customer = new
            {
                MerchantCustomerId = merchantCustomerId
            },
            PaymentSource = new
            {
                Card = BuildCardRequest(card)
            }
        };

        using var document = await SendForJsonAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            body,
            requestId,
            preferRepresentation: false,
            cancellationToken);

        if (document is null)
        {
            throw new PaymentProviderException("PayPal returned an empty response when saving a card.");
        }

        return ParsePaymentToken(document.RootElement);
    }

    public async Task DeletePaymentTokenAsync(
        string tokenId,
        CancellationToken cancellationToken = default)
    {
        using var document = await SendForJsonAsync(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken);
    }

    public async Task<PayPalTransactionSearchPage> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var startDate = Uri.EscapeDataString(from.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var endDate = Uri.EscapeDataString(to.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var path = $"/v1/reporting/transactions?start_date={startDate}&end_date={endDate}"
            + $"&fields=all&balance_affecting_records_only=N&page_size={pageSize}&page={page}";

        using var document = await SendForJsonAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            preferRepresentation: false,
            cancellationToken);

        if (document is null)
        {
            return new PayPalTransactionSearchPage { Page = page };
        }

        var root = document.RootElement;
        var result = new PayPalTransactionSearchPage
        {
            Page = GetInt(root, "page") ?? page,
            TotalItems = GetInt(root, "total_items") ?? 0,
            TotalPages = GetInt(root, "total_pages") ?? 0,
            StartDate = ParseDate(GetString(root, "start_date")),
            EndDate = ParseDate(GetString(root, "end_date")),
            LastRefreshedDateTime = ParseDate(GetString(root, "last_refreshed_datetime"))
        };

        if (root.TryGetProperty("transaction_details", out var details) && details.ValueKind == JsonValueKind.Array)
        {
            foreach (var detail in details.EnumerateArray())
            {
                if (!detail.TryGetProperty("transaction_info", out var info) || info.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var transaction = new PayPalTransaction
                {
                    TransactionId = GetString(info, "transaction_id"),
                    PayPalReferenceId = GetString(info, "paypal_reference_id"),
                    ReferenceIdType = GetString(info, "paypal_reference_id_type"),
                    EventCode = GetString(info, "transaction_event_code"),
                    Status = GetString(info, "transaction_status"),
                    InitiationDate = ParseDate(GetString(info, "transaction_initiation_date")),
                    UpdatedDate = ParseDate(GetString(info, "transaction_updated_date")),
                    InvoiceId = GetString(info, "invoice_id"),
                    CustomField = GetString(info, "custom_field"),
                    Subject = GetString(info, "transaction_subject"),
                    Note = GetString(info, "transaction_note"),
                    InstrumentType = GetString(info, "instrument_type")
                };

                if (info.TryGetProperty("transaction_amount", out var transactionAmount))
                {
                    var money = ParseMoney(transactionAmount);
                    transaction.Amount = money.Amount;
                    transaction.Currency = money.Currency;
                }

                if (info.TryGetProperty("fee_amount", out var feeAmount))
                {
                    var fee = ParseMoney(feeAmount);
                    transaction.FeeAmount = fee.Amount;
                    transaction.FeeCurrency = fee.Currency;
                }

                result.Transactions.Add(transaction);
            }
        }

        return result;
    }

    private async Task<JsonDocument?> SendForJsonAsync(
        HttpMethod method,
        string relativePath,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        var accessToken = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(method, BuildUrl(relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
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
            var json = JsonSerializer.Serialize(body, RequestJsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw BuildApiException((int)response.StatusCode, content);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            throw new PaymentProviderException("PayPal returned a response that was not valid JSON.", 502);
        }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _accessToken;
            }

            if (string.IsNullOrWhiteSpace(_settings.ClientId) || string.IsNullOrWhiteSpace(_settings.ClientSecret))
            {
                throw new PaymentProviderException("PayPal credentials are not configured (PayPal:ClientId / PayPal:ClientSecret).", 500);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/v1/oauth2/token"));
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ClientId}:{_settings.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildApiException((int)response.StatusCode, content);
            }

            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            var token = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new PaymentProviderException("PayPal token response did not contain an access token.", 502);
            }

            var expiresIn = GetInt(root, "expires_in") ?? 300;
            _accessToken = token;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, expiresIn - 60));
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private string BuildUrl(string relativePath)
    {
        var baseUrl = _settings.ResolveBaseUrl();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new PaymentProviderException("PayPal base URL could not be resolved.", 500);
        }
        return $"{baseUrl}{relativePath}";
    }

    private static object BuildCardRequest(PayPalCardDetails card)
    {
        if (card.BillingAddress is null)
        {
            return new
            {
                Name = card.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode
            };
        }

        return new
        {
            Name = card.Name,
            Number = card.Number,
            Expiry = card.Expiry,
            SecurityCode = card.SecurityCode,
            BillingAddress = new
            {
                AddressLine1 = card.BillingAddress.AddressLine1,
                AddressLine2 = card.BillingAddress.AddressLine2,
                AdminArea2 = card.BillingAddress.AdminArea2,
                AdminArea1 = card.BillingAddress.AdminArea1,
                PostalCode = card.BillingAddress.PostalCode,
                CountryCode = card.BillingAddress.CountryCode
            }
        };
    }

    private static PayPalApiException BuildApiException(int statusCode, string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return new PayPalApiException(statusCode, $"PayPal returned HTTP {statusCode}.");
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            var name = GetString(root, "name");
            var message = GetString(root, "message");
            var debugId = GetString(root, "debug_id");
            string? issue = null;
            string? description = null;

            if (root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                var issues = new List<string>();
                var descriptions = new List<string>();
                foreach (var detail in details.EnumerateArray())
                {
                    var detailIssue = GetString(detail, "issue");
                    var detailDescription = GetString(detail, "description");
                    if (!string.IsNullOrWhiteSpace(detailIssue))
                    {
                        issues.Add(detailIssue);
                    }
                    if (!string.IsNullOrWhiteSpace(detailDescription))
                    {
                        descriptions.Add(detailDescription);
                    }
                }
                issue = issues.Count > 0 ? string.Join(",", issues) : null;
                description = descriptions.Count > 0 ? string.Join("; ", descriptions) : null;
            }

            var text = message ?? description ?? $"PayPal returned HTTP {statusCode}.";
            return new PayPalApiException(statusCode, text, name, issue, debugId, description);
        }
        catch (JsonException)
        {
            return new PayPalApiException(statusCode, $"PayPal returned HTTP {statusCode}.");
        }
    }

    private static PayPalCreateOrderResult ParseOrder(JsonElement root)
    {
        var result = new PayPalCreateOrderResult
        {
            OrderId = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty
        };

        if (root.TryGetProperty("payment_source", out var paymentSource)
            && paymentSource.ValueKind == JsonValueKind.Object
            && paymentSource.TryGetProperty("card", out var card)
            && card.ValueKind == JsonValueKind.Object)
        {
            result.CardLast4 = GetString(card, "last_digits");
            result.CardBrand = GetString(card, "brand");
        }

        if (root.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
            {
                if (string.Equals(GetString(link, "rel"), "payer-action", StringComparison.OrdinalIgnoreCase))
                {
                    result.PayerActionRequired = true;
                }
            }
        }

        if (string.Equals(result.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            result.PayerActionRequired = true;
        }

        if (root.TryGetProperty("purchase_units", out var units)
            && units.ValueKind == JsonValueKind.Array
            && units.GetArrayLength() > 0)
        {
            var firstUnit = units[0];
            if (firstUnit.TryGetProperty("payments", out var payments) && payments.ValueKind == JsonValueKind.Object)
            {
                if (payments.TryGetProperty("authorizations", out var authorizations)
                    && authorizations.ValueKind == JsonValueKind.Array
                    && authorizations.GetArrayLength() > 0)
                {
                    result.Authorization = ParseAuthorization(authorizations[0]);
                }

                if (payments.TryGetProperty("captures", out var captures)
                    && captures.ValueKind == JsonValueKind.Array
                    && captures.GetArrayLength() > 0)
                {
                    result.Capture = ParseCapture(captures[0]);
                }
            }
        }

        return result;
    }

    private static PayPalAuthorizationResult ParseAuthorization(JsonElement root)
    {
        var result = new PayPalAuthorizationResult
        {
            Id = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            ExpiresAt = ParseDate(GetString(root, "expiration_time")),
            CreateTime = ParseDate(GetString(root, "create_time")),
            UpdateTime = ParseDate(GetString(root, "update_time"))
        };

        if (root.TryGetProperty("amount", out var amount))
        {
            var money = ParseMoney(amount);
            result.Amount = money.Amount ?? 0m;
            result.Currency = money.Currency ?? string.Empty;
        }

        return result;
    }

    private static PayPalCaptureResult ParseCapture(JsonElement root)
    {
        var result = new PayPalCaptureResult
        {
            Id = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            CreateTime = ParseDate(GetString(root, "create_time")),
            UpdateTime = ParseDate(GetString(root, "update_time"))
        };

        if (root.TryGetProperty("amount", out var amount))
        {
            var money = ParseMoney(amount);
            result.Amount = money.Amount ?? 0m;
            result.Currency = money.Currency ?? string.Empty;
        }

        if (root.TryGetProperty("seller_receivable_breakdown", out var breakdown)
            && breakdown.ValueKind == JsonValueKind.Object)
        {
            if (breakdown.TryGetProperty("paypal_fee", out var fee))
            {
                var money = ParseMoney(fee);
                result.PayPalFee = money.Amount;
                result.FeeCurrency = money.Currency;
            }

            if (breakdown.TryGetProperty("net_amount", out var net))
            {
                var money = ParseMoney(net);
                result.NetAmount = money.Amount;
                result.NetCurrency = money.Currency;
            }
        }

        return result;
    }

    private static PayPalRefundResult ParseRefund(JsonElement root)
    {
        var result = new PayPalRefundResult
        {
            Id = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            CreateTime = ParseDate(GetString(root, "create_time"))
        };

        if (root.TryGetProperty("amount", out var amount))
        {
            var money = ParseMoney(amount);
            result.Amount = money.Amount ?? 0m;
            result.Currency = money.Currency ?? string.Empty;
        }

        if (root.TryGetProperty("seller_payable_breakdown", out var breakdown)
            && breakdown.ValueKind == JsonValueKind.Object
            && breakdown.TryGetProperty("total_refunded_amount", out var totalRefunded))
        {
            var money = ParseMoney(totalRefunded);
            result.TotalRefundedAmount = money.Amount;
        }

        return result;
    }

    private static PayPalPaymentTokenResult ParsePaymentToken(JsonElement root)
    {
        var result = new PayPalPaymentTokenResult
        {
            Id = GetString(root, "id") ?? string.Empty
        };

        if (root.TryGetProperty("payment_source", out var paymentSource)
            && paymentSource.ValueKind == JsonValueKind.Object
            && paymentSource.TryGetProperty("card", out var card)
            && card.ValueKind == JsonValueKind.Object)
        {
            result.CardholderName = GetString(card, "name");
            result.Last4 = GetString(card, "last_digits");
            result.Brand = GetString(card, "brand");
            result.Expiry = GetString(card, "expiry");
        }

        return result;
    }

    private static (decimal? Amount, string? Currency) ParseMoney(JsonElement money)
    {
        if (money.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        var currency = GetString(money, "currency_code");
        var value = GetString(money, "value");
        if (value is not null && decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return (parsed, currency);
        }

        return (null, currency);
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
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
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

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
        {
            return number;
        }

        return null;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed;
        }

        return null;
    }
}
