using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public record PayPalAuthorization(string Id, string? Status, decimal? Amount, DateTimeOffset? Expiration,
    DateTimeOffset? CreatedAt, string? CardBrand, string? CardLastDigits);
public record PayPalCapture(string Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net);
public record PayPalRefund(string Id, string? Status, decimal? Amount);
public record PayPalSavedCard(string Id, string? Brand, string? LastDigits, string? Expiry);
public record PayPalSavedCards(IReadOnlyList<PayPalSavedCard> Cards, int? TotalItems, bool Truncated);
public record PayPalTransaction(string Id, string? ReferenceId, string? EventCode, string? Status, string? Amount,
    string? Currency, string? Date, string? InvoiceId);
public record PayPalOrderOutcome(string? Status, bool PayerActionRequired, PayPalAuthorization? Authorization);

/// <summary>
/// The only place that talks to PayPal. Every call goes through the paypal-server-sdk client; failures leave
/// as <see cref="PayPalCallException"/>. Writes carry a real PayPal-Request-Id and are replayed with the SAME
/// id when the outcome is unknown, so PayPal holds exactly one record.
/// </summary>
public class PayPalGateway
{
    private const int WriteAttempts = 3;
    private const string Representation = "return=representation";

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---------------------------------------------------------------- orders / authorization

