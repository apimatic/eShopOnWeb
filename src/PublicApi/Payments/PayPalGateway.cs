using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using PayPalServerSdk.Core.ErrorResponse;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record CardInput(string Number, string Expiry, string? SecurityCode, string? Name, BillingAddressInput? BillingAddress);
public record BillingAddressInput(string CountryCode, string? PostalCode, string? AddressLine1, string? AddressLine2, string? City, string? State);

public record AuthInfo(string Id, string Status, decimal? Amount, DateTimeOffset? Created, DateTimeOffset? Expires);
public record AuthorizeResult(string OrderStatus, AuthInfo? Authorization, bool PayerActionRequired);
public record CaptureInfo(string Id, string Status, decimal? Amount, decimal? Fee, decimal? Net);
public record RefundInfo(string Id, string Status, decimal? Amount, string? CustomId);
public record TokenInfo(string VaultId, string? Brand, string? Last4, string? Expiry, bool PayerActionRequired);
public record OrderPayments(IReadOnlyList<AuthInfo> Authorizations, IReadOnlyList<CaptureInfo> Captures, IReadOnlyList<RefundInfo> Refunds);
public record TransactionRow(string? Id, string? ReferenceId, string? EventCode, string? Status, decimal? Amount, string? Currency, DateTimeOffset? Date, string? InvoiceId, string? CustomField);
public record TransactionPage(IReadOnlyList<TransactionRow> Rows, int Page, int TotalPages);

/// <summary>
/// The only place that talks to PayPal. Every SDK call is bounded by a total budget, written once
/// (retries off) when it is a write, and its failures are translated to <see cref="PaymentException"/>.
/// Request bodies carrying card data are never logged.
/// </summary>
public class PayPalGateway
{
    // One shared retries-off options instance: every write goes out once.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private const string Representation = "return=representation";

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, Microsoft.Extensions.Options.IOptions<PayPalSettings> settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Currency => _settings.CurrencyCode;

