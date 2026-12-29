using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// A fixed set of locks picked by key hash: two requests for the same order take turns, and nothing is kept
/// in memory per order or per key.
/// </summary>
public sealed class PaymentLocks
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> TakeAsync<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }
}

public class PaymentService : IPaymentService
{
    private const int MaxReconciliationPages = 500;
    private const int ReconciliationPageSize = 100;
    private static readonly TimeSpan MaxPayPalWindow = TimeSpan.FromDays(31);
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxAuthorizationAge = TimeSpan.FromDays(30);
    private static readonly Regex DigitsOnly = new("^[0-9]{12,19}$", RegexOptions.Compiled);

    private readonly CatalogContext _db;
    private readonly PayPalApi _paypal;
    private readonly PaymentLocks _locks;
    private readonly ILogger<PaymentService> _logger;
    private readonly string _currency;

    public PaymentService(CatalogContext db, PayPalApi paypal, PaymentLocks locks, IOptions<PayPalSettings> settings, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _locks = locks;
        _logger = logger;
        _currency = settings.Value.Currency!.Trim().ToUpperInvariant();
    }

    // ------------------------------------------------------------------ orders

    public async Task<OrderView> PlaceOrderAsync(string buyerId, IReadOnlyList<PlaceOrderItem> items, ShipToDetails shipTo, CancellationToken ct)
    {
        if (items is null || items.Count == 0)
            throw new PaymentException(PaymentFailureKind.BadRequest, "An order needs at least one item.");
        if (items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(PaymentFailureKind.BadRequest, "Quantities must be between 1 and 1000.");
        if (string.IsNullOrWhiteSpace(shipTo?.Street) || string.IsNullOrWhiteSpace(shipTo.City) ||
            string.IsNullOrWhiteSpace(shipTo.Country) || string.IsNullOrWhiteSpace(shipTo.ZipCode))
            throw new PaymentException(PaymentFailureKind.BadRequest, "shipTo needs street, city, country and zipCode.");

        var wanted = items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var catalog = await _db.CatalogItems.Where(c => wanted.Keys.Contains(c.Id)).ToListAsync(ct);
        var missing = wanted.Keys.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(PaymentFailureKind.BadRequest, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = catalog.OrderBy(c => c.Id).Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "images/products/placeholder.png" : c.PictureUri),
            c.Price, wanted[c.Id])).ToList();
        var order = new Order(buyerId, new Address(shipTo.Street, shipTo.City, shipTo.State ?? string.Empty, shipTo.Country, shipTo.ZipCode), orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return await ViewAsync(order, ct);
    }

