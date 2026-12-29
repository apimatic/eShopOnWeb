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
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

// ---- simplified shapes handed to the application layer (no SDK types leak out, no card data) ----

public sealed class CardInput
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    // never print card data
    public override string ToString() => "CardInput(redacted)";
}

public sealed class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public sealed record PayPalAuthorization(string Id, string? Status, decimal? Amount, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);
public sealed record PayPalCapture(string Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net, string? CustomId);
public sealed record PayPalRefundInfo(string Id, string? Status, decimal? Amount, string? CustomId);
public sealed record PayPalOrderCreated(string Id, string? Status, bool PayerActionRequired);
public sealed record PayPalAuthorizeResult(string OrderId, string? OrderStatus, bool PayerActionRequired, PayPalAuthorization? Authorization);
public sealed record PayPalOrderSnapshot(string Id, string? Status, bool PayerActionRequired,
    IReadOnlyList<PayPalAuthorization> Authorizations, IReadOnlyList<PayPalCapture> Captures, IReadOnlyList<PayPalRefundInfo> Refunds);
public sealed record PayPalVaultedCard(string TokenId, string? Brand, string? Last4, string? Expiry);
public sealed record PayPalTransaction(string? TransactionId, string? ReferenceId, string? ReferenceType, string? EventCode,
    string? Status, decimal? Amount, string? Currency, DateTimeOffset? Date);
public sealed record PayPalTransactionPage(IReadOnlyList<PayPalTransaction> Items, int Page, int TotalPages);

