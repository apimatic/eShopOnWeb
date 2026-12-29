using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record OrderLineRequest(int CatalogItemId, int Quantity);

public sealed record PaymentMethodView(string PaymentMethodId, string Brand, string Last4, string Expiry, string Description);

public sealed record RefundView(string RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);

public sealed record PaymentView(
    string Status, string Currency, decimal Amount, string? AuthorizationId, string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt, string? CaptureId, string? CaptureStatus, decimal? CapturedAmount,
    decimal? PayPalFee, decimal? NetAmount, decimal RefundedAmount, string? CardBrand, string? CardLast4,
    string? LastFailure, IReadOnlyList<RefundView> Refunds);

public sealed record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public sealed record OrderView(int OrderId, DateTimeOffset OrderDate, string Status, decimal Total, string Currency,
    IReadOnlyList<OrderLineView> Items, PaymentView? Payment);

public sealed record ReconciliationEntry(string TransactionId, string Kind, int? OrderId, decimal? Amount, string? Currency,
    string? PayPalStatus, DateTimeOffset? Date, string Note);

public sealed record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, int SlicesTotal, int SlicesRead,
    int PagesRead, string? PayPalLastRefreshed, IReadOnlyList<ReconciliationEntry> Matched,
    IReadOnlyList<ReconciliationEntry> PayPalOnly, IReadOnlyList<ReconciliationEntry> EShopOnly, IReadOnlyList<string> Errors);

