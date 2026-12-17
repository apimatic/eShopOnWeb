using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext context,
        IPayPalClient payPalClient,
        IOptions<PayPalSettings> settings,
        ILogger<PaymentService> logger)
    {
        _context = context;
        _payPalClient = payPalClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<OrderPaymentView> CreateOrderAsync(
        string buyerId,
        CreateOrderInput input,
        CancellationToken cancellationToken = default)
    {
        if (input.Items is null || input.Items.Count == 0)
        {
            throw new PaymentOperationException(400, "ORDER_ITEMS_REQUIRED", "At least one catalog item is required.");
        }

        var grouped = new Dictionary<int, int>();
        foreach (var item in input.Items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new PaymentOperationException(400, "INVALID_CATALOG_ITEM", "Catalog item id must be positive.");
            }

            if (item.Quantity <= 0)
            {
                throw new PaymentOperationException(400, "INVALID_QUANTITY", "Item quantity must be positive.");
            }

            grouped[item.CatalogItemId] = grouped.TryGetValue(item.CatalogItemId, out var existing)
                ? existing + item.Quantity
                : item.Quantity;
        }

        var ids = grouped.Keys.ToList();
        var catalogItems = await _context.CatalogItems
            .Where(i => ids.Contains(i.Id))
            .ToListAsync(cancellationToken);

        var missingId = ids.FirstOrDefault(id => catalogItems.All(c => c.Id != id));
        if (missingId != 0)
        {
            throw new PaymentOperationException(400, "CATALOG_ITEM_NOT_FOUND", $"Catalog item {missingId} was not found.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var entry in grouped)
        {
            var catalogItem = catalogItems.First(c => c.Id == entry.Key);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri) ? "eShopOnWeb" : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, entry.Value));
        }

        var address = input.ShippingAddress ?? new Address("123 Main St", "Kent", "OH", "US", "44240");
        var order = new Order(buyerId, address, orderItems);
        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);

        var currency = _settings.GetCurrency();
        var amount = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        var payment = new Payment(order.Id, buyerId, amount, currency);
        _context.Payments.Add(payment);
        await _context.SaveChangesAsync(cancellationToken);

        return BuildOrderView(order, payment, Array.Empty<Refund>());
    }

    public async Task<IReadOnlyList<OrderPaymentView>> GetMyOrdersAsync(
        string buyerId,
        CancellationToken cancellationToken = default)
    {
        var orders = await _context.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var payments = await _context.Payments
            .AsNoTracking()
            .Include(p => p.Refunds)
            .Where(p => p.BuyerId == buyerId)
            .ToListAsync(cancellationToken);

        var paymentByOrder = payments.ToDictionary(p => p.OrderId);
        return orders
            .Select(order =>
            {
                paymentByOrder.TryGetValue(order.Id, out var payment);
                return BuildOrderView(order, payment, payment?.Refunds ?? (IReadOnlyCollection<Refund>)Array.Empty<Refund>());
            })
            .ToList();
    }

    public async Task<SavedCardView> SaveCardAsync(
        string ownerId,
        CardDetailsDto cardDto,
        CancellationToken cancellationToken = default)
    {
        var card = cardDto.ToPayPalCard(BillingAddressDto.Default());
        var customerId = DeriveCustomerId(ownerId);
        var requestId = $"eshop-card-save-{Guid.NewGuid():N}";

        PayPalPaymentTokenResponse response;
        try
        {
            response = await _payPalClient.CreatePaymentTokenAsync(card, customerId, requestId, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "save the payment method");
        }

        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(502, "PAYPAL_INVALID_RESPONSE", "PayPal did not return a saved payment method id.");
        }

        var brand = string.IsNullOrWhiteSpace(response.PaymentSource?.Card?.Brand)
            ? "CARD"
            : response.PaymentSource!.Card!.Brand!;
        var last4 = response.PaymentSource?.Card?.LastDigits;
        if (string.IsNullOrWhiteSpace(last4))
        {
            last4 = card.Number[^4..];
        }

        var expiry = response.PaymentSource?.Card?.Expiry ?? card.Expiry;
        var paymentMethod = new PaymentMethod(ownerId, response.Id!, brand, last4!, expiry);
        _context.PaymentMethods.Add(paymentMethod);
        await _context.SaveChangesAsync(cancellationToken);

        return ToSavedCardView(paymentMethod);
    }

    public async Task<IReadOnlyList<SavedCardView>> GetCardsAsync(
        string ownerId,
        CancellationToken cancellationToken = default)
    {
        var cards = await _context.PaymentMethods
            .AsNoTracking()
            .Where(p => p.OwnerId == ownerId)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(cancellationToken);

        return cards.Select(ToSavedCardView).ToList();
    }

    public async Task<SavedCardView> DeleteCardAsync(
        string ownerId,
        int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        var card = await _context.PaymentMethods
            .FirstOrDefaultAsync(p => p.Id == paymentMethodId && p.OwnerId == ownerId, cancellationToken);

        if (card is null)
        {
            throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Payment method was not found.");
        }

        try
        {
            await _payPalClient.DeletePaymentTokenAsync(card.CardId!, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "delete the payment method");
        }

        var view = ToSavedCardView(card);
        _context.PaymentMethods.Remove(card);
        await _context.SaveChangesAsync(cancellationToken);
        return view;
    }

    public async Task<OrderPaymentView> PayOrderAsync(
        string buyerId,
        int orderId,
        PayOrderInput input,
        CancellationToken cancellationToken = default)
    {
        if (!input.PaymentMethodId.HasValue && input.Card is null)
        {
            throw new PaymentOperationException(400, "PAYMENT_SOURCE_REQUIRED", "Provide card details or a paymentMethodId.");
        }

        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await _context.Orders
                .Include(o => o.OrderItems)
                    .ThenInclude(i => i.ItemOrdered)
                .FirstOrDefaultAsync(o => o.Id == orderId && o.BuyerId == buyerId, cancellationToken);

            if (order is null)
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order was not found.");
            }

            var payment = await _context.Payments
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);

            if (payment is null)
            {
                payment = new Payment(order.Id, buyerId, decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero), _settings.GetCurrency());
                _context.Payments.Add(payment);
                await _context.SaveChangesAsync(cancellationToken);
            }

            if (payment.Status == PaymentStatuses.Authorized)
            {
                return BuildOrderView(order, payment, payment.Refunds);
            }

            if (payment.Status == PaymentStatuses.Captured ||
                payment.Status == PaymentStatuses.PartiallyRefunded ||
                payment.Status == PaymentStatuses.Refunded)
            {
                throw new PaymentOperationException(409, "ORDER_ALREADY_PAID", "Order has already been paid.");
            }

            if (payment.Status == PaymentStatuses.Cancelled)
            {
                throw new PaymentOperationException(409, "ORDER_CANCELLED", "Order has been cancelled and cannot be paid.");
            }

            PayPalCardPaymentSource source;
            if (input.PaymentMethodId.HasValue)
            {
                var savedCard = await _context.PaymentMethods
                    .FirstOrDefaultAsync(p => p.Id == input.PaymentMethodId.Value && p.OwnerId == buyerId, cancellationToken);

                if (savedCard is null || string.IsNullOrWhiteSpace(savedCard.CardId))
                {
                    throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Payment method was not found.");
                }

                source = new PayPalCardPaymentSource { VaultId = savedCard.CardId };
            }
            else
            {
                var card = input.Card!.ToPayPalCard(BillingAddressDto.FromOrderAddress(order.ShipToAddress));
                source = new PayPalCardPaymentSource { Card = card };
            }

            var currency = string.IsNullOrWhiteSpace(payment.Currency) ? _settings.GetCurrency() : payment.Currency;
            var amount = decimal.Round(payment.Amount, 2, MidpointRounding.AwayFromZero);
            if (amount <= 0)
            {
                throw new PaymentOperationException(400, "INVALID_ORDER_TOTAL", "Order total must be greater than zero.");
            }

            var attempt = payment.BeginPayAttempt();
            await _context.SaveChangesAsync(cancellationToken);

            if (string.IsNullOrWhiteSpace(payment.PayPalOrderId))
            {
                var createRequestId = $"eshop-{payment.InvoiceId}-create";
                try
                {
                    var payPalOrder = await _payPalClient.CreateOrderAsync(
                        amount,
                        currency,
                        $"order-{orderId}",
                        payment.InvoiceId,
                        payment.InvoiceId,
                        createRequestId,
                        cancellationToken);

                    if (string.IsNullOrWhiteSpace(payPalOrder.Id))
                    {
                        throw new PaymentOperationException(502, "PAYPAL_INVALID_RESPONSE", "PayPal did not return an order id.");
                    }

                    payment.SetPayPalOrderId(payPalOrder.Id!);
                    await _context.SaveChangesAsync(cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    payment.SetLastError(ex.Message);
                    await _context.SaveChangesAsync(cancellationToken);
                    throw MapPayPalException(ex, "create the PayPal order");
                }
            }

            var authorizeRequestId = $"eshop-{payment.InvoiceId}-authorize-{attempt}";
            PayPalAuthorizeOutcome outcome;
            try
            {
                outcome = await _payPalClient.AuthorizeOrderAsync(
                    payment.PayPalOrderId!,
                    source,
                    authorizeRequestId,
                    cancellationToken);
            }
            catch (PayPalApiException ex) when (IsAlreadyAuthorizedError(ex))
            {
                outcome = await RecoverAuthorizationAsync(payment.PayPalOrderId!, cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                payment.SetLastError(ex.Message);
                await _context.SaveChangesAsync(cancellationToken);
                throw MapPayPalException(ex, "authorize the payment");
            }

            if (outcome.RequiresPayerAction)
            {
                var message = "PayPal requires shopper browser approval (for example a 3-D Secure challenge) for this card payment. No funds were held.";
                payment.SetLastError(message);
                await _context.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(422, "PAYER_ACTION_REQUIRED", message);
            }

            if (outcome.Authorization is null || string.IsNullOrWhiteSpace(outcome.Authorization.Id))
            {
                var message = "PayPal did not return an authorization id.";
                payment.SetLastError(message);
                await _context.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(502, "PAYPAL_INVALID_RESPONSE", message);
            }

            var authorizationStatus = string.IsNullOrWhiteSpace(outcome.Authorization.Status)
                ? "CREATED"
                : outcome.Authorization.Status!;

            if (IsFailedAuthorizationStatus(authorizationStatus))
            {
                var message = $"PayPal returned authorization status {authorizationStatus}.";
                payment.SetLastError(message);
                await _context.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(422, "PAYMENT_DECLINED", message);
            }

            var now = DateTimeOffset.UtcNow;
            payment.MarkAuthorized(
                outcome.Authorization.Id!,
                authorizationStatus,
                ParseDate(outcome.Authorization.ExpirationTime),
                ParseDate(outcome.Authorization.CreateTime),
                now);

            await _context.SaveChangesAsync(cancellationToken);
            return BuildOrderView(order, payment, payment.Refunds);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OrderPaymentView> FulfilOrderAsync(
        int orderId,
        CancellationToken cancellationToken = default)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await _context.Orders
                .Include(o => o.OrderItems)
                    .ThenInclude(i => i.ItemOrdered)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

            if (order is null)
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order was not found.");
            }

            var payment = await _context.Payments
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);

            if (payment is null)
            {
                throw new PaymentOperationException(409, "ORDER_NOT_PAID", "Order has no payment and cannot be fulfilled.");
            }

            if (payment.Status == PaymentStatuses.Captured ||
                payment.Status == PaymentStatuses.PartiallyRefunded ||
                payment.Status == PaymentStatuses.Refunded)
            {
                return BuildOrderView(order, payment, payment.Refunds);
            }

            if (payment.Status == PaymentStatuses.Cancelled)
            {
                throw new PaymentOperationException(409, "ORDER_CANCELLED", "Order has been cancelled and cannot be fulfilled.");
            }

            if (payment.Status != PaymentStatuses.Authorized || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                throw new PaymentOperationException(409, "ORDER_NOT_PAID", "Order has not been authorized and cannot be fulfilled.");
            }

            var currency = string.IsNullOrWhiteSpace(payment.Currency) ? _settings.GetCurrency() : payment.Currency;
            var amount = decimal.Round(payment.Amount, 2, MidpointRounding.AwayFromZero);
            var now = DateTimeOffset.UtcNow;

            PayPalAuthorization? liveAuthorization = null;
            try
            {
                liveAuthorization = await _payPalClient.GetAuthorizationAsync(payment.AuthorizationId!, cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                _logger.LogWarning(
                    "Could not refresh PayPal authorization {AuthorizationId} for order {OrderId}: {ErrorName}",
                    payment.AuthorizationId,
                    orderId,
                    ex.Name);
            }

            if (liveAuthorization is not null)
            {
                if (!string.IsNullOrWhiteSpace(liveAuthorization.Id) &&
                    !string.Equals(liveAuthorization.Id, payment.AuthorizationId, StringComparison.Ordinal))
                {
                    payment.UpdateAfterReauthorize(
                        liveAuthorization.Id!,
                        liveAuthorization.Status ?? payment.AuthorizationStatus ?? "CREATED",
                        ParseDate(liveAuthorization.ExpirationTime),
                        payment.LastAuthorizedAt ?? payment.AuthorizedAt ?? now);
                    await _context.SaveChangesAsync(cancellationToken);
                }

                if (IsAlreadyCapturedStatus(liveAuthorization.Status))
                {
                    var recovered = await TryRecoverCaptureAsync(payment, order, currency, cancellationToken);
                    if (recovered is not null)
                    {
                        return BuildOrderView(order, payment, payment.Refunds);
                    }
                }

                if (IsTerminalUncapturableStatus(liveAuthorization.Status))
                {
                    throw CreateAuthorizationNotRenewableException(
                        orderId,
                        $"PayPal authorization status is {liveAuthorization.Status}.");
                }
            }

            var isStale = IsAuthorizationStale(payment, liveAuthorization, now);
            if (isStale)
            {
                await RenewAuthorizationAsync(payment, orderId, amount, currency, now, cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
            }

            var captureRequestId = $"eshop-{payment.InvoiceId}-capture-{payment.LastAuthorizedAt?.UtcTicks ?? 0}";
            PayPalCapture? capture = null;
            try
            {
                capture = await _payPalClient.CaptureAuthorizationAsync(
                    payment.AuthorizationId!,
                    amount,
                    currency,
                    payment.InvoiceId,
                    payment.InvoiceId,
                    captureRequestId,
                    cancellationToken);
            }
            catch (PayPalApiException ex) when (IsAlreadyCapturedError(ex))
            {
                capture = await TryRecoverCaptureAsync(payment, order, currency, cancellationToken, returnCapture: true);
                if (capture is null)
                {
                    throw MapPayPalException(ex, "capture the payment");
                }
            }
            catch (PayPalApiException ex) when (IsStaleAuthorizationError(ex))
            {
                await RenewAuthorizationAsync(payment, orderId, amount, currency, DateTimeOffset.UtcNow, cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);

                captureRequestId = $"eshop-{payment.InvoiceId}-capture-{payment.LastAuthorizedAt?.UtcTicks ?? 0}";
                try
                {
                    capture = await _payPalClient.CaptureAuthorizationAsync(
                        payment.AuthorizationId!,
                        amount,
                        currency,
                        payment.InvoiceId,
                        payment.InvoiceId,
                        captureRequestId,
                        cancellationToken);
                }
                catch (PayPalApiException retryEx)
                {
                    payment.SetLastError(retryEx.Message);
                    await _context.SaveChangesAsync(cancellationToken);
                    throw MapPayPalException(retryEx, "capture the payment");
                }
            }
            catch (PayPalApiException ex)
            {
                payment.SetLastError(ex.Message);
                await _context.SaveChangesAsync(cancellationToken);
                throw MapPayPalException(ex, "capture the payment");
            }

            if (capture is null || string.IsNullOrWhiteSpace(capture.Id))
            {
                var message = "PayPal did not return a capture id.";
                payment.SetLastError(message);
                await _context.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(502, "PAYPAL_INVALID_RESPONSE", message);
            }

            var captureStatus = string.IsNullOrWhiteSpace(capture.Status) ? "COMPLETED" : capture.Status!;
            if (string.Equals(captureStatus, "DECLINED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(captureStatus, "FAILED", StringComparison.OrdinalIgnoreCase))
            {
                var message = $"PayPal returned capture status {captureStatus}.";
                payment.SetLastError(message);
                await _context.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(422, "CAPTURE_FAILED", message);
            }

            ApplyCapture(payment, capture, amount, currency, now);
            await _context.SaveChangesAsync(cancellationToken);
            return BuildOrderView(order, payment, payment.Refunds);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OrderPaymentView> CancelOrderAsync(
        int orderId,
        CancellationToken cancellationToken = default)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await _context.Orders
                .Include(o => o.OrderItems)
                    .ThenInclude(i => i.ItemOrdered)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

            if (order is null)
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order was not found.");
            }

            var payment = await _context.Payments
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);

            if (payment is null)
            {
                payment = new Payment(order.Id, order.BuyerId, decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero), _settings.GetCurrency());
                _context.Payments.Add(payment);
            }

            if (payment.Status == PaymentStatuses.Cancelled)
            {
                return BuildOrderView(order, payment, payment.Refunds);
            }

            if (payment.Status == PaymentStatuses.Captured ||
                payment.Status == PaymentStatuses.PartiallyRefunded ||
                payment.Status == PaymentStatuses.Refunded)
            {
                throw new PaymentOperationException(409, "ORDER_ALREADY_FULFILLED", "Cannot cancel an order after fulfilment. Use refunds instead.");
            }

            if (payment.Status == PaymentStatuses.Authorized && !string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                var requestId = $"eshop-{payment.InvoiceId}-void";
                try
                {
                    await _payPalClient.VoidAuthorizationAsync(payment.AuthorizationId!, requestId, cancellationToken);
                }
                catch (PayPalApiException ex) when (IsAlreadyVoidedError(ex))
                {
                }
                catch (PayPalApiException ex) when (IsAlreadyCapturedError(ex))
                {
                    throw new PaymentOperationException(409, "ORDER_ALREADY_FULFILLED", "PayPal reports the payment was already captured and cannot be cancelled. Use refunds instead.");
                }
                catch (PayPalApiException ex)
                {
                    payment.SetLastError(ex.Message);
                    await _context.SaveChangesAsync(cancellationToken);
                    throw MapPayPalException(ex, "void the authorization");
                }
            }

            payment.MarkCancelled(DateTimeOffset.UtcNow);
            await _context.SaveChangesAsync(cancellationToken);
            return BuildOrderView(order, payment, payment.Refunds);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<RefundResult> RefundOrderAsync(
        string callerId,
        bool isAdmin,
        int orderId,
        RefundInput input,
        CancellationToken cancellationToken = default)
    {
        var idempotencyKey = NormalizeIdempotencyKey(input.IdempotencyKey);
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_REQUIRED", "A non-empty idempotency key is required for refunds.");
        }

        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await _context.Orders
                .Include(o => o.OrderItems)
                    .ThenInclude(i => i.ItemOrdered)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

            if (order is null || (!isAdmin && !string.Equals(order.BuyerId, callerId, StringComparison.Ordinal)))
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order was not found.");
            }

            var payment = await _context.Payments
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);

            if (payment is null)
            {
                throw new PaymentOperationException(409, "ORDER_NOT_FULFILLED", "Order has not been fulfilled; there is no captured payment to refund.");
            }

            var refunds = await _context.Refunds
                .Where(r => r.PaymentId == payment.Id)
                .OrderBy(r => r.CreatedAt)
                .ToListAsync(cancellationToken);

            var existing = refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (existing is not null)
            {
                return BuildRefundResult(orderId, payment, existing, refunds);
            }

            if (string.IsNullOrWhiteSpace(payment.CaptureId) ||
                (payment.Status != PaymentStatuses.Captured &&
                 payment.Status != PaymentStatuses.PartiallyRefunded &&
                 payment.Status != PaymentStatuses.Refunded))
            {
                throw new PaymentOperationException(409, "ORDER_NOT_FULFILLED", "Order has not been fulfilled; there is no captured payment to refund.");
            }

            var capturedAmount = decimal.Round(payment.CapturedAmount ?? payment.Amount, 2, MidpointRounding.AwayFromZero);
            var alreadyRefunded = decimal.Round(refunds.Sum(r => r.Amount), 2, MidpointRounding.AwayFromZero);
            var remaining = decimal.Round(capturedAmount - alreadyRefunded, 2, MidpointRounding.AwayFromZero);
            if (remaining <= 0)
            {
                throw new PaymentOperationException(409, "ALREADY_FULLY_REFUNDED", "The captured payment has already been fully refunded.");
            }

            decimal refundAmount;
            if (input.Amount.HasValue)
            {
                refundAmount = decimal.Round(input.Amount.Value, 2, MidpointRounding.AwayFromZero);
                if (refundAmount <= 0)
                {
                    throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT", "Refund amount must be greater than zero.");
                }

                if (refundAmount > remaining)
                {
                    throw new PaymentOperationException(
                        422,
                        "REFUND_EXCEEDS_CAPTURED_AMOUNT",
                        $"Refund amount {refundAmount.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount {remaining.ToString("0.00", CultureInfo.InvariantCulture)}.");
                }
            }
            else
            {
                refundAmount = remaining;
            }

            var currency = payment.Currency;
            PayPalRefund refundResponse;
            try
            {
                refundResponse = await _payPalClient.RefundCaptureAsync(
                    payment.CaptureId!,
                    refundAmount,
                    currency,
                    $"eshop-{payment.InvoiceId}-refund-{idempotencyKey}",
                    null,
                    payment.InvoiceId,
                    input.NoteToPayer,
                    cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                payment.SetLastError(ex.Message);
                await _context.SaveChangesAsync(cancellationToken);
                throw MapPayPalException(ex, "refund the captured payment");
            }

            if (refundResponse is null || string.IsNullOrWhiteSpace(refundResponse.Id))
            {
                throw new PaymentOperationException(502, "PAYPAL_INVALID_RESPONSE", "PayPal did not return a refund id.");
            }

            var refundStatus = string.IsNullOrWhiteSpace(refundResponse.Status) ? "COMPLETED" : refundResponse.Status!;
            if (string.Equals(refundStatus, "FAILED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(refundStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(422, "REFUND_FAILED", $"PayPal returned refund status {refundStatus}.");
            }

            var actualRefundAmount = refundResponse.Amount?.ToDecimal() ?? refundAmount;
            var totalRefunded = refundResponse.SellerPayableBreakdown?.TotalRefundedAmount?.ToDecimal()
                ?? decimal.Round(alreadyRefunded + actualRefundAmount, 2, MidpointRounding.AwayFromZero);
            var refundEntity = new Refund(
                payment.Id,
                orderId,
                refundResponse.Id!,
                idempotencyKey,
                actualRefundAmount,
                currency,
                refundStatus,
                ParseDate(refundResponse.CreateTime) ?? DateTimeOffset.UtcNow,
                refundResponse.SellerPayableBreakdown?.PayPalFee?.ToDecimal(),
                refundResponse.SellerPayableBreakdown?.NetAmount?.ToDecimal(),
                totalRefunded);

            _context.Refunds.Add(refundEntity);
            payment.RecordRefund(refundEntity);
            payment.SetLastError(null);
            await _context.SaveChangesAsync(cancellationToken);

            refunds.Add(refundEntity);
            return BuildRefundResult(orderId, payment, refundEntity, refunds);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        if (fromUtc > toUtc)
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "'from' must be earlier than or equal to 'to'.");
        }

        var transactions = new List<PayPalTransactionInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var windowStart = fromUtc;
        const int pageSize = 500;

        while (true)
        {
            var windowEnd = windowStart.AddDays(30) < toUtc ? windowStart.AddDays(30) : toUtc;
            var page = 1;
            while (true)
            {
                PayPalTransactionSearchResponse response;
                try
                {
                    response = await _payPalClient.SearchTransactionsAsync(windowStart, windowEnd, page, pageSize, cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    throw MapPayPalException(ex, "search PayPal transactions");
                }

                var details = response.TransactionDetails ?? new List<PayPalTransactionDetail>();
                var newOnPage = 0;
                foreach (var detail in details)
                {
                    var info = detail.TransactionInfo;
                    if (info is null)
                    {
                        continue;
                    }

                    var key = string.Join("|",
                        info.TransactionId,
                        info.PayPalReferenceId,
                        info.TransactionEventCode,
                        info.TransactionInitiationDate,
                        info.TransactionAmount?.Value);
                    if (seen.Add(key))
                    {
                        transactions.Add(info);
                        newOnPage++;
                    }
                }

                if (details.Count == 0 || newOnPage == 0)
                {
                    break;
                }

                if (response.TotalPages.HasValue)
                {
                    if (page >= response.TotalPages.Value)
                    {
                        break;
                    }
                }
                else if (details.Count < pageSize)
                {
                    break;
                }

                page++;
                if (page > 10000)
                {
                    break;
                }
            }

            if (windowEnd >= toUtc)
            {
                break;
            }

            windowStart = windowEnd;
        }

        var orders = await _context.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .ToListAsync(cancellationToken);

        var payments = await _context.Payments
            .AsNoTracking()
            .Include(p => p.Refunds)
            .ToListAsync(cancellationToken);

        var paymentByOrder = payments.GroupBy(p => p.OrderId).ToDictionary(g => g.Key, g => g.First());
        var allOrderIds = orders.Select(o => o.Id).ToHashSet();

        var relevantOrders = orders
            .Where(order =>
            {
                if (order.OrderDate >= fromUtc && order.OrderDate <= toUtc)
                {
                    return true;
                }

                if (!paymentByOrder.TryGetValue(order.Id, out var payment))
                {
                    return false;
                }

                return InRange(payment.AuthorizedAt, fromUtc, toUtc) ||
                       InRange(payment.CapturedAt, fromUtc, toUtc) ||
                       InRange(payment.CancelledAt, fromUtc, toUtc) ||
                       payment.Refunds.Any(r => InRange(r.CreatedAt, fromUtc, toUtc));
            })
            .ToList();

        var payPalIdToOrderId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var invoiceIdToOrderId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var payment in payments)
        {
            AddMapping(payPalIdToOrderId, payment.PayPalOrderId, payment.OrderId);
            AddMapping(payPalIdToOrderId, payment.AuthorizationId, payment.OrderId);
            AddMapping(payPalIdToOrderId, payment.CaptureId, payment.OrderId);
            AddMapping(invoiceIdToOrderId, payment.InvoiceId, payment.OrderId);
            foreach (var refund in payment.Refunds)
            {
                AddMapping(payPalIdToOrderId, refund.PayPalRefundId, payment.OrderId);
            }
        }

        var transactionViews = new List<PayPalTransactionView>();
        var matchedByOrder = new Dictionary<int, List<string>>();

        var exactMatches = new int?[transactions.Count];
        for (var i = 0; i < transactions.Count; i++)
        {
            var info = transactions[i];
            var matchedOrderId = ResolveExactOrderId(info, invoiceIdToOrderId, payPalIdToOrderId);
            exactMatches[i] = matchedOrderId;

            if (matchedOrderId.HasValue)
            {
                if (!matchedByOrder.TryGetValue(matchedOrderId.Value, out var list))
                {
                    list = new List<string>();
                    matchedByOrder[matchedOrderId.Value] = list;
                }

                if (!string.IsNullOrWhiteSpace(info.TransactionId))
                {
                    list.Add(info.TransactionId!);
                }
            }
        }

        for (var i = 0; i < transactions.Count; i++)
        {
            if (exactMatches[i].HasValue)
            {
                continue;
            }

            var info = transactions[i];
            var matchedOrderId = ResolveLegacyOrderId(info, allOrderIds, paymentByOrder, matchedByOrder);
            if (!matchedOrderId.HasValue)
            {
                continue;
            }

            exactMatches[i] = matchedOrderId;

            if (!matchedByOrder.TryGetValue(matchedOrderId.Value, out var list))
            {
                list = new List<string>();
                matchedByOrder[matchedOrderId.Value] = list;
            }

            if (!string.IsNullOrWhiteSpace(info.TransactionId))
            {
                list.Add(info.TransactionId!);
            }
        }

        for (var i = 0; i < transactions.Count; i++)
        {
            var info = transactions[i];
            var view = new PayPalTransactionView
            {
                TransactionId = info.TransactionId,
                PayPalReferenceId = info.PayPalReferenceId,
                PayPalReferenceIdType = info.PayPalReferenceIdType,
                EventCode = info.TransactionEventCode,
                Status = info.TransactionStatus,
                Amount = info.TransactionAmount?.ToDecimal(),
                Currency = info.TransactionAmount?.CurrencyCode,
                FeeAmount = info.FeeAmount?.ToDecimal(),
                InitiationDate = info.TransactionInitiationDate,
                UpdatedDate = info.TransactionUpdatedDate,
                InvoiceId = info.InvoiceId,
                CustomField = info.CustomField,
                MatchedOrderId = exactMatches[i]
            };
            transactionViews.Add(view);
        }

        var orderViews = new List<EshopOrderReconciliationView>();
        foreach (var order in relevantOrders)
        {
            paymentByOrder.TryGetValue(order.Id, out var payment);
            var view = new EshopOrderReconciliationView
            {
                OrderId = order.Id,
                BuyerId = order.BuyerId,
                OrderDate = order.OrderDate,
                OrderStatus = GetOrderStatus(payment),
                PaymentStatus = payment?.Status ?? PaymentStatuses.AwaitingPayment,
                Total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero),
                Currency = payment?.Currency ?? _settings.Currency,
                PayPalOrderId = payment?.PayPalOrderId,
                AuthorizationId = payment?.AuthorizationId,
                CaptureId = payment?.CaptureId,
                RefundIds = payment?.Refunds.Select(r => r.PayPalRefundId).ToList() ?? new List<string>()
            };

            if (matchedByOrder.TryGetValue(order.Id, out var matchedIds))
            {
                view.MatchedPayPalTransactionIds.AddRange(matchedIds.Distinct(StringComparer.OrdinalIgnoreCase));
            }

            orderViews.Add(view);
        }

        var unmatchedPayPal = transactionViews.Where(t => !t.MatchedOrderId.HasValue).ToList();
        var unmatchedEshop = orderViews.Where(o => o.MatchedPayPalTransactionIds.Count == 0).ToList();
        var matchedCount = transactionViews.Count(t => t.MatchedOrderId.HasValue);

        return new ReconciliationReport
        {
            From = fromUtc,
            To = toUtc,
            PayPalTransactions = transactionViews,
            EshopOrders = orderViews,
            UnmatchedPayPalTransactions = unmatchedPayPal,
            UnmatchedEshopOrders = unmatchedEshop,
            Summary = new ReconciliationSummary
            {
                PayPalTransactionCount = transactionViews.Count,
                EshopOrderCount = orderViews.Count,
                MatchedCount = matchedCount,
                PayPalOnlyCount = unmatchedPayPal.Count,
                EshopOnlyCount = unmatchedEshop.Count
            }
        };
    }

    private async Task RenewAuthorizationAsync(
        Payment payment,
        int orderId,
        decimal amount,
        string currency,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payment.AuthorizationId))
        {
            throw CreateAuthorizationNotRenewableException(orderId, "No PayPal authorization id is stored for this order.");
        }

        var requestId = $"eshop-{payment.InvoiceId}-reauthorize-{payment.LastAuthorizedAt?.UtcTicks ?? 0}";
        PayPalAuthorization renewed;
        try
        {
            renewed = await _payPalClient.ReauthorizeAuthorizationAsync(
                payment.AuthorizationId!,
                amount,
                currency,
                requestId,
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw CreateAuthorizationNotRenewableException(orderId, ex.Message);
        }

        if (renewed is null || string.IsNullOrWhiteSpace(renewed.Id))
        {
            throw CreateAuthorizationNotRenewableException(orderId, "PayPal did not return a reauthorized payment.");
        }

        var status = string.IsNullOrWhiteSpace(renewed.Status) ? "CREATED" : renewed.Status!;
        if (IsFailedAuthorizationStatus(status) || IsTerminalUncapturableStatus(status))
        {
            throw CreateAuthorizationNotRenewableException(orderId, $"PayPal returned authorization status {status}.");
        }

        payment.UpdateAfterReauthorize(
            renewed.Id!,
            status,
            ParseDate(renewed.ExpirationTime),
            now);
    }

    private async Task<PayPalAuthorizeOutcome> RecoverAuthorizationAsync(
        string payPalOrderId,
        CancellationToken cancellationToken)
    {
        try
        {
            var order = await _payPalClient.GetOrderAsync(payPalOrderId, cancellationToken);
            var authorization = order.PurchaseUnits?
                .SelectMany(pu => pu.Payments?.Authorizations ?? new List<PayPalAuthorization>())
                .FirstOrDefault();

            if (authorization is not null)
            {
                return new PayPalAuthorizeOutcome
                {
                    PayPalOrderId = order.Id ?? payPalOrderId,
                    OrderStatus = order.Status,
                    Authorization = authorization,
                    Card = order.PaymentSource?.Card
                };
            }
        }
        catch (PayPalApiException)
        {
        }

        throw new PaymentOperationException(502, "PAYPAL_INVALID_RESPONSE", "PayPal reported the order was already authorized but no authorization details could be retrieved.");
    }

    private async Task<PayPalCapture?> TryRecoverCaptureAsync(
        Payment payment,
        Order order,
        string currency,
        CancellationToken cancellationToken,
        bool returnCapture = false)
    {
        if (string.IsNullOrWhiteSpace(payment.PayPalOrderId))
        {
            return null;
        }

        try
        {
            var orderResponse = await _payPalClient.GetOrderAsync(payment.PayPalOrderId!, cancellationToken);
            var capture = orderResponse.PurchaseUnits?
                .SelectMany(pu => pu.Payments?.Captures ?? new List<PayPalCapture>())
                .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Id));

            if (capture is not null)
            {
                ApplyCapture(payment, capture, payment.Amount, currency, DateTimeOffset.UtcNow);
                await _context.SaveChangesAsync(cancellationToken);
                return returnCapture ? capture : new PayPalCapture { Id = capture.Id };
            }
        }
        catch (PayPalApiException ex)
        {
            _logger.LogWarning("Could not recover capture for order {OrderId}: {ErrorName}", order.Id, ex.Name);
        }

        return null;
    }

    private static void ApplyCapture(
        Payment payment,
        PayPalCapture capture,
        decimal authorizedAmount,
        string currency,
        DateTimeOffset now)
    {
        var capturedAmount = capture.Amount?.ToDecimal()
            ?? capture.SellerReceivableBreakdown?.GrossAmount?.ToDecimal()
            ?? authorizedAmount;
        var fee = capture.SellerReceivableBreakdown?.PayPalFee?.ToDecimal();
        var net = capture.SellerReceivableBreakdown?.NetAmount?.ToDecimal();
        var captureCurrency = string.IsNullOrWhiteSpace(capture.Amount?.CurrencyCode)
            ? currency
            : capture.Amount!.CurrencyCode!;

        payment.MarkCaptured(
            capture.Id!,
            string.IsNullOrWhiteSpace(capture.Status) ? "COMPLETED" : capture.Status!,
            capturedAmount,
            captureCurrency,
            fee,
            net,
            ParseDate(capture.CreateTime) ?? now);
    }

    private static bool IsAuthorizationStale(
        Payment payment,
        PayPalAuthorization? liveAuthorization,
        DateTimeOffset now)
    {
        var expires = ParseDate(liveAuthorization?.ExpirationTime) ?? payment.AuthorizationExpiresAt;
        if (expires.HasValue && expires.Value <= now.AddMinutes(5))
        {
            return true;
        }

        var latestAuthorizationTime = payment.LastAuthorizedAt ?? payment.AuthorizedAt;
        var liveUpdate = ParseDate(liveAuthorization?.UpdateTime);
        var liveCreate = ParseDate(liveAuthorization?.CreateTime);
        if (liveUpdate.HasValue && (!latestAuthorizationTime.HasValue || liveUpdate.Value > latestAuthorizationTime.Value))
        {
            latestAuthorizationTime = liveUpdate;
        }

        if (liveCreate.HasValue && (!latestAuthorizationTime.HasValue || liveCreate.Value > latestAuthorizationTime.Value))
        {
            latestAuthorizationTime = liveCreate;
        }

        return latestAuthorizationTime.HasValue && latestAuthorizationTime.Value <= now.AddDays(-3);
    }

    private static bool IsFailedAuthorizationStatus(string status)
    {
        return string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "VOIDED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTerminalUncapturableStatus(string? status)
    {
        return string.Equals(status, "VOIDED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyCapturedStatus(string? status)
    {
        return string.Equals(status, "CAPTURED", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(status, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyCapturedError(PayPalApiException ex)
    {
        if (ex.HasIssue("AUTHORIZATION_ALREADY_CAPTURED") ||
            ex.HasIssue("ORDER_ALREADY_CAPTURED") ||
            ex.HasIssue("CAPTURE_ALREADY_COMPLETED"))
        {
            return true;
        }

        return ContainsAny(ex.Message, "already captured", "already been captured", "capture already completed");
    }

    private static bool IsAlreadyAuthorizedError(PayPalApiException ex)
    {
        if (ex.HasIssue("ORDER_ALREADY_AUTHORIZED"))
        {
            return true;
        }

        return ContainsAny(ex.Message, "already authorized", "already been authorized");
    }

    private static bool IsAlreadyVoidedError(PayPalApiException ex)
    {
        if (ex.HasIssue("AUTHORIZATION_VOIDED") || ex.HasIssue("ORDER_ALREADY_VOIDED"))
        {
            return true;
        }

        return ContainsAny(ex.Message, "already voided", "already been voided", "authorization is voided");
    }

    private static bool IsStaleAuthorizationError(PayPalApiException ex)
    {
        if (IsAlreadyCapturedError(ex))
        {
            return false;
        }

        var issueText = string.Join(",", ex.Issues);
        return ContainsAny(
            issueText + " " + ex.Name + " " + ex.Message,
            "AUTHORIZATION_EXPIRED",
            "AUTHORIZATION_VOIDED",
            "AUTHORIZATION_DENIED",
            "ORDER_EXPIRED",
            "REAUTHORIZE",
            "expired",
            "reauthorize",
            "stale",
            "honor period");
    }

    private static bool ContainsAny(string? value, params string[] terms)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static PaymentOperationException CreateAuthorizationNotRenewableException(int orderId, string detail)
    {
        return new PaymentOperationException(
            409,
            "AUTHORIZATION_NOT_RENEWABLE",
            $"The PayPal authorization for order {orderId} is stale and can no longer be renewed ({detail}). No funds were captured. Cancel the order and ask the shopper to pay again to create a new authorization.");
    }

    private static PaymentOperationException MapPayPalException(PayPalApiException ex, string operation)
    {
        var combined = ex.Message + " " + string.Join(",", ex.Issues);
        if (ex.HasIssue("PAYER_ACTION_REQUIRED") ||
            ContainsAny(combined, "payer action", "3D Secure", "3DS", "REDIRECT_PAYER"))
        {
            return new PaymentOperationException(
                422,
                "PAYER_ACTION_REQUIRED",
                "PayPal requires shopper browser approval (for example a 3-D Secure challenge) for this card payment.");
        }

        var issue = ex.Issues.FirstOrDefault() ?? ex.Name;
        if (ex.StatusCode == HttpStatusCode.BadRequest || ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            return new PaymentOperationException(422, issue, $"PayPal could not {operation}: {ex.Message}");
        }

        if (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden)
        {
            return new PaymentOperationException(502, "PAYPAL_AUTHENTICATION_ERROR", $"PayPal authentication failed while trying to {operation}: {ex.Message}");
        }

        return new PaymentOperationException(502, "PAYPAL_ERROR", $"PayPal error while trying to {operation}: {ex.Message}");
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static bool InRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to)
    {
        return value.HasValue && value.Value >= from && value.Value <= to;
    }

    private static void AddMapping(Dictionary<string, int> map, string? payPalId, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(payPalId))
        {
            map[payPalId!] = orderId;
        }
    }

    private static int? ResolveExactOrderId(
        PayPalTransactionInfo info,
        Dictionary<string, int> invoiceIdToOrderId,
        Dictionary<string, int> payPalIdToOrderId)
    {
        if (!string.IsNullOrWhiteSpace(info.CustomField) &&
            invoiceIdToOrderId.TryGetValue(info.CustomField!, out var customInvoiceOrderId))
        {
            return customInvoiceOrderId;
        }

        if (!string.IsNullOrWhiteSpace(info.InvoiceId) &&
            invoiceIdToOrderId.TryGetValue(info.InvoiceId!, out var invoiceOrderId))
        {
            return invoiceOrderId;
        }

        if (!string.IsNullOrWhiteSpace(info.TransactionId) &&
            payPalIdToOrderId.TryGetValue(info.TransactionId!, out var transactionOrderId))
        {
            return transactionOrderId;
        }

        if (!string.IsNullOrWhiteSpace(info.PayPalReferenceId) &&
            payPalIdToOrderId.TryGetValue(info.PayPalReferenceId!, out var referenceOrderId))
        {
            return referenceOrderId;
        }

        return null;
    }

    private static int? ResolveLegacyOrderId(
        PayPalTransactionInfo info,
        HashSet<int> allOrderIds,
        Dictionary<int, Payment> paymentByOrder,
        Dictionary<int, List<string>> exactMatchedByOrder)
    {
        if (!string.IsNullOrWhiteSpace(info.CustomField) &&
            TryParseOrderId(info.CustomField, out var customOrderId) &&
            allOrderIds.Contains(customOrderId) &&
            IsLegacyCandidate(customOrderId, paymentByOrder, exactMatchedByOrder) &&
            MatchesPaymentAmount(info, customOrderId, paymentByOrder))
        {
            return customOrderId;
        }

        if (!string.IsNullOrWhiteSpace(info.InvoiceId) &&
            TryParseOrderId(info.InvoiceId, out var parsedInvoiceOrderId) &&
            allOrderIds.Contains(parsedInvoiceOrderId) &&
            IsLegacyCandidate(parsedInvoiceOrderId, paymentByOrder, exactMatchedByOrder) &&
            MatchesPaymentAmount(info, parsedInvoiceOrderId, paymentByOrder))
        {
            return parsedInvoiceOrderId;
        }

        return null;
    }

    private static bool IsLegacyCandidate(
        int orderId,
        Dictionary<int, Payment> paymentByOrder,
        Dictionary<int, List<string>> exactMatchedByOrder)
    {
        if (exactMatchedByOrder.ContainsKey(orderId))
        {
            return false;
        }

        if (!paymentByOrder.TryGetValue(orderId, out var payment))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(payment.PayPalOrderId) ||
               !string.IsNullOrWhiteSpace(payment.AuthorizationId) ||
               !string.IsNullOrWhiteSpace(payment.CaptureId);
    }

    private static bool MatchesPaymentAmount(
        PayPalTransactionInfo info,
        int orderId,
        Dictionary<int, Payment> paymentByOrder)
    {
        if (!paymentByOrder.TryGetValue(orderId, out var payment))
        {
            return false;
        }

        var amount = info.TransactionAmount?.ToDecimal();
        if (!amount.HasValue)
        {
            return true;
        }

        var currency = info.TransactionAmount?.CurrencyCode;
        if (!string.IsNullOrWhiteSpace(currency) &&
            !string.Equals(currency, payment.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var absoluteAmount = Math.Abs(amount.Value);
        return absoluteAmount == payment.Amount ||
               (payment.CapturedAmount.HasValue && absoluteAmount == payment.CapturedAmount.Value) ||
               payment.Refunds.Any(r => r.Amount == absoluteAmount);
    }

    private static bool TryParseOrderId(string? value, out int orderId)
    {
        orderId = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.StartsWith("ESHOP-", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[6..];
            var dashIndex = trimmed.IndexOf('-');
            if (dashIndex > 0)
            {
                trimmed = trimmed[..dashIndex];
            }
        }
        else if (trimmed.StartsWith("order-", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[6..];
        }

        return int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out orderId);
    }

    private static string GetOrderStatus(Payment? payment)
    {
        if (payment is null)
        {
            return PaymentStatuses.AwaitingPayment;
        }

        return payment.Status switch
        {
            PaymentStatuses.Captured => "Fulfilled",
            PaymentStatuses.PartiallyRefunded => "PartiallyRefunded",
            PaymentStatuses.Refunded => "Refunded",
            PaymentStatuses.Cancelled => "Cancelled",
            PaymentStatuses.Authorized => "Authorized",
            _ => payment.Status
        };
    }

    private static OrderPaymentView BuildOrderView(
        Order order,
        Payment? payment,
        IEnumerable<Refund> refunds)
    {
        var refundList = refunds?.ToList() ?? new List<Refund>();
        var paymentView = payment is null ? null : BuildPaymentView(payment, refundList);
        var orderStatus = GetOrderStatus(payment);
        var currency = payment?.Currency ?? string.Empty;
        var total = decimal.Round(order.Total(), 2, MidpointRounding.AwayFromZero);

        return new OrderPaymentView
        {
            OrderId = order.Id,
            Status = orderStatus,
            OrderStatus = orderStatus,
            PaymentStatus = payment?.Status ?? PaymentStatuses.AwaitingPayment,
            Total = total,
            Amount = total,
            Currency = currency,
            OrderDate = order.OrderDate,
            Items = order.OrderItems.Select(item => new OrderItemView
            {
                CatalogItemId = item.ItemOrdered.CatalogItemId,
                ProductName = item.ItemOrdered.ProductName,
                UnitPrice = item.UnitPrice,
                Quantity = item.Units
            }).ToList(),
            Payment = paymentView,
            AuthorizationId = paymentView?.AuthorizationId,
            AuthorizationStatus = paymentView?.AuthorizationStatus,
            AuthorizationExpiresAt = paymentView?.AuthorizationExpiresAt,
            CaptureId = paymentView?.CaptureId,
            CaptureStatus = paymentView?.CaptureStatus,
            CapturedAmount = paymentView?.CapturedAmount,
            PayPalFee = paymentView?.PayPalFee,
            NetAmount = paymentView?.NetAmount,
            RefundedAmount = paymentView?.RefundedAmount ?? 0m,
            RemainingRefundableAmount = paymentView?.RemainingRefundableAmount ?? 0m
        };
    }

    private static PaymentView BuildPaymentView(Payment payment, IEnumerable<Refund>? refunds = null)
    {
        var refundList = refunds?.ToList() ?? payment.Refunds.ToList();
        var captured = payment.CapturedAmount;
        var refunded = decimal.Round(refundList.Sum(r => r.Amount), 2, MidpointRounding.AwayFromZero);
        var remaining = captured.HasValue
            ? Math.Max(0m, decimal.Round(captured.Value - refunded, 2, MidpointRounding.AwayFromZero))
            : 0m;

        return new PaymentView
        {
            Status = payment.Status,
            PaymentStatus = payment.Status,
            Amount = payment.Amount,
            Currency = payment.Currency,
            PayPalOrderId = payment.PayPalOrderId,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            AuthorizedAt = payment.AuthorizedAt,
            CaptureId = payment.CaptureId,
            CaptureStatus = payment.CaptureStatus,
            CapturedAmount = payment.CapturedAmount,
            PayPalFee = payment.PayPalFee,
            NetAmount = payment.NetAmount,
            CapturedAt = payment.CapturedAt,
            CancelledAt = payment.CancelledAt,
            RefundedAmount = refunded,
            RemainingRefundableAmount = remaining,
            LastError = payment.LastError,
            Refunds = refundList
                .OrderBy(r => r.CreatedAt)
                .Select(ToRefundView)
                .ToList()
        };
    }

    private static RefundView ToRefundView(Refund refund)
    {
        return new RefundView
        {
            RefundId = refund.PayPalRefundId,
            Status = refund.Status,
            Amount = refund.Amount,
            Currency = refund.Currency,
            IdempotencyKey = refund.IdempotencyKey,
            CreatedAt = refund.CreatedAt,
            PayPalFee = refund.PayPalFee,
            NetAmount = refund.NetAmount
        };
    }

    private static RefundResult BuildRefundResult(
        int orderId,
        Payment payment,
        Refund refund,
        IReadOnlyCollection<Refund> refunds)
    {
        var paymentView = BuildPaymentView(payment, refunds);
        return new RefundResult
        {
            RefundId = refund.PayPalRefundId,
            OrderId = orderId,
            Status = refund.Status,
            RefundStatus = refund.Status,
            Amount = refund.Amount,
            Currency = refund.Currency,
            TotalRefundedAmount = paymentView.RefundedAmount,
            RemainingRefundableAmount = paymentView.RemainingRefundableAmount,
            IdempotencyKey = refund.IdempotencyKey,
            Payment = paymentView
        };
    }

    private static SavedCardView ToSavedCardView(PaymentMethod method)
    {
        return new SavedCardView
        {
            PaymentMethodId = method.Id,
            Brand = method.Brand ?? string.Empty,
            Last4 = method.Last4 ?? string.Empty,
            Expiry = method.Expiry ?? string.Empty,
            Alias = method.Alias ?? string.Empty
        };
    }

    private static string DeriveCustomerId(string ownerId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(ownerId));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string NormalizeIdempotencyKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        var trimmed = key.Trim();
        if (trimmed.Length <= 256)
        {
            return trimmed;
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static SemaphoreSlim GetOrderLock(int orderId)
    {
        return OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
    }
}
