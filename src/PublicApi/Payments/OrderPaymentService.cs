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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PpOrder = PayPalServerSdk.Models.Order;
using Order = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using Address = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Order placement and the money movement around it: authorize, capture, void, refund.</summary>
public class OrderPaymentService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PaymentMethodService _methods;
    private readonly KeyedTurns _turns;
    private readonly IUriComposer _uri;
    private readonly TimeProvider _clock;
    private readonly ILogger<OrderPaymentService> _log;

    public OrderPaymentService(CatalogContext db, PayPalGateway paypal, PaymentMethodService methods, KeyedTurns turns,
        IUriComposer uri, TimeProvider clock, ILogger<OrderPaymentService> log)
    {
        _db = db; _paypal = paypal; _methods = methods; _turns = turns; _uri = uri; _clock = clock; _log = log;
    }

    // ---------------------------------------------------------------- orders

    public async Task<OrderView> PlaceOrder(string user, PlaceOrderBody body, CancellationToken ct)
    {
        if (body.Items is null || body.Items.Count == 0)
            throw new PaymentException(400, "no_items", "An order needs at least one item.");
        if (body.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "invalid_quantity", "Quantities must be between 1 and 1000.");

        var wanted = body.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, "item_not_found", $"Catalog item(s) not found: {string.Join(", ", missing)}.");

        var items = catalog.OrderBy(c => c.Id).Select(c =>
            new OrderItem(new CatalogItemOrdered(c.Id, c.Name.Length > 50 ? c.Name[..50] : c.Name, _uri.ComposePicUri(c.PictureUri)), c.Price, wanted[c.Id])).ToList();
        var s = body.ShipTo;
        string Or(string? v, string d) => string.IsNullOrWhiteSpace(v) ? d : v.Trim();
        var address = new Address(Or(s?.Street, "n/a"), Or(s?.City, "n/a"), s?.State?.Trim() ?? "", Or(s?.Country, "n/a"), Or(s?.ZipCode, "n/a"));

        var order = new Order(user, address, items);
        if (order.Total() <= 0) throw new PaymentException(422, "zero_total", "The order total must be greater than zero.");
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Placed order {OrderId}, total {Total}", order.Id, order.Total());
        return ToView(order, null);
    }

    public async Task<List<OrderView>> MyOrders(string user, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == user).OrderBy(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = (await _db.Payments.Where(p => ids.Contains(p.OrderId)).ToListAsync(ct)).ToDictionary(p => p.OrderId);
        return orders.Select(o => ToView(o, payments.GetValueOrDefault(o.Id))).ToList();
    }

    private OrderView ToView(Order o, Payment? p) => new(o.Id, o.Status.ToString(), o.OrderDate, o.Total(), _paypal.Currency,
        o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        p is null ? null : ToView(p));

    private static bool Live(PaymentRefund r) => r.Status is not ("Failed" or "Cancelled" or "CANCELLED" or "FAILED");
    private static decimal Refunded(Payment p) => p.Refunds.Where(Live).Sum(r => r.Amount);

    private static PaymentView ToView(Payment p) => new(p.Status, p.Currency, p.Amount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus,
        p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, Refunded(p), p.VoidStatus,
        p.CardBrand, p.CardLast4, p.LastError,
        p.Refunds.OrderBy(r => r.Id).Select(r => new RefundView(r.Id, r.RefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt)).ToList());

    private async Task<Order> LoadOrder(int orderId, string? ownerOrNull, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // another shopper's order is indistinguishable from a missing one
        if (order is null || (ownerOrNull is not null && order.BuyerId != ownerOrNull))
            throw new PaymentException(404, "order_not_found", "Order not found.");
        return order;
    }

    // ---------------------------------------------------------------- pay (authorize)

    public async Task<OrderView> Pay(string user, int orderId, PayBody body, CancellationToken ct)
    {
        await LoadOrder(orderId, user, ct);
        if (body.Card is not null && body.PaymentMethodId is not null)
            throw new PaymentException(400, "ambiguous_payment_source", "Provide either card details or a paymentMethodId, not both.");
        if (body.Card is null && body.PaymentMethodId is null)
            throw new PaymentException(400, "payment_source_required", "Provide card details or the paymentMethodId of a saved card.");

        SavedPaymentMethod? saved = null;
        if (body.PaymentMethodId is { } pmId)
        {
            // only a card this caller owns and has not deleted may ever reach PayPal
            saved = await _methods.FindActive(user, pmId, ct)
                ?? throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
        }
        else PaymentMethodService.ValidateCard(body.Card);

        return await _turns.Take($"order-{orderId}", async () =>
        {
            var order = await LoadOrder(orderId, user, ct);
            await _db.Entry(order).ReloadAsync(ct);
            var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
            if (payment?.AuthorizationId is not null) return ToView(order, payment); // a repeat: a hold already exists
            if (order.Status != OrderState.AwaitingPayment)
                throw new PaymentException(409, "order_not_payable", $"The order is {order.Status} and cannot be paid.");

            var total = order.Total();
            if (payment is null)
            {
                payment = new Payment { OrderId = orderId, Currency = _paypal.Currency, Amount = total };
                _db.Payments.Add(payment);
                await _db.SaveChangesAsync(ct);
            }
            else if (payment.Status == PaymentStatus.Declined)
            {
                payment.Status = PaymentStatus.Pending;
            }
            payment.Amount = total;
            payment.Currency = _paypal.Currency;
            payment.SavedVaultId = saved?.VaultId;
            if (saved is not null) { payment.CardBrand = saved.Brand; payment.CardLast4 = saved.Last4; }
            else { payment.CardBrand = null; payment.CardLast4 = body.Card!.Number![^4..]; }

            await AuthorizeNew(order, payment, body.Card, saved?.VaultId, ct);
            return ToView(order, payment);
        }, ct);
    }

    /// <summary>CreateOrder + AuthorizeOrder, resuming from whatever the payment row already holds.</summary>
    private async Task AuthorizeNew(Order order, Payment payment, CardInput? card, string? vaultId, CancellationToken ct)
    {
        var total = payment.Amount;
        var rf = payment.Reference.ToString("N");
        var attempt = payment.AuthAttempt;
        try
        {
            if (payment.PayPalOrderId is null)
            {
                var created = await _paypal.CreateOrder($"{rf}-c{attempt}", total, $"eshop-order-{order.Id}", card, vaultId, ct);
                if (string.IsNullOrEmpty(created.Id))
                    throw new PaymentException(502, "paypal_unexpected_response", "PayPal did not return an order id.");
                if (IsPayerAction(created.Status, created.Links))
                    throw new PayerActionException();
                payment.PayPalOrderId = created.Id;
                await _db.SaveChangesAsync(ct);
                AdoptAuthorization(payment, FirstAuth(created.PurchaseUnits), created.PaymentSource?.Card);
            }

            if (payment.AuthorizationId is null)
            {
                OrderAuthorizeResponse authorized;
                try
                {
                    authorized = await _paypal.AuthorizeOrder($"{rf}-a{attempt}", payment.PayPalOrderId!, ct);
                }
                catch (PayPalException ex) when (ex.OutcomeUnknown || ex.HasIssue("ORDER_ALREADY_AUTHORIZED"))
                {
                    var read = await _paypal.GetOrder(payment.PayPalOrderId!, ct);
                    var found = read is null ? null : FirstAuth(read.PurchaseUnits);
                    if (found is null) throw;
                    authorized = new OrderAuthorizeResponse { Id = read!.Id, Status = read.Status, PurchaseUnits = read.PurchaseUnits, Links = read.Links };
                }
                if (IsPayerAction(authorized.Status, authorized.Links))
                    throw new PayerActionException();
                AdoptAuthorization(payment, FirstAuth(authorized.PurchaseUnits), authorized.PaymentSource?.Card);
            }

            if (payment.AuthorizationId is null || payment.AuthorizationStatus == AuthorizationStatus.Denied.Value)
                throw new DeclinedException("PayPal did not authorize the payment.");
            payment.Status = PaymentStatus.Authorized;
            payment.LastError = null;
            order.SetStatus(OrderState.PaymentAuthorized);
            await _db.SaveChangesAsync(ct);
            _log.LogInformation("Order {OrderId} authorized: paypal order {PayPalOrderId}, authorization {AuthorizationId}", order.Id, payment.PayPalOrderId, payment.AuthorizationId);
        }
        catch (PayerActionException)
        {
            await Decline(payment, "PayPal requires the shopper to approve the payment in a browser; that round-trip is not supported.", ct);
            throw new PaymentException(409, "payer_action_required",
                "PayPal requires the shopper to approve this payment in a browser (e.g. 3-D Secure); that round-trip is not supported, nothing was held.");
        }
        catch (DeclinedException ex)
        {
            await Decline(payment, ex.Message, ct);
            throw new PaymentException(402, "payment_declined", ex.Message);
        }
        catch (PayPalException ex) when (ex.OutcomeUnknown)
        {
            // write may or may not have happened; keys stay (same attempt) so the caller's retry is safe
            _log.LogError("Order {OrderId}: PayPal outcome unknown during {Operation}", order.Id, ex.Operation);
            throw PaymentMethodService.Map(ex);
        }
        catch (PayPalException ex)
        {
            if (ex.CallerStatus == 422)
            {
                await Decline(payment, ex.Message, ct);
                throw new PaymentException(402, "payment_declined", ex.Message + (ex.DebugId is null ? "" : $" (PayPal debug id {ex.DebugId})"), ex);
            }
            throw PaymentMethodService.Map(ex);
        }
    }

    private async Task Decline(Payment payment, string message, CancellationToken ct)
    {
        payment.Status = PaymentStatus.Declined;
        payment.AuthAttempt++;          // a deliberate retry must not reuse the keys of the refused attempt
        payment.PayPalOrderId = null;
        payment.AuthorizationId = null;
        payment.AuthorizationStatus = null;
        payment.LastError = message.Length > 480 ? message[..480] : message;
        await _db.SaveChangesAsync(ct);
    }

    private sealed class PayerActionException : Exception { }
    private sealed class DeclinedException(string m) : Exception(m) { }

    private static bool IsPayerAction(OrderStatus? status, IReadOnlyList<LinkDescription>? links) =>
        status == OrderStatus.PayerActionRequired ||
        (links ?? []).Any(l => l.Rel.Contains("payer-action", StringComparison.OrdinalIgnoreCase));

    private static AuthorizationWithAdditionalData? FirstAuth(IReadOnlyList<PurchaseUnit>? units) =>
        units?.SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault();

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static void AdoptAuthorization(Payment p, AuthorizationWithAdditionalData? a, CardResponse? card)
    {
        if (card is not null)
        {
            p.CardBrand ??= card.Brand?.Value;
            p.CardLast4 ??= card.LastDigits;
        }
        if (a?.Id is null) return;
        p.AuthorizationId = a.Id;
        p.AuthorizationStatus = a.Status?.Value;
        p.AuthorizationExpiresAt = ParseTime(a.ExpirationTime) ?? p.AuthorizationExpiresAt;
    }

    // ---------------------------------------------------------------- fulfil (capture)

    public Task<OrderView> Fulfil(int orderId, CancellationToken ct) => _turns.Take($"order-{orderId}", async () =>
    {
        var order = await LoadOrder(orderId, null, ct);
        await _db.Entry(order).ReloadAsync(ct);
        var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment?.CaptureId is not null && order.Status is OrderState.Fulfilled or OrderState.PartiallyRefunded or OrderState.Refunded)
            return ToView(order, payment); // a repeat: already fulfilled
        if (order.Status != OrderState.PaymentAuthorized || payment?.AuthorizationId is null)
            throw new PaymentException(409, "order_not_fulfillable", $"The order is {order.Status}; only an order with an authorized payment can be fulfilled.");

        var total = order.Total();
        var rf = payment.Reference.ToString("N");
        var renewed = false;
        try
        {
            var auth = await _paypal.GetAuthorization(payment.AuthorizationId, ct);
            payment.AuthorizationStatus = auth.Status?.Value ?? payment.AuthorizationStatus;
            payment.AuthorizationExpiresAt = ParseTime(auth.ExpirationTime) ?? payment.AuthorizationExpiresAt;

            if (auth.Status == AuthorizationStatus.Captured || auth.Status == AuthorizationStatus.PartiallyCaptured)
            {
                await AdoptCapture(order, payment, total, ct);
                return ToView(order, payment);
            }
            if (auth.Status == AuthorizationStatus.Voided || auth.Status == AuthorizationStatus.Denied)
                throw new PaymentException(409, "authorization_unusable", $"The PayPal authorization is {auth.Status.Value}; the order cannot be fulfilled. Cancel it and ask the shopper to pay again.");

            if (payment.AuthorizationExpiresAt is { } exp && exp <= _clock.GetUtcNow())
            {
                await Renew(order, payment, ct);
                renewed = true;
            }

            CapturedPayment cap;
            while (true)
            {
                try
                {
                    cap = await _paypal.Capture(payment.AuthorizationId!, total, $"{rf}-cap{payment.AuthGeneration}", ct);
                    break;
                }
                catch (PayPalException ex) when (ex.OutcomeUnknown)
                {
                    var a = await _paypal.GetAuthorization(payment.AuthorizationId!, ct);
                    if (a.Status == AuthorizationStatus.Captured || a.Status == AuthorizationStatus.PartiallyCaptured)
                    {
                        await AdoptCapture(order, payment, total, ct);
                        return ToView(order, payment);
                    }
                    throw;
                }
                catch (PayPalException ex) when (!renewed && ex.HasIssue("EXPIRED"))
                {
                    await Renew(order, payment, ct);
                    renewed = true;
                }
            }

            if (cap.Status == CaptureStatus.Declined || cap.Status == CaptureStatus.Failed)
                throw new PaymentException(422, "capture_failed", $"PayPal could not capture the payment (capture {cap.Status.Value}).");

            await StoreCapture(order, payment, cap, ct);
            return ToView(order, payment);
        }
        catch (PayPalException ex) { throw PaymentMethodService.Map(ex); }
    }, ct);

    private async Task StoreCapture(Order order, Payment payment, CapturedPayment cap, CancellationToken ct)
    {
        if (cap.Id is null) throw new PaymentException(502, "paypal_unexpected_response", "PayPal did not return a capture id.");
        var b = cap.SellerReceivableBreakdown;
        if (b is null && cap.Status == CaptureStatus.Completed)
            b = (await _paypal.GetCapture(cap.Id, ct)).SellerReceivableBreakdown;
        payment.CaptureId = cap.Id;
        payment.CaptureStatus = cap.Status?.Value;
        payment.CapturedAmount = PayPalGateway.Parse(b?.GrossAmount) ?? PayPalGateway.Parse(cap.Amount) ?? payment.Amount;
        payment.PayPalFee = PayPalGateway.Parse(b?.PaypalFee);
        payment.NetAmount = PayPalGateway.Parse(b?.NetAmount);
        payment.CapturedAt = _clock.GetUtcNow();
        payment.AuthorizationStatus = AuthorizationStatus.Captured.Value;
        payment.Status = PaymentStatus.Captured;
        order.SetStatus(OrderState.Fulfilled);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} captured: capture {CaptureId} status {Status} fee {Fee} net {Net}", order.Id, cap.Id, cap.Status?.Value, payment.PayPalFee, payment.NetAmount);
    }

    /// <summary>The capture happened (we lost the answer): find it on the PayPal order and adopt it.</summary>
    private async Task AdoptCapture(Order order, Payment payment, decimal total, CancellationToken ct)
    {
        var read = payment.PayPalOrderId is null ? null : await _paypal.GetOrder(payment.PayPalOrderId, ct);
        var found = read?.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? [])
            .FirstOrDefault(c => c.Id is not null && PayPalGateway.Parse(c.Amount) == total);
        if (found?.Id is null)
            throw new PaymentException(502, "outcome_unknown", "PayPal shows the authorization as captured but the capture could not be located; reconcile manually.");
        var cap = await _paypal.GetCapture(found.Id, ct);
        await StoreCapture(order, payment, cap, ct);
    }

    /// <summary>Renews a stale authorization; falls back to a fresh hold on a still-saved card; else says exactly why not.</summary>
    private async Task Renew(Order order, Payment payment, CancellationToken ct)
    {
        var rf = payment.Reference.ToString("N");
        payment.AuthGeneration++;
        try
        {
            var re = await _paypal.Reauthorize(payment.AuthorizationId!, payment.Amount, $"{rf}-re{payment.AuthGeneration}", ct);
            payment.AuthorizationId = re.Id ?? payment.AuthorizationId;
            payment.AuthorizationStatus = re.Status?.Value ?? payment.AuthorizationStatus;
            payment.AuthorizationExpiresAt = ParseTime(re.ExpirationTime) ?? payment.AuthorizationExpiresAt;
            await _db.SaveChangesAsync(ct);
            _log.LogInformation("Order {OrderId}: authorization renewed ({AuthorizationId})", order.Id, payment.AuthorizationId);
        }
        catch (PayPalException ex) when (ex.OutcomeUnknown) { throw; }
        catch (PayPalException ex)
        {
            _log.LogWarning("Order {OrderId}: reauthorization refused ({Issues})", order.Id, string.Join(",", ex.Issues));
            var saved = payment.SavedVaultId is null ? null
                : await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.VaultId == payment.SavedVaultId && m.DeletedAt == null, ct);
            if (saved is not null)
            {
                // the card is still vaulted: replace the stale hold with a fresh one
                payment.AuthorizationId = null; payment.AuthorizationStatus = null; payment.PayPalOrderId = null;
                payment.AuthAttempt++;
                await _db.SaveChangesAsync(ct);
                await AuthorizeNew(order, payment, null, saved.VaultId, ct);
                return;
            }
            await _db.SaveChangesAsync(ct);
            throw new PaymentException(409, "authorization_expired",
                "The PayPal authorization has expired and could not be renewed" +
                (ex.Issues.Length > 0 ? $" (PayPal: {string.Join(", ", ex.Issues)})" : "") +
                ". The card was a one-off payment and is not stored, so it cannot be charged again: cancel the order and ask the shopper to place and pay a new one.", ex);
        }
    }

    // ---------------------------------------------------------------- cancel (void)

    public Task<OrderView> Cancel(int orderId, CancellationToken ct) => _turns.Take($"order-{orderId}", async () =>
    {
        var order = await LoadOrder(orderId, null, ct);
        await _db.Entry(order).ReloadAsync(ct);
        var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (order.Status == OrderState.Cancelled) return ToView(order, payment); // a repeat
        if (order.Status == OrderState.AwaitingPayment)
        {
            order.SetStatus(OrderState.Cancelled);
            await _db.SaveChangesAsync(ct);
            return ToView(order, payment);
        }
        if (order.Status != OrderState.PaymentAuthorized || payment?.AuthorizationId is null)
            throw new PaymentException(409, "order_not_cancellable", $"The order is {order.Status}; money was already taken, use a refund instead.");

        var rf = payment.Reference.ToString("N");
        try
        {
            await _paypal.Void(payment.AuthorizationId, $"{rf}-void{payment.AuthGeneration}", ct);
        }
        catch (PayPalException ex)
        {
            PaymentAuthorization? a = null;
            try { a = await _paypal.GetAuthorization(payment.AuthorizationId, ct); } catch (PayPalException) { }
            if (a?.Status == AuthorizationStatus.Voided) { /* the void took effect */ }
            else if (a?.Status == AuthorizationStatus.Captured || a?.Status == AuthorizationStatus.PartiallyCaptured)
                throw new PaymentException(409, "already_captured", "The payment was already captured at PayPal; refund it instead.", ex);
            else throw PaymentMethodService.Map(ex);
        }
        payment.Status = PaymentStatus.Voided;
        payment.VoidStatus = AuthorizationStatus.Voided.Value;
        payment.AuthorizationStatus = AuthorizationStatus.Voided.Value;
        order.SetStatus(OrderState.Cancelled);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} cancelled, authorization {AuthorizationId} voided", orderId, payment.AuthorizationId);
        return ToView(order, payment);
    }, ct);

    // ---------------------------------------------------------------- refunds

    public Task<RefundResult> Refund(string user, int orderId, RefundBody body, CancellationToken ct)
    {
        var key = body.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 128)
            throw new PaymentException(400, "idempotency_key_required", "idempotencyKey is required (1-128 characters).");
        if (body.Amount is { } a0 && (a0 <= 0 || decimal.Round(a0, 2) != a0))
            throw new PaymentException(400, "invalid_amount", "amount must be positive with at most two decimals.");

        return _turns.Take($"order-{orderId}", async () =>
        {
            var order = await LoadOrder(orderId, user, ct);
            await _db.Entry(order).ReloadAsync(ct);
            var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
            if (payment?.CaptureId is null || payment.CapturedAmount is null)
                throw new PaymentException(409, "order_not_refundable", "Only a fulfilled (captured) order can be refunded; cancel it instead if it was not fulfilled.");

            var captured = payment.CapturedAmount.Value;
            var row = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
            var rf = payment.Reference.ToString("N");
            var custom = $"{rf}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16]}";

            if (row is null)
            {
                var remaining = captured - Refunded(payment);
                var amount = body.Amount ?? remaining;
                if (amount <= 0) throw new PaymentException(422, "nothing_to_refund", "The captured amount has already been refunded.");
                if (amount > remaining)
                    throw new PaymentException(422, "refund_exceeds_captured", $"Only {remaining.ToString("F2", CultureInfo.InvariantCulture)} of the captured amount can still be refunded.");
                row = new PaymentRefund { PaymentId = payment.Id, IdempotencyKey = key, Amount = amount, Reason = body.Reason is { Length: > 255 } r ? r[..255] : body.Reason };
                payment.Refunds.Add(row);
                await _db.SaveChangesAsync(ct);
            }
            else
            {
                if (body.Amount is { } asked && asked != row.Amount)
                    throw new PaymentException(409, "idempotency_key_reused", "This idempotency key was already used for a refund of a different amount.");
                if (row.Status is not ("Failed" or "Requested"))
                    return Result(order, payment, row);     // a repeat: same refund, no second call
                if (row.Status == "Failed")
                {
                    // the earlier attempt was refused; a later request under the same key is a fresh attempt
                    var remaining = captured - Refunded(payment);
                    if (row.Amount > remaining) throw new PaymentException(422, "refund_exceeds_captured", "The refund no longer fits the remaining captured amount.");
                    row.Attempt++;
                    row.Status = "Requested";
                    await _db.SaveChangesAsync(ct);
                }
            }

            // Requested: either never sent or outcome unknown - read first
            if (row.RefundId is null && payment.PayPalOrderId is not null)
            {
                var hit = await FindRefund(payment.PayPalOrderId, custom, row.Amount, ct);
                if (hit is not null) { await SaveRefund(order, payment, row, hit, ct); return Result(order, payment, row); }
            }

            try
            {
                var refund = await _paypal.RefundCapture(payment.CaptureId, row.Amount, custom, $"{custom}-{row.Attempt}", ct);
                await SaveRefund(order, payment, row, refund, ct);
            }
            catch (PayPalException ex) when (ex.OutcomeUnknown)
            {
                var hit = payment.PayPalOrderId is null ? null : await FindRefund(payment.PayPalOrderId, custom, row.Amount, ct);
                if (hit is null) throw PaymentMethodService.Map(ex); // row stays Requested; it counts against the cap
                await SaveRefund(order, payment, row, hit, ct);
            }
            catch (PayPalException ex)
            {
                row.Status = "Failed";
                await _db.SaveChangesAsync(ct);
                throw PaymentMethodService.Map(ex);
            }
            return Result(order, payment, row);
        }, ct);
    }

    private async Task<Refund?> FindRefund(string payPalOrderId, string custom, decimal amount, CancellationToken ct)
    {
        try
        {
            var read = await _paypal.GetOrder(payPalOrderId, ct);
            return read?.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? [])
                .FirstOrDefault(x => x.Id is not null && x.CustomId == custom && PayPalGateway.Parse(x.Amount) == amount);
        }
        catch (PayPalException) { return null; }
    }

    private async Task SaveRefund(Order order, Payment payment, PaymentRefund row, Refund refund, CancellationToken ct)
    {
        row.RefundId = refund.Id;
        row.Status = refund.Status?.Value ?? "Pending";
        if (refund.Status == RefundStatus.Failed || refund.Status == RefundStatus.Cancelled)
        {
            await _db.SaveChangesAsync(ct);
            throw new PaymentException(422, "refund_failed", $"PayPal could not complete the refund (status {refund.Status.Value}).");
        }
        var total = Refunded(payment);
        order.SetStatus(total >= (payment.CapturedAmount ?? 0) ? OrderState.Refunded : OrderState.PartiallyRefunded);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} refund {RefundId} {Status} amount {Amount}", order.Id, refund.Id, row.Status, row.Amount);
    }

    private static RefundResult Result(Order order, Payment payment, PaymentRefund row)
    {
        var refunded = Refunded(payment);
        return new RefundResult(order.Id, row.RefundId, row.Status, row.Amount, refunded, (payment.CapturedAmount ?? 0) - refunded, row.IdempotencyKey);
    }
}
