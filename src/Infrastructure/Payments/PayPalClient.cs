using System;
using System.Collections.Generic;
using System.Globalization;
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
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly HttpClient _httpClient;

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _cachedToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(
        PayPalOptions options,
        ILogger<PayPalClient> logger)
    {
        _options = options;
        _logger = logger;
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    }

    public async Task<PayPalAuthorizationResult> CreateOrderAndAuthorizeAsync(
        PayPalOrderRequest request,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var card = new PayPalCardRequestDto();
        if (!string.IsNullOrWhiteSpace(request.VaultId))
        {
            card.VaultId = request.VaultId;
        }
        else if (request.Card is not null)
        {
            card.Name = request.Card.Name;
            card.Number = request.Card.Number;
            card.Expiry = request.Card.Expiry;
            card.SecurityCode = request.Card.SecurityCode;
            card.BillingAddress = MapAddress(request.Card.BillingAddress);
        }

        var body = new PayPalCreateOrderRequestDto
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new List<PayPalPurchaseUnitRequestDto>
            {
                new()
                {
                    ReferenceId = "default",
                    Amount = ToMoney(request.Amount, request.Currency),
                    CustomId = request.CustomId,
                    InvoiceId = string.IsNullOrWhiteSpace(request.InvoiceId) ? null : request.InvoiceId,
                    Description = request.Description
                }
            },
            PaymentSource = new PayPalPaymentSourceRequestDto { Card = card }
        };

        var response = await SendAsync(
            HttpMethod.Post,
            "/v2/checkout/orders",
            body,
            requestId,
            "return=representation",
            cancellationToken);

        var order = Deserialize<PayPalOrderResponseDto>(response.Body, "create order");
        if (order is null || string.IsNullOrWhiteSpace(order.Id))
        {
            throw new PaymentException(502, "PayPal did not return an order id.");
        }

        if (RequiresPayerAction(order))
        {
            throw new PaymentException(
                409,
                "PayPal requires the shopper to approve this card payment in a browser. This integration does not support a browser approval round-trip.");
        }

        var authorization = FindAuthorization(order);
        if (authorization is null)
        {
            var authorizeResponse = await SendAsync(
                HttpMethod.Post,
                $"/v2/checkout/orders/{Escape(order.Id)}/authorize",
                new { },
                requestId,
                "return=representation",
                cancellationToken);

            order = Deserialize<PayPalOrderResponseDto>(authorizeResponse.Body, "authorize order");
            if (order is null || string.IsNullOrWhiteSpace(order.Id))
            {
                throw new PaymentException(502, "PayPal did not return an order id when authorizing.");
            }

            if (RequiresPayerAction(order))
            {
                throw new PaymentException(
                    409,
                    "PayPal requires the shopper to approve this card payment in a browser. This integration does not support a browser approval round-trip.");
            }

            authorization = FindAuthorization(order);
        }

        if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            throw new PaymentException(502, "PayPal did not return an authorization for the order.");
        }

        if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentException(409, "PayPal denied the authorization.");
        }

        var amount = ParseRequiredDecimal(authorization.Amount?.Value, "authorization amount", request.Amount);
        var currency = authorization.Amount?.CurrencyCode ?? request.Currency;

        return new PayPalAuthorizationResult(
            order.Id!,
            order.Status,
            authorization.Id!,
            authorization.Status ?? "CREATED",
            amount,
            currency,
            ParseDate(authorization.CreateTime),
            ParseDate(authorization.ExpirationTime),
            order.PaymentSource?.Card?.LastDigits,
            order.PaymentSource?.Card?.Brand);
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new PayPalCaptureRequestDto
        {
            Amount = ToMoney(amount, currency),
            FinalCapture = true,
            InvoiceId = string.IsNullOrWhiteSpace(invoiceId) ? null : invoiceId
        };

        var response = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Escape(authorizationId)}/capture",
            body,
            requestId,
            "return=representation",
            cancellationToken);

        var capture = Deserialize<PayPalCaptureResponseDto>(response.Body, "capture authorization");
        if (capture is null || string.IsNullOrWhiteSpace(capture.Id))
        {
            throw new PaymentException(502, "PayPal did not return a capture id.");
        }

        var breakdown = capture.SellerReceivableBreakdown;
        var capturedAmount = ParseOptionalDecimal(capture.Amount?.Value)
            ?? ParseOptionalDecimal(breakdown?.GrossAmount?.Value)
            ?? amount;
        var currencyCode = capture.Amount?.CurrencyCode
            ?? breakdown?.GrossAmount?.CurrencyCode
            ?? currency;

        return new PayPalCaptureResult(
            capture.Id!,
            capture.Status ?? "COMPLETED",
            capturedAmount,
            currencyCode,
            ParseOptionalDecimal(breakdown?.GrossAmount?.Value),
            ParseOptionalDecimal(breakdown?.PayPalFee?.Value),
            ParseOptionalDecimal(breakdown?.NetAmount?.Value),
            ParseDate(capture.CreateTime),
            capture.CustomId);
    }

    public async Task<PayPalReauthorizeResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new PayPalReauthorizeRequestDto
        {
            Amount = ToMoney(amount, currency)
        };

        var response = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Escape(authorizationId)}/reauthorize",
            body,
            requestId,
            "return=representation",
            cancellationToken);

        var authorization = Deserialize<PayPalAuthorizationResponseDto>(response.Body, "reauthorize payment");
        if (authorization is null)
        {
            throw new PaymentException(502, "PayPal returned an empty reauthorization response.");
        }

        var amountValue = ParseOptionalDecimal(authorization.Amount?.Value);
        var currencyCode = authorization.Amount?.CurrencyCode ?? currency;

        return new PayPalReauthorizeResult(
            string.IsNullOrWhiteSpace(authorization.Id) ? authorizationId : authorization.Id!,
            authorization.Status ?? "CREATED",
            amountValue,
            currencyCode,
            ParseDate(authorization.CreateTime),
            ParseDate(authorization.ExpirationTime));
    }

    public async Task<PayPalVoidResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Escape(authorizationId)}/void",
            new { },
            requestId,
            "return=representation",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NoContent || string.IsNullOrWhiteSpace(response.Body))
        {
            return new PayPalVoidResult(authorizationId, "VOIDED");
        }

        var authorization = Deserialize<PayPalAuthorizationResponseDto>(response.Body, "void authorization");
        return new PayPalVoidResult(
            string.IsNullOrWhiteSpace(authorization?.Id) ? authorizationId : authorization!.Id!,
            authorization?.Status ?? "VOIDED");
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string customId,
        string? noteToPayer,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new PayPalRefundRequestDto
        {
            Amount = ToMoney(amount, currency),
            CustomId = customId,
            NoteToPayer = noteToPayer
        };

        var response = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Escape(captureId)}/refund",
            body,
            requestId,
            "return=representation",
            cancellationToken);

        var refund = Deserialize<PayPalRefundResponseDto>(response.Body, "refund capture");
        if (refund is null || string.IsNullOrWhiteSpace(refund.Id))
        {
            throw new PaymentException(502, "PayPal did not return a refund id.");
        }

        var breakdown = refund.SellerPayableBreakdown;
        var refundedAmount = ParseOptionalDecimal(refund.Amount?.Value)
            ?? ParseOptionalDecimal(breakdown?.GrossAmount?.Value)
            ?? amount;
        var currencyCode = refund.Amount?.CurrencyCode
            ?? breakdown?.GrossAmount?.CurrencyCode
            ?? currency;

        return new PayPalRefundResult(
            refund.Id!,
            refund.Status ?? "COMPLETED",
            refundedAmount,
            currencyCode,
            ParseOptionalDecimal(breakdown?.GrossAmount?.Value),
            ParseOptionalDecimal(breakdown?.PayPalFee?.Value),
            ParseOptionalDecimal(breakdown?.NetAmount?.Value),
            ParseOptionalDecimal(breakdown?.TotalRefundedAmount?.Value),
            ParseDate(refund.CreateTime));
    }

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        PayPalCardDetails card,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = new PayPalPaymentTokenRequestDto
        {
            PaymentSource = new PayPalPaymentTokenSourceRequestDto
            {
                Card = new PayPalCardRequestDto
                {
                    Name = card.Name,
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = MapAddress(card.BillingAddress)
                }
            }
        };

        var response = await SendAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            body,
            requestId,
            null,
            cancellationToken);

        var token = Deserialize<PayPalPaymentTokenResponseDto>(response.Body, "create payment token");
        if (token is null || string.IsNullOrWhiteSpace(token.Id))
        {
            throw new PaymentException(502, "PayPal did not return a payment token id.");
        }

        var cardResponse = token.PaymentSource?.Card;
        return new PayPalPaymentTokenResult(
            token.Id!,
            token.Customer?.Id,
            cardResponse?.LastDigits,
            cardResponse?.Brand,
            cardResponse?.Expiry,
            cardResponse?.Name,
            cardResponse?.Type);
    }

    public async Task DeletePaymentTokenAsync(
        string tokenId,
        CancellationToken cancellationToken = default)
    {
        await SendAsync(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Escape(tokenId)}",
            null,
            null,
            null,
            cancellationToken);
    }

    public async Task<PayPalTransactionSearchPage> SearchTransactionsAsync(
        DateTimeOffset startDate,
        DateTimeOffset endDate,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var query = string.Join("&", new[]
        {
            $"start_date={Uri.EscapeDataString(FormatDate(startDate))}",
            $"end_date={Uri.EscapeDataString(FormatDate(endDate))}",
            $"page={page.ToString(CultureInfo.InvariantCulture)}",
            $"page_size={pageSize.ToString(CultureInfo.InvariantCulture)}",
            "fields=transaction_info",
            "balance_affecting_records_only=N"
        });

        var response = await SendAsync(
            HttpMethod.Get,
            $"/v1/reporting/transactions?{query}",
            null,
            null,
            null,
            cancellationToken);

        var result = Deserialize<PayPalTransactionSearchResponseDto>(response.Body, "search transactions");
        var transactions = new List<PayPalTransactionInfo>();
        if (result?.TransactionDetails is not null)
        {
            foreach (var detail in result.TransactionDetails)
            {
                var info = detail.TransactionInfo;
                if (info is null)
                {
                    continue;
                }

                transactions.Add(new PayPalTransactionInfo(
                    info.TransactionId ?? string.Empty,
                    info.PayPalReferenceId,
                    info.PayPalReferenceIdType,
                    info.TransactionEventCode,
                    info.TransactionStatus,
                    ParseOptionalDecimal(info.TransactionAmount?.Value),
                    info.TransactionAmount?.CurrencyCode,
                    ParseOptionalDecimal(info.FeeAmount?.Value),
                    ParseDate(info.TransactionInitiationDate),
                    info.InvoiceId,
                    info.CustomField,
                    info.TransactionSubject,
                    info.InstrumentType));
            }
        }

        return new PayPalTransactionSearchPage(
            transactions,
            result?.TotalItems ?? 0,
            result?.TotalPages ?? 0,
            result?.Page ?? page);
    }

    private async Task<PayPalHttpResponse> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        string? prefer,
        CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(method, BuildUrl(path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (!string.IsNullOrWhiteSpace(requestId))
        {
            request.Headers.TryAddWithoutValidation("PayPal-Request-Id", requestId);
        }

        if (!string.IsNullOrWhiteSpace(prefer))
        {
            request.Headers.TryAddWithoutValidation("Prefer", prefer);
        }

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        _logger.LogInformation(
            "PayPal {Method} {Path} returned {StatusCode}",
            method.Method,
            path.Split('?')[0],
            (int)response.StatusCode);

        if (!response.IsSuccessStatusCode)
        {
            throw BuildApiException(method.Method + " " + path.Split('?')[0], response.StatusCode, responseBody);
        }

        return new PayPalHttpResponse(response.StatusCode, responseBody);
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_cachedToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return _cachedToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_cachedToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _cachedToken!;
            }

            string baseUrl;
            try
            {
                _options.Validate();
                baseUrl = _options.ResolveBaseUrl();
            }
            catch (InvalidOperationException ex)
            {
                throw new PaymentException(500, ex.Message);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/v1/oauth2/token", baseUrl));
            var credentials = Convert.ToBase64String(
                Encoding.ASCII.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            _logger.LogInformation(
                "PayPal token request POST /v1/oauth2/token returned {StatusCode}",
                (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                throw BuildApiException("POST /v1/oauth2/token", response.StatusCode, responseBody);
            }

            var tokenResponse = Deserialize<PayPalTokenResponse>(responseBody, "token");
            if (string.IsNullOrWhiteSpace(tokenResponse?.AccessToken))
            {
                throw new PaymentException(502, "PayPal did not return an access token.");
            }

            _cachedToken = tokenResponse.AccessToken;
            var expiresIn = tokenResponse.ExpiresIn ?? 300;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, expiresIn - 60));
            return _cachedToken!;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private string BuildUrl(string path, string? baseUrlOverride = null)
    {
        var baseUrl = baseUrlOverride ?? _options.ResolveBaseUrl();
        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }

        return baseUrl + path;
    }

    private static PayPalAuthorizationResponseDto? FindAuthorization(PayPalOrderResponseDto order)
    {
        if (order.PurchaseUnits is null)
        {
            return null;
        }

        foreach (var unit in order.PurchaseUnits)
        {
            var authorizations = unit.Payments?.Authorizations;
            if (authorizations is not null && authorizations.Count > 0)
            {
                return authorizations[0];
            }
        }

        return null;
    }

    private static bool RequiresPayerAction(PayPalOrderResponseDto order)
    {
        if (string.Equals(order.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (order.Links is not null)
        {
            foreach (var link in order.Links)
            {
                if (string.Equals(link.Rel, "payer-action", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static PayPalAddressDto MapAddress(PayPalBillingAddress address)
    {
        return new PayPalAddressDto
        {
            AddressLine1 = address.AddressLine1,
            AddressLine2 = address.AddressLine2,
            AdminArea1 = address.State,
            AdminArea2 = address.City,
            PostalCode = address.PostalCode,
            CountryCode = address.CountryCode
        };
    }

    private static PayPalMoneyDto ToMoney(decimal amount, string currency)
    {
        return new PayPalMoneyDto
        {
            CurrencyCode = currency,
            Value = amount.ToString("0.00", CultureInfo.InvariantCulture)
        };
    }

    private static string FormatDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed
            : null;
    }

    private static decimal? ParseOptionalDecimal(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return decimal.TryParse(
            value,
            NumberStyles.Number,
            CultureInfo.InvariantCulture,
            out var parsed)
            ? parsed
            : null;
    }

    private static decimal ParseRequiredDecimal(string? value, string fieldName, decimal fallback)
    {
        var parsed = ParseOptionalDecimal(value);
        if (parsed.HasValue)
        {
            return parsed.Value;
        }

        return fallback;
    }

    private static T? Deserialize<T>(string body, string operation) where T : class
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException)
        {
            throw new PaymentException(502, $"PayPal returned an unreadable response while attempting to {operation}.");
        }
    }

    private static PayPalApiException BuildApiException(
        string operation,
        HttpStatusCode statusCode,
        string responseBody)
    {
        string errorName = string.Empty;
        string errorMessage = string.Empty;
        string? debugId = null;
        var issues = new List<string>();

        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                var error = JsonSerializer.Deserialize<PayPalErrorResponse>(responseBody, JsonOptions);
                if (error is not null)
                {
                    errorName = error.Name ?? error.Error ?? string.Empty;
                    errorMessage = error.Message ?? error.ErrorDescription ?? string.Empty;
                    debugId = error.DebugId;

                    if (error.Details is not null)
                    {
                        var descriptions = new List<string>();
                        foreach (var detail in error.Details)
                        {
                            if (!string.IsNullOrWhiteSpace(detail.Issue))
                            {
                                issues.Add(detail.Issue!);
                            }

                            if (!string.IsNullOrWhiteSpace(detail.Description))
                            {
                                descriptions.Add(detail.Description!);
                            }
                        }

                        if (descriptions.Count > 0)
                        {
                            errorMessage = string.IsNullOrWhiteSpace(errorMessage)
                                ? string.Join("; ", descriptions)
                                : errorMessage + " (" + string.Join("; ", descriptions) + ")";
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Do not include raw upstream body in errors; it is not needed and may be sensitive.
            }
        }

        if (string.IsNullOrWhiteSpace(errorName))
        {
            errorName = statusCode.ToString();
        }

        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            errorMessage = "The payment processor returned an error.";
        }

        return new PayPalApiException(
            operation,
            (int)statusCode,
            errorName,
            errorMessage,
            debugId,
            issues);
    }

    private static string Escape(string value)
    {
        return Uri.EscapeDataString(value);
    }

    private sealed record PayPalHttpResponse(HttpStatusCode StatusCode, string Body);
}

