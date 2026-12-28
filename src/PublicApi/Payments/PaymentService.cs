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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record RefundView(string RefundId, decimal Amount, string Status, string IdempotencyKey);
public record PaymentView(string Currency, string AuthorizationId, string AuthorizationStatus, decimal AuthorizedAmount,
    DateTimeOffset? AuthorizationExpiresAt, string? CardBrand, string? CardLastDigits,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, IReadOnlyList<RefundView> Refunds);
public record OrderView(int OrderId, string Status, decimal Total, string Currency, DateTimeOffset OrderDate,
    IReadOnlyList<OrderItemView> Items, PaymentView? Payment);
public record RefundOutcome(string RefundId, int OrderId, decimal Amount, string Status, decimal RefundedTotal, string OrderStatus);

public record OrderLineInput(int CatalogItemId, int Quantity);
public record ShipToInput(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record PayInput(CardInput? Card, string? PaymentMethodId);

public record ReconciliationRow(string TransactionId, string? EventCode, string? Status, string? InitiatedAt, decimal? Amount, string? Currency,
    decimal? Fee, string? InvoiceId, string? CustomField, int? OrderId, string Match);
public record ReconciliationOrderRow(int OrderId, string Status, string? CaptureId, string? AuthorizationId, decimal? CapturedAmount, string Match);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool IsComplete, string? Problem, int? PayPalTotalItems,
    string? PayPalLastRefreshed, bool MayLagBehind, IReadOnlyList<ReconciliationRow> Transactions,
    IReadOnlyList<ReconciliationOrderRow> OrdersMissingAtPayPal, int MatchedCount, int PayPalOnlyCount, int EShopOnlyCount);

