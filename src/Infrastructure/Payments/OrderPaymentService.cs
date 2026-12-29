using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public record OrderLineInput(int CatalogItemId, int Quantity);
public record ShipToInput(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record RefundView(string RefundId, string IdempotencyKey, decimal Amount, string? Status, DateTimeOffset CreatedAt);
public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record PaymentView(
    int OrderId, string Status, string Currency, decimal Total, string? AuthorizationId, string? AuthorizationStatus,
    string? AuthorizationExpiresAt, string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PaypalFee,
    decimal? NetAmount, decimal RefundedAmount, string? FailureMessage, IReadOnlyList<RefundView> Refunds, IReadOnlyList<OrderLineView> Items);

/// <summary>Orders and the money movement around them: authorize, capture (at fulfilment), void, refund.</summary>
public class OrderPaymentService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly SavedCardService _cards;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, SavedCardService cards,
        IUriComposer uriComposer, ILogger<OrderPaymentService> logger)
    {
        _db = db; _paypal = paypal; _locks = locks; _cards = cards; _uriComposer = uriComposer; _logger = logger;
    }

    private static string OrderLock(int orderId) => "order:" + orderId;

    // ---------- place order ----------

    public async Task<int> CreateOrderAsync(string buyerId, IReadOnlyList<OrderLineInput> lines, ShipToInput? shipTo, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0) throw new PaymentException(400, "An order needs at least one item.");
        if (lines.Count > 50) throw new PaymentException(400, "An order can hold at most 50 lines.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000)) throw new PaymentException(400, "Quantity must be between 1 and 1000.");

        var ids = lines.Select(l => l.CatalogItemId).Distinct().ToList();
        var catalog = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
        var missing = ids.Where(i => !catalog.ContainsKey(i)).ToList();
        if (missing.Count > 0) throw new PaymentException(404, "Unknown catalog item id(s): " + string.Join(", ", missing));

        var items = lines.Select(l =>
        {
            var c = catalog[l.CatalogItemId];
            var ordered = new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(c.PictureUri));
            return new OrderItem(ordered, c.Price, l.Quantity);
        }).ToList();

        static string Or(string? s) => string.IsNullOrWhiteSpace(s) ? "n/a" : s.Trim();
        var address = new Address(Or(shipTo?.Street), Or(shipTo?.City), shipTo?.State ?? "", Or(shipTo?.Country), Or(shipTo?.ZipCode));
        var order = new Order(buyerId, address, items);
        var total = order.Total();
        if (total <= 0 || Math.Round(total, 2) != total)
            throw new PaymentException(422, "The order total must be positive and expressible in whole cents.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _db.OrderPayments.Add(NewPayment(order));
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} placed by {Buyer}, total {Total} {Currency}", order.Id, buyerId, total, _paypal.Currency);
        return order.Id;
    }

    private OrderPayment NewPayment(Order order) => new()
    {
        OrderId = order.Id,
        BuyerId = order.BuyerId,
        CurrencyCode = _paypal.Currency,
        ExpectedTotal = order.Total(),
    };

    private async Task<(Order order, OrderPayment payment)> LoadAsync(int orderId, string? ownerBuyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Another shopper's order is indistinguishable from a missing one.
        if (order is null || (ownerBuyerId is not null && order.BuyerId != ownerBuyerId))
            throw new PaymentException(404, "Order not found.");
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment is null)
        {
            payment = NewPayment(order);
            _db.OrderPayments.Add(payment);
            await _db.SaveChangesAsync(ct);
        }
        return (order, payment);
    }

    private async Task<PaymentView> ViewAsync(Order order, OrderPayment p, CancellationToken ct)
    {
        var refunds = await _db.PaymentRefunds.Where(r => r.OrderId == order.Id).OrderBy(r => r.Id).ToListAsync(ct);
        return BuildView(order, p, refunds);
    }

    private static PaymentView BuildView(Order order, OrderPayment p, IEnumerable<PaymentRefund> refunds) => new(
        order.Id, p.Status, p.CurrencyCode, order.Total(), p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
        p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PaypalFee, p.NetAmount, p.RefundedAmount, p.FailureMessage,
        refunds.Select(ToRefundView).ToList(),
        order.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList());

    public async Task<IReadOnlyList<PaymentView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderBy(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var refunds = (await _db.PaymentRefunds.Where(r => ids.Contains(r.OrderId)).OrderBy(r => r.Id).ToListAsync(ct)).ToLookup(r => r.OrderId);
        return orders.Select(o =>
        {
            // An order whose payment row was never written is still awaiting payment.
            var p = payments.TryGetValue(o.Id, out var found) ? found : NewPayment(o);
            return BuildView(o, p, refunds[o.Id]);
        }).ToList();
    }

    // ---------- pay (authorize) ----------

    public async Task<PaymentView> PayAsync(int orderId, string buyerId, CardInput? card, int? savedPaymentMethodId, CancellationToken ct)
    {
        if ((card is null) == (savedPaymentMethodId is null))
            throw new PaymentException(400, "Provide either card details or a savedPaymentMethodId, not both and not neither.");
        if (card is not null)
        {
            SavedCardService.ValidateCard(card, requireSecurityCode: false);
            card = SavedCardService.Normalize(card);
        }

        using var _ = await _locks.AcquireAsync(OrderLock(orderId), ct);
        var (order, payment) = await LoadAsync(orderId, buyerId, ct);

        switch (payment.Status)
        {
            case PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                return await ViewAsync(order, payment, ct); // a repeat of a request that already succeeded
            case PaymentStatus.Cancelled:
                throw new PaymentException(409, "This order was cancelled.");
            case PaymentStatus.AuthorizationExpired:
                throw new PaymentException(409, "The previous authorization for this order expired; cancel the order and place a new one.");
        }

        var total = order.Total();
        if (total != payment.ExpectedTotal) throw new PaymentException(409, "The order total changed after it was placed.");

        string? vaultId = null;
        if (savedPaymentMethodId is not null)
            vaultId = (await _cards.ResolveForPaymentAsync(buyerId, savedPaymentMethodId.Value, ct)).VaultTokenId;

        var requestId = $"eshop-auth-{payment.RequestNonce}-{payment.FailedAttempts}";
        AuthResult result;
        try
        {
            result = await _paypal.AuthorizeAsync(requestId, orderId.ToString(), total, card, vaultId, ct);
        }
        catch (PayPalCallException ex)
        {
            _logger.LogWarning("Authorization for order {OrderId} failed: {Error}", orderId, ex.Describe());
            if (ex.Definite) await RecordFailedAttemptAsync(payment, ex.Describe(), ct);
            throw ex.ToPaymentException(ex.Definite
                ? "PayPal refused the payment; no money was held."
                : "The outcome of the payment is unknown; repeating the same request is safe.");
        }

        if (result.PayerActionRequired)
        {
            await RecordFailedAttemptAsync(payment, "PayPal asked for payer approval in a browser", ct);
            throw new PaymentException(409, "PayPal requires the shopper to approve this payment in a browser (payer action). That flow is not supported; no money was held.", "PAYER_ACTION_REQUIRED");
        }

        var okStatus = result.AuthorizationId is not null && (result.Status is "CREATED" or "PENDING");
        if (!okStatus)
        {
            await RecordFailedAttemptAsync(payment, $"authorization status {result.Status ?? "missing"}", ct);
            throw new PaymentException(422, $"PayPal did not authorize the payment (status {result.Status ?? "missing"}); no money was held.");
        }

        if (result.Amount != total || !string.Equals(result.Currency, payment.CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("Order {OrderId}: PayPal authorized {Amount} {Currency}, expected {Total} {Expected}", orderId, result.Amount, result.Currency, total, payment.CurrencyCode);
            try { await _paypal.VoidAsync(result.AuthorizationId!, $"eshop-void-mismatch-{payment.RequestNonce}-{payment.FailedAttempts}", ct); } catch (PayPalCallException) { }
            await RecordFailedAttemptAsync(payment, "authorized amount did not match the order total", ct);
            throw new PaymentException(502, "PayPal authorized a different amount than the order total; the hold was released.");
        }

        payment.PaypalOrderId = result.PaypalOrderId;
        payment.AuthorizationId = result.AuthorizationId;
        payment.AuthorizationStatus = result.Status;
        payment.AuthorizedAmount = result.Amount;
        payment.AuthorizationExpiresAt = result.ExpiresAt;
        payment.SavedPaymentMethodVaultId = vaultId;
        payment.Status = PaymentStatus.Authorized;
        payment.FailureMessage = null;
        Touch(payment);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} authorized: paypalOrder={PaypalOrder} authorization={Auth}", orderId, payment.PaypalOrderId, payment.AuthorizationId);
        return await ViewAsync(order, payment, ct);
    }

    private async Task RecordFailedAttemptAsync(OrderPayment payment, string message, CancellationToken ct)
    {
        payment.FailedAttempts++;
        payment.FailureMessage = Truncate(message, 900);
        Touch(payment);
        await _db.SaveChangesAsync(ct);
    }

    // ---------- fulfil (capture) ----------

    public async Task<PaymentView> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync(OrderLock(orderId), ct);
        var (order, payment) = await LoadAsync(orderId, null, ct);

        switch (payment.Status)
        {
            case PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                return await ViewAsync(order, payment, ct); // already fulfilled: the success for a repeat
            case PaymentStatus.AwaitingPayment:
                throw new PaymentException(409, "The order has not been paid (authorized) yet.");
            case PaymentStatus.Cancelled:
                throw new PaymentException(409, "The order was cancelled.");
        }

        var amount = payment.ExpectedTotal;
        try
        {
            var auth = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
            if (auth.Status is "VOIDED" or "DENIED")
                throw await Unrenewable(payment, $"the authorization is {auth.Status}", null, ct);

            if (auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
            {
                // A previous fulfil captured but could not record it: adopt PayPal's capture.
                var found = await _paypal.FindCaptureIdAsync(payment.PaypalOrderId!, ct)
                    ?? throw new PaymentException(409, $"PayPal reports order {orderId}'s authorization as {auth.Status} but no capture could be found; check PayPal manually.");
                var existing = await _paypal.GetCaptureAsync(found, ct);
                await RecordCaptureAsync(payment, existing, amount, ct);
                return await ViewAsync(order, payment, ct);
            }

            if (IsStale(auth.ExpiresAt) || payment.Status == PaymentStatus.AuthorizationExpired)
                await ReauthorizeAsync(payment, amount, ct);

            CaptureResult capture;
            try
            {
                capture = await CaptureOnceAsync(payment, amount, orderId, ct);
            }
            catch (PayPalCallException ex) when (ex.Definite)
            {
                // The hold may have gone stale between the check and the capture: look again and renew once.
                var again = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
                if (again.Status is "VOIDED" or "DENIED")
                    throw await Unrenewable(payment, $"the authorization is {again.Status}", ex, ct);
                if (!IsStale(again.ExpiresAt)) throw;
                await ReauthorizeAsync(payment, amount, ct);
                capture = await CaptureOnceAsync(payment, amount, orderId, ct);
            }

            if (capture.Fee is null || capture.Net is null)
            {
                try { capture = await _paypal.GetCaptureAsync(capture.CaptureId, ct); } catch (PayPalCallException) { /* keep what we have */ }
            }
            await RecordCaptureAsync(payment, capture, amount, ct);
            _logger.LogInformation("Order {OrderId} fulfilled: capture={Capture} gross={Gross} fee={Fee} net={Net}", orderId, capture.CaptureId, capture.Gross, capture.Fee, capture.Net);
            return await ViewAsync(order, payment, ct);
        }
        catch (PayPalCallException ex)
        {
            _logger.LogError("Fulfilment of order {OrderId} failed: {Error}", orderId, ex.Describe());
            throw ex.ToPaymentException(ex.Definite
                ? $"PayPal could not capture order {orderId}'s payment."
                : $"The outcome of capturing order {orderId} is unknown; fulfil again - the repeat is safe.");
        }
    }

    private Task<CaptureResult> CaptureOnceAsync(OrderPayment payment, decimal amount, int orderId, CancellationToken ct) =>
        _paypal.CaptureAsync(payment.AuthorizationId!, $"eshop-capture-{payment.RequestNonce}-{payment.ReauthorizationCount}", amount, $"eshop-{orderId}-{payment.RequestNonce[..8]}", ct);

    private async Task RecordCaptureAsync(OrderPayment payment, CaptureResult capture, decimal expected, CancellationToken ct)
    {
        payment.CaptureId = capture.CaptureId;
        payment.CaptureStatus = capture.Status;
        payment.CapturedAmount = capture.Gross ?? expected;
        payment.PaypalFee = capture.Fee;
        payment.NetAmount = capture.Net;
        payment.CapturedAt = DateTimeOffset.UtcNow;
        payment.AuthorizationStatus = "CAPTURED";
        payment.Status = PaymentStatus.Captured;
        payment.FailureMessage = null;
        Touch(payment);
        await _db.SaveChangesAsync(ct);
    }

    private static bool IsStale(string? expiresAt) =>
        DateTimeOffset.TryParse(expiresAt, out var e) && e <= DateTimeOffset.UtcNow.AddMinutes(1);

    private async Task ReauthorizeAsync(OrderPayment payment, decimal amount, CancellationToken ct)
    {
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(payment.AuthorizationId!,
                $"eshop-reauth-{payment.RequestNonce}-{payment.ReauthorizationCount}", amount, ct);
            payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status ?? payment.AuthorizationStatus;
            payment.AuthorizationExpiresAt = renewed.ExpiresAt ?? payment.AuthorizationExpiresAt;
            payment.ReauthorizationCount++;
            payment.Status = PaymentStatus.Authorized;
            Touch(payment);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorization renewed: {Auth}", payment.OrderId, payment.AuthorizationId);
        }
        catch (PayPalCallException ex) when (ex.Definite)
        {
            throw await Unrenewable(payment, "it could not be renewed", ex, ct);
        }
    }

    private async Task<PaymentException> Unrenewable(OrderPayment payment, string reason, PayPalCallException? ex, CancellationToken ct)
    {
        var msg = $"The PayPal authorization ({payment.AuthorizationId}) for order {payment.OrderId} can no longer be used: {reason}. " +
                  $"Cancel the order (POST /api/orders/{payment.OrderId}/cancel) and ask the shopper to pay again." +
                  (ex is null ? "" : $" PayPal said: {ex.Describe()}");
        payment.Status = PaymentStatus.AuthorizationExpired;
        payment.FailureMessage = Truncate(msg, 900);
        Touch(payment);
        await _db.SaveChangesAsync(ct);
        return new PaymentException(409, msg, "AUTHORIZATION_EXPIRED", ex);
    }

    // ---------- cancel (void) ----------

    public async Task<PaymentView> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync(OrderLock(orderId), ct);
        var (order, payment) = await LoadAsync(orderId, null, ct);

        switch (payment.Status)
        {
            case PaymentStatus.Cancelled:
                return await ViewAsync(order, payment, ct);
            case PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                throw new PaymentException(409, "The order was already fulfilled and its payment captured; use POST /api/orders/{id}/refunds instead.");
        }

        if (payment.AuthorizationId is not null)
        {
            try
            {
                await _paypal.VoidAsync(payment.AuthorizationId, $"eshop-void-{payment.RequestNonce}", ct);
            }
            catch (PayPalCallException ex)
            {
                // A repeat or a lost answer: PayPal's own record decides.
                string? status = null;
                try { status = (await _paypal.GetAuthorizationAsync(payment.AuthorizationId, ct)).Status; } catch (PayPalCallException) { }
                if (status != "VOIDED")
                {
                    _logger.LogError("Cancel of order {OrderId} failed: {Error}", orderId, ex.Describe());
                    throw ex.ToPaymentException($"PayPal could not release the hold for order {orderId}.");
                }
            }
            payment.AuthorizationStatus = "VOIDED";
        }

        payment.Status = PaymentStatus.Cancelled;
        Touch(payment);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} cancelled; hold released", orderId);
        return await ViewAsync(order, payment, ct);
    }

    // ---------- refunds ----------

    public async Task<(PaymentView view, RefundView refund)> RefundAsync(int orderId, string buyerId, decimal? amount, string idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 64)
            throw new PaymentException(400, "idempotencyKey is required (1-64 characters).");
        if (amount is not null && (amount <= 0 || Math.Round(amount.Value, 2) != amount))
            throw new PaymentException(400, "amount must be positive with at most two decimals.");

        using var _ = await _locks.AcquireAsync(OrderLock(orderId), ct);
        var (order, payment) = await LoadAsync(orderId, buyerId, ct);

        var rows = await _db.PaymentRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);
        var existing = rows.FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);
        if (existing is not null)
        {
            if (amount is not null && amount != existing.Amount)
                throw new PaymentException(422, "This idempotencyKey was already used for a refund of a different amount.");
            return (BuildView(order, payment, rows), ToRefundView(existing)); // the success for a repeat
        }

        if (payment.CaptureId is null || payment.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded))
            throw new PaymentException(409, payment.Status == PaymentStatus.Refunded
                ? "The order has already been fully refunded."
                : "Only a fulfilled (captured) order can be refunded.");

        var captured = payment.CapturedAmount ?? payment.ExpectedTotal;
        var counted = rows.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
        var remaining = captured - counted;
        var refundAmount = amount ?? remaining;
        if (refundAmount <= 0 || refundAmount > remaining)
            throw new PaymentException(422, $"Cannot refund {refundAmount:F2} {payment.CurrencyCode}: only {remaining:F2} of the {captured:F2} captured remains refundable.");

        var requestId = "eshop-refund-" + payment.RequestNonce + "-" + Hash(idempotencyKey);
        RefundResult result;
        try
        {
            result = await _paypal.RefundAsync(payment.CaptureId, requestId, refundAmount, requestId, ct);
        }
        catch (PayPalCallException ex)
        {
            _logger.LogError("Refund on order {OrderId} failed: {Error}", orderId, ex.Describe());
            throw ex.ToPaymentException(ex.Definite
                ? "PayPal refused the refund; nothing was refunded."
                : "The outcome of the refund is unknown; repeat the same request with the same idempotencyKey - it is safe.");
        }

        var row = new PaymentRefund
        {
            OrderId = orderId,
            IdempotencyKey = idempotencyKey,
            Amount = refundAmount,
            CurrencyCode = payment.CurrencyCode,
            PaypalRefundId = result.RefundId,
            Status = result.Status,
        };
        _db.PaymentRefunds.Add(row);
        rows.Add(row);
        payment.RefundedAmount = rows.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
        payment.Status = payment.RefundedAmount >= captured ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        Touch(payment);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} refunded {Amount}: refund={Refund}", orderId, refundAmount, result.RefundId);
        return (BuildView(order, payment, rows), ToRefundView(row));
    }

    private static RefundView ToRefundView(PaymentRefund r) => new(r.PaypalRefundId ?? "", r.IdempotencyKey, r.Amount, r.Status, r.CreatedAt);

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant()[..40];
    private static void Touch(OrderPayment p) => p.UpdatedAt = DateTimeOffset.UtcNow;
    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];
}
