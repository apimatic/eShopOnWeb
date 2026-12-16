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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.PayPal;

public class PayPalClient : IPayPalClient
{
    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _cachedToken;
    private DateTimeOffset _cachedTokenExpiresAt = DateTimeOffset.MinValue;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    public PayPalClient(HttpClient httpClient, IOptions<PayPalOptions> options, ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PayPalOrderCreationResult> CreateOrderAsync(
        PayPalCreateOrderRequest request,
        string createRequestId,
        CancellationToken cancellationToken = default)
    {
        var createBody = new CreateOrderRequestDto
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new List<PurchaseUnitRequestDto>
            {
                new()
                {
                    Amount = new MoneyDto
                    {
                        CurrencyCode = request.Currency,
                        Value = FormatMoney(request.Amount)
                    },
                    CustomId = request.CustomId,
                    InvoiceId = request.InvoiceId,
                    Description = request.Description
                }
            }
        };

        var created = await SendAsync<OrderResponseDto>(
            HttpMethod.Post,
            "/v2/checkout/orders",
            createBody,
            createRequestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(created.Id))
        {
            throw new PayPalApiException(502, "ORDER_CREATE_FAILED", "PayPal did not return an order id.");
        }

        return new PayPalOrderCreationResult
        {
            PayPalOrderId = created.Id!,
            OrderStatus = created.Status ?? string.Empty,
            RequiresPayerAction = IsPayerActionRequired(created)
        };
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardSource cardSource,
        decimal amount,
        string currency,
        string authorizeRequestId,
        CancellationToken cancellationToken = default)
    {
        var authorizeBody = new AuthorizeOrderRequestDto
        {
            PaymentSource = new AuthorizePaymentSourceDto
            {
                Card = BuildCardSource(cardSource)
            }
        };

        var authorized = await SendAsync<OrderResponseDto>(
            HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize",
            authorizeBody,
            authorizeRequestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        var orderId = authorized.Id ?? payPalOrderId;
        if (IsPayerActionRequired(authorized))
        {
            return new PayPalAuthorizationResult
            {
                PayPalOrderId = orderId,
                OrderStatus = authorized.Status ?? "PAYER_ACTION_REQUIRED",
                Amount = amount,
                Currency = currency,
                RequiresPayerAction = true
            };
        }

        var authorization = authorized.PurchaseUnits?
            .SelectMany(p => p.Payments?.Authorizations ?? new List<AuthorizationDto>())
            .FirstOrDefault();

        if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            throw new PayPalApiException(
                422,
                "AUTHORIZATION_MISSING",
                $"PayPal returned order status '{authorized.Status}' without an authorization.");
        }

        return new PayPalAuthorizationResult
        {
            PayPalOrderId = orderId,
            AuthorizationId = authorization.Id!,
            AuthorizationStatus = authorization.Status ?? string.Empty,
            OrderStatus = authorized.Status ?? string.Empty,
            Amount = ParseMoney(authorization.Amount) ?? amount,
            Currency = authorization.Amount?.CurrencyCode ?? currency,
            AuthorizationCreatedAt = ParseDate(authorization.CreateTime),
            AuthorizationExpiresAt = ParseDate(authorization.ExpirationTime),
            CardLast4 = authorized.PaymentSource?.Card?.LastDigits,
            CardBrand = authorized.PaymentSource?.Card?.Brand,
            RequiresPayerAction = string.Equals(authorized.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase)
        };
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new CaptureRequestDto
        {
            Amount = new MoneyDto
            {
                CurrencyCode = currency,
                Value = FormatMoney(amount)
            },
            FinalCapture = true,
            InvoiceId = invoiceId
        };

        var capture = await SendAsync<CaptureDto>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(capture.Id))
        {
            throw new PayPalApiException(502, "CAPTURE_FAILED", "PayPal did not return a capture id.");
        }

