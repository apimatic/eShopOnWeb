using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using M = PayPalServerSdk.Models;
using E = PayPalServerSdk.Models.Enums;
using Req = PayPalServerSdk.Requests;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record CardInput(string? Name, string Number, string Expiry, string SecurityCode);
public record AuthorizeResult(string PayPalOrderId, string OrderStatus, string? AuthorizationId, string? AuthorizationStatus,
    decimal? HeldAmount, string? HeldCurrency, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, string? Brand, string? Last4, bool PayerActionRequired);
public record AuthorizationInfo(string Id, string? Status, decimal? Amount, DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt, DateTimeOffset? ExpiresAt);
public record CaptureInfo(string Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net);
public record RefundInfo(string Id, string? Status, decimal? Amount);
public record TokenInfo(string Id, string? Brand, string? Last4, string? Expiry, string? CustomerId, string? Status);
public record PayPalTransaction(string? TransactionId, string? ReferenceId, string? Status, decimal? Amount, string? Currency, string? InitiatedAt, string? InvoiceId, string? EventCode);
public record SearchPage(IReadOnlyList<PayPalTransaction> Items, int Page, int TotalPages, string? LastRefreshed);

/// <summary>
/// The one place that talks to PayPal, exclusively through the paypal-server-sdk client. Every SDK failure is
/// translated to a caller-safe <see cref="PaymentException"/>; request bodies (card data) are never logged.
/// </summary>
public class PayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly string _currency;
    private readonly ILogger<PayPalGateway> _log;
    /// <summary>Total budget for the PayPal calls of one handler (per-attempt timeout is configured on the client).</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> log)
    {
        _client = client;
        _currency = settings.Value.Currency!.Trim().ToUpperInvariant();
        _log = log;
    }

    public string Currency => _currency;
    public static string Fmt(decimal v) => v.ToString("F2", CultureInfo.InvariantCulture);
    private static decimal? Parse(string? s) => decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private static DateTimeOffset? Date(string? s) => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
    private M.Money Money(decimal v) => new() { CurrencyCode = _currency, Value = Fmt(v) };

    // ---- error translation -------------------------------------------------------------------------------

    private async Task<T> Run<T, TErr>(string op, Func<Task<T>> call, Func<TErr, (string? Name, string? DebugId, string? Issue)> read, bool write)
    {
        try { return await call(); }
        catch (ApiException<TErr> ex)
        {
            var (name, debugId, issue) = read(ex.Error);
            throw Translate(op, (int)ex.StatusCode, name, issue, debugId, ex);
        }
        catch (ApiException<RawError> ex) { throw Translate(op, (int)ex.StatusCode, null, null, null, ex); }
        catch (ResponseDeserializationException ex)
        {
            // A 2xx we cannot read is an unknown outcome; an unreadable error body is still a rejection.
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            throw ok
                ? new PaymentException(502, "PAYPAL_UNREADABLE_RESPONSE", "PayPal answered with a response that could not be processed.", null, write, ex)
                : Translate(op, (int)ex.StatusCode, null, null, null, ex);
        }
        catch (ApiException ex) { throw Translate(op, (int)ex.StatusCode, null, null, null, ex); }
        catch (SdkTimeoutException ex) { throw new PaymentException(504, "PAYPAL_TIMEOUT", "PayPal did not answer in time.", null, write, ex); }
        catch (SdkConnectionException ex) { throw new PaymentException(502, "PAYPAL_UNREACHABLE", "PayPal could not be reached.", null, write, ex); }
        catch (AuthSchemeException ex)
        {
            _log.LogError("PayPal credentials were refused or are missing: {Reason}", ex.InnerException?.GetType().Name);
            throw new PaymentException(502, "PAYPAL_AUTH_FAILED", "The payment provider is unavailable (merchant credentials were not accepted).", null, false, ex);
        }
    }

    private PaymentException Translate(string op, int status, string? name, string? issue, string? debugId, Exception inner)
    {
        _log.LogWarning("PayPal {Operation} failed: status={Status} name={Name} issue={Issue} debug_id={DebugId}", op, status, name, issue, debugId);
        var detail = string.Join(" - ", new[] { name, issue }.Where(s => !string.IsNullOrEmpty(s)));
        var msg = $"PayPal rejected {op}" + (detail.Length > 0 ? $" ({detail})" : $" (HTTP {status})") + (debugId is null ? "." : $". debug_id={debugId}");
        var code = issue ?? name ?? $"PAYPAL_HTTP_{status}";
        return status switch
        {
            400 or 422 => new PaymentException(422, code, msg, debugId, false, inner),
            409 => new PaymentException(409, code, msg, debugId, false, inner),
            404 => new PaymentException(502, code, msg, debugId, false, inner),
            429 => new PaymentException(503, "PAYPAL_RATE_LIMITED", "The payment provider is busy; try again shortly.", debugId, false, inner),
            401 or 403 => new PaymentException(502, "PAYPAL_NOT_PERMITTED", "The payment provider is unavailable.", debugId, false, inner),
            _ => new PaymentException(502, code, msg, debugId, status >= 500, inner)
        };
    }

    private static (string?, string?, string?) ReadErr(M.Error? e) =>
        (e?.Name, e?.DebugId, e?.Details?.FirstOrDefault()?.Issue);
    private static (string?, string?, string?) ReadTokenErr(M.ErrorPaymentMethodTokens? e) =>
        (e?.Name, e?.DebugId, e?.Details?.FirstOrDefault()?.Issue);

    public static bool IsStatus(PaymentException ex, int paypalIssueHint) => false;

    // ---- orders ------------------------------------------------------------------------------------------

    public async Task<string> CreateOrderAsync(string localRef, decimal amount, string requestId, CancellationToken ct)
    {
        var order = await Run<M.Order, PayPalServerSdk.Errors.CreateOrderError>("create order", () => _client.Orders.CreateOrder(
            new Req.Orders.CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new M.OrderRequest
                {
                    Intent = E.CheckoutPaymentIntent.Authorize,
                    PurchaseUnits = [new M.PurchaseUnitRequest { ReferenceId = localRef, CustomId = localRef, Amount = new M.AmountWithBreakdown { CurrencyCode = _currency, Value = Fmt(amount) } }]
                }
            }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? ReadErr(x) : default, true);
        return order.Id ?? throw new PaymentException(502, "PAYPAL_UNREADABLE_RESPONSE", "PayPal did not return an order id.", null, true);
    }

    public async Task<AuthorizeResult> AuthorizeOrderAsync(string paypalOrderId, CardInput? card, string? vaultId, string requestId, CancellationToken ct)
    {
        var cardReq = vaultId is not null
            ? new M.CardRequest { VaultId = vaultId }
            : new M.CardRequest { Name = card!.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode };
        var r = await Run<M.OrderAuthorizeResponse, PayPalServerSdk.Errors.AuthorizeOrderError>("authorize order", () => _client.Orders.AuthorizeOrder(
            new Req.Orders.AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new M.OrderAuthorizeRequest { PaymentSource = new M.OrderAuthorizeRequestPaymentSource { Card = cardReq } }
            }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? ReadErr(x) : default, true);
        return MapAuthorized(r.Id ?? paypalOrderId, r.Status, r.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault(),
            r.PaymentSource?.Card);
    }

    public async Task<AuthorizeResult> GetOrderAsync(string paypalOrderId, CancellationToken ct)
    {
        var o = await Run<M.Order, PayPalServerSdk.Errors.GetOrderError>("get order", () => _client.Orders.GetOrder(
            new Req.Orders.GetOrderRequest { Id = paypalOrderId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? ReadErr(x) : default, false);
        return MapAuthorized(o.Id ?? paypalOrderId, o.Status, o.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault(), null);
    }

    private AuthorizeResult MapAuthorized(string orderId, E.OrderStatus? status, M.AuthorizationWithAdditionalData? auth, M.CardResponse? card)
    {
        var st = status?.Value ?? "";
        return new AuthorizeResult(orderId, st, auth?.Id, auth?.Status?.Value, Parse(auth?.Amount?.Value), auth?.Amount?.CurrencyCode,
            Date(auth?.CreateTime), Date(auth?.ExpirationTime), card?.Brand?.Value, card?.LastDigits,
            st == E.OrderStatus.PayerActionRequired.Value);
    }

    // ---- authorizations / captures / refunds ---------------------------------------------------------------

    public async Task<AuthorizationInfo> GetAuthorizationAsync(string authId, CancellationToken ct)
    {
        var a = await Run<M.PaymentAuthorization, PayPalServerSdk.Errors.GetAuthorizedPaymentError>("get authorization", () => _client.Payments.GetAuthorizedPayment(
            new Req.Payments.GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? ReadErr(x) : default, false);
        return new AuthorizationInfo(a.Id ?? authId, a.Status?.Value, Parse(a.Amount?.Value), Date(a.CreateTime), Date(a.UpdateTime), Date(a.ExpirationTime));
    }

    public async Task<CaptureInfo> CaptureAsync(string authId, decimal amount, string requestId, CancellationToken ct)
    {
        var c = await Run<M.CapturedPayment, PayPalServerSdk.Errors.CaptureAuthorizedPaymentError>("capture", () => _client.Payments.CaptureAuthorizedPayment(
            new Req.Payments.CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new M.CaptureRequest { Amount = Money(amount), FinalCapture = true }
            }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? ReadErr(x) : default, true);
        return MapCapture(c);
    }

    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Run<M.CapturedPayment, PayPalServerSdk.Errors.GetCapturedPaymentError>("get capture", () => _client.Payments.GetCapturedPayment(
            new Req.Payments.GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? ReadErr(x) : default, false);
        return MapCapture(c);
    }

    private static CaptureInfo MapCapture(M.CapturedPayment c) => new(c.Id ?? "", c.Status?.Value, Parse(c.Amount?.Value),
        Parse(c.SellerReceivableBreakdown?.PaypalFee?.Value), Parse(c.SellerReceivableBreakdown?.NetAmount?.Value));

    public async Task<AuthorizationInfo> ReauthorizeAsync(string authId, decimal amount, string requestId, CancellationToken ct)
    {
        var a = await Run<M.PaymentAuthorization, PayPalServerSdk.Errors.ReauthorizePaymentError>("reauthorize", () => _client.Payments.ReauthorizePayment(
            new Req.Payments.ReauthorizePaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new M.ReauthorizeRequest { Amount = Money(amount) }
            }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? ReadErr(x) : default, true);
        return new AuthorizationInfo(a.Id ?? authId, a.Status?.Value, Parse(a.Amount?.Value), Date(a.CreateTime), Date(a.UpdateTime), Date(a.ExpirationTime));
    }

    public async Task<AuthorizationInfo> VoidAsync(string authId, string requestId, CancellationToken ct)
    {
        var a = await Run<M.PaymentAuthorization, PayPalServerSdk.Errors.VoidPaymentError>("void authorization", () => _client.Payments.VoidPayment(
            new Req.Payments.VoidPaymentRequest { AuthorizationId = authId, PayPalRequestId = requestId, Prefer = "return=representation" }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? ReadErr(x) : default, true);
        return new AuthorizationInfo(a.Id ?? authId, a.Status?.Value, Parse(a.Amount?.Value), Date(a.CreateTime), Date(a.UpdateTime), Date(a.ExpirationTime));
    }

    public async Task<RefundInfo> RefundAsync(string captureId, decimal amount, string customId, string requestId, CancellationToken ct)
    {
        var r = await Run<M.Refund, PayPalServerSdk.Errors.RefundCapturedPaymentError>("refund", () => _client.Payments.RefundCapturedPayment(
            new Req.Payments.RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new M.RefundRequest { Amount = Money(amount), CustomId = customId }
            }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? ReadErr(x) : default, true);
        return new RefundInfo(r.Id ?? "", r.Status?.Value, Parse(r.Amount?.Value));
    }

    public async Task<RefundInfo> GetRefundAsync(string refundId, CancellationToken ct)
    {
        var r = await Run<M.Refund, PayPalServerSdk.Errors.GetRefundError>("get refund", () => _client.Payments.GetRefund(
            new Req.Payments.GetRefundRequest { RefundId = refundId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? ReadErr(x) : default, false);
        return new RefundInfo(r.Id ?? refundId, r.Status?.Value, Parse(r.Amount?.Value));
    }

    // ---- vault -------------------------------------------------------------------------------------------

    public async Task<(TokenInfo Token, bool PayerActionRequired)> CreatePaymentTokenAsync(CardInput card, string merchantCustomerId, string requestId, CancellationToken ct)
    {
        var t = await Run<M.PaymentTokenResponse, PayPalServerSdk.Errors.CreatePaymentTokenError>("save card", () => _client.Vault.CreatePaymentToken(
            new Req.Vault.CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new M.PaymentTokenRequest
                {
                    Customer = new M.Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new M.PaymentTokenRequestPaymentSource
                    {
                        Card = new M.PaymentTokenRequestCard { Name = card.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode }
                    }
                }
            }, cancellationToken: ct),
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? ReadTokenErr(x) : default, true);
        return (MapToken(t), false);
    }

    public async Task<TokenInfo> GetPaymentTokenAsync(string tokenId, CancellationToken ct)
    {
        var t = await Run<M.PaymentTokenResponse, PayPalServerSdk.Errors.GetPaymentTokenError>("get saved card", () => _client.Vault.GetPaymentToken(
            new Req.Vault.GetPaymentTokenRequest { Id = tokenId }, cancellationToken: ct),
            e => e.TryGetErrorPaymentMethodTokens(out var x) ? ReadTokenErr(x) : default, false);
        return MapToken(t);
    }

    private static TokenInfo MapToken(M.PaymentTokenResponse t) => new(t.Id ?? "", t.PaymentSource?.Card?.Brand?.Value,
        t.PaymentSource?.Card?.LastDigits, t.PaymentSource?.Card?.Expiry, t.Customer?.Id, null);

    /// <summary>Deletes the vault token. A token PayPal no longer has (404) counts as deleted.</summary>
    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            await _client.Vault.DeletePaymentToken(new Req.Vault.DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct);
        }
        catch (ApiException<PayPalServerSdk.Errors.DeletePaymentTokenError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
        catch (ApiException<PayPalServerSdk.Errors.DeletePaymentTokenError> ex)
        {
            var (n, d, i) = ex.Error.TryGetErrorPaymentMethodTokens(out var x) ? ReadTokenErr(x) : default;
            throw Translate("delete saved card", (int)ex.StatusCode, n, i, d, ex);
        }
        catch (ApiException ex) { throw Translate("delete saved card", (int)ex.StatusCode, null, null, null, ex); }
        catch (SdkTimeoutException ex) { throw new PaymentException(504, "PAYPAL_TIMEOUT", "PayPal did not answer in time.", null, true, ex); }
        catch (SdkConnectionException ex) { throw new PaymentException(502, "PAYPAL_UNREACHABLE", "PayPal could not be reached.", null, true, ex); }
        catch (AuthSchemeException ex) { throw new PaymentException(502, "PAYPAL_AUTH_FAILED", "The payment provider is unavailable.", null, false, ex); }
    }

    // ---- reporting ---------------------------------------------------------------------------------------

    public async Task<SearchPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        var r = await Run<M.SearchResponse, RawError>("transaction search", () => _client.TransactionSearch.SearchTransactions(
            new Req.TransactionSearch.SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                BalanceAffectingRecordsOnly = "N",
                PageSize = 500,
                Page = page
            }, cancellationToken: ct),
            _ => default, false);
        var items = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new PayPalTransaction(
            i!.TransactionId, i.PaypalReferenceId, i.TransactionStatus, Parse(i.TransactionAmount?.Value), i.TransactionAmount?.CurrencyCode,
            i.TransactionInitiationDate, i.InvoiceId, i.TransactionEventCode)).ToList();
        return new SearchPage(items, r.Page ?? page, r.TotalPages ?? page, r.LastRefreshedDatetime);
    }
}
