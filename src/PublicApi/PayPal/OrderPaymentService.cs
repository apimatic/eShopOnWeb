using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>
/// Pay (authorize) / fulfil (capture) / cancel (void) / refund. Each action is serialised per order inside the
/// process and settled against PayPal's own record, so a double click, a retry or a dropped connection ends
/// with exactly one provider-side effect and the same success for every caller.
/// </summary>
public class OrderPaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxAuthorizationAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, ILogger<OrderPaymentService> logger)
    {
        _db = db; _paypal = paypal; _locks = locks; _logger = logger;
    }

    private static string LockKey(int orderId) => "order:" + orderId;

    private async Task<OrderPayment> LoadPaymentAsync(int orderId, string? ownerBuyerId, CancellationToken ct)
    {
        var p = await _db.OrderPayments.Include(x => x.Refunds).FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
        if (p == null || (ownerBuyerId != null && !string.Equals(p.BuyerId, ownerBuyerId, StringComparison.Ordinal)))
            throw new PaymentException(404, "ORDER_NOT_FOUND", "Order not found.");
        // fresh state under the lock
        await _db.Entry(p).ReloadAsync(ct);
        await _db.Entry(p).Collection(x => x.Refunds).LoadAsync(ct);
        return p;
    }

    private async Task<OrderView> ViewAsync(OrderPayment p, CancellationToken ct)
    {
        var order = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).FirstAsync(o => o.Id == p.OrderId, ct);
        return OrderViews.Build(order, p);
    }

    // ---- GET /api/my-orders ---------------------------------------------------------------------

    public async Task<List<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems)
            .Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var payments = await _db.OrderPayments.Include(p => p.Refunds).Where(p => p.BuyerId == buyerId).ToListAsync(ct);

        await RefreshPendingAsync(payments, ct);

        var byOrder = payments.ToDictionary(p => p.OrderId);
        return orders.Select(o => OrderViews.Build(o, byOrder.GetValueOrDefault(o.Id))).ToList();
    }

    /// <summary>Best effort: pick up PayPal-side status changes of pending captures/refunds (fee/net often arrive later).</summary>
    private async Task RefreshPendingAsync(List<OrderPayment> payments, CancellationToken ct)
    {
        var budget = 10;
        foreach (var p in payments)
        {
            if (budget <= 0) break;
            try
            {
                if (p.CaptureId != null && (p.CaptureStatus == "PENDING" || p.PayPalFee == null))
                {
                    budget--;
                    var cap = await _paypal.GetCaptureAsync(p.CaptureId);
                    ApplyCapture(p, cap.Status?.Value, cap.Amount, cap.SellerReceivableBreakdown);
                }
                foreach (var r in p.Refunds.Where(r => r.PayPalRefundId != null && r.Status == "PENDING").ToList())
                {
                    if (budget-- <= 0) break;
                    var rf = await _paypal.GetRefundAsync(r.PayPalRefundId!);
                    if (rf.Status != null) r.Status = rf.Status.Value;
                }
            }
            catch (PayPalFailure f)
            {
                _logger.LogWarning("Could not refresh PayPal status for order {OrderId}: {Reason}", p.OrderId, f.Status);
            }
        }
        await _db.SaveChangesAsync(ct);
    }

    // ---- POST /api/orders/{id}/pay --------------------------------------------------------------

    public async Task<OrderView> PayAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken ct)
    {
        var hasCard = request.Card != null;
        var hasSaved = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
        if (hasCard == hasSaved)
            throw new PaymentException(400, "PAYMENT_SOURCE_REQUIRED", "Supply either card details or a paymentMethodId (not both).");

        using var _ = await _locks.AcquireAsync(LockKey(orderId), ct);
        var p = await LoadPaymentAsync(orderId, buyerId, ct);

        switch (p.State)
        {
            case OrderState.Cancelled:
                throw new PaymentException(409, "ORDER_CANCELLED", "This order was cancelled.");
            case not OrderState.AwaitingPayment:
                return await ViewAsync(p, ct);   // already authorized: a repeat is the same success, never a second hold
        }

        if (request.Amount.HasValue && PaymentHelpers.Cents(request.Amount.Value) != p.Amount)
            throw new PaymentException(422, "AMOUNT_MISMATCH", $"The amount must equal the order total of {PaymentHelpers.Fmt(p.Amount)} {p.Currency}.");

        CardRequest card;
        string instrument;
        string? paymentMethodId = null;
        if (hasSaved)
        {
            var saved = await _db.SavedCards.FirstOrDefaultAsync(
                c => c.PublicId == request.PaymentMethodId && c.BuyerId == buyerId && !c.IsRemoved, ct);
            if (saved == null)
                throw new PaymentException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved card not found.");
            card = new CardRequest { VaultId = saved.VaultTokenId };
            instrument = PaymentHelpers.Describe(saved.Brand, saved.LastDigits, saved.Expiry);
            paymentMethodId = saved.PublicId;
        }
        else
        {
            var c = request.Card!;
            var number = PaymentHelpers.Digits(c.Number);
            var expiry = PaymentHelpers.NormalizeExpiry(c.Expiry);
            if (number.Length < 13 || number.Length > 19 || !number.All(char.IsDigit))
                throw new PaymentException(400, "INVALID_CARD_NUMBER", "The card number must be 13 to 19 digits.");
            if (expiry == null)
                throw new PaymentException(400, "INVALID_EXPIRY", "The expiry must look like 2030-12, 12/30 or 12/2030.");
            if (string.IsNullOrEmpty(c.SecurityCode) || c.SecurityCode.Length is < 3 or > 4 || !c.SecurityCode.All(char.IsDigit))
                throw new PaymentException(400, "INVALID_SECURITY_CODE", "The security code must be 3 or 4 digits.");
            card = new CardRequest
            {
                Name = c.Name, Number = number, Expiry = expiry, SecurityCode = c.SecurityCode,
                BillingAddress = PayPalCards.Billing(c.BillingAddress)
            };
            instrument = $"Card ending {number[^4..]}";
        }

        var attempt = p.AuthAttempts;
        var createId = $"esw-auth-{orderId}-{attempt}";
        var amount = PaymentHelpers.Fmt(p.Amount);

        try
        {
            var order = await WriteWithRetryAsync(() => _paypal.CreateAuthorizedOrderAsync(createId, p.Currency, amount, PaymentHelpers.OrderCustomId(orderId), card));
            RejectIfChallenge(order.Status, order.Links?.Select(l => l.Rel));

            var auth = FirstAuthorization(order.PurchaseUnits);
            var paypalOrderId = order.Id;
            var paypalOrderStatus = order.Status?.Value;
            if (auth == null)
            {
                // The create call did not already authorize: authorize it now (still server-side, no shopper step).
                var authorized = await WriteWithRetryAsync(() => _paypal.AuthorizeOrderAsync(order.Id!, $"esw-authz-{orderId}-{attempt}", card));
                RejectIfChallenge(authorized.Status, authorized.Links?.Select(l => l.Rel));
                auth = FirstAuthorization(authorized.PurchaseUnits);
                paypalOrderStatus = authorized.Status?.Value;
            }

            if (auth?.Id == null)
                throw new PaymentException(502, "NO_AUTHORIZATION", "PayPal did not return an authorization for this payment.");

            var held = PaymentHelpers.ParseMoney(auth.Amount);
            if (auth.Status != AuthorizationStatus.Created && auth.Status != AuthorizationStatus.Pending || held != p.Amount)
            {
                if (auth.Status == AuthorizationStatus.Created && held != p.Amount)
                {
                    // never hold a different amount than the order total
                    await TryVoidQuietly(auth.Id, orderId);
                }
                p.AuthAttempts++;
                await _db.SaveChangesAsync(ct);
                throw new PaymentException(402, "AUTHORIZATION_NOT_GRANTED",
                    $"PayPal did not authorize this payment (status {auth.Status?.Value ?? "unknown"}).");
            }

            p.PayPalOrderId = paypalOrderId;
            p.PayPalOrderStatus = paypalOrderStatus;
            p.AuthorizationId = auth.Id;
            p.AuthorizationStatus = auth.Status?.Value;
            p.AuthorizedAt = PaymentHelpers.ParseTime(auth.CreateTime) ?? DateTimeOffset.UtcNow;
            p.AuthorizationExpiresAt = PaymentHelpers.ParseTime(auth.ExpirationTime);
            p.PaymentInstrument = instrument;
            p.PaymentMethodId = paymentMethodId;
            p.State = OrderState.Authorized;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrder} authorization={Authorization}",
                orderId, p.PayPalOrderId, p.AuthorizationId);
            return await ViewAsync(p, ct);
        }
        catch (PayPalFailure f)
        {
            if (!f.OutcomeUnknown)
            {
                // a definitive refusal: a retry (e.g. another card) is a new attempt with a new PayPal request id
                p.AuthAttempts++;
                await _db.SaveChangesAsync(ct);
            }
            if (f.IsClientError && !f.OutcomeUnknown)
                throw new PaymentException(402, "PAYMENT_DECLINED", $"PayPal could not authorize the payment: {f.Describe()}", f.DebugId, f);
            throw PaymentHelpers.ToPaymentException(f, "authorizing the payment");
        }
    }

    private static void RejectIfChallenge(OrderStatus? status, IEnumerable<string?>? rels)
    {
        if (status == OrderStatus.PayerActionRequired
            || (rels?.Any(r => r == "payer-action" || r == "approve") ?? false))
            throw new PaymentException(409, "PAYER_ACTION_REQUIRED",
                "PayPal requires the shopper to approve this card payment in a browser. That round-trip is not supported by this API.");
    }

    private static AuthorizationWithAdditionalData? FirstAuthorization(IReadOnlyList<PurchaseUnit>? units)
        => units?.SelectMany(u => u.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>()).FirstOrDefault();

    private async Task TryVoidQuietly(string authorizationId, int orderId)
    {
        try { await _paypal.VoidAsync(authorizationId, $"esw-void-mismatch-{orderId}-{authorizationId}"); }
        catch (PayPalFailure f) { _logger.LogError("Could not void mismatching authorization {Auth} for order {OrderId}: {Status}", authorizationId, orderId, f.Status); }
    }

    // ---- POST /api/orders/{id}/fulfil -----------------------------------------------------------

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync(LockKey(orderId), ct);
        var p = await LoadPaymentAsync(orderId, null, ct);

        switch (p.State)
        {
            case OrderState.AwaitingPayment:
                throw new PaymentException(409, "NOT_AUTHORIZED", "The order has not been paid for yet; there is nothing to capture.");
            case OrderState.Cancelled:
                throw new PaymentException(409, "ORDER_CANCELLED", "The order was cancelled.");
            case OrderState.Fulfilled or OrderState.PartiallyRefunded or OrderState.Refunded:
                return await ViewAsync(p, ct);   // already fulfilled: same success, no second capture
        }

        try
        {
            var authId = p.AuthorizationId!;
            var auth = await _paypal.GetAuthorizationAsync(authId);
            var status = auth.Status;

            if (status == AuthorizationStatus.Captured || status == AuthorizationStatus.PartiallyCaptured)
            {
                await RecoverCaptureAsync(p, ct);   // captured earlier (e.g. connection dropped before we saved it)
                return await ViewAsync(p, ct);
            }
            if (status == AuthorizationStatus.Voided || status == AuthorizationStatus.Denied)
                throw new PaymentException(409, "AUTHORIZATION_NOT_USABLE",
                    $"PayPal reports the authorization as {status!.Value}. The funds are no longer held: cancel this order and ask the shopper to pay again.");

            var now = DateTimeOffset.UtcNow;
            var created = PaymentHelpers.ParseTime(auth.CreateTime) ?? p.AuthorizedAt ?? now;
            var expires = PaymentHelpers.ParseTime(auth.ExpirationTime) ?? p.AuthorizationExpiresAt;
            var age = now - created;
            string? renewalProblem = null;

            if (age >= MaxAuthorizationAge + TimeSpan.FromDays(1))
            {
                throw NotRenewable($"it was created {(int)age.TotalDays} days ago and PayPal cannot reauthorize an authorization after 29 days (30 from the original)");
            }
            if (age > HonorPeriod || (expires.HasValue && expires.Value <= now))
            {
                try { authId = await ReauthorizeAsync(p, authId, ct); }
                catch (PayPalFailure f) when (!f.OutcomeUnknown)
                {
                    renewalProblem = f.Describe();   // still try to capture: PayPal decides whether the old hold is honoured
                    _logger.LogWarning("Reauthorization of {Auth} for order {OrderId} refused: {Reason} debug_id={DebugId}", authId, orderId, renewalProblem, f.DebugId);
                }
            }

            CapturedPayment captured;
            try
            {
                captured = await CaptureAsync(p, authId);
            }
            catch (PayPalFailure f) when (f.IsClientError && renewalProblem == null && f.HasIssue("EXPIRED", "AUTHORIZATION", "AUTH"))
            {
                // PayPal says the hold went stale: renew it and capture once more
                authId = await ReauthorizeAsync(p, authId, ct);
                captured = await CaptureAsync(p, authId);
            }
            catch (PayPalFailure f) when (renewalProblem != null && f.IsClientError)
            {
                throw NotRenewable($"PayPal refused to renew it ({renewalProblem}) and then refused the capture ({f.Describe()})");
            }

            await StoreCaptureAsync(p, captured, ct);
            return await ViewAsync(p, ct);
        }
        catch (PayPalFailure f)
        {
            throw PaymentHelpers.ToPaymentException(f, "capturing the payment");
        }
    }

    private static PaymentException NotRenewable(string why)
        => new(409, "AUTHORIZATION_NOT_RENEWABLE",
            $"The payment authorization is stale and cannot be renewed: {why}. The money cannot be taken any more. " +
            "Cancel this order (POST /api/orders/{orderId}/cancel) and ask the shopper to place and pay for a new order.");

    private async Task<string> ReauthorizeAsync(OrderPayment p, string authId, CancellationToken ct)
    {
        var count = p.ReauthorizationCount;
        var renewed = await WriteWithRetryAsync(() => _paypal.ReauthorizeAsync(authId, $"esw-reauth-{p.OrderId}-{authId}-{count}", p.Currency, PaymentHelpers.Fmt(p.Amount)));
        p.AuthorizationId = renewed.Id ?? authId;
        p.AuthorizationStatus = renewed.Status?.Value ?? p.AuthorizationStatus;
        p.AuthorizationExpiresAt = PaymentHelpers.ParseTime(renewed.ExpirationTime) ?? p.AuthorizationExpiresAt;
        p.ReauthorizationCount++;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} authorization renewed: {Auth}", p.OrderId, p.AuthorizationId);
        return p.AuthorizationId;
    }

    private async Task<CapturedPayment> CaptureAsync(OrderPayment p, string authId)
    {
        var requestId = $"esw-cap-{p.OrderId}-{authId}";
        try
        {
            return await WriteWithRetryAsync(() => _paypal.CaptureAsync(authId, requestId, p.Currency, PaymentHelpers.Fmt(p.Amount), $"Order {p.OrderId}"));
        }
        catch (PayPalFailure f) when (f.IsConflictOrRejected)
        {
            // "already captured" and friends: if PayPal holds a capture for this authorization, that is the success
            var found = await FindCaptureAsync(p);
            if (found != null) return found;
            throw;
        }
    }

    /// <summary>PayPal's capture for this order's authorization, if one exists.</summary>
    private async Task<CapturedPayment?> FindCaptureAsync(OrderPayment p)
    {
        if (p.PayPalOrderId == null) return null;
        var order = await _paypal.GetOrderAsync(p.PayPalOrderId);
        var cap = order.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? Array.Empty<OrdersCapture>())
            .FirstOrDefault(c => c.Id != null && c.Status != CaptureStatus.Declined && c.Status != CaptureStatus.Failed);
        return cap?.Id == null ? null : await _paypal.GetCaptureAsync(cap.Id);
    }

    private async Task RecoverCaptureAsync(OrderPayment p, CancellationToken ct)
    {
        var cap = await FindCaptureAsync(p)
            ?? throw new PaymentException(502, "CAPTURE_NOT_FOUND", "PayPal reports the authorization as captured but no capture could be located; check PayPal.");
        await StoreCaptureAsync(p, cap, ct);
    }

    private async Task StoreCaptureAsync(OrderPayment p, CapturedPayment captured, CancellationToken ct)
    {
        if (captured.Status == CaptureStatus.Declined || captured.Status == CaptureStatus.Failed || captured.Id == null)
            throw new PaymentException(402, "CAPTURE_FAILED", $"PayPal did not capture the payment (status {captured.Status?.Value ?? "unknown"}).");

        var breakdown = captured.SellerReceivableBreakdown;
        if (breakdown?.PaypalFee == null || breakdown.NetAmount == null)
        {
            try { var again = await _paypal.GetCaptureAsync(captured.Id); breakdown = again.SellerReceivableBreakdown ?? breakdown; }
            catch (PayPalFailure) { /* fee/net are filled in later by the my-orders refresh */ }
        }

        p.CaptureId = captured.Id;
        ApplyCapture(p, captured.Status?.Value, captured.Amount, breakdown);
        p.CapturedAt ??= PaymentHelpers.ParseTime(captured.CreateTime) ?? DateTimeOffset.UtcNow;
        p.AuthorizationStatus = "CAPTURED";
        if (p.State == OrderState.Authorized) p.State = OrderState.Fulfilled;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} fulfilled: capture={Capture} status={Status}", p.OrderId, p.CaptureId, p.CaptureStatus);
    }

    private static void ApplyCapture(OrderPayment p, string? status, Money? amount, SellerReceivableBreakdown? breakdown)
    {
        p.CaptureStatus = status ?? p.CaptureStatus;
        p.CapturedAmount = PaymentHelpers.ParseMoney(amount) ?? p.CapturedAmount ?? p.Amount;
        var fee = PaymentHelpers.ParseMoney(breakdown?.PaypalFee);
        var net = PaymentHelpers.ParseMoney(breakdown?.NetAmount);
        if (fee.HasValue) p.PayPalFee = fee;
        if (net.HasValue) p.NetAmount = net;
    }

    // ---- POST /api/orders/{id}/cancel -----------------------------------------------------------

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync(LockKey(orderId), ct);
        var p = await LoadPaymentAsync(orderId, null, ct);

        switch (p.State)
        {
            case OrderState.Cancelled:
                return await ViewAsync(p, ct);
            case OrderState.Fulfilled or OrderState.PartiallyRefunded or OrderState.Refunded:
                throw new PaymentException(409, "ALREADY_FULFILLED", "The order was already fulfilled; the money was taken. Use the refunds endpoint instead.");
            case OrderState.AwaitingPayment:
                p.State = OrderState.Cancelled;   // nothing was ever held
                await _db.SaveChangesAsync(ct);
                return await ViewAsync(p, ct);
        }

        var authId = p.AuthorizationId!;
        try
        {
            try
            {
                await WriteWithRetryAsync(() => _paypal.VoidAsync(authId, $"esw-void-{orderId}-{authId}"));
            }
            catch (PayPalFailure f) when (f.IsConflictOrRejected || f.OutcomeUnknown)
            {
                var now = await _paypal.GetAuthorizationAsync(authId);   // settle against PayPal's record
                if (now.Status == AuthorizationStatus.Captured || now.Status == AuthorizationStatus.PartiallyCaptured)
                    throw new PaymentException(409, "ALREADY_CAPTURED", "The payment was already captured; use the refunds endpoint instead.");
                if (now.Status != AuthorizationStatus.Voided) throw;
            }
        }
        catch (PayPalFailure f)
        {
            throw PaymentHelpers.ToPaymentException(f, "releasing the held funds");
        }

        p.AuthorizationStatus = "VOIDED";
        p.State = OrderState.Cancelled;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} cancelled, authorization {Auth} voided", orderId, authId);
        return await ViewAsync(p, ct);
    }

    // ---- POST /api/orders/{id}/refunds ----------------------------------------------------------

    public async Task<RefundResult> RefundAsync(string buyerId, int orderId, RefundOrderRequest request, CancellationToken ct)
    {
        var key = request.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 100)
            throw new PaymentException(400, "IDEMPOTENCY_KEY_REQUIRED", "Supply an idempotencyKey (body field or Idempotency-Key header) of 1-100 characters.");
        decimal? requested = request.Amount.HasValue ? PaymentHelpers.Cents(request.Amount.Value) : null;
        if (request.Amount.HasValue && (requested <= 0 || requested != request.Amount.Value))
            throw new PaymentException(400, "INVALID_AMOUNT", "A refund amount must be positive and have at most two decimals.");

        using var _ = await _locks.AcquireAsync(LockKey(orderId), ct);
        var p = await LoadPaymentAsync(orderId, buyerId, ct);

        var existing = p.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        var attempt = 0;
        if (existing != null)
        {
            if (existing.CountsAgainstCapture())
            {
                if (requested.HasValue && requested.Value != existing.Amount)
                    throw new PaymentException(409, "IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a refund of a different amount.");
                if (existing.PayPalRefundId != null) return await ResultAsync(p, existing, ct);
                // row exists but PayPal's answer was never recorded: send again below under the same PayPal request id
            }
            else
            {
                // the earlier attempt definitively failed: this is a fresh attempt under the same caller key
                attempt = existing.Attempt + 1;
                _db.PaymentRefunds.Remove(existing);
                await _db.SaveChangesAsync(ct);
                await _db.Entry(p).Collection(x => x.Refunds).LoadAsync(ct);
                existing = null;
            }
        }

        if (existing == null)
        {
            if (p.CaptureId == null || p.State is OrderState.AwaitingPayment or OrderState.Authorized or OrderState.Cancelled)
                throw new PaymentException(409, "NOT_CAPTURED", "Only a fulfilled (captured) order can be refunded. Cancel it instead if it was not fulfilled.");
            var captured = p.CapturedAmount ?? p.Amount;
            var remaining = captured - p.RefundedOrPendingAmount();
            var amount = requested ?? remaining;
            if (amount <= 0 || amount > remaining)
                throw new PaymentException(422, "REFUND_EXCEEDS_CAPTURE",
                    $"Cannot refund {PaymentHelpers.Fmt(amount)} {p.Currency}: only {PaymentHelpers.Fmt(Math.Max(0, remaining))} of the {PaymentHelpers.Fmt(captured)} captured is still refundable.");
            existing = new PaymentRefund(key, amount) { Attempt = attempt };
            p.AddRefund(existing);
            await _db.SaveChangesAsync(ct);   // recorded before PayPal is asked, so the amount is reserved even if we crash mid-call
        }

        var customId = $"esw-refund-{orderId}-{PaymentHelpers.Hash(key, 16)}";
        var requestId = $"esw-refund-{orderId}-{PaymentHelpers.Hash(key, 24)}-{existing.Attempt}";
        try
        {
            Refund refund;
            try
            {
                refund = await WriteWithRetryAsync(() => _paypal.RefundAsync(p.CaptureId!, requestId, p.Currency, PaymentHelpers.Fmt(existing.Amount), customId));
            }
            catch (PayPalFailure f) when (f.OutcomeUnknown || f.IsConflictOrRejected)
            {
                var found = await FindRefundAsync(p, customId);   // matched on the key we sent, never "the first refund"
                if (found == null) throw;
                refund = found;
            }

            existing.PayPalRefundId = refund.Id;
            existing.Status = refund.Status?.Value ?? "PENDING";
            if (!existing.CountsAgainstCapture()) throw new PaymentException(422, "REFUND_FAILED", $"PayPal could not complete the refund (status {existing.Status}).");
            RecomputeRefundState(p);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} refund {Refund} {Amount} status={Status}", orderId, existing.PayPalRefundId, existing.Amount, existing.Status);
            return await ResultAsync(p, existing, ct);
        }
        catch (PayPalFailure f)
        {
            if (!f.OutcomeUnknown)
            {
                existing.Status = "REJECTED";   // definitive: stops counting against the captured amount
                await _db.SaveChangesAsync(ct);
            }
            throw PaymentHelpers.ToPaymentException(f, "refunding the payment");
        }
        catch (PaymentException) when (existing.Status is "FAILED" or "CANCELLED")
        {
            await _db.SaveChangesAsync(ct);
            throw;
        }
    }

    private async Task<Refund?> FindRefundAsync(OrderPayment p, string customId)
    {
        if (p.CaptureId == null) return null;
        var cap = await _paypal.GetOrderAsync(p.PayPalOrderId!);
        var match = cap.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? Array.Empty<Refund>())
            .FirstOrDefault(r => r.CustomId == customId && r.Id != null);
        return match?.Id == null ? null : await _paypal.GetRefundAsync(match.Id);
    }

    private static void RecomputeRefundState(OrderPayment p)
    {
        var captured = p.CapturedAmount ?? p.Amount;
        var refunded = p.RefundedOrPendingAmount();
        if (refunded <= 0) return;
        p.State = refunded >= captured ? OrderState.Refunded : OrderState.PartiallyRefunded;
    }

    private async Task<RefundResult> ResultAsync(OrderPayment p, PaymentRefund r, CancellationToken ct) => new()
    {
        RefundId = r.PayPalRefundId ?? "",
        Status = r.Status,
        Amount = r.Amount,
        IdempotencyKey = r.IdempotencyKey,
        Order = await ViewAsync(p, ct)
    };

    /// <summary>One write, re-sent once under the same PayPal request id when its outcome is unknown (PayPal answers with the original).</summary>
    private static async Task<T> WriteWithRetryAsync<T>(Func<Task<T>> write)
    {
        try { return await write(); }
        catch (PayPalFailure f) when (f.OutcomeUnknown) { return await write(); }
    }
}
