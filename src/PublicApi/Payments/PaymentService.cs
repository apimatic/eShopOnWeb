using System;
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

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Authorize, capture (fulfil), void (cancel) and refund — each separately invocable and repeat-safe.</summary>
public class PaymentService
{
    // PayPal honours an authorization for 3 days; reauthorization is allowed from day 4 and no later than day 29.
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan ReauthorizeUntil = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _gateway;
    private readonly PayPalSettings _settings;
    private readonly PaymentLocks _locks;
    private readonly TimeProvider _time;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway gateway, PayPalSettings settings, PaymentLocks locks, ILogger<PaymentService> logger, TimeProvider? time = null)
    {
        _db = db;
        _gateway = gateway;
        _settings = settings;
        _locks = locks;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    private async Task<Order> LoadOrderAsync(int orderId, string? ownerOrNullForOperator, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Another shopper's order is indistinguishable from a missing one.
        if (order == null || (ownerOrNullForOperator != null && order.BuyerId != ownerOrNullForOperator))
            throw new PaymentException(404, "not_found", "Order not found.");
        return order;
    }

    private Task<Payment?> LoadPaymentAsync(int orderId, CancellationToken ct) =>
        _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

    private Task Save() => _db.SaveChangesAsync(CancellationToken.None);

    private async Task<OrderView> ViewAsync(Order order, Payment? payment)
    {
        string? publicMethod = null;
        if (payment?.PaymentMethodId != null) publicMethod = payment.PaymentMethodId;
        await Task.CompletedTask;
        return OrderView.From(order, payment, _settings.CurrencyCode);
    }

    // ------------------------------------------------------------------ pay (authorize)

    public Task<OrderView> PayAsync(string buyerId, int orderId, CardInput? card, string? paymentMethodId, CancellationToken ct) =>
        _locks.RunAsync($"order:{orderId}", async () =>
        {
            var order = await LoadOrderAsync(orderId, buyerId, ct);
            if (card == null && string.IsNullOrWhiteSpace(paymentMethodId))
                throw new PaymentException(400, "missing_payment_source", "Provide card details or a saved paymentMethodId.");
            if (card != null && !string.IsNullOrWhiteSpace(paymentMethodId))
                throw new PaymentException(400, "ambiguous_payment_source", "Provide either card details or a saved paymentMethodId, not both.");

            var payment = await LoadPaymentAsync(orderId, ct);

            if (order.Status == OrderStatus.Cancelled) throw new PaymentException(409, "order_cancelled", "The order was cancelled.");
            if (order.Status == OrderStatus.Legacy) throw new PaymentException(409, "not_payable", "This order was not placed through the payment API.");

            // A repeat (double-click, retry): the order already holds an authorization — that is the answer.
            if (payment is { State: PaymentState.Authorized or PaymentState.Captured })
                return await ViewAsync(order, payment);

            var total = order.Total();
            if (total <= 0) throw new PaymentException(422, "zero_total", "The order total must be greater than zero.");
            if (decimal.Round(total, _settings.CurrencyDecimals) != total)
                throw new PaymentException(422, "amount_precision", $"The order total cannot be expressed in {_settings.CurrencyCode} to the cent.");

            // The saved card must be one of THIS shopper's, still live.
            string? vaultId = null;
            if (!string.IsNullOrWhiteSpace(paymentMethodId))
            {
                var method = await _db.PaymentMethods.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.PublicId == paymentMethodId && m.BuyerId == buyerId && m.DeletedAt == null, ct);
                if (method == null) throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
                vaultId = method.VaultId;
            }

            if (payment == null)
            {
                payment = new Payment { OrderId = orderId, BuyerId = order.BuyerId, Currency = _settings.CurrencyCode, Amount = total, Attempt = 1, State = PaymentState.Pending };
                _db.Payments.Add(payment);
                await Save();
            }
            payment.Amount = total;

            // Settle an earlier attempt whose outcome we never learned: ask PayPal before doing anything new.
            if (payment.PayPalOrderId != null)
            {
                var existing = await _gateway.GetOrderAsync(payment.PayPalOrderId, ct);
                if (existing?.Authorization is { } a && a.Status is not ("DENIED" or "VOIDED") && (a.Amount == null || a.Amount == total))
                {
                    await RecordAuthorizationAsync(order, payment, a, paymentMethodId);
                    return await ViewAsync(order, payment);
                }
                if (existing is { Status: "PAYER_ACTION_REQUIRED" })
                    await FailAttemptAsync(payment, null);
                else if (existing == null || existing.Authorization == null)
                    await FailAttemptAsync(payment, null); // nothing held: start over with a fresh PayPal order
            }

            if (payment.PayPalOrderId == null)
            {
                var created = await Guarded(payment, () => _gateway.CreateOrderAsync(total, $"eshop-order-{orderId}-{payment.KeySalt}", $"eshop-{payment.KeySalt}-a{payment.Attempt}-create", ct), failAttempt: true);
                payment.PayPalOrderId = created.Id;
                await Save();
            }

            PayPalOrderResult result = await Guarded(payment, () => _gateway.AuthorizeOrderAsync(payment.PayPalOrderId!, card, vaultId, $"eshop-{payment.KeySalt}-a{payment.Attempt}-auth", ct), failAttempt: true);

            if (result.Status == "PAYER_ACTION_REQUIRED")
            {
                await FailAttemptAsync(payment, null);
                throw new PaymentException(409, "payer_action_required", "PayPal requires the shopper to approve this payment in a browser (for example 3-D Secure); this API does not support that flow.");
            }

            var auth = result.Authorization;
            if (auth == null)
            {
                // The response did not show the authorization: read the order back before deciding.
                var again = await _gateway.GetOrderAsync(payment.PayPalOrderId!, ct);
                auth = again?.Authorization;
                if (auth == null)
                {
                    payment.State = PaymentState.Unknown;
                    await Save();
                    throw new PaymentException(502, "authorization_unknown", "PayPal did not confirm an authorization; the outcome is unknown. Retry to re-check.", outcomeUnknown: true);
                }
            }
            if (auth.Status is "DENIED")
            {
                await FailAttemptAsync(payment, null);
                throw new PaymentException(402, "payment_declined", "The card payment was declined.");
            }
            if (auth.Amount != null && auth.Amount != total)
            {
                payment.State = PaymentState.Unknown;
                await Save();
                _logger.LogError("Order {OrderId}: PayPal authorization {AuthorizationId} amount differs from the order total", orderId, auth.Id);
                throw new PaymentException(502, "amount_mismatch", "PayPal authorized a different amount than the order total; the hold needs operator review.", outcomeUnknown: true);
            }

            await RecordAuthorizationAsync(order, payment, auth, paymentMethodId);
            return await ViewAsync(order, payment);
        });

    private async Task RecordAuthorizationAsync(Order order, Payment payment, PayPalAuthorization auth, string? paymentMethodId)
    {
        payment.State = PaymentState.Authorized;
        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status;
        payment.AuthorizedAt = auth.CreatedAt ?? _time.GetUtcNow();
        payment.AuthorizationExpiresAt = auth.ExpiresAt;
        if (paymentMethodId != null) payment.PaymentMethodId = paymentMethodId;
        payment.UpdatedAt = _time.GetUtcNow();
        order.SetStatus(OrderStatus.Authorized);
        await Save();
        _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId} ({Status})", order.Id, payment.PayPalOrderId, auth.Id, auth.Status);
    }

    private async Task FailAttemptAsync(Payment payment, string? debugId)
    {
        payment.Attempt++;
        payment.PayPalOrderId = null;
        payment.State = PaymentState.Pending;
        payment.LastDebugId = debugId ?? payment.LastDebugId;
        await Save();
    }

    /// <summary>Runs a PayPal write; on a definite refusal the attempt is closed, on an unknown outcome the state says so.</summary>
    private async Task<T> Guarded<T>(Payment payment, Func<Task<T>> call, bool failAttempt)
    {
        try
        {
            return await call();
        }
        catch (PaymentException ex)
        {
            payment.LastDebugId = ex.DebugId ?? payment.LastDebugId;
            if (ex.OutcomeUnknown) { payment.State = PaymentState.Unknown; await Save(); }
            else if (failAttempt) await FailAttemptAsync(payment, ex.DebugId);
            else await Save();
            throw;
        }
    }

    // ------------------------------------------------------------------ fulfil (capture)

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken ct) =>
        _locks.RunAsync($"order:{orderId}", async () =>
        {
            var order = await LoadOrderAsync(orderId, null, ct);
            var payment = await LoadPaymentAsync(orderId, ct);
            if (order.Status == OrderStatus.Cancelled) throw new PaymentException(409, "order_cancelled", "The order was cancelled.");
            if (payment is { State: PaymentState.Captured })
            {
                if (order.Status != OrderStatus.Fulfilled) { order.SetStatus(OrderStatus.Fulfilled); await Save(); }
                return await ViewAsync(order, payment); // repeat: already captured
            }
            if (payment == null || payment.State != PaymentState.Authorized || payment.AuthorizationId == null)
                throw new PaymentException(409, "not_authorized", "The order has no authorized payment to capture. The shopper must pay first.");

            var auth = await _gateway.GetAuthorizationAsync(payment.AuthorizationId, ct);

            if (auth.Status is "VOIDED" or "DENIED" or "EXPIRED")
                throw Expired(order, payment, auth, $"PayPal reports the authorization as {auth.Status}.");

            var now = _time.GetUtcNow();
            var created = auth.CreatedAt ?? payment.AuthorizedAt ?? now;
            var age = now - created;
            var captured = auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED";

            if (!captured && (age > HonorPeriod))
            {
                // Stale hold: renew it rather than failing the fulfilment.
                if (age >= ReauthorizeUntil || (auth.ExpiresAt is { } exp && exp <= now))
                    throw Expired(order, payment, auth, $"The authorization is {Math.Floor(age.TotalDays)} days old and PayPal no longer allows reauthorizing it.");
                try
                {
                    var renewed = await _gateway.ReauthorizeAsync(payment.AuthorizationId, $"eshop-{payment.KeySalt}-reauth-{payment.ReauthorizationCount + 1}", ct);
                    payment.AuthorizationId = renewed.Id;
                    payment.AuthorizationStatus = renewed.Status;
                    payment.AuthorizedAt = renewed.CreatedAt ?? now;
                    payment.AuthorizationExpiresAt = renewed.ExpiresAt ?? payment.AuthorizationExpiresAt;
                    payment.ReauthorizationCount++;
                    await Save();
                    _logger.LogInformation("Order {OrderId}: authorization reauthorized, now {AuthorizationId}", orderId, renewed.Id);
                }
                catch (PaymentException ex) when (ex.Refused)
                {
                    payment.LastDebugId = ex.DebugId ?? payment.LastDebugId;
                    await Save();
                    throw Expired(order, payment, auth, $"PayPal refused to reauthorize the hold ({ex.Code}).", ex.DebugId);
                }
            }

            PayPalCapture capture;
            try
            {
                // The same request id every time: a replay after a lost answer returns the original capture.
                capture = await _gateway.CaptureAsync(payment.AuthorizationId, payment.Amount, $"eshop-{payment.KeySalt}-cap", ct);
            }
            catch (PaymentException ex) when (ex.Refused)
            {
                payment.LastDebugId = ex.DebugId ?? payment.LastDebugId;
                await Save();
                var latest = await SafeGetAuthorization(payment.AuthorizationId, ct);
                if (latest is { Status: "VOIDED" or "DENIED" or "EXPIRED" } || (latest?.ExpiresAt is { } e && e <= now))
                    throw Expired(order, payment, latest ?? auth, $"PayPal refused the capture ({ex.Code}); the authorization is no longer usable.", ex.DebugId);
                throw;
            }

            if (capture.Status is "DECLINED" or "FAILED")
                throw new PaymentException(422, "capture_declined", $"PayPal reports the capture as {capture.Status}; the order stays authorized.");

            payment.State = PaymentState.Captured;
            payment.CaptureId = capture.Id;
            payment.CaptureStatus = capture.Status;
            payment.CapturedAmount = capture.Amount ?? payment.Amount;
            payment.PayPalFee = capture.Fee;
            payment.NetAmount = capture.Net;
            payment.CapturedAt = now;
            payment.UpdatedAt = now;
            order.SetStatus(OrderStatus.Fulfilled);
            await Save();
            _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} ({Status}) fee={Fee} net={Net}", orderId, capture.Id, capture.Status, capture.Fee, capture.Net);
            return await ViewAsync(order, payment);
        });

    private async Task<PayPalAuthorization?> SafeGetAuthorization(string id, CancellationToken ct)
    {
        try { return await _gateway.GetAuthorizationAsync(id, ct); }
        catch (PaymentException) { return null; }
    }

    private static PaymentException Expired(Order order, Payment payment, PayPalAuthorization auth, string reason, string? debugId = null) =>
        new(409, "authorization_not_renewable",
            $"Order {order.Id} cannot be fulfilled: {reason} Authorization {payment.AuthorizationId} (status {auth.Status}) can no longer be captured or renewed. " +
            "Cancel this order (releasing any remaining hold) and ask the shopper to place and pay for a new order." +
            (debugId != null ? $" PayPal debug id: {debugId}." : ""), debugId);

    // ------------------------------------------------------------------ cancel (void)

    public Task<OrderView> CancelAsync(int orderId, CancellationToken ct) =>
        _locks.RunAsync($"order:{orderId}", async () =>
        {
            var order = await LoadOrderAsync(orderId, null, ct);
            var payment = await LoadPaymentAsync(orderId, ct);
            if (order.Status == OrderStatus.Cancelled) return await ViewAsync(order, payment); // repeat
            if (order.Status == OrderStatus.Fulfilled || payment is { State: PaymentState.Captured })
                throw new PaymentException(409, "already_fulfilled", "The order was already fulfilled; money was taken. Refund it instead of cancelling.");

            // An earlier pay attempt of unknown outcome may still hold funds: find out before cancelling.
            if (payment != null && payment.State != PaymentState.Authorized && payment.State != PaymentState.Voided && payment.PayPalOrderId != null)
            {
                var existing = await _gateway.GetOrderAsync(payment.PayPalOrderId, ct);
                if (existing?.Authorization is { } a && a.Status is not ("DENIED" or "VOIDED"))
                    await RecordAuthorizationAsync(order, payment, a, null);
            }

            if (payment is { State: PaymentState.Authorized, AuthorizationId: not null })
            {
                try
                {
                    var voided = await _gateway.VoidAsync(payment.AuthorizationId, $"eshop-{payment.KeySalt}-void", ct);
                    payment.VoidStatus = voided.Status;
                }
                catch (PaymentException ex)
                {
                    var latest = await SafeGetAuthorization(payment.AuthorizationId, ct);
                    if (latest is { Status: "VOIDED" }) payment.VoidStatus = latest.Status; // the void took effect
                    else if (latest is { Status: "CAPTURED" or "PARTIALLY_CAPTURED" })
                        throw new PaymentException(409, "already_captured", "PayPal reports the authorization as captured; refund instead of cancelling.", ex.DebugId);
                    else
                    {
                        payment.LastDebugId = ex.DebugId ?? payment.LastDebugId;
                        await Save();
                        throw;
                    }
                }
                payment.State = PaymentState.Voided;
                payment.UpdatedAt = _time.GetUtcNow();
                _logger.LogInformation("Order {OrderId}: authorization {AuthorizationId} voided", orderId, payment.AuthorizationId);
            }
            else if (payment != null && payment.State is PaymentState.Pending or PaymentState.Unknown)
            {
                payment.State = PaymentState.Voided;
            }

            order.SetStatus(OrderStatus.Cancelled);
            await Save();
            return await ViewAsync(order, payment);
        });

    // ------------------------------------------------------------------ refunds

    public record RefundOutcome(string RefundId, RefundView Refund, OrderView Order, bool Replayed);

    public Task<RefundOutcome> RefundAsync(string buyerId, int orderId, string? idempotencyKey, decimal? amount, CancellationToken ct) =>
        _locks.RunAsync($"order:{orderId}", async () =>
        {
            var order = await LoadOrderAsync(orderId, buyerId, ct);
            if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128 || !Regex.IsMatch(idempotencyKey, @"^[\x21-\x7E]+$"))
                throw new PaymentException(400, "invalid_idempotency_key", "idempotencyKey is required (1-128 printable characters, no spaces).");
            var payment = await LoadPaymentAsync(orderId, ct);
            if (payment is not { State: PaymentState.Captured } || payment.CaptureId == null)
                throw new PaymentException(409, "not_captured", "Only a fulfilled (captured) order can be refunded.");
            if (amount is { } a0 && (a0 <= 0 || decimal.Round(a0, _settings.CurrencyDecimals) != a0))
                throw new PaymentException(422, "invalid_amount", $"Refund amount must be positive and expressible in {_settings.CurrencyCode}.");

            var requestId = $"eshop-{payment.KeySalt}-ref-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey))).ToLowerInvariant()[..32];
            var refund = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);
            var replayed = refund != null;

            if (refund != null)
            {
                if (amount != null && amount != refund.Amount)
                    throw new PaymentException(409, "idempotency_key_reused", "This idempotency key was already used for a refund of a different amount.");
                if (refund.RefundId != null)
                    return new RefundOutcome(refund.RefundId, ToView(refund), await ViewAsync(order, payment), true);
                // An earlier call ended without an answer: the same request id makes PayPal return the original refund.
            }
            else
            {
                var remaining = (payment.CapturedAmount ?? payment.Amount) - PaymentView.Refunded(payment);
                var wanted = amount ?? remaining;
                if (wanted <= 0) throw new PaymentException(422, "nothing_to_refund", "The captured amount has already been refunded.");
                if (wanted > remaining) throw new PaymentException(422, "refund_exceeds_captured", $"Only {remaining} {payment.Currency} remains refundable on this order.");
                refund = new PaymentRefund { PaymentId = payment.Id, IdempotencyKey = idempotencyKey, PayPalRequestId = requestId, Amount = wanted };
                payment.Refunds.Add(refund);
                await Save();
            }

            PayPalRefund result;
            try
            {
                result = await _gateway.RefundAsync(payment.CaptureId, refund.Amount, refund.PayPalRequestId, ct);
            }
            catch (PaymentException ex) when (ex.Refused)
            {
                // A definite refusal frees the amount again (a replayed unknown that PayPal now refuses too).
                _db.PaymentRefunds.Remove(refund);
                payment.Refunds.Remove(refund);
                payment.LastDebugId = ex.DebugId ?? payment.LastDebugId;
                await Save();
                try
                {
                    var cap = await _gateway.GetCaptureAsync(payment.CaptureId, ct);
                    _logger.LogWarning("Order {OrderId}: refund refused ({Code}); PayPal capture {CaptureId} is {Status}, amount {Amount}", orderId, ex.Code, payment.CaptureId, cap?.Status, cap?.Amount);
                }
                catch (PaymentException) { }
                throw;
            }
            // Unknown outcome: the row stays (counted as refunded, REQUESTED) and a retry under the same key settles it.

            refund.RefundId = result.Id;
            refund.Status = result.Status;
            refund.PayPalFee = result.Fee;
            refund.NetAmount = result.Net;
            payment.UpdatedAt = _time.GetUtcNow();
            await Save();
            _logger.LogInformation("Order {OrderId}: refund {RefundId} of {Amount} {Currency} ({Status})", orderId, result.Id, refund.Amount, payment.Currency, result.Status);
            return new RefundOutcome(result.Id, ToView(refund), await ViewAsync(order, payment), replayed);
        });

    private static RefundView ToView(PaymentRefund r) => new(r.RefundId, r.IdempotencyKey, r.Amount, r.Status, r.PayPalFee, r.NetAmount, r.CreatedAt);
}
