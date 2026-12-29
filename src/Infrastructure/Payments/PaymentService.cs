using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using PayPalServerSdk.Models;
using Order = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using Address = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed class PaymentService : IPaymentService
{
    // Callers of one key take turns inside this process; PayPal's own record (request ids, reads) settles the rest.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Turns = new();

    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(180);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalGateway paypal, ILogger<PaymentService> log)
    {
        _db = db; _paypal = paypal; _log = log;
    }

    // ================================================================= helpers

    private async Task<T> Exclusive<T>(string key, Func<CancellationToken, Task<T>> work, CancellationToken caller, TimeSpan budget)
    {
        // Writes run on the budget alone: a caller that hangs up must not cut a PayPal write mid-flight.
        using var cts = new CancellationTokenSource(budget);
        var turn = Turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        try { await turn.WaitAsync(cts.Token); }
        catch (OperationCanceledException) { throw new PaymentException(PaymentFailure.Upstream, "Another request for the same payment is still running; try again shortly."); }
        try { return await Translate(() => work(cts.Token)); }
        finally { turn.Release(); }
    }

    private static async Task<T> Translate<T>(Func<Task<T>> work)
    {
        try { return await work(); }
        catch (ProviderFailure f) { throw ToPaymentException(f); }
        catch (OperationCanceledException) { throw new PaymentException(PaymentFailure.Upstream, "The payment operation timed out; repeat the request to settle it."); }
    }

    private static PaymentException ToPaymentException(ProviderFailure f)
    {
        if (f.UnknownOutcome || f.Status is null || f.Status >= 500 || f.Status is 401 or 403 or 429)
            return new(PaymentFailure.Upstream, "PayPal is temporarily unavailable or did not answer; the request can be repeated safely.", f);
        if (f.Status == 404) return new(PaymentFailure.NotFound, $"PayPal could not find the referenced payment object ({f.Describe()}).", f);
        if (f.Status == 409) return new(PaymentFailure.Conflict, $"PayPal rejected the request because of the payment's state ({f.Describe()}).", f);
        if (f.Status == 400) return new(PaymentFailure.Invalid, $"PayPal rejected the request: {f.Describe()}.", f);
        return new(PaymentFailure.Declined, $"PayPal declined the request: {f.Describe()}.", f);
    }

    private static string KeyHash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32].ToLowerInvariant();

    private static decimal Round(decimal d) => Math.Round(d, 2, MidpointRounding.AwayFromZero);

    private async Task<Order> LoadOrderAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Another shopper's order is indistinguishable from a missing one.
        if (order is null || (buyerId is not null && order.BuyerId != buyerId))
            throw new PaymentException(PaymentFailure.NotFound, $"Order {orderId} was not found.");
        return order;
    }

    private Task<Payment?> LoadPaymentAsync(int orderId, CancellationToken ct) =>
        _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

    private OrderView ToView(Order order, Payment? payment)
    {
        var view = new OrderView
        {
            OrderId = order.Id,
            Status = order.State.ToString(),
            OrderDate = order.OrderDate,
            Total = Round(order.Total()),
            Currency = payment?.Currency ?? _paypal.Currency,
            Items = order.OrderItems.Select(i => new OrderItemView
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Units = i.Units
            }).ToList()
        };
        if (payment is not null)
        {
            var refunds = payment.Refunds.OrderBy(r => r.Id).Select(r => ToRefundView(order.Id, payment, r)).ToList();
            view.Payment = new PaymentView
            {
                Status = payment.Status,
                Currency = payment.Currency,
                Amount = payment.Amount,
                PayPalOrderId = payment.PayPalOrderId,
                AuthorizationId = payment.AuthorizationId,
                AuthorizationStatus = payment.AuthorizationStatus,
                AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
                CaptureId = payment.CaptureId,
                CaptureStatus = payment.CaptureStatus,
                CapturedAmount = payment.CapturedAmount,
                PayPalFee = payment.PayPalFee,
                NetAmount = payment.NetAmount,
                TotalRefunded = payment.Refunds.Where(r => r.CountsAgainstCapture).Sum(r => r.Amount),
                CardBrand = payment.SavedCardBrand,
                CardLastDigits = payment.SavedCardLastDigits,
                FailureReason = payment.FailureReason,
                Refunds = refunds
            };
        }
        return view;
    }

    private static RefundView ToRefundView(int orderId, Payment p, PaymentRefund r)
    {
        var total = p.Refunds.Where(x => x.CountsAgainstCapture).Sum(x => x.Amount);
        return new RefundView
        {
            RefundId = r.Id, OrderId = orderId, IdempotencyKey = r.CallerKey, PayPalRefundId = r.PayPalRefundId,
            Status = r.Status, Amount = r.Amount, Currency = p.Currency, TotalRefunded = total,
            RemainingRefundable = Math.Max(0, (p.CapturedAmount ?? 0) - total)
        };
    }

    private static string InvoiceId(int orderId) => $"ESHOP-{orderId}";
    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

    // ================================================================= orders

    public async Task<OrderView> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLine> lines, ShippingAddress? address, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0 || lines.Any(l => l.Quantity <= 0 || l.Quantity > 1000))
            throw new PaymentException(PaymentFailure.Invalid, "An order needs at least one item and every quantity must be between 1 and 1000.");

        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => (Id: g.Key, Qty: g.Sum(l => l.Quantity))).ToList();
        var ids = merged.Select(m => m.Id).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(PaymentFailure.Invalid, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = merged.Select(m =>
        {
            var c = catalog.First(x => x.Id == m.Id);
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "n/a" : c.PictureUri), c.Price, m.Qty);
        }).ToList();

        var ship = new Address(
            string.IsNullOrWhiteSpace(address?.Street) ? "Not provided" : address!.Street!,
            string.IsNullOrWhiteSpace(address?.City) ? "Not provided" : address!.City!,
            address?.State ?? "",
            string.IsNullOrWhiteSpace(address?.Country) ? "Not provided" : address!.Country!,
            string.IsNullOrWhiteSpace(address?.ZipCode) ? "00000" : address!.ZipCode!);
        var order = new Order(buyerId, ship, items);
        if (Round(order.Total()) <= 0)
            throw new PaymentException(PaymentFailure.Invalid, "The order total must be greater than zero.");
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return ToView(order, null);
    }

    public async Task<IReadOnlyList<OrderView>> GetOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => ToView(o, payments.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    // ================================================================= pay (authorize)

    public Task<OrderView> PayWithCardAsync(string buyerId, int orderId, CardDetails card, CancellationToken ct)
    {
        var (number, expiry) = ValidateCard(card);
        var request = new CardRequest
        {
            Name = card.Name,
            Number = number,
            Expiry = expiry,
            SecurityCode = card.SecurityCode?.Trim()
        };
        return PayAsync(buyerId, orderId, request, null, ct);
    }

    public async Task<OrderView> PayWithSavedCardAsync(string buyerId, int orderId, int paymentMethodId, CancellationToken ct)
    {
        var method = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId && !m.Deleted, ct);
        if (method is null)
            throw new PaymentException(PaymentFailure.NotFound, $"Saved card {paymentMethodId} was not found.");
        return await PayAsync(buyerId, orderId, new CardRequest { VaultId = method.VaultId }, method, ct);
    }

    private Task<OrderView> PayAsync(string buyerId, int orderId, CardRequest card, SavedPaymentMethod? saved, CancellationToken ct) =>
        Exclusive($"order:{orderId}", async t =>
        {
            var order = await LoadOrderAsync(orderId, buyerId, t);
            var payment = await LoadPaymentAsync(orderId, t);

            // A double click: the hold already exists, that is the success.
            if (payment?.AuthorizationId is not null && payment.Status is PaymentStatus.Authorized or PaymentStatus.Captured)
                return ToView(order, payment);
            if (order.State != OrderState.AwaitingPayment)
                throw new PaymentException(PaymentFailure.Conflict, $"Order {orderId} is {order.State} and cannot be paid.");

            var total = Round(order.Total());
            if (total <= 0) throw new PaymentException(PaymentFailure.Invalid, "The order total must be greater than zero.");

            if (payment is null)
            {
                payment = new Payment { OrderId = orderId, BuyerId = buyerId, Currency = _paypal.Currency, Amount = total };
                _db.Payments.Add(payment);
            }
            payment.Amount = total;
            payment.Currency = _paypal.Currency;
            payment.Status = PaymentStatus.Pending;
            await _db.SaveChangesAsync(t);

            var requestKey = $"eshop-{orderId}-{payment.Nonce}-pay-{payment.Attempt}";
            CardAuthResult result;
            try
            {
                result = await _paypal.AuthorizeCardAsync(requestKey, InvoiceId(orderId), total, card, t);
            }
            catch (ProviderFailure f)
            {
                if (!f.UnknownOutcome)
                {
                    payment.Attempt++; // a retry after a refusal is a new attempt, a repeat of an unknown outcome is not
                    payment.Status = PaymentStatus.Failed;
                    payment.FailureReason = Truncate(f.Describe(), 900);
                    await _db.SaveChangesAsync(CancellationToken.None);
                }
                throw;
            }

            payment.PayPalOrderId = result.PayPalOrderId;
            payment.PayPalOrderStatus = result.OrderStatus;
            payment.SavedCardBrand = result.CardBrand ?? saved?.Brand;
            payment.SavedCardLastDigits = result.CardLastDigits ?? saved?.LastDigits;

            if (result.ActionRequired)
            {
                payment.Attempt++;
                payment.Status = PaymentStatus.Failed;
                payment.FailureReason = "PayPal requires a browser approval (e.g. 3-D Secure) for this card; that is not supported.";
                await _db.SaveChangesAsync(CancellationToken.None);
                throw new PaymentException(PaymentFailure.ActionRequired, payment.FailureReason);
            }

            var auth = result.Authorization;
            if (auth is null || auth.Status is "DENIED" or "VOIDED")
            {
                payment.Attempt++;
                payment.Status = PaymentStatus.Failed;
                payment.FailureReason = $"PayPal did not authorize the payment (order status {result.OrderStatus}).";
                await _db.SaveChangesAsync(CancellationToken.None);
                throw new PaymentException(PaymentFailure.Declined, payment.FailureReason);
            }
            if (auth.Amount is { } held && held != total)
            {
                // Never keep a hold that differs from the order total.
                _log.LogError("Authorization {AuthorizationId} amount {Held} differs from order {OrderId} total {Total}; voiding", auth.Id, held, orderId, total);
                try { await _paypal.VoidAsync($"eshop-{orderId}-void-mismatch-{auth.Id}", auth.Id, t); } catch (ProviderFailure) { }
                payment.Attempt++;
                payment.Status = PaymentStatus.Failed;
                payment.FailureReason = "PayPal held an amount different from the order total; the hold was released.";
                await _db.SaveChangesAsync(CancellationToken.None);
                throw new PaymentException(PaymentFailure.Upstream, payment.FailureReason);
            }

            payment.AuthorizationId = auth.Id;
            payment.AuthorizationStatus = auth.Status;
            payment.AuthorizedAt = auth.CreatedAt ?? DateTimeOffset.UtcNow;
            payment.AuthorizationExpiresAt = auth.ExpiresAt;
            payment.Status = PaymentStatus.Authorized;
            payment.FailureReason = null;
            order.MarkAuthorized();
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrderId} authorization={AuthorizationId}", orderId, payment.PayPalOrderId, payment.AuthorizationId);
            return ToView(order, payment);
        }, ct, WriteBudget);

    private static (string Number, string Expiry) ValidateCard(CardDetails card)
    {
        var number = new string((card.Number ?? "").Where(char.IsDigit).ToArray());
        if (number.Length is < 12 or > 19) throw new PaymentException(PaymentFailure.Invalid, "The card number is not valid.");
        var sec = card.SecurityCode?.Trim() ?? "";
        if (sec.Length is < 3 or > 4 || !sec.All(char.IsDigit)) throw new PaymentException(PaymentFailure.Invalid, "The security code is not valid.");
        return (number, NormalizeExpiry(card.Expiry));
    }

    private static string NormalizeExpiry(string? raw)
    {
        var s = (raw ?? "").Trim();
        string? y = null, m = null;
        var parts = s.Split('-', '/');
        if (parts.Length == 2)
        {
            if (parts[0].Length == 4) { y = parts[0]; m = parts[1]; }
            else { m = parts[0]; y = parts[1].Length == 2 ? "20" + parts[1] : parts[1]; }
        }
        if (y?.Length != 4 || m is null || !int.TryParse(m, out var mm) || mm is < 1 or > 12 || !int.TryParse(y, out _))
            throw new PaymentException(PaymentFailure.Invalid, "The card expiry must look like YYYY-MM.");
        return $"{y}-{mm:00}";
    }

    // ================================================================= fulfil (capture)

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken ct) =>
        Exclusive($"order:{orderId}", async t =>
        {
            var order = await LoadOrderAsync(orderId, null, t);
            var payment = await LoadPaymentAsync(orderId, t);
            if (payment?.CaptureId is not null && order.State is OrderState.Fulfilled or OrderState.PartiallyRefunded or OrderState.Refunded)
                return ToView(order, payment); // already done
            if (order.State != OrderState.Authorized || payment?.AuthorizationId is null)
                throw new PaymentException(PaymentFailure.Conflict, $"Order {orderId} is {order.State}; only an order with an authorized payment can be fulfilled.");

            var total = payment.Amount;
            var key = $"eshop-{orderId}-{payment.Nonce}-capture";
            var authId = payment.AuthorizationId;

            // Settle anything an earlier, interrupted attempt already did.
            var current = await _paypal.GetAuthorizationAsync(authId, t);
            if (current.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
            {
                var found = await _paypal.FindOrderPaymentsAsync(payment.PayPalOrderId!, t);
                if (found.CaptureId is not null)
                    return await RecordCaptureAsync(order, payment, await _paypal.GetCaptureAsync(found.CaptureId, t));
            }
            if (current.Status is "VOIDED" or "DENIED")
                throw OperatorAction(orderId, authId, $"the authorization is {current.Status}");

            if (current.ExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow)
                authId = await RenewAsync(order, payment, authId, $"it expired at {exp:u}", t);

            CaptureInfo capture;
            try
            {
                capture = await _paypal.CaptureAsync(key, authId, total, InvoiceId(orderId), t);
            }
            catch (ProviderFailure f) when (f.HasIssue("EXPIRED"))
            {
                // Went stale between the check and the capture: renew, then capture once more.
                authId = await RenewAsync(order, payment, authId, "PayPal reported it as expired", t);
                capture = await _paypal.CaptureAsync(key + "-" + KeyHash(authId), authId, total, InvoiceId(orderId), t);
            }
            catch (ProviderFailure f) when (!f.UnknownOutcome && f.Status is 409 or 422)
            {
                // Maybe an earlier attempt captured it: look before reporting a refusal.
                var found = await _paypal.FindOrderPaymentsAsync(payment.PayPalOrderId!, t);
                if (found.CaptureId is null) throw;
                capture = await _paypal.GetCaptureAsync(found.CaptureId, t);
            }
            return await RecordCaptureAsync(order, payment, capture);
        }, ct, WriteBudget);

    private async Task<string> RenewAsync(Order order, Payment payment, string authId, string why, CancellationToken t)
    {
        _log.LogWarning("Order {OrderId}: authorization {AuthorizationId} is stale ({Why}); reauthorizing", order.Id, authId, why);
        if (payment.AuthorizedAt is { } at && DateTimeOffset.UtcNow - at > TimeSpan.FromDays(29))
            throw OperatorAction(order.Id, authId, "it is older than 29 days, the limit for renewing a hold");
        try
        {
            var renewed = await _paypal.ReauthorizeAsync($"eshop-{order.Id}-{payment.Nonce}-reauth-{authId}", authId, payment.Amount, t);
            payment.PreviousAuthorizationIds = Truncate((payment.PreviousAuthorizationIds + " " + authId).Trim(), 990);
            payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizedAt = DateTimeOffset.UtcNow;
            payment.AuthorizationExpiresAt = renewed.ExpiresAt;
            await _db.SaveChangesAsync(CancellationToken.None);
            return renewed.Id;
        }
        catch (ProviderFailure f) when (!f.UnknownOutcome && f.Status is >= 400 and < 500 && f.Status is not (401 or 403 or 429))
        {
            throw OperatorAction(order.Id, authId, $"PayPal refused to renew it ({f.Describe()})");
        }
    }

    private static PaymentException OperatorAction(int orderId, string authId, string why) =>
        new(PaymentFailure.Conflict,
            $"Order {orderId} cannot be fulfilled: authorization {authId} is no longer usable because {why}. " +
            $"The held funds cannot be renewed. Cancel the order (POST /api/orders/{orderId}/cancel) and have the shopper place and pay a new order.");

    private async Task<OrderView> RecordCaptureAsync(Order order, Payment payment, CaptureInfo c)
    {
        payment.CaptureId = c.Id;
        payment.CaptureStatus = c.Status;
        payment.CapturedAt ??= DateTimeOffset.UtcNow;
        payment.CapturedAmount = c.Amount ?? payment.Amount;
        payment.PayPalFee = c.Fee;
        payment.NetAmount = c.Net;
        payment.AuthorizationStatus = "CAPTURED";
        payment.Status = PaymentStatus.Captured;
        order.MarkFulfilled();
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} fulfilled: capture={CaptureId} status={Status}", order.Id, c.Id, c.Status);
        return ToView(order, payment);
    }

    // ================================================================= cancel (void)

    public Task<OrderView> CancelAsync(int orderId, CancellationToken ct) =>
        Exclusive($"order:{orderId}", async t =>
        {
            var order = await LoadOrderAsync(orderId, null, t);
            var payment = await LoadPaymentAsync(orderId, t);
            switch (order.State)
            {
                case OrderState.Cancelled:
                    return ToView(order, payment);
                case OrderState.AwaitingPayment:
                    order.MarkCancelled();
                    if (payment is not null) payment.Status = PaymentStatus.Voided;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return ToView(order, payment);
                case OrderState.Authorized when payment?.AuthorizationId is not null:
                    var key = $"eshop-{orderId}-{payment.Nonce}-void-{payment.AuthorizationId}";
                    AuthorizationInfo info;
                    try
                    {
                        info = await _paypal.VoidAsync(key, payment.AuthorizationId, t);
                    }
                    catch (ProviderFailure f) when (!f.UnknownOutcome && f.Status is 409 or 422)
                    {
                        info = await _paypal.GetAuthorizationAsync(payment.AuthorizationId, t);
                        if (info.Status != "VOIDED") throw;
                    }
                    payment.AuthorizationStatus = info.Status;
                    payment.Status = PaymentStatus.Voided;
                    order.MarkCancelled();
                    await _db.SaveChangesAsync(CancellationToken.None);
                    _log.LogInformation("Order {OrderId} cancelled; authorization {AuthorizationId} {Status}", orderId, payment.AuthorizationId, info.Status);
                    return ToView(order, payment);
                default:
                    throw new PaymentException(PaymentFailure.Conflict,
                        $"Order {orderId} is {order.State}; it can no longer be cancelled. Use POST /api/orders/{orderId}/refunds to return a fulfilled order.");
            }
        }, ct, WriteBudget);

    // ================================================================= refunds

    public Task<RefundView> RefundAsync(string buyerId, int orderId, string idempotencyKey, decimal? amount, string? reason, CancellationToken ct)
    {
        idempotencyKey = (idempotencyKey ?? "").Trim();
        if (idempotencyKey.Length is 0 or > 120)
            throw new PaymentException(PaymentFailure.Invalid, "An idempotency key of 1 to 120 characters is required.");
        if (amount is { } a && (a <= 0 || Round(a) != a))
            throw new PaymentException(PaymentFailure.Invalid, "The refund amount must be positive with at most two decimals.");

        return Exclusive($"order:{orderId}", async t =>
        {
            var order = await LoadOrderAsync(orderId, buyerId, t);
            var payment = await LoadPaymentAsync(orderId, t);
            if (payment?.CaptureId is null)
                throw new PaymentException(PaymentFailure.Conflict, $"Order {orderId} has no captured payment to refund.");

            var existing = payment.Refunds.FirstOrDefault(r => r.CallerKey == idempotencyKey);
            if (existing is not null)
            {
                if (amount is { } req && req != existing.Amount)
                    throw new PaymentException(PaymentFailure.Conflict, "That idempotency key was already used for a refund of a different amount.");
                if (existing.PayPalRefundId is null)
                    existing = await SettleRefundAsync(order, payment, existing, t); // an earlier attempt was cut off
                return ToRefundView(orderId, payment, existing);
            }

            var refunded = payment.Refunds.Where(r => r.CountsAgainstCapture).Sum(r => r.Amount);
            var remaining = (payment.CapturedAmount ?? 0) - refunded;
            if (remaining <= 0)
                throw new PaymentException(PaymentFailure.Conflict, $"Order {orderId} is already fully refunded.");
            var toRefund = amount ?? remaining;
            if (toRefund > remaining)
                throw new PaymentException(PaymentFailure.Conflict, $"Cannot refund {toRefund:0.00}: only {remaining:0.00} of the captured {payment.CapturedAmount:0.00} remains refundable.");

            var row = new PaymentRefund { PaymentId = payment.Id, CallerKey = idempotencyKey, Amount = toRefund, Reason = reason == null ? null : Truncate(reason, 400) };
            payment.Refunds.Add(row);
            await _db.SaveChangesAsync(t);
            row = await SettleRefundAsync(order, payment, row, t);
            return ToRefundView(orderId, payment, row);
        }, ct, WriteBudget);
    }

    private async Task<PaymentRefund> SettleRefundAsync(Order order, Payment payment, PaymentRefund row, CancellationToken t)
    {
        var requestKey = $"eshop-{order.Id}-{payment.Nonce}-refund-{KeyHash(row.CallerKey)}";
        try
        {
            // Replaying the same request id under the same key returns PayPal's original refund.
            var r = await _paypal.RefundAsync(requestKey, payment.CaptureId!, row.Amount, $"eshop-refund-{row.Id}", row.Reason, t);
            row.PayPalRefundId = r.Id;
            row.Status = r.Status;
        }
        catch (ProviderFailure f) when (!f.UnknownOutcome && f.Status is >= 400 and < 500 && f.Status is not (401 or 403 or 429))
        {
            row.Status = "FAILED"; // frees the amount; the caller may retry under a new key
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        var total = payment.Refunds.Where(x => x.CountsAgainstCapture).Sum(x => x.Amount);
        order.MarkRefunded(total >= (payment.CapturedAmount ?? 0));
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} refund {RefundId} {Status} amount={Amount}", order.Id, row.PayPalRefundId, row.Status, row.Amount);
        return row;
    }

    // ================================================================= saved cards

    private static string Describe(string? brand, string last) => $"{(string.IsNullOrEmpty(brand) ? "Card" : Pretty(brand))} ending in {last}";
    private static string Pretty(string b) => b.Length <= 1 ? b : char.ToUpperInvariant(b[0]) + b[1..].ToLowerInvariant().Replace('_', ' ');

    private static SavedCardView ToView(SavedPaymentMethod m) => new()
    {
        PaymentMethodId = m.Id, Brand = m.Brand, LastDigits = m.LastDigits, Expiry = m.Expiry,
        Description = Describe(m.Brand, m.LastDigits)
    };

    public Task<SavedCardView> SaveCardAsync(string buyerId, CardDetails card, string? idempotencyKey, CancellationToken ct)
    {
        var (number, expiry) = ValidateCard(card);
        var last4 = number[^4..];
        var saveKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();
        if (saveKey is { Length: > 120 }) throw new PaymentException(PaymentFailure.Invalid, "The idempotency key is too long.");

        return Exclusive($"cards:{buyerId}", async t =>
        {
            var mine = _db.SavedPaymentMethods.Where(m => m.BuyerId == buyerId && !m.Deleted);
            // The same save request, or the same card saved again, is answered with the card already held.
            var existing = saveKey is null ? null : await mine.FirstOrDefaultAsync(m => m.SaveKey == saveKey, t);
            existing ??= await mine.FirstOrDefaultAsync(m => m.LastDigits == last4 && m.Expiry == expiry, t);
            if (existing is not null) return ToView(existing);

            var requestKey = $"eshop-card-{KeyHash(buyerId + "|" + (saveKey ?? Guid.NewGuid().ToString("N")))}";
            var vaulted = await _paypal.VaultCardAsync(requestKey, buyerId, new SetupTokenRequestCard
            {
                Name = card.Name,
                Number = number,
                Expiry = expiry,
                SecurityCode = card.SecurityCode!.Trim()
            }, t);

            var row = new SavedPaymentMethod
            {
                BuyerId = buyerId, VaultId = vaulted.VaultId, Brand = vaulted.Brand,
                LastDigits = string.IsNullOrEmpty(vaulted.LastDigits) ? last4 : vaulted.LastDigits,
                Expiry = vaulted.Expiry ?? expiry, SaveKey = saveKey
            };
            _db.SavedPaymentMethods.Add(row);
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogInformation("Saved card {PaymentMethodId} (vault {VaultId})", row.Id, row.VaultId);
            return ToView(row);
        }, ct, WriteBudget);
    }

    public async Task<IReadOnlyList<SavedCardView>> GetSavedCardsAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(m => m.BuyerId == buyerId && !m.Deleted).OrderBy(m => m.Id).ToListAsync(ct))
            .Select(ToView).ToList();

    public Task DeleteSavedCardAsync(string buyerId, int paymentMethodId, CancellationToken ct) =>
        Exclusive($"cards:{buyerId}", async t =>
        {
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId, t);
            if (row is null || (row.Deleted && row.RemovedFromPayPal))
                throw new PaymentException(PaymentFailure.NotFound, $"Saved card {paymentMethodId} was not found.");
            // Unusable first, then removed at PayPal; a failure at PayPal leaves it retryable.
            row.Deleted = true;
            await _db.SaveChangesAsync(CancellationToken.None);
            await _paypal.DeleteVaultedCardAsync(row.VaultId, t);
            row.RemovedFromPayPal = true;
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }, ct, WriteBudget);

    // ================================================================= reconciliation

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(PaymentFailure.Invalid, "'to' must be later than 'from'.");
        if (to - from > TimeSpan.FromDays(366)) throw new PaymentException(PaymentFailure.Invalid, "The range may not exceed 366 days.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ReconcileBudget);
        var report = new ReconciliationReport { From = from, To = to, Complete = true };
        var txns = new Dictionary<string, TransactionInformation>();
        string? oldestRefresh = null;
        var okPages = 0;

        try
        {
            // PayPal searches at most 31 days at a time: walk the range window by window, every page of each.
            var windowSize = TimeSpan.FromDays(30);
            for (var start = from; start < to; start += windowSize)
            {
                var end = start + windowSize < to ? start + windowSize : to;
                report.Windows++;
                try
                {
                    var page = 1; var totalPages = 1;
                    while (page <= totalPages)
                    {
                        var res = await _paypal.SearchTransactionsAsync(start, end, page, cts.Token);
                        totalPages = res.TotalPages;
                        report.PagesFetched++; okPages++;
                        foreach (var tx in res.Transactions)
                            txns.TryAdd($"{tx.TransactionId}|{tx.TransactionEventCode}", tx);
                        if (res.LastRefreshed is not null && (oldestRefresh is null || string.CompareOrdinal(res.LastRefreshed, oldestRefresh) < 0))
                            oldestRefresh = res.LastRefreshed;
                        page++;
                    }
                }
                catch (ProviderFailure f)
                {
                    report.Complete = false;
                    report.Warnings.Add($"{start:u}..{end:u}: PayPal search failed ({f.Describe()}); results for this window are incomplete.");
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            report.Complete = false;
            report.Warnings.Add("The reconciliation time budget ended before every window was read.");
        }
        if (okPages == 0 && !report.Complete)
            throw new PaymentException(PaymentFailure.Upstream, "PayPal's transaction search failed: " + report.Warnings.FirstOrDefault());

        report.LastRefreshed = oldestRefresh;
        report.PayPalTransactionCount = txns.Count;
        if (oldestRefresh is not null && DateTimeOffset.TryParse(oldestRefresh, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lr) && lr < to)
            report.Warnings.Add($"PayPal's reporting has only been refreshed up to {lr:u}; later activity may not be listed yet.");

        var payments = await _db.Payments.Include(p => p.Refunds).Where(p => p.PayPalOrderId != null).ToListAsync(ct);

        bool Refers(Payment p, TransactionInformation tx) =>
            (tx.TransactionId is { } id && (id == p.CaptureId || id == p.AuthorizationId || p.Refunds.Any(r => r.PayPalRefundId == id) ||
                                            (p.PreviousAuthorizationIds?.Contains(id, StringComparison.Ordinal) ?? false)))
            || (tx.PaypalReferenceId is { } rid && (rid == p.CaptureId || rid == p.AuthorizationId || rid == p.PayPalOrderId))
            || tx.CustomField == InvoiceId(p.OrderId) || tx.InvoiceId == InvoiceId(p.OrderId);

        var matchedPayments = new HashSet<int>();
        foreach (var tx in txns.Values.OrderBy(x => x.TransactionInitiationDate, StringComparer.Ordinal))
        {
            var p = payments.FirstOrDefault(x => Refers(x, tx));
            var entry = new ReconciledEntry
            {
                PayPalTransactionId = tx.TransactionId, PayPalEventCode = tx.TransactionEventCode, PayPalStatus = tx.TransactionStatus,
                PayPalAmount = tx.TransactionAmount?.Value, PayPalCurrency = tx.TransactionAmount?.CurrencyCode,
                PayPalDate = tx.TransactionInitiationDate, PayPalInvoiceId = tx.InvoiceId, OrderId = p?.OrderId,
                PayPalReference = tx.PaypalReferenceId
            };
            if (p is null) report.PayPalOnly.Add(entry);
            else { report.Matched.Add(entry); matchedPayments.Add(p.OrderId); }
        }

        bool InRange(DateTimeOffset? d) => d is { } x && x >= from && x <= to;
        var unmatched = payments.Where(p => !matchedPayments.Contains(p.OrderId) && p.AuthorizationId is not null &&
            (InRange(p.CreatedAt) || InRange(p.AuthorizedAt) || InRange(p.CapturedAt) || p.Refunds.Any(r => InRange(r.CreatedAt)))).ToList();
        var ids = unmatched.Select(p => p.OrderId).ToList();
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => ids.Contains(o.Id)).ToListAsync(ct);
        foreach (var p in unmatched)
            report.EShopOnly.Add(ToView(orders.First(o => o.Id == p.OrderId), p));
        return report;
    }
}
