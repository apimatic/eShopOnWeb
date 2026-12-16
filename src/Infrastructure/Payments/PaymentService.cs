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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private static readonly TimeSpan AuthorizationHonorPeriod = TimeSpan.FromDays(3);

    private readonly CatalogContext _db;
    private readonly IPayPalClient _payPal;
    private readonly IOrderOperationLock _operationLock;
    private readonly IUriComposer _uriComposer;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, IPayPalClient payPal, IOrderOperationLock operationLock,
        IUriComposer uriComposer, IOptions<PayPalOptions> options, ILogger<PaymentService> logger)
    {
        _db = db;
        _payPal = payPal;
        _operationLock = operationLock;
        _uriComposer = uriComposer;
        _options = options.Value;
        _logger = logger;
    }

    private string Currency
    {
        get
        {
            var currency = _options.Currency?.Trim();
            if (string.IsNullOrWhiteSpace(currency))
            {
                throw new PaymentOperationException(503, "PAYPAL_NOT_CONFIGURED",
                    "PayPal:Currency is not configured.");
            }

            return currency.ToUpperInvariant();
        }
    }

    public async Task<OrderView> CreateOrderAsync(CreateOrderCommand command,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command.BuyerId))
        {
            throw new PaymentOperationException(401, "AUTHENTICATION_REQUIRED", "The caller identity is required.");
        }

        if (command.Items is null || command.Items.Count == 0)
        {
            throw new PaymentOperationException(400, "ORDER_ITEMS_REQUIRED", "At least one order item is required.");
        }

        if (command.Items.Any(i => i.Quantity <= 0))
        {
            throw new PaymentOperationException(400, "INVALID_QUANTITY", "Order item quantities must be greater than zero.");
        }

        if (command.Items.Any(i => i.CatalogItemId <= 0))
        {
            throw new PaymentOperationException(400, "INVALID_CATALOG_ITEM", "Catalog item ids must be positive integers.");
        }

        var catalogItemIds = command.Items.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalogItems = await _db.CatalogItems
            .Where(item => catalogItemIds.Contains(item.Id))
            .ToListAsync(cancellationToken);

        var missingIds = catalogItemIds.Except(catalogItems.Select(i => i.Id)).ToList();
        if (missingIds.Count > 0)
        {
            throw new PaymentOperationException(400, "CATALOG_ITEM_NOT_FOUND",
                $"Catalog item(s) not found: {string.Join(", ", missingIds)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var requestedItem in command.Items)
        {
            var catalogItem = catalogItems.First(i => i.Id == requestedItem.CatalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : _uriComposer.ComposePicUri(catalogItem.PictureUri);
            if (string.IsNullOrWhiteSpace(pictureUri))
            {
                pictureUri = "images/products/placeholder.png";
            }

            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, requestedItem.Quantity));
        }

        var addressModel = command.ShippingAddress;
        var address = new Address(
            DefaultIfBlank(addressModel?.Street, "123 Main St"),
            DefaultIfBlank(addressModel?.City, "Kent"),
            DefaultIfBlank(addressModel?.State, "OH"),
            DefaultIfBlank(addressModel?.Country, "United States"),
            DefaultIfBlank(addressModel?.ZipCode, "44240"));

        var order = new Order(command.BuyerId, address, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        var payment = Payment.Create(order.Id, Currency, RoundAmount(order.Total(), Currency));
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created order {OrderId} for buyer {BuyerId} with total {Total} {Currency}",
            order.Id, command.BuyerId, payment.Amount, payment.Currency);

        return await BuildOrderViewAsync(order.Id, cancellationToken);
    }

    public async Task<OrderView> PayOrderAsync(int orderId, string buyerId, PayOrderCommand command,
        CancellationToken cancellationToken = default)
    {
        await using var _ = await _operationLock.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }

        var payment = await LoadOrCreatePaymentAsync(order, cancellationToken);

        if (payment.Status is OrderPaymentStatus.Authorized or OrderPaymentStatus.Captured
            or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
        {
            return BuildOrderView(order, payment);
        }

        if (order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled ||
            payment.Status is OrderPaymentStatus.Voided or OrderPaymentStatus.Cancelled)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED", $"Order {orderId} has been cancelled and cannot be paid.");
        }

        PayPalCardSource cardSource;
        if (command.PaymentMethodId.HasValue)
        {
            var paymentMethod = await _db.PaymentMethods
                .FirstOrDefaultAsync(m => m.Id == command.PaymentMethodId.Value && m.OwnerId == buyerId, cancellationToken);
            if (paymentMethod is null || string.IsNullOrWhiteSpace(paymentMethod.CardId))
            {
                throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND",
                    $"Saved payment method {command.PaymentMethodId.Value} was not found.");
            }

            cardSource = PayPalCardSource.FromVault(paymentMethod.CardId!);
        }
        else if (command.Card is not null)
        {
            cardSource = PayPalCardSource.FromCard(PaymentInputNormalizer.NormalizeCard(command.Card));
        }
        else
        {
            throw new PaymentOperationException(400, "PAYMENT_SOURCE_REQUIRED",
                "Provide card details or a saved paymentMethodId.");
        }

        var currency = string.IsNullOrWhiteSpace(payment.Currency) ? Currency : payment.Currency;
        var amount = RoundAmount(order.Total(), currency);
        payment = await EnsurePaymentCurrencyAsync(payment, currency, amount, cancellationToken);

        var attempt = payment.BeginPaymentAttempt();
        await _db.SaveChangesAsync(cancellationToken);

        try
        {
            if (string.IsNullOrWhiteSpace(payment.PayPalOrderId))
            {
                var createRequestId = $"esh-{orderId}-create-{attempt}";
                var created = await _payPal.CreateOrderAsync(amount, currency, orderId.ToString(CultureInfo.InvariantCulture),
                    createRequestId, cancellationToken);
                payment.SetPayPalOrderId(created.OrderId);
                await _db.SaveChangesAsync(cancellationToken);
            }

            var authorizeRequestId = $"esh-{orderId}-auth-{payment.PayPalOrderId}";
            var authorization = await _payPal.AuthorizeOrderAsync(payment.PayPalOrderId!, cardSource,
                authorizeRequestId, cancellationToken);

            payment.MarkAuthorized(
                authorization.AuthorizationId!,
                authorization.AuthorizationStatus,
                amount,
                authorization.CreateTime,
                authorization.ExpirationTime);
            order.SetPaymentStatus(OrderPaymentStatus.Authorized);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Authorized order {OrderId} with PayPal authorization {AuthorizationId}",
                orderId, authorization.AuthorizationId);

            return BuildOrderView(order, payment);
        }
        catch (PayPalException ex)
        {
            payment.ClearPayPalOrderId();
            payment.RecordFailure(ex.Message);
            order.SetPaymentStatus(OrderPaymentStatus.PaymentFailed);
            await _db.SaveChangesAsync(cancellationToken);
            throw;
        }
        catch (PaymentOperationException ex) when (ex.Code == "PAYER_ACTION_REQUIRED" || ex.Code == "PAYMENT_DECLINED" || ex.Code == "PAYMENT_NOT_AUTHORIZED")
        {
            payment.ClearPayPalOrderId();
            payment.RecordFailure(ex.Message);
            order.SetPaymentStatus(OrderPaymentStatus.PaymentFailed);
            await _db.SaveChangesAsync(cancellationToken);
            throw;
        }
    }

    public async Task<OrderView> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        await using var _ = await _operationLock.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }

        var payment = await LoadPaymentAsync(orderId, cancellationToken);
        if (payment is null)
        {
            throw new PaymentOperationException(409, "ORDER_NOT_AUTHORIZED",
                $"Order {orderId} has no payment authorization. Pay for the order before fulfilling it.");
        }

        if (payment.Status is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded
            || !string.IsNullOrWhiteSpace(payment.CaptureId))
        {
            return BuildOrderView(order, payment);
        }

        if (order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled ||
            payment.Status is OrderPaymentStatus.Voided or OrderPaymentStatus.Cancelled)
        {
            throw new PaymentOperationException(409, "ORDER_CANCELLED",
                $"Order {orderId} was cancelled and cannot be fulfilled.");
        }

        if (payment.Status != OrderPaymentStatus.Authorized || string.IsNullOrWhiteSpace(payment.AuthorizationId))
        {
            throw new PaymentOperationException(409, "ORDER_NOT_AUTHORIZED",
                $"Order {orderId} has not been authorized. Pay for the order before fulfilling it.");
        }

        var currency = string.IsNullOrWhiteSpace(payment.Currency) ? Currency : payment.Currency;
        var amount = RoundAmount(order.Total(), currency);
        var now = DateTimeOffset.UtcNow;
        var authorizationCreatedAt = payment.AuthorizationCreatedAt ?? payment.CreatedAt;
        var authorizationExpiresAt = payment.AuthorizationExpiresAt;

        if (authorizationExpiresAt.HasValue && now >= authorizationExpiresAt.Value)
        {
            throw new PaymentOperationException(409, "AUTHORIZATION_EXPIRED",
                $"The PayPal authorization '{payment.AuthorizationId}' for order {orderId} expired at " +
                $"{authorizationExpiresAt.Value:O} and can no longer be renewed. Create a new authorization " +
                "(a new payment) for this order before fulfilling it.");
        }

        var isStale = now > authorizationCreatedAt + AuthorizationHonorPeriod;
        if (isStale)
        {
            await RenewAuthorizationAsync(order, payment, amount, currency, cancellationToken);
        }

        var authorizationId = payment.AuthorizationId!;
        var captureRequestId = $"esh-{orderId}-capture-{authorizationId}";
        PayPalCaptureResult capture;
        try
        {
            capture = await _payPal.CaptureAuthorizationAsync(authorizationId, amount, currency,
                captureRequestId, cancellationToken);
        }
        catch (PayPalException ex) when (IsAuthorizationExpiredError(ex))
        {
            if (authorizationExpiresAt.HasValue && now >= authorizationExpiresAt.Value)
            {
                throw new PaymentOperationException(409, "AUTHORIZATION_EXPIRED",
                    $"The PayPal authorization '{authorizationId}' for order {orderId} expired and can no longer be " +
                    "renewed. Create a new authorization (a new payment) for this order before fulfilling it.");
            }

            await RenewAuthorizationAsync(order, payment, amount, currency, cancellationToken);
            authorizationId = payment.AuthorizationId!;
            captureRequestId = $"esh-{orderId}-capture-{authorizationId}";
            try
            {
                capture = await _payPal.CaptureAuthorizationAsync(authorizationId, amount, currency,
                    captureRequestId, cancellationToken);
            }
            catch (PayPalException ex2) when (IsAuthorizationExpiredError(ex2) || IsAuthorizationVoidedError(ex2))
            {
                throw new PaymentOperationException(409, "AUTHORIZATION_CANNOT_BE_RENEWED",
                    $"The PayPal authorization '{authorizationId}' for order {orderId} could not be used or renewed " +
                    $"({ex2.Message}). Create a new authorization (a new payment) for this order before fulfilling it.");
            }
        }
        catch (PayPalException ex) when (IsAuthorizationVoidedError(ex))
        {
            throw new PaymentOperationException(409, "AUTHORIZATION_VOIDED",
                $"The PayPal authorization '{authorizationId}' for order {orderId} was voided and cannot be " +
                "captured or renewed. Create a new authorization (a new payment) for this order before fulfilling it.");
        }

        var capturedAmount = RoundAmount(capture.Amount > 0m ? capture.Amount : amount, currency);
        payment.MarkCaptured(
            capture.CaptureId,
            capture.Status,
            capturedAmount,
            capture.FeeAmount.HasValue ? RoundAmount(capture.FeeAmount.Value, currency) : null,
            capture.NetAmount.HasValue ? RoundAmount(capture.NetAmount.Value, currency) : null,
            capture.CreateTime);
        order.SetPaymentStatus(OrderPaymentStatus.Captured);
        order.SetFulfilmentStatus(OrderFulfilmentStatus.Fulfilled);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Captured order {OrderId} with PayPal capture {CaptureId}", orderId, capture.CaptureId);

        return BuildOrderView(order, payment);
    }

    private async Task RenewAuthorizationAsync(Order order, Payment payment, decimal amount, string currency,
        CancellationToken cancellationToken)
    {
        var oldAuthorizationId = payment.AuthorizationId!;
        var requestId = $"esh-{order.Id}-reauthorize-{oldAuthorizationId}-{Guid.NewGuid():N}";
        try
        {
            var renewed = await _payPal.ReauthorizeAuthorizationAsync(oldAuthorizationId, amount, currency,
                requestId, cancellationToken);
            payment.RenewAuthorization(
                renewed.AuthorizationId ?? oldAuthorizationId,
                renewed.AuthorizationStatus,
                renewed.CreateTime ?? DateTimeOffset.UtcNow,
                renewed.ExpirationTime);
            order.SetPaymentStatus(OrderPaymentStatus.Authorized);
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Renewed PayPal authorization for order {OrderId}: {OldAuthorizationId} -> {NewAuthorizationId}",
                order.Id, oldAuthorizationId, payment.AuthorizationId);
        }
        catch (PayPalException ex) when (ex.HasIssue("REAUTHORIZATION_TOO_SOON"))
        {
            // The authorization is still inside PayPal's honor period; proceed with the capture.
            _logger.LogInformation("PayPal reported reauthorization too soon for order {OrderId}; using current authorization",
                order.Id);
        }
        catch (PayPalException ex) when (ex.StatusCode >= 400 && ex.StatusCode < 500)
        {
            throw new PaymentOperationException(409, "AUTHORIZATION_CANNOT_BE_RENEWED",
                $"The PayPal authorization '{oldAuthorizationId}' for order {order.Id} could not be renewed " +
                $"({ex.Message}). It can no longer be used; create a new authorization (a new payment) for this " +
                "order before fulfilling it.");
        }
    }

    public async Task<OrderView> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        await using var _ = await _operationLock.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }

        var payment = await LoadOrCreatePaymentAsync(order, cancellationToken);

        if (payment.CaptureId is not null ||
            payment.Status is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded ||
            order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled)
        {
            throw new PaymentOperationException(409, "ORDER_ALREADY_FULFILLED",
                $"Order {orderId} has already been fulfilled/captured and cannot be cancelled. Use refunds instead.");
        }

        if (order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled ||
            payment.Status is OrderPaymentStatus.Voided or OrderPaymentStatus.Cancelled)
        {
            return BuildOrderView(order, payment);
        }

        if (!string.IsNullOrWhiteSpace(payment.AuthorizationId) &&
            !string.Equals(payment.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var result = await _payPal.VoidAuthorizationAsync(payment.AuthorizationId!,
                    $"esh-{orderId}-void", cancellationToken);
                payment.MarkVoided(result.Status ?? "VOIDED");
            }
            catch (PayPalException ex) when (ex.HasIssue("VOIDED") || ex.HasIssue("EXPIRED"))
            {
                payment.MarkVoided("VOIDED");
            }
            catch (PayPalException ex) when (ex.HasIssue("CAPTURED"))
            {
                throw new PaymentOperationException(409, "ORDER_ALREADY_CAPTURED",
                    $"The PayPal authorization for order {orderId} has already been captured and cannot be voided.");
            }
        }
        else
        {
            payment.MarkVoided(payment.AuthorizationStatus ?? "VOIDED");
        }

        order.SetPaymentStatus(OrderPaymentStatus.Voided);
        order.SetFulfilmentStatus(OrderFulfilmentStatus.Cancelled);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Cancelled order {OrderId} and released any held funds", orderId);

        return BuildOrderView(order, payment);
    }

    public async Task<RefundResultView> RefundOrderAsync(int orderId, string callerId, bool isAdministrator,
        RefundOrderCommand command, CancellationToken cancellationToken = default)
    {
        await using var _ = await _operationLock.AcquireAsync($"order:{orderId}", cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }

        if (!isAdministrator && !string.Equals(order.BuyerId, callerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", $"Order {orderId} was not found.");
        }

        var payment = await LoadPaymentAsync(orderId, cancellationToken);
        if (payment is null)
        {
            throw new PaymentOperationException(409, "REFUND_NOT_ALLOWED",
                $"Order {orderId} has no captured payment to refund.");
        }

        var idempotencyKey = command.IdempotencyKey?.Trim();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_REQUIRED",
                "A caller-supplied idempotency key is required for refunds.");
        }

        var existingRefund = payment.Refunds.FirstOrDefault(r =>
            string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existingRefund is not null)
        {
            return new RefundResultView
            {
                RefundId = existingRefund.PayPalRefundId,
                LocalRefundId = existingRefund.Id,
                OrderId = orderId,
                Amount = existingRefund.Amount,
                Currency = existingRefund.Currency,
                Status = existingRefund.Status,
                IdempotencyKey = existingRefund.IdempotencyKey,
                CreatedAt = existingRefund.CreatedAt,
                IsIdempotentReplay = true,
                Payment = BuildPaymentView(payment)
            };
        }

        if (string.IsNullOrWhiteSpace(payment.CaptureId) || !payment.CapturedAmount.HasValue ||
            payment.CapturedAmount.Value <= 0m)
        {
            throw new PaymentOperationException(409, "REFUND_NOT_ALLOWED",
                $"Order {orderId} has not been fulfilled and captured yet. Only captured payments can be refunded.");
        }

        var currency = string.IsNullOrWhiteSpace(payment.Currency) ? Currency : payment.Currency;
        var capturedAmount = RoundAmount(payment.CapturedAmount.Value, currency);
        var alreadyRefunded = RoundAmount(payment.RefundedAmount, currency);
        var remaining = RoundAmount(capturedAmount - alreadyRefunded, currency);
        if (remaining <= 0m)
        {
            throw new PaymentOperationException(409, "ALREADY_FULLY_REFUNDED",
                $"Order {orderId} has already been fully refunded ({capturedAmount.ToString("0.00", CultureInfo.InvariantCulture)} {currency}).");
        }

        decimal requestedAmount;
        if (command.Amount.HasValue)
        {
            if (command.Amount.Value <= 0m)
            {
                throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT",
                    "Refund amount must be greater than zero.");
            }

            requestedAmount = RoundAmount(command.Amount.Value, currency);
            if (requestedAmount <= 0m)
            {
                throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT",
                    "Refund amount must be greater than zero.");
            }
        }
        else
        {
            requestedAmount = remaining;
        }

        if (requestedAmount > remaining)
        {
            throw new PaymentOperationException(400, "REFUND_EXCEEDS_CAPTURED_AMOUNT",
                $"Refund amount {requestedAmount.ToString("0.00", CultureInfo.InvariantCulture)} {currency} exceeds the " +
                $"remaining refundable amount {remaining.ToString("0.00", CultureInfo.InvariantCulture)} {currency} " +
                $"for order {orderId} (captured {capturedAmount.ToString("0.00", CultureInfo.InvariantCulture)} {currency}).");
        }

        var requestId = BuildRefundRequestId(orderId, idempotencyKey);
        var refundResult = await _payPal.RefundCaptureAsync(payment.CaptureId!, requestedAmount, currency,
            orderId.ToString(CultureInfo.InvariantCulture), requestId, cancellationToken);

        var refundedAmount = refundResult.Amount > 0m ? refundResult.Amount : requestedAmount;
        var computedTotalRefunded = alreadyRefunded + refundedAmount;
        var reportedTotalRefunded = refundResult.TotalRefundedAmount ?? 0m;
        var totalRefunded = Math.Max(computedTotalRefunded, reportedTotalRefunded);
        if (totalRefunded > capturedAmount)
        {
            totalRefunded = capturedAmount;
        }

        totalRefunded = RoundAmount(totalRefunded, currency);
        var refundEntity = payment.AddRefund(
            refundResult.RefundId,
            idempotencyKey,
            requestId,
            RoundAmount(refundedAmount, currency),
            string.IsNullOrWhiteSpace(refundResult.Currency) ? currency : refundResult.Currency,
            refundResult.Status,
            totalRefunded);

        order.SetPaymentStatus(payment.Status);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Refunded {Amount} {Currency} on order {OrderId} with PayPal refund {RefundId}",
            refundedAmount, currency, orderId, refundResult.RefundId);

        return new RefundResultView
        {
            RefundId = refundEntity.PayPalRefundId,
            LocalRefundId = refundEntity.Id,
            OrderId = orderId,
            Amount = refundEntity.Amount,
            Currency = refundEntity.Currency,
            Status = refundEntity.Status,
            IdempotencyKey = refundEntity.IdempotencyKey,
            CreatedAt = refundEntity.CreatedAt,
            IsIdempotentReplay = false,
            Payment = BuildPaymentView(payment)
        };
    }

    public async Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "AUTHENTICATION_REQUIRED", "The caller identity is required.");
        }

        var orders = await _db.Orders
            .Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .OrderByDescending(o => o.Id)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments
            .Where(p => orderIds.Contains(p.OrderId))
            .Include(p => p.Refunds)
            .ToListAsync(cancellationToken);
        var paymentsByOrder = payments.ToDictionary(p => p.OrderId);

        return orders
            .Select(order => BuildOrderView(order, paymentsByOrder.GetValueOrDefault(order.Id)))
            .ToList();
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<Payment?> LoadPaymentAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Payments
            .Include(p => p.Refunds)
            .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
    }

    private async Task<Payment> LoadOrCreatePaymentAsync(Order order, CancellationToken cancellationToken)
    {
        var payment = await LoadPaymentAsync(order.Id, cancellationToken);
        if (payment is not null)
        {
            return payment;
        }

        var currency = Currency;
        payment = Payment.Create(order.Id, currency, RoundAmount(order.Total(), currency));
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync(cancellationToken);
        return payment;
    }

    private async Task<Payment> EnsurePaymentCurrencyAsync(Payment payment, string currency, decimal amount,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payment.Currency) || payment.Amount != amount)
        {
            payment.SetAmountAndCurrency(amount, currency);
            await _db.SaveChangesAsync(cancellationToken);
        }

        return payment;
    }

    private async Task<OrderView> BuildOrderViewAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await LoadOrderAsync(orderId, cancellationToken);
        var payment = await LoadPaymentAsync(orderId, cancellationToken);
        return BuildOrderView(order!, payment);
    }

    private static OrderView BuildOrderView(Order order, Payment? payment)
    {
        var paymentView = payment is null ? null : BuildPaymentView(payment);
        var items = order.OrderItems.Select(item => new OrderItemView
        {
            CatalogItemId = item.ItemOrdered.CatalogItemId,
            ProductName = item.ItemOrdered.ProductName,
            PictureUri = item.ItemOrdered.PictureUri,
            UnitPrice = item.UnitPrice,
            Quantity = item.Units,
            LineTotal = item.UnitPrice * item.Units
        }).ToList();

        var total = order.Total();
        return new OrderView
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            OrderDate = order.OrderDate,
            Status = ComputeLifecycleStatus(order, payment),
            PaymentStatus = (payment?.Status ?? order.PaymentStatus).ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            Total = total,
            Currency = payment?.Currency ?? string.Empty,
            Items = items,
            Payment = paymentView,
            AuthorizationId = payment?.AuthorizationId,
            CaptureId = payment?.CaptureId,
            CapturedAmount = payment?.CapturedAmount,
            PayPalFee = payment?.PayPalFee,
            NetAmount = payment?.NetAmount,
            RefundedAmount = payment?.RefundedAmount ?? 0m
        };
    }

    private static string ComputeLifecycleStatus(Order order, Payment? payment)
    {
        if (order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled)
        {
            return "Cancelled";
        }

        if (payment is null)
        {
            return order.PaymentStatus.ToString();
        }

        return payment.Status switch
        {
            OrderPaymentStatus.PartiallyRefunded => "PartiallyRefunded",
            OrderPaymentStatus.Refunded => "Refunded",
            OrderPaymentStatus.Captured when order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled => "Fulfilled",
            _ => payment.Status.ToString()
        };
    }

    private static PaymentView BuildPaymentView(Payment payment)
    {
        var remaining = payment.CapturedAmount.HasValue
            ? Math.Max(0m, payment.CapturedAmount.Value - payment.RefundedAmount)
            : (decimal?)null;

        return new PaymentView
        {
            Provider = payment.Provider,
            Status = payment.Status.ToString(),
            Currency = payment.Currency,
            Amount = payment.Amount,
            PayPalOrderId = payment.PayPalOrderId,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationCreatedAt = payment.AuthorizationCreatedAt,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            CaptureId = payment.CaptureId,
            CaptureStatus = payment.CaptureStatus,
            CapturedAmount = payment.CapturedAmount,
            PayPalFee = payment.PayPalFee,
            NetAmount = payment.NetAmount,
            CapturedAt = payment.CapturedAt,
            RefundedAmount = payment.RefundedAmount,
            RemainingRefundableAmount = remaining,
            LastError = payment.LastError,
            Refunds = payment.Refunds
                .OrderBy(r => r.Id)
                .Select(r => new RefundView
                {
                    RefundId = r.PayPalRefundId,
                    LocalRefundId = r.Id,
                    OrderId = r.OrderId,
                    Amount = r.Amount,
                    Currency = r.Currency,
                    Status = r.Status,
                    IdempotencyKey = r.IdempotencyKey,
                    CreatedAt = r.CreatedAt
                })
                .ToList()
        };
    }

    private static bool IsAuthorizationExpiredError(PayPalException ex)
    {
        return ex.HasIssue("AUTHORIZATION_EXPIRED") ||
               ex.Issues.Any(i => i.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) &&
                                  !i.Contains("REAUTHORIZATION_TOO_SOON", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsAuthorizationVoidedError(PayPalException ex)
    {
        return ex.HasIssue("AUTHORIZATION_VOIDED") || ex.HasIssue("VOIDED");
    }

    private static string BuildRefundRequestId(int orderId, string idempotencyKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey)));
        return $"esh-{orderId}-refund-{hash[..32].ToLowerInvariant()}";
    }

    private static string DefaultIfBlank(string? value, string fallback)
    {
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }

    private static decimal RoundAmount(decimal amount, string currency)
    {
        var zeroDecimal = currency.Equals("JPY", StringComparison.OrdinalIgnoreCase) ||
                          currency.Equals("HUF", StringComparison.OrdinalIgnoreCase) ||
                          currency.Equals("TWD", StringComparison.OrdinalIgnoreCase);
        return zeroDecimal
            ? Math.Round(amount, 0, MidpointRounding.AwayFromZero)
            : Math.Round(amount, 2, MidpointRounding.AwayFromZero);
    }
}
