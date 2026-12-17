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
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient : IPayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;

    public PayPalClient(
        HttpClient httpClient,
        IOptions<PayPalOptions> options,
        ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PayPalOrderResult> CreateOrderAsync(
        PayPalCreateOrderRequest request,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = await SendJsonAsync(
            HttpMethod.Post,
            "/v2/checkout/orders",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        var dto = Deserialize<PayPalOrderResponse>(body, "create order");
        if (string.IsNullOrWhiteSpace(dto.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return an order id.");
        }

        return ParseOrderResult(dto);
    }

    public async Task<PayPalOrderResult> GetOrderAsync(
        string orderId,
        CancellationToken cancellationToken = default)
    {
        var body = await SendJsonAsync(
            HttpMethod.Get,
            $"/v2/checkout/orders/{Uri.EscapeDataString(orderId)}",
            null,
            null,
            preferRepresentation: true,
            cancellationToken);

        var dto = Deserialize<PayPalOrderResponse>(body, "get order");
        if (string.IsNullOrWhiteSpace(dto.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return an order id.");
        }

        return ParseOrderResult(dto);
    }

    private static PayPalOrderResult ParseOrderResult(PayPalOrderResponse dto)
    {
        var result = new PayPalOrderResult
        {
            Id = dto.Id!,
            Status = dto.Status,
            CardBrand = dto.PaymentSource?.Card?.Brand,
            CardLast4 = dto.PaymentSource?.Card?.LastDigits,
            RequiresPayerAction = string.Equals(dto.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
                (dto.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false)
        };

        var payments = dto.PurchaseUnits?.FirstOrDefault()?.Payments;
        var authorization = payments?.Authorizations?.FirstOrDefault();
        if (authorization != null)
        {
            result.AuthorizationId = authorization.Id;
            result.AuthorizationStatus = authorization.Status;
            result.AuthorizedAmount = ParseMoney(authorization.Amount);
            result.AuthorizationExpiresAt = authorization.ExpirationTime;
        }

        var capture = payments?.Captures?.FirstOrDefault();
        if (capture != null)
        {
            result.CaptureId = capture.Id;
            result.CaptureStatus = capture.Status;
            result.CapturedAmount = ParseMoney(capture.Amount);
            result.PayPalFee = ParseMoney(capture.SellerReceivableBreakdown?.PayPalFee);
            result.NetAmount = ParseMoney(capture.SellerReceivableBreakdown?.NetAmount);
        }

        return result;
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        string currency,
        decimal amount,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            new PayPalReauthorizeRequest
            {
                Amount = new PayPalMoney
                {
                    CurrencyCode = currency,
                    Value = FormatMoney(amount)
                }
            },
            requestId,
            preferRepresentation: true,
            cancellationToken);

        var dto = Deserialize<PayPalAuthorizationDto>(body, "reauthorize");
        if (string.IsNullOrWhiteSpace(dto.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a reauthorization id.");
        }

        return new PayPalAuthorizationResult
        {
            Id = dto.Id!,
            Status = dto.Status,
            Amount = ParseMoney(dto.Amount),
            ExpirationTime = dto.ExpirationTime
        };
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        string currency,
        decimal amount,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            new PayPalCaptureRequest
            {
                Amount = new PayPalMoney
                {
                    CurrencyCode = currency,
                    Value = FormatMoney(amount)
                },
                FinalCapture = true
            },
            requestId,
            preferRepresentation: true,
            cancellationToken);

        var dto = Deserialize<PayPalCaptureDto>(body, "capture authorization");
        if (string.IsNullOrWhiteSpace(dto.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a capture id.");
        }

        return ParseCaptureResult(dto, amount);
    }

    public async Task<PayPalCaptureResult> GetCaptureAsync(
        string captureId,
        CancellationToken cancellationToken = default)
    {
        var body = await SendJsonAsync(
            HttpMethod.Get,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}",
            null,
            null,
            preferRepresentation: true,
            cancellationToken);

        var dto = Deserialize<PayPalCaptureDto>(body, "get capture");
        if (string.IsNullOrWhiteSpace(dto.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a capture id.");
        }

        return ParseCaptureResult(dto, null);
    }

    private static PayPalCaptureResult ParseCaptureResult(PayPalCaptureDto dto, decimal? fallbackAmount)
    {
        return new PayPalCaptureResult
        {
            Id = dto.Id!,
            Status = dto.Status,
            CapturedAmount = ParseMoney(dto.Amount) ??
                ParseMoney(dto.SellerReceivableBreakdown?.GrossAmount) ?? fallbackAmount,
            PayPalFee = ParseMoney(dto.SellerReceivableBreakdown?.PayPalFee),
            NetAmount = ParseMoney(dto.SellerReceivableBreakdown?.NetAmount)
        };
    }

    public async Task VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            new { },
            requestId,
            preferRepresentation: true,
            cancellationToken,
            allowNoContent: true);
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        string currency,
        decimal? amount,
        string requestId,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        var request = new PayPalRefundRequest
        {
            NoteToPayer = string.IsNullOrWhiteSpace(reason) ? null : reason
        };
        if (amount.HasValue)
        {
            request.Amount = new PayPalMoney
            {
                CurrencyCode = currency,
                Value = FormatMoney(amount.Value)
            };
        }

        var body = await SendJsonAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            request,
            requestId,
            preferRepresentation: true,
            cancellationToken);

        var dto = Deserialize<PayPalRefundDto>(body, "refund capture");
        return new PayPalRefundResult
        {
            Id = dto.Id ?? string.Empty,
            Status = dto.Status,
            Amount = ParseMoney(dto.Amount) ?? ParseMoney(dto.SellerPayableBreakdown?.GrossAmount),
            TotalRefundedAmount = ParseMoney(dto.SellerPayableBreakdown?.TotalRefundedAmount)
        };
    }

    public async Task<PayPalVaultResult> CreateSetupTokenAsync(
        PayPalVaultCardRequest card,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = await SendJsonAsync(
            HttpMethod.Post,
            "/v3/vault/setup-tokens",
            new PayPalSetupTokenRequest
            {
                PaymentSource = new PayPalSetupTokenPaymentSource { Card = card }
            },
            requestId,
            preferRepresentation: false,
            cancellationToken);

        var dto = Deserialize<PayPalPaymentTokenResponse>(body, "create setup token");
        return MapVaultResult(dto, "setup token");
    }

    public async Task<PayPalVaultResult> CreatePaymentTokenAsync(
        string setupTokenId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var body = await SendJsonAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            new PayPalTokenPaymentSourceRequest
            {
                PaymentSource = new PayPalTokenPaymentSource
                {
                    Token = new PayPalTokenId { Id = setupTokenId, Type = "SETUP_TOKEN" }
                }
            },
            requestId,
            preferRepresentation: false,
            cancellationToken);

        var dto = Deserialize<PayPalPaymentTokenResponse>(body, "create payment token");
        return MapVaultResult(dto, "payment token");
    }

    public async Task DeletePaymentTokenAsync(
        string tokenId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await SendJsonAsync(
                HttpMethod.Delete,
                $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
                null,
                null,
                preferRepresentation: false,
                cancellationToken,
                allowNoContent: true);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            _logger.LogInformation("PayPal payment token {TokenId} was already absent.", tokenId);
        }
    }

    public async Task<IReadOnlyList<PayPalTransactionRecord>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var results = new List<PayPalTransactionRecord>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var start = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        if (end < start)
        {
            return results;
        }

        var cursor = start;
        while (true)
        {
            var chunkEnd = cursor.AddDays(30);
            if (chunkEnd > end)
            {
                chunkEnd = end;
            }

            await FetchTransactionChunkAsync(cursor, chunkEnd, results, seen, cancellationToken);

            if (chunkEnd >= end)
            {
                break;
            }

            cursor = chunkEnd;
        }

        return results;
    }

    private async Task FetchTransactionChunkAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        List<PayPalTransactionRecord> results,
        HashSet<string> seen,
        CancellationToken cancellationToken)
    {
        var page = 1;
        const int pageSize = 500;

        while (true)
        {
            var startDate = start.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var endDate = end.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var path = "/v1/reporting/transactions" +
                $"?start_date={Uri.EscapeDataString(startDate)}" +
                $"&end_date={Uri.EscapeDataString(endDate)}" +
                "&fields=transaction_info,payer_info" +
                $"&page_size={pageSize}&page={page}";

            var body = await SendJsonAsync(
                HttpMethod.Get,
                path,
                null,
                null,
                preferRepresentation: false,
                cancellationToken);

            var dto = Deserialize<TransactionSearchResponse>(body, "search transactions");
            var details = dto.TransactionDetails ?? new List<TransactionDetail>();
            foreach (var detail in details)
            {
                var info = detail.TransactionInfo;
                if (info == null)
                {
                    continue;
                }

                var record = new PayPalTransactionRecord
                {
                    TransactionId = info.TransactionId ?? string.Empty,
                    PayPalReferenceId = info.PayPalReferenceId,
                    PayPalReferenceIdType = info.PayPalReferenceIdType,
                    TransactionEventCode = info.TransactionEventCode,
                    TransactionStatus = info.TransactionStatus,
                    TransactionInitiationDate = info.TransactionInitiationDate,
                    Amount = ParseMoney(info.TransactionAmount) ?? 0m,
                    Currency = info.TransactionAmount?.CurrencyCode ?? string.Empty,
                    FeeAmount = ParseMoney(info.FeeAmount),
                    InvoiceId = info.InvoiceId,
                    CustomField = info.CustomField,
                    Subject = info.TransactionSubject,
                    PayerEmail = detail.PayerInfo?.EmailAddress,
                    InstrumentType = info.InstrumentType,
                    InstrumentSubType = info.InstrumentSubType
                };

                var key = string.Join("|",
                    record.TransactionId,
                    record.TransactionEventCode,
                    record.PayPalReferenceId,
                    record.TransactionInitiationDate?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    record.Amount.ToString(CultureInfo.InvariantCulture));
                if (seen.Add(key))
                {
                    results.Add(record);
                }
            }

            if (details.Count == 0)
            {
                break;
            }

            if (dto.TotalPages.HasValue)
            {
                if (page >= dto.TotalPages.Value)
                {
                    break;
                }
            }
            else if (details.Count < pageSize)
            {
                break;
            }

            page++;
            if (page > 10000)
            {
                break;
            }
        }
    }

    private PayPalVaultResult MapVaultResult(PayPalPaymentTokenResponse dto, string operation)
    {
        if (string.IsNullOrWhiteSpace(dto.Id))
        {
            throw new PaymentOperationException(502, $"PayPal did not return a {operation} id.");
        }

        return new PayPalVaultResult
        {
            Id = dto.Id!,
            Status = dto.Status,
            CustomerId = dto.Customer?.Id,
            Brand = dto.PaymentSource?.Card?.Brand,
            Last4 = dto.PaymentSource?.Card?.LastDigits,
            Expiry = dto.PaymentSource?.Card?.Expiry,
            CardholderName = dto.PaymentSource?.Card?.Name
        };
    }

    private async Task<string> SendJsonAsync(
        HttpMethod method,
        string path,
        object? body,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken,
        bool allowNoContent = false)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        var uri = new Uri(_options.ResolveBaseUrl() + path);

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

        if (body != null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        else if (method == HttpMethod.Post)
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "PayPal call {Method} {Path} failed with HTTP {StatusCode}.",
                method.Method,
                path,
                (int)response.StatusCode);
            throw CreateApiException(response.StatusCode, responseBody);
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            if (allowNoContent)
            {
                return string.Empty;
            }

            return "{}";
        }

        return responseBody;
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_accessToken) &&
            _accessTokenExpiresAt > DateTimeOffset.UtcNow.AddSeconds(60))
        {
            return _accessToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) &&
                _accessTokenExpiresAt > DateTimeOffset.UtcNow.AddSeconds(60))
            {
                return _accessToken!;
            }

            if (string.IsNullOrWhiteSpace(_options.ClientId) ||
                string.IsNullOrWhiteSpace(_options.ClientSecret))
            {
                throw new PaymentOperationException(
                    500,
                    "PayPal credentials are not configured. Set PayPal:ClientId and PayPal:ClientSecret.",
                    "PAYPAL_NOT_CONFIGURED");
            }

            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                new Uri(_options.ResolveBaseUrl() + "/v1/oauth2/token"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new StringContent(
                "grant_type=client_credentials",
                Encoding.UTF8,
                "application/x-www-form-urlencoded");

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "PayPal token request failed with HTTP {StatusCode}.",
                    (int)response.StatusCode);
                throw CreateApiException(response.StatusCode, responseBody);
            }

            var tokenResponse = Deserialize<TokenResponse>(responseBody, "access token");
            if (string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                throw new PaymentOperationException(502, "PayPal did not return an access token.");
            }

            _accessToken = tokenResponse.AccessToken;
            var expiresIn = tokenResponse.ExpiresIn > 0 ? tokenResponse.ExpiresIn : 300;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
            return _accessToken!;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static PayPalApiException CreateApiException(HttpStatusCode statusCode, string responseBody)
    {
        string? name = null;
        string? message = null;
        string? debugId = null;
        var issues = new List<string>();

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            var root = document.RootElement;
            if (root.TryGetProperty("name", out var nameElement))
            {
                name = nameElement.GetString();
            }
            if (root.TryGetProperty("message", out var messageElement))
            {
                message = messageElement.GetString();
            }
            if (root.TryGetProperty("debug_id", out var debugElement))
            {
                debugId = debugElement.GetString();
            }
            if (root.TryGetProperty("details", out var detailsElement) &&
                detailsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in detailsElement.EnumerateArray())
                {
                    if (detail.TryGetProperty("issue", out var issueElement))
                    {
                        var issue = issueElement.GetString();
                        if (!string.IsNullOrWhiteSpace(issue))
                        {
                            issues.Add(issue!);
                        }
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(message) &&
                root.TryGetProperty("error_description", out var descriptionElement))
            {
                message = descriptionElement.GetString();
            }
        }
        catch (JsonException)
        {
            // Keep the status-derived message when PayPal returns a non-JSON body.
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = $"PayPal returned HTTP {(int)statusCode} ({statusCode}).";
        }
        if (issues.Count > 0)
        {
            message = $"{message} Issues: {string.Join(", ", issues)}.";
        }

        return new PayPalApiException((int)statusCode, name, message, issues, debugId);
    }

    private static T Deserialize<T>(string json, string operation)
    {
        try
        {
            var result = JsonSerializer.Deserialize<T>(json, JsonOptions);
            if (result == null)
            {
                throw new PaymentOperationException(502, $"PayPal returned an empty response for {operation}.");
            }
            return result;
        }
        catch (JsonException ex)
        {
            throw new PaymentOperationException(
                502,
                $"PayPal returned an invalid response for {operation}: {ex.Message}");
        }
    }

    public static decimal? ParseMoney(PayPalMoney? money)
    {
        if (money == null || string.IsNullOrWhiteSpace(money.Value))
        {
            return null;
        }

        if (decimal.TryParse(
            money.Value,
            NumberStyles.Number | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out var value))
        {
            return value;
        }

        return null;
    }

    public static string FormatMoney(decimal amount)
    {
        return decimal.Round(amount, 2, MidpointRounding.AwayFromZero)
            .ToString("0.00", CultureInfo.InvariantCulture);
    }

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }
    }

    private sealed class TransactionSearchResponse
    {
        [JsonPropertyName("transaction_details")]
        public List<TransactionDetail>? TransactionDetails { get; set; }

        [JsonPropertyName("total_items")]
        public int? TotalItems { get; set; }

        [JsonPropertyName("total_pages")]
        public int? TotalPages { get; set; }
    }

    private sealed class TransactionDetail
    {
        [JsonPropertyName("transaction_info")]
        public TransactionInfo? TransactionInfo { get; set; }

        [JsonPropertyName("payer_info")]
        public PayerInfo? PayerInfo { get; set; }
    }

    private sealed class PayerInfo
    {
        [JsonPropertyName("email_address")]
        public string? EmailAddress { get; set; }
    }

    private sealed class TransactionInfo
    {
        [JsonPropertyName("transaction_id")]
        public string? TransactionId { get; set; }

        [JsonPropertyName("paypal_reference_id")]
        public string? PayPalReferenceId { get; set; }

        [JsonPropertyName("paypal_reference_id_type")]
        public string? PayPalReferenceIdType { get; set; }

        [JsonPropertyName("transaction_event_code")]
        public string? TransactionEventCode { get; set; }

        [JsonPropertyName("transaction_status")]
        public string? TransactionStatus { get; set; }

        [JsonPropertyName("transaction_initiation_date")]
        public DateTimeOffset? TransactionInitiationDate { get; set; }

        [JsonPropertyName("transaction_amount")]
        public PayPalMoney? TransactionAmount { get; set; }

        [JsonPropertyName("fee_amount")]
        public PayPalMoney? FeeAmount { get; set; }

        [JsonPropertyName("invoice_id")]
        public string? InvoiceId { get; set; }

        [JsonPropertyName("custom_field")]
        public string? CustomField { get; set; }

        [JsonPropertyName("transaction_subject")]
        public string? TransactionSubject { get; set; }

        [JsonPropertyName("instrument_type")]
        public string? InstrumentType { get; set; }

        [JsonPropertyName("instrument_sub_type")]
        public string? InstrumentSubType { get; set; }
    }
}
