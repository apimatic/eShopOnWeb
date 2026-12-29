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

/// <summary>Order payment lifecycle: place, authorize, capture (fulfil), void (cancel), refund, report.</summary>
public sealed class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly Regex ExpiryPattern = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);
    private static readonly Regex DigitsPattern = new(@"^\d{12,19}$", RegexOptions.Compiled);
    private static readonly Regex CvvPattern = new(@"^\d{3,4}$", RegexOptions.Compiled);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly Turns _turns;
    private readonly IUriComposer _uri;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalGateway paypal, Turns turns, IUriComposer uri, ILogger<PaymentService> log)
    {
        _db = db; _paypal = paypal; _turns = turns; _uri = uri; _log = log;
    }

    private static string OrderKey(int orderId) => "order:" + orderId;

    // PayPal rejects a reused invoice id, so each payment attempt carries its own: ESHOP-{orderId}-{attempt}.
    private static string InvoiceId(OrderPayment p) => $"ESHOP-{p.OrderId}-{p.AttemptId[..8]}";

    // ================================================================= orders

    public async Task<OrderView> PlaceOrderAsync(string buyer, PlaceOrderRequest request, CancellationToken ct)
    {
        if (request.Items is null || request.Items.Count == 0)
            throw PaymentException.Invalid("An order needs at least one item.");
        var wanted = request.Items.GroupBy(i => i.CatalogItemId).Select(g => (Id: g.Key, Qty: g.Sum(i => i.Quantity))).ToList();
        if (wanted.Any(w => w.Qty < 1 || w.Qty > 1000))
            throw PaymentException.Invalid("Quantities must be between 1 and 1000.");

        var ids = wanted.Select(w => w.Id).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw PaymentException.Invalid("Unknown catalog item id(s): " + string.Join(", ", missing));

        var items = wanted.Select(w =>
        {
            var c = catalog.First(x => x.Id == w.Id);
            var pic = string.IsNullOrEmpty(c.PictureUri) ? "none" : _uri.ComposePicUri(c.PictureUri);
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, pic), c.Price, w.Qty);
        }).ToList();

        var a = request.ShipToAddress;
        var address = new Address(Or(a?.Street), Or(a?.City), a?.State ?? string.Empty, Or(a?.Country), Or(a?.ZipCode));
        var order = new Order(buyer, address, items);
        var total = Math.Round(order.Total(), 2);
        if (total <= 0)
            throw PaymentException.Unprocessable("zero_total", "The order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _db.OrderPayments.Add(new OrderPayment
        {
            OrderId = order.Id, BuyerId = buyer, Currency = _paypal.Currency, Amount = total, Status = PaymentStatus.AwaitingPayment,
        });
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} placed, total {Total} {Currency}", order.Id, total, _paypal.Currency);
        return await ViewAsync(order.Id, ct);

        static string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "N/A" : v.Trim();
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyer, CancellationToken ct)
    {
        var ids = await _db.OrderPayments.AsNoTracking().Where(p => p.BuyerId == buyer).Select(p => p.OrderId).ToListAsync(ct);
        var views = new List<OrderView>();
        foreach (var id in ids.OrderByDescending(i => i)) views.Add(await ViewAsync(id, ct));
        return views;
    }

    private async Task<OrderView> ViewAsync(int orderId, CancellationToken ct)
    {
        var order = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).FirstAsync(o => o.Id == orderId, ct);
        var p = await _db.OrderPayments.AsNoTracking().Include(x => x.Refunds).FirstAsync(x => x.OrderId == orderId, ct);
        return new OrderView(order.Id, order.OrderDate, p.Amount, p.Currency,
            order.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            ToView(p));
    }

    private static bool Counts(PaymentRefund r) => r.Status.ToUpperInvariant() is not ("FAILED" or "CANCELLED");
    private static decimal RefundedSum(OrderPayment p) => p.Refunds.Where(Counts).Sum(r => r.Amount);

    private static PaymentView ToView(OrderPayment p)
    {
        var refunded = RefundedSum(p);
        var refundable = p.CapturedAmount.HasValue ? Math.Max(0, p.CapturedAmount.Value - refunded) : 0;
        return new PaymentView(p.Status, p.Currency, p.Amount, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, refunded, refundable,
            p.Refunds.Where(Counts).OrderBy(r => r.Id).Select(r => ToView(p, r)).ToList(),
            p.CardBrand, p.CardLastDigits, p.SavedPaymentMethodId, p.LastError);
    }

    private static RefundView ToView(OrderPayment p, PaymentRefund r)
        => new(r.OrderId, r.PayPalRefundId, r.Status, r.Amount, p.Currency, r.CallerKey, r.CreatedAt);

    private async Task<OrderPayment> LoadAsync(int orderId, string? buyer, CancellationToken ct)
    {
        var p = await _db.OrderPayments.Include(x => x.Refunds).FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
        // another shopper's order is indistinguishable from a missing one
        if (p is null || (buyer is not null && p.BuyerId != buyer)) throw PaymentException.NotFound("Order");
        return p;
    }

    private Task SaveAsync(OrderPayment p, CancellationToken ct)
    {
        p.UpdatedAt = DateTimeOffset.UtcNow;
        return _db.SaveChangesAsync(ct);
    }

    // ================================================================= pay (authorize)

    public Task<OrderView> PayAsync(string buyer, int orderId, PayRequest request, CancellationToken requestAborted)
    {
        var hasCard = request.Card is not null;
        var hasSaved = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
        if (hasCard == hasSaved)
            throw PaymentException.Invalid("Provide either card details or paymentMethodId, not both and not neither.");
        var card = hasCard ? ValidateCard(request.Card!) : null;

        return _turns.TakeAsync(OrderKey(orderId), async () =>
        {
            using var budget = _paypal.Budget(requestAborted, write: true);
            var ct = budget.Token;
            var p = await LoadAsync(orderId, buyer, ct);

            switch (p.Status)
            {
                case PaymentStatus.Authorized:
                    return await ViewAsync(orderId, ct);   // a repeat: the order is already authorized
                case PaymentStatus.Authorizing:
                    if (await TrySettleAuthorizingAsync(p, ct)) return await ViewAsync(orderId, ct);
                    break;
                case PaymentStatus.AwaitingPayment:
                case PaymentStatus.AuthorizationFailed:
                    break;
                default:
                    throw PaymentException.Conflict("order_not_payable", $"The order is {p.Status} and cannot be paid.");
            }

            SavedPaymentMethod? saved = null;
            if (hasSaved)
            {
                saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
                    m => m.Id == request.PaymentMethodId && m.BuyerId == buyer && !m.Deleted, ct)
                    ?? throw PaymentException.NotFound("Saved payment method");
            }

            if (p.Status == PaymentStatus.AuthorizationFailed || p.PayPalOrderId is not null)
            {
                p.AttemptId = Guid.NewGuid().ToString("N");   // a fresh attempt: fresh PayPal idempotency keys
                p.PayPalOrderId = null;
            }
            p.Status = PaymentStatus.Authorizing;
            p.LastError = null;
            await SaveAsync(p, ct);

            try
            {
                if (p.PayPalOrderId is null)
                {
                    p.PayPalOrderId = await _paypal.CreateOrderAsync(p.Amount, InvoiceId(p), orderId.ToString(CultureInfo.InvariantCulture),
                        PayPalGateway.Hash("co-", p.AttemptId), ct);
                    await SaveAsync(p, ct);
                }
                var outcome = await _paypal.AuthorizeAsync(p.PayPalOrderId, PayPalGateway.Hash("au-", p.AttemptId), card, saved?.Id, ct);

                if (outcome.ChallengeRequired)
                {
                    await FailAuthorizationAsync(p, "PayPal asked for payer approval (3-D Secure/redirect), which this integration does not support.", ct);
                    throw PaymentException.Conflict("payer_action_required",
                        "PayPal requires the shopper to approve this card payment in a browser; that flow is not supported.");
                }
                var auth = outcome.Authorization;
                if (auth is null || auth.Status != "CREATED")
                {
                    await FailAuthorizationAsync(p, $"Authorization not granted (status {auth?.Status ?? "none"}).", ct);
                    throw PaymentException.Unprocessable("authorization_not_granted", $"PayPal did not grant the authorization (status {auth?.Status ?? "none"}).");
                }
                if (auth.Amount != p.Amount)
                {
                    // never keep a hold that differs from the order total
                    try { await _paypal.VoidAsync(auth.Id, PayPalGateway.Hash("vd-", auth.Id), ct); } catch (PaymentException) { }
                    await FailAuthorizationAsync(p, "Authorized amount differed from the order total; hold released.", ct);
                    throw PaymentException.Unprocessable("amount_mismatch", "PayPal authorized a different amount than the order total; the hold was released.");
                }
                Adopt(p, auth);
                p.CardBrand = outcome.Brand ?? saved?.Brand;
                p.CardLastDigits = outcome.LastDigits ?? saved?.LastDigits;
                p.SavedPaymentMethodId = saved?.Id;
                await SaveAsync(p, ct);
                _log.LogInformation("Order {OrderId} authorized (authorization {AuthorizationId})", orderId, auth.Id);
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown)
            {
                // the write may have landed: the read decides
                try
                {
                    if (p.PayPalOrderId is not null && await TrySettleAuthorizingAsync(p, ct)) return await ViewAsync(orderId, ct);
                }
                catch (PaymentException) { }
                throw new PaymentException(502, "outcome_unknown",
                    "The outcome of the authorization is unknown. Repeat the request: it re-checks with PayPal before doing anything.", ex.DebugId);
            }
            catch (PaymentException) when (p.Status == PaymentStatus.Authorizing)
            {
                await FailAuthorizationAsync(p, "PayPal declined the authorization.", ct);
                throw;
            }
            return await ViewAsync(orderId, ct);
        }, requestAborted);
    }

    private async Task<bool> TrySettleAuthorizingAsync(OrderPayment p, CancellationToken ct)
    {
        if (p.PayPalOrderId is null) return false;
        var auth = await _paypal.FindOrderAuthorizationAsync(p.PayPalOrderId, ct);
        if (auth is null || auth.Status != "CREATED" || auth.Amount != p.Amount) return false;
        Adopt(p, auth);
        await SaveAsync(p, ct);
        return true;
    }

    private static void Adopt(OrderPayment p, AuthorizationInfo auth)
    {
        p.Status = PaymentStatus.Authorized;
        p.AuthorizationId = auth.Id;
        p.AuthorizationStatus = auth.Status;
        p.AuthorizedAt = auth.Created ?? DateTimeOffset.UtcNow;
        p.AuthorizationExpiresAt = auth.Expires;
    }

    private async Task FailAuthorizationAsync(OrderPayment p, string reason, CancellationToken ct)
    {
        p.Status = PaymentStatus.AuthorizationFailed;
        p.LastError = Trim(reason);
        await SaveAsync(p, ct);
    }

    private static string Trim(string s) => s.Length <= 450 ? s : s[..450];

    // ================================================================= fulfil (capture)

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken requestAborted) =>
        _turns.TakeAsync(OrderKey(orderId), async () =>
        {
            using var budget = _paypal.Budget(requestAborted, write: true, TimeSpan.FromSeconds(90));
            var ct = budget.Token;
            var p = await LoadAsync(orderId, null, ct);

            if (p.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
                return await ViewAsync(orderId, ct);   // a repeat: already captured
            if (p.Status is not (PaymentStatus.Authorized or PaymentStatus.Capturing) || p.AuthorizationId is null)
                throw PaymentException.Conflict("order_not_fulfillable", $"The order is {p.Status}; only an authorized order can be fulfilled.");

            var live = await _paypal.GetAuthorizationAsync(p.AuthorizationId, ct);
            if (live.Status is "CAPTURED" or "PARTIALLY_CAPTURED" && p.PayPalOrderId is not null)
            {
                var existing = await _paypal.FindOrderCaptureAsync(p.PayPalOrderId, ct);
                if (existing is not null) { await AdoptCaptureAsync(p, existing, ct); return await ViewAsync(orderId, ct); }
            }
            if (live.Status is "VOIDED" or "DENIED")
                throw PaymentException.Conflict("authorization_unusable", $"PayPal reports the authorization for order {orderId} as {live.Status}; the shopper must pay again.");

            await EnsureFreshAuthorizationAsync(p, live, ct);

            p.Status = PaymentStatus.Capturing;
            await SaveAsync(p, ct);
            try
            {
                var cap = await _paypal.CaptureAsync(p.AuthorizationId, p.Amount, InvoiceId(p),
                    PayPalGateway.Hash("cp-", $"{orderId}:{p.AttemptId}"), ct);
                if (cap.Status is "DECLINED" or "FAILED")
                {
                    p.Status = PaymentStatus.Authorized;
                    p.LastError = $"Capture {cap.Status}";
                    await SaveAsync(p, ct);
                    throw PaymentException.Unprocessable("capture_failed", $"PayPal reported the capture as {cap.Status}.");
                }
                await AdoptCaptureAsync(p, cap, ct);
                _log.LogInformation("Order {OrderId} captured (capture {CaptureId}, status {Status})", orderId, cap.Id, cap.Status);
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown)
            {
                try
                {
                    var a = await _paypal.GetAuthorizationAsync(p.AuthorizationId, ct);
                    if (a.Status is "CAPTURED" or "PARTIALLY_CAPTURED" && p.PayPalOrderId is not null)
                    {
                        var existing = await _paypal.FindOrderCaptureAsync(p.PayPalOrderId, ct);
                        if (existing is not null) { await AdoptCaptureAsync(p, existing, ct); return await ViewAsync(orderId, ct); }
                    }
                }
                catch (PaymentException) { }
                throw new PaymentException(502, "outcome_unknown",
                    "The outcome of the capture is unknown. Repeat the request: it re-checks with PayPal before doing anything.", ex.DebugId);
            }
            catch (PaymentException ex) when (p.Status == PaymentStatus.Capturing)
            {
                p.Status = PaymentStatus.Authorized;
                p.LastError = Trim(ex.Message);
                await SaveAsync(p, ct);
                throw;
            }
            return await ViewAsync(orderId, ct);
        }, requestAborted);

    /// <summary>Renews an authorization whose honor period has lapsed; says plainly when it cannot be renewed.</summary>
    private async Task EnsureFreshAuthorizationAsync(OrderPayment p, AuthorizationInfo live, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (live.Expires is { } exp && exp <= now)
            throw PaymentException.Conflict("authorization_expired",
                $"Order {p.OrderId}: the PayPal authorization {p.AuthorizationId} expired on {exp:u} and can no longer be renewed. " +
                "Cancel this order and ask the shopper to place and pay a new one.");

        var honorEnd = (live.Updated ?? live.Created ?? p.AuthorizedAt ?? now) + HonorPeriod;
        if (now < honorEnd) return;

        p.ReauthorizationCount++;
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(p.AuthorizationId!, p.Amount,
                PayPalGateway.Hash("ra-", $"{p.AuthorizationId}:{p.ReauthorizationCount}"), ct);
            p.AuthorizationStatus = renewed.Status;
            p.AuthorizationExpiresAt = renewed.Expires ?? p.AuthorizationExpiresAt;
            p.AuthorizedAt = DateTimeOffset.UtcNow;
            await SaveAsync(p, ct);
            _log.LogWarning("Order {OrderId}: stale authorization {AuthorizationId} renewed before capture", p.OrderId, p.AuthorizationId);
        }
        catch (PaymentException ex) when (ex.StatusCode is 404 or 409 or 422)
        {
            throw PaymentException.Conflict("authorization_not_renewable",
                $"Order {p.OrderId}: the PayPal authorization {p.AuthorizationId} (granted {live.Created:u}) has passed its honor period and PayPal refused to renew it ({ex.Code}). " +
                "Cancel this order and ask the shopper to place and pay a new one." + (ex.DebugId is null ? "" : $" PayPal debug id: {ex.DebugId}."));
        }
    }

    private async Task AdoptCaptureAsync(OrderPayment p, CaptureInfo cap, CancellationToken ct)
    {
        p.Status = PaymentStatus.Captured;
        p.CaptureId = cap.Id;
        p.CaptureStatus = cap.Status;
        p.CapturedAmount = cap.Amount ?? p.Amount;
        p.PayPalFee = cap.Fee;
        p.NetAmount = cap.Net;
        p.CapturedAt = DateTimeOffset.UtcNow;
        p.AuthorizationStatus = "CAPTURED";
        p.LastError = null;
        await SaveAsync(p, ct);
    }

    // ================================================================= cancel (void)

    public Task<OrderView> CancelAsync(int orderId, CancellationToken requestAborted) =>
        _turns.TakeAsync(OrderKey(orderId), async () =>
        {
            using var budget = _paypal.Budget(requestAborted, write: true);
            var ct = budget.Token;
            var p = await LoadAsync(orderId, null, ct);

            switch (p.Status)
            {
                case PaymentStatus.Voided:
                    return await ViewAsync(orderId, ct);   // a repeat
                case PaymentStatus.AwaitingPayment:
                case PaymentStatus.AuthorizationFailed:
                    p.Status = PaymentStatus.Voided;   // nothing is held
                    await SaveAsync(p, ct);
                    return await ViewAsync(orderId, ct);
                case PaymentStatus.Authorized:
                case PaymentStatus.Voiding:
                    break;
                default:
                    throw PaymentException.Conflict("order_not_cancellable",
                        $"The order is {p.Status}; cancel only works before fulfilment. Use refunds after fulfilment.");
            }

            var live = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, ct);
            if (live.Status == "VOIDED") { await MarkVoidedAsync(p, ct); return await ViewAsync(orderId, ct); }
            if (live.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                throw PaymentException.Conflict("order_already_captured", "The money has already been taken; use refunds instead.");

            p.Status = PaymentStatus.Voiding;
            await SaveAsync(p, ct);
            try
            {
                await _paypal.VoidAsync(p.AuthorizationId!, PayPalGateway.Hash("vd-", $"{orderId}:{p.AttemptId}"), ct);
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown)
            {
                // fall through to the confirming read below
            }
            catch (PaymentException)
            {
                p.Status = PaymentStatus.Authorized;
                await SaveAsync(p, ct);
                throw;
            }
            var after = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, ct);
            if (after.Status != "VOIDED")
                throw new PaymentException(502, "outcome_unknown", "The outcome of the void is unknown. Repeat the request.", outcomeUnknown: true);
            await MarkVoidedAsync(p, ct);
            _log.LogInformation("Order {OrderId} cancelled; authorization {AuthorizationId} voided", orderId, p.AuthorizationId);
            return await ViewAsync(orderId, ct);
        }, requestAborted);

    private Task MarkVoidedAsync(OrderPayment p, CancellationToken ct)
    {
        p.Status = PaymentStatus.Voided;
        p.AuthorizationStatus = "VOIDED";
        return SaveAsync(p, ct);
    }

    // ================================================================= refunds

    public Task<(RefundView Refund, OrderView Order, bool Replayed)> RefundAsync(string buyer, int orderId, RefundOrderRequest request, CancellationToken requestAborted)
    {
        var key = request.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 100)
            throw PaymentException.Invalid("idempotencyKey is required (1-100 characters).");
        if (request.Amount is { } a && (a <= 0 || decimal.Round(a, 2) != a))
            throw PaymentException.Invalid("amount must be positive with at most two decimals.");

        return _turns.TakeAsync(OrderKey(orderId), async () =>
        {
            using var budget = _paypal.Budget(requestAborted, write: true);
            var ct = budget.Token;
            var p = await LoadAsync(orderId, buyer, ct);

            var existing = p.Refunds.FirstOrDefault(r => r.CallerKey == key);
            if (existing is not null)
            {
                if (request.Amount is { } ra && ra != existing.Amount)
                    throw PaymentException.Conflict("idempotency_key_reused", "This idempotency key was already used for a different amount.");
                if (existing.PayPalRefundId is not null)
                {
                    if (existing.Status.Equals("PENDING", StringComparison.OrdinalIgnoreCase)) await RefreshRefundAsync(p, existing, ct);
                    return (ToView(p, existing), await ViewAsync(orderId, ct), true);
                }
                if (existing.Status == "FAILED")
                    throw PaymentException.Conflict("idempotency_key_failed", "The refund under this idempotency key was refused; use a new key to try again.");
                // the first attempt's outcome never became known: PayPal's own keyed repeat returns the original refund
            }
            else
            {
                if (p.CaptureId is null || p.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded))
                    throw PaymentException.Conflict("order_not_refundable", $"The order is {p.Status}; only a fulfilled (captured) order can be refunded.");
                var remaining = p.CapturedAmount!.Value - RefundedSum(p);
                if (remaining <= 0)
                    throw PaymentException.Unprocessable("nothing_to_refund", "The captured amount has already been refunded in full.");
                var amount = request.Amount ?? remaining;
                if (amount > remaining)
                    throw PaymentException.Unprocessable("refund_exceeds_captured", $"Only {remaining.ToString("F2", CultureInfo.InvariantCulture)} {p.Currency} is still refundable.");
                existing = new PaymentRefund
                {
                    OrderPaymentId = p.Id, OrderId = orderId, CallerKey = key, Amount = amount,
                    Note = request.Note is { Length: > 255 } n ? n[..255] : request.Note,
                    PayPalRequestId = PayPalGateway.Hash("rf-", $"{orderId}:{key}"), Status = "REQUESTED",
                };
                p.Refunds.Add(existing);
                await SaveAsync(p, ct);
            }

            try
            {
                var r = await _paypal.RefundAsync(p.CaptureId!, existing.Amount, existing.PayPalRequestId, existing.Note, ct);
                existing.PayPalRefundId = r.Id;
                existing.Status = r.Status;
                if (r.Status.ToUpperInvariant() is "FAILED" or "CANCELLED")
                {
                    await SaveAsync(p, ct);
                    throw PaymentException.Unprocessable("refund_failed", $"PayPal reported the refund as {r.Status}.");
                }
                RecomputeRefundState(p);
                await SaveAsync(p, ct);
                _log.LogInformation("Order {OrderId} refunded {Amount} (refund {RefundId})", orderId, existing.Amount, r.Id);
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown)
            {
                throw new PaymentException(502, "outcome_unknown",
                    "The outcome of the refund is unknown. Repeat the same request with the same idempotencyKey: it is safe and will not refund twice.", ex.DebugId);
            }
            catch (PaymentException ex) when (existing.PayPalRefundId is null)
            {
                existing.Status = "FAILED";   // PayPal answered with a refusal: this key's refund did not happen
                existing.Note = Trim(ex.Message);
                await SaveAsync(p, ct);
                throw;
            }
            return (ToView(p, existing), await ViewAsync(orderId, ct), false);
        }, requestAborted);
    }

    private async Task RefreshRefundAsync(OrderPayment p, PaymentRefund r, CancellationToken ct)
    {
        try
        {
            var live = await _paypal.GetRefundAsync(r.PayPalRefundId!, ct);
            r.Status = live.Status;
            RecomputeRefundState(p);
            await SaveAsync(p, ct);
        }
        catch (PaymentException) { /* keep the stored state */ }
    }

    private static void RecomputeRefundState(OrderPayment p)
    {
        if (p.CapturedAmount is null) return;
        var sum = RefundedSum(p);
        p.Status = sum >= p.CapturedAmount ? PaymentStatus.Refunded : sum > 0 ? PaymentStatus.PartiallyRefunded : PaymentStatus.Captured;
    }

    // ================================================================= saved cards

    public async Task<PaymentMethodView> SaveCardAsync(string buyer, SavePaymentMethodRequest request, CancellationToken requestAborted)
    {
        if (request.Card is null) throw PaymentException.Invalid("card is required.");
        var card = ValidateCard(request.Card);

        return await _turns.TakeAsync("cards:" + buyer, async () =>
        {
            using var budget = _paypal.Budget(requestAborted, write: true);
            var ct = budget.Token;
            var customerId = await _db.SavedPaymentMethods.Where(m => m.BuyerId == buyer && m.PayPalCustomerId != null)
                .Select(m => m.PayPalCustomerId).FirstOrDefaultAsync(ct);
            var merchantCustomer = PayPalGateway.Hash("u", buyer);

            VaultedCard v;
            try
            {
                v = await _paypal.SaveCardAsync(card, customerId, merchantCustomer, ct);
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown)
            {
                // the card may have been vaulted: find a token we do not yet know, matching what was sent
                var found = customerId is null ? null : await FindUnrecordedCardAsync(buyer, customerId, card, ct);
                if (found is null)
                    throw new PaymentException(502, "outcome_unknown", "The outcome of saving the card is unknown. List your saved cards before trying again.", ex.DebugId);
                v = found;
            }
            if (v.VerificationFailed)
            {
                try { await _paypal.DeleteCardAsync(v.Id, ct); } catch (PaymentException) { }
                throw PaymentException.Unprocessable("card_verification_failed", "PayPal could not verify the card.");
            }

            var row = new SavedPaymentMethod
            {
                Id = v.Id, BuyerId = buyer, PayPalCustomerId = v.CustomerId ?? customerId,
                Brand = v.Brand, LastDigits = v.LastDigits ?? card.Number[^4..], Expiry = v.Expiry ?? card.Expiry,
            };
            _db.SavedPaymentMethods.Add(row);
            await _db.SaveChangesAsync(ct);
            _log.LogInformation("Payment method {PaymentMethodId} saved", row.Id);
            return ToView(row);
        }, requestAborted);
    }

    private async Task<VaultedCard?> FindUnrecordedCardAsync(string buyer, string customerId, CardInput card, CancellationToken ct)
    {
        try
        {
            var known = (await _db.SavedPaymentMethods.Where(m => m.BuyerId == buyer).Select(m => m.Id).ToListAsync(ct)).ToHashSet();
            return (await _paypal.ListCardsAsync(customerId, ct))
                .FirstOrDefault(c => !known.Contains(c.Id) && c.LastDigits == card.Number[^4..] && c.Expiry == card.Expiry);
        }
        catch (PaymentException) { return null; }
    }

    public async Task<IReadOnlyList<PaymentMethodView>> ListCardsAsync(string buyer, CancellationToken ct)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.BuyerId == buyer && !m.Deleted).ToListAsync(ct);
        return rows.OrderBy(r => r.CreatedAt).Select(ToView).ToList();
    }

    public Task<bool> DeleteCardAsync(string buyer, string paymentMethodId, CancellationToken requestAborted) =>
        _turns.TakeAsync("cards:" + buyer, async () =>
        {
            using var budget = _paypal.Budget(requestAborted, write: true);
            var ct = budget.Token;
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyer, ct)
                ?? throw PaymentException.NotFound("Saved payment method");
            if (row.Deleted) return true;   // a repeat: already gone

            try
            {
                await _paypal.DeleteCardAsync(row.Id, ct);
            }
            catch (PaymentException ex) when (ex.StatusCode == 404) { /* already gone at PayPal */ }
            catch (PaymentException ex) when (ex.OutcomeUnknown)
            {
                bool exists;
                try { exists = await _paypal.CardExistsAsync(row.Id, ct); }
                catch (PaymentException) { exists = true; }
                if (exists)
                    throw new PaymentException(502, "outcome_unknown", "The outcome of removing the card is unknown. Repeat the request.", ex.DebugId);
            }
            row.Deleted = true;
            await _db.SaveChangesAsync(ct);
            _log.LogInformation("Payment method {PaymentMethodId} removed", row.Id);
            return true;
        }, requestAborted);

    private static PaymentMethodView ToView(SavedPaymentMethod m)
        => new(m.Id, m.Brand, m.LastDigits, m.Expiry,
            $"{m.Brand ?? "Card"} ending {m.LastDigits}" + (m.Expiry is null ? "" : $" (exp {m.Expiry})"));

    private static CardInput ValidateCard(CardDto c)
    {
        // messages never echo submitted values
        var number = new string((c.Number ?? "").Where(char.IsDigit).ToArray());
        if (!DigitsPattern.IsMatch(number)) throw PaymentException.Invalid("card.number must be 12-19 digits.");
        if (c.Expiry is null || !ExpiryPattern.IsMatch(c.Expiry)) throw PaymentException.Invalid("card.expiry must be formatted YYYY-MM.");
        if (c.SecurityCode is not null && !CvvPattern.IsMatch(c.SecurityCode))
            throw PaymentException.Invalid("card.securityCode must be 3-4 digits.");
        BillingAddressInput? billing = null;
        if (c.BillingAddress is { } b)
        {
            if (string.IsNullOrWhiteSpace(b.CountryCode) || b.CountryCode.Trim().Length != 2)
                throw PaymentException.Invalid("card.billingAddress.countryCode must be a 2-letter country code.");
            billing = new BillingAddressInput(b.AddressLine1, b.City, b.State, b.PostalCode, b.CountryCode.Trim().ToUpperInvariant());
        }
        return new CardInput(c.Name, number, c.Expiry, c.SecurityCode, billing);
    }

    // ================================================================= reconciliation

    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);   // PayPal allows at most 31 days per search
    private const int MaxPagesPerWindow = 200;

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken requestAborted)
    {
        if (to <= from) throw PaymentException.Invalid("'to' must be after 'from'.");
        using var budget = _paypal.Budget(requestAborted, write: false, TimeSpan.FromSeconds(120));
        var ct = budget.Token;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var transactions = new List<TransactionRecord>();
        var reasons = new List<string>();
        string? freshUntil = null;
        int windows = 0, pages = 0;

        try
        {
            for (var start = from; start < to;)
            {
                var end = start + MaxWindow < to ? start + MaxWindow : to;
                windows++;
                for (var page = 1; ; page++)
                {
                    if (page > MaxPagesPerWindow)
                    {
                        reasons.Add($"window {start:u}..{end:u} was cut at {MaxPagesPerWindow} pages");
                        break;
                    }
                    var result = await _paypal.SearchTransactionsAsync(start, end, page, ct);
                    pages++;
                    freshUntil = result.LastRefreshed ?? freshUntil;
                    foreach (var t in result.Transactions)
                        if (t.TransactionId is null || seen.Add(t.TransactionId)) transactions.Add(t);   // windows share a boundary instant
                    if (page >= (result.TotalPages ?? 1)) break;
                }
                start = end;
            }
        }
        catch (PaymentException ex)
        {
            reasons.Add($"PayPal search failed: {ex.Code}" + (ex.DebugId is null ? "" : $" (debug id {ex.DebugId})"));
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            reasons.Add("the reconciliation deadline elapsed before every page was read");
        }

        var payments = await _db.OrderPayments.AsNoTracking().Include(x => x.Refunds).ToListAsync(requestAborted);
        var byPayPalId = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in payments)
        {
            foreach (var id in new[] { p.CaptureId, p.AuthorizationId, p.PayPalOrderId }) if (id is not null) byPayPalId[id] = p.OrderId;
            foreach (var r in p.Refunds) if (r.PayPalRefundId is not null) byPayPalId[r.PayPalRefundId] = p.OrderId;
        }
        var byInvoice = payments.ToDictionary(p => InvoiceId(p), p => p.OrderId, StringComparer.Ordinal);   // exact invoice ids only: another deployment's ESHOP-n must not match

        var matched = new List<ReconciledTransaction>();
        var unmatched = new List<ReconciledTransaction>();
        var matchedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in transactions)
        {
            int? orderId = null;
            if (t.TransactionId is not null && byPayPalId.TryGetValue(t.TransactionId, out var o1)) orderId = o1;
            else if (t.ReferenceId is not null && byPayPalId.TryGetValue(t.ReferenceId, out var o2)) orderId = o2;
            else if (t.InvoiceId is { } inv && byInvoice.TryGetValue(inv, out var o3)) orderId = o3;

            var row = new ReconciledTransaction(t.TransactionId, t.ReferenceId, t.EventCode, t.Status, t.Amount, t.Currency, t.Date, t.InvoiceId, orderId);
            if (orderId is null) unmatched.Add(row);
            else
            {
                matched.Add(row);
                if (t.TransactionId is not null) matchedIds.Add(t.TransactionId);
                if (t.ReferenceId is not null) matchedIds.Add(t.ReferenceId);
            }
        }

        var missing = new List<MissingFromPayPal>();
        foreach (var p in payments)
        {
            if (p.CaptureId is not null && p.CapturedAt is { } at && at >= from && at <= to && !matchedIds.Contains(p.CaptureId))
                missing.Add(new MissingFromPayPal(p.OrderId, "capture", p.CaptureId, p.CapturedAmount, at));
            foreach (var r in p.Refunds)
                if (r.PayPalRefundId is not null && r.CreatedAt >= from && r.CreatedAt <= to && !matchedIds.Contains(r.PayPalRefundId))
                    missing.Add(new MissingFromPayPal(p.OrderId, "refund", r.PayPalRefundId, r.Amount, r.CreatedAt));
        }

        return new ReconciliationReport(from, to, reasons.Count == 0, reasons, freshUntil, windows, pages, matched, unmatched, missing);
    }
}
