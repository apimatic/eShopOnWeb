using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using Order = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using OrderStatus = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.OrderStatus;
using PayPalOrderStatus = PayPalServerSdk.Models.Enums.OrderStatus;
using PayPalOrder = PayPalServerSdk.Models.Order;
using Address = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;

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

/// <summary>Order placement and the money movement that follows: authorize, capture, void, refund.</summary>
public class OrderPaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan ReauthorizeWindow = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLock _locks;
    private readonly TimeProvider _clock;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, PayPalGateway paypal, KeyedLock locks, TimeProvider clock,
        ILogger<OrderPaymentService> logger)
    {
        _db = db; _paypal = paypal; _locks = locks; _clock = clock; _logger = logger;
    }

    // ---- placing and reading orders ---------------------------------------------------------------------

    public async Task<OrderView> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLineInput> lines, ShipToInput? shipTo)
    {
        if (lines is null || lines.Count == 0)
            throw PaymentException.BadRequest("An order needs at least one item.");
        if (lines.Any(l => l.Quantity <= 0 || l.Quantity > 1000))
            throw PaymentException.BadRequest("Each quantity must be between 1 and 1000.");

        var ids = lines.Select(l => l.CatalogItemId).Distinct().ToList();
        var items = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync();
        var missing = ids.Where(id => items.All(i => i.Id != id)).ToList();
        if (missing.Count > 0)
            throw PaymentException.BadRequest($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = lines.Select(l =>
        {
            var item = items.First(i => i.Id == l.CatalogItemId);
            var ordered = new CatalogItemOrdered(item.Id, item.Name, string.IsNullOrWhiteSpace(item.PictureUri) ? "none" : item.PictureUri);
            return new OrderItem(ordered, item.Price, l.Quantity);
        }).ToList();

        string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "N/A" : v.Trim();
        var address = new Address(Or(shipTo?.Street), Or(shipTo?.City), Or(shipTo?.State), Or(shipTo?.Country), Or(shipTo?.ZipCode));
        var order = new Order(buyerId, address, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} placed", order.Id);
        return OrderView.From(order, _paypal.Currency);
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId)
    {
        var orders = await Query().Where(o => o.BuyerId == buyerId).ToListAsync();
        return orders.OrderByDescending(o => o.Id).Select(o => OrderView.From(o, _paypal.Currency)).ToList();
    }

    private IQueryable<Order> Query() => _db.Orders
        .Include(o => o.OrderItems)
        .Include(o => o.Payment!).ThenInclude(p => p.Refunds);

    /// <summary>A shopper only ever reaches their own orders; a foreign id looks exactly like a missing one.</summary>
    private async Task<Order> LoadAsync(int orderId, string? ownerBuyerId)
    {
        var order = await Query().FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null || (ownerBuyerId is not null && order.BuyerId != ownerBuyerId))
            throw PaymentException.NotFound($"Order {orderId} was not found.");
        return order;
    }

    // ---- pay: authorize -----------------------------------------------------------------------------------

    public async Task<OrderView> PayAsync(string buyerId, int orderId, CardInput? card, string? paymentMethodId)
    {
        var hasCard = card is not null;
        var hasSaved = !string.IsNullOrWhiteSpace(paymentMethodId);
        if (hasCard == hasSaved)
            throw PaymentException.BadRequest("Provide either card details or a paymentMethodId (exactly one).");

        using var _ = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadAsync(orderId, buyerId);
        var payment = order.Payment;

        // A repeat of a payment that already holds funds is the same success, never a second authorization.
        if (payment?.AuthorizationId is not null && order.Status != OrderStatus.AwaitingPayment)
            return OrderView.From(order, _paypal.Currency);
        if (order.Status != OrderStatus.AwaitingPayment)
            throw PaymentException.Conflict("order_not_payable", $"Order {orderId} is {order.Status} and can no longer be paid.");

        CardRequest cardRequest;
        string? brand = null, last4 = null, vaultId = null;
        if (hasSaved)
        {
            var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.VaultId == paymentMethodId && m.BuyerId == buyerId);
            if (saved is null)
                throw PaymentException.NotFound("Saved payment method not found.");
            vaultId = saved.VaultId; brand = saved.Brand; last4 = saved.Last4;
            cardRequest = new CardRequest { VaultId = saved.VaultId };
        }
        else
        {
            var n = card!.Normalize(requireSecurityCode: true);
            brand = n.Brand; last4 = n.Last4;
            cardRequest = new CardRequest
            {
                Name = n.Name, Number = n.Number, Expiry = n.Expiry, SecurityCode = n.SecurityCode,
                BillingAddress = card.ToAddress(),
            };
        }

        var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (total <= 0)
            throw PaymentException.BadRequest("The order total must be greater than zero.");

        if (payment is null)
        {
            payment = new Payment { OrderId = order.Id, Reference = $"eshop-{order.Id}-{Guid.NewGuid().ToString("N")[..8]}" };
            order.AttachPayment(payment);
        }
        payment.Currency = _paypal.Currency;
        payment.Amount = total;
        await _db.SaveChangesAsync();

        var tag = payment.Reference;
        var attemptTag = payment.Attempt > 1 ? $"{tag}-r{payment.Attempt}" : tag;

        if (payment.PayPalOrderId is null)
        {
            var created = await _paypal.CreateOrderAsync($"{attemptTag}-c", attemptTag, tag, total);
            payment.PayPalOrderId = created.Id;
            payment.PayPalOrderStatus = created.Status?.Value;
            await _db.SaveChangesAsync();
        }

        PurchaseUnit? unit;
        PayPalOrderStatus? paypalStatus;
        List<LinkDescription>? links;
        CardResponse? responseCard = null;
        try
        {
            var authorized = await _paypal.AuthorizeOrderAsync(payment.PayPalOrderId!, $"{attemptTag}-a", cardRequest);
            unit = authorized.PurchaseUnits?.FirstOrDefault();
            paypalStatus = authorized.Status;
            links = authorized.Links?.ToList();
            responseCard = authorized.PaymentSource?.Card;
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown || ex.StatusCode == 409 || ex.HasIssue("ALREADY"))
        {
            // The hold may have been placed although we never saw the answer: read PayPal's record before deciding.
            var existing = await TryReadAuthorizationAsync(payment.PayPalOrderId!);
            if (existing is null) throw;
            unit = existing.PurchaseUnits?.FirstOrDefault();
            paypalStatus = existing.Status;
            links = existing.Links?.ToList();
        }
        catch (PaymentException)
        {
            // Definitively refused: the next attempt (maybe another card) must use a fresh PayPal order.
            payment.Attempt++;
            payment.PayPalOrderId = null;
            payment.PayPalOrderStatus = null;
            await _db.SaveChangesAsync();
            throw;
        }

        if (paypalStatus == PayPalOrderStatus.PayerActionRequired ||
            (links?.Any(l => (l.Rel ?? "").Contains("payer-action", StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            payment.Attempt++; payment.PayPalOrderId = null; payment.PayPalOrderStatus = null;
            await _db.SaveChangesAsync();
            throw new PaymentException(422, "payer_action_required",
                "PayPal requires the shopper to approve this payment in a browser (3-D Secure / payer action); this API does not support that flow.");
        }

        var auth = unit?.Payments?.Authorizations?.FirstOrDefault();
        if (auth?.Id is null || auth.Status == AuthorizationStatus.Denied)
        {
            payment.Attempt++; payment.PayPalOrderId = null; payment.PayPalOrderStatus = null;
            await _db.SaveChangesAsync();
            throw new PaymentException(402, "payment_declined", "The payment was not authorized by PayPal (declined).");
        }

        var authAmount = PayPalGateway.ParseAmount(auth.Amount?.Value);
        if (authAmount is not null && authAmount != total)
        {
            _logger.LogError("Order {OrderId}: PayPal authorized {Authorized} but total is {Total}", order.Id, authAmount, total);
            throw new PaymentException(502, "amount_mismatch", "PayPal authorized an amount different from the order total.");
        }

        payment.PayPalOrderStatus = paypalStatus?.Value;
        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status?.Value ?? "CREATED";
        payment.AuthorizationCreatedAt = ParseTime(auth.CreateTime) ?? _clock.GetUtcNow();
        payment.AuthorizationExpiresAt = ParseTime(auth.ExpirationTime);
        payment.CardBrand = responseCard?.Brand?.Value ?? brand;
        payment.CardLast4 = responseCard?.LastDigits ?? last4;
        payment.PaymentMethodId = vaultId;
        order.SetStatus(OrderStatus.Authorized);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} authorized (authorization {AuthorizationId})", order.Id, payment.AuthorizationId);
        return OrderView.From(order, _paypal.Currency);
    }

    private async Task<PayPalOrder?> TryReadAuthorizationAsync(string paypalOrderId)
    {
        try
        {
            var o = await _paypal.GetOrderAsync(paypalOrderId);
            return o.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.Count > 0 ? o : null;
        }
        catch (PaymentException) { return null; }
    }

    // ---- fulfil: capture ----------------------------------------------------------------------------------

    public async Task<OrderView> FulfilAsync(int orderId)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadAsync(orderId, null);
        var payment = order.Payment;

        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded && payment?.CaptureId is not null)
            return OrderView.From(order, _paypal.Currency);   // repeat: money was already taken once
        if (order.Status != OrderStatus.Authorized || payment?.AuthorizationId is null)
            throw PaymentException.Conflict("order_not_fulfillable",
                $"Order {orderId} is {order.Status}; only an order with a payment authorization can be fulfilled.");

        // PayPal's own record of the hold is the source of truth for whether it is still usable.
        var live = await _paypal.GetAuthorizationAsync(payment.AuthorizationId);
        var liveStatus = live.Status;
        payment.AuthorizationStatus = liveStatus?.Value ?? payment.AuthorizationStatus;
        payment.AuthorizationCreatedAt = ParseTime(live.CreateTime) ?? payment.AuthorizationCreatedAt;
        payment.AuthorizationExpiresAt = ParseTime(live.ExpirationTime) ?? payment.AuthorizationExpiresAt;

        if (liveStatus == AuthorizationStatus.Captured || liveStatus == AuthorizationStatus.PartiallyCaptured)
        {
            await SettleCaptureFromPayPalAsync(order, payment);   // an earlier attempt landed
            return OrderView.From(order, _paypal.Currency);
        }
        if (liveStatus == AuthorizationStatus.Voided || liveStatus == AuthorizationStatus.Denied)
        {
            await _db.SaveChangesAsync();
            throw PaymentException.Conflict("authorization_unusable",
                $"The payment authorization for order {orderId} is {liveStatus.Value} at PayPal and cannot be captured. The shopper must pay again.");
        }

        var now = _clock.GetUtcNow();
        var created = payment.AuthorizationCreatedAt ?? now;
        if (now - created > HonorPeriod)
            await ReauthorizeAsync(order, payment, "the 3-day honor period has passed");

        decimal total = payment.Amount;
        CaptureInfo capture;
        try
        {
            capture = await CaptureAsync(order, payment, total);
        }
        catch (PaymentException ex) when (!ex.OutcomeUnknown && (ex.HasIssue("EXPIRED") || ex.HasIssue("AUTHORIZATION")) && !ex.HasIssue("ALREADY"))
        {
            await ReauthorizeAsync(order, payment, "PayPal reports the authorization expired");
            capture = await CaptureAsync(order, payment, total);
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            // The capture may have landed; PayPal's record decides.
            var after = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!);
            if (after.Status == AuthorizationStatus.Captured || after.Status == AuthorizationStatus.PartiallyCaptured)
            {
                await SettleCaptureFromPayPalAsync(order, payment);
                return OrderView.From(order, _paypal.Currency);
            }
            throw;
        }

        ApplyCapture(order, payment, capture);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} fulfilled (capture {CaptureId})", order.Id, payment.CaptureId);
        return OrderView.From(order, _paypal.Currency);
    }

    private sealed record CaptureInfo(string Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net, DateTimeOffset? Time);

    private async Task<CaptureInfo> CaptureAsync(Order order, Payment payment, decimal total)
    {
        var captured = await _paypal.CaptureAsync(payment.AuthorizationId!, $"{payment.Reference}-cap-{payment.AuthorizationId}", total);
        if (captured.Id is null)
            throw new PaymentException(502, "capture_unreadable", "PayPal did not return a capture id.");
        var b = captured.SellerReceivableBreakdown;
        var info = new CaptureInfo(captured.Id, captured.Status?.Value, PayPalGateway.ParseAmount(captured.Amount?.Value),
            PayPalGateway.ParseAmount(b?.PaypalFee?.Value), PayPalGateway.ParseAmount(b?.NetAmount?.Value), ParseTime(captured.CreateTime));
        if (b is null && payment.PayPalOrderId is not null)
        {
            // fee/net are part of what the operator must see; read them back if the capture answer lacked them
            var fromOrder = await ReadCaptureFromOrderAsync(payment, captured.Id);
            if (fromOrder is not null) info = fromOrder;
        }
        return info;
    }

    private async Task<CaptureInfo?> ReadCaptureFromOrderAsync(Payment payment, string? captureId)
    {
        var o = await _paypal.GetOrderAsync(payment.PayPalOrderId!);
        var captures = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? []).ToList() ?? [];
        var c = captureId is null ? captures.LastOrDefault() : captures.FirstOrDefault(x => x.Id == captureId);
        if (c?.Id is null) return null;
        var b = c.SellerReceivableBreakdown;
        return new CaptureInfo(c.Id, c.Status?.Value, PayPalGateway.ParseAmount(c.Amount?.Value),
            PayPalGateway.ParseAmount(b?.PaypalFee?.Value), PayPalGateway.ParseAmount(b?.NetAmount?.Value), ParseTime(c.CreateTime));
    }

    private async Task SettleCaptureFromPayPalAsync(Order order, Payment payment)
    {
        var info = await ReadCaptureFromOrderAsync(payment, null)
            ?? throw new PaymentException(502, "capture_not_found", "PayPal reports the authorization captured but the capture could not be read.");
        ApplyCapture(order, payment, info);
        await _db.SaveChangesAsync();
    }

    private void ApplyCapture(Order order, Payment payment, CaptureInfo c)
    {
        payment.CaptureId = c.Id;
        payment.CaptureStatus = c.Status ?? "COMPLETED";
        payment.CapturedAmount = c.Amount ?? payment.Amount;
        payment.PayPalFee = c.Fee;
        payment.NetAmount = c.Net;
        payment.CapturedAt = c.Time ?? _clock.GetUtcNow();
        payment.AuthorizationStatus = AuthorizationStatus.Captured.Value;
        order.SetStatus(OrderStatus.Fulfilled);
    }

    private async Task ReauthorizeAsync(Order order, Payment payment, string reason)
    {
        var created = payment.AuthorizationCreatedAt ?? _clock.GetUtcNow();
        if (_clock.GetUtcNow() - created > ReauthorizeWindow)
        {
            throw PaymentException.Conflict("authorization_expired",
                $"The payment authorization for order {order.Id} is older than 29 days and can no longer be renewed. " +
                "Ask the shopper to pay again (POST /api/orders/{id}/pay) before fulfilling, or cancel the order.");
        }

        try
        {
            var r = await _paypal.ReauthorizeAsync(payment.AuthorizationId!, $"{payment.Reference}-ra{payment.ReauthorizationCount + 1}", payment.Amount);
            if (!string.IsNullOrEmpty(r.Id)) payment.AuthorizationId = r.Id;
            payment.AuthorizationStatus = r.Status?.Value ?? payment.AuthorizationStatus;
            payment.AuthorizationCreatedAt = ParseTime(r.CreateTime) ?? _clock.GetUtcNow();
            payment.AuthorizationExpiresAt = ParseTime(r.ExpirationTime);
            payment.ReauthorizationCount++;
            await _db.SaveChangesAsync();
            _logger.LogInformation("Order {OrderId} authorization renewed ({Reason})", order.Id, reason);
        }
        catch (PaymentException ex) when (!ex.OutcomeUnknown)
        {
            throw PaymentException.Conflict("authorization_not_renewable",
                $"The payment authorization for order {order.Id} has gone stale ({reason}) and PayPal declined to renew it " +
                $"({ex.Message}). The held funds cannot be captured: ask the shopper to pay again (POST /api/orders/{order.Id}/pay after cancelling and re-placing the order) or cancel the order.");
        }
    }

    // ---- cancel: void -------------------------------------------------------------------------------------

    public async Task<OrderView> CancelAsync(int orderId)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadAsync(orderId, null);
        var payment = order.Payment;

        if (order.Status == OrderStatus.Cancelled) return OrderView.From(order, _paypal.Currency);
        if (order.Status != OrderStatus.Authorized && order.Status != OrderStatus.AwaitingPayment)
            throw PaymentException.Conflict("order_not_cancellable",
                $"Order {orderId} is {order.Status}; after fulfilment use a refund instead of a cancel.");

        if (payment?.AuthorizationId is not null)
        {
            try
            {
                await _paypal.VoidAsync(payment.AuthorizationId, $"{payment.Reference}-void-{payment.AuthorizationId}");
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown || ex.StatusCode is 409 or 422)
            {
                var live = await _paypal.GetAuthorizationAsync(payment.AuthorizationId);
                if (live.Status != AuthorizationStatus.Voided) throw;
            }
            payment.AuthorizationStatus = AuthorizationStatus.Voided.Value;
        }
        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} cancelled", order.Id);
        return OrderView.From(order, _paypal.Currency);
    }

    // ---- refunds ------------------------------------------------------------------------------------------

    public async Task<(OrderView Order, RefundView Refund)> RefundAsync(string buyerId, int orderId, decimal? requestedAmount, string? idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 200)
            throw PaymentException.BadRequest("An idempotency key (1-200 characters) is required for a refund.");
        idempotencyKey = idempotencyKey.Trim();
        if (requestedAmount is not null && (requestedAmount <= 0 || decimal.Round(requestedAmount.Value, 2) != requestedAmount))
            throw PaymentException.BadRequest("The refund amount must be positive with at most two decimals.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadAsync(orderId, buyerId);
        var payment = order.Payment;
        if (payment?.CaptureId is null || payment.CapturedAmount is null)
            throw PaymentException.Conflict("order_not_captured", $"Order {orderId} has no captured payment to refund.");

        var row = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);
        if (row is not null)
        {
            if (requestedAmount is not null && requestedAmount != row.Amount)
                throw PaymentException.Conflict("idempotency_key_reused", "That idempotency key was already used for a refund of a different amount.");
            if (row.PayPalRefundId is not null)
                return (OrderView.From(order, _paypal.Currency), ToView(row));   // same key, same refund
        }
        else
        {
            var remaining = payment.CapturedAmount.Value - payment.RefundedAmount;
            var amount = requestedAmount ?? remaining;
            if (amount <= 0)
                throw PaymentException.Conflict("nothing_to_refund", "The captured payment has already been refunded in full.");
            if (amount > remaining)
                throw new PaymentException(422, "refund_exceeds_captured",
                    $"The refund of {amount:0.00} exceeds the refundable balance of {remaining:0.00} (captured {payment.CapturedAmount:0.00}).");
            row = new PaymentRefund { PaymentId = payment.Id, IdempotencyKey = idempotencyKey, Amount = amount };
            payment.Refunds.Add(row);
            await _db.SaveChangesAsync();
        }

        try
        {
            var requestId = $"{payment.Reference}-rf-{Hash(idempotencyKey)[..40]}";
            var refund = await _paypal.RefundAsync(payment.CaptureId, requestId, row.Amount, payment.Reference);
            row.PayPalRefundId = refund.Id;
            row.Status = refund.Status?.Value ?? "COMPLETED";
        }
        catch (PaymentException ex) when (!ex.OutcomeUnknown)
        {
            // Definitively refused: release the reservation so the balance is refundable again.
            payment.Refunds.Remove(row);
            _db.PaymentRefunds.Remove(row);
            await _db.SaveChangesAsync();
            throw;
        }
        // An unknown outcome keeps the row: repeating the request re-sends the same PayPal-Request-Id and converges.

        var refunded = payment.RefundedAmount;
        order.SetStatus(refunded >= payment.CapturedAmount ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} refunded {Amount} (refund {RefundId})", order.Id, row.Amount, row.PayPalRefundId);
        return (OrderView.From(order, _paypal.Currency), ToView(row));
    }

    private static RefundView ToView(PaymentRefund r) => new()
    {
        RefundId = r.PayPalRefundId, Amount = r.Amount, Status = r.Status, IdempotencyKey = r.IdempotencyKey, CreatedAt = r.CreatedAt,
    };

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;
}
