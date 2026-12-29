using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Order placement and the authorize -> capture / void -> refund lifecycle.</summary>
public class OrderPaymentService
{
    private static readonly TimeSpan AuthorizationHonorPeriod = TimeSpan.FromDays(3);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PaymentMethodService _methods;
    private readonly IUriComposer _uriComposer;
    private readonly KeyedLock _locks;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, PayPalGateway paypal, PaymentMethodService methods,
        IUriComposer uriComposer, KeyedLock locks, ILogger<OrderPaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _methods = methods;
        _uriComposer = uriComposer;
        _locks = locks;
        _logger = logger;
    }

    // ------------------------------------------------------------------ place / read

    public async Task<OrderView> PlaceOrderAsync(string buyer, PlaceOrderRequest request, CancellationToken ct)
    {
        if (request.Items is not { Count: > 0 }) throw new PaymentException(400, "An order needs at least one item.");
        if (request.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000)) throw new PaymentException(400, "Quantities must be between 1 and 1000.");

        var wanted = request.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var catalog = await _db.CatalogItems.Where(c => wanted.Keys.Contains(c.Id)).ToListAsync(ct);
        var missing = wanted.Keys.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0) throw new PaymentException(400, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(c.PictureUri)), c.Price, wanted[c.Id])).ToList();

        var a = request.ShipToAddress;
        var address = new Address(
            a?.Street ?? "Not provided", a?.City ?? "Not provided", a?.State ?? "", a?.Country ?? "Not provided", a?.ZipCode ?? "00000");
        var order = new Order(buyer, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} placed.", order.Id);
        return ToView(order, null);
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyer, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyer).OrderBy(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => ToView(o, payments.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    private async Task<(Order Order, Payment? Payment)> LoadAsync(int orderId, string? owner, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Another shopper's order is indistinguishable from a missing one.
        if (order is null || (owner is not null && order.BuyerId != owner)) throw new PaymentException(404, $"Order {orderId} was not found.");
        var payment = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        return (order, payment);
    }

    // ------------------------------------------------------------------ pay (authorize)

    public async Task<OrderView> PayAsync(string owner, int orderId, PayOrderRequest request, CancellationToken ct)
    {
        var hasCard = request.Card is not null;
        var hasSaved = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
        if (hasCard == hasSaved) throw new PaymentException(400, "Provide either card details or a paymentMethodId, not both and not neither.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}", CancellationToken.None);
        var (order, payment) = await LoadAsync(orderId, owner, ct);

        // A repeat (double click, retry) of a payment that already holds funds is the same success.
        if (payment?.AuthorizationId is not null && order.Status != OrderStatus.AwaitingPayment)
            return ToView(order, payment);
        if (order.Status != OrderStatus.AwaitingPayment)
            throw new PaymentException(409, $"Order {orderId} is {order.Status} and can no longer be paid.");

        CardInput? card = null;
        SavedPaymentMethod? saved = null;
        if (hasCard) card = PaymentMethodService.ValidateOneOff(request.Card!);
        else
        {
            saved = await _methods.FindOwnedAsync(owner, request.PaymentMethodId!, ct)
                ?? throw new PaymentException(404, "Saved card not found.");
        }

        var total = _paypal.Round(order.Total());
        if (total <= 0) throw new PaymentException(422, "Order total must be positive.");

        if (payment is null)
        {
            payment = new Payment { OrderId = order.Id, Currency = _paypal.Currency, Amount = total };
            _db.Payments.Add(payment);
        }
        else if (payment.Amount != total)
        {
            payment.Amount = total;
            payment.PayPalOrderId = null;
        }

        if (payment.PayPalOrderId is null)
        {
            payment.PayPalOrderId = await _paypal.CreateOrderAsync($"eshop-order-{payment.RequestKey}-a{payment.Attempt}", order.Id, total, CancellationToken.None);
            await _db.SaveChangesAsync(CancellationToken.None);
        }

        AuthorizeResult? result = null;
        try
        {
            result = await _paypal.AuthorizeAsync($"eshop-auth-{payment.PayPalOrderId}", payment.PayPalOrderId, card, saved?.VaultTokenId, CancellationToken.None);
        }
        catch (PaymentException ex) when (ex.Status is 502 or 504)
        {
            // Unknown outcome: PayPal may hold the funds already. Its own record settles it.
            var snap = await TryGetOrderAsync(payment.PayPalOrderId);
            var auth = snap?.Authorizations.FirstOrDefault();
            if (auth is null) throw;
            result = new AuthorizeResult(snap!.Status, auth, null, null, false);
        }
        catch (PaymentException ex) when (ex.Status is >= 400 and < 500)
        {
            // A definitive decline: the next attempt gets a fresh PayPal order and request ids.
            payment.Attempt++;
            payment.PayPalOrderId = null;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentException(ex.Status == 422 ? 402 : ex.Status, "Payment was not authorized. " + ex.Message, ex.DebugId, ex);
        }

        if (result.PayerActionRequired)
        {
            payment.Attempt++;
            payment.PayPalOrderId = null;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentException(409,
                "PayPal requires the shopper to approve this payment in a browser (payer action required). That flow is not supported; use a different card.");
        }

        var authorization = result.Authorization;
        if (authorization is null || authorization.Status.Equals("DENIED", StringComparison.OrdinalIgnoreCase) || authorization.Status.Equals("VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            payment.Attempt++;
            payment.PayPalOrderId = null;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentException(402, "Payment was not authorized (declined by PayPal or the issuer).");
        }

        // The hold must equal the order total to the cent; anything else is released.
        if (authorization.Amount is { } held && _paypal.Round(held) != total)
        {
            _logger.LogError("Order {OrderId}: PayPal authorized {Held} but the total is {Total}; voiding.", order.Id, held, total);
            await _paypal.VoidAsync($"eshop-void-{authorization.Id}", authorization.Id, CancellationToken.None);
            payment.Attempt++;
            payment.PayPalOrderId = null;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentException(502, "PayPal authorized an amount different from the order total; the hold was released.");
        }

        payment.AuthorizationId = authorization.Id;
        payment.AuthorizationStatus = authorization.Status;
        payment.AuthorizedAmount = authorization.Amount ?? total;
        payment.AuthorizedAt = authorization.CreatedAt ?? DateTimeOffset.UtcNow;
        payment.AuthorizationExpiresAt = authorization.ExpiresAt;
        payment.PayPalOrderStatus = result.PayPalOrderStatus;
        payment.CardBrand = result.Brand ?? saved?.Brand;
        payment.CardLast4 = result.Last4 ?? saved?.Last4;
        payment.SavedPaymentMethodId = saved?.Id;
        order.SetStatus(OrderStatus.Authorized);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId}.",
            order.Id, payment.PayPalOrderId, payment.AuthorizationId);
        return ToView(order, payment);
    }

    // ------------------------------------------------------------------ fulfil (capture)

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", CancellationToken.None);
        var (order, payment) = await LoadAsync(orderId, null, ct);

        if (payment?.CaptureId is not null && order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            return ToView(order, payment); // repeat of a completed fulfilment
        if (order.Status == OrderStatus.Cancelled) throw new PaymentException(409, $"Order {orderId} was cancelled.");
        if (payment?.AuthorizationId is null || order.Status != OrderStatus.Authorized)
            throw new PaymentException(409, $"Order {orderId} is {order.Status}; only an authorized order can be fulfilled.");

        var total = _paypal.Round(order.Total());
        CaptureInfo? capture = null;

        // 1. Where does the hold stand? (Also recovers a capture whose answer was lost.)
        var auth = await _paypal.GetAuthorizationAsync(payment.AuthorizationId, CancellationToken.None);
        if (auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
        {
            var snap = await _paypal.GetOrderAsync(payment.PayPalOrderId!, CancellationToken.None);
            capture = snap.Captures.FirstOrDefault(c => c.Status != "DECLINED" && c.Status != "FAILED");
            if (capture is null) throw new PaymentException(502, "PayPal reports the authorization as captured but returned no capture.");
        }
        else if (auth.Status == "VOIDED" || auth.Status == "DENIED")
        {
            throw new PaymentException(409, $"The authorization {auth.Id} for order {orderId} is {auth.Status} and cannot be captured. Ask the shopper to pay again.");
        }
        else
        {
            // 2. Stale after the honor period? Renew before capturing.
            var issuedAt = payment.AuthorizedAt ?? auth.CreatedAt ?? DateTimeOffset.UtcNow;
            var expired = auth.ExpiresAt is { } exp && exp < DateTimeOffset.UtcNow;
            if (expired || DateTimeOffset.UtcNow - issuedAt > AuthorizationHonorPeriod)
                auth = await RenewAsync(order, payment, auth);

            // 3. Capture the full order total.
            try
            {
                capture = await CaptureWithRecoveryAsync(order, payment, auth, total);
            }
            catch (PaymentException ex) when (ex.Status is 400 or 409 or 422 && !expired)
            {
                // PayPal refused: the hold may have lapsed without our clock noticing. Renew once and retry.
                _logger.LogWarning("Order {OrderId}: capture refused ({Message}); renewing the authorization once.", order.Id, ex.Message);
                auth = await RenewAsync(order, payment, auth);
                capture = await CaptureWithRecoveryAsync(order, payment, auth, total);
            }
        }

        // 4. Record what PayPal reported (never computed locally).
        if (capture.Fee is null || capture.Net is null)
        {
            try { capture = await _paypal.GetCaptureAsync(capture.Id, CancellationToken.None); }
            catch (PaymentException ex) { _logger.LogWarning(ex, "Could not read capture {CaptureId} for fee/net.", capture.Id); }
        }
        payment.CaptureId = capture.Id;
        payment.CaptureStatus = capture.Status;
        payment.CapturedAmount = capture.Gross ?? total;
        payment.PayPalFee = capture.Fee;
        payment.NetAmount = capture.Net;
        payment.CapturedAt = DateTimeOffset.UtcNow;
        payment.AuthorizationStatus = "CAPTURED";
        order.SetStatus(OrderStatus.Fulfilled);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} {Status}.", order.Id, capture.Id, capture.Status);
        return ToView(order, payment);
    }

    private async Task<AuthorizationInfo> RenewAsync(Order order, Payment payment, AuthorizationInfo current)
    {
        try
        {
            var renewed = await _paypal.ReauthorizeAsync($"eshop-reauth-{current.Id}", current.Id, CancellationToken.None);
            payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizedAt = DateTimeOffset.UtcNow;
            payment.AuthorizationExpiresAt = renewed.ExpiresAt;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId}: authorization renewed ({Old} -> {New}).", order.Id, current.Id, renewed.Id);
            return renewed with { Amount = renewed.Amount ?? current.Amount };
        }
        catch (PaymentException ex)
        {
            var age = DateTimeOffset.UtcNow - (payment.AuthorizedAt ?? current.CreatedAt ?? DateTimeOffset.UtcNow);
            throw new PaymentException(409,
                $"The payment authorization {current.Id} for order {order.Id} is {(int)age.TotalDays} day(s) old, has gone stale and could not be renewed " +
                $"(PayPal can only renew an authorization up to about 29 days after it was created). Cancel the order, or ask the shopper to pay again. " +
                $"PayPal said: {ex.Message}", ex.DebugId, ex);
        }
    }

    private async Task<CaptureInfo> CaptureWithRecoveryAsync(Order order, Payment payment, AuthorizationInfo auth, decimal total)
    {
        try
        {
            return await _paypal.CaptureAsync($"eshop-cap-{auth.Id}", auth.Id, total, null, CancellationToken.None);
        }
        catch (PaymentException ex) when (ex.Status is 502 or 504)
        {
            // Unknown outcome: did the capture land? PayPal's record decides.
            var snap = await TryGetOrderAsync(payment.PayPalOrderId!);
            var landed = snap?.Captures.FirstOrDefault(c => c.Status != "DECLINED" && c.Status != "FAILED");
            if (landed is not null) return landed;
            throw;
        }
    }

    // ------------------------------------------------------------------ cancel (void)

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", CancellationToken.None);
        var (order, payment) = await LoadAsync(orderId, null, ct);

        if (order.Status == OrderStatus.Cancelled) return ToView(order, payment);
        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            throw new PaymentException(409, $"Order {orderId} is already fulfilled; use a refund instead of cancelling.");

        if (payment?.AuthorizationId is not null)
        {
            var authId = payment.AuthorizationId;
            try
            {
                await _paypal.VoidAsync($"eshop-void-{authId}", authId, CancellationToken.None);
            }
            catch (PaymentException ex)
            {
                // Already voided (a repeat) is the outcome we want; anything else stands.
                var state = await TryGetAuthorizationAsync(authId);
                if (state?.Status != "VOIDED") throw new PaymentException(ex.Status, $"Could not release the held funds: {ex.Message}", ex.DebugId, ex);
            }
            var check = await TryGetAuthorizationAsync(authId);
            if (check is not null && check.Status != "VOIDED")
                throw new PaymentException(502, $"PayPal still reports authorization {authId} as {check.Status}; the hold was not released.");
            payment.AuthorizationStatus = "VOIDED";
        }
        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} cancelled.", order.Id);
        return ToView(order, payment);
    }

    // ------------------------------------------------------------------ refunds

    public async Task<RefundResult> RefundAsync(string owner, int orderId, RefundOrderRequest request, string? headerKey, CancellationToken ct)
    {
        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? headerKey : request.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(key)) throw new PaymentException(400, "An idempotency key is required (body 'idempotencyKey' or an Idempotency-Key header).");
        if (key.Length > 200) throw new PaymentException(400, "The idempotency key is too long (max 200 characters).");
        if (request.Amount is { } a && (a <= 0 || _paypal.Round(a) != a)) throw new PaymentException(400, "Refund amount must be positive with no more precision than the currency allows.");

        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()[..32];

        using var _ = await _locks.AcquireAsync($"order:{orderId}", CancellationToken.None);
        var (order, payment) = await LoadAsync(orderId, owner, ct);
        if (payment?.CaptureId is null || payment.CapturedAmount is null)
            throw new PaymentException(409, $"Order {orderId} has no captured payment to refund.");

        var refunded = Refunded(payment);
        var captured = payment.CapturedAmount.Value;

        // Same key again: the same refund, never a second one.
        var prior = payment.Refunds.FirstOrDefault(r => r.CallerKeyHash == keyHash);
        if (prior is not null)
        {
            if (request.Amount is { } pa && pa != prior.Amount)
                throw new PaymentException(409, "This idempotency key was already used for a refund of a different amount.");
            return new RefundResult(prior.PayPalRefundId!, prior.Status, prior.Amount, captured - refunded, order.Status.ToString());
        }

        if (order.Status is not (OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded))
            throw new PaymentException(409, $"Order {orderId} is {order.Status}; only a fulfilled order can be refunded.");
        var remaining = captured - refunded;
        var amount = request.Amount ?? remaining;
        if (remaining <= 0) throw new PaymentException(422, "The captured payment is already fully refunded.");
        if (amount > remaining) throw new PaymentException(422, $"Refund of {amount} exceeds the {remaining} still refundable.");

        RefundInfo info;
        var requestId = $"eshop-refund-{payment.CaptureId}-{keyHash}";
        try
        {
            info = await _paypal.RefundAsync(requestId, payment.CaptureId, amount, keyHash, request.Note, CancellationToken.None);
        }
        catch (PaymentException ex) when (ex.Status is 502 or 504)
        {
            var snap = await TryGetOrderAsync(payment.PayPalOrderId!);
            var landed = snap?.Refunds.FirstOrDefault(r => r.CustomId == keyHash);
            if (landed is null) throw;
            info = landed;
        }

        var row = new PaymentRefund
        {
            PaymentId = payment.Id,
            OrderId = order.Id,
            CallerKeyHash = keyHash,
            PayPalRefundId = info.Id,
            Status = info.Status,
            Amount = info.Amount ?? amount,
            Note = request.Note?.Length > 255 ? request.Note[..255] : request.Note,
        };
        payment.Refunds.Add(row);
        refunded += row.Amount;
        order.SetStatus(refunded >= captured ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        payment.CaptureStatus = refunded >= captured ? "REFUNDED" : "PARTIALLY_REFUNDED";
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId}: refund {RefundId} of {Amount} ({Status}).", order.Id, info.Id, row.Amount, info.Status);
        return new RefundResult(info.Id, info.Status, row.Amount, captured - refunded, order.Status.ToString());
    }

    private static decimal Refunded(Payment p) =>
        p.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);

    // ------------------------------------------------------------------ helpers

    private async Task<PayPalOrderSnapshot?> TryGetOrderAsync(string paypalOrderId)
    {
        try { return await _paypal.GetOrderAsync(paypalOrderId, CancellationToken.None); }
        catch (PaymentException ex) { _logger.LogWarning(ex, "Could not read PayPal order {PayPalOrderId}.", paypalOrderId); return null; }
    }

    private async Task<AuthorizationInfo?> TryGetAuthorizationAsync(string authorizationId)
    {
        try { return await _paypal.GetAuthorizationAsync(authorizationId, CancellationToken.None); }
        catch (PaymentException ex) { _logger.LogWarning(ex, "Could not read authorization {AuthorizationId}.", authorizationId); return null; }
    }

    public OrderView ToView(Order o, Payment? p)
    {
        var items = o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList();
        PaymentView? pv = null;
        if (p is not null)
        {
            var state = o.Status.ToString();
            pv = new PaymentView(state, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount,
                p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
                p.CardBrand, p.CardLast4, Refunded(p),
                p.Refunds.OrderBy(r => r.CreatedAt).Select(r => new RefundView(r.PayPalRefundId ?? "", r.Status, r.Amount, r.CreatedAt)).ToList());
        }
        return new OrderView(o.Id, o.Status.ToString(), _paypal.Round(o.Total()), _paypal.Currency, o.OrderDate, items, pv);
    }
}
