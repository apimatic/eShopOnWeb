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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Order placement and the money movement: authorize, capture (fulfil), void (cancel), refund.</summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthorizeAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly SavedCardService _cards;
    private readonly KeyedLock _locks;
    private readonly TimeProvider _clock = TimeProvider.System;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, SavedCardService cards, KeyedLock locks, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _cards = cards;
        _locks = locks;
        _logger = logger;
    }

    private static string LockKey(int orderId) => $"order:{orderId}";
    private static string CustomId(int orderId) => $"eshop-order-{orderId}";

    // ------------------------------------------------------------------ place / read

    public async Task<OrderView> PlaceOrder(string buyerId, PlaceOrderRequestBody body, CancellationToken ct)
    {
        if (body.Items is null || body.Items.Count == 0)
            throw new PaymentException(400, "An order needs at least one item.", "INVALID_ORDER");
        if (body.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "Each quantity must be between 1 and 1000.", "INVALID_ORDER");

        var lines = body.Items.GroupBy(i => i.CatalogItemId).Select(g => (Id: g.Key, Qty: g.Sum(x => x.Quantity))).ToList();
        var ids = lines.Select(l => l.Id).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var missing = ids.Where(id => !catalog.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, $"Catalog item(s) not found: {string.Join(", ", missing)}.", "CATALOG_ITEM_NOT_FOUND");

        var orderItems = lines.Select(l =>
        {
            var item = catalog[l.Id];
            var ordered = new CatalogItemOrdered(item.Id, item.Name, string.IsNullOrWhiteSpace(item.PictureUri) ? "/images/products/none.png" : item.PictureUri);
            return new OrderItem(ordered, item.Price, l.Qty);
        }).ToList();

        var a = body.ShipToAddress;
        var address = new Address(
            Or(a?.Street), Or(a?.City), a?.State ?? string.Empty, Or(a?.Country), Or(a?.ZipCode));
        var order = new Order(buyerId, address, orderItems);
        var total = order.Total();
        if (total <= 0)
            throw new PaymentException(400, "The order total must be greater than zero.", "INVALID_ORDER");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        var payment = new OrderPayment { OrderId = order.Id, Currency = _paypal.Currency, Amount = total, Status = OrderPaymentStatus.AwaitingPayment };
        _db.OrderPayments.Add(payment);
        await _db.SaveChangesAsync(ct);
        return ToView(order, payment);

        static string Or(string? s) => string.IsNullOrWhiteSpace(s) ? "N/A" : s.Trim();
    }

    public async Task<IReadOnlyList<OrderView>> MyOrders(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId))
            .ToDictionaryAsync(p => p.OrderId, ct);
        return orders.Select(o => ToView(o, payments.TryGetValue(o.Id, out var p) ? p : new OrderPayment { OrderId = o.Id, Currency = _paypal.Currency, Amount = o.Total() })).ToList();
    }

    public async Task<OrderView> GetOrder(int orderId, string buyerId, CancellationToken ct)
    {
        var (order, payment) = await Load(orderId, buyerId, ct);
        return ToView(order, payment);
    }

    /// <summary>The order scoped to its owner; a foreign or unknown id is a 404 (existence is not revealed).</summary>
    private async Task<(Order, OrderPayment)> Load(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId && (buyerId == null || o.BuyerId == buyerId), ct);
        if (order is null) throw new PaymentException(404, $"Order {orderId} was not found.", "ORDER_NOT_FOUND");
        var payment = await _db.OrderPayments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment is null)
        {
            payment = new OrderPayment { OrderId = orderId, Currency = _paypal.Currency, Amount = order.Total() };
            _db.OrderPayments.Add(payment);
            await _db.SaveChangesAsync(ct);
        }
        return (order, payment);
    }

    // ------------------------------------------------------------------ pay (authorize)

    public Task<OrderView> Pay(int orderId, string buyerId, PayOrderRequestBody body, CancellationToken ct) =>
        _locks.RunAsync(LockKey(orderId), async () =>
        {
            var (order, payment) = await Load(orderId, buyerId, ct);

            if (payment.Status == OrderPaymentStatus.Authorized)
                return ToView(order, payment);              // double click: the hold already exists
            if (payment.Status != OrderPaymentStatus.AwaitingPayment)
                throw new PaymentException(409, $"Order {orderId} is {payment.Status} and cannot be paid.", "INVALID_ORDER_STATE");

            var hasCard = body.Card is not null;
            var hasSaved = !string.IsNullOrWhiteSpace(body.PaymentMethodId);
            if (hasCard == hasSaved)
                throw new PaymentException(400, "Provide either card details or a paymentMethodId (a saved card), not both and not neither.", "INVALID_PAYMENT_SOURCE");

            CardInput? card = null;
            string? vaultId = null;
            SavedCardInfo? saved = null;
            if (hasSaved)
            {
                saved = await _cards.RequireOwned(buyerId, body.PaymentMethodId!.Trim(), ct);   // 404 for anyone else's card
                vaultId = saved.PaymentMethodId;
            }
            else
            {
                card = CardValidation.ToCardInput(body.Card!);
            }

            var total = order.Total();
            payment.Amount = total;
            payment.Currency = _paypal.Currency;

            try
            {
                var result = await AuthorizeNew(order, payment, card, vaultId, ct);
                payment.CardBrand = result.CardBrand ?? saved?.Brand;
                payment.CardLastDigits = result.CardLastDigits ?? saved?.LastDigits;
                payment.PaidWithSavedCard = hasSaved;
                payment.SavedCardId = vaultId;
            }
            catch (PaymentException ex) when (ex.StatusCode is >= 400 and < 500)
            {
                // A refused attempt: the next one gets fresh PayPal request ids and a fresh PayPal order.
                payment.FailedAttempts++;
                payment.PayPalOrderId = null;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            await _db.SaveChangesAsync(CancellationToken.None);
            return ToView(order, payment);
        }, ct);

    /// <summary>Creates a PayPal order and authorizes it. Fills the authorization fields on the payment (not saved).</summary>
    private async Task<AuthorizeResult> AuthorizeNew(Order order, OrderPayment payment, CardInput? card, string? vaultId, CancellationToken ct)
    {
        var total = order.Total();
        var attempt = payment.FailedAttempts;

        if (payment.PayPalOrderId is null)
        {
            payment.PayPalOrderId = await _paypal.CreateOrder($"create-{payment.RequestKey}-{attempt}", total, CustomId(order.Id), ct);
            await _db.SaveChangesAsync(CancellationToken.None);   // remember it: a repeat reuses this PayPal order
        }

        AuthorizeResult result;
        try
        {
            result = await _paypal.AuthorizeOrder(payment.PayPalOrderId, $"auth-{payment.PayPalOrderId}", card, vaultId, ct);
        }
        catch (PaymentException ex) when (ex.StatusCode is 409 or 422 or 504 && ex.Code != "PAYER_ACTION_REQUIRED")
        {
            // Maybe it already landed (a repeat, a dropped call): PayPal's record decides.
            var held = await _paypal.FindAuthorization(payment.PayPalOrderId, ct);
            if (held is null) throw;
            result = new AuthorizeResult(payment.PayPalOrderId, held, null, null);
        }

        var auth = result.Authorization;
        if (auth.Amount is { } held2 && held2 != total)
            throw new PaymentException(502, $"PayPal held {held2:0.00} but the order total is {total:0.00}.", "AMOUNT_MISMATCH");
        if (auth.Status is "DENIED" or "VOIDED")
            throw new PaymentException(422, $"PayPal declined the authorization ({auth.Status}).", "AUTHORIZATION_" + auth.Status);

        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status;
        payment.AuthorizedAmount = auth.Amount ?? total;
        payment.AuthorizedAt = auth.CreatedAt ?? _clock.GetUtcNow();
        payment.AuthorizationExpiresAt = auth.ExpiresAt;
        payment.Status = OrderPaymentStatus.Authorized;
        return result;
    }

    // ------------------------------------------------------------------ fulfil (capture)

    public Task<OrderView> Fulfil(int orderId, CancellationToken ct) =>
        _locks.RunAsync(LockKey(orderId), async () =>
        {
            var (order, payment) = await Load(orderId, null, ct);

            if (payment.Status is OrderPaymentStatus.Fulfilled or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
                return ToView(order, payment);              // repeat: already fulfilled
            if (payment.Status != OrderPaymentStatus.Authorized || payment.AuthorizationId is null)
                throw new PaymentException(409, $"Order {orderId} is {payment.Status}; only an authorized order can be fulfilled.", "INVALID_ORDER_STATE");

            var total = order.Total();
            var live = await _paypal.GetAuthorization(payment.AuthorizationId, ct);
            if (live.Status == "VOIDED")
                throw new PaymentException(409, "The authorization was voided at PayPal.", "AUTHORIZATION_VOIDED");

            CaptureInfo? capture = null;
            if (live.Status is "CAPTURED" or "PARTIALLY_CAPTURED" && payment.PayPalOrderId is not null)
                capture = await _paypal.FindCapture(payment.PayPalOrderId, ct);   // captured before, e.g. by a dropped call

            if (capture is null)
            {
                var now = _clock.GetUtcNow();
                var stale = (live.ExpiresAt is { } exp && exp <= now) || payment.AuthorizedAt is { } at && at + HonorPeriod <= now;
                if (stale)
                    live = await Renew(order, payment, live, ct);

                try
                {
                    capture = await _paypal.Capture(payment.AuthorizationId, $"cap-{payment.AuthorizationId}", total, ct);
                }
                catch (PaymentException ex) when (!stale && ex.StatusCode is 400 or 409 or 422)
                {
                    // PayPal says it can't capture; most likely the hold went stale in a way the clock didn't show.
                    _logger.LogWarning("Capture refused for order {OrderId} ({Code}); trying to renew the authorization", orderId, ex.Code);
                    await Renew(order, payment, live, ct);
                    capture = await _paypal.Capture(payment.AuthorizationId!, $"cap-{payment.AuthorizationId}", total, ct);
                }
            }

            if (capture.Status is "DECLINED" or "FAILED")
                throw new PaymentException(422, $"PayPal could not capture the payment ({capture.Status}).", "CAPTURE_" + capture.Status);

            payment.CaptureId = capture.Id;
            payment.CaptureStatus = capture.Status;
            payment.CapturedAmount = capture.Amount;
            payment.PayPalFee = capture.Fee;
            payment.NetAmount = capture.Net;
            payment.CapturedAt = _clock.GetUtcNow();
            payment.AuthorizationStatus = "CAPTURED";
            payment.Status = OrderPaymentStatus.Fulfilled;
            await _db.SaveChangesAsync(CancellationToken.None);
            return ToView(order, payment);
        }, ct);

    /// <summary>
    /// Renews a stale hold. 1) reauthorize while PayPal still allows it; 2) otherwise, for an order paid with a
    /// saved card, authorize afresh; 3) otherwise say so in terms an operator can act on.
    /// </summary>
    private async Task<AuthorizationInfo> Renew(Order order, OrderPayment payment, AuthorizationInfo live, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var total = order.Total();
        var originalAge = payment.AuthorizedAt is { } at ? now - at : TimeSpan.Zero;
        string? reason = null;

        var expired = live.ExpiresAt is { } exp && exp <= now;
        if (!expired && (live.CreatedAt is null || now - live.CreatedAt.Value < MaxReauthorizeAge) && payment.AuthorizationId is not null)
        {
            try
            {
                var re = await _paypal.Reauthorize(payment.AuthorizationId,
                    $"reauth-{payment.AuthorizationId}-{live.ExpiresAt?.ToUnixTimeSeconds() ?? 0}", total, ct);
                payment.AuthorizationId = re.Id;
                payment.AuthorizationStatus = re.Status;
                payment.AuthorizedAt = now;
                payment.AuthorizationExpiresAt = re.ExpiresAt ?? payment.AuthorizationExpiresAt;
                await _db.SaveChangesAsync(CancellationToken.None);
                return re;
            }
            catch (PaymentException ex) when (ex.StatusCode is >= 400 and < 500)
            {
                reason = $"PayPal refused to reauthorize ({ex.Code ?? ex.Message}; debug id {ex.DebugId ?? "n/a"})";
                _logger.LogWarning("Reauthorize refused for order {OrderId}: {Reason}", order.Id, reason);
            }
        }
        else
        {
            reason = expired ? "the authorization has expired" : "the authorization is older than PayPal's 29 day reauthorization window";
        }

        // Fresh authorization — only possible when no card details are needed (a saved card).
        if (payment.PaidWithSavedCard && payment.SavedCardId is not null)
        {
            var buyer = order.BuyerId;
            SavedCardInfo? card = null;
            try { card = await _cards.RequireOwned(buyer, payment.SavedCardId, ct); }
            catch (PaymentException ex) when (ex.StatusCode == 404) { reason += "; the saved card was removed"; }
            if (card is not null)
            {
                payment.FailedAttempts++;
                payment.PayPalOrderId = null;
                try
                {
                    await AuthorizeNew(order, payment, null, card.PaymentMethodId, ct);
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return new AuthorizationInfo(payment.AuthorizationId!, payment.AuthorizationStatus ?? "CREATED", payment.AuthorizedAmount, payment.AuthorizedAt, payment.AuthorizationExpiresAt);
                }
                catch (PaymentException ex) when (ex.StatusCode is >= 400 and < 500)
                {
                    reason += $"; a new authorization on the saved card was declined ({ex.Code ?? ex.Message})";
                    payment.PayPalOrderId = null;
                }
            }
        }

        // Not renewable: put the order back to awaiting payment so the shopper can pay again.
        payment.Status = OrderPaymentStatus.AwaitingPayment;
        payment.AuthorizationStatus = "EXPIRED";
        payment.AuthorizationId = null;
        payment.AuthorizedAmount = null;
        payment.AuthorizedAt = null;
        payment.AuthorizationExpiresAt = null;
        payment.PayPalOrderId = null;
        payment.FailedAttempts++;
        await _db.SaveChangesAsync(CancellationToken.None);
        throw new PaymentException(409,
            $"Order {order.Id} cannot be fulfilled: {reason}, and it cannot be renewed (the card is not saved, so it cannot be charged again). " +
            "The order was returned to AwaitingPayment: ask the shopper to pay it again with POST /api/orders/{orderId}/pay, then fulfil it.",
            "AUTHORIZATION_NOT_RENEWABLE");
    }

    // ------------------------------------------------------------------ cancel (void)

    public Task<OrderView> Cancel(int orderId, CancellationToken ct) =>
        _locks.RunAsync(LockKey(orderId), async () =>
        {
            var (order, payment) = await Load(orderId, null, ct);

            if (payment.Status == OrderPaymentStatus.Cancelled) return ToView(order, payment);   // repeat
            if (payment.Status == OrderPaymentStatus.AwaitingPayment)
            {
                payment.Status = OrderPaymentStatus.Cancelled;
                payment.VoidedAt = _clock.GetUtcNow();
                await _db.SaveChangesAsync(CancellationToken.None);
                return ToView(order, payment);
            }
            if (payment.Status != OrderPaymentStatus.Authorized || payment.AuthorizationId is null)
                throw new PaymentException(409, $"Order {orderId} is {payment.Status}; it was already fulfilled, use a refund instead.", "INVALID_ORDER_STATE");

            var live = await _paypal.GetAuthorization(payment.AuthorizationId, ct);
            var now = _clock.GetUtcNow();
            if (live.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                throw new PaymentException(409, "The authorization was already captured at PayPal; use a refund instead.", "ALREADY_CAPTURED");

            if (live.Status != "VOIDED" && !(live.ExpiresAt is { } exp && exp <= now))
            {
                try
                {
                    live = await _paypal.Void(payment.AuthorizationId, $"void-{payment.AuthorizationId}", ct);
                }
                catch (PaymentException ex) when (ex.StatusCode is >= 400 and < 500)
                {
                    live = await _paypal.GetAuthorization(payment.AuthorizationId, ct);   // did it land after all?
                    if (live.Status != "VOIDED") throw;
                }
            }

            payment.AuthorizationStatus = live.Status == "VOIDED" ? "VOIDED" : "EXPIRED";
            payment.Status = OrderPaymentStatus.Cancelled;
            payment.VoidedAt = now;
            await _db.SaveChangesAsync(CancellationToken.None);
            return ToView(order, payment);
        }, ct);

    // ------------------------------------------------------------------ refunds

    public Task<(OrderView Order, RefundView Refund)> Refund(int orderId, string buyerId, RefundRequestBody body, CancellationToken ct) =>
        _locks.RunAsync(LockKey(orderId), async () =>
        {
            if (string.IsNullOrWhiteSpace(body.IdempotencyKey) || body.IdempotencyKey.Length > 100)
                throw new PaymentException(400, "idempotencyKey is required (at most 100 characters).", "INVALID_REFUND");
            if (body.Amount is { } a0 && (a0 <= 0 || decimal.Round(a0, 2) != a0))
                throw new PaymentException(400, "amount must be positive with at most two decimals.", "INVALID_REFUND");

            var key = body.IdempotencyKey.Trim();
            var (order, payment) = await Load(orderId, buyerId, ct);

            var existing = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
            if (existing is not null)
            {
                if (body.Amount is { } same && same != existing.Amount)
                    throw new PaymentException(409, "That idempotencyKey was already used for a refund of a different amount.", "IDEMPOTENCY_KEY_REUSED");
                return (ToView(order, payment), ToRefundView(existing));
            }

            if (payment.CaptureId is null || payment.Status is not (OrderPaymentStatus.Fulfilled or OrderPaymentStatus.PartiallyRefunded))
                throw new PaymentException(409, $"Order {orderId} is {payment.Status}; only a fulfilled order with money captured can be refunded.", "INVALID_ORDER_STATE");

            var refundable = (payment.CapturedAmount ?? 0m) - payment.RefundedAmount();
            var amount = body.Amount ?? refundable;
            if (amount <= 0)
                throw new PaymentException(409, "Nothing is left to refund on this order.", "NOTHING_TO_REFUND");
            if (amount > refundable)
                throw new PaymentException(422, $"Cannot refund {amount:0.00}: only {refundable:0.00} of the captured {payment.CapturedAmount:0.00} is still refundable.", "REFUND_EXCEEDS_CAPTURE");

            var requestId = "rf-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{payment.RequestKey}|{key}"))).ToLowerInvariant()[..40];
            var info = await _paypal.Refund(payment.CaptureId, requestId, amount, ct);

            var row = new OrderRefund
            {
                OrderPaymentId = payment.Id,
                IdempotencyKey = key,
                PayPalRefundId = info.Id,
                Status = info.Status,
                Amount = info.Amount,
                CreatedAt = _clock.GetUtcNow()
            };
            payment.Refunds.Add(row);
            payment.Status = payment.RefundedAmount() >= (payment.CapturedAmount ?? 0m) ? OrderPaymentStatus.Refunded : OrderPaymentStatus.PartiallyRefunded;
            await _db.SaveChangesAsync(CancellationToken.None);
            return (ToView(order, payment), ToRefundView(row));
        }, ct);

    // ------------------------------------------------------------------ views

    private static RefundView ToRefundView(OrderRefund r) => new(r.PayPalRefundId, r.Status, r.Amount, r.CreatedAt, r.IdempotencyKey);

    private OrderView ToView(Order order, OrderPayment p)
    {
        var refundable = p.CaptureId is null ? 0m : Math.Max(0m, (p.CapturedAmount ?? 0m) - p.RefundedAmount());
        var payment = new PaymentView(p.Status.ToString(), p.Currency, p.Amount, p.CardBrand, p.CardLastDigits, p.PaidWithSavedCard,
            p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount, p.AuthorizationExpiresAt,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.CapturedAt,
            p.RefundedAmount(), refundable, p.Refunds.OrderBy(r => r.Id).Select(ToRefundView).ToList());
        return new OrderView(order.Id, order.BuyerId, order.OrderDate, order.Total(), p.Currency, p.Status.ToString(),
            order.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            payment);
    }
}

