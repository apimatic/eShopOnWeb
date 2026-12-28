using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PM = PayPalServerSdk.Models;
using PE = PayPalServerSdk.Models.Enums;
using PR = PayPalServerSdk.Requests;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The only class that talks to PayPal. Every call goes through the PayPal Server SDK; SDK failures are
/// translated at this single boundary into caller-safe <see cref="PaymentException"/>s.
/// </summary>
public sealed class PayPalGateway
{
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(45);

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _log;
    private readonly string _currency;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalOptions> options, ILogger<PayPalGateway> log)
    {
        _client = client;
        _log = log;
        _currency = options.Value.Currency!.Trim().ToUpperInvariant();
    }

    public string Currency => _currency;

    public static string Fmt(decimal d) => d.ToString("0.00", CultureInfo.InvariantCulture);
    private static decimal? Parse(string? s) =>
        decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private static PM.Money Money(decimal amount, string currency) => new() { CurrencyCode = currency, Value = Fmt(amount) };

    private sealed record Err(string? Name, string? Message, string? DebugId, string? Issue);

    private static Err? Describe(PM.Error? e) =>
        e is null ? null : new Err(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);
    private static Err? Describe(PM.ErrorPaymentMethodTokens? e) =>
        e is null ? null : new Err(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);

    // ---- error boundary ---------------------------------------------------------------------------------
    private async Task<T> Call<T, TE>(string op, bool write, Func<CancellationToken, Task<T>> call, Func<TE, Err?> describe, CancellationToken ct)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(write ? WriteBudget : ReadBudget); // a write is never cut by the caller hanging up
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TE> ex)
        {
            throw Translate(op, (int)ex.StatusCode, describe(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _log.LogError("PayPal {Op}: unreadable response (HTTP {Status})", op, status);
            throw new PaymentException(502, "PayPal returned a response that could not be processed.", ex,
                outcomeUnknown: write && status is >= 200 and < 300) { ProviderStatus = status };
        }
        catch (ApiException ex)
        {
            throw Translate(op, (int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError("PayPal {Op}: timed out", op);
            throw new PaymentException(504, "PayPal did not answer in time.", ex, outcomeUnknown: write);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError("PayPal {Op}: connection failure", op);
            throw new PaymentException(502, "PayPal could not be reached.", ex, outcomeUnknown: write);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "PayPal {Op}: credentials not accepted", op);
            throw new PaymentException(502, "The payment provider is unavailable (merchant credentials rejected).", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PaymentException(504, "PayPal did not answer in time.", null, outcomeUnknown: write);
        }
    }

    private PaymentException Translate(string op, int status, Err? e, Exception inner)
    {
        _log.LogWarning("PayPal {Op}: HTTP {Status} {Name}/{Issue} debug_id={DebugId}", op, status, e?.Name, e?.Issue, e?.DebugId);
        var detail = e is null ? $"PayPal answered HTTP {status}"
            : $"PayPal: {e.Name}{(e.Issue is null ? "" : "/" + e.Issue)}{(string.IsNullOrWhiteSpace(e.Message) ? "" : " - " + e.Message)}";
        if (e?.DebugId is not null) detail += $" (debug id {e.DebugId})";
        int mapped = status switch
        {
            401 or 403 or 429 => 502, // our credentials / our quota: not the caller's to fix
            404 => 404,
            409 => 409,
            >= 400 and < 500 => 422,
            _ => 502
        };
        var msg = mapped == 502 && status is 401 or 403 or 429 ? "The payment provider is unavailable." : detail;
        return new PaymentException(mapped, msg, inner)
        { ProviderStatus = status, ProviderName = e?.Name, ProviderIssue = e?.Issue, DebugId = e?.DebugId };
    }

    private static CardInfo? ToCard(string? brand, string? last, string? expiry) =>
        brand is null && last is null && expiry is null ? null : new CardInfo(brand, last, expiry);

    private static AuthorizationInfo ToAuth(string? id, string? status, PM.Money? amount, string? expiration) =>
        new(id, status, Parse(amount?.Value), amount?.CurrencyCode,
            DateTimeOffset.TryParse(expiration, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null);

    // ---- orders -----------------------------------------------------------------------------------------
    public async Task<string> CreateOrderAsync(decimal total, string customId, string invoiceId, string requestId)
    {
        var order = await Call<PM.Order, CreateOrderError>("CreateOrder", true, c => _client.Orders.CreateOrder(
            new PR.Orders.CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new PM.OrderRequest
                {
                    Intent = PE.CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PM.PurchaseUnitRequest
                        {
                            Amount = new PM.AmountWithBreakdown { CurrencyCode = _currency, Value = Fmt(total) },
                            CustomId = customId,
                            InvoiceId = invoiceId
                        }
                    ]
                }
            }, cancellationToken: c), e => e.TryGetError(out var x) ? Describe(x) : null, CancellationToken.None);
        _log.LogInformation("PayPal CreateOrder ok: paypalOrder={PayPalOrderId} status={Status}", order.Id, order.Status?.Value);
        return order.Id ?? throw new PaymentException(502, "PayPal returned an order without an id.", null, true);
    }

    public async Task<AuthorizeOutcome> AuthorizeOrderAsync(string paypalOrderId, string requestId, CardInput? card, string? vaultId)
    {
        var cardReq = vaultId is not null
            ? new PM.CardRequest { VaultId = vaultId }
            : new PM.CardRequest
            {
                Name = card!.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = new PM.Address
                {
                    CountryCode = card.CountryCode,
                    PostalCode = card.PostalCode,
                    AddressLine1 = card.AddressLine1,
                    AdminArea2 = card.City,
                    AdminArea1 = card.State
                }
            };
        var r = await Call<PM.OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", true, c => _client.Orders.AuthorizeOrder(
            new PR.Orders.AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new PM.OrderAuthorizeRequest { PaymentSource = new PM.OrderAuthorizeRequestPaymentSource { Card = cardReq } }
            }, cancellationToken: c), e => e.TryGetError(out var x) ? Describe(x) : null, CancellationToken.None);
        var a = r.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        var cr = r.PaymentSource?.Card;
        _log.LogInformation("PayPal AuthorizeOrder: paypalOrder={PayPalOrderId} status={Status} authorization={AuthId} authStatus={AuthStatus}",
            paypalOrderId, r.Status?.Value, a?.Id, a?.Status?.Value);
        return new AuthorizeOutcome(r.Status?.Value, r.Status == PE.OrderStatus.PayerActionRequired,
            a is null ? null : ToAuth(a.Id, a.Status?.Value, a.Amount, a.ExpirationTime),
            ToCard(cr?.Brand?.Value, cr?.LastDigits, cr?.Expiry));
    }

    public async Task<ProviderOrder> GetOrderAsync(string paypalOrderId, CancellationToken ct = default)
    {
        var o = await Call<PM.Order, GetOrderError>("GetOrder", false, c => _client.Orders.GetOrder(
            new PR.Orders.GetOrderRequest { Id = paypalOrderId }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Describe(x) : null, ct);
        var pay = o.PurchaseUnits?.FirstOrDefault()?.Payments;
        return new ProviderOrder(o.Id, o.Status?.Value, o.Status == PE.OrderStatus.PayerActionRequired,
            (pay?.Authorizations ?? []).Select(a => ToAuth(a.Id, a.Status?.Value, a.Amount, a.ExpirationTime)).ToList(),
            (pay?.Captures ?? []).Select(c => new CaptureInfo(c.Id, c.Status?.Value, Parse(c.Amount?.Value),
                Parse(c.SellerReceivableBreakdown?.PaypalFee?.Value), Parse(c.SellerReceivableBreakdown?.NetAmount?.Value),
                c.CustomId, c.InvoiceId)).ToList(),
            (pay?.Refunds ?? []).Select(f => new RefundInfo(f.Id, f.Status?.Value, Parse(f.Amount?.Value), f.CustomId)).ToList());
    }

    // ---- authorizations / captures / refunds ------------------------------------------------------------
    public async Task<AuthorizationInfo> GetAuthorizationAsync(string authId, CancellationToken ct = default)
    {
        var a = await Call<PM.PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment", false, c =>
            _client.Payments.GetAuthorizedPayment(new PR.Payments.GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Describe(x) : null, ct);
        return ToAuth(a.Id, a.Status?.Value, a.Amount, a.ExpirationTime);
    }

    public async Task<AuthorizationInfo> ReauthorizeAsync(string authId, decimal amount, string requestId)
    {
        var a = await Call<PM.PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment", true, c =>
            _client.Payments.ReauthorizePayment(new PR.Payments.ReauthorizePaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = requestId,
                Body = new PM.ReauthorizeRequest { Amount = Money(amount, _currency) }
            }, cancellationToken: c), e => e.TryGetError(out var x) ? Describe(x) : null, CancellationToken.None);
        _log.LogInformation("PayPal Reauthorize: authorization={AuthId} -> {NewId} status={Status}", authId, a.Id, a.Status?.Value);
        return ToAuth(a.Id, a.Status?.Value, a.Amount, a.ExpirationTime);
    }

    public async Task<CaptureInfo> CaptureAsync(string authId, decimal amount, string invoiceId, string requestId)
    {
        var c0 = await Call<PM.CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", true, c =>
            _client.Payments.CaptureAuthorizedPayment(new PR.Payments.CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new PM.CaptureRequest { Amount = Money(amount, _currency), FinalCapture = true, InvoiceId = invoiceId }
            }, cancellationToken: c), e => e.TryGetError(out var x) ? Describe(x) : null, CancellationToken.None);
        _log.LogInformation("PayPal Capture: authorization={AuthId} capture={CaptureId} status={Status}", authId, c0.Id, c0.Status?.Value);
        return ToCapture(c0);
    }

    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct = default)
    {
        var c0 = await Call<PM.CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment", false, c =>
            _client.Payments.GetCapturedPayment(new PR.Payments.GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Describe(x) : null, ct);
        return ToCapture(c0);
    }

    private static CaptureInfo ToCapture(PM.CapturedPayment c) => new(c.Id, c.Status?.Value, Parse(c.Amount?.Value),
        Parse(c.SellerReceivableBreakdown?.PaypalFee?.Value), Parse(c.SellerReceivableBreakdown?.NetAmount?.Value), null, null);

    public async Task<AuthorizationInfo> VoidAsync(string authId, string requestId)
    {
        var a = await Call<PM.PaymentAuthorization?, VoidPaymentError>("VoidPayment", true, async c =>
            await _client.Payments.VoidPayment(new PR.Payments.VoidPaymentRequest { AuthorizationId = authId, PayPalRequestId = requestId, Prefer = "return=representation" },
                cancellationToken: c), e => e.TryGetError(out var x) ? Describe(x) : null, CancellationToken.None);
        _log.LogInformation("PayPal Void: authorization={AuthId} status={Status}", authId, a?.Status?.Value);
        return a is null ? new AuthorizationInfo(authId, PE.AuthorizationStatus.Voided.Value, null, null, null)
            : ToAuth(a.Id ?? authId, a.Status?.Value, a.Amount, a.ExpirationTime);
    }

    public async Task<RefundInfo> RefundAsync(string captureId, decimal amount, string customId, string requestId)
    {
        var r = await Call<PM.Refund, RefundCapturedPaymentError>("RefundCapturedPayment", true, c =>
            _client.Payments.RefundCapturedPayment(new PR.Payments.RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new PM.RefundRequest { Amount = Money(amount, _currency), CustomId = customId }
            }, cancellationToken: c), e => e.TryGetError(out var x) ? Describe(x) : null, CancellationToken.None);
        _log.LogInformation("PayPal Refund: capture={CaptureId} refund={RefundId} status={Status}", captureId, r.Id, r.Status?.Value);
        return new RefundInfo(r.Id, r.Status?.Value, Parse(r.Amount?.Value) ?? amount, r.CustomId ?? customId);
    }

    public async Task<RefundInfo> GetRefundAsync(string refundId, CancellationToken ct = default)
    {
        var r = await Call<PM.Refund, GetRefundError>("GetRefund", false, c =>
            _client.Payments.GetRefund(new PR.Payments.GetRefundRequest { RefundId = refundId }, cancellationToken: c),
            e => e.TryGetError(out var x) ? Describe(x) : null, ct);
        return new RefundInfo(r.Id, r.Status?.Value, Parse(r.Amount?.Value), r.CustomId);
    }

    // ---- vault ------------------------------------------------------------------------------------------
    public async Task<VaultedCard> CreatePaymentTokenAsync(CardInput card, string? payPalCustomerId, string merchantCustomerId, string requestId)
    {
        var customer = payPalCustomerId is not null
            ? new PM.Customer { Id = payPalCustomerId }
            : new PM.Customer { MerchantCustomerId = merchantCustomerId };
        var t = await Call<PM.PaymentTokenResponse, CreatePaymentTokenError>("CreatePaymentToken", true, c =>
            _client.Vault.CreatePaymentToken(new PR.Vault.CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PM.PaymentTokenRequest
                {
                    Customer = customer,
                    PaymentSource = new PM.PaymentTokenRequestPaymentSource
                    {
                        Card = new PM.PaymentTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            BillingAddress = new PM.Address
                            {
                                CountryCode = card.CountryCode,
                                PostalCode = card.PostalCode,
                                AddressLine1 = card.AddressLine1,
                                AdminArea2 = card.City,
                                AdminArea1 = card.State
                            }
                        }
                    }
                }
            }, cancellationToken: c), e => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x) : null, CancellationToken.None);
        return ToVaulted(t);
    }

    private static VaultedCard ToVaulted(PM.PaymentTokenResponse t)
    {
        var c = t.PaymentSource?.Card;
        return new VaultedCard(t.Id, t.Customer?.Id, ToCard(c?.Brand?.Value, c?.LastDigits, c?.Expiry), null);
    }

    public async Task<VaultedCard?> GetPaymentTokenAsync(string tokenId, CancellationToken ct = default)
    {
        try
        {
            var t = await Call<PM.PaymentTokenResponse, GetPaymentTokenError>("GetPaymentToken", false, c =>
                _client.Vault.GetPaymentToken(new PR.Vault.GetPaymentTokenRequest { Id = tokenId }, cancellationToken: c),
                e => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x) : null, ct);
            return ToVaulted(t);
        }
        catch (PaymentException ex) when (ex.ProviderStatus == 404) { return null; }
    }

    /// <summary>Deletes a vault token; an already-deleted token (404) counts as done.</summary>
    public async Task DeletePaymentTokenAsync(string tokenId, CancellationToken ct = default)
    {
        try
        {
            await Call<bool, DeletePaymentTokenError>("DeletePaymentToken", true, async c =>
            {
                await _client.Vault.DeletePaymentToken(new PR.Vault.DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: c);
                return true;
            }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x) : null, CancellationToken.None);
            _log.LogInformation("PayPal DeletePaymentToken ok: token={TokenId}", tokenId);
        }
        catch (PaymentException ex) when (ex.ProviderStatus == 404) { /* already gone: done */ }
    }

    // ---- transaction search -----------------------------------------------------------------------------
    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, CancellationToken ct)
    {
        const string F = "yyyy-MM-dd'T'HH:mm:ss'Z'";
        var r = await Call<PM.SearchResponse, RawError>("SearchTransactions", false, c => _client.TransactionSearch.SearchTransactions(
            new PR.TransactionSearch.SearchTransactionsRequest
            {
                StartDate = from.UtcDateTime.ToString(F, CultureInfo.InvariantCulture),
                EndDate = to.UtcDateTime.ToString(F, CultureInfo.InvariantCulture),
                PageSize = 500,
                Page = page
            }, cancellationToken: c), e => new Err("RawError", e.ReadAsString(), null, null), ct);
        var lines = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new TransactionLine(
            i!.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
            Parse(i.TransactionAmount?.Value), i.TransactionAmount?.CurrencyCode, Parse(i.FeeAmount?.Value),
            i.TransactionInitiationDate, i.InvoiceId, i.CustomField)).ToList();
        return new TransactionPage(lines, r.Page ?? page, r.TotalPages ?? 1, r.LastRefreshedDatetime);
    }
}
