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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt = DateTimeOffset.MinValue;

    public PayPalClient(HttpClient httpClient, IOptions<PayPalSettings> settings, ILogger<PayPalClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Currency => _settings.Currency;

    public static string FormatAmount(decimal amount)
    {
        return amount.ToString("0.00", CultureInfo.InvariantCulture);
    }

    public static decimal ParseAmount(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0m;
        }

        return decimal.Parse(value, NumberStyles.Number, CultureInfo.InvariantCulture);
    }

    private string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            return _settings.BaseUrl.TrimEnd('/');
        }

        if (string.Equals(_settings.Environment, "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.sandbox.paypal.com";
        }

        if (string.Equals(_settings.Environment, "live", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_settings.Environment, "production", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.paypal.com";
        }

        throw new InvalidOperationException("PayPal:Environment must be configured as 'sandbox' or 'live' (or PayPal:BaseUrl must be set).");
    }

    private void ValidateSettings()
    {
        if (string.IsNullOrWhiteSpace(_settings.ClientId) || string.IsNullOrWhiteSpace(_settings.ClientSecret))
        {
            throw new InvalidOperationException("PayPal:ClientId and PayPal:ClientSecret must be configured.");
        }

        if (string.IsNullOrWhiteSpace(_settings.Currency))
        {
            throw new InvalidOperationException("PayPal:Currency must be configured.");
        }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        ValidateSettings();

        if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _accessTokenExpiresAt)
            {
                return _accessToken;
            }

            var baseUrl = ResolveBaseUrl();
            var tokenUri = new Uri($"{baseUrl}/v1/oauth2/token");
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenUri);
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ClientId}:{_settings.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                LogPayPalError("token", response, body);
                throw BuildApiException(response, body);
            }

            using var document = JsonDocument.Parse(body);
            var token = document.RootElement.TryGetProperty("access_token", out var tokenElement)
                ? tokenElement.GetString()
                : null;

            if (string.IsNullOrWhiteSpace(token))
            {
                throw new PayPalApiException((int)response.StatusCode, "INVALID_TOKEN_RESPONSE", "PayPal did not return an access token.", null);
            }

            var expiresIn = 3600;
            if (document.RootElement.TryGetProperty("expires_in", out var expiresElement))
            {
                if (expiresElement.ValueKind == JsonValueKind.Number && expiresElement.TryGetInt32(out var seconds))
                {
                    expiresIn = seconds;
                }
                else if (expiresElement.ValueKind == JsonValueKind.String && int.TryParse(expiresElement.GetString(), out var parsedSeconds))
                {
                    expiresIn = parsedSeconds;
                }
            }

            _accessToken = token;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, expiresIn - 60));
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<JsonDocument?> SendAsync(
        HttpMethod method,
        string relativePath,
        object? payload,
        string? requestId,
        bool preferRepresentation,
        CancellationToken cancellationToken,
        bool idempotent = false)
    {
        var baseUrl = ResolveBaseUrl();
        var uri = new Uri($"{baseUrl}{relativePath}");
        var maxAttempts = 3;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var token = await GetAccessTokenAsync(cancellationToken);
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

            if (payload != null)
            {
                var json = JsonSerializer.Serialize(payload, JsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            HttpResponseMessage response;
            string body;
            try
            {
                response = await _httpClient.SendAsync(request, cancellationToken);
                body = await response.Content.ReadAsStringAsync(cancellationToken);
            }
            catch (HttpRequestException ex) when (attempt < maxAttempts && (idempotent || method == HttpMethod.Get || !string.IsNullOrWhiteSpace(requestId)))
            {
                _logger.LogWarning(ex, "Transient PayPal transport error on {Method} {Path} (attempt {Attempt}).", method, relativePath, attempt);
                await DelayBeforeRetryAsync(attempt, cancellationToken);
                continue;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested && attempt < maxAttempts && (idempotent || method == HttpMethod.Get || !string.IsNullOrWhiteSpace(requestId)))
            {
                _logger.LogWarning(ex, "PayPal request timed out on {Method} {Path} (attempt {Attempt}).", method, relativePath, attempt);
                await DelayBeforeRetryAsync(attempt, cancellationToken);
                continue;
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    if (string.IsNullOrWhiteSpace(body))
                    {
                        return null;
                    }

                    return JsonDocument.Parse(body);
                }

                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt < maxAttempts)
                {
                    _accessToken = null;
                    _accessTokenExpiresAt = DateTimeOffset.MinValue;
                    continue;
                }

                if (((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
                    && attempt < maxAttempts
                    && (idempotent || method == HttpMethod.Get || !string.IsNullOrWhiteSpace(requestId)))
                {
                    LogPayPalError($"{method} {relativePath}", response, body);
                    await DelayBeforeRetryAsync(attempt, cancellationToken);
                    continue;
                }

                LogPayPalError($"{method} {relativePath}", response, body);
                throw BuildApiException(response, body);
            }
        }

        throw new PayPalApiException(503, "PAYPAL_UNAVAILABLE", "PayPal did not respond after retries.", null);
    }

    private static async Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken)
    {
        var baseDelayMs = 200 * (int)Math.Pow(2, attempt - 1);
        var jitter = Random.Shared.Next(0, 100);
        await Task.Delay(baseDelayMs + jitter, cancellationToken);
    }

    private void LogPayPalError(string operation, HttpResponseMessage response, string body)
    {
        var (name, message, debugId, issues) = ParseError(body);
        _logger.LogWarning(
            "PayPal error on {Operation}: HTTP {StatusCode}, name={Name}, message={Message}, debug_id={DebugId}, issues={Issues}",
            operation,
            (int)response.StatusCode,
            name,
            message,
            debugId,
            string.Join("; ", issues));
    }

    private static PayPalApiException BuildApiException(HttpResponseMessage response, string body)
    {
        var (name, message, debugId, issues) = ParseError(body);
        return new PayPalApiException(
            (int)response.StatusCode,
            string.IsNullOrWhiteSpace(name) ? "PAYPAL_ERROR" : name,
            string.IsNullOrWhiteSpace(message) ? $"PayPal returned HTTP {(int)response.StatusCode}." : message,
            debugId,
            issues);
    }

    private static (string Name, string Message, string? DebugId, IReadOnlyList<string> Issues) ParseError(string body)
    {
        var issues = new List<string>();
        string name = string.Empty;
        string message = string.Empty;
        string? debugId = null;

        if (string.IsNullOrWhiteSpace(body))
        {
            return (name, message, debugId, issues);
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("name", out var nameElement))
            {
                name = nameElement.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("message", out var messageElement))
            {
                message = messageElement.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("debug_id", out var debugElement))
            {
                debugId = debugElement.GetString();
            }
            if (root.TryGetProperty("details", out var detailsElement) && detailsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in detailsElement.EnumerateArray())
                {
                    var issue = detail.TryGetProperty("issue", out var issueElement) ? issueElement.GetString() : null;
                    var description = detail.TryGetProperty("description", out var descriptionElement) ? descriptionElement.GetString() : null;
                    var field = detail.TryGetProperty("field", out var fieldElement) ? fieldElement.GetString() : null;
                    var text = string.Join(": ", new[] { field, issue, description }.Where(x => !string.IsNullOrWhiteSpace(x)));
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        issues.Add(text);
                    }
                }
            }
        }
        catch (JsonException)
        {
            message = "PayPal returned an unreadable error response.";
        }

        return (name, message, debugId, issues);
    }

    public async Task<PayPalOrderResult> CreateOrderAsync(
        string invoiceId,
        string customId,
        string description,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["intent"] = "AUTHORIZE",
            ["purchase_units"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["reference_id"] = customId,
                    ["custom_id"] = customId,
                    ["invoice_id"] = invoiceId,
                    ["description"] = description,
                    ["amount"] = new Dictionary<string, object?>
                    {
                        ["currency_code"] = currency,
                        ["value"] = FormatAmount(amount)
                    }
                }
            }
        };

        using var document = await SendAsync(HttpMethod.Post, "/v2/checkout/orders", payload, requestId, true, cancellationToken, idempotent: true);
        var root = RequireRoot(document, "create order");
        return new PayPalOrderResult
        {
            Id = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty
        };
    }

    public async Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardInput? card,
        string? vaultId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var cardPayload = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(vaultId))
        {
            cardPayload["vault_id"] = vaultId;
            cardPayload["stored_credential"] = new Dictionary<string, object?>
            {
                ["payment_initiator"] = "CUSTOMER",
                ["payment_type"] = "ONE_TIME",
                ["usage"] = "SUBSEQUENT"
            };
        }
        else if (card != null)
        {
            cardPayload["name"] = card.Name;
            cardPayload["number"] = card.Number;
            cardPayload["expiry"] = card.Expiry;
            cardPayload["security_code"] = card.SecurityCode;
            if (card.BillingAddress != null)
            {
                var address = new Dictionary<string, object?>
                {
                    ["country_code"] = card.BillingAddress.CountryCode
                };
                if (!string.IsNullOrWhiteSpace(card.BillingAddress.AddressLine1)) address["address_line_1"] = card.BillingAddress.AddressLine1;
                if (!string.IsNullOrWhiteSpace(card.BillingAddress.AddressLine2)) address["address_line_2"] = card.BillingAddress.AddressLine2;
                if (!string.IsNullOrWhiteSpace(card.BillingAddress.AdminArea1)) address["admin_area_1"] = card.BillingAddress.AdminArea1;
                if (!string.IsNullOrWhiteSpace(card.BillingAddress.AdminArea2)) address["admin_area_2"] = card.BillingAddress.AdminArea2;
                if (!string.IsNullOrWhiteSpace(card.BillingAddress.PostalCode)) address["postal_code"] = card.BillingAddress.PostalCode;
                cardPayload["billing_address"] = address;
            }
        }
        else
        {
            throw new ArgumentException("Either card details or a vault id is required.", nameof(card));
        }

        var payload = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = cardPayload
            }
        };

        using var document = await SendAsync(
            HttpMethod.Post,
            $"/v2/checkout/orders/{Uri.EscapeDataString(payPalOrderId)}/authorize",
            payload,
            requestId,
            true,
            cancellationToken,
            idempotent: true);

        var root = RequireRoot(document, "authorize order");
        var result = ParseAuthorizationResult(root);
        return result;
    }

    private static PayPalAuthorizationResult ParseAuthorizationResult(JsonElement root)
    {
        var result = new PayPalAuthorizationResult
        {
            OrderStatus = GetString(root, "status")
        };

        if (root.TryGetProperty("purchase_units", out var purchaseUnits) && purchaseUnits.ValueKind == JsonValueKind.Array)
        {
            foreach (var unit in purchaseUnits.EnumerateArray())
            {
                if (!unit.TryGetProperty("payments", out var payments) || payments.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (payments.TryGetProperty("authorizations", out var authorizations)
                    && authorizations.ValueKind == JsonValueKind.Array
                    && authorizations.GetArrayLength() > 0)
                {
                    var auth = authorizations[0];
                    result.AuthorizationId = GetString(auth, "id");
                    result.AuthorizationStatus = GetString(auth, "status");
                    result.ExpiresAt = GetDateTimeOffset(auth, "expiration_time");
                    if (auth.TryGetProperty("amount", out var amountElement))
                    {
                        result.Amount = GetMoneyValue(amountElement);
                        result.Currency = GetString(amountElement, "currency_code");
                    }
                    break;
                }
            }
        }

        // The reauthorize endpoint returns the authorization resource directly.
        if (string.IsNullOrWhiteSpace(result.AuthorizationId) && root.TryGetProperty("expiration_time", out _))
        {
            result.AuthorizationId = GetString(root, "id");
            result.AuthorizationStatus = GetString(root, "status");
            result.ExpiresAt = GetDateTimeOffset(root, "expiration_time");
            if (root.TryGetProperty("amount", out var amountElement))
            {
                result.Amount = GetMoneyValue(amountElement);
                result.Currency = GetString(amountElement, "currency_code");
            }
        }

        if (root.TryGetProperty("payment_source", out var paymentSource)
            && paymentSource.ValueKind == JsonValueKind.Object
            && paymentSource.TryGetProperty("card", out var card)
            && card.ValueKind == JsonValueKind.Object)
        {
            result.CardBrand = GetString(card, "brand");
            result.CardLast4 = GetString(card, "last_digits");
            result.CardholderName = GetString(card, "name");
        }

        var links = new List<string>();
        if (root.TryGetProperty("links", out var linksElement) && linksElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in linksElement.EnumerateArray())
            {
                var rel = GetString(link, "rel");
                if (!string.IsNullOrWhiteSpace(rel))
                {
                    links.Add(rel);
                }
            }
        }

        result.RequiresPayerAction = string.Equals(result.OrderStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase)
            || links.Contains("payer-action", StringComparer.OrdinalIgnoreCase)
            || string.Equals(result.AuthorizationStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase);

        return result;
    }

    public async Task<PayPalAuthorizationDetails> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        using var document = await SendAsync(
            HttpMethod.Get,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}",
            null,
            null,
            false,
            cancellationToken,
            idempotent: true);

        var root = RequireRoot(document, "get authorization");
        return new PayPalAuthorizationDetails
        {
            Id = GetString(root, "id") ?? authorizationId,
            Status = GetString(root, "status") ?? string.Empty,
            ExpiresAt = GetDateTimeOffset(root, "expiration_time"),
            Amount = root.TryGetProperty("amount", out var amountElement) ? GetMoneyValue(amountElement) : null,
            Currency = root.TryGetProperty("amount", out var currencyElement) ? GetString(currencyElement, "currency_code") : null
        };
    }

    public async Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            }
        };

        using var document = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/reauthorize",
            payload,
            requestId,
            true,
            cancellationToken,
            idempotent: true);

        var root = RequireRoot(document, "reauthorize payment");
        return ParseAuthorizationResult(root);
    }

    public async Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            },
            ["final_capture"] = true
        };

        using var document = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/capture",
            payload,
            requestId,
            true,
            cancellationToken,
            idempotent: true);

        var root = RequireRoot(document, "capture authorization");
        var result = new PayPalCaptureResult
        {
            Id = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            Currency = currency
        };

        if (root.TryGetProperty("amount", out var amountElement))
        {
            result.CapturedAmount = GetMoneyValue(amountElement) ?? 0m;
            result.Currency = GetString(amountElement, "currency_code") ?? currency;
        }

        if (root.TryGetProperty("seller_receivable_breakdown", out var breakdown) && breakdown.ValueKind == JsonValueKind.Object)
        {
            if (breakdown.TryGetProperty("gross_amount", out var gross))
            {
                result.CapturedAmount = GetMoneyValue(gross) ?? result.CapturedAmount;
            }
            if (breakdown.TryGetProperty("paypal_fee", out var fee))
            {
                result.PayPalFee = GetMoneyValue(fee);
            }
            if (breakdown.TryGetProperty("net_amount", out var net))
            {
                result.NetAmount = GetMoneyValue(net);
            }
        }

        return result;
    }

    public async Task<PayPalVoidResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken)
    {
        using var document = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/authorizations/{Uri.EscapeDataString(authorizationId)}/void",
            new Dictionary<string, object?>(),
            requestId,
            true,
            cancellationToken,
            idempotent: true);

        if (document == null)
        {
            return new PayPalVoidResult { Id = authorizationId, Status = "VOIDED" };
        }

        var root = document.RootElement;
        return new PayPalVoidResult
        {
            Id = GetString(root, "id") ?? authorizationId,
            Status = GetString(root, "status") ?? "VOIDED"
        };
    }

    public async Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string requestId,
        string? noteToPayer,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["currency_code"] = currency,
                ["value"] = FormatAmount(amount)
            }
        };
        if (!string.IsNullOrWhiteSpace(noteToPayer))
        {
            payload["note_to_payer"] = noteToPayer;
        }

        using var document = await SendAsync(
            HttpMethod.Post,
            $"/v2/payments/captures/{Uri.EscapeDataString(captureId)}/refund",
            payload,
            requestId,
            true,
            cancellationToken,
            idempotent: true);

        var root = RequireRoot(document, "refund capture");
        var result = new PayPalRefundResult
        {
            Id = GetString(root, "id") ?? string.Empty,
            Status = GetString(root, "status") ?? string.Empty,
            Currency = currency
        };
        if (root.TryGetProperty("amount", out var amountElement))
        {
            result.Amount = GetMoneyValue(amountElement) ?? amount;
            result.Currency = GetString(amountElement, "currency_code") ?? currency;
        }
        return result;
    }

    public async Task<PayPalVaultTokenResult> CreatePaymentTokenAsync(
        PayPalCardInput card,
        string customerMerchantId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var cardPayload = new Dictionary<string, object?>
        {
            ["name"] = card.Name,
            ["number"] = card.Number,
            ["expiry"] = card.Expiry,
            ["security_code"] = card.SecurityCode
        };
        if (card.BillingAddress != null)
        {
            var address = new Dictionary<string, object?>
            {
                ["country_code"] = card.BillingAddress.CountryCode
            };
            if (!string.IsNullOrWhiteSpace(card.BillingAddress.AddressLine1)) address["address_line_1"] = card.BillingAddress.AddressLine1;
            if (!string.IsNullOrWhiteSpace(card.BillingAddress.AddressLine2)) address["address_line_2"] = card.BillingAddress.AddressLine2;
            if (!string.IsNullOrWhiteSpace(card.BillingAddress.AdminArea1)) address["admin_area_1"] = card.BillingAddress.AdminArea1;
            if (!string.IsNullOrWhiteSpace(card.BillingAddress.AdminArea2)) address["admin_area_2"] = card.BillingAddress.AdminArea2;
            if (!string.IsNullOrWhiteSpace(card.BillingAddress.PostalCode)) address["postal_code"] = card.BillingAddress.PostalCode;
            cardPayload["billing_address"] = address;
        }

        var payload = new Dictionary<string, object?>
        {
            ["payment_source"] = new Dictionary<string, object?>
            {
                ["card"] = cardPayload
            }
        };

        using var document = await SendAsync(
            HttpMethod.Post,
            "/v3/vault/payment-tokens",
            payload,
            requestId,
            false,
            cancellationToken,
            idempotent: true);

        var root = RequireRoot(document, "create payment token");
        var result = new PayPalVaultTokenResult
        {
            Id = GetString(root, "id") ?? string.Empty
        };

        if (root.TryGetProperty("payment_source", out var paymentSource)
            && paymentSource.ValueKind == JsonValueKind.Object
            && paymentSource.TryGetProperty("card", out var cardResponse)
            && cardResponse.ValueKind == JsonValueKind.Object)
        {
            result.Brand = GetString(cardResponse, "brand");
            result.LastDigits = GetString(cardResponse, "last_digits");
            result.Expiry = GetString(cardResponse, "expiry");
            result.CardholderName = GetString(cardResponse, "name");
            result.CardType = GetString(cardResponse, "type");
        }

        return result;
    }

    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        await SendAsync(
            HttpMethod.Delete,
            $"/v3/vault/payment-tokens/{Uri.EscapeDataString(tokenId)}",
            null,
            null,
            false,
            cancellationToken,
            idempotent: true);
    }

    public async Task<PayPalTransactionPage> SearchTransactionsAsync(
        DateTimeOffset startDate,
        DateTimeOffset endDate,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var start = startDate.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var end = endDate.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var query = $"start_date={Uri.EscapeDataString(start)}&end_date={Uri.EscapeDataString(end)}&fields=transaction_info&page_size={pageSize}&page={page}";

        using var document = await SendAsync(
            HttpMethod.Get,
            $"/v1/reporting/transactions?{query}",
            null,
            null,
            false,
            cancellationToken,
            idempotent: true);

        var result = new PayPalTransactionPage { Page = page };
        if (document == null)
        {
            return result;
        }

        var root = document.RootElement;
        if (root.TryGetProperty("page", out var pageElement) && pageElement.TryGetInt32(out var pageNumber))
        {
            result.Page = pageNumber;
        }
        if (root.TryGetProperty("total_pages", out var totalPagesElement) && totalPagesElement.TryGetInt32(out var totalPages))
        {
            result.TotalPages = totalPages;
        }
        if (root.TryGetProperty("total_items", out var totalItemsElement) && totalItemsElement.TryGetInt32(out var totalItems))
        {
            result.TotalItems = totalItems;
        }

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
                    PayPalReferenceIdType = GetString(info, "paypal_reference_id_type"),
                    TransactionEventCode = GetString(info, "transaction_event_code"),
                    InitiationDate = GetDateTimeOffset(info, "transaction_initiation_date"),
                    UpdatedDate = GetDateTimeOffset(info, "transaction_updated_date"),
                    Status = GetString(info, "transaction_status"),
                    InvoiceId = GetString(info, "invoice_id"),
                    CustomField = GetString(info, "custom_field"),
                    InstrumentType = GetString(info, "instrument_type"),
                    InstrumentSubType = GetString(info, "instrument_sub_type"),
                    TransactionSubject = GetString(info, "transaction_subject")
                };

                if (info.TryGetProperty("transaction_amount", out var amountElement))
                {
                    transaction.Amount = GetMoneyValue(amountElement);
                    transaction.Currency = GetString(amountElement, "currency_code");
                }
                if (info.TryGetProperty("fee_amount", out var feeElement))
                {
                    transaction.FeeAmount = GetMoneyValue(feeElement);
                }

                result.Transactions.Add(transaction);
            }
        }

        return result;
    }

    private static JsonElement RequireRoot(JsonDocument? document, string operation)
    {
        if (document == null)
        {
            throw new PayPalApiException(502, "EMPTY_RESPONSE", $"PayPal returned an empty response for {operation}.", null);
        }

        return document.RootElement;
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

    private static decimal? GetMoneyValue(JsonElement moneyElement)
    {
        if (moneyElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var value = GetString(moneyElement, "value");
        return string.IsNullOrWhiteSpace(value) ? null : ParseAmount(value);
    }

    private static DateTimeOffset? GetDateTimeOffset(JsonElement element, string propertyName)
    {
        var value = GetString(element, propertyName);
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