public class PaymentService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly Converge _converge;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, Converge converge, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _converge = converge;
        _logger = logger;
    }

    // Writes run on their own budget (not the caller's abort token): a caller hanging up must not cut a
    // write PayPal is already carrying out; the caller's retry then finds the record.
    private static CancellationTokenSource NewBudget() => new(Budget);

    // ---------------- orders ----------------
    public async Task<OrderView> PlaceOrderAsync(string user, IReadOnlyList<OrderLineInput> lines, ShipToInput? shipTo, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0)
            throw new PaymentException(400, "invalid_order", "An order needs at least one item.");
        if (lines.Any(l => l.Quantity <= 0))
            throw new PaymentException(400, "invalid_order", "Quantities must be positive.");

        var wanted = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(i => i.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, "catalog_item_not_found", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = catalog.Select(i => new OrderItem(
            new CatalogItemOrdered(i.Id, i.Name, string.IsNullOrWhiteSpace(i.PictureUri) ? "n/a" : i.PictureUri),
            i.Price, wanted[i.Id])).ToList();
        var address = new Address(
            shipTo?.Street ?? "N/A", shipTo?.City ?? "N/A", shipTo?.State ?? "N/A", shipTo?.Country ?? "N/A", shipTo?.ZipCode ?? "N/A");
        var order = new Order(user, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return ToView(order);
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string user, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems)
            .Where(o => o.BuyerId == user).OrderByDescending(o => o.Id).ToListAsync(ct);
        return orders.Select(ToView).ToList();
    }

    private OrderView ToView(Order o)
    {
        var p = o.Payment;
        PaymentView? pv = p is null ? null : new PaymentView(p.Currency, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount,
            p.AuthorizationExpiresAt, p.CardBrand, p.CardLastDigits, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
            p.RefundedAmount, o.Refunds.Select(r => new RefundView(r.PayPalRefundId, r.Amount, r.Status, r.IdempotencyKey)).ToList());
        return new OrderView(o.Id, o.Status.ToString(), o.Total(), p?.Currency ?? _paypal.Currency, o.OrderDate,
            o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), pv);
    }

    private IQueryable<Order> Orders(bool tracked) =>
        (tracked ? _db.Orders : _db.Orders.AsNoTracking()).Include(o => o.OrderItems);

    private async Task<Order> LoadAsync(int orderId, string? owner, bool tracked, CancellationToken ct)
    {
        var o = await Orders(tracked).FirstOrDefaultAsync(x => x.Id == orderId, ct);
        // not yours and not there look identical
        if (o is null || (owner is not null && o.BuyerId != owner))
            throw new PaymentException(404, "order_not_found", "Order not found.");
        return o;
    }

    private static string OrderLock(int orderId) => $"order:{orderId}";

    // ---------------- pay (authorize) ----------------
    public async Task<OrderView> PayAsync(string user, int orderId, PayInput input, CancellationToken _)
    {
        using var cts = NewBudget();
        var ct = cts.Token;
        await LoadAsync(orderId, user, false, ct); // ownership check up front

        var customer = PayPalGateway.CustomerKey(user);
        string? vaultId = null;
        CardInput? card = null;
        if (!string.IsNullOrWhiteSpace(input.PaymentMethodId))
        {
            if (input.Card is not null)
                throw new PaymentException(400, "invalid_request", "Send either card details or a paymentMethodId, not both.");
            // the saved card must be one of THIS shopper's
            var mine = await _paypal.ListCardsAsync(customer, ct);
            if (mine.Cards.All(c => c.Id != input.PaymentMethodId))
                throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
            vaultId = input.PaymentMethodId;
        }
        else
        {
            card = CardValidation.Normalize(input.Card);
        }

        return await _converge.Once<OrderView>(OrderLock(orderId),
            async c =>
            {
                var o = await LoadAsync(orderId, user, false, c);
                if (o.Status == OrderStatus.AwaitingPayment) return null;
                if (o.Status == OrderStatus.Cancelled)
                    throw new PaymentException(409, "order_cancelled", "This order was cancelled.");
                return ToView(o); // already authorized (or beyond): a repeat is the success
            },
            async c =>
            {
                var o = await LoadAsync(orderId, user, true, c);
                var total = o.Total();
                var key = $"{customer}:{orderId}:{o.OrderDate.UtcTicks}:{o.PaymentAttempt}";
                AuthResult auth;
                try
                {
                    auth = await _paypal.AuthorizeAsync(key, $"eshop-{orderId}", total, card, vaultId, c);
                }
                catch (PaymentException ex) when (ex.IsRefusal)
                {
                    // a definitive refusal ends this payment intent: the next try is a new one
                    o.PaymentAttempt++;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    throw;
                }
                o.Payment = new OrderPayment
                {
                    Currency = auth.Currency,
                    PayPalOrderId = auth.PayPalOrderId,
                    AuthorizationId = auth.AuthorizationId,
                    AuthorizationStatus = auth.Status,
                    AuthorizedAmount = auth.Amount,
                    AuthorizationExpiresAt = auth.ExpiresAt,
                    CardBrand = auth.Brand,
                    CardLastDigits = auth.LastDigits
                };
                o.Status = OrderStatus.Authorized;
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Order {OrderId} authorized: paypal order {PayPalOrderId}, authorization {AuthorizationId}", orderId, auth.PayPalOrderId, auth.AuthorizationId);
                return ToView(o);
            }, ct);
    }

    // ---------------- fulfil (capture) ----------------
    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken _)
    {
        using var cts = NewBudget();
        var ct = cts.Token;
        await LoadAsync(orderId, null, false, ct);
        return await _converge.Once<OrderView>(OrderLock(orderId),
            async c =>
            {
                var o = await LoadAsync(orderId, null, false, c);
                return o.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded ? ToView(o) : null;
            },
            async c =>
            {
                var o = await LoadAsync(orderId, null, true, c);
                if (o.Status != OrderStatus.Authorized || o.Payment is null)
                    throw new PaymentException(409, "order_not_fulfillable", $"Order is {o.Status}; only an authorized order can be fulfilled.");
                var p = o.Payment;

                var state = await _paypal.GetAuthorizationAsync(p.AuthorizationId, c);
                p.AuthorizationStatus = state.Status;
                p.AuthorizationExpiresAt = state.ExpiresAt ?? p.AuthorizationExpiresAt;

                CaptureResult? capture = null;
                if (state.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                {
                    capture = await FindCaptureAsync(p, c); // captured before but not recorded here
                }
                else if (state.Status is "VOIDED" or "DENIED")
                {
                    throw new PaymentException(409, "authorization_unusable", $"The PayPal authorization is {state.Status}; it cannot be captured. Cancel this order and have the shopper pay a new one.");
                }
                else
                {
                    if (state.ExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow)
                        await RenewAsync(o, p, c);
                    try
                    {
                        capture = await _paypal.CaptureAsync(p.AuthorizationId, c);
                    }
                    catch (PaymentException ex) when (ex.IsRefusal && ex.Status == 409)
                    {
                        capture = await FindCaptureAsync(p, c) ?? throw ex; // already captured: that capture is the answer
                    }
                    catch (PaymentException ex) when (ex.IsRefusal && IsExpired(ex))
                    {
                        await RenewAsync(o, p, c);
                        capture = await _paypal.CaptureAsync(p.AuthorizationId, c);
                    }
                }

                if (capture is null || capture.Status is "DECLINED" or "FAILED")
                    throw new PaymentException(422, "capture_failed", $"PayPal did not capture the payment (status {capture?.Status ?? "unknown"}).");

                if (capture.Fee is null || capture.Net is null)
                {
                    try { capture = await _paypal.GetCaptureAsync(capture.CaptureId, c); } catch (PaymentException) { /* keep what we have */ }
                }

                p.CaptureId = capture.CaptureId;
                p.CaptureStatus = capture.Status;
                p.CapturedAmount = capture.Amount ?? p.AuthorizedAmount;
                p.PayPalFee = capture.Fee;
                p.NetAmount = capture.Net;
                p.AuthorizationStatus = "CAPTURED";
                o.Status = OrderStatus.Fulfilled;
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} status {Status}", orderId, capture.CaptureId, capture.Status);
                return ToView(o);
            }, ct);
    }

    private static bool IsExpired(PaymentException ex) =>
        (ex.Issue ?? ex.Code).Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) ||
        (ex.Issue ?? "").Contains("AUTHORIZATION", StringComparison.OrdinalIgnoreCase);

    private async Task<CaptureResult?> FindCaptureAsync(OrderPayment p, CancellationToken ct)
    {
        var (captures, _) = await _paypal.GetOrderPaymentsAsync(p.PayPalOrderId, ct);
        return captures.FirstOrDefault(c => c.Status is not ("DECLINED" or "FAILED"));
    }

    private async Task RenewAsync(Order o, OrderPayment p, CancellationToken ct)
    {
        var expiryKey = (p.AuthorizationExpiresAt ?? DateTimeOffset.MinValue).ToUnixTimeSeconds();
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(p.AuthorizationId, p.AuthorizedAmount, $"{p.AuthorizationId}:{expiryKey}", ct);
            p.AuthorizationStatus = renewed.Status;
            p.AuthorizationExpiresAt = renewed.ExpiresAt ?? p.AuthorizationExpiresAt;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (PaymentException ex) when (ex.IsRefusal)
        {
            throw new PaymentException(409, "authorization_expired_not_renewable",
                $"The PayPal authorization for order {o.Id} has expired or gone stale and PayPal will not renew it ({ex.Issue ?? ex.Code}). " +
                "Cancel this order and ask the shopper to place and pay a new order.", ex.DebugId, ex.Issue, ex);
        }
    }

    // ---------------- cancel (void) ----------------
    public async Task<OrderView> CancelAsync(int orderId, CancellationToken _)
    {
        using var cts = NewBudget();
        var ct = cts.Token;
        await LoadAsync(orderId, null, false, ct);
        return await _converge.Once<OrderView>(OrderLock(orderId),
            async c =>
            {
                var o = await LoadAsync(orderId, null, false, c);
                return o.Status == OrderStatus.Cancelled ? ToView(o) : null;
            },
            async c =>
            {
                var o = await LoadAsync(orderId, null, true, c);
                if (o.Status == OrderStatus.AwaitingPayment)
                {
                    o.Status = OrderStatus.Cancelled;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return ToView(o);
                }
                if (o.Status != OrderStatus.Authorized || o.Payment is null)
                    throw new PaymentException(409, "order_not_cancellable", $"Order is {o.Status}; only an unfulfilled order can be cancelled (use a refund after fulfilment).");
                var p = o.Payment;
                AuthState voided;
                try
                {
                    voided = await _paypal.VoidAsync(p.AuthorizationId, c);
                }
                catch (PaymentException ex) when (ex.IsRefusal)
                {
                    var now = await _paypal.GetAuthorizationAsync(p.AuthorizationId, c);
                    if (now.Status != "VOIDED") throw;
                    voided = now;
                }
                if (voided.Status != "VOIDED")
                    throw new PaymentException(502, "void_not_confirmed", $"PayPal reports the authorization as {voided.Status} after the void.");
                p.AuthorizationStatus = "VOIDED";
                o.Status = OrderStatus.Cancelled;
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Order {OrderId} cancelled: authorization {AuthorizationId} voided", orderId, p.AuthorizationId);
                return ToView(o);
            }, ct);
    }

    // ---------------- refund ----------------
    public async Task<RefundOutcome> RefundAsync(string user, int orderId, string idempotencyKey, decimal? amount, CancellationToken _)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 64 || !Regex.IsMatch(idempotencyKey, "^[A-Za-z0-9_.:-]+$"))
            throw new PaymentException(400, "invalid_idempotency_key", "idempotencyKey is required: 1-64 characters from A-Z a-z 0-9 _ . : -");
        if (amount is not null) PayPalGateway.Format(amount.Value);

        using var cts = NewBudget();
        var ct = cts.Token;
        await LoadAsync(orderId, user, false, ct);

        RefundOutcome Outcome(Order o, OrderRefund r) =>
            new(r.PayPalRefundId, o.Id, r.Amount, r.Status, o.Payment!.RefundedAmount, o.Status.ToString());

        return await _converge.Once<RefundOutcome>(OrderLock(orderId),
            async c =>
            {
                var o = await LoadAsync(orderId, user, false, c);
                var r = o.Refunds.FirstOrDefault(x => x.IdempotencyKey == idempotencyKey);
                return r is null ? null : Outcome(o, r);
            },
            async c =>
            {
                var o = await LoadAsync(orderId, user, true, c);
                if (o.Payment?.CaptureId is null || o.Status is not (OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded))
                    throw new PaymentException(409, "order_not_refundable", $"Order is {o.Status}; only a fulfilled (captured) order with something left to refund can be refunded.");
                var p = o.Payment;
                var captured = p.CapturedAmount ?? p.AuthorizedAmount;
                var remaining = captured - p.RefundedAmount;
                var toRefund = amount ?? remaining;
                if (toRefund <= 0 || toRefund > remaining)
                    throw new PaymentException(422, "refund_exceeds_captured",
                        $"Refund of {toRefund.ToString("F2", CultureInfo.InvariantCulture)} exceeds the {remaining.ToString("F2", CultureInfo.InvariantCulture)} still refundable ({captured.ToString("F2", CultureInfo.InvariantCulture)} captured).");

                RefundResult refund;
                try
                {
                    refund = await _paypal.RefundAsync(p.CaptureId!, toRefund, idempotencyKey, c);
                }
                catch (PaymentException pe) when (!pe.IsRefusal || pe.Status == 409)
                {
                    // unknown outcome or "exists": PayPal's own record decides
                    var (_, refunds) = await _paypal.GetOrderPaymentsAsync(p.PayPalOrderId, c);
                    refund = refunds.FirstOrDefault(r => r.CustomId == idempotencyKey) ?? throw pe;
                }

                var entity = new OrderRefund { PayPalRefundId = refund.RefundId, IdempotencyKey = idempotencyKey, Amount = refund.Amount, Status = refund.Status };
                o.Refunds.Add(entity);
                p.RefundedAmount += refund.Amount;
                o.Status = p.RefundedAmount >= captured ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded;
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Order {OrderId} refund {RefundId} of {Amount}", orderId, refund.RefundId, refund.Amount);
                return Outcome(o, entity);
            }, ct);
    }

    // ---------------- saved cards ----------------
    public async Task<SavedCard> SaveCardAsync(string user, CardInput? input, string? callerKey, CancellationToken _)
    {
        var card = CardValidation.Normalize(input);
        using var cts = NewBudget();
        var customer = PayPalGateway.CustomerKey(user);
        // The key is the user + the card they asked to save (a 5-minute bucket lets a deleted card be saved again).
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{customer}|{card.Number}|{card.Expiry}")))[..24];
        var bucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 300;
        var key = string.IsNullOrWhiteSpace(callerKey) ? $"{customer}:{fingerprint}:{bucket}" : $"{customer}:{callerKey}";
        return await _converge.Once<SavedCard>($"vault:{key}",
            // PayPal holds no record findable by our key; the same PayPal-Request-Id replays the original token
            c => Task.FromResult<SavedCard?>(null),
            async c =>
            {
                var saved = await _paypal.SaveCardAsync(customer, key, card, c);
                // PayPal's customer listing lags the write: only answer once the card is really listed
                if (!await WaitForListingAsync(customer, saved.Id, expectPresent: true, c))
                    throw new PaymentException(504, "vault_listing_lag", "The card was saved but is not listed yet; retry the same request to confirm it.");
                return saved;
            }, cts.Token);
    }

    private async Task<bool> WaitForListingAsync(string customer, string id, bool expectPresent, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 25; attempt++)
        {
            var list = await _paypal.ListCardsAsync(customer, ct);
            if (list.Cards.Any(x => x.Id == id) == expectPresent) return true;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        return false;
    }

    public async Task<SavedCardList> ListCardsAsync(string user, CancellationToken _)
    {
        using var cts = NewBudget();
        return await _paypal.ListCardsAsync(PayPalGateway.CustomerKey(user), cts.Token);
    }

    public async Task DeleteCardAsync(string user, string paymentMethodId, CancellationToken _)
    {
        using var cts = NewBudget();
        var ct = cts.Token;
        var customer = PayPalGateway.CustomerKey(user);
        await _converge.Once<object>($"vault-delete:{customer}:{paymentMethodId}",
            async c =>
            {
                var mine = await _paypal.ListCardsAsync(customer, c);
                if (mine.Cards.All(x => x.Id != paymentMethodId))
                    throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
                return null;
            },
            async c =>
            {
                await _paypal.DeleteCardAsync(paymentMethodId, c);
                await WaitForListingAsync(customer, paymentMethodId, expectPresent: false, c);
                return new object();
            }, ct);
    }

    // ---------------- reconciliation ----------------
    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from)
            throw new PaymentException(400, "invalid_range", "'to' must be after 'from'.");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var search = await _paypal.SearchTransactionsAsync(from, to, cts.Token);

        var orders = await _db.Orders.AsNoTracking().Where(o => o.Payment != null).ToListAsync(ct);
        var byCapture = orders.Where(o => o.Payment!.CaptureId != null).ToDictionary(o => o.Payment!.CaptureId!, o => o.Id);
        var byRefund = orders.SelectMany(o => o.Refunds.Select(r => (r.PayPalRefundId, o.Id))).ToDictionary(x => x.PayPalRefundId, x => x.Id);
        var byAuth = orders.ToDictionary(o => o.Payment!.AuthorizationId, o => o.Id, StringComparer.Ordinal);

        static int? FromRef(string? s)
        {
            var m = s is null ? null : Regex.Match(s, @"^eshop-(\d+)");
            return m is { Success: true } ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        }

        var seenOrderIds = new HashSet<int>();
        var rows = new List<ReconciliationRow>();
        foreach (var t in search.Transactions)
        {
            int? orderId = byCapture.TryGetValue(t.TransactionId, out var a) ? a
                : byRefund.TryGetValue(t.TransactionId, out var b) ? b
                : byAuth.TryGetValue(t.TransactionId, out var c2) ? c2
                : FromRef(t.CustomField) ?? FromRef(t.InvoiceId);
            if (orderId is not null && orders.All(o => o.Id != orderId)) orderId = null;
            if (orderId is not null) seenOrderIds.Add(orderId.Value);
            rows.Add(new ReconciliationRow(t.TransactionId, t.EventCode, t.Status, t.InitiatedAt, t.Amount, t.Currency, t.Fee, t.InvoiceId, t.CustomField,
                orderId, orderId is null ? "paypal_only" : "matched"));
        }

        // eShop orders in range that PayPal's listing does not contain (only meaningful if the walk was complete)
        var inRange = orders.Where(o => o.OrderDate >= from && o.OrderDate <= to).ToList();
        var missing = inRange.Where(o => !seenOrderIds.Contains(o.Id) && o.Payment!.CaptureId != null)
            .Select(o => new ReconciliationOrderRow(o.Id, o.Status.ToString(), o.Payment!.CaptureId, o.Payment.AuthorizationId, o.Payment.CapturedAmount, "eshop_only"))
            .ToList();

        var lag = to > DateTimeOffset.UtcNow.AddHours(-3);
        return new ReconciliationReport(from, to, search.IsComplete, search.Problem, search.TotalItems, search.LastRefreshed, lag, rows, missing,
            rows.Count(r => r.Match == "matched"), rows.Count(r => r.Match == "paypal_only"), missing.Count);
    }
}

