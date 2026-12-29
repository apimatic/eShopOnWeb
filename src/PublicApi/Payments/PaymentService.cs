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

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record OrderLine(int CatalogItemId, int Quantity);

/// <summary>Application orchestration: eShop state in the catalog DB, money movement through <see cref="PayPalGateway"/>.</summary>
public class PaymentService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly IUriComposer _uriComposer;
    private readonly TimeProvider _clock;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, IUriComposer uriComposer,
        TimeProvider clock, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _locks = locks;
        _uriComposer = uriComposer;
        _clock = clock;
        _logger = logger;
    }

    // ================================================================= orders

    public async Task<(Order order, OrderPayment payment)> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLine> lines,
        Address? shipTo, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0)
            throw new PaymentException(400, "invalid_request", "An order needs at least one item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000))
            throw new PaymentException(400, "invalid_request", "Quantities must be between 1 and 1000.");
        var wanted = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLine(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = wanted.Select(w => w.CatalogItemId).ToList();
        var catalog = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, "catalog_item_not_found", $"Unknown catalog item(s): {string.Join(", ", missing)}.");

        var items = wanted.Select(w =>
        {
            var c = catalog.First(x => x.Id == w.CatalogItemId);
            var ordered = new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(c.PictureUri));
            return new OrderItem(ordered, c.Price, w.Quantity);
        }).ToList();

        var address = shipTo ?? new Address("Not provided", "Not provided", "NA", "Not provided", "00000");
        var order = new Order(buyerId, address, items);
        var total = order.Total();
        if (total <= 0 || decimal.Round(total, 2) != total)
            throw new PaymentException(400, "invalid_total", "The order total must be positive with at most two decimals.");

        await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        var payment = new OrderPayment
        {
            OrderId = order.Id,
            BuyerId = buyerId,
            InvoiceRef = $"ESHOP-{order.Id}-{Guid.NewGuid():N}"[..40],
            Amount = total,
            Currency = _paypal.Currency,
            State = PaymentState.AwaitingPayment
        };
        _db.OrderPayments.Add(payment);
        await _db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return (order, payment);
    }

    public async Task<List<(Order order, OrderPayment payment)>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => p.BuyerId == buyerId).OrderByDescending(p => p.OrderId).ToListAsync(ct);
        var orderIds = payments.Select(p => p.OrderId).ToList();
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => orderIds.Contains(o.Id)).ToListAsync(ct);
        return payments.Select(p => (orders.First(o => o.Id == p.OrderId), p)).ToList();
    }

    private async Task<OrderPayment> OwnedPaymentAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var p = await _db.OrderPayments.FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
        // Another shopper's order is reported exactly like a missing one.
        if (p is null || (buyerId is not null && !string.Equals(p.BuyerId, buyerId, StringComparison.Ordinal)))
            throw new PaymentException(404, "order_not_found", "Order not found.");
        // The tracked entity may be stale if another request in this process changed the row.
        await _db.Entry(p).ReloadAsync(ct);
        return p;
    }

    // ================================================================= pay (authorize)

    public Task<OrderPayment> PayAsync(string buyerId, int orderId, CardInput? card, string? paymentMethodId, CancellationToken ct) =>
        _locks.RunAsync($"order:{orderId}", async () =>
        {
            var p = await OwnedPaymentAsync(orderId, buyerId, ct);
            if (p.State == PaymentState.Cancelled)
                throw new PaymentException(409, "order_cancelled", "The order was cancelled.");
            if (p.State != PaymentState.AwaitingPayment)
                return p; // a repeat of a payment already authorized (or beyond) is the same success

            if ((card is null) == (paymentMethodId is null))
                throw new PaymentException(400, "invalid_request", "Provide either card details or a paymentMethodId.");

            string? vaultId = null;
            SavedPaymentMethod? saved = null;
            if (paymentMethodId is not null)
            {
                saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m =>
                    m.VaultId == paymentMethodId && m.OwnerId == buyerId && m.DeletedAt == null, ct);
                if (saved is null)
                    throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
                vaultId = saved.VaultId;
            }

            var requestId = $"pay:{p.InvoiceRef}:{p.PayPalAttemptKey()}";
            Task Persist(string payPalOrderId, CancellationToken t)
            {
                p.PayPalOrderId = payPalOrderId;
                return _db.SaveChangesAsync(t);
            }

            AuthResult auth;
            try
            {
                auth = await Converge.Once<AuthResult>(
                    // find: a previous attempt (same request id) already created the PayPal order -> read its authorization
                    async t =>
                    {
                        if (p.PayPalOrderId is null) return null;
                        var view = await _paypal.GetOrderAsync(p.PayPalOrderId, t);
                        var a = view.Authorizations.FirstOrDefault(x => x.Status != "VOIDED" && x.Status != "DENIED");
                        return a is null || a.Amount != p.Amount
                            ? null
                            : new AuthResult(p.PayPalOrderId, a.Id, a.Status, a.ExpiresAt, a.Amount!.Value, p.CardBrand, p.CardLastDigits);
                    },
                    t => _paypal.AuthorizeAsync(orderId, p.InvoiceRef, p.Amount, card, vaultId, requestId, Persist, t),
                    ct);
            }
            catch (PaymentException ex) when (ex.StatusCode is 422 or 409 && !ex.OutcomeUnknown)
            {
                // A definite rejection: the next attempt (maybe another card) must use a fresh PayPal request id.
                p.PayAttempt++;
                p.PayPalOrderId = null;
                await _db.SaveChangesAsync(ct);
                throw;
            }

            p.PayPalOrderId = auth.PayPalOrderId;
            p.AuthorizationId = auth.AuthorizationId;
            p.AuthorizationStatus = auth.Status;
            p.AuthorizationExpiresAt = auth.ExpiresAt;
            p.State = PaymentState.Authorized;
            p.PaymentMethodId = saved?.VaultId;
            p.CardBrand = saved?.Brand ?? auth.Brand;
            p.CardLastDigits = saved?.LastDigits ?? auth.LastDigits ?? card?.LastDigits;
            await _db.SaveChangesAsync(ct);
            return p;
        }, ct);

    // ================================================================= fulfil (capture)

    public Task<OrderPayment> FulfilAsync(int orderId, CancellationToken ct) =>
        _locks.RunAsync($"order:{orderId}", async () =>
        {
            var p = await OwnedPaymentAsync(orderId, null, ct);
            switch (p.State)
            {
                case PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded:
                    return p; // already fulfilled: same success
                case PaymentState.AwaitingPayment:
                    throw new PaymentException(409, "not_paid", "The order has no authorized payment to capture.");
                case PaymentState.Cancelled:
                    throw new PaymentException(409, "order_cancelled", "The order was cancelled; nothing to capture.");
            }

            var capture = await Converge.Once<CaptureResult>(
                async t => await FindCaptureAsync(p, t),
                async t => await CaptureWithRenewalAsync(p, t),
                ct);

            p.CaptureId = capture.Id;
            p.CaptureStatus = capture.Status;
            p.CapturedAmount = capture.Amount ?? p.Amount;
            p.PayPalFee = capture.Fee;
            p.NetAmount = capture.Net;
            p.AuthorizationStatus = "CAPTURED";
            p.CapturedAt = _clock.GetUtcNow();
            p.State = PaymentState.Captured;
            await _db.SaveChangesAsync(ct);
            return p;
        }, ct);

    private async Task<CaptureResult?> FindCaptureAsync(OrderPayment p, CancellationToken ct)
    {
        if (p.CaptureId is not null) return await _paypal.GetCaptureAsync(p.CaptureId, ct);
        if (p.PayPalOrderId is null) return null;
        var view = await _paypal.GetOrderAsync(p.PayPalOrderId, ct);
        var invoice = p.InvoiceRef;
        var hit = view.Captures.FirstOrDefault(c => c.InvoiceId == invoice && c.Capture.Status != "DECLINED" && c.Capture.Status != "FAILED");
        return hit.Capture is null ? null : await _paypal.GetCaptureAsync(hit.Capture.Id, ct);
    }

    private async Task<CaptureResult> CaptureWithRenewalAsync(OrderPayment p, CancellationToken ct)
    {
        var auth = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, ct);
        if (auth.Status == "VOIDED")
            throw new PaymentException(409, "authorization_voided", "The authorization was voided; ask the shopper to pay again.");
        if (auth.Status == "CAPTURED" || auth.Status == "PARTIALLY_CAPTURED")
        {
            var found = await FindCaptureAsync(p, ct);
            if (found is not null) return found;
        }
        if (IsStale(auth)) await RenewAsync(p, auth, ct);

        try
        {
            return await _paypal.CaptureAsync(p.AuthorizationId!, p.Amount, p.OrderId, p.InvoiceRef, $"capture:{p.InvoiceRef}", ct);
        }
        catch (PaymentException ex) when (ex.StatusCode is 422 or 409 or 404 && !ex.OutcomeUnknown)
        {
            // Refused: decide whether the authorization went stale (renew and retry once) or already captured.
            var now = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, ct);
            if (now.Status == "CAPTURED")
            {
                var found = await FindCaptureAsync(p, ct);
                if (found is not null) return found;
            }
            if (now.Status != "VOIDED" && (IsStale(now) || ex.Issues.Any(i => i.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase))))
            {
                await RenewAsync(p, now, ct);
                return await _paypal.CaptureAsync(p.AuthorizationId!, p.Amount, p.OrderId, p.InvoiceRef, $"capture:{p.InvoiceRef}", ct);
            }
            throw;
        }
    }

    private bool IsStale(AuthInfo a) => a.ExpiresAt is { } exp && exp <= _clock.GetUtcNow();

    private async Task RenewAsync(OrderPayment p, AuthInfo current, CancellationToken ct)
    {
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(current.Id, $"reauth:{p.InvoiceRef}:{current.Id}", ct);
            p.AuthorizationId = renewed.Id;
            p.AuthorizationStatus = renewed.Status;
            p.AuthorizationExpiresAt = renewed.ExpiresAt;
            await _db.SaveChangesAsync(ct);
        }
        catch (PaymentException ex) when (!ex.OutcomeUnknown && ex.StatusCode is >= 400 and < 500)
        {
            throw new PaymentException(409, "authorization_not_renewable",
                $"The payment authorization for order {p.OrderId} has expired and PayPal refused to renew it " +
                "(authorizations cannot be renewed once 30 days old). Cancel this order and ask the shopper to place and pay a new one. " +
                $"PayPal said: {ex.Message}", ex)
            { DebugId = ex.DebugId, Issues = ex.Issues };
        }
    }

    // ================================================================= cancel (void)

    public Task<OrderPayment> CancelAsync(int orderId, CancellationToken ct) =>
        _locks.RunAsync($"order:{orderId}", async () =>
        {
            var p = await OwnedPaymentAsync(orderId, null, ct);
            switch (p.State)
            {
                case PaymentState.Cancelled:
                    return p;
                case PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded:
                    throw new PaymentException(409, "already_fulfilled", "The order is already fulfilled; use a refund instead.");
                case PaymentState.AwaitingPayment:
                    p.State = PaymentState.Cancelled;
                    await _db.SaveChangesAsync(ct);
                    return p;
            }

            await Converge.Once<AuthInfo>(
                async t =>
                {
                    var a = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, t);
                    return a.Status == "VOIDED" ? a : null;
                },
                async t =>
                {
                    var a = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, t);
                    if (a.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                        throw new PaymentException(409, "already_fulfilled", "The authorization was already captured; use a refund instead.");
                    return await _paypal.VoidAsync(p.AuthorizationId!, $"void:{p.InvoiceRef}", t);
                },
                ct);
            p.State = PaymentState.Cancelled;
            p.AuthorizationStatus = "VOIDED";
            await _db.SaveChangesAsync(ct);
            return p;
        }, ct);

    // ================================================================= refunds

    public Task<(PaymentRefund refund, OrderPayment payment)> RefundAsync(string buyerId, int orderId, decimal? amount,
        string idempotencyKey, string? note, CancellationToken ct) =>
        _locks.RunAsync($"order:{orderId}", async () =>
        {
            if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
                throw new PaymentException(400, "invalid_request", "An idempotencyKey (1-128 characters) is required.");
            var p = await OwnedPaymentAsync(orderId, buyerId, ct);

            var existing = await _db.PaymentRefunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, ct);
            if (existing is not null)
            {
                if (amount is not null && amount != existing.Amount)
                    throw new PaymentException(409, "idempotency_key_reused", "That idempotencyKey was already used for a different amount.");
                return (existing, p);
            }

            if (p.CaptureId is null || p.State is not (PaymentState.Captured or PaymentState.PartiallyRefunded))
                throw new PaymentException(409, "not_refundable", "Only a fulfilled order with a remaining captured balance can be refunded.");
            var captured = p.CapturedAmount ?? p.Amount;
            var remaining = captured - p.RefundedAmount;
            var requested = amount ?? remaining;
            if (requested <= 0 || decimal.Round(requested, 2) != requested)
                throw new PaymentException(400, "invalid_amount", "The refund amount must be positive with at most two decimals.");
            if (requested > remaining)
                throw new PaymentException(422, "refund_exceeds_capture", $"At most {remaining.ToString("F2", CultureInfo.InvariantCulture)} {p.Currency} can still be refunded.");

            var requestId = $"refund:{p.InvoiceRef}:{Hash(idempotencyKey)}";
            var result = await Converge.Once<RefundResult>(
                async t =>
                {
                    if (p.PayPalOrderId is null) return null;
                    var view = await _paypal.GetOrderAsync(p.PayPalOrderId, t);
                    var hit = view.Refunds.FirstOrDefault(r => r.CustomId == requestId);
                    return hit.Refund;
                },
                t => _paypal.RefundAsync(p.CaptureId!, requested, requestId, note, t),
                ct);

            var row = new PaymentRefund
            {
                OrderId = orderId,
                BuyerId = buyerId,
                IdempotencyKey = idempotencyKey,
                Amount = result.Amount ?? requested,
                PayPalRefundId = result.Id,
                Status = result.Status
            };
            _db.PaymentRefunds.Add(row);
            if (result.Status is not ("FAILED" or "CANCELLED"))
            {
                p.RefundedAmount += row.Amount;
                p.State = p.RefundedAmount >= captured ? PaymentState.Refunded : PaymentState.PartiallyRefunded;
            }
            await _db.SaveChangesAsync(ct);
            return (row, p);
        }, ct);

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32].ToLowerInvariant();

    // ================================================================= saved cards

    public async Task<List<SavedPaymentMethod>> ListCardsAsync(string ownerId, CancellationToken ct) =>
        await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.OwnerId == ownerId && m.DeletedAt == null)
            .OrderBy(m => m.Id).ToListAsync(ct);

    public Task<SavedPaymentMethod> SaveCardAsync(string ownerId, CardInput card, string? idempotencyKey, CancellationToken ct) =>
        _locks.RunAsync($"cards:{ownerId}", async () =>
        {
            // The same card saved twice (double click) is one saved card.
            var dup = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == ownerId && m.DeletedAt == null
                && m.LastDigits == card.LastDigits && m.Expiry == card.Expiry, ct);
            if (dup is not null) return dup;

            var customer = "eshop" + Hash(ownerId)[..24];
            var requestId = "card:" + Hash(ownerId + "|" + (idempotencyKey ?? Guid.NewGuid().ToString("N")));
            var vault = await _paypal.SaveCardAsync(customer, card, requestId, ct);

            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.VaultId == vault.Id, ct);
            if (row is not null && row.OwnerId != ownerId)
                throw new PaymentException(409, "payment_method_conflict", "That card could not be saved.");
            if (row is null)
            {
                row = new SavedPaymentMethod { VaultId = vault.Id, OwnerId = ownerId };
                _db.SavedPaymentMethods.Add(row);
            }
            row.Brand = vault.Brand;
            row.LastDigits = vault.LastDigits;
            row.Expiry = vault.Expiry;
            row.CardholderName = vault.Name;
            row.DeletedAt = null;
            await _db.SaveChangesAsync(ct);
            return row;
        }, ct);

    public Task<bool> DeleteCardAsync(string ownerId, string paymentMethodId, CancellationToken ct) =>
        _locks.RunAsync($"cards:{ownerId}", async () =>
        {
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.VaultId == paymentMethodId && m.OwnerId == ownerId && m.DeletedAt == null, ct);
            if (row is null) throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
            await _paypal.DeleteCardAsync(row.VaultId, ct);
            row.DeletedAt = _clock.GetUtcNow();
            await _db.SaveChangesAsync(ct);
            return true;
        }, ct);

    // ================================================================= reconciliation

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(400, "invalid_range", "'to' must be after 'from'.");
        const int MaxWindows = 40, MaxPagesPerWindow = 200;
        var windows = new List<(DateTimeOffset s, DateTimeOffset e)>();
        for (var s = from; s < to; s = s.AddDays(31))
            windows.Add((s, s.AddDays(31) < to ? s.AddDays(31) : to));
        var complete = windows.Count <= MaxWindows;
        windows = windows.Take(MaxWindows).ToList();

        var rows = new List<TransactionRow>();
        int pagesRead = 0;
        string? lastRefreshed = null;
        foreach (var (s, e) in windows)
        {
            int page = 1, totalPages;
            do
            {
                var r = await _paypal.SearchAsync(s, e, page, ct);
                rows.AddRange(r.Rows);
                lastRefreshed = r.LastRefreshed ?? lastRefreshed;
                totalPages = r.TotalPages;
                pagesRead++;
                page++;
                if (page <= totalPages && page > MaxPagesPerWindow) { complete = false; break; }
            } while (page <= totalPages);
        }
        // adjacent windows share a boundary instant: de-duplicate
        rows = rows.GroupBy(r => r.TransactionId ?? Guid.NewGuid().ToString()).Select(g => g.First()).ToList();

        var payments = await _db.OrderPayments.AsNoTracking().ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => r.PayPalRefundId != null).ToListAsync(ct);
        var byCapture = payments.Where(p => p.CaptureId != null).ToDictionary(p => p.CaptureId!, p => p);
        var byRefund = refunds.ToDictionary(r => r.PayPalRefundId!, r => r);
        var byInvoice = payments.ToDictionary(p => p.InvoiceRef, p => p);

        var matched = new List<ReconciliationLine>();
        var paypalOnly = new List<ReconciliationLine>();
        var seenCaptures = new HashSet<string>();
        var seenRefunds = new HashSet<string>();
        foreach (var row in rows)
        {
            var id = row.TransactionId ?? "";
            if (byCapture.TryGetValue(id, out var cp))
            {
                seenCaptures.Add(id);
                var ok = row.Amount == cp.CapturedAmount && string.Equals(row.Currency, cp.Currency, StringComparison.OrdinalIgnoreCase);
                matched.Add(new ReconciliationLine(row, cp.OrderId, "capture", ok ? "matched" : "amount_mismatch"));
            }
            else if (byRefund.TryGetValue(id, out var rf))
            {
                seenRefunds.Add(id);
                var ok = row.Amount is null || Math.Abs(row.Amount.Value) == rf.Amount;
                matched.Add(new ReconciliationLine(row, rf.OrderId, "refund", ok ? "matched" : "amount_mismatch"));
            }
            else if (row.InvoiceId is { } inv && byInvoice.TryGetValue(inv, out var ip))
                paypalOnly.Add(new ReconciliationLine(row, ip.OrderId, "invoice", "paypal_transaction_not_recorded_in_eshop"));
            else
                paypalOnly.Add(new ReconciliationLine(row, null, null, "paypal_transaction_unknown_to_eshop"));
        }

        var eshopOnly = new List<EShopOnlyLine>();
        foreach (var cp in payments.Where(p => p.CaptureId != null && p.CapturedAt >= from && p.CapturedAt <= to && !seenCaptures.Contains(p.CaptureId!)))
            eshopOnly.Add(new EShopOnlyLine(cp.OrderId, "capture", cp.CaptureId!, cp.CapturedAmount, cp.Currency));
        foreach (var rf in refunds.Where(r => r.CreatedAt >= from && r.CreatedAt <= to && !seenRefunds.Contains(r.PayPalRefundId!)))
            eshopOnly.Add(new EShopOnlyLine(rf.OrderId, "refund", rf.PayPalRefundId!, rf.Amount, payments.FirstOrDefault(p => p.OrderId == rf.OrderId)?.Currency ?? ""));

        return new ReconciliationReport(from, to, complete, pagesRead, windows.Count, lastRefreshed, rows.Count,
            matched, paypalOnly, eshopOnly);
    }
}

