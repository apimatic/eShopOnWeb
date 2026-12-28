using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>One-off card details. Held only in memory for the duration of a call; never persisted or logged.</summary>
public sealed record CardInput(string? Name, string Number, string Expiry, string SecurityCode)
{
    public override string ToString() => "CardInput(***)";
}

public sealed record SavedToken(string TokenId, string CustomerId, string? Brand, string? Last4, string? Expiry);

public sealed record AuthResult(string PayPalOrderId, string? OrderStatus, string? AuthorizationId, string? AuthorizationStatus,
    decimal? Amount, string? Currency, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, string? Brand, string? Last4)
{
    public bool PayerActionRequired => string.Equals(OrderStatus, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase);
}

public sealed record AuthInfo(string Id, string? Status, decimal? Amount, string? Currency, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);

public sealed record CaptureResult(string Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net);

public sealed record RefundResult(string Id, string? Status, decimal? Amount, string? CustomId);

public sealed record PayPalOrderState(string Id, string? Status, IReadOnlyList<AuthInfo> Authorizations,
    IReadOnlyList<CaptureResult> Captures, IReadOnlyList<RefundResult> Refunds);

public sealed record ReportedTransaction(string Id, string? EventCode, string? Status, decimal? Amount, string? Currency,
    decimal? Fee, string? ReferenceId, string? InitiatedAt);

public sealed record ReportPage(IReadOnlyList<ReportedTransaction> Items, int Page, int TotalPages);