public static class CardValidation
{
    public static CardInput Normalize(CardInput? c)
    {
        if (c is null)
            throw new PaymentException(400, "invalid_card", "Card details (card) or a paymentMethodId are required.");
        var number = Regex.Replace(c.Number ?? string.Empty, @"[\s-]", "");
        if (!Regex.IsMatch(number, @"^\d{13,19}$"))
            throw new PaymentException(400, "invalid_card", "Card number must be 13-19 digits.");
        var expiry = (c.Expiry ?? string.Empty).Trim();
        var m = Regex.Match(expiry, @"^(?<y>\d{4})-(?<m>\d{2})$");
        if (!m.Success)
        {
            m = Regex.Match(expiry, @"^(?<m>\d{1,2})\s*/\s*(?<y>\d{2}|\d{4})$");
            if (m.Success)
            {
                var yy = m.Groups["y"].Value;
                expiry = $"{(yy.Length == 2 ? "20" + yy : yy)}-{m.Groups["m"].Value.PadLeft(2, '0')}";
            }
        }
        if (!Regex.IsMatch(expiry, @"^\d{4}-(0[1-9]|1[0-2])$"))
            throw new PaymentException(400, "invalid_card", "Expiry must be YYYY-MM (or MM/YY).");
        if (!Regex.IsMatch(c.SecurityCode ?? string.Empty, @"^\d{3,4}$"))
            throw new PaymentException(400, "invalid_card", "Security code must be 3-4 digits.");
        if (string.IsNullOrWhiteSpace(c.Name))
            throw new PaymentException(400, "invalid_card", "Cardholder name is required.");
        if (c.BillingAddress is null || !Regex.IsMatch(c.BillingAddress.CountryCode ?? string.Empty, "^[A-Za-z]{2}$"))
            throw new PaymentException(400, "invalid_card", "billingAddress.countryCode (2 letters) is required.");
        return c with
        {
            Number = number,
            Expiry = expiry,
            BillingAddress = c.BillingAddress with { CountryCode = c.BillingAddress.CountryCode.ToUpperInvariant() }
        };
    }
}
