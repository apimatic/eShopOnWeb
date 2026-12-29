using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PlaceOrderItem(int CatalogItemId, int Quantity);
public record PlaceOrderAddress(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record PlaceOrderRequest(List<PlaceOrderItem>? Items, PlaceOrderAddress? ShipToAddress, string? RequestKey);
public record PayOrderRequest(string? PaymentMethodId, CardPayload? Card);
public record CardPayload(string? Name, string? Number, string? Expiry, string? SecurityCode, BillingAddressInput? BillingAddress);
public record RefundOrderRequest(decimal? Amount, string? IdempotencyKey, string? Reason);

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record RefundView(string? RefundId, string? Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);
public record PaymentView(string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, decimal? AuthorizedAmount,
    DateTimeOffset? AuthorizationExpiresAt, string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee,
    decimal? NetAmount, string Currency, string? CardBrand, string? CardLastDigits, string? SavedPaymentMethodId,
    decimal RefundedAmount, IReadOnlyList<RefundView> Refunds, string? LastError);
public record OrderView(int OrderId, string State, decimal Total, string Currency, DateTimeOffset OrderDate,
    IReadOnlyList<OrderItemView> Items, PaymentView? Payment);
public record RefundResult(string? RefundId, int OrderId, string? Status, decimal Amount, string Currency, decimal RemainingRefundable, string OrderState);

public class PaymentService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);
    // PayPal allows reauthorization only inside the 29 days following the original authorization.
    private static readonly TimeSpan ReauthWindow = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedGate _gate;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, KeyedGate gate, IUriComposer uriComposer, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _gate = gate;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    // ------------------------------------------------------------ place order

    public async Task<OrderView> PlaceOrderAsync(string buyerId, PlaceOrderRequest request)
    {
        if (request.Items is null || request.Items.Count == 0)
            throw new PaymentException(400, "NO_ITEMS", "An order needs at least one item.");
        if (request.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "BAD_QUANTITY", "Quantities must be between 1 and 1000.");
        var requestKey = string.IsNullOrWhiteSpace(request.RequestKey) ? null : request.RequestKey.Trim();
        if (requestKey is { Length: > 200 })
            throw new PaymentException(400, "BAD_REQUEST_KEY", "requestKey is too long.");

        using var cts = new CancellationTokenSource(Budget);
        var key = requestKey is null ? $"order-new-{Guid.NewGuid():N}" : $"order-{buyerId}-{requestKey}";
        return await _gate.RunAsync(key, async () =>
        {
            if (requestKey is not null)
            {
                var existing = await _db.Orders.Include(o => o.OrderItems)
                    .FirstOrDefaultAsync(o => o.BuyerId == buyerId && o.RequestKey == requestKey, cts.Token);
                if (existing is not null)
                    return await ToViewAsync(existing, cts.Token);
            }

            var wanted = request.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
            var ids = wanted.Keys.ToList();
            var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(cts.Token);
            var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
            if (missing.Count > 0)
                throw new PaymentException(400, "UNKNOWN_ITEM", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

            var items = catalog.OrderBy(c => c.Id).Select(c => new OrderItem(
                new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(string.IsNullOrEmpty(c.PictureUri) ? "-" : c.PictureUri)),
                c.Price, wanted[c.Id])).ToList();

            var a = request.ShipToAddress;
            var address = new Address(
                Or(a?.Street, "Not provided"), Or(a?.City, "Not provided"), a?.State ?? string.Empty,
                Or(a?.Country, "Not provided"), Or(a?.ZipCode, "00000"));

            var order = new Order(buyerId, address, items);
            order.SetRequestKey(requestKey);
            _db.Orders.Add(order);
            try
            {
                await _db.SaveChangesAsync(cts.Token);
            }
            catch (DbUpdateException) when (requestKey is not null)
            {
                // Lost a race with another instance for the same key: the stored order is the answer.
                _db.ChangeTracker.Clear();
                var existing = await _db.Orders.Include(o => o.OrderItems)
                    .FirstOrDefaultAsync(o => o.BuyerId == buyerId && o.RequestKey == requestKey, cts.Token);
                if (existing is null) throw;
                return await ToViewAsync(existing, cts.Token);
            }

            _logger.LogInformation("Order {OrderId} placed by buyer with {Count} line(s), total {Total}.", order.Id, items.Count, order.Total());
            return await ToViewAsync(order, cts.Token);
        }, cts.Token);
    }

    // ---------------------------------------------------------------- my orders

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => ToView(o, payments.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    // ---------------------------------------------------------------- authorize

    public async Task<OrderView> PayAsync(string buyerId, int orderId, PayOrderRequest request)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        await LoadOrderAsync(orderId, buyerId, ct); // 404 for anyone but the owner, before taking the gate

        return await _gate.RunAsync($"order-{orderId}", async () =>
        {
            var order = await LoadOrderAsync(orderId, buyerId, ct);
            var payment = await LoadPaymentAsync(orderId, ct);

            // A repeat / double click: already held (or beyond) -> the success the first call got.
            if (order.State != OrderState.AwaitingPayment)
            {
                if (payment?.AuthorizationId is not null && order.State != OrderState.Cancelled)
                    return ToView(order, payment);
                throw new PaymentException(409, "ORDER_NOT_PAYABLE", $"Order {orderId} is {order.State} and cannot be paid.");
            }

            var hasCard = request.Card is not null;
            var hasSaved = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
            if (hasCard == hasSaved)
                throw new PaymentException(400, "PAYMENT_SOURCE", "Send either card details or paymentMethodId, not both and not neither.");

            CardInput? card = null;
            SavedPaymentMethod? saved = null;
            if (hasCard)
                card = CardValidator.Validate(request.Card!);
            else
            {
                saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
                    m => m.Id == request.PaymentMethodId && m.OwnerId == buyerId && m.DeletedAt == null, ct);
                if (saved is null)
                    throw new PaymentException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
            }

            var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
            if (total <= 0)
                throw new PaymentException(422, "ZERO_TOTAL", "The order total must be positive to be paid.");

            if (payment is null)
            {
                var salt = NewSalt();
                payment = new Payment
                {
                    OrderId = orderId, BuyerId = buyerId, Currency = _paypal.Currency, Amount = total,
                    Attempt = 1, Salt = salt, InvoiceId = $"eshop-{orderId}-{salt}"
                };
                _db.Payments.Add(payment);
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateException)
                {
                    _db.ChangeTracker.Clear();
                    order = await LoadOrderAsync(orderId, buyerId, ct);
                    payment = await LoadPaymentAsync(orderId, ct) ?? throw new PaymentException(409, "CONFLICT", "Concurrent payment attempt; repeat the request.");
                }
            }

            payment.Amount = total;
            payment.SavedPaymentMethodId = saved?.Id;
            payment.CardBrand = saved?.Brand;
            payment.CardLastDigits = saved?.LastDigits;

            PayPalOrderSnapshot snap;
            try
            {
                if (payment.PayPalOrderId is not null)
                {
                    snap = await _paypal.GetOrderAsync(payment.PayPalOrderId, ct);
                }
                else
                {
                    snap = await WithOneResend(() => _paypal.CreateCardOrderAsync(
                        $"po-{payment.Salt}", total, payment.InvoiceId, orderId.ToString(CultureInfo.InvariantCulture),
                        card, saved?.VaultId, ct));
                    payment.PayPalOrderId = snap.Id;
                    payment.PayPalOrderStatus = snap.Status;
                    await _db.SaveChangesAsync(ct);
                }

                if (snap.PayerActionRequired)
                    throw new PaymentException(422, "PAYER_ACTION_REQUIRED",
                        "PayPal requires the shopper to approve this payment in a browser (payer action). This integration does not run approval round trips, so the card cannot be used.");

                if (snap.Authorization is null)
                {
                    try
                    {
                        snap = await WithOneResend(() => _paypal.AuthorizeOrderAsync(snap.Id, $"auth-{payment.Salt}", ct));
                    }
                    catch (PaymentException ex) when (ex.HasIssue("ORDER_ALREADY_AUTHORIZED"))
                    {
                        snap = await _paypal.GetOrderAsync(snap.Id, ct);
                    }
                    if (snap.PayerActionRequired)
                        throw new PaymentException(422, "PAYER_ACTION_REQUIRED",
                            "PayPal requires the shopper to approve this payment in a browser (payer action). This integration does not run approval round trips.");
                }

                var auth = snap.Authorization
                           ?? throw new PaymentException(422, "NOT_AUTHORIZED", $"PayPal did not authorize the payment (order status {snap.Status}).");

                if (!string.Equals(auth.Status, "CREATED", StringComparison.OrdinalIgnoreCase))
                    throw new PaymentException(422, "NOT_AUTHORIZED", $"PayPal did not place a hold on the funds (authorization status {auth.Status}).");

                if (auth.Amount != total)
                {
                    // Never keep a hold that differs from the order total to the cent.
                    await TryVoidQuietly(auth.Id, $"void-{payment.Salt}-mismatch", ct);
                    throw new PaymentException(502, "AMOUNT_MISMATCH", $"PayPal held {auth.Amount} instead of {total}; the hold was released.");
                }

                payment.AuthorizationId = auth.Id;
                payment.AuthorizationStatus = auth.Status;
                payment.AuthorizedAmount = auth.Amount;
                payment.AuthorizedAt = auth.CreatedAt ?? DateTimeOffset.UtcNow;
                payment.AuthorizationExpiresAt = auth.ExpiresAt;
                payment.CardBrand ??= snap.CardBrand;
                payment.CardLastDigits ??= snap.CardLastDigits;
                payment.LastError = null;
                order.SetState(OrderState.Authorized);
                await _db.SaveChangesAsync(ct);
                _logger.LogInformation("Order {OrderId} authorized: paypal order {PayPalOrderId}, authorization {AuthorizationId}, amount {Amount}.",
                    orderId, payment.PayPalOrderId, auth.Id, total);
                return ToView(order, payment);
            }
            catch (PaymentException ex) when (!ex.UnknownOutcome && ex.StatusCode is 400 or 409 or 422)
            {
                // A definite refusal (declined card, challenge...): this attempt is over; the next one is a new intent.
                payment.LastError = Cap(ex.Message);
                payment.PayPalOrderId = null;
                payment.PayPalOrderStatus = null;
                payment.Attempt++;
                payment.Salt = NewSalt();
                payment.InvoiceId = $"eshop-{orderId}-{payment.Salt}";
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }, ct);
    }

    // ------------------------------------------------------------------ fulfil

    public async Task<OrderView> FulfilAsync(int orderId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        return await _gate.RunAsync($"order-{orderId}", async () =>
        {
            var order = await LoadOrderAsync(orderId, null, ct);
            var payment = await LoadPaymentAsync(orderId, ct);

            if (order.State is OrderState.Fulfilled or OrderState.PartiallyRefunded or OrderState.Refunded && payment?.CaptureId is not null)
            {
                await FillFeeAndNetAsync(payment, ct);
                return ToView(order, payment);
            }
            if (order.State != OrderState.Authorized || payment?.AuthorizationId is null)
                throw new PaymentException(409, "ORDER_NOT_AUTHORIZED", $"Order {orderId} is {order.State}; only an authorized order can be fulfilled.");

            // Did a previous (cut off) capture already land?
            var existingCapture = await FindExistingCaptureAsync(payment, ct);
            CaptureInfo capture;
            if (existingCapture is not null)
            {
                capture = existingCapture;
            }
            else
            {
                var auth = await _paypal.GetAuthorizationAsync(payment.AuthorizationId, ct);
                if (auth.Status is "VOIDED" or "DENIED")
                    throw new PaymentException(409, "AUTHORIZATION_UNUSABLE",
                        $"Order {orderId}: the PayPal authorization {payment.AuthorizationId} is {auth.Status}; the funds are no longer held. Ask the shopper to place and pay a new order.");

                var renewed = false;
                if (auth.ExpiresAt is not null && auth.ExpiresAt <= DateTimeOffset.UtcNow)
                {
                    await RenewAsync(order, payment, auth, null, ct);
                    renewed = true;
                }

                try
                {
                    capture = await CaptureOnceAsync(payment, ct);
                }
                catch (PaymentException ex) when (!renewed && !ex.UnknownOutcome && ex.StatusCode is 400 or 409 or 422)
                {
                    // Refused: if it is because the hold went stale, renew it and capture again; otherwise surface the refusal.
                    var current = await _paypal.GetAuthorizationAsync(payment.AuthorizationId, ct);
                    var stale = current.ExpiresAt is not null && current.ExpiresAt <= DateTimeOffset.UtcNow
                                || ex.HasIssue("EXPIRED", "AUTH_EXPIRED", "AUTHORIZATION");
                    if (!stale) throw;
                    await RenewAsync(order, payment, current, ex, ct);
                    capture = await CaptureOnceAsync(payment, ct);
                }
            }

            if (capture.Status is "DECLINED" or "FAILED")
                throw new PaymentException(422, "CAPTURE_REFUSED", $"PayPal did not take the money (capture status {capture.Status}).");

            if (capture.Fee is null || capture.Net is null)
                capture = await _paypal.GetCaptureAsync(capture.Id, ct);

            payment.CaptureId = capture.Id;
            payment.CaptureStatus = capture.Status;
            payment.CapturedAmount = capture.Amount ?? payment.Amount;
            payment.PayPalFee = capture.Fee;
            payment.NetAmount = capture.Net;
            payment.CapturedAt = DateTimeOffset.UtcNow;
            payment.AuthorizationStatus = "CAPTURED";
            payment.LastError = null;
            order.SetState(OrderState.Fulfilled);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} {Status}, fee {Fee}, net {Net}.",
                orderId, capture.Id, capture.Status, capture.Fee, capture.Net);
            return ToView(order, payment);
        }, ct);
    }

    private async Task<CaptureInfo?> FindExistingCaptureAsync(Payment payment, CancellationToken ct)
    {
        if (payment.PayPalOrderId is null) return null;
        var snap = await _paypal.GetOrderAsync(payment.PayPalOrderId, ct);
        return snap.Capture;
    }

    private async Task<CaptureInfo> CaptureOnceAsync(Payment payment, CancellationToken ct)
    {
        var requestId = $"cap-{payment.Salt}-{payment.AuthorizationId}-{payment.ReauthorizationCount}";
        try
        {
            return await WithOneResend(() => _paypal.CaptureAsync(payment.AuthorizationId!, payment.Amount, requestId, ct));
        }
        catch (PaymentException ex) when (ex.UnknownOutcome)
        {
            // The capture may have landed: ask PayPal before reporting anything.
            var found = await FindExistingCaptureAsync(payment, ct);
            if (found is not null) return found;
            throw;
        }
    }

    private async Task RenewAsync(Order order, Payment payment, AuthorizationInfo current, PaymentException? cause, CancellationToken ct)
    {
        var age = DateTimeOffset.UtcNow - (payment.AuthorizedAt ?? current.CreatedAt ?? DateTimeOffset.UtcNow);
        if (age > ReauthWindow)
            throw NotRenewable(order, payment, current, "the authorization is older than 29 days, beyond PayPal's reauthorization window", cause);

        try
        {
            var renewed = await WithOneResend(() => _paypal.ReauthorizeAsync(payment.AuthorizationId!, payment.AuthorizedAmount ?? payment.Amount,
                $"reauth-{payment.Salt}-{payment.AuthorizationId}-{payment.ReauthorizationCount + 1}", ct));
            payment.ReauthorizationCount++;
            payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizationExpiresAt = renewed.ExpiresAt;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorization renewed -> {AuthorizationId}, expires {Expires}.", order.Id, renewed.Id, renewed.ExpiresAt);
        }
        catch (PaymentException ex) when (!ex.UnknownOutcome)
        {
            throw NotRenewable(order, payment, current, ex.Message, ex);
        }
    }

    private static PaymentException NotRenewable(Order order, Payment payment, AuthorizationInfo current, string reason, PaymentException? inner)
    {
        var expiry = current.ExpiresAt?.ToString("u", CultureInfo.InvariantCulture) ?? "unknown";
        var debug = inner?.DebugId is null ? string.Empty : $" [paypal debug_id {inner.DebugId}]";
        return new PaymentException(409, "AUTHORIZATION_NOT_RENEWABLE",
            $"Order {order.Id} cannot be fulfilled: its PayPal authorization {payment.AuthorizationId} (expired/expires {expiry}) went stale and could not be renewed: {reason}.{debug} " +
            "The shopper's funds are no longer guaranteed. Cancel this order and ask the shopper to place and pay a new one.",
            inner?.DebugId, inner?.Issues);
    }

    private async Task FillFeeAndNetAsync(Payment payment, CancellationToken ct)
    {
        if (payment.CaptureId is null || (payment.PayPalFee is not null && payment.NetAmount is not null)) return;
        var c = await _paypal.GetCaptureAsync(payment.CaptureId, ct);
        payment.CaptureStatus = c.Status;
        payment.PayPalFee = c.Fee;
        payment.NetAmount = c.Net;
        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ cancel

    public async Task<OrderView> CancelAsync(int orderId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        return await _gate.RunAsync($"order-{orderId}", async () =>
        {
            var order = await LoadOrderAsync(orderId, null, ct);
            var payment = await LoadPaymentAsync(orderId, ct);

            switch (order.State)
            {
                case OrderState.Cancelled:
                    return ToView(order, payment);
                case OrderState.AwaitingPayment:
                    order.SetState(OrderState.Cancelled);
                    await _db.SaveChangesAsync(ct);
                    return ToView(order, payment);
                case OrderState.Authorized when payment?.AuthorizationId is not null:
                    break;
                default:
                    throw new PaymentException(409, "ORDER_NOT_CANCELLABLE",
                        $"Order {orderId} is {order.State}; money was already taken, use a refund instead.");
            }

            var authId = payment!.AuthorizationId!;
            try
            {
                await WithOneResend(() => _paypal.VoidAsync(authId, $"void-{payment.Salt}", ct));
            }
            catch (PaymentException ex) when (ex.StatusCode is 409 or 422 or 404 || ex.UnknownOutcome)
            {
                var current = await _paypal.GetAuthorizationAsync(authId, ct);
                if (current.Status != "VOIDED")
                {
                    if (current.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                        throw new PaymentException(409, "ALREADY_CAPTURED", $"Order {orderId}'s payment was already captured at PayPal; it cannot be cancelled, refund it instead.");
                    throw;
                }
            }

            payment.AuthorizationStatus = "VOIDED";
            payment.VoidStatus = "VOIDED";
            order.SetState(OrderState.Cancelled);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} cancelled, authorization {AuthorizationId} voided.", orderId, authId);
            return ToView(order, payment);
        }, ct);
    }

    // ------------------------------------------------------------------ refund

    public async Task<RefundResult> RefundAsync(string buyerId, int orderId, RefundOrderRequest request)
    {
        var idemKey = request.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(idemKey))
            throw new PaymentException(400, "IDEMPOTENCY_KEY_REQUIRED", "A refund needs an idempotencyKey (body field or Idempotency-Key header).");
        if (idemKey.Length > 200)
            throw new PaymentException(400, "IDEMPOTENCY_KEY_TOO_LONG", "idempotencyKey must be at most 200 characters.");
        if (request.Amount is <= 0)
            throw new PaymentException(400, "BAD_AMOUNT", "The refund amount must be positive.");

        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        await LoadOrderAsync(orderId, buyerId, ct);

        return await _gate.RunAsync($"order-{orderId}", async () =>
        {
            var order = await LoadOrderAsync(orderId, buyerId, ct);
            var payment = await LoadPaymentAsync(orderId, ct);
            if (payment?.CaptureId is null || payment.CapturedAmount is null)
                throw new PaymentException(409, "NOT_CAPTURED", $"Order {orderId} has no captured payment to refund.");

            // Same key = same intent: answer with what is recorded (finishing a cut-off one if needed).
            var existing = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == idemKey);
            if (existing is not null)
            {
                if (existing.PayPalRefundId is null)
                {
                    var info = await SubmitRefundAsync(payment, existing, ct);
                    ApplyRefund(existing, info);
                    await _db.SaveChangesAsync(ct);
                }
                else
                {
                    var info = await _paypal.GetRefundAsync(existing.PayPalRefundId, ct);
                    existing.Status = info.Status;
                }
                await RecomputeStateAsync(order, payment, ct);
                return ToRefundResult(order, payment, existing);
            }

            var consumed = payment.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
            var remaining = payment.CapturedAmount.Value - consumed;
            var amount = decimal.Round(request.Amount ?? remaining, 2, MidpointRounding.AwayFromZero);
            if (remaining <= 0)
                throw new PaymentException(409, "FULLY_REFUNDED", $"Order {orderId} is already fully refunded.");
            if (amount > remaining)
                throw new PaymentException(422, "REFUND_EXCEEDS_CAPTURE",
                    $"Refund {amount.ToString("F2", CultureInfo.InvariantCulture)} exceeds the refundable remainder {remaining.ToString("F2", CultureInfo.InvariantCulture)} of the captured {payment.CapturedAmount.Value.ToString("F2", CultureInfo.InvariantCulture)}.");

            var row = new PaymentRefund
            {
                PaymentId = payment.Id, OrderId = orderId, IdempotencyKey = idemKey,
                Amount = amount, Currency = payment.Currency, Status = "SUBMITTING"
            };
            _db.PaymentRefunds.Add(row);
            await _db.SaveChangesAsync(ct);

            try
            {
                var info = await SubmitRefundAsync(payment, row, ct);
                ApplyRefund(row, info);
            }
            catch (PaymentException ex) when (!ex.UnknownOutcome)
            {
                // Definite refusal: nothing exists at PayPal, so no record of it may linger.
                _db.PaymentRefunds.Remove(row);
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            await _db.SaveChangesAsync(ct);
            await RecomputeStateAsync(order, payment, ct);
            _logger.LogInformation("Order {OrderId} refund {RefundId} {Amount} {Status}.", orderId, row.PayPalRefundId, amount, row.Status);
            return ToRefundResult(order, payment, row);
        }, ct);
    }

    private Task<RefundInfo> SubmitRefundAsync(Payment payment, PaymentRefund row, CancellationToken ct)
    {
        var requestId = "refund-" + Sha(payment.OrderId + "|" + row.IdempotencyKey);
        return WithOneResend(() => _paypal.RefundAsync(payment.CaptureId!, row.Amount, requestId, ct));
    }

    private static void ApplyRefund(PaymentRefund row, RefundInfo info)
    {
        row.PayPalRefundId = info.Id;
        row.Status = info.Status;
    }

    private async Task RecomputeStateAsync(Order order, Payment payment, CancellationToken ct)
    {
        var refunded = payment.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
        var state = refunded <= 0 ? OrderState.Fulfilled
            : refunded >= (payment.CapturedAmount ?? 0) ? OrderState.Refunded : OrderState.PartiallyRefunded;
        if (order.State != state)
        {
            order.SetState(state);
            await _db.SaveChangesAsync(ct);
        }
    }

    private static RefundResult ToRefundResult(Order order, Payment payment, PaymentRefund r)
    {
        var consumed = payment.Refunds.Where(x => x.Status is not ("FAILED" or "CANCELLED")).Sum(x => x.Amount);
        return new RefundResult(r.PayPalRefundId, order.Id, r.Status, r.Amount, r.Currency,
            (payment.CapturedAmount ?? 0) - consumed, order.State.ToString());
    }

    // ----------------------------------------------------------------- helpers

    private async Task<Order> LoadOrderAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Someone else's order is indistinguishable from a missing one.
        if (order is null || (buyerId is not null && order.BuyerId != buyerId))
            throw new PaymentException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        return order;
    }

    private Task<Payment?> LoadPaymentAsync(int orderId, CancellationToken ct)
        => _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

    private async Task TryVoidQuietly(string authorizationId, string requestId, CancellationToken ct)
    {
        try { await _paypal.VoidAsync(authorizationId, requestId, ct); }
        catch (PaymentException ex) { _logger.LogError("Could not release mismatched hold {AuthorizationId}: {Message}", authorizationId, ex.Message); }
    }

    /// <summary>A write that died without an answer is sent once more under the SAME PayPal request id, which PayPal settles as the same intent.</summary>
    private static async Task<T> WithOneResend<T>(Func<Task<T>> write)
    {
        try { return await write(); }
        catch (PaymentException ex) when (ex.UnknownOutcome && ex.Code is "PAYPAL_TIMEOUT" or "PAYPAL_UNREACHABLE")
        {
            return await write();
        }
    }

    private async Task<OrderView> ToViewAsync(Order order, CancellationToken ct)
        => ToView(order, await LoadPaymentAsync(order.Id, ct));

    private OrderView ToView(Order order, Payment? payment)
    {
        PaymentView? pv = null;
        if (payment is not null)
        {
            var refunds = payment.Refunds.OrderBy(r => r.Id)
                .Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt)).ToList();
            pv = new PaymentView(payment.PayPalOrderId, payment.AuthorizationId, payment.AuthorizationStatus, payment.AuthorizedAmount,
                payment.AuthorizationExpiresAt, payment.CaptureId, payment.CaptureStatus, payment.CapturedAmount, payment.PayPalFee,
                payment.NetAmount, payment.Currency, payment.CardBrand, payment.CardLastDigits, payment.SavedPaymentMethodId,
                payment.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount), refunds, payment.LastError);
        }
        return new OrderView(order.Id, order.State.ToString(), decimal.Round(order.Total(), 2), _paypal.Currency, order.OrderDate,
            order.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), pv);
    }

    private static string NewSalt() => Guid.NewGuid().ToString("N")[..16];

    private static string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string Cap(string s) => s.Length <= 1000 ? s : s[..1000];

    internal static string Sha(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..40].ToLowerInvariant();
}

