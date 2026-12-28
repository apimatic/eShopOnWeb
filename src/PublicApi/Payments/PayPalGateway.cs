using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record CardInput(string? Name, string? Number, string? Expiry, string? SecurityCode, BillingAddressInput? BillingAddress);

public sealed record BillingAddressInput(string? AddressLine1, string? AddressLine2, string? AdminArea1, string? AdminArea2, string? PostalCode, string? CountryCode);

public sealed record AuthorizationInfo(string Id, string Status, decimal Amount, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);

public sealed record AuthorizeOutcome(AuthorizationInfo Authorization, string? CardBrand, string? CardLastDigits);

public sealed record CaptureInfo(string Id, string Status, decimal Amount, decimal? Fee, decimal? Net);

public sealed record RefundInfo(string Id, string Status, decimal Amount, string? CustomId);

public sealed record VaultTokenInfo(string Id, string? CustomerId, string? Brand, string? LastDigits, string? Expiry);

public sealed record SearchPage(IReadOnlyList<ProcessorTransaction> Rows, int Page, int TotalPages);

public sealed record ProcessorTransaction(string? TransactionId, string? ReferenceId, string? EventCode, string? Status,
    decimal? Amount, decimal? Fee, string? Currency, DateTimeOffset? InitiatedAt, string? InvoiceId);

/// <summary>
/// The only place that talks to PayPal. Every call goes through the PayPal Server SDK; SDK failures are
/// translated once, here, into <see cref="PaymentException"/>. Card data is passed through in memory and is
/// never logged (request-body logging is off and this class never echoes a request).
/// </summary>
public sealed class PayPalGateway
{
    private const int AmbiguousRetries = 2;

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalSettings settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public static string FormatMoney(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static decimal ParseMoney(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private Money Money(decimal amount) => new() { CurrencyCode = _settings.CurrencyCode, Value = FormatMoney(amount) };

    // ───────────────────────── Orders ─────────────────────────

    /// <summary>Creates a PayPal order with intent AUTHORIZE (no payment source yet) and returns its id.</summary>
    public async Task<string> CreateOrderAsync(decimal amount, string invoiceId, string requestId, CancellationToken ct = default)
    {
        var order = await WriteAsync("create order", requestId, token => _client.Orders.CreateOrder(new CreateOrderRequest
        {
            PayPalRequestId = requestId,
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest
                    {
                        ReferenceId = "default",
                        InvoiceId = invoiceId,
                        Amount = new AmountWithBreakdown { CurrencyCode = _settings.CurrencyCode, Value = FormatMoney(amount) },
                    },
                ],
            },
        }, cancellationToken: token), (CreateOrderError e) => e.TryGetError(out var x) ? Describe(x) : null, ct);

        return order.Id ?? throw new PaymentException(502, "provider_error", "PayPal did not return an order id.");
    }