    public async Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var refunds = (await _db.OrderRefunds.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync(ct))
            .ToLookup(r => r.OrderId);
        return orders.Select(o => ToView(o, payments.GetValueOrDefault(o.Id), refunds[o.Id].ToList())).ToList();
    }

    // --------------------------------------------------------------------- pay

    public Task<OrderView> PayAsync(string buyerId, int orderId, CardDetails? card, int? savedPaymentMethodId, CancellationToken ct)
    {
        if ((card is null) == (savedPaymentMethodId is null))
            throw new PaymentException(PaymentFailureKind.BadRequest, "Provide either card details or paymentMethodId, not both and not neither.");
        if (card is not null) card = ValidateCard(card);

        return _locks.TakeAsync(LockKey(orderId), async () =>
        {
            var order = await LoadOrderAsync(orderId, buyerId, ct);
            var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

            // A repeat (double-click, retry): the order already holds the money -> that is the answer.
            if (order.Status == OrderStatus.Authorized) return await ViewAsync(order, ct);
            if (order.Status != OrderStatus.AwaitingPayment)
                throw new PaymentException(PaymentFailureKind.Conflict, $"Order {orderId} is {order.Status} and can no longer be paid.");

            SavedPaymentMethod? saved = null;
            if (savedPaymentMethodId is not null)
            {
                saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
                    p => p.Id == savedPaymentMethodId && p.BuyerId == buyerId && p.DeletedAt == null, ct)
                    ?? throw new PaymentException(PaymentFailureKind.NotFound, $"Saved card {savedPaymentMethodId} not found.");
            }

            var total = OrderTotal(order);
            if (total <= 0) throw new PaymentException(PaymentFailureKind.BadRequest, "The order total must be positive.");

            if (payment is null)
            {
                payment = new OrderPayment { OrderId = orderId, Currency = _currency };
                _db.OrderPayments.Add(payment);
            }

            // An earlier attempt may have been cut off after PayPal authorized: adopt that hold instead of taking a second.
            PpOrder? result = null;
            if (payment.PayPalOrderId is not null && payment.AuthorizationId is null)
            {
                try
                {
                    var existing = await _paypal.GetOrderAsync(payment.PayPalOrderId, ct);
                    if (existing.Authorization is { } a && IsLive(a.Status)) result = existing;
                }
                catch (PaymentException ex) when (ex.Kind is PaymentFailureKind.NotFound or PaymentFailureKind.Rejected) { }
            }

            if (result is null)
            {
                payment.Attempts++;
                payment.Currency = _currency;
                payment.SavedPaymentMethodId = saved?.Id;
                payment.PayPalOrderId = null;
                await _db.SaveChangesAsync(ct); // the attempt number is durable before any money call
                var requestBase = $"eshop-{Ref(order)}-{payment.Attempts}";
                var payPalOrderId = await _paypal.CreateOrderAsync(total, _currency, $"eshop-order-{orderId}", requestBase + "-order", ct);
                payment.PayPalOrderId = payPalOrderId;
                await _db.SaveChangesAsync(ct);
                try
                {
                    result = await _paypal.AuthorizeOrderAsync(payPalOrderId, card, saved?.VaultId, requestBase + "-authorize", ct);
                }
                catch (PaymentException ex) when (ex.Kind == PaymentFailureKind.OutcomeUnknown)
                {
                    var read = await _paypal.GetOrderAsync(payPalOrderId, ct);
                    if (read.Authorization is null) throw;
                    result = read;
                }
            }

            if (result.NeedsPayerAction)
                throw new PaymentException(PaymentFailureKind.PayerActionRequired,
                    "PayPal requires the shopper to approve this payment in a browser. That is not supported; no hold was placed.");
            var auth = result.Authorization;
            if (auth is null || !IsLive(auth.Status))
                throw new PaymentException(PaymentFailureKind.Rejected,
                    $"PayPal did not authorize the payment (status {auth?.Status ?? result.Status ?? "unknown"}).", auth?.Status);

            if (auth.Amount != total || !string.Equals(auth.Currency, _currency, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogError("Order {OrderId}: authorized {Amount} {Currency} but total is {Total} {Expected}; voiding",
                    orderId, auth.Amount, auth.Currency, total, _currency);
                try { await _paypal.VoidAsync(auth.Id, $"eshop-{Ref(order)}-void-{auth.Id}", ct); }
                catch (PaymentException ex) { _logger.LogError(ex, "Could not void mismatching authorization {AuthorizationId}", auth.Id); }
                throw new PaymentException(PaymentFailureKind.Conflict, "PayPal authorized a different amount than the order total; the hold was released.");
            }

            payment.AuthorizationId = auth.Id;
            payment.AuthorizationStatus = auth.Status;
            payment.AuthorizedAmount = auth.Amount;
            payment.AuthorizedAt = auth.CreatedAt ?? DateTimeOffset.UtcNow;
            payment.AuthorizationExpiresAt = auth.ExpiresAt;
            payment.CardBrand = result.CardBrand ?? saved?.Brand;
            payment.CardLastDigits = result.CardLast ?? saved?.LastDigits ?? card?.Number[^4..];
            order.SetStatus(OrderStatus.Authorized);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorized: {AuthorizationId}", orderId, auth.Id);
            return await ViewAsync(order, ct);
        }, ct);
    }

    // ------------------------------------------------------------------ fulfil

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken ct) => _locks.TakeAsync(LockKey(orderId), async () =>
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        if (order.Status == OrderStatus.Fulfilled) return await ViewAsync(order, ct); // repeat: already captured
        if (order.Status != OrderStatus.Authorized)
            throw new PaymentException(PaymentFailureKind.Conflict, $"Order {orderId} is {order.Status}; only an authorized order can be fulfilled.");
        var payment = await _db.OrderPayments.FirstAsync(p => p.OrderId == orderId, ct);
        var total = OrderTotal(order);

        var live = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
        PpCapture? capture = null;
        var status = live.Status?.ToUpperInvariant();
        if (status is "CAPTURED" or "PARTIALLY_CAPTURED")
        {
            capture = await FindCaptureAsync(payment, ct); // an earlier fulfilment was cut off after PayPal captured
        }
        else if (status is "VOIDED" or "DENIED")
        {
            throw new PaymentException(PaymentFailureKind.Conflict,
                $"The hold on order {orderId} is {live.Status} at PayPal; it cannot be captured. Cancel the order and ask the shopper to pay again.");
        }
        else
        {
            var now = DateTimeOffset.UtcNow;
            var created = live.CreatedAt ?? payment.AuthorizedAt ?? now;
            var age = now - created;
            if (age >= MaxAuthorizationAge)
                throw Expired(orderId, payment.AuthorizationId!, age, "it is older than 30 days");
            if (age >= HonorPeriod || (live.ExpiresAt is { } exp && exp <= now))
            {
                try
                {
                    var renewed = await _paypal.ReauthorizeAsync(payment.AuthorizationId!, total, _currency,
                        $"eshop-{Ref(order)}-reauth-{payment.AuthorizationId}", ct);
                    payment.AuthorizationId = renewed.Id;
                    payment.AuthorizationStatus = renewed.Status;
                    payment.AuthorizationExpiresAt = renewed.ExpiresAt;
                    payment.AuthorizedAt = renewed.CreatedAt ?? payment.AuthorizedAt;
                    await _db.SaveChangesAsync(ct);
                    _logger.LogInformation("Order {OrderId}: authorization renewed to {AuthorizationId}", orderId, renewed.Id);
                }
                catch (PaymentException ex) when (ex.Kind is PaymentFailureKind.Rejected or PaymentFailureKind.Conflict or PaymentFailureKind.NotFound)
                {
                    throw Expired(orderId, payment.AuthorizationId!, age, $"PayPal refused to renew it ({ex.Code ?? "refused"})", ex.DebugId, ex);
                }
            }
        }

        if (capture is null)
        {
            try
            {
                capture = await _paypal.CaptureAsync(payment.AuthorizationId!, total, _currency, $"eshop-{Ref(order)}-{payment.AuthorizationId}",
                    $"eshop-{Ref(order)}-capture-{payment.AuthorizationId}", ct);
            }
            catch (PaymentException ex) when (ex.Kind == PaymentFailureKind.OutcomeUnknown)
            {
                var after = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
                if (after.Status?.ToUpperInvariant() is not ("CAPTURED" or "PARTIALLY_CAPTURED")) throw;
                capture = await FindCaptureAsync(payment, ct);
            }
            catch (PaymentException ex) when (ex.Kind is PaymentFailureKind.Rejected or PaymentFailureKind.Conflict)
            {
                throw new PaymentException(ex.Kind, $"{ex.Message} The order stays authorized; if the hold can no longer be captured, cancel it and ask the shopper to pay again.",
                    ex.Code, ex.DebugId, ex);
            }
        }

        if (capture.Status?.ToUpperInvariant() is "DECLINED" or "FAILED")
            throw new PaymentException(PaymentFailureKind.Rejected, $"PayPal did not capture the payment (status {capture.Status}).", capture.Status);

        if (capture.Fee is null && capture.Status?.ToUpperInvariant() == "COMPLETED")
        {
            try { capture = await _paypal.GetCaptureAsync(capture.Id, ct); }
            catch (PaymentException ex) { _logger.LogWarning(ex, "Could not re-read capture {CaptureId} for fee details", capture.Id); }
        }

        payment.CaptureId = capture.Id;
        payment.CaptureStatus = capture.Status;
        payment.CapturedAmount = capture.Amount ?? total;
        payment.PayPalFee = capture.Fee;
        payment.NetAmount = capture.Net;
        payment.CapturedAt = DateTimeOffset.UtcNow;
        payment.AuthorizationStatus = "CAPTURED";
        order.SetStatus(OrderStatus.Fulfilled);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} fee {Fee} net {Net}", orderId, capture.Id, capture.Fee, capture.Net);
        return await ViewAsync(order, ct);
    }, ct);

    private async Task<PpCapture> FindCaptureAsync(OrderPayment payment, CancellationToken ct)
    {
        var read = await _paypal.GetOrderAsync(payment.PayPalOrderId!, ct);
        return read.Captures.FirstOrDefault(c => c.Id.Length > 0)
            ?? throw new PaymentException(PaymentFailureKind.OutcomeUnknown,
                "PayPal reports the hold as captured but the capture could not be found; check the order in PayPal before retrying.");
    }

    private static PaymentException Expired(int orderId, string authorizationId, TimeSpan age, string why, string? debugId = null, Exception? inner = null) =>
        new(PaymentFailureKind.AuthorizationExpired,
            $"The payment authorization {authorizationId} for order {orderId} is {(int)age.TotalDays} days old and can no longer be captured: {why}. " +
            "Cancel the order (POST /api/orders/{orderId}/cancel) and ask the shopper to place and pay for a new order.".Replace("{orderId}", orderId.ToString()),
            "AUTHORIZATION_EXPIRED", debugId, inner);

    // ------------------------------------------------------------------ cancel

    public Task<OrderView> CancelAsync(int orderId, CancellationToken ct) => _locks.TakeAsync(LockKey(orderId), async () =>
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        if (order.Status == OrderStatus.Cancelled) return await ViewAsync(order, ct); // repeat
        if (order.Status == OrderStatus.Fulfilled)
            throw new PaymentException(PaymentFailureKind.Conflict, $"Order {orderId} is already fulfilled; refund it instead (POST /api/orders/{orderId}/refunds).");

        if (order.Status == OrderStatus.Authorized)
        {
            var payment = await _db.OrderPayments.FirstAsync(p => p.OrderId == orderId, ct);
            try
            {
                await _paypal.VoidAsync(payment.AuthorizationId!, $"eshop-{Ref(order)}-void-{payment.AuthorizationId}", ct);
            }
            catch (PaymentException ex) when (ex.Kind is PaymentFailureKind.OutcomeUnknown or PaymentFailureKind.Conflict or PaymentFailureKind.Rejected)
            {
                var live = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
                if (live.Status?.ToUpperInvariant() != "VOIDED") throw;
            }
            payment.AuthorizationStatus = "VOIDED";
            payment.VoidedAt = DateTimeOffset.UtcNow;
        }
        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync(ct);
        return await ViewAsync(order, ct);
    }, ct);

    // ------------------------------------------------------------------ refund

    public Task<RefundView> RefundAsync(string buyerId, int orderId, string idempotencyKey, decimal? amount, string? reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new PaymentException(PaymentFailureKind.BadRequest, "idempotencyKey is required (1-128 characters).");
        if (amount is not null && (amount <= 0 || decimal.Round(amount.Value, 2) != amount))
            throw new PaymentException(PaymentFailureKind.BadRequest, "amount must be positive with at most two decimals.");
        if (reason is { Length: > 255 }) reason = reason[..255];

        return _locks.TakeAsync(LockKey(orderId), async () =>
        {
            var order = await LoadOrderAsync(orderId, buyerId, ct);
            if (order.Status != OrderStatus.Fulfilled)
                throw new PaymentException(PaymentFailureKind.Conflict, $"Order {orderId} is {order.Status}; only a fulfilled order can be refunded.");
            var payment = await _db.OrderPayments.FirstAsync(p => p.OrderId == orderId, ct);
            if (payment.CaptureId is null)
                throw new PaymentException(PaymentFailureKind.Conflict, "The order has no captured payment to refund.");

            var refunds = await _db.OrderRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);
            var refund = refunds.FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);
            if (refund is not null)
            {
                if (amount is not null && amount != refund.Amount)
                    throw new PaymentException(PaymentFailureKind.Conflict, "This idempotency key was already used with a different amount.");
                if (refund.PayPalRefundId is not null) return ToRefundView(refund); // repeat: the same refund
                // an earlier request was cut off before PayPal's answer was seen: PayPal dedups on the same request id
            }
            else
            {
                var captured = payment.CapturedAmount ?? 0m;
                var refundable = captured - refunds.Where(CountsAgainstCapture).Sum(r => r.Amount);
                var wanted = amount ?? refundable;
                if (wanted <= 0 || wanted > refundable)
                    throw new PaymentException(PaymentFailureKind.Conflict,
                        $"Cannot refund {wanted.ToString("F2", CultureInfo.InvariantCulture)} {payment.Currency}: only {refundable.ToString("F2", CultureInfo.InvariantCulture)} of the captured {captured.ToString("F2", CultureInfo.InvariantCulture)} is still refundable.");
                refund = new OrderRefund
                {
                    OrderId = orderId,
                    IdempotencyKey = idempotencyKey,
                    Amount = wanted,
                    Currency = payment.Currency,
                    Reason = reason,
                    PayPalRequestId = $"eshop-refund-{Ref(order)}-{Hash(idempotencyKey)}"
                };
                _db.OrderRefunds.Add(refund);
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateException)
                {
                    // another instance won the unique (order, key) index: behave as a repeat
                    _db.Entry(refund).State = EntityState.Detached;
                    var winner = await _db.OrderRefunds.AsNoTracking().FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, ct);
                    if (winner is not null && winner.PayPalRefundId is not null) return ToRefundView(winner);
                    throw new PaymentException(PaymentFailureKind.Conflict, "A refund with this idempotency key is already in progress.");
                }
            }

            try
            {
                var pp = await _paypal.RefundAsync(payment.CaptureId, refund.Amount, refund.Currency, $"eshop-order-{orderId}", reason,
                    refund.PayPalRequestId, ct);
                refund.PayPalRefundId = pp.Id;
                refund.Status = pp.Status ?? "PENDING";
                await _db.SaveChangesAsync(ct);
                if (pp.Status?.ToUpperInvariant() is "FAILED" or "CANCELLED")
                    throw new PaymentException(PaymentFailureKind.Rejected, $"PayPal did not complete the refund (status {pp.Status}).", pp.Status);
            }
            catch (PaymentException ex) when (ex.Kind != PaymentFailureKind.OutcomeUnknown && refund.PayPalRefundId is null)
            {
                // PayPal gave a definite refusal: nothing was refunded, so the reserved amount is released.
                _db.OrderRefunds.Remove(refund);
                await _db.SaveChangesAsync(ct);
                throw;
            }
            _logger.LogInformation("Order {OrderId} refund {RefundId} {Amount} {Status}", orderId, refund.PayPalRefundId, refund.Amount, refund.Status);
            return ToRefundView(refund);
        }, ct);
    }

    private static bool CountsAgainstCapture(OrderRefund r) => r.Status.ToUpperInvariant() is not ("FAILED" or "CANCELLED");

    // -------------------------------------------------------------- saved cards

    public async Task<SavedCardView> SaveCardAsync(string buyerId, CardDetails card, CancellationToken ct)
    {
        card = ValidateCard(card);
        // Saving another card is always a new act: no repeat detection, a fresh request id every time.
        var token = await _paypal.CreatePaymentTokenAsync(card, "eshop-" + Hash(buyerId), Guid.NewGuid().ToString("N"), ct);
        var entity = new SavedPaymentMethod
        {
            BuyerId = buyerId,
            VaultId = token.Id,
            Brand = token.Brand ?? "UNKNOWN",
            LastDigits = token.LastDigits ?? card.Number[^4..],
            Expiry = token.Expiry ?? card.Expiry,
            CardholderName = token.Name ?? card.Name
        };
        _db.SavedPaymentMethods.Add(entity);
        await _db.SaveChangesAsync(ct);
        return ToView(entity);
    }

    public async Task<IReadOnlyList<SavedCardView>> GetSavedCardsAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.AsNoTracking().Where(p => p.BuyerId == buyerId && p.DeletedAt == null).OrderBy(p => p.Id).ToListAsync(ct))
        .Select(ToView).ToList();

    public async Task DeleteSavedCardAsync(string buyerId, int paymentMethodId, CancellationToken ct)
    {
        var card = await _db.SavedPaymentMethods.FirstOrDefaultAsync(p => p.Id == paymentMethodId && p.BuyerId == buyerId && p.DeletedAt == null, ct)
            ?? throw new PaymentException(PaymentFailureKind.NotFound, $"Saved card {paymentMethodId} not found.");
        try { await _paypal.DeletePaymentTokenAsync(card.VaultId, ct); }
        catch (PaymentException ex) when (ex.Kind == PaymentFailureKind.NotFound) { /* already gone at PayPal */ }
        card.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    // ----------------------------------------------------------- reconciliation

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(PaymentFailureKind.BadRequest, "'to' must be after 'from'.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(120));

        var transactions = new Dictionary<string, PpTransaction>();
        var pages = 0;
        var truncated = false;
        // PayPal answers at most 31 days at a time: walk the whole range in windows, and every page of each window.
        for (var start = from; start < to && !truncated; start += MaxPayPalWindow)
        {
            var end = start + MaxPayPalWindow < to ? start + MaxPayPalWindow : to;
            var page = 1;
            while (true)
            {
                if (pages >= MaxReconciliationPages) { truncated = true; break; }
                var result = await _paypal.SearchTransactionsAsync(start, end, page, ReconciliationPageSize, cts.Token);
                pages++;
                foreach (var t in result.Items)
                    transactions[t.Id ?? Guid.NewGuid().ToString()] = t;
                if (page >= result.TotalPages) break;
                page++;
            }
        }

        var captures = await _db.OrderPayments.AsNoTracking().Where(p => p.CaptureId != null).ToListAsync(ct);
        var refunds = await _db.OrderRefunds.AsNoTracking().Where(r => r.PayPalRefundId != null).ToListAsync(ct);
        var known = new Dictionary<string, (int OrderId, string Kind)>();
        foreach (var c in captures) known[c.CaptureId!] = (c.OrderId, "capture");
        foreach (var r in refunds) known[r.PayPalRefundId!] = (r.OrderId, "refund");

        var matched = new List<ReconciliationMatch>();
        var paypalOnly = new List<ReconciliationPayPalOnly>();
        foreach (var t in transactions.Values.OrderBy(t => t.InitiatedAt))
        {
            if (t.Id is not null && known.TryGetValue(t.Id, out var k))
                matched.Add(new ReconciliationMatch(t.Id, t.EventCode, t.Status, t.Amount, t.Currency, t.InitiatedAt, k.OrderId, k.Kind, t.ReferenceId));
            else if (t.ReferenceId is not null && known.TryGetValue(t.ReferenceId, out var rk))
                matched.Add(new ReconciliationMatch(t.Id ?? t.ReferenceId, t.EventCode, t.Status, t.Amount, t.Currency, t.InitiatedAt, rk.OrderId, rk.Kind + "-reference", t.ReferenceId));
            else
                paypalOnly.Add(new ReconciliationPayPalOnly(t.Id ?? "", t.EventCode, t.Status, t.Amount, t.Currency, t.InitiatedAt, t.ReferenceId, t.InvoiceId));
        }

        var seen = transactions.Keys.ToHashSet();
        foreach (var t in transactions.Values) if (t.ReferenceId is not null) seen.Add(t.ReferenceId);
        var shopOnly = new List<ReconciliationShopOnly>();
        foreach (var c in captures.Where(c => c.CapturedAt >= from && c.CapturedAt <= to && !seen.Contains(c.CaptureId!)))
            shopOnly.Add(new ReconciliationShopOnly(c.OrderId, "capture", c.CaptureId!, c.CapturedAmount ?? 0, c.Currency, c.CapturedAt!.Value));
        foreach (var r in refunds.Where(r => r.CreatedAt >= from && r.CreatedAt <= to && !seen.Contains(r.PayPalRefundId!)))
            shopOnly.Add(new ReconciliationShopOnly(r.OrderId, "refund", r.PayPalRefundId!, r.Amount, r.Currency, r.CreatedAt));

        return new ReconciliationReport(from, to, transactions.Count, pages, truncated, matched, paypalOnly, shopOnly);
    }

    // ----------------------------------------------------------------- helpers

    /// <summary>Order id plus creation time: PayPal request ids stay unique even if order ids are ever reused.</summary>
    private static string Ref(Order order) => $"{order.Id}-{order.OrderDate.UtcTicks}";

    private static string LockKey(int orderId) => "order:" + orderId.ToString(CultureInfo.InvariantCulture);

    private static decimal OrderTotal(Order order) => decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);

    private static bool IsLive(string? status) => status?.ToUpperInvariant() is "CREATED" or "PENDING";

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..32];

    private async Task<Order> LoadOrderAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var query = _db.Orders.Include(o => o.OrderItems).Where(o => o.Id == orderId);
        if (buyerId is not null) query = query.Where(o => o.BuyerId == buyerId); // someone else's order looks like no order
        return await query.FirstOrDefaultAsync(ct)
            ?? throw new PaymentException(PaymentFailureKind.NotFound, $"Order {orderId} not found.");
    }

    private static CardDetails ValidateCard(CardDetails card)
    {
        var number = new string((card.Number ?? "").Where(char.IsDigit).ToArray());
        if (!DigitsOnly.IsMatch(number))
            throw new PaymentException(PaymentFailureKind.BadRequest, "Card number must have 12-19 digits.");
        var expiry = NormalizeExpiry(card.Expiry);
        if (card.SecurityCode is not null && !Regex.IsMatch(card.SecurityCode, "^[0-9]{3,4}$"))
            throw new PaymentException(PaymentFailureKind.BadRequest, "Security code must be 3 or 4 digits.");
        return card with { Number = number, Expiry = expiry };
    }

    private static string NormalizeExpiry(string? expiry)
    {
        var e = (expiry ?? "").Trim();
        if (Regex.IsMatch(e, @"^\d{4}-(0[1-9]|1[0-2])$")) return e;
        var m = Regex.Match(e, @"^(0[1-9]|1[0-2])\s*/\s*(\d{2}|\d{4})$");
        if (m.Success) return (m.Groups[2].Value.Length == 2 ? "20" + m.Groups[2].Value : m.Groups[2].Value) + "-" + m.Groups[1].Value;
        throw new PaymentException(PaymentFailureKind.BadRequest, "Card expiry must look like YYYY-MM or MM/YY.");
    }

    private async Task<OrderView> ViewAsync(Order order, CancellationToken ct)
    {
        var payment = await _db.OrderPayments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == order.Id, ct);
        var refunds = await _db.OrderRefunds.AsNoTracking().Where(r => r.OrderId == order.Id).OrderBy(r => r.Id).ToListAsync(ct);
        return ToView(order, payment, refunds);
    }

    private OrderView ToView(Order order, OrderPayment? p, IReadOnlyList<OrderRefund> refunds)
    {
        var total = OrderTotal(order);
        var refunded = refunds.Where(CountsAgainstCapture).Sum(r => r.Amount);
        var state = order.Status switch
        {
            OrderStatus.AwaitingPayment => "AwaitingPayment",
            OrderStatus.Authorized => "Authorized",
            OrderStatus.Cancelled => p?.AuthorizationId is null ? "Cancelled" : "Voided",
            _ => refunded <= 0 ? "Captured" : refunded >= (p?.CapturedAmount ?? total) ? "Refunded" : "PartiallyRefunded"
        };
        var pv = new PaymentView(state, p?.Currency ?? _currency, total, p?.PayPalOrderId, p?.AuthorizationId, p?.AuthorizationStatus,
            p?.AuthorizedAmount, p?.AuthorizationExpiresAt, p?.CaptureId, p?.CaptureStatus, p?.CapturedAmount, p?.PayPalFee, p?.NetAmount,
            refunded, p?.CardBrand, p?.CardLastDigits, refunds.Select(ToRefundView).ToList());
        return new OrderView(order.Id, order.OrderDate, order.Status.ToString(), total, p?.Currency ?? _currency,
            order.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), pv);
    }

    private static RefundView ToRefundView(OrderRefund r) =>
        new(r.Id, r.IdempotencyKey, r.Amount, r.Currency, r.Status, r.PayPalRefundId, r.CreatedAt);

    private static SavedCardView ToView(SavedPaymentMethod p) =>
        new(p.Id, p.Brand, p.LastDigits, p.Expiry, p.CardholderName, p.CreatedAt);
}