public static class CardValidator
{
    /// <summary>Validates and normalises card input. Messages never echo card values.</summary>
    public static CardInput Validate(CardPayload c)
    {
        var number = new string((c.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length is < 12 or > 19)
            throw new PaymentException(400, "BAD_CARD", "The card number is not valid.");
        if (string.IsNullOrWhiteSpace(c.Name))
            throw new PaymentException(400, "BAD_CARD", "The cardholder name is required.");
        var cvv = (c.SecurityCode ?? string.Empty).Trim();
        if (cvv.Length is < 3 or > 4 || !cvv.All(char.IsDigit))
            throw new PaymentException(400, "BAD_CARD", "The security code is not valid.");
        var expiry = NormalizeExpiry(c.Expiry);
        return new CardInput(c.Name.Trim(), number, expiry, cvv, c.BillingAddress);
    }

    private static string NormalizeExpiry(string? raw)
    {
        var e = (raw ?? string.Empty).Trim();
        // YYYY-MM (PayPal's format); also accept MM/YY, MM/YYYY.
        if (DateTime.TryParseExact(e, new[] { "yyyy-MM", "MM/yy", "MM/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            var first = new DateTime(d.Year, d.Month, 1);
            if (first.AddMonths(1) <= DateTime.UtcNow)
                throw new PaymentException(400, "BAD_CARD", "The card has expired.");
            return first.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }
        throw new PaymentException(400, "BAD_CARD", "The expiry must be YYYY-MM.");
    }
}