public static class CardValidation
{
    public static CardInput ToCardInput(CardRequestBody c)
    {
        var number = new string((c.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length is < 13 or > 19)
            throw new PaymentException(400, "card.number must have 13 to 19 digits.", "INVALID_CARD");
        var cvc = (c.SecurityCode ?? string.Empty).Trim();
        if (cvc.Length is < 3 or > 4 || !cvc.All(char.IsDigit))
            throw new PaymentException(400, "card.securityCode must have 3 or 4 digits.", "INVALID_CARD");
        return new CardInput
        {
            Name = c.Name,
            Number = number,
            Expiry = NormalizeExpiry(c.Expiry),
            SecurityCode = cvc,
            BillingAddress = c.BillingAddress
        };
    }

    public static string NormalizeExpiry(string? expiry)
    {
        var e = (expiry ?? string.Empty).Trim();
        int year, month;
        try
        {
            if (e.Contains('/'))
            {
                var parts = e.Split('/');
                month = int.Parse(parts[0], CultureInfo.InvariantCulture);
                year = int.Parse(parts[1], CultureInfo.InvariantCulture);
                if (year < 100) year += 2000;
            }
            else
            {
                var parts = e.Split('-');
                year = int.Parse(parts[0], CultureInfo.InvariantCulture);
                month = int.Parse(parts[1], CultureInfo.InvariantCulture);
            }
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException)
        {
            throw new PaymentException(400, "card.expiry must be YYYY-MM, MM/YY or MM/YYYY.", "INVALID_CARD");
        }
        if (month is < 1 or > 12 || year is < 2000 or > 2100)
            throw new PaymentException(400, "card.expiry is not a valid month/year.", "INVALID_CARD");
        return $"{year:0000}-{month:00}";
    }
}
