using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Order/payment/saved-card use cases. Every state-changing action runs under a per-key turn and is idempotent in effect.</summary>
public sealed class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxAuthorizationAge = TimeSpan.FromDays(29);
    private const int ReportPageSize = 500;
    private const int ReportMaxPagesPerWindow = 200;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _locks = locks;
        _logger = logger;
    }

    // ================================================================ orders

    public async Task<OrderView> CreateOrder(string buyerId, CreateOrderPayload payload)
    {
        if (payload.Items is null || payload.Items.Count == 0)
            throw new PaymentException(PaymentFailureKind.Invalid, "At least one item is required.");
        if (payload.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(PaymentFailureKind.Invalid, "Quantities must be between 1 and 1000.");

        var wanted = payload.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync();
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(PaymentFailureKind.Invalid, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "/images/placeholder.png" : c.PictureUri),
            c.Price, wanted[c.Id])).ToList();

        var a = payload.ShipToAddress;
        var address = new Address(a?.Street ?? "n/a", a?.City ?? "n/a", a?.State ?? "", a?.Country ?? "n/a", a?.ZipCode ?? "n/a");
        var order = new Order(buyerId, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync();
        return ToView(order, null);
    }

    public async Task<List<OrderView>> MyOrders(string buyerId)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems)
            .Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync();
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.PaymentRecords.AsNoTracking().Include(p => p.Refunds)
            .Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId);
        return orders.Select(o => ToView(o, payments.GetValueOrDefault(o.Id))).ToList();
    }

    // ================================================================ pay (authorize)

    public async Task<OrderView> Pay(string buyerId, int orderId, PayPayload request)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadOrder(orderId, buyerId);
        var pay = await LoadPayment(orderId);

        // A repeat (double click, retry) is the success: the hold already exists.
        if (pay?.AuthorizationId is not null) return ToView(order, pay);

        if (order.Status != OrderStatus.AwaitingPayment)
            throw new PaymentException(PaymentFailureKind.Conflict, $"Order {orderId} is {order.Status} and cannot be paid.");

        var hasCard = request.Card is not null;
        var hasSaved = request.PaymentMethodId is not null;
        if (hasCard == hasSaved)
            throw new PaymentException(PaymentFailureKind.Invalid, "Provide either card details or a paymentMethodId, not both and not neither.");

        CardInput? card = null;
        string? vaultId = null;
        if (hasSaved)
        {
            var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s =>
                s.Id == request.PaymentMethodId && s.OwnerId == buyerId && s.DeletedAt == null);
            if (saved is null) throw new PaymentException(PaymentFailureKind.NotFound, "Saved card not found.");
            vaultId = saved.VaultTokenId;
        }
        else
        {
            card = ToCardInput(request.Card!);
        }

        var amount = order.Total();
        if (amount <= 0 || Math.Round(amount, 2) != amount)
            throw new PaymentException(PaymentFailureKind.Invalid, "The order total is not a payable amount.");

        if (pay is null)
        {
            pay = new PaymentRecord { OrderId = orderId, BuyerId = buyerId, Currency = _paypal.Currency, Amount = amount, InvoiceId = NewInvoiceId(orderId) };
            _db.PaymentRecords.Add(pay);
            await _db.SaveChangesAsync();
        }

        // Same attempt => same PayPal request id => a replay after a dropped call finds what PayPal did.
        var requestId = $"eshop-pay-{pay.InvoiceId}"; // unique per payment attempt
        AuthorizeResult result;
        try
        {
            result = await _paypal.Authorize(pay.InvoiceId, amount, card, vaultId, requestId);
        }
        catch (PaymentException ex) when (ex.Kind is PaymentFailureKind.Rejected or PaymentFailureKind.PayerActionRequired)
        {
            pay.Attempt++; // a definite refusal: the next try (maybe another card) gets a fresh key
            pay.InvoiceId = NewInvoiceId(orderId);
            await _db.SaveChangesAsync();
            throw;
        }

        pay.PayPalOrderId = result.PayPalOrderId;
        pay.AuthorizationId = result.Authorization.Id;
        pay.AuthorizationStatus = result.Authorization.Status;
        pay.AuthorizedAt = result.Authorization.CreatedAt ?? DateTimeOffset.UtcNow;
        pay.AuthorizationExpiresAt = result.Authorization.ExpiresAt;
        pay.Amount = amount;
        pay.CardBrand = result.Brand;
        pay.CardLastDigits = result.LastDigits;
        order.SetStatus(OrderStatus.Authorized);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} authorized ({AuthorizationId})", orderId, pay.AuthorizationId);
        return ToView(order, pay);
    }

    // ================================================================ fulfil (capture)

    public async Task<OrderView> Fulfil(int orderId)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadOrder(orderId, null);
        var pay = await LoadPayment(orderId);

        if (pay?.AuthorizationId is null)
            throw new PaymentException(PaymentFailureKind.Conflict, $"Order {orderId} has no authorized payment to capture.");
        if (pay.CaptureId is not null) return ToView(order, pay); // repeat: already taken
        if (order.Status == OrderStatus.Cancelled)
            throw new PaymentException(PaymentFailureKind.Conflict, $"Order {orderId} was cancelled.");

        var auth = await _paypal.GetAuthorization(pay.AuthorizationId);
        switch (auth.Status)
        {
            case "CAPTURED" or "PARTIALLY_CAPTURED":
                // A capture whose answer was lost: adopt what PayPal holds.
                var landed = pay.PayPalOrderId is null ? null : await _paypal.FindCapture(pay.PayPalOrderId);
                if (landed is null)
                    throw new PaymentException(PaymentFailureKind.Conflict, "PayPal reports the authorization as captured but the capture could not be found; check PayPal.");
                return await RecordCapture(order, pay, landed);
            case "VOIDED":
                throw new PaymentException(PaymentFailureKind.Conflict, "The authorization was voided; the shopper must pay again.");
            case "DENIED":
                throw new PaymentException(PaymentFailureKind.Conflict, "The authorization was denied; the shopper must pay again.");
        }

        var now = DateTimeOffset.UtcNow;
        var created = auth.CreatedAt ?? pay.AuthorizedAt ?? now;
        var expired = (auth.ExpiresAt is { } exp && exp < now) || now - created >= MaxAuthorizationAge;
        if (expired) throw CannotRenew(orderId, "the authorization has expired");

        var reauthorized = false;
        if (now - created > HonorPeriod)
        {
            await Renew(pay, orderId); // honor period over: renew before taking the money
            reauthorized = true;
        }

        CaptureInfo capture;
        try
        {
            capture = await Capture(pay, orderId);
        }
        catch (PaymentException ex) when (!reauthorized && ex.Kind is PaymentFailureKind.Rejected or PaymentFailureKind.Conflict
                                          && (ex.HasIssue("EXPIRED") || ex.HasIssue("AUTHORIZATION")))
        {
            _logger.LogWarning("Capture for order {OrderId} refused as stale ({Issue}); renewing once", orderId, ex.Issue);
            await Renew(pay, orderId);
            capture = await Capture(pay, orderId);
        }
        return await RecordCapture(order, pay, capture);
    }

    private Task<CaptureInfo> Capture(PaymentRecord pay, int orderId) =>
        _paypal.Capture(pay.AuthorizationId!, pay.Amount, $"eshop-cap-{orderId}-{pay.AuthorizationId}");

    private async Task Renew(PaymentRecord pay, int orderId)
    {
        try
        {
            var renewed = await _paypal.Reauthorize(pay.AuthorizationId!, pay.Amount, $"eshop-reauth-{orderId}-{pay.AuthorizationId}-{pay.ReauthorizationCount}");
            pay.AuthorizationId = renewed.Id;
            pay.AuthorizationStatus = renewed.Status;
            pay.AuthorizationExpiresAt = renewed.ExpiresAt;
            pay.ReauthorizationCount++;
            await _db.SaveChangesAsync();
            _logger.LogWarning("Order {OrderId}: stale authorization renewed", orderId);
        }
        catch (PaymentException ex) when (ex.Kind is PaymentFailureKind.Rejected or PaymentFailureKind.Conflict or PaymentFailureKind.NotFound)
        {
            throw CannotRenew(orderId, $"PayPal refused to renew it{(ex.Issue is null ? "" : " (" + ex.Issue + ")")}", ex);
        }
    }

    private static PaymentException CannotRenew(int orderId, string why, Exception? inner = null) => new(
        PaymentFailureKind.Conflict,
        $"Order {orderId} cannot be fulfilled: {why} and cannot be renewed. Cancel the order and ask the shopper to place and pay a new order.",
        inner: inner);

    private async Task<OrderView> RecordCapture(Order order, PaymentRecord pay, CaptureInfo capture)
    {
        pay.CaptureId = capture.Id;
        pay.CaptureStatus = capture.Status;
        pay.CapturedAmount = capture.Gross ?? pay.Amount;
        pay.PayPalFee = capture.Fee;
        pay.NetAmount = capture.Net;
        pay.CapturedAt = DateTimeOffset.UtcNow;
        pay.AuthorizationStatus = "CAPTURED";
        order.SetStatus(OrderStatus.Fulfilled);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} captured ({CaptureId}, {Status})", order.Id, capture.Id, capture.Status);
        if (capture.Status is "DECLINED" or "FAILED")
            throw new PaymentException(PaymentFailureKind.Rejected, $"PayPal reported the capture as {capture.Status}.");
        return ToView(order, pay);
    }

    // ================================================================ cancel (void)

    public async Task<OrderView> Cancel(int orderId)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadOrder(orderId, null);
        var pay = await LoadPayment(orderId);

        if (order.Status == OrderStatus.Cancelled) return ToView(order, pay);
        if (pay?.CaptureId is not null)
            throw new PaymentException(PaymentFailureKind.Conflict, "The order was already fulfilled and its money taken; use a refund instead.");

        if (pay?.AuthorizationId is not null)
        {
            try
            {
                await _paypal.VoidAuthorization(pay.AuthorizationId, $"eshop-void-{orderId}-{pay.AuthorizationId}");
            }
            catch (PaymentException ex) when (ex.Kind is PaymentFailureKind.Conflict or PaymentFailureKind.Rejected)
            {
                var current = await _paypal.GetAuthorization(pay.AuthorizationId);
                if (current.Status != "VOIDED") throw;
            }
            pay.AuthorizationStatus = "VOIDED";
        }
        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} cancelled", orderId);
        return ToView(order, pay);
    }

    // ================================================================ refunds

    public async Task<RefundResult> Refund(string buyerId, int orderId, RefundPayload request)
    {
        var key = request.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 100)
            throw new PaymentException(PaymentFailureKind.Invalid, "idempotencyKey is required (1-100 characters).");
        if (request.Amount is { } a && (a <= 0 || Math.Round(a, 2) != a))
            throw new PaymentException(PaymentFailureKind.Invalid, "amount must be a positive amount with at most two decimals.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadOrder(orderId, buyerId);
        var pay = await LoadPayment(orderId);
        if (pay?.CaptureId is null || pay.CapturedAmount is null)
            throw new PaymentException(PaymentFailureKind.Conflict, "Only a fulfilled (captured) order can be refunded.");

        var existing = pay.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        if (existing is not null)
        {
            if (request.Amount is { } requested && requested != existing.Amount)
                throw new PaymentException(PaymentFailureKind.Conflict, "This idempotencyKey was already used with a different amount.");
            return ToRefundResult(order, pay, existing); // repeat: the same refund, not a second one
        }

        var remaining = pay.CapturedAmount.Value - Reserved(pay);
        var amount = request.Amount ?? remaining;
        if (amount <= 0)
            throw new PaymentException(PaymentFailureKind.Invalid, "Nothing is left to refund.");
        if (amount > remaining)
            throw new PaymentException(PaymentFailureKind.Invalid, $"Cannot refund {amount:F2}: only {remaining:F2} of the captured {pay.CapturedAmount.Value:F2} is still refundable.");

        var hash = Hex(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var info = await _paypal.Refund(pay.CaptureId, amount, hash[..16], $"eshop-refund-{pay.CaptureId}-{hash[..32]}");

        var record = new RefundRecord
        {
            PaymentRecordId = pay.Id,
            IdempotencyKey = key,
            PayPalRefundId = info.Id,
            Status = info.Status,
            Amount = info.Amount ?? amount,
            CreatedAt = DateTimeOffset.UtcNow
        };
        pay.Refunds.Add(record);
        if (info.Status is not ("FAILED" or "CANCELLED"))
            order.SetStatus(Reserved(pay) >= pay.CapturedAmount.Value ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} refund {RefundId} {Status}", orderId, info.Id, info.Status);
        return ToRefundResult(order, pay, record);
    }

    private static decimal Reserved(PaymentRecord pay) =>
        pay.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);

    private static RefundResult ToRefundResult(Order order, PaymentRecord pay, RefundRecord r) =>
        new(r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, Reserved(pay),
            (pay.CapturedAmount ?? 0) - Reserved(pay), ToView(order, pay));

    // ================================================================ saved cards

    public async Task<PaymentMethodView> SaveCard(string ownerId, CardPayload payload)
    {
        var card = ToCardInput(payload);
        var last4 = card.Number[^4..];

        using var _ = await _locks.AcquireAsync($"card:{ownerId}:{last4}:{card.Expiry}");
        var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s =>
            s.OwnerId == ownerId && s.LastDigits == last4 && s.Expiry == card.Expiry && s.DeletedAt == null);
        if (existing is not null) return ToView(existing); // a double click saves one card

        var shopperKey = "u" + Hex(SHA256.HashData(Encoding.UTF8.GetBytes(ownerId)))[..31];
        var vaulted = await _paypal.CreateVaultCard(card, shopperKey, $"eshop-card-{Guid.NewGuid():N}");

        var saved = new SavedPaymentMethod
        {
            OwnerId = ownerId,
            VaultTokenId = vaulted.TokenId,
            Brand = vaulted.Brand,
            LastDigits = string.IsNullOrEmpty(vaulted.LastDigits) ? last4 : vaulted.LastDigits,
            Expiry = card.Expiry,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.SavedPaymentMethods.Add(saved);
        await _db.SaveChangesAsync();
        return ToView(saved);
    }

    public async Task<List<PaymentMethodView>> ListCards(string ownerId) =>
        (await _db.SavedPaymentMethods.AsNoTracking().Where(s => s.OwnerId == ownerId && s.DeletedAt == null)
            .OrderBy(s => s.CreatedAt).ToListAsync()).Select(ToView).ToList();

    public async Task DeleteCard(string ownerId, Guid paymentMethodId)
    {
        using var _ = await _locks.AcquireAsync($"cardid:{paymentMethodId}");
        var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.Id == paymentMethodId && s.OwnerId == ownerId);
        if (saved is null) throw new PaymentException(PaymentFailureKind.NotFound, "Saved card not found.");
        if (saved.DeletedAt is not null) return; // repeat: already removed

        await _paypal.DeleteVaultToken(saved.VaultTokenId); // a 404 from PayPal counts as removed
        saved.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync();
    }

    private static PaymentMethodView ToView(SavedPaymentMethod s) =>
        new(s.Id, s.Brand, s.LastDigits, s.Expiry, $"{s.Brand} ending {s.LastDigits}, expires {s.Expiry}", s.CreatedAt);

    // ================================================================ reconciliation

    public async Task<ReconciliationReport> Reconcile(DateTimeOffset from, DateTimeOffset to)
    {
        if (from >= to) throw new PaymentException(PaymentFailureKind.Invalid, "'from' must be earlier than 'to'.");

        var warnings = new List<string>();
        var rows = new List<TransactionRow>();
        var complete = true;
        var windows = 0;
        var pagesRead = 0;

        for (var start = from; start < to; start = start.AddDays(31))
        {
            var end = start.AddDays(31) < to ? start.AddDays(31) : to;
            windows++;
            var page = 1;
            while (true)
            {
                if (page > ReportMaxPagesPerWindow)
                {
                    complete = false;
                    warnings.Add($"Window {start:O}..{end:O} stopped after {ReportMaxPagesPerWindow} pages; narrow the range.");
                    break;
                }
                TransactionPage result;
                try
                {
                    result = await _paypal.SearchTransactions(start, end, page, ReportPageSize);
                }
                catch (PaymentException ex)
                {
                    complete = false;
                    warnings.Add($"Window {start:O}..{end:O} page {page} failed: {ex.Message}");
                    break;
                }
                pagesRead++;
                rows.AddRange(result.Rows);
                if (result.Rows.Count == 0 || page >= result.TotalPages) break;
                page++;
            }
        }

        // eShop's side: payments PayPal's rows point at, plus everything captured/refunded in range.
        var ids = rows.SelectMany(r => new[] { r.TransactionId, r.ReferenceId }).Where(i => !string.IsNullOrEmpty(i)).Select(i => i!).Distinct().ToList();
        var invoiceIds = rows.Select(r => r.InvoiceId).Where(i => !string.IsNullOrEmpty(i) && i.StartsWith("ESHOP-", StringComparison.Ordinal)).Select(i => i!).Distinct().ToList();
        var payments = new Dictionary<int, PaymentRecord>();
        foreach (var chunk in ids.Chunk(400))
        {
            var found = await _db.PaymentRecords.AsNoTracking().Include(p => p.Refunds)
                .Where(p => chunk.Contains(p.CaptureId!) || chunk.Contains(p.AuthorizationId!)
                            || p.Refunds.Any(r => chunk.Contains(r.PayPalRefundId!))).ToListAsync();
            foreach (var p in found) payments[p.OrderId] = p;
        }
        foreach (var chunk in invoiceIds.Chunk(400))
        {
            var found = await _db.PaymentRecords.AsNoTracking().Include(p => p.Refunds)
                .Where(p => chunk.Contains(p.InvoiceId)).ToListAsync();
            foreach (var p in found) payments[p.OrderId] = p;
        }
        var inRange = await _db.PaymentRecords.AsNoTracking().Include(p => p.Refunds)
            .Where(p => (p.CapturedAt >= from && p.CapturedAt <= to) || p.Refunds.Any(r => r.CreatedAt >= from && r.CreatedAt <= to))
            .ToListAsync();
        foreach (var p in inRange) payments[p.OrderId] = p;

        var byTransaction = new Dictionary<string, (PaymentRecord Pay, string Kind)>();
        foreach (var p in payments.Values)
        {
            if (p.CaptureId is not null) byTransaction[p.CaptureId] = (p, "capture");
            if (p.AuthorizationId is not null) byTransaction[p.AuthorizationId] = (p, "authorization");
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId is not null)) byTransaction[r.PayPalRefundId!] = (p, "refund");
        }

        var byInvoice = payments.Values.ToDictionary(p => p.InvoiceId);
        var entries = new List<ReconciliationEntry>();
        var seen = new HashSet<string>();
        int matched = 0, notInEShop = 0;
        foreach (var r in rows)
        {
            (PaymentRecord Pay, string Kind) hit = default;
            var found = (r.TransactionId is not null && byTransaction.TryGetValue(r.TransactionId, out hit))
                        || (r.ReferenceId is not null && byTransaction.TryGetValue(r.ReferenceId, out hit));
            if (!found && r.InvoiceId is not null && byInvoice.TryGetValue(r.InvoiceId, out var invoicePay))
            {
                hit = (invoicePay, "invoice");
                found = true;
            }
            if (found)
            {
                matched++;
                if (r.TransactionId is not null) seen.Add(r.TransactionId);
                if (r.ReferenceId is not null) seen.Add(r.ReferenceId);
                entries.Add(new ReconciliationEntry("paypal", "Matched", hit.Pay.OrderId, r.TransactionId, r.InvoiceId, r.EventCode,
                    r.Status, r.Amount, r.Currency, r.InitiatedAt, $"matches eShop {hit.Kind} of order {hit.Pay.OrderId}"));
            }
            else
            {
                notInEShop++;
                entries.Add(new ReconciliationEntry("paypal", "NotInEShop", null, r.TransactionId, r.InvoiceId, r.EventCode,
                    r.Status, r.Amount, r.Currency, r.InitiatedAt, "PayPal has this transaction; eShop has no payment for it"));
            }
        }

        // eShop captures/refunds in range that PayPal's report does not show.
        var visibleUntil = DateTimeOffset.UtcNow.AddHours(-3); // PayPal reporting lags up to three hours
        int missing = 0, notYetVisible = 0;
        void CheckLocal(PaymentRecord p, string kind, string? id, DateTimeOffset? at, decimal? amount, string? status)
        {
            if (id is null || at is null || at < from || at > to || seen.Contains(id)) return;
            var late = at > visibleUntil;
            if (late) notYetVisible++; else missing++;
            entries.Add(new ReconciliationEntry("eshop", late ? "NotYetVisible" : "MissingAtPayPal", p.OrderId, id, p.InvoiceId,
                kind, status, amount, p.Currency, at,
                late ? "too recent for PayPal's report (reporting lags up to 3 hours)" : "eShop recorded this but PayPal's report has no such transaction"));
        }
        foreach (var p in payments.Values)
        {
            CheckLocal(p, "capture", p.CaptureId, p.CapturedAt, p.CapturedAmount, p.CaptureStatus);
            foreach (var r in p.Refunds) CheckLocal(p, "refund", r.PayPalRefundId, r.CreatedAt, r.Amount, r.Status);
        }

        return new ReconciliationReport(from, to, complete, windows, pagesRead, rows.Count, matched, notInEShop, missing, notYetVisible,
            warnings, entries);
    }

