using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public record OrderLine(int CatalogItemId, int Quantity);
public record ShipTo(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record PayInput(CardInput? Card, int? PaymentMethodId, decimal? Amount);

/// <summary>Application logic for orders, payments and saved cards. All PayPal I/O goes through <see cref="PayPalGateway"/>.</summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan ReauthLimit = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _pp;
    private readonly KeyedLock _locks;
    private readonly IUriComposer _uri;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalGateway pp, KeyedLock locks, IUriComposer uri, ILogger<PaymentService> log)
    {
        _db = db; _pp = pp; _locks = locks; _uri = uri; _log = log;
    }

    // ------------------------------------------------------------ orders
    public async Task<int> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLine> lines, ShipTo? ship, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0) throw new PaymentException(400, "An order needs at least one item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000)) throw new PaymentException(400, "Quantity must be between 1 and 1000.");
        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLine(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = merged.Select(m => m.CatalogItemId).ToList();
        var items = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        if (items.Count != ids.Count) throw new PaymentException(400, "One or more catalog items do not exist.");

        var orderItems = merged.Select(m =>
        {
            var c = items.First(i => i.Id == m.CatalogItemId);
            var ordered = new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "none" : _uri.ComposePicUri(c.PictureUri));
            return new OrderItem(ordered, c.Price, m.Quantity);
        }).ToList();

        var address = new Address(
            Or(ship?.Street), Or(ship?.City), ship?.State ?? "", Or(ship?.Country), Or(ship?.ZipCode, "00000"));
        var order = new Order(buyerId, address, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _db.PayPalPayments.Add(new PayPalPayment
        {
            OrderId = order.Id,
            Currency = _pp.Currency,
            Total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
            State = PaymentState.AwaitingPayment,
        });
        await _db.SaveChangesAsync(ct);
        return order.Id;

        static string Or(string? v, string d = "Not provided") => string.IsNullOrWhiteSpace(v) ? d : v.Trim();
    }

    public async Task<List<object>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.Id).Take(200).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.PayPalPayments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => (object)new
        {
            orderId = o.Id,
            orderDate = o.OrderDate,
            total = decimal.Round(o.Total(), 2),
            items = o.OrderItems.Select(i => new { catalogItemId = i.ItemOrdered.CatalogItemId, name = i.ItemOrdered.ProductName, unitPrice = i.UnitPrice, quantity = i.Units }),
            payment = payments.FirstOrDefault(p => p.OrderId == o.Id) is { } p ? Describe(p) : null,
        }).ToList();
    }

    private static object Describe(PayPalPayment p) => new
    {
        state = p.State,
        currency = p.Currency,
        total = p.Total,
        payPalOrderId = p.PayPalOrderId,
        card = p.CardLast4 is null ? null : new { brand = p.CardBrand, last4 = p.CardLast4 },
        authorization = p.AuthorizationId is null ? null : new { id = p.AuthorizationId, status = p.AuthorizationStatus, expires = p.AuthorizationExpires },
        capture = p.CaptureId is null ? null : new { id = p.CaptureId, status = p.CaptureStatus, capturedAmount = p.CapturedAmount, payPalFee = p.PayPalFee, netAmount = p.NetAmount },
        refunds = p.Refunds.Select(r => new { refundId = r.PayPalRefundId, status = r.Status, amount = r.Amount, idempotencyKey = r.IdempotencyKey }),
        lastError = p.LastError,
    };

    private async Task<(Order order, PayPalPayment pay)> LoadAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // unknown and "someone else's" are the same answer
        if (order is null || (buyerId is not null && order.BuyerId != buyerId)) throw new PaymentException(404, "Order not found.");
        var pay = await _db.PayPalPayments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (pay is null)
        {
            pay = new PayPalPayment { OrderId = orderId, Currency = _pp.Currency, Total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero) };
            _db.PayPalPayments.Add(pay);
            await _db.SaveChangesAsync(ct);
        }
        return (order, pay);
    }

    // --------------------------------------------------------------- pay
    public async Task<object> PayAsync(int orderId, string buyerId, PayInput input, CancellationToken ct)
    {
        if ((input.Card is null) == (input.PaymentMethodId is null))
            throw new PaymentException(400, "Provide exactly one of 'card' or 'paymentMethodId'.");
        using var _ = await _locks.AcquireAsync("order:" + orderId, ct);
        var (order, pay) = await LoadAsync(orderId, buyerId, ct);

        // already paid / progressed: answer with what we hold, never authorize twice
        if (pay.State is PaymentState.Authorized or PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded)
            return Describe(pay);
        if (pay.State == PaymentState.Voided) throw new PaymentException(409, "The order was cancelled.");
        if (pay.State == PaymentState.PayerActionRequired)
            throw new PaymentException(409, "PayPal requires the shopper to approve this payment in a browser; this API does not support that flow.");

        var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (input.Amount is { } a && decimal.Round(a, 2) != total) throw new PaymentException(422, $"Amount must equal the order total {total.ToString("F2", CultureInfo.InvariantCulture)}.");
        pay.Total = total;

        string? vaultId = null;
        if (input.PaymentMethodId is { } pmId)
        {
            var pm = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.Id == pmId && s.ShopperId == buyerId, ct)
                ?? throw new PaymentException(404, "Saved payment method not found.");
            vaultId = pm.VaultId;
        }
        else ValidateCard(input.Card!, requireCvv: false);

        var o = pay.Attempt;
        try
        {
            if (pay.PayPalOrderId is null)
            {
                pay.PayPalOrderId = await _pp.CreateOrderAsync(orderId, total, $"eshop-o{orderId}-a{o}-c", ct);
                await _db.SaveChangesAsync(ct);
            }

            AuthResult r;
            try { r = await _pp.AuthorizeAsync(pay.PayPalOrderId, input.Card, vaultId, $"eshop-o{orderId}-a{o}-z", ct); }
            catch (PaymentException ex) when (ex.OutcomeUnknown)
            {
                // the authorize may have landed: ask PayPal before answering
                var st = await _pp.GetOrderAsync(pay.PayPalOrderId, ct);
                var found = st.Authorizations.FirstOrDefault(x => x.Status != "DENIED");
                if (found is null) throw;
                r = new AuthResult(st.Status ?? "", false, found.Id, found.Status, found.Created, found.Expires, null, null);
            }

            pay.PayPalOrderStatus = r.OrderStatus;
            if (r.PayerActionRequired)
            {
                pay.State = PaymentState.PayerActionRequired;
                await _db.SaveChangesAsync(ct);
                throw new PaymentException(409, "PayPal answered with a payer-approval challenge (PAYER_ACTION_REQUIRED); a shopper must approve in a browser, which this API does not support.");
            }
            if (r.AuthorizationId is null || r.AuthorizationStatus is "DENIED" or "VOIDED")
            {
                await FailAttemptAsync(pay, "The card was not authorized.", ct);
                throw new PaymentException(402, "The card was declined or could not be authorized. You may retry with another card.");
            }
            pay.AuthorizationId = r.AuthorizationId;
            pay.AuthorizationStatus = r.AuthorizationStatus;
            pay.AuthorizationCreated = r.Created;
            pay.AuthorizationExpires = r.Expires;
            pay.CardBrand = r.Brand ?? pay.CardBrand;
            pay.CardLast4 = r.Last4 ?? pay.CardLast4;
            pay.State = PaymentState.Authorized;
            pay.LastError = null;
            await _db.SaveChangesAsync(ct);
            _log.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrderId} authorization={AuthorizationId}", orderId, pay.PayPalOrderId, pay.AuthorizationId);
            return Describe(pay);
        }
        catch (PaymentException ex) when (ex.ProviderStatus == 422 && pay.State == PaymentState.AwaitingPayment)
        {
            // definitive refusal: the next attempt must not be answered from this attempt's cached failure
            await FailAttemptAsync(pay, ex.Message, ct);
            throw new PaymentException(402, "The payment was refused by PayPal: " + ex.Message, ex.DebugId, ex);
        }
    }

    private async Task FailAttemptAsync(PayPalPayment pay, string reason, CancellationToken ct)
    {
        pay.Attempt++;
        pay.PayPalOrderId = null;
        pay.LastError = reason.Length > 480 ? reason[..480] : reason;
        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------ fulfil
    public async Task<object> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync("order:" + orderId, ct);
        var (order, pay) = await LoadAsync(orderId, null, ct);
        if (pay.State is PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded) return Describe(pay);
        if (pay.State != PaymentState.Authorized || pay.AuthorizationId is null)
            throw new PaymentException(409, $"Order {orderId} is '{pay.State}' and cannot be fulfilled; it needs an authorized payment.");

        var total = pay.Total;
        var auth = await _pp.GetAuthorizationAsync(pay.AuthorizationId, ct);
        if (auth.Status == "CAPTURED" || auth.Status == "PARTIALLY_CAPTURED")
        {
            var st = await _pp.GetOrderAsync(pay.PayPalOrderId!, ct);
            var cap = st.Captures.FirstOrDefault(c => c.Status is "COMPLETED" or "PENDING");
            if (cap is not null) return await RecordCaptureAsync(pay, cap, ct);
        }
        if (auth.Status == "VOIDED") throw new PaymentException(409, $"Authorization {pay.AuthorizationId} was voided; ask the shopper to pay again.");

        if (DateTimeOffset.TryParse(auth.Created ?? pay.AuthorizationCreated, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var created))
        {
            var age = DateTimeOffset.UtcNow - created;
            var expired = DateTimeOffset.TryParse(auth.Expires ?? pay.AuthorizationExpires, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var exp) && exp < DateTimeOffset.UtcNow;
            if (age > ReauthLimit || expired && age > ReauthLimit)
                throw new PaymentException(409, $"Authorization {pay.AuthorizationId} was created {created:yyyy-MM-dd} and can no longer be renewed (PayPal allows renewal only up to 29 days). The shopper must pay again: ask them to call POST /api/orders/{orderId}/pay with a card or saved card, then fulfil again.");
            if (age > HonorPeriod || auth.Status == "EXPIRED")
            {
                try
                {
                    var re = await _pp.ReauthorizeAsync(pay.AuthorizationId, $"eshop-o{orderId}-ra{pay.ReauthCount + 1}", ct);
                    pay.ReauthCount++;
                    pay.AuthorizationId = re.Id ?? pay.AuthorizationId;
                    pay.AuthorizationStatus = re.Status;
                    pay.AuthorizationExpires = re.Expires;
                    await _db.SaveChangesAsync(ct);
                    _log.LogInformation("Order {OrderId}: authorization renewed -> {AuthorizationId}", orderId, pay.AuthorizationId);
                }
                catch (PaymentException ex) when (!ex.OutcomeUnknown)
                {
                    throw new PaymentException(409, $"Authorization {pay.AuthorizationId} (created {created:yyyy-MM-dd}) is stale and PayPal refused to renew it ({ex.Message}). The shopper must pay again: ask them to call POST /api/orders/{orderId}/pay, then fulfil again.", ex.DebugId, ex);
                }
            }
        }

        CaptureResult captured;
        try { captured = await _pp.CaptureAsync(pay.AuthorizationId!, total, $"eshop-o{orderId}-cap", ct); }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            var st = await _pp.GetOrderAsync(pay.PayPalOrderId!, ct);
            var landed = st.Captures.FirstOrDefault(c => c.Status is "COMPLETED" or "PENDING");
            if (landed is null) throw;
            captured = landed;
        }
        catch (PaymentException ex) when (ex.ProviderStatus is 422 or 409 or 400)
        {
            var cur = await _pp.GetAuthorizationAsync(pay.AuthorizationId!, ct);
            throw new PaymentException(409, $"Capture of authorization {pay.AuthorizationId} was refused (authorization status {cur.Status}; {ex.Message}). If the authorization has expired, the shopper must pay again via POST /api/orders/{orderId}/pay.", ex.DebugId, ex);
        }
        return await RecordCaptureAsync(pay, captured, ct);
    }

    private async Task<object> RecordCaptureAsync(PayPalPayment pay, CaptureResult cap, CancellationToken ct)
    {
        // fee/net may be absent from a thin capture body: read the capture itself once
        if (cap.Fee is null || cap.Net is null)
        {
            try { cap = await _pp.GetCaptureAsync(cap.Id, ct); }
            catch (PaymentException ex) { _log.LogWarning("Could not read capture breakdown for {CaptureId}: {Message}", cap.Id, ex.Message); }
        }
        pay.CaptureId = cap.Id;
        pay.CaptureStatus = cap.Status;
        pay.CapturedAmount = cap.Gross ?? pay.Total;
        pay.PayPalFee = cap.Fee;
        pay.NetAmount = cap.Net;
        pay.CapturedAt = DateTimeOffset.UtcNow;
        pay.AuthorizationStatus = "CAPTURED";
        pay.State = PaymentState.Captured;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} captured: capture={CaptureId} fee={Fee} net={Net}", pay.OrderId, cap.Id, cap.Fee, cap.Net);
        return Describe(pay);
    }

    // ------------------------------------------------------------ cancel
    public async Task<object> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync("order:" + orderId, ct);
        var (_, pay) = await LoadAsync(orderId, null, ct);
        switch (pay.State)
        {
            case PaymentState.Voided: return Describe(pay);
            case PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded:
                throw new PaymentException(409, "The order was already fulfilled; use the refunds endpoint instead.");
            case PaymentState.Authorized when pay.AuthorizationId is not null:
                var cur = await _pp.GetAuthorizationAsync(pay.AuthorizationId, ct);
                if (cur.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                    throw new PaymentException(409, "The authorization was already captured; use the refunds endpoint instead.");
                if (cur.Status != "VOIDED")
                {
                    await _pp.VoidAsync(pay.AuthorizationId, $"eshop-o{orderId}-void", ct);
                    cur = await _pp.GetAuthorizationAsync(pay.AuthorizationId, ct);
                    if (cur.Status != "VOIDED") throw new PaymentException(502, $"PayPal reports authorization {pay.AuthorizationId} as {cur.Status} after the void.");
                }
                pay.AuthorizationStatus = "VOIDED";
                break;
        }
        pay.State = PaymentState.Voided;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} cancelled", orderId);
        return Describe(pay);
    }

    // ----------------------------------------------------------- refunds
    public async Task<(object body, string refundId)> RefundAsync(int orderId, string buyerId, string key, decimal? amount, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 100) throw new PaymentException(400, "idempotencyKey is required (1-100 characters).");
        if (amount is <= 0) throw new PaymentException(400, "amount must be positive.");
        using var _ = await _locks.AcquireAsync("order:" + orderId, ct);
        var (_, pay) = await LoadAsync(orderId, buyerId, ct);
        if (pay.CaptureId is null || pay.State is not (PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded))
            throw new PaymentException(409, "Only a fulfilled (captured) order can be refunded.");
        var captured = pay.CapturedAmount ?? pay.Total;

        var existing = pay.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        if (existing is not null)
        {
            // same key = same request; a different amount under the same key is a different request
            if (amount is { } a0 && decimal.Round(a0, 2) != existing.Amount)
                throw new PaymentException(422, "This idempotencyKey was already used for a different refund amount.");
            return (RefundBody(existing), existing.PayPalRefundId ?? "");
        }

        var refunded = pay.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
        var remaining = captured - refunded;
        if (remaining <= 0) throw new PaymentException(422, "The captured amount has already been fully refunded.");
        var req = amount is null ? remaining : decimal.Round(amount.Value, 2, MidpointRounding.AwayFromZero);
        if (req > remaining) throw new PaymentException(422, $"Refund of {PayPalGateway.Fmt(req)} exceeds the refundable remainder {PayPalGateway.Fmt(remaining)}.");

        var requestId = $"eshop-o{orderId}-r-{PayPalGateway.Hash(key, 24)}";
        // full refund (nothing refunded yet, no amount) is sent with no amount; otherwise explicit
        decimal? sent = refunded == 0 && amount is null ? null : req;
        RefundResult res;
        try { res = await _pp.RefundAsync(pay.CaptureId, sent, key, requestId, ct); }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            var st = await _pp.GetOrderAsync(pay.PayPalOrderId!, ct);
            var found = st.Refunds.FirstOrDefault(r => r.CustomId == key);
            if (found.Id is null) throw;
            res = new RefundResult(found.Id, found.Status, found.Amount ?? req);
        }
        var row = new PayPalRefund
        {
            PayPalPaymentId = pay.Id, OrderId = orderId, IdempotencyKey = key,
            Amount = res.Amount ?? req, PayPalRefundId = res.Id, Status = res.Status,
        };
        pay.Refunds.Add(row);
        pay.State = pay.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount) >= captured
            ? PaymentState.Refunded : PaymentState.PartiallyRefunded;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} refund {RefundId} amount {Amount}", orderId, res.Id, row.Amount);
        return (RefundBody(row), res.Id);
    }

    private static object RefundBody(PayPalRefund r) => new { refundId = r.PayPalRefundId, status = r.Status, amount = r.Amount, idempotencyKey = r.IdempotencyKey };

    // ------------------------------------------------------- saved cards
    public async Task<object> SaveCardAsync(string shopperId, CardInput card, CancellationToken ct)
    {
        ValidateCard(card, requireCvv: false);
        using var _ = await _locks.AcquireAsync("shopper:" + shopperId, ct);
        var v = await _pp.CreatePaymentTokenAsync(shopperId, card, ct);
        var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.VaultId == v.Id, ct);
        if (existing is not null && existing.ShopperId != shopperId) throw new PaymentException(409, "This card could not be saved.");
        if (existing is null)
        {
            existing = new SavedPaymentMethod { ShopperId = shopperId, VaultId = v.Id, Brand = v.Brand, Last4 = v.Last4, Expiry = card.Expiry };
            _db.SavedPaymentMethods.Add(existing);
            await _db.SaveChangesAsync(ct);
        }
        return PmBody(existing);
    }

    private static object PmBody(SavedPaymentMethod s) => new
    {
        paymentMethodId = s.Id, brand = s.Brand, last4 = s.Last4, expiry = s.Expiry,
        description = $"{s.Brand} ending in {s.Last4}",
    };

    public async Task<List<object>> ListCardsAsync(string shopperId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(s => s.ShopperId == shopperId).OrderBy(s => s.Id).Take(200).ToListAsync(ct))
            .Select(PmBody).ToList();

    public async Task DeleteCardAsync(string shopperId, int id, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync("shopper:" + shopperId, ct);
        var pm = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.Id == id && s.ShopperId == shopperId, ct)
            ?? throw new PaymentException(404, "Saved payment method not found.");
        await _pp.DeletePaymentTokenAsync(pm.VaultId, ct);
        _db.SavedPaymentMethods.Remove(pm);
        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------ reconciliation
    public async Task<object> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(400, "'to' must be after 'from'.");
        const int MaxWindows = 12, MaxPages = 200;
        var window = TimeSpan.FromDays(31);
        var txs = new List<TxInfo>();
        int windows = 0, pages = 0;
        DateTimeOffset? truncatedAt = null;
        string? lastRefreshed = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(150));
        for (var start = from; start < to && truncatedAt is null; start += window)
        {
            if (windows >= MaxWindows) { truncatedAt = start; break; }
            var end = start + window < to ? start + window : to;
            windows++;
            var page = 1;
            while (true)
            {
                if (pages >= MaxPages) { truncatedAt = start; break; }
                var r = await _pp.SearchAsync(start, end, page, deadline.Token);
                pages++;
                txs.AddRange(r.Items);
                lastRefreshed = r.LastRefreshed ?? lastRefreshed;
                if (r.Page >= r.TotalPages || r.Items.Count == 0) break;
                page = r.Page + 1;
            }
        }

        var payments = await _db.PayPalPayments.Include(p => p.Refunds).ToListAsync(ct);
        var ours = new Dictionary<string, (int OrderId, string Kind, decimal? Amount)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in payments)
        {
            if (p.CaptureId is not null) ours[p.CaptureId] = (p.OrderId, "capture", p.CapturedAmount);
            foreach (var r in p.Refunds) if (r.PayPalRefundId is not null) ours[r.PayPalRefundId] = (p.OrderId, "refund", r.Amount);
        }
        var matched = new List<object>(); var unmatchedPayPal = new List<object>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in txs)
        {
            var hitKey = new[] { t.Id, t.ReferenceId }.FirstOrDefault(k => k is not null && ours.ContainsKey(k));
            var row = new { transactionId = t.Id, referenceId = t.ReferenceId, eventCode = t.EventCode, status = t.Status, date = t.Date, amount = t.Amount, currency = t.Currency };
            if (hitKey is not null) { seen.Add(hitKey); matched.Add(new { paypal = row, orderId = ours[hitKey].OrderId, kind = ours[hitKey].Kind }); }
            else unmatchedPayPal.Add(row);
        }
        var covered = truncatedAt ?? to;
        var unmatchedEShop = payments.SelectMany(p =>
            new[] { (p.CaptureId, p.CapturedAt, "capture", p.CapturedAmount, p.OrderId) }
                .Concat(p.Refunds.Select(r => (r.PayPalRefundId, (DateTimeOffset?)r.CreatedAt, "refund", (decimal?)r.Amount, p.OrderId))))
            .Where(x => x.Item1 is not null && !seen.Contains(x.Item1) && x.Item2 is { } at && at >= from && at < covered)
            .Select(x => (object)new { orderId = x.Item5, kind = x.Item3, paypalId = x.Item1, amount = x.Item4, at = x.Item2 }).ToList();

        return new
        {
            from, to,
            complete = truncatedAt is null,
            truncatedAt,
            windowsSearched = windows,
            pagesRead = pages,
            payPalLastRefreshed = lastRefreshed,
            note = "PayPal transaction reporting can lag live activity by up to 3 hours; recent eShop payments may appear under unmatchedEShop until PayPal catches up.",
            payPalTransactions = txs.Count,
            matched,
            unmatchedPayPal,
            unmatchedEShop,
        };
    }

    // -------------------------------------------------------- validation
    private static readonly Regex Digits = new(@"^\d{12,19}$", RegexOptions.Compiled);

    private static void ValidateCard(CardInput c, bool requireCvv)
    {
        if (!Digits.IsMatch(c.Number ?? "")) throw new PaymentException(400, "Card number must be 12-19 digits.");
        if (requireCvv && string.IsNullOrWhiteSpace(c.SecurityCode)) throw new PaymentException(400, "securityCode is required.");
        if (!Regex.IsMatch(c.Expiry ?? "", @"^\d{4}-(0[1-9]|1[0-2])$")) throw new PaymentException(400, "Expiry must be YYYY-MM (or MM/YY).");
    }

    public static string NormalizeExpiry(string? e)
    {
        e = (e ?? "").Trim();
        var m = Regex.Match(e, @"^(0[1-9]|1[0-2])\s*/?\s*(\d{2}|\d{4})$");
        if (m.Success) { var y = m.Groups[2].Value; return (y.Length == 2 ? "20" + y : y) + "-" + m.Groups[1].Value; }
        return e;
    }
}