    public Task<string> CreateOrderAsync(string requestId, string invoiceId, string currency, string amount, CancellationToken ct) =>
        Send("CreateOrder", true, async c =>
        {
            var order = await _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            InvoiceId = invoiceId,
                            Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = amount }
                        }
                    ]
                }
            }, cancellationToken: c);
            return order.Id ?? throw new InvalidOperationException("PayPal returned no order id.");
        }, Describe<CreateOrderError>(e => e.TryGetError(out var x) ? From(x) : null), ct);

    /// <summary>Authorize with card details (one-off) or a vaulted card id. Card data is passed through, never kept.</summary>
    public Task<PayPalOrderOutcome> AuthorizeAsync(string paypalOrderId, string requestId, CardRequest card, CancellationToken ct) =>
        Send("AuthorizeOrder", true, async c =>
        {
            var r = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card }
                }
            }, cancellationToken: c);

            var auth = r.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            var payerAction = r.Status == OrderStatus.PayerActionRequired
                || (auth is null && r.Links?.Any(l => (l.Rel ?? "").Contains("approve", StringComparison.OrdinalIgnoreCase)
                                                     || (l.Rel ?? "").Contains("payer-action", StringComparison.OrdinalIgnoreCase)) == true);
            return new PayPalOrderOutcome(r.Status?.Value, payerAction,
                auth?.Id is null ? null : new PayPalAuthorization(auth.Id, auth.Status?.Value, Dec(auth.Amount?.Value),
                    Time(auth.ExpirationTime), Time(auth.CreateTime), r.PaymentSource?.Card?.Brand?.Value, r.PaymentSource?.Card?.LastDigits));
        }, Describe<AuthorizeOrderError>(e => e.TryGetError(out var x) ? From(x) : null), ct);

    public Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        Send("GetAuthorizedPayment", false, async c =>
        {
            var a = await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: c);
            return ToAuth(a);
        }, Describe<GetAuthorizedPaymentError>(e => e.TryGetError(out var x) ? From(x) : null), ct);

    public Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, string requestId, string currency, string amount, CancellationToken ct) =>
        Send("ReauthorizePayment", true, async c =>
        {
            var a = await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = amount } }
            }, cancellationToken: c);
            return ToAuth(a);
        }, Describe<ReauthorizePaymentError>(e => e.TryGetError(out var x) ? From(x) : null), ct);

    public Task<PayPalAuthorization> VoidAsync(string authorizationId, string requestId, CancellationToken ct) =>
        Send("VoidPayment", true, async c =>
        {
            var a = await _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation
            }, cancellationToken: c);
            return a is null ? new PayPalAuthorization(authorizationId, "VOIDED", null, null, null, null, null) : ToAuth(a);
        }, Describe<VoidPaymentError>(e => e.TryGetError(out var x) ? From(x) : null), ct);

    // ---------------------------------------------------------------- capture / refund

    public Task<PayPalCapture> CaptureAsync(string authorizationId, string requestId, string currency, string amount, CancellationToken ct) =>
        Send("CaptureAuthorizedPayment", true, async c =>
        {
            var cap = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = amount },
                    FinalCapture = true
                }
            }, cancellationToken: c);
            return ToCapture(cap);
        }, Describe<CaptureAuthorizedPaymentError>(e => e.TryGetError(out var x) ? From(x) : null), ct);

    public Task<PayPalCapture> GetCaptureAsync(string captureId, CancellationToken ct) =>
        Send("GetCapturedPayment", false, async c =>
            ToCapture(await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: c)),
            Describe<GetCapturedPaymentError>(e => e.TryGetError(out var x) ? From(x) : null), ct);

    public Task<PayPalRefund> RefundAsync(string captureId, string requestId, string currency, string amount, CancellationToken ct) =>
        Send("RefundCapturedPayment", true, async c =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new RefundRequest { Amount = new Money { CurrencyCode = currency, Value = amount } }
            }, cancellationToken: c);
            return new PayPalRefund(r.Id ?? throw new InvalidOperationException("PayPal returned no refund id."),
                r.Status?.Value, Dec(r.Amount?.Value));
        }, Describe<RefundCapturedPaymentError>(e => e.TryGetError(out var x) ? From(x) : null), ct);

    public Task<PayPalRefund> GetRefundAsync(string refundId, CancellationToken ct) =>
        Send("GetRefund", false, async c =>
        {
            var r = await _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: c);
            return new PayPalRefund(r.Id ?? refundId, r.Status?.Value, Dec(r.Amount?.Value));
        }, Describe<GetRefundError>(e => e.TryGetError(out var x) ? From(x) : null), ct);

    // ---------------------------------------------------------------- vault

    public Task<PayPalSavedCard> CreateTokenAsync(string customerId, string requestId, PaymentTokenRequestCard card, CancellationToken ct) =>
        Send("CreatePaymentToken", true, async c =>
        {
            var t = await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { Id = customerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource { Card = card }
                }
            }, cancellationToken: c);
            var cd = t.PaymentSource?.Card;
            return new PayPalSavedCard(t.Id ?? throw new InvalidOperationException("PayPal returned no vault id."),
                cd?.Brand?.Value, cd?.LastDigits, cd?.Expiry);
        }, Describe<CreatePaymentTokenError>(e => e.TryGetErrorPaymentMethodTokens(out var x) ? From(x) : null), ct);

    /// <summary>All of a customer's tokens (PayPal pages at 5, up to 10 pages); Truncated is set if the cap cut the list.</summary>
    public async Task<PayPalSavedCards> ListTokensAsync(string customerId, CancellationToken ct)
    {
        var cards = new List<PayPalSavedCard>();
        int? total = null;
        const int maxPage = 10;
        for (var page = 1; page <= maxPage; page++)
        {
            var p = page;
            CustomerVaultPaymentTokensResponse r;
            try
            {
                r = await Send("ListCustomerPaymentTokens", false, c => _client.Vault.ListCustomerPaymentTokens(
                new ListCustomerPaymentTokensRequest { CustomerId = customerId, Page = p, PageSize = 5, TotalRequired = true },
                cancellationToken: c),
                Describe<ListCustomerPaymentTokensError>(e => e.TryGetErrorPaymentMethodTokens(out var x) ? From(x) : null), ct);
            }
            catch (PayPalCallException ex) when (ex.HttpStatus == 404)
            {
                // PayPal has no customer yet: nothing is saved
                return new PayPalSavedCards(cards, 0, false);
            }
            total = r.TotalItems ?? total;
            var tokens = r.PaymentTokens ?? [];
            foreach (var t in tokens)
            {
                if (t.Id is null) continue;
                var cd = t.PaymentSource?.Card;
                cards.Add(new PayPalSavedCard(t.Id, cd?.Brand?.Value, cd?.LastDigits, cd?.Expiry));
            }
            if (tokens.Count == 0 || (r.TotalPages is { } tp && page >= tp) || (total is { } tt && cards.Count >= tt))
                return new PayPalSavedCards(cards, total, false);
        }
        return new PayPalSavedCards(cards, total, total is null || cards.Count < total);
    }

    public Task DeleteTokenAsync(string tokenId, CancellationToken ct) =>
        Send<bool>("DeletePaymentToken", false, async c =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: c);
            return true;
        }, Describe<DeletePaymentTokenError>(e => e.TryGetErrorPaymentMethodTokens(out var x) ? From(x) : null), ct);

    // ---------------------------------------------------------------- reporting

    /// <summary>One page of PayPal's transaction search for a window of at most 31 days.</summary>
    public Task<(IReadOnlyList<PayPalTransaction> Items, int TotalPages, int TotalItems)> SearchPageAsync(
        DateTimeOffset startUtc, DateTimeOffset endUtc, int page, CancellationToken ct) =>
        Send("SearchTransactions", false, async c =>
        {
            var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = Rfc3339(startUtc),
                EndDate = Rfc3339(endUtc),
                Page = page,
                PageSize = 500,
                Fields = "transaction_info"
            }, cancellationToken: c);
            var items = (r.TransactionDetails ?? [])
                .Select(d => d.TransactionInfo)
                .Where(t => t?.TransactionId is not null)
                .Select(t => new PayPalTransaction(t!.TransactionId!, t.PaypalReferenceId, t.TransactionEventCode,
                    t.TransactionStatus, t.TransactionAmount?.Value, t.TransactionAmount?.CurrencyCode,
                    t.TransactionInitiationDate, t.InvoiceId))
                .ToList();
            return ((IReadOnlyList<PayPalTransaction>)items, r.TotalPages ?? 1, r.TotalItems ?? items.Count);
        }, DescribeRaw, ct);

    /// <summary>Case B (RawError) operations: keep the status and a short body excerpt (reporting data, no card data).</summary>
    private static ErrInfo? DescribeRaw(ApiException ex)
    {
        if (ex is not ApiException<PayPalServerSdk.Core.ErrorResponse.RawError> raw) return null;
        string? body = null;
        try { body = raw.Error.ReadAsString(); } catch { /* body unreadable */ }
        if (body is { Length: > 300 }) body = body[..300];
        return new ErrInfo(null, body, null, []);
    }

    public static string Rfc3339(DateTimeOffset t) =>
        t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- plumbing

    private record ErrInfo(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

    private static ErrInfo? From(Error? e) => e is null ? null :
        new ErrInfo(e.Name, e.Message, e.DebugId,
            (e.Details ?? []).Select(d => d.Issue + (string.IsNullOrEmpty(d.Description) ? "" : ": " + d.Description)).ToList());

    private static ErrInfo? From(ErrorPaymentMethodTokens? e) => e is null ? null :
        new ErrInfo(e.Name, e.Message, e.DebugId,
            (e.Details ?? []).Select(d => d.Issue + (string.IsNullOrEmpty(d.Description) ? "" : ": " + d.Description)).ToList());

    private static Func<ApiException, ErrInfo?> Describe<TError>(Func<TError, ErrInfo?> read) =>
        ex => ex is ApiException<TError> typed ? read(typed.Error) : null;

    private async Task<T> Send<T>(string op, bool write, Func<CancellationToken, Task<T>> call,
        Func<ApiException, ErrInfo?> describe, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var result = await call(ct);
                _logger.LogInformation("PayPal {Operation} ok", op);
                return result;
            }
            catch (ResponseDeserializationException ex)
            {
                var ok2xx = (int)ex.StatusCode is >= 200 and < 300;
                _logger.LogWarning("PayPal {Operation} unreadable response (HTTP {Status}), attempt {Attempt}", op, (int)ex.StatusCode, attempt);
                if (write && ok2xx && attempt < WriteAttempts) { await Pause(attempt, ct); continue; }
                throw new PayPalCallException(op, (int)ex.StatusCode, null, "PayPal's response could not be read.", null, [], write && ok2xx, ex);
            }
            catch (ApiException ex)
            {
                var info = describe(ex);
                var status = (int)ex.StatusCode;
                _logger.LogWarning("PayPal {Operation} failed HTTP {Status} {Name} debug_id={DebugId} issues={Issues}",
                    op, status, info?.Name, info?.DebugId, string.Join(",", info?.Issues ?? []));
                if (write && status >= 500 && attempt < WriteAttempts) { await Pause(attempt, ct); continue; }
                throw new PayPalCallException(op, status, info?.Name, info?.Message, info?.DebugId, info?.Issues ?? [], write && status >= 500, ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning("PayPal {Operation} connection failure ({Type}), attempt {Attempt}", op, ex.GetType().Name, attempt);
                if (write && attempt < WriteAttempts) { await Pause(attempt, ct); continue; }
                throw new PayPalCallException(op, null, null, ex is SdkTimeoutException ? "PayPal did not answer in time." : "PayPal is unreachable.", null, [], write, ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError("PayPal {Operation}: our PayPal credentials were refused or are missing", op);
                throw new PayPalCallException(op, null, "AUTHENTICATION", "The application's PayPal credentials were rejected or are not configured.", null, [], false, ex);
            }
        }
    }

    private static Task Pause(int attempt, CancellationToken ct) =>
        Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), ct);

    private static PayPalAuthorization ToAuth(PaymentAuthorization a) =>
        new(a.Id ?? "", a.Status?.Value, Dec(a.Amount?.Value), Time(a.ExpirationTime), Time(a.CreateTime), null, null);

    private static PayPalCapture ToCapture(CapturedPayment c)
    {
        var b = c.SellerReceivableBreakdown;
        return new PayPalCapture(c.Id ?? throw new InvalidOperationException("PayPal returned no capture id."),
            c.Status?.Value, Dec(b?.GrossAmount?.Value) ?? Dec(c.Amount?.Value), Dec(b?.PaypalFee?.Value), Dec(b?.NetAmount?.Value));
    }

    private static decimal? Dec(string? s) =>
        decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? Time(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
}