// ================================================================ helpers

    private async Task<Order> LoadOrder(int orderId, string? buyerId)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null || (buyerId is not null && order.BuyerId != buyerId))
            throw new PaymentException(PaymentFailureKind.NotFound, $"Order {orderId} not found.");
        return order;
    }

    private Task<PaymentRecord?> LoadPayment(int orderId) =>
        _db.PaymentRecords.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId);

    private static string NewInvoiceId(int orderId) => $"ESHOP-{orderId}-{Guid.NewGuid():N}"[..24];

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static CardInput ToCardInput(CardPayload c)
    {
        var digits = new string((c.Number ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length is < 13 or > 19)
            throw new PaymentException(PaymentFailureKind.Invalid, "A valid card number is required.");
        var expiry = NormalizeExpiry(c.Expiry);
        BillingAddressInput? billing = null;
        if (c.BillingAddress is { } b)
        {
            if (string.IsNullOrWhiteSpace(b.CountryCode) || b.CountryCode.Trim().Length != 2)
                throw new PaymentException(PaymentFailureKind.Invalid, "billingAddress.countryCode must be a 2-letter country code.");
            billing = new BillingAddressInput(b.AddressLine1, b.AddressLine2, b.City, b.State, b.PostalCode, b.CountryCode.Trim().ToUpperInvariant());
        }
        return new CardInput(c.Name, digits, expiry, c.SecurityCode, billing);
    }

    /// <summary>Accepts YYYY-MM, MM/YY and MM/YYYY; returns YYYY-MM.</summary>
    private static string NormalizeExpiry(string? raw)
    {
        var s = (raw ?? "").Trim();
        var parts = s.Split('/', '-');
        if (parts.Length == 2 && int.TryParse(parts[0], out var a) && int.TryParse(parts[1], out var b))
        {
            int month, year;
            if (parts[0].Length == 4) { year = a; month = b; }
            else { month = a; year = b < 100 ? 2000 + b : b; }
            if (month is >= 1 and <= 12 && year is >= 2000 and <= 2100) return $"{year:D4}-{month:D2}";
        }
        throw new PaymentException(PaymentFailureKind.Invalid, "expiry must look like 2030-12, 12/30 or 12/2030.");
    }

    private static OrderView ToView(Order order, PaymentRecord? pay) =>
        new(order.Id, order.Status.ToString(), order.Total(), pay?.Currency ?? string.Empty, order.OrderDate,
            order.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            pay is null ? null : ToView(pay));

    private static PaymentView ToView(PaymentRecord p)
    {
        var state = p.CaptureId is not null ? "Captured" : p.AuthorizationStatus == "VOIDED" ? "Voided"
            : p.AuthorizationId is not null ? "Authorized" : "NotAuthorized";
        return new PaymentView(state, p.Currency, p.Amount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus,
            p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
            p.CardBrand, p.CardLastDigits, Reserved(p),
            p.Refunds.OrderBy(r => r.CreatedAt).Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt)).ToList());
    }
}
