using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient = new();
    private readonly IOptionsMonitor<PayPalOptions> _options;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _cachedToken;
    private DateTimeOffset _cachedTokenExpiry = DateTimeOffset.MinValue;
    private string? _cachedBaseUrl;

    public PayPalClient(IOptionsMonitor<PayPalOptions> options)
    {
        _options = options;
    }

    private string GetBaseUrl()
    {
        var options = _options.CurrentValue;
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            return options.BaseUrl.TrimEnd('/');
        }

        var environment = options.Environment?.Trim();
        if (string.Equals(environment, "live", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(environment, "production", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.paypal.com";
        }

        return "https://api-m.sandbox.paypal.com";
    }

    private PayPalOptions GetRequiredOptions()
    {
        var options = _options.CurrentValue;
        if (string.IsNullOrWhiteSpace(options.ClientId) || string.IsNullOrWhiteSpace(options.ClientSecret))
        {
            throw new PaymentOperationException("PayPal client credentials are not configured.", 500, "PAYPAL_CONFIGURATION");
        }
        return options;
    }

    private string GetCurrency(string? fallback = null)
    {
        var currency = _options.CurrentValue.Currency;
        if (!string.IsNullOrWhiteSpace(currency))
        {
            return currency.Trim();
        }
        if (!string.IsNullOrWhiteSpace(fallback))
        {
            return fallback!;
        }
        throw new PaymentOperationException("PayPal currency is not configured.", 500, "PAYPAL_CONFIGURATION");
    }

    private async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var baseUrl = GetBaseUrl();
        var currentToken = _cachedToken;
        if (!forceRefresh && !string.IsNullOrEmpty(currentToken) &&
            string.Equals(_cachedBaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase) &&
            DateTimeOffset.UtcNow < _cachedTokenExpiry.AddSeconds(-60))
        {
            return currentToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && !string.IsNullOrEmpty(_cachedToken) &&
                string.Equals(_cachedBaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase) &&
                DateTimeOffset.UtcNow < _cachedTokenExpiry.AddSeconds(-60))
            {
                return _cachedToken!;
            }

            var options = GetRequiredOptions();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token");
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ClientId}:{options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw CreateApiException((int)response.StatusCode, body);
            }

            var tokenResponse = JsonSerializer.Deserialize<PayPalTokenResponse>(body, JsonOptions);
            if (tokenResponse == null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                throw new PaymentOperationException("PayPal did not return an access token.", 502, "PAYPAL_TOKEN_ERROR");
            }

            _cachedToken = tokenResponse.AccessToken;
            _cachedBaseUrl = baseUrl;
            _cachedTokenExpiry = DateTimeOffset.UtcNow.AddSeconds(Math.Max(tokenResponse.ExpiresIn, 60));
            return _cachedToken!;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateToken()
    {
        _cachedToken = null;
        _cachedTokenExpiry = DateTimeOffset.MinValue;
    }

    private async Task<T?> SendJsonAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        bool preferRepresentation,
        bool enforceIso8601,
        CancellationToken cancellationToken)
    {
        var baseUrl = GetBaseUrl();
        var uri = baseUrl + (path.StartsWith('/') ? path : "/" + path);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(attempt > 0, cancellationToken);
            using var request = new HttpRequestMessage(method, uri);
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
            if (enforceIso8601)
            {
                request.Headers.TryAddWithoutValidation("PayPal-Enforce-ISO8601-Format", "true");
            }

            if (body != null)
            {
                var json = JsonSerializer.Serialize(body, JsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            else if (method == HttpMethod.Post || method == HttpMethod.Put || method == HttpMethod.Patch)
            {
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0)
            {
                InvalidateToken();
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw CreateApiException((int)response.StatusCode, responseBody);
            }

            if (response.StatusCode == System.Net.HttpStatusCode.NoContent || string.IsNullOrWhiteSpace(responseBody))
            {
                return default;
            }

            try
            {
                return JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new PaymentOperationException($"PayPal returned an unreadable response: {ex.Message}", 502, "PAYPAL_INVALID_RESPONSE");
            }
        }

        throw new PaymentOperationException("PayPal authentication failed.", 502, "PAYPAL_AUTHENTICATION");
    }

    private static PayPalApiException CreateApiException(int statusCode, string responseBody)
    {
        PayPalErrorResponse? error = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                error = JsonSerializer.Deserialize<PayPalErrorResponse>(responseBody, JsonOptions);
            }
        }
        catch
        {
            // Keep the fallback message below.
        }

        var issues = new List<string>();
        var descriptions = new List<string>();
        if (error?.Details != null)
        {
            foreach (var detail in error.Details)
            {
                if (!string.IsNullOrWhiteSpace(detail.Issue)) issues.Add(detail.Issue!);
                if (!string.IsNullOrWhiteSpace(detail.Description)) descriptions.Add(detail.Description!);
                else if (!string.IsNullOrWhiteSpace(detail.Issue)) descriptions.Add(detail.Issue!);
            }
        }

        var message = descriptions.Count > 0
            ? string.Join("; ", descriptions)
            : (!string.IsNullOrWhiteSpace(error?.Message) ? error!.Message! : $"PayPal request failed with HTTP {statusCode}.");

        return new PayPalApiException(statusCode, error?.Name, message, issues, error?.DebugId);
    }

    public async Task<PayPalAuthorizationResult> CreateAuthorizationAsync(
        string? vaultId,
        PayPalCardDetails? card,
        decimal amount,
        string currency,
        string referenceId,
        string invoiceId,
        string customId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var paymentSource = new PayPalPaymentSourceRequest();
        if (!string.IsNullOrWhiteSpace(vaultId))
        {
            paymentSource.Card = new PayPalCardRequest { VaultId = vaultId };
        }
        else if (card != null)
        {
            paymentSource.Card = MapCardRequest(card);
        }
        else
        {
            throw new PaymentOperationException("A card or saved payment method is required.", 400, "PAYMENT_SOURCE_REQUIRED");
        }

        var orderRequest = new PayPalOrderRequest
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new List<PayPalPurchaseUnitRequest>
            {
                new()
                {
                    ReferenceId = referenceId,
                    InvoiceId = invoiceId,
                    CustomId = customId,
                    Amount = new PayPalMoneyRequest
                    {
                        CurrencyCode = currency,
                        Value = FormatAmount(amount)
                    }
                }
            },
            PaymentSource = paymentSource
        };

        var response = await SendJsonAsync<PayPalOrderResponse>(
            HttpMethod.Post,
            "/v2/checkout/orders",
            orderRequest,
            requestId,
            preferRepresentation: true,
            enforceIso8601: false,
            cancellationToken);

        if (response == null || string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException("PayPal did not return an order id.", 502, "PAYPAL_INVALID_RESPONSE");
        }

        var approvalLink = response.Links?.FirstOrDefault(l => string.Equals(l.Rel, "approve", StringComparison.OrdinalIgnoreCase))?.Href;
        if (string.Equals(response.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                "PayPal requires the shopper to approve this card payment in a browser (3D Secure/payer action). The payment was not authorized.",
                422,
                "PAYER_ACTION_REQUIRED");
        }

        var authorization = response.PurchaseUnits?
            .SelectMany(p => p.Payments?.Authorizations ?? new List<PayPalAuthorizationResponse>())
            .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Id));

        if (authorization == null)
        {
            if (!string.IsNullOrWhiteSpace(approvalLink))
            {
                throw new PaymentOperationException(
                    "PayPal requires the shopper to approve this card payment in a browser (3D Secure/payer action). The payment was not authorized.",
                    422,
                    "PAYER_ACTION_REQUIRED");
            }
            throw new PaymentOperationException(
                $"PayPal did not return an authorization for order {response.Id} (status: {response.Status ?? "unknown"}).",
                502,
                "PAYPAL_AUTHORIZATION_MISSING");
        }

        return new PayPalAuthorizationResult
        {
            PayPalOrderId = response.Id,
            AuthorizationId = authorization.Id!,
            AuthorizationStatus = authorization.Status ?? "CREATED",
            ExpiresAt = ParseDate(authorization.ExpirationTime),
            CardBrand = response.PaymentSource?.Card?.Brand,
            CardLast4 = response.PaymentSource?.Card?.LastDigits,
            Currency = authorization.Amount?.CurrencyCode ?? currency,
            Amount = ParseMoney(authorization.Amount) ?? amount,
            OrderStatus = response.Status,
            PayerActionUrl = approvalLink
        };
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var captureRequest = new PayPalCaptureRequest
        {
            Amount = new PayPalMoneyRequest
            {
                CurrencyCode = currency,
                Value = FormatAmount(amount)
            },
            InvoiceId = invoiceId,
            FinalCapture = true
        };

        var response = await SendJsonAsync<PayPalCaptureResponse>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            captureRequest,
            requestId,
            preferRepresentation: true,
            enforceIso8601: false,
            cancellationToken);

        if (response == null || string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException("PayPal did not return a capture id.", 502, "PAYPAL_INVALID_RESPONSE");
        }

        var capturedAmount = ParseMoney(response.Amount) ?? amount;
        var breakdown = response.SellerReceivableBreakdown;
        return new PayPalCaptureResult
        {
            CaptureId = response.Id!,
            Status = response.Status ?? "COMPLETED",
            Amount = capturedAmount,
            Currency = response.Amount?.CurrencyCode ?? currency,
            GrossAmount = ParseMoney(breakdown?.GrossAmount) ?? capturedAmount,
            PayPalFee = ParseMoney(breakdown?.PayPalFee),
            NetAmount = ParseMoney(breakdown?.NetAmount)
        };
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var request = new PayPalReauthorizeRequest
        {
            Amount = new PayPalMoneyRequest
            {
                CurrencyCode = currency,
                Value = FormatAmount(amount)
            }
        };

        var response = await SendJsonAsync<PayPalAuthorizationResponse>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            request,
            requestId,
            preferRepresentation: true,
            enforceIso8601: false,
            cancellationToken);

        if (response == null)
        {
            throw new PaymentOperationException("PayPal did not return a reauthorization response.", 502, "PAYPAL_INVALID_RESPONSE");
        }

        return new PayPalAuthorizationResult
        {
            AuthorizationId = string.IsNullOrWhiteSpace(response.Id) ? authorizationId : response.Id!,
            AuthorizationStatus = response.Status ?? "CREATED",
            ExpiresAt = ParseDate(response.ExpirationTime),
            Currency = response.Amount?.CurrencyCode ?? currency,
            Amount = ParseMoney(response.Amount) ?? amount
        };
    }

    public async Task VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        await SendJsonAsync<PayPalAuthorizationResponse>(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            requestId,
            preferRepresentation: true,
            enforceIso8601: false,
            cancellationToken);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string requestId,
        string? note,
        string? customId,
        CancellationToken cancellationToken = default)
    {
        var request = new PayPalRefundRequest
        {
            Amount = amount.HasValue
                ? new PayPalMoneyRequest
                {
                    CurrencyCode = currency,
                    Value = FormatAmount(amount.Value)
                }
                : null,
            NoteToPayer = string.IsNullOrWhiteSpace(note) ? null : note,
            CustomId = string.IsNullOrWhiteSpace(customId) ? null : customId
        };

        var response = await SendJsonAsync<PayPalRefundResponse>(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            request,
            requestId,
            preferRepresentation: true,
            enforceIso8601: false,
            cancellationToken);

        if (response == null || string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException("PayPal did not return a refund id.", 502, "PAYPAL_INVALID_RESPONSE");
        }

        var breakdown = response.SellerPayableBreakdown;
        return new PayPalRefundResult
        {
            RefundId = response.Id!,
            Status = response.Status ?? "COMPLETED",
            Amount = ParseMoney(response.Amount) ?? amount ?? 0m,
            Currency = response.Amount?.CurrencyCode ?? currency,
            PayPalFee = ParseMoney(breakdown?.PayPalFee),
            NetAmount = ParseMoney(breakdown?.NetAmount),
            TotalRefundedAmount = ParseMoney(breakdown?.TotalRefundedAmount)
        };
    }

    public async Task<PayPalSavedCardResult> SaveCardAsync(
        PayPalCardDetails card,
        string? customerId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var setupRequest = new PayPalSetupTokenRequest
        {
            PaymentSource = new PayPalPaymentSourceRequest
            {
                Card = MapCardRequest(card)
            },
            Customer = string.IsNullOrWhiteSpace(customerId)
                ? null
                : new PayPalCustomerRequest { Id = customerId }
        };

        var setupResponse = await SendJsonAsync<PayPalSetupTokenResponse>(
            HttpMethod.Post,
            "/v3/vault/setup-tokens",
            setupRequest,
            requestId,
            preferRepresentation: false,
            enforceIso8601: false,
            cancellationToken);

        if (setupResponse == null || string.IsNullOrWhiteSpace(setupResponse.Id))
        {
            throw new PaymentOperationException("PayPal did not return a setup token.", 502, "PAYPAL_INVALID_RESPONSE");
        }

        if (string.Equals(setupResponse.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                "PayPal requires the shopper to approve saving this card in a browser (3D Secure/payer action). The card was not saved.",
                422,
                "PAYER_ACTION_REQUIRED");
        }

        if (!string.Equals(setupResponse.Status, "APPROVED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                $"PayPal did not approve saving this card (setup token status: {setupResponse.Status ?? "unknown"}).",
                422,
                "SETUP_TOKEN_NOT_APPROVED");
        }

        var resolvedCustomerId = setupResponse.Customer?.Id ?? customerId;
        var paymentTokenRequest = new PayPalPaymentTokenRequest
        {
            PaymentSource = new PayPalPaymentSourceRequest
            {
                Token = new PayPalTokenRequest
                {
                    Id = setupResponse.Id!,
                    Type = "SETUP_TOKEN"
                }
            }
        };

        var paymentTokenResponse = await SendJsonAsync<PayPalPaymentTokenResponse>(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            paymentTokenRequest,
            AppendSuffix(requestId, "-token"),
            preferRepresentation: false,
            enforceIso8601: false,
            cancellationToken);

        if (paymentTokenResponse == null || string.IsNullOrWhiteSpace(paymentTokenResponse.Id))
        {
            throw new PaymentOperationException("PayPal did not return a saved payment token.", 502, "PAYPAL_INVALID_RESPONSE");
        }

        var setupCard = setupResponse.PaymentSource?.Card;
        var tokenCard = paymentTokenResponse.PaymentSource?.Card;
        return new PayPalSavedCardResult
        {
            VaultId = paymentTokenResponse.Id!,
            CustomerId = paymentTokenResponse.Customer?.Id ?? resolvedCustomerId,
            Brand = tokenCard?.Brand ?? setupCard?.Brand,
            Last4 = tokenCard?.LastDigits ?? setupCard?.LastDigits,
            Expiry = tokenCard?.Expiry ?? setupCard?.Expiry ?? card.Expiry,
            CardholderName = tokenCard?.Name ?? setupCard?.Name ?? card.Name
        };
    }

    public async Task DeletePaymentTokenAsync(
        string vaultId,
        CancellationToken cancellationToken = default)
    {
        await SendJsonAsync<object>(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(vaultId)}",
            null,
            null,
            preferRepresentation: false,
            enforceIso8601: false,
            cancellationToken);
    }

    public async Task<PayPalTransactionSearchPage> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var start = from.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var end = to.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var path = "/v1/reporting/transactions" +
            $"?start_date={Uri.EscapeDataString(start)}" +
            $"&end_date={Uri.EscapeDataString(end)}" +
            $"&fields=all&page_size={pageSize}&page={page}";

        var response = await SendJsonAsync<PayPalTransactionSearchResponse>(
            HttpMethod.Get,
            path,
            null,
            null,
            preferRepresentation: false,
            enforceIso8601: true,
            cancellationToken);

        var result = new PayPalTransactionSearchPage
        {
            Page = response?.Page ?? page,
            TotalPages = response?.TotalPages ?? 0,
            TotalItems = response?.TotalItems ?? 0
        };

        if (response?.TransactionDetails == null)
        {
            return result;
        }

        foreach (var detail in response.TransactionDetails)
        {
            var info = detail.TransactionInfo;
            if (info == null || string.IsNullOrWhiteSpace(info.TransactionId))
            {
                continue;
            }

            result.Transactions.Add(new PayPalTransactionRecord
            {
                TransactionId = info.TransactionId!,
                TransactionStatus = info.TransactionStatus,
                TransactionEventCode = info.TransactionEventCode,
                InitiationDate = ParseDate(info.TransactionInitiationDate),
                UpdatedDate = ParseDate(info.TransactionUpdatedDate),
                Amount = ParseMoney(info.TransactionAmount),
                Currency = info.TransactionAmount?.CurrencyCode,
                FeeAmount = ParseMoney(info.FeeAmount),
                InvoiceId = info.InvoiceId,
                CustomField = info.CustomField ?? info.CustomId,
                PayPalReferenceId = info.PayPalReferenceId,
                ReferenceIdType = info.PayPalReferenceIdType,
                InstrumentType = info.InstrumentType,
                InstrumentSubType = info.InstrumentSubType
            });
        }

        return result;
    }

    private static PayPalCardRequest MapCardRequest(PayPalCardDetails card)
    {
        var address = card.BillingAddress;
        return new PayPalCardRequest
        {
            Number = card.Number,
            Expiry = card.Expiry,
            SecurityCode = card.SecurityCode,
            Name = card.Name,
            BillingAddress = new PayPalBillingAddressRequest
            {
                AddressLine1 = string.IsNullOrWhiteSpace(address?.AddressLine1) ? "2211 N First Street" : address!.AddressLine1,
                AddressLine2 = address?.AddressLine2,
                AdminArea1 = string.IsNullOrWhiteSpace(address?.AdminArea1) ? "CA" : address!.AdminArea1,
                AdminArea2 = string.IsNullOrWhiteSpace(address?.AdminArea2) ? "San Jose" : address!.AdminArea2,
                PostalCode = string.IsNullOrWhiteSpace(address?.PostalCode) ? "95131" : address!.PostalCode,
                CountryCode = string.IsNullOrWhiteSpace(address?.CountryCode) ? "US" : address!.CountryCode
            }
        };
    }

    private static string FormatAmount(decimal amount) =>
        decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    private static decimal? ParseMoney(PayPalMoneyResponse? money)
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

    private static string AppendSuffix(string requestId, string suffix)
    {
        var combined = requestId + suffix;
        return combined.Length <= 100 ? combined : combined[..100];
    }
}
