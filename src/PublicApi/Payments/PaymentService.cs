using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalOrderStatus = PayPalServerSdk.Models.Enums.OrderStatus;
using DomainAddress = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;
using DomainOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using DomainOrderStatus = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.OrderStatus;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PaymentService
{
    // PayPal honors an authorization for 3 days; capturing later may need a reauthorization.
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PayPalSettings _settings;
    private readonly KeyedLock _locks;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, PayPalSettings settings, KeyedLock locks, ILogger<PaymentService> logger)
    {
        _db = db; _paypal = paypal; _settings = settings; _locks = locks; _logger = logger;
    }

    // PayPal rejects a reused invoice id, so each payment source gets its own; reconciliation reads the order id back out of it.
    public static string Invoice(int orderId, string sourceKey) => $"ESHOP-{orderId}-{sourceKey}";

    // ---------- Orders ----------

    public async Task<OrderDto> CreateOrderAsync(string buyerId, CreateOrderInput? input)
    {
        if (input?.Items is null || input.Items.Count == 0) throw PaymentException.Invalid("items must contain at least one entry.");
        var lines = input.Items.GroupBy(i => i.CatalogItemId).Select(g => (Id: g.Key, Qty: g.Sum(x => x.Quantity))).ToList();
        if (lines.Any(l => l.Qty is < 1 or > 1000)) throw PaymentException.Invalid("quantity must be between 1 and 1000.");

        var ids = lines.Select(l => l.Id).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id);
        var missing = ids.Where(i => !catalog.ContainsKey(i)).ToList();
        if (missing.Count > 0) throw PaymentException.Invalid($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = lines.Select(l =>
        {
            var c = catalog[l.Id];
            var name = c.Name.Length > 50 ? c.Name[..50] : c.Name;
            var ordered = new CatalogItemOrdered(c.Id, name, string.IsNullOrEmpty(c.PictureUri) ? "-" : c.PictureUri);
            return new OrderItem(ordered, c.Price, l.Qty);
        }).ToList();

        var s = input.ShipTo;
        var address = new DomainAddress(
            string.IsNullOrWhiteSpace(s?.Street) ? "N/A" : s!.Street!,
            string.IsNullOrWhiteSpace(s?.City) ? "N/A" : s!.City!,
            s?.State ?? "",
            string.IsNullOrWhiteSpace(s?.Country) ? "N/A" : s!.Country!,
            string.IsNullOrWhiteSpace(s?.ZipCode) ? "N/A" : s!.ZipCode!);

        var order = new DomainOrder(buyerId, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync();
        return ToDto(order, null, new List<PaymentRefund>());
    }

    public async Task<IReadOnlyList<OrderDto>> MyOrdersAsync(string buyerId)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderBy(o => o.Id).ToListAsync();
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId);
        return orders.Select(o => payments.TryGetValue(o.Id, out var p) ? ToDto(o, p, p.Refunds) : ToDto(o, null, new List<PaymentRefund>())).ToList();
    }

    private OrderDto ToDto(DomainOrder o, Payment? p, ICollection<PaymentRefund> refunds) => new(
        o.Id, o.Status.ToString(), o.Total(), _paypal.Currency, o.OrderDate,
        o.OrderItems.Select(i => new OrderLineDto(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        p is null ? null : ToDto(p, refunds));

    private static PaymentDto ToDto(Payment p, ICollection<PaymentRefund> refunds) => new(
        p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
        p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
        refunds.Where(CountsAsRefunded).Sum(r => r.Amount),
        refunds.OrderBy(r => r.Id).Select(ToDto).ToList(), p.SavedPaymentMethodId);

    private static RefundDto ToDto(PaymentRefund r) => new(r.OrderId, r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt);

    private static bool CountsAsRefunded(PaymentRefund r) =>
        !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase) && !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase);

    private async Task<DomainOrder> LoadOrderAsync(int orderId, string? ownerId)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null || (ownerId is not null && order.BuyerId != ownerId)) throw PaymentException.NotFound("Order");
        return order;
    }

    // ---------- Pay (authorize) ----------

    public async Task<OrderDto> PayAsync(string buyerId, int orderId, PayInput? input)
    {
        using var turn = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadOrderAsync(orderId, buyerId);
        var existing = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId);

        // A double click / repeat: already authorized -> the same success, no second hold.
        if (order.Status != DomainOrderStatus.AwaitingPayment)
        {
            if (existing?.AuthorizationId is not null && order.Status is DomainOrderStatus.Authorized or DomainOrderStatus.Fulfilled
                    or DomainOrderStatus.PartiallyRefunded or DomainOrderStatus.Refunded)
                return ToDto(order, existing, existing.Refunds);
            throw PaymentException.Conflict($"Order is {order.Status} and cannot be paid.");
        }

        if (input is null || (input.PaymentMethodId is null) == (input.Card is null))
            throw PaymentException.Invalid("Provide exactly one of paymentMethodId or card.");

        var total = order.Total();
        if (total <= 0) throw PaymentException.Invalid("Order total must be positive.");

        CardRequest card;
        string sourceKey;
        SavedPaymentMethod? saved = null;
        if (input.PaymentMethodId is { } pmId)
        {
            saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == pmId && m.OwnerId == buyerId && m.DeletedAt == null);
            if (saved is null) throw PaymentException.NotFound("Payment method");
            // The vault must still hold the token (it may have been removed at PayPal).
            var tok = await _paypal.GetPaymentToken(saved.PayPalTokenId);
            if (!string.Equals(tok.Id, saved.PayPalTokenId, StringComparison.Ordinal))
                throw PaymentException.Conflict("Saved card is no longer usable.");
            card = new CardRequest { VaultId = saved.PayPalTokenId };
            sourceKey = "v" + CardMapper.Hash(saved.PayPalTokenId)[..12];
        }
        else
        {
            var (number, expiry) = CardMapper.Validate(input.Card);
            card = new CardRequest
            {
                Name = input.Card!.Name,
                Number = number,
                Expiry = expiry,
                SecurityCode = input.Card.SecurityCode,
                BillingAddress = CardMapper.Billing(input.Card.BillingAddress)
            };
            sourceKey = "c" + CardMapper.Fingerprint(_settings.ClientSecret, "pay", number, expiry)[..12];
        }

        var invoice = Invoice(orderId, sourceKey);
        var created = await _paypal.CreateOrder($"pay-{orderId}-{sourceKey}-c", invoice, total, card);
        if (created.Status == PayPalOrderStatus.PayerActionRequired || created.Links?.Any(l => l.Rel == "payer-action") == true)
            throw new PaymentException(HttpStatusCode.UnprocessableEntity, "payer_action_required",
                "PayPal requires the shopper to approve this payment in a browser (e.g. 3-D Secure); that is not supported.");

        var auth = FindAuthorization(created.PurchaseUnits);
        if (auth is null)
        {
            var authorized = await _paypal.AuthorizeOrder($"pay-{orderId}-{sourceKey}-a", created.Id!);
            if (authorized.Status == PayPalOrderStatus.PayerActionRequired)
                throw new PaymentException(HttpStatusCode.UnprocessableEntity, "payer_action_required",
                    "PayPal requires the shopper to approve this payment in a browser; that is not supported.");
            auth = authorized.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>()).FirstOrDefault();
        }
        if (auth?.Id is null)
            throw new PaymentException(HttpStatusCode.UnprocessableEntity, "authorization_failed", "PayPal did not authorize the payment.");
        if (auth.Status == AuthorizationStatus.Denied)
            throw new PaymentException(HttpStatusCode.UnprocessableEntity, "payment_denied", "The card was declined.");

        // The hold must equal the order total to the cent.
        if (!PayPalGateway.TryParseMoney(auth.Amount, out var held) || held != total ||
            !string.Equals(auth.Amount!.CurrencyCode, _paypal.Currency, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("Authorized amount does not match order {OrderId} total; releasing the hold", orderId);
            try { await _paypal.Void($"void-{orderId}-{auth.Id}", auth.Id); } catch (PaymentException) { }
            throw new PaymentException(HttpStatusCode.BadGateway, "amount_mismatch", "PayPal held a different amount than the order total; the hold was released.");
        }

        var payment = existing ?? new Payment { OrderId = orderId, BuyerId = buyerId };
        payment.Amount = total;
        payment.Currency = _paypal.Currency;
        payment.SavedPaymentMethodId = saved?.Id;
        payment.InvoiceId = invoice;
        payment.PayPalOrderId = created.Id;
        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status?.Value ?? "CREATED";
        payment.AuthorizedAt = DateTimeOffset.UtcNow;
        payment.UpdatedAt = DateTimeOffset.UtcNow;
        if (existing is null) _db.Payments.Add(payment);
        order.SetStatus(DomainOrderStatus.Authorized);
        await _db.SaveChangesAsync();

        // Expiry is reported by the authorization resource, not by the order response.
        try
        {
            var a = await _paypal.GetAuthorization(auth.Id);
            payment.AuthorizationStatus = a.Status?.Value ?? payment.AuthorizationStatus;
            payment.AuthorizationExpiresAt = ParseTime(a.ExpirationTime);
            await _db.SaveChangesAsync();
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning(ex, "Could not read authorization expiry for order {OrderId}", orderId);
        }

        _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId}", orderId, payment.PayPalOrderId, payment.AuthorizationId);
        return ToDto(order, payment, payment.Refunds);
    }

    private static AuthorizationWithAdditionalData? FindAuthorization(IReadOnlyList<PurchaseUnit>? units) =>
        units?.SelectMany(u => u.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>()).FirstOrDefault();

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    // ---------- Fulfil (capture) ----------

    public async Task<OrderDto> FulfilAsync(int orderId)
    {
        using var turn = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadOrderAsync(orderId, null);
        var payment = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId);

        if (order.Status is DomainOrderStatus.Fulfilled or DomainOrderStatus.PartiallyRefunded or DomainOrderStatus.Refunded && payment?.CaptureId is not null)
            return ToDto(order, payment, payment.Refunds);   // repeat: same success, no second capture
        if (order.Status != DomainOrderStatus.Authorized || payment?.AuthorizationId is null)
            throw PaymentException.Conflict($"Order is {order.Status}; only an authorized order can be fulfilled.");

        var authId = payment.AuthorizationId;
        var auth = await _paypal.GetAuthorization(authId);
        if (auth.Status == AuthorizationStatus.Voided)
            throw PaymentException.Conflict("The authorization was voided; the order cannot be fulfilled.");
        var expires = ParseTime(auth.ExpirationTime);
        payment.AuthorizationExpiresAt = expires ?? payment.AuthorizationExpiresAt;

        if (auth.Status == AuthorizationStatus.Captured || auth.Status == AuthorizationStatus.PartiallyCaptured)
        {
            // A previous capture landed but we never recorded it (crash / dropped response): adopt it from PayPal.
            var adopted = await FindCaptureAsync(payment);
            if (adopted is null) throw PaymentException.Conflict("PayPal reports the authorization as captured but the capture could not be found; check the PayPal dashboard.");
            ApplyCapture(payment, adopted);
            order.SetStatus(DomainOrderStatus.Fulfilled);
            await _db.SaveChangesAsync();
            return ToDto(order, payment, payment.Refunds);
        }

        // Stale authorization: renew it rather than failing the fulfilment.
        if (expires is { } e && e <= DateTimeOffset.UtcNow)
            authId = await RenewAsync(payment, authId, e);

        CapturedPayment captured;
        try
        {
            captured = await _paypal.Capture($"capture-{orderId}-{authId}", authId, payment.Amount);
        }
        catch (PaymentException ex) when ((int)ex.Status is >= 400 and < 500 && ex.Code == "provider_rejected"
                                          && payment.AuthorizedAt is { } at && DateTimeOffset.UtcNow - at > HonorPeriod)
        {
            // Past the honor period PayPal may refuse the capture: renew once and capture again.
            authId = await RenewAsync(payment, authId, expires);
            captured = await _paypal.Capture($"capture-{orderId}-{authId}", authId, payment.Amount);
        }

        if (captured.Status == CaptureStatus.Declined || captured.Status == CaptureStatus.Failed)
            throw new PaymentException(HttpStatusCode.UnprocessableEntity, "capture_failed", $"PayPal could not capture the payment (status {captured.Status?.Value}).");

        ApplyCapture(payment, captured);
        order.SetStatus(DomainOrderStatus.Fulfilled);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} status {Status}", orderId, payment.CaptureId, payment.CaptureStatus);
        return ToDto(order, payment, payment.Refunds);
    }

    private async Task<string> RenewAsync(Payment payment, string authId, DateTimeOffset? expires)
    {
        try
        {
            var renewed = await _paypal.Reauthorize($"reauth-{payment.OrderId}-{authId}", authId, payment.Amount);
            var newId = string.IsNullOrEmpty(renewed.Id) ? authId : renewed.Id;
            payment.AuthorizationId = newId;
            payment.AuthorizationStatus = renewed.Status?.Value ?? payment.AuthorizationStatus;
            payment.AuthorizationExpiresAt = ParseTime(renewed.ExpirationTime) ?? payment.AuthorizationExpiresAt;
            payment.AuthorizedAt = DateTimeOffset.UtcNow;
            payment.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync();
            _logger.LogInformation("Order {OrderId} authorization renewed", payment.OrderId);
            return newId;
        }
        catch (PaymentException ex) when ((int)ex.Status is >= 400 and < 500)
        {
            throw new PaymentException(HttpStatusCode.Conflict, "authorization_expired",
                $"The payment authorization for order {payment.OrderId} expired{(expires is null ? "" : " on " + expires.Value.ToString("u"))} and PayPal will not renew it" +
                " (an authorization can be reauthorized only once, between day 4 and day 29, and never after 29 days). " +
                "Operator action: cancel this order and ask the shopper to place and pay for a new one." +
                (ex.DebugId is null ? "" : $" PayPal debug id: {ex.DebugId}."), ex.DebugId, ex);
        }
    }

    private async Task<CapturedPayment?> FindCaptureAsync(Payment payment)
    {
        var o = await _paypal.GetOrder(payment.PayPalOrderId!);
        var cap = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? Array.Empty<OrdersCapture>()).FirstOrDefault();
        if (cap?.Id is null) return null;
        return await _paypal.GetCapture(cap.Id);
    }

    private static void ApplyCapture(Payment payment, CapturedPayment c)
    {
        payment.CaptureId = c.Id;
        payment.CaptureStatus = c.Status?.Value;
        payment.AuthorizationStatus = "CAPTURED";
        payment.CapturedAt = DateTimeOffset.UtcNow;
        var b = c.SellerReceivableBreakdown;
        if (PayPalGateway.TryParseMoney(b?.GrossAmount ?? c.Amount, out var gross)) payment.CapturedAmount = gross;
        if (PayPalGateway.TryParseMoney(b?.PaypalFee, out var fee)) payment.PayPalFee = fee;
        if (PayPalGateway.TryParseMoney(b?.NetAmount, out var net)) payment.NetAmount = net;
        payment.UpdatedAt = DateTimeOffset.UtcNow;
    }

    // ---------- Cancel (void) ----------

    public async Task<OrderDto> CancelAsync(int orderId)
    {
        using var turn = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadOrderAsync(orderId, null);
        var payment = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId);

        if (order.Status == DomainOrderStatus.Cancelled) return ToDto(order, payment, payment?.Refunds ?? new List<PaymentRefund>());
        if (order.Status == DomainOrderStatus.AwaitingPayment)
        {
            order.SetStatus(DomainOrderStatus.Cancelled);   // nothing was held
            await _db.SaveChangesAsync();
            return ToDto(order, payment, payment?.Refunds ?? new List<PaymentRefund>());
        }
        if (order.Status != DomainOrderStatus.Authorized || payment?.AuthorizationId is null)
            throw PaymentException.Conflict($"Order is {order.Status}; only an unfulfilled order can be cancelled (use a refund after fulfilment).");

        PaymentAuthorization result;
        try
        {
            result = await _paypal.Void($"void-{orderId}-{payment.AuthorizationId}", payment.AuthorizationId);
        }
        catch (PaymentException ex) when (ex.Status == HttpStatusCode.Conflict || ex.Status == HttpStatusCode.UnprocessableEntity)
        {
            // Already voided (a repeat)? PayPal's own record settles it.
            result = await _paypal.GetAuthorization(payment.AuthorizationId);
            if (result.Status != AuthorizationStatus.Voided) throw;
        }
        payment.AuthorizationStatus = result.Status?.Value ?? "VOIDED";
        payment.UpdatedAt = DateTimeOffset.UtcNow;
        order.SetStatus(DomainOrderStatus.Cancelled);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} cancelled; authorization voided", orderId);
        return ToDto(order, payment, payment.Refunds);
    }

    // ---------- Refund ----------

    public async Task<RefundDto> RefundAsync(string buyerId, int orderId, RefundInput? input)
    {
        var key = input?.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 128) throw PaymentException.Invalid("idempotencyKey is required (max 128 characters).");
        if (input!.Amount is <= 0) throw PaymentException.Invalid("amount must be positive.");
        if (input.Amount is { } a && decimal.Round(a, 2) != a) throw PaymentException.Invalid("amount must have at most 2 decimal places.");

        using var turn = await _locks.AcquireAsync($"order:{orderId}");
        var order = await LoadOrderAsync(orderId, buyerId);
        var payment = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId);

        var prior = payment?.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        if (prior is not null)
        {
            if (input.Amount is { } pa && pa != prior.Amount)
                throw PaymentException.Conflict("This idempotencyKey was already used for a refund of a different amount.");
            return ToDto(prior);   // repeat under the same key: the same refund, no second one
        }

        if (payment?.CaptureId is null || order.Status is not (DomainOrderStatus.Fulfilled or DomainOrderStatus.PartiallyRefunded))
            throw PaymentException.Conflict($"Order is {order.Status}; only a fulfilled order with a captured payment can be refunded.");

        var captured = payment.CapturedAmount ?? payment.Amount;
        var refunded = payment.Refunds.Where(CountsAsRefunded).Sum(r => r.Amount);
        var remaining = captured - refunded;
        var amount = input.Amount ?? remaining;
        if (remaining <= 0) throw PaymentException.Conflict("The captured payment is already fully refunded.");
        if (amount > remaining)
            throw new PaymentException(HttpStatusCode.UnprocessableEntity, "refund_exceeds_capture",
                $"Refund of {amount:F2} exceeds the {remaining:F2} still refundable ({captured:F2} captured, {refunded:F2} already refunded).");

        var requestId = $"refund-{orderId}-{CardMapper.Hash(key)}";
        // Always send the amount explicitly so "full" means "what is left", never a surprise.
        var refund = await _paypal.Refund(requestId, payment.CaptureId, amount, requestId);
        if (string.IsNullOrEmpty(refund.Id)) throw new PaymentException(HttpStatusCode.BadGateway, "provider_error", "PayPal did not return a refund id.");
        if (refund.Status == RefundStatus.Failed || refund.Status == RefundStatus.Cancelled)
            throw new PaymentException(HttpStatusCode.UnprocessableEntity, "refund_failed", $"PayPal could not complete the refund (status {refund.Status?.Value}).");

        var row = new PaymentRefund
        {
            PaymentId = payment.Id,
            OrderId = orderId,
            IdempotencyKey = key,
            PayPalRefundId = refund.Id,
            Status = refund.Status?.Value ?? "COMPLETED",
            Amount = PayPalGateway.TryParseMoney(refund.Amount, out var ra) ? ra : amount
        };
        _db.PaymentRefunds.Add(row);
        payment.Refunds.Add(row);
        var totalRefunded = payment.Refunds.Where(CountsAsRefunded).Sum(r => r.Amount);
        var fully = totalRefunded >= captured;
        order.SetStatus(fully ? DomainOrderStatus.Refunded : DomainOrderStatus.PartiallyRefunded);
        payment.CaptureStatus = fully ? "REFUNDED" : "PARTIALLY_REFUNDED";
        payment.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Another instance recorded the same key first: that is the refund.
            _db.ChangeTracker.Clear();
            var winner = await _db.PaymentRefunds.AsNoTracking().FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == key);
            if (winner is null) throw;
            return ToDto(winner);
        }
        _logger.LogInformation("Order {OrderId} refunded {Amount} (refund {RefundId})", orderId, row.Amount, row.PayPalRefundId);
        return ToDto(row);
    }
}