/// <summary>Every PayPal call in the application goes through here (paypal-server-sdk), with one error boundary.</summary>
public class PayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _log;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> log)
    {
        _client = client;
        _settings = settings.Value;
        _log = log;
    }

    private readonly record struct ErrInfo(string? Issue, string? Message, string? DebugId);

    private static ErrInfo Info(Error? e) =>
        e is null ? default : new ErrInfo(e.Details?.FirstOrDefault()?.Issue, e.Message, e.DebugId);

    private static ErrInfo Info(ErrorPaymentMethodTokens? e) =>
        e is null ? default : new ErrInfo(e.Details?.FirstOrDefault()?.Issue, e.Message, e.DebugId);

    /// <summary>The single error boundary: SDK failures become PayPalException with a caller-safe message.</summary>
    private async Task<T> Call<T, TErr>(string op, Func<TErr, ErrInfo> read, Func<CancellationToken, Task<T>> call, bool write)
        where TErr : class
    {
        // Whole-call budget; deliberately not tied to the caller's abort token so a hang-up cannot cut a write
        // PayPal is already carrying out (the caller's retry then finds the record).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TErr> ex)
        {
            var info = read(ex.Error);
            var status = (int)ex.StatusCode;
            _log.LogWarning("PayPal {Op} refused: status {Status} issue {Issue} debug_id {DebugId}", op, status, info.Issue, info.DebugId);
            var msg = info.Message is null ? $"PayPal refused the request (HTTP {status})." : $"PayPal: {info.Message}" + (info.Issue is null ? "" : $" ({info.Issue})");
            throw new PayPalException(Classify(status, write), msg, status, info.Issue, info.DebugId, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _log.LogError("PayPal {Op}: unreadable response, status {Status}", op, status);
            var kind = status is >= 200 and < 300 ? (write ? PayPalFailure.UnknownOutcome : PayPalFailure.Unavailable) : Classify(status, write);
            throw new PayPalException(kind, "PayPal returned a response that could not be processed.", status, null, null, ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _log.LogWarning("PayPal {Op} failed: status {Status}", op, status);
            throw new PayPalException(Classify(status, write), $"PayPal request failed (HTTP {status}).", status, null, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError("PayPal {Op} timed out", op);
            throw new PayPalException(write ? PayPalFailure.UnknownOutcome : PayPalFailure.Unavailable, "PayPal did not answer in time.", null, null, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError("PayPal {Op} unreachable", op);
            throw new PayPalException(write ? PayPalFailure.UnknownOutcome : PayPalFailure.Unavailable, "PayPal could not be reached.", null, null, null, ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
        {
            throw new PayPalException(write ? PayPalFailure.UnknownOutcome : PayPalFailure.Unavailable, "PayPal call exceeded its time budget.", null, null, null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex.InnerException, "PayPal {Op}: authentication with PayPal failed (check PayPal:ClientId/ClientSecret)", op);
            throw new PayPalException(PayPalFailure.Unavailable, "Payment provider is unavailable.", null, null, null, ex);
        }
    }

    private static PayPalFailure Classify(int status, bool write) => status switch
    {
        404 => PayPalFailure.NotFound,
        409 => PayPalFailure.Conflict,
        401 or 403 or 429 => PayPalFailure.Unavailable,
        >= 500 => write ? PayPalFailure.UnknownOutcome : PayPalFailure.Unavailable,
        _ => PayPalFailure.Rejected,
    };

    private static ErrInfo RawInfo(PayPalServerSdk.Core.ErrorResponse.RawError _) => default;

    private const string Rep = "return=representation";

    private static decimal? Dec(Money? m) => m is null ? null : decimal.Parse(m.Value, CultureInfo.InvariantCulture);
    private static DateTimeOffset? Ts(string? s) => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
    private Money MoneyOf(decimal amount) => new Money { CurrencyCode = _settings.CurrencyCode, Value = _settings.Format(amount) };

    private static AuthInfo ToAuth(string id, AuthorizationStatus? st, Money? amount, string? created, string? expires) =>
        new(id, st?.Value, Dec(amount), amount?.CurrencyCode, Ts(created), Ts(expires));

    // ---------------------------------------------------------------- saved cards (vault)

    public Task<SavedToken> CreateToken(CardInput card, string? existingCustomerId, string merchantCustomerId, string requestId) =>
        Call<SavedToken, CreatePaymentTokenError>("vault.create", e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : default, async ct =>
        {
            var r = await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                        }
                    },
                    Customer = existingCustomerId is not null
                        ? new Customer { Id = existingCustomerId }
                        : new Customer { MerchantCustomerId = merchantCustomerId },
                },
            }, cancellationToken: ct);

            var c = r.PaymentSource?.Card;
            if (c?.VerificationStatus is not null)
                _log.LogInformation("Vault verification status {Status}", c.VerificationStatus.Value);
            if (r.Id is null || r.Customer?.Id is null)
                throw new PayPalException(PayPalFailure.UnknownOutcome, "PayPal saved the card but did not return its identifiers.");
            return new SavedToken(r.Id, r.Customer.Id, c?.Brand?.Value, c?.LastDigits, c?.Expiry);
        }, write: true);

    /// <summary>All token ids PayPal holds for the customer (pages of 5, up to PayPal's 10-page cap).</summary>
    public Task<IReadOnlyList<string>> ListTokenIds(string customerId) =>
        Call<IReadOnlyList<string>, ListCustomerPaymentTokensError>("vault.list", e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : default, async ct =>
        {
            var ids = new List<string>();
            for (var page = 1; page <= 10; page++)
            {
                var r = await _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest
                { CustomerId = customerId, Page = page, PageSize = 5, TotalRequired = true }, cancellationToken: ct);
                var tokens = r.PaymentTokens ?? new List<PaymentTokenResponse>();
                ids.AddRange(tokens.Where(t => t.Id is not null).Select(t => t.Id!));
                if (tokens.Count < 5 || (r.TotalPages is int tp && page >= tp)) break;
            }
            return (IReadOnlyList<string>)ids;
        }, write: false);

    public Task DeleteToken(string tokenId) =>
        Call<bool, DeletePaymentTokenError>("vault.delete", e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : default, async ct =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct);
            return true;
        }, write: true);

    // ---------------------------------------------------------------- authorize

    public Task<string> CreateOrder(decimal total, string referenceId, string requestId) =>
        Call<string, CreateOrderError>("orders.create", e => e.TryGetError(out var x) ? Info(x) : default, async ct =>
        {
            var r = await _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            ReferenceId = referenceId,
                            CustomId = referenceId,
                            Amount = new AmountWithBreakdown { CurrencyCode = _settings.CurrencyCode, Value = _settings.Format(total) },
                        }
                    ],
                },
            }, cancellationToken: ct);
            return r.Id ?? throw new PayPalException(PayPalFailure.UnknownOutcome, "PayPal did not return an order id.");
        }, write: true);

    public Task<AuthResult> AuthorizeOrder(string payPalOrderId, CardInput? card, string? vaultId, string requestId) =>
        Call<AuthResult, AuthorizeOrderError>("orders.authorize", e => e.TryGetError(out var x) ? Info(x) : default, async ct =>
        {
            var r = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = Rep,
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource
                    {
                        Card = card is not null
                            ? new CardRequest { Name = card.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode }
                            : new CardRequest { VaultId = vaultId },
                    },
                },
            }, cancellationToken: ct);
            var a = r.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            return new AuthResult(r.Id ?? payPalOrderId, r.Status?.Value, a?.Id, a?.Status?.Value, Dec(a?.Amount), a?.Amount?.CurrencyCode,
                Ts(a?.CreateTime), Ts(a?.ExpirationTime), r.PaymentSource?.Card?.Brand?.Value, r.PaymentSource?.Card?.LastDigits);
        }, write: true);

    public Task<PayPalOrderState> GetOrder(string payPalOrderId) =>
        Call<PayPalOrderState, GetOrderError>("orders.get", e => e.TryGetError(out var x) ? Info(x) : default, async ct =>
        {
            var r = await _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct);
            var pays = r.PurchaseUnits?.Select(u => u.Payments).Where(p => p is not null).ToList() ?? [];
            var auths = pays.SelectMany(p => p!.Authorizations ?? []).Where(a => a.Id is not null)
                .Select(a => ToAuth(a.Id!, a.Status, a.Amount, a.CreateTime, a.ExpirationTime)).ToList();
            var caps = pays.SelectMany(p => p!.Captures ?? []).Where(c => c.Id is not null)
                .Select(c => new CaptureResult(c.Id!, c.Status?.Value, Dec(c.Amount), Dec(c.SellerReceivableBreakdown?.PaypalFee), Dec(c.SellerReceivableBreakdown?.NetAmount))).ToList();
            var refs = pays.SelectMany(p => p!.Refunds ?? []).Where(x => x.Id is not null)
                .Select(x => new RefundResult(x.Id!, x.Status?.Value, Dec(x.Amount), x.CustomId)).ToList();
            return new PayPalOrderState(r.Id ?? payPalOrderId, r.Status?.Value, auths, caps, refs);
        }, write: false);

    // ---------------------------------------------------------------- authorization lifecycle

    public Task<AuthInfo> GetAuthorization(string authorizationId) =>
        Call<AuthInfo, GetAuthorizedPaymentError>("payments.getAuthorization", e => e.TryGetError(out var x) ? Info(x) : default, async ct =>
        {
            var r = await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct);
            return ToAuth(r.Id ?? authorizationId, r.Status, r.Amount, r.CreateTime, r.ExpirationTime);
        }, write: false);

    public Task<AuthInfo> Reauthorize(string authorizationId, decimal amount, string requestId) =>
        Call<AuthInfo, ReauthorizePaymentError>("payments.reauthorize", e => e.TryGetError(out var x) ? Info(x) : default, async ct =>
        {
            var r = await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Rep,
                Body = new ReauthorizeRequest { Amount = MoneyOf(amount) },
            }, cancellationToken: ct);
            return ToAuth(r.Id ?? authorizationId, r.Status, r.Amount, r.CreateTime, r.ExpirationTime);
        }, write: true);

    public Task<CaptureResult> Capture(string authorizationId, decimal amount, string requestId) =>
        Call<CaptureResult, CaptureAuthorizedPaymentError>("payments.capture", e => e.TryGetError(out var x) ? Info(x) : default, async ct =>
        {
            var r = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Rep,
                Body = new CaptureRequest { Amount = MoneyOf(amount), FinalCapture = true },
            }, cancellationToken: ct);
            var b = r.SellerReceivableBreakdown;
            return new CaptureResult(r.Id ?? throw new PayPalException(PayPalFailure.UnknownOutcome, "PayPal did not return a capture id."),
                r.Status?.Value, Dec(r.Amount), Dec(b?.PaypalFee), Dec(b?.NetAmount));
        }, write: true);

    public Task<CaptureResult> GetCapture(string captureId) =>
        Call<CaptureResult, GetCapturedPaymentError>("payments.getCapture", e => e.TryGetError(out var x) ? Info(x) : default, async ct =>
        {
            var r = await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct);
            var b = r.SellerReceivableBreakdown;
            return new CaptureResult(r.Id ?? captureId, r.Status?.Value, Dec(r.Amount), Dec(b?.PaypalFee), Dec(b?.NetAmount));
        }, write: false);

    public Task<AuthInfo> Void(string authorizationId, string requestId) =>
        Call<AuthInfo, VoidPaymentError>("payments.void", e => e.TryGetError(out var x) ? Info(x) : default, async ct =>
        {
            var r = await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId, Prefer = Rep }, cancellationToken: ct);
            return ToAuth(r?.Id ?? authorizationId, r?.Status, r?.Amount, r?.CreateTime, r?.ExpirationTime);
        }, write: true);

    // ---------------------------------------------------------------- refunds

    public Task<RefundResult> Refund(string captureId, decimal amount, string requestId, string customId) =>
        Call<RefundResult, RefundCapturedPaymentError>("payments.refund", e => e.TryGetError(out var x) ? Info(x) : default, async ct =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Rep,
                Body = new RefundRequest { Amount = MoneyOf(amount), CustomId = customId },
            }, cancellationToken: ct);
            return new RefundResult(r.Id ?? throw new PayPalException(PayPalFailure.UnknownOutcome, "PayPal did not return a refund id."),
                r.Status?.Value, Dec(r.Amount), r.CustomId);
        }, write: true);

    public Task<RefundResult> GetRefund(string refundId) =>
        Call<RefundResult, GetRefundError>("payments.getRefund", e => e.TryGetError(out var x) ? Info(x) : default, async ct =>
        {
            var r = await _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: ct);
            return new RefundResult(r.Id ?? refundId, r.Status?.Value, Dec(r.Amount), r.CustomId);
        }, write: false);

    // ---------------------------------------------------------------- reporting

    public Task<ReportPage> SearchTransactions(DateTimeOffset start, DateTimeOffset end, int page) =>
        Call<ReportPage, PayPalServerSdk.Core.ErrorResponse.RawError>("reporting.search", RawInfo, async ct =>
        {
            const string fmt = "yyyy-MM-dd'T'HH:mm:ss'Z'";
            var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString(fmt, CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString(fmt, CultureInfo.InvariantCulture),
                PageSize = 500,
                Page = page,
            }, cancellationToken: ct);
            var items = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(t => t?.TransactionId is not null)
                .Select(t => new ReportedTransaction(t!.TransactionId!, t.TransactionEventCode, t.TransactionStatus,
                    t.TransactionAmount is null ? null : decimal.Parse(t.TransactionAmount.Value, CultureInfo.InvariantCulture),
                    t.TransactionAmount?.CurrencyCode,
                    t.FeeAmount is null ? null : decimal.Parse(t.FeeAmount.Value, CultureInfo.InvariantCulture),
                    t.PaypalReferenceId, t.TransactionInitiationDate)).ToList();
            return new ReportPage(items, r.Page ?? page, r.TotalPages ?? 1);
        }, write: false);
}
