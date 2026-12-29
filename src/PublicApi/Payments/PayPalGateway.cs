using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using SdkOrders = PayPalServerSdk.Requests.Orders;
using SdkPayments = PayPalServerSdk.Requests.Payments;
using SdkVault = PayPalServerSdk.Requests.Vault;
using SdkSearch = PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The single place that calls the PayPal Server SDK. Everything it throws is a <see cref="PaymentException"/>;
/// SDK types do not leak out of this class.
/// </summary>
public class PayPalGateway
{
    /// <summary>Every write is sent exactly once by the SDK; idempotency comes from PayPalRequestId.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    /// <summary>Whole-call budget (several per-attempt timeouts of 20s each may be spent inside it).</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalSettings settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public string FormatMoney(decimal amount) =>
        amount.ToString(_settings.CurrencyDecimals == 0 ? "0" : "0.00", CultureInfo.InvariantCulture);

    private Money ToMoney(decimal amount) => new() { CurrencyCode = _settings.CurrencyCode, Value = FormatMoney(amount) };

    private static decimal? Parse(Money? money) =>
        money?.Value is { } v && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseDate(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    // ---------------------------------------------------------------- vault

    public Task<VaultedCard> CreateVaultedCardAsync(string customerId, CardInput card, string requestId, CancellationToken ct) =>
        Write<VaultedCard, PayPalServerSdk.Errors.CreatePaymentTokenError>("vault.create-payment-token", async token =>
        {
            var response = await _client.Vault.CreatePaymentToken(new SdkVault.CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = customerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode
                        }
                    }
                }
            }, SendOnce, token);
            if (string.IsNullOrEmpty(response.Id))
                throw new PaymentException(502, "paypal_unreadable", "PayPal did not return a saved-card identifier.", outcomeUnknown: true);
            var c = response.PaymentSource?.Card;
            return new VaultedCard(response.Id, c?.Brand?.Value, c?.LastDigits, c?.Expiry, c?.Name);
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x.Name, x.Message, x.DebugId, x.Details?.Select(d => d.Issue)) : null);

    public Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct) =>
        Write<bool, PayPalServerSdk.Errors.DeletePaymentTokenError>("vault.delete-payment-token", async token =>
        {
            await _client.Vault.DeletePaymentToken(new SdkVault.DeletePaymentTokenRequest { Id = vaultId }, SendOnce, token);
            return true;
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x.Name, x.Message, x.DebugId, x.Details?.Select(d => d.Issue)) : null);

    /// <summary>True when the vaulted token is still there (used to settle an unknown delete outcome).</summary>
    public async Task<bool> VaultedCardExistsAsync(string vaultId, CancellationToken ct)
    {
        try
        {
            using var cts = Linked(ct);
            await _client.Vault.GetPaymentToken(new SdkVault.GetPaymentTokenRequest { Id = vaultId }, null, cts.Token);
            return true;
        }
        catch (ApiException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.BadRequest)
        {
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate("vault.get-payment-token", ex, write: false);
        }
    }

    // ---------------------------------------------------------------- orders / authorization

    public Task<PayPalOrderResult> CreateOrderAsync(decimal amount, string customId, string requestId, CancellationToken ct) =>
        Write<PayPalOrderResult, PayPalServerSdk.Errors.CreateOrderError>("orders.create", async token =>
        {
            var order = await _client.Orders.CreateOrder(new SdkOrders.CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = _settings.CurrencyCode, Value = FormatMoney(amount) }
                        }
                    ]
                }
            }, SendOnce, token);
            if (string.IsNullOrEmpty(order.Id))
                throw new PaymentException(502, "paypal_unreadable", "PayPal did not return an order identifier.", outcomeUnknown: true);
            return new PayPalOrderResult(order.Id, order.Status?.Value ?? "UNKNOWN", null);
        }, e => e.TryGetError(out var x) ? Describe(x.Name, x.Message, x.DebugId, x.Details?.Select(d => d.Issue)) : null);

    /// <summary>Authorizes the PayPal order with a one-off card or a vaulted card id. No buyer approval is involved.</summary>
    public Task<PayPalOrderResult> AuthorizeOrderAsync(string payPalOrderId, CardInput? card, string? vaultId, string requestId, CancellationToken ct) =>
        Write<PayPalOrderResult, PayPalServerSdk.Errors.AuthorizeOrderError>("orders.authorize", async token =>
        {
            var response = await _client.Orders.AuthorizeOrder(new SdkOrders.AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource
                    {
                        Card = vaultId != null
                            ? new CardRequest { VaultId = vaultId }
                            : new CardRequest { Name = card!.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode }
                    }
                }
            }, SendOnce, token);
            var status = response.Status?.Value ?? "UNKNOWN";
            var auth = response.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault();
            return new PayPalOrderResult(response.Id ?? payPalOrderId, status, auth is { Id: not null }
                ? new PayPalAuthorization(auth.Id, auth.Status?.Value ?? "UNKNOWN", Parse(auth.Amount), ParseDate(auth.CreateTime), ParseDate(auth.ExpirationTime))
                : null);
        }, e => e.TryGetError(out var x) ? Describe(x.Name, x.Message, x.DebugId, x.Details?.Select(d => d.Issue)) : null);

    /// <summary>Reads the order back: status and authorization (used to settle repeats and unknown outcomes).</summary>
    public async Task<PayPalOrderResult?> GetOrderAsync(string payPalOrderId, CancellationToken ct)
    {
        try
        {
            using var cts = Linked(ct);
            var order = await _client.Orders.GetOrder(new SdkOrders.GetOrderRequest { Id = payPalOrderId }, null, cts.Token);
            var auth = order.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault();
            return new PayPalOrderResult(order.Id ?? payPalOrderId, order.Status?.Value ?? "UNKNOWN", auth is { Id: not null }
                ? new PayPalAuthorization(auth.Id, auth.Status?.Value ?? "UNKNOWN", Parse(auth.Amount), ParseDate(auth.CreateTime), ParseDate(auth.ExpirationTime))
                : null);
        }
        catch (ApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate("orders.get", ex, write: false);
        }
    }

    public async Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        try
        {
            using var cts = Linked(ct);
            var a = await _client.Payments.GetAuthorizedPayment(new SdkPayments.GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, null, cts.Token);
            return new PayPalAuthorization(a.Id ?? authorizationId, a.Status?.Value ?? "UNKNOWN", Parse(a.Amount), ParseDate(a.CreateTime), ParseDate(a.ExpirationTime));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PaymentException)
        {
            throw Translate("payments.get-authorization", ex, write: false);
        }
    }

    /// <summary>Renews an authorization. PayPal may keep the id or issue a new one; the returned id is authoritative.</summary>
    public Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, string requestId, CancellationToken ct) =>
        Write<PayPalAuthorization, PayPalServerSdk.Errors.ReauthorizePaymentError>("payments.reauthorize", async token =>
        {
            var a = await _client.Payments.ReauthorizePayment(new SdkPayments.ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation"
            }, SendOnce, token);
            return new PayPalAuthorization(a.Id ?? authorizationId, a.Status?.Value ?? "UNKNOWN", Parse(a.Amount), ParseDate(a.CreateTime), ParseDate(a.ExpirationTime));
        }, e => e.TryGetError(out var x) ? Describe(x.Name, x.Message, x.DebugId, x.Details?.Select(d => d.Issue)) : null);

    public Task<PayPalAuthorization> VoidAsync(string authorizationId, string requestId, CancellationToken ct) =>
        Write<PayPalAuthorization, PayPalServerSdk.Errors.VoidPaymentError>("payments.void", async token =>
        {
            var a = await _client.Payments.VoidPayment(new SdkPayments.VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId
            }, SendOnce, token);
            return new PayPalAuthorization(a.Id ?? authorizationId, a.Status?.Value ?? "VOIDED", Parse(a.Amount), ParseDate(a.CreateTime), ParseDate(a.ExpirationTime));
        }, e => e.TryGetError(out var x) ? Describe(x.Name, x.Message, x.DebugId, x.Details?.Select(d => d.Issue)) : null);

    // ---------------------------------------------------------------- capture / refund

    public async Task<PayPalCapture> CaptureAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct)
    {
        var capture = await Write<PayPalCapture, PayPalServerSdk.Errors.CaptureAuthorizedPaymentError>("payments.capture", async token =>
        {
            var c = await _client.Payments.CaptureAuthorizedPayment(new SdkPayments.CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest { Amount = ToMoney(amount), FinalCapture = true }
            }, SendOnce, token);
            return ToCapture(c);
        }, e => e.TryGetError(out var x) ? Describe(x.Name, x.Message, x.DebugId, x.Details?.Select(d => d.Issue)) : null);

        if (capture.Fee == null || capture.Net == null)
        {
            // Fee and net are PayPal's to report; one read-back, never computed locally.
            try { capture = await GetCaptureAsync(capture.Id, ct) ?? capture; }
            catch (PaymentException ex) { _logger.LogWarning("Capture {CaptureId} fee/net read-back failed: {Code}", capture.Id, ex.Code); }
        }
        return capture;
    }

    public async Task<PayPalCapture?> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        try
        {
            using var cts = Linked(ct);
            var c = await _client.Payments.GetCapturedPayment(new SdkPayments.GetCapturedPaymentRequest { CaptureId = captureId }, null, cts.Token);
            return ToCapture(c);
        }
        catch (ApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PaymentException)
        {
            throw Translate("payments.get-capture", ex, write: false);
        }
    }

    private static PayPalCapture ToCapture(CapturedPayment c)
    {
        var b = c.SellerReceivableBreakdown;
        return new PayPalCapture(c.Id ?? throw new PaymentException(502, "paypal_unreadable", "PayPal did not return a capture identifier.", outcomeUnknown: true),
            c.Status?.Value ?? "UNKNOWN", Parse(c.Amount) ?? Parse(b?.GrossAmount), Parse(b?.PaypalFee), Parse(b?.NetAmount));
    }

    public Task<PayPalRefund> RefundAsync(string captureId, decimal amount, string requestId, CancellationToken ct) =>
        Write<PayPalRefund, PayPalServerSdk.Errors.RefundCapturedPaymentError>("payments.refund", async token =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new SdkPayments.RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest { Amount = ToMoney(amount) }
            }, SendOnce, token);
            return ToRefund(r);
        }, e => e.TryGetError(out var x) ? Describe(x.Name, x.Message, x.DebugId, x.Details?.Select(d => d.Issue)) : null);

    public async Task<PayPalRefund?> GetRefundAsync(string refundId, CancellationToken ct)
    {
        try
        {
            using var cts = Linked(ct);
            var r = await _client.Payments.GetRefund(new SdkPayments.GetRefundRequest { RefundId = refundId }, null, cts.Token);
            return ToRefund(r);
        }
        catch (ApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PaymentException)
        {
            throw Translate("payments.get-refund", ex, write: false);
        }
    }

    private static PayPalRefund ToRefund(Refund r)
    {
        var b = r.SellerPayableBreakdown;
        return new PayPalRefund(r.Id ?? throw new PaymentException(502, "paypal_unreadable", "PayPal did not return a refund identifier.", outcomeUnknown: true),
            r.Status?.Value ?? "UNKNOWN", Parse(r.Amount), Parse(b?.PaypalFee), Parse(b?.NetAmount));
    }

    // ---------------------------------------------------------------- reporting

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        try
        {
            using var cts = Linked(ct);
            var r = await _client.TransactionSearch.SearchTransactions(new SdkSearch.SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                PageSize = 500,
                Page = page
            }, null, cts.Token);
            var rows = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i != null).Select(i =>
                new PayPalTransaction(i!.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
                    decimal.TryParse(i.TransactionAmount?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var a) ? a : null,
                    i.TransactionAmount?.CurrencyCode,
                    decimal.TryParse(i.FeeAmount?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var f) ? f : null,
                    ParseDate(i.TransactionInitiationDate), i.InvoiceId, i.CustomField)).ToList();
            return new TransactionPage(rows, r.Page ?? page, r.TotalPages ?? 1, r.TotalItems ?? rows.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PaymentException)
        {
            throw Translate("transaction-search", ex, write: false);
        }
    }

    // ---------------------------------------------------------------- plumbing


    internal sealed record ErrorInfo(string Code, string? DebugId, string Detail);

    private static ErrorInfo Describe(string? name, string? message, string? debugId, IEnumerable<string?>? issues)
    {
        var issueText = issues == null ? "" : string.Join(",", issues.Where(i => !string.IsNullOrWhiteSpace(i)));
        return new ErrorInfo(string.IsNullOrWhiteSpace(issueText) ? (name ?? "paypal_error") : issueText, debugId, message ?? "PayPal rejected the request.");
    }

    private CancellationTokenSource Linked(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>
    /// Runs a write on the call budget alone (a client hang-up never cuts a write after PayPal may have acted).
    /// </summary>
    private async Task<T> Write<T, TError>(string operation, Func<CancellationToken, Task<T>> call, Func<TError, ErrorInfo?> describe)
        where TError : ApiError
    {
        using var cts = new CancellationTokenSource(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (PaymentException)
        {
            throw;
        }
        catch (ApiException<TError> ex)
        {
            throw FromStatus(operation, (int)ex.StatusCode, describe(ex.Error), ex);
        }
        catch (Exception ex)
        {
            throw Translate(operation, ex, write: true);
        }
    }

    private PaymentException Translate(string operation, Exception ex, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
            {
                var status = (int)rde.StatusCode;
                _logger.LogWarning("PayPal {Operation}: unreadable response body (HTTP {Status}).", operation, status);
                // Unreadable 2xx = the call may have worked; an unreadable error body is still a refusal/5xx.
                return status is >= 200 and < 300
                    ? new PaymentException(502, "paypal_unreadable", "PayPal answered in an unexpected format; the outcome is unknown.", outcomeUnknown: true, inner: ex)
                    : FromStatus(operation, status, null, ex);
            }
            case ApiException api:
                return FromStatus(operation, (int)api.StatusCode, null, ex);
            case SdkTimeoutException:
                _logger.LogWarning("PayPal {Operation}: timed out.", operation);
                return new PaymentException(504, "paypal_timeout", "PayPal did not answer in time; the outcome is unknown.", outcomeUnknown: true, inner: ex);
            case SdkConnectionException:
                _logger.LogWarning("PayPal {Operation}: connection failure.", operation);
                return new PaymentException(502, "paypal_unreachable", "PayPal could not be reached; the outcome is unknown.", outcomeUnknown: true, inner: ex);
            case OperationCanceledException:
                _logger.LogWarning("PayPal {Operation}: call budget exhausted.", operation);
                return new PaymentException(504, "paypal_timeout", "The PayPal call exceeded its time budget; the outcome is unknown.", outcomeUnknown: true, inner: ex);
            case AuthSchemeException:
                _logger.LogError("PayPal {Operation}: authentication with PayPal failed (check the configured credentials).", operation);
                return new PaymentException(502, "paypal_auth", "The payment provider is not available.", inner: ex);
            default:
                _logger.LogError(ex, "PayPal {Operation}: unexpected failure.", operation);
                return new PaymentException(500, "payment_internal", "Unexpected payment failure.", outcomeUnknown: write, inner: ex);
        }
    }

    private PaymentException FromStatus(string operation, int status, ErrorInfo? info, Exception inner)
    {
        _logger.LogWarning("PayPal {Operation}: HTTP {Status} code={Code} debug_id={DebugId}", operation, status, info?.Code, info?.DebugId);
        if (status is 401 or 403 && operation != "vault.get-payment-token")
            return new PaymentException(502, "paypal_auth", "The payment provider rejected this application's credentials.", info?.DebugId, inner: inner);
        if (status == 429)
            return new PaymentException(503, "paypal_rate_limited", "The payment provider is busy; try again shortly.", info?.DebugId, inner: inner);
        if (status >= 500)
            return new PaymentException(502, "paypal_unavailable", "The payment provider failed; the outcome is unknown.", info?.DebugId, outcomeUnknown: true, inner: inner);
        var code = info?.Code ?? "paypal_rejected";
        var message = info != null ? $"PayPal rejected the request ({info.Code}): {info.Detail}" : "PayPal rejected the request.";
        return new PaymentException(status == 409 ? 409 : 422, code, message, info?.DebugId, inner: inner);
    }
}
