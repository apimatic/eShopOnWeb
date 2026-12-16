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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalGateway
{
    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "JPY", "HUF", "TWD"
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly PayPalTokenCache _tokenCache;
    private readonly ILogger<PayPalClient> _logger;

    public PayPalClient(
        HttpClient httpClient,
        IOptions<PayPalOptions> options,
        PayPalTokenCache tokenCache,
        ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _tokenCache = tokenCache;
        _logger = logger;
    }

    public string Currency => string.IsNullOrWhiteSpace(_options.Currency) ? "USD" : _options.Currency;

    public async Task<PayPalAuthorizationInfo> AuthorizeAsync(
        string? existingPayPalOrderId,
        int orderId,
        string paymentReference,
        decimal amount,
        string currency,
        CardDetails? card,
        string? vaultId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var payPalOrderId = existingPayPalOrderId;

        if (string.IsNullOrWhiteSpace(payPalOrderId))
        {
            var createRequest = new CreateOrderRequest
            {
                Intent = "AUTHORIZE",
                PurchaseUnits = new List<PurchaseUnitRequest>
                {
                    new()
                    {
                        ReferenceId = $"order-{orderId}",
                        CustomId = $"ESHOP-{orderId}-{paymentReference}",
                        InvoiceId = $"ESHOP-{orderId}-{paymentReference}",
                        Description = $"eShop order {orderId}",
                        Amount = new MoneyDto
                        {
                            CurrencyCode = currency,
                            Value = FormatAmount(amount, currency)
                        }
                    }
                }
            };

            var createResponse = await SendAsync(
                HttpMethod.Post,
                "/v2/checkout/orders",
                createRequest,
                TruncateKey(idempotencyKey + "-create"),
                preferRepresentation: false,
                cancellationToken);

            var created = Deserialize<CreateOrderResponse>(createResponse.Body);
            if (string.IsNullOrWhiteSpace(created?.Id))
            {
                throw new PaymentProcessingException("PayPal did not return an order id when creating the payment.");
            }

            payPalOrderId = created.Id;
        }

        var cardSource = BuildCardSource(card, vaultId);
        var authorizeRequest = new AuthorizeOrderRequest
        {
            PaymentSource = new PaymentSourceRequest { Card = cardSource }
        };

        var authorizeResponse = await SendAsync(
            HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize",
            authorizeRequest,
            TruncateKey(idempotencyKey + "-authorize"),
            preferRepresentation: true,
            cancellationToken);

        var authorized = Deserialize<OrderAuthorizeResponse>(authorizeResponse.Body);
        if (authorized == null)
        {
            throw new PaymentProcessingException("PayPal returned an empty authorization response.");
        }

        var payerActionLink = authorized.Links?.FirstOrDefault(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase))?.Href;

        if (string.Equals(authorized.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(payerActionLink))
        {
            return new PayPalAuthorizationInfo
            {
                PayPalOrderId = authorized.Id ?? payPalOrderId,
                Status = authorized.Status,
                Amount = amount,
                Currency = currency,
                PayerActionUrl = payerActionLink
            };
        }

        var authorization = authorized.PurchaseUnits?
            .SelectMany(u => u.Payments?.Authorizations ?? new List<AuthorizationResponse>())
            .FirstOrDefault();

        if (authorization == null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            throw new PaymentProcessingException($"PayPal did not return an authorization for order {orderId}.");
        }

        if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentProcessingException("PayPal denied the card authorization.");
        }

        return new PayPalAuthorizationInfo
        {
            PayPalOrderId = string.IsNullOrWhiteSpace(authorized.Id) ? payPalOrderId : authorized.Id,
            AuthorizationId = authorization.Id,
            Status = authorization.Status,
            ExpiresAt = authorization.ExpirationTime,
            Amount = ParseDecimal(authorization.Amount?.Value) ?? amount,
            Currency = string.IsNullOrWhiteSpace(authorization.Amount?.CurrencyCode) ? currency : authorization.Amount!.CurrencyCode,
            CardBrand = authorized.PaymentSource?.Card?.Brand,
            CardLast4 = authorized.PaymentSource?.Card?.LastDigits
        };
    }

    public async Task<PayPalCaptureInfo> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var request = new CaptureRequest
        {
            Amount = new MoneyDto
            {
                CurrencyCode = currency,
                Value = FormatAmount(amount, currency)
            },
            FinalCapture = true
        };

        var response = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            request,
            TruncateKey(idempotencyKey),
            preferRepresentation: true,
            cancellationToken);

        var capture = Deserialize<CaptureResponse>(response.Body);
        if (capture == null || string.IsNullOrWhiteSpace(capture.Id))
        {
            throw new PaymentProcessingException("PayPal returned an empty capture response.");
        }

        if (string.Equals(capture.Status, "DECLINED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(capture.Status, "FAILED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentProcessingException($"PayPal capture {capture.Id} failed with status {capture.Status}.");
        }

        if (capture.SellerReceivableBreakdown == null)
        {
            try
            {
                var refreshed = await GetCaptureAsync(capture.Id, cancellationToken);
                if (refreshed != null)
                {
                    capture = refreshed;
                }
            }
            catch (Exception ex) when (ex is PayPalApiException or PaymentProcessingException)
            {
                _logger.LogWarning("Could not refresh PayPal capture {CaptureId} details. Error: {Error}", capture.Id, ex.Message);
            }
        }

        var gross = ParseDecimal(capture.SellerReceivableBreakdown?.GrossAmount?.Value)
            ?? ParseDecimal(capture.Amount?.Value)
            ?? amount;
        var fee = ParseDecimal(capture.SellerReceivableBreakdown?.PayPalFee?.Value) ?? 0m;
        var net = ParseDecimal(capture.SellerReceivableBreakdown?.NetAmount?.Value) ?? (gross - fee);

        return new PayPalCaptureInfo
        {
            CaptureId = capture.Id,
            Status = capture.Status,
            CapturedAmount = gross,
            PayPalFee = fee,
            NetAmount = net,
            Currency = string.IsNullOrWhiteSpace(capture.Amount?.CurrencyCode)
                ? string.IsNullOrWhiteSpace(capture.SellerReceivableBreakdown?.GrossAmount?.CurrencyCode)
                    ? currency
                    : capture.SellerReceivableBreakdown!.GrossAmount!.CurrencyCode
                : capture.Amount!.CurrencyCode
        };
    }

    public async Task<PayPalAuthorizationInfo> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var request = new ReauthorizeRequest
        {
            Amount = new MoneyDto
            {
                CurrencyCode = currency,
                Value = FormatAmount(amount, currency)
            }
        };

        var response = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            request,
            TruncateKey(idempotencyKey),
            preferRepresentation: true,
            cancellationToken);

        var authorization = Deserialize<AuthorizationResponse>(response.Body);
        if (authorization == null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            throw new PaymentProcessingException("PayPal returned an empty reauthorization response.");
        }

        return new PayPalAuthorizationInfo
        {
            AuthorizationId = authorization.Id,
            Status = authorization.Status,
            ExpiresAt = authorization.ExpirationTime,
            Amount = ParseDecimal(authorization.Amount?.Value) ?? amount,
            Currency = string.IsNullOrWhiteSpace(authorization.Amount?.CurrencyCode) ? currency : authorization.Amount!.CurrencyCode
        };
    }

    public async Task<PayPalAuthorizationInfo?> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            HttpMethod.Get,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken,
            allowNotFound: true);

        if (response.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }

        var authorization = Deserialize<AuthorizationResponse>(response.Body);
        if (authorization == null)
        {
            return null;
        }

        return new PayPalAuthorizationInfo
        {
            AuthorizationId = authorization.Id,
            Status = authorization.Status,
            ExpiresAt = authorization.ExpirationTime,
            Amount = ParseDecimal(authorization.Amount?.Value) ?? 0m,
            Currency = authorization.Amount?.CurrencyCode ?? string.Empty
        };
    }

    public async Task VoidAuthorizationAsync(
        string authorizationId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            TruncateKey(idempotencyKey),
            preferRepresentation: true,
            cancellationToken);
    }

    public async Task<PayPalRefundInfo> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string idempotencyKey,
        string? customId,
        string? note,
        CancellationToken cancellationToken = default)
    {
        var request = new RefundRequest
        {
            Amount = amount.HasValue
                ? new MoneyDto
                {
                    CurrencyCode = currency,
                    Value = FormatAmount(amount.Value, currency)
                }
                : null,
            CustomId = customId,
            NoteToPayer = note
        };

        var response = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            request,
            TruncateKey(idempotencyKey),
            preferRepresentation: true,
            cancellationToken);

        var refund = Deserialize<RefundResponse>(response.Body);
        if (refund == null || string.IsNullOrWhiteSpace(refund.Id))
        {
            throw new PaymentProcessingException("PayPal returned an empty refund response.");
        }

        return new PayPalRefundInfo
        {
            RefundId = refund.Id,
            Status = refund.Status,
            Amount = ParseDecimal(refund.Amount?.Value) ?? amount ?? 0m,
            Currency = string.IsNullOrWhiteSpace(refund.Amount?.CurrencyCode) ? currency : refund.Amount!.CurrencyCode,
            PayPalFee = ParseDecimal(refund.SellerPayableBreakdown?.PayPalFee?.Value),
            NetAmount = ParseDecimal(refund.SellerPayableBreakdown?.NetAmount?.Value),
            TotalRefundedAmount = ParseDecimal(refund.SellerPayableBreakdown?.TotalRefundedAmount?.Value)
        };
    }

    public async Task<PayPalPaymentTokenInfo> CreatePaymentTokenAsync(
        CardDetails card,
        string customerReference,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var request = new PaymentTokenRequest
        {
            Customer = new CustomerRequest
            {
                MerchantCustomerId = BuildCustomerReference(customerReference)
            },
            PaymentSource = new VaultPaymentSourceRequest
            {
                Card = BuildCardSource(card, null)
            }
        };

        var response = await SendAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            request,
            TruncateKey(idempotencyKey),
            preferRepresentation: false,
            cancellationToken);

        var token = Deserialize<PaymentTokenResponse>(response.Body);
        if (token == null || string.IsNullOrWhiteSpace(token.Id))
        {
            throw new PaymentProcessingException("PayPal did not return a payment token id.");
        }

        var cardResponse = token.PaymentSource?.Card;
        ParseExpiry(cardResponse?.Expiry, out var month, out var year);

        return new PayPalPaymentTokenInfo
        {
            TokenId = token.Id,
            Last4 = cardResponse?.LastDigits,
            Brand = cardResponse?.Brand,
            ExpiryMonth = month,
            ExpiryYear = year
        };
    }

    public async Task DeletePaymentTokenAsync(
        string tokenId,
        CancellationToken cancellationToken = default)
    {
        await SendAsync(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken,
            allowNotFound: true);
    }

    public async Task<IReadOnlyList<PayPalTransactionRecord>> ListTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var results = new List<PayPalTransactionRecord>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var cursor = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        const int maxWindowDays = 30;
        const int pageSize = 500;

        while (cursor <= end)
        {
            var windowEnd = cursor.AddDays(maxWindowDays);
            if (windowEnd > end)
            {
                windowEnd = end;
            }

            var startDate = cursor.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var endDate = windowEnd.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

            var page = 1;
            while (page <= 10000)
            {
                var path = $"/v1/reporting/transactions?start_date={Uri.EscapeDataString(startDate)}"
                    + $"&end_date={Uri.EscapeDataString(endDate)}&page={page}&page_size={pageSize}";

                PayPalHttpResult response;
                try
                {
                    response = await SendAsync(
                        HttpMethod.Get,
                        path,
                        null,
                        null,
                        preferRepresentation: false,
                        cancellationToken);
                }
                catch (PayPalApiException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound
                    && (ex.Message.Contains("not available", StringComparison.OrdinalIgnoreCase)
                        || ex.ErrorName.Contains("INVALID_REQUEST", StringComparison.OrdinalIgnoreCase)))
                {
                    // PayPal's reporting API returns this when a sandbox range has no reportable data yet.
                    break;
                }

                var payload = Deserialize<TransactionsResponse>(response.Body);
                var details = payload?.TransactionDetails ?? new List<TransactionDetail>();

                foreach (var detail in details)
                {
                    var info = detail.TransactionInfo;
                    if (info == null)
                    {
                        continue;
                    }

                    var key = $"{info.TransactionId}|{info.TransactionEventCode}|{info.TransactionInitiationDate:O}|{info.PayPalReferenceId}";
                    if (!seen.Add(key))
                    {
                        continue;
                    }

                    results.Add(new PayPalTransactionRecord
                    {
                        TransactionId = info.TransactionId,
                        PayPalReferenceId = info.PayPalReferenceId,
                        PayPalReferenceIdType = info.PayPalReferenceIdType,
                        EventCode = info.TransactionEventCode,
                        Status = info.TransactionStatus,
                        Amount = ParseDecimal(info.TransactionAmount?.Value) ?? 0m,
                        Fee = ParseDecimal(info.FeeAmount?.Value),
                        Currency = info.TransactionAmount?.CurrencyCode ?? string.Empty,
                        InitiationDate = info.TransactionInitiationDate,
                        CustomId = info.CustomField,
                        InvoiceId = info.InvoiceId,
                        Subject = info.TransactionSubject,
                        Note = info.TransactionNote
                    });
                }

                var totalPages = payload?.TotalPages ?? 0;
                if (totalPages > 0)
                {
                    if (page >= totalPages)
                    {
                        break;
                    }
                }
                else if (details.Count < pageSize)
                {
                    break;
                }

                if (details.Count == 0)
                {
                    break;
                }

                page++;
            }

            if (windowEnd >= end)
            {
                break;
            }

            cursor = windowEnd.AddSeconds(1);
        }

        return results;
    }

    private async Task<CaptureResponse?> GetCaptureAsync(string captureId, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            HttpMethod.Get,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken);

        return Deserialize<CaptureResponse>(response.Body);
    }

    private CardSourceRequest BuildCardSource(CardDetails? card, string? vaultId)
    {
        if (!string.IsNullOrWhiteSpace(vaultId))
        {
            return new CardSourceRequest { VaultId = vaultId };
        }

        if (card == null)
        {
            throw new PaymentProcessingException("No card details or saved card were provided.");
        }

        var address = card.BillingAddress ?? new BillingAddress();
        return new CardSourceRequest
        {
            Name = card.CardholderName,
            Number = OnlyDigits(card.CardNumber),
            Expiry = card.Expiry,
            SecurityCode = OnlyDigits(card.SecurityCode),
            BillingAddress = new BillingAddressDto
            {
                AddressLine1 = string.IsNullOrWhiteSpace(address.AddressLine1) ? "1 Main St" : address.AddressLine1,
                AddressLine2 = string.IsNullOrWhiteSpace(address.AddressLine2) ? null : address.AddressLine2,
                City = string.IsNullOrWhiteSpace(address.City) ? "San Jose" : address.City,
                State = string.IsNullOrWhiteSpace(address.State) ? "CA" : address.State,
                PostalCode = string.IsNullOrWhiteSpace(address.PostalCode) ? "95131" : address.PostalCode,
                CountryCode = string.IsNullOrWhiteSpace(address.CountryCode) ? "US" : address.CountryCode
            }
        };
    }

    private async Task<string> GetTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
        {
            throw new InvalidOperationException("PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret.");
        }

        var baseUrl = _options.GetApiBaseUrl();
        var cacheKey = $"{baseUrl}|{_options.ClientId}";
        var now = DateTimeOffset.UtcNow;

        if (!forceRefresh
            && _tokenCache.AccessToken != null
            && _tokenCache.CacheKey == cacheKey
            && _tokenCache.ExpiresAt > now.AddSeconds(30))
        {
            return _tokenCache.AccessToken;
        }

        await _tokenCache.Gate.WaitAsync(cancellationToken);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (!forceRefresh
                && _tokenCache.AccessToken != null
                && _tokenCache.CacheKey == cacheKey
                && _tokenCache.ExpiresAt > now.AddSeconds(30))
            {
                return _tokenCache.AccessToken;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token");
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new StringContent("grant_type=client_credentials", Encoding.UTF8, "application/x-www-form-urlencoded");

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildException((int)response.StatusCode, content);
            }

            var tokenResponse = Deserialize<PayPalTokenResponse>(content);
            if (tokenResponse == null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                throw new PaymentProcessingException("PayPal did not return an access token.");
            }

            var lifetime = Math.Max(tokenResponse.ExpiresIn, 60);
            _tokenCache.AccessToken = tokenResponse.AccessToken;
            _tokenCache.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetime);
            _tokenCache.CacheKey = cacheKey;

            return _tokenCache.AccessToken;
        }
        finally
        {
            _tokenCache.Gate.Release();
        }
    }

    private async Task<PayPalHttpResult> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        var baseUrl = _options.GetApiBaseUrl();
        var token = await GetTokenAsync(false, cancellationToken);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(method, $"{baseUrl}{path}");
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
            if (body != null)
            {
                var json = JsonSerializer.Serialize(body, RequestJsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                token = await GetTokenAsync(true, cancellationToken);
                continue;
            }

            if (!response.IsSuccessStatusCode
                && !(allowNotFound && response.StatusCode == HttpStatusCode.NotFound))
            {
                _logger.LogWarning(
                    "PayPal request {Method} {Path} failed with status {StatusCode}. Error={Error}",
                    method.Method,
                    path,
                    (int)response.StatusCode,
                    TryGetErrorSummary(content));

                throw BuildException((int)response.StatusCode, content);
            }

            return new PayPalHttpResult((int)response.StatusCode, content);
        }

        throw new PaymentProcessingException("PayPal request failed after authentication retry.");
    }

    private static string TryGetErrorSummary(string content)
    {
        try
        {
            var error = JsonSerializer.Deserialize<PayPalErrorResponse>(content, ResponseJsonOptions);
            if (error == null)
            {
                return "unknown";
            }

            var issues = error.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrWhiteSpace(i));
            return $"{error.Name}: {error.Message} ({string.Join(", ", issues ?? Enumerable.Empty<string>())})";
        }
        catch
        {
            return "unknown";
        }
    }

    private static PayPalApiException BuildException(int statusCode, string content)
    {
        PayPalErrorResponse? error = null;
        try
        {
            error = JsonSerializer.Deserialize<PayPalErrorResponse>(content, ResponseJsonOptions);
        }
        catch
        {
            // Non-JSON error body.
        }

        var issues = error?.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrWhiteSpace(i)).Cast<string>().ToList()
            ?? new List<string>();
        var descriptions = error?.Details?.Select(d => d.Description).Where(d => !string.IsNullOrWhiteSpace(d)).Cast<string>().ToList()
            ?? new List<string>();

        var name = error?.Name ?? "PAYPAL_ERROR";
        var message = error?.Message ?? $"PayPal returned HTTP {statusCode}.";
        if (descriptions.Count > 0)
        {
            message = $"{message} {string.Join(" ", descriptions)}";
        }

        return new PayPalApiException(statusCode, name, message, issues, descriptions, error?.DebugId);
    }

    private static T? Deserialize<T>(string content) where T : class
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(content, ResponseJsonOptions);
        }
        catch (JsonException ex)
        {
            throw new PaymentProcessingException("PayPal returned an unreadable response.", innerException: ex);
        }
    }

    private static string FormatAmount(decimal amount, string currency)
    {
        var rounded = decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
        return ZeroDecimalCurrencies.Contains(currency)
            ? decimal.Round(rounded, 0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)
            : rounded.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static decimal? ParseDecimal(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static string OnlyDigits(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsDigit(c))
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static string BuildCustomerReference(string shopperId)
    {
        var source = shopperId ?? "shopper";
        var sanitized = new StringBuilder(source.Length);
        foreach (var c in source)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
            {
                sanitized.Append(c);
            }
            else
            {
                sanitized.Append('-');
            }
        }

        var prefix = sanitized.ToString().Trim('-');
        if (prefix.Length > 40)
        {
            prefix = prefix.Substring(0, 40);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        var suffix = Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 8);
        return string.IsNullOrWhiteSpace(prefix) ? $"shopper-{suffix}" : $"{prefix}-{suffix}";
    }

    private static string TruncateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return Guid.NewGuid().ToString("N");
        }

        if (key.Length <= 108)
        {
            return key;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void ParseExpiry(string? expiry, out int? month, out int? year)
    {
        month = null;
        year = null;
        if (string.IsNullOrWhiteSpace(expiry))
        {
            return;
        }

        var parts = expiry.Split('-');
        if (parts.Length >= 2 && int.TryParse(parts[0], out var y) && int.TryParse(parts[1], out var m))
        {
            year = y;
            month = m;
        }
    }

    private sealed record PayPalHttpResult(int StatusCode, string Body);
}
