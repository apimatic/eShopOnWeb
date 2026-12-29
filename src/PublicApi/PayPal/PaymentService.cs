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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public record OrderItemInput(int CatalogItemId, int Quantity);
public record AddressInput(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record PaymentView(string Status, string Currency, decimal Amount, string? FailureReason,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, IReadOnlyList<RefundView> Refunds, Guid? PaymentMethodId);
public record RefundView(string? RefundId, decimal Amount, string? Status, string IdempotencyKey);
public record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, IReadOnlyList<OrderLineView> Items, PaymentView Payment);
public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record PaymentMethodView(Guid PaymentMethodId, string? Brand, string? Last4, string? Expiry, string Description);

public class PaymentService
{
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReportBudget = TimeSpan.FromSeconds(120);
    private const int MaxReportPages = 200;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _pp;
    private readonly KeyedLocks _locks;
    private readonly IUriComposer _uri;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalGateway pp, KeyedLocks locks, IUriComposer uri, ILogger<PaymentService> log)
    {
        _db = db; _pp = pp; _locks = locks; _uri = uri; _log = log;
    }

    // ---------------- helpers ----------------
    private static string Hash(string s, int bytes = 16) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..(bytes * 2)].ToLowerInvariant();

    private static PaymentException NotFound(string what) => new(404, "not_found", $"{what} was not found.");

    /// <summary>One ladder translating a PayPal failure to what the caller sees.</summary>
    private static PaymentException Fail(ProviderFailure f, string action)
    {
        if (f.Unknown)
            return new PaymentException(502, "outcome_unknown",
                $"PayPal did not give a usable answer while trying to {action}; the outcome is unknown. Repeat the same request: it will settle against PayPal's record and will not act twice.", f);
        if (f.Status is 0 or 401 or 403 or 429 or >= 500)
            return new PaymentException(502, "paypal_unavailable", $"PayPal is unavailable or refused the merchant credentials while trying to {action}.", f);
        var code = (f.Issue ?? f.Name ?? "paypal_refused").ToLowerInvariant();
        return new PaymentException(f.Status == 404 ? 404 : f.Status == 409 ? 409 : 422, code,
            $"PayPal declined to {action}: {f.Message}" + (f.DebugId is null ? "" : $" (PayPal debug id {f.DebugId})"), f);
    }

    private static CancellationTokenSource Budget(TimeSpan t) => new(t);

    private async Task<OrderPayment> LoadPaymentAsync(int orderId, string? owner, CancellationToken ct)
    {
        var p = await _db.OrderPayments.Include(x => x.Refunds)
            .FirstOrDefaultAsync(x => x.OrderId == orderId && (owner == null || x.BuyerId == owner), ct);
        return p ?? throw NotFound("Order");
    }

    private PaymentView ToView(OrderPayment p) => new(p.Status, p.Currency, p.Amount, p.FailureReason, p.PayPalOrderId,
        p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount,
        p.PayPalFee, p.NetAmount, p.RefundedAmount,
        p.Refunds.OrderBy(r => r.Id).Select(r => new RefundView(r.PayPalRefundId, r.Amount, r.Status, r.CallerKey)).ToList(),
        p.SavedPaymentMethodId);

    // ---------------- orders ----------------
    public async Task<OrderView> CreateOrderAsync(string user, IReadOnlyList<OrderItemInput>? items, AddressInput? addr, CancellationToken ct)
    {
        if (items is null || items.Count == 0) throw new PaymentException(400, "no_items", "An order needs at least one item.");
        if (items.Any(i => i.Quantity < 1 || i.Quantity > 1000)) throw new PaymentException(400, "bad_quantity", "Quantity must be between 1 and 1000.");
        var wanted = items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0) throw new PaymentException(400, "unknown_item", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var lines = catalog.Select(c =>
        {
            var pic = _uri.ComposePicUri(c.PictureUri ?? "");
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(pic) ? "http://localhost/none.png" : pic),
                Math.Round(c.Price, 2), wanted[c.Id]);
        }).ToList();
        var ship = new Address(
            Or(addr?.Street, "Not provided"), Or(addr?.City, "Not provided"), addr?.State ?? "", Or(addr?.Country, "US"), Or(addr?.ZipCode, "00000"));
        var order = new Order(user, ship, lines);
        var total = Math.Round(order.Total(), 2);
        if (total <= 0) throw new PaymentException(400, "zero_total", "The order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        var pay = new OrderPayment { OrderId = order.Id, BuyerId = user, Currency = _pp.Currency, Amount = total };
        _db.OrderPayments.Add(pay);
        await _db.SaveChangesAsync(ct);
        return ToOrderView(order, pay);
    }

    private static string Or(string? s, string d) => string.IsNullOrWhiteSpace(s) ? d : s.Trim();

    private OrderView ToOrderView(Order o, OrderPayment p) => new(o.Id, o.OrderDate, Math.Round(o.Total(), 2),
        o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), ToView(p));

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string user, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == user).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var pays = await _db.OrderPayments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        return orders.Where(o => pays.ContainsKey(o.Id)).Select(o => ToOrderView(o, pays[o.Id])).ToList();
    }

    // ---------------- pay (authorize) ----------------
    public async Task<PaymentView> PayAsync(string user, int orderId, CardInput? card, Guid? paymentMethodId)
    {
        using var cts = Budget(WriteBudget); var ct = cts.Token;
        if ((card is null) == (paymentMethodId is null))
            throw new PaymentException(400, "payment_source", "Provide either card details or a paymentMethodId, not both and not neither.");
        if (card is not null) card = NormalizeCard(card);

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var pay = await LoadPaymentAsync(orderId, user, ct);
        switch (pay.Status)
        {
            case PaymentStatus.AwaitingPayment or PaymentStatus.PaymentFailed: break;
            case PaymentStatus.Voided: throw new PaymentException(409, "order_cancelled", "This order was cancelled and cannot be paid.");
            default: return ToView(pay); // already authorised/captured: a repeat is the same success
        }

        SavedPaymentMethod? saved = null;
        if (paymentMethodId is not null)
        {
            saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.OwnerId == user, ct)
                ?? throw NotFound("Saved payment method");
        }

        if (pay.Status == PaymentStatus.PaymentFailed)
        {
            pay.Attempt++; pay.PayPalOrderId = null; pay.FailureReason = null;
        }
        pay.SavedPaymentMethodId = saved?.Id;
        var key = $"pay-{pay.PaymentKey}-{pay.Attempt}";
        try
        {
            if (pay.PayPalOrderId is null)
            {
                pay.PayPalOrderId = await Retry(() => _pp.CreateOrderAsync(key + "-c", $"eShop-{orderId}-{pay.Attempt}", pay.Amount, ct));
                await SaveAsync(pay, ct);
            }

            var info = await _pp.GetOrderAsync(pay.PayPalOrderId, ct)
                ?? throw new PaymentException(502, "paypal_order_missing", "PayPal has no record of the order just created.");
            if (info.Authorization is null)
            {
                try
                {
                    info = await _pp.AuthorizeOrderAsync(key + "-a", pay.PayPalOrderId, card, saved?.PayPalPaymentTokenId, ct);
                }
                catch (ProviderFailure f) when (f.Unknown || f.Issue == "ORDER_ALREADY_AUTHORIZED")
                {
                    var settled = await _pp.GetOrderAsync(pay.PayPalOrderId, ct);   // settle against PayPal's record
                    if (settled?.Authorization is null) throw;
                    info = settled;
                }
            }

            if (info.Authorization is { Id: not null } a && (a.Status is "CREATED" or "PENDING"))
            {
                pay.AuthorizationId = a.Id; pay.AuthorizationStatus = a.Status; pay.AuthorizationExpiresAt = a.ExpiresAt;
                pay.AuthorizedAt = DateTimeOffset.UtcNow; pay.Status = PaymentStatus.Authorized; pay.FailureReason = null;
                await SaveAsync(pay, ct);
                _log.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrder} authorization={Auth}", orderId, pay.PayPalOrderId, pay.AuthorizationId);
                return ToView(pay);
            }

            var challenge = info.Status == "PAYER_ACTION_REQUIRED";
            var reason = challenge
                ? "The card requires customer authentication in a browser, which is not supported."
                : "PayPal did not authorize the payment.";
            await MarkFailed(pay, reason, ct);
            throw new PaymentException(422, challenge ? "customer_authentication_required" : "not_authorized", reason);
        }
        catch (ProviderFailure f)
        {
            if (!f.Unknown && f.Status is >= 400 and < 500 && f.Status is not (401 or 403 or 429))
                await MarkFailed(pay, $"{f.Issue ?? f.Name}: {f.Message}".Truncate(480), ct);
            throw Fail(f, "authorize the payment");
        }
    }

    private async Task MarkFailed(OrderPayment pay, string reason, CancellationToken ct)
    {
        pay.Status = PaymentStatus.PaymentFailed; pay.FailureReason = reason; await SaveAsync(pay, ct);
    }

    private async Task SaveAsync(OrderPayment pay, CancellationToken ct)
    {
        pay.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>A dropped call is repeated once with the SAME request id (PayPal replays the original answer).</summary>
    private static async Task<T> Retry<T>(Func<Task<T>> f)
    {
        try { return await f(); }
        catch (ProviderFailure e) when (e.Unknown) { return await f(); }
    }

    // ---------------- fulfil (capture) ----------------
    public async Task<PaymentView> FulfilAsync(int orderId)
    {
        using var cts = Budget(WriteBudget); var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var pay = await LoadPaymentAsync(orderId, null, ct);
        if (pay.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded) return ToView(pay);
        if (pay.Status != PaymentStatus.Authorized || pay.AuthorizationId is null)
            throw new PaymentException(409, "not_payable", $"Order is {pay.Status}; only an authorized order can be fulfilled.");

        try
        {
            var auth = await _pp.GetAuthorizationAsync(pay.AuthorizationId, ct)
                ?? throw new PaymentException(409, "authorization_missing", "PayPal has no record of this authorization; cancel the order and ask the shopper to pay again.");

            if (auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
            {
                var landed = await FindCaptureAsync(pay, ct);
                if (landed is not null) return await Record(pay, landed, ct);
                throw new PaymentException(409, "already_captured", "PayPal reports the authorization captured but no capture was found; check PayPal.");
            }

            var stale = auth.Status is not ("CREATED" or "PENDING")
                        || (auth.ExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow)
                        || (pay.AuthorizedAt is { } at && DateTimeOffset.UtcNow - at > TimeSpan.FromDays(3));
            if (stale) await RenewAsync(pay, ct);

            CaptureInfo cap;
            try
            {
                cap = await _pp.CaptureAsync($"capture-{pay.AuthorizationId}", pay.AuthorizationId!, pay.Amount, ct);
            }
            catch (ProviderFailure f) when (f.Unknown || f.Status is 409 or 422)
            {
                var landed = await FindCaptureAsync(pay, ct);
                if (landed is not null) cap = landed;
                else if (!f.Unknown && !stale && (f.Issue ?? "").Contains("EXPIRED", StringComparison.OrdinalIgnoreCase))
                {
                    await RenewAsync(pay, ct);
                    cap = await _pp.CaptureAsync($"capture-{pay.AuthorizationId}-r", pay.AuthorizationId!, pay.Amount, ct);
                }
                else throw;
            }
            return await Record(pay, cap, ct);
        }
        catch (ProviderFailure f) { throw Fail(f, "capture the payment"); }
    }

    private async Task<CaptureInfo?> FindCaptureAsync(OrderPayment pay, CancellationToken ct)
    {
        var a = pay.AuthorizationId is null ? null : await _pp.GetAuthorizationAsync(pay.AuthorizationId, ct);
        if (a?.Status is not ("CAPTURED" or "PARTIALLY_CAPTURED")) return null;
        var o = pay.PayPalOrderId is null ? null : await _pp.GetOrderAsync(pay.PayPalOrderId, ct);
        return o?.Captures.FirstOrDefault(c => c.Status is "COMPLETED" or "PENDING" or "PARTIALLY_REFUNDED" or "REFUNDED");
    }

    private async Task<PaymentView> Record(OrderPayment pay, CaptureInfo cap, CancellationToken ct)
    {
        if (cap.Fee is null || cap.Net is null)
        {
            try { cap = await _pp.GetCaptureAsync(cap.Id, ct); } catch (ProviderFailure) { /* keep what we have; never invent a fee */ }
        }
        pay.CaptureId = cap.Id; pay.CaptureStatus = cap.Status; pay.CapturedAmount = cap.Amount ?? pay.Amount;
        pay.PayPalFee = cap.Fee; pay.NetAmount = cap.Net; pay.CapturedAt = DateTimeOffset.UtcNow;
        pay.AuthorizationStatus = "CAPTURED"; pay.Status = PaymentStatus.Captured;
        await SaveAsync(pay, ct);
        _log.LogInformation("Order {OrderId} captured: capture={Capture} amount={Amount} fee={Fee} net={Net}", pay.OrderId, pay.CaptureId, pay.CapturedAmount, pay.PayPalFee, pay.NetAmount);
        return ToView(pay);
    }

    /// <summary>Renew a stale authorization: reauthorize; if PayPal refuses and a saved card still exists, authorize afresh with it.</summary>
    private async Task RenewAsync(OrderPayment pay, CancellationToken ct)
    {
        try
        {
            var a = await _pp.ReauthorizeAsync($"reauth-{pay.PaymentKey}-{pay.AuthorizationId}", pay.AuthorizationId!, pay.Amount, ct);
            if (a.Id is not null)
            {
                pay.AuthorizationId = a.Id; pay.AuthorizationStatus = a.Status; pay.AuthorizationExpiresAt = a.ExpiresAt;
                pay.AuthorizedAt = DateTimeOffset.UtcNow; await SaveAsync(pay, ct);
                _log.LogInformation("Order {OrderId} authorization renewed: {Auth}", pay.OrderId, a.Id);
                return;
            }
        }
        catch (ProviderFailure f) when (!f.Unknown && f.Status is >= 400 and < 500 && f.Status is not (401 or 403 or 429))
        {
            _log.LogWarning("Reauthorize refused for order {OrderId}: {Issue}", pay.OrderId, f.Issue);
        }

        var saved = pay.SavedPaymentMethodId is null ? null
            : await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == pay.SavedPaymentMethodId, ct);
        if (saved is not null)
        {
            try
            {
                var attempt = pay.Attempt + 1;
                var key = $"pay-{pay.PaymentKey}-{attempt}";
                var id = await Retry(() => _pp.CreateOrderAsync(key + "-c", $"eShop-{pay.OrderId}-{attempt}", pay.Amount, ct));
                var info = await _pp.AuthorizeOrderAsync(key + "-a", id, null, saved.PayPalPaymentTokenId, ct);
                if (info.Authorization is { Id: not null } n && (n.Status is "CREATED" or "PENDING"))
                {
                    pay.Attempt = attempt;
                    pay.PayPalOrderId = id; pay.AuthorizationId = n.Id; pay.AuthorizationStatus = n.Status;
                    pay.AuthorizationExpiresAt = n.ExpiresAt; pay.AuthorizedAt = DateTimeOffset.UtcNow;
                    await SaveAsync(pay, ct);
                    _log.LogInformation("Order {OrderId} re-authorized afresh with its saved card", pay.OrderId);
                    return;
                }
            }
            catch (ProviderFailure f) { _log.LogWarning("Fresh authorization with saved card refused: {Issue}", f.Issue); }
        }
        throw new PaymentException(409, "authorization_expired",
            "The payment authorization has expired and could not be renewed. Cancel this order (POST /api/orders/{id}/cancel) and ask the shopper to pay again with a card or saved card.");
    }

    // ---------------- cancel (void) ----------------
    public async Task<PaymentView> CancelAsync(int orderId)
    {
        using var cts = Budget(WriteBudget); var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var pay = await LoadPaymentAsync(orderId, null, ct);
        if (pay.Status == PaymentStatus.Voided) return ToView(pay);
        if (pay.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            throw new PaymentException(409, "already_fulfilled", "The order has been fulfilled; money was taken. Use POST /api/orders/{id}/refunds to return it.");
        if (pay.Status == PaymentStatus.Authorized && pay.AuthorizationId is not null)
        {
            try
            {
                await _pp.VoidAsync($"void-{pay.AuthorizationId}", pay.AuthorizationId, ct);
            }
            catch (ProviderFailure f) when (f.Unknown || f.Status is 409 or 422)
            {
                var a = await _pp.GetAuthorizationAsync(pay.AuthorizationId, ct);
                if (a?.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                    throw new PaymentException(409, "already_fulfilled", "The payment was already captured; refund it instead.", f);
                if (a?.Status != "VOIDED") throw Fail(f, "void the authorization");
            }
            catch (ProviderFailure f) { throw Fail(f, "void the authorization"); }
            pay.AuthorizationStatus = "VOIDED";
        }
        pay.Status = PaymentStatus.Voided;
        await SaveAsync(pay, ct);
        _log.LogInformation("Order {OrderId} cancelled", orderId);
        return ToView(pay);
    }

    // ---------------- refunds ----------------
    public async Task<(RefundView Refund, PaymentView Payment)> RefundAsync(string user, int orderId, string callerKey, decimal? amount)
    {
        using var cts = Budget(WriteBudget); var ct = cts.Token;
        if (string.IsNullOrWhiteSpace(callerKey) || callerKey.Length > 128)
            throw new PaymentException(400, "idempotency_key", "An idempotency key of 1-128 characters is required.");
        callerKey = callerKey.Trim();
        if (amount is <= 0) throw new PaymentException(400, "bad_amount", "Refund amount must be greater than zero.");
        if (amount is { } a0 && decimal.Round(a0, 2) != a0) throw new PaymentException(400, "bad_amount", "Refund amount has at most 2 decimals.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var pay = await LoadPaymentAsync(orderId, user, ct);

        var existing = pay.Refunds.FirstOrDefault(r => r.CallerKey == callerKey);
        if (existing is not null)
        {
            if (amount is not null && amount != existing.Amount)
                throw new PaymentException(422, "idempotency_key_reused", "This idempotency key was already used for a different amount.");
            return (new RefundView(existing.PayPalRefundId, existing.Amount, existing.Status, existing.CallerKey), ToView(pay));
        }
        if (pay.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded) || pay.CaptureId is null)
            throw new PaymentException(409, "not_refundable", $"Order is {pay.Status}; only a fulfilled (captured) order can be refunded.");

        var captured = pay.CapturedAmount ?? pay.Amount;
        var remaining = captured - pay.RefundedAmount;
        var toRefund = amount ?? remaining;
        if (toRefund <= 0 || toRefund > remaining)
            throw new PaymentException(422, "exceeds_captured", $"At most {remaining.ToString("F2", CultureInfo.InvariantCulture)} {pay.Currency} can still be refunded.");

        var requestId = $"refund-{pay.CaptureId}-{Hash(callerKey)}";
        RefundInfo r;
        try
        {
            r = await Retry(() => _pp.RefundAsync(requestId, pay.CaptureId, toRefund, $"{orderId}:{Hash(callerKey, 8)}", ct));
        }
        catch (ProviderFailure f) { throw Fail(f, "refund the payment"); }

        if (r.Status is "FAILED" or "CANCELLED")
            throw new PaymentException(422, "refund_failed", $"PayPal could not complete the refund (status {r.Status}).");

        var row = new OrderRefund { OrderId = orderId, OrderPaymentId = pay.Id, CallerKey = callerKey, Amount = toRefund, PayPalRefundId = r.Id, Status = r.Status };
        pay.Refunds.Add(row);
        pay.RefundedAmount += toRefund;
        pay.Status = pay.RefundedAmount >= captured ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        await SaveAsync(pay, ct);
        _log.LogInformation("Order {OrderId} refunded {Amount}: refund={Refund}", orderId, toRefund, r.Id);
        return (new RefundView(row.PayPalRefundId, row.Amount, row.Status, row.CallerKey), ToView(pay));
    }

    // ---------------- saved cards ----------------
    private static readonly Regex Digits = new(@"^\d{13,19}$", RegexOptions.Compiled);

    private static CardInput NormalizeCard(CardInput c)
    {
        var number = Regex.Replace(c.Number ?? "", @"[\s-]", "");
        if (!Digits.IsMatch(number)) throw new PaymentException(400, "bad_card", "Card number must be 13-19 digits.");
        var cvv = (c.SecurityCode ?? "").Trim();
        if (!Regex.IsMatch(cvv, @"^\d{3,4}$")) throw new PaymentException(400, "bad_card", "Card security code must be 3-4 digits.");
        var e = (c.Expiry ?? "").Trim();
        string? year = null, month = null;
        Match m;
        if ((m = Regex.Match(e, @"^(\d{4})-(\d{2})$")).Success) { year = m.Groups[1].Value; month = m.Groups[2].Value; }
        else if ((m = Regex.Match(e, @"^(\d{2})\s*/\s*(\d{4})$")).Success) { month = m.Groups[1].Value; year = m.Groups[2].Value; }
        else if ((m = Regex.Match(e, @"^(\d{2})\s*/\s*(\d{2})$")).Success) { month = m.Groups[1].Value; year = "20" + m.Groups[2].Value; }
        if (year is null || int.Parse(month!) is < 1 or > 12)
            throw new PaymentException(400, "bad_card", "Expiry must be MM/YY, MM/YYYY or YYYY-MM.");
        return c with { Number = number, SecurityCode = cvv, Expiry = $"{year}-{month}" };
    }

    private static PaymentMethodView ToView(SavedPaymentMethod m) => new(m.Id, m.Brand, m.Last4, m.Expiry,
        $"{m.Brand ?? "Card"} ending {m.Last4}, expires {m.Expiry}");

    public async Task<PaymentMethodView> SaveCardAsync(string user, CardInput card)
    {
        using var cts = Budget(WriteBudget); var ct = cts.Token;
        card = NormalizeCard(card);
        var last4 = card.Number[^4..];
        using var _ = await _locks.AcquireAsync($"user:{user}", ct);

        // Same shopper, same card (last4 + expiry): a repeat is the same saved card.
        var dup = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == user && m.Last4 == last4 && m.Expiry == card.Expiry, ct);
        if (dup is not null) return ToView(dup);

        VaultedCard v;
        try
        {
            var userHash = Hash(user); var nonce = Guid.NewGuid().ToString("N");
            v = await Retry(() => _pp.SaveCardAsync($"save-{nonce}", userHash, card, ct));
        }
        catch (ProviderFailure f) { throw Fail(f, "save the card"); }

        var row = new SavedPaymentMethod
        {
            OwnerId = user, PayPalPaymentTokenId = v.TokenId, PayPalCustomerId = v.CustomerId,
            Brand = v.Brand ?? "CARD", Last4 = v.Last4 ?? last4, Expiry = v.Expiry ?? card.Expiry,
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Saved card {Method} for a shopper (token {Token})", row.Id, v.TokenId);
        return ToView(row);
    }

    public async Task<IReadOnlyList<PaymentMethodView>> ListCardsAsync(string user, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(m => m.OwnerId == user).OrderBy(m => m.CreatedAt).ToListAsync(ct)).Select(ToView).ToList();

    public async Task DeleteCardAsync(string user, Guid id)
    {
        using var cts = Budget(WriteBudget); var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"user:{user}", ct);
        var m = await _db.SavedPaymentMethods.FirstOrDefaultAsync(x => x.Id == id && x.OwnerId == user, ct) ?? throw NotFound("Saved payment method");
        try
        {
            await _pp.DeletePaymentTokenAsync(m.PayPalPaymentTokenId, ct);
        }
        catch (ProviderFailure f) when (f.Status == 404) { /* already gone at PayPal: that is the goal */ }
        catch (ProviderFailure f) when (f.Unknown)
        {
            bool still;
            try { still = await _pp.PaymentTokenExistsAsync(m.PayPalPaymentTokenId, ct); }
            catch (ProviderFailure g) { throw Fail(g, "delete the card"); }
            if (still) throw Fail(f, "delete the card");
        }
        catch (ProviderFailure f) { throw Fail(f, "delete the card"); }
        _db.SavedPaymentMethods.Remove(m);
        await _db.SaveChangesAsync(ct);
    }

    // ---------------- reconciliation ----------------
    public async Task<object> ReconcileAsync(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from) throw new PaymentException(400, "bad_range", "'from' must be before 'to'.");
        using var cts = Budget(ReportBudget); var ct = cts.Token;

        var rows = new List<TransactionRow>();
        var truncated = false; var pages = 0; string? refreshed = null; DateTimeOffset? nextWindow = null;
        try
        {
            for (var ws = from; ws < to && !truncated; ws = ws.AddDays(31))
            {
                var we = ws.AddDays(31) < to ? ws.AddDays(31) : to;
                var page = 1; var total = 1;
                while (page <= total)
                {
                    if (pages >= MaxReportPages) { truncated = true; nextWindow = ws; break; }
                    var r = await _pp.SearchAsync(ws, we, page, ct);
                    pages++; total = r.TotalPages; refreshed = r.LastRefreshed ?? refreshed;
                    rows.AddRange(r.Rows);
                    page++;
                }
            }
        }
        catch (ProviderFailure f) { throw Fail(f, "search transactions"); }
        catch (OperationCanceledException) { truncated = true; }

        var fromU = from.ToUniversalTime(); var toU = to.ToUniversalTime();
        var pays = await _db.OrderPayments.Include(p => p.Refunds).ToListAsync(CancellationToken.None);
        var known = new Dictionary<string, (int OrderId, string Kind)>();
        foreach (var p in pays)
        {
            if (p.CaptureId is not null) known[p.CaptureId] = (p.OrderId, "capture");
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId is not null)) known[r.PayPalRefundId!] = (p.OrderId, "refund");
        }
        var paypalIds = rows.Where(r => r.TransactionId is not null).Select(r => r.TransactionId!).ToHashSet();

        object Line(TransactionRow r)
        {
            (int, string)? hit = r.TransactionId is not null && known.TryGetValue(r.TransactionId, out var k) ? (k.OrderId, k.Kind) : null;
            int? orderByInvoice = r.InvoiceId is { } inv && inv.StartsWith("eShop-") && int.TryParse(inv["eShop-".Length..].Split('-')[0], out var oid) ? oid : null;
            return new
            {
                paypalTransactionId = r.TransactionId, r.EventCode, r.Status, r.Amount, r.Currency, r.Fee, r.InitiatedAt, r.InvoiceId,
                orderId = hit?.Item1 ?? orderByInvoice,
                match = hit is not null ? hit.Value.Item2 : orderByInvoice is not null ? "invoice" : null,
            };
        }
        var lines = rows.Select(Line).ToList();
        var paypalOnly = rows.Where(r => r.TransactionId is null || !known.ContainsKey(r.TransactionId)).Select(Line).ToList();

        var eshopOnly = new List<object>();
        foreach (var p in pays)
        {
            if (p.CaptureId is not null && p.CapturedAt is { } ca && ca >= fromU && ca <= toU && !paypalIds.Contains(p.CaptureId))
                eshopOnly.Add(new { orderId = p.OrderId, kind = "capture", id = p.CaptureId, amount = p.CapturedAmount, at = ca });
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId is not null && r.CreatedAt >= fromU && r.CreatedAt <= toU && !paypalIds.Contains(r.PayPalRefundId!)))
                eshopOnly.Add(new { orderId = p.OrderId, kind = "refund", id = r.PayPalRefundId, amount = (decimal?)r.Amount, at = r.CreatedAt });
        }
        return new
        {
            from, to, truncated, nextWindowStart = nextWindow, pagesRead = pages,
            reportingRefreshedThrough = refreshed,
            note = "PayPal reporting lags live activity by up to a few hours; recent payments may appear under eshopOnly until it catches up.",
            paypalTransactions = lines, paypalOnly, eshopOnly,
            matched = lines.Count - paypalOnly.Count,
        };
    }
}

internal static class StringExt
{
    public static string Truncate(this string s, int n) => s.Length <= n ? s : s[..n];
}