/// <summary>
/// The only class that talks to PayPal. Every call goes through the SDK client, is bounded by a total budget,
/// and every SDK failure is translated into a <see cref="PayPalException"/> (no SDK type or body ever leaves it).
/// </summary>
public class PayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public string Currency => _settings.Currency.Trim().ToUpperInvariant();

    public static string FormatMoney(decimal amount) => amount.ToString("F2", CultureInfo.InvariantCulture);
    private static decimal? ParseMoney(Money? m) => m?.Value is { } v && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private static DateTimeOffset? ParseDate(string? s) => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
    private Money MakeMoney(decimal amount) => new() { CurrencyCode = Currency, Value = FormatMoney(amount) };

    // ---------------------------------------------------------------- orders

    public Task<PayPalOrderCreated> CreateOrderAsync(decimal amount, string requestId, string customId, CancellationToken ct) =>
        Run<PayPalOrderCreated, CreateOrderError>("CreateOrder", write: true, ct, async t =>
        {
            var order = await _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = FormatMoney(amount) }
                        }
                    ]
                }
            }, cancellationToken: t);
            return new PayPalOrderCreated(order.Id ?? throw new InvalidOperationException("PayPal returned no order id"),
                order.Status?.Value, IsChallenge(order.Status, order.Links));
        }, e => e.TryGetError(out var x) ? (x.Name, Describe(x), x.DebugId) : null);

    public Task<PayPalAuthorizeResult> AuthorizeOrderAsync(string paypalOrderId, string requestId, CardInput? card, string? vaultId, CancellationToken ct) =>
        Run<PayPalAuthorizeResult, AuthorizeOrderError>("AuthorizeOrder", write: true, ct, async t =>
        {
            var cardRequest = vaultId is not null
                ? new CardRequest { VaultId = vaultId }
                : new CardRequest
                {
                    Name = card!.Name,
                    Number = card.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    BillingAddress = ToSdkAddress(card.BillingAddress)
                };
            var r = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest }
                }
            }, cancellationToken: t);
            var auth = r.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault();
            return new PayPalAuthorizeResult(r.Id ?? paypalOrderId, r.Status?.Value, IsChallenge(r.Status, r.Links),
                auth is null || auth.Id is null ? null : new PayPalAuthorization(auth.Id, auth.Status?.Value, ParseMoney(auth.Amount),
                    ParseDate(auth.CreateTime), ParseDate(auth.ExpirationTime)));
        }, e => e.TryGetError(out var x) ? (x.Name, Describe(x), x.DebugId) : null);

    public Task<PayPalOrderSnapshot> GetOrderAsync(string paypalOrderId, CancellationToken ct) =>
        Run<PayPalOrderSnapshot, GetOrderError>("GetOrder", write: false, ct, async t =>
        {
            var o = await _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: t);
            var payments = (o.PurchaseUnits ?? []).Select(u => u.Payments).Where(p => p is not null).ToList();
            return new PayPalOrderSnapshot(o.Id ?? paypalOrderId, o.Status?.Value, IsChallenge(o.Status, o.Links),
                payments.SelectMany(p => p!.Authorizations ?? [])
                    .Where(a => a.Id is not null)
                    .Select(a => new PayPalAuthorization(a.Id!, a.Status?.Value, ParseMoney(a.Amount), ParseDate(a.CreateTime), ParseDate(a.ExpirationTime))).ToList(),
                payments.SelectMany(p => p!.Captures ?? [])
                    .Where(c => c.Id is not null)
                    .Select(c => new PayPalCapture(c.Id!, c.Status?.Value, ParseMoney(c.Amount),
                        ParseMoney(c.SellerReceivableBreakdown?.PaypalFee), ParseMoney(c.SellerReceivableBreakdown?.NetAmount), c.CustomId)).ToList(),
                payments.SelectMany(p => p!.Refunds ?? [])
                    .Where(r => r.Id is not null)
                    .Select(r => new PayPalRefundInfo(r.Id!, r.Status?.Value, ParseMoney(r.Amount), r.CustomId)).ToList());
        }, e => e.TryGetError(out var x) ? (x.Name, Describe(x), x.DebugId) : null);

    // ---------------------------------------------------------------- payments

    public Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        Run<PayPalAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment", write: false, ct, async t =>
            ToAuth(await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t), authorizationId),
            e => e.TryGetError(out var x) ? (x.Name, Describe(x), x.DebugId) : null);

    public Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct) =>
        Run<PayPalAuthorization, ReauthorizePaymentError>("ReauthorizePayment", write: true, ct, async t =>
            ToAuth(await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = MakeMoney(amount) }
            }, cancellationToken: t), authorizationId),
            e => e.TryGetError(out var x) ? (x.Name, Describe(x), x.DebugId) : null);

    public Task<PayPalCapture> CaptureAsync(string authorizationId, decimal amount, string requestId, string invoiceId, CancellationToken ct) =>
        Run<PayPalCapture, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", write: true, ct, async t =>
        {
            var c = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest { Amount = MakeMoney(amount), FinalCapture = true, InvoiceId = invoiceId }
            }, cancellationToken: t);
            return ToCapture(c);
        }, e => e.TryGetError(out var x) ? (x.Name, Describe(x), x.DebugId) : null);

    public Task<PayPalCapture> GetCaptureAsync(string captureId, CancellationToken ct) =>
        Run<PayPalCapture, GetCapturedPaymentError>("GetCapturedPayment", write: false, ct, async t =>
            ToCapture(await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t)),
            e => e.TryGetError(out var x) ? (x.Name, Describe(x), x.DebugId) : null);

    public Task VoidAsync(string authorizationId, string requestId, CancellationToken ct) =>
        Run<bool, VoidPaymentError>("VoidPayment", write: true, ct, async t =>
        {
            await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }, cancellationToken: t);
            return true;
        }, e => e.TryGetError(out var x) ? (x.Name, Describe(x), x.DebugId) : null);

    public Task<PayPalRefundInfo> RefundAsync(string captureId, decimal amount, string requestId, string customId, CancellationToken ct) =>
        Run<PayPalRefundInfo, RefundCapturedPaymentError>("RefundCapturedPayment", write: true, ct, async t =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest { Amount = MakeMoney(amount), CustomId = customId }
            }, cancellationToken: t);
            return new PayPalRefundInfo(r.Id ?? throw new InvalidOperationException("PayPal returned no refund id"), r.Status?.Value, ParseMoney(r.Amount) ?? amount, r.CustomId ?? customId);
        }, e => e.TryGetError(out var x) ? (x.Name, Describe(x), x.DebugId) : null);

    // ---------------------------------------------------------------- vault

    public Task<PayPalVaultedCard> CreateVaultedCardAsync(string customerId, CardInput card, string requestId, CancellationToken ct) =>
        Run<PayPalVaultedCard, CreatePaymentTokenError>("CreatePaymentToken", write: true, ct, async t =>
        {
            var r = await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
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
                            SecurityCode = card.SecurityCode,
                            BillingAddress = ToSdkAddress(card.BillingAddress)
                        }
                    }
                }
            }, cancellationToken: t);
            var c = r.PaymentSource?.Card;
            return new PayPalVaultedCard(r.Id ?? throw new InvalidOperationException("PayPal returned no vault token id"),
                c?.Brand?.Value, c?.LastDigits, c?.Expiry);
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? (x.Name, Describe(x), x.DebugId) : null);

    public Task DeleteVaultedCardAsync(string tokenId, CancellationToken ct) =>
        Run<bool, DeletePaymentTokenError>("DeletePaymentToken", write: true, ct, async t =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: t);
            return true;
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? (x.Name, Describe(x), x.DebugId) : null);

    public Task<bool> VaultedCardExistsAsync(string tokenId, CancellationToken ct) =>
        Run<bool, GetPaymentTokenError>("GetPaymentToken", write: false, ct, async t =>
        {
            await _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, cancellationToken: t);
            return true;
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? (x.Name, Describe(x), x.DebugId) : null)
        .ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : t.Exception!.GetBaseException() is PayPalException { Kind: PayPalFailureKind.NotFound } ? false : throw t.Exception!.GetBaseException(),
            TaskContinuationOptions.ExecuteSynchronously);

    // ---------------------------------------------------------------- reporting

    public async Task<PayPalTransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        return await RunRaw<PayPalTransactionPage>("SearchTransactions", ct, async t =>
        {
            var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                Fields = "transaction_info",
                BalanceAffectingRecordsOnly = "N",
                PageSize = 500,
                Page = page
            }, cancellationToken: t);
            var items = (r.TransactionDetails ?? [])
                .Select(d => d.TransactionInfo)
                .Where(i => i is not null)
                .Select(i => new PayPalTransaction(i!.TransactionId, i.PaypalReferenceId, i.PaypalReferenceIdType?.Value, i.TransactionEventCode,
                    i.TransactionStatus, decimal.TryParse(i.TransactionAmount?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var a) ? a : null,
                    i.TransactionAmount?.CurrencyCode, ParseDate(i.TransactionInitiationDate)))
                .ToList();
            return new PayPalTransactionPage(items, r.Page ?? page, r.TotalPages ?? 1);
        });
    }

    // ---------------------------------------------------------------- helpers

    private static string Describe(PayPalServerSdk.Models.Error e) =>
        e.Message + (e.Details is { Count: > 0 } d ? " [" + string.Join("; ", d.Select(x => x.Issue + (string.IsNullOrEmpty(x.Description) ? "" : ": " + x.Description))) + "]" : "");

    private static string Describe(ErrorPaymentMethodTokens e) =>
        e.Message + (e.Details is { Count: > 0 } d ? " [" + string.Join("; ", d.Select(x => x.Issue + (string.IsNullOrEmpty(x.Description) ? "" : ": " + x.Description))) + "]" : "");

    private static PayPalAuthorization ToAuth(PaymentAuthorization a, string fallbackId) =>
        new(a.Id ?? fallbackId, a.Status?.Value, ParseMoney(a.Amount), ParseDate(a.CreateTime), ParseDate(a.ExpirationTime));

    private static PayPalCapture ToCapture(CapturedPayment c) =>
        new(c.Id ?? throw new InvalidOperationException("PayPal returned no capture id"), c.Status?.Value, ParseMoney(c.Amount),
            ParseMoney(c.SellerReceivableBreakdown?.PaypalFee), ParseMoney(c.SellerReceivableBreakdown?.NetAmount), null);

    private static bool IsChallenge(OrderStatus? status, IReadOnlyList<LinkDescription>? links) =>
        (status is not null && status.Is("PAYER_ACTION_REQUIRED")) ||
        (links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false);

    private static PayPalServerSdk.Models.Address? ToSdkAddress(BillingAddressInput? a) => a is null
        ? null
        : new PayPalServerSdk.Models.Address
        {
            AddressLine1 = a.AddressLine1,
            AddressLine2 = a.AddressLine2,
            AdminArea2 = a.City,
            AdminArea1 = a.State,
            PostalCode = a.PostalCode,
            CountryCode = a.CountryCode ?? "US"
        };

    private async Task<T> Run<T, TError>(string op, bool write, CancellationToken ct,
        Func<CancellationToken, Task<T>> call, Func<TError, (string? Name, string? Message, string? DebugId)?> detail)
        where TError : class
    {
        // A write runs on the call budget alone: a caller hanging up must not cut a write PayPal may already be carrying out.
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_settings.CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TError> ex)
        {
            var d = detail(ex.Error);
            throw FromStatus(op, ex.StatusCode, d?.Name, d?.Message, d?.DebugId, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: outcome unknown (PayPal may have acted). Otherwise PayPal refused and only the detail was lost.
            throw (int)ex.StatusCode is >= 200 and < 300
                ? Unknown(op, ex)
                : FromStatus(op, ex.StatusCode, null, null, null, ex);
        }
        catch (ApiException ex)
        {
            throw FromStatus(op, ex.StatusCode, null, null, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw Unknown(op, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal {Operation}: credentials missing or rejected", op);
            throw new PayPalException(PayPalFailureKind.Misconfigured, "Payment provider credentials are missing or were rejected.", inner: ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Unknown(op, null);
        }
    }

    private async Task<T> RunRaw<T>(string op, CancellationToken ct, Func<CancellationToken, Task<T>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_settings.CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<RawError> ex)
        {
            throw FromStatus(op, ex.StatusCode, null, null, null, ex);
        }
        catch (ApiException ex)
        {
            throw FromStatus(op, ex.StatusCode, null, null, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw Unknown(op, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal {Operation}: credentials missing or rejected", op);
            throw new PayPalException(PayPalFailureKind.Misconfigured, "Payment provider credentials are missing or were rejected.", inner: ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Unknown(op, null);
        }
    }

    private PayPalException Unknown(string op, Exception? ex)
    {
        _logger.LogWarning(ex, "PayPal {Operation}: no usable answer (outcome unknown)", op);
        return new PayPalException(PayPalFailureKind.UnknownOutcome, "The payment provider did not give a usable answer; the outcome is unknown.", inner: ex);
    }

    private PayPalException FromStatus(string op, HttpStatusCode status, string? name, string? message, string? debugId, Exception inner)
    {
        var code = (int)status;
        var text = string.Join(" ", new[] { name, message }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (code is 401 or 403)
        {
            _logger.LogError("PayPal {Operation} refused our credentials/permissions: HTTP {Status} debug_id={DebugId}", op, code, debugId);
            return new PayPalException(PayPalFailureKind.Misconfigured, "The payment provider refused this application's credentials or permissions.", status, name, debugId, inner);
        }
        if (code >= 500 || code == 429 || code == 408)
        {
            _logger.LogWarning("PayPal {Operation} server error: HTTP {Status} debug_id={DebugId}", op, code, debugId);
            return new PayPalException(code >= 500 ? PayPalFailureKind.UnknownOutcome : PayPalFailureKind.ProviderError,
                "The payment provider is temporarily unavailable.", status, name, debugId, inner);
        }
        _logger.LogWarning("PayPal {Operation} rejected: HTTP {Status} {Name} debug_id={DebugId}", op, code, name, debugId);
        return new PayPalException(code == 404 ? PayPalFailureKind.NotFound : PayPalFailureKind.Rejected,
            string.IsNullOrWhiteSpace(text) ? $"The payment provider rejected the request (HTTP {code})." : text, status, name, debugId, inner);
    }
}
