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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(HttpClient httpClient, IOptions<PayPalOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    private string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return _options.BaseUrl.TrimEnd('/');
        }

        var environment = (_options.Environment ?? string.Empty).Trim();
        if (string.Equals(environment, "live", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(environment, "production", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.paypal.com";
        }

        if (string.Equals(environment, "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.sandbox.paypal.com";
        }

        throw new PayPalApiException("PayPal:Environment must be 'sandbox' or 'live' when PayPal:BaseUrl is not configured.");
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (_accessToken != null && DateTimeOffset.UtcNow < _tokenExpiresAt.AddSeconds(-60))
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (_accessToken != null && DateTimeOffset.UtcNow < _tokenExpiresAt.AddSeconds(-60))
            {
                return _accessToken;
            }

            if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
            {
                throw new PayPalApiException("PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{GetBaseUrl()}/v1/oauth2/token");
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw CreateApiException(response.StatusCode, body);
            }

            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            _accessToken = GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(_accessToken))
            {
                throw new PayPalApiException("PayPal token response did not include an access token.");
            }

            var expiresIn = root.TryGetProperty("expires_in", out var expiresElement) && expiresElement.ValueKind == JsonValueKind.Number
                ? expiresElement.GetInt32()
                : 32400;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
            return _accessToken!;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> SendAsync(HttpMethod method, string path,
        object? body, string? idempotencyKey, CancellationToken cancellationToken, bool preferRepresentation = true)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(method, $"{GetBaseUrl()}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation("PayPal-Request-Id", idempotencyKey);
        }

        if (preferRepresentation)
        {
            request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
        }

        if (body != null)
        {
            var json = JsonSerializer.Serialize(body);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw CreateApiException(response.StatusCode, responseBody);
        }

        return (response.StatusCode, responseBody);
    }

    public async Task<PayPalAuthorizationResult> AuthorizeAsync(PayPalAuthorizeRequest request, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var purchaseUnit = new Dictionary<string, object?>
        {
            ["reference_id"] = request.ReferenceId,
            ["custom_id"] = request.CustomId,
            ["invoice_id"] = request.InvoiceId,
            ["description"] = $"eShopOnWeb order {request.ReferenceId}",
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = request.Currency,
                ["value"] = FormatAmount(request.Amount)
            }
        };

        Dictionary<string, object?> cardSource;
        if (!string.IsNullOrWhiteSpace(request.VaultId))
        {
            cardSource = new Dictionary<string, object?>
            {
                ["vault_id"] = request.VaultId
            };
        }
        else
        {
            var card = request.Card ?? throw new PaymentOperationException("Card details are required.", 400);
            cardSource = new Dictionary<string, object?>
            {
                ["name"] = card.Name,
                ["number"] = card.Number,
                ["expiry"] = card.Expiry,
                ["security_code"] = card.SecurityCode
            };
            if (card.BillingAddress != null)
            {
                cardSource["billing_address"] = BuildAddress(card.BillingAddress);
            }
        }

        var body = new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new[] { purchaseUnit },
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = cardSource
            }
        };

        var (_, responseBody) = await SendAsync(HttpMethod.Post, "/v2/checkout/orders", body, idempotencyKey, cancellationToken);
        using var document = JsonDocument.Parse(responseBody);
        var root = document.RootElement;
        var orderStatus = GetString(root, "status") ?? string.Empty;
        var orderId = GetString(root, "id") ?? string.Empty;

        if (IsPayerActionRequired(root, orderStatus))
        {
            throw new PayPalApiException("PayPal requires the shopper to approve this card payment in a browser.", 422, "PAYER_ACTION_REQUIRED")
            {
                RequiresPayerAction = true
            };
        }

        if (!root.TryGetProperty("purchase_units", out var purchaseUnits) || purchaseUnits.ValueKind != JsonValueKind.Array ||
            purchaseUnits.GetArrayLength() == 0)
        {
            throw new PayPalApiException("PayPal did not return a purchase unit for the order.");
        }

        var firstUnit = purchaseUnits[0];
        if (!firstUnit.TryGetProperty("payments", out var payments) ||
            !payments.TryGetProperty("authorizations", out var authorizations) ||
            authorizations.ValueKind != JsonValueKind.Array || authorizations.GetArrayLength() == 0)
        {
            throw new PayPalApiException($"PayPal did not authorize the order (order status: {orderStatus}).");
        }

        var authorization = authorizations[0];
        var authId = GetString(authorization, "id") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(authId))
        {
            throw new PayPalApiException("PayPal authorization response did not include an authorization id.");
        }

        var authStatus = GetString(authorization, "status") ?? string.Empty;
        var amount = GetMoneyValue(authorization, "amount");
        var currency = GetMoneyCurrency(authorization, "amount") ?? request.Currency;
        var expiresAt = GetDateTimeOffset(authorization, "expiration_time");

        return new PayPalAuthorizationResult(orderId, orderStatus, authId, authStatus,
            amount > 0 ? amount : request.Amount, currency, expiresAt);
    }

    public async Task<PayPalAuthorizationDetails> GetAuthorizationAsync(string authorizationId,
        CancellationToken cancellationToken = default)
    {
        var (_, responseBody) = await SendAsync(HttpMethod.Get,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}", null, null, cancellationToken, false);
        using var document = JsonDocument.Parse(responseBody);
        var root = document.RootElement;
        var id = GetString(root, "id") ?? authorizationId;
        var status = GetString(root, "status") ?? string.Empty;
        var amount = GetMoneyValue(root, "amount");
        var currency = GetMoneyCurrency(root, "amount") ?? string.Empty;
        var expiresAt = GetDateTimeOffset(root, "expiration_time");
        return new PayPalAuthorizationDetails(id, status, amount, currency, expiresAt);
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(string authorizationId, decimal amount,
        string currency, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            }
        };

        var (_, responseBody) = await SendAsync(HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize", body, idempotencyKey, cancellationToken);
        using var document = JsonDocument.Parse(responseBody);
        var root = document.RootElement;
        var newId = GetString(root, "id") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(newId))
        {
            throw new PayPalApiException("PayPal reauthorization response did not include an authorization id.");
        }

        var status = GetString(root, "status") ?? string.Empty;
        var returnedAmount = GetMoneyValue(root, "amount");
        var returnedCurrency = GetMoneyCurrency(root, "amount") ?? currency;
        var expiresAt = GetDateTimeOffset(root, "expiration_time");

        return new PayPalAuthorizationResult(string.Empty, string.Empty, newId, status,
            returnedAmount > 0 ? returnedAmount : amount, returnedCurrency, expiresAt);
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, decimal amount,
        string currency, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            },
            ["final_capture"] = true
        };

        var (_, responseBody) = await SendAsync(HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture", body, idempotencyKey, cancellationToken);
        using var document = JsonDocument.Parse(responseBody);
        var root = document.RootElement;
        var captureId = GetString(root, "id") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(captureId))
        {
            throw new PayPalApiException("PayPal capture response did not include a capture id.");
        }

        var status = GetString(root, "status") ?? string.Empty;
        var capturedAmount = GetMoneyValue(root, "amount");
        var returnedCurrency = GetMoneyCurrency(root, "amount") ?? currency;
        var fee = 0m;
        var net = 0m;
        if (root.TryGetProperty("seller_receivable_breakdown", out var breakdown) && breakdown.ValueKind == JsonValueKind.Object)
        {
            fee = GetMoneyValue(breakdown, "paypal_fee");
            net = GetMoneyValue(breakdown, "net_amount");
            var gross = GetMoneyValue(breakdown, "gross_amount");
            if (capturedAmount <= 0 && gross > 0)
            {
                capturedAmount = gross;
            }
        }

        var capturedAt = GetDateTimeOffset(root, "create_time");
        return new PayPalCaptureResult(captureId, status,
            capturedAmount > 0 ? capturedAmount : amount, fee, net, returnedCurrency, capturedAt);
    }

    public async Task VoidAuthorizationAsync(string authorizationId, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await SendAsync(HttpMethod.Post,
                $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
                new Dictionary<string, object?>(), idempotencyKey, cancellationToken, false);
        }
        catch (PayPalApiException ex) when (ex.ErrorName != null &&
            (ex.ErrorName.Contains("ALREADY_VOIDED", StringComparison.OrdinalIgnoreCase) ||
             ex.ErrorName.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase)))
        {
            // Already voided is the desired end state.
        }
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(string captureId, decimal amount, string currency,
        string idempotencyKey, string? note, string? customId = null, string? invoiceId = null,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            }
        };
        if (!string.IsNullOrWhiteSpace(note))
        {
            body["note_to_payer"] = note;
        }
        if (!string.IsNullOrWhiteSpace(customId))
        {
            body["custom_id"] = customId;
        }
        if (!string.IsNullOrWhiteSpace(invoiceId))
        {
            body["invoice_id"] = invoiceId;
        }

        var (_, responseBody) = await SendAsync(HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund", body, idempotencyKey, cancellationToken);
        using var document = JsonDocument.Parse(responseBody);
        var root = document.RootElement;
        var refundId = GetString(root, "id") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(refundId))
        {
            throw new PayPalApiException("PayPal refund response did not include a refund id.");
        }

        var status = GetString(root, "status") ?? string.Empty;
        var refundAmount = GetMoneyValue(root, "amount");
        var returnedCurrency = GetMoneyCurrency(root, "amount") ?? currency;
        var totalRefunded = 0m;
        if (root.TryGetProperty("seller_payable_breakdown", out var breakdown) && breakdown.ValueKind == JsonValueKind.Object)
        {
            totalRefunded = GetMoneyValue(breakdown, "total_refunded_amount");
        }

        return new PayPalRefundResult(refundId, status,
            refundAmount > 0 ? refundAmount : amount, totalRefunded, returnedCurrency);
    }

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(PayPalCardDetails card,
        string? merchantCustomerId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        var cardSource = new Dictionary<string, object?>
        {
            ["name"] = card.Name,
            ["number"] = card.Number,
            ["expiry"] = card.Expiry,
            ["security_code"] = card.SecurityCode
        };
        if (card.BillingAddress != null)
        {
            cardSource["billing_address"] = BuildAddress(card.BillingAddress);
        }

        var setupBody = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = cardSource
            }
        };

        var (_, setupResponse) = await SendAsync(HttpMethod.Post, "/v3/vault/setup-tokens", setupBody,
            $"{idempotencyKey}-setup", cancellationToken);
        using var setupDocument = JsonDocument.Parse(setupResponse);
        var setupRoot = setupDocument.RootElement;
        var setupId = GetString(setupRoot, "id") ?? string.Empty;
        var setupStatus = GetString(setupRoot, "status") ?? string.Empty;

        if (string.Equals(setupStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
            IsPayerActionRequired(setupRoot, setupStatus))
        {
            throw new PayPalApiException("PayPal requires the shopper to approve saving this card in a browser.", 422, "PAYER_ACTION_REQUIRED")
            {
                RequiresPayerAction = true
            };
        }

        if (string.IsNullOrWhiteSpace(setupId) ||
            !string.Equals(setupStatus, "APPROVED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PayPalApiException($"PayPal did not approve the card setup token (status: {setupStatus}).");
        }

        string? setupLast4 = null;
        string? setupBrand = null;
        string? setupExpiry = null;
        string? setupName = null;
        if (setupRoot.TryGetProperty("payment_source", out var setupSource) &&
            setupSource.TryGetProperty("card", out var setupCard) && setupCard.ValueKind == JsonValueKind.Object)
        {
            setupLast4 = GetString(setupCard, "last_digits");
            setupBrand = GetString(setupCard, "brand");
            setupExpiry = GetString(setupCard, "expiry");
            setupName = GetString(setupCard, "name");
        }

        var tokenBody = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["token"] = new Dictionary<string, object?>
                {
                    ["id"] = setupId,
                    ["type"] = "SETUP_TOKEN"
                }
            }
        };
        if (!string.IsNullOrWhiteSpace(merchantCustomerId))
        {
            tokenBody["customer"] = new Dictionary<string, object?>
            {
                ["merchant_customer_id"] = merchantCustomerId
            };
        }

        var (_, tokenResponse) = await SendAsync(HttpMethod.Post, "/v3/vault/payment-tokens", tokenBody,
            $"{idempotencyKey}-token", cancellationToken);
        using var tokenDocument = JsonDocument.Parse(tokenResponse);
        var tokenRoot = tokenDocument.RootElement;
        var tokenId = GetString(tokenRoot, "id") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(tokenId))
        {
            throw new PayPalApiException("PayPal payment token response did not include a token id.");
        }

        var brand = setupBrand ?? "UNKNOWN";
        var last4 = setupLast4 ?? string.Empty;
        var expiry = setupExpiry ?? string.Empty;
        var name = setupName;
        if (tokenRoot.TryGetProperty("payment_source", out var tokenSource) &&
            tokenSource.TryGetProperty("card", out var tokenCard) && tokenCard.ValueKind == JsonValueKind.Object)
        {
            brand = GetString(tokenCard, "brand") ?? brand;
            last4 = GetString(tokenCard, "last_digits") ?? last4;
            expiry = GetString(tokenCard, "expiry") ?? expiry;
            name = GetString(tokenCard, "name") ?? name;
        }

        return new PayPalPaymentTokenResult(tokenId, brand, last4, expiry, name);
    }

    public async Task DeletePaymentTokenAsync(string tokenId, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await SendAsync(HttpMethod.Delete,
                $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}", null, idempotencyKey, cancellationToken, false);
        }
        catch (PayPalApiException ex) when (ex.HttpStatusCode == (int)HttpStatusCode.NotFound)
        {
            // Token already removed at PayPal.
        }
    }

    public async Task<IReadOnlyList<PayPalTransaction>> ListTransactionsAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (to <= from)
        {
            return Array.Empty<PayPalTransaction>();
        }

        var transactions = new Dictionary<string, PayPalTransaction>(StringComparer.Ordinal);
        var chunkStart = from;
        const int maxChunkDays = 30;
        const int pageSize = 500;

        while (chunkStart < to)
        {
            var chunkEnd = chunkStart.AddDays(maxChunkDays);
            if (chunkEnd > to)
            {
                chunkEnd = to;
            }

            var page = 1;
            while (true)
            {
                var startDate = Uri.EscapeDataString(chunkStart.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                var endDate = Uri.EscapeDataString(chunkEnd.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                var path = $"/v1/reporting/transactions?start_date={startDate}&end_date={endDate}&fields=all&balance_affecting_records_only=N&page_size={pageSize}&page={page}";
                var (_, responseBody) = await SendAsync(HttpMethod.Get, path, null, null, cancellationToken, false);
                using var document = JsonDocument.Parse(responseBody);
                var root = document.RootElement;

                var countOnPage = 0;
                if (root.TryGetProperty("transaction_details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var detail in details.EnumerateArray())
                    {
                        countOnPage++;
                        var transaction = ParseTransaction(detail);
                        if (!string.IsNullOrWhiteSpace(transaction.TransactionId))
                        {
                            var key = $"{transaction.TransactionId}|{transaction.EventCode}|{transaction.InitiationDate:O}|{transaction.Status}";
                            transactions[key] = transaction;
                        }
                    }
                }

                var totalPages = 1;
                if (root.TryGetProperty("total_pages", out var totalPagesElement) && totalPagesElement.ValueKind == JsonValueKind.Number)
                {
                    totalPages = totalPagesElement.GetInt32();
                }

                if (page >= totalPages || countOnPage == 0)
                {
                    break;
                }

                page++;
            }

            chunkStart = chunkEnd;
        }

        return transactions.Values
            .OrderBy(t => t.InitiationDate ?? DateTimeOffset.MinValue)
            .ThenBy(t => t.TransactionId, StringComparer.Ordinal)
            .ToList();
    }

    private static PayPalTransaction ParseTransaction(JsonElement detail)
    {
        var transaction = new PayPalTransaction();
        if (!detail.TryGetProperty("transaction_info", out var info) || info.ValueKind != JsonValueKind.Object)
        {
            return transaction;
        }

        transaction.TransactionId = GetString(info, "transaction_id") ?? string.Empty;
        transaction.PayPalReferenceId = GetString(info, "paypal_reference_id");
        transaction.PayPalReferenceIdType = GetString(info, "paypal_reference_id_type");
        transaction.EventCode = GetString(info, "transaction_event_code");
        transaction.Status = GetString(info, "transaction_status");
        transaction.Amount = GetMoneyValue(info, "transaction_amount");
        transaction.FeeAmount = GetMoneyValue(info, "fee_amount");
        transaction.Currency = GetMoneyCurrency(info, "transaction_amount") ?? string.Empty;
        transaction.InitiationDate = GetDateTimeOffset(info, "transaction_initiation_date");
        transaction.UpdatedDate = GetDateTimeOffset(info, "transaction_updated_date");
        transaction.InvoiceId = GetString(info, "invoice_id");
        transaction.CustomField = GetString(info, "custom_field");
        transaction.Subject = GetString(info, "transaction_subject");
        transaction.Note = GetString(info, "transaction_note");

        if (detail.TryGetProperty("payer_info", out var payerInfo) && payerInfo.ValueKind == JsonValueKind.Object)
        {
            transaction.PayerEmail = GetString(payerInfo, "email_address");
        }

        return transaction;
    }

    private static Dictionary<string, object?> BuildAddress(PayPalAddress address)
    {
        var result = new Dictionary<string, object?>
        {
            ["country_code"] = address.CountryCode
        };
        if (!string.IsNullOrWhiteSpace(address.AddressLine1))
        {
            result["address_line_1"] = address.AddressLine1;
        }
        if (!string.IsNullOrWhiteSpace(address.AddressLine2))
        {
            result["address_line_2"] = address.AddressLine2;
        }
        if (!string.IsNullOrWhiteSpace(address.City))
        {
            result["admin_area_2"] = address.City;
        }
        if (!string.IsNullOrWhiteSpace(address.State))
        {
            result["admin_area_1"] = address.State;
        }
        if (!string.IsNullOrWhiteSpace(address.PostalCode))
        {
            result["postal_code"] = address.PostalCode;
        }
        return result;
    }

    private static bool IsPayerActionRequired(JsonElement root, string status)
    {
        if (string.Equals(status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (root.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
            {
                var rel = GetString(link, "rel");
                if (string.Equals(rel, "payer-action", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(rel, "approve", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static PayPalApiException CreateApiException(HttpStatusCode statusCode, string body)
    {
        string? name = null;
        string? message = null;
        string? issue = null;
        string? debugId = null;

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            name = GetString(root, "name");
            message = GetString(root, "message") ?? GetString(root, "error_description");
            debugId = GetString(root, "debug_id");
            if (root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array &&
                details.GetArrayLength() > 0)
            {
                var first = details[0];
                issue = GetString(first, "issue");
                if (string.IsNullOrWhiteSpace(message))
                {
                    message = GetString(first, "description");
                }
            }
        }
        catch (JsonException)
        {
            // Keep the safe generic message below.
        }

        var finalMessage = message ?? name ?? "PayPal API request failed.";
        if (!string.IsNullOrWhiteSpace(issue) && !finalMessage.Contains(issue, StringComparison.OrdinalIgnoreCase))
        {
            finalMessage = $"{finalMessage} ({issue})";
        }

        return new PayPalApiException(finalMessage, (int)statusCode, name, issue, debugId)
        {
            RequiresPayerAction = string.Equals(name, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(issue, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase)
        };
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
            JsonValueKind.Number => value.ToString(),
            _ => null
        };
    }

    private static decimal GetMoneyValue(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var money) ||
            money.ValueKind != JsonValueKind.Object)
        {
            return 0m;
        }

        var valueString = GetString(money, "value");
        return decimal.TryParse(valueString, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : 0m;
    }

    private static string? GetMoneyCurrency(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var money) ||
            money.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return GetString(money, "currency_code");
    }

    private static DateTimeOffset? GetDateTimeOffset(JsonElement element, string propertyName)
    {
        var value = GetString(element, propertyName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var result))
        {
            return result;
        }

        return null;
    }

    private static string FormatAmount(decimal amount)
    {
        return Math.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    }
}
