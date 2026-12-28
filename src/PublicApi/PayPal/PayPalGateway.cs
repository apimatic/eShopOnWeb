using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public record PayPalAuthorization(string? AuthorizationId, string? Status, decimal? Amount, DateTimeOffset? ExpiresAt);
public record PayPalOrderState(string Id, string? Status, bool PayerActionRequired, PayPalAuthorization? Authorization, IReadOnlyList<PayPalCapture> Captures, IReadOnlyList<PayPalRefund> Refunds);
public record PayPalCapture(string Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net);
public record PayPalRefund(string Id, string? Status, decimal? Amount, string? CustomId);
public record PayPalVaultToken(string Id, string? CustomerId, string? MerchantCustomerId, string? Brand, string? LastDigits, string? Expiry, string? Name);
public record CardInput(string Number, string Expiry, string SecurityCode, string? Name);
public record TransactionRow(string? TransactionId, string? ReferenceId, string? EventCode, string? Status, decimal? Amount, string? Currency, string? InvoiceId, string? Date);
public record TransactionPage(IReadOnlyList<TransactionRow> Rows, int Page, int TotalPages);

/// <summary>
/// The one place the PayPal Server SDK is called. Owns the call budgets, the SDK-to-domain translation and the error
/// ladder. Request bodies (which carry card data) are never logged here and SDK body logging is off.
/// </summary>
public class PayPalGateway
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(45);

    private readonly PayPalServerSdkClient _client;
    private readonly string _currency;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _currency = settings.Value.Currency.Trim().ToUpperInvariant();
        _logger = logger;
    }

    public string Currency => _currency;

    public static string FormatMoney(decimal amount) =>
        Math.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture);

    private static decimal? ParseMoney(string? v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseTime(string? v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private Money MoneyOf(decimal amount) => new() { CurrencyCode = _currency, Value = FormatMoney(amount) };

    // ───────────────────────── error boundary ─────────────────────────

    private record ErrInfo(string? Issue, string Message, string? DebugId);

    private async Task<T> Run<T, TErr>(string op, bool write, CancellationToken ct,
        Func<CancellationToken, Task<T>> call, Func<TErr, ErrInfo?> describe) where TErr : ApiError
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(write ? CancellationToken.None : ct);
        cts.CancelAfter(write ? WriteBudget : ReadBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TErr> ex)
        {
            var info = describe(ex.Error);
            if (info is null && ex.Error.TryGetRawError(out var raw))
                info = new ErrInfo(null, $"HTTP {(int)ex.StatusCode}", null);
            info ??= new ErrInfo(null, $"HTTP {(int)ex.StatusCode}", null);
            _logger.LogWarning("PayPal {Op} refused: status={Status} issue={Issue} debug_id={DebugId}", op, (int)ex.StatusCode, info.Issue, info.DebugId);
            throw new PayPalRejectedException((int)ex.StatusCode, info.Issue,
                $"PayPal refused {op}: {info.Message}{(info.DebugId is null ? "" : $" (PayPal debug_id {info.DebugId})")}", info.DebugId, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning("PayPal {Op} returned an unreadable body: status={Status}", op, (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new PayPalUnknownOutcomeException($"PayPal {op} answered with a response that could not be read; the outcome is unknown.", ex);
            throw new PayPalRejectedException((int)ex.StatusCode, null, $"PayPal refused {op} (HTTP {(int)ex.StatusCode}).", null, ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("PayPal {Op} failed: status={Status}", op, (int)ex.StatusCode);
            throw new PayPalRejectedException((int)ex.StatusCode, null, $"PayPal {op} failed (HTTP {(int)ex.StatusCode}).", null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("PayPal {Op} timed out", op);
            throw new PayPalUnknownOutcomeException($"PayPal {op} timed out; the outcome is unknown. Repeat the same request.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Op} connection failure", op);
            throw new PayPalUnknownOutcomeException($"PayPal {op} could not be completed (connection failure); the outcome is unknown. Repeat the same request.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials missing or rejected");
            throw new PaymentException(502, "PAYPAL_AUTH", "The payment provider is unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested || write)
        {
            throw new PayPalUnknownOutcomeException($"PayPal {op} exceeded its time budget; the outcome is unknown.");
        }
    }

    private static ErrInfo? FromError(PayPalServerSdk.Models.Error e) =>
        new(e.Details?.FirstOrDefault()?.Issue ?? e.Name, e.Details?.FirstOrDefault()?.Description ?? e.Message, e.DebugId);

    private static ErrInfo? FromVault(ErrorPaymentMethodTokens e) =>
        new(e.Name, e.Message, e.DebugId);

    // ───────────────────────── orders ─────────────────────────

    private static PayPalOrderState ToState(string id, OrderStatus? status, IReadOnlyList<PurchaseUnit>? units)
    {
        var payments = units?.FirstOrDefault()?.Payments;
        var auth = payments?.Authorizations?.FirstOrDefault();
        return new PayPalOrderState(
            id,
            status?.Value,
            status is not null && status.Is("PAYER_ACTION_REQUIRED"),
            auth is null ? null : new PayPalAuthorization(auth.Id, auth.Status?.Value, ParseMoney(auth.Amount?.Value), ParseTime(auth.ExpirationTime)),
            (payments?.Captures ?? []).Select(c => new PayPalCapture(c.Id ?? "", c.Status?.Value, ParseMoney(c.Amount?.Value),
                ParseMoney(c.SellerReceivableBreakdown?.PaypalFee?.Value), ParseMoney(c.SellerReceivableBreakdown?.NetAmount?.Value))).ToList(),
            (payments?.Refunds ?? []).Select(r => new PayPalRefund(r.Id ?? "", r.Status?.Value, ParseMoney(r.Amount?.Value), r.CustomId)).ToList());
    }

    public Task<string> CreateAuthorizeOrderAsync(string invoiceId, decimal amount, string requestId) =>
        Run<string, PayPalServerSdk.Errors.CreateOrderError>("create order", true, default, async ct =>
        {
            var order = await _client.Orders.CreateOrder(new PayPalServerSdk.Requests.Orders.CreateOrderRequest
            {
                Prefer = "return=representation",
                PayPalRequestId = requestId,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            InvoiceId = invoiceId,
                            CustomId = invoiceId,
                            Amount = new AmountWithBreakdown { CurrencyCode = _currency, Value = FormatMoney(amount) },
                        }
                    ],
                },
            }, cancellationToken: ct);
            return order.Id ?? throw new PayPalUnknownOutcomeException("PayPal created an order without an id.");
        }, e => e.TryGetError(out var v) ? FromError(v) : null);

    /// <summary>Authorizes with a one-off card (number/expiry/cvv) or a vaulted card.</summary>
    public Task<PayPalOrderState> AuthorizeAsync(string paypalOrderId, CardInput? card, string? vaultId, string requestId) =>
        Run<PayPalOrderState, PayPalServerSdk.Errors.AuthorizeOrderError>("authorize order", true, default, async ct =>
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
                : new CardRequest { Name = card!.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode };

            var r = await _client.Orders.AuthorizeOrder(new PayPalServerSdk.Requests.Orders.AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                Prefer = "return=representation",
                PayPalRequestId = requestId,
                Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest } },
            }, cancellationToken: ct);
            return ToState(r.Id ?? paypalOrderId, r.Status, r.PurchaseUnits);
        }, e => e.TryGetError(out var v) ? FromError(v) : null);

    public Task<PayPalOrderState> GetOrderAsync(string paypalOrderId, CancellationToken ct = default) =>
        Run<PayPalOrderState, PayPalServerSdk.Errors.GetOrderError>("get order", false, ct, async c =>
        {
            var o = await _client.Orders.GetOrder(new PayPalServerSdk.Requests.Orders.GetOrderRequest { Id = paypalOrderId }, cancellationToken: c);
            return ToState(o.Id ?? paypalOrderId, o.Status, o.PurchaseUnits);
        }, e => e.TryGetError(out var v) ? FromError(v) : null);

    // ───────────────────────── payments ─────────────────────────

    private static PayPalAuthorization ToAuth(PaymentAuthorization a) =>
        new(a.Id, a.Status?.Value, ParseMoney(a.Amount?.Value), ParseTime(a.ExpirationTime));

    public Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct = default) =>
        Run<PayPalAuthorization, PayPalServerSdk.Errors.GetAuthorizedPaymentError>("get authorization", false, ct, async c =>
            ToAuth(await _client.Payments.GetAuthorizedPayment(new PayPalServerSdk.Requests.Payments.GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: c)),
            e => e.TryGetError(out var v) ? FromError(v) : null);

    public Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, decimal amount, string requestId) =>
        Run<PayPalAuthorization, PayPalServerSdk.Errors.ReauthorizePaymentError>("reauthorize", true, default, async c =>
            ToAuth(await _client.Payments.ReauthorizePayment(new PayPalServerSdk.Requests.Payments.ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = MoneyOf(amount) },
            }, cancellationToken: c)),
            e => e.TryGetError(out var v) ? FromError(v) : null);

    public Task<PayPalCapture> CaptureAsync(string authorizationId, decimal amount, string invoiceId, string requestId) =>
        Run<PayPalCapture, PayPalServerSdk.Errors.CaptureAuthorizedPaymentError>("capture", true, default, async c =>
        {
            var r = await _client.Payments.CaptureAuthorizedPayment(new PayPalServerSdk.Requests.Payments.CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest { Amount = MoneyOf(amount), FinalCapture = true, InvoiceId = invoiceId },
            }, cancellationToken: c);
            return new PayPalCapture(r.Id ?? throw new PayPalUnknownOutcomeException("PayPal captured without returning an id."),
                r.Status?.Value, ParseMoney(r.Amount?.Value),
                ParseMoney(r.SellerReceivableBreakdown?.PaypalFee?.Value), ParseMoney(r.SellerReceivableBreakdown?.NetAmount?.Value));
        }, e => e.TryGetError(out var v) ? FromError(v) : null);

    public Task<PayPalAuthorization> VoidAsync(string authorizationId, string requestId) =>
        Run<PayPalAuthorization, PayPalServerSdk.Errors.VoidPaymentError>("void authorization", true, default, async c =>
        {
            var r = await _client.Payments.VoidPayment(new PayPalServerSdk.Requests.Payments.VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
            }, cancellationToken: c);
            return r is null ? new PayPalAuthorization(authorizationId, "VOIDED", null, null) : ToAuth(r);
        }, e => e.TryGetError(out var v) ? FromError(v) : null);

    public Task<PayPalRefund> RefundAsync(string captureId, decimal amount, string requestId, string customId) =>
        Run<PayPalRefund, PayPalServerSdk.Errors.RefundCapturedPaymentError>("refund", true, default, async c =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new PayPalServerSdk.Requests.Payments.RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest { Amount = MoneyOf(amount), CustomId = customId },
            }, cancellationToken: c);
            return new PayPalRefund(r.Id ?? throw new PayPalUnknownOutcomeException("PayPal refunded without returning an id."),
                r.Status?.Value, ParseMoney(r.Amount?.Value), r.CustomId);
        }, e => e.TryGetError(out var v) ? FromError(v) : null);

    public Task<PayPalRefund> GetRefundAsync(string refundId, CancellationToken ct = default) =>
        Run<PayPalRefund, PayPalServerSdk.Errors.GetRefundError>("get refund", false, ct, async c =>
        {
            var r = await _client.Payments.GetRefund(new PayPalServerSdk.Requests.Payments.GetRefundRequest { RefundId = refundId }, cancellationToken: c);
            return new PayPalRefund(r.Id ?? refundId, r.Status?.Value, ParseMoney(r.Amount?.Value), r.CustomId);
        }, e => e.TryGetError(out var v) ? FromError(v) : null);

    // ───────────────────────── vault ─────────────────────────

    public Task<PayPalVaultToken> CreatePaymentTokenAsync(string merchantCustomerId, CardInput card, string requestId) =>
        Run<PayPalVaultToken, PayPalServerSdk.Errors.CreatePaymentTokenError>("vault card", true, default, async c =>
        {
            var r = await _client.Vault.CreatePaymentToken(new PayPalServerSdk.Requests.Vault.CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard { Name = card.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode },
                    },
                },
            }, cancellationToken: c);
            return ToToken(r);
        }, e => e.TryGetErrorPaymentMethodTokens(out var v) ? FromVault(v) : null);

    private static PayPalVaultToken ToToken(PaymentTokenResponse r)
    {
        var card = r.PaymentSource?.Card;
        return new PayPalVaultToken(r.Id ?? throw new PayPalUnknownOutcomeException("PayPal vaulted without returning an id."),
            r.Customer?.Id, r.Customer?.MerchantCustomerId, card?.Brand?.Value, card?.LastDigits, card?.Expiry, card?.Name);
    }

    public Task<PayPalVaultToken> GetPaymentTokenAsync(string vaultId, CancellationToken ct = default) =>
        Run<PayPalVaultToken, PayPalServerSdk.Errors.GetPaymentTokenError>("get vaulted card", false, ct, async c =>
            ToToken(await _client.Vault.GetPaymentToken(new PayPalServerSdk.Requests.Vault.GetPaymentTokenRequest { Id = vaultId }, cancellationToken: c)),
            e => e.TryGetErrorPaymentMethodTokens(out var v) ? FromVault(v) : null);

    public Task<bool> DeletePaymentTokenAsync(string vaultId) =>
        Run<bool, PayPalServerSdk.Errors.DeletePaymentTokenError>("delete vaulted card", true, default, async c =>
        {
            await _client.Vault.DeletePaymentToken(new PayPalServerSdk.Requests.Vault.DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: c);
            return true;
        }, e => e.TryGetErrorPaymentMethodTokens(out var v) ? FromVault(v) : null);

    // ───────────────────────── transaction search ─────────────────────────

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ReadBudget);
        try
        {
            var r = await _client.TransactionSearch.SearchTransactions(new PayPalServerSdk.Requests.TransactionSearch.SearchTransactionsRequest
            {
                StartDate = from.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = to.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                Fields = "transaction_info",
                BalanceAffectingRecordsOnly = "N",
                PageSize = 500,
                Page = page,
            }, cancellationToken: cts.Token);
            var rows = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new TransactionRow(
                i!.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
                ParseMoney(i.TransactionAmount?.Value), i.TransactionAmount?.CurrencyCode, i.InvoiceId, i.TransactionInitiationDate)).ToList();
            return new TransactionPage(rows, r.Page ?? page, r.TotalPages ?? page);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("PayPal transaction search refused: status={Status}", (int)ex.StatusCode);
            var detail = SafeBody(ex.Error);
            throw new PaymentException((int)ex.StatusCode is 400 or 404 or 422 ? 422 : 502, "PAYPAL_SEARCH_FAILED",
                $"PayPal transaction search failed (HTTP {(int)ex.StatusCode}){detail}", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PayPalRejectedException((int)ex.StatusCode, null, "PayPal transaction search returned a response that could not be processed.", null, ex);
        }
        catch (Exception ex) when (ex is SdkConnectionException or AuthSchemeException)
        {
            throw new PaymentException(502, "PAYPAL_UNAVAILABLE", "PayPal transaction search is unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PaymentException(503, "PAYPAL_TIMEOUT", "PayPal transaction search timed out.");
        }
    }

    private static string SafeBody(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(s) ? "" : ": " + (s.Length > 300 ? s[..300] : s);
        }
        catch { return ""; }
    }
}
