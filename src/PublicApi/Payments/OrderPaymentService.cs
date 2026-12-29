using System;
using System.Collections.Generic;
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

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PayRequestInput(CardInput? Card, string? PaymentMethodId);

/// <summary>Authorize / capture / void / refund for eShop orders, with the PayPal-owned state kept on <see cref="OrderPayment"/>.</summary>
public class OrderPaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthAge = TimeSpan.FromDays(29);
    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly SavedCardService _cards;
    private readonly KeyedLocks _locks;
    private readonly PayPalSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, IPayPalGateway paypal, SavedCardService cards, KeyedLocks locks,
        IOptions<PayPalSettings> settings, TimeProvider clock, ILogger<OrderPaymentService> logger)
    {
        _db = db; _paypal = paypal; _cards = cards; _locks = locks; _settings = settings.Value; _clock = clock; _logger = logger;
    }

    private string Currency => _settings.CurrencyCode;

    private async Task<(Order order, OrderPayment? payment)> LoadAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order == null || (buyerId != null && order.BuyerId != buyerId)) throw PaymentException.NotFound("The order");
        var payment = await _db.OrderPayments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        return (order, payment);
    }

    // ------------------------------------------------------------------ pay (authorize)

    public Task<OrderPayment> PayAsync(string buyerId, int orderId, PayRequestInput input, CancellationToken ct) =>
        _locks.RunAsync($"order:{orderId}", async () =>
        {
            var (order, payment) = await LoadAsync(orderId, buyerId, ct);

            if (order.Status == OrderStatus.Cancelled) throw PaymentException.Conflict("The order was cancelled.", "order_cancelled");
            if (order.Status != OrderStatus.AwaitingPayment)
                return payment!; // already authorized (or beyond): a repeat is answered with what is there, never a second hold

            // Resolve the funding source before anything is sent.
            string? vaultId = null;
            if (input.PaymentMethodId != null && input.Card != null)
                throw PaymentException.Invalid("Provide either card details or a paymentMethodId, not both.");
            if (input.PaymentMethodId != null)
            {
                var saved = await _cards.FindOwnedAsync(buyerId, input.PaymentMethodId, ct) ?? throw PaymentException.NotFound("The saved card");
                vaultId = saved.VaultId;
            }
            else if (input.Card == null) throw PaymentException.Invalid("Provide card details or a paymentMethodId.");
            else CardValidator.Validate(input.Card);

            var amount = MoneyFormat.Round(order.Total(), Currency);
            if (amount <= 0) throw PaymentException.Invalid("The order total must be positive.");

            if (payment == null)
            {
                payment = new OrderPayment { OrderId = order.Id, BuyerId = buyerId, Currency = Currency, Amount = amount };
                _db.OrderPayments.Add(payment);
                await _db.SaveChangesAsync(ct);
            }

            // A previous attempt may have created the PayPal order and then lost the answer: read before sending again.
            if (payment.PayPalOrderId != null && payment.AuthorizationId == null)
            {
                var found = await _paypal.FindAuthorizationAsync(payment.PayPalOrderId, ct);
                if (found != null) return await RecordAuthorizationAsync(order, payment, found, ct);
            }

            var requestId = $"{payment.Reference}-auth-{payment.AttemptNo}";
            AuthorizationResult result;
            try
            {
                result = await _paypal.AuthorizeAsync(requestId, order.Id.ToString(), amount, payment.Currency, vaultId, input.Card, ct);
            }
            catch (PaymentException ex) when (!ex.OutcomeUnknown)
            {
                payment.AttemptNo++; // definitive refusal: the next try is a new attempt
                await _db.SaveChangesAsync(ct);
                throw;
            }
            if (!string.IsNullOrEmpty(result.PayPalOrderId)) payment.PayPalOrderId = result.PayPalOrderId;
            if (result.AuthorizationId == null || result.Amount != amount)
            {
                payment.AttemptNo++;
                await _db.SaveChangesAsync(ct);
                throw new PaymentException(422, "authorization_declined", "The card could not be authorized.");
            }
            return await RecordAuthorizationAsync(order, payment, result, ct);
        }, ct);

    private async Task<OrderPayment> RecordAuthorizationAsync(Order order, OrderPayment p, AuthorizationResult r, CancellationToken ct)
    {
        p.PayPalOrderId = r.PayPalOrderId;
        p.AuthorizationId = r.AuthorizationId;
        p.AuthorizationStatus = r.AuthorizationStatus;
        p.AuthorizationExpiresAt = r.ExpiresAt;
        p.AuthorizedAt = _clock.GetUtcNow();
        p.CardBrand = r.CardBrand ?? p.CardBrand;
        p.CardLastDigits = r.CardLastDigits ?? p.CardLastDigits;
        order.MarkStatus(OrderStatus.Authorized);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} authorized (authorization {AuthorizationId})", order.Id, p.AuthorizationId);
        return p;
    }

    // ------------------------------------------------------------------ fulfil (capture)

    public Task<OrderPayment> FulfilAsync(int orderId, CancellationToken ct) =>
        _locks.RunAsync($"order:{orderId}", async () =>
        {
            var (order, payment) = await LoadAsync(orderId, null, ct);
            if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            {
                await RefreshCaptureAsync(payment!, ct); // repeat: the record already in that state is the answer
                return payment!;
            }
            if (order.Status != OrderStatus.Authorized || payment?.AuthorizationId == null)
                throw PaymentException.Conflict($"The order is {order.Status} and cannot be fulfilled; only an authorized order can.", "invalid_state");

            var now = _clock.GetUtcNow();
            var age = now - (payment.AuthorizedAt ?? now);
            if (age > MaxReauthAge || (payment.AuthorizationExpiresAt is { } exp && exp < now))
                throw NotRenewable(payment, "the authorization has expired");

            // Past the 3-day honor period the hold must be renewed first.
            if (age >= HonorPeriod && !payment.Reauthorized) await TryReauthorizeAsync(payment, ct);

            CaptureInfo capture;
            try
            {
                capture = await CaptureOnceAsync(order, payment, ct);
            }
            catch (PaymentException ex) when (!ex.OutcomeUnknown && ex.StatusCode is 400 or 409 or 422 && !payment.Reauthorized && age >= HonorPeriod - TimeSpan.FromDays(1))
            {
                // The hold went stale: renew it and capture once more.
                await TryReauthorizeAsync(payment, ct);
                capture = await CaptureOnceAsync(order, payment, ct);
            }

            payment.CaptureId = capture.Id;
            payment.CaptureStatus = capture.Status;
            payment.CapturedAmount = capture.Amount ?? payment.Amount;
            payment.PayPalFee = capture.Fee;
            payment.NetAmount = capture.Net;
            payment.CapturedAt = _clock.GetUtcNow();
            payment.AuthorizationStatus = "CAPTURED";
            order.MarkStatus(OrderStatus.Fulfilled);
            await _db.SaveChangesAsync(ct);
            await RefreshCaptureAsync(payment, ct);
            _logger.LogInformation("Order {OrderId} fulfilled (capture {CaptureId})", order.Id, payment.CaptureId);
            return payment;
        }, ct);

    private async Task<CaptureInfo> CaptureOnceAsync(Order order, OrderPayment payment, CancellationToken ct)
    {
        var amount = payment.Amount;
        try
        {
            var c = await _paypal.CaptureAsync(payment.AuthorizationId!, $"{payment.Reference}-capture", amount, payment.Currency, ct);
            if (c.Status is "DECLINED" or "FAILED") throw new PaymentException(422, "capture_declined", "PayPal declined the capture.");
            return c;
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            // Dropped call: ask PayPal whether this capture happened.
            var found = payment.PayPalOrderId == null ? null : await _paypal.FindCaptureAsync(payment.PayPalOrderId, amount, ct);
            if (found != null) return found;
            throw;
        }
    }

    private async Task RefreshCaptureAsync(OrderPayment payment, CancellationToken ct)
    {
        if (payment.CaptureId == null) return;
        if (payment.PayPalFee != null && payment.NetAmount != null && payment.CaptureStatus is not "PENDING") return;
        try
        {
            var c = await _paypal.GetCaptureAsync(payment.CaptureId, ct);
            payment.CaptureStatus = c.Status;
            payment.PayPalFee = c.Fee ?? payment.PayPalFee;
            payment.NetAmount = c.Net ?? payment.NetAmount;
            await _db.SaveChangesAsync(ct);
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning("Could not refresh capture {CaptureId}: {Message}", payment.CaptureId, ex.Message);
        }
    }

    private async Task TryReauthorizeAsync(OrderPayment payment, CancellationToken ct)
    {
        try
        {
            var a = await _paypal.ReauthorizeAsync(payment.AuthorizationId!, $"{payment.Reference}-reauth", payment.Amount, payment.Currency, ct);
            if (!string.IsNullOrEmpty(a.Id)) payment.AuthorizationId = a.Id;
            payment.AuthorizationExpiresAt = a.ExpiresAt ?? payment.AuthorizationExpiresAt;
            payment.AuthorizationStatus = a.Status;
            payment.Reauthorized = true;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorization renewed", payment.OrderId);
        }
        catch (PaymentException ex) when (!ex.OutcomeUnknown && ex.StatusCode is >= 400 and < 500)
        {
            throw NotRenewable(payment, $"PayPal refused to renew it ({ex.Issue ?? ex.Message})", ex);
        }
    }

    private static PaymentException NotRenewable(OrderPayment p, string why, PaymentException? inner = null) =>
        new(409, "authorization_not_renewable",
            $"The authorization for order {p.OrderId} is stale and cannot be renewed: {why}. Cancel this order and ask the shopper to place a new one and pay again.",
            inner?.DebugId, issue: inner?.Issue, inner: inner);

    // ------------------------------------------------------------------ cancel (void)

    public Task<OrderPayment?> CancelAsync(int orderId, CancellationToken ct) =>
        _locks.RunAsync($"order:{orderId}", async () =>
        {
            var (order, payment) = await LoadAsync(orderId, null, ct);
            if (order.Status == OrderStatus.Cancelled) return payment;
            if (order.Status == OrderStatus.AwaitingPayment && (payment?.AuthorizationId == null))
            {
                order.MarkStatus(OrderStatus.Cancelled);
                await _db.SaveChangesAsync(ct);
                return payment;
            }
            if (order.Status != OrderStatus.Authorized || payment?.AuthorizationId == null)
                throw PaymentException.Conflict($"The order is {order.Status}; only an unfulfilled order can be cancelled (use a refund after fulfilment).", "invalid_state");

            try
            {
                var v = await _paypal.VoidAsync(payment.AuthorizationId, $"{payment.Reference}-void", ct);
                payment.VoidStatus = v.Status ?? "VOIDED";
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown || ex.StatusCode is 409 or 422)
            {
                var read = await _paypal.GetAuthorizationAsync(payment.AuthorizationId, ct);
                if (read.Status != "VOIDED") throw;
                payment.VoidStatus = "VOIDED";
            }
            payment.AuthorizationStatus = "VOIDED";
            order.MarkStatus(OrderStatus.Cancelled);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} cancelled; authorization voided", order.Id);
            return payment;
        }, ct);

    // ------------------------------------------------------------------ refund

    public Task<OrderRefund> RefundAsync(string buyerId, int orderId, decimal? amount, string idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 100)
            throw PaymentException.Invalid("An idempotency key of 1-100 characters is required.");
        return _locks.RunAsync($"order:{orderId}", async () =>
        {
            var (order, payment) = await LoadAsync(orderId, buyerId, ct);
            var existing = payment?.Refunds.FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);
            if (existing != null)
            {
                if (amount != null && MoneyFormat.Round(amount.Value, existing.Currency) != existing.Amount)
                    throw PaymentException.Conflict("This idempotency key was already used for a different refund amount.", "idempotency_key_reused");
                if (existing.PayPalRefundId != null) return existing; // a repeat: the stored refund is the answer
                return await SendRefundAsync(order, payment!, existing, ct); // an earlier send lost its answer: same PayPal request id
            }

            if (payment?.CaptureId == null || order.Status is not (OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded))
                throw PaymentException.Conflict($"The order is {order.Status}; only a fulfilled order with a captured payment can be refunded.", "invalid_state");

            var captured = payment.CapturedAmount ?? payment.Amount;
            var remaining = captured - payment.RefundedAmount;
            var requested = MoneyFormat.Round(amount ?? remaining, payment.Currency);
            if (requested <= 0) throw PaymentException.Invalid("The refund amount must be positive.");
            if (requested > remaining)
                throw new PaymentException(422, "refund_exceeds_capture", $"At most {remaining.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} {payment.Currency} can still be refunded.");

            // Reserve the amount locally before sending, so concurrent or retried requests can never refund beyond the capture.
            var refund = new OrderRefund { OrderPaymentId = payment.Id, OrderId = order.Id, IdempotencyKey = idempotencyKey, Amount = requested, Currency = payment.Currency };
            payment.Refunds.Add(refund);
            payment.RefundedAmount += requested;
            await _db.SaveChangesAsync(ct);
            return await SendRefundAsync(order, payment, refund, ct);
        }, ct);
    }

    private async Task<OrderRefund> SendRefundAsync(Order order, OrderPayment payment, OrderRefund refund, CancellationToken ct)
    {
        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payment.Reference + "|" + refund.IdempotencyKey))).ToLowerInvariant()[..32];
        RefundInfo info;
        try
        {
            info = await _paypal.RefundAsync(payment.CaptureId!, $"{keyHash}-refund", refund.Amount, refund.Currency, $"Refund for order {order.Id}", ct);
        }
        catch (PaymentException ex) when (!ex.OutcomeUnknown)
        {
            // Definitive refusal: give the reservation back so the caller can try again with another amount/key.
            payment.RefundedAmount -= refund.Amount;
            payment.Refunds.Remove(refund);
            _db.OrderRefunds.Remove(refund);
            await _db.SaveChangesAsync(ct);
            throw;
        }
        if (info.Status is "CANCELLED" or "FAILED")
        {
            payment.RefundedAmount -= refund.Amount;
            _db.OrderRefunds.Remove(refund);
            await _db.SaveChangesAsync(ct);
            throw new PaymentException(422, "refund_failed", "PayPal could not complete the refund.");
        }
        refund.PayPalRefundId = info.Id;
        refund.Status = info.Status;
        var captured = payment.CapturedAmount ?? payment.Amount;
        order.MarkStatus(payment.RefundedAmount >= captured ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} refunded {Amount} (refund {RefundId})", order.Id, refund.Amount, refund.PayPalRefundId);
        return refund;
    }

    // ------------------------------------------------------------------ read

    public async Task<List<(Order Order, OrderPayment? Payment)>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderBy(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => (o, payments.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    public async Task<(Order Order, OrderPayment? Payment)> GetAsync(string buyerId, int orderId, CancellationToken ct)
    {
        var (o, p) = await LoadAsync(orderId, buyerId, ct);
        return (o, p);
    }
}
