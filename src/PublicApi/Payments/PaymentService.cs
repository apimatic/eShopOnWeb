using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PlaceOrderLine(int CatalogItemId, int Quantity);
public record PayInput(CardDetails? Card, string? PaymentMethodId);

/// <summary>
/// Order placement and the money movement around it: authorize -> capture (fulfil) / void (cancel) -> refund.
/// Every operation on one order runs under that order's lock and reads the order's stored PayPal ids first, so a
/// repeat (double click, client retry, dropped connection) converges on what PayPal already holds.
/// </summary>
public class PaymentService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, IUriComposer uriComposer, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _locks = locks;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    private static string Lock(int orderId) => $"order:{orderId}";

    // PayPal keeps request ids and invoice ids per merchant account, so they must stay unique even when order ids are reused (fresh database).
    private static string Ref(Order o) => $"{o.Id}-{o.OrderDate.UtcTicks:x}";
    private static string Invoice(Order o) => $"eshop-{Ref(o)}";

    // ---- place order --------------------------------------------------------------------------------------

    public async Task<OrderView> PlaceOrderAsync(string buyerId, IReadOnlyList<PlaceOrderLine> lines, Address? shipTo)
    {
        if (lines is null || lines.Count == 0) throw PaymentException.Invalid("An order needs at least one item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000)) throw PaymentException.Invalid("Quantities must be between 1 and 1000.");

        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new PlaceOrderLine(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = merged.Select(l => l.CatalogItemId).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id);
        var unknown = ids.Where(i => !catalog.ContainsKey(i)).ToList();
        if (unknown.Count > 0) throw new PaymentException(404, "catalog_item_not_found", $"Catalog item(s) not found: {string.Join(", ", unknown)}.");

        var items = merged.Select(l =>
        {
            var c = catalog[l.CatalogItemId];
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(c.PictureUri ?? "none")), c.Price, l.Quantity);
        }).ToList();

        var order = new Order(buyerId, shipTo ?? new Address("Not provided", "Not provided", "", "Not provided", "00000"), items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} placed ({Lines} lines)", order.Id, items.Count);
        return PaymentViews.ToView(order, [], _paypal.Currency);
    }

    // ---- reads --------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Include(o => o.Payment)
            .Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync();
        var ids = orders.Select(o => o.Id).ToList();
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync();
        return orders.Select(o => PaymentViews.ToView(o, refunds, _paypal.Currency)).ToList();
    }

    private async Task<Order> LoadAsync(int orderId, string? ownerId)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).Include(o => o.Payment)
            .FirstOrDefaultAsync(o => o.Id == orderId);
        // Someone else's order is indistinguishable from a missing one.
        if (order is null || (ownerId is not null && order.BuyerId != ownerId)) throw PaymentException.NotFound("Order");
        return order;
    }

    private async Task<OrderView> ViewAsync(Order order)
    {
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => r.OrderId == order.Id).ToListAsync();
        return PaymentViews.ToView(order, refunds, _paypal.Currency);
    }

    // ---- pay (authorize) ----------------------------------------------------------------------------------

    public async Task<OrderView> PayAsync(string buyerId, int orderId, PayInput input)
    {
        if ((input.Card is null) == (input.PaymentMethodId is null))
            throw PaymentException.Invalid("Provide either card details or a paymentMethodId, not both and not neither.");

        using var _ = await _locks.AcquireAsync(Lock(orderId));
        var order = await LoadAsync(orderId, buyerId);
        var payment = order.Payment;

        if (payment?.AuthorizationId is not null) return await ViewAsync(order);   // done before: that is the success
        if (order.Status != OrderStatus.AwaitingPayment)
            throw PaymentException.Conflict("order_not_payable", $"Order is {order.Status} and cannot be paid.");

        string? vaultId = null;
        if (input.PaymentMethodId is not null)
        {
            // The saved card must be one of THIS shopper's, still active.
            var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s =>
                s.OwnerId == buyerId && s.PayPalTokenId == input.PaymentMethodId && s.DeletedAt == null);
            if (saved is null) throw PaymentException.NotFound("Saved payment method");
            vaultId = saved.PayPalTokenId;
        }

        var total = order.PayableTotal();
        if (total <= 0) throw PaymentException.Invalid("Order total must be greater than zero.");

        if (payment is null)
        {
            payment = new OrderPayment { Currency = _paypal.Currency, Amount = total };
            order.Payment = payment;
            await _db.SaveChangesAsync();
        }

        var attempt = payment.AuthorizeAttempts;
        if (payment.PayPalOrderId is null)
        {
            var created = await _paypal.CreateOrderAsync($"eshop-order-{Ref(order)}-create-{attempt}", Invoice(order), orderId.ToString(), total);
            payment.PayPalOrderId = created.Id;
            payment.PayPalOrderStatus = created.Status;
            await _db.SaveChangesAsync();
        }

        AuthorizationInfo result;
        try
        {
            result = await _paypal.AuthorizeOrderAsync(payment.PayPalOrderId, $"eshop-order-{Ref(order)}-authorize-{attempt}", input.Card, vaultId);
        }
        catch (PayPalException ex)
        {
            // Unknown outcome or "already authorized": what PayPal holds is the answer.
            var adopted = await TryAdoptAuthorizationAsync(payment);
            if (adopted is null)
            {
                if (!ex.OutcomeUnknown)
                {
                    // Definitive refusal (e.g. declined card): the next attempt starts a fresh PayPal order and fresh request ids.
                    payment.AuthorizeAttempts++;
                    payment.PayPalOrderId = null;
                    await _db.SaveChangesAsync();
                }
                throw;
            }
            result = adopted;
        }

        if (result.PayerActionRequired)
        {
            payment.AuthorizeAttempts++;
            payment.PayPalOrderId = null;
            await _db.SaveChangesAsync();
            _logger.LogError("Order {OrderId}: PayPal demands shopper approval (PAYER_ACTION_REQUIRED); not supported", orderId);
            throw PaymentException.Conflict("payer_action_required",
                "PayPal requires the shopper to approve this payment in a browser (3-D Secure / payer action). That flow is not supported; no hold was placed.");
        }
        if (result.AuthorizationId is null)
            throw new PaymentException(502, "authorization_missing", $"PayPal did not return an authorization (order status {result.OrderStatus}, {result.AuthorizationStatus}).");

        // The hold must equal the order total to the cent.
        if (result.Amount != total || !string.Equals(result.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("Order {OrderId}: PayPal held {Held} {HeldCur} but the order total is {Total} {Cur}; releasing the hold",
                orderId, result.Amount, result.Currency, total, payment.Currency);
            try { await _paypal.VoidAsync(result.AuthorizationId, $"eshop-order-{Ref(order)}-void-mismatch"); } catch (PayPalException) { }
            throw new PaymentException(502, "amount_mismatch", "PayPal's authorized amount did not match the order total; the hold was released.");
        }

        ApplyAuthorization(payment, result);
        payment.CardBrand = result.CardBrand ?? payment.CardBrand;
        payment.CardLast4 = result.CardLast4 ?? payment.CardLast4;
        if (vaultId is not null && payment.CardLast4 is null)
        {
            var saved = await _db.SavedPaymentMethods.AsNoTracking().FirstOrDefaultAsync(s => s.PayPalTokenId == vaultId);
            payment.CardBrand = saved?.Brand;
            payment.CardLast4 = saved?.Last4;
        }
        order.SetStatus(OrderStatus.Authorized);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrder} authorization {Authorization} amount {Amount}",
            orderId, payment.PayPalOrderId, payment.AuthorizationId, payment.AuthorizedAmount);
        return await ViewAsync(order);
    }

    private async Task<AuthorizationInfo?> TryAdoptAuthorizationAsync(OrderPayment payment)
    {
        if (payment.PayPalOrderId is null) return null;
        try
        {
            var (info, _) = await _paypal.GetOrderAsync(payment.PayPalOrderId);
            return info.AuthorizationId is null ? null : info;
        }
        catch (PayPalException) { return null; }
    }

    private static void ApplyAuthorization(OrderPayment p, AuthorizationInfo a)
    {
        p.PayPalOrderStatus = a.OrderStatus ?? p.PayPalOrderStatus;
        p.AuthorizationId = a.AuthorizationId ?? p.AuthorizationId;
        p.AuthorizationStatus = a.AuthorizationStatus ?? p.AuthorizationStatus;
        p.AuthorizedAmount = a.Amount ?? p.AuthorizedAmount;
        p.AuthorizationExpiresAt = a.ExpiresAt ?? p.AuthorizationExpiresAt;
    }

    // ---- fulfil (capture) ---------------------------------------------------------------------------------

    public async Task<OrderView> FulfilAsync(int orderId)
    {
        using var _ = await _locks.AcquireAsync(Lock(orderId));
        var order = await LoadAsync(orderId, null);
        var payment = order.Payment;

        if (payment?.CaptureId is not null) return await ViewAsync(order);          // already fulfilled
        if (order.Status != OrderStatus.Authorized || payment?.AuthorizationId is null)
            throw PaymentException.Conflict("order_not_fulfillable", $"Order is {order.Status}; only an authorized order can be fulfilled.");

        var capture = await CaptureWithRenewalAsync(order, payment);

        if (capture.Status is not ("COMPLETED" or "PENDING"))
            throw PaymentException.Conflict("capture_not_completed", $"PayPal reported the capture as {capture.Status}; the order stays authorized.");

        payment.CaptureId = capture.Id;
        payment.CaptureStatus = capture.Status;
        payment.CapturedAmount = capture.Amount ?? payment.AuthorizedAmount;
        payment.PayPalFee = capture.Fee;
        payment.NetAmount = capture.Net;
        payment.CapturedAt = DateTimeOffset.UtcNow;
        payment.AuthorizationStatus = "CAPTURED";
        order.SetStatus(OrderStatus.Fulfilled);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} fulfilled: capture {Capture} amount {Amount} fee {Fee} net {Net}",
            orderId, capture.Id, payment.CapturedAmount, payment.PayPalFee, payment.NetAmount);
        return await ViewAsync(order);
    }

    private async Task<CaptureInfo> CaptureWithRenewalAsync(Order order, OrderPayment payment)
    {
        var orderId = order.Id;

        // Find first: did an earlier (dropped) call already capture?
        if (await FindExistingCaptureAsync(payment) is { } existing) return await WithBreakdown(existing);

        var auth = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!);
        if (auth.AuthorizationStatus == "VOIDED")
            throw PaymentException.Conflict("authorization_voided", "The authorization was voided at PayPal. The shopper must pay the order again.");
        ApplyAuthorization(payment, auth);

        var expired = auth.ExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow;
        if (expired) await RenewAsync(order, payment);

        try
        {
            return await WithBreakdown(await CaptureOnceAsync(order, payment));
        }
        catch (PayPalException ex) when (ex.OutcomeUnknown)
        {
            if (await FindExistingCaptureAsync(payment) is { } landed) return await WithBreakdown(landed);
            throw;
        }
        catch (PayPalException ex) when (!expired && ex.HasIssue("EXPIRED", "AUTHORIZATION_EXPIRED", "AUTHORIZATION_ALREADY_EXPIRED"))
        {
            await RenewAsync(order, payment);
            return await WithBreakdown(await CaptureOnceAsync(order, payment));
        }
    }

    private Task<CaptureInfo> CaptureOnceAsync(Order order, OrderPayment payment) =>
        _paypal.CaptureAsync(payment.AuthorizationId!, $"eshop-order-{Ref(order)}-capture-{payment.ReauthorizationCount}",
            payment.Amount, Invoice(order));

    /// <summary>Capture fee/net are what PayPal reports; if the capture response lacked the breakdown, ask for the capture.</summary>
    private async Task<CaptureInfo> WithBreakdown(CaptureInfo c)
    {
        if (c.Fee is not null && c.Net is not null) return c;
        try { return await _paypal.GetCaptureAsync(c.Id); } catch (PayPalException) { return c; }
    }

    private async Task<CaptureInfo?> FindExistingCaptureAsync(OrderPayment payment)
    {
        if (payment.PayPalOrderId is null) return null;
        try
        {
            var (_, captures) = await _paypal.GetOrderAsync(payment.PayPalOrderId);
            return captures.Count == 0 ? null : await _paypal.GetCaptureAsync(captures[0]);
        }
        catch (PayPalException) { return null; }
    }

    private async Task RenewAsync(Order order, OrderPayment payment)
    {
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(payment.AuthorizationId!,
                $"eshop-order-{Ref(order)}-reauth-{payment.ReauthorizationCount}", payment.Amount);
            payment.ReauthorizationCount++;
            ApplyAuthorization(payment, renewed);
            await _db.SaveChangesAsync();
            _logger.LogInformation("Order {OrderId}: authorization {Authorization} renewed until {Expiry}", order.Id, payment.AuthorizationId, payment.AuthorizationExpiresAt);
        }
        catch (PayPalException ex)
        {
            throw new PaymentException(409, "authorization_expired",
                $"The payment authorization for order {order.Id} ({payment.AuthorizationId}) has expired and PayPal refused to renew it " +
                $"({ex.Message}; debug id {ex.DebugId ?? "n/a"}). It cannot be captured: ask the shopper to pay the order again, or cancel the order.",
                ex) { DebugId = ex.DebugId };
        }
    }

    // ---- cancel (void) ------------------------------------------------------------------------------------

    public async Task<OrderView> CancelAsync(int orderId)
    {
        using var _ = await _locks.AcquireAsync(Lock(orderId));
        var order = await LoadAsync(orderId, null);
        var payment = order.Payment;

        switch (order.Status)
        {
            case OrderStatus.Cancelled:
                return await ViewAsync(order);
            case OrderStatus.AwaitingPayment:
                order.SetStatus(OrderStatus.Cancelled);   // nothing was ever held
                await _db.SaveChangesAsync();
                return await ViewAsync(order);
            case OrderStatus.Authorized when payment?.AuthorizationId is not null:
                break;
            default:
                throw PaymentException.Conflict("order_not_cancellable",
                    $"Order is {order.Status}; money has been taken, so use a refund instead of cancel.");
        }

        AuthorizationInfo voided;
        try
        {
            voided = await _paypal.VoidAsync(payment!.AuthorizationId!, $"eshop-order-{Ref(order)}-void");
        }
        catch (PayPalException)
        {
            // Maybe the void already landed (dropped call / repeat): what PayPal holds is the answer.
            var current = await _paypal.GetAuthorizationAsync(payment!.AuthorizationId!);
            if (current.AuthorizationStatus != "VOIDED") throw;
            voided = current;
        }

        if (voided.AuthorizationStatus != "VOIDED")
            throw PaymentException.Conflict("void_not_confirmed", $"PayPal reports the authorization as {voided.AuthorizationStatus}; the order was not cancelled.");

        payment.AuthorizationStatus = "VOIDED";
        payment.VoidedAt = DateTimeOffset.UtcNow;
        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} cancelled; authorization {Authorization} voided", orderId, payment.AuthorizationId);
        return await ViewAsync(order);
    }

    // ---- refunds ------------------------------------------------------------------------------------------

    public async Task<(OrderView Order, RefundView Refund)> RefundAsync(string buyerId, int orderId, string idempotencyKey, decimal? amount)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw PaymentException.Invalid("idempotencyKey is required (1-128 characters).");

        using var _ = await _locks.AcquireAsync(Lock(orderId));
        var order = await LoadAsync(orderId, buyerId);
        var payment = order.Payment;

        var again = await _db.PaymentRefunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey);
        if (again is not null)
            return (await ViewAsync(order), new RefundView(again.PayPalRefundId, again.Status, again.Amount, again.Currency, again.IdempotencyKey, again.CreatedAt));

        if (payment?.CaptureId is null || payment.CapturedAmount is null)
            throw PaymentException.Conflict("order_not_refundable", "Only a fulfilled (captured) order can be refunded.");

        var refunded = await _db.PaymentRefunds.Where(r => r.OrderId == orderId && r.Status != "FAILED" && r.Status != "CANCELLED")
            .Select(r => r.Amount).ToListAsync();
        var remaining = payment.CapturedAmount.Value - refunded.Sum();
        var toRefund = Math.Round(amount ?? remaining, 2, MidpointRounding.AwayFromZero);
        if (toRefund <= 0) throw new PaymentException(422, "nothing_to_refund", remaining <= 0 ? "This payment has already been fully refunded." : "Refund amount must be positive.");
        if (toRefund > remaining)
            throw new PaymentException(422, "refund_exceeds_captured", $"Cannot refund {toRefund:F2}: only {remaining:F2} of the captured {payment.CapturedAmount:F2} is still refundable.");

        var requestId = $"eshop-refund-{Ref(order)}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey)))[..32].ToLowerInvariant()}";
        var info = await _paypal.RefundAsync(payment.CaptureId, requestId, toRefund, Invoice(order));

        var row = new PaymentRefund
        {
            OrderId = orderId,
            IdempotencyKey = idempotencyKey,
            PayPalRefundId = info.Id,
            Status = info.Status ?? "PENDING",
            Amount = info.Amount ?? toRefund,
            Currency = info.Currency ?? payment.Currency,
        };
        _db.PaymentRefunds.Add(row);
        var totalRefunded = refunded.Sum() + row.Amount;
        order.SetStatus(totalRefunded >= payment.CapturedAmount.Value ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} refund {Refund} of {Amount} ({Status})", orderId, info.Id, row.Amount, row.Status);
        return (await ViewAsync(order), new RefundView(row.PayPalRefundId, row.Status, row.Amount, row.Currency, row.IdempotencyKey, row.CreatedAt));
    }
}
