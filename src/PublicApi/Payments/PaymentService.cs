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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Orchestrates the order payment lifecycle: place, authorize, fulfil(capture), cancel(void), refund.</summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthorizeAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly Turns _turns;
    private readonly IUriComposer _uriComposer;
    private readonly PayPalSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, IPayPalGateway paypal, Turns turns, IUriComposer uriComposer,
        IOptions<PayPalSettings> settings, TimeProvider clock, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _turns = turns;
        _uriComposer = uriComposer;
        _settings = settings.Value;
        _clock = clock;
        _logger = logger;
    }

    private string Currency => _settings.Currency!;

    // ================================================================ place order

    public async Task<OrderView> CreateOrderAsync(string buyerId, IReadOnlyList<OrderLineRequest>? lines, ShipToAddressRequest? ship, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0) throw PaymentApiException.Invalid("An order needs at least one item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000)) throw PaymentApiException.Invalid("Quantity must be between 1 and 1000.");

        var wanted = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0) throw PaymentApiException.Invalid($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "none" : _uriComposer.ComposePicUri(c.PictureUri)),
            c.Price, wanted[c.Id])).ToList();

        var address = new Address(
            ship?.Street ?? "n/a", ship?.City ?? "n/a", ship?.State ?? "n/a", ship?.Country ?? "n/a", ship?.ZipCode ?? "n/a");
        var order = new Order(buyerId, address, items);
        var amount = PaymentMath.Round(order.Total());
        if (amount <= 0) throw PaymentApiException.Invalid("The order total must be positive.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        var payment = new OrderPayment { OrderId = order.Id, BuyerId = buyerId, Currency = Currency, Amount = amount };
        _db.OrderPayments.Add(payment);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} placed, awaiting payment ({Amount} {Currency})", order.Id, amount, Currency);
        return ToView(order, payment);
    }

    // ================================================================ pay (authorize)

    public Task<OrderView> PayAsync(string buyerId, int orderId, CardRequestModel? card, string? paymentMethodId, CancellationToken ct)
    {
        if ((card is null) == string.IsNullOrWhiteSpace(paymentMethodId))
            throw PaymentApiException.Invalid("Provide either card details or the id of one of your saved cards (paymentMethodId), not both.");
        var details = card is null ? null : ValidateCard(card);

        return _turns.Take($"order:{orderId}", async () =>
        {
            var (order, payment) = await LoadAsync(orderId, buyerId, ct);
            switch (payment.Status)
            {
                case OrderPaymentStatus.Authorized:
                case OrderPaymentStatus.Fulfilled:
                case OrderPaymentStatus.PartiallyRefunded:
                case OrderPaymentStatus.Refunded:
                    return await RefreshedAsync(order, payment, ct);   // a repeat: already paid, never authorized twice
                case OrderPaymentStatus.Cancelled:
                    throw PaymentApiException.Conflict("order_cancelled", "This order was cancelled and can no longer be paid.");
            }

            string? vaultId = null;
            if (paymentMethodId is not null)
            {
                var saved = await FindCardAsync(buyerId, paymentMethodId, ct) ?? throw PaymentApiException.NotFound("Saved card");
                // The id must be one of THIS shopper's cards that PayPal still holds.
                var held = await GetHeldCard(saved.PaymentTokenId, ct);
                if (held is null || held.CustomerId != saved.PayPalCustomerId)
                {
                    saved.Deleted = true;
                    await _db.SaveChangesAsync(ct);
                    throw PaymentApiException.NotFound("Saved card");
                }
                vaultId = saved.PaymentTokenId;
            }

            var attempt = payment.Attempt;
            AuthorizeOutcome outcome;
            try
            {
                outcome = await _paypal.AuthorizeAsync(new AuthorizeCardRequest(payment.Amount, payment.Currency,
                    $"eshop-{payment.PaymentKey}-pay-{attempt}", $"ESHOP-{payment.PaymentKey}-{attempt}", CustomId(payment), details, vaultId), ct);
            }
            catch (PayPalGatewayException ex)
            {
                await RecordRefusalAsync(payment, ex, ct);
                throw MapGateway(ex, 402, "payment_refused", "The payment was not authorized");
            }

            if (outcome.PayerActionRequired)
            {
                await RecordRefusalAsync(payment, null, ct, "PayPal asked the shopper to approve the payment in a browser");
                throw new PaymentApiException(422, "payer_action_required",
                    "PayPal requires the shopper to approve this payment in a browser (a card challenge). This API does not support an approval round-trip.");
            }

            var auth = outcome.Authorization;
            if (auth is null || auth.Status.Equals("DENIED", StringComparison.OrdinalIgnoreCase))
            {
                await RecordRefusalAsync(payment, null, ct, "PayPal did not authorize the payment");
                throw new PaymentApiException(402, "payment_refused", "PayPal did not authorize the payment" +
                    (auth?.Reason is { } r ? $" ({r})." : "."));
            }

            // The hold must equal the order total to the cent.
            if (auth.Amount != payment.Amount || !string.Equals(auth.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogError("Order {OrderId}: PayPal authorized {Held} {HeldCur} but the order total is {Total} {Cur}; voiding",
                    orderId, auth.Amount, auth.Currency, payment.Amount, payment.Currency);
                try { await _paypal.VoidAsync(auth.Id, $"eshop-{payment.PaymentKey}-voidpay-{attempt}", ct); }
                catch (PayPalGatewayException vex) { _logger.LogError("Order {OrderId}: voiding the mismatched hold failed ({Kind})", orderId, vex.Kind); }
                await RecordRefusalAsync(payment, null, ct, "Authorized amount did not match the order total");
                throw new PaymentApiException(502, "amount_mismatch", "PayPal's held amount did not match the order total; the hold was released.");
            }

            payment.Status = OrderPaymentStatus.Authorized;
            payment.PaymentMethodId = paymentMethodId;
            payment.PayPalOrderId = outcome.PayPalOrderId;
            payment.PayPalOrderStatus = outcome.OrderStatus;
            payment.AuthorizationId = auth.Id;
            payment.AuthorizationStatus = auth.Status;
            payment.AuthorizedAmount = auth.Amount;
            payment.AuthorizedAt = auth.CreatedAt ?? _clock.GetUtcNow();
            payment.AuthorizationExpiresAt = auth.ExpiresAt;
            payment.LastError = null;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorized: paypal order {PayPalOrderId}, authorization {AuthorizationId}",
                orderId, payment.PayPalOrderId, payment.AuthorizationId);
            return ToView(order, payment);
        }, ct);
    }

    private async Task RecordRefusalAsync(OrderPayment payment, PayPalGatewayException? ex, CancellationToken ct, string? message = null)
    {
        // Only a definite refusal consumes the attempt (new PayPal request id next time);
        // an unknown outcome keeps the same id so a retry can never authorize twice.
        if (ex is { Kind: PayPalFailureKind.Unknown or PayPalFailureKind.Unavailable }) return;
        payment.Attempt++;
        var text = message ?? ex?.Message ?? "refused";
        payment.LastError = text.Length > 900 ? text[..900] : text;
        await _db.SaveChangesAsync(ct);
    }

    // ================================================================ fulfil (capture)

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken ct) =>
        _turns.Take($"order:{orderId}", async () =>
        {
            var (order, payment) = await LoadAsync(orderId, null, ct);
            switch (payment.Status)
            {
                case OrderPaymentStatus.Fulfilled:
                case OrderPaymentStatus.PartiallyRefunded:
                case OrderPaymentStatus.Refunded:
                    return ToView(order, payment);                      // a repeat: already captured
                case OrderPaymentStatus.Cancelled:
                    throw PaymentApiException.Conflict("order_cancelled", "The order was cancelled; its payment hold was released.");
                case OrderPaymentStatus.AwaitingPayment:
                    throw PaymentApiException.Conflict("not_paid", "The order has not been paid (no authorization exists), so it cannot be fulfilled.");
                case OrderPaymentStatus.AuthorizationExpired:
                    throw PaymentApiException.Conflict("authorization_expired", ExpiredMessage(payment));
            }

            var now = _clock.GetUtcNow();
            AuthInfo auth;
            try { auth = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct); }
            catch (PayPalGatewayException ex) { throw MapGateway(ex, 409, "authorization_unreadable", "The payment authorization could not be read"); }

            payment.AuthorizationStatus = auth.Status;
            payment.AuthorizationExpiresAt = auth.ExpiresAt ?? payment.AuthorizationExpiresAt;
            if (auth.Status is "VOIDED" or "DENIED")
            {
                payment.Status = OrderPaymentStatus.AuthorizationExpired;
                payment.LastError = $"authorization is {auth.Status}";
                await _db.SaveChangesAsync(ct);
                throw PaymentApiException.Conflict("authorization_expired", ExpiredMessage(payment));
            }

            var age = now - (auth.CreatedAt ?? payment.AuthorizedAt ?? now);
            var captured = auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED"; // an earlier capture whose answer was lost: the same key returns it
            if (!captured)
            {
                if (age > MaxReauthorizeAge)
                {
                    payment.Status = OrderPaymentStatus.AuthorizationExpired;
                    payment.LastError = "authorization too old to renew";
                    await _db.SaveChangesAsync(ct);
                    throw PaymentApiException.Conflict("authorization_expired", ExpiredMessage(payment));
                }
                if (age > HonorPeriod)
                    await ReauthorizeAsync(payment, ct);
            }

            CaptureInfo capture;
            try { capture = await CaptureAsync(payment, ct); }
            catch (PayPalGatewayException ex) when (ex.Kind == PayPalFailureKind.Refused && !captured
                && ex.Issues.Any(i => i.Contains("EXPIR", StringComparison.OrdinalIgnoreCase)))
            {
                // PayPal says the authorization went stale: renew once, then capture.
                await ReauthorizeAsync(payment, ct);
                try { capture = await CaptureAsync(payment, ct); }
                catch (PayPalGatewayException ex2) { throw MapGateway(ex2, 409, "capture_failed", "The payment could not be captured"); }
            }
            catch (PayPalGatewayException ex)
            {
                throw MapGateway(ex, 409, "capture_failed", "The payment could not be captured");
            }

            if (capture.Status.Equals("DECLINED", StringComparison.OrdinalIgnoreCase) || capture.Status.Equals("FAILED", StringComparison.OrdinalIgnoreCase))
                throw PaymentApiException.Conflict("capture_declined", $"PayPal declined the capture (status {capture.Status}); the order stays authorized.");

            // The capture response carries fee/net only with return=representation; fall back to a read.
            if ((capture.Fee is null || capture.Net is null) && capture.Id.Length > 0)
            {
                try
                {
                    var read = await _paypal.GetCaptureAsync(capture.Id, ct);
                    capture = read with { Status = read.Status.Length > 0 ? read.Status : capture.Status };
                }
                catch (PayPalGatewayException) { /* report only what PayPal reported */ }
            }

            payment.Status = OrderPaymentStatus.Fulfilled;
            payment.CaptureId = capture.Id;
            payment.CaptureStatus = capture.Status;
            payment.CapturedAmount = capture.Amount ?? payment.Amount;
            payment.PayPalFee = capture.Fee;
            payment.NetAmount = capture.Net;
            payment.CapturedAt = _clock.GetUtcNow();
            payment.AuthorizationStatus = "CAPTURED";
            payment.LastError = null;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} status {Status}", orderId, capture.Id, capture.Status);
            return ToView(order, payment);
        }, ct);

    private Task<CaptureInfo> CaptureAsync(OrderPayment payment, CancellationToken ct) =>
        _paypal.CaptureAsync(payment.AuthorizationId!, $"eshop-{payment.PaymentKey}-capture", payment.Amount, payment.Currency, ct);

    private async Task ReauthorizeAsync(OrderPayment payment, CancellationToken ct)
    {
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(payment.AuthorizationId!,
                $"eshop-{payment.PaymentKey}-reauth-{payment.ReauthorizeCount + 1}", payment.Amount, payment.Currency, ct);
            payment.ReauthorizeCount++;
            if (renewed.Id.Length > 0) payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizationExpiresAt = renewed.ExpiresAt ?? payment.AuthorizationExpiresAt;
            payment.AuthorizedAt = renewed.CreatedAt ?? _clock.GetUtcNow();
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId}: authorization renewed ({Count})", payment.OrderId, payment.ReauthorizeCount);
        }
        catch (PayPalGatewayException ex) when (ex.Kind == PayPalFailureKind.Refused)
        {
            payment.Status = OrderPaymentStatus.AuthorizationExpired;
            payment.LastError = "reauthorization refused: " + string.Join(",", ex.Issues);
            await _db.SaveChangesAsync(ct);
            throw PaymentApiException.Conflict("authorization_expired", ExpiredMessage(payment, ex.Message));
        }
        catch (PayPalGatewayException ex)
        {
            throw MapGateway(ex, 409, "reauthorization_failed", "The stale authorization could not be renewed");
        }
    }

    private static string ExpiredMessage(OrderPayment p, string? detail = null) =>
        $"The authorization for order {p.OrderId} has expired and cannot be renewed" +
        (detail is null ? "" : $" ({detail})") +
        $". The held funds are no longer guaranteed: ask the shopper to pay the order again (POST /api/orders/{p.OrderId}/pay).";

    // ================================================================ cancel (void)

    public Task<OrderView> CancelAsync(int orderId, CancellationToken ct) =>
        _turns.Take($"order:{orderId}", async () =>
        {
            var (order, payment) = await LoadAsync(orderId, null, ct);
            switch (payment.Status)
            {
                case OrderPaymentStatus.Cancelled:
                    return ToView(order, payment);                      // a repeat: already cancelled
                case OrderPaymentStatus.Fulfilled:
                case OrderPaymentStatus.PartiallyRefunded:
                case OrderPaymentStatus.Refunded:
                    throw PaymentApiException.Conflict("already_fulfilled", "The order is already fulfilled and its money was taken; use the refunds endpoint instead.");
                case OrderPaymentStatus.AwaitingPayment:
                case OrderPaymentStatus.AuthorizationExpired:
                    payment.Status = OrderPaymentStatus.Cancelled;      // nothing is held
                    await _db.SaveChangesAsync(ct);
                    return ToView(order, payment);
            }

            try
            {
                var voided = await _paypal.VoidAsync(payment.AuthorizationId!, $"eshop-{payment.PaymentKey}-void", ct);
                payment.AuthorizationStatus = voided.Status.Length > 0 ? voided.Status : "VOIDED";
            }
            catch (PayPalGatewayException ex) when (ex.Kind != PayPalFailureKind.Unavailable)
            {
                // Unknown outcome, or "already voided": the read tells.
                AuthInfo live;
                try { live = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct); }
                catch (PayPalGatewayException) { throw MapGateway(ex, 409, "void_failed", "The hold could not be released"); }
                if (live.Status == "VOIDED") payment.AuthorizationStatus = "VOIDED";
                else if (live.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                    throw PaymentApiException.Conflict("already_captured", "PayPal reports the authorization was already captured; it cannot be cancelled.");
                else throw MapGateway(ex, 409, "void_failed", "The hold could not be released");
            }
            catch (PayPalGatewayException ex)
            {
                throw MapGateway(ex, 409, "void_failed", "The hold could not be released");
            }

            payment.Status = OrderPaymentStatus.Cancelled;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} cancelled, authorization voided", orderId);
            return ToView(order, payment);
        }, ct);

    // ================================================================ refunds

    public Task<RefundResultView> RefundAsync(string buyerId, int orderId, string? key, decimal? amount, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            throw PaymentApiException.Invalid("idempotencyKey is required (at most 128 characters).");
        if (amount is { } a && (a <= 0 || PaymentMath.Round(a) != a))
            throw PaymentApiException.Invalid("amount must be positive with at most two decimals.");

        return _turns.Take($"order:{orderId}", async () =>
        {
            var (order, payment) = await LoadAsync(orderId, buyerId, ct);
            if (payment.CaptureId is null || payment.Status is OrderPaymentStatus.AwaitingPayment or OrderPaymentStatus.Authorized
                or OrderPaymentStatus.Cancelled or OrderPaymentStatus.AuthorizationExpired)
                throw PaymentApiException.Conflict("not_captured", "Only a fulfilled (captured) order can be refunded; an order not yet fulfilled can be cancelled instead.");

            var existing = payment.Refunds.FirstOrDefault(r => r.CallerKey == key);
            decimal refundAmount;
            PaymentRefund row;
            if (existing is not null)
            {
                // Same key = same refund. Never a second one, and never a different amount.
                if (amount is { } wanted && wanted != existing.Amount)
                    throw PaymentApiException.Conflict("idempotency_key_reused", "This idempotency key was already used for a refund of a different amount.");
                row = existing;
                refundAmount = existing.Amount;
                if (row.RefundId is not null)
                {
                    await RefreshRefundAsync(row, ct);
                    await _db.SaveChangesAsync(ct);
                    return RefundResult(order, payment, row);
                }
                // No id recorded: the earlier call's outcome was lost. Sending it again under the same PayPal request id returns the original.
            }
            else
            {
                var remaining = PaymentMath.RemainingRefundable(payment.CapturedAmount ?? payment.Amount, RefundedSum(payment));
                refundAmount = amount ?? remaining;
                if (refundAmount <= 0 || refundAmount > remaining)
                    throw PaymentApiException.Conflict("refund_exceeds_capture",
                        $"Refund of {refundAmount:F2} {payment.Currency} exceeds the {remaining:F2} {payment.Currency} still refundable.");
                row = new PaymentRefund { OrderPaymentId = payment.Id, CallerKey = key, Amount = refundAmount, Currency = payment.Currency };
                payment.Refunds.Add(row);
                await _db.SaveChangesAsync(ct);
            }

            try
            {
                var info = await _paypal.RefundAsync(payment.CaptureId, $"eshop-{payment.PaymentKey}-refund-{KeyHash(key)}", refundAmount, payment.Currency, row.Reference, ct);
                row.RefundId = info.Id.Length > 0 ? info.Id : null;
                row.Status = info.Status.Length > 0 ? info.Status : "PENDING";
                await _db.SaveChangesAsync(ct);
            }
            catch (PayPalGatewayException ex) when (ex.Kind == PayPalFailureKind.Refused)
            {
                // A definite refusal: no refund exists; free the key and the amount.
                payment.Refunds.Remove(row);
                _db.PaymentRefunds.Remove(row);
                await _db.SaveChangesAsync(ct);
                throw MapGateway(ex, 422, "refund_refused", "The refund was refused");
            }
            catch (PayPalGatewayException ex)
            {
                throw MapGateway(ex, 422, "refund_refused", "The refund could not be completed");   // row stays; the same key retries safely
            }

            UpdateStatusAfterRefund(payment);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId}: refund {RefundId} {Amount} {Currency} status {Status}", orderId, row.RefundId, row.Amount, row.Currency, row.Status);
            return RefundResult(order, payment, row);
        }, ct);
    }

    private async Task RefreshRefundAsync(PaymentRefund row, CancellationToken ct)
    {
        try { row.Status = (await _paypal.GetRefundAsync(row.RefundId!, ct)).Status is { Length: > 0 } s ? s : row.Status; }
        catch (PayPalGatewayException) { /* keep the stored status */ }
    }

    private static decimal RefundedSum(OrderPayment p) =>
        p.Refunds.Where(r => !r.Status.Equals("FAILED", StringComparison.OrdinalIgnoreCase) && !r.Status.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase)).Sum(r => r.Amount);

    private static void UpdateStatusAfterRefund(OrderPayment p)
    {
        var refunded = RefundedSum(p);
        var captured = p.CapturedAmount ?? p.Amount;
        p.Status = refunded >= captured ? OrderPaymentStatus.Refunded : refunded > 0 ? OrderPaymentStatus.PartiallyRefunded : OrderPaymentStatus.Fulfilled;
    }

    private static string KeyHash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant();

    private static RefundResultView RefundResult(Order order, OrderPayment payment, PaymentRefund row) =>
        new() { RefundId = row.RefundId, Status = row.Status, Amount = row.Amount, Order = ToView(order, payment) };

    // ================================================================ my orders

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).AsNoTracking()
            .Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Include(p => p.Refunds).AsNoTracking()
            .Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        return orders.Select(o => ToView(o, payments.TryGetValue(o.Id, out var p) ? p : null)).ToList();
    }

    // ================================================================ helpers

    private async Task<(Order order, OrderPayment payment)> LoadAsync(int orderId, string? ownerOrNull, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Another shopper's order is indistinguishable from a missing one.
        if (order is null || (ownerOrNull is not null && order.BuyerId != ownerOrNull)) throw PaymentApiException.NotFound("Order");
        var payment = await _db.OrderPayments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment is null)
        {
            payment = new OrderPayment { OrderId = order.Id, BuyerId = order.BuyerId, Currency = Currency, Amount = PaymentMath.Round(order.Total()) };
            _db.OrderPayments.Add(payment);
            await _db.SaveChangesAsync(ct);
        }
        return (order, payment);
    }

    private async Task<OrderView> RefreshedAsync(Order order, OrderPayment payment, CancellationToken ct)
    {
        if (payment.Status == OrderPaymentStatus.Authorized && payment.AuthorizationId is not null)
        {
            try
            {
                var live = await _paypal.GetAuthorizationAsync(payment.AuthorizationId, ct);
                payment.AuthorizationStatus = live.Status;
                await _db.SaveChangesAsync(ct);
            }
            catch (PayPalGatewayException) { /* the stored record answers */ }
        }
        return ToView(order, payment);
    }

    public static string CustomId(OrderPayment p) => $"eshop-{p.PaymentKey}";

    public static PaymentApiException MapGateway(PayPalGatewayException ex, int refusedStatus, string refusedCode, string prefix)
    {
        var detail = ex.Issues.Count > 0 ? $" [{string.Join(", ", ex.Issues)}]" : "";
        var debug = ex.DebugId is null ? "" : $" (PayPal debug id {ex.DebugId})";
        return ex.Kind switch
        {
            PayPalFailureKind.Refused => new PaymentApiException(refusedStatus, refusedCode, $"{prefix}: {ex.Message}{detail}{debug}", ex),
            PayPalFailureKind.Unknown => new PaymentApiException(502, "outcome_unknown",
                "PayPal did not give a usable answer, so it is not known whether the action took effect. Repeat the same request: it is safe, no money moves twice.", ex),
            _ => new PaymentApiException(502, "provider_unavailable", "The payment provider is unavailable.", ex)
        };
    }

    internal static CardDetails ValidateCard(CardRequestModel? c)
    {
        if (c is null) throw PaymentApiException.Invalid("card is required.");
        var number = new string((c.Number ?? "").Where(char.IsDigit).ToArray());
        var cvv = (c.SecurityCode ?? "").Trim();
        var expiry = PaymentMath.NormalizeExpiry(c.Expiry);
        if (number.Length is < 12 or > 19) throw PaymentApiException.Invalid("card.number must be 12-19 digits.");
        if (expiry is null) throw PaymentApiException.Invalid("card.expiry must be YYYY-MM, MM/YY or MM/YYYY.");
        if (cvv.Length is < 3 or > 4 || !cvv.All(char.IsDigit)) throw PaymentApiException.Invalid("card.securityCode must be 3 or 4 digits.");
        BillingAddress? billing = null;
        if (c.BillingAddress is { } b)
        {
            if (string.IsNullOrWhiteSpace(b.CountryCode) || b.CountryCode.Trim().Length != 2)
                throw PaymentApiException.Invalid("card.billingAddress.countryCode must be a 2-letter country code.");
            billing = new BillingAddress(b.CountryCode.Trim().ToUpperInvariant(), b.AddressLine1, b.AddressLine2, b.City, b.State, b.PostalCode);
        }
        return new CardDetails(c.Name, number, expiry, cvv, billing);
    }

    private async Task<SavedPaymentMethod?> FindCardAsync(string buyerId, string tokenId, CancellationToken ct) =>
        await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.BuyerId == buyerId && s.PaymentTokenId == tokenId && !s.Deleted, ct);

    private async Task<VaultedCard?> GetHeldCard(string tokenId, CancellationToken ct)
    {
        try { return await _paypal.GetCardAsync(tokenId, ct); }
        catch (PayPalGatewayException ex) { throw MapGateway(ex, 422, "vault_refused", "Saved cards could not be checked"); }
    }

    internal static OrderView ToView(Order order, OrderPayment? p)
    {
        var view = new OrderView
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Total = PaymentMath.Round(order.Total()),
            Currency = p?.Currency ?? "",
            Status = (p?.Status ?? OrderPaymentStatus.AwaitingPayment).ToString(),
            Items = order.OrderItems.Select(i => new OrderLineView
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Units = i.Units
            }).ToList()
        };
        if (p is null) return view;
        var refunded = RefundedSum(p);
        view.Payment = new OrderPaymentView
        {
            Status = p.Status.ToString(),
            PaymentMethodId = p.PaymentMethodId,
            PayPalOrderId = p.PayPalOrderId,
            AuthorizationId = p.AuthorizationId,
            AuthorizationStatus = p.AuthorizationStatus,
            AuthorizedAmount = p.AuthorizedAmount,
            AuthorizationExpiresAt = p.AuthorizationExpiresAt,
            CaptureId = p.CaptureId,
            CaptureStatus = p.CaptureStatus,
            CapturedAmount = p.CapturedAmount,
            PayPalFee = p.PayPalFee,
            NetAmount = p.NetAmount,
            RefundedAmount = refunded,
            RefundableAmount = p.CaptureId is null ? 0 : PaymentMath.RemainingRefundable(p.CapturedAmount ?? p.Amount, refunded),
            LastError = p.LastError,
            Refunds = p.Refunds.OrderBy(r => r.Id).Select(r => new PaymentRefundView
            {
                RefundId = r.RefundId, Status = r.Status, Amount = r.Amount, IdempotencyKey = r.CallerKey
            }).ToList()
        };
        return view;
    }
}
