using System;
using System.Collections.Concurrent;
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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>
/// Orchestrates orders, payments, saved cards, fulfilment, cancel, refunds and reconciliation.
/// Repeat/race safety: callers of one key (an order, a shopper) take turns in this process, then
/// find (DB, then PayPal's own record) -> write (deterministic PayPalRequestId) -> find again after an unclear failure.
/// </summary>
public class PaymentService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Turns = new();
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxAuthAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _pp;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalGateway pp, ILogger<PaymentService> log)
    {
        _db = db;
        _pp = pp;
        _log = log;
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>Runs work on the call budget (not the caller's abort token: a hang-up must not cut a write PayPal may be carrying out).</summary>
    private async Task<T> Turn<T>(string key, Func<CancellationToken, Task<T>> work)
    {
        var sem = Turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        using var cts = new CancellationTokenSource(CallBudget);
        try
        {
            await sem.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new PaymentException(503, "busy", "The request timed out waiting for an earlier request on the same resource.");
        }
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new PaymentException(504, "timeout", "The payment request did not complete in time; repeat it to settle the outcome.");
        }
        finally
        {
            sem.Release();
        }
    }

    /// <summary>Stable per-payment base for every PayPalRequestId: bound to the row so a recycled order id can never replay another payment's request.</summary>
    private static string Kb(Payment p) => $"eshop-{p.OrderId}-{p.CreatedAt.UtcTicks:x}";

    private static string Sha(string s, int len = 24) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant()[..len];

    private static PaymentException Map(PayPalCallException ex, string what)
    {
        if (ex.OutcomeUnknown)
            return new PaymentException(502, "outcome_unknown", $"PayPal did not give a usable answer while {what}; the outcome is unknown - repeat the same request to settle it.", ex);
        if (ex.HttpStatus is 400 or 409 or 422)
        {
            var declined = (ex.Issues ?? "").Contains("DECLINED", StringComparison.OrdinalIgnoreCase);
            return new PaymentException(declined ? 402 : ex.HttpStatus == 400 ? 400 : 422, declined ? "payment_declined" : "paypal_rejected", ex.Describe(), ex);
        }
        if (ex.HttpStatus == 429) return new PaymentException(503, "paypal_throttled", "PayPal is throttling requests, try again shortly.", ex);
        return new PaymentException(502, "paypal_unavailable", $"PayPal could not be reached or refused the request while {what}.", ex);
    }

    private async Task<(Order Order, Payment Payment)> Load(int orderId, string? buyer, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        var pay = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (order is null || pay is null || (buyer is not null && !string.Equals(order.BuyerId, buyer, StringComparison.Ordinal)))
            throw new PaymentException(404, "order_not_found", "Order not found.");
        return (order, pay);
    }

    private OrderView ToView(Order order, Payment p)
    {
        var captured = p.CapturedAmount ?? 0m;
        var refunded = p.RefundedAmount;
        return new OrderView(order.Id, order.OrderDate, order.Total(), p.Currency,
            order.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            new PaymentView(p.State, p.Currency, p.Amount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
                p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, refunded,
                p.CaptureId is null ? 0m : Math.Max(0m, captured - refunded),
                p.Refunds.OrderBy(r => r.Id).Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.CreatedAt)).ToList()));
    }

    // ------------------------------------------------------------------ orders

    public Task<OrderView> CreateOrderAsync(string buyer, CreateOrderRequestDto req, string? key) =>
        Turn($"ok:{buyer}:{key}", async ct =>
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                var prior = await _db.Payments.FirstOrDefaultAsync(p => p.BuyerId == buyer && p.OrderKey == key, ct);
                if (prior is not null)
                {
                    var (o, p) = await Load(prior.OrderId, buyer, ct);
                    return ToView(o, p);
                }
            }
            if (req.Items is null || req.Items.Count == 0)
                throw new PaymentException(400, "invalid_order", "An order needs at least one item.");
            if (req.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
                throw new PaymentException(400, "invalid_order", "Quantities must be between 1 and 1000.");

            var wanted = req.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
            var catalog = await _db.CatalogItems.Where(c => wanted.Keys.Contains(c.Id)).ToListAsync(ct);
            var missing = wanted.Keys.Except(catalog.Select(c => c.Id)).ToList();
            if (missing.Count > 0)
                throw new PaymentException(400, "unknown_item", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

            var items = catalog.Select(c => new OrderItem(
                new CatalogItemOrdered(c.Id, c.Name.Length > 50 ? c.Name[..50] : c.Name, string.IsNullOrEmpty(c.PictureUri) ? "none" : c.PictureUri),
                c.Price, wanted[c.Id])).ToList();
            var s = req.ShipTo;
            var address = new Address(s?.Street ?? "n/a", s?.City ?? "n/a", s?.State ?? "n/a", s?.Country ?? "n/a", s?.ZipCode ?? "n/a");
            var order = new Order(buyer, address, items);
            var total = order.Total();
            if (total <= 0m) throw new PaymentException(400, "invalid_order", "The order total must be greater than zero.");

            await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
            _db.Orders.Add(order);
            await _db.SaveChangesAsync(ct);
            var pay = new Payment
            {
                OrderId = order.Id,
                BuyerId = buyer,
                OrderKey = string.IsNullOrWhiteSpace(key) ? null : key.Trim(),
                Currency = _pp.Currency,
                Amount = decimal.Round(total, 2, MidpointRounding.AwayFromZero),
                State = PaymentStates.AwaitingPayment,
            };
            _db.Payments.Add(pay);
            await _db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
            return ToView(order, pay);
        });

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyer, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyer).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var pays = await _db.Payments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        return orders.Where(o => pays.ContainsKey(o.Id)).Select(o => ToView(o, pays[o.Id])).ToList();
    }

    // ------------------------------------------------------------------ saved cards

    private static string Expiry(string? expiry, int? month, int? year)
    {
        if (!string.IsNullOrWhiteSpace(expiry))
        {
            var e = expiry.Trim();
            if (Regex.IsMatch(e, @"^\d{4}-(0[1-9]|1[0-2])$")) return e;
            var m = Regex.Match(e, @"^(0[1-9]|1[0-2])/(\d{2}|\d{4})$");
            if (m.Success) return $"{(m.Groups[2].Value.Length == 2 ? "20" + m.Groups[2].Value : m.Groups[2].Value)}-{m.Groups[1].Value}";
        }
        else if (month is >= 1 and <= 12 && year is not null)
        {
            return $"{(year < 100 ? 2000 + year : year):D4}-{month:D2}";
        }
        throw new PaymentException(400, "invalid_card", "The card expiry must be YYYY-MM (or expiryMonth and expiryYear).");
    }

    private static CardInput ToCard(string? name, string? number, string? expiry, int? m, int? y, string? cvc, AddressInput? billing)
    {
        var digits = Regex.Replace(number ?? "", @"[\s-]", "");
        if (!Regex.IsMatch(digits, @"^\d{13,19}$"))
            throw new PaymentException(400, "invalid_card", "The card number is not valid.");
        if (!Regex.IsMatch(cvc ?? "", @"^\d{3,4}$"))
            throw new PaymentException(400, "invalid_card", "The security code is not valid.");
        return new CardInput(string.IsNullOrWhiteSpace(name) ? null : name.Trim(), digits, Expiry(expiry, m, y), cvc!, billing);
    }

    private static PaymentMethodView ToView(SavedPaymentMethod s)
    {
        var brand = s.Brand.Replace('_', ' ');
        brand = brand.Length > 0 ? char.ToUpper(brand[0], CultureInfo.InvariantCulture) + brand[1..].ToLowerInvariant() : brand;
        return new PaymentMethodView(s.PayPalTokenId, s.Brand, s.Last4, s.Expiry, $"{brand} ending in {s.Last4}", s.CreatedAt);
    }

    public Task<PaymentMethodView> SaveCardAsync(string buyer, SavePaymentMethodRequestDto req, string? key) =>
        Turn($"v:{buyer}", async ct =>
        {
            var card = ToCard(req.Name, req.Number, req.Expiry, req.ExpiryMonth, req.ExpiryYear, req.SecurityCode, req.BillingAddress);
            var requestKey = "eshop-v-" + Sha($"{buyer}|{(string.IsNullOrWhiteSpace(key) ? Guid.NewGuid().ToString("N") : key)}");
            var existing = await _db.SavedPaymentMethods.Where(s => s.BuyerId == buyer && !s.Deleted).ToListAsync(ct);
            // A repeated key (double click, resend) for this shopper finds the card it already saved.
            var dup = existing.FirstOrDefault(s => s.Last4 == card.Number[^4..] && s.Expiry == card.Expiry);
            if (dup is not null && !string.IsNullOrWhiteSpace(key)) return ToView(dup);

            var customerId = existing.Select(s => s.PayPalCustomerId).FirstOrDefault(c => c is not null);
            VaultInfo v;
            try
            {
                v = await _pp.VaultCardAsync(buyer.Length > 64 ? buyer[..64] : buyer, customerId, card, requestKey, ct);
            }
            catch (PayPalCallException ex)
            {
                throw Map(ex, "saving the card");
            }
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PayPalTokenId == v.TokenId, ct);
            if (row is not null && row.BuyerId != buyer) throw new PaymentException(409, "conflict", "That payment method already belongs to another shopper.");
            if (row is null)
            {
                row = new SavedPaymentMethod { BuyerId = buyer, PayPalTokenId = v.TokenId };
                _db.SavedPaymentMethods.Add(row);
            }
            row.PayPalCustomerId = v.CustomerId;
            row.Brand = v.Brand;
            row.Last4 = v.Last4.Length > 4 ? v.Last4[^4..] : v.Last4;
            row.Expiry = v.Expiry;
            row.Deleted = false;
            await _db.SaveChangesAsync(ct);
            _log.LogInformation("Saved payment method {TokenId}", v.TokenId);
            return ToView(row);
        });

    public async Task<IReadOnlyList<PaymentMethodView>> ListCardsAsync(string buyer, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(s => s.BuyerId == buyer && !s.Deleted).OrderBy(s => s.Id).ToListAsync(ct)).Select(ToView).ToList();

    public Task<bool> DeleteCardAsync(string buyer, string paymentMethodId) =>
        Turn($"v:{buyer}", async ct =>
        {
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.BuyerId == buyer && s.PayPalTokenId == paymentMethodId && !s.Deleted, ct);
            if (row is null) throw new PaymentException(404, "payment_method_not_found", "Saved payment method not found.");
            try
            {
                await _pp.DeleteTokenAsync(row.PayPalTokenId, ct);
            }
            catch (PayPalCallException ex) when (ex.HttpStatus == 404)
            {
                // already gone at PayPal: that is the outcome we wanted
            }
            catch (PayPalCallException ex)
            {
                throw Map(ex, "removing the card");
            }
            row.Deleted = true;
            await _db.SaveChangesAsync(ct);
            return true;
        });

    // ------------------------------------------------------------------ pay (authorize)

    private static bool HasAuthorization(Payment p) =>
        p.AuthorizationId is not null && p.State != PaymentStates.AwaitingPayment && p.State != PaymentStates.Cancelled;

    public Task<OrderView> PayAsync(string buyer, int orderId, PayRequestDto req) =>
        Turn($"o:{orderId}", async ct =>
        {
            var (order, pay) = await Load(orderId, buyer, ct);
            if (HasAuthorization(pay)) return ToView(order, pay); // a repeat: the money is already held
            if (pay.State == PaymentStates.Cancelled) throw new PaymentException(409, "order_cancelled", "The order was cancelled.");

            var hasMethod = !string.IsNullOrWhiteSpace(req.PaymentMethodId);
            if (hasMethod == (req.Card is not null))
                throw new PaymentException(400, "invalid_request", "Provide either card details or paymentMethodId, not both and not neither.");

            SavedPaymentMethod? saved = null;
            CardInput? card = null;
            if (hasMethod)
            {
                saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.BuyerId == buyer && s.PayPalTokenId == req.PaymentMethodId && !s.Deleted, ct);
                if (saved is null) throw new PaymentException(404, "payment_method_not_found", "Saved payment method not found.");
            }
            else
            {
                var c = req.Card!;
                card = ToCard(c.Name, c.Number, c.Expiry, c.ExpiryMonth, c.ExpiryYear, c.SecurityCode, c.BillingAddress);
            }

            var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
            pay.Amount = total;
            var k = $"{Kb(pay)}-a{pay.AttemptNo}";
            AuthInfo auth;
            try
            {
                if (pay.PayPalOrderId is null)
                {
                    var (id, status) = await _pp.CreateOrderAsync(total, $"eshop-order-{orderId}", k + "-c", ct);
                    pay.PayPalOrderId = id;
                    pay.PayPalOrderStatus = status;
                    await _db.SaveChangesAsync(ct);
                }
                try
                {
                    auth = await _pp.AuthorizeAsync(pay.PayPalOrderId, card, saved?.PayPalTokenId, k + "-a", ct);
                }
                catch (PayPalCallException ex) when (ex.OutcomeUnknown || ex.HttpStatus is 409 or 422)
                {
                    // find again: did PayPal in fact authorize this order?
                    var held = await _pp.GetOrderAuthAsync(pay.PayPalOrderId, ct);
                    if (held.AuthorizationId is null || held.AuthorizationStatus is "DENIED" or "VOIDED") throw;
                    auth = held;
                }
            }
            catch (PayPalCallException ex)
            {
                if (ex.Rejected) await ForgetAttempt(pay, ct);
                throw Map(ex, "authorizing the payment");
            }

            if (auth.OrderStatus == "PAYER_ACTION_REQUIRED")
            {
                await ForgetAttempt(pay, ct);
                throw new PaymentException(409, "payer_action_required",
                    "PayPal requires the shopper to approve this payment in a browser (PAYER_ACTION_REQUIRED). This API supports direct card payments only.");
            }
            if (auth.AuthorizationId is null || auth.AuthorizationStatus is "DENIED")
            {
                await ForgetAttempt(pay, ct);
                throw new PaymentException(402, "payment_declined", "The card was not authorized by PayPal.");
            }

            pay.AuthorizationId = auth.AuthorizationId;
            pay.AuthorizationStatus = auth.AuthorizationStatus;
            pay.AuthorizedAt = auth.CreatedAt ?? DateTimeOffset.UtcNow;
            pay.AuthorizationExpiresAt = auth.ExpiresAt;
            pay.PayPalOrderStatus = auth.OrderStatus ?? pay.PayPalOrderStatus;
            pay.SavedPaymentMethodId = saved?.Id;
            pay.State = PaymentStates.Authorized;
            await _db.SaveChangesAsync(ct);
            _log.LogInformation("Order {OrderId} authorized: paypal order {PayPalOrderId}, authorization {AuthId}", orderId, pay.PayPalOrderId, pay.AuthorizationId);
            return ToView(order, pay);
        });

    private async Task ForgetAttempt(Payment pay, CancellationToken ct)
    {
        pay.AttemptNo++;
        pay.PayPalOrderId = null;
        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ fulfil (capture)

    private static bool LooksExpired(PayPalCallException ex) =>
        $"{ex.ErrorName} {ex.Issues} {ex.Message}".Contains("EXPIRED", StringComparison.OrdinalIgnoreCase);

    public Task<OrderView> FulfilAsync(int orderId) =>
        Turn($"o:{orderId}", async ct =>
        {
            var (order, pay) = await Load(orderId, null, ct);
            if (pay.CaptureId is not null && pay.State is PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded)
                return ToView(order, pay); // a repeat: already taken
            if (pay.State != PaymentStates.Authorized || pay.AuthorizationId is null)
                throw new PaymentException(409, "not_authorized", $"Order {orderId} has no payment authorization to capture (state {pay.State}).");

            var amount = pay.Amount;
            try
            {
                var (status, created, expires) = await _pp.GetAuthorizationAsync(pay.AuthorizationId, ct);
                if (status is "CAPTURED" or "PARTIALLY_CAPTURED" && pay.PayPalOrderId is not null)
                {
                    var landed = await _pp.FindCaptureAsync(pay.PayPalOrderId, ct);
                    if (landed is not null) return await StoreCapture(order, pay, landed, ct);
                }
                if (status == "VOIDED")
                    throw new PaymentException(409, "authorization_voided", $"The authorization for order {orderId} was voided at PayPal and cannot be captured.");

                var now = DateTimeOffset.UtcNow;
                var createdAt = created ?? pay.AuthorizedAt ?? now;
                var stale = expires is not null && expires <= now;
                if (stale) await Renew(pay, createdAt, expires, "has expired", ct);

                CaptureInfo cap;
                try
                {
                    cap = await Capture(pay, amount, ct);
                }
                catch (PayPalCallException ex) when (ex.Rejected && !stale && (LooksExpired(ex) || now - createdAt >= HonorPeriod))
                {
                    _log.LogWarning("Capture of authorization {AuthId} rejected ({Issues}); renewing it", pay.AuthorizationId, ex.Issues);
                    await Renew(pay, createdAt, expires, "was rejected as stale: " + ex.Describe(), ct);
                    cap = await Capture(pay, amount, ct);
                }
                return await StoreCapture(order, pay, cap, ct);
            }
            catch (PayPalCallException ex)
            {
                throw Map(ex, "capturing the payment");
            }
        });

    private async Task<CaptureInfo> Capture(Payment pay, decimal amount, CancellationToken ct)
    {
        try
        {
            return await _pp.CaptureAsync(pay.AuthorizationId!, amount, $"{Kb(pay)}-cap-{pay.AuthorizationId}", ct);
        }
        catch (PayPalCallException ex) when (ex.OutcomeUnknown || ex.HttpStatus is 409 or 422)
        {
            var landed = pay.PayPalOrderId is null ? null : await _pp.FindCaptureAsync(pay.PayPalOrderId, ct);
            if (landed is null) throw;
            return landed;
        }
    }

    private async Task Renew(Payment pay, DateTimeOffset createdAt, DateTimeOffset? expires, string why, CancellationToken ct)
    {
        var age = DateTimeOffset.UtcNow - createdAt;
        string Operator(string reason) =>
            $"The authorization {pay.AuthorizationId} for order {pay.OrderId} (authorized {createdAt:u}, expires {(expires?.ToString("u") ?? "unknown")}) {why} and cannot be renewed: {reason} " +
            "It can no longer be captured. Cancel this order and ask the shopper to place and pay for a new one.";
        if (age >= MaxAuthAge)
            throw new PaymentException(409, "authorization_expired", Operator($"it is {(int)age.TotalDays} days old and PayPal only allows renewing within 29 days of the original authorization."));
        try
        {
            var n = pay.ReauthCount + 1;
            var re = await _pp.ReauthorizeAsync(pay.AuthorizationId!, pay.Amount, $"{Kb(pay)}-reauth-{n}", ct);
            pay.AuthorizationId = re.AuthorizationId ?? pay.AuthorizationId;
            pay.AuthorizationStatus = re.AuthorizationStatus;
            pay.AuthorizationExpiresAt = re.ExpiresAt ?? pay.AuthorizationExpiresAt;
            pay.AuthorizedAt = re.CreatedAt ?? pay.AuthorizedAt;
            pay.ReauthCount = n;
            await _db.SaveChangesAsync(ct);
            _log.LogWarning("Order {OrderId}: authorization renewed (reauthorization {N}), new id {AuthId}", pay.OrderId, n, pay.AuthorizationId);
        }
        catch (PayPalCallException ex) when (!ex.OutcomeUnknown)
        {
            throw new PaymentException(409, "authorization_not_renewable", Operator("PayPal refused the renewal. " + ex.Describe()), ex);
        }
    }

    private async Task<OrderView> StoreCapture(Order order, Payment pay, CaptureInfo cap, CancellationToken ct)
    {
        if (cap.Status is "DECLINED" or "FAILED")
            throw new PaymentException(402, "capture_declined", $"PayPal did not capture the payment (status {cap.Status}).");
        pay.CaptureId = cap.Id;
        pay.CaptureStatus = cap.Status;
        pay.CapturedAmount = cap.Gross ?? pay.Amount;
        pay.PayPalFee = cap.Fee;
        pay.NetAmount = cap.Net;
        pay.CapturedAt = DateTimeOffset.UtcNow;
        pay.AuthorizationStatus = "CAPTURED";
        pay.State = PaymentStates.Captured;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} captured: capture {CaptureId} status {Status}", pay.OrderId, pay.CaptureId, pay.CaptureStatus);
        return ToView(order, pay);
    }

    // ------------------------------------------------------------------ cancel (void)

    public Task<OrderView> CancelAsync(int orderId) =>
        Turn($"o:{orderId}", async ct =>
        {
            var (order, pay) = await Load(orderId, null, ct);
            if (pay.State == PaymentStates.Cancelled) return ToView(order, pay);
            if (pay.State is PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded)
                throw new PaymentException(409, "already_fulfilled", "The order is already fulfilled; use a refund instead.");
            if (pay.State == PaymentStates.Authorized && pay.AuthorizationId is not null)
            {
                try
                {
                    await _pp.VoidAsync(pay.AuthorizationId, $"{Kb(pay)}-void-{pay.AuthorizationId}", ct);
                }
                catch (PayPalCallException ex)
                {
                    // find: was it voided (by this or an earlier request)?
                    string? status = null;
                    try { status = (await _pp.GetAuthorizationAsync(pay.AuthorizationId, ct)).Status; } catch (PayPalCallException) { }
                    if (status != "VOIDED") throw Map(ex, "releasing the held funds");
                }
                pay.VoidStatus = "VOIDED";
                pay.AuthorizationStatus = "VOIDED";
            }
            pay.State = PaymentStates.Cancelled;
            await _db.SaveChangesAsync(ct);
            return ToView(order, pay);
        });

    // ------------------------------------------------------------------ refunds

    public Task<RefundResult> RefundAsync(string buyer, int orderId, RefundRequestDto req) =>
        Turn($"o:{orderId}", async ct =>
        {
            var callerKey = req.IdempotencyKey?.Trim();
            if (string.IsNullOrEmpty(callerKey) || callerKey.Length > 128)
                throw new PaymentException(400, "idempotency_key_required", "An idempotency key (header Idempotency-Key or body idempotencyKey, up to 128 characters) is required.");
            var (_, pay) = await Load(orderId, buyer, ct);

            var prior = pay.Refunds.FirstOrDefault(r => r.CallerKey == callerKey);
            if (prior is not null) return Result(pay, prior, true);

            if (pay.CaptureId is null || pay.State is not (PaymentStates.Captured or PaymentStates.PartiallyRefunded))
                throw new PaymentException(409, "not_refundable", pay.State == PaymentStates.Refunded
                    ? "The order has already been fully refunded."
                    : "Only a fulfilled (captured) order can be refunded.");
            var captured = pay.CapturedAmount ?? pay.Amount;
            var remaining = captured - pay.RefundedAmount;
            var amount = req.Amount is null ? remaining : decimal.Round(req.Amount.Value, 2, MidpointRounding.AwayFromZero);
            if (amount <= 0m) throw new PaymentException(400, "invalid_amount", "The refund amount must be greater than zero.");
            if (amount > remaining)
                throw new PaymentException(422, "refund_exceeds_capture", $"The refund of {amount:F2} exceeds the refundable balance of {remaining:F2} ({captured:F2} captured).");

            var customId = $"{Kb(pay)}-rf-{Sha(callerKey)}";
            RefundInfo info;
            try
            {
                try
                {
                    info = await _pp.RefundAsync(pay.CaptureId, amount, customId, customId, ct);
                }
                catch (PayPalCallException ex) when (ex.OutcomeUnknown || ex.HttpStatus is 409)
                {
                    var landed = pay.PayPalOrderId is null ? null : await _pp.FindRefundAsync(pay.PayPalOrderId, customId, ct);
                    if (landed is null) throw;
                    info = landed;
                }
            }
            catch (PayPalCallException ex)
            {
                throw Map(ex, "refunding the payment");
            }
            if (string.IsNullOrEmpty(info.Id)) throw new PaymentException(502, "paypal_unavailable", "PayPal returned no refund id.");
            var row = new PaymentRefund
            {
                PaymentId = pay.Id,
                CallerKey = callerKey,
                PayPalRequestId = customId,
                PayPalRefundId = info.Id,
                Status = info.Status ?? "PENDING",
                Amount = info.Amount ?? amount,
            };
            pay.Refunds.Add(row);
            pay.State = captured - pay.RefundedAmount <= 0m ? PaymentStates.Refunded : PaymentStates.PartiallyRefunded;
            await _db.SaveChangesAsync(ct);
            _log.LogInformation("Order {OrderId} refunded {Amount}: refund {RefundId}", orderId, row.Amount, row.PayPalRefundId);
            return Result(pay, row, false);
        });

    private static RefundResult Result(Payment pay, PaymentRefund r, bool replayed) =>
        new(r.PayPalRefundId, r.Status, r.Amount, Math.Max(0m, (pay.CapturedAmount ?? pay.Amount) - pay.RefundedAmount), pay.State, replayed);

    // ------------------------------------------------------------------ reconciliation

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken requestAborted)
    {
        if (to <= from) throw new PaymentException(400, "invalid_range", "'to' must be after 'from'.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(120));
        var ct = cts.Token;
        const int MaxPages = 400;

        var rows = new List<TxnRow>();
        var errors = new List<string>();
        int windows = 0, pages = 0;
        bool complete = true, capped = false;
        string? refreshed = null;
        var cursor = from;
        try
        {
            while (cursor < to && !capped)
            {
                var end = cursor.AddDays(30) < to ? cursor.AddDays(30) : to;
                windows++;
                int page = 1, total = 1;
                while (page <= total)
                {
                    if (pages >= MaxPages)
                    {
                        complete = false;
                        capped = true;
                        errors.Add($"Stopped after {MaxPages} pages.");
                        break;
                    }
                    TxnPage p;
                    try
                    {
                        p = await _pp.SearchAsync(cursor, end, page, ct);
                    }
                    catch (PayPalCallException ex)
                    {
                        complete = false;
                        errors.Add($"Window {cursor:u}..{end:u} page {page}: {ex.Describe()}");
                        break;
                    }
                    pages++;
                    rows.AddRange(p.Rows);
                    total = Math.Max(total, p.TotalPages);
                    refreshed = p.LastRefreshed ?? refreshed;
                    page++;
                }
                cursor = end;
            }
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            complete = false;
            errors.Add("Stopped at the 120 second ceiling.");
        }
        if (!complete && pages == 0 && errors.Count > 0)
            throw new PaymentException(502, "paypal_unavailable", errors[0]);

        var payments = await _db.Payments.Include(p => p.Refunds).AsNoTracking().ToListAsync(requestAborted);
        var byId = new Dictionary<string, (Payment P, string Kind)>(StringComparer.Ordinal);
        foreach (var p in payments)
        {
            if (p.AuthorizationId is not null) byId[p.AuthorizationId] = (p, "authorization");
            if (p.CaptureId is not null) byId[p.CaptureId] = (p, "capture");
            foreach (var r in p.Refunds) byId[r.PayPalRefundId] = (p, "refund");
        }

        var matched = new List<ReconRow>();
        var paypalOnly = new List<ReconRow>();
        var mismatched = new List<ReconRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in rows)
        {
            (Payment P, string Kind) hit = default;
            var found = (t.TransactionId is not null && byId.TryGetValue(t.TransactionId, out hit))
                        || (t.ReferenceId is not null && byId.TryGetValue(t.ReferenceId, out hit));
            if (!found)
            {
                paypalOnly.Add(new ReconRow("paypal-only", t.TransactionId, t.EventCode, t.Status, t.Amount, t.Currency, t.Date, null,
                    "PayPal has this transaction; no eShop order references it."));
                continue;
            }
            if (t.TransactionId is not null) seen.Add(t.TransactionId);
            if (t.ReferenceId is not null) seen.Add(t.ReferenceId);
            var expected = hit.Kind switch
            {
                "capture" => hit.P.CapturedAmount,
                "authorization" => hit.P.Amount,
                "refund" => hit.P.Refunds.FirstOrDefault(r => r.PayPalRefundId == t.TransactionId || r.PayPalRefundId == t.ReferenceId)?.Amount,
                _ => (decimal?)null,
            };
            var amt = t.Amount is null ? (decimal?)null : Math.Abs(t.Amount.Value);
            if (expected is not null && amt is not null && (amt != Math.Abs(expected.Value) || (t.Currency is not null && t.Currency != hit.P.Currency)))
                mismatched.Add(new ReconRow("mismatch", t.TransactionId, t.EventCode, t.Status, t.Amount, t.Currency, t.Date, hit.P.OrderId,
                    $"PayPal {t.Amount:F2} {t.Currency} vs eShop {expected:F2} {hit.P.Currency} ({hit.Kind})."));
            else
                matched.Add(new ReconRow("matched", t.TransactionId, t.EventCode, t.Status, t.Amount, t.Currency, t.Date, hit.P.OrderId, hit.Kind));
        }

        var eshopOnly = new List<ReconRow>();
        if (complete)
        {
            bool In(DateTimeOffset? d) => d is not null && d >= from && d <= to;
            foreach (var p in payments)
            {
                if (p.CaptureId is not null && In(p.CapturedAt) && !seen.Contains(p.CaptureId))
                    eshopOnly.Add(new ReconRow("eshop-only", p.CaptureId, "capture", p.CaptureStatus, p.CapturedAmount, p.Currency, p.CapturedAt, p.OrderId,
                        "eShop recorded this capture; PayPal's transaction search does not list it (reporting may lag live activity)."));
                foreach (var r in p.Refunds.Where(r => In(r.CreatedAt) && !seen.Contains(r.PayPalRefundId)))
                    eshopOnly.Add(new ReconRow("eshop-only", r.PayPalRefundId, "refund", r.Status, r.Amount, p.Currency, r.CreatedAt, p.OrderId,
                        "eShop recorded this refund; PayPal's transaction search does not list it (reporting may lag live activity)."));
            }
        }
        return new ReconciliationReport(from, to, complete, windows, pages, rows.Count, matched.Count, refreshed, errors, matched, paypalOnly, eshopOnly, mismatched);
    }
}
