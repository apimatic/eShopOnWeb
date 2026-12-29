using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLineInput(int CatalogItemId, int Quantity);

public record CardDto(string? Number, string? Expiry, string? SecurityCode, string? Name, BillingAddressInput? BillingAddress);

public record SavedCardView(string PaymentMethodId, string? Brand, string? Last4, string? Expiry, string? NameOnCard, string Description);

public record PaymentView(string Status, decimal Amount, string Currency, string? CardBrand, string? CardLast4, string? PayPalOrderId,
    string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt, string? CaptureId, string? CaptureStatus,
    decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount, decimal RefundedAmount, IReadOnlyList<RefundView> Refunds);

public record RefundView(string? RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);

public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderView(int OrderId, string BuyerId, DateTimeOffset OrderDate, string Status, decimal Total, string Currency,
    IReadOnlyList<OrderLineView> Items, PaymentView? Payment);

/// <summary>Per-key mutual exclusion on a fixed set of locks (nothing is kept per key).</summary>
public sealed class KeyedLocks
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> Take<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }
}

public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan ReauthLimit = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLocks _locks;
    private readonly TimeProvider _clock;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, KeyedLocks locks, TimeProvider clock, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _locks = locks;
        _clock = clock;
        _logger = logger;
    }

    // ================================================================ orders

    public async Task<OrderView> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLineInput>? lines, AddressDto? shipTo, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0) throw Bad("An order needs at least one item.");
        if (lines.Count > 100) throw Bad("Too many order lines.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000)) throw Bad("Quantities must be between 1 and 1000.");

        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLineInput(g.Key, g.Sum(x => x.Quantity))).ToList();
        if (merged.Any(l => l.Quantity > 1000)) throw Bad("Quantities must be between 1 and 1000.");
        var ids = merged.Select(l => l.CatalogItemId).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0) throw new PaymentException(404, "catalog_item_not_found", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        // Prices always come from the catalog, never from the caller.
        var items = merged.Select(l =>
        {
            var c = catalog.Single(x => x.Id == l.CatalogItemId);
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "placeholder.png" : c.PictureUri), c.Price, l.Quantity);
        }).ToList();

        var address = new Address(
            Or(shipTo?.Street), Or(shipTo?.City), shipTo?.State ?? "", Or(shipTo?.Country), Or(shipTo?.ZipCode));
        var order = new Order(buyerId, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} placed.", order.Id);
        return ToView(order, null, Array.Empty<PaymentRefund>());

        static string Or(string? s) => string.IsNullOrWhiteSpace(s) ? "N/A" : s.Trim();
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.Where(r => ids.Contains(r.OrderId)).ToListAsync(ct);
        return orders.Select(o => ToView(o, payments.FirstOrDefault(p => p.OrderId == o.Id), refunds.Where(r => r.OrderId == o.Id).ToList())).ToList();
    }

    // ================================================================ saved cards

    public async Task<SavedCardView> SaveCardAsync(string buyerId, CardDto? dto, CancellationToken ct)
    {
        var card = ValidateCard(dto, requireSecurityCode: false);
        var vaulted = await _paypal.VaultCardAsync(CustomerId(buyerId), card, ct);
        var entity = new SavedCard
        {
            BuyerId = buyerId,
            VaultTokenId = vaulted.TokenId,
            Brand = vaulted.Brand,
            Last4 = vaulted.Last4 ?? card.Number[^4..],
            Expiry = vaulted.Expiry ?? card.Expiry,
            NameOnCard = vaulted.Name ?? card.Name
        };
        _db.SavedCards.Add(entity);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Card saved as payment method {PaymentMethodId}.", entity.Id);
        return ToView(entity);
    }

    public async Task<IReadOnlyList<SavedCardView>> ListCardsAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedCards.Where(c => c.BuyerId == buyerId && c.IsActive).OrderBy(c => c.Id).ToListAsync(ct)).Select(ToView).ToList();

    public Task DeleteCardAsync(string buyerId, int id, CancellationToken ct) =>
        _locks.Take($"card-{id}", async () =>
        {
            // Another shopper's card, or an unknown id, looks exactly the same: 404.
            var card = await _db.SavedCards.FirstOrDefaultAsync(c => c.Id == id && c.BuyerId == buyerId, ct)
                       ?? throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
            if (!card.IsActive) return 0; // already removed: the repeat is a success
            await _paypal.DeleteVaultTokenAsync(card.VaultTokenId, ct); // a token PayPal no longer knows is as good as deleted
            card.IsActive = false;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Saved card {PaymentMethodId} removed.", id);
            return 0;
        }, ct);

    private static SavedCardView ToView(SavedCard c) =>
        new(c.Id.ToString(CultureInfo.InvariantCulture), c.Brand, c.Last4, c.Expiry, c.NameOnCard,
            $"{c.Brand ?? "Card"} ending {c.Last4}, expires {c.Expiry}");

    private static string CustomerId(string buyerId) =>
        "es" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buyerId.ToLowerInvariant())))[..30].ToLowerInvariant();

    // ================================================================ pay (authorize)

    public Task<OrderView> PayAsync(string buyerId, int orderId, int? savedCardId, CardDto? cardDto, CancellationToken ct) =>
        _locks.Take($"order-{orderId}", async () =>
        {
            var order = await LoadOrder(orderId, buyerId, ct);
            var pay = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

            // A repeat (double-click, retry after the first request succeeded) is answered with what already happened.
            if (order.Status is OrderStatus.Authorized or OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
                return await ViewAsync(order, ct);
            if (order.Status == OrderStatus.Cancelled) throw new PaymentException(409, "order_cancelled", "The order was cancelled.");

            if ((savedCardId is null) == (cardDto is null))
                throw Bad("Provide either card details or the id of a saved payment method, not both and not neither.");

            string? vaultToken = null;
            CardInput? card = null;
            SavedCard? saved = null;
            if (savedCardId is not null)
            {
                // Cross-operation invariant: the handle must be one this shopper vaulted and that is still active.
                saved = await _db.SavedCards.FirstOrDefaultAsync(c => c.Id == savedCardId && c.BuyerId == buyerId && c.IsActive, ct)
                        ?? throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
                vaultToken = saved.VaultTokenId;
            }
            else
            {
                card = ValidateCard(cardDto, requireSecurityCode: false);
            }

            var total = order.Total();
            if (total <= 0) throw Bad("The order total must be positive.");

            if (pay is null)
            {
                pay = new OrderPayment { OrderId = orderId, BuyerId = buyerId };
                _db.OrderPayments.Add(pay);
            }
            pay.Amount = total;
            pay.Currency = _paypal.Currency;
            pay.SavedCardId = saved?.Id.ToString(CultureInfo.InvariantCulture);
            order.Status = OrderStatus.PaymentPending; // intent is recorded before PayPal is called
            await _db.SaveChangesAsync(ct);

            try
            {
                var r = await _paypal.AuthorizeAsync(orderId, pay.PaymentKey, pay.PaymentAttempt, total, vaultToken, card, ct);
                pay.PayPalOrderId = r.PayPalOrderId;
                pay.PayPalOrderStatus = r.PayPalOrderStatus;
                pay.AuthorizationId = r.AuthorizationId;
                pay.AuthorizationStatus = r.AuthorizationStatus;
                pay.AuthorizationExpiresAt = r.ExpiresAt;
                pay.AuthorizedAt = _clock.GetUtcNow();
                pay.CardBrand = r.CardBrand ?? saved?.Brand;
                pay.CardLast4 = r.CardLast4 ?? saved?.Last4 ?? card?.Number[^4..];
                pay.LastError = null;
                order.Status = OrderStatus.Authorized;
                await _db.SaveChangesAsync(ct);
                _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId}.",
                    orderId, r.PayPalOrderId, r.AuthorizationId);
            }
            catch (PaymentException ex)
            {
                pay.LastError = Trim(ex.Message);
                if (!ex.OutcomeUnknown)
                {
                    // Definitive refusal: the order can be paid again (with a new PayPal request id).
                    pay.PaymentAttempt++;
                    order.Status = OrderStatus.AwaitingPayment;
                }
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            return await ViewAsync(order, ct);
        }, ct);

    // ================================================================ fulfil (capture)

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken ct) =>
        _locks.Take($"order-{orderId}", async () =>
        {
            var order = await LoadOrder(orderId, null, ct);
            if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
                return await ViewAsync(order, ct); // already fulfilled: the repeat is the answer
            if (order.Status == OrderStatus.Cancelled) throw new PaymentException(409, "order_cancelled", "The order was cancelled; it cannot be fulfilled.");
            var pay = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
            if (order.Status != OrderStatus.Authorized || pay?.AuthorizationId is null)
                throw new PaymentException(409, "not_authorized", "The order has no payment authorization; the shopper has to pay first.");

            var now = _clock.GetUtcNow();
            var state = await _paypal.GetAuthorizationAsync(pay.AuthorizationId, ct);
            var status = state.Status ?? string.Empty;
            if (status is "VOIDED" or "DENIED")
                throw new PaymentException(409, "authorization_unusable",
                    $"Authorization {pay.AuthorizationId} is {status}; it cannot be captured or renewed. Ask the shopper to pay the order again (cancel it, then place a new order).");

            // A capture that already happened but whose answer was lost replays under the same request id: no renewal then.
            var stale = status is not "CAPTURED" and not "PARTIALLY_CAPTURED"
                        && ((state.ExpiresAt is not null && state.ExpiresAt <= now)
                            || now - (state.UpdatedAt ?? state.CreatedAt ?? pay.AuthorizedAt ?? now) > HonorPeriod);
            if (stale)
            {
                var since = state.CreatedAt ?? pay.AuthorizedAt ?? now;
                if (now - since > ReauthLimit)
                    throw new PaymentException(409, "authorization_cannot_be_renewed",
                        $"Authorization {pay.AuthorizationId} is {(now - since).Days} days old; PayPal can only renew an authorization within 29 days. " +
                        "Cancel the order (void) and ask the shopper to pay again.");
                try
                {
                    pay.RenewalCount++;
                    state = await _paypal.ReauthorizeAsync(pay.AuthorizationId, pay.Amount, pay.RenewalCount, ct);
                    if (!string.IsNullOrEmpty(state.Id)) pay.AuthorizationId = state.Id;
                    pay.AuthorizationStatus = state.Status;
                    pay.AuthorizationExpiresAt = state.ExpiresAt;
                    await _db.SaveChangesAsync(ct);
                    _logger.LogInformation("Authorization renewed for order {OrderId}: {AuthorizationId}.", orderId, pay.AuthorizationId);
                }
                catch (PaymentException ex) when (!ex.OutcomeUnknown)
                {
                    throw new PaymentException(409, "authorization_cannot_be_renewed",
                        $"Authorization {pay.AuthorizationId} has gone stale and PayPal refused to renew it ({ex.Message}). " +
                        "Cancel the order (void) and ask the shopper to pay again.", ex.DebugId, false, ex);
                }
            }

            var capture = await _paypal.CaptureAsync(orderId, pay.PaymentKey, pay.AuthorizationId, pay.Amount, ct);
            pay.CaptureId = capture.CaptureId;
            pay.CaptureStatus = capture.Status;
            pay.CapturedAmount = capture.Amount ?? pay.Amount;
            pay.PayPalFee = capture.Fee;
            pay.NetAmount = capture.Net;
            pay.CapturedAt = _clock.GetUtcNow();
            pay.AuthorizationStatus = "CAPTURED";
            order.Status = OrderStatus.Fulfilled;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId}.", orderId, capture.CaptureId);
            return await ViewAsync(order, ct);
        }, ct);

    // ================================================================ cancel (void)

    public Task<OrderView> CancelAsync(int orderId, CancellationToken ct) =>
        _locks.Take($"order-{orderId}", async () =>
        {
            var order = await LoadOrder(orderId, null, ct);
            if (order.Status == OrderStatus.Cancelled) return await ViewAsync(order, ct);
            if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
                throw new PaymentException(409, "already_fulfilled", "The order was already fulfilled; the money has moved. Refund it instead.");
            if (order.Status == OrderStatus.PaymentPending)
                throw new PaymentException(409, "payment_in_progress", "A payment attempt is in flight; repeat the pay request to settle it, then cancel.");

            var pay = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
            if (order.Status == OrderStatus.Authorized && pay?.AuthorizationId is not null)
            {
                await _paypal.VoidAsync(orderId, pay.PaymentKey, pay.AuthorizationId, ct);
                pay.AuthorizationStatus = "VOIDED";
                await _db.SaveChangesAsync(ct);
                _logger.LogInformation("Authorization {AuthorizationId} voided for order {OrderId}.", pay.AuthorizationId, orderId);
            }
            order.Status = OrderStatus.Cancelled;
            await _db.SaveChangesAsync(ct);
            return await ViewAsync(order, ct);
        }, ct);

    // ================================================================ refunds

    public record RefundOutcome(string? RefundId, string Status, decimal Amount, string IdempotencyKey, int OrderId, decimal RefundedTotal,
        decimal RemainingRefundable, string OrderStatus);

    public Task<RefundOutcome> RefundAsync(string buyerId, int orderId, string? key, decimal? requestedAmount, CancellationToken ct) =>
        _locks.Take($"order-{orderId}", async () =>
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > 80 || !key.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'))
                throw Bad("idempotencyKey is required (max 80 characters: letters, digits, '-', '_', '.').");
            key = key.Trim();

            var order = await LoadOrder(orderId, buyerId, ct);
            var pay = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
            if (pay?.CaptureId is null || pay.CapturedAmount is null)
                throw new PaymentException(409, "not_captured", "Nothing was captured for this order, so there is nothing to refund.");

            var existing = await _db.PaymentRefunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == key, ct);
            var refunded = await _db.PaymentRefunds.Where(r => r.OrderId == orderId && r.Status != "FAILED" && r.IdempotencyKey != key)
                .SumAsync(r => (decimal?)r.Amount, ct) ?? 0m;
            var remaining = pay.CapturedAmount.Value - refunded;

            if (requestedAmount is { } ra && (ra <= 0 || decimal.Round(ra, 2) != ra)) throw Bad("amount must be positive with at most two decimals.");

            if (existing is { Status: "FAILED" })
            {
                // a refused attempt under this key left nothing behind: the key can be tried again like a new request
                _db.PaymentRefunds.Remove(existing);
                await _db.SaveChangesAsync(ct);
                existing = null;
            }

            if (existing is not null)
            {
                // Same key = same refund. A different amount under a used key is a conflicting request.
                if (requestedAmount is { } a && a != existing.Amount)
                    throw new PaymentException(409, "idempotency_key_conflict", "This idempotency key was already used with a different amount.");
                if (existing.PayPalRefundId is not null) return Outcome(existing, pay, order);
                // reserved but unconfirmed: settle it (same PayPal request id, so PayPal does not refund twice)
            }
            else
            {
                var amount = requestedAmount ?? remaining;
                if (amount <= 0 || amount > remaining)
                    throw new PaymentException(422, "refund_exceeds_captured",
                        $"Cannot refund {PayPalGateway.Fmt(amount)}; only {PayPalGateway.Fmt(Math.Max(remaining, 0))} of the captured amount is still refundable.");
                existing = new PaymentRefund { OrderId = orderId, IdempotencyKey = key, Amount = amount, Currency = pay.Currency };
                _db.PaymentRefunds.Add(existing); // reserves the amount before PayPal is called
                await _db.SaveChangesAsync(ct);
            }

            try
            {
                var r = await _paypal.RefundAsync(orderId, pay.PaymentKey, pay.CaptureId, key, existing.Amount, requestedAmount is null, ct);
                existing.PayPalRefundId = r.RefundId;
                existing.Status = r.Status ?? "COMPLETED";
                pay.RefundedAmount = await SumRefunds(orderId, ct);
                order.Status = pay.RefundedAmount >= pay.CapturedAmount ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded;
                pay.CaptureStatus = pay.RefundedAmount >= pay.CapturedAmount ? "REFUNDED" : "PARTIALLY_REFUNDED";
                await _db.SaveChangesAsync(ct);
                _logger.LogInformation("Order {OrderId} refund {RefundId} ({Amount}).", orderId, r.RefundId, existing.Amount);
                return Outcome(existing, pay, order);
            }
            catch (PaymentException ex) when (!ex.OutcomeUnknown)
            {
                existing.Status = "FAILED"; // frees the reserved amount
                existing.Reason = Trim(ex.Message);
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }, ct);

    private async Task<decimal> SumRefunds(int orderId, CancellationToken ct)
    {
        // The row being settled has not been saved as non-pending yet in memory-only providers: save first.
        await _db.SaveChangesAsync(ct);
        return await _db.PaymentRefunds.Where(r => r.OrderId == orderId && r.Status != "FAILED" && r.PayPalRefundId != null)
            .SumAsync(r => (decimal?)r.Amount, ct) ?? 0m;
    }

    private static RefundOutcome Outcome(PaymentRefund r, OrderPayment pay, Order order) =>
        new(r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, r.OrderId, pay.RefundedAmount,
            (pay.CapturedAmount ?? 0m) - pay.RefundedAmount, order.Status.ToString());

    // ================================================================ reconciliation

    public async Task<object> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw Bad("'to' must be after 'from'.");
        var search = await _paypal.SearchTransactionsAsync(from, to, ct);

        var captures = await _db.OrderPayments.Where(p => p.CaptureId != null && p.CapturedAt >= from && p.CapturedAt <= to).ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.Where(r => r.PayPalRefundId != null && r.CreatedAt >= from && r.CreatedAt <= to).ToListAsync(ct);
        // a capture/refund id is the legal match key for a PayPal row
        var byCapture = captures.ToDictionary(c => c.CaptureId!, c => c);
        var byRefund = refunds.GroupBy(r => r.PayPalRefundId!).ToDictionary(g => g.Key, g => g.First());

        var matchedCaptures = new HashSet<string>();
        var matchedRefunds = new HashSet<string>();
        var rows = new List<object>();
        var paypalOnly = new List<object>();
        foreach (var t in search.Transactions)
        {
            string? kind = null; int? orderId = null;
            foreach (var id in new[] { t.TransactionId, t.ReferenceId }.Where(x => !string.IsNullOrEmpty(x)))
            {
                if (byCapture.TryGetValue(id!, out var c)) { kind = "capture"; orderId = c.OrderId; matchedCaptures.Add(id!); break; }
                if (byRefund.TryGetValue(id!, out var r)) { kind = "refund"; orderId = r.OrderId; matchedRefunds.Add(id!); break; }
            }
            var row = new { t.TransactionId, t.ReferenceId, t.EventCode, t.Status, t.Date, t.Amount, t.Currency, t.InvoiceId, matched = kind is not null, kind, orderId };
            rows.Add(row);
            if (kind is null) paypalOnly.Add(row);
        }

        var eshopOnly = captures.Where(c => !matchedCaptures.Contains(c.CaptureId!))
            .Select(c => (object)new { kind = "capture", orderId = c.OrderId, id = c.CaptureId, amount = c.CapturedAmount, at = c.CapturedAt })
            .Concat(refunds.Where(r => !matchedRefunds.Contains(r.PayPalRefundId!))
                .Select(r => (object)new { kind = "refund", orderId = r.OrderId, id = r.PayPalRefundId, amount = (decimal?)r.Amount, at = (DateTimeOffset?)r.CreatedAt }))
            .ToList();

        return new
        {
            from, to,
            truncated = search.Truncated,
            windows = search.Windows,
            paypalTransactionCount = search.Transactions.Count,
            matchedCount = rows.Count - paypalOnly.Count,
            paypalOnly,
            eshopOnly,
            transactions = rows
        };
    }

    // ================================================================ helpers

    private async Task<Order> LoadOrder(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Another shopper's order is indistinguishable from a missing one.
        if (order is null || (buyerId is not null && order.BuyerId != buyerId))
            throw new PaymentException(404, "order_not_found", "Order not found.");
        return order;
    }

    private async Task<OrderView> ViewAsync(Order order, CancellationToken ct)
    {
        var pay = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == order.Id, ct);
        var refunds = await _db.PaymentRefunds.Where(r => r.OrderId == order.Id).ToListAsync(ct);
        return ToView(order, pay, refunds);
    }

    private OrderView ToView(Order o, OrderPayment? p, IReadOnlyList<PaymentRefund> refunds) =>
        new(o.Id, o.BuyerId, o.OrderDate, o.Status.ToString(), o.Total(), p?.Currency is { Length: > 0 } c ? c : _paypal.Currency,
            o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            p is null ? null : new PaymentView(o.Status.ToString(), p.Amount, p.Currency, p.CardBrand, p.CardLast4, p.PayPalOrderId, p.AuthorizationId,
                p.AuthorizationStatus, p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
                p.RefundedAmount,
                refunds.Where(r => r.Status != "FAILED").Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt)).ToList()));

    private CardInput ValidateCard(CardDto? dto, bool requireSecurityCode)
    {
        if (dto is null) throw Bad("Card details are required.");
        var digits = new string((dto.Number ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length is < 12 or > 19 || !Luhn(digits)) throw Bad("The card number is not valid.");

        var expiry = NormalizeExpiry(dto.Expiry) ?? throw Bad("The card expiry must look like YYYY-MM or MM/YY.");
        var ym = expiry.Split('-');
        var expiresEnd = new DateTime(int.Parse(ym[0], CultureInfo.InvariantCulture), int.Parse(ym[1], CultureInfo.InvariantCulture), 1).AddMonths(1);
        if (expiresEnd <= _clock.GetUtcNow().UtcDateTime) throw Bad("The card has expired.");

        var cvc = string.IsNullOrWhiteSpace(dto.SecurityCode) ? null : dto.SecurityCode.Trim();
        if (cvc is null && requireSecurityCode) throw Bad("The security code is required.");
        if (cvc is not null && (cvc.Length is < 3 or > 4 || !cvc.All(char.IsDigit))) throw Bad("The security code is not valid.");

        var billing = dto.BillingAddress;
        if (billing is not null && (string.IsNullOrWhiteSpace(billing.CountryCode) || billing.CountryCode.Trim().Length != 2))
            throw Bad("billingAddress.countryCode must be a 2-letter ISO country code.");

        return new CardInput(digits, expiry, cvc, string.IsNullOrWhiteSpace(dto.Name) ? null : dto.Name.Trim(),
            billing is null ? null : billing with { CountryCode = billing.CountryCode.Trim().ToUpperInvariant() });
    }

    private static string? NormalizeExpiry(string? e)
    {
        if (string.IsNullOrWhiteSpace(e)) return null;
        e = e.Trim();
        string? year = null, month = null;
        if (e.Length == 7 && e[4] == '-') { year = e[..4]; month = e[5..]; }
        else if (e.Contains('/'))
        {
            var p = e.Split('/');
            if (p.Length == 2) { month = p[0]; year = p[1].Length == 2 ? "20" + p[1] : p[1]; }
        }
        if (year is null || month is null || year.Length != 4 || !int.TryParse(year, out _) || !int.TryParse(month, out var m) || m is < 1 or > 12) return null;
        return $"{year}-{m:00}";
    }

    private static bool Luhn(string digits)
    {
        var sum = 0; var alt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (alt) { d *= 2; if (d > 9) d -= 9; }
            sum += d; alt = !alt;
        }
        return sum % 10 == 0;
    }

    private static PaymentException Bad(string msg) => new(400, "invalid_request", msg);

    private static string Trim(string s) => s.Length <= 900 ? s : s[..900];
}

public record AddressDto(string? Street, string? City, string? State, string? Country, string? ZipCode);
