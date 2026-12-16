using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public interface IOrderPaymentService
{
    Task<PlaceOrderResult> PlaceOrderAsync(string buyerId, IReadOnlyList<PlaceOrderItemInput> items, ShippingAddressInput? shippingAddress, CancellationToken cancellationToken);
    Task<PayOrderResult> PayOrderAsync(string buyerId, int orderId, CardPaymentInput? card, int? paymentMethodId, CancellationToken cancellationToken);
    Task<FulfilOrderResult> FulfilOrderAsync(int orderId, CancellationToken cancellationToken);
    Task<CancelOrderResult> CancelOrderAsync(int orderId, CancellationToken cancellationToken);
    Task<RefundOrderResult> RefundOrderAsync(string buyerId, int orderId, decimal? amount, string idempotencyKey, string? reason, CancellationToken cancellationToken);
    Task<IReadOnlyList<OrderSummaryDto>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken);
    Task<ReconciliationResult> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}

public class OrderPaymentService : IOrderPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPalClient;
    private readonly IOptionsMonitor<PayPalOptions> _options;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(
        CatalogContext context,
        IPayPalClient payPalClient,
        IOptionsMonitor<PayPalOptions> options,
        IUriComposer uriComposer,
        ILogger<OrderPaymentService> logger)
    {
        _context = context;
        _payPalClient = payPalClient;
        _options = options;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    public async Task<PlaceOrderResult> PlaceOrderAsync(string buyerId, IReadOnlyList<PlaceOrderItemInput> items, ShippingAddressInput? shippingAddress, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper identity is required.");
        }

        if (items is null || items.Count == 0)
        {
            throw new PaymentOperationException(400, "At least one order item is required.");
        }

        if (items.Any(i => i.Quantity <= 0))
        {
            throw new PaymentOperationException(400, "Every order item quantity must be greater than zero.");
        }

        var itemIds = items.Select(i => i.CatalogItemId).Distinct().ToList();
        if (itemIds.Any(id => id <= 0))
        {
            throw new PaymentOperationException(400, "Catalog item ids must be positive integers.");
        }

        var catalogItems = await _context.CatalogItems
            .Where(c => itemIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var missingId = itemIds.FirstOrDefault(id => catalogItems.All(c => c.Id != id));
        if (missingId != 0)
        {
            throw new PaymentOperationException(400, $"Catalog item {missingId} was not found.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var line in items)
        {
            var catalogItem = catalogItems.First(c => c.Id == line.CatalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/eCatalog-item-default.png"
                : _uriComposer.ComposePicUri(catalogItem.PictureUri);
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, line.Quantity));
        }

        var address = new Address(
            string.IsNullOrWhiteSpace(shippingAddress?.Street) ? "123 Main St" : shippingAddress!.Street!,
            string.IsNullOrWhiteSpace(shippingAddress?.City) ? "Kent" : shippingAddress!.City!,
            string.IsNullOrWhiteSpace(shippingAddress?.State) ? "OH" : shippingAddress!.State!,
            string.IsNullOrWhiteSpace(shippingAddress?.Country) ? "United States" : shippingAddress!.Country!,
            string.IsNullOrWhiteSpace(shippingAddress?.ZipCode) ? "44240" : shippingAddress!.ZipCode!);

        var order = new Order(buyerId, address, orderItems);
        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);

        var currency = GetCurrency();
        return new PlaceOrderResult
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = currency,
            Status = order.PaymentStatus.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            Items = order.OrderItems.Select(oi => new PlaceOrderLineResult
            {
                CatalogItemId = oi.ItemOrdered.CatalogItemId,
                ProductName = oi.ItemOrdered.ProductName,
                Quantity = oi.Units,
                UnitPrice = oi.UnitPrice
            }).ToList()
        };
    }

    public async Task<PayOrderResult> PayOrderAsync(string buyerId, int orderId, CardPaymentInput? card, int? paymentMethodId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper identity is required.");
        }

        if (card is not null && paymentMethodId.HasValue)
        {
            throw new PaymentOperationException(400, "Provide either card details or a saved paymentMethodId, not both.");
        }

        if (card is null && !paymentMethodId.HasValue)
        {
            throw new PaymentOperationException(400, "Provide card details or a saved paymentMethodId.");
        }

        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            var order = await _context.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, $"Order {orderId} was not found.");
            }

            if (order.PaymentStatus == OrderPaymentStatus.Cancelled || order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled)
            {
                throw new PaymentOperationException(409, $"Order {orderId} has been cancelled and cannot be paid.");
            }

            var payment = await _context.OrderPayments
                .Include(p => p.Refunds)
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);

            if (payment is not null
                && !string.IsNullOrWhiteSpace(payment.AuthorizationId)
                && order.PaymentStatus is OrderPaymentStatus.Authorized
                    or OrderPaymentStatus.Captured
                    or OrderPaymentStatus.PartiallyRefunded
                    or OrderPaymentStatus.Refunded)
            {
                return BuildPayResult(order, payment, idempotentReplay: true);
            }

            SavedCard? savedCard = null;
            if (paymentMethodId.HasValue)
            {
                savedCard = await _context.SavedCards
                    .FirstOrDefaultAsync(c => c.Id == paymentMethodId.Value && c.BuyerId == buyerId, cancellationToken);
                if (savedCard is null)
                {
                    throw new PaymentOperationException(404, $"Saved payment method {paymentMethodId.Value} was not found.");
                }
            }
            else
            {
                PaymentHelpers.ValidateCard(card!);
            }

            var currency = GetCurrency();
            var amount = PaymentHelpers.RoundAmount(order.Total(), currency);
            var orderReference = PaymentHelpers.OrderReference(orderId);

            var createRequest = new PayPalCreateOrderRequest
            {
                Intent = "AUTHORIZE",
                PurchaseUnits = new List<PayPalPurchaseUnitRequest>
                {
                    new()
                    {
                        ReferenceId = "default",
                        Amount = new PayPalMoney { CurrencyCode = currency, Value = PaymentHelpers.FormatAmount(amount, currency) },
                        CustomId = orderReference,
                        InvoiceId = $"{orderReference}-{Guid.NewGuid():N}",
                        Description = $"eShop order {orderId}"
                    }
                }
            };

            var created = await _payPalClient.CreateOrderAsync(createRequest, $"create-{orderId}-{Guid.NewGuid():N}", cancellationToken);
            if (string.IsNullOrWhiteSpace(created.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return an order id when creating the payment.");
            }

            var authorizeRequest = new PayPalAuthorizeOrderRequest
            {
                PaymentSource = new PayPalPaymentSource
                {
                    Card = savedCard is not null
                        ? new PayPalCardRequest { VaultId = savedCard.PayPalVaultId }
                        : new PayPalCardRequest
                        {
                            Name = card!.Name.Trim(),
                            Number = PaymentHelpers.NormalizeCardNumber(card.Number),
                            Expiry = PaymentHelpers.NormalizeExpiry(card.Expiry),
                            SecurityCode = card.SecurityCode,
                            BillingAddress = PaymentHelpers.ToPayPalBillingAddress(card.BillingAddress)
                        }
                }
            };

            PayPalOrderResponse authorized;
            try
            {
                authorized = await _payPalClient.AuthorizeOrderAsync(created.Id, authorizeRequest, $"authorize-{created.Id}", cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                _logger.LogWarning("PayPal authorization failed for order {OrderId}: {ErrorName}", orderId, ex.ErrorName);
                throw;
            }

            if (RequiresPayerAction(authorized))
            {
                throw new PaymentOperationException(409, "PayPal requires shopper approval in a browser before this card payment can be authorized. This API does not support a browser approval round-trip.");
            }

            var authorization = authorized.PurchaseUnits?
                .SelectMany(u => u.Payments?.Authorizations ?? new List<PayPalAuthorization>())
                .FirstOrDefault();

            if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return an authorization for the order payment.");
            }

            if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(422, $"PayPal did not authorize the payment (authorization status {authorization.Status}).");
            }

            if (payment is null)
            {
                payment = new OrderPayment
                {
                    OrderId = orderId,
                    Currency = currency,
                    Amount = amount,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                _context.OrderPayments.Add(payment);
            }

            payment.Currency = currency;
            payment.Amount = amount;
            payment.PayPalOrderId = created.Id;
            payment.AuthorizationId = authorization.Id;
            payment.AuthorizationStatus = authorization.Status ?? "CREATED";
            payment.AuthorizationCreatedAt = PaymentHelpers.ParseDate(authorization.CreateTime) ?? DateTimeOffset.UtcNow;
            payment.AuthorizationExpiresAt = PaymentHelpers.ParseDate(authorization.ExpirationTime);
            payment.PaymentSourceBrand = authorized.PaymentSource?.Card?.Brand ?? savedCard?.Brand;
            payment.PaymentSourceLast4 = authorized.PaymentSource?.Card?.LastDigits ?? savedCard?.Last4;
            payment.UpdatedAt = DateTimeOffset.UtcNow;

            order.MarkAuthorized();
            await _context.SaveChangesAsync(cancellationToken);

            return BuildPayResult(order, payment, idempotentReplay: false);
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<FulfilOrderResult> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            var order = await _context.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, $"Order {orderId} was not found.");
            }

            var payment = await _context.OrderPayments
                .Include(p => p.Refunds)
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled
                && payment is not null
                && !string.IsNullOrWhiteSpace(payment.CaptureId))
            {
                return BuildFulfilResult(order, payment, wasReauthorized: false, idempotentReplay: true);
            }

            if (order.PaymentStatus == OrderPaymentStatus.Cancelled || order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled)
            {
                throw new PaymentOperationException(409, $"Order {orderId} has been cancelled and cannot be fulfilled.");
            }

            if (payment is null || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                throw new PaymentOperationException(409, $"Order {orderId} has no authorized payment to capture. The shopper must pay for the order before fulfilment.");
            }

            var authorizationId = payment.AuthorizationId!;
            var now = DateTimeOffset.UtcNow;
            PayPalAuthorization authorization;
            try
            {
                authorization = await _payPalClient.GetAuthorizationAsync(authorizationId, cancellationToken);
            }
            catch (PayPalApiException ex) when (ex.StatusCode == 404)
            {
                throw new PaymentOperationException(409, $"PayPal authorization {authorizationId} for order {orderId} could not be found. The operator can cancel the order or ask the shopper to pay again.");
            }

            var wasReauthorized = false;
            var needsReauthorization = IsAuthorizationStale(authorization, now);

            if (authorization.Status is "VOIDED" or "DENIED")
            {
                throw new PaymentOperationException(409,
                    $"Authorization {authorizationId} for order {orderId} has status {authorization.Status} and can no longer be captured. " +
                    "The operator can cancel the order or ask the shopper to submit a new payment.");
            }

            if (needsReauthorization)
            {
                var reauthorized = await ReauthorizeOrThrowAsync(orderId, authorizationId, payment, cancellationToken);
                authorizationId = reauthorized.Id;
                authorization = reauthorized.Authorization;
                wasReauthorized = true;
            }

            var captureRequest = new PayPalCaptureRequest
            {
                Amount = new PayPalMoney
                {
                    CurrencyCode = payment.Currency,
                    Value = PaymentHelpers.FormatAmount(payment.Amount, payment.Currency)
                },
                InvoiceId = $"{PaymentHelpers.OrderReference(orderId)}-cap-{Guid.NewGuid():N}",
                FinalCapture = true
            };

            PayPalCapture capture;
            try
            {
                capture = await _payPalClient.CaptureAuthorizationAsync(authorizationId, captureRequest, $"capture-{authorizationId}", cancellationToken);
            }
            catch (PayPalApiException ex) when (IsStalePayPalError(ex) && !wasReauthorized)
            {
                var reauthorized = await ReauthorizeOrThrowAsync(orderId, authorizationId, payment, cancellationToken);
                authorizationId = reauthorized.Id;
                authorization = reauthorized.Authorization;
                wasReauthorized = true;
                try
                {
                    capture = await _payPalClient.CaptureAuthorizationAsync(authorizationId, captureRequest, $"capture-{authorizationId}", cancellationToken);
                }
                catch (PayPalApiException retryEx)
                {
                    throw new PaymentOperationException(409,
                        $"PayPal could not capture authorization {authorizationId} for order {orderId}: {retryEx.ToActionableMessage()}. " +
                        "The order was not fulfilled; cancel the order or ask the shopper to pay again.");
                }
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentOperationException(409,
                    $"PayPal could not capture authorization {authorizationId} for order {orderId}: {ex.ToActionableMessage()}. " +
                    "The order was not fulfilled; cancel the order or ask the shopper to pay again.");
            }

            if (string.IsNullOrWhiteSpace(capture.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return a capture id for the order payment.");
            }

            if (string.Equals(capture.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(capture.Status, "DECLINED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(409, $"PayPal capture {capture.Id} for order {orderId} failed with status {capture.Status}. The order was not fulfilled.");
            }

            if (capture.Amount is null || capture.SellerReceivableBreakdown is null)
            {
                try
                {
                    capture = await _payPalClient.GetCaptureAsync(capture.Id, cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    _logger.LogWarning(ex, "Could not refresh capture details for order {OrderId}", orderId);
                }
            }

            var capturedAmount = PaymentHelpers.ParseMoney(capture.Amount, payment.Amount);
            var fee = PaymentHelpers.ParseMoney(capture.SellerReceivableBreakdown?.PayPalFee, 0m);
            var net = PaymentHelpers.ParseMoney(capture.SellerReceivableBreakdown?.NetAmount, capturedAmount - fee);

            payment.AuthorizationId = authorizationId;
            payment.AuthorizationStatus = "CAPTURED";
            payment.AuthorizationExpiresAt = PaymentHelpers.ParseDate(authorization.ExpirationTime) ?? payment.AuthorizationExpiresAt;
            payment.WasReauthorized = payment.WasReauthorized || wasReauthorized;
            payment.CaptureId = capture.Id;
            payment.CaptureStatus = capture.Status ?? "COMPLETED";
            payment.CapturedAmount = capturedAmount;
            payment.PayPalFee = fee;
            payment.NetAmount = net;
            payment.CapturedAt = PaymentHelpers.ParseDate(capture.CreateTime) ?? DateTimeOffset.UtcNow;
            payment.UpdatedAt = DateTimeOffset.UtcNow;

            order.MarkCaptured();
            await _context.SaveChangesAsync(cancellationToken);

            return BuildFulfilResult(order, payment, wasReauthorized, idempotentReplay: false);
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<CancelOrderResult> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            var order = await _context.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, $"Order {orderId} was not found.");
            }

            var payment = await _context.OrderPayments
                .Include(p => p.Refunds)
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);

            if (order.PaymentStatus == OrderPaymentStatus.Cancelled || order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled)
            {
                return new CancelOrderResult
                {
                    OrderId = orderId,
                    Status = order.PaymentStatus.ToString(),
                    PaymentStatus = order.PaymentStatus.ToString(),
                    FulfilmentStatus = order.FulfilmentStatus.ToString(),
                    AuthorizationId = payment?.AuthorizationId,
                    AuthorizationStatus = payment?.AuthorizationStatus,
                    Released = true,
                    IdempotentReplay = true
                };
            }

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled
                || payment?.CaptureId is not null
                || order.PaymentStatus is OrderPaymentStatus.Captured or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
            {
                throw new PaymentOperationException(409, $"Order {orderId} has already been fulfilled and cannot be cancelled. Use the refunds endpoint instead.");
            }

            if (payment is not null && !string.IsNullOrWhiteSpace(payment.AuthorizationId) && order.PaymentStatus == OrderPaymentStatus.Authorized)
            {
                try
                {
                    var voided = await _payPalClient.VoidAuthorizationAsync(payment.AuthorizationId!, $"void-{payment.AuthorizationId}", cancellationToken);
                    payment.AuthorizationStatus = voided?.Status ?? "VOIDED";
                }
                catch (PayPalApiException ex) when (IsAlreadyVoidedError(ex))
                {
                    payment.AuthorizationStatus = "VOIDED";
                }
                catch (PayPalApiException ex)
                {
                    throw new PaymentOperationException(409,
                        $"PayPal could not release authorization {payment.AuthorizationId} for order {orderId}: {ex.ToActionableMessage()}. " +
                        "The order was not cancelled.");
                }

                payment.UpdatedAt = DateTimeOffset.UtcNow;
            }

            order.MarkCancelled();
            await _context.SaveChangesAsync(cancellationToken);

            return new CancelOrderResult
            {
                OrderId = orderId,
                Status = order.PaymentStatus.ToString(),
                PaymentStatus = order.PaymentStatus.ToString(),
                FulfilmentStatus = order.FulfilmentStatus.ToString(),
                AuthorizationId = payment?.AuthorizationId,
                AuthorizationStatus = payment?.AuthorizationStatus ?? (payment?.AuthorizationId is null ? null : "VOIDED"),
                Released = true,
                IdempotentReplay = false
            };
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<RefundOrderResult> RefundOrderAsync(string buyerId, int orderId, decimal? amount, string idempotencyKey, string? reason, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper identity is required.");
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "An idempotency key is required for refunds.");
        }

        var key = idempotencyKey.Trim();
        if (key.Length > 255)
        {
            throw new PaymentOperationException(400, "The refund idempotency key must be 255 characters or fewer.");
        }

        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            var order = await _context.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, $"Order {orderId} was not found.");
            }

            var payment = await _context.OrderPayments
                .Include(p => p.Refunds)
                .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);

            if (payment is null || string.IsNullOrWhiteSpace(payment.CaptureId) || !payment.CapturedAmount.HasValue)
            {
                throw new PaymentOperationException(409, $"Order {orderId} has no captured payment to refund. Refunds are only available after fulfilment.");
            }

            var existing = payment.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, key, StringComparison.Ordinal));
            if (existing is not null)
            {
                var capturedForReplay = payment.CapturedAmount!.Value;
                return new RefundOrderResult
                {
                    OrderId = orderId,
                    RefundId = existing.PayPalRefundId,
                    Status = existing.Status,
                    Amount = existing.Amount,
                    Currency = existing.Currency,
                    TotalRefunded = payment.RefundedAmount,
                    RemainingRefundable = PaymentHelpers.RoundAmount(capturedForReplay - payment.RefundedAmount, payment.Currency),
                    PaymentStatus = order.PaymentStatus.ToString(),
                    IdempotentReplay = true
                };
            }

            var captured = payment.CapturedAmount!.Value;
            var activeRefundSum = payment.Refunds
                .Where(r => !PaymentHelpers.IsFailedRefundStatus(r.Status))
                .Sum(r => r.Amount);
            var alreadyRefunded = Math.Max(payment.RefundedAmount, activeRefundSum);
            var remaining = PaymentHelpers.RoundAmount(captured - alreadyRefunded, payment.Currency);

            if (remaining <= 0m)
            {
                throw new PaymentOperationException(409, $"Order {orderId} has already been fully refunded.");
            }

            var refundAmount = amount.HasValue
                ? PaymentHelpers.RoundAmount(amount.Value, payment.Currency)
                : remaining;

            if (refundAmount <= 0m)
            {
                throw new PaymentOperationException(400, "Refund amount must be greater than zero.");
            }

            if (refundAmount > remaining)
            {
                throw new PaymentOperationException(422,
                    $"Refund amount {PaymentHelpers.FormatAmount(refundAmount, payment.Currency)} {payment.Currency} exceeds the remaining refundable amount " +
                    $"{PaymentHelpers.FormatAmount(remaining, payment.Currency)} {payment.Currency} (captured {PaymentHelpers.FormatAmount(captured, payment.Currency)}, " +
                    $"already refunded {PaymentHelpers.FormatAmount(alreadyRefunded, payment.Currency)}).");
            }

            var refundRequest = new PayPalRefundRequest
            {
                Amount = new PayPalMoney
                {
                    CurrencyCode = payment.Currency,
                    Value = PaymentHelpers.FormatAmount(refundAmount, payment.Currency)
                },
                CustomId = PaymentHelpers.OrderReference(orderId),
                InvoiceId = $"{PaymentHelpers.OrderReference(orderId)}-ref-{Guid.NewGuid():N}",
                NoteToPayer = string.IsNullOrWhiteSpace(reason) ? null : reason
            };

            PayPalRefund refund;
            try
            {
                refund = await _payPalClient.RefundCaptureAsync(payment.CaptureId!, refundRequest, PaymentHelpers.RefundRequestId(payment.CaptureId!, key), cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                _logger.LogWarning("PayPal refund failed for order {OrderId}: {ErrorName}", orderId, ex.ErrorName);
                throw;
            }

            if (string.IsNullOrWhiteSpace(refund.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return a refund id.");
            }

            var actualAmount = PaymentHelpers.ParseMoney(refund.Amount, refundAmount);
            var status = string.IsNullOrWhiteSpace(refund.Status) ? "COMPLETED" : refund.Status!;
            var refundEntity = new PaymentRefund
            {
                OrderPaymentId = payment.Id,
                OrderId = orderId,
                PayPalRefundId = refund.Id,
                IdempotencyKey = key,
                Amount = actualAmount,
                Currency = payment.Currency,
                Status = status,
                Reason = reason,
                CreatedAt = PaymentHelpers.ParseDate(refund.CreateTime) ?? DateTimeOffset.UtcNow
            };
            payment.Refunds.Add(refundEntity);

            if (!PaymentHelpers.IsFailedRefundStatus(status))
            {
                payment.RefundedAmount = PaymentHelpers.RoundAmount(alreadyRefunded + actualAmount, payment.Currency);
                order.MarkRefunded(payment.RefundedAmount, captured);
            }

            payment.UpdatedAt = DateTimeOffset.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);

            return new RefundOrderResult
            {
                OrderId = orderId,
                RefundId = refund.Id,
                Status = status,
                Amount = actualAmount,
                Currency = payment.Currency,
                TotalRefunded = payment.RefundedAmount,
                RemainingRefundable = PaymentHelpers.RoundAmount(captured - payment.RefundedAmount, payment.Currency),
                PaymentStatus = order.PaymentStatus.ToString(),
                IdempotentReplay = false
            };
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<IReadOnlyList<OrderSummaryDto>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper identity is required.");
        }

        var orders = await _context.Orders
            .AsNoTracking()
            .Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _context.OrderPayments
            .AsNoTracking()
            .Include(p => p.Refunds)
            .Where(p => orderIds.Contains(p.OrderId))
            .ToListAsync(cancellationToken);

        var paymentsByOrder = payments.ToDictionary(p => p.OrderId);
        var currency = GetCurrency();

        return orders.Select(order =>
        {
            paymentsByOrder.TryGetValue(order.Id, out var payment);
            return BuildOrderSummary(order, payment, currency);
        }).ToList();
    }

    public async Task<ReconciliationResult> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (from > to)
        {
            throw new PaymentOperationException(400, "The reconciliation 'from' date-time must be before or equal to 'to'.");
        }

        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        var transactions = await FetchAllPayPalTransactionsAsync(fromUtc, toUtc, cancellationToken);

        var orders = await _context.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
            .ToListAsync(cancellationToken);
        var payments = await _context.OrderPayments
            .AsNoTracking()
            .Include(p => p.Refunds)
            .ToListAsync(cancellationToken);
        var paymentsByOrder = payments.ToDictionary(p => p.OrderId);

        var referenceToOrderId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            referenceToOrderId[PaymentHelpers.OrderReference(order.Id)] = order.Id;
            referenceToOrderId[order.Id.ToString()] = order.Id;
            if (paymentsByOrder.TryGetValue(order.Id, out var payment))
            {
                AddReference(referenceToOrderId, payment.PayPalOrderId, order.Id);
                AddReference(referenceToOrderId, payment.AuthorizationId, order.Id);
                AddReference(referenceToOrderId, payment.CaptureId, order.Id);
                foreach (var refund in payment.Refunds)
                {
                    AddReference(referenceToOrderId, refund.PayPalRefundId, order.Id);
                }
            }
        }

        var matchedByOrder = new Dictionary<int, HashSet<string>>();
        var transactionDtos = new List<PayPalTransactionDto>();
        var paypalOnly = new List<PayPalTransactionDto>();

        foreach (var info in transactions)
        {
            int? matchedOrderId = null;
            foreach (var key in new[] { info.CustomField, info.InvoiceId, info.TransactionId, info.PayPalReferenceId })
            {
                if (!string.IsNullOrWhiteSpace(key) && referenceToOrderId.TryGetValue(key!, out var foundOrderId))
                {
                    matchedOrderId = foundOrderId;
                    break;
                }
            }

            var dto = new PayPalTransactionDto
            {
                TransactionId = info.TransactionId,
                PayPalReferenceId = info.PayPalReferenceId,
                PayPalReferenceIdType = info.PayPalReferenceIdType,
                EventCode = info.TransactionEventCode,
                Status = info.TransactionStatus,
                Amount = PaymentHelpers.ParseMoney(info.TransactionAmount),
                Currency = info.TransactionAmount?.CurrencyCode,
                FeeAmount = info.FeeAmount is null ? null : PaymentHelpers.ParseMoney(info.FeeAmount),
                InitiationDate = info.TransactionInitiationDate,
                InvoiceId = info.InvoiceId,
                CustomId = info.CustomField,
                InstrumentType = info.InstrumentType,
                InstrumentSubType = info.InstrumentSubType,
                MatchedOrderId = matchedOrderId,
                Matched = matchedOrderId.HasValue
            };
            transactionDtos.Add(dto);

            if (matchedOrderId.HasValue)
            {
                if (!matchedByOrder.TryGetValue(matchedOrderId.Value, out var matchedSet))
                {
                    matchedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    matchedByOrder[matchedOrderId.Value] = matchedSet;
                }
                if (!string.IsNullOrWhiteSpace(info.TransactionId))
                {
                    matchedSet.Add(info.TransactionId!);
                }
            }
            else
            {
                paypalOnly.Add(dto);
            }
        }

        var currency = GetCurrency();
        var includedOrders = orders
            .Where(o => o.OrderDate >= from && o.OrderDate <= to
                || paymentsByOrder.TryGetValue(o.Id, out var p) && PaymentInRange(p, from, to)
                || matchedByOrder.ContainsKey(o.Id))
            .OrderBy(o => o.OrderDate)
            .ToList();

        var orderDtos = new List<ReconciliationOrderDto>();
        var eshopOnly = new List<ReconciliationOrderDto>();

        foreach (var order in includedOrders)
        {
            paymentsByOrder.TryGetValue(order.Id, out var payment);
            matchedByOrder.TryGetValue(order.Id, out var matchedIds);
            var dto = new ReconciliationOrderDto
            {
                OrderId = order.Id,
                OrderDate = order.OrderDate,
                Total = order.Total(),
                Currency = payment?.Currency ?? currency,
                PaymentStatus = order.PaymentStatus.ToString(),
                FulfilmentStatus = order.FulfilmentStatus.ToString(),
                PayPalOrderId = payment?.PayPalOrderId,
                AuthorizationId = payment?.AuthorizationId,
                CaptureId = payment?.CaptureId,
                CapturedAmount = payment?.CapturedAmount,
                RefundedAmount = payment?.RefundedAmount ?? 0m,
                RefundIds = payment?.Refunds.Select(r => r.PayPalRefundId).ToList() ?? new List<string>(),
                MatchedTransactionIds = matchedIds?.ToList() ?? new List<string>(),
                Matched = matchedIds is { Count: > 0 }
            };
            orderDtos.Add(dto);

            if (!dto.Matched && payment is not null && HasPaymentActivity(payment))
            {
                eshopOnly.Add(dto);
            }
        }

        return new ReconciliationResult
        {
            From = from.ToString("O"),
            To = to.ToString("O"),
            PaypalTransactionCount = transactionDtos.Count,
            MatchedTransactionCount = transactionDtos.Count(t => t.Matched),
            EshopOrderCount = orderDtos.Count,
            PaypalTransactions = transactionDtos,
            Orders = orderDtos,
            PaypalOnly = paypalOnly,
            EshopOnly = eshopOnly
        };
    }

    private async Task<List<PayPalTransactionInfo>> FetchAllPayPalTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        const int pageSize = 500;
        var results = new List<PayPalTransactionInfo>();
        var cursor = from;
        var end = to;

        if (cursor == end)
        {
            end = cursor.AddSeconds(1);
        }

        while (cursor < end)
        {
            var windowEnd = cursor.AddDays(30);
            if (windowEnd > end)
            {
                windowEnd = end;
            }

            var page = 1;
            var totalPages = 1;
            do
            {
                var response = await _payPalClient.SearchTransactionsAsync(cursor, windowEnd, page, pageSize, cancellationToken);
                if (response.TransactionDetails is not null)
                {
                    results.AddRange(response.TransactionDetails
                        .Where(d => d.TransactionInfo is not null)
                        .Select(d => d.TransactionInfo!));
                }

                totalPages = response.TotalPages
                    ?? (response.TotalItems.HasValue ? (int)Math.Ceiling(response.TotalItems.Value / (double)pageSize) : 0);

                if (totalPages <= 0)
                {
                    break;
                }

                page++;
            }
            while (page <= totalPages);

            if (windowEnd >= end)
            {
                break;
            }

            cursor = windowEnd.AddSeconds(1);
        }

        return results;
    }

    private async Task<(string Id, PayPalAuthorization Authorization)> ReauthorizeOrThrowAsync(int orderId, string authorizationId, OrderPayment payment, CancellationToken cancellationToken)
    {
        PayPalAuthorization reauthorized;
        try
        {
            var request = new PayPalReauthorizeRequest
            {
                Amount = new PayPalMoney
                {
                    CurrencyCode = payment.Currency,
                    Value = PaymentHelpers.FormatAmount(payment.Amount, payment.Currency)
                }
            };
            reauthorized = await _payPalClient.ReauthorizeAsync(authorizationId, request, $"reauthorize-{authorizationId}", cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(409,
                $"Authorization {authorizationId} for order {orderId} is stale and PayPal could not renew it: {ex.ToActionableMessage()}. " +
                "The operator can cancel the order or ask the shopper to submit a new payment authorization before retrying fulfilment.");
        }

        var newId = string.IsNullOrWhiteSpace(reauthorized.Id) ? authorizationId : reauthorized.Id!;
        if (string.Equals(reauthorized.Status, "VOIDED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(reauthorized.Status, "DENIED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(reauthorized.Status, "EXPIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(409,
                $"Authorization {authorizationId} for order {orderId} is stale and PayPal returned status {reauthorized.Status} when attempting to renew it. " +
                "The operator can cancel the order or ask the shopper to submit a new payment authorization before retrying fulfilment.");
        }

        payment.AuthorizationId = newId;
        payment.AuthorizationStatus = reauthorized.Status ?? "CREATED";
        payment.AuthorizationCreatedAt = PaymentHelpers.ParseDate(reauthorized.CreateTime) ?? DateTimeOffset.UtcNow;
        payment.AuthorizationExpiresAt = PaymentHelpers.ParseDate(reauthorized.ExpirationTime);
        payment.WasReauthorized = true;
        payment.UpdatedAt = DateTimeOffset.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);

        return (newId, reauthorized);
    }

    private static bool IsAuthorizationStale(PayPalAuthorization authorization, DateTimeOffset now)
    {
        if (string.Equals(authorization.Status, "EXPIRED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(authorization.Status, "STALE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var expiresAt = PaymentHelpers.ParseDate(authorization.ExpirationTime);
        if (expiresAt.HasValue && expiresAt.Value <= now)
        {
            return true;
        }

        var createdAt = PaymentHelpers.ParseDate(authorization.CreateTime);
        if (createdAt.HasValue && now >= createdAt.Value.AddDays(3))
        {
            return true;
        }

        return false;
    }

    private static bool IsStalePayPalError(PayPalApiException ex)
    {
        var text = string.Join(" ", new[]
        {
            ex.ErrorName,
            ex.Message,
            string.Join(" ", ex.Details.Select(d => d.Issue + " " + d.Description))
        });
        return text.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("STALE", StringComparison.OrdinalIgnoreCase)
            || text.Contains("REAUTHORIZE", StringComparison.OrdinalIgnoreCase)
            || text.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyVoidedError(PayPalApiException ex)
    {
        var text = ex.ErrorName + " " + ex.Message + " " +
            string.Join(" ", ex.Details.Select(d => d.Issue + " " + d.Description));
        return text.Contains("ALREADY_VOIDED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("PREVIOUSLY_VOIDED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool RequiresPayerAction(PayPalOrderResponse response)
    {
        if (string.Equals(response.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return response.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static void AddReference(Dictionary<string, int> map, string? key, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            map[key!] = orderId;
        }
    }

    private static bool PaymentInRange(OrderPayment payment, DateTimeOffset from, DateTimeOffset to)
        => payment.CreatedAt >= from && payment.CreatedAt <= to
            || payment.UpdatedAt >= from && payment.UpdatedAt <= to
            || payment.Refunds.Any(r => r.CreatedAt >= from && r.CreatedAt <= to);

    private static bool HasPaymentActivity(OrderPayment payment)
        => !string.IsNullOrWhiteSpace(payment.CaptureId)
            || payment.Refunds.Count > 0;

    private PayOrderResult BuildPayResult(Order order, OrderPayment payment, bool idempotentReplay)
        => new()
        {
            OrderId = order.Id,
            Status = order.PaymentStatus.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            PayPalOrderId = payment.PayPalOrderId,
            AuthorizationId = payment.AuthorizationId ?? string.Empty,
            AuthorizationStatus = payment.AuthorizationStatus ?? string.Empty,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            Amount = payment.Amount,
            AuthorizedAmount = payment.Amount,
            Currency = payment.Currency,
            CardBrand = payment.PaymentSourceBrand,
            CardLast4 = payment.PaymentSourceLast4,
            IdempotentReplay = idempotentReplay
        };

    private static FulfilOrderResult BuildFulfilResult(Order order, OrderPayment payment, bool wasReauthorized, bool idempotentReplay)
        => new()
        {
            OrderId = order.Id,
            Status = order.PaymentStatus.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            CaptureId = payment.CaptureId ?? string.Empty,
            CaptureStatus = payment.CaptureStatus ?? string.Empty,
            CapturedAmount = payment.CapturedAmount ?? 0m,
            PayPalFee = payment.PayPalFee ?? 0m,
            NetAmount = payment.NetAmount ?? 0m,
            RefundedAmount = payment.RefundedAmount,
            Currency = payment.Currency,
            WasReauthorized = wasReauthorized || payment.WasReauthorized,
            IdempotentReplay = idempotentReplay
        };

    private static OrderSummaryDto BuildOrderSummary(Order order, OrderPayment? payment, string defaultCurrency)
    {
        var currency = payment?.Currency ?? defaultCurrency;
        var refunds = payment?.Refunds.Select(r => new RefundSummaryDto
        {
            RefundId = r.PayPalRefundId,
            Amount = r.Amount,
            Currency = r.Currency,
            Status = r.Status,
            Reason = r.Reason,
            CreatedAt = r.CreatedAt
        }).ToList() ?? new List<RefundSummaryDto>();

        var summary = new OrderSummaryDto
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = currency,
            Status = order.PaymentStatus.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            FulfilledAt = order.FulfilledAt,
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            AuthorizationExpiresAt = payment?.AuthorizationExpiresAt,
            PayPalOrderId = payment?.PayPalOrderId,
            CaptureId = payment?.CaptureId,
            CaptureStatus = payment?.CaptureStatus,
            CapturedAmount = payment?.CapturedAmount,
            PayPalFee = payment?.PayPalFee,
            NetAmount = payment?.NetAmount,
            RefundedAmount = payment?.RefundedAmount ?? 0m,
            Refunds = refunds,
            Items = order.OrderItems.Select(oi => new PlaceOrderLineResult
            {
                CatalogItemId = oi.ItemOrdered.CatalogItemId,
                ProductName = oi.ItemOrdered.ProductName,
                Quantity = oi.Units,
                UnitPrice = oi.UnitPrice
            }).ToList()
        };

        if (payment is not null)
        {
            summary.Payment = new PaymentSummaryDto
            {
                Currency = payment.Currency,
                Amount = payment.Amount,
                PayPalOrderId = payment.PayPalOrderId,
                AuthorizationId = payment.AuthorizationId,
                AuthorizationStatus = payment.AuthorizationStatus,
                AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
                CaptureId = payment.CaptureId,
                CaptureStatus = payment.CaptureStatus,
                CapturedAmount = payment.CapturedAmount,
                PayPalFee = payment.PayPalFee,
                NetAmount = payment.NetAmount,
                RefundedAmount = payment.RefundedAmount,
                CardBrand = payment.PaymentSourceBrand,
                CardLast4 = payment.PaymentSourceLast4,
                Refunds = refunds
            };
        }

        return summary;
    }

    private string GetCurrency()
    {
        var currency = _options.CurrentValue.Currency;
        return string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
    }
}