        return new PayPalCaptureResult
        {
            CaptureId = capture.Id!,
            Status = capture.Status ?? string.Empty,
            Amount = ParseMoney(capture.Amount) ?? amount,
            Currency = capture.Amount?.CurrencyCode ?? currency,
            GrossAmount = ParseMoney(capture.SellerReceivableBreakdown?.GrossAmount),
            PayPalFee = ParseMoney(capture.SellerReceivableBreakdown?.PayPalFee),
            NetAmount = ParseMoney(capture.SellerReceivableBreakdown?.NetAmount),
            CreatedAt = ParseDate(capture.CreateTime),
            UpdatedAt = ParseDate(capture.UpdateTime)
        };
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new ReauthorizeRequestDto
        {
            Amount = new MoneyDto
            {
                CurrencyCode = currency,
                Value = FormatMoney(amount)
            }
        };

        var authorization = await SendAsync<AuthorizationDto>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(authorization.Id))
        {
            throw new PayPalApiException(502, "REAUTHORIZE_FAILED", "PayPal did not return an authorization id.");
        }

        return new PayPalAuthorizationResult
        {
            AuthorizationId = authorization.Id!,
            AuthorizationStatus = authorization.Status ?? string.Empty,
            Amount = ParseMoney(authorization.Amount) ?? amount,
            Currency = authorization.Amount?.CurrencyCode ?? currency,
            AuthorizationCreatedAt = ParseDate(authorization.CreateTime),
            AuthorizationExpiresAt = ParseDate(authorization.ExpirationTime)
        };
    }

    public async Task<PayPalAuthorizationResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var (statusCode, content) = await SendRawAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            body: null,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        if (statusCode == 204 || string.IsNullOrWhiteSpace(content))
        {
            return new PayPalAuthorizationResult
            {
                AuthorizationId = authorizationId,
                AuthorizationStatus = "VOIDED",
                OrderStatus = "VOIDED"
            };
        }

        var authorization = JsonSerializer.Deserialize<AuthorizationDto>(content, JsonOptions);
        return new PayPalAuthorizationResult
        {
            AuthorizationId = authorization?.Id ?? authorizationId,
            AuthorizationStatus = authorization?.Status ?? "VOIDED",
            OrderStatus = authorization?.Status ?? "VOIDED",
            Amount = ParseMoney(authorization?.Amount) ?? 0m,
            Currency = authorization?.Amount?.CurrencyCode ?? string.Empty,
            AuthorizationCreatedAt = ParseDate(authorization?.CreateTime),
            AuthorizationExpiresAt = ParseDate(authorization?.ExpirationTime)
        };
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string? invoiceId,
        string? customId,
        string? noteToPayer,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new RefundRequestDto
        {
            Amount = amount.HasValue
                ? new MoneyDto
                {
                    CurrencyCode = currency,
                    Value = FormatMoney(amount.Value)
                }
                : null,
            InvoiceId = invoiceId,
            CustomId = customId,
            NoteToPayer = noteToPayer
        };

        var refund = await SendAsync<RefundDto>(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(refund.Id))
        {
            throw new PayPalApiException(502, "REFUND_FAILED", "PayPal did not return a refund id.");
        }

        return new PayPalRefundResult
        {
            RefundId = refund.Id!,
            Status = refund.Status ?? string.Empty,
            Amount = ParseMoney(refund.Amount) ?? amount ?? 0m,
            Currency = refund.Amount?.CurrencyCode ?? currency,
            TotalRefundedAmount = ParseMoney(refund.SellerPayableBreakdown?.TotalRefundedAmount),
            PayPalFee = ParseMoney(refund.SellerPayableBreakdown?.PayPalFee),
            NetAmount = ParseMoney(refund.SellerPayableBreakdown?.NetAmount),
            CreatedAt = ParseDate(refund.CreateTime)
        };
    }

    public async Task<PayPalVaultResult> CreatePaymentTokenAsync(
        PayPalVaultCardRequest card,
        string merchantCustomerId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new VaultPaymentTokenRequestDto
        {
            Customer = new VaultCustomerDto
            {
                MerchantCustomerId = merchantCustomerId
            },
            PaymentSource = new VaultPaymentSourceDto
            {
                Card = new VaultCardDto
                {
                    Name = card.Name,
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = BuildAddress(card.BillingAddress)
                }
            }
        };

        var token = await SendAsync<VaultPaymentTokenResponseDto>(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            body,
            requestId,
            preferRepresentation: false,
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(token.Id))
        {
            throw new PayPalApiException(502, "VAULT_FAILED", "PayPal did not return a payment token id.");
        }

        return new PayPalVaultResult
        {
            TokenId = token.Id!,
            Last4 = token.PaymentSource?.Card?.LastDigits,
            Brand = token.PaymentSource?.Card?.Brand,
            Expiry = token.PaymentSource?.Card?.Expiry,
            CardholderName = token.PaymentSource?.Card?.Name,
            CustomerId = token.Customer?.Id,
            RequiresPayerAction = (token.Links ?? new List<LinkDto>()).Any(l =>
                string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.Rel, "approve", StringComparison.OrdinalIgnoreCase))
        };
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default)
    {
        await SendRawAsync(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
            body: null,
            requestId: null,
            preferRepresentation: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayPalTransactionSearchPage> SearchTransactionsAsync(
        DateTimeOffset startDate,
        DateTimeOffset endDate,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var start = startDate.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var end = endDate.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var path = "/v1/reporting/transactions" +
                   $"?start_date={Uri.EscapeDataString(start)}" +
                   $"&end_date={Uri.EscapeDataString(end)}" +
                   "&fields=all" +
                   $"&page_size={pageSize}" +
                   $"&page={page}";

        var response = await SendAsync<TransactionSearchResponseDto>(
            HttpMethod.Get,
            path,
            body: null,
            requestId: null,
            preferRepresentation: false,
            cancellationToken).ConfigureAwait(false);

        var transactions = (response.TransactionDetails ?? new List<TransactionDetailDto>())
            .Where(d => d.TransactionInfo is not null)
            .Select(d =>
            {
                var info = d.TransactionInfo!;
                return new PayPalTransaction
                {
                    TransactionId = info.TransactionId,
                    PayPalReferenceId = info.PayPalReferenceId,
                    ReferenceIdType = info.PayPalReferenceIdType,
                    EventCode = info.TransactionEventCode,
                    Status = info.TransactionStatus,
                    Amount = ParseMoney(info.TransactionAmount),
                    Currency = info.TransactionAmount?.CurrencyCode,
                    FeeAmount = ParseMoney(info.FeeAmount),
                    FeeCurrency = info.FeeAmount?.CurrencyCode,
                    InitiationDate = ParseDate(info.TransactionInitiationDate),
                    UpdatedDate = ParseDate(info.TransactionUpdatedDate),
                    InvoiceId = info.InvoiceId,
                    CustomId = info.CustomField,
                    InstrumentType = info.InstrumentType,
                    InstrumentSubType = info.InstrumentSubType
                };
            })
            .ToList();

        return new PayPalTransactionSearchPage
        {
            Transactions = transactions,
            TotalItems = response.TotalItems,
            TotalPages = response.TotalPages,
            Page = response.Page
        };
    }

    private CardSourceDto BuildCardSource(PayPalCardSource card)
    {
        if (!string.IsNullOrWhiteSpace(card.VaultId))
        {
            return new CardSourceDto
            {
                VaultId = card.VaultId,
                StoredCredential = new StoredCredentialDto
                {
                    PaymentInitiator = "CUSTOMER",
                    PaymentType = "ONE_TIME",
                    Usage = string.IsNullOrWhiteSpace(card.StoredCredentialUsage) ? "FIRST" : card.StoredCredentialUsage
                }
            };
        }

        return new CardSourceDto
        {
            Name = card.Name,
            Number = card.Number,
            Expiry = card.Expiry,
            SecurityCode = card.SecurityCode,
            BillingAddress = BuildAddress(card.BillingAddress)
        };
    }

    private static AddressDto? BuildAddress(PayPalAddress? address)
    {
        if (address is null || string.IsNullOrWhiteSpace(address.CountryCode))
        {
            return null;
        }

        return new AddressDto
        {
            AddressLine1 = address.AddressLine1,
            AddressLine2 = address.AddressLine2,
            AdminArea2 = address.City,
            AdminArea1 = address.State,
            PostalCode = address.PostalCode,
            CountryCode = address.CountryCode
        };
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        var (_, content) = await SendRawAsync(method, path, body, requestId, preferRepresentation, cancellationToken)
            .ConfigureAwait(false);

        var result = JsonSerializer.Deserialize<T>(content, JsonOptions);
        if (result is null)
        {
            throw new PayPalApiException(502, "INVALID_RESPONSE", "PayPal returned an empty response.");
        }

        return result;
    }

    private async Task<(int StatusCode, string Content)> SendRawAsync(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        var baseUrl = _options.ResolveBaseUrl();
        var url = $"{baseUrl}{path}";

        using var request = new HttpRequestMessage(method, url);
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

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var statusCode = (int)response.StatusCode;

        _logger.LogInformation(
            "PayPal {Method} {Path} returned HTTP {StatusCode}",
            method.Method,
            path.Split('?')[0],
            statusCode);

        if (!response.IsSuccessStatusCode)
        {
            throw BuildException(statusCode, response.ReasonPhrase, content);
        }

        return (statusCode, content);
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_cachedToken) && DateTimeOffset.UtcNow < _cachedTokenExpiresAt)
        {
            return _cachedToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrWhiteSpace(_cachedToken) && DateTimeOffset.UtcNow < _cachedTokenExpiresAt)
            {
                return _cachedToken!;
            }

            if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
            {
                throw new InvalidOperationException("PayPal client credentials are not configured.");
            }

            var baseUrl = _options.ResolveBaseUrl();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token");
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "PayPal OAuth token request returned HTTP {StatusCode}",
                (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                throw BuildException((int)response.StatusCode, response.ReasonPhrase, content);
            }

            var token = JsonSerializer.Deserialize<OAuthTokenResponseDto>(content, JsonOptions);
            if (token is null || string.IsNullOrWhiteSpace(token.AccessToken))
            {
                throw new PayPalApiException(502, "OAUTH_FAILED", "PayPal returned no access token.");
            }

            var lifetime = token.ExpiresIn > 0 ? token.ExpiresIn : 300;
            var safetySeconds = Math.Min(60, Math.Max(5, lifetime / 4));
            _cachedToken = token.AccessToken;
            _cachedTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetime - safetySeconds);
            return _cachedToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static PayPalApiException BuildException(int statusCode, string? reasonPhrase, string content)
    {
        try
        {
            var error = JsonSerializer.Deserialize<ErrorResponseDto>(content, JsonOptions);
            if (error is not null)
            {
                var issues = (error.Details ?? new List<ErrorDetailDto>())
                    .Select(d =>
                    {
                        if (string.IsNullOrWhiteSpace(d.Description))
                        {
                            return d.Issue ?? string.Empty;
                        }

                        return string.IsNullOrWhiteSpace(d.Issue)
                            ? d.Description!
                            : $"{d.Issue}: {d.Description}";
                    })
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();

                return new PayPalApiException(
                    statusCode,
                    error.Name ?? $"HTTP_{statusCode}",
                    error.Message ?? reasonPhrase ?? "PayPal request failed.",
                    error.DebugId,
                    issues);
            }
        }
        catch (JsonException)
        {
        }

        return new PayPalApiException(
            statusCode,
            $"HTTP_{statusCode}",
            reasonPhrase ?? "PayPal request failed.");
    }

    private static bool IsPayerActionRequired(OrderResponseDto order)
    {
        if (string.Equals(order.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return (order.Links ?? new List<LinkDto>()).Any(l =>
            string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase));
    }

    private static decimal? ParseMoney(MoneyDto? money)
    {
        if (money is null || string.IsNullOrWhiteSpace(money.Value))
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

    private static string FormatMoney(decimal amount)
    {
        return Math.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    }
}
