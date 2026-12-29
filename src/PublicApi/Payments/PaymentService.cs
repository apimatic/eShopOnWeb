using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using Sdk = PayPalServerSdk.Models;
using SdkEnums = PayPalServerSdk.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record RefundResult(string RefundId, string Status, decimal Amount, string Currency, string OrderStatus,
    decimal RefundedAmount, decimal RefundableAmount);

/// <summary>
/// Authorize at pay time, capture at fulfilment, void on cancel, refund after capture. Every write sends a stable
/// PayPal-Request-Id and is settled against PayPal's own record on repeats and unknown outcomes.
/// </summary>
public class PaymentService
{
    private static readonly TimeSpan MaxReauthAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalCaller _pp;
    private readonly CardService _cards;
    private readonly PayPalSettings _settings;
    private readonly KeyedTurns _turns;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalServerSdkClient client, PayPalCaller pp, CardService cards,
        PayPalSettings settings, KeyedTurns turns, ILogger<PaymentService> log)
    {
        _db = db; _client = client; _pp = pp; _cards = cards; _settings = settings; _turns = turns; _log = log;
    }

    // ---------------------------------------------------------------- helpers

    // A hang-up of the HTTP client must never cut a write PayPal may already be carrying out, so the budget alone bounds it.
    private CancellationTokenSource Budget() => new(_settings.CallBudget);

    private static string Tag(Order o) => $"{o.Id}-{o.OrderDate.UtcTicks}";

    private static Sdk.Money Money(decimal v, string currency) => new() { CurrencyCode = currency, Value = MoneyFormat.Format(v, currency) };

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private async Task<Order> LoadOrderAsync(int orderId, CancellationToken ct) =>
        await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct)
        ?? throw new PaymentException(404, "not_found", "Order not found.");

    private async Task<Order> LoadOwnedOrderAsync(string buyer, int orderId, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, ct);
        if (order.BuyerId != buyer) throw new PaymentException(404, "not_found", "Order not found.");
        return order;
    }

    private async Task<OrderDto> ViewAsync(Order o, OrderPayment? p)
    {
        var refunds = await _db.OrderRefunds.AsNoTracking().Where(r => r.OrderId == o.Id).ToListAsync();
        return OrderService.ToDto(o, p, refunds, _settings.CurrencyCode);
    }

    private static List<Sdk.PurchaseUnit> Units(Sdk.Order? o) => o?.PurchaseUnits?.ToList() ?? new();

    private async Task<Sdk.Order> GetPayPalOrderAsync(string id, CancellationToken ct) =>
        await _pp.Run<Sdk.Order, GetOrderError>("GetOrder",
            () => _client.Orders.GetOrder(new GetOrderRequest { Id = id }, cancellationToken: ct),
            e => PayPalCaller.Info(e.TryGetError(out var x) ? x : null), ct);

    // ---------------------------------------------------------------- pay (authorize)

    public async Task<OrderDto> PayAsync(string buyer, int orderId, PayRequest req)
    {
        var hasSaved = !string.IsNullOrWhiteSpace(req.PaymentMethodId);
        var card = req.Effective;
        if (hasSaved == card.HasAnyCardData)
            throw new PaymentException(400, "invalid_request", "Provide either paymentMethodId (a saved card) or card details - exactly one.");
        (string Number, string Expiry, string? Cvc) parsed = default;
        if (!hasSaved) parsed = card.Validated();

        using var cts = Budget();
        var ct = cts.Token;
        if (!await _db.Orders.AsNoTracking().AnyAsync(o => o.Id == orderId && o.BuyerId == buyer, ct))
            throw new PaymentException(404, "not_found", "Order not found.");

        using var turn = await _turns.EnterAsync($"pay:{orderId}", ct);
        var order = await LoadOwnedOrderAsync(buyer, orderId, ct);
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

        // A repeat (double click, retry) finds the hold already in place and gets the same success.
        if (payment?.AuthorizationId is not null) return await ViewAsync(order, payment);
        if (order.Status != OrderStatus.AwaitingPayment)
            throw new PaymentException(409, "invalid_state", $"The order is {order.Status} and cannot be paid.");

        var currency = payment?.Currency ?? _settings.CurrencyCode;
        var total = order.Total();
        if (total <= 0) throw new PaymentException(400, "invalid_order", "The order total must be greater than zero.");
        var amount = MoneyFormat.Format(total, currency);

        SavedCard? saved = hasSaved ? await _cards.ResolveForPaymentAsync(buyer, req.PaymentMethodId!.Trim(), ct) : null;

        if (payment is null)
        {
            payment = new OrderPayment { OrderId = orderId, Currency = currency, Amount = total };
            _db.OrderPayments.Add(payment);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        payment.PaymentMethodId = saved?.PaymentMethodId;

        var tag = Tag(order);
        try
        {
            if (payment.PayPalOrderId is null)
            {
                var created = await _pp.Run<Sdk.Order, CreateOrderError>("CreateOrder",
                    () => _client.Orders.CreateOrder(new CreateOrderRequest
                    {
                        PayPalRequestId = $"pay-{tag}-{payment.Attempt}",
                        Body = new Sdk.OrderRequest
                        {
                            Intent = SdkEnums.CheckoutPaymentIntent.Authorize,
                            PurchaseUnits = new[]
                            {
                                new Sdk.PurchaseUnitRequest
                                {
                                    ReferenceId = $"order-{orderId}",
                                    CustomId = $"eshop-order-{orderId}",
                                    Amount = new Sdk.AmountWithBreakdown { CurrencyCode = currency, Value = amount }
                                }
                            }
                        }
                    }, cancellationToken: ct),
                    e => PayPalCaller.Info(e.TryGetError(out var x) ? x : null), ct);
                if (string.IsNullOrEmpty(created.Id))
                    throw new PaymentException(502, "paypal_bad_response", "PayPal did not return an order id.");
                payment.PayPalOrderId = created.Id;
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (PayPalFailure f)
        {
            throw PayPalCaller.ToPaymentException(f, "Creating the PayPal order failed");
        }

        var paypalOrderId = payment.PayPalOrderId!;
        Sdk.AuthorizationWithAdditionalData? auth = null;
        try
        {
            var resp = await _pp.Run<Sdk.OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder",
                () => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                {
                    Id = paypalOrderId,
                    PayPalRequestId = $"auth-{tag}-{payment.Attempt}",
                    Prefer = "return=representation",
                    Body = new Sdk.OrderAuthorizeRequest
                    {
                        PaymentSource = new Sdk.OrderAuthorizeRequestPaymentSource
                        {
                            Card = saved is not null
                                ? new Sdk.CardRequest { VaultId = saved.VaultTokenId }
                                : new Sdk.CardRequest
                                {
                                    Name = card.Name, Number = parsed.Number, Expiry = parsed.Expiry,
                                    SecurityCode = parsed.Cvc, BillingAddress = CardService.ToAddress(card.BillingAddress)
                                }
                        }
                    }
                }, cancellationToken: ct),
                e => PayPalCaller.Info(e.TryGetError(out var x) ? x : null), ct);

            if (resp.Status == SdkEnums.OrderStatus.PayerActionRequired
                || (resp.Links?.Any(l => l.Rel is "payer-action" or "approve") ?? false))
                throw new PaymentException(409, "payer_action_required",
                    "PayPal requires the shopper to approve this payment in a browser, which this API does not support.");
            auth = (resp.PurchaseUnits ?? []).SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault();
        }
        catch (PayPalFailure f)
        {
            // Settle against PayPal's record: the hold may exist even though this call failed.
            auth = await FindAuthorizationAsync(paypalOrderId);
            if (auth is null)
            {
                if (f.UnknownOutcome) throw PayPalCaller.ToPaymentException(f, "Authorizing the payment failed");
                payment.Attempt++; // this PayPal order is spent; the next try gets a fresh one (and may use another card)
                payment.PayPalOrderId = null;
                await _db.SaveChangesAsync(CancellationToken.None);
                var declined = f.IssueContains("DECLINED") || f.IssueContains("DENIED");
                throw new PaymentException(declined ? 402 : 422, declined ? "payment_declined" : "payment_rejected",
                    $"PayPal did not authorize the payment ({f.Issue ?? "rejected"}).", f);
            }
        }

        if (auth is null || auth.Id is null || !(auth.Status == SdkEnums.AuthorizationStatus.Created || auth.Status == SdkEnums.AuthorizationStatus.Pending))
        {
            payment.Attempt++;
            payment.PayPalOrderId = null;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentException(402, "payment_declined", "PayPal did not authorize the payment.");
        }
        if (MoneyFormat.Parse(auth.Amount?.Value) is { } held && held != total)
            _log.LogError("Authorization {AuthId} holds {Held} but order {OrderId} total is {Total}", auth.Id, held, orderId, total);

        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status!.Value;
        payment.AuthorizedAmount = MoneyFormat.Parse(auth.Amount?.Value) ?? total;
        payment.AuthorizedAt = ParseTime(auth.CreateTime) ?? DateTimeOffset.UtcNow;
        payment.AuthorizationExpiresAt = ParseTime(auth.ExpirationTime);
        order.SetStatus(OrderStatus.Authorized);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrder} authorization={Auth}", orderId, paypalOrderId, auth.Id);
        return await ViewAsync(order, payment);
    }

    private async Task<Sdk.AuthorizationWithAdditionalData?> FindAuthorizationAsync(string paypalOrderId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var o = await GetPayPalOrderAsync(paypalOrderId, cts.Token);
            return Units(o).SelectMany(u => u.Payments?.Authorizations ?? [])
                .FirstOrDefault(a => a.Id is not null && a.Status is { } s &&
                                     (s == SdkEnums.AuthorizationStatus.Created || s == SdkEnums.AuthorizationStatus.Pending
                                      || s == SdkEnums.AuthorizationStatus.Captured || s == SdkEnums.AuthorizationStatus.PartiallyCaptured));
        }
        catch (PayPalFailure) { return null; }
        catch (OperationCanceledException) { return null; }
    }

    // ---------------------------------------------------------------- fulfil (capture)

    private sealed record CaptureInfo(string Id, string? Status, Sdk.Money? Amount, Sdk.SellerReceivableBreakdown? Breakdown);

    public async Task<OrderDto> FulfilAsync(int orderId)
    {
        using var cts = Budget();
        var ct = cts.Token;
        using var turn = await _turns.EnterAsync($"capture:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, ct);
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

        if (payment?.CaptureId is not null) return await ViewAsync(order, payment); // done before: that is the success
        if (order.Status == OrderStatus.Cancelled) throw new PaymentException(409, "invalid_state", "The order was cancelled.");
        if (payment?.AuthorizationId is null || order.Status != OrderStatus.Authorized)
            throw new PaymentException(409, "invalid_state", $"The order is {order.Status}; only an authorized order can be fulfilled.");

        var total = order.Total();
        if (payment.AuthorizedAmount is { } held && held != total)
            throw new PaymentException(409, "amount_mismatch", $"The authorized amount ({held}) differs from the order total ({total}).");

        var tag = Tag(order);
        try
        {
            var auth = await _pp.Run<Sdk.PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment",
                () => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = payment.AuthorizationId }, cancellationToken: ct),
                e => PayPalCaller.Info(e.TryGetError(out var x) ? x : null), ct);

            if (auth.Status == SdkEnums.AuthorizationStatus.Voided || auth.Status == SdkEnums.AuthorizationStatus.Denied)
                throw new PaymentException(409, "authorization_not_active",
                    $"The PayPal authorization {payment.AuthorizationId} for order {orderId} is {auth.Status!.Value} and cannot be captured. Cancel the order and ask the customer to pay again.");

            CaptureInfo? cap = null;
            if (auth.Status == SdkEnums.AuthorizationStatus.Captured || auth.Status == SdkEnums.AuthorizationStatus.PartiallyCaptured)
                cap = await FindCaptureAsync(payment.PayPalOrderId); // captured out of band / a previous attempt landed

            if (cap is null)
            {
                var expires = ParseTime(auth.ExpirationTime) ?? payment.AuthorizationExpiresAt;
                var reauthorized = false;
                if (expires is { } e && e <= DateTimeOffset.UtcNow)
                {
                    await ReauthorizeAsync(order, payment, total, ct);
                    reauthorized = true;
                }
                try
                {
                    cap = await CaptureAsync(payment, total, ct);
                }
                catch (PayPalFailure f) when (!reauthorized && !f.UnknownOutcome && (f.IssueContains("EXPIRED") || f.IssueContains("AUTH_")))
                {
                    await ReauthorizeAsync(order, payment, total, ct);
                    cap = await CaptureAsync(payment, total, ct);
                }
                catch (PayPalFailure f)
                {
                    cap = await FindCaptureAsync(payment.PayPalOrderId); // landed anyway?
                    if (cap is null) throw;
                    _log.LogInformation("Capture for order {OrderId} found at PayPal after {Issue}", orderId, f.Issue);
                }
            }

            if (cap.Status is "DECLINED" or "FAILED")
                throw new PaymentException(402, "capture_failed", $"PayPal reported the capture as {cap.Status}.");

            var gross = MoneyFormat.Parse(cap.Breakdown?.GrossAmount.Value) ?? MoneyFormat.Parse(cap.Amount?.Value) ?? total;
            var fee = MoneyFormat.Parse(cap.Breakdown?.PaypalFee?.Value);
            var net = MoneyFormat.Parse(cap.Breakdown?.NetAmount?.Value);
            if (fee is null || net is null)
            {
                try
                {
                    var full = await _pp.Run<Sdk.CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment",
                        () => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = cap.Id }, cancellationToken: ct),
                        e => PayPalCaller.Info(e.TryGetError(out var x) ? x : null), ct);
                    fee ??= MoneyFormat.Parse(full.SellerReceivableBreakdown?.PaypalFee?.Value);
                    net ??= MoneyFormat.Parse(full.SellerReceivableBreakdown?.NetAmount?.Value);
                }
                catch (PayPalFailure) { /* fee/net stay empty (e.g. capture still pending); visible as null */ }
            }

            payment.CaptureId = cap.Id;
            payment.CaptureStatus = cap.Status ?? "COMPLETED";
            payment.CapturedAmount = gross;
            payment.PayPalFee = fee;
            payment.NetAmount = net;
            payment.CapturedAt = DateTimeOffset.UtcNow;
            payment.AuthorizationStatus = "CAPTURED";
            order.SetStatus(OrderStatus.Fulfilled);
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogInformation("Order {OrderId} fulfilled: capture={Capture} status={Status}", orderId, cap.Id, cap.Status);
            return await ViewAsync(order, payment);
        }
        catch (PayPalFailure f)
        {
            throw PayPalCaller.ToPaymentException(f, "Capturing the payment failed");
        }
    }

    private async Task<CaptureInfo> CaptureAsync(OrderPayment payment, decimal total, CancellationToken ct)
    {
        var authId = payment.AuthorizationId!;
        var r = await _pp.Run<Sdk.CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment",
            () => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = $"capture-{authId}",
                Prefer = "return=representation",
                Body = new Sdk.CaptureRequest { Amount = Money(total, payment.Currency), FinalCapture = true }
            }, cancellationToken: ct),
            e => PayPalCaller.Info(e.TryGetError(out var x) ? x : null), ct);
        if (string.IsNullOrEmpty(r.Id)) throw new PaymentException(502, "paypal_bad_response", "PayPal returned no capture id.");
        return new CaptureInfo(r.Id!, r.Status?.Value, r.Amount, r.SellerReceivableBreakdown);
    }

    private async Task<CaptureInfo?> FindCaptureAsync(string? paypalOrderId)
    {
        if (paypalOrderId is null) return null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var o = await GetPayPalOrderAsync(paypalOrderId, cts.Token);
            var c = Units(o).SelectMany(u => u.Payments?.Captures ?? [])
                .FirstOrDefault(x => x.Id is not null && x.Status is { } s &&
                                     (s == SdkEnums.CaptureStatus.Completed || s == SdkEnums.CaptureStatus.Pending
                                      || s == SdkEnums.CaptureStatus.PartiallyRefunded || s == SdkEnums.CaptureStatus.Refunded));
            return c is null ? null : new CaptureInfo(c.Id!, c.Status?.Value, c.Amount, c.SellerReceivableBreakdown);
        }
        catch (PayPalFailure) { return null; }
        catch (OperationCanceledException) { return null; }
    }

    /// <summary>Renews a stale authorization; when PayPal refuses, tells the operator what to do.</summary>
    private async Task ReauthorizeAsync(Order order, OrderPayment payment, decimal total, CancellationToken ct)
    {
        var oldId = payment.AuthorizationId!;
        var since = payment.AuthorizedAt ?? DateTimeOffset.UtcNow;
        PaymentException Unrenewable(string why, Exception? inner) => new(409, "authorization_expired",
            $"The PayPal authorization {oldId} for order {order.Id} (placed {since:u}) has expired and cannot be renewed: {why}. " +
            "The held funds are no longer guaranteed. Cancel this order and ask the customer to place and pay for a new one.", inner);

        if (DateTimeOffset.UtcNow - since > MaxReauthAge)
            throw Unrenewable("PayPal only allows reauthorization within 29 days of the original authorization", null);
        try
        {
            var r = await _pp.Run<Sdk.PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment",
                () => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
                {
                    AuthorizationId = oldId,
                    PayPalRequestId = $"reauth-{oldId}",
                    Prefer = "return=representation",
                    Body = new Sdk.ReauthorizeRequest { Amount = Money(total, payment.Currency) }
                }, cancellationToken: ct),
                e => PayPalCaller.Info(e.TryGetError(out var x) ? x : null), ct);
            if (!string.IsNullOrEmpty(r.Id)) payment.AuthorizationId = r.Id;
            payment.AuthorizationStatus = r.Status?.Value ?? payment.AuthorizationStatus;
            payment.AuthorizationExpiresAt = ParseTime(r.ExpirationTime) ?? payment.AuthorizationExpiresAt;
            payment.AuthorizedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogInformation("Order {OrderId}: authorization {Old} renewed as {New}", order.Id, oldId, payment.AuthorizationId);
        }
        catch (PayPalFailure f) when (!f.UnknownOutcome && f.Status is >= 400 and < 500)
        {
            throw Unrenewable($"PayPal refused the reauthorization ({f.Issue ?? "HTTP " + f.Status})", f);
        }
    }

    // ---------------------------------------------------------------- cancel (void)

    public async Task<OrderDto> CancelAsync(int orderId)
    {
        using var cts = Budget();
        var ct = cts.Token;
        using var turn = await _turns.EnterAsync($"capture:{orderId}", ct); // same turn as fulfil: they must not interleave
        var order = await LoadOrderAsync(orderId, ct);
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

        if (order.Status == OrderStatus.Cancelled) return await ViewAsync(order, payment);
        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded || payment?.CaptureId is not null)
            throw new PaymentException(409, "invalid_state", "The order is already fulfilled; use a refund instead of cancelling.");

        if (payment?.AuthorizationId is { } authId)
        {
            try
            {
                var voided = await _pp.Run<Sdk.PaymentAuthorization, VoidPaymentError>("VoidPayment",
                    () => _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authId, PayPalRequestId = $"void-{authId}" }, cancellationToken: ct),
                    e => PayPalCaller.Info(e.TryGetError(out var x) ? x : null), ct);
                payment.AuthorizationStatus = voided.Status?.Value ?? "VOIDED";
            }
            catch (PayPalFailure f)
            {
                var state = await ReadAuthorizationAsync(authId);
                if (state?.Status == SdkEnums.AuthorizationStatus.Voided)
                    payment.AuthorizationStatus = "VOIDED"; // an earlier attempt landed: that is the success
                else if (state?.Status == SdkEnums.AuthorizationStatus.Captured || state?.Status == SdkEnums.AuthorizationStatus.PartiallyCaptured)
                    throw new PaymentException(409, "invalid_state", "The authorization was already captured; refund it instead.", f);
                else if (!f.UnknownOutcome && (ParseTime(state?.ExpirationTime) ?? payment.AuthorizationExpiresAt) is { } exp && exp <= DateTimeOffset.UtcNow)
                    payment.AuthorizationStatus = "EXPIRED"; // the hold lapsed by itself: no money is held
                else
                    throw PayPalCaller.ToPaymentException(f, "Releasing the held funds failed");
            }
        }

        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} cancelled", orderId);
        return await ViewAsync(order, payment);
    }

    private async Task<Sdk.PaymentAuthorization?> ReadAuthorizationAsync(string authId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            return await _pp.Run<Sdk.PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment",
                () => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: cts.Token),
                e => PayPalCaller.Info(e.TryGetError(out var x) ? x : null), cts.Token);
        }
        catch (PayPalFailure) { return null; }
        catch (OperationCanceledException) { return null; }
    }

    // ---------------------------------------------------------------- refunds

    private static string KeyDigest(string orderTag, string key) =>
        "r" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(orderTag + "|" + key)))[..40].ToLowerInvariant();

    public async Task<RefundResult> RefundAsync(string buyer, int orderId, RefundInput input, string? headerKey)
    {
        var key = (string.IsNullOrWhiteSpace(input.IdempotencyKey) ? headerKey : input.IdempotencyKey)?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 255)
            throw new PaymentException(400, "invalid_request", "An idempotency key (1-255 characters) is required: send idempotencyKey in the body or an Idempotency-Key header.");
        if (input.Amount is <= 0)
            throw new PaymentException(400, "invalid_request", "Refund amount must be greater than zero.");

        using var cts = Budget();
        var ct = cts.Token;
        if (!await _db.Orders.AsNoTracking().AnyAsync(o => o.Id == orderId && o.BuyerId == buyer, ct))
            throw new PaymentException(404, "not_found", "Order not found.");

        // One turn per ORDER so concurrent distinct partial refunds also serialize against the remaining-balance check.
        using var turn = await _turns.EnterAsync($"refund:{orderId}", ct);
        var order = await LoadOwnedOrderAsync(buyer, orderId, ct);
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment?.CaptureId is null)
            throw new PaymentException(409, "invalid_state", $"The order is {order.Status}; only a fulfilled (captured) order can be refunded.");

        var currency = payment.Currency;
        var digest = KeyDigest(Tag(order), key);
        var refunds = await _db.OrderRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);

        var existing = refunds.FirstOrDefault(r => r.KeyDigest == digest);
        if (existing is not null)
        {
            if (input.Amount is { } a && a != existing.Amount)
                throw new PaymentException(409, "idempotency_conflict", "This idempotency key was already used for a different refund amount.");
            return Result(order, payment, existing, refunds);
        }

        var captured = payment.CapturedAmount ?? 0;
        var remaining = captured - OrderService.Refunded(refunds);
        var amount = input.Amount ?? remaining;
        if (remaining <= 0) throw new PaymentException(409, "nothing_to_refund", "The captured amount has already been refunded in full.");
        if (amount > remaining)
            throw new PaymentException(422, "refund_exceeds_captured", $"Only {remaining.ToString("F2", CultureInfo.InvariantCulture)} {currency} of the captured amount is still refundable.");
        var amountText = MoneyFormat.Format(amount, currency);

        Sdk.Refund? pr;
        try
        {
            var note = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
            if (note is { Length: > 255 }) note = note[..255];
            pr = await _pp.Run<Sdk.Refund, RefundCapturedPaymentError>("RefundCapturedPayment",
                () => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
                {
                    CaptureId = payment.CaptureId,
                    PayPalRequestId = "refund-" + digest,
                    Prefer = "return=representation",
                    Body = new Sdk.RefundRequest
                    {
                        Amount = new Sdk.Money { CurrencyCode = currency, Value = amountText },
                        CustomId = digest,
                        NoteToPayer = note
                    }
                }, cancellationToken: ct),
                e => PayPalCaller.Info(e.TryGetError(out var x) ? x : null), ct);
        }
        catch (PayPalFailure f)
        {
            pr = await FindRefundAsync(payment.PayPalOrderId, digest); // did it land anyway? match on the key, never the first row
            if (pr is null) throw PayPalCaller.ToPaymentException(f, "Refunding failed");
        }
        if (string.IsNullOrEmpty(pr.Id))
            throw new PaymentException(502, "paypal_bad_response", "PayPal returned no refund id.");

        var row = new OrderRefund
        {
            OrderId = orderId, KeyDigest = digest, PayPalRefundId = pr.Id!, Currency = currency,
            Amount = MoneyFormat.Parse(pr.Amount?.Value) ?? amount, Status = pr.Status?.Value ?? "COMPLETED",
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.OrderRefunds.Add(row);
        refunds.Add(row);
        var fully = OrderService.Refunded(refunds) >= captured;
        order.SetStatus(fully ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        payment.CaptureStatus = fully ? "REFUNDED" : "PARTIALLY_REFUNDED";
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} refund {Refund} {Amount} {Currency}", orderId, row.PayPalRefundId, row.Amount, currency);
        return Result(order, payment, row, refunds);
    }

    private async Task<Sdk.Refund?> FindRefundAsync(string? paypalOrderId, string digest)
    {
        if (paypalOrderId is null) return null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var o = await GetPayPalOrderAsync(paypalOrderId, cts.Token);
            return Units(o).SelectMany(u => u.Payments?.Refunds ?? []).FirstOrDefault(r => r.CustomId == digest);
        }
        catch (PayPalFailure) { return null; }
        catch (OperationCanceledException) { return null; }
    }

    private static RefundResult Result(Order order, OrderPayment payment, OrderRefund r, List<OrderRefund> all)
    {
        var refunded = OrderService.Refunded(all);
        return new RefundResult(r.PayPalRefundId, r.Status, r.Amount, r.Currency, order.Status.ToString(),
            refunded, Math.Max(0, (payment.CapturedAmount ?? 0) - refunded));
    }
}
