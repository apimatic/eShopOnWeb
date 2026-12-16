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
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Payments;

public class OrderPaymentService : IOrderPaymentService
{
    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPal;
    private readonly PayPalOptions _options;
    private readonly IUriComposer _uriComposer;

    public OrderPaymentService(
        CatalogContext context,
        IPayPalClient payPal,
        IOptions<PayPalOptions> options,
        IUriComposer uriComposer)
    {
        _context = context;
        _payPal = payPal;
        _options = options.Value;
        _uriComposer = uriComposer;
    }

    public async Task<Order> CreateOrderAsync(CreateOrderCommand command, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command.BuyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required to place an order.");
        }

        if (command.Items is null || command.Items.Count == 0)
        {
            throw new PaymentOperationException(400, "EMPTY_ORDER", "At least one catalog item is required to place an order.");
        }

        var quantities = new Dictionary<int, int>();
        foreach (var item in command.Items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new PaymentOperationException(400, "INVALID_CATALOG_ITEM", "Each order item must include a valid catalogItemId.");
            }
            if (item.Quantity <= 0)
            {
                throw new PaymentOperationException(400, "INVALID_QUANTITY", "Each order item quantity must be greater than zero.");
            }
            quantities[item.CatalogItemId] = quantities.TryGetValue(item.CatalogItemId, out var existing)
                ? existing + item.Quantity
                : item.Quantity;
        }

        var ids = quantities.Keys.ToList();
        var catalogItems = await _context.CatalogItems
            .Where(c => ids.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var missing = ids.FirstOrDefault(id => catalogItems.All(c => c.Id != id));
        if (missing != 0)
        {
            throw new PaymentOperationException(400, "CATALOG_ITEM_NOT_FOUND", $"Catalog item {missing} was not found.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var (catalogItemId, quantity) in quantities)
        {
            var catalogItem = catalogItems.First(c => c.Id == catalogItemId);
            var picture = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : _uriComposer.ComposePicUri(catalogItem.PictureUri);
            if (string.IsNullOrWhiteSpace(picture))
            {
                picture = "images/products/placeholder.png";
            }
            orderItems.Add(new OrderItem(
                new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, picture),
                catalogItem.Price,
                quantity));
        }

        var addressInput = command.ShippingAddress;
        var address = new Address(
            string.IsNullOrWhiteSpace(addressInput?.Street) ? "N/A" : addressInput!.Street!.Trim(),
            string.IsNullOrWhiteSpace(addressInput?.City) ? "N/A" : addressInput!.City!.Trim(),
            string.IsNullOrWhiteSpace(addressInput?.State) ? string.Empty : addressInput!.State!.Trim(),
            string.IsNullOrWhiteSpace(addressInput?.Country) ? "US" : addressInput!.Country!.Trim(),
            string.IsNullOrWhiteSpace(addressInput?.ZipCode) ? "00000" : addressInput!.ZipCode!.Trim());

        var order = new Order(command.BuyerId, address, orderItems);
        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);

        return await LoadOrderAsync(order.Id, cancellationToken) ?? order;
    }

    public async Task<Order> PayOrderAsync(PayOrderCommand command, CancellationToken cancellationToken = default)
    {
        using var _ = await PaymentLock.AcquireAsync($"order:{command.OrderId}", cancellationToken);

        var order = await LoadOrderAsync(command.OrderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, command.BuyerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {command.OrderId} was not found.");
        }

        if (order.PaymentStatus is OrderPaymentStatus.Authorized
            or OrderPaymentStatus.Captured
            or OrderPaymentStatus.PartiallyRefunded
            or OrderPaymentStatus.Refunded)
        {
            return order;
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled || order.CancelledAt.HasValue)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED", $"Order {order.Id} has been cancelled and cannot be paid.");
        }

        var hasSavedCard = command.PaymentMethodId.HasValue;
        var hasCardDetails = command.Card is not null;
        if (!hasSavedCard && !hasCardDetails)
        {
            throw new PaymentOperationException(400, "PAYMENT_SOURCE_REQUIRED", "Provide either card details or a saved paymentMethodId.");
        }
        if (hasSavedCard && hasCardDetails)
        {
            throw new PaymentOperationException(400, "AMBIGUOUS_PAYMENT_SOURCE", "Provide either card details or paymentMethodId, not both.");
        }

        PaymentMethod? savedCard = null;
        PayPalPaymentSource paymentSource;
        string? cardBrand;
        string? cardLast4;

        if (hasSavedCard)
        {
            savedCard = await _context.PaymentMethods
                .FirstOrDefaultAsync(p => p.Id == command.PaymentMethodId!.Value
                    && p.OwnerId == command.BuyerId
                    && !p.IsDeleted, cancellationToken);
            if (savedCard is null)
            {
                throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", $"Saved payment method {command.PaymentMethodId} was not found.");
            }
            paymentSource = new PayPalPaymentSource { VaultId = savedCard.VaultId };
            cardBrand = savedCard.Brand;
            cardLast4 = savedCard.Last4;
        }
        else
        {
            var normalized = CardInputValidator.Normalize(command.Card!);
            paymentSource = new PayPalPaymentSource { Card = normalized };
            cardBrand = CardInputValidator.DetectBrand(normalized.Number);
            cardLast4 = CardInputValidator.Last4(normalized.Number);
        }

        var currency = GetCurrency();
        var amount = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (amount <= 0m)
        {
            throw new PaymentOperationException(400, "INVALID_ORDER_TOTAL", "The order total must be greater than zero.");
        }

        var invoiceId = EnsureInvoiceId(order);
        var customId = invoiceId;
        await _context.SaveChangesAsync(cancellationToken);

        PayPalOrderCreated created;
        try
        {
            created = await _payPal.CreateOrderAsync(
                amount,
                currency,
                invoiceId,
                customId,
                $"eShop order {order.Id}",
                BuildCreateRequestId(invoiceId),
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("create the PayPal order", order.Id, ex);
        }

        if (string.IsNullOrWhiteSpace(created.OrderId))
        {
            throw new PaymentOperationException(502, "PAYPAL_ERROR", "PayPal did not return an order identifier.");
        }

        PayPalAuthorization authorization;
        try
        {
            authorization = await _payPal.AuthorizeOrderAsync(
                created.OrderId,
                paymentSource,
                amount,
                currency,
                invoiceId,
                BuildAuthorizeRequestId(invoiceId),
                cancellationToken);
        }
        catch (PayPalApiException ex) when (IsPayerActionError(ex))
        {
            throw new PaymentOperationException(
                409,
                "PAYER_ACTION_REQUIRED",
                "PayPal requires the shopper to approve this card payment in a browser challenge; the payment was not authorized.");
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("authorize the payment", order.Id, ex);
        }

        if (authorization.PayerActionRequired)
        {
            throw new PaymentOperationException(
                409,
                "PAYER_ACTION_REQUIRED",
                "PayPal requires the shopper to approve this card payment in a browser challenge; the payment was not authorized.");
        }

        if (string.IsNullOrWhiteSpace(authorization.Id))
        {
            throw new PaymentOperationException(502, "PAYPAL_ERROR", "PayPal did not return an authorization identifier.");
        }

        if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(authorization.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                422,
                "PAYMENT_DECLINED",
                $"PayPal did not authorize the payment for order {order.Id} (authorization status {authorization.Status}).");
        }

        if (string.IsNullOrWhiteSpace(cardBrand))
        {
            cardBrand = authorization.CardBrand;
        }
        if (string.IsNullOrWhiteSpace(cardLast4))
        {
            cardLast4 = authorization.CardLast4;
        }

        order.AuthorizePayment(
            created.OrderId,
            authorization.Id,
            string.IsNullOrWhiteSpace(authorization.Status) ? "CREATED" : authorization.Status,
            authorization.ExpirationTime,
            currency,
            savedCard?.Id,
            cardBrand,
            cardLast4);

        await _context.SaveChangesAsync(cancellationToken);
        return await LoadOrderAsync(order.Id, cancellationToken) ?? order;
    }

    public async Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var _ = await PaymentLock.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }

        if (order.IsFulfilled)
        {
            return order;
        }

        if (order.CancelledAt.HasValue || order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED", $"Order {order.Id} has been cancelled and cannot be fulfilled.");
        }

        if (order.PaymentStatus != OrderPaymentStatus.Authorized
            || string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            throw new PaymentOperationException(409, "PAYMENT_NOT_AUTHORIZED", $"Order {order.Id} has not been paid/authorized and cannot be fulfilled.");
        }

        var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency!;
        var amount = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        var invoiceId = EnsureInvoiceId(order);

        var authorizationId = order.AuthorizationId!;
        PayPalAuthorization? current = null;
        try
        {
            current = await _payPal.GetAuthorizationAsync(authorizationId, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode == 404)
        {
            current = null;
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("read the authorization", order.Id, ex);
        }

        if (current is not null
            && (string.Equals(current.Status, "VOIDED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(current.Status, "DENIED", StringComparison.OrdinalIgnoreCase)))
        {
            throw new PaymentOperationException(
                409,
                "AUTHORIZATION_NOT_USABLE",
                $"PayPal authorization {authorizationId} for order {order.Id} is {current.Status} and cannot be captured. Ask the shopper to authorize the order again.");
        }

        var stale = IsExpired(current?.ExpirationTime) || IsExpired(order.AuthorizationExpiresAt);
        if (stale)
        {
            var renewed = await RenewAuthorizationAsync(order, authorizationId, amount, currency, cancellationToken);
            authorizationId = renewed.Id;
        }
        else if (current is not null)
        {
            order.UpdateAuthorization(authorizationId, current.Status, current.ExpirationTime, reauthorized: false);
        }

        PayPalCapture capture;
        try
        {
            capture = await _payPal.CaptureAuthorizationAsync(
                authorizationId,
                amount,
                currency,
                invoiceId,
                BuildCaptureRequestId(order.InvoiceId, authorizationId),
                cancellationToken);
        }
        catch (PayPalApiException ex) when (IsExpiredAuthorizationError(ex))
        {
            var renewed = await RenewAuthorizationAsync(order, authorizationId, amount, currency, cancellationToken);
            authorizationId = renewed.Id;
            try
            {
                capture = await _payPal.CaptureAuthorizationAsync(
                    authorizationId,
                    amount,
                    currency,
                    invoiceId,
                    BuildCaptureRequestId(order.InvoiceId, authorizationId),
                    cancellationToken);
            }
            catch (PayPalApiException retryEx)
            {
                throw MapPayPalException("capture the payment", order.Id, retryEx);
            }
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("capture the payment", order.Id, ex);
        }

        if (string.IsNullOrWhiteSpace(capture.Id))
        {
            throw new PaymentOperationException(502, "PAYPAL_ERROR", "PayPal did not return a capture identifier.");
        }

        if (!string.Equals(capture.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(
                422,
                "CAPTURE_NOT_COMPLETED",
                $"PayPal capture {capture.Id} for order {order.Id} returned status {capture.Status}; the payment was not captured and the order was not fulfilled.");
        }

        order.CapturePayment(
            capture.Id,
            capture.Status,
            capture.Amount > 0m ? capture.Amount : amount,
            capture.PayPalFee,
            capture.NetAmount,
            string.IsNullOrWhiteSpace(capture.Currency) ? currency : capture.Currency);
        order.MarkFulfilled();

        await _context.SaveChangesAsync(cancellationToken);
        return await LoadOrderAsync(order.Id, cancellationToken) ?? order;
    }

    public async Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var _ = await PaymentLock.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }

        if (order.CancelledAt.HasValue || order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            return order;
        }

        if (order.IsFulfilled
            || order.PaymentStatus is OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded)
        {
            throw new PaymentOperationException(409, "ORDER_ALREADY_FULFILLED", $"Order {order.Id} has already been fulfilled and cannot be cancelled.");
        }

        if (string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            order.CancelPayment();
            await _context.SaveChangesAsync(cancellationToken);
            return await LoadOrderAsync(order.Id, cancellationToken) ?? order;
        }

        if (string.Equals(order.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            order.CancelPayment();
            await _context.SaveChangesAsync(cancellationToken);
            return await LoadOrderAsync(order.Id, cancellationToken) ?? order;
        }

        var authorizationId = order.AuthorizationId!;
        try
        {
            var voided = await _payPal.VoidAuthorizationAsync(
                authorizationId,
                BuildVoidRequestId(order.InvoiceId, authorizationId),
                cancellationToken);
            order.UpdateAuthorizationStatus(string.IsNullOrWhiteSpace(voided.Status) ? "VOIDED" : voided.Status);
        }
        catch (PayPalApiException ex) when (IsAlreadyVoidedError(ex))
        {
            order.UpdateAuthorizationStatus("VOIDED");
        }
        catch (PayPalApiException ex) when (ex.StatusCode is 400 or 409 or 422)
        {
            throw new PaymentOperationException(
                409,
                "CANCEL_FAILED",
                $"PayPal could not void authorization {authorizationId} for order {order.Id}: {FormatPayPalError(ex)}");
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("void the authorization", order.Id, ex);
        }

        order.CancelPayment();
        await _context.SaveChangesAsync(cancellationToken);
        return await LoadOrderAsync(order.Id, cancellationToken) ?? order;
    }

    public async Task<(Order Order, PaymentRefund Refund)> RefundOrderAsync(RefundOrderCommand command, CancellationToken cancellationToken = default)
    {
        using var _ = await PaymentLock.AcquireAsync($"order:{command.OrderId}", cancellationToken);

        var order = await LoadOrderAsync(command.OrderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, command.BuyerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {command.OrderId} was not found.");
        }

        var key = (command.IdempotencyKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_REQUIRED", "An idempotency key is required for refunds.");
        }
        if (key.Length > 256)
        {
            throw new PaymentOperationException(400, "INVALID_IDEMPOTENCY_KEY", "The idempotency key must be 256 characters or fewer.");
        }

        var existing = order.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, key, StringComparison.Ordinal));
        if (existing is not null)
        {
            return (order, existing);
        }

        if (!order.CapturedAt.HasValue
            || string.IsNullOrWhiteSpace(order.CaptureId)
            || !order.CapturedAmount.HasValue)
        {
            throw new PaymentOperationException(
                409,
                "ORDER_NOT_CAPTURED",
                $"Order {order.Id} has not been fulfilled/captured yet; refunds are only allowed after capture.");
        }

        var captured = Math.Round(order.CapturedAmount.Value, 2, MidpointRounding.AwayFromZero);
        var alreadyRefunded = Math.Round(order.RefundedAmount, 2, MidpointRounding.AwayFromZero);
        var remaining = Math.Round(captured - alreadyRefunded, 2, MidpointRounding.AwayFromZero);
        if (remaining <= 0m)
        {
            throw new PaymentOperationException(409, "ORDER_FULLY_REFUNDED", $"Order {order.Id} has already been fully refunded.");
        }

        var requested = command.Amount.HasValue
            ? Math.Round(command.Amount.Value, 2, MidpointRounding.AwayFromZero)
            : remaining;
        if (requested <= 0m)
        {
            throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT", "The refund amount must be greater than zero.");
        }
        if (requested > remaining || requested > captured)
        {
            throw new PaymentOperationException(
                409,
                "REFUND_EXCEEDS_CAPTURED",
                $"Refund amount {requested.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount {remaining.ToString("0.00", CultureInfo.InvariantCulture)} of captured {captured.ToString("0.00", CultureInfo.InvariantCulture)} for order {order.Id}.");
        }

        var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency!;
        PayPalRefund refund;
        try
        {
            refund = await _payPal.RefundCaptureAsync(
                order.CaptureId!,
                requested,
                currency,
                BuildRefundRequestId(order.CaptureId!, key),
                command.Note,
                cancellationToken);
        }
        catch (PayPalApiException ex) when (IsRefundAmountExceeded(ex))
        {
            throw new PaymentOperationException(
                409,
                "REFUND_EXCEEDS_CAPTURED",
                $"PayPal rejected the refund for order {order.Id} because it exceeds the captured amount: {FormatPayPalError(ex)}");
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("refund the captured payment", order.Id, ex);
        }

        if (string.IsNullOrWhiteSpace(refund.Id))
        {
            throw new PaymentOperationException(502, "PAYPAL_ERROR", "PayPal did not return a refund identifier.");
        }

        var refundAmount = refund.Amount > 0m ? Math.Round(refund.Amount, 2, MidpointRounding.AwayFromZero) : requested;
        var refundEntity = new PaymentRefund(
            order.Id,
            refund.Id,
            key,
            refundAmount,
            string.IsNullOrWhiteSpace(refund.Currency) ? currency : refund.Currency,
            string.IsNullOrWhiteSpace(refund.Status) ? "COMPLETED" : refund.Status);

        order.RecordRefund(refundEntity);
        _context.PaymentRefunds.Add(refundEntity);
        await _context.SaveChangesAsync(cancellationToken);

        var refreshed = await LoadOrderAsync(order.Id, cancellationToken) ?? order;
        var refreshedRefund = refreshed.Refunds.FirstOrDefault(r => r.Id == refundEntity.Id) ?? refundEntity;
        return (refreshed, refreshedRefund);
    }

    public async Task<IReadOnlyList<Order>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        return await _context.Orders
            .Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Refunds)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Refunds)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<PayPalAuthorization> RenewAuthorizationAsync(
        Order order,
        string authorizationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        if (order.AuthorizationReauthorized)
        {
            throw BuildCannotRenewException(order, authorizationId, "PayPal only allows a single reauthorization per authorization.");
        }

        try
        {
            var renewed = await _payPal.ReauthorizeAsync(
                authorizationId,
                amount,
                currency,
                BuildReauthorizeRequestId(order.InvoiceId, authorizationId),
                cancellationToken);

            if (string.IsNullOrWhiteSpace(renewed.Id))
            {
                throw new PaymentOperationException(502, "PAYPAL_ERROR", "PayPal did not return a renewed authorization identifier.");
            }

            order.UpdateAuthorization(
                renewed.Id,
                string.IsNullOrWhiteSpace(renewed.Status) ? "CREATED" : renewed.Status,
                renewed.ExpirationTime,
                reauthorized: true);
            await _context.SaveChangesAsync(cancellationToken);
            return renewed;
        }
        catch (PayPalApiException ex) when (ex.StatusCode is 400 or 404 or 409 or 422)
        {
            throw BuildCannotRenewException(order, authorizationId, FormatPayPalError(ex));
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException("renew the authorization", order.Id, ex);
        }
    }

    private PaymentOperationException BuildCannotRenewException(Order order, string authorizationId, string reason)
    {
        return new PaymentOperationException(
            409,
            "AUTHORIZATION_CANNOT_BE_RENEWED",
            $"Order {order.Id} could not be fulfilled because PayPal authorization {authorizationId} has expired and can no longer be renewed. " +
            $"PayPal allows one reauthorization between days 4 and 29 after the original authorization; after 30 days a new authorization is required. " +
            $"Operator action: ask the shopper to authorize order {order.Id} again, then retry fulfilment. PayPal said: {reason}");
    }

    private string GetCurrency()
    {
        var currency = _options.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new InvalidOperationException("PayPal:Currency must be configured.");
        }
        return currency;
    }

    private static bool IsExpired(DateTimeOffset? expirationTime)
    {
        return expirationTime.HasValue && expirationTime.Value <= DateTimeOffset.UtcNow.AddMinutes(2);
    }

    private static string EnsureInvoiceId(Order order)
    {
        if (!string.IsNullOrWhiteSpace(order.InvoiceId))
        {
            return order.InvoiceId!;
        }
        var invoiceId = $"ESHOP-{order.Id}-{Guid.NewGuid():N}";
        order.SetInvoiceId(invoiceId);
        return invoiceId;
    }

    private static string BuildCreateRequestId(string invoiceId)
    {
        var value = $"eshop-create-{invoiceId}";
        return value.Length <= 100 ? value : "eshop-create-" + Sha256Hex(invoiceId);
    }

    private static string BuildAuthorizeRequestId(string invoiceId)
    {
        var value = $"eshop-auth-{invoiceId}";
        return value.Length <= 100 ? value : "eshop-auth-" + Sha256Hex(invoiceId);
    }

    private static string BuildCaptureRequestId(string? invoiceId, string authorizationId)
    {
        var value = $"eshop-cap-{invoiceId}-{authorizationId}";
        return value.Length <= 100 ? value : "eshop-capture-" + Sha256Hex($"{invoiceId}-{authorizationId}");
    }

    private static string BuildReauthorizeRequestId(string? invoiceId, string authorizationId)
    {
        var value = $"eshop-reauth-{invoiceId}-{authorizationId}";
        return value.Length <= 100 ? value : "eshop-reauth-" + Sha256Hex($"{invoiceId}-{authorizationId}");
    }

    private static string BuildVoidRequestId(string? invoiceId, string authorizationId)
    {
        var value = $"eshop-void-{invoiceId}-{authorizationId}";
        return value.Length <= 100 ? value : "eshop-void-" + Sha256Hex($"{invoiceId}-{authorizationId}");
    }

    private static string BuildRefundRequestId(string captureId, string idempotencyKey)
    {
        var value = $"eshop-refund-{captureId}-{idempotencyKey}";
        return value.Length <= 100 ? value : "eshop-refund-" + Sha256Hex($"{captureId}-{idempotencyKey}");
    }

    private static string Sha256Hex(string value)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static bool IsExpiredAuthorizationError(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message} {ex.CombinedDetail}".ToLowerInvariant();
        return text.Contains("expired") || text.Contains("authorization_expired") || text.Contains("reauthoriz");
    }

    private static bool IsPayerActionError(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message} {ex.CombinedDetail}".ToLowerInvariant();
        return text.Contains("payer_action") || text.Contains("3d_secure") || text.Contains("3ds") || text.Contains("challenge");
    }

    private static bool IsAlreadyVoidedError(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message} {ex.CombinedDetail}".ToLowerInvariant();
        return text.Contains("already_voided") || text.Contains("authorization_voided") || text.Contains("is voided");
    }

    private static bool IsRefundAmountExceeded(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message} {ex.CombinedDetail}".ToLowerInvariant();
        return text.Contains("refund") && (text.Contains("exceed") || text.Contains("greater") || text.Contains("limit"));
    }

    private static string FormatPayPalError(PayPalApiException ex)
    {
        var detail = string.IsNullOrWhiteSpace(ex.CombinedDetail) ? string.Empty : $" ({ex.CombinedDetail})";
        var debug = string.IsNullOrWhiteSpace(ex.DebugId) ? string.Empty : $" [debug_id {ex.DebugId}]";
        return $"{ex.ErrorName}: {ex.Message}{detail}{debug}";
    }

    private static PaymentOperationException MapPayPalException(string action, int orderId, PayPalApiException ex)
    {
        if (ex.StatusCode is 400 or 409 or 422)
        {
            return new PaymentOperationException(
                422,
                "PAYMENT_OPERATION_FAILED",
                $"PayPal could not {action} for order {orderId}: {FormatPayPalError(ex)}");
        }
        return new PaymentOperationException(
            502,
            "PAYPAL_ERROR",
            $"PayPal could not {action} for order {orderId}: {FormatPayPalError(ex)}");
    }
}
