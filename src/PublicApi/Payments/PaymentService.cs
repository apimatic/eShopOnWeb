using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using EshopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class OrderLineInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShipToInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

/// <summary>
/// Order placement and the money flow: authorize at pay, capture at fulfilment, void on cancel, refund after capture.
/// Every write for one order runs through <see cref="Converge"/> under one per-order turn: find what is already
/// persisted (or at PayPal after a failure), else write once. The persisted/PayPal record is the only state.
/// </summary>
public class PaymentService
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly Converge _converge;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, Converge converge, IUriComposer uriComposer, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _converge = converge;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    public static bool CountsAsRefunded(OrderRefund r) =>
        !string.Equals(r.Status, RefundStatus.Failed.Value, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(r.Status, RefundStatus.Cancelled.Value, StringComparison.OrdinalIgnoreCase);

    private static string Fmt(decimal v) => v.ToString("0.00", Inv);
    private static decimal Parse(string? v) => decimal.Parse(v ?? "0", NumberStyles.Number, Inv);
    private static string OrderKey(int orderId) => $"order-{orderId}";

    // ---- orders -----------------------------------------------------------------------------------

    public async Task<OrderView> PlaceOrderAsync(string owner, List<OrderLineInput>? lines, ShipToInput? shipTo)
    {
        if (lines is null || lines.Count == 0) throw PaymentException.BadRequest("items must contain at least one line.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000)) throw PaymentException.BadRequest("quantity must be between 1 and 1000.");

        var ids = lines.Select(l => l.CatalogItemId).Distinct().ToList();
        var catalog = await _db.CatalogItems.AsNoTracking().Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id);
        var missing = ids.Where(i => !catalog.ContainsKey(i)).ToList();
        if (missing.Count > 0) throw new PaymentException(422, $"Unknown catalog item id(s): {string.Join(",", missing)}.");

        var items = lines.Select(l =>
        {
            var c = catalog[l.CatalogItemId];
            var ordered = new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(c.PictureUri));
            return new OrderItem(ordered, c.Price, l.Quantity);
        }).ToList();

        string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "N/A" : v.Trim();
        var address = new Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address(Or(shipTo?.Street), Or(shipTo?.City), shipTo?.State?.Trim() ?? "", Or(shipTo?.Country), Or(shipTo?.ZipCode));
        var order = new EshopOrder(owner, address, items);
        if (decimal.Round(order.Total(), 2) != order.Total())
            throw new PaymentException(422, "The order total is not a whole number of cents.");
        _db.Orders.Add(order);
        await _db.SaveChangesAsync();
        return OrderView.From(order, _paypal.Currency, null, Array.Empty<OrderRefund>());
    }

    public async Task<List<OrderView>> MyOrdersAsync(string owner)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == owner).OrderBy(o => o.Id).ToListAsync();
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId);
        var refunds = (await _db.OrderRefunds.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync()).ToLookup(r => r.OrderId);
        return orders.Select(o => OrderView.From(o, _paypal.Currency, payments.GetValueOrDefault(o.Id), refunds[o.Id])).ToList();
    }

    private async Task<OrderView> ViewAsync(int orderId)
    {
        var order = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).FirstAsync(o => o.Id == orderId);
        var payment = await _db.OrderPayments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == orderId);
        var refunds = await _db.OrderRefunds.AsNoTracking().Where(r => r.OrderId == orderId).ToListAsync();
        return OrderView.From(order, _paypal.Currency, payment, refunds);
    }

    /// <summary>Another shopper's order is "not found" - it is never revealed to exist.</summary>
    private async Task EnsureOwnedAsync(int orderId, string owner)
    {
        if (!await _db.Orders.AsNoTracking().AnyAsync(o => o.Id == orderId && o.BuyerId == owner))
            throw PaymentException.NotFound("Order");
    }

    private async Task<EshopOrder> LoadOrderAsync(int orderId)
    {
        // Loaded fresh, inside the per-order turn.
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId)
                    ?? throw PaymentException.NotFound("Order");
        await _db.Entry(order).ReloadAsync();
        return order;
    }

    private async Task<OrderPayment?> LoadPaymentAsync(int orderId)
    {
        var p = await _db.OrderPayments.FirstOrDefaultAsync(x => x.OrderId == orderId);
        if (p is not null) await _db.Entry(p).ReloadAsync();
        return p;
    }

    // ---- pay: authorize ---------------------------------------------------------------------------

    public async Task<OrderView> PayAsync(int orderId, string owner, CardInput? card, string? paymentMethodId)
    {
        var hasCard = card is not null;
        var hasSaved = !string.IsNullOrWhiteSpace(paymentMethodId);
        if (hasCard == hasSaved) throw PaymentException.BadRequest("Provide either card details or paymentMethodId, not both and not neither.");
        card?.Validate();

        await EnsureOwnedAsync(orderId, owner);

        SavedPaymentMethod? saved = null;
        if (hasSaved)
        {
            // A saved card must be one this shopper vaulted and has not deleted (a deleted card has no row).
            saved = await _db.SavedPaymentMethods.AsNoTracking()
                .FirstOrDefaultAsync(m => m.PaymentMethodId == paymentMethodId && m.OwnerUserName == owner)
                ?? throw PaymentException.NotFound("Saved card");
        }

        await _converge.Once(OrderKey(orderId),
            async afterFailure =>
            {
                var order = await LoadOrderAsync(orderId);
                var payment = await LoadPaymentAsync(orderId);
                switch (order.Status)
                {
                    case OrderState.Authorized:
                        return "authorized";   // a repeat/double-click: the hold exists, every caller gets the success
                    case OrderState.AwaitingPayment or OrderState.AuthorizationExpired:
                        break;
                    default:
                        throw PaymentException.Conflict($"Order is {order.Status}; it cannot be paid.");
                }
                if (afterFailure && payment?.PayPalOrderId is not null)
                {
                    try
                    {
                        var pp = await _paypal.GetOrder(payment.PayPalOrderId);
                        var auth = FirstAuthorization(pp.PurchaseUnits);
                        if (auth is not null)
                        {
                            ApplyAuthorization(order, payment, auth, null, saved);
                            await _db.SaveChangesAsync();
                            return "authorized";
                        }
                    }
                    catch (PaymentException) { /* fall through: the original failure is reported */ }
                }
                return null;
            },
            async () =>
            {
                var order = await LoadOrderAsync(orderId);
                var payment = await LoadPaymentAsync(orderId);
                var total = order.Total();
                if (total <= 0) throw new PaymentException(422, "Nothing to pay.");

                if (payment is null)
                {
                    payment = new OrderPayment { OrderId = orderId, Currency = _paypal.Currency, Amount = total };
                    _db.OrderPayments.Add(payment);
                }
                payment.Amount = total;
                payment.Currency = _paypal.Currency;

                if (order.Status == OrderState.AuthorizationExpired)
                {
                    // paying again after a lapsed hold: the old PayPal order is spent, release its hold and start a new one
                    await TryReleaseOldAuthorizationAsync(payment);
                    payment.PayPalOrderId = null;
                }
                if (payment.PayPalOrderId is null)
                {
                    payment.Attempt++;
                    payment.VoidStatus = null;
                    payment.AuthorizationId = null; payment.AuthorizationStatus = null; payment.AuthorizationExpiresAt = null;
                    var created = await _paypal.CreateOrder($"ord-{payment.RequestToken}-{payment.Attempt}", Fmt(total), $"eshop-{orderId}");
                    if (created.Id is null) throw new PaymentException(502, "PayPal did not return an order id.", true);
                    EnsureNoPayerAction(created.Status, created.Links);
                    payment.PayPalOrderId = created.Id;
                    payment.PayPalOrderStatus = created.Status?.Value;
                    await _db.SaveChangesAsync();
                }

                var cardRequest = card is not null
                    ? new CardRequest
                    {
                        Name = card.Name,
                        Number = card.CleanNumber,
                        Expiry = card.NormalizedExpiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = SavedCardService.Map(card.BillingAddress),
                    }
                    : new CardRequest { VaultId = saved!.PaymentMethodId };

                OrderAuthorizeResponse response;
                try
                {
                    response = await _paypal.AuthorizeOrder(payment.PayPalOrderId, $"auth-{payment.RequestToken}-{payment.Attempt}", cardRequest);
                }
                catch (PaymentException ex) when (!ex.UnknownOutcome)
                {
                    // A definite refusal: the next attempt starts a fresh PayPal order.
                    payment.PayPalOrderId = null;
                    await _db.SaveChangesAsync();
                    throw;
                }

                payment.PayPalOrderStatus = response.Status?.Value;
                var authorization = FirstAuthorization(response.PurchaseUnits);
                if (authorization is null)
                {
                    EnsureNoPayerAction(response.Status, response.Links);
                    payment.PayPalOrderId = null;
                    await _db.SaveChangesAsync();
                    throw new PaymentException(422, $"PayPal did not authorize the payment (order status {response.Status?.Value}).");
                }
                if (authorization.Status is { } st && st == AuthorizationStatus.Denied)
                {
                    payment.PayPalOrderId = null;
                    await _db.SaveChangesAsync();
                    throw new PaymentException(422, "The card was declined.");
                }

                ApplyAuthorization(order, payment, authorization, response.PaymentSource?.Card, saved);
                await _db.SaveChangesAsync();
                _logger.LogInformation("Order {OrderId} authorized (PayPal authorization {AuthorizationId})", orderId, payment.AuthorizationId);
                return "authorized";
            });

        return await ViewAsync(orderId);
    }

    private static AuthorizationWithAdditionalData? FirstAuthorization(IReadOnlyList<PurchaseUnit>? units) =>
        units?.SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault();

    private static void EnsureNoPayerAction(OrderStatus? status, IReadOnlyList<LinkDescription>? links)
    {
        if ((status is { } s && s == OrderStatus.PayerActionRequired) || (links?.Any(l => l.Rel == "payer-action") ?? false))
            throw new PaymentException(409,
                "PayPal requires the shopper to approve this card payment in a browser (payer action / 3-D Secure). That approval round-trip is not supported by this API, so no payment was taken.");
    }

    private void ApplyAuthorization(EshopOrder order, OrderPayment payment, AuthorizationWithAdditionalData auth, CardResponse? card, SavedPaymentMethod? saved)
    {
        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status?.Value;
        payment.AuthorizationExpiresAt = DateTimeOffset.TryParse(auth.ExpirationTime, Inv, DateTimeStyles.AssumeUniversal, out var exp) ? exp : null;
        payment.AuthorizedAt = DateTimeOffset.UtcNow;
        if (auth.Amount is { } held && Parse(held.Value) != payment.Amount)
            _logger.LogError("Order {OrderId}: PayPal holds {Held} but the order total is {Total}", order.Id, held.Value, payment.Amount);
        payment.PaymentMethodId = saved?.PaymentMethodId;
        payment.CardDescription = saved is not null
            ? SavedCardService.Describe(saved.Brand, saved.LastDigits, saved.Expiry)
            : card is not null ? $"{(card.Brand?.Value ?? "Card")} ending {card.LastDigits}" : payment.CardDescription;
        order.SetStatus(OrderState.Authorized);
    }

    // ---- fulfil: capture ----------------------------------------------------------------------------

    public async Task<OrderView> FulfilAsync(int orderId)
    {
        if (!await _db.Orders.AsNoTracking().AnyAsync(o => o.Id == orderId)) throw PaymentException.NotFound("Order");

        await _converge.Once(OrderKey(orderId),
            async afterFailure =>
            {
                var order = await LoadOrderAsync(orderId);
                var payment = await LoadPaymentAsync(orderId);
                if (order.Status is OrderState.Fulfilled or OrderState.PartiallyRefunded or OrderState.Refunded && payment?.CaptureId is not null)
                    return "captured";   // already taken: repeat is the success
                if (order.Status != OrderState.Authorized || payment?.AuthorizationId is null)
                    throw PaymentException.Conflict($"Order is {order.Status}; only an authorized order can be fulfilled.");
                if (afterFailure && payment.PayPalOrderId is not null)
                {
                    try
                    {
                        var pp = await _paypal.GetOrder(payment.PayPalOrderId);
                        var cap = pp.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? []).FirstOrDefault();
                        if (cap?.Id is not null)
                        {
                            await ApplyCaptureAsync(order, payment, await _paypal.GetCapture(cap.Id));
                            return "captured";
                        }
                    }
                    catch (PaymentException) { }
                }
                return null;
            },
            async () =>
            {
                var order = await LoadOrderAsync(orderId);
                var payment = (await LoadPaymentAsync(orderId))!;
                var amount = Fmt(payment.Amount);

                // A stale authorization is renewed, not failed.
                var auth = await _paypal.GetAuthorization(payment.AuthorizationId!);
                payment.AuthorizationStatus = auth.Status?.Value;
                if (auth.Status is { } s0 && (s0 == AuthorizationStatus.Voided || s0 == AuthorizationStatus.Denied))
                    throw PaymentException.Conflict($"The PayPal authorization is {s0.Value} and can no longer be captured; the shopper must pay again.");
                var expired = DateTimeOffset.TryParse(auth.ExpirationTime, Inv, DateTimeStyles.AssumeUniversal, out var exp) && exp <= DateTimeOffset.UtcNow;
                if (!expired && _paypal.ReauthorizeAfter is { } maxAge && payment.AuthorizedAt is { } authAt && DateTimeOffset.UtcNow - authAt > maxAge)
                    expired = true;
                if (expired) await RenewAsync(order, payment, amount);

                CapturedPayment capture;
                try
                {
                    capture = await _paypal.Capture(payment.AuthorizationId!, $"cap-{payment.RequestToken}-{payment.Attempt}", amount);
                }
                catch (PaymentException ex) when (!ex.UnknownOutcome && ex.StatusCode is 400 or 409 or 422 && !expired)
                {
                    // Refused: maybe the authorization went stale. Re-read it; renew once and capture again.
                    var again = await _paypal.GetAuthorization(payment.AuthorizationId!);
                    if (again.Status is { } s1 && (s1 == AuthorizationStatus.Voided || s1 == AuthorizationStatus.Denied)) throw;
                    await RenewAsync(order, payment, amount);
                    capture = await _paypal.Capture(payment.AuthorizationId!, $"cap-{payment.RequestToken}-{payment.Attempt}-r", amount);
                }

                if (capture.Status is { } cs && (cs == CaptureStatus.Declined || cs == CaptureStatus.Failed))
                    throw new PaymentException(422, $"PayPal could not capture the payment (capture status {cs.Value}).");
                await ApplyCaptureAsync(order, payment, capture);
                _logger.LogInformation("Order {OrderId} captured (PayPal capture {CaptureId})", orderId, payment.CaptureId);
                return "captured";
            });

        return await ViewAsync(orderId);
    }

    /// <summary>Best effort: an authorization PayPal refused to renew may still be holding the shopper's funds.</summary>
    private async Task TryReleaseOldAuthorizationAsync(OrderPayment payment)
    {
        if (payment.AuthorizationId is null || payment.VoidStatus is not null) return;
        try
        {
            var voided = await _paypal.Void(payment.AuthorizationId, $"void-{payment.RequestToken}-{payment.Attempt}");
            payment.VoidStatus = voided.Status?.Value ?? AuthorizationStatus.Voided.Value;
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning("Order {OrderId}: could not void the old authorization ({Message})", payment.OrderId, ex.Message);
        }
    }

    private async Task RenewAsync(EshopOrder order, OrderPayment payment, string amount)
    {
        try
        {
            var renewed = await _paypal.Reauthorize(payment.AuthorizationId!, $"reauth-{payment.RequestToken}-{payment.AuthorizationId}", amount);
            if (!string.IsNullOrEmpty(renewed.Id)) payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status?.Value;
            if (DateTimeOffset.TryParse(renewed.ExpirationTime, Inv, DateTimeStyles.AssumeUniversal, out var exp)) payment.AuthorizationExpiresAt = exp;
            await _db.SaveChangesAsync();
            _logger.LogWarning("Order {OrderId}: stale authorization renewed", order.Id);
        }
        catch (PaymentException ex) when (!ex.UnknownOutcome)
        {
            order.SetStatus(OrderState.AuthorizationExpired);
            payment.AuthorizationStatus = "EXPIRED";
            await _db.SaveChangesAsync();
            throw PaymentException.Conflict(
                "The PayPal authorization for this order has expired and PayPal would not renew it. " +
                "Nothing was captured. The order is now AuthorizationExpired: ask the shopper to pay again (POST /api/orders/{id}/pay) and then fulfil, or cancel the order. " +
                $"PayPal said: {ex.Message}");
        }
    }

    private async Task ApplyCaptureAsync(EshopOrder order, OrderPayment payment, CapturedPayment capture)
    {
        // Fee and net proceeds are PayPal's own figures; if the capture response lacks them, read the capture again.
        if (capture.SellerReceivableBreakdown?.NetAmount is null && capture.Id is not null)
        {
            try { capture = await _paypal.GetCapture(capture.Id); } catch (PaymentException) { }
        }
        payment.CaptureId = capture.Id;
        payment.CaptureStatus = capture.Status?.Value;
        payment.CapturedAt = DateTimeOffset.UtcNow;
        payment.CapturedAmount = capture.Amount is { } a ? Parse(a.Value) : payment.Amount;
        payment.PayPalFee = capture.SellerReceivableBreakdown?.PaypalFee is { } f ? Parse(f.Value) : null;
        payment.NetAmount = capture.SellerReceivableBreakdown?.NetAmount is { } n ? Parse(n.Value) : null;
        payment.AuthorizationStatus = AuthorizationStatus.Captured.Value;
        order.SetStatus(OrderState.Fulfilled);
        await _db.SaveChangesAsync();
    }

    // ---- cancel: void ---------------------------------------------------------------------------------

    public async Task<OrderView> CancelAsync(int orderId)
    {
        if (!await _db.Orders.AsNoTracking().AnyAsync(o => o.Id == orderId)) throw PaymentException.NotFound("Order");

        await _converge.Once(OrderKey(orderId),
            async afterFailure =>
            {
                var order = await LoadOrderAsync(orderId);
                var payment = await LoadPaymentAsync(orderId);
                if (order.Status == OrderState.Cancelled) return "cancelled";
                if (order.Status is OrderState.Fulfilled or OrderState.PartiallyRefunded or OrderState.Refunded)
                    throw PaymentException.Conflict("The order was already fulfilled; use a refund instead of cancelling.");
                if (afterFailure && payment?.AuthorizationId is not null)
                {
                    try
                    {
                        var auth = await _paypal.GetAuthorization(payment.AuthorizationId);
                        if (auth.Status is { } s && s == AuthorizationStatus.Voided)
                        {
                            payment.VoidStatus = AuthorizationStatus.Voided.Value;
                            payment.AuthorizationStatus = AuthorizationStatus.Voided.Value;
                            order.SetStatus(OrderState.Cancelled);
                            await _db.SaveChangesAsync();
                            return "cancelled";
                        }
                    }
                    catch (PaymentException) { }
                }
                return null;
            },
            async () =>
            {
                var order = await LoadOrderAsync(orderId);
                var payment = await LoadPaymentAsync(orderId);
                // Release the shopper's hold if there is one; no money ever moved.
                if (order.Status == OrderState.Authorized && payment?.AuthorizationId is not null)
                {
                    var voided = await _paypal.Void(payment.AuthorizationId, $"void-{payment.RequestToken}-{payment.Attempt}");
                    payment.VoidStatus = voided.Status?.Value ?? AuthorizationStatus.Voided.Value;
                    payment.AuthorizationStatus = payment.VoidStatus;
                }
                else if (order.Status == OrderState.AuthorizationExpired && payment is not null)
                {
                    await TryReleaseOldAuthorizationAsync(payment);
                }
                order.SetStatus(OrderState.Cancelled);
                await _db.SaveChangesAsync();
                _logger.LogInformation("Order {OrderId} cancelled", orderId);
                return "cancelled";
            });

        return await ViewAsync(orderId);
    }

    // ---- refunds -----------------------------------------------------------------------------------------

    public async Task<RefundView> RefundAsync(int orderId, string owner, decimal? amount, string? idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw PaymentException.BadRequest("An idempotency key (1-128 chars) is required: body field idempotencyKey or header Idempotency-Key.");
        if (amount is not null && (amount <= 0 || decimal.Round(amount.Value, 2) != amount))
            throw PaymentException.BadRequest("amount must be positive with at most two decimals.");
        await EnsureOwnedAsync(orderId, owner);
        var key = idempotencyKey.Trim();
        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).Substring(0, 32).ToLowerInvariant();

        var refund = await _converge.Once(OrderKey(orderId),
            async afterFailure =>
            {
                var existing = await _db.OrderRefunds.AsNoTracking().FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == key);
                if (existing is not null) return existing;   // same key: the same refund, never a second one
                if (!afterFailure) return null;
                try
                {
                    var payment = await _db.OrderPayments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == orderId);
                    if (payment?.PayPalOrderId is null) return null;
                    var pp = await _paypal.GetOrder(payment.PayPalOrderId);
                    var hit = pp.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? []).FirstOrDefault(r => r.CustomId == $"rk-{keyHash}");
                    if (hit?.Id is null) return null;
                    var row = new OrderRefund
                    {
                        OrderId = orderId, PayPalRefundId = hit.Id, Status = hit.Status?.Value, Amount = Parse(hit.Amount?.Value),
                        Currency = hit.Amount?.CurrencyCode ?? payment.Currency, IdempotencyKey = key, CreatedAt = DateTimeOffset.UtcNow
                    };
                    _db.OrderRefunds.Add(row);
                    await UpdateRefundStateAsync(orderId);
                    return row;
                }
                catch (PaymentException) { return null; }
            },
            async () =>
            {
                var order = await LoadOrderAsync(orderId);
                var payment = await LoadPaymentAsync(orderId);
                if (order.Status is not (OrderState.Fulfilled or OrderState.PartiallyRefunded) || payment?.CaptureId is null || payment.CapturedAmount is null)
                    throw PaymentException.Conflict($"Order is {order.Status}; only a fulfilled (captured) order can be refunded.");

                var refunded = await _db.OrderRefunds.Where(r => r.OrderId == orderId).ToListAsync();
                var remaining = payment.CapturedAmount.Value - refunded.Where(CountsAsRefunded).Sum(r => r.Amount);
                var toRefund = amount ?? remaining;
                if (remaining <= 0) throw new PaymentException(422, "The captured payment has already been fully refunded.");
                if (toRefund > remaining)
                    throw new PaymentException(422, $"Refund of {Fmt(toRefund)} exceeds the refundable balance of {Fmt(remaining)} {payment.Currency}.");

                var result = await _paypal.RefundCapture(payment.CaptureId, $"ref-{payment.RequestToken}-{keyHash}", $"rk-{keyHash}", Fmt(toRefund));
                if (string.IsNullOrEmpty(result.Id)) throw new PaymentException(502, "PayPal did not return a refund id.", true);

                var row = new OrderRefund
                {
                    OrderId = orderId,
                    PayPalRefundId = result.Id,
                    Status = result.Status?.Value,
                    Amount = result.Amount is { } a ? Parse(a.Value) : toRefund,
                    Currency = payment.Currency,
                    IdempotencyKey = key,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                _db.OrderRefunds.Add(row);
                await UpdateRefundStateAsync(orderId);
                _logger.LogInformation("Order {OrderId} refunded {Amount} (PayPal refund {RefundId})", orderId, row.Amount, row.PayPalRefundId);
                return row;
            });

        var view = await ViewAsync(orderId);
        return new RefundView
        {
            RefundId = refund.PayPalRefundId, OrderId = orderId, Status = refund.Status, Amount = refund.Amount,
            Currency = refund.Currency, IdempotencyKey = refund.IdempotencyKey, CreatedAt = refund.CreatedAt,
            OrderStatus = view.Status,
            RemainingRefundable = (view.Payment?.CapturedAmount ?? 0) - (view.Payment?.TotalRefunded ?? 0)
        };
    }

    private async Task UpdateRefundStateAsync(int orderId)
    {
        var order = await LoadOrderAsync(orderId);
        var payment = await LoadPaymentAsync(orderId);
        await _db.SaveChangesAsync();   // persist the new refund row first
        var refunded = (await _db.OrderRefunds.Where(r => r.OrderId == orderId).ToListAsync()).Where(CountsAsRefunded).Sum(r => r.Amount);
        if (payment?.CapturedAmount is { } captured)
            order.SetStatus(refunded >= captured ? OrderState.Refunded : refunded > 0 ? OrderState.PartiallyRefunded : OrderState.Fulfilled);
        await _db.SaveChangesAsync();
    }
}
