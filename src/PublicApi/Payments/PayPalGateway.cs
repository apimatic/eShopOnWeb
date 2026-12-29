using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The only place that talks to PayPal, through the PayPal Server SDK. Writes are sent once
/// (SDK retries off) under a real PayPal-Request-Id; reads keep the client's retries.
/// </summary>
public sealed class PayPalGateway : IPayPalGateway
{
    // Every write passes this: the SDK must never resend a write on its own.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(40);
    private const string Representation = "return=representation";

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error plumbing

    private sealed record ErrInfo(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues)
    {
        public static readonly ErrInfo None = new(null, null, null, Array.Empty<string>());
    }

    private static ErrInfo Describe(PayPalServerSdk.Models.Error? e) => e is null ? ErrInfo.None :
        new(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).ToList());

    private static ErrInfo Describe(ErrorPaymentMethodTokens? e) => e is null ? ErrInfo.None :
        new(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).ToList());

    private static string? DebugIdFromHeaders(System.Net.Http.Headers.HttpResponseHeaders headers) =>
        headers.TryGetValues("Paypal-Debug-Id", out var v) ? v.FirstOrDefault() : null;

    /// <summary>
    /// The one catch ladder. Refusals carry PayPal's error name/issues/debug id (never request data);
    /// a dropped call, timeout or unreadable 2xx is an unknown outcome; our own credentials failing is "unavailable".
    /// </summary>
    private async Task<T> Run<T, TErr>(string op, bool write, Func<CancellationToken, Task<T>> call,
        Func<TErr, ErrInfo> read, CancellationToken ct)
    {
        using var cts = write
            ? new CancellationTokenSource(WriteBudget)                       // a hang-up never cuts a write short
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!write) cts.CancelAfter(ReadBudget);
        try
        {
            var result = await call(cts.Token);
            _logger.LogInformation("PayPal {Operation} succeeded", op);
            return result;
        }
        catch (ApiException<TErr> ex)
        {
            var info = read(ex.Error);
            throw Refused(op, ex, info, DebugIdFromHeaders(ex.Headers));
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            if (status is >= 200 and < 300)
            {
                _logger.LogWarning("PayPal {Operation} returned an unreadable {Status} body: outcome unknown", op, status);
                throw new PayPalGatewayException(PayPalFailureKind.Unknown, status,
                    "PayPal answered but the answer could not be read; the outcome is unknown.", DebugIdFromHeaders(ex.Headers), null, ex);
            }
            throw Refused(op, ex, ErrInfo.None, DebugIdFromHeaders(ex.Headers));
        }
        catch (ApiException ex)
        {
            throw Refused(op, ex, ErrInfo.None, DebugIdFromHeaders(ex.Headers));
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("PayPal {Operation} timed out after {Timeout}", op, ex.Timeout);
            throw new PayPalGatewayException(PayPalFailureKind.Unknown, null, "PayPal did not answer in time; the outcome is unknown.", null, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Operation} connection failed: {Type}", op, ex.InnerException?.GetType().Name);
            throw new PayPalGatewayException(PayPalFailureKind.Unknown, null, "PayPal could not be reached; the outcome is unknown.", null, null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("PayPal {Operation}: credentials are missing or were rejected ({Cause})", op, ex.InnerException?.GetType().Name);
            throw new PayPalGatewayException(PayPalFailureKind.Unavailable, null, "The payment provider is unavailable.", null, null, ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("PayPal {Operation} exceeded its time budget", op);
            throw new PayPalGatewayException(PayPalFailureKind.Unknown, null, "PayPal did not answer in time; the outcome is unknown.", null, null, ex);
        }
    }

    private PayPalGatewayException Refused(string op, ApiException ex, ErrInfo info, string? headerDebugId)
    {
        var status = (int)ex.StatusCode;
        var debugId = info.DebugId ?? headerDebugId;
        _logger.LogWarning("PayPal {Operation} refused: HTTP {Status} {Name} issues=[{Issues}] debug_id={DebugId}",
            op, status, info.Name, string.Join(",", info.Issues), debugId);
        // 401/403 mean OUR credentials or permissions: the shopper did nothing wrong.
        var kind = status is 401 or 403 ? PayPalFailureKind.Unavailable : PayPalFailureKind.Refused;
        var message = info.Message ?? $"PayPal refused the request (HTTP {status}).";
        return new PayPalGatewayException(kind, status, message, debugId, info.Issues, ex);
    }

    private Task<T> Write<T, TErr>(string op, Func<CancellationToken, Task<T>> call, Func<TErr, ErrInfo> read) =>
        Run(op, true, call, read, CancellationToken.None);

    private Task<T> Read<T, TErr>(string op, Func<CancellationToken, Task<T>> call, Func<TErr, ErrInfo> read, CancellationToken ct) =>
        Run(op, false, call, read, ct);

    private static ErrInfo OrdersErr(Func<(bool, PayPalServerSdk.Models.Error?)> f) { var (ok, e) = f(); return ok ? Describe(e) : ErrInfo.None; }

    // ---------------------------------------------------------------- authorize / capture / void / refund

    public async Task<AuthorizeOutcome> AuthorizeAsync(AuthorizeCardRequest r, CancellationToken ct)
    {
        var amount = new AmountWithBreakdown { CurrencyCode = r.Currency, Value = PaymentMath.Format(r.Amount) };
        var card = r.VaultId is not null
            ? new CardRequest { VaultId = r.VaultId }
            : new CardRequest
            {
                Name = r.Card!.Name,
                Number = r.Card.Number,
                Expiry = r.Card.Expiry,
                SecurityCode = r.Card.SecurityCode,
                BillingAddress = ToSdkAddress(r.Card.Billing)
            };

        var created = await Write<PayPalServerSdk.Models.Order, CreateOrderError>("CreateOrder", t => _client.Orders.CreateOrder(
            new CreateOrderRequest
            {
                PayPalRequestId = $"{r.RequestKey}-create",
                Prefer = Representation,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest { Amount = amount, InvoiceId = r.InvoiceId, CustomId = r.CustomId }
                    ],
                    PaymentSource = new PayPalServerSdk.Models.PaymentSource { Card = card }
                }
            }, SendOnce, t), e => OrdersErr(() => (e.TryGetError(out var x), x)));

        var orderId = created.Id ?? throw new PayPalGatewayException(PayPalFailureKind.Unknown, null, "PayPal returned no order id.", null, null);
        if (created.Status == OrderStatus.PayerActionRequired)
            return new AuthorizeOutcome(orderId, created.Status.Value, null, true);

        var auth = created.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (auth?.Id is not null)
            return new AuthorizeOutcome(orderId, created.Status?.Value ?? "", ToAuth(auth.Id, auth.Status, auth.Amount, auth.CreateTime, auth.ExpirationTime, auth.StatusDetails), false);

        // Created but not yet authorized: authorize with the payment source already on the order.
        var authorized = await Write<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", t => _client.Orders.AuthorizeOrder(
            new AuthorizeOrderRequest { Id = orderId, PayPalRequestId = $"{r.RequestKey}-authorize", Prefer = Representation }, SendOnce, t),
            e => OrdersErr(() => (e.TryGetError(out var x), x)));
        if (authorized.Status == OrderStatus.PayerActionRequired)
            return new AuthorizeOutcome(orderId, authorized.Status.Value, null, true);
        var a = authorized.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        return new AuthorizeOutcome(orderId, authorized.Status?.Value ?? "",
            a?.Id is null ? null : ToAuth(a.Id, a.Status, a.Amount, a.CreateTime, a.ExpirationTime, a.StatusDetails), false);
    }

    public async Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        FromPaymentAuthorization(await Read<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment",
            t => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t),
            e => OrdersErr(() => (e.TryGetError(out var x), x)), ct));

    public async Task<AuthInfo> ReauthorizeAsync(string authorizationId, string requestKey, decimal amount, string currency, CancellationToken ct)
    {
        var p = await Write<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment", t => _client.Payments.ReauthorizePayment(
            new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestKey,
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = PaymentMath.Format(amount) } }
            }, SendOnce, t), e => OrdersErr(() => (e.TryGetError(out var x), x)));
        return FromPaymentAuthorization(p);
    }

    public async Task<CaptureInfo> CaptureAsync(string authorizationId, string requestKey, decimal amount, string currency, CancellationToken ct)
    {
        var c = await Write<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", t => _client.Payments.CaptureAuthorizedPayment(
            new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestKey,
                Prefer = Representation,
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = PaymentMath.Format(amount) },
                    FinalCapture = true
                }
            }, SendOnce, t), e => OrdersErr(() => (e.TryGetError(out var x), x)));
        return FromCapture(c);
    }

    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct) =>
        FromCapture(await Read<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment",
            t => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t),
            e => OrdersErr(() => (e.TryGetError(out var x), x)), ct));

    public async Task<AuthInfo> VoidAsync(string authorizationId, string requestKey, CancellationToken ct)
    {
        var p = await Write<PaymentAuthorization, VoidPaymentError>("VoidPayment", t => _client.Payments.VoidPayment(
            new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestKey, Prefer = Representation }, SendOnce, t),
            e => OrdersErr(() => (e.TryGetError(out var x), x)));
        return FromPaymentAuthorization(p);
    }

    public async Task<RefundInfo> RefundAsync(string captureId, string requestKey, decimal amount, string currency, string reference, CancellationToken ct)
    {
        var r = await Write<Refund, RefundCapturedPaymentError>("RefundCapturedPayment", t => _client.Payments.RefundCapturedPayment(
            new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestKey,
                Prefer = Representation,
                Body = new RefundRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = PaymentMath.Format(amount) },
                    CustomId = reference
                }
            }, SendOnce, t), e => OrdersErr(() => (e.TryGetError(out var x), x)));
        return new RefundInfo(r.Id ?? "", r.Status?.Value ?? "", PaymentMath.Parse(r.Amount?.Value));
    }

    public async Task<RefundInfo> GetRefundAsync(string refundId, CancellationToken ct)
    {
        var r = await Read<Refund, GetRefundError>("GetRefund",
            t => _client.Payments.GetRefund(new GetRefundRequest { RefundId = refundId }, cancellationToken: t),
            e => OrdersErr(() => (e.TryGetError(out var x), x)), ct);
        return new RefundInfo(r.Id ?? refundId, r.Status?.Value ?? "", PaymentMath.Parse(r.Amount?.Value));
    }

    // ---------------------------------------------------------------- vault (saved cards)

    public async Task<SaveCardOutcome> SaveCardAsync(CardDetails card, string? existingCustomerId, CancellationToken ct)
    {
        var setup = await Write<SetupTokenResponse, CreateSetupTokenError>("CreateSetupToken", t => _client.Vault.CreateSetupToken(
            new CreateSetupTokenRequest
            {
                PayPalRequestId = "eshop-setup-" + Guid.NewGuid().ToString("N"),
                Body = new SetupTokenRequest
                {
                    PaymentSource = new SetupTokenRequestPaymentSource
                    {
                        Card = new SetupTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            BillingAddress = ToSdkAddress(card.Billing)
                        }
                    },
                    Customer = existingCustomerId is null ? null : new PayPalServerSdk.Models.Customer { Id = existingCustomerId }
                }
            }, SendOnce, t), e => VaultErr(e.TryGetErrorPaymentMethodTokens(out var x), x));

        if (setup.Status == PaymentTokenStatus.PayerActionRequired || setup.Id is null)
            return new SaveCardOutcome(true, null);

        var token = await Write<PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken", t => _client.Vault.CreatePaymentToken(
            new CreatePaymentTokenRequest
            {
                PayPalRequestId = "eshop-token-" + Guid.NewGuid().ToString("N"),
                Body = new PaymentTokenRequest
                {
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Token = new VaultTokenRequest { Id = setup.Id, Type = VaultTokenRequestType.SetupToken }
                    }
                }
            }, SendOnce, t), e => VaultErr(e.TryGetErrorPaymentMethodTokens(out var x), x));

        var customerId = token.Customer?.Id ?? setup.Customer?.Id ?? existingCustomerId;
        if (token.Id is null || customerId is null)
            throw new PayPalGatewayException(PayPalFailureKind.Unknown, null, "PayPal did not return a saved-card identifier.", null, null);
        return new SaveCardOutcome(false, ToVaulted(token, customerId));
    }

    private static ErrInfo VaultErr(bool ok, ErrorPaymentMethodTokens? e) => ok ? Describe(e) : ErrInfo.None;

    public async Task<IReadOnlyList<VaultedCard>> ListCardsAsync(string customerId, CancellationToken ct)
    {
        var all = new List<VaultedCard>();
        int page = 1, totalPages = 1;
        do
        {
            var current = page;
            var resp = await Read<CustomerVaultPaymentTokensResponse, ListCustomerPaymentTokensError>("ListCustomerPaymentTokens",
                t => _client.Vault.ListCustomerPaymentTokens(
                    new ListCustomerPaymentTokensRequest { CustomerId = customerId, Page = current, PageSize = 5, TotalRequired = true },
                    cancellationToken: t),
                e => VaultErr(e.TryGetErrorPaymentMethodTokens(out var x), x), ct);
            totalPages = Math.Min(resp.TotalPages ?? 1, 10);
            foreach (var tok in resp.PaymentTokens ?? [])
                if (tok.Id is not null) all.Add(ToVaulted(tok, customerId));
            page++;
        } while (page <= totalPages);
        return all;
    }

    public async Task DeleteCardAsync(string paymentTokenId, CancellationToken ct)
    {
        try
        {
            await Write<bool, DeletePaymentTokenError>("DeletePaymentToken", async t =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = paymentTokenId }, SendOnce, t);
                return true;
            }, e => VaultErr(e.TryGetErrorPaymentMethodTokens(out var x), x));
        }
        catch (PayPalGatewayException ex) when (ex.Kind == PayPalFailureKind.Unknown || ex.IsNotFound)
        {
            // No key exists for a delete: the read decides. A card PayPal no longer holds is a deleted card.
            if (ex.IsNotFound || await GetCardAsync(paymentTokenId, ct) is null) return;
            throw;
        }
    }

    public async Task<VaultedCard?> GetCardAsync(string paymentTokenId, CancellationToken ct)
    {
        try
        {
            var t = await Read<PaymentTokenResponse, GetPaymentTokenError>("GetPaymentToken",
                t => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = paymentTokenId }, cancellationToken: t),
                e => VaultErr(e.TryGetErrorPaymentMethodTokens(out var x), x), ct);
            return ToVaulted(t, t.Customer?.Id ?? "");
        }
        catch (PayPalGatewayException ex) when (ex.IsNotFound)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- reporting

    public async Task<TransactionPageResult> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        var resp = await Read<SearchResponse, PayPalServerSdk.Core.ErrorResponse.RawError>("SearchTransactions",
            t => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                BalanceAffectingRecordsOnly = "N",
                PageSize = 500,
                Page = page
            }, cancellationToken: t),
            raw => new ErrInfo("HTTP " + (int)raw.StatusCode, null, null, Array.Empty<string>()), ct);
        var rows = (resp.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null)
            .Select(i => new TransactionRow(i!.TransactionId, i.PaypalReferenceId, i.InvoiceId, i.CustomField,
                i.TransactionEventCode, i.TransactionStatus, PaymentMath.Parse(i.TransactionAmount?.Value),
                i.TransactionAmount?.CurrencyCode, PaymentMath.Parse(i.FeeAmount?.Value), PaymentMath.ParseTime(i.TransactionInitiationDate)))
            .ToList();
        return new TransactionPageResult(rows, resp.Page ?? page, resp.TotalPages ?? 1);
    }

    // ---------------------------------------------------------------- mapping

    private static PayPalServerSdk.Models.Address? ToSdkAddress(BillingAddress? b) => b is null ? null :
        new PayPalServerSdk.Models.Address
        {
            CountryCode = b.CountryCode,
            AddressLine1 = b.Line1,
            AddressLine2 = b.Line2,
            AdminArea2 = b.City,
            AdminArea1 = b.State,
            PostalCode = b.PostalCode
        };

    private static AuthInfo ToAuth(string id, AuthorizationStatus? status, Money? amount, string? created, string? expires,
        AuthorizationStatusDetails? details) =>
        new(id, status?.Value ?? "", PaymentMath.Parse(amount?.Value), amount?.CurrencyCode,
            PaymentMath.ParseTime(created), PaymentMath.ParseTime(expires), details?.Reason?.Value);

    private static AuthInfo FromPaymentAuthorization(PaymentAuthorization p) =>
        ToAuth(p.Id ?? "", p.Status, p.Amount, p.CreateTime, p.ExpirationTime, p.StatusDetails);

    private static CaptureInfo FromCapture(CapturedPayment c) =>
        new(c.Id ?? "", c.Status?.Value ?? "", PaymentMath.Parse(c.Amount?.Value),
            PaymentMath.Parse(c.SellerReceivableBreakdown?.PaypalFee?.Value),
            PaymentMath.Parse(c.SellerReceivableBreakdown?.NetAmount?.Value));

    private static VaultedCard ToVaulted(PaymentTokenResponse t, string customerId) =>
        new(t.Id!, customerId, t.PaymentSource?.Card?.Brand?.Value, t.PaymentSource?.Card?.LastDigits, t.PaymentSource?.Card?.Expiry);
}
