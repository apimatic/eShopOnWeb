using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.Infrastructure.PayPal;

/// <summary>
/// The only place that talks to PayPal, through the PayPal Server SDK. Every write goes out once (retries off) and
/// carries a real PayPal-Request-Id; reads keep the SDK's retries. Request models (card data) are never logged.
/// </summary>
public sealed class PayPalGateway : IPaymentGateway
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    // One shared retries-off instance, passed to every non-GET call.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public string Currency { get; }

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
        Currency = settings.Value.Currency!.Trim().ToUpperInvariant();
    }

    // ------------------------------------------------------------------ orders

    public Task<GatewayOrder> CreateOrderAsync(CreateGatewayOrder c, CancellationToken ct)
    {
        var source = new PaymentSource
        {
            Card = c.VaultId != null
                ? new CardRequest { VaultId = c.VaultId }
                : new CardRequest
                {
                    Name = c.Card!.Name,
                    Number = Digits(c.Card.Number),
                    Expiry = c.Card.Expiry,
                    SecurityCode = c.Card.SecurityCode,
                    BillingAddress = BillingAddress(c.Card),
                },
        };
        var request = new CreateOrderRequest
        {
            PayPalRequestId = c.RequestId,
            Prefer = "return=representation",
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest
                    {
                        CustomId = c.CustomId,
                        Amount = new AmountWithBreakdown { CurrencyCode = c.Currency, Value = MoneyFormat.Format(c.Amount, c.Currency) },
                    },
                ],
                PaymentSource = source,
            },
        };
        return Write("CreateOrder", ct,
            t => _client.Orders.CreateOrder(request, SendOnce, t),
            (PayPalServerSdk.Models.Order o) => MapOrder(o.Id, o.Status, o.PurchaseUnits, o.Links),
            (CreateOrderError e) => e.TryGetError(out var x) ? Info(x) : null);
    }

    public Task<GatewayOrder> AuthorizeOrderAsync(string payPalOrderId, string requestId, CancellationToken ct) =>
        Write("AuthorizeOrder", ct,
            t => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
            }, SendOnce, t),
            (OrderAuthorizeResponse o) => MapOrder(o.Id, o.Status, o.PurchaseUnits, o.Links),
            (AuthorizeOrderError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<GatewayOrder> GetOrderAsync(string payPalOrderId, CancellationToken ct) =>
        Read("GetOrder", ct,
            t => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: t),
            (PayPalServerSdk.Models.Order o) => MapOrder(o.Id, o.Status, o.PurchaseUnits, o.Links),
            (GetOrderError e) => e.TryGetError(out var x) ? Info(x) : null);

    // ------------------------------------------------------------------ authorizations, captures, refunds

    public Task<GatewayAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        Read("GetAuthorizedPayment", ct,
            t => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t),
            (PaymentAuthorization a) => MapAuth(a.Id, a.Status, a.Amount, a.CreateTime, a.UpdateTime, a.ExpirationTime),
            (GetAuthorizedPaymentError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<GatewayAuthorization> ReauthorizeAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct) =>
        Write("ReauthorizePayment", ct,
            t => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = new PayPalServerSdk.Models.Money { CurrencyCode = Currency, Value = MoneyFormat.Format(amount, Currency) } },
            }, SendOnce, t),
            (PaymentAuthorization a) => MapAuth(a.Id ?? authorizationId, a.Status, a.Amount, a.CreateTime, a.UpdateTime, a.ExpirationTime),
            (ReauthorizePaymentError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<GatewayAuthorization> VoidAsync(string authorizationId, string requestId, CancellationToken ct) =>
        // A void answers 204 without a body, so read the authorization afterwards.
        Write("VoidPayment", ct,
            async t =>
            {
                var voided = await _client.Payments.VoidPayment(new VoidPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                }, SendOnce, t);
                return voided;
            },
            (PaymentAuthorization a) => MapAuth(a.Id ?? authorizationId, a.Status ?? AuthorizationStatus.Voided, a.Amount, a.CreateTime, a.UpdateTime, a.ExpirationTime),
            (VoidPaymentError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<GatewayCapture> CaptureAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct) =>
        Write("CaptureAuthorizedPayment", ct,
            t => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest
                {
                    Amount = new PayPalServerSdk.Models.Money { CurrencyCode = Currency, Value = MoneyFormat.Format(amount, Currency) },
                    FinalCapture = true,
                },
            }, SendOnce, t),
            (CapturedPayment p) => MapCapture(p),
            (CaptureAuthorizedPaymentError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<GatewayCapture> GetCaptureAsync(string captureId, CancellationToken ct) =>
        Read("GetCapturedPayment", ct,
            t => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t),
            (CapturedPayment p) => MapCapture(p),
            (GetCapturedPaymentError e) => e.TryGetError(out var x) ? Info(x) : null);

    public Task<GatewayRefund> RefundAsync(string captureId, decimal? amount, string customId, string requestId, CancellationToken ct) =>
        Write("RefundCapturedPayment", ct,
            t => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest
                {
                    CustomId = customId,
                    Amount = amount == null ? null : new PayPalServerSdk.Models.Money { CurrencyCode = Currency, Value = MoneyFormat.Format(amount.Value, Currency) },
                },
            }, SendOnce, t),
            (PayPalServerSdk.Models.Refund r) => MapRefund(r),
            (RefundCapturedPaymentError e) => e.TryGetError(out var x) ? Info(x) : null);

    // ------------------------------------------------------------------ vault

    public Task<VaultedCard> VaultCardAsync(string customerId, CardInput card, string requestId, CancellationToken ct) =>
        Write("CreatePaymentToken", ct,
            t => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { Id = customerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Name = card.Name,
                            Number = Digits(card.Number),
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            BillingAddress = BillingAddress(card),
                        },
                    },
                },
            }, SendOnce, t),
            (PaymentTokenResponse r) => MapToken(r),
            (CreatePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null);

    public async Task<VaultedCard?> GetVaultedCardAsync(string paymentMethodId, CancellationToken ct)
    {
        try
        {
            return await Read("GetPaymentToken", ct,
                t => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = paymentMethodId }, cancellationToken: t),
                (PaymentTokenResponse r) => MapToken(r),
                (GetPaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null);
        }
        catch (PaymentGatewayException ex) when (ex.Kind == GatewayFailureKind.NotFound)
        {
            return null;
        }
    }

    public Task DeleteVaultedCardAsync(string paymentMethodId, CancellationToken ct) =>
        Write("DeletePaymentToken", ct,
            async t =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = paymentMethodId }, SendOnce, t);
                return true;
            },
            (bool b) => b,
            (DeletePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null);

    public async Task<IReadOnlyList<VaultedCard>> ListVaultedCardsAsync(string customerId, CancellationToken ct)
    {
        var all = new List<VaultedCard>();
        for (var page = 1; page <= 10; page++) // PayPal caps this list at 10 pages of 5
        {
            var current = await Read("ListCustomerPaymentTokens", ct,
                t => _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest
                {
                    CustomerId = customerId,
                    Page = page,
                    PageSize = 5,
                    TotalRequired = true,
                }, cancellationToken: t),
                (CustomerVaultPaymentTokensResponse r) => r,
                (ListCustomerPaymentTokensError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : null);
            all.AddRange((current.PaymentTokens ?? []).Select(MapToken));
            if (page >= (current.TotalPages ?? 1)) break;
        }
        return all;
    }

    // ------------------------------------------------------------------ reporting

    public async Task<GatewaySearchPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken ct)
    {
        const string op = "SearchTransactions";
        try
        {
            using var cts = Budget(ct);
            var response = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = Rfc3339(start),
                EndDate = Rfc3339(end),
                Page = page,
                PageSize = pageSize,
            }, cancellationToken: cts.Token);
            var items = (response.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i != null).Select(i => new GatewayTransaction(
                i!.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, ParseTime(i.TransactionInitiationDate),
                ParseMoney(i.TransactionAmount?.Value), i.TransactionAmount?.CurrencyCode, i.TransactionStatus, i.InvoiceId, i.CustomField)).ToList();
            return new GatewaySearchPage(items, response.Page ?? page, response.TotalPages ?? 1, ParseTime(response.LastRefreshedDatetime));
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(op, false, ex.StatusCode, null, ex);
        }
        catch (Exception ex) when (ex is ResponseDeserializationException or ApiException or SdkException)
        {
            throw TranslateOther(op, false, ex);
        }
    }

    // ------------------------------------------------------------------ plumbing

    private sealed record ErrInfo(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

    private static ErrInfo Info(Error e) => new(e.Name, e.Message + DetailText(e.Details?.Select(d => d.Description)), e.DebugId, (e.Details ?? []).Select(d => d.Field != null ? d.Issue + "@" + d.Field : d.Issue).ToList());
    private static ErrInfo Info(ErrorPaymentMethodTokens e) => new(e.Name, e.Message + DetailText(e.Details?.Select(d => d.Description)), e.DebugId, (e.Details ?? []).Select(d => d.Field != null ? d.Issue + "@" + d.Field : d.Issue).ToList());

    private static string DetailText(IEnumerable<string?>? descriptions)
    {
        var text = string.Join("; ", (descriptions ?? []).Where(d => !string.IsNullOrWhiteSpace(d)).Distinct());
        return text.Length == 0 ? string.Empty : " " + text;
    }

    private CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    // A read may stop when its caller goes away.
    private async Task<TOut> Read<TIn, TOut, TErr>(string op, CancellationToken ct, Func<CancellationToken, Task<TIn>> call,
        Func<TIn, TOut> map, Func<TErr, ErrInfo?> readError) where TErr : ApiError
    {
        using var cts = Budget(ct);
        return await Run(op, false, cts.Token, call, map, readError);
    }

    // A write runs on the call budget alone: a hang-up by the caller must not cut it after PayPal may have acted.
    private async Task<TOut> Write<TIn, TOut, TErr>(string op, CancellationToken callerToken, Func<CancellationToken, Task<TIn>> call,
        Func<TIn, TOut> map, Func<TErr, ErrInfo?> readError) where TErr : ApiError
    {
        using var cts = new CancellationTokenSource(CallBudget);
        return await Run(op, true, cts.Token, call, map, readError);
    }

    private async Task<TOut> Run<TIn, TOut, TErr>(string op, bool write, CancellationToken token, Func<CancellationToken, Task<TIn>> call,
        Func<TIn, TOut> map, Func<TErr, ErrInfo?> readError) where TErr : ApiError
    {
        try
        {
            var result = await call(token);
            return map(result);
        }
        catch (ApiException<TErr> ex)
        {
            throw Translate(op, write, ex.StatusCode, readError(ex.Error), ex);
        }
        catch (Exception ex) when (ex is ResponseDeserializationException or ApiException or SdkException)
        {
            throw TranslateOther(op, write, ex);
        }
        catch (OperationCanceledException ex) when (token.IsCancellationRequested)
        {
            _logger.LogError("PayPal {Operation} was cancelled after the call budget", op);
            throw new PaymentGatewayException(write ? GatewayFailureKind.OutcomeUnknown : GatewayFailureKind.Unavailable,
                "PayPal did not answer in time.", inner: ex);
        }
    }

    private PaymentGatewayException Translate(string op, bool write, System.Net.HttpStatusCode statusCode, ErrInfo? info, Exception ex)
    {
        var status = (int)statusCode;
        var debug = info?.DebugId ?? DebugIdFrom(ex);
        var kind = status switch
        {
            404 => GatewayFailureKind.NotFound,
            401 or 403 or 429 => GatewayFailureKind.Unavailable,
            >= 400 and < 500 => GatewayFailureKind.Rejected,
            _ => GatewayFailureKind.Unavailable,
        };
        if (kind == GatewayFailureKind.Rejected || kind == GatewayFailureKind.NotFound)
            _logger.LogWarning("PayPal {Operation} refused: status={Status} name={Name} issues={Issues} debugId={DebugId}",
                op, status, info?.Name, string.Join(",", info?.Issues ?? []), debug);
        else
            _logger.LogError("PayPal {Operation} failed: status={Status} name={Name} debugId={DebugId}", op, status, info?.Name, debug);
        return new PaymentGatewayException(kind, info?.Message ?? $"PayPal answered HTTP {status}.", status, debug, info?.Issues, ex);
    }

    private PaymentGatewayException TranslateOther(string op, bool write, Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde when (int)rde.StatusCode is >= 200 and < 300:
                _logger.LogError("PayPal {Operation} returned an unreadable success body ({Status})", op, (int)rde.StatusCode);
                return new PaymentGatewayException(write ? GatewayFailureKind.OutcomeUnknown : GatewayFailureKind.Unavailable,
                    "PayPal's answer could not be read.", (int)rde.StatusCode, DebugIdFrom(ex), inner: ex);
            case ApiException api:
                return Translate(op, write, api.StatusCode, null, ex);
            case SdkConnectionException:
                _logger.LogError("PayPal {Operation} got no usable answer: {Type}", op, ex.GetType().Name);
                return new PaymentGatewayException(write ? GatewayFailureKind.OutcomeUnknown : GatewayFailureKind.Unavailable,
                    "PayPal did not answer.", inner: ex);
            default: // AuthSchemeException and anything else raised by the SDK
                _logger.LogError(ex, "PayPal {Operation} failed before an answer ({Type})", op, ex.GetType().Name);
                return new PaymentGatewayException(GatewayFailureKind.Unavailable, "The PayPal integration is not available.", inner: ex);
        }
    }

    private static string? DebugIdFrom(Exception ex) =>
        ex is ApiException api && api.Headers != null && api.Headers.TryGetValues("Paypal-Debug-Id", out var v) ? v.FirstOrDefault() : null;

    // ------------------------------------------------------------------ mapping

    private static string Digits(string s) => new(s.Where(char.IsDigit).ToArray());

    private static Address? BillingAddress(CardInput c) =>
        string.IsNullOrWhiteSpace(c.BillingCountryCode)
            ? null
            : new Address
            {
                CountryCode = c.BillingCountryCode!.Trim().ToUpperInvariant(),
                AddressLine1 = c.BillingStreet,
                AdminArea2 = c.BillingCity,
                AdminArea1 = c.BillingState,
                PostalCode = c.BillingPostalCode,
            };

    private GatewayOrder MapOrder(string? id, OrderStatus? status, IReadOnlyList<PurchaseUnit>? units, IReadOnlyList<LinkDescription>? links)
    {
        var unit = units?.FirstOrDefault();
        var payments = unit?.Payments;
        var statusText = status?.Value ?? string.Empty;
        var payerAction = statusText == OrderStatus.PayerActionRequired.Value ||
                          (links ?? []).Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase));
        return new GatewayOrder(id ?? string.Empty, statusText, payerAction,
            ParseMoney(unit?.Amount?.Value) ?? 0m, unit?.Amount?.CurrencyCode ?? Currency,
            (payments?.Authorizations ?? []).Select(a => MapAuth(a.Id, a.Status, a.Amount, a.CreateTime, a.UpdateTime, a.ExpirationTime)).ToList(),
            (payments?.Captures ?? []).Select(c => new GatewayCapture(c.Id ?? string.Empty, c.Status?.Value ?? string.Empty,
                ParseMoney(c.Amount?.Value) ?? 0m, c.Amount?.CurrencyCode ?? Currency,
                ParseMoney(c.SellerReceivableBreakdown?.PaypalFee?.Value), ParseMoney(c.SellerReceivableBreakdown?.NetAmount?.Value),
                ParseTime(c.CreateTime), c.CustomId)).ToList(),
            (payments?.Refunds ?? []).Select(MapRefund).ToList());
    }

    private GatewayAuthorization MapAuth(string? id, AuthorizationStatus? status, PayPalServerSdk.Models.Money? amount, string? created, string? updated, string? expires) =>
        new(id ?? string.Empty, status?.Value ?? string.Empty, ParseMoney(amount?.Value) ?? 0m, amount?.CurrencyCode ?? Currency,
            ParseTime(created), ParseTime(updated), ParseTime(expires));

    private GatewayCapture MapCapture(CapturedPayment p) =>
        new(p.Id ?? string.Empty, p.Status?.Value ?? string.Empty, ParseMoney(p.Amount?.Value) ?? 0m, p.Amount?.CurrencyCode ?? Currency,
            ParseMoney(p.SellerReceivableBreakdown?.PaypalFee?.Value), ParseMoney(p.SellerReceivableBreakdown?.NetAmount?.Value),
            ParseTime(p.CreateTime), p.CustomId);

    private GatewayRefund MapRefund(PayPalServerSdk.Models.Refund r) =>
        new(r.Id ?? string.Empty, r.Status?.Value ?? string.Empty, ParseMoney(r.Amount?.Value) ?? 0m, r.Amount?.CurrencyCode ?? Currency,
            r.CustomId, ParseTime(r.CreateTime));

    private static VaultedCard MapToken(PaymentTokenResponse r)
    {
        var card = r.PaymentSource?.Card;
        return new VaultedCard(r.Id ?? string.Empty, card?.Brand?.Value, card?.LastDigits, card?.Expiry);
    }

    private static decimal? ParseMoney(string? v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseTime(string? v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static string Rfc3339(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
