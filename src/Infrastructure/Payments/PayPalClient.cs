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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly PayPalSettings _settings;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(IOptions<PayPalSettings> options)
    {
        _settings = options.Value;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
    }

    public Task<PayPalAuthorizationResult> AuthorizeWithCardAsync(
        PayPalCardDetails card,
        decimal amount,
        string currency,
        string customId,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var cardPayload = BuildCardPayload(card);
        var body = BuildOrderBody(amount, currency, customId, invoiceId, new Dictionary<string, object?>
        {
            ["card"] = cardPayload
        });

        return CreateAndAuthorizeOrderAsync(body, requestId, cancellationToken);
    }

    public Task<PayPalAuthorizationResult> AuthorizeWithVaultAsync(
        string vaultId,
        decimal amount,
        string currency,
        string customId,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = BuildOrderBody(amount, currency, customId, invoiceId, new Dictionary<string, object?>
        {
            ["card"] = new Dictionary<string, object?>
            {
                ["vault_id"] = vaultId
            }
        });

        return CreateAndAuthorizeOrderAsync(body, requestId, cancellationToken);
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string? invoiceId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = Money(amount, currency),
            ["final_capture"] = true
        };
        if (!string.IsNullOrWhiteSpace(invoiceId))
        {
            body["invoice_id"] = invoiceId;
        }

        using var document = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var root = document!.RootElement;
        var captureId = GetString(root, "id") ?? string.Empty;
        var status = GetString(root, "status") ?? string.Empty;
        var (capturedAmount, capturedCurrency) = ReadMoney(GetProperty(root, "amount"));
        if (capturedCurrency is null)
        {
            capturedCurrency = currency;
        }

        var breakdown = GetProperty(root, "seller_receivable_breakdown");
        var (grossAmount, _) = ReadMoney(GetProperty(breakdown, "gross_amount"));
        var (feeAmount, _) = ReadMoney(GetProperty(breakdown, "paypal_fee"));
        var (netAmount, _) = ReadMoney(GetProperty(breakdown, "net_amount"));
        if (grossAmount <= 0)
        {
            grossAmount = capturedAmount;
        }

        if (netAmount == 0 && grossAmount > 0)
        {
            netAmount = grossAmount - feeAmount;
        }

        return new PayPalCaptureResult
        {
            CaptureId = captureId,
            Status = status,
            CapturedAmount = grossAmount,
            PayPalFee = feeAmount,
            NetAmount = netAmount,
            Currency = capturedCurrency!
        };
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = Money(amount, currency)
        };

        using var document = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var root = document!.RootElement;
        var (authorizedAmount, authorizedCurrency) = ReadMoney(GetProperty(root, "amount"));
        return new PayPalAuthorizationResult
        {
            AuthorizationId = GetString(root, "id") ?? authorizationId,
            Status = GetString(root, "status") ?? string.Empty,
            ExpirationTime = ReadDateTimeOffset(GetString(root, "expiration_time")),
            CreateTime = ReadDateTimeOffset(GetString(root, "create_time")),
            Amount = authorizedAmount,
            Currency = authorizedCurrency ?? currency
        };
    }

    public async Task VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken)
    {
        await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            new Dictionary<string, object?>(),
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string? invoiceId,
        string? customId,
        string? note,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>();
        if (amount.HasValue)
        {
            body["amount"] = Money(amount.Value, currency);
        }

        if (!string.IsNullOrWhiteSpace(invoiceId))
        {
            body["invoice_id"] = invoiceId;
        }

        if (!string.IsNullOrWhiteSpace(customId))
        {
            body["custom_id"] = customId;
        }

        if (!string.IsNullOrWhiteSpace(note))
        {
            body["note_to_payer"] = note.Length > 255 ? note[..255] : note;
        }

        using var document = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var root = document!.RootElement;
        var (refundAmount, refundCurrency) = ReadMoney(GetProperty(root, "amount"));
        var breakdown = GetProperty(root, "seller_payable_breakdown");
        decimal? totalRefunded = null;
        if (breakdown.ValueKind == JsonValueKind.Object && breakdown.TryGetProperty("total_refunded_amount", out var totalElement))
        {
            var (total, _) = ReadMoney(totalElement);
            totalRefunded = total;
        }

        return new PayPalRefundResult
        {
            RefundId = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            Amount = refundAmount,
            Currency = refundCurrency ?? currency,
            TotalRefundedAmount = totalRefunded
        };
    }

    public async Task<PayPalSetupTokenResult> CreateSetupTokenAsync(
        PayPalCardDetails card,
        string customerId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["merchant_customer_id"] = customerId
            },
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = BuildCardPayload(card)
            }
        };

        using var document = await SendAsync(
            HttpMethod.Post,
            "/v3/vault/setup-tokens",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var root = document!.RootElement;
        var status = GetString(root, "status") ?? string.Empty;
        var cardElement = GetProperty(GetProperty(root, "payment_source"), "card");
        var result = new PayPalSetupTokenResult
        {
            SetupTokenId = GetString(root, "id") ?? string.Empty,
            Status = status,
            PayPalCustomerId = GetString(GetProperty(root, "customer"), "id"),
            Last4 = GetString(cardElement, "last_digits"),
            Brand = GetString(cardElement, "brand"),
            Expiry = GetString(cardElement, "expiry"),
            CardholderName = GetString(cardElement, "name")
        };
        result.PayerActionRequired = status.Equals("PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase)
            || HasLink(root, "payer-action");
        return result;
    }

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        string setupTokenId,
        string customerId,
        string requestId,
        CancellationToken cancellationToken)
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

        using var document = await SendAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            body,
            requestId,
            preferRepresentation: false,
            cancellationToken).ConfigureAwait(false);

        var root = document!.RootElement;
        var cardElement = GetProperty(GetProperty(root, "payment_source"), "card");
        return new PayPalPaymentTokenResult
        {
            TokenId = GetString(root, "id") ?? string.Empty,
            PayPalCustomerId = GetString(GetProperty(root, "customer"), "id"),
            Last4 = GetString(cardElement, "last_digits"),
            Brand = GetString(cardElement, "brand"),
            Expiry = GetString(cardElement, "expiry"),
            CardholderName = GetString(cardElement, "name")
        };
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        try
        {
            await SendAsync(
                HttpMethod.Delete,
                $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
                null,
                null,
                preferRepresentation: false,
                cancellationToken).ConfigureAwait(false);
        }
        catch (PaymentProviderException ex) when (ex.ProviderStatusCode == 404
            || (ex.ProviderStatusCode == 422 && ex.Issues.Any(i => i.Contains("NOT_FOUND", StringComparison.OrdinalIgnoreCase))))
        {
            // The token is already gone at PayPal; deleting it locally is still correct.
        }
    }

    public async Task<PayPalTransactionPage> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var start = Uri.EscapeDataString(from.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var end = Uri.EscapeDataString(to.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var path = $"/v1/reporting/transactions?start_date={start}&end_date={end}&fields=transaction_info&page_size={pageSize}&page={page}";

        using var document = await SendAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            preferRepresentation: false,
            cancellationToken).ConfigureAwait(false);

        var root = document!.RootElement;
        var result = new PayPalTransactionPage
        {
            TotalPages = GetInt(root, "total_pages"),
            TotalItems = GetInt(root, "total_items")
        };

        if (root.TryGetProperty("transaction_details", out var details) && details.ValueKind == JsonValueKind.Array)
        {
            foreach (var detail in details.EnumerateArray())
            {
                var info = GetProperty(detail, "transaction_info");
                if (info.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var (amount, currency) = ReadMoney(GetProperty(info, "transaction_amount"));
                decimal? fee = null;
                if (info.TryGetProperty("fee_amount", out var feeElement))
                {
                    var (feeValue, _) = ReadMoney(feeElement);
                    fee = feeValue;
                }

                result.Transactions.Add(new PayPalTransaction
                {
                    TransactionId = GetString(info, "transaction_id") ?? string.Empty,
                    PayPalReferenceId = GetString(info, "paypal_reference_id"),
                    ReferenceIdType = GetString(info, "paypal_reference_id_type"),
                    EventCode = GetString(info, "transaction_event_code"),
                    Status = GetString(info, "transaction_status"),
                    Amount = amount,
                    FeeAmount = fee,
                    Currency = currency ?? string.Empty,
                    InitiationDate = ReadDateTimeOffset(GetString(info, "transaction_initiation_date")),
                    InvoiceId = GetString(info, "invoice_id"),
                    CustomField = GetString(info, "custom_field"),
                    Subject = GetString(info, "transaction_subject"),
                    InstrumentType = GetString(info, "instrument_type")
                });
            }
        }

        return result;
    }

    private async Task<PayPalAuthorizationResult> CreateAndAuthorizeOrderAsync(
        Dictionary<string, object?> body,
        string requestId,
        CancellationToken cancellationToken)
    {
        using var document = await SendAsync(
            HttpMethod.Post,
            "/v2/checkout/orders",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var root = document!.RootElement;
        var orderId = GetString(root, "id") ?? string.Empty;
        var orderStatus = GetString(root, "status") ?? string.Empty;
        var cardElement = GetProperty(GetProperty(root, "payment_source"), "card");
        var result = new PayPalAuthorizationResult
        {
            PayPalOrderId = orderId,
            Status = orderStatus,
            CardLast4 = GetString(cardElement, "last_digits"),
            CardBrand = GetString(cardElement, "brand"),
            PayerActionRequired = orderStatus.Equals("PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase)
                || HasLink(root, "payer-action")
        };

        if (root.TryGetProperty("purchase_units", out var units) && units.ValueKind == JsonValueKind.Array)
        {
            foreach (var unit in units.EnumerateArray())
            {
                var authorizations = GetProperty(GetProperty(unit, "payments"), "authorizations");
                if (authorizations.ValueKind != JsonValueKind.Array || authorizations.GetArrayLength() == 0)
                {
                    continue;
                }

                var auth = authorizations[0];
                var (amount, currency) = ReadMoney(GetProperty(auth, "amount"));
                result.AuthorizationId = GetString(auth, "id") ?? string.Empty;
                result.Status = GetString(auth, "status") ?? orderStatus;
                result.Amount = amount;
                result.Currency = currency ?? string.Empty;
                result.ExpirationTime = ReadDateTimeOffset(GetString(auth, "expiration_time"));
                result.CreateTime = ReadDateTimeOffset(GetString(auth, "create_time"));
                break;
            }
        }

        if (string.IsNullOrEmpty(result.AuthorizationId) && string.IsNullOrEmpty(result.Currency))
        {
            var (amount, currency) = ReadMoney(GetProperty(FirstPurchaseUnit(root), "amount"));
            result.Amount = amount;
            result.Currency = currency ?? string.Empty;
        }

        return result;
    }

    private static Dictionary<string, object?> BuildOrderBody(
        decimal amount,
        string currency,
        string customId,
        string invoiceId,
        Dictionary<string, object?> paymentSource)
    {
        return new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["reference_id"] = "default",
                    ["amount"] = Money(amount, currency),
                    ["custom_id"] = customId,
                    ["invoice_id"] = invoiceId
                }
            },
            ["payment_source"] = paymentSource
        };
    }

    private static Dictionary<string, object?> BuildCardPayload(PayPalCardDetails card)
    {
        var payload = new Dictionary<string, object?>
        {
            ["name"] = card.Name,
            ["number"] = card.Number,
            ["expiry"] = card.Expiry,
            ["security_code"] = card.SecurityCode
        };

        var address = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(card.AddressLine1))
        {
            address["address_line_1"] = card.AddressLine1;
        }

        if (!string.IsNullOrWhiteSpace(card.AddressLine2))
        {
            address["address_line_2"] = card.AddressLine2;
        }

        if (!string.IsNullOrWhiteSpace(card.City))
        {
            address["admin_area_2"] = card.City;
        }

        if (!string.IsNullOrWhiteSpace(card.State))
        {
            address["admin_area_1"] = card.State;
        }

        if (!string.IsNullOrWhiteSpace(card.PostalCode))
        {
            address["postal_code"] = card.PostalCode;
        }

        address["country_code"] = string.IsNullOrWhiteSpace(card.CountryCode) ? "US" : card.CountryCode;
        payload["billing_address"] = address;
        return payload;
    }

    private async Task<JsonDocument?> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        var baseUrl = ResolveBaseUrl();
        var attempt = 0;

        while (true)
        {
            attempt++;
            var token = await GetAccessTokenAsync(baseUrl, forceRefresh: attempt > 1, cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, baseUrl + path);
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

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 1)
            {
                continue;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildProviderException(method, path, response.StatusCode, content);
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            return JsonDocument.Parse(content);
        }
    }

    private async Task<string> GetAccessTokenAsync(string baseUrl, bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && !string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _accessTokenExpiresAt.AddSeconds(-60))
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && !string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _accessTokenExpiresAt.AddSeconds(-60))
            {
                return _accessToken;
            }

            if (string.IsNullOrWhiteSpace(_settings.ClientId) || string.IsNullOrWhiteSpace(_settings.ClientSecret))
            {
                throw new InvalidOperationException(
                    "PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret (for example from PAYPAL_CLIENT_ID and PAYPAL_CLIENT_SECRET).");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1/oauth2/token");
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ClientId}:{_settings.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildProviderException(HttpMethod.Post, "/v1/oauth2/token", response.StatusCode, content);
            }

            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            var token = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new PaymentProviderException("PayPal token endpoint returned no access_token.", 502);
            }

            var expiresIn = GetInt(root, "expires_in") ?? 3600;
            _accessToken = token;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            return _settings.BaseUrl.TrimEnd('/');
        }

        var environment = (_settings.Environment ?? string.Empty).Trim().ToLowerInvariant();
        return environment switch
        {
            "sandbox" => "https://api-m.sandbox.paypal.com",
            "live" or "production" => "https://api-m.paypal.com",
            _ => throw new InvalidOperationException(
                "PayPal:BaseUrl is not set and PayPal:Environment must be 'sandbox' or 'live'.")
        };
    }

    private static PaymentProviderException BuildProviderException(
        HttpMethod method,
        string path,
        HttpStatusCode statusCode,
        string content)
    {
        string? name = null;
        string? message = null;
        string? debugId = null;
        var issues = new List<string>();

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            name = GetString(root, "name");
            message = GetString(root, "message");
            debugId = GetString(root, "debug_id");
            if (root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in details.EnumerateArray())
                {
                    var issue = GetString(detail, "issue");
                    var description = GetString(detail, "description");
                    if (!string.IsNullOrWhiteSpace(issue))
                    {
                        issues.Add(issue);
                    }

                    if (!string.IsNullOrWhiteSpace(description))
                    {
                        issues.Add(description);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Keep the generic message below; never echo arbitrary provider content that could contain sensitive data.
        }

        var statusNumber = (int)statusCode;
        var mappedStatus = statusNumber is 400 or 422 ? 422 : 502;
        var summary = string.Join("; ", issues.Distinct());
        var text = $"PayPal request {method} {path} failed with HTTP {statusNumber}";
        if (!string.IsNullOrWhiteSpace(name))
        {
            text += $" ({name})";
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            text += $": {message}";
        }

        if (!string.IsNullOrWhiteSpace(summary))
        {
            text += $" [{summary}]";
        }

        if (!string.IsNullOrWhiteSpace(debugId))
        {
            text += $" debug_id={debugId}";
        }

        return new PaymentProviderException(text, mappedStatus, name, issues, statusNumber);
    }

    private static Dictionary<string, object?> Money(decimal amount, string currency)
    {
        return new Dictionary<string, object?>
        {
            ["currency_code"] = currency,
            ["value"] = amount.ToString("0.00", CultureInfo.InvariantCulture)
        };
    }

    private static JsonElement FirstPurchaseUnit(JsonElement root)
    {
        if (root.TryGetProperty("purchase_units", out var units) && units.ValueKind == JsonValueKind.Array && units.GetArrayLength() > 0)
        {
            return units[0];
        }

        return default;
    }

    private static JsonElement GetProperty(JsonElement element, string property)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value))
        {
            return value;
        }

        return default;
    }

    private static string? GetString(JsonElement element, string property)
    {
        var value = GetProperty(element, property);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static int? GetInt(JsonElement element, string property)
    {
        var value = GetProperty(element, property);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result))
        {
            return result;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static (decimal Amount, string? Currency) ReadMoney(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return (0m, null);
        }

        var currency = GetString(element, "currency_code");
        var value = GetProperty(element, "value");
        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return (parsed, currency);
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
        {
            return (number, currency);
        }

        return (0m, currency);
    }

    private static DateTimeOffset? ReadDateTimeOffset(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static bool HasLink(JsonElement root, string rel)
    {
        if (!root.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var link in links.EnumerateArray())
        {
            if (string.Equals(GetString(link, "rel"), rel, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
