using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Order placement and the money movement around it: authorize (hold) -> capture on fulfilment,
/// or void before fulfilment, or refund after. Every action runs under a per-order lock; PayPal is called with
/// deterministic PayPal-Request-Ids, and local state is only advanced from what PayPal answered.
/// </summary>
public class OrderPaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxAuthorizationAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLocks _locks;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, PayPalGateway paypal, KeyedLocks locks, ILogger<OrderPaymentService> logger)
    {
        _db = db; _paypal = paypal; _locks = locks; _logger = logger;
    }

    // ------------------------------------------------------------ placing

    public async Task<OrderDto> PlaceOrderAsync(string buyerId, PlaceOrderRequest? request)
    {
        var lines = request?.Items;
        if (lines is null || lines.Count == 0) throw new PaymentRuleException(400, "items must contain at least one catalog item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000)) throw new PaymentRuleException(400, "Each quantity must be between 1 and 1000.");

        var wanted = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync();
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0) throw new PaymentRuleException(404, "Unknown catalog item id(s): " + string.Join(", ", missing));

        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "none" : c.PictureUri),
            c.Price, wanted[c.Id])).ToList();
        // The existing order model needs a ship-to address; this API does not collect one yet.
        var order = new Order(buyerId, new Address("n/a", "n/a", "n/a", "n/a", "n/a"), items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync();

        var payment = await GetOrCreatePaymentAsync(order);
        _logger.LogInformation("Placed order {OrderId} for {Total} {Currency}", order.Id, payment.Amount, payment.Currency);
        return ToDto(order, payment);
    }

    public async Task<List<OrderDto>> GetMyOrdersAsync(string buyerId)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderBy(o => o.Id).ToListAsync();
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId);
        return orders.Select(o => ToDto(o, payments.TryGetValue(o.Id, out var p) ? p : Synthetic(o))).ToList();
    }

    // ---------------------------------------------------------------- pay

    public Task<OrderDto> PayAsync(string buyerId, int orderId, PayOrderRequest? request) =>
        _locks.RunAsync(LockKey(orderId), async () =>
        {
            var (order, payment) = await LoadAsync(orderId, buyerId);

            if (payment.Status is PaymentStatuses.Authorized or PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
                return ToDto(order, payment);                         // already paid: a repeat is the same success
            if (payment.Status == PaymentStatuses.Voided || order.Status == OrderStatus.Cancelled)
                throw new PaymentRuleException(409, "This order was cancelled and can no longer be paid.");

            var hasCard = request?.Card is not null;
            var hasSaved = !string.IsNullOrWhiteSpace(request?.PaymentMethodId);
            if (hasCard == hasSaved) throw new PaymentRuleException(400, "Provide either card details or paymentMethodId, not both and not neither.");

            CardInput? card = null;
            string? vaultToken = null;
            SavedPaymentMethod? saved = null;
            if (hasCard) card = request!.Card!.ToInput();
            else
            {
                saved = await _db.SavedPaymentMethods.AsNoTracking().FirstOrDefaultAsync(m =>
                    m.BuyerId == buyerId && m.PublicId == request!.PaymentMethodId && m.DeletedAt == null);
                if (saved is null) throw new PaymentRuleException(404, "Saved payment method not found.");
                // The saved card must still exist in PayPal's vault (a card deleted there is no longer usable).
                if (await _paypal.GetVaultTokenAsync(saved.VaultTokenId) is null) throw new PaymentRuleException(404, "Saved payment method not found.");
                vaultToken = saved.VaultTokenId;
            }

            var amount = payment.Amount;
            var requestId = $"{_paypal.IdPrefix}-pay-{orderId}-{payment.AttemptNo}";
            AuthorizationInfo auth;
            try
            {
                auth = await _paypal.AuthorizeAsync(orderId, payment.AttemptNo, amount, card, vaultToken, requestId);
            }
            catch (PayPalException ex) when (!ex.OutcomeUnknown && ex.ProviderStatus is >= 400 and < 500)
            {
                // A definite decline: remember it and let the next attempt use a fresh request id.
                payment.Status = PaymentStatuses.Failed;
                payment.FailureReason = Truncate(ex.Message, 500);
                payment.AttemptNo++;
                await _db.SaveChangesAsync();
                throw;
            }

            payment.Status = PaymentStatuses.Authorized;
            payment.FailureReason = null;
            payment.PayPalOrderId = auth.PayPalOrderId;
            payment.AuthorizationId = auth.AuthorizationId;
            payment.AuthorizationStatus = auth.Status;
            payment.AuthorizedAt = DateTimeOffset.UtcNow;
            payment.AuthorizationExpiresAt = auth.ExpiresAt;
            payment.PaymentMethodId = saved?.PublicId;
            payment.CardBrand = auth.Brand ?? saved?.Brand;
            payment.CardLast4 = auth.Last4 ?? saved?.Last4 ?? card?.Number[^4..];
            order.SetStatus(OrderStatus.Authorized);
            await _db.SaveChangesAsync();
            _logger.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrderId} authorization={AuthorizationId}", orderId, auth.PayPalOrderId, auth.AuthorizationId);
            return ToDto(order, payment);
        });

    // -------------------------------------------------------------- fulfil

    public Task<OrderDto> FulfilAsync(int orderId) =>
        _locks.RunAsync(LockKey(orderId), async () =>
        {
            var (order, payment) = await LoadAsync(orderId, null);
            if (payment.Status is PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
                return ToDto(order, payment);                                   // already fulfilled
            if (payment.Status != PaymentStatuses.Authorized || payment.AuthorizationId is null)
                throw new PaymentRuleException(409, $"Order {orderId} has no payment hold to capture (payment status {payment.Status}).");

            var authId = payment.AuthorizationId;
            var state = await _paypal.GetAuthorizationAsync(authId);
            payment.AuthorizationStatus = state.Status;
            if (state.Status is "VOIDED" or "DENIED")
                throw new PaymentRuleException(409, $"The PayPal authorization {authId} for order {orderId} is {state.Status.ToLowerInvariant()} and cannot be captured. " +
                    "Ask the shopper to pay the order again with another payment, or cancel the order.");
            payment.AuthorizationExpiresAt = state.ExpiresAt ?? payment.AuthorizationExpiresAt;

            var now = DateTimeOffset.UtcNow;
            if (state.ExpiresAt is { } exp && exp <= now)
                authId = await RenewAsync(order, payment, authId, "it expired on " + exp.ToString("u"));

            CaptureInfo capture;
            try
            {
                capture = await _paypal.CaptureAsync(authId, payment.Amount, "eshop-cap-" + authId);
            }
            catch (PayPalException ex) when (!ex.OutcomeUnknown && ex.ProviderStatus is >= 400 and < 500 && ex.ProviderStatus != 409 &&
                                              payment.AuthorizedAt is { } at && now - at > HonorPeriod)
            {
                // Past the honor period PayPal may refuse the capture of a stale hold: renew it once, then retry.
                authId = await RenewAsync(order, payment, authId, "PayPal refused the capture (" + (ex.ProviderName ?? "HTTP " + ex.ProviderStatus) + ")");
                capture = await _paypal.CaptureAsync(authId, payment.Amount, "eshop-cap-" + authId);
            }

            if (capture.Fee is null || capture.Net is null)
                capture = await _paypal.GetCaptureAsync(capture.Id);            // fee/net as PayPal reports them

            payment.Status = PaymentStatuses.Captured;
            payment.CaptureId = capture.Id;
            payment.CaptureStatus = capture.Status;
            payment.CapturedAmount = capture.Amount ?? payment.Amount;
            payment.PayPalFee = capture.Fee;
            payment.NetAmount = capture.Net;
            payment.CapturedAt = DateTimeOffset.UtcNow;
            payment.AuthorizationStatus = "CAPTURED";
            order.SetStatus(OrderStatus.Fulfilled);
            await _db.SaveChangesAsync();
            _logger.LogInformation("Order {OrderId} fulfilled: capture={CaptureId} status={Status}", orderId, capture.Id, capture.Status);
            return ToDto(order, payment);
        });

    /// <summary>Renews a stale authorization; returns the (possibly new) authorization id or throws an operator-actionable 409.</summary>
    private async Task<string> RenewAsync(Order order, OrderPayment payment, string authId, string why)
    {
        var age = DateTimeOffset.UtcNow - (payment.AuthorizedAt ?? DateTimeOffset.UtcNow);
        if (age > MaxAuthorizationAge)
            throw new PaymentRuleException(409, $"The PayPal authorization {authId} for order {order.Id} is stale ({why}) and is older than 29 days, " +
                "so it can no longer be renewed. Have the shopper pay the order again (a new authorization is needed), or cancel the order.");
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(authId, payment.Amount, $"eshop-reauth-{authId}-{payment.ReauthorizationCount}");
            payment.ReauthorizationCount++;
            payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizationExpiresAt = renewed.ExpiresAt;
            payment.AuthorizedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync();
            _logger.LogWarning("Order {OrderId}: stale authorization {Old} renewed as {New}", order.Id, authId, renewed.Id);
            return renewed.Id;
        }
        catch (PayPalException ex) when (!ex.OutcomeUnknown)
        {
            _logger.LogWarning("Order {OrderId}: authorization {AuthorizationId} could not be renewed: {Name} debug_id={DebugId}", order.Id, authId, ex.ProviderName, ex.DebugId);
            throw new PaymentRuleException(409, $"The PayPal authorization {authId} for order {order.Id} is stale ({why}) and PayPal would not renew it " +
                $"({ex.ProviderName ?? "HTTP " + ex.ProviderStatus}). Have the shopper pay the order again with a new authorization, or cancel the order.");
        }
    }

    // -------------------------------------------------------------- cancel

    public Task<OrderDto> CancelAsync(int orderId) =>
        _locks.RunAsync(LockKey(orderId), async () =>
        {
            var (order, payment) = await LoadAsync(orderId, null);
            if (payment.Status == PaymentStatuses.Voided || order.Status == OrderStatus.Cancelled) return ToDto(order, payment);
            if (payment.Status is PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
                throw new PaymentRuleException(409, "The order was already fulfilled and its payment captured; use a refund instead of cancelling.");

            if (payment.Status == PaymentStatuses.Authorized && payment.AuthorizationId is not null)
            {
                var authId = payment.AuthorizationId;
                try
                {
                    await _paypal.VoidAsync(authId, "eshop-void-" + authId);
                }
                catch (PayPalException)
                {
                    // Already voided (a repeat, or a lost answer)? That is the success. Otherwise the error stands.
                    var state = await _paypal.GetAuthorizationAsync(authId);
                    if (state.Status != "VOIDED") throw;
                }
                payment.Status = PaymentStatuses.Voided;
                payment.AuthorizationStatus = "VOIDED";
                payment.VoidStatus = "VOIDED";
                payment.VoidedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                payment.Status = PaymentStatuses.Voided;   // nothing was ever held: no money moved
            }
            order.SetStatus(OrderStatus.Cancelled);
            await _db.SaveChangesAsync();
            _logger.LogInformation("Order {OrderId} cancelled; hold released", orderId);
            return ToDto(order, payment);
        });

    // -------------------------------------------------------------- refund

    public Task<(RefundDto Refund, OrderDto Order)> RefundAsync(string buyerId, int orderId, RefundOrderRequest? request) =>
        _locks.RunAsync(LockKey(orderId), async () =>
        {
            var key = request?.IdempotencyKey?.Trim();
            if (string.IsNullOrEmpty(key) || key.Length > 128) throw new PaymentRuleException(400, "idempotencyKey is required (1-128 characters).");
            if (request!.Amount is { } a && (a <= 0 || decimal.Round(a, 2) != a)) throw new PaymentRuleException(400, "amount must be positive with at most 2 decimals.");

            var (order, payment) = await LoadAsync(orderId, buyerId);

            var existing = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
            if (existing is not null)
            {
                if (request.Amount is { } ra && ra != existing.Amount)
                    throw new PaymentRuleException(409, "This idempotencyKey was already used for a different refund amount.");
                return (ToDto(existing), ToDto(order, payment));       // repeat: the same success, no second refund
            }

            if (payment.CaptureId is null || payment.CapturedAmount is null)
                throw new PaymentRuleException(409, "Only a fulfilled (captured) order can be refunded; cancel an unfulfilled order instead.");
            var refunded = payment.Refunds.Where(Counts).Sum(r => r.Amount);
            var remaining = payment.CapturedAmount.Value - refunded;
            var amount = request.Amount ?? remaining;
            if (remaining <= 0) throw new PaymentRuleException(422, "The captured payment has already been refunded in full.");
            if (amount > remaining) throw new PaymentRuleException(422, $"Refund of {amount:0.00} exceeds the {remaining:0.00} still refundable.");

            var paypalKey = $"{_paypal.IdPrefix}-refund-{orderId}-{PaymentMethodService.Hash(key, 32)}";
            RefundInfo info;
            try
            {
                info = await _paypal.RefundAsync(payment.CaptureId, amount, paypalKey, paypalKey);
            }
            catch (PayPalException ex) when (ex.OutcomeUnknown || ex.ProviderStatus == 409)
            {
                // The call may have landed: PayPal's own record, matched on the key we sent, settles it.
                var found = payment.PayPalOrderId is null ? null : await _paypal.FindRefundByCustomIdAsync(payment.PayPalOrderId, paypalKey);
                if (found is null) throw;
                info = found;
            }

            var row = new PaymentRefund
            {
                OrderPaymentId = payment.Id,
                IdempotencyKey = key,
                PayPalRefundId = info.Id,
                Status = info.Status,
                Amount = info.Amount ?? amount,
            };
            payment.Refunds.Add(row);
            var total = payment.Refunds.Where(Counts).Sum(r => r.Amount);
            var full = total >= payment.CapturedAmount.Value;
            payment.Status = full ? PaymentStatuses.Refunded : PaymentStatuses.PartiallyRefunded;
            order.SetStatus(full ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
            await _db.SaveChangesAsync();
            _logger.LogInformation("Order {OrderId} refund {RefundId} of {Amount} ({Status})", orderId, info.Id, row.Amount, info.Status);
            return (ToDto(row), ToDto(order, payment));
        });

    // ------------------------------------------------------------- helpers

    private static bool Counts(PaymentRefund r) => r.Status is not ("FAILED" or "CANCELLED");

    private static string LockKey(int orderId) => "order:" + orderId;

    private async Task<(Order Order, OrderPayment Payment)> LoadAsync(int orderId, string? buyerId)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null || (buyerId is not null && order.BuyerId != buyerId))
            throw new PaymentRuleException(404, "Order not found.");
        return (order, await GetOrCreatePaymentAsync(order));
    }

    private async Task<OrderPayment> GetOrCreatePaymentAsync(Order order)
    {
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == order.Id);
        if (payment is not null) return payment;
        payment = Synthetic(order);
        _db.OrderPayments.Add(payment);
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateException)
        {
            _db.Entry(payment).State = EntityState.Detached;      // lost a race to create it: use the winner's row
            payment = await _db.OrderPayments.FirstAsync(p => p.OrderId == order.Id);
        }
        return payment;
    }

    private OrderPayment Synthetic(Order order) => new()
    {
        OrderId = order.Id,
        BuyerId = order.BuyerId,
        Currency = _paypal.Currency,
        Amount = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
    };

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

    private static RefundDto ToDto(PaymentRefund r) => new(r.PayPalRefundId ?? "", r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt);

    private static OrderDto ToDto(Order o, OrderPayment p) => new(o.Id, o.OrderDate, o.Status, p.Amount, p.Currency,
        o.OrderItems.Select(i => new OrderItemDto(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        new PaymentDto(p.Status, p.Currency, p.Amount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.Refunds.Where(Counts).Sum(r => r.Amount),
            p.CardBrand, p.CardLast4, p.FailureReason, p.Refunds.Select(ToDto).ToList()));
}