    /// <summary>Authorizes a PayPal order with a card (raw, one-off) or a vaulted card id.</summary>
    public async Task<AuthorizeOutcome> AuthorizeAsync(string processorOrderId, CardInput? card, string? vaultId, string requestId, CancellationToken ct = default)
    {
        var cardRequest = vaultId is not null
            ? new CardRequest
            {
                VaultId = vaultId,
                StoredCredential = new CardStoredCredential
                {
                    PaymentInitiator = PaymentInitiator.Customer,
                    PaymentType = StoredPaymentSourcePaymentType.Unscheduled,
                    Usage = StoredPaymentSourceUsageType.Subsequent,
                },
            }
            : new CardRequest
            {
                Name = card!.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = ToAddress(card.BillingAddress),
            };

        var response = await WriteAsync("authorize order", requestId, token => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = processorOrderId,
            PayPalRequestId = requestId,
            Body = new OrderAuthorizeRequest
            {
                PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest },
            },
        }, cancellationToken: token), (AuthorizeOrderError e) => e.TryGetError(out var x) ? Describe(x) : null, ct);

        if (response.Status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired)
        {
            throw new PaymentException(422, "payer_action_required",
                "PayPal requires the shopper to approve this card payment in a browser (payer action). This integration supports direct card payments only and does not build an approval round-trip.",
                providerRefusal: true);
        }

        var authorization = response.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (authorization?.Id is null)
            throw new PaymentException(422, "authorization_missing", $"PayPal did not return an authorization (order status {response.Status?.Value ?? "unknown"}).", providerRefusal: true);
        if (authorization.Status == AuthorizationStatus.Denied)
            throw new PaymentException(422, "authorization_denied", "PayPal denied the authorization for this card.", providerRefusal: true);

        return new AuthorizeOutcome(ToInfo(authorization), response.PaymentSource?.Card?.Brand?.Value, response.PaymentSource?.Card?.LastDigits);
    }

    /// <summary>Finds an existing authorization on a PayPal order (used to settle repeats and dropped calls).</summary>
    public async Task<AuthorizationInfo?> FindAuthorizationAsync(string processorOrderId, CancellationToken ct = default)
    {
        var order = await ReadAsync("get order", token => _client.Orders.GetOrder(new GetOrderRequest { Id = processorOrderId }, cancellationToken: token),
            (GetOrderError e) => e.TryGetError(out var x) ? Describe(x) : null, ct);
        var auth = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault(a => a.Id is not null && a.Status != AuthorizationStatus.Denied);
        return auth is null ? null : ToInfo(auth);
    }

    public async Task<CaptureInfo?> FindCaptureAsync(string processorOrderId, string invoiceId, CancellationToken ct = default)
    {
        var order = await ReadAsync("get order", token => _client.Orders.GetOrder(new GetOrderRequest { Id = processorOrderId }, cancellationToken: token),
            (GetOrderError e) => e.TryGetError(out var x) ? Describe(x) : null, ct);
        var capture = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault(c => c.Id is not null && c.InvoiceId == invoiceId);
        if (capture?.Id is null) return null;
        return new CaptureInfo(capture.Id, capture.Status?.Value ?? "", ParseMoney(capture.Amount?.Value),
            capture.SellerReceivableBreakdown?.PaypalFee is { } f ? ParseMoney(f.Value) : null,
            capture.SellerReceivableBreakdown?.NetAmount is { } n ? ParseMoney(n.Value) : null);
    }

    public async Task<RefundInfo?> FindRefundAsync(string processorOrderId, string customId, CancellationToken ct = default)
    {
        var order = await ReadAsync("get order", token => _client.Orders.GetOrder(new GetOrderRequest { Id = processorOrderId }, cancellationToken: token),
            (GetOrderError e) => e.TryGetError(out var x) ? Describe(x) : null, ct);
        var refund = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Refunds?.FirstOrDefault(r => r.Id is not null && r.CustomId == customId);
        return refund is null ? null : new RefundInfo(refund.Id!, refund.Status?.Value ?? "", ParseMoney(refund.Amount?.Value), refund.CustomId);
    }

    // ───────────────────────── Payments ─────────────────────────

    public async Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct = default)
    {
        var auth = await ReadAsync("get authorization", token => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: token),
            (GetAuthorizedPaymentError e) => e.TryGetError(out var x) ? Describe(x) : null, ct);
        return new AuthorizationInfo(auth.Id ?? authorizationId, auth.Status?.Value ?? "", ParseMoney(auth.Amount?.Value), ParseTime(auth.CreateTime), ParseTime(auth.ExpirationTime));
    }

    public async Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string invoiceId, string requestId, CancellationToken ct = default)
    {
        var captured = await WriteAsync("capture authorization", requestId, token => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new CaptureRequest { Amount = Money(amount), FinalCapture = true, InvoiceId = invoiceId },
        }, cancellationToken: token), (CaptureAuthorizedPaymentError e) => e.TryGetError(out var x) ? Describe(x) : null, ct);

        var id = captured.Id ?? throw new PaymentException(502, "provider_error", "PayPal did not return a capture id.", outcomeUnknown: true);
        var fee = captured.SellerReceivableBreakdown?.PaypalFee is { } f ? ParseMoney(f.Value) : (decimal?)null;
        var net = captured.SellerReceivableBreakdown?.NetAmount is { } n ? ParseMoney(n.Value) : (decimal?)null;
        var info = new CaptureInfo(id, captured.Status?.Value ?? "", ParseMoney(captured.Amount?.Value), fee, net);
        return fee is null || net is null ? await GetCaptureAsync(id, info, ct) : info;
    }

    /// <summary>Reads the capture; falls back to <paramref name="fallback"/> fields PayPal has not populated yet.</summary>
    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CaptureInfo? fallback = null, CancellationToken ct = default)
    {
        try
        {
            var c = await ReadAsync("get capture", token => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: token),
                (GetCapturedPaymentError e) => e.TryGetError(out var x) ? Describe(x) : null, ct);
            return new CaptureInfo(c.Id ?? captureId, c.Status?.Value ?? fallback?.Status ?? "", ParseMoney(c.Amount?.Value) is var a && a > 0 ? a : fallback?.Amount ?? 0m,
                c.SellerReceivableBreakdown?.PaypalFee is { } f ? ParseMoney(f.Value) : fallback?.Fee,
                c.SellerReceivableBreakdown?.NetAmount is { } n ? ParseMoney(n.Value) : fallback?.Net);
        }
        catch (PaymentException) when (fallback is not null)
        {
            return fallback;
        }
    }

    public async Task<AuthorizationInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct = default)
    {
        await WriteAsync("void authorization", requestId, async token =>
        {
            try
            {
                return await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }, cancellationToken: token);
            }
            catch (ResponseDeserializationException ex) when (ex.StatusCode == HttpStatusCode.NoContent || ex.StatusCode == HttpStatusCode.OK)
            {
                return null!; // success with an empty/unmappable body; the caller re-reads the authorization
            }
        }, (VoidPaymentError e) => e.TryGetError(out var x) ? Describe(x) : null, ct);
        return await GetAuthorizationAsync(authorizationId, ct);
    }

    /// <summary>Renews an authorization. Returns the authorization to use from now on (the id may change).</summary>
    public async Task<AuthorizationInfo> ReauthorizeAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct = default)
    {
        var result = await WriteAsync("reauthorize authorization", requestId, token => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Body = new ReauthorizeRequest { Amount = Money(amount) },
        }, cancellationToken: token), (ReauthorizePaymentError e) => e.TryGetError(out var x) ? Describe(x) : null, ct);

        var newId = string.IsNullOrWhiteSpace(result.Id) ? authorizationId : result.Id!;
        return await GetAuthorizationAsync(newId, ct);
    }

    public async Task<RefundInfo> RefundAsync(string captureId, decimal amount, string customId, string requestId, CancellationToken ct = default)
    {
        var refund = await WriteAsync("refund capture", requestId, token => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new RefundRequest { Amount = Money(amount), CustomId = customId },
        }, cancellationToken: token), (RefundCapturedPaymentError e) => e.TryGetError(out var x) ? Describe(x) : null, ct);

        var id = refund.Id ?? throw new PaymentException(502, "provider_error", "PayPal did not return a refund id.", outcomeUnknown: true);
        return new RefundInfo(id, refund.Status?.Value ?? "", ParseMoney(refund.Amount?.Value) is var a && a > 0 ? a : amount, customId);
    }

    // ───────────────────────── Vault ─────────────────────────

    public async Task<VaultTokenInfo> CreatePaymentTokenAsync(string merchantCustomerId, CardInput card, string requestId, CancellationToken ct = default)
    {
        var token = await WriteAsync("save card", requestId, t => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = requestId,
            Body = new PaymentTokenRequest
            {
                Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Card = new PaymentTokenRequestCard
                    {
                        Name = card.Name,
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = ToAddress(card.BillingAddress),
                    },
                },
            },
        }, cancellationToken: t), (CreatePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x) : null, ct);

        var entity = token.PaymentSource?.Card;
        if (token.Id is null)
            throw new PaymentException(502, "provider_error", "PayPal did not return a saved-card id.", outcomeUnknown: true);
        if (entity?.VerificationStatus == CardVerificationStatus.Failed)
            throw new PaymentException(422, "card_verification_failed", "PayPal could not verify this card.", providerRefusal: true);
        return ToToken(token);
    }

    /// <summary>Looks one vaulted card up by id (the vault listing lags a fresh save); null when PayPal no longer holds it.</summary>
    public async Task<VaultTokenInfo?> GetPaymentTokenAsync(string vaultId, CancellationToken ct = default)
    {
        try
        {
            var token = await ReadAsync("get saved card", t => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = vaultId }, cancellationToken: t),
                (GetPaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x) : null, ct);
            return token.Id is null ? null : ToToken(token);
        }
        catch (PaymentException ex) when (ex.ProviderStatus == 404)
        {
            return null;
        }
    }

    public async Task DeletePaymentTokenAsync(string vaultId, CancellationToken ct = default)
    {
        await ReadAsync("delete saved card", async token =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: token);
            return true;
        }, (DeletePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x) : null, ct);
    }

    // ───────────────────────── Reporting ─────────────────────────

    public async Task<SearchPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct = default)
    {
        var response = await ReadAsync("search transactions", token => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            Fields = "transaction_info",
            BalanceAffectingRecordsOnly = "N",
            PageSize = 500,
            Page = page,
        }, cancellationToken: token), (RawError _) => null, ct);

        var rows = (response.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new ProcessorTransaction(
            i!.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
            i.TransactionAmount is { } a ? ParseMoney(a.Value) : null, i.FeeAmount is { } f ? ParseMoney(f.Value) : null,
            i.TransactionAmount?.CurrencyCode, ParseTime(i.TransactionInitiationDate), i.InvoiceId)).ToList();
        return new SearchPage(rows, response.Page ?? page, response.TotalPages ?? 1);
    }

    // ───────────────────────── plumbing ─────────────────────────

    private static AuthorizationInfo ToInfo(AuthorizationWithAdditionalData a) =>
        new(a.Id!, a.Status?.Value ?? "", ParseMoney(a.Amount?.Value), ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));

    private static VaultTokenInfo ToToken(PaymentTokenResponse t) =>
        new(t.Id!, t.Customer?.Id, t.PaymentSource?.Card?.Brand?.Value, t.PaymentSource?.Card?.LastDigits, t.PaymentSource?.Card?.Expiry);

    private static Address? ToAddress(BillingAddressInput? a) => a is null || string.IsNullOrWhiteSpace(a.CountryCode)
        ? null
        : new Address
        {
            AddressLine1 = a.AddressLine1, AddressLine2 = a.AddressLine2, AdminArea1 = a.AdminArea1,
            AdminArea2 = a.AdminArea2, PostalCode = a.PostalCode, CountryCode = a.CountryCode!,
        };

    private sealed record ProviderError(string Name, string Message, string DebugId, IReadOnlyList<string> Issues);

    private static ProviderError? Describe(PayPalServerSdk.Models.Error? e) => e is null ? null : new(e.Name, e.Message, e.DebugId,
        (e.Details ?? []).Select(d => string.IsNullOrWhiteSpace(d.Description) ? d.Issue : $"{d.Issue}: {d.Description}").ToList());

    private static ProviderError? Describe(ErrorPaymentMethodTokens? e) => e is null ? null : new(e.Name, e.Message, e.DebugId,
        (e.Details ?? []).Select(d => string.IsNullOrWhiteSpace(d.Description) ? d.Issue : $"{d.Issue}: {d.Description}").ToList());

    /// <summary>A write: runs on the call budget alone (a caller hanging up must not cut it), and a call whose outcome is unknown is repeated under the same key so the provider replays it.</summary>
    private async Task<T> WriteAsync<T, TErr>(string operation, string requestId, Func<CancellationToken, Task<T>> call, Func<TErr, ProviderError?> read, CancellationToken _)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await CallAsync(operation, call, read, CancellationToken.None, linkCaller: false);
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown && attempt < AmbiguousRetries)
            {
                _logger.LogWarning("PayPal {Operation} outcome unknown ({Code}); repeating under the same request key.", operation, ex.Code);
            }
        }
    }

    private Task<T> ReadAsync<T, TErr>(string operation, Func<CancellationToken, Task<T>> call, Func<TErr, ProviderError?> read, CancellationToken ct) =>
        CallAsync(operation, call, read, ct, linkCaller: true);

    private async Task<T> CallAsync<T, TErr>(string operation, Func<CancellationToken, Task<T>> call, Func<TErr, ProviderError?> read, CancellationToken ct, bool linkCaller)
    {
        using var cts = linkCaller ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
        cts.CancelAfter(_settings.CallBudget);
        try
        {
            var result = await call(cts.Token);
            _logger.LogInformation("PayPal {Operation} succeeded.", operation);
            return result;
        }
        catch (ApiException<TErr> ex)
        {
            string? raw = null;
            if ((object?)ex.Error is RawError rawError)
            {
                try { raw = Truncate(rawError.ReadAsString()); } catch (Exception) { /* body unreadable */ }
            }
            throw Translate(operation, ex.StatusCode, ex.Error is { } err ? read(err) : null, raw, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var success = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogError(ex, "PayPal {Operation}: unreadable response (HTTP {Status}).", operation, (int)ex.StatusCode);
            throw new PaymentException(502, "provider_response_unreadable",
                success ? $"PayPal answered {operation} with a response that could not be read; the outcome is unknown." : $"PayPal rejected {operation} (HTTP {(int)ex.StatusCode}).",
                outcomeUnknown: success, providerRefusal: !success, inner: ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "PayPal {Operation} timed out.", operation);
            throw new PaymentException(504, "provider_timeout", $"PayPal did not answer {operation} in time; the outcome is unknown.", outcomeUnknown: true, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "PayPal {Operation}: connection failure.", operation);
            throw new PaymentException(502, "provider_unreachable", $"PayPal could not be reached for {operation}; the outcome is unknown.", outcomeUnknown: true, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials missing or rejected during {Operation}.", operation);
            throw new PaymentException(502, "provider_credentials", "The payment processor credentials are missing or were rejected; contact the operator.", inner: ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            _logger.LogError("PayPal {Operation} exceeded the {Budget} call budget.", operation, _settings.CallBudget);
            throw new PaymentException(504, "provider_timeout", $"PayPal {operation} exceeded the time budget; the outcome is unknown.", outcomeUnknown: true, inner: ex);
        }
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];

    private PaymentException Translate(string operation, HttpStatusCode status, ProviderError? body, string? raw, Exception inner)
    {
        var code = (int)status;
        var detail = body is null
            ? (raw is null ? $"HTTP {code}" : $"HTTP {code}: {raw}")
            : $"{body.Name}: {body.Message}" + (body.Issues.Count > 0 ? $" [{string.Join("; ", body.Issues)}]" : "");
        var message = $"PayPal refused {operation} - {detail}" + (body is null ? "" : $" (PayPal debug id {body.DebugId})");
        var key = body?.Issues.FirstOrDefault()?.Split(':')[0] ?? body?.Name ?? $"http_{code}";

        if (body is not null)
            _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} debug id {DebugId}.", operation, code, body.Name, body.DebugId);
        else
            _logger.LogWarning("PayPal {Operation} failed: HTTP {Status}.", operation, code);

        // Our credentials or quota — nothing the caller did and nothing the caller can fix.
        if (code is 401 or 403)
            return new PaymentException(502, "provider_credentials", "The payment processor rejected this application's credentials; contact the operator.", body?.DebugId, inner: inner);
        if (code == 429)
            return new PaymentException(503, "provider_rate_limited", "The payment processor is rate limiting requests; try again shortly.", body?.DebugId, inner: inner);
        if (code >= 500)
            return new PaymentException(502, "provider_error", $"{message}; the outcome is unknown.", body?.DebugId, body?.Issues, outcomeUnknown: true, inner: inner);

        // The request itself was refused: surface PayPal's wording so the caller or operator can act on it.
        return new PaymentException(code == 409 ? 409 : 422, key, message, body?.DebugId, body?.Issues, providerRefusal: true, inner: inner) { ProviderStatus = code };
    }
}
