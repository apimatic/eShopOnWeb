using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public sealed record OrderLine(int CatalogItemId, int Quantity);

public sealed record PayOrderCommand(CardInput? Card, string? PaymentMethodId);

/// <summary>
/// Order placement and the money movement that follows: authorize at checkout, capture at fulfilment,
/// void on cancel, refund after fulfilment. Operations on one order run one at a time and every one is
/// idempotent in effect: repeating it returns what is already there.
/// </summary>
public class PaymentOrderService
{
    private const int MaxQuantity = 1000;
    private static readonly TimeSpan MaxReauthorizeAge = TimeSpan.FromDays(29);

    private readonly IRepository<Order> _orders;
    private readonly IReadRepository<CatalogItem> _catalog;
    private readonly IRepository<SavedCard> _cards;
    private readonly IPaymentGateway _gateway;
    private readonly IKeyedTurns _turns;
    private readonly IUriComposer _uriComposer;
    private readonly IAppLogger<PaymentOrderService> _logger;
    private readonly TimeProvider _time;

    public PaymentOrderService(IRepository<Order> orders, IReadRepository<CatalogItem> catalog, IRepository<SavedCard> cards,
        IPaymentGateway gateway, IKeyedTurns turns, IUriComposer uriComposer, IAppLogger<PaymentOrderService> logger,
        TimeProvider? time = null)
    {
        _orders = orders;
        _catalog = catalog;
        _cards = cards;
        _gateway = gateway;
        _turns = turns;
        _uriComposer = uriComposer;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    // ---------------------------------------------------------------- orders

    public async Task<Order> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLine> lines, Address? shipTo, CancellationToken ct)
    {
        if (lines == null || lines.Count == 0)
            throw PaymentException.Invalid("An order needs at least one item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > MaxQuantity))
            throw PaymentException.Invalid($"Quantity must be between 1 and {MaxQuantity}.");

        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLine(g.Key, g.Sum(l => l.Quantity))).ToList();
        var ids = merged.Select(l => l.CatalogItemId).ToArray();
        var catalogItems = await _catalog.ListAsync(new CatalogItemsSpecification(ids), ct);
        var missing = ids.Except(catalogItems.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw PaymentException.Invalid("Unknown catalog item id(s): " + string.Join(", ", missing));

        var items = merged.Select(line =>
        {
            var item = catalogItems.First(c => c.Id == line.CatalogItemId);
            var pic = string.IsNullOrEmpty(item.PictureUri) ? "no-image.png" : item.PictureUri;
            return new OrderItem(new CatalogItemOrdered(item.Id, item.Name, _uriComposer.ComposePicUri(pic)), item.Price, line.Quantity);
        }).ToList();

        var order = new Order(buyerId, shipTo ?? new Address("n/a", "n/a", "n/a", "n/a", "n/a"), items);
        if (MoneyFormat.Minor(order.Total(), _gateway.Currency) <= 0)
            throw PaymentException.Invalid("The order total must be greater than zero.");

        return await _orders.AddAsync(order, ct);
    }

    public Task<List<Order>> MyOrdersAsync(string buyerId, CancellationToken ct) =>
        _orders.ListAsync(new OrdersWithPaymentByBuyerSpec(buyerId), ct);

    private async Task<Order> LoadAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _orders.FirstOrDefaultAsync(new OrderWithPaymentByIdSpec(orderId), ct);
        // Another shopper's order is indistinguishable from a missing one.
        if (order == null || (buyerId != null && !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal)))
            throw PaymentException.NotFound("Order not found.");
        return order;
    }

    private static string Key(int orderId) => "order:" + orderId.ToString(CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- pay (authorize)

    public Task<Order> PayAsync(string buyerId, int orderId, PayOrderCommand command, CancellationToken ct)
    {
        if ((command.Card == null) == string.IsNullOrWhiteSpace(command.PaymentMethodId))
            throw PaymentException.Invalid("Provide either card details or a paymentMethodId.");
        if (command.Card != null) CardValidation.Validate(command.Card);

        return _turns.RunAsync(Key(orderId), async () =>
        {
            var order = await LoadAsync(orderId, buyerId, ct);

            // A repeat (double click, retry): the hold is already there, so that is the answer.
            if (order.Payment?.AuthorizationId != null && order.Status != OrderStatus.AwaitingPayment)
                return order;
            if (order.Status != OrderStatus.AwaitingPayment)
                throw PaymentException.Conflict($"Order is {order.Status}; it cannot be paid.");

            SavedCard? saved = null;
            if (command.PaymentMethodId != null)
            {
                saved = await _cards.FirstOrDefaultAsync(new SavedCardByOwnerAndIdSpec(buyerId, command.PaymentMethodId), ct)
                    ?? throw PaymentException.NotFound("Saved card not found.");
            }

            var payment = order.EnsurePayment(_gateway.Currency);
            payment.Amount = order.Total();
            payment.Currency = _gateway.Currency;
            payment.PaymentMethodId = saved?.PaymentMethodId;
            payment.CardBrand = saved?.Brand;
            payment.CardLast4 = saved?.Last4;
            try
            {
                var gOrder = await ObtainAuthorizedOrderAsync(order, payment, command, saved, ct);
                var auth = gOrder.Authorizations.First();
                if (MoneyFormat.Minor(auth.Amount, auth.Currency) != MoneyFormat.Minor(payment.Amount, payment.Currency))
                    throw new PaymentException(500, "The amount held by the processor does not equal the order total; the hold was not accepted.");
                payment.AuthorizationId = auth.Id;
                payment.AuthorizationStatus = auth.Status;
                payment.AuthorizedAt = auth.CreatedAt ?? _time.GetUtcNow();
                payment.AuthorizationExpiresAt = auth.ExpiresAt;
                order.SetStatus(OrderStatus.Authorized);
                await _orders.UpdateAsync(order, ct);
                _logger.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrderId} authorization={AuthorizationId}", orderId, payment.PayPalOrderId!, auth.Id);
                return order;
            }
            catch (PaymentGatewayException ex)
            {
                await _orders.UpdateAsync(order, ct); // keeps the PayPal order id / attempt counter for the retry
                throw PaymentErrors.From(ex);
            }
        }, ct);
    }

    private async Task<GatewayOrder> ObtainAuthorizedOrderAsync(Order order, OrderPayment payment, PayOrderCommand command, SavedCard? saved, CancellationToken ct)
    {
        GatewayOrder? gOrder = null;

        // A previous request got as far as creating the PayPal order: look at it rather than creating another.
        if (payment.PayPalOrderId != null)
        {
            gOrder = await _gateway.GetOrderAsync(payment.PayPalOrderId, ct);
            if (gOrder.Authorizations.Count == 0 && !IsApproved(gOrder))
            {
                payment.Attempt++;
                payment.PayPalOrderId = null;
                gOrder = null;
            }
        }

        if (gOrder == null)
        {
            try
            {
                gOrder = await _gateway.CreateOrderAsync(new CreateGatewayOrder(payment.Amount, payment.Currency,
                    "eshop-order-" + order.Id.ToString(CultureInfo.InvariantCulture),
                    $"eshop-{order.Id}-create-{payment.Attempt}", command.Card, saved?.PaymentMethodId), ct);
            }
            catch (PaymentGatewayException ex) when (ex.Kind == GatewayFailureKind.Rejected)
            {
                payment.Attempt++; // a definitive refusal: the next try must not replay this request id
                throw;
            }
            payment.PayPalOrderId = gOrder.Id;
            await _orders.UpdateAsync(order, ct); // remember it, so a retry can look at it

            // The create answer may not list a hold PayPal already placed: look at the order itself.
            if (gOrder.Authorizations.Count == 0 && !gOrder.RequiresPayerAction)
                gOrder = await _gateway.GetOrderAsync(gOrder.Id, ct);
        }

        if (gOrder.RequiresPayerAction)
        {
            payment.Attempt++;
            payment.PayPalOrderId = null;
            await _orders.UpdateAsync(order, ct);
            throw new PaymentException(422, "PayPal requires the shopper to approve this card payment in a browser (e.g. 3-D Secure), which this API does not support.");
        }

        if (gOrder.Authorizations.Count == 0)
        {
            if (!IsApproved(gOrder))
                throw new PaymentException(422, $"PayPal order is {gOrder.Status}; the card payment cannot be authorized.");
            try
            {
                gOrder = await _gateway.AuthorizeOrderAsync(gOrder.Id, $"eshop-{order.Id}-authorize-{payment.Attempt}", ct);
            }
            catch (PaymentGatewayException ex) when (ex.Kind is GatewayFailureKind.OutcomeUnknown or GatewayFailureKind.Rejected)
            {
                // It may have landed (cut-off answer, or "already authorized"): the order itself says.
                gOrder = await _gateway.GetOrderAsync(gOrder.Id, ct);
                if (gOrder.Authorizations.Count == 0)
                {
                    if (ex.Kind == GatewayFailureKind.Rejected) payment.Attempt++;
                    throw;
                }
            }
            if (gOrder.Authorizations.Count == 0)
                throw new PaymentException(422, "PayPal did not return an authorization for this payment.");
        }

        var first = gOrder.Authorizations[0];
        if (string.Equals(first.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
            throw new PaymentException(422, "The card payment was declined by PayPal.");
        return gOrder;
    }

    private static bool IsApproved(GatewayOrder o) => string.Equals(o.Status, "APPROVED", StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- fulfil (capture)

    public Task<Order> FulfilAsync(int orderId, CancellationToken ct)
    {
        return _turns.RunAsync(Key(orderId), async () =>
        {
            var order = await LoadAsync(orderId, null, ct);
            var payment = order.Payment;

            if (payment?.CaptureId != null && order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
                return order; // already fulfilled: the record in that state is the answer
            if (order.Status == OrderStatus.Cancelled)
                throw PaymentException.Conflict("Order is cancelled and cannot be fulfilled.");
            if (order.Status != OrderStatus.Authorized || payment?.AuthorizationId == null)
                throw PaymentException.Conflict("Order has no payment hold to capture (status: " + order.Status + ").");

            try
            {
                GatewayCapture capture;
                if (payment.CaptureId != null)
                {
                    capture = await _gateway.GetCaptureAsync(payment.CaptureId, ct);
                }
                else
                {
                    capture = await CaptureAsync(order, payment, ct);
                }

                if (capture.Status.Equals("DECLINED", StringComparison.OrdinalIgnoreCase) || capture.Status.Equals("FAILED", StringComparison.OrdinalIgnoreCase))
                    throw new PaymentException(422, $"PayPal reports the capture as {capture.Status}; the order stays authorized.");
                if (MoneyFormat.Minor(capture.Amount, capture.Currency) != MoneyFormat.Minor(payment.Amount, payment.Currency))
                    throw new PaymentException(500, "Captured amount does not equal the order total; operator review required.");

                payment.CaptureId = capture.Id;
                payment.CaptureStatus = capture.Status;
                payment.CapturedAmount = capture.Amount;
                payment.PayPalFee = capture.Fee;
                payment.NetAmount = capture.Net;
                payment.CapturedAt = capture.CreatedAt ?? _time.GetUtcNow();
                payment.AuthorizationStatus = "CAPTURED";
                order.SetStatus(OrderStatus.Fulfilled);
                await _orders.UpdateAsync(order, ct);
                _logger.LogInformation("Order {OrderId} fulfilled: capture={CaptureId} status={Status}", orderId, capture.Id, capture.Status);
                return order;
            }
            catch (PaymentGatewayException ex)
            {
                throw PaymentErrors.From(ex);
            }
        }, ct);
    }

    private async Task<GatewayCapture> CaptureAsync(Order order, OrderPayment payment, CancellationToken ct)
    {
        var auth = await _gateway.GetAuthorizationAsync(payment.AuthorizationId!, ct);
        var existing = await TryAdoptCaptureAsync(order, payment, auth, ct);
        if (existing != null) return existing;

        if (auth.Status.Equals("VOIDED", StringComparison.OrdinalIgnoreCase))
            throw PaymentException.Conflict($"The payment hold {auth.Id} was voided at PayPal; the shopper must pay again.");
        if (auth.Status.Equals("DENIED", StringComparison.OrdinalIgnoreCase))
            throw PaymentException.Conflict($"The payment hold {auth.Id} was denied by PayPal; the shopper must pay again.");

        var renewed = false;
        if (IsStale(auth))
        {
            auth = await RenewAsync(order, payment, auth, ct);
            renewed = true;
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var captured = await _gateway.CaptureAsync(auth.Id, payment.Amount,
                    $"eshop-{order.Id}-capture-{auth.Id}", ct);
                try { return await _gateway.GetCaptureAsync(captured.Id, ct); }
                catch (PaymentGatewayException) { return captured; }
            }
            catch (PaymentGatewayException ex) when (ex.Kind == GatewayFailureKind.OutcomeUnknown)
            {
                auth = await _gateway.GetAuthorizationAsync(auth.Id, ct);
                var landed = await TryAdoptCaptureAsync(order, payment, auth, ct);
                if (landed != null) return landed;
                throw;
            }
            catch (PaymentGatewayException ex) when (ex.Kind == GatewayFailureKind.Rejected && !renewed && attempt == 0)
            {
                // The hold may have gone stale between our read and the capture: look again, renew once.
                auth = await _gateway.GetAuthorizationAsync(auth.Id, ct);
                var landed = await TryAdoptCaptureAsync(order, payment, auth, ct);
                if (landed != null) return landed;
                if (!IsStale(auth)) throw;
                auth = await RenewAsync(order, payment, auth, ct);
                renewed = true;
            }
        }
    }

    private async Task<GatewayCapture?> TryAdoptCaptureAsync(Order order, OrderPayment payment, GatewayAuthorization auth, CancellationToken ct)
    {
        if (!auth.Status.Equals("CAPTURED", StringComparison.OrdinalIgnoreCase) &&
            !auth.Status.Equals("PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
            return null;
        // The authorization is already used: a capture exists (a previous fulfil got cut off). Find it.
        var gOrder = await _gateway.GetOrderAsync(payment.PayPalOrderId!, ct);
        var capture = gOrder.Captures.FirstOrDefault(c => MoneyFormat.Minor(c.Amount, c.Currency) == MoneyFormat.Minor(payment.Amount, payment.Currency));
        if (capture == null)
            throw PaymentException.Conflict($"Authorization {auth.Id} is {auth.Status} at PayPal but no capture for the full order total was found; operator review required.");
        try { return await _gateway.GetCaptureAsync(capture.Id, ct); }
        catch (PaymentGatewayException) { return capture; }
    }

    private bool IsStale(GatewayAuthorization auth) =>
        auth.Status.Equals("CREATED", StringComparison.OrdinalIgnoreCase) &&
        auth.ExpiresAt != null && auth.ExpiresAt <= _time.GetUtcNow();

    private async Task<GatewayAuthorization> RenewAsync(Order order, OrderPayment payment, GatewayAuthorization auth, CancellationToken ct)
    {
        var origin = payment.AuthorizedAt ?? auth.CreatedAt ?? DateTimeOffset.MinValue;
        var expiry = auth.ExpiresAt?.ToString("u", CultureInfo.InvariantCulture);
        if (_time.GetUtcNow() - origin > MaxReauthorizeAge)
            throw PaymentException.Conflict(
                $"The payment hold {auth.Id} for order {order.Id} expired on {expiry} and is too old to be renewed (PayPal allows renewal for 29 days). " +
                "It cannot be captured: cancel this order and ask the shopper to place and pay a new one.");
        try
        {
            var renewed = await _gateway.ReauthorizeAsync(auth.Id, payment.Amount,
                $"eshop-{order.Id}-reauth-{auth.Id}-{auth.ExpiresAt?.ToUnixTimeSeconds()}", ct);
            payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizationExpiresAt = renewed.ExpiresAt;
            await _orders.UpdateAsync(order, ct);
            return renewed;
        }
        catch (PaymentGatewayException ex) when (ex.Kind is GatewayFailureKind.Rejected or GatewayFailureKind.NotFound)
        {
            throw PaymentException.Conflict(
                $"The payment hold {auth.Id} for order {order.Id} expired on {expiry} and PayPal refused to renew it ({string.Join(", ", ex.Issues)}). " +
                "It cannot be captured: cancel this order and ask the shopper to place and pay a new one." +
                (ex.DebugId != null ? " PayPal debug id: " + ex.DebugId : string.Empty));
        }
    }

    // ---------------------------------------------------------------- cancel (void)

    public Task<Order> CancelAsync(int orderId, CancellationToken ct)
    {
        return _turns.RunAsync(Key(orderId), async () =>
        {
            var order = await LoadAsync(orderId, null, ct);
            var payment = order.Payment;

            if (order.Status == OrderStatus.Cancelled) return order; // repeat
            if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
                throw PaymentException.Conflict("Order is already fulfilled; use a refund instead.");

            if (order.Status == OrderStatus.Authorized && payment?.AuthorizationId != null)
            {
                try
                {
                    await VoidAsync(order, payment, ct);
                }
                catch (PaymentGatewayException ex)
                {
                    throw PaymentErrors.From(ex);
                }
                payment.AuthorizationStatus = "VOIDED";
            }
            order.SetStatus(OrderStatus.Cancelled);
            await _orders.UpdateAsync(order, ct);
            _logger.LogInformation("Order {OrderId} cancelled", orderId);
            return order;
        }, ct);
    }

    private async Task VoidAsync(Order order, OrderPayment payment, CancellationToken ct)
    {
        try
        {
            await _gateway.VoidAsync(payment.AuthorizationId!, $"eshop-{order.Id}-void-{payment.AuthorizationId}", ct);
        }
        catch (PaymentGatewayException ex) when (ex.Kind is GatewayFailureKind.OutcomeUnknown or GatewayFailureKind.Rejected)
        {
            var auth = await _gateway.GetAuthorizationAsync(payment.AuthorizationId!, ct);
            if (auth.Status.Equals("VOIDED", StringComparison.OrdinalIgnoreCase)) return;
            if (auth.Status.Equals("CAPTURED", StringComparison.OrdinalIgnoreCase) || auth.Status.Equals("PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
                throw PaymentException.Conflict("The payment was already captured at PayPal; fulfil the order and refund it instead of cancelling.");
            throw;
        }
    }

    // ---------------------------------------------------------------- refunds

    public Task<(Order Order, OrderRefund Refund)> RefundAsync(string buyerId, int orderId, string idempotencyKey, decimal? amount, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 80)
            throw PaymentException.Invalid("An idempotency key of 1-80 characters is required.");

        return _turns.RunAsync(Key(orderId), async () =>
        {
            var order = await LoadAsync(orderId, buyerId, ct);
            var payment = order.Payment;
            if (payment?.CaptureId == null ||
                order.Status is not (OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded))
                throw PaymentException.Conflict("Only a fulfilled (captured) order can be refunded.");

            if (amount is <= 0m)
                throw PaymentException.Invalid("Refund amount must be greater than zero.");
            if (amount != null && MoneyFormat.Minor(amount.Value, payment.Currency) != MoneyFormat.Minor(MoneyFormat.Round(amount.Value, payment.Currency), payment.Currency))
                throw PaymentException.Invalid("Refund amount has more decimals than the currency allows.");

            var refund = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);
            if (refund != null)
            {
                if (amount != null && MoneyFormat.Minor(amount.Value, payment.Currency) != MoneyFormat.Minor(refund.Amount, payment.Currency))
                    throw PaymentException.Conflict("This idempotency key was already used for a refund of a different amount.");
                if (refund.PayPalRefundId != null && refund.CountsAgainstCapture())
                    return (order, refund); // repeat: the refund is already there
                if (!refund.CountsAgainstCapture())
                {
                    // it failed earlier: a new attempt under the same key, with fresh PayPal request ids
                    EnsureCapacity(payment, refund.Amount);
                    refund.Attempt++;
                    refund.Status = OrderRefund.RequestedStatus;
                    refund.PayPalRefundId = null;
                }
            }
            else
            {
                var value = MoneyFormat.Round(amount ?? payment.RefundableAmount(), payment.Currency);
                if (value <= 0m)
                    throw PaymentException.Conflict("Nothing left to refund on this order.");
                EnsureCapacity(payment, value);
                refund = new OrderRefund(idempotencyKey, value);
                payment.AddRefund(refund);
            }
            // reserve the amount before PayPal is called, so concurrent refunds cannot exceed the capture
            await _orders.UpdateAsync(order, ct);

            var tag = RefundTag(order.Id, idempotencyKey);
            try
            {
                var gRefund = await FindRefundAsync(payment, tag, ct); // a cut-off earlier request may have landed
                gRefund ??= await _gateway.RefundAsync(payment.CaptureId, refund.Amount, tag, $"{tag}-{refund.Attempt}", ct);
                refund.PayPalRefundId = gRefund.Id;
                refund.Status = gRefund.Status;
            }
            catch (PaymentGatewayException ex) when (ex.Kind == GatewayFailureKind.OutcomeUnknown)
            {
                GatewayRefund? landed = null;
                try { landed = await FindRefundAsync(payment, tag, ct); } catch (PaymentGatewayException) { }
                if (landed == null) throw PaymentErrors.From(ex);
                refund.PayPalRefundId = landed.Id;
                refund.Status = landed.Status;
            }
            catch (PaymentGatewayException ex)
            {
                if (ex.Kind != GatewayFailureKind.Unavailable)
                    refund.Status = "FAILED";
                await _orders.UpdateAsync(order, ct);
                throw PaymentErrors.From(ex);
            }

            order.SetStatus(MoneyFormat.Minor(payment.RefundableAmount(), payment.Currency) <= 0 ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
            await _orders.UpdateAsync(order, ct);
            _logger.LogInformation("Order {OrderId} refund {RefundId} {Amount} {Status}", orderId, refund.PayPalRefundId!, refund.Amount, refund.Status);
            return (order, refund);
        }, ct);
    }

    private async Task<GatewayRefund?> FindRefundAsync(OrderPayment payment, string tag, CancellationToken ct)
    {
        if (payment.PayPalOrderId == null) return null;
        var gOrder = await _gateway.GetOrderAsync(payment.PayPalOrderId, ct);
        return gOrder.Refunds.FirstOrDefault(r => r.CustomId == tag);
    }

    private static void EnsureCapacity(OrderPayment payment, decimal wanted)
    {
        if (MoneyFormat.Minor(wanted, payment.Currency) > MoneyFormat.Minor(payment.RefundableAmount(), payment.Currency))
            throw new PaymentException(422,
                $"Refund of {wanted.ToString(CultureInfo.InvariantCulture)} exceeds what is still refundable ({payment.RefundableAmount().ToString(CultureInfo.InvariantCulture)} of {payment.CapturedAmount?.ToString(CultureInfo.InvariantCulture)} captured).");
    }

    private static string RefundTag(int orderId, string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()[..24];
        return $"eshop-r-{orderId}-{hash}";
    }
}
