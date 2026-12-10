using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public sealed record OrderLineRequest(int CatalogItemId, int Quantity);
public sealed record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public sealed record RefundView(string? RefundId, decimal Amount, string Status, DateTimeOffset CreatedAt);

public sealed record PaymentView(
    string State,
    string? PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    decimal RefundedAmount,
    string? CardBrand,
    string? CardLast4,
    string? PaymentMethodId,
    IReadOnlyList<RefundView> Refunds);

public sealed record OrderView(
    int OrderId,
    string Status,
    decimal Total,
    string Currency,
    DateTimeOffset OrderDate,
    IReadOnlyList<OrderLineView> Items,
    PaymentView? Payment);

public sealed record RefundOutcome(
    string? RefundId,
    int OrderId,
    decimal Amount,
    string Status,
    string OrderStatus,
    decimal TotalRefunded,
    decimal RemainingRefundable,
    bool Replayed);

/// <summary>
/// The order/payment lifecycle: place, authorize, capture at fulfilment, void on cancel, refund after capture.
/// Every money-moving step follows: claim (own store) -> PayPal call -> record the result.
/// </summary>
public class OrderPaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly PaymentMethodService _cards;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, IPayPalGateway paypal, PaymentMethodService cards,
        ILogger<OrderPaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _cards = cards;
        _logger = logger;
    }

    // ------------------------------------------------------------------ place

    public async Task<OrderView> PlaceAsync(string buyer, IReadOnlyList<OrderLineRequest> lines,
        OrderAddressInput? address, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0) throw PaymentException.BadRequest("At least one item is required.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000))
            throw PaymentException.BadRequest("Quantity must be between 1 and 1000.");

        var merged = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = merged.Keys.ToList();
        var items = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var missing = ids.Except(items.Select(i => i.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(422, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = items.Select(i => new OrderItem(
            new CatalogItemOrdered(i.Id, Truncate(i.Name, 50), string.IsNullOrEmpty(i.PictureUri) ? "n/a" : i.PictureUri),
            i.Price, merged[i.Id])).ToList();

        var ship = new Address(
            Or(address?.Street, "N/A"), Or(address?.City, "N/A"), Or(address?.State, "N/A"),
            Or(address?.Country, "N/A"), Or(address?.ZipCode, "00000"));
        var order = new Order(buyer, ship, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return ToView(order, null, []);
    }

    // -------------------------------------------------------------------- pay

    public async Task<OrderView> PayAsync(string buyer, int orderId, CardInput? card, string? paymentMethodId, CancellationToken ct)
    {
        if ((card is null) == string.IsNullOrWhiteSpace(paymentMethodId))
            throw PaymentException.BadRequest("Provide either card details or paymentMethodId, not both and not neither.");

        var order = await LoadOrderAsync(orderId, buyer, ct);
        var total = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (total <= 0) throw PaymentException.BadRequest("Order total must be positive.");

        string? vaultId = null;
        SavedCard? saved = null;
        if (!string.IsNullOrWhiteSpace(paymentMethodId))
        {
            // The saved card must be this caller's and not deleted: checked before any claim or PayPal call.
            saved = await _cards.FindOwnedAsync(buyer, paymentMethodId!, ct) ?? throw PaymentException.NotFound("Saved card");
            vaultId = saved.PayPalTokenId;
        }

        if (order.Status != OrderStatus.AwaitingPayment)
        {
            if (order.Status == OrderStatus.Cancelled) throw PaymentException.Conflict("The order was cancelled.");
            return await ViewAsync(order, ct); // already authorized (or beyond): a repeated click changes nothing
        }

        var claim = new PaymentClaim { Key = $"order:{orderId}:AUTHORIZE" };
        OrderPayment? payment;
        if (await ClaimStore.TryClaimAsync(_db, claim, ct))
        {
            payment = new OrderPayment { OrderId = orderId, Currency = _paypal.Currency, Amount = total };
            _db.OrderPayments.Add(payment);
            await _db.SaveChangesAsync(ct);
        }
        else
        {
            payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
            if (payment is null || payment.State != "AuthorizationUnknown")
                throw PaymentException.Conflict("A payment for this order is already in progress or complete.");
            // An earlier attempt ended without a known outcome: settle it by replaying under the same request ids.
        }

        try
        {
            await AuthorizeAsync(order, payment, total, card, vaultId, ct);
        }
        catch (PayPalGatewayException ex) when (!ex.IsUnknownOutcome)
        {
            // PayPal refused: no hold exists. Release the claim so the shopper can try another card.
            var c = await _db.PaymentClaims.FirstOrDefaultAsync(x => x.Key == claim.Key, ct);
            _db.OrderPayments.Remove(payment);
            if (c is not null) _db.PaymentClaims.Remove(c);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw PaymentException.From(ex);
        }
        catch (PayPalGatewayException ex)
        {
            payment.State = "AuthorizationUnknown";
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentException(502, ex.Message + " Repeat the pay request to settle it; the shopper is not charged twice.", "OUTCOME_UNKNOWN");
        }

        payment.PaymentMethodId = saved?.Id;
        if (saved is not null) { payment.CardBrand ??= saved.Brand; payment.CardLast4 ??= saved.Last4; }
        order.MarkAuthorized();
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} authorized (authorization {AuthorizationId})", orderId, payment.AuthorizationId);
        return await ViewAsync(order, ct);
    }

    private async Task AuthorizeAsync(Order order, OrderPayment payment, decimal total, CardInput? card, string? vaultId, CancellationToken ct)
    {
        var ppOrderId = payment.PayPalOrderId;
        if (ppOrderId is null)
        {
            payment.InvoiceId ??= $"eshop-{order.Id}-{payment.AttemptId[..8]}";
            var createId = $"eshop-{order.Id}-{payment.AttemptId}-create";
            try { ppOrderId = await _paypal.CreateOrderAsync(order.Id, total, payment.InvoiceId, createId, ct); }
            catch (PayPalGatewayException ex) when (ex.IsUnknownOutcome)
            {
                // Same request id: PayPal returns the order it already made, or makes it once.
                ppOrderId = await _paypal.CreateOrderAsync(order.Id, total, payment.InvoiceId, createId, ct);
            }
            payment.PayPalOrderId = ppOrderId;
            await _db.SaveChangesAsync(ct);
        }

        var authId = $"eshop-{order.Id}-{payment.AttemptId}-authorize";
        AuthorizationResult? auth = null;
        try { auth = await _paypal.AuthorizeOrderAsync(ppOrderId, card, vaultId, authId, ct); }
        catch (PayPalGatewayException ex) when (ex.IsUnknownOutcome)
        {
            // Settle: does PayPal hold an authorization for this order?
            auth = await _paypal.FindAuthorizationAsync(ppOrderId, ct);
            auth ??= await _paypal.AuthorizeOrderAsync(ppOrderId, card, vaultId, authId, ct);
        }

        if (!string.Equals(auth.Status, "CREATED", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(auth.Status, "PENDING", StringComparison.OrdinalIgnoreCase))
        {
            throw new PayPalGatewayException(PayPalFailure.Rejected, $"PayPal authorization status was {auth.Status}.", 422, auth.Status);
        }

        if (auth.Amount is { } held && held != total)
        {
            // The hold must equal the order total to the cent; otherwise release it and refuse.
            try { await _paypal.VoidAsync(auth.AuthorizationId, $"eshop-{order.Id}-{payment.AttemptId}-mismatch", ct); }
            catch (PayPalGatewayException) { }
            throw new PayPalGatewayException(PayPalFailure.Rejected, "PayPal held a different amount than the order total; the hold was released.", 422);
        }

        payment.AuthorizationId = auth.AuthorizationId;
        payment.AuthorizationStatus = auth.Status;
        payment.AuthorizedAt = auth.CreatedAt ?? DateTimeOffset.UtcNow;
        payment.AuthorizationExpiresAt = auth.ExpiresAt;
        payment.CardBrand = auth.CardBrand;
        payment.CardLast4 = auth.CardLast4;
        payment.State = "Authorized";
    }

    // ------------------------------------------------------------------ fulfil

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            return await ViewAsync(order, ct); // already captured: a repeated click captures nothing more
        if (order.Status != OrderStatus.Authorized || payment?.AuthorizationId is null)
            throw PaymentException.Conflict($"Only an authorized order can be fulfilled; this order is {order.Status}.");

        var claim = new PaymentClaim { Key = $"order:{orderId}:SETTLE" };
        if (!await ClaimStore.TryClaimAsync(_db, claim, ct))
        {
            if (payment.State != "CaptureUnknown")
                throw PaymentException.Conflict("Fulfilment or cancellation of this order is already in progress.");
            // An earlier capture ended without a known outcome: settle it below.
        }

        try
        {
            await CaptureAsync(order, payment, ct);
        }
        catch (PayPalGatewayException ex) when (!ex.IsUnknownOutcome)
        {
            var c = await _db.PaymentClaims.FirstOrDefaultAsync(x => x.Key == claim.Key, ct);
            if (c is not null) { _db.PaymentClaims.Remove(c); await _db.SaveChangesAsync(CancellationToken.None); }
            throw PaymentException.From(ex);
        }
        catch (PayPalGatewayException ex)
        {
            payment.State = "CaptureUnknown";
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentException(502, ex.Message + " Repeat the fulfil request to settle it; the shopper is not charged twice.", "OUTCOME_UNKNOWN");
        }
        catch (PaymentException)
        {
            var c = await _db.PaymentClaims.FirstOrDefaultAsync(x => x.Key == claim.Key, ct);
            if (c is not null) { _db.PaymentClaims.Remove(c); await _db.SaveChangesAsync(CancellationToken.None); }
            throw;
        }

        order.MarkFulfilled();
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} {Status}", orderId, payment.CaptureId, payment.CaptureStatus);
        return await ViewAsync(order, ct);
    }

    private async Task CaptureAsync(Order order, OrderPayment payment, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var current = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
        var status = current.Status.ToUpperInvariant();

        if (status is "VOIDED" or "DENIED" or "EXPIRED")
            throw new PaymentException(409, $"The authorization is {current.Status} at PayPal and cannot be captured; the shopper must pay again.", "AUTHORIZATION_" + status);

        CaptureResult? capture = null;
        if (status is "CAPTURED" or "PARTIALLY_CAPTURED" && payment.PayPalOrderId is not null)
        {
            // Captured by an earlier attempt whose answer we never saw.
            capture = await _paypal.FindCaptureAsync(payment.PayPalOrderId, ct);
        }

        if (capture is null)
        {
            var created = current.CreatedAt ?? payment.AuthorizedAt;
            var expires = current.ExpiresAt ?? payment.AuthorizationExpiresAt;
            var expired = expires is not null && expires <= now;
            var pastHonor = created is not null && now - created.Value >= HonorPeriod;
            if (expired || pastHonor)
                current = await TryRenewAsync(payment, current, mustSucceed: expired, ct);

            capture = await CaptureWithRetryAsync(payment, ct);
        }

        // Breakdown is only on the representation PayPal sent at capture time; fetch it if absent.
        if (capture.Fee is null || capture.Net is null)
        {
            try { capture = await _paypal.GetCaptureAsync(capture.CaptureId, ct); }
            catch (PayPalGatewayException ex) { _logger.LogWarning("Capture breakdown not yet readable: {Message}", ex.Message); }
        }

        payment.CaptureId = capture.CaptureId;
        payment.CaptureStatus = capture.Status;
        payment.CapturedAmount = capture.Gross ?? payment.Amount;
        payment.PayPalFee = capture.Fee;
        payment.NetAmount = capture.Net;
        payment.CapturedAt = now;
        payment.AuthorizationStatus = "CAPTURED";
        payment.State = string.Equals(capture.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase) ? "Captured" : "CapturePending";
    }

    private async Task<CaptureResult> CaptureWithRetryAsync(OrderPayment payment, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var reqId = $"eshop-{payment.OrderId}-capture-{payment.AuthorizationId}";
            try
            {
                return await _paypal.CaptureAsync(payment.AuthorizationId!, payment.Amount, reqId, ct);
            }
            catch (PayPalGatewayException ex) when (ex.IsUnknownOutcome && attempt == 0)
            {
                // Same request id: PayPal captures once and returns the same capture.
                continue;
            }
            catch (PayPalGatewayException ex) when (ex.Code is not null && ex.Code.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) && attempt == 0)
            {
                var current = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
                await TryRenewAsync(payment, current, mustSucceed: true, ct);
            }
        }
    }

    /// <summary>
    /// Renews a stale authorization. The REAUTHORIZE claim is keyed by the authorization id, so a renewal is
    /// attempted once per authorization. A failure to renew an expired authorization is reported in terms an
    /// operator can act on.
    /// </summary>
    private async Task<AuthorizationResult> TryRenewAsync(OrderPayment payment, AuthorizationResult current, bool mustSucceed, CancellationToken ct)
    {
        var claim = new PaymentClaim { Key = $"auth:{payment.AuthorizationId}:REAUTHORIZE" };
        if (!await ClaimStore.TryClaimAsync(_db, claim, ct))
        {
            // Already renewed (or being renewed) for this authorization: use what PayPal holds now.
            return await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
        }

        try
        {
            var renewed = await _paypal.ReauthorizeAsync(payment.AuthorizationId!, payment.Amount,
                $"eshop-{payment.OrderId}-reauth-{payment.AuthorizationId}", ct);
            payment.AuthorizationId = renewed.AuthorizationId;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizedAt = renewed.CreatedAt ?? DateTimeOffset.UtcNow;
            payment.AuthorizationExpiresAt = renewed.ExpiresAt ?? payment.AuthorizationExpiresAt;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Authorization for order {OrderId} renewed", payment.OrderId);
            return renewed;
        }
        catch (PayPalGatewayException ex) when (!ex.IsUnknownOutcome)
        {
            var c = await _db.PaymentClaims.FirstOrDefaultAsync(x => x.Key == claim.Key, ct);
            if (c is not null) { _db.PaymentClaims.Remove(c); await _db.SaveChangesAsync(CancellationToken.None); }
            _logger.LogWarning("Reauthorization of order {OrderId} refused: {Code}", payment.OrderId, ex.Code);
            if (mustSucceed)
            {
                throw new PaymentException(409,
                    "The authorization has expired and PayPal refused to renew it (" + (ex.Code ?? "no code") + "). " +
                    "The held funds are no longer guaranteed: cancel this order and ask the shopper to pay again.",
                    "AUTHORIZATION_NOT_RENEWABLE", ex.DebugId);
            }
            return current; // honor period elapsed but still capturable: try the capture anyway
        }
    }

    // ------------------------------------------------------------------ cancel

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        if (order.Status == OrderStatus.Cancelled) return await ViewAsync(order, ct);

        if (order.Status == OrderStatus.AwaitingPayment)
        {
            // Take the authorize claim so a payment can never start on a cancelled order.
            var block = new PaymentClaim { Key = $"order:{orderId}:AUTHORIZE", State = "Cancelled" };
            if (!await ClaimStore.TryClaimAsync(_db, block, ct))
                throw PaymentException.Conflict("A payment for this order is in progress; retry shortly.");
            order.MarkCancelled();
            await _db.SaveChangesAsync(ct);
            return await ViewAsync(order, ct);
        }

        if (order.Status != OrderStatus.Authorized)
            throw PaymentException.Conflict($"A {order.Status} order can no longer be cancelled; refund it instead.");

        var payment = await _db.OrderPayments.FirstAsync(p => p.OrderId == orderId, ct);
        var claim = new PaymentClaim { Key = $"order:{orderId}:SETTLE" };
        if (!await ClaimStore.TryClaimAsync(_db, claim, ct))
        {
            if (payment.State != "VoidUnknown")
                throw PaymentException.Conflict("Fulfilment or cancellation of this order is already in progress.");
        }

        var voidId = $"eshop-{orderId}-{payment.AttemptId}-void";
        try
        {
            try { await _paypal.VoidAsync(payment.AuthorizationId!, voidId, ct); }
            catch (PayPalGatewayException ex) when (ex.IsUnknownOutcome)
            {
                var now = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
                if (!string.Equals(now.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                    await _paypal.VoidAsync(payment.AuthorizationId!, voidId, ct);
            }
        }
        catch (PayPalGatewayException ex) when (!ex.IsUnknownOutcome)
        {
            var c = await _db.PaymentClaims.FirstOrDefaultAsync(x => x.Key == claim.Key, ct);
            if (c is not null) { _db.PaymentClaims.Remove(c); await _db.SaveChangesAsync(CancellationToken.None); }
            throw PaymentException.From(ex);
        }
        catch (PayPalGatewayException ex)
        {
            payment.State = "VoidUnknown";
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentException(502, ex.Message + " Repeat the cancel request to settle it.", "OUTCOME_UNKNOWN");
        }

        payment.State = "Voided";
        payment.AuthorizationStatus = "VOIDED";
        order.MarkCancelled();
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} cancelled, hold released", orderId);
        return await ViewAsync(order, ct);
    }

    // ------------------------------------------------------------------ refund

    public async Task<RefundOutcome> RefundAsync(string buyer, int orderId, decimal? amount, string? callerKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(callerKey)) throw PaymentException.BadRequest("An idempotency key is required.");
        var key = callerKey.Trim();
        if (key.Length > 100) throw PaymentException.BadRequest("The idempotency key must be at most 100 characters.");
        if (amount is { } a && (a <= 0 || decimal.Round(a, 2) != a))
            throw PaymentException.BadRequest("amount must be positive with at most two decimals.");

        var order = await LoadOrderAsync(orderId, buyer, ct);
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

        var existing = await _db.PaymentRefunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.CallerKey == key, ct);
        if (existing is not null) return await ExecuteRefundAsync(order, payment!, existing, replayed: true, ct);

        if (payment?.CaptureId is null ||
            order.Status is not (OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded))
            throw PaymentException.Conflict($"Only a fulfilled order can be refunded; this order is {order.Status}.");
        var captured = payment.CapturedAmount ?? payment.Amount;

        PaymentRefund? refund = null;
        for (var attempt = 0; attempt < 5 && refund is null; attempt++)
        {
            var slots = await _db.RefundSlots.AsNoTracking().Where(s => s.OrderId == orderId).ToListAsync(ct);
            var remaining = captured - slots.Sum(s => s.Amount);
            var amt = amount ?? remaining;
            if (remaining <= 0) throw PaymentException.Conflict("This order has already been refunded in full.");
            if (amt > remaining)
                throw new PaymentException(422, $"The refund ({amt:0.00}) exceeds what is still refundable ({remaining:0.00}).");

            // 1) Reserve capacity: PK (OrderId, Sequence) serialises concurrent refunds on one order.
            var slot = new RefundSlot { OrderId = orderId, Sequence = (slots.Count == 0 ? 0 : slots.Max(s => s.Sequence)) + 1, CallerKey = key, Amount = amt };
            if (!await ClaimStore.TryClaimAsync(_db, slot, ct)) continue; // another refund took the slot: recompute

            // 2) Claim the caller's key: PK (OrderId, CallerKey). A refusal means a concurrent request under the same key won.
            var candidate = new PaymentRefund
            {
                OrderId = orderId, CallerKey = key, Amount = amt,
                RefundRef = $"eshop-refund-{orderId}-{Guid.NewGuid():N}"[..40]
            };
            if (await ClaimStore.TryClaimAsync(_db, candidate, ct)) { refund = candidate; break; }

            _db.RefundSlots.Remove(slot); // give our reservation back
            await _db.SaveChangesAsync(CancellationToken.None);
            var winner = await _db.PaymentRefunds.FirstAsync(r => r.OrderId == orderId && r.CallerKey == key, ct);
            return await ExecuteRefundAsync(order, payment, winner, replayed: true, ct);
        }
        if (refund is null) throw PaymentException.Conflict("Concurrent refunds on this order; retry the request.");
        return await ExecuteRefundAsync(order, payment, refund, replayed: false, ct);
    }

    private async Task<RefundOutcome> ExecuteRefundAsync(Order order, OrderPayment payment, PaymentRefund refund, bool replayed, CancellationToken ct)
    {
        if (refund.PayPalRefundId is null)
        {
            // New, or an earlier attempt of the same key ended without a known outcome. The PayPal request id
            // derives from the caller's key, so PayPal itself refunds at most once.
            var requestId = $"eshop-rf-{refund.RefundRef}"; // persisted with the claim, so replays reuse it
            RefundResult? result = null;
            try
            {
                try { result = await _paypal.RefundAsync(payment.CaptureId!, refund.Amount, requestId, refund.RefundRef, ct); }
                catch (PayPalGatewayException ex) when (ex.IsUnknownOutcome)
                {
                    result = await _paypal.RefundAsync(payment.CaptureId!, refund.Amount, requestId, refund.RefundRef, ct);
                }
            }
            catch (PayPalGatewayException ex) when (!ex.IsUnknownOutcome)
            {
                // A definite refusal: nothing was refunded. Only the request that created the claim gives it back.
                if (!replayed) await ReleaseRefundAsync(refund);
                throw PaymentException.From(ex);
            }
            catch (PayPalGatewayException ex)
            {
                var mapped = PaymentException.From(ex);
                throw new PaymentException(mapped.StatusCode, ex.Message + " Repeat the request with the same idempotency key to settle it; it will not refund twice.", mapped.Code ?? "OUTCOME_UNKNOWN", ex.DebugId);
            }

            if (result.Status.Equals("FAILED", StringComparison.OrdinalIgnoreCase) ||
                result.Status.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                await ReleaseRefundAsync(refund);
                throw new PaymentException(422, $"PayPal could not complete the refund (status {result.Status}).", result.Status);
            }
            refund.PayPalRefundId = result.RefundId;
            refund.Status = result.Status;
        }

        var refunded = await _db.RefundSlots.Where(s => s.OrderId == order.Id).SumAsync(s => s.Amount, ct);
        var captured = payment.CapturedAmount ?? payment.Amount;
        payment.RefundedAmount = refunded;
        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded)
            order.MarkRefunded(refunded >= captured);
        await _db.SaveChangesAsync(ct);

        return new RefundOutcome(refund.PayPalRefundId, order.Id, refund.Amount, refund.Status,
            order.Status.ToString(), refunded, captured - refunded, replayed);
    }

    private async Task ReleaseRefundAsync(PaymentRefund refund)
    {
        var slot = await _db.RefundSlots.FirstOrDefaultAsync(s => s.OrderId == refund.OrderId && s.CallerKey == refund.CallerKey);
        _db.PaymentRefunds.Remove(refund);
        if (slot is not null) _db.RefundSlots.Remove(slot);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ------------------------------------------------------------------- reads

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyer, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyer).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync(ct);
        return orders.OrderBy(o => o.Id)
            .Select(o => ToView(o, payments.FirstOrDefault(p => p.OrderId == o.Id), refunds.Where(r => r.OrderId == o.Id).ToList()))
            .ToList();
    }

    private async Task<OrderView> ViewAsync(Order order, CancellationToken ct)
    {
        var payment = await _db.OrderPayments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == order.Id, ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => r.OrderId == order.Id).ToListAsync(ct);
        return ToView(order, payment, refunds);
    }

    private OrderView ToView(Order o, OrderPayment? p, IReadOnlyCollection<PaymentRefund> refunds) => new(
        o.Id, o.Status.ToString(), o.Total(), p?.Currency ?? _paypal.Currency, o.OrderDate,
        o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        p is null ? null : new PaymentView(p.State, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus,
            p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
            p.RefundedAmount, p.CardBrand, p.CardLast4, p.PaymentMethodId,
            refunds.OrderBy(r => r.CreatedAt).Select(r => new RefundView(r.PayPalRefundId, r.Amount, r.Status, r.CreatedAt)).ToList()));

    /// <summary>Loads an order; when <paramref name="buyer"/> is given, only that shopper's order is visible (404 otherwise).</summary>
    private async Task<Order> LoadOrderAsync(int orderId, string? buyer, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null || (buyer is not null && order.BuyerId != buyer)) throw PaymentException.NotFound("Order");
        return order;
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24].ToLowerInvariant();

    private static string Truncate(string v, int n) => v.Length <= n ? v : v[..n];
    private static string Or(string? v, string fallback) => string.IsNullOrWhiteSpace(v) ? fallback : v.Trim();
}

public sealed record OrderAddressInput(string? Street, string? City, string? State, string? Country, string? ZipCode);