public sealed record ReconciliationLine(TransactionRow Transaction, int? OrderId, string? MatchedBy, string Status);
public sealed record EShopOnlyLine(int OrderId, string Kind, string PayPalId, decimal? Amount, string Currency);
public sealed record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, int PagesRead, int Windows,
    string? PayPalLastRefreshed, int PayPalTransactionCount,
    IReadOnlyList<ReconciliationLine> Matched, IReadOnlyList<ReconciliationLine> PayPalOnly, IReadOnlyList<EShopOnlyLine> EShopOnly);

internal static class PaymentExtensions
{
    public static string PayPalAttemptKey(this OrderPayment p) => p.PayAttempt.ToString(CultureInfo.InvariantCulture);
}

/// <summary>find -> write -> on a refusal or unknown outcome, find again and answer with what PayPal holds.</summary>
internal static class Converge
{
    public static async Task<T> Once<T>(Func<CancellationToken, Task<T?>> find, Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        if (await find(ct) is { } done) return done;
        try
        {
            return await write(ct);
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown || ex.StatusCode is >= 400 and < 500)
        {
            PaymentException? findFailure = null;
            try { if (await find(CancellationToken.None) is { } landed) return landed; }
            catch (PaymentException f) { findFailure = f; }
            if (findFailure is not null && ex.OutcomeUnknown) throw ex;
            throw;
        }
    }
}
