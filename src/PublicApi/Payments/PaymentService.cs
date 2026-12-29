using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using EshopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentService
{
    // One turn at a time per key, inside this process. PayPal's own record (and PayPal-Request-Id replay) settles the rest.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Turns = new();

    private readonly CatalogContext _db;
    private readonly PayPalGateway _pp;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PaymentService> _logger;
    private readonly TimeProvider _time = TimeProvider.System;

    public PaymentService(CatalogContext db, PayPalGateway pp, IOptions<PayPalSettings> settings, ILogger<PaymentService> logger)
    {
        _db = db; _pp = pp; _settings = settings.Value; _logger = logger;
    }

    // ------------------------------------------------------------------ helpers
    private static async Task<IDisposable> Turn(string key, CancellationToken ct)
    {
        var sem = Turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct);
        return new Releaser(sem);
    }
    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _s;
        public Releaser(SemaphoreSlim s) { _s = s; }
        public void Dispose() => _s.Release();
    }

    private static string Money(decimal v) => decimal.Round(v, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture);
    private static decimal ParseMoney(string? s) => decimal.Parse(s ?? "0", NumberStyles.Number, CultureInfo.InvariantCulture);
    private static string Hash(string s, int bytes = 12) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..(bytes * 2)].ToLowerInvariant();
    private static string? LastFour(string? n) { var d = new string((n ?? "").Where(char.IsDigit).ToArray()); return d.Length >= 4 ? d[^4..] : null; }
    private static string InvoiceId(OrderPayment p) => $"eshop-{p.OrderId}-{p.Ref[..8]}";
    private static decimal Total(EshopOrder o) => decimal.Round(o.Total(), 2, MidpointRounding.AwayFromZero);
    private static bool Counts(PaymentRefund r) => !(r.Status is "FAILED" or "CANCELLED");
    private static DateTimeOffset? Parse(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private async Task<(EshopOrder order, OrderPayment payment)> Load(int orderId, string? owner, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null || (owner is not null && order.BuyerId != owner))
            throw new PaymentException(404, "order_not_found", "Order not found.");
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct)
            ?? throw new PaymentException(404, "order_not_found", "Order has no payment record.");
        return (order, payment);
    }

    private static PayPalServerSdk.Models.Address? Billing(BillingAddressRequest? b) =>
        b is null ? null : new PayPalServerSdk.Models.Address
        {
            AddressLine1 = b.AddressLine1, AddressLine2 = b.AddressLine2, AdminArea2 = b.City, AdminArea1 = b.State,
            PostalCode = b.PostalCode, CountryCode = string.IsNullOrWhiteSpace(b.CountryCode) ? "US" : b.CountryCode!,
        };

    // ------------------------------------------------------------------ orders
    public async Task<OrderView> PlaceOrder(string user, PlaceOrderRequest req, CancellationToken ct)
    {
        if (req.Items is null || req.Items.Count == 0)
            throw new PaymentException(400, "no_items", "An order needs at least one item.");
        if (req.Items.Any(i => i.Quantity <= 0 || i.Quantity > 1000))
            throw new PaymentException(400, "bad_quantity", "Quantities must be between 1 and 1000.");

        var wanted = req.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, "item_not_found", $"Catalog item(s) not found: {string.Join(",", missing)}.");

        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "/images/none.png" : c.PictureUri),
            c.Price, wanted[c.Id])).ToList();
        var s = req.ShipTo;
        var address = new Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address(s?.Street ?? "n/a", s?.City ?? "n/a", s?.State ?? "n/a", s?.Country ?? "n/a", s?.ZipCode ?? "n/a");
        var order = new EshopOrder(user, address, items);
        if (Total(order) <= 0) throw new PaymentException(422, "zero_total", "The order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _db.OrderPayments.Add(new OrderPayment { OrderId = order.Id, Currency = _settings.Currency, Amount = Total(order) });
        await _db.SaveChangesAsync(ct);
        return await View(order.Id, user, ct);
    }

    public async Task<List<OrderView>> MyOrders(string user, CancellationToken ct)
    {
        var ids = await _db.Orders.Where(o => o.BuyerId == user).OrderByDescending(o => o.Id).Select(o => o.Id).ToListAsync(ct);
        var list = new List<OrderView>();
        foreach (var id in ids)
        {
            if (await _db.OrderPayments.AnyAsync(p => p.OrderId == id, ct)) list.Add(await View(id, user, ct));
        }
        return list;
    }

    public async Task<OrderView> View(int orderId, string? owner, CancellationToken ct)
    {
        var (order, p) = await Load(orderId, owner, ct);
        var refunds = await _db.PaymentRefunds.Where(r => r.OrderId == orderId).OrderBy(r => r.Id).ToListAsync(ct);
        var refunded = refunds.Where(Counts).Sum(r => r.Amount);
        return new OrderView(order.Id, order.OrderDate, Total(order),
            order.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            new PaymentView(p.Status, p.Currency, p.Amount, p.PaymentMethodId, p.CardBrand, p.CardLastDigits, p.PayPalOrderId,
                p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
                refunded, refunds.Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.Currency, r.CallerKey, r.CreatedAt)).ToList()));
    }

    // ------------------------------------------------------------------ pay (authorize)
    public async Task<OrderView> Pay(string user, int orderId, PayRequest req, CancellationToken ct)
    {
        var hasCard = req.Card is not null;
        var hasSaved = !string.IsNullOrWhiteSpace(req.PaymentMethodId);
        if (hasCard == hasSaved)
            throw new PaymentException(400, "payment_source", "Provide either card details or a paymentMethodId, not both and not neither.");

        using var _ = await Turn($"order:{orderId}", ct);
        var (order, p) = await Load(orderId, user, ct);

        if (p.AuthorizationId is not null && p.Status != OrderPaymentStatus.AwaitingPayment)
            return await View(orderId, user, ct); // repeat of a completed authorization: same success
        if (p.Status != OrderPaymentStatus.AwaitingPayment)
            throw new PaymentException(409, "order_not_payable", $"Order is {p.Status} and cannot be paid.");

        var total = Total(order);
        if (req.Amount is not null && decimal.Round(req.Amount.Value, 2) != total)
            throw new PaymentException(422, "amount_mismatch", $"Amount {req.Amount} does not equal the order total {Money(total)}.");

        CardRequest card;
        SavedPaymentMethod? saved = null;
        if (hasSaved)
        {
            saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.PaymentMethodId == req.PaymentMethodId && m.OwnerUserName == user, ct)
                ?? throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
            card = new CardRequest { VaultId = saved.VaultTokenId };
        }
        else
        {
            var c = req.Card!;
            if (string.IsNullOrWhiteSpace(c.Number) || string.IsNullOrWhiteSpace(c.Expiry))
                throw new PaymentException(400, "card_incomplete", "Card number and expiry are required.");
            card = new CardRequest { Number = c.Number, Expiry = c.Expiry, SecurityCode = c.SecurityCode, Name = c.Name, BillingAddress = Billing(c.BillingAddress) };
        }

        var value = Money(total);
        var n = p.AuthAttempts + 1;
        try
        {
            if (p.PayPalOrderId is null)
            {
                var created = await _pp.CreateOrder($"eshop-{p.Ref}-create-{n}", p.Currency, value, InvoiceId(p), orderId.ToString(CultureInfo.InvariantCulture), ct);
                p.PayPalOrderId = created.Id;
                await _db.SaveChangesAsync(ct);
            }
            OrderAuthorizeResponse auth;
            try
            {
                auth = await _pp.AuthorizeOrder($"eshop-{p.Ref}-auth-{n}", p.PayPalOrderId!, card, ct);
            }
            catch (PayPalCallException ex) when (ex.Unknown || ex.NameContains("ALREADY") || ex.PayPalStatus is 409 or 422)
            {
                // Settle against PayPal's record: did the authorization land?
                var existing = await FindAuthorization(p.PayPalOrderId!, ct);
                if (existing is null) throw;
                _logger.LogWarning("Adopted existing PayPal authorization for order {OrderId}", orderId);
                Apply(p, existing, null, saved);
                await _db.SaveChangesAsync(ct);
                return await View(orderId, user, ct);
            }

            if (auth.Status == OrderStatus.PayerActionRequired || auth.Links?.Any(l => l.Rel == "payer-action") == true)
                throw new PaymentException(422, "payer_action_required",
                    "PayPal requires the shopper to approve this payment in a browser (PAYER_ACTION_REQUIRED). That flow is not supported by this integration.");

            var authz = auth.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault();
            if (authz?.Id is null || authz.Status == AuthorizationStatus.Denied)
            {
                p.AuthAttempts++; p.PayPalOrderId = null;
                await _db.SaveChangesAsync(ct);
                throw new PaymentException(402, "payment_declined", "The payment was not authorized.");
            }
            if (authz.Amount is not null && ParseMoney(authz.Amount.Value) != total)
                _logger.LogError("Authorized amount {Auth} differs from order total {Total} for order {OrderId}", authz.Amount.Value, value, orderId);

            Apply(p, authz, auth.PaymentSource?.Card, saved, hasCard ? LastFour(req.Card!.Number) : null);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorized: paypalOrder={PpOrder} authorization={Auth}", orderId, p.PayPalOrderId, p.AuthorizationId);
            return await View(orderId, user, ct);
        }
        catch (PayPalCallException ex)
        {
            if (!ex.Unknown && ex.PayPalStatus == 422 && p.PayPalOrderId is not null)
            {
                // a definitive decline/refusal: the next attempt gets a fresh PayPal order and fresh keys
                p.AuthAttempts++; p.PayPalOrderId = null;
                await _db.SaveChangesAsync(ct);
            }
            throw Map(ex);
        }
    }

    private async Task<AuthorizationWithAdditionalData?> FindAuthorization(string paypalOrderId, CancellationToken ct)
    {
        try
        {
            var o = await _pp.GetOrder(paypalOrderId, ct);
            return o.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? [])
                .FirstOrDefault(a => a.Status != AuthorizationStatus.Denied && a.Status != AuthorizationStatus.Voided);
        }
        catch (PayPalCallException) { return null; }
    }

    private void Apply(OrderPayment p, AuthorizationWithAdditionalData a, CardResponse? card, SavedPaymentMethod? saved, string? lastFour = null)
    {
        p.AuthorizationId = a.Id;
        p.AuthorizationStatus = a.Status?.Value;
        p.AuthorizedAt = Parse(a.CreateTime) ?? _time.GetUtcNow();
        p.AuthorizationExpiresAt = Parse(a.ExpirationTime);
        p.Status = OrderPaymentStatus.Authorized;
        p.PaymentMethodId = saved?.PaymentMethodId;
        p.CardBrand = saved?.Brand ?? card?.Brand?.Value;
        p.CardLastDigits = saved?.LastDigits ?? card?.LastDigits ?? lastFour;
    }

    // ------------------------------------------------------------------ fulfil (capture)
    public async Task<OrderView> Fulfil(int orderId, CancellationToken ct)
    {
        using var _ = await Turn($"order:{orderId}", ct);
        var (order, p) = await Load(orderId, null, ct);
        if (p.CaptureId is not null) return await View(orderId, null, ct); // already fulfilled: same success
        if (p.Status == OrderPaymentStatus.AwaitingPayment)
            throw new PaymentException(409, "not_authorized", "The order has not been paid (no authorization to capture).");
        if (p.Status == OrderPaymentStatus.Cancelled)
            throw new PaymentException(409, "order_cancelled", "The order was cancelled.");
        if (p.AuthorizationId is null)
            throw new PaymentException(409, "not_authorized", "The order has no authorization.");

        var total = Total(order);
        var value = Money(total);
        try
        {
            var landed = await FindCapture(p, ct); // did an earlier capture land that we never recorded?
            if (landed is not null) { ApplyCapture(p, landed); await _db.SaveChangesAsync(ct); return await View(orderId, null, ct); }

            var info = await _pp.GetAuthorizedPayment(p.AuthorizationId, ct);
            if (info.Status == AuthorizationStatus.Voided)
                throw new PaymentException(409, "authorization_voided", "The authorization has been voided and cannot be captured.");
            var created = Parse(info.CreateTime) ?? p.AuthorizedAt;
            var expires = Parse(info.ExpirationTime) ?? p.AuthorizationExpiresAt;
            var now = _time.GetUtcNow();
            if (expires is not null && now >= expires)
                throw await Expired(order.Id, p, created, expires, "the authorization has expired");

            var stale = created is not null && now - created >= TimeSpan.FromDays(3);
            if (stale) await TryReauthorize(orderId, p, total, ct, mustSucceed: false);

            CapturedPayment cap;
            try
            {
                cap = await Capture(p, value, orderId, ct);
            }
            catch (PayPalCallException ex) when (ex.Unknown)
            {
                cap = await FindCapture(p, ct) ?? throw ex;
            }
            catch (PayPalCallException ex) when (!stale && ex.PayPalStatus is 400 or 422 or 409 && (ex.NameContains("AUTHORIZATION") || ex.NameContains("EXPIRED")))
            {
                // the hold went stale: renew it and try once more
                await TryReauthorize(orderId, p, total, ct, mustSucceed: true);
                cap = await Capture(p, value, orderId, ct);
            }
            if (cap.Status == CaptureStatus.Declined || cap.Status == CaptureStatus.Failed)
                throw new PaymentException(402, "capture_declined", $"PayPal declined the capture ({cap.Status}).");
            ApplyCapture(p, cap);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} fulfilled: capture={Capture} amount={Amount} fee={Fee} net={Net}", orderId, p.CaptureId, p.CapturedAmount, p.PayPalFee, p.NetAmount);
            return await View(orderId, null, ct);
        }
        catch (PayPalCallException ex)
        {
            throw Map(ex);
        }
    }

    private Task<CapturedPayment> Capture(OrderPayment p, string value, int orderId, CancellationToken ct) =>
        _pp.CaptureAuthorizedPayment($"eshop-{p.Ref}-capture-{p.Reauthorizations}", p.AuthorizationId!, p.Currency, value, InvoiceId(p), ct);

    private async Task<PaymentException> Expired(int orderId, OrderPayment p, DateTimeOffset? created, DateTimeOffset? expires, string why)
    {
        p.Status = OrderPaymentStatus.AuthorizationExpired;
        await _db.SaveChangesAsync();
        return new PaymentException(409, "authorization_not_renewable",
            $"Order {orderId} cannot be fulfilled: {why} and it can no longer be renewed (authorization {p.AuthorizationId}, created {created:u}, expires {expires:u}). " +
            $"The hold is gone. Cancel the order (POST /api/orders/{orderId}/cancel) or have the shopper pay again.");
    }

    private async Task TryReauthorize(int orderId, OrderPayment p, decimal total, CancellationToken ct, bool mustSucceed)
    {
        try
        {
            var r = await _pp.ReauthorizePayment($"eshop-{p.Ref}-reauth-{p.Reauthorizations + 1}", p.AuthorizationId!, p.Currency, Money(total), ct);
            if (r.Id is not null)
            {
                _logger.LogWarning("Order {OrderId}: authorization renewed {Old} -> {New}", orderId, p.AuthorizationId, r.Id);
                p.AuthorizationId = r.Id;
                p.AuthorizationStatus = r.Status?.Value;
                p.AuthorizedAt = Parse(r.CreateTime) ?? _time.GetUtcNow();
                p.AuthorizationExpiresAt = Parse(r.ExpirationTime) ?? p.AuthorizationExpiresAt;
                p.Reauthorizations++;
                await _db.SaveChangesAsync(ct);
            }
        }
        catch (PayPalCallException ex) when (!ex.Unknown && ex.PayPalStatus is 400 or 403 or 409 or 422)
        {
            if (mustSucceed)
                throw await Expired(orderId, p, p.AuthorizedAt, p.AuthorizationExpiresAt, $"PayPal refused to renew it ({ex.ErrorName} {ex.Issue})");
            _logger.LogWarning("Order {OrderId}: reauthorization refused ({Name} {Issue}); attempting capture on the existing authorization", orderId, ex.ErrorName, ex.Issue);
        }
    }

    private async Task<CapturedPayment?> FindCapture(OrderPayment p, CancellationToken ct)
    {
        if (p.PayPalOrderId is null) return null;
        var o = await _pp.GetOrder(p.PayPalOrderId, ct);
        var c = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? [])
            .FirstOrDefault(x => x.Status == CaptureStatus.Completed || x.Status == CaptureStatus.Pending || x.Status == CaptureStatus.PartiallyRefunded);
        if (c?.Id is null) return null;
        return await _pp.GetCapturedPayment(c.Id, ct);
    }

    private void ApplyCapture(OrderPayment p, CapturedPayment c)
    {
        p.CaptureId = c.Id;
        p.CaptureStatus = c.Status?.Value;
        p.CapturedAt = _time.GetUtcNow();
        var b = c.SellerReceivableBreakdown;
        p.CapturedAmount = ParseMoney(c.Amount?.Value ?? b?.GrossAmount.Value);
        p.PayPalFee = b?.PaypalFee is null ? null : ParseMoney(b.PaypalFee.Value);
        p.NetAmount = b?.NetAmount is null ? null : ParseMoney(b.NetAmount.Value);
        p.AuthorizationStatus = AuthorizationStatus.Captured.Value;
        p.Status = OrderPaymentStatus.Captured;
    }

    // ------------------------------------------------------------------ cancel (void)
    public async Task<OrderView> Cancel(int orderId, CancellationToken ct)
    {
        using var _ = await Turn($"order:{orderId}", ct);
        var (_, p) = await Load(orderId, null, ct);
        if (p.Status == OrderPaymentStatus.Cancelled) return await View(orderId, null, ct);
        if (p.CaptureId is not null)
            throw new PaymentException(409, "already_fulfilled", "The order is already fulfilled; use the refunds endpoint instead.");
        try
        {
            if (p.AuthorizationId is not null)
            {
                try { await _pp.VoidPayment($"eshop-{p.Ref}-void-{p.Reauthorizations}", p.AuthorizationId, ct); }
                catch (PayPalCallException ex) when (ex.Unknown || ex.PayPalStatus is 409 or 422 or (>= 200 and < 300))
                {
                    var now = await _pp.GetAuthorizedPayment(p.AuthorizationId, ct);
                    if (now.Status == AuthorizationStatus.Captured || now.Status == AuthorizationStatus.PartiallyCaptured)
                        throw new PaymentException(409, "already_captured", "The authorization has already been captured.");
                    if (now.Status != AuthorizationStatus.Voided) throw;
                }
                p.AuthorizationStatus = AuthorizationStatus.Voided.Value;
            }
            p.Status = OrderPaymentStatus.Cancelled;
            p.CancelledAt = _time.GetUtcNow();
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} cancelled; authorization {Auth} voided", orderId, p.AuthorizationId);
            return await View(orderId, null, ct);
        }
        catch (PayPalCallException ex) { throw Map(ex); }
    }

    // ------------------------------------------------------------------ refunds
    public async Task<(PaymentRefund refund, OrderView order)> Refund(string user, int orderId, RefundRequestBody req, CancellationToken ct)
    {
        var key = req.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 100)
            throw new PaymentException(400, "idempotency_key", "idempotencyKey is required (1-100 characters).");

        using var _ = await Turn($"order:{orderId}", ct);
        var (_, p) = await Load(orderId, user, ct);
        var scoped = $"eshop-refund-{p.Ref}-{Hash(key, 16)}";

        var existing = await _db.PaymentRefunds.FirstOrDefaultAsync(r => r.ScopedKey == scoped, ct);
        if (existing is not null)
        {
            if (req.Amount is not null && decimal.Round(req.Amount.Value, 2) != existing.Amount)
                throw new PaymentException(409, "idempotency_conflict", "This idempotency key was already used with a different amount.");
            return (existing, await View(orderId, user, ct));
        }

        if (p.CaptureId is null || p.CapturedAmount is null)
            throw new PaymentException(409, "not_captured", "Only a fulfilled (captured) order can be refunded.");
        var refunds = await _db.PaymentRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);
        var refundable = p.CapturedAmount.Value - refunds.Where(Counts).Sum(r => r.Amount);
        var amount = req.Amount is null ? refundable : decimal.Round(req.Amount.Value, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0) throw new PaymentException(422, "nothing_to_refund", "Nothing is left to refund on this order.");
        if (amount > refundable)
            throw new PaymentException(422, "refund_exceeds_captured", $"Requested {Money(amount)} but only {Money(refundable)} of the captured payment can still be refunded.");

        var value = Money(amount);
        PayPalServerSdk.Models.Refund r;
        try
        {
            try
            {
                r = await _pp.RefundCapturedPayment(scoped, p.CaptureId, p.Currency, value, scoped, InvoiceId(p), ct);
            }
            catch (PayPalCallException ex) when (ex.Unknown)
            {
                var o = await _pp.GetOrder(p.PayPalOrderId!, ct);
                r = o.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? []).FirstOrDefault(x => x.CustomId == scoped) ?? throw ex;
            }
        }
        catch (PayPalCallException ex) { throw Map(ex); }

        if (r.Id is null) throw new PaymentException(502, "paypal_bad_response", "PayPal did not return a refund id.");
        var row = new PaymentRefund
        {
            OrderId = orderId, ScopedKey = scoped, CallerKey = key, PayPalRefundId = r.Id,
            Status = r.Status?.Value ?? "PENDING", Amount = r.Amount is null ? amount : ParseMoney(r.Amount.Value), Currency = p.Currency,
        };
        _db.PaymentRefunds.Add(row);
        var totalRefunded = refunds.Where(Counts).Sum(x => x.Amount) + (Counts(row) ? row.Amount : 0);
        p.Status = totalRefunded >= p.CapturedAmount.Value ? OrderPaymentStatus.Refunded : OrderPaymentStatus.PartiallyRefunded;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} refund {Refund} amount {Amount}", orderId, row.PayPalRefundId, row.Amount);
        return (row, await View(orderId, user, ct));
    }

    // ------------------------------------------------------------------ saved cards
    private static string CustomerId(string user) => "u" + Hash(user, 10);

    public async Task<PaymentMethodView> SaveCard(string user, CardDetails c, string? idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(c.Number) || string.IsNullOrWhiteSpace(c.Expiry))
            throw new PaymentException(400, "card_incomplete", "Card number and expiry are required.");
        // Callers sending the same Idempotency-Key get the same saved card (PayPal replays the vault request).
        var requestKey = string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.NewGuid().ToString("N") : Hash(idempotencyKey.Trim(), 16);
        var requestId = $"eshop-pm-{Hash(user, 8)}-{requestKey}";
        using var _ = await Turn($"user:{user}", ct);

        PaymentTokenResponse token;
        try
        {
            token = await _pp.CreatePaymentToken(requestId, CustomerId(user),
                new PaymentTokenRequestCard { Number = c.Number, Expiry = c.Expiry, SecurityCode = c.SecurityCode, Name = c.Name, BillingAddress = Billing(c.BillingAddress) }, ct);
        }
        catch (PayPalCallException ex) { throw Map(ex); }
        if (string.IsNullOrEmpty(token.Id)) throw new PaymentException(502, "paypal_bad_response", "PayPal did not return a vault token.");

        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.VaultTokenId == token.Id && m.OwnerUserName == user, ct);
        if (row is null)
        {
            row = new SavedPaymentMethod
            {
                OwnerUserName = user, VaultTokenId = token.Id,
                Brand = token.PaymentSource?.Card?.Brand?.Value, LastDigits = token.PaymentSource?.Card?.LastDigits, Expiry = token.PaymentSource?.Card?.Expiry,
            };
            _db.SavedPaymentMethods.Add(row);
            await _db.SaveChangesAsync(ct);
        }
        _logger.LogInformation("Saved card {PaymentMethodId}", row.PaymentMethodId);
        return ToView(row);
    }

    private static PaymentMethodView ToView(SavedPaymentMethod m) =>
        new(m.PaymentMethodId, m.Brand ?? "CARD", m.LastDigits ?? "", m.Expiry, $"{m.Brand ?? "Card"} ending in {m.LastDigits}", m.CreatedAt);

    public async Task<List<PaymentMethodView>> ListCards(string user, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(m => m.OwnerUserName == user).OrderBy(m => m.Id).ToListAsync(ct)).Select(ToView).ToList();

    public async Task DeleteCard(string user, string paymentMethodId, CancellationToken ct)
    {
        using var _ = await Turn($"user:{user}", ct);
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.PaymentMethodId == paymentMethodId && m.OwnerUserName == user, ct)
            ?? throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
        try
        {
            await _pp.DeletePaymentToken(row.VaultTokenId, ct);
        }
        catch (PayPalCallException ex) when (ex.PayPalStatus == 404) { /* already gone at PayPal */ }
        catch (PayPalCallException ex) { throw Map(ex); }
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ reconciliation
    public async Task<ReconciliationReport> Reconcile(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        from = from.ToUniversalTime(); to = to.ToUniversalTime();
        from = new DateTimeOffset(from.Year, from.Month, from.Day, from.Hour, from.Minute, from.Second, TimeSpan.Zero);
        to = new DateTimeOffset(to.Year, to.Month, to.Day, to.Hour, to.Minute, to.Second, TimeSpan.Zero);
        if (to <= from) throw new PaymentException(400, "bad_range", "'to' must be after 'from'.");

        const int MaxPages = 100;
        var windows = new List<ReconWindow>();
        var txns = new List<TransactionInformation>();
        var warnings = new List<string>();
        string? reportedThrough = null;
        var complete = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));

        try
        {
            // PayPal limits one search to 31 days: walk the range in windows.
            for (var start = from; start < to; start = start.AddDays(30))
            {
                var end = start.AddDays(30) < to ? start.AddDays(30) : to;
                int page = 1, read = 0; int? totalPages = null; var winComplete = true;
                while (true)
                {
                    SearchResponse res;
                    try { res = await _pp.SearchTransactions(Iso(start), Iso(end), page, deadline.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    { winComplete = false; warnings.Add("The 90 s deadline stopped the search."); break; }
                    read++;
                    totalPages = res.TotalPages ?? 1;
                    reportedThrough = res.LastRefreshedDatetime ?? reportedThrough;
                    txns.AddRange(res.TransactionDetails?.Select(d => d.TransactionInfo).Where(t => t is not null).Select(t => t!) ?? []);
                    if (page >= totalPages) break;
                    if (read >= MaxPages) { winComplete = false; warnings.Add($"Window {Iso(start)}..{Iso(end)} was cut at {MaxPages} pages."); break; }
                    page++;
                }
                windows.Add(new ReconWindow(Iso(start), Iso(end), read, totalPages, winComplete));
                if (!winComplete) { complete = false; if (deadline.IsCancellationRequested) break; }
            }
        }
        catch (PayPalCallException ex)
        {
            // never return a short list as if complete: surface the failure
            throw new PaymentException(ex.Unknown ? 504 : 502, "paypal_search_failed", $"PayPal transaction search failed after {txns.Count} transactions: {ex.Message}", ex);
        }

        // eShop side: ids PayPal-side records can be matched against.
        var payments = await _db.OrderPayments.ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.ToListAsync(ct);
        var idToOrder = new Dictionary<string, int>();
        foreach (var p in payments)
        {
            foreach (var id in new[] { p.AuthorizationId, p.CaptureId, p.PayPalOrderId })
                if (!string.IsNullOrEmpty(id)) idToOrder[id] = p.OrderId;
        }
        foreach (var r in refunds) idToOrder[r.PayPalRefundId] = r.OrderId;
        var invoiceToOrder = payments.ToDictionary(p => InvoiceId(p), p => p.OrderId);

        int? Match(TransactionInformation t)
        {
            foreach (var id in new[] { t.TransactionId, t.PaypalReferenceId })
                if (!string.IsNullOrEmpty(id) && idToOrder.TryGetValue(id, out var o)) return o;
            foreach (var s in new[] { t.InvoiceId, t.CustomField })
                if (!string.IsNullOrEmpty(s) && invoiceToOrder.TryGetValue(s, out var o)) return o;
            return null;
        }

        var matched = new List<ReconTxn>(); var paypalOnly = new List<ReconTxn>();
        var seenIds = new HashSet<string>();
        foreach (var t in txns.GroupBy(t => t.TransactionId ?? Guid.NewGuid().ToString()).Select(g => g.First()))
        {
            var oid = Match(t);
            var view = new ReconTxn(t.TransactionId, t.PaypalReferenceId, t.TransactionEventCode, t.TransactionInitiationDate, t.TransactionAmount?.Value, t.TransactionAmount?.CurrencyCode,
                t.FeeAmount?.Value, t.TransactionStatus, t.InvoiceId, t.CustomField, oid);
            if (t.TransactionId is not null) seenIds.Add(t.TransactionId);
            (oid is null ? paypalOnly : matched).Add(view);
        }

        // eShop records in range that PayPal's report does not list (captures and refunds are the money movements).
        var eshopOnly = new List<ReconEshopRecord>();
        foreach (var p in payments.Where(p => p.CaptureId is not null && p.CapturedAt is not null && p.CapturedAt >= from && p.CapturedAt <= to))
            if (!seenIds.Contains(p.CaptureId!)) eshopOnly.Add(new ReconEshopRecord(p.OrderId, "capture", p.CaptureId!, p.CapturedAmount ?? 0, p.CapturedAt!.Value));
        foreach (var r in refunds.Where(r => r.CreatedAt >= from && r.CreatedAt <= to))
            if (!seenIds.Contains(r.PayPalRefundId)) eshopOnly.Add(new ReconEshopRecord(r.OrderId, "refund", r.PayPalRefundId, r.Amount, r.CreatedAt));

        if (!complete) warnings.Add("The report is incomplete: eShop-only entries may be false positives.");
        return new ReconciliationReport(from, to, complete, windows, reportedThrough, txns.Count, matched, paypalOnly, eshopOnly, warnings);
    }

    private static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ error mapping
    private static PaymentException Map(PayPalCallException ex)
    {
        var detail = $"{ex.ErrorName} {ex.Issue}".Trim();
        if (ex.Unknown)
            return new PaymentException(504, "paypal_outcome_unknown", "PayPal did not give a usable answer; the operation may or may not have completed. Repeat the same request to settle it.", ex);
        return ex.PayPalStatus switch
        {
            401 or 403 => new PaymentException(502, "paypal_unavailable", "The payment provider is unavailable.", ex),
            429 => new PaymentException(503, "paypal_throttled", "The payment provider is temporarily unavailable.", ex),
            404 => new PaymentException(404, "paypal_not_found", $"PayPal could not find the resource ({detail}).", ex),
            409 => new PaymentException(409, "paypal_conflict", $"PayPal refused: {detail}. (PayPal debug id {ex.DebugId})", ex),
            400 or 422 => new PaymentException(ex.NameContains("DECLINE") || ex.NameContains("INSTRUMENT") ? 402 : 422, "paypal_rejected", $"PayPal rejected the request: {detail}. (PayPal debug id {ex.DebugId})", ex),
            _ => new PaymentException(502, "paypal_error", $"The payment provider failed ({ex.PayPalStatus}). (PayPal debug id {ex.DebugId})", ex),
        };
    }
}
