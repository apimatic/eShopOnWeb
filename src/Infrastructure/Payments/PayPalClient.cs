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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAtUtc = DateTimeOffset.MinValue;

    public PayPalClient(HttpClient httpClient, IOptions<PayPalOptions> options, ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;

        ValidateOptions(_options);
        BaseUrl = ResolveBaseUrl(_options);
    }

    private string BaseUrl { get; }

    public async Task<PayPalOrderResult> CreateOrderAsync(
        PayPalCreateOrderRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        var card = new Dictionary<string, object?>();

        if (!string.IsNullOrWhiteSpace(request.Card.VaultId))
        {
            card["vault_id"] = request.Card.VaultId;
            if (request.Card.UseStoredCredential)
            {
                card["stored_credential"] = new Dictionary<string, object?>
                {
                    ["payment_initiator"] = "CUSTOMER",
                    ["payment_type"] = "UNSCHEDULED",
                    ["usage"] = "SUBSEQUENT"
                };
            }
        }
        else
        {
            card["name"] = request.Card.Name;
            card["number"] = request.Card.Number;
            card["expiry"] = request.Card.Expiry;
            card["security_code"] = request.Card.SecurityCode;
            if (request.Card.BillingAddress is not null)
            {
                card["billing_address"] = ToAddressDictionary(request.Card.BillingAddress);
            }
        }

        var body = new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["reference_id"] = request.ReferenceId,
                    ["amount"] = new Dictionary<string, object?>
                    {
                        ["currency_code"] = request.CurrencyCode,
                        ["value"] = PaymentAmounts.Format(request.Amount, request.CurrencyCode)
                    },
                    ["custom_id"] = request.CustomId,
                    ["invoice_id"] = request.InvoiceId,
                    ["description"] = request.Description
                }
            },
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = card
            }
        };

        var json = await SendJsonAsync(
            HttpMethod.Post,
            "/v2/checkout/orders",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        var dto = Deserialize<OrderResponseDto>(json);
        var authorizationDto = dto.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        var links = MapLinks(dto.Links);

        var result = new PayPalOrderResult
        {
            Id = dto.Id ?? string.Empty,
            Intent = dto.Intent,
            Status = dto.Status,
            Links = links,
            CardBrand = dto.PaymentSource?.Card?.Brand,
            CardLast4 = dto.PaymentSource?.Card?.LastDigits,
            Authorization = authorizationDto is null ? null : MapAuthorization(authorizationDto)
        };

        result.RequiresPayerAction =
            result.Authorization is null ||
            string.Equals(dto.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
            links.Any(l =>
                string.Equals(l.Rel, "approve", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase));

        return result;
    }

    public async Task<PayPalAuthorizationResult> GetAuthorizationAsync(
        string authorizationId,
        CancellationToken cancellationToken)
    {
        var json = await SendJsonAsync(
            HttpMethod.Get,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}",
            null,
            null,
            preferRepresentation: true,
            cancellationToken);

        return MapAuthorization(Deserialize<AuthorizationDto>(json));
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currencyCode,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currencyCode,
                ["value"] = PaymentAmounts.Format(amount, currencyCode)
            }
        };

        var json = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        return MapAuthorization(Deserialize<AuthorizationDto>(json));
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currencyCode,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currencyCode,
                ["value"] = PaymentAmounts.Format(amount, currencyCode)
            },
            ["final_capture"] = true
        };

        var json = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        var dto = Deserialize<CaptureResponseDto>(json);
        return new PayPalCaptureResult
        {
            Id = dto.Id ?? string.Empty,
            Status = dto.Status,
            CurrencyCode = dto.Amount?.CurrencyCode ?? dto.SellerReceivableBreakdown?.GrossAmount?.CurrencyCode,
            Amount = ParseMoney(dto.Amount),
            GrossAmount = ParseMoney(dto.SellerReceivableBreakdown?.GrossAmount) ?? ParseMoney(dto.Amount),
            FeeAmount = ParseMoney(dto.SellerReceivableBreakdown?.PayPalFee),
            NetAmount = ParseMoney(dto.SellerReceivableBreakdown?.NetAmount),
            FinalCapture = dto.FinalCapture,
            CreateTime = ParseDate(dto.CreateTime),
            UpdateTime = ParseDate(dto.UpdateTime),
            StatusReason = dto.StatusDetails?.Reason
        };
    }

    public async Task<PayPalAuthorizationResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var json = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            null,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(json))
        {
            return new PayPalAuthorizationResult
            {
                Id = authorizationId,
                Status = "VOIDED"
            };
        }

        return MapAuthorization(Deserialize<AuthorizationDto>(json));
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currencyCode,
        string? noteToPayer,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>();
        if (amount.HasValue)
        {
            body["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currencyCode,
                ["value"] = PaymentAmounts.Format(amount.Value, currencyCode)
            };
        }

        if (!string.IsNullOrWhiteSpace(noteToPayer))
        {
            body["note_to_payer"] = noteToPayer;
        }

        var json = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            body.Count == 0 ? null : body,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        var dto = Deserialize<RefundResponseDto>(json);
        return new PayPalRefundResult
        {
            Id = dto.Id ?? string.Empty,
            Status = dto.Status,
            CurrencyCode = dto.Amount?.CurrencyCode ?? dto.SellerPayableBreakdown?.GrossAmount?.CurrencyCode,
            Amount = ParseMoney(dto.Amount) ?? ParseMoney(dto.SellerPayableBreakdown?.GrossAmount),
            NoteToPayer = dto.NoteToPayer,
            TotalRefundedAmount = ParseMoney(dto.SellerPayableBreakdown?.TotalRefundedAmount),
            CreateTime = ParseDate(dto.CreateTime),
            UpdateTime = ParseDate(dto.UpdateTime)
        };
    }

    public async Task<PayPalSetupTokenResult> CreateSetupTokenAsync(
        PayPalSetupTokenRequest request,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["id"] = request.CustomerId
            },
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = new Dictionary<string, object?>
                {
                    ["name"] = request.Name,
                    ["number"] = request.Number,
                    ["expiry"] = request.Expiry,
                    ["security_code"] = request.SecurityCode,
                    ["billing_address"] = ToAddressDictionary(request.BillingAddress)
                }
            }
        };

        var json = await SendJsonAsync(
            HttpMethod.Post,
            "/v3/vault/setup-tokens",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        var dto = Deserialize<SetupTokenResponseDto>(json);
        return new PayPalSetupTokenResult
        {
            Id = dto.Id ?? string.Empty,
            Status = dto.Status,
            CustomerId = dto.Customer?.Id,
            CardBrand = dto.PaymentSource?.Card?.Brand,
            CardLast4 = dto.PaymentSource?.Card?.LastDigits,
            CardExpiry = dto.PaymentSource?.Card?.Expiry,
            Links = MapLinks(dto.Links)
        };
    }

    public async Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        string setupTokenId,
        string customerId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["id"] = customerId
            },
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["token"] = new Dictionary<string, object?>
                {
                    ["id"] = setupTokenId,
                    ["type"] = "SETUP_TOKEN"
                }
            }
        };

        var json = await SendJsonAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            body,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        var dto = Deserialize<PaymentTokenResponseDto>(json);
        return new PayPalPaymentTokenResult
        {
            Id = dto.Id ?? string.Empty,
            CustomerId = dto.Customer?.Id,
            CardBrand = dto.PaymentSource?.Card?.Brand,
            CardLast4 = dto.PaymentSource?.Card?.LastDigits,
            CardExpiry = dto.PaymentSource?.Card?.Expiry,
            CreateTime = ParseDate(dto.CreateTime)
        };
    }

    public async Task DeletePaymentTokenAsync(string paymentTokenId, CancellationToken cancellationToken)
    {
        await SendJsonAsync(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(paymentTokenId)}",
            null,
            null,
            preferRepresentation: false,
            cancellationToken);
    }

    public async Task<IReadOnlyList<PayPalTransactionRecord>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var startUtc = from.ToUniversalTime();
        var endUtc = to.ToUniversalTime();
        var results = new List<PayPalTransactionRecord>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var cursor = startUtc;
        var finished = false;
        while (!finished)
        {
            var windowEnd = cursor.AddDays(30);
            if (windowEnd >= endUtc)
            {
                windowEnd = endUtc;
                finished = true;
            }

            var queryEnd = windowEnd <= cursor ? cursor.AddSeconds(1) : windowEnd;
            var page = 1;
            var totalPages = 1;

            while (page <= totalPages)
            {
                var path = "/v1/reporting/transactions" +
                    $"?start_date={Uri.EscapeDataString(FormatDate(cursor))}" +
                    $"&end_date={Uri.EscapeDataString(FormatDate(queryEnd))}" +
                    $"&fields=all&page_size=500&page={page}";

                var json = await SendJsonOrEmptyForUnavailableWindowAsync(
                    path,
                    cancellationToken);

                if (json is null)
                {
                    break;
                }

                var dto = Deserialize<TransactionSearchResponseDto>(json);
                var details = dto.TransactionDetails ?? new List<TransactionDetailDto>();
                foreach (var detail in details)
                {
                    var info = detail.TransactionInfo;
                    if (info is null)
                    {
                        continue;
                    }

                    var record = MapTransaction(info);
                    var key = string.Join("|",
                        record.TransactionId,
                        record.PayPalReferenceId,
                        record.EventCode,
                        record.Status,
                        record.InitiationDate?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                        record.Amount?.ToString(CultureInfo.InvariantCulture));

                    if (seen.Add(key))
                    {
                        results.Add(record);
                    }
                }

                totalPages = dto.TotalPages.GetValueOrDefault(0);
                if (totalPages <= 0)
                {
                    break;
                }

                if (details.Count == 0)
                {
                    break;
                }

                page++;
            }

            if (windowEnd >= endUtc)
            {
                finished = true;
            }
            else
            {
                cursor = windowEnd;
            }
        }

        return results;
    }

    private async Task<string?> SendJsonOrEmptyForUnavailableWindowAsync(
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SendJsonAsync(
                HttpMethod.Get,
                path,
                null,
                null,
                preferRepresentation: true,
                cancellationToken);
        }
        catch (PayPalApiException ex) when (IsTransactionDataUnavailable(ex))
        {
            _logger.LogInformation(
                "PayPal transaction reporting has no data available for the requested window (debug_id {DebugId}); treating it as empty.",
                ex.DebugId);
            return null;
        }
    }

    private static bool IsTransactionDataUnavailable(PayPalApiException ex)
    {
        if (ex.StatusCode != 404)
        {
            return false;
        }

        var text = $"{ex.ErrorName} {ex.Message} {string.Join(" ", ex.Issues)}";
        return text.Contains("not available", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("start date", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> SendJsonAsync(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        var jsonBody = body is null ? null : JsonSerializer.Serialize(body);
        var authRetried = false;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var token = await GetAccessTokenAsync(forceRefresh: false, cancellationToken);
            using var request = new HttpRequestMessage(method, BaseUrl + path);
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

            if (jsonBody is not null)
            {
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                if (attempt < maxAttempts)
                {
                    _logger.LogWarning(ex, "PayPal request failed with transport error; retrying attempt {Attempt}.", attempt + 1);
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt * attempt), cancellationToken);
                    continue;
                }

                throw new PaymentOperationException(
                    502,
                    "PAYPAL_UNAVAILABLE",
                    "PayPal could not be reached. Please retry the request.");
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt < maxAttempts)
                {
                    _logger.LogWarning("PayPal request timed out; retrying attempt {Attempt}.", attempt + 1);
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt * attempt), cancellationToken);
                    continue;
                }

                throw new PaymentOperationException(
                    504,
                    "PAYPAL_TIMEOUT",
                    "PayPal did not respond in time. Please retry the request.");
            }

            using (response)
            {
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

                if (response.StatusCode == HttpStatusCode.Unauthorized && !authRetried)
                {
                    authRetried = true;
                    await GetAccessTokenAsync(forceRefresh: true, cancellationToken);
                    attempt--;
                    continue;
                }

                if (IsRetryable(response.StatusCode) && attempt < maxAttempts)
                {
                    _logger.LogWarning(
                        "PayPal returned retryable status {StatusCode}; retrying attempt {Attempt}.",
                        (int)response.StatusCode,
                        attempt + 1);
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt * attempt), cancellationToken);
                    continue;
                }

                if (response.IsSuccessStatusCode)
                {
                    return responseBody;
                }

                throw ParseApiException((int)response.StatusCode, responseBody);
            }
        }

        throw new PaymentOperationException(502, "PAYPAL_UNAVAILABLE", "PayPal request failed after retries.");
    }

    private async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh &&
            !string.IsNullOrWhiteSpace(_accessToken) &&
            DateTimeOffset.UtcNow < _accessTokenExpiresAtUtc)
        {
            return _accessToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh &&
                !string.IsNullOrWhiteSpace(_accessToken) &&
                DateTimeOffset.UtcNow < _accessTokenExpiresAtUtc)
            {
                return _accessToken!;
            }

            const int maxAttempts = 3;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/v1/oauth2/token");
                var basic = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials"
                });

                HttpResponseMessage response;
                try
                {
                    response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
                }
                catch (HttpRequestException ex)
                {
                    if (attempt < maxAttempts)
                    {
                        _logger.LogWarning(ex, "PayPal token request failed with transport error; retrying.");
                        await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt * attempt), cancellationToken);
                        continue;
                    }

                    throw new PaymentOperationException(
                        502,
                        "PAYPAL_AUTH_UNAVAILABLE",
                        "PayPal authentication service could not be reached.");
                }
                catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (attempt < maxAttempts)
                    {
                        _logger.LogWarning("PayPal token request timed out; retrying.");
                        await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt * attempt), cancellationToken);
                        continue;
                    }

                    throw new PaymentOperationException(
                        504,
                        "PAYPAL_AUTH_TIMEOUT",
                        "PayPal authentication service did not respond in time.");
                }

                using (response)
                {
                    var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

                    if (IsRetryable(response.StatusCode) && attempt < maxAttempts)
                    {
                        _logger.LogWarning(
                            "PayPal token endpoint returned retryable status {StatusCode}; retrying.",
                            (int)response.StatusCode);
                        await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt * attempt), cancellationToken);
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        var apiException = ParseApiException((int)response.StatusCode, responseBody);
                        _logger.LogError(
                            "PayPal authentication failed with status {StatusCode}, error {ErrorName}, debug_id {DebugId}.",
                            apiException.StatusCode,
                            apiException.ErrorName,
                            apiException.DebugId);
                        throw new PaymentOperationException(
                            502,
                            "PAYPAL_AUTH_FAILED",
                            "PayPal rejected the configured credentials. Check the PayPal configuration.");
                    }

                    var tokenDto = Deserialize<TokenResponseDto>(responseBody);
                    if (string.IsNullOrWhiteSpace(tokenDto.AccessToken))
                    {
                        throw new PaymentOperationException(
                            502,
                            "PAYPAL_AUTH_FAILED",
                            "PayPal returned an empty access token.");
                    }

                    _accessToken = tokenDto.AccessToken;
                    var lifetime = tokenDto.ExpiresIn > 120 ? tokenDto.ExpiresIn - 60 : tokenDto.ExpiresIn;
                    _accessTokenExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, lifetime));
                    return _accessToken!;
                }
            }

            throw new PaymentOperationException(502, "PAYPAL_AUTH_FAILED", "Unable to authenticate with PayPal.");
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private PayPalApiException ParseApiException(int statusCode, string responseBody)
    {
        ErrorResponseDto? error = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                error = JsonSerializer.Deserialize<ErrorResponseDto>(responseBody, JsonOptions);
            }
        }
        catch (JsonException)
        {
            // The response was not the standard PayPal error shape.
        }

        var issues = new List<string>();
        if (error?.Details is not null)
        {
            foreach (var detail in error.Details)
            {
                var parts = new[] { detail.Issue, detail.Description }
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .ToArray();
                if (parts.Length > 0)
                {
                    issues.Add(string.Join(": ", parts));
                }
            }
        }

        var name = error?.Name ?? "PAYPAL_ERROR";
        var message = error?.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            message = string.IsNullOrWhiteSpace(responseBody)
                ? $"PayPal returned HTTP {statusCode}."
                : $"PayPal returned HTTP {statusCode}.";
        }

        _logger.LogWarning(
            "PayPal API error status {StatusCode}, name {ErrorName}, debug_id {DebugId}.",
            statusCode,
            name,
            error?.DebugId);

        return new PayPalApiException(statusCode, name, message, error?.DebugId, issues);
    }

    private static bool IsRetryable(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return statusCode == HttpStatusCode.TooManyRequests || (code >= 500 && code <= 599);
    }

    private static Dictionary<string, object?> ToAddressDictionary(PayPalAddress address)
    {
        var dict = new Dictionary<string, object?>
        {
            ["country_code"] = string.IsNullOrWhiteSpace(address.CountryCode) ? "US" : address.CountryCode
        };

        if (!string.IsNullOrWhiteSpace(address.AddressLine1))
        {
            dict["address_line_1"] = address.AddressLine1;
        }

        if (!string.IsNullOrWhiteSpace(address.AddressLine2))
        {
            dict["address_line_2"] = address.AddressLine2;
        }

        if (!string.IsNullOrWhiteSpace(address.AdminArea1))
        {
            dict["admin_area_1"] = address.AdminArea1;
        }

        if (!string.IsNullOrWhiteSpace(address.AdminArea2))
        {
            dict["admin_area_2"] = address.AdminArea2;
        }

        if (!string.IsNullOrWhiteSpace(address.PostalCode))
        {
            dict["postal_code"] = address.PostalCode;
        }

        return dict;
    }

    private static List<PayPalLink> MapLinks(List<LinkDto>? links)
    {
        return links?.Select(l => new PayPalLink
        {
            Href = l.Href,
            Rel = l.Rel,
            Method = l.Method
        }).ToList() ?? new List<PayPalLink>();
    }

    private static PayPalAuthorizationResult MapAuthorization(AuthorizationDto dto)
    {
        return new PayPalAuthorizationResult
        {
            Id = dto.Id ?? string.Empty,
            Status = dto.Status,
            CurrencyCode = dto.Amount?.CurrencyCode,
            Amount = ParseMoney(dto.Amount),
            ExpirationTime = ParseDate(dto.ExpirationTime),
            CreateTime = ParseDate(dto.CreateTime),
            UpdateTime = ParseDate(dto.UpdateTime),
            StatusReason = dto.StatusDetails?.Reason
        };
    }

    private static PayPalTransactionRecord MapTransaction(TransactionInfoDto info)
    {
        return new PayPalTransactionRecord
        {
            TransactionId = info.TransactionId ?? string.Empty,
            PayPalReferenceId = info.PayPalReferenceId,
            PayPalReferenceIdType = info.PayPalReferenceIdType,
            EventCode = info.TransactionEventCode,
            Status = info.TransactionStatus,
            InitiationDate = ParseDate(info.TransactionInitiationDate),
            UpdatedDate = ParseDate(info.TransactionUpdatedDate),
            Amount = ParseMoney(info.TransactionAmount),
            FeeAmount = ParseMoney(info.FeeAmount),
            Currency = info.TransactionAmount?.CurrencyCode ?? info.FeeAmount?.CurrencyCode,
            InvoiceId = info.InvoiceId,
            CustomField = info.CustomField,
            Subject = info.TransactionSubject,
            Note = info.TransactionNote,
            InstrumentType = info.InstrumentType,
            InstrumentSubType = info.InstrumentSubType
        };
    }

    private static decimal? ParseMoney(MoneyDto? money)
    {
        if (money is null || string.IsNullOrWhiteSpace(money.Value))
        {
            return null;
        }

        return decimal.TryParse(
            money.Value,
            NumberStyles.Number,
            CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;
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
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static string FormatDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    private static T Deserialize<T>(string json) where T : new()
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new T();
        }

        return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? new T();
    }

    private static void ValidateOptions(PayPalOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ClientId))
        {
            throw new InvalidOperationException("PayPal:ClientId is not configured.");
        }

        if (string.IsNullOrWhiteSpace(options.ClientSecret))
        {
            throw new InvalidOperationException("PayPal:ClientSecret is not configured.");
        }

        if (string.IsNullOrWhiteSpace(options.Currency))
        {
            throw new InvalidOperationException("PayPal:Currency is not configured.");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Environment))
        {
            throw new InvalidOperationException("PayPal:Environment is not configured.");
        }
    }

    private static string ResolveBaseUrl(PayPalOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            return options.BaseUrl.TrimEnd('/');
        }

        var environment = options.Environment.Trim().ToLowerInvariant();
        if (environment is "live" or "production")
        {
            return "https://api-m.paypal.com";
        }

        return "https://api-m.sandbox.paypal.com";
    }
}
