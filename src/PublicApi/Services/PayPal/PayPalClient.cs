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
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Configuration;
using Microsoft.eShopWeb.PublicApi.Exceptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Services.PayPal;

public class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly SemaphoreSlim TokenLock = new(1, 1);

    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _memoryCache;
    private readonly IOptionsMonitor<PayPalOptions> _options;

    public PayPalClient(HttpClient httpClient, IMemoryCache memoryCache, IOptionsMonitor<PayPalOptions> options)
    {
        _httpClient = httpClient;
        _memoryCache = memoryCache;
        _options = options;
    }

    public async Task<PayPalOrderResult> CreateOrderAsync(
        long eshopOrderId,
        string invoiceId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        var orderReference = eshopOrderId.ToString(CultureInfo.InvariantCulture);
        var body = new
        {
            intent = "AUTHORIZE",
            purchase_units = new[]
            {
                new
                {
                    reference_id = orderReference,
                    invoice_id = invoiceId,
                    custom_id = invoiceId,
                    description = $"eShop order {orderReference}",
                    amount = new
                    {
                        currency_code = currency,
                        value = FormatAmount(amount)
                    }
                }
            }
        };

        var node = await SendAsync(HttpMethod.Post, "v2/checkout/orders", body, requestId, true, cancellationToken);
        var id = Str(Prop(node, "id"));
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ApiException(502, "PayPal did not return an order id when creating the PayPal order.");
        }

        return new PayPalOrderResult(id!, Str(Prop(node, "status")) ?? string.Empty);
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardPayment card,
        string requestId,
        CancellationToken cancellationToken)
    {
        object body;
        if (!string.IsNullOrWhiteSpace(card.VaultId))
        {
            body = new
            {
                payment_source = new
                {
                    card = new
                    {
                        vault_id = card.VaultId
                    }
                }
            };
        }
        else
        {
            var address = card.BillingAddress ?? new PayPalBillingAddress();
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
                            address_line_1 = address.AddressLine1,
                            address_line_2 = address.AddressLine2,
                            admin_area_2 = address.City,
                            admin_area_1 = address.State,
                            postal_code = address.PostalCode,
                            country_code = address.CountryCode
                        }
                    }
                }
            };
        }

        var path = $"v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize";
        var node = await SendAsync(HttpMethod.Post, path, body, requestId, true, cancellationToken);

        var orderStatus = Str(Prop(node, "status"));
        var authorizationNode = NodeAt(node, "purchase_units", 0, "payments", "authorizations", 0);
        if (authorizationNode is null)
        {
            if (string.Equals(orderStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
                HasLinkRel(node, "approve") || HasLinkRel(node, "payer-action"))
            {
                throw new ApiException(
                    409,
                    "PayPal requires shopper approval (for example a browser/3-D Secure challenge) to authorize this card. " +
                    "This API does not implement an approval round-trip; use a card that authorizes directly.");
            }

            throw new ApiException(
                422,
                $"PayPal did not return an authorization for the order (order status: {orderStatus ?? "unknown"}).");
        }

        return ParseAuthorization(authorizationNode, node);
    }

    public async Task<PayPalAuthorizationResult> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        var path = $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}";
        var node = await SendAsync(HttpMethod.Get, path, null, null, false, cancellationToken);
        return ParseAuthorization(node, null);
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(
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
                value = FormatAmount(amount)
            }
        };

        var path = $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize";
        var node = await SendAsync(HttpMethod.Post, path, body, requestId, true, cancellationToken);
        return ParseAuthorization(node, null);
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
                value = FormatAmount(amount)
            },
            invoice_id = invoiceId,
            custom_id = customId,
            final_capture = true
        };

        var path = $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture";
        var node = await SendAsync(HttpMethod.Post, path, body, requestId, true, cancellationToken);

        var id = Str(Prop(node, "id"));
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ApiException(502, "PayPal did not return a capture id when capturing the authorization.");
        }

        var status = Str(Prop(node, "status")) ?? string.Empty;
        var amountNode = Prop(node, "amount");
        var capturedAmount = Dec(Prop(amountNode, "value")) ?? amount;
        var currencyCode = Str(Prop(amountNode, "currency_code")) ?? currency;

        var breakdown = Prop(node, "seller_receivable_breakdown");
        var gross = Dec(Prop(Prop(breakdown, "gross_amount"), "value"));
        var fee = Dec(Prop(Prop(breakdown, "paypal_fee"), "value"));
        var net = Dec(Prop(Prop(breakdown, "net_amount"), "value"));

        if (gross.HasValue)
        {
            capturedAmount = gross.Value;
        }

        fee ??= 0m;
        net ??= capturedAmount - fee.Value;

        return new PayPalCaptureResult
        {
            Id = id!,
            Status = status,
            CapturedAmount = capturedAmount,
            Fee = fee.Value,
            NetAmount = net.Value,
            Currency = currencyCode
        };
    }

    public async Task<PayPalAuthorizationResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var path = $"v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void";
        var node = await SendAsync(HttpMethod.Post, path, new { }, requestId, true, cancellationToken);
        if (node is null)
        {
            return new PayPalAuthorizationResult
            {
                Id = authorizationId,
                Status = "VOIDED"
            };
        }

        return ParseAuthorization(node, null);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string? noteToPayer,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new
        {
            amount = new
            {
                currency_code = currency,
                value = FormatAmount(amount)
            },
            invoice_id = invoiceId,
            custom_id = customId,
            note_to_payer = string.IsNullOrWhiteSpace(noteToPayer) ? null : noteToPayer
        };

        var path = $"v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund";
        var node = await SendAsync(HttpMethod.Post, path, body, requestId, true, cancellationToken);

        var id = Str(Prop(node, "id"));
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ApiException(502, "PayPal did not return a refund id when refunding the capture.");
        }

        var status = Str(Prop(node, "status")) ?? string.Empty;
        var amountNode = Prop(node, "amount");
        var refundedAmount = Dec(Prop(amountNode, "value")) ?? amount;
        var currencyCode = Str(Prop(amountNode, "currency_code")) ?? currency;

        return new PayPalRefundResult
        {
            Id = id!,
            Status = status,
            Amount = refundedAmount,
            Currency = currencyCode
        };
    }

    public async Task<PayPalVaultCardResult> VaultCardAsync(
        string customerKey,
        PayPalCardToVault card,
        string requestId,
        CancellationToken cancellationToken)
    {
        var address = card.BillingAddress;
        var body = new
        {
            customer = new
            {
                merchant_customer_id = customerKey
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
                        address_line_1 = address.AddressLine1,
                        address_line_2 = address.AddressLine2,
                        admin_area_2 = address.City,
                        admin_area_1 = address.State,
                        postal_code = address.PostalCode,
                        country_code = address.CountryCode
                    }
                }
            }
        };

        var node = await SendAsync(HttpMethod.Post, "v3/vault/payment-tokens", body, requestId, false, cancellationToken);

        var tokenId = Str(Prop(node, "id"));
        if (string.IsNullOrWhiteSpace(tokenId))
        {
            if (HasLinkRel(node, "approve") || HasLinkRel(node, "payer-action"))
            {
                throw new ApiException(
                    409,
                    "PayPal requires shopper approval (for example a browser/3-D Secure challenge) to save this card. " +
                    "This API does not implement an approval round-trip; use a card that vaults directly.");
            }

            throw new ApiException(502, "PayPal did not return a payment-token id when vaulting the card.");
        }

        var cardNode = NodeAt(node, "payment_source", "card");
        return new PayPalVaultCardResult
        {
            TokenId = tokenId!,
            CustomerId = Str(Prop(Prop(node, "customer"), "id")),
            Brand = Str(Prop(cardNode, "brand")),
            Last4 = Str(Prop(cardNode, "last_digits")),
            Expiry = Str(Prop(cardNode, "expiry")),
            Name = Str(Prop(cardNode, "name"))
        };
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        var path = $"v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}";
        await SendAsync(HttpMethod.Delete, path, null, null, false, cancellationToken);
    }

    public async Task<IReadOnlyList<PayPalTransaction>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var start = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        if (end < start)
        {
            throw new ApiException(400, "'to' must be greater than or equal to 'from'.");
        }

        if (end == start)
        {
            end = start.AddSeconds(1);
        }

        var results = new Dictionary<string, PayPalTransaction>(StringComparer.Ordinal);
        var cursor = start;
        while (cursor < end)
        {
            var chunkEnd = cursor.AddDays(30);
            if (chunkEnd > end)
            {
                chunkEnd = end;
            }

            var startText = cursor.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var endText = chunkEnd.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var page = 1;

            while (true)
            {
                var path = "v1/reporting/transactions" +
                    $"?start_date={Uri.EscapeDataString(startText)}" +
                    $"&end_date={Uri.EscapeDataString(endText)}" +
                    "&fields=transaction_info&page_size=500" +
                    $"&page={page}";

                var node = await SendAsync(HttpMethod.Get, path, null, null, false, cancellationToken);
                var details = Prop(node, "transaction_details") as JsonArray;
                if (details is null || details.Count == 0)
                {
                    break;
                }

                foreach (var detail in details)
                {
                    var info = Prop(detail, "transaction_info");
                    if (info is null)
                    {
                        continue;
                    }

                    var transactionId = Str(Prop(info, "transaction_id")) ?? string.Empty;
                    var referenceId = Str(Prop(info, "paypal_reference_id"));
                    var eventCode = Str(Prop(info, "transaction_event_code"));
                    var initiationDate = Date(Prop(info, "transaction_initiation_date"));

                    var transaction = new PayPalTransaction
                    {
                        TransactionId = transactionId,
                        PayPalReferenceId = referenceId,
                        ReferenceIdType = Str(Prop(info, "paypal_reference_id_type")),
                        EventCode = eventCode,
                        Status = Str(Prop(info, "transaction_status")),
                        Amount = Dec(Prop(Prop(info, "transaction_amount"), "value")) ?? 0m,
                        Fee = Dec(Prop(Prop(info, "fee_amount"), "value")),
                        Currency = Str(Prop(Prop(info, "transaction_amount"), "currency_code")) ?? string.Empty,
                        InitiationDate = initiationDate,
                        InvoiceId = Str(Prop(info, "invoice_id")),
                        CustomField = Str(Prop(info, "custom_field")),
                        Subject = Str(Prop(info, "transaction_subject")),
                        Note = Str(Prop(info, "transaction_note"))
                    };

                    var dedupeKey = string.Join(
                        "|",
                        transactionId,
                        referenceId ?? string.Empty,
                        eventCode ?? string.Empty,
                        initiationDate?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                        transaction.Amount.ToString(CultureInfo.InvariantCulture));
                    results[dedupeKey] = transaction;
                }

                var totalPages = Int(Prop(node, "total_pages")) ?? 0;
                if (page >= totalPages)
                {
                    break;
                }

                page++;
                if (page > 10000)
                {
                    break;
                }
            }

            if (chunkEnd == end)
            {
                break;
            }

            cursor = chunkEnd;
        }

        return results.Values
            .OrderBy(t => t.InitiationDate ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private PayPalAuthorizationResult ParseAuthorization(JsonNode? authorizationNode, JsonNode? orderNode)
    {
        var id = Str(Prop(authorizationNode, "id"));
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ApiException(502, "PayPal did not return an authorization id.");
        }

        var amountNode = Prop(authorizationNode, "amount") ?? NodeAt(orderNode, "purchase_units", 0, "amount");
        var amount = Dec(Prop(amountNode, "value")) ?? 0m;
        var currency = Str(Prop(amountNode, "currency_code")) ?? string.Empty;

        return new PayPalAuthorizationResult
        {
            Id = id!,
            Status = Str(Prop(authorizationNode, "status")) ?? string.Empty,
            Amount = amount,
            Currency = currency,
            ExpirationTime = Date(Prop(authorizationNode, "expiration_time"))
        };
    }

    private async Task<JsonNode?> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        options.RequireCredentials();
        var baseUrl = options.ResolveBaseUrl().TrimEnd('/');
        var url = baseUrl + "/" + path.TrimStart('/');
        var accessToken = await GetAccessTokenAsync(false, cancellationToken);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (preferRepresentation)
            {
                request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
            }

            if (!string.IsNullOrWhiteSpace(requestId))
            {
                request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
            }

            if (body is not null)
            {
                var json = JsonSerializer.Serialize(body, JsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                accessToken = await GetAccessTokenAsync(true, cancellationToken);
                continue;
            }

            var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw PayPalApiException.FromResponse(response.StatusCode, responseText);
            }

            if (string.IsNullOrWhiteSpace(responseText))
            {
                return null;
            }

            return JsonNode.Parse(responseText);
        }

        throw new ApiException(502, "PayPal request failed after refreshing the access token.");
    }

    private async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        options.RequireCredentials();
        var baseUrl = options.ResolveBaseUrl().TrimEnd('/');
        var cacheKey = "paypal:token:" + Sha256Hex($"{baseUrl}|{options.ClientId}");

        if (!forceRefresh && _memoryCache.TryGetValue(cacheKey, out string? cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached!;
        }

        await TokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && _memoryCache.TryGetValue(cacheKey, out cached) && !string.IsNullOrWhiteSpace(cached))
            {
                return cached!;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1/oauth2/token");
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ClientId}:{options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw PayPalApiException.FromResponse(response.StatusCode, responseText);
            }

            var node = JsonNode.Parse(responseText);
            var token = Str(Prop(node, "access_token"));
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new ApiException(502, "PayPal token response did not include an access_token.");
            }

            var expiresIn = Int(Prop(node, "expires_in")) ?? 0;
            var ttlSeconds = expiresIn > 120 ? expiresIn - 60 : Math.Max(10, expiresIn / 2);
            _memoryCache.Set(cacheKey, token!, TimeSpan.FromSeconds(ttlSeconds));
            return token!;
        }
        finally
        {
            TokenLock.Release();
        }
    }

    private static string FormatAmount(decimal amount) =>
        decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    private static string Sha256Hex(string value)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
        var builder = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes)
        {
            builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    private static JsonNode? Prop(JsonNode? node, string name)
    {
        if (node is JsonObject obj && obj.TryGetPropertyValue(name, out var value))
        {
            return value;
        }

        return null;
    }

    private static JsonNode? NodeAt(JsonNode? node, params object[] path)
    {
        var current = node;
        foreach (var segment in path)
        {
            if (segment is int index)
            {
                current = current is JsonArray array && index >= 0 && index < array.Count ? array[index] : null;
            }
            else
            {
                current = Prop(current, segment.ToString()!);
            }

            if (current is null)
            {
                return null;
            }
        }

        return current;
    }

    private static bool HasLinkRel(JsonNode? node, string rel)
    {
        if (Prop(node, "links") is JsonArray links)
        {
            foreach (var link in links)
            {
                var linkRel = Str(Prop(link, "rel"));
                if (string.Equals(linkRel, rel, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? Str(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var stringValue))
            {
                return stringValue;
            }

            return value.ToJsonString();
        }

        return null;
    }

    private static decimal? Dec(JsonNode? node)
    {
        var text = Str(node);
        if (!string.IsNullOrWhiteSpace(text) &&
            decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        return null;
    }

    private static int? Int(JsonNode? node)
    {
        var text = Str(node);
        if (!string.IsNullOrWhiteSpace(text) &&
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        return null;
    }

    private static DateTimeOffset? Date(JsonNode? node)
    {
        var text = Str(node);
        if (!string.IsNullOrWhiteSpace(text) &&
            DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var value))
        {
            return value;
        }

        return null;
    }
}