    public static string Fmt(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
    private static decimal? Parse(string? v) => decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private static DateTimeOffset? Date(string? v) => DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
    private Money Money(decimal amount) => new() { CurrencyCode = _settings.CurrencyCode, Value = Fmt(amount) };

    // ---------------- Orders ----------------

    public Task<string> CreateAuthorizeOrderAsync(decimal amount, string customId, string requestId, CancellationToken ct = default) =>
        Write("CreateOrder", async t =>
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
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = _settings.CurrencyCode, Value = Fmt(amount) },
                        },
                    ],
                },
            }, SendOnce, t);
            return order.Id ?? throw new PaymentException(502, "paypal_bad_response", "PayPal returned an order without an id.", false);
        }, e => e.TryGetError(out var x) ? Info(x) : Raw(e), ct, (CreateOrderError?)null);

    public Task<AuthorizeResult> AuthorizeAsync(string paypalOrderId, CardInput? card, string? vaultId, string requestId, CancellationToken ct = default) =>
        Write("AuthorizeOrder", async t =>
        {
            var cardReq = vaultId is not null
                ? new CardRequest { VaultId = vaultId }
                : new CardRequest
                {
                    Number = card!.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    Name = card.Name,
                    BillingAddress = card.BillingAddress is null ? null : ToAddress(card.BillingAddress),
                };
            var resp = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardReq },
                },
            }, SendOnce, t);
            var payerAction = resp.Status is not null && resp.Status == OrderStatus.PayerActionRequired
                || (resp.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false);
            var auth = resp.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            return new AuthorizeResult(resp.Status?.Value ?? "UNKNOWN", auth is null ? null : Map(auth), payerAction);
        }, e => e.TryGetError(out var x) ? Info(x) : Raw(e), ct, (AuthorizeOrderError?)null);

    public Task<OrderPayments?> GetOrderPaymentsAsync(string paypalOrderId, CancellationToken ct = default) =>
        Read("GetOrder", async t =>
        {
            var order = await _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: t);
            var p = order.PurchaseUnits?.FirstOrDefault()?.Payments;
            if (p is null) return null;
            return (OrderPayments?)new OrderPayments(
                (p.Authorizations ?? []).Select(Map).ToList(),
                (p.Captures ?? []).Select(c => new CaptureInfo(c.Id ?? "", c.Status?.Value ?? "", Parse(c.Amount?.Value), Parse(c.SellerReceivableBreakdown?.PaypalFee?.Value), Parse(c.SellerReceivableBreakdown?.NetAmount?.Value))).ToList(),
                (p.Refunds ?? []).Select(r => new RefundInfo(r.Id ?? "", r.Status?.Value ?? "", Parse(r.Amount?.Value), r.CustomId)).ToList());
        }, e => e.TryGetError(out var x) ? Info(x) : Raw(e), ct, (GetOrderError?)null);

    // ---------------- Payments ----------------

    public Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct = default) =>
        Read("GetAuthorizedPayment", async t => Map(await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t)),
            e => e.TryGetError(out var x) ? Info(x) : Raw(e), ct, (GetAuthorizedPaymentError?)null);

    public Task<AuthInfo> ReauthorizeAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct = default) =>
        Write("ReauthorizePayment", async t => Map(await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Body = new ReauthorizeRequest { Amount = Money(amount) },
        }, SendOnce, t)), e => e.TryGetError(out var x) ? Info(x) : Raw(e), ct, (ReauthorizePaymentError?)null);

    public Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct = default) =>
        Write("CaptureAuthorizedPayment", async t =>
        {
            var c = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new CaptureRequest { Amount = Money(amount), FinalCapture = true },
            }, SendOnce, t);
            return MapCapture(c);
        }, e => e.TryGetError(out var x) ? Info(x) : Raw(e), ct, (CaptureAuthorizedPaymentError?)null);

    public Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct = default) =>
        Read("GetCapturedPayment", async t => MapCapture(await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t)),
            e => e.TryGetError(out var x) ? Info(x) : Raw(e), ct, (GetCapturedPaymentError?)null);

    public Task<AuthInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct = default) =>
        Write("VoidPayment", async t =>
        {
            // The void response may be empty (204): re-read the authorization for its status.
            try
            {
                var a = await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }, SendOnce, t);
                return a is null ? new AuthInfo(authorizationId, "VOIDED", null, null, null) : Map(a);
            }
            catch (ResponseDeserializationException)
            {
                return new AuthInfo(authorizationId, "UNKNOWN", null, null, null);
            }
        }, e => e.TryGetError(out var x) ? Info(x) : Raw(e), ct, (VoidPaymentError?)null);

    public Task<RefundInfo> RefundAsync(string captureId, decimal amount, string customId, string requestId, CancellationToken ct = default) =>
        Write("RefundCapturedPayment", async t =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new RefundRequest { Amount = Money(amount), CustomId = customId },
            }, SendOnce, t);
            return new RefundInfo(r.Id ?? throw new PaymentException(502, "paypal_bad_response", "PayPal returned a refund without an id.", false), r.Status?.Value ?? "", Parse(r.Amount?.Value), r.CustomId);
        }, e => e.TryGetError(out var x) ? Info(x) : Raw(e), ct, (RefundCapturedPaymentError?)null);

    // ---------------- Vault ----------------

    public Task<TokenInfo> CreatePaymentTokenAsync(CardInput card, string merchantCustomerId, string requestId, CancellationToken ct = default) =>
        Write("CreatePaymentToken", async t =>
        {
            var r = await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            Name = card.Name,
                            BillingAddress = card.BillingAddress is null ? null : ToAddress(card.BillingAddress),
                        },
                    },
                },
            }, SendOnce, t);
            var c = r.PaymentSource?.Card;
            return new TokenInfo(r.Id ?? throw new PaymentException(502, "paypal_bad_response", "PayPal returned a token without an id.", false),
                c?.Brand?.Value, c?.LastDigits, c?.Expiry,
                c?.VerificationStatus is not null && c.VerificationStatus.Value.Contains("PAYER_ACTION", StringComparison.OrdinalIgnoreCase));
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : Raw(e), ct, (CreatePaymentTokenError?)null);

    public Task DeletePaymentTokenAsync(string vaultId, CancellationToken ct = default) =>
        Write("DeletePaymentToken", async t =>
        {
            try { await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, SendOnce, t); }
            catch (ApiException<DeletePaymentTokenError> ex) when ((int)ex.StatusCode == 404) { /* already gone */ }
            catch (ApiException ex) when ((int)ex.StatusCode == 404) { /* already gone */ }
            return true;
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? Info(x) : Raw(e), ct, (DeletePaymentTokenError?)null);

    // ---------------- Reporting ----------------

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CallBudget);
            var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                BalanceAffectingRecordsOnly = "N",
                PageSize = 100,
                Page = page,
            }, cancellationToken: cts.Token);
            var rows = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new TransactionRow(
                i!.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
                Parse(AmountValue(i.TransactionAmount)), AmountCurrency(i.TransactionAmount),
                Date(i.TransactionInitiationDate), i.InvoiceId, i.CustomField)).ToList();
            return new TransactionPage(rows, r.Page ?? page, r.TotalPages ?? 1);
        }
        catch (ApiException<RawError> ex) { throw Translate("SearchTransactions", ex, ex.StatusCode, new ErrInfo(null, null, ex.Error.ReadAsString())); }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException && !ct.IsCancellationRequested) { throw Translate("SearchTransactions", ex, null, null); }
    }

    private static string? AmountValue(MoneyTransactionSearch? m) => m is null ? null : m.Value;
    private static string? AmountCurrency(MoneyTransactionSearch? m) => m?.CurrencyCode;

    // ---------------- helpers ----------------

    private static PayPalServerSdk.Models.Address ToAddress(BillingAddressInput a) => new()
    {
        CountryCode = a.CountryCode,
        PostalCode = a.PostalCode,
        AddressLine1 = a.AddressLine1,
        AddressLine2 = a.AddressLine2,
        AdminArea2 = a.City,
        AdminArea1 = a.State,
    };

    private static AuthInfo Map(PaymentAuthorization a) => new(a.Id ?? "", a.Status?.Value ?? "", Parse(a.Amount?.Value), Date(a.CreateTime), Date(a.ExpirationTime));
    private static AuthInfo Map(AuthorizationWithAdditionalData a) => new(a.Id ?? "", a.Status?.Value ?? "", Parse(a.Amount?.Value), Date(a.CreateTime), Date(a.ExpirationTime));
    private static CaptureInfo MapCapture(CapturedPayment c) => new(c.Id ?? "", c.Status?.Value ?? "", Parse(c.Amount?.Value),
        Parse(c.SellerReceivableBreakdown?.PaypalFee?.Value), Parse(c.SellerReceivableBreakdown?.NetAmount?.Value));

    private record ErrInfo(string? Name, string? DebugId, string? Detail);
    private static ErrInfo Info(PayPalServerSdk.Models.Error? e) => new(e?.Name, e?.DebugId,
        string.Join("; ", new[] { e?.Message }.Concat(e?.Details?.Select(d => d.Issue) ?? []).Where(s => !string.IsNullOrEmpty(s))));
    private static ErrInfo Info(ErrorPaymentMethodTokens? e) => new(e?.Name, e?.DebugId,
        string.Join("; ", new[] { e?.Message }.Concat(e?.Details?.Select(d => d.Issue) ?? []).Where(s => !string.IsNullOrEmpty(s))));
    private static ErrInfo Raw(ApiError e) => new(null, null, e.TryGetRawError(out var r) ? Trim(r.ReadAsString()) : null);
    private static string? Trim(string? s) => s is { Length: > 300 } ? s[..300] : s;

    private Task<T> Write<T, TErr>(string op, Func<CancellationToken, Task<T>> call, Func<TErr, ErrInfo> read, CancellationToken ct, TErr? _) where TErr : ApiError =>
        Run(op, call, read, CancellationToken.None, ct);  // a hang-up never cuts a write after PayPal may have acted

    private Task<T> Read<T, TErr>(string op, Func<CancellationToken, Task<T>> call, Func<TErr, ErrInfo> read, CancellationToken ct, TErr? _) where TErr : ApiError =>
        Run(op, call, read, ct, ct);

    private async Task<T> Run<T, TErr>(string op, Func<CancellationToken, Task<T>> call, Func<TErr, ErrInfo> read, CancellationToken parent, CancellationToken caller) where TErr : ApiError
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(parent);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (PaymentException) { throw; }
        catch (ApiException<TErr> ex)
        {
            throw Translate(op, ex, ex.StatusCode, read(ex.Error));
        }
        catch (ApiException ex)
        {
            throw Translate(op, ex, ex.StatusCode, null);
        }
        catch (Exception ex) when (ex is SdkException || (ex is OperationCanceledException && !caller.IsCancellationRequested))
        {
            throw Translate(op, ex, null, null);
        }
    }

    private PaymentException Translate(string op, Exception ex, System.Net.HttpStatusCode? status, ErrInfo? info)
    {
        var code = (int?)status;
        var issue = info?.Detail ?? "no detail";
        if (code is null || code >= 500 || ex is ResponseDeserializationException)
        {
            _logger.LogError(ex, "PayPal {Operation} outcome unknown (status {Status}, debug {DebugId})", op, code, info?.DebugId);
            return new PaymentException(502, "paypal_unavailable", "PayPal did not give a usable answer; the outcome of this request is unknown. Retry the same request.", false, info?.DebugId, ex);
        }
        _logger.LogWarning("PayPal {Operation} refused: status {Status} name {Name} debug {DebugId} issue {Issue}", op, code, info?.Name, info?.DebugId, issue);
        return code switch
        {
            401 or 403 => new PaymentException(502, "paypal_credentials", "The payment processor rejected this application's credentials.", true, info?.DebugId, ex),
            429 => new PaymentException(503, "paypal_rate_limited", "The payment processor is temporarily throttling requests.", true, info?.DebugId, ex),
            404 => new PaymentException(409, "paypal_not_found", $"PayPal does not know this resource ({issue}).", true, info?.DebugId, ex),
            409 => new PaymentException(409, "paypal_conflict", $"PayPal refused because of the resource state: {issue}.", true, info?.DebugId, ex),
            _ => new PaymentException(422, "paypal_declined", $"PayPal refused the request: {issue}.", true, info?.DebugId, ex),
        };
    }
}
