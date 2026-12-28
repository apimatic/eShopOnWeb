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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record OrderLineInput(int CatalogItemId, int Quantity);
public sealed record AddressInput(string? Street, string? City, string? State, string? Country, string? ZipCode);

public sealed record PaymentView(string State, string Currency, decimal OrderTotal, string? AuthorizationId, string? AuthorizationStatus,
    decimal? AuthorizedAmount, DateTimeOffset? AuthorizationExpiresAt, string? CaptureId, string? CaptureStatus, decimal? CapturedAmount,
    decimal? PayPalFee, decimal? NetAmount, decimal RefundedAmount, string? CardBrand, string? CardLast4, string? LastError);

public sealed record RefundView(string RefundId, string Status, decimal Amount, decimal TotalRefunded, decimal RemainingRefundable);

public sealed record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, IReadOnlyList<OrderLineView> Items,
    PaymentView Payment, IReadOnlyList<RefundLine> Refunds);
public sealed record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public sealed record RefundLine(string RefundId, decimal Amount, string Status, DateTimeOffset CreatedAt);

public class PaymentService
{
    // PayPal: capture is safe within the 3-day honor period; reauthorization is possible from day 4 to day 29.
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan ReauthLimit = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly SavedCardService _cards;
    private readonly KeyedLock _locks;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalGateway paypal, SavedCardService cards, KeyedLock locks,
        IOptions<PayPalSettings> settings, ILogger<PaymentService> log)
    {
        _db = db; _paypal = paypal; _cards = cards; _locks = locks; _settings = settings.Value; _log = log;
    }

    // ------------------------------------------------------------------ place order

    public async Task<(int OrderId, decimal Total, string Currency)> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLineInput> lines, AddressInput? address)
    {
        if (lines is null || lines.Count == 0) throw new PaymentRuleException(400, "An order needs at least one item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000)) throw new PaymentRuleException(400, "Quantities must be between 1 and 1000.");

        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLineInput(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = merged.Select(m => m.CatalogItemId).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id);
        var missing = ids.Where(i => !catalog.ContainsKey(i)).ToList();
        if (missing.Count > 0) throw new PaymentRuleException(400, $"Unknown catalog item(s): {string.Join(", ", missing)}.");

        var items = merged.Select(m =>
        {
            var c = catalog[m.CatalogItemId];
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "none" : c.PictureUri), c.Price, m.Quantity);
        }).ToList();

        string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "Not provided" : v.Trim();
        var ship = new Address(Or(address?.Street), Or(address?.City), address?.State?.Trim() ?? string.Empty, Or(address?.Country), Or(address?.ZipCode));
        var order = new Order(buyerId, ship, items);
        var total = order.Total();
        if (Math.Round(total, _settings.CurrencyDecimals) <= 0) throw new PaymentRuleException(400, "Order total must be positive.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync();
        _db.OrderPayments.Add(new OrderPayment { OrderId = order.Id, BuyerId = buyerId, Currency = _settings.CurrencyCode, OrderTotal = total });
        await _db.SaveChangesAsync();
        return (order.Id, total, _settings.CurrencyCode);
    }

    private async Task<OrderPayment> LoadAsync(int orderId, string? buyerId)
    {
        var p = await _db.OrderPayments.FirstOrDefaultAsync(x => x.OrderId == orderId);
        // Another shopper's order is indistinguishable from a missing one.
        if (p is null || (buyerId is not null && p.BuyerId != buyerId)) throw new PaymentRuleException(404, "Order not found.");
        return p;
    }

    private Task Save(OrderPayment p) { p.UpdatedAt = DateTimeOffset.UtcNow; return _db.SaveChangesAsync(); }
    private string Fmt(decimal v) => _settings.Format(v);

    // ------------------------------------------------------------------ pay (authorize)

    public async Task<PaymentView> PayAsync(int orderId, string buyerId, CardInput? card, string? paymentMethodId)
    {
        if ((card is null) == string.IsNullOrWhiteSpace(paymentMethodId))
            throw new PaymentRuleException(400, "Provide either card details or a saved paymentMethodId, not both and not neither.");

        using var turn = await _locks.EnterAsync($"order:{orderId}");
        var p = await LoadAsync(orderId, buyerId);
        if (p.State == PaymentStates.Authorized) return await ViewAsync(p);   // double click: already held
        if (p.State != PaymentStates.AwaitingPayment) throw new PaymentRuleException(409, $"Order is {p.State}; it cannot be paid.");

        string? vaultId = null;
        if (card is null) vaultId = (await _cards.RequireOwnedAsync(buyerId, paymentMethodId!)).PayPalTokenId;

        var attempt = p.FailedAuthorizations;
        var keyBase = $"eshop-{orderId}-a{attempt}";
        try
        {
            if (p.PayPalOrderId is null)
            {
                p.PayPalOrderId = await _paypal.CreateOrder(p.OrderTotal, $"order-{orderId}", keyBase + "-create");
                await Save(p);
            }

            AuthResult auth;
            try
            {
                auth = await _paypal.AuthorizeOrder(p.PayPalOrderId, card, vaultId, keyBase + "-auth");
            }
            catch (PayPalException ex) when (ex.Kind is PayPalFailure.UnknownOutcome or PayPalFailure.Conflict)
            {
                // The hold may have landed: settle against PayPal's record of this order.
                var st = await _paypal.GetOrder(p.PayPalOrderId);
                var a = st.Authorizations.FirstOrDefault(x => x.Status is "CREATED" or "PENDING");
                if (a is null) throw;
                auth = new AuthResult(st.Id, st.Status, a.Id, a.Status, a.Amount, a.Currency, a.CreatedAt, a.ExpiresAt, null, null);
            }

            if (auth.PayerActionRequired)
                throw new PayPalException(PayPalFailure.Rejected, "PayPal requires the shopper to approve this payment in a browser (payer action required); this API cannot complete such payments.");
            if (auth.AuthorizationId is null || auth.AuthorizationStatus is not ("CREATED" or "PENDING"))
                throw new PayPalException(PayPalFailure.Rejected, $"The card was not authorized (status {auth.AuthorizationStatus ?? auth.OrderStatus ?? "unknown"}).");

            var info = await _paypal.GetAuthorization(auth.AuthorizationId); // authoritative amount
            var held = info.Amount ?? auth.Amount;
            if (held is null || Fmt(held.Value) != Fmt(p.OrderTotal) || !string.Equals(info.Currency ?? auth.Currency, p.Currency, StringComparison.OrdinalIgnoreCase))
            {
                _log.LogError("Held amount {Held} does not match order {OrderId} total {Total}; voiding", held, orderId, p.OrderTotal);
                try { await _paypal.Void(auth.AuthorizationId, $"eshop-{orderId}-void-mismatch-{attempt}"); } catch (PayPalException) { }
                throw new PayPalException(PayPalFailure.Rejected, "The authorized amount did not match the order total; the hold was released.");
            }

            p.AuthorizationId = auth.AuthorizationId;
            p.AuthorizationStatus = info.Status ?? auth.AuthorizationStatus;
            p.AuthorizedAmount = held;
            p.AuthorizedAt = info.CreatedAt ?? auth.CreatedAt ?? DateTimeOffset.UtcNow;
            p.AuthorizationExpiresAt = info.ExpiresAt ?? auth.ExpiresAt;
            p.CardBrand = auth.Brand ?? p.CardBrand;
            p.CardLast4 = auth.Last4 ?? p.CardLast4;
            p.State = PaymentStates.Authorized;
            p.LastError = null;
            await Save(p);
            _log.LogInformation("Order {OrderId} authorized: {AuthId}", orderId, p.AuthorizationId);
            return await ViewAsync(p);
        }
        catch (PayPalException ex) when (ex.Kind == PayPalFailure.Rejected)
        {
            // A refused attempt is final: next attempt uses a fresh PayPal order and fresh request ids.
            p.FailedAuthorizations++;
            p.PayPalOrderId = null;
            p.LastError = Trunc(ex.Message);
            await Save(p);
            throw;
        }
    }

    // ------------------------------------------------------------------ fulfil (capture)

    public async Task<PaymentView> FulfilAsync(int orderId)
    {
        using var turn = await _locks.EnterAsync($"order:{orderId}");
        var p = await LoadAsync(orderId, null);
        if (p.State == PaymentStates.Captured || p.State == PaymentStates.PartiallyRefunded || p.State == PaymentStates.Refunded)
            return await ViewAsync(p);   // already fulfilled
        if (p.State != PaymentStates.Authorized || p.AuthorizationId is null)
            throw new PaymentRuleException(409, $"Order is {p.State}; only an authorized order can be fulfilled.");

        var captureKey = $"eshop-{orderId}-capture";
        var info = await _paypal.GetAuthorization(p.AuthorizationId);
        var now = DateTimeOffset.UtcNow;

        if (info.Status is "CAPTURED")
        {
            await AdoptExistingCapture(p);
            return await ViewAsync(p);
        }
        if (info.Status is "VOIDED" or "DENIED" || (info.ExpiresAt is not null && info.ExpiresAt < now && IsPastReauthWindow(info, now)))
            throw Unrenewable(p, $"authorization is {info.Status?.ToLowerInvariant() ?? "expired"}");

        var created = info.CreatedAt ?? p.AuthorizedAt ?? now;
        var age = now - created;
        if (age > HonorPeriod)
        {
            // Stale hold: renew it instead of failing the fulfilment.
            if (age > ReauthLimit) throw Unrenewable(p, "authorization is older than 29 days");
            try
            {
                var re = await _paypal.Reauthorize(p.AuthorizationId, p.OrderTotal, $"eshop-{orderId}-reauth-{p.AuthorizationId}");
                p.AuthorizationId = re.Id;
                p.AuthorizationStatus = re.Status;
                p.AuthorizedAt = re.CreatedAt ?? now;
                p.AuthorizationExpiresAt = re.ExpiresAt;
                if (re.Amount is not null) p.AuthorizedAmount = re.Amount;
                await Save(p);
                _log.LogInformation("Order {OrderId} authorization renewed", orderId);
            }
            catch (PayPalException ex) when (ex.Kind is PayPalFailure.Rejected or PayPalFailure.Conflict)
            {
                throw Unrenewable(p, "PayPal refused to renew it" + (ex.Issue is null ? "" : $" ({ex.Issue})"));
            }
        }

        CaptureResult cap;
        try
        {
            cap = await _paypal.Capture(p.AuthorizationId, p.OrderTotal, captureKey);
        }
        catch (PayPalException ex) when (ex.Kind is PayPalFailure.UnknownOutcome or PayPalFailure.Conflict or PayPalFailure.Rejected)
        {
            // Settle against PayPal's record: did the capture land, or has the hold gone stale?
            var after = await _paypal.GetAuthorization(p.AuthorizationId);
            if (after.Status is "CAPTURED")
            {
                await AdoptExistingCapture(p);
                return await ViewAsync(p);
            }
            if (after.Status is "VOIDED" or "DENIED" || (after.ExpiresAt is not null && after.ExpiresAt < now))
                throw Unrenewable(p, $"PayPal reports the authorization as {after.Status?.ToLowerInvariant() ?? "expired"}");
            throw;
        }
        await RecordCapture(p, cap);
        return await ViewAsync(p);
    }

    private static bool IsPastReauthWindow(AuthInfo info, DateTimeOffset now) =>
        info.CreatedAt is not null && now - info.CreatedAt.Value > ReauthLimit;

    private static PaymentRuleException Unrenewable(OrderPayment p, string why) =>
        new(409, $"Cannot capture order {p.OrderId}: {why}, and it can no longer be renewed. Ask the shopper to pay the order again with a new payment, or cancel the order. No money has been taken.");

    private async Task AdoptExistingCapture(OrderPayment p)
    {
        if (p.PayPalOrderId is null) throw new PayPalException(PayPalFailure.UnknownOutcome, "Capture exists at PayPal but its id could not be determined; retry.");
        var st = await _paypal.GetOrder(p.PayPalOrderId);
        var cap = st.Captures.FirstOrDefault() ?? throw new PayPalException(PayPalFailure.UnknownOutcome, "Capture exists at PayPal but could not be read; retry.");
        await RecordCapture(p, cap);
    }

    private async Task RecordCapture(OrderPayment p, CaptureResult cap)
    {
        if (cap.Fee is null || cap.Net is null || cap.Amount is null)
            cap = await _paypal.GetCapture(cap.Id);   // minimal responses omit the breakdown: read it back
        p.CaptureId = cap.Id;
        p.CaptureStatus = cap.Status;
        p.CapturedAmount = cap.Amount ?? p.OrderTotal;
        p.PayPalFee = cap.Fee;
        p.NetAmount = cap.Net;
        p.CapturedAt = DateTimeOffset.UtcNow;
        p.AuthorizationStatus = "CAPTURED";
        p.State = PaymentStates.Captured;
        p.LastError = null;
        await Save(p);
        _log.LogInformation("Order {OrderId} captured: {CaptureId}", p.OrderId, p.CaptureId);
    }

    // ------------------------------------------------------------------ cancel (void)

    public async Task<PaymentView> CancelAsync(int orderId)
    {
        using var turn = await _locks.EnterAsync($"order:{orderId}");
        var p = await LoadAsync(orderId, null);
        switch (p.State)
        {
            case PaymentStates.Voided: return await ViewAsync(p);
            case PaymentStates.AwaitingPayment:
                p.State = PaymentStates.Voided; await Save(p); return await ViewAsync(p);
            case PaymentStates.Authorized when p.AuthorizationId is not null:
                try
                {
                    await _paypal.Void(p.AuthorizationId, $"eshop-{orderId}-void");
                }
                catch (PayPalException ex) when (ex.Kind is PayPalFailure.UnknownOutcome or PayPalFailure.Conflict or PayPalFailure.Rejected)
                {
                    var after = await _paypal.GetAuthorization(p.AuthorizationId);
                    if (after.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                        throw new PaymentRuleException(409, "Funds were already captured; use a refund instead of a cancel.");
                    if (after.Status is not "VOIDED") throw;
                }
                p.AuthorizationStatus = "VOIDED";
                p.State = PaymentStates.Voided;
                await Save(p);
                return await ViewAsync(p);
            default:
                throw new PaymentRuleException(409, $"Order is {p.State}; funds were already taken, use a refund instead.");
        }
    }

    // ------------------------------------------------------------------ refunds

    public async Task<RefundView> RefundAsync(int orderId, string buyerId, string callerKey, decimal? amount)
    {
        if (string.IsNullOrWhiteSpace(callerKey) || callerKey.Length > 128) throw new PaymentRuleException(400, "idempotencyKey is required (max 128 characters).");

        using var turn = await _locks.EnterAsync($"order:{orderId}");
        var p = await LoadAsync(orderId, buyerId);
        var refunds = await _db.OrderRefunds.Where(r => r.OrderId == orderId).ToListAsync();
        decimal Counted() => refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);

        var prior = refunds.FirstOrDefault(r => r.CallerKey == callerKey);
        if (prior is not null)
        {
            // Same key = same intent: answer with the refund already made, unless it asks for something else.
            if (amount is not null && Fmt(amount.Value) != Fmt(prior.Amount))
                throw new PaymentRuleException(409, "This idempotencyKey was already used for a refund of a different amount.");
            return ToView(prior, p, Counted());
        }

        if (p.CaptureId is null || p.CapturedAmount is null || p.State is not (PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded))
            throw new PaymentRuleException(409, "Only a fulfilled (captured) order can be refunded; cancel an unfulfilled one instead.");

        var remaining = p.CapturedAmount.Value - Counted();
        var requested = amount ?? remaining;
        if (requested <= 0 || Math.Round(requested, _settings.CurrencyDecimals) != requested)
            throw new PaymentRuleException(400, "Refund amount must be positive with at most the currency's decimal places.");
        if (requested > remaining)
            throw new PaymentRuleException(422, $"Refund of {Fmt(requested)} exceeds the refundable balance of {Fmt(remaining)} {p.Currency}.");

        var keyHash = Hash(callerKey)[..40];
        var requestId = $"eshop-refund-{orderId}-{keyHash}";
        RefundResult res;
        try
        {
            res = await _paypal.Refund(p.CaptureId, requested, requestId, keyHash);
        }
        catch (PayPalException ex) when (ex.Kind is PayPalFailure.UnknownOutcome or PayPalFailure.Conflict)
        {
            // It may have landed: find it by the key we sent, else resend under the same PayPal request id.
            RefundResult? found = null;
            if (p.PayPalOrderId is not null)
                found = (await _paypal.GetOrder(p.PayPalOrderId)).Refunds.FirstOrDefault(r => r.CustomId == keyHash);
            res = found ?? await _paypal.Refund(p.CaptureId, requested, requestId, keyHash);
        }

        var row = new OrderRefund
        {
            OrderId = orderId, CallerKey = callerKey, PayPalRefundId = res.Id,
            Amount = res.Amount ?? requested, Status = res.Status ?? "PENDING",
        };
        _db.OrderRefunds.Add(row);
        refunds.Add(row);
        var total = Counted();
        p.State = total >= p.CapturedAmount.Value ? PaymentStates.Refunded : PaymentStates.PartiallyRefunded;
        await Save(p);
        _log.LogInformation("Order {OrderId} refund {RefundId} recorded", orderId, row.PayPalRefundId);
        return ToView(row, p, total);
    }

    private static RefundView ToView(OrderRefund r, OrderPayment p, decimal total) =>
        new(r.PayPalRefundId, r.Status, r.Amount, total, (p.CapturedAmount ?? 0) - total);

    // ------------------------------------------------------------------ reads

    private async Task<PaymentView> ViewAsync(OrderPayment p)
    {
        var refunded = await _db.OrderRefunds.Where(r => r.OrderId == p.OrderId && r.Status != "FAILED" && r.Status != "CANCELLED")
            .Select(r => r.Amount).ToListAsync();
        return new PaymentView(p.State, p.Currency, p.OrderTotal, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount,
            p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, refunded.Sum(),
            p.CardBrand, p.CardLast4, p.LastError);
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync();
        var ids = orders.Select(o => o.Id).ToList();
        var pays = await _db.OrderPayments.AsNoTracking().Where(x => ids.Contains(x.OrderId)).ToDictionaryAsync(x => x.OrderId);
        var refunds = (await _db.OrderRefunds.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync()).ToLookup(r => r.OrderId);
        return orders.Select(o =>
        {
            pays.TryGetValue(o.Id, out var p);
            var rs = refunds[o.Id].ToList();
            var view = p is null
                ? new PaymentView("NoPayment", _settings.CurrencyCode, o.Total(), null, null, null, null, null, null, null, null, null, 0, null, null, null)
                : new PaymentView(p.State, p.Currency, p.OrderTotal, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount, p.AuthorizationExpiresAt,
                    p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
                    rs.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount), p.CardBrand, p.CardLast4, p.LastError);
            return new OrderView(o.Id, o.OrderDate, o.Total(),
                o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
                view, rs.Select(r => new RefundLine(r.PayPalRefundId, r.Amount, r.Status, r.CreatedAt)).ToList());
        }).ToList();
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    private static string Trunc(string s) => s.Length <= 500 ? s : s[..500];
}
