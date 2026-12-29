using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PayCommand
{
    public PaymentCard? Card { get; set; }
    public Guid? PaymentMethodId { get; set; }
}

/// <summary>
/// The order payment lifecycle: authorize (hold) at pay, capture at fulfilment, void on cancel, refund after capture.
/// Every operation on one order is serialized in this process and every PayPal write carries a deterministic request id,
/// so a double click, a retry or a dropped call is settled against PayPal's record and never moves money twice.
/// </summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxAuthorizationLife = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly Converge _converge;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, Converge converge, PayPalOptions options, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _converge = converge;
        _options = options;
        _logger = logger;
    }

    // ---------------------------------------------------------------- reads

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var refunds = (await _db.PaymentRefunds.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync(ct))
            .GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => (IReadOnlyList<PaymentRefund>)g.ToList());
        return orders.Select(o =>
        {
            var p = payments.GetValueOrDefault(o.Id) ?? new OrderPayment { OrderId = o.Id, BuyerId = o.BuyerId, Currency = _options.CurrencyCode, Total = o.Total() };
            return ToView(o, p, refunds.GetValueOrDefault(o.Id) ?? Array.Empty<PaymentRefund>());
        }).ToList();
    }

    public static OrderView ToView(Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order order, OrderPayment p, IReadOnlyList<PaymentRefund> refunds)
    {
        var refundable = p.CapturedAmount is { } c && p.State is PaymentState.Captured or PaymentState.PartiallyRefunded ? c - p.RefundedTotal : 0m;
        var payment = new PaymentView(p.State.ToString(), p.Currency, p.Total, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus,
            p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.RefundedTotal, refundable,
            p.CardLast4 is null ? null : new CardView(p.CardBrand, p.CardLast4, p.CardExpiry), p.SavedPaymentMethodId,
            refunds.OrderBy(r => r.CreatedAt).Select(r => new RefundView(r.PayPalRefundId, r.IdempotencyKey, r.Status, r.Amount, r.CreatedAt)).ToList());
        return new OrderView(order.Id, order.OrderDate, order.BuyerId, p.Total, p.Currency,
            order.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), payment);
    }

    private async Task<OrderView> ViewAsync(int orderId, CancellationToken ct)
    {
        var order = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).FirstAsync(o => o.Id == orderId, ct);
        var payment = await _db.OrderPayments.AsNoTracking().FirstAsync(p => p.OrderId == orderId, ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => r.OrderId == orderId).ToListAsync(ct);
        return ToView(order, payment, refunds);
    }

    /// <summary>The order's payment record, creating the awaiting-payment record if an order exists without one. buyerId == null means an operator.</summary>
    private async Task<OrderPayment> LoadAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Another shopper's order answers exactly like a missing one.
        if (order is null || (buyerId is not null && order.BuyerId != buyerId)) throw PaymentException.NotFound("Order");
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment is null)
        {
            payment = new OrderPayment { OrderId = orderId, BuyerId = order.BuyerId, Currency = _options.CurrencyCode, Total = order.Total() };
            _db.OrderPayments.Add(payment);
            await _db.SaveChangesAsync(ct);
        }
        return payment;
    }

    /// <summary>Stable per-order tag for request ids: the order id plus its payment record's creation instant, so ids never collide across databases.</summary>
    private static string Tag(OrderPayment p) => $"{p.OrderId}-{p.CreatedAt.UtcTicks:x}";

    private Money MoneyOf(OrderPayment p, decimal amount) => new() { CurrencyCode = p.Currency, Value = PaymentFormat.Amount(amount) };

    private static Task<T> WithReplay<T>(Func<Task<T>> write) => Converge.WithReplay(write);

    // ---------------------------------------------------------------- pay (authorize)

    public Task<OrderView> PayAsync(string buyerId, int orderId, PayCommand cmd, CancellationToken requestAborted) =>
        _converge.Exclusive($"order:{orderId}", async () =>
        {
            using var budget = PaymentBudget.ForWrite();
            var ct = budget.Token;
            var payment = await LoadAsync(orderId, buyerId, ct);

            switch (payment.State)
            {
                case PaymentState.Cancelled:
                    throw PaymentException.Conflict("order_cancelled", "This order was cancelled and can no longer be paid.");
                case not PaymentState.AwaitingPayment:
                    return await ViewAsync(orderId, ct);   // already authorized (or beyond): a repeat is the same success
            }

            if ((cmd.Card is null) == (cmd.PaymentMethodId is null))
                throw PaymentException.Invalid("Provide either card details or a paymentMethodId, not both and not neither.");

            CardRequest source;
            string instrument;
            string? brand = null, last4, expiry;
            Guid? savedId = null;
            if (cmd.PaymentMethodId is { } pmId)
            {
                var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == pmId && m.BuyerId == buyerId && !m.Deleted, ct)
                            ?? throw PaymentException.NotFound("Saved payment method");
                try { await _paypal.GetPaymentTokenAsync(saved.PayPalTokenId, ct); }
                catch (PaymentException ex) when (ex.StatusCode == 404)
                {
                    throw PaymentException.Conflict("saved_card_unavailable", "This saved card is no longer available at PayPal; save it again.");
                }
                source = new CardRequest
                {
                    VaultId = saved.PayPalTokenId,
                    StoredCredential = new CardStoredCredential
                    {
                        PaymentInitiator = PaymentInitiator.Customer,
                        PaymentType = StoredPaymentSourcePaymentType.Unscheduled,
                        Usage = StoredPaymentSourceUsageType.Subsequent
                    }
                };
                instrument = saved.PayPalTokenId;
                (brand, last4, expiry, savedId) = (saved.Brand, saved.Last4, saved.Expiry, saved.Id);
            }
            else
            {
                var card = cmd.Card!;
                card.Validate();
                source = new CardRequest { Name = card.CardholderName, Number = card.NormalizedNumber, Expiry = card.Expiry, SecurityCode = card.SecurityCode };
                instrument = card.Fingerprint(_options.ClientSecret!);
                (last4, expiry) = (card.Last4, card.Expiry);
            }

            var body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits = new[]
                {
                    new PurchaseUnitRequest
                    {
                        Amount = new AmountWithBreakdown { CurrencyCode = payment.Currency, Value = PaymentFormat.Amount(payment.Total) },
                        CustomId = $"eshop-order-{orderId}"
                    }
                },
                PaymentSource = new PaymentSource { Card = source }
            };

            // Create (holds nothing yet), then authorize. The request ids carry the order, the instrument and the count of earlier
            // definitive rejections: a double click or a dropped call replays the very same intent, a retry after a decline is a new one.
            var attempt = payment.RejectedPayAttempts;
            string paypalOrderId;
            string? orderStatus;
            CardResponse? cardResponse;
            AuthorizationWithAdditionalData? authorization;
            try
            {
                var created = await WithReplay(() => _paypal.CreateOrderAsync(body, PaymentFormat.RequestId($"eshop-co-{Tag(payment)}-{instrument}-{attempt}"), ct));
                if (created.Status is { } cs && cs == OrderStatus.PayerActionRequired)
                    throw new PaymentException(422, "payer_action_required", "PayPal requires the shopper to approve this payment in a browser, which this API does not support.");

                authorization = FirstAuthorization(created);
                paypalOrderId = created.Id!;
                orderStatus = created.Status?.Value;
                cardResponse = created.PaymentSource?.Card;
                if (authorization is null)
                {
                    var authorized = await WithReplay(() => _paypal.AuthorizeOrderAsync(paypalOrderId, PaymentFormat.RequestId($"eshop-au-{Tag(payment)}-{paypalOrderId}"), ct));
                    authorization = authorized.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
                    orderStatus = authorized.Status?.Value ?? orderStatus;
                    cardResponse = authorized.PaymentSource?.Card ?? cardResponse;
                    if (authorization is null)
                        throw new PaymentException(502, "authorization_missing", "PayPal did not return an authorization for this order.", outcomeUnknown: true);
                }
            }
            catch (PaymentException ex) when (!ex.OutcomeUnknown && ex.StatusCode is >= 400 and < 500)
            {
                payment.RejectedPayAttempts++;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }

            var heldAmount = PaymentFormat.ParseAmount(authorization.Amount?.Value);
            if (authorization.Status is { } status && status == AuthorizationStatus.Denied)
                throw new PaymentException(422, "authorization_denied", "PayPal denied the authorization for this card.");
            if (heldAmount != payment.Total || authorization.Amount?.CurrencyCode != payment.Currency)
            {
                // The hold must equal the order total to the cent; anything else is released and refused.
                _logger.LogError("Authorization amount mismatch for order {OrderId}; releasing hold {AuthorizationId}", orderId, authorization.Id);
                try { await _paypal.VoidAsync(authorization.Id!, PaymentFormat.RequestId($"eshop-vd-{Tag(payment)}-{authorization.Id}"), ct); } catch (PaymentException) { }
                throw new PaymentException(502, "amount_mismatch", "PayPal authorized a different amount than the order total; the hold was released.");
            }

            payment.PayPalOrderId = paypalOrderId;
            payment.PayPalOrderStatus = orderStatus;
            payment.AuthorizationId = authorization.Id;
            payment.AuthorizationStatus = authorization.Status?.Value;
            payment.AuthorizedAmount = heldAmount;
            payment.AuthorizationExpiresAt = PaymentFormat.ParseTime(authorization.ExpirationTime);
            payment.CardBrand = brand ?? cardResponse?.Brand?.Value;
            payment.CardLast4 = cardResponse?.LastDigits ?? last4;
            payment.CardExpiry = cardResponse?.Expiry ?? expiry;
            payment.SavedPaymentMethodId = savedId;
            payment.State = PaymentState.Authorized;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrderId} authorization={AuthorizationId} amount={Amount} {Currency}",
                orderId, paypalOrderId, authorization.Id, heldAmount, payment.Currency);
            return await ViewAsync(orderId, ct);
        }, requestAborted);

    private static AuthorizationWithAdditionalData? FirstAuthorization(PayPalServerSdk.Models.Order o) =>
        o.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();

    // ---------------------------------------------------------------- fulfil (capture)

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken requestAborted) =>
        _converge.Exclusive($"order:{orderId}", async () =>
        {
            using var budget = PaymentBudget.ForWrite();
            var ct = budget.Token;
            var payment = await LoadAsync(orderId, null, ct);

            switch (payment.State)
            {
                case PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded:
                    return await ViewAsync(orderId, ct);   // already fulfilled: the same success
                case PaymentState.Cancelled:
                    throw PaymentException.Conflict("order_cancelled", "This order was cancelled and cannot be fulfilled.");
                case PaymentState.AwaitingPayment:
                    throw PaymentException.Conflict("not_paid", "This order has not been paid (no authorization exists), so it cannot be fulfilled.");
            }

            var captured = await Converge.Once<CapturedPayment>(
                find: c => FindCaptureAsync(payment, c),
                write: async c =>
                {
                    await EnsureAuthorizationLiveAsync(payment, c);
                    return await WithReplay(() => _paypal.CaptureAsync(payment.AuthorizationId!, MoneyOf(payment, payment.Total),
                        PaymentFormat.RequestId($"eshop-cp-{Tag(payment)}"), c));
                }, ct);

            if (captured.Status is { } cst && (cst == CaptureStatus.Declined || cst == CaptureStatus.Failed))
                throw new PaymentException(422, "capture_declined", $"PayPal did not complete the capture (status {cst.Value}).");

            RecordCapture(payment, captured);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} fulfilled: capture={CaptureId} amount={Amount} fee={Fee} net={Net}",
                orderId, payment.CaptureId, payment.CapturedAmount, payment.PayPalFee, payment.NetAmount);
            return await ViewAsync(orderId, ct);
        }, requestAborted);

    private static void RecordCapture(OrderPayment payment, CapturedPayment c)
    {
        payment.CaptureId = c.Id;
        payment.CaptureStatus = c.Status?.Value;
        payment.CapturedAmount = PaymentFormat.ParseAmount(c.Amount?.Value) ?? payment.Total;
        payment.PayPalFee = PaymentFormat.ParseAmount(c.SellerReceivableBreakdown?.PaypalFee?.Value) ?? payment.PayPalFee;
        payment.NetAmount = PaymentFormat.ParseAmount(c.SellerReceivableBreakdown?.NetAmount?.Value) ?? payment.NetAmount;
        payment.CapturedAt ??= DateTimeOffset.UtcNow;
        payment.AuthorizationStatus = "CAPTURED";
        payment.State = PaymentState.Captured;
    }

    /// <summary>The capture PayPal already holds for this order's authorization, if any (so a repeat or a dropped call is the same success).</summary>
    private async Task<CapturedPayment?> FindCaptureAsync(OrderPayment payment, CancellationToken ct)
    {
        if (payment.CaptureId is not null) return await _paypal.GetCaptureAsync(payment.CaptureId, ct);
        if (payment.PayPalOrderId is null) return null;
        var order = await _paypal.GetOrderAsync(payment.PayPalOrderId, ct);
        var capture = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault();
        return capture is null ? null : await _paypal.GetCaptureAsync(capture.Id!, ct);
    }

    /// <summary>
    /// Renews an authorization that is past its honor period or expiry; refuses, in terms an operator can act on,
    /// one that cannot be renewed any more.
    /// </summary>
    private async Task EnsureAuthorizationLiveAsync(OrderPayment payment, CancellationToken ct)
    {
        var auth = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
        var status = auth.Status;
        if (status is not null && (status == AuthorizationStatus.Voided || status == AuthorizationStatus.Denied))
            throw PaymentException.Conflict("authorization_unusable",
                $"The PayPal authorization {payment.AuthorizationId} for order {payment.OrderId} is {status.Value}; it cannot be captured. Cancel the order and ask the shopper to pay again.");

        var now = DateTimeOffset.UtcNow;
        var expires = PaymentFormat.ParseTime(auth.ExpirationTime);
        var created = PaymentFormat.ParseTime(auth.CreateTime);
        var touched = PaymentFormat.ParseTime(auth.UpdateTime) ?? created;
        var originalCreated = payment.CreatedAt;
        var stale = (expires is { } e && e <= now) || (touched is { } t && now - t > HonorPeriod);
        if (!stale) return;

        string NotRenewable(string why) =>
            $"The PayPal authorization {payment.AuthorizationId} for order {payment.OrderId} is stale and could not be renewed ({why}). " +
            "Cancel the order (POST /api/orders/{orderId}/cancel) and ask the shopper to place the payment again.";

        if (now - originalCreated > MaxAuthorizationLife)
            throw PaymentException.Conflict("authorization_not_renewable", NotRenewable("authorizations cannot be renewed after about 29 days"));

        try
        {
            payment.ReauthorizationCount++;
            var renewed = await WithReplay(() => _paypal.ReauthorizeAsync(payment.AuthorizationId!, MoneyOf(payment, payment.Total),
                PaymentFormat.RequestId($"eshop-ra-{Tag(payment)}-{payment.AuthorizationId}-{payment.ReauthorizationCount}"), ct));
            _logger.LogWarning("Order {OrderId}: stale authorization {Old} renewed as {New}", payment.OrderId, payment.AuthorizationId, renewed.Id);
            payment.AuthorizationId = renewed.Id ?? payment.AuthorizationId;
            payment.AuthorizationStatus = renewed.Status?.Value ?? payment.AuthorizationStatus;
            payment.AuthorizationExpiresAt = PaymentFormat.ParseTime(renewed.ExpirationTime) ?? payment.AuthorizationExpiresAt;
            await _db.SaveChangesAsync(ct);
        }
        catch (PaymentException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            payment.ReauthorizationCount--;
            throw PaymentException.Conflict("authorization_not_renewable", NotRenewable(ex.Message) + (ex.DebugId is null ? "" : $" PayPal debug id: {ex.DebugId}."));
        }
    }

    // ---------------------------------------------------------------- cancel (void)

    public Task<OrderView> CancelAsync(int orderId, CancellationToken requestAborted) =>
        _converge.Exclusive($"order:{orderId}", async () =>
        {
            using var budget = PaymentBudget.ForWrite();
            var ct = budget.Token;
            var payment = await LoadAsync(orderId, null, ct);

            switch (payment.State)
            {
                case PaymentState.Cancelled:
                    return await ViewAsync(orderId, ct);
                case PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded:
                    throw PaymentException.Conflict("already_fulfilled", "This order was already fulfilled; refund it instead of cancelling.");
                case PaymentState.Authorized:
                    {
                        var voided = await Converge.Once<PaymentAuthorization>(
                            find: async c =>
                            {
                                var a = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, c);
                                if (a.Status is { } s && s == AuthorizationStatus.Voided) return a;
                                if (a.Status is { } s2 && (s2 == AuthorizationStatus.Captured || s2 == AuthorizationStatus.PartiallyCaptured))
                                    throw PaymentException.Conflict("already_fulfilled", "The funds were already captured; refund the order instead of cancelling.");
                                return null;
                            },
                            write: c => WithReplay(() => _paypal.VoidAsync(payment.AuthorizationId!,
                                PaymentFormat.RequestId($"eshop-vd-{Tag(payment)}-{payment.AuthorizationId}"), c)),
                            ct);
                        payment.AuthorizationStatus = voided.Status?.Value ?? "VOIDED";
                        break;
                    }
            }

            payment.State = PaymentState.Cancelled;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} cancelled; authorization {AuthorizationId} released", orderId, payment.AuthorizationId);
            return await ViewAsync(orderId, ct);
        }, requestAborted);

    // ---------------------------------------------------------------- refunds

    public Task<(OrderView Order, RefundView Refund)> RefundAsync(string buyerId, int orderId, decimal? requestedAmount, string? idempotencyKey, CancellationToken requestAborted)
    {
        var key = idempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 64) throw PaymentException.Invalid("idempotencyKey is required (1-64 characters).");
        if (requestedAmount is { } ra && (ra <= 0 || decimal.Round(ra, 2) != ra)) throw PaymentException.Invalid("amount must be positive with at most two decimals.");

        return _converge.Exclusive($"order:{orderId}", async () =>
        {
            using var budget = PaymentBudget.ForWrite();
            var ct = budget.Token;
            var payment = await LoadAsync(orderId, buyerId, ct);

            var existing = await _db.PaymentRefunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == key, ct);
            if (existing is not null)
            {
                if (requestedAmount is { } want && want != existing.Amount)
                    throw PaymentException.Conflict("idempotency_key_reused", "This idempotency key was already used for a refund of a different amount.");
                return (await ViewAsync(orderId, ct), ToRefundView(existing));   // a repeat: the same refund
            }

            if (payment.State is not (PaymentState.Captured or PaymentState.PartiallyRefunded) || payment.CaptureId is null)
                throw PaymentException.Conflict("not_refundable", payment.State == PaymentState.Refunded
                    ? "This order has already been refunded in full."
                    : "Only a fulfilled (captured) order can be refunded.");

            var captured = payment.CapturedAmount ?? payment.Total;
            var remaining = captured - payment.RefundedTotal;
            var amount = requestedAmount ?? remaining;
            if (amount <= 0 || amount > remaining)
                throw PaymentException.Conflict("refund_exceeds_captured", $"The refund ({PaymentFormat.Amount(amount)}) exceeds what is still refundable ({PaymentFormat.Amount(remaining)} of {PaymentFormat.Amount(captured)} captured).");

            var refund = await WithReplay(() => _paypal.RefundAsync(payment.CaptureId!, MoneyOf(payment, amount), key,
                PaymentFormat.RequestId($"eshop-rf-{Tag(payment)}-{key}"), ct));
            if (refund.Status is { } rs && (rs == RefundStatus.Failed || rs == RefundStatus.Cancelled))
                throw new PaymentException(422, "refund_failed", $"PayPal could not complete the refund (status {rs.Value}).");

            var row = new PaymentRefund
            {
                OrderId = orderId,
                IdempotencyKey = key,
                Amount = PaymentFormat.ParseAmount(refund.Amount?.Value) ?? amount,
                PayPalRefundId = refund.Id,
                Status = refund.Status?.Value
            };
            _db.PaymentRefunds.Add(row);
            payment.RefundedTotal += row.Amount;
            payment.State = payment.RefundedTotal >= captured ? PaymentState.Refunded : PaymentState.PartiallyRefunded;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} refunded {Amount}: refund={RefundId}", orderId, row.Amount, row.PayPalRefundId);
            return (await ViewAsync(orderId, ct), ToRefundView(row));
        }, requestAborted);
    }

    private static RefundView ToRefundView(PaymentRefund r) => new(r.PayPalRefundId, r.IdempotencyKey, r.Status, r.Amount, r.CreatedAt);
}
