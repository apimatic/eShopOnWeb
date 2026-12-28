using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public record OrderLineInput(int CatalogItemId, int Quantity);
public record AddressInput(string Street, string City, string? State, string Country, string ZipCode);
public record RefundView(string RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);
public record PaymentView(string State, string Currency, decimal Amount, string? AuthorizationId, string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt, string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee,
    decimal? NetAmount, decimal RefundedAmount, string? LastError, IReadOnlyList<RefundView> Refunds);
public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, IReadOnlyList<OrderLineView> Items, PaymentView Payment);

/// <summary>
/// Order placement and the money flow: authorize at checkout, capture at fulfilment, void on cancel, refund after capture.
/// Every step runs under a per-order turn, re-reads the database row inside it, and settles unknown outcomes against
/// PayPal's own record before reporting a failure.
/// </summary>
public class OrderPaymentService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PaymentMethodService _methods;
    private readonly KeyedLock _lock;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, PayPalGateway paypal, PaymentMethodService methods, KeyedLock @lock,
        IUriComposer uriComposer, ILogger<OrderPaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _methods = methods;
        _lock = @lock;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    private static string OrderKey(int orderId) => "order:" + orderId;
    private static string Rid(OrderPayment p, string step, object? suffix = null) =>
        $"eshop-{p.OrderId}-{p.Nonce}-{step}" + (suffix is null ? "" : $"-{suffix}");
    private static string InvoiceFor(OrderPayment p) => $"ESHOP-{p.OrderId}-{p.Nonce}-{p.AttemptNo}";

    // ───────────────────────── place / read ─────────────────────────

    public async Task<OrderView> PlaceOrderAsync(string buyerId, AddressInput? address, IReadOnlyList<OrderLineInput>? lines, CancellationToken ct)
    {
        if (address is null || string.IsNullOrWhiteSpace(address.Street) || string.IsNullOrWhiteSpace(address.City)
            || string.IsNullOrWhiteSpace(address.Country) || string.IsNullOrWhiteSpace(address.ZipCode))
            throw new PaymentException(400, "INVALID_ADDRESS", "shipToAddress needs street, city, country and zipCode.");
        if (lines is null || lines.Count == 0)
            throw new PaymentException(400, "NO_ITEMS", "An order needs at least one item.");
        if (lines.Any(l => l.Quantity <= 0 || l.Quantity > 1000))
            throw new PaymentException(400, "INVALID_QUANTITY", "Quantities must be between 1 and 1000.");

        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLineInput(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = merged.Select(m => m.CatalogItemId).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var missing = ids.Where(i => !catalog.ContainsKey(i)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, "CATALOG_ITEM_NOT_FOUND", $"Catalog item(s) not found: {string.Join(", ", missing)}.");

        var items = merged.Select(m =>
        {
            var c = catalog[m.CatalogItemId];
            var ordered = new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(c.PictureUri));
            return new OrderItem(ordered, Math.Round(c.Price, 2, MidpointRounding.AwayFromZero), m.Quantity);
        }).ToList();

        var order = new Order(buyerId, new Address(address.Street, address.City, address.State ?? "", address.Country, address.ZipCode), items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);

        var payment = new OrderPayment
        {
            OrderId = order.Id,
            BuyerId = buyerId,
            Currency = _paypal.Currency,
            Amount = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            State = PaymentStates.AwaitingPayment,
        };
        _db.OrderPayments.Add(payment);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} placed, awaiting payment ({Amount} {Currency})", order.Id, payment.Amount, payment.Currency);
        return ToView(order, payment);
    }

    public async Task<List<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking()
            .Include(o => o.OrderItems).ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == buyerId).OrderBy(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        return orders.Select(o => ToView(o, payments.TryGetValue(o.Id, out var p) ? p : new OrderPayment
        {
            OrderId = o.Id, BuyerId = o.BuyerId, Currency = _paypal.Currency, Amount = o.Total(), State = PaymentStates.AwaitingPayment,
        })).ToList();
    }

    private static PaymentView ToPaymentView(OrderPayment p) => new(
        p.State, p.Currency, p.Amount, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus,
        p.CapturedAmount, p.PayPalFee, p.NetAmount, RefundedTotal(p), p.LastError,
        p.Refunds.OrderBy(r => r.Id).Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.CallerKey, r.CreatedAt)).ToList());

    private static OrderView ToView(Order o, OrderPayment p) => new(o.Id, o.OrderDate, o.Total(),
        o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        ToPaymentView(p));

    private static decimal RefundedTotal(OrderPayment p) =>
        p.Refunds.Where(r => !IsDeadRefund(r.Status)).Sum(r => r.Amount);

    private static bool IsDeadRefund(string status) => status is "FAILED" or "CANCELLED";

    private async Task<(Order order, OrderPayment payment)> LoadAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).ThenInclude(i => i.ItemOrdered).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Another shopper's order is indistinguishable from a missing one.
        if (order is null || (buyerId is not null && order.BuyerId != buyerId))
            throw new PaymentException(404, "ORDER_NOT_FOUND", "Order not found.");
        var payment = await _db.OrderPayments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment is null)
        {
            payment = new OrderPayment
            {
                OrderId = order.Id, BuyerId = order.BuyerId, Currency = _paypal.Currency,
                Amount = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            };
            _db.OrderPayments.Add(payment);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        return (order, payment);
    }

    private async Task SaveAsync(OrderPayment p)
    {
        p.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ───────────────────────── pay (authorize) ─────────────────────────

    public Task<OrderView> PayAsync(string buyerId, int orderId, CardInput? card, string? paymentMethodId, CancellationToken ct) =>
        _lock.RunAsync(OrderKey(orderId), async () =>
        {
            if ((card is null) == (paymentMethodId is null))
                throw new PaymentException(400, "INVALID_PAYMENT_SOURCE", "Provide either card details or a paymentMethodId, not both and not neither.");

            var (order, p) = await LoadAsync(orderId, buyerId, ct);
            if (p.State == PaymentStates.Authorized) return ToView(order, p);          // double click: already held
            if (p.State is not (PaymentStates.AwaitingPayment or PaymentStates.PaymentFailed or PaymentStates.RequiresRePayment))
                throw new PaymentException(409, "ORDER_NOT_PAYABLE", $"Order is {p.State} and cannot be paid.");

            string? vaultId = null;
            if (paymentMethodId is not null)
            {
                var m = await _methods.ResolveOwnedAsync(buyerId, paymentMethodId, ct);
                vaultId = m.VaultId;
            }

            if (p.State == PaymentStates.RequiresRePayment)
            {
                // the previous hold could not be renewed; this is a fresh payment attempt
                p.AttemptNo++;
                p.PayPalOrderId = null; p.AuthorizationId = null; p.AuthorizationStatus = null; p.AuthorizationExpiresAt = null;
                p.ReauthorizationCount = 0;
            }

            var total = p.Amount;
            if (card is not null)
                card = card with { Number = new string(card.Number.Where(char.IsDigit).ToArray()) };

            if (p.PayPalOrderId is null)
            {
                p.PayPalOrderId = await _paypal.CreateAuthorizeOrderAsync(InvoiceFor(p), total, Rid(p, "create", p.AttemptNo));
                p.InvoiceId = InvoiceFor(p);
                await SaveAsync(p);
            }

            PayPalOrderState state;
            try
            {
                state = await _paypal.AuthorizeAsync(p.PayPalOrderId, card, vaultId, Rid(p, "auth", p.AttemptNo));
            }
            catch (PayPalUnknownOutcomeException)
            {
                // The write may have landed: PayPal's record decides.
                var found = await TryFindAuthorizationAsync(p.PayPalOrderId);
                if (found is null) throw;
                state = found;
            }
            catch (PayPalRejectedException ex)
            {
                var found = await TryFindAuthorizationAsync(p.PayPalOrderId);   // "already authorized" is a success
                if (found is null)
                {
                    await FailAttemptAsync(p, ex.Message);
                    throw;
                }
                state = found;
            }

            if (state.PayerActionRequired || state.Authorization?.AuthorizationId is null)
            {
                await FailAttemptAsync(p, "PayPal requires the shopper to approve this payment in a browser, which is not supported.");
                throw new PayerActionRequiredException("PayPal requires the shopper to approve this payment in a browser (payer action). This API takes card payments without a browser round trip, so the payment was not taken.");
            }

            var auth = state.Authorization;
            if (auth.Amount is null || auth.Amount.Value != total)
            {
                _logger.LogError("Order {OrderId}: PayPal authorized {Held} but the order total is {Total}; voiding", order.Id, auth.Amount, total);
                try { await _paypal.VoidAsync(auth.AuthorizationId!, Rid(p, "void-mismatch", p.AttemptNo)); } catch (PaymentException) { }
                await FailAttemptAsync(p, "Authorized amount did not match the order total.");
                throw new PaymentException(502, "AMOUNT_MISMATCH", "PayPal held an amount different from the order total; the hold was released.");
            }

            p.State = PaymentStates.Authorized;
            p.AuthorizationId = auth.AuthorizationId;
            p.AuthorizationStatus = auth.Status;
            p.AuthorizationExpiresAt = auth.ExpiresAt;
            p.PaymentMethodId = paymentMethodId;
            p.LastError = null;
            await SaveAsync(p);
            _logger.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrderId} authorization={AuthorizationId} status={Status}",
                order.Id, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus);
            return ToView(order, p);
        });

    private async Task<PayPalOrderState?> TryFindAuthorizationAsync(string paypalOrderId)
    {
        try
        {
            var s = await _paypal.GetOrderAsync(paypalOrderId);
            return s.Authorization?.AuthorizationId is not null ? s : null;
        }
        catch (PaymentException) { return null; }
    }

    private async Task FailAttemptAsync(OrderPayment p, string message)
    {
        p.State = PaymentStates.PaymentFailed;
        p.AttemptNo++;
        p.PayPalOrderId = null;
        p.LastError = message.Length > 900 ? message[..900] : message;
        await SaveAsync(p);
    }

    // ───────────────────────── fulfil (capture) ─────────────────────────

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken ct) =>
        _lock.RunAsync(OrderKey(orderId), async () =>
        {
            var (order, p) = await LoadAsync(orderId, null, ct);
            if (p.State is PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded) return ToView(order, p);
            if (p.State != PaymentStates.Authorized || p.AuthorizationId is null)
                throw new PaymentException(409, "ORDER_NOT_FULFILLABLE", $"Order is {p.State}; only an authorized order can be fulfilled.");

            var auth = await _paypal.GetAuthorizationAsync(p.AuthorizationId, ct);
            if (auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
            {
                // A previous capture landed but we never recorded it.
                var cap = await FindCaptureAsync(p);
                if (cap is not null) { await RecordCaptureAsync(p, cap); return ToView(order, p); }
            }

            var renewed = false;
            var stale = auth.Status is not ("CREATED" or "PENDING") || (auth.ExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow);
            if (stale) { await RenewAsync(p); renewed = true; }

            PayPalCapture capture;
            try
            {
                capture = await CaptureOnceAsync(p, order.Id);
            }
            catch (PayPalRejectedException ex) when (!renewed && ex.ProviderStatus is 400 or 404 or 409 or 422)
            {
                // PayPal refused the capture of what we believed was a live hold: renew it and try once more.
                var existing = await FindCaptureAsync(p);
                if (existing is not null) { capture = existing; }
                else
                {
                    await RenewAsync(p);
                    capture = await CaptureOnceAsync(p, order.Id);
                }
            }
            await RecordCaptureAsync(p, capture);
            return ToView(order, p);
        });

    private async Task<PayPalCapture> CaptureOnceAsync(OrderPayment p, int orderId)
    {
        try
        {
            return await _paypal.CaptureAsync(p.AuthorizationId!, p.Amount, p.InvoiceId ?? InvoiceFor(p), Rid(p, "capture", p.AuthorizationId));
        }
        catch (PayPalUnknownOutcomeException)
        {
            var found = await FindCaptureAsync(p);
            if (found is null) throw;
            return found;
        }
    }

    private async Task<PayPalCapture?> FindCaptureAsync(OrderPayment p)
    {
        if (p.PayPalOrderId is null) return null;
        try
        {
            var o = await _paypal.GetOrderAsync(p.PayPalOrderId);
            return o.Captures.FirstOrDefault(c => c.Status is not ("DECLINED" or "FAILED"));
        }
        catch (PaymentException) { return null; }
    }

    private async Task RecordCaptureAsync(OrderPayment p, PayPalCapture c)
    {
        p.State = PaymentStates.Captured;
        p.CaptureId = c.Id;
        p.CaptureStatus = c.Status;
        p.CapturedAmount = c.Amount ?? p.Amount;
        p.PayPalFee = c.Fee;
        p.NetAmount = c.Net;
        p.CapturedAt ??= DateTimeOffset.UtcNow;
        p.AuthorizationStatus = "CAPTURED";
        p.LastError = null;
        await SaveAsync(p);
        _logger.LogInformation("Order {OrderId} captured: capture={CaptureId} status={Status} amount={Amount} fee={Fee} net={Net}",
            p.OrderId, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount);
    }

    private async Task RenewAsync(OrderPayment p)
    {
        _logger.LogWarning("Order {OrderId}: authorization {AuthorizationId} is stale; reauthorizing", p.OrderId, p.AuthorizationId);
        try
        {
            var n = p.ReauthorizationCount + 1;
            var a = await _paypal.ReauthorizeAsync(p.AuthorizationId!, p.Amount, Rid(p, "reauth", n));
            p.ReauthorizationCount = n;
            if (!string.IsNullOrEmpty(a.AuthorizationId)) p.AuthorizationId = a.AuthorizationId;
            p.AuthorizationStatus = a.Status;
            p.AuthorizationExpiresAt = a.ExpiresAt;
            await SaveAsync(p);
        }
        catch (PayPalRejectedException ex)
        {
            var msg = $"The PayPal authorization {p.AuthorizationId} for order {p.OrderId} has expired and PayPal would not renew it" +
                      $" ({ex.Issue ?? "refused"}{(ex.DebugId is null ? "" : $", debug_id {ex.DebugId}")}). The money is not secured: " +
                      "ask the shopper to pay again (POST /api/orders/{orderId}/pay), then fulfil, or cancel the order.";
            p.State = PaymentStates.RequiresRePayment;
            p.LastError = msg.Length > 900 ? msg[..900] : msg;
            await SaveAsync(p);
            throw new PaymentException(409, "AUTHORIZATION_NOT_RENEWABLE", msg, ex);
        }
    }

    // ───────────────────────── cancel (void) ─────────────────────────

    public Task<OrderView> CancelAsync(int orderId, CancellationToken ct) =>
        _lock.RunAsync(OrderKey(orderId), async () =>
        {
            var (order, p) = await LoadAsync(orderId, null, ct);
            if (p.State == PaymentStates.Cancelled) return ToView(order, p);
            if (p.State is PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded)
                throw new PaymentException(409, "ORDER_ALREADY_FULFILLED", "The order was already fulfilled; refund it instead of cancelling.");

            if (p.AuthorizationId is not null && p.AuthorizationStatus != "VOIDED")
            {
                try
                {
                    await _paypal.VoidAsync(p.AuthorizationId, Rid(p, "void", p.AuthorizationId));
                }
                catch (PaymentException ex) when (ex is PayPalUnknownOutcomeException or PayPalRejectedException)
                {
                    // Settle against PayPal's record: voided is the success.
                    PayPalAuthorization? now = null;
                    try { now = await _paypal.GetAuthorizationAsync(p.AuthorizationId, ct); } catch (PaymentException) { }
                    if (now?.Status != "VOIDED")
                    {
                        if (p.State == PaymentStates.RequiresRePayment && ex is PayPalRejectedException)
                            _logger.LogWarning("Order {OrderId}: expired authorization could not be voided; cancelling anyway", order.Id);
                        else throw;
                    }
                }
            }
            p.State = PaymentStates.Cancelled;
            if (p.AuthorizationId is not null) p.AuthorizationStatus = "VOIDED";
            p.LastError = null;
            await SaveAsync(p);
            _logger.LogInformation("Order {OrderId} cancelled", order.Id);
            return ToView(order, p);
        });

    // ───────────────────────── refunds ─────────────────────────

    public record RefundOutcome(string RefundId, string Status, decimal Amount, decimal RefundedTotal, decimal Remaining, string OrderState);

    public Task<RefundOutcome> RefundAsync(string buyerId, int orderId, decimal? amount, string? idempotencyKey, string? note, CancellationToken ct) =>
        _lock.RunAsync(OrderKey(orderId), async () =>
        {
            if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
                throw new PaymentException(400, "IDEMPOTENCY_KEY_REQUIRED", "idempotencyKey is required (1-128 characters).");
            if (amount is not null && amount <= 0)
                throw new PaymentException(400, "INVALID_AMOUNT", "Refund amount must be positive.");
            if (amount is not null && Math.Round(amount.Value, 2) != amount.Value)
                throw new PaymentException(400, "INVALID_AMOUNT", "Refund amount has more than two decimals.");

            var (order, p) = await LoadAsync(orderId, buyerId, ct);

            var prior = p.Refunds.FirstOrDefault(r => r.CallerKey == idempotencyKey);
            if (prior is not null)
            {
                if (amount is not null && amount.Value != prior.Amount)
                    throw new PaymentException(409, "IDEMPOTENCY_KEY_REUSED", "That idempotencyKey was already used for a refund of a different amount.");
                return Outcome(p, prior);
            }

            if (p.State is not (PaymentStates.Captured or PaymentStates.PartiallyRefunded) || p.CaptureId is null)
                throw new PaymentException(409, "ORDER_NOT_REFUNDABLE", $"Order is {p.State}; only a captured order can be refunded.");

            var captured = p.CapturedAmount ?? p.Amount;
            var remaining = captured - RefundedTotal(p);
            var refundAmount = amount ?? remaining;
            if (refundAmount <= 0 || refundAmount > remaining)
                throw new PaymentException(422, "REFUND_EXCEEDS_CAPTURE", $"Refund of {refundAmount:F2} exceeds the {remaining:F2} still refundable on this order.");

            var requestId = Rid(p, "refund", Hash(idempotencyKey)[..32]);
            var customId = idempotencyKey.Length <= 120 ? "k-" + idempotencyKey : "h-" + Hash(idempotencyKey)[..32];
            PayPalRefund refund;
            try
            {
                refund = await _paypal.RefundAsync(p.CaptureId, refundAmount, requestId, customId);
            }
            catch (PayPalUnknownOutcomeException)
            {
                // The refund may have been issued: look for one carrying our key before giving up.
                var found = await FindRefundAsync(p, customId, refundAmount);
                if (found is null) throw;
                refund = found;
            }

            var row = new PaymentRefund
            {
                OrderPaymentId = p.Id, OrderId = order.Id, CallerKey = idempotencyKey, PayPalRefundId = refund.Id,
                Status = refund.Status ?? "PENDING", Amount = refund.Amount ?? refundAmount,
            };
            p.Refunds.Add(row);
            p.State = RefundedTotal(p) >= captured ? PaymentStates.Refunded : PaymentStates.PartiallyRefunded;
            await SaveAsync(p);
            _logger.LogInformation("Order {OrderId} refunded {Amount}: refund={RefundId} status={Status}", order.Id, row.Amount, row.PayPalRefundId, row.Status);
            return Outcome(p, row);
        });

    private RefundOutcome Outcome(OrderPayment p, PaymentRefund r)
    {
        var captured = p.CapturedAmount ?? p.Amount;
        var total = RefundedTotal(p);
        return new RefundOutcome(r.PayPalRefundId, r.Status, r.Amount, total, captured - total, p.State);
    }

    private async Task<PayPalRefund?> FindRefundAsync(OrderPayment p, string customId, decimal amount)
    {
        if (p.PayPalOrderId is null) return null;
        try
        {
            var o = await _paypal.GetOrderAsync(p.PayPalOrderId);
            return o.Refunds.FirstOrDefault(r => r.CustomId == customId && r.Amount == amount);
        }
        catch (PaymentException) { return null; }
    }
}