public sealed class PaymentService
{
    private static readonly Regex InvoicePattern = new(@"^eshop-order-(\d+)", RegexOptions.Compiled);
    private static readonly Regex KeyPattern = new(@"^[A-Za-z0-9_\-]{1,48}$", RegexOptions.Compiled);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, IUriComposer uriComposer,
        ILogger<PaymentService> logger)
    {
        _db = db; _paypal = paypal; _locks = locks; _uriComposer = uriComposer; _logger = logger;
    }

    // ───────────────────────── orders ─────────────────────────

    public async Task<OrderView> PlaceOrderAsync(string owner, IReadOnlyList<OrderLineRequest>? lines, Address? shipTo, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0) throw new PaymentException(400, "An order needs at least one item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000)) throw new PaymentException(400, "Quantity must be between 1 and 1000.");

        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLineRequest(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = merged.Select(m => m.CatalogItemId).ToList();
        var items = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var missing = ids.Except(items.Select(i => i.Id)).ToList();
        if (missing.Count > 0) throw new PaymentException(404, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = merged.Select(m =>
        {
            var item = items.First(i => i.Id == m.CatalogItemId);
            var pic = string.IsNullOrEmpty(item.PictureUri) ? "n/a" : _uriComposer.ComposePicUri(item.PictureUri);
            return new OrderItem(new CatalogItemOrdered(item.Id, item.Name, string.IsNullOrEmpty(pic) ? "n/a" : pic), item.Price, m.Quantity);
        }).ToList();

        var order = new Order(owner, shipTo ?? new Address("n/a", "n/a", "n/a", "n/a", "n/a"), orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} placed for {Owner}", order.Id, owner);
        return ToView(order, null);
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string owner, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == owner)
            .OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => ToView(o, payments.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    private OrderView ToView(Order o, Payment? p) => new(o.Id, o.OrderDate, o.Status.ToString(), o.Total(), _paypal.Currency,
        o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        p is null ? null : ToView(p));

    private static PaymentView ToView(Payment p) => new(
        p.CaptureId is null ? (p.AuthorizationId is null ? "NotAuthorized" : "Authorized") : "Captured",
        p.Currency, p.Amount, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus,
        p.CapturedAmount, p.PayPalFee, p.NetAmount, p.RefundedTotal(), p.CardBrand, p.CardLast4, p.LastFailure,
        p.Refunds.Select(ToView).ToList());

    private static RefundView ToView(PaymentRefund r) => new(r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt);

    private async Task<Order> LoadOrderAsync(int orderId, string? owner, CancellationToken ct)
    {
        var q = _db.Orders.Include(o => o.OrderItems).Where(o => o.Id == orderId);
        if (owner is not null) q = q.Where(o => o.BuyerId == owner);
        return await q.FirstOrDefaultAsync(ct) ?? throw new PaymentException(404, "Order not found.");
    }

    private Task<Payment?> LoadPaymentAsync(int orderId, CancellationToken ct) =>
        _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

    // ───────────────────────── pay (authorize) ─────────────────────────

    public async Task<OrderView> PayAsync(string owner, int orderId, CardInput? card, string? paymentMethodId, CancellationToken ct)
    {
        if ((card is null) == string.IsNullOrWhiteSpace(paymentMethodId))
            throw new PaymentException(400, "Provide either card details or a paymentMethodId, not both and not neither.");
        if (card is not null) ValidateCard(card);

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, owner, ct);
        var payment = await LoadPaymentAsync(orderId, ct);

        // Already authorized (double click, caller retry): that is the success.
        if (payment?.AuthorizationId is not null) return ToView(order, payment);
        if (order.Status != OrderStatus.AwaitingPayment)
            throw new PaymentException(409, $"Order is {order.Status} and cannot be paid.");

        SavedPaymentMethod? saved = null;
        if (card is null)
        {
            saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
                s => s.PublicId == paymentMethodId && s.OwnerId == owner && s.DeletedAt == null, ct)
                ?? throw new PaymentException(404, "Saved payment method not found.");
        }

        var amount = order.Total();
        if (amount <= 0) throw new PaymentException(422, "Order total must be greater than zero.");
        if (payment is null)
        {
            payment = new Payment { OrderId = orderId, BuyerId = owner, Currency = _paypal.Currency, Amount = amount };
            _db.Payments.Add(payment);
            await _db.SaveChangesAsync(ct);
        }

        var key = $"eshop-pay-{orderId}-{payment.KeyToken}-{payment.Attempt}";
        AuthorizationInfo auth;
        try
        {
            auth = await WithReplay(() => _paypal.AuthorizeAsync(key, orderId, amount, card, saved?.PayPalVaultId));
        }
        catch (ProviderUnavailableException) { throw; }
        catch (ProviderRefusedException ex) when (ex.ProviderStatus >= 500) { throw; }
        catch (PaymentException ex)
        {
            // Definitive refusal (declined, invalid card...): the next try is a new intent with a new key.
            payment.Attempt++;
            payment.LastFailure = Truncate(ex.Message);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        payment.PayPalOrderId = auth.PayPalOrderId;
        payment.AuthorizationId = auth.AuthorizationId;
        payment.AuthorizationStatus = auth.Status;
        payment.AuthorizedAt = auth.CreatedAt ?? DateTimeOffset.UtcNow;
        payment.AuthorizationExpiresAt = auth.ExpiresAt;
        payment.SavedPaymentMethodId = saved?.PublicId;
        payment.CardBrand = saved?.Brand ?? auth.CardBrand;
        payment.CardLast4 = saved?.Last4 ?? auth.CardLast4 ?? LastDigits(card?.Number);
        payment.LastFailure = null;
        order.SetStatus(OrderStatus.Authorized);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} authorized: paypal order {PayPalOrderId}, authorization {AuthorizationId}",
            orderId, auth.PayPalOrderId, auth.AuthorizationId);
        return ToView(order, payment);
    }

    // ───────────────────────── fulfil (capture) ─────────────────────────

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, null, ct);
        var payment = await LoadPaymentAsync(orderId, ct);

        if (payment?.CaptureId is not null) return ToView(order, payment);   // already fulfilled
        if (payment?.AuthorizationId is null || order.Status != OrderStatus.Authorized)
            throw new PaymentException(409, $"Order {orderId} is {order.Status}; only an order with an authorized payment can be fulfilled.");

        var authId = payment.AuthorizationId;
        var current = await _paypal.GetAuthorizationAsync(authId, ct);
        if (current.Status is "VOIDED" or "DENIED")
            throw NotRenewable(orderId, payment, $"the authorization is {current.Status}");

        if (current.Status is not ("CAPTURED" or "PARTIALLY_CAPTURED"))
        {
            var now = DateTimeOffset.UtcNow;
            var started = payment.AuthorizedAt ?? current.CreatedAt ?? now;
            var stale = (current.ExpiresAt is { } exp && exp <= now) || started.AddDays(3) <= now;
            if (stale)
            {
                if (started.AddDays(29) <= now)
                    throw NotRenewable(orderId, payment, "it is older than the 29 days PayPal allows for reauthorization");
                try
                {
                    var re = await WithReplay(() => _paypal.ReauthorizeAsync(authId, payment.Amount,
                        $"eshop-reauth-{orderId}-{payment.KeyToken}-{payment.ReauthorizationCount + 1}"));
                    payment.AuthorizationId = authId = re.AuthorizationId;
                    payment.AuthorizationStatus = re.Status;
                    payment.AuthorizationExpiresAt = re.ExpiresAt ?? payment.AuthorizationExpiresAt;
                    payment.ReauthorizationCount++;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    _logger.LogInformation("Order {OrderId} authorization renewed as {AuthorizationId}", orderId, re.AuthorizationId);
                }
                catch (ProviderRefusedException ex) when (ex.ProviderStatus < 500)
                {
                    throw NotRenewable(orderId, payment,
                        "PayPal refused to reauthorize it" + (ex.Issues.Count > 0 ? $" ({string.Join(", ", ex.Issues)})" : ""), ex.DebugId);
                }
            }
        }

        var key = $"eshop-capture-{orderId}-{payment.KeyToken}";
        CaptureInfo cap;
        try
        {
            cap = await WithReplay(() => _paypal.CaptureAsync(authId, payment.Amount, key));
        }
        catch (ProviderRefusedException ex) when (ex.ProviderStatus is 409 or 422)
        {
            // Maybe an earlier request already captured and we never heard back: settle by PayPal's record.
            var latest = await _paypal.GetAuthorizationAsync(authId, ct);
            if (latest.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                cap = await WithReplay(() => _paypal.CaptureAsync(authId, payment.Amount, key));
            else if (latest.Status is "VOIDED" or "DENIED" || ex.HasIssue("AUTHORIZATION_EXPIRED") || ex.HasIssue("AUTH_EXPIRED"))
                throw NotRenewable(orderId, payment, $"PayPal reports it as {latest.Status}/expired", ex.DebugId);
            else throw;
        }

        payment.CaptureId = cap.CaptureId;
        payment.CaptureStatus = cap.Status;
        payment.CapturedAt = DateTimeOffset.UtcNow;
        payment.CapturedAmount = cap.Amount;
        payment.PayPalFee = cap.Fee;
        payment.NetAmount = cap.Net;
        payment.AuthorizationStatus = "CAPTURED";
        order.SetStatus(OrderStatus.Fulfilled);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} status {Status}", orderId, cap.CaptureId, cap.Status);
        return ToView(order, payment);
    }

    private static PaymentException NotRenewable(int orderId, Payment p, string why, string? debugId = null) =>
        new(409, $"Order {orderId} cannot be fulfilled: authorization {p.AuthorizationId} can no longer be renewed ({why}). " +
                 $"Cancel the order and ask the shopper to place and pay a new one, or contact PayPal support.", debugId);

    // ───────────────────────── cancel (void) ─────────────────────────

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, null, ct);
        var payment = await LoadPaymentAsync(orderId, ct);

        if (order.Status == OrderStatus.Cancelled) return ToView(order, payment);
        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            throw new PaymentException(409, "The order is already fulfilled; use the refunds endpoint instead.");

        if (payment?.AuthorizationId is { } authId)
        {
            var key = $"eshop-void-{orderId}-{payment.KeyToken}";
            try
            {
                payment.VoidStatus = await WithReplay(() => _paypal.VoidAsync(authId, key));
            }
            catch (ProviderRefusedException ex) when (ex.ProviderStatus is 409 or 422)
            {
                var latest = await _paypal.GetAuthorizationAsync(authId, ct);
                if (latest.Status != "VOIDED") throw;
                payment.VoidStatus = "VOIDED";
            }
            payment.AuthorizationStatus = "VOIDED";
        }
        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} cancelled; authorization released", orderId);
        return ToView(order, payment);
    }

    // ───────────────────────── refunds ─────────────────────────

    public async Task<RefundView> RefundAsync(string owner, int orderId, string? idempotencyKey, decimal? requested, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || !KeyPattern.IsMatch(idempotencyKey))
            throw new PaymentException(400, "idempotencyKey is required (1-48 characters: letters, digits, '-' or '_').");
        if (requested is { } r && (r <= 0 || decimal.Round(r, 2) != r))
            throw new PaymentException(400, "amount must be positive with at most 2 decimal places.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, owner, ct);
        var payment = await LoadPaymentAsync(orderId, ct);
        if (payment?.CaptureId is not { } captureId)
            throw new PaymentException(409, "Only a fulfilled (captured) order can be refunded; an unfulfilled order is cancelled instead.");

        var existing = payment.Refunds.FirstOrDefault(x => x.IdempotencyKey == idempotencyKey);
        if (existing is not null)
        {
            if (requested is { } q && q != existing.Amount)
                throw new PaymentException(409, "This idempotencyKey was already used for a different amount.");
            return ToView(existing);
        }

        var captured = payment.CapturedAmount ?? payment.Amount;
        var remaining = captured - payment.RefundedTotal();
        if (remaining <= 0) throw new PaymentException(422, "The captured payment has already been fully refunded.");
        var amount = requested ?? remaining;
        if (amount > remaining)
            throw new PaymentException(422, $"Refund of {amount:0.00} exceeds the refundable balance of {remaining:0.00}.");

        var info = await WithReplay(() => _paypal.RefundAsync(captureId, amount,
            $"eshop-refund-{orderId}-{payment.KeyToken}-{idempotencyKey}"));

        var row = new PaymentRefund
        {
            PaymentId = payment.Id, IdempotencyKey = idempotencyKey, PayPalRefundId = info.RefundId,
            Status = info.Status, Amount = amount, CreatedAt = DateTimeOffset.UtcNow
        };
        payment.Refunds.Add(row);
        order.SetStatus(payment.RefundedTotal() >= captured ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} refunded {Amount}: refund {RefundId}", orderId, amount, info.RefundId);
        return ToView(row);
    }

    // ───────────────────────── saved cards ─────────────────────────

    public async Task<PaymentMethodView> SaveCardAsync(string owner, CardInput card, CancellationToken ct)
    {
        ValidateCard(card);
        var last4 = LastDigits(card.Number)!;
        var expiry = NormalizeExpiryForKey(card.Expiry!);

        using var _ = await _locks.AcquireAsync($"vault:{owner}", ct);
        var rows = await _db.SavedPaymentMethods
            .Where(s => s.OwnerId == owner && s.Last4 == last4 && s.Expiry == expiry).ToListAsync(ct);
        var active = rows.FirstOrDefault(s => s.DeletedAt == null);
        if (active is not null) return ToView(active);   // saved before: that is the success

        // The generation keeps a delete-then-resave from replaying the deleted token inside PayPal's key window.
        var key = "eshop-vault-" + Hash($"{owner}|{last4}|{expiry}|{rows.Count}")[..40];
        var vaulted = await WithReplay(() => _paypal.VaultCardAsync(key, "u" + Hash(owner)[..30], card));

        var row = new SavedPaymentMethod
        {
            OwnerId = owner, PayPalVaultId = vaulted.VaultId, PayPalCustomerId = vaulted.CustomerId,
            Brand = vaulted.Brand, Last4 = last4, Expiry = expiry
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Card saved for {Owner}: {Brand} ending {Last4}", owner, row.Brand, row.Last4);
        return ToView(row);
    }

    public async Task<IReadOnlyList<PaymentMethodView>> ListCardsAsync(string owner, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(s => s.OwnerId == owner && s.DeletedAt == null).OrderBy(s => s.Id).ToListAsync(ct))
        .Select(ToView).ToList();

    public async Task DeleteCardAsync(string owner, string paymentMethodId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"vault:{owner}", ct);
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
            s => s.PublicId == paymentMethodId && s.OwnerId == owner && s.DeletedAt == null, ct)
            ?? throw new PaymentException(404, "Saved payment method not found.");
        try
        {
            await WithReplay(async () => { await _paypal.DeleteVaultTokenAsync(row.PayPalVaultId); return true; });
        }
        catch (ProviderRefusedException ex) when (ex.ProviderStatus == 404)
        {
            // already gone at PayPal: that is the success
        }
        row.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static PaymentMethodView ToView(SavedPaymentMethod s) =>
        new(s.PublicId, s.Brand, s.Last4, s.Expiry, $"{s.Brand} ending {s.Last4}, expires {s.Expiry}");

    // ───────────────────────── reconciliation ─────────────────────────

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(400, "'to' must be after 'from'.");
        if (to - from > TimeSpan.FromDays(366)) throw new PaymentException(400, "The range may not exceed 366 days.");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(120));

        var slices = new List<(DateTimeOffset s, DateTimeOffset e)>();
        for (var s = from; s < to; s = s.AddDays(30)) slices.Add((s, s.AddDays(30) < to ? s.AddDays(30) : to));

        var rows = new Dictionary<string, SearchRow>();
        var errors = new List<string>();
        string? refreshed = null;
        int pages = 0, slicesRead = 0;
        foreach (var (s, e) in slices)
        {
            var ok = true;
            for (int page = 1, total = 1; page <= total; page++)
            {
                if (page > 200) { ok = false; errors.Add($"slice {s:u}..{e:u}: more than 200 pages, truncated."); break; }
                try
                {
                    var res = await _paypal.SearchTransactionsAsync(s, e, page, budget.Token);
                    pages++; total = res.TotalPages; refreshed ??= res.LastRefreshed;
                    foreach (var r in res.Rows) rows[r.TransactionId] = r;
                }
                catch (Exception ex) when (ex is PaymentException or OperationCanceledException)
                {
                    ok = false;
                    errors.Add($"slice {s:u}..{e:u} page {page}: {(ex is OperationCanceledException ? "time budget exhausted" : ex.Message)}");
                    break;
                }
            }
            if (ok) slicesRead++;
            if (budget.IsCancellationRequested) break;
        }

        // eShop side: captures and refunds recorded in the range.
        var payments = await _db.Payments.Include(p => p.Refunds)
            .Where(p => (p.CapturedAt != null && p.CapturedAt >= from && p.CapturedAt <= to)
                        || p.Refunds.Any(r => r.CreatedAt >= from && r.CreatedAt <= to))
            .ToListAsync(ct);
        var ours = new Dictionary<string, (int OrderId, string Kind, decimal Amount, DateTimeOffset? At)>();
        foreach (var p in payments)
        {
            if (p.CaptureId is not null && p.CapturedAt >= from && p.CapturedAt <= to)
                ours[p.CaptureId] = (p.OrderId, "capture", p.CapturedAmount ?? p.Amount, p.CapturedAt);
            foreach (var r in p.Refunds.Where(r => r.CreatedAt >= from && r.CreatedAt <= to))
                ours[r.PayPalRefundId] = (p.OrderId, "refund", r.Amount, r.CreatedAt);
        }

        var matched = new List<ReconciliationEntry>();
        var paypalOnly = new List<ReconciliationEntry>();
        var seen = new HashSet<string>();
        foreach (var r in rows.Values)
        {
            if (ours.TryGetValue(r.TransactionId, out var o))
            {
                seen.Add(r.TransactionId);
                matched.Add(new(r.TransactionId, o.Kind, o.OrderId, r.Amount, r.Currency, r.Status, r.InitiatedAt, "matched by PayPal transaction id"));
            }
            else if (r.CustomId is not null && InvoicePattern.Match(r.CustomId) is { Success: true } m)
            {
                paypalOnly.Add(new(r.TransactionId, "paypal-transaction", int.Parse(m.Groups[1].Value), r.Amount, r.Currency, r.Status, r.InitiatedAt,
                    "PayPal transaction carries an eShop order reference but eShop has no capture/refund with this id recorded"));
            }
            else
            {
                paypalOnly.Add(new(r.TransactionId, "paypal-transaction", null, r.Amount, r.Currency, r.Status, r.InitiatedAt,
                    "PayPal transaction unknown to eShop"));
            }
        }
        var eshopOnly = ours.Where(kv => !seen.Contains(kv.Key))
            .Select(kv => new ReconciliationEntry(kv.Key, kv.Value.Kind, kv.Value.OrderId, kv.Value.Amount, _paypal.Currency, null, kv.Value.At,
                "eShop recorded this but PayPal's report has no such transaction (PayPal reporting can lag up to 3 hours)")).ToList();

        return new ReconciliationReport(from, to, errors.Count == 0, slices.Count, slicesRead, pages, refreshed,
            matched, paypalOnly, eshopOnly, errors);
    }

    // ───────────────────────── helpers ─────────────────────────

    /// <summary>A write whose outcome is unknown is replayed once under the same PayPal-Request-Id; PayPal answers with what it holds.</summary>
    private static async Task<T> WithReplay<T>(Func<Task<T>> write)
    {
        try { return await write(); }
        catch (ProviderUnavailableException) { return await write(); }
    }

    private static void ValidateCard(CardInput card)
    {
        var digits = (card.Number ?? "").Count(char.IsDigit);
        if (string.IsNullOrWhiteSpace(card.Number) || digits < 12 || digits > 19 || card.Number.Any(c => !char.IsDigit(c) && c != ' ' && c != '-'))
            throw new PaymentException(400, "A valid card number is required.");
        if (string.IsNullOrWhiteSpace(card.Expiry) || !Regex.IsMatch(card.Expiry.Trim(), @"^(\d{4}-\d{2}|\d{1,2}/\d{2}(\d{2})?)$"))
            throw new PaymentException(400, "Card expiry must be YYYY-MM or MM/YY.");
    }

    private static string NormalizeExpiryForKey(string expiry)
    {
        var e = expiry.Trim();
        if (e.Length == 7 && e[4] == '-') return e;
        var parts = e.Split('/');
        return $"{(parts[1].Length == 2 ? "20" + parts[1] : parts[1])}-{parts[0].PadLeft(2, '0')}";
    }

    private static string? LastDigits(string? number)
    {
        var d = (number ?? "").Where(char.IsDigit).ToArray();
        return d.Length >= 4 ? new string(d[^4..]) : null;
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    private static string Truncate(string s) => s.Length <= 480 ? s : s[..480];
}
