using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PP = PayPalServerSdk.Models;
using PPE = PayPalServerSdk.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Order placement, authorize / capture / void / refund and saved cards, on top of <see cref="PayPalGateway"/>.
/// Every mutating flow takes an in-process turn per order (or per shopper) and then settles against the stored
/// PayPal ids and PayPal's own record, so double-clicks and dropped calls converge on one PayPal action.
/// </summary>
public partial class PaymentService
{
    private static readonly TimeSpan AuthorizationHonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthorizeAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLocks _locks;
    private readonly IUriComposer _uriComposer;
    private readonly TimeProvider _clock;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, KeyedLocks locks, IUriComposer uriComposer, ILogger<PaymentService> logger, TimeProvider? clock = null)
    {
        _db = db;
        _paypal = paypal;
        _locks = locks;
        _uriComposer = uriComposer;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    // ================================================================================================ orders

    public async Task<OrderDto> PlaceOrderAsync(string buyerId, PlaceOrderInput input)
    {
        if (input.Items is null || input.Items.Count == 0)
            throw new PaymentException(400, "invalid_request", "An order needs at least one item.");
        if (input.Items.Count > 100 || input.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "invalid_request", "Quantities must be between 1 and 1000 (at most 100 lines).");

        var wanted = input.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var catalog = await _db.CatalogItems.Where(c => wanted.Keys.Contains(c.Id)).ToListAsync();
        var missing = wanted.Keys.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(422, "unknown_catalog_item", "Unknown catalog item id(s): " + string.Join(", ", missing));

        var lines = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(c.PictureUri ?? "none")), c.Price, wanted[c.Id])).ToList();

        var a = input.ShipToAddress;
        var address = new Address(Or(a?.Street), Or(a?.City), a?.State ?? string.Empty, Or(a?.Country), Or(a?.ZipCode));
        var order = new Order(buyerId, address, lines);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} placed by {Buyer}, total {Total} {Currency}", order.Id, buyerId, Total(order), _paypal.Currency);
        return ToDto(order, null);

        static string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "n/a" : v.Trim();
    }

    public async Task<List<OrderDto>> MyOrdersAsync(string buyerId)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).AsNoTracking().ToListAsync();
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).AsNoTracking().ToListAsync();
        return orders.Select(o => ToDto(o, payments.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    // ================================================================================================ pay (authorize)

    public async Task<OrderDto> PayAsync(string buyerId, int orderId, PayInput input)
    {
        if ((input.Card is null) == string.IsNullOrWhiteSpace(input.PaymentMethodId))
            throw new PaymentException(400, "invalid_request", "Provide either card details or a paymentMethodId, not both and not neither.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadOrder(orderId, buyerId);
        var payment = await LoadPayment(orderId);

        // A repeat of a payment that already holds the money is the same success.
        if (payment?.AuthorizationId is not null && order.Status is OrderStatus.Authorized or OrderStatus.Captured or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            return ToDto(order, payment);
        if (order.Status != OrderStatus.AwaitingPayment)
            throw new PaymentException(409, "order_not_payable", $"The order is {order.Status} and can no longer be paid.");

        var total = Total(order);
        if (total <= 0) throw new PaymentException(422, "nothing_to_pay", "The order total is zero.");

        PP.CardRequest card;
        if (input.Card is not null)
        {
            card = BuildCard(input.Card);
        }
        else
        {
            await RequireOwnedSavedCard(buyerId, input.PaymentMethodId!.Trim());
            card = new PP.CardRequest { VaultId = input.PaymentMethodId.Trim() };
        }

        if (payment is null)
        {
            payment = new OrderPayment { OrderId = orderId, Currency = _paypal.Currency, Amount = total };
            _db.OrderPayments.Add(payment);
            await _db.SaveChangesAsync();
        }
        else if (payment.Amount != total)
        {
            payment.Amount = total; // the order is immutable once placed; this only happens on a currency/price re-read
        }

        // 1. PayPal order (reuse the stored one when a previous attempt got that far).
        PP.OrderAuthorizeResponse? authorized = null;
        if (payment.PayPalOrderId is not null)
        {
            var existing = await _paypal.GetOrder(payment.PayPalOrderId);
            var auth = FirstAuthorization(existing.PurchaseUnits);
            if (auth is not null && !IsVoidedOrDenied(auth.Status))
            {
                await AdoptAuthorization(order, payment, auth, existing.PaymentSource?.Card?.LastDigits, existing.PaymentSource?.Card?.Brand?.Value, existing.Status?.Value);
                return ToDto(order, payment);
            }
            if (existing.Status == PPE.OrderStatus.Voided || existing.Status == PPE.OrderStatus.Completed)
            {
                payment.Attempt++; payment.PayPalOrderId = null;
            }
        }

        if (payment.PayPalOrderId is null)
        {
            var created = await CallWithSettle(
                () => _paypal.CreateOrder(orderId, total, $"eshop-order-{payment.RequestSalt}-{payment.Attempt}"),
                null);
            var heldUnit = created.PurchaseUnits?.FirstOrDefault();
            if (heldUnit?.Amount is { } createdAmount && PayPalGateway.ParseMoney(createdAmount.Value) != total)
                throw new PaymentException(500, "amount_mismatch", "PayPal returned an order whose amount differs from the order total; nothing was authorized.");
            payment.PayPalOrderId = created.Id;
            payment.PayPalOrderStatus = created.Status?.Value;
            await _db.SaveChangesAsync();
        }

        // 2. Put the hold on the money.
        try
        {
            authorized = await _paypal.AuthorizeOrder(payment.PayPalOrderId!, $"eshop-auth-{payment.RequestSalt}-{payment.Attempt}", card);
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            // The hold may have landed: settle against PayPal's own record.
            var existing = await _paypal.GetOrder(payment.PayPalOrderId!);
            var auth = FirstAuthorization(existing.PurchaseUnits);
            if (auth is null || IsVoidedOrDenied(auth.Status)) throw;
            await AdoptAuthorization(order, payment, auth, existing.PaymentSource?.Card?.LastDigits, existing.PaymentSource?.Card?.Brand?.Value, existing.Status?.Value);
            return ToDto(order, payment);
        }
        catch (PaymentException ex) when (ex.StatusCode is 409 or 422)
        {
            // Declined / rejected: this PayPal order is spent; a retry (other card) starts a fresh one.
            var existing = await _paypal.GetOrder(payment.PayPalOrderId!);
            var auth = FirstAuthorization(existing.PurchaseUnits);
            if (auth is not null && !IsVoidedOrDenied(auth.Status))
            {
                await AdoptAuthorization(order, payment, auth, existing.PaymentSource?.Card?.LastDigits, existing.PaymentSource?.Card?.Brand?.Value, existing.Status?.Value);
                return ToDto(order, payment);
            }
            payment.Attempt++; payment.PayPalOrderId = null;
            await _db.SaveChangesAsync();
            throw new PaymentException(422, "payment_declined",
                ex.Issue is null ? ex.Message : $"The payment was not authorized ({ex.Issue}). {ex.Message}", ex.DebugId) { Issue = ex.Issue };
        }

        if (authorized.Status == PPE.OrderStatus.PayerActionRequired)
        {
            payment.PayPalOrderStatus = authorized.Status?.Value;
            payment.Attempt++; payment.PayPalOrderId = null;
            await _db.SaveChangesAsync();
            _logger.LogWarning("Order {OrderId}: PayPal asked for payer approval (PAYER_ACTION_REQUIRED); not supported", orderId);
            throw new PaymentException(409, "payer_action_required",
                "PayPal requires the shopper to approve this card payment in a browser (3-D Secure / payer action); that flow is not supported by this API.");
        }

        var authorization = FirstAuthorization(authorized.PurchaseUnits);
        if (authorization is null || IsVoidedOrDenied(authorization.Status))
            throw new PaymentException(422, "payment_declined", "PayPal did not authorize the payment.");

        if (PayPalGateway.ParseMoney(authorization.Amount?.Value) != total)
        {
            // Never leave a hold that differs from the order total.
            await TryVoid(authorization.Id!, orderId, payment.RequestSalt);
            throw new PaymentException(500, "amount_mismatch", "PayPal authorized an amount different from the order total; the hold was released.");
        }

        await AdoptAuthorization(order, payment, authorization, authorized.PaymentSource?.Card?.LastDigits, authorized.PaymentSource?.Card?.Brand?.Value, authorized.Status?.Value);
        return ToDto(order, payment);
    }

    private async Task AdoptAuthorization(Order order, OrderPayment payment, PP.AuthorizationWithAdditionalData auth, string? last, string? brand, string? orderStatus)
    {
        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status?.Value;
        payment.AuthorizationCreatedAt = ParseTime(auth.CreateTime) ?? _clock.GetUtcNow();
        payment.AuthorizationExpiresAt = ParseTime(auth.ExpirationTime);
        payment.PayPalOrderStatus = orderStatus ?? payment.PayPalOrderStatus;
        payment.CardLastDigits = last ?? payment.CardLastDigits;
        payment.CardBrand = brand ?? payment.CardBrand;
        order.SetStatus(OrderStatus.Authorized);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId}, {Amount} {Currency}",
            order.Id, payment.PayPalOrderId, payment.AuthorizationId, payment.Amount, payment.Currency);
    }

    // ================================================================================================ fulfil (capture)

    public async Task<OrderDto> FulfilAsync(int orderId)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadOrder(orderId, null);
        var payment = await LoadPayment(orderId);

        if (order.Status is OrderStatus.Captured or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            return ToDto(order, payment); // already fulfilled: the same success
        if (order.Status != OrderStatus.Authorized || payment?.AuthorizationId is null)
            throw new PaymentException(409, "order_not_authorized", $"The order is {order.Status}; only an authorized order can be fulfilled.");

        var authId = payment.AuthorizationId;
        var now = _clock.GetUtcNow();
        var auth = await _paypal.GetAuthorization(authId);
        var status = auth.Status?.Value;
        if (auth.Status == PPE.AuthorizationStatus.Voided)
            throw new PaymentException(409, "authorization_voided", "The payment authorization was voided; the shopper must pay again.");
        if (auth.Status == PPE.AuthorizationStatus.Captured)
        {
            // Captured at PayPal but not recorded here (earlier call died): adopt.
            var found = await FindCapture(payment.PayPalOrderId!);
            if (found is not null) { await RecordCapture(order, payment, found); return ToDto(order, payment); }
        }

        var created = ParseTime(auth.CreateTime) ?? payment.AuthorizationCreatedAt ?? now;
        var expires = ParseTime(auth.ExpirationTime) ?? payment.AuthorizationExpiresAt;
        payment.AuthorizationStatus = status;
        payment.AuthorizationCreatedAt = created;
        payment.AuthorizationExpiresAt = expires;

        // A hold older than the honor period has to be renewed first.
        string? renewalNote = null;
        if (now - created > AuthorizationHonorPeriod)
        {
            if ((expires is not null && expires < now) || now - created > MaxReauthorizeAge)
            {
                await _db.SaveChangesAsync();
                throw Expired(orderId, created, expires, "it is past the 29-day renewal window");
            }
            try
            {
                var re = await _paypal.Reauthorize(authId, payment.Amount, $"eshop-reauth-{payment.RequestSalt}-{payment.Reauthorizations + 1}");
                if (!string.IsNullOrEmpty(re.Id)) authId = re.Id;
                payment.AuthorizationId = authId;
                payment.AuthorizationCreatedAt = ParseTime(re.CreateTime) ?? now;
                payment.AuthorizationExpiresAt = ParseTime(re.ExpirationTime);
                payment.AuthorizationStatus = re.Status?.Value;
                payment.Reauthorizations++;
                await _db.SaveChangesAsync();
                _logger.LogWarning("Order {OrderId}: stale authorization renewed, new authorization {AuthorizationId}", orderId, authId);
            }
            catch (PaymentException ex) when (ex.StatusCode is 409 or 422)
            {
                // PayPal refused the renewal: try the capture on the old hold; if that fails too the operator is told why.
                renewalNote = $"renewal was refused by PayPal ({ex.Issue ?? ex.Message})";
                _logger.LogWarning("Order {OrderId}: reauthorization refused: {Issue}", orderId, ex.Issue);
            }
        }

        PP.CapturedPayment captured;
        try
        {
            captured = await _paypal.Capture(authId, payment.Amount, $"eshop-capture-{payment.RequestSalt}");
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown || ex.StatusCode is 409 or 422)
        {
            var found = await FindCapture(payment.PayPalOrderId!);
            if (found is not null) { await RecordCapture(order, payment, found); return ToDto(order, payment); }
            if (ex.OutcomeUnknown) throw;
            if (renewalNote is not null || ex.Issue is "AUTHORIZATION_VOIDED" or "AUTHORIZATION_EXPIRED" or "AUTH_EXPIRED")
                throw Expired(orderId, payment.AuthorizationCreatedAt, payment.AuthorizationExpiresAt, renewalNote ?? $"PayPal reports {ex.Issue}");
            throw new PaymentException(409, "capture_refused", $"PayPal refused to capture the payment ({ex.Issue ?? ex.Message}).", ex.DebugId) { Issue = ex.Issue };
        }

        if (captured.Status == PPE.CaptureStatus.Declined || captured.Status == PPE.CaptureStatus.Failed)
            throw new PaymentException(409, "capture_declined", $"PayPal declined the capture ({captured.Status?.Value}).");

        await RecordCapture(order, payment, captured);
        return ToDto(order, payment);
    }

    private PaymentException Expired(int orderId, DateTimeOffset? created, DateTimeOffset? expires, string why) =>
        new(409, "authorization_expired",
            $"Order {orderId}: the PayPal authorization (placed {created:u}{(expires is null ? "" : $", expiry {expires:u}")}) can no longer be renewed or captured — {why}. " +
            "Cancel this order and ask the shopper to place and pay a new order; no money has been taken.");

    private async Task<PP.CapturedPayment?> FindCapture(string paypalOrderId)
    {
        var o = await _paypal.GetOrder(paypalOrderId);
        var cap = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? [])
            .FirstOrDefault(c => c.Id is not null && c.Status != PPE.CaptureStatus.Declined && c.Status != PPE.CaptureStatus.Failed);
        return cap is null ? null : await _paypal.GetCapture(cap.Id!);
    }

    private async Task RecordCapture(Order order, OrderPayment payment, PP.CapturedPayment captured)
    {
        var breakdown = captured.SellerReceivableBreakdown;
        if (breakdown is null || breakdown.NetAmount is null)
        {
            // return=minimal style answers can omit the breakdown: ask PayPal for the full record.
            var full = await _paypal.GetCapture(captured.Id!);
            captured = full;
            breakdown = full.SellerReceivableBreakdown;
        }
        payment.CaptureId = captured.Id;
        payment.CaptureStatus = captured.Status?.Value;
        payment.CapturedAmount = PayPalGateway.ParseMoney(captured.Amount?.Value ?? breakdown?.GrossAmount.Value);
        payment.PayPalFee = breakdown?.PaypalFee is null ? null : PayPalGateway.ParseMoney(breakdown.PaypalFee.Value);
        payment.NetAmount = breakdown?.NetAmount is null ? null : PayPalGateway.ParseMoney(breakdown.NetAmount.Value);
        payment.CapturedAt = _clock.GetUtcNow();
        payment.AuthorizationStatus = PPE.AuthorizationStatus.Captured.Value;
        order.SetStatus(OrderStatus.Captured);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} captured: capture {CaptureId} {Amount} fee {Fee} net {Net}",
            order.Id, payment.CaptureId, payment.CapturedAmount, payment.PayPalFee, payment.NetAmount);
    }

    // ================================================================================================ cancel (void)

    public async Task<OrderDto> CancelAsync(int orderId)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadOrder(orderId, null);
        var payment = await LoadPayment(orderId);

        if (order.Status == OrderStatus.Cancelled) return ToDto(order, payment);
        if (order.Status is not (OrderStatus.AwaitingPayment or OrderStatus.Authorized))
            throw new PaymentException(409, "order_not_cancellable", $"The order is {order.Status}; after fulfilment use a refund instead.");

        if (payment?.AuthorizationId is not null)
        {
            try
            {
                var voided = await _paypal.VoidAuthorization(payment.AuthorizationId, $"eshop-void-{payment!.RequestSalt}");
                payment.AuthorizationStatus = voided.Status?.Value ?? PPE.AuthorizationStatus.Voided.Value;
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown || ex.StatusCode is 409 or 422)
            {
                var now = await _paypal.GetAuthorization(payment.AuthorizationId);
                if (now.Status == PPE.AuthorizationStatus.Captured)
                    throw new PaymentException(409, "already_captured", "The payment was already captured at PayPal; refund it instead.");
                if (now.Status != PPE.AuthorizationStatus.Voided) throw;
                payment.AuthorizationStatus = now.Status.Value;
            }
        }
        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} cancelled; authorization {AuthorizationId} released", orderId, payment?.AuthorizationId);
        return ToDto(order, payment);
    }

    private async Task TryVoid(string authorizationId, int orderId, string salt)
    {
        try { await _paypal.VoidAuthorization(authorizationId, $"eshop-void-{salt}"); }
        catch (PaymentException ex) { _logger.LogError("Could not void authorization {AuthorizationId} for order {OrderId}: {Message}", authorizationId, orderId, ex.Message); }
    }

    // ================================================================================================ refunds

    public async Task<(RefundDto Refund, OrderDto Order, bool Replayed)> RefundAsync(string buyerId, int orderId, RefundInput input)
    {
        var key = input.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 100)
            throw new PaymentException(400, "invalid_request", "idempotencyKey is required (1-100 characters).");
        if (input.Amount is <= 0)
            throw new PaymentException(400, "invalid_request", "amount must be positive when given.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadOrder(orderId, buyerId);
        var payment = await LoadPayment(orderId);

        var replay = payment?.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        if (replay is not null) return (ToDto(replay), ToDto(order, payment), true);

        if (payment?.CaptureId is null || order.Status is not (OrderStatus.Captured or OrderStatus.PartiallyRefunded))
            throw new PaymentException(409, "order_not_refundable", $"The order is {order.Status}; only a fulfilled (captured) order can be refunded.");

        var captured = payment.CapturedAmount ?? payment.Amount;
        var remaining = captured - payment.Refunds.Where(CountsAsRefunded).Sum(r => r.Amount);
        var amount = input.Amount is null ? remaining : Math.Round(input.Amount.Value, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0) throw new PaymentException(422, "nothing_to_refund", "The captured amount has already been refunded.");
        if (amount > remaining)
            throw new PaymentException(422, "refund_exceeds_captured", $"The refund ({amount:0.00}) exceeds the refundable remainder ({remaining:0.00} {payment.Currency}).");

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{payment.RequestSalt}:{key}"))).ToLowerInvariant()[..40];
        PP.Refund refund;
        try
        {
            refund = await _paypal.RefundCapture(payment.CaptureId, amount, $"eshop-refund-{hash}", hash);
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            // Settle against PayPal's record by our key (carried as custom_id), else repeat under the same PayPal key.
            var found = await FindRefund(payment.PayPalOrderId!, hash);
            refund = found ?? await _paypal.RefundCapture(payment.CaptureId, amount, $"eshop-refund-{hash}", hash);
        }

        var row = new OrderRefund
        {
            OrderPaymentId = payment.Id,
            OrderId = orderId,
            IdempotencyKey = key,
            PayPalRefundId = refund.Id ?? throw new PaymentException(502, "paypal_unreadable_response", "PayPal returned no refund id.", outcomeUnknown: true),
            Status = refund.Status?.Value ?? "PENDING",
            Amount = PayPalGateway.ParseMoney(refund.Amount?.Value ?? PayPalGateway.FormatMoney(amount)),
            Currency = payment.Currency
        };
        payment.Refunds.Add(row);
        var refundedTotal = payment.Refunds.Where(CountsAsRefunded).Sum(r => r.Amount);
        order.SetStatus(refundedTotal >= captured ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} refunded {Amount} {Currency}: refund {RefundId} ({Status})", orderId, row.Amount, row.Currency, row.PayPalRefundId, row.Status);
        return (ToDto(row), ToDto(order, payment), false);
    }

    private async Task<PP.Refund?> FindRefund(string paypalOrderId, string customId)
    {
        var o = await _paypal.GetOrder(paypalOrderId);
        var r = o.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? []).FirstOrDefault(x => x.CustomId == customId && x.Id is not null);
        return r is null ? null : await _paypal.GetRefund(r.Id!);
    }

    private static bool CountsAsRefunded(OrderRefund r) =>
        !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase) && !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase);

    // ================================================================================================ helpers

    private static string? Id(PP.Order o) => o.Id;

    private async Task<T> CallWithSettle<T>(Func<Task<T>> call, Func<Task<T?>>? find) where T : class
    {
        try { return await call(); }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            // The same PayPal request id makes a repeat return the original record.
            return await call();
        }
    }

    private async Task<Order> LoadOrder(int orderId, string? buyerId)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId);
        // A shopper never learns that someone else's order exists.
        if (order is null || (buyerId is not null && order.BuyerId != buyerId)) throw PaymentException.NotFound($"Order {orderId}");
        return order;
    }

    private Task<OrderPayment?> LoadPayment(int orderId) =>
        _db.OrderPayments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId);

    public static decimal Total(Order order) => Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero);

    private static PP.AuthorizationWithAdditionalData? FirstAuthorization(IReadOnlyList<PP.PurchaseUnit>? units) =>
        units?.SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault(a => a.Id is not null);

    private static bool IsVoidedOrDenied(PPE.AuthorizationStatus? s) => s == PPE.AuthorizationStatus.Voided || s == PPE.AuthorizationStatus.Denied;

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private OrderDto ToDto(Order o, OrderPayment? p) => new(
        o.Id, o.Status.ToString(), Total(o), p?.Currency ?? _paypal.Currency, o.OrderDate,
        o.OrderItems.Select(i => new OrderLineDto(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        p is null ? null : new PaymentDto(p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt, p.Amount,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
            p.Refunds.Where(CountsAsRefunded).Sum(r => r.Amount), p.Currency, p.CardBrand, p.CardLastDigits,
            p.Refunds.OrderBy(r => r.Id).Select(ToDto).ToList()));

    private static RefundDto ToDto(OrderRefund r) => new(r.PayPalRefundId, r.Status, r.Amount, r.Currency, r.IdempotencyKey, r.CreatedAt);
}
