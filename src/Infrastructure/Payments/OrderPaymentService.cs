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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.PayPal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed record PayOrderResult(Order Order, bool AlreadyAuthorized);
public sealed record FulfilOrderResult(Order Order, bool AlreadyFulfilled, bool Reauthorized);
public sealed record CancelOrderResult(Order Order, bool AlreadyCancelled);
public sealed record RefundOrderResult(Order Order, PaymentRefund Refund, bool AlreadyExisted, decimal TotalRefunded, decimal RemainingRefundable);

public class OrderPaymentService
{
    private readonly CatalogContext _db;
    private readonly IPayPalClient _payPal;
    private readonly PayPalOptions _options;
    private readonly PaymentLockProvider _locks;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, IPayPalClient payPal, IOptions<PayPalOptions> options, PaymentLockProvider locks, ILogger<OrderPaymentService> logger)
    {
        _db = db;
        _payPal = payPal;
        _options = options.Value;
        _locks = locks;
        _logger = logger;
    }

    public async Task<Order> CreateOrderAsync(string buyerId, IReadOnlyCollection<(int CatalogItemId, int Quantity)> items, Address shipToAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentValidationException("Authenticated shopper identity is required.");
        }

        if (items is null || items.Count == 0)
        {
            throw new PaymentValidationException("At least one order item is required.");
        }

        var aggregated = new Dictionary<int, int>();
        foreach (var (catalogItemId, quantity) in items)
        {
            if (catalogItemId <= 0)
            {
                throw new PaymentValidationException("Catalog item id must be positive.");
            }
            if (quantity <= 0)
            {
                throw new PaymentValidationException($"Quantity for catalog item {catalogItemId} must be positive.");
            }

            aggregated[catalogItemId] = aggregated.TryGetValue(catalogItemId, out var existing)
                ? existing + quantity
                : quantity;
        }

        var ids = aggregated.Keys.ToList();
        var catalogItems = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(cancellationToken);
        var byId = catalogItems.ToDictionary(c => c.Id);

        var orderItems = new List<OrderItem>();
        foreach (var entry in aggregated)
        {
            if (!byId.TryGetValue(entry.Key, out var catalogItem))
            {
                throw new PaymentValidationException($"Catalog item {entry.Key} was not found.");
            }

            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri) ? "eShop-item-default.png" : catalogItem.PictureUri;
            var productName = catalogItem.Name.Length > 50 ? catalogItem.Name.Substring(0, 50) : catalogItem.Name;
            orderItems.Add(new OrderItem(
                new CatalogItemOrdered(catalogItem.Id, productName, pictureUri),
                catalogItem.Price,
                entry.Value));
        }

        var order = new Order(buyerId, shipToAddress, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        var payment = new OrderPayment(order.Id, RequireCurrency());
        order.AttachPayment(payment);
        _db.OrderPayments.Add(payment);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created order {OrderId} for shopper with total {Total} {Currency}", order.Id, order.Total(), payment.Currency);
        return order;
    }

    public async Task<PayOrderResult> PayOrderAsync(int orderId, string buyerId, PaymentCardInput? card, int? paymentMethodId, CancellationToken cancellationToken = default)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }

        var payment = order.Payment;
        if (payment is null)
        {
            payment = new OrderPayment(order.Id, RequireCurrency());
            order.AttachPayment(payment);
            _db.OrderPayments.Add(payment);
            await _db.SaveChangesAsync(cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(payment.AuthorizationId) &&
            payment.Status is PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            return new PayOrderResult(order, true);
        }

        if (order.Status is OrderStatus.Cancelled or OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
        {
            throw new PaymentConflictException($"Order {orderId} cannot be paid in its current state ({order.Status}).");
        }

        NormalizedCard? normalizedCard = null;
        string? vaultId = null;

        if (paymentMethodId.HasValue)
        {
            var savedCard = await _db.PaymentMethods
                .FirstOrDefaultAsync(m => m.Id == paymentMethodId.Value && m.OwnerId == buyerId, cancellationToken);
            if (savedCard is null || string.IsNullOrWhiteSpace(savedCard.CardId))
            {
                throw new PaymentNotFoundException($"Saved payment method {paymentMethodId.Value} was not found.");
            }
            vaultId = savedCard.CardId;
        }
        else
        {
            if (card is null)
            {
                throw new PaymentValidationException("Provide card details or a saved paymentMethodId.");
            }
            normalizedCard = CardInputValidator.NormalizeAndValidate(card);
        }

        var currency = string.IsNullOrWhiteSpace(payment.Currency) ? RequireCurrency() : payment.Currency;
        var amount = NormalizeAmount(order.Total());
        if (amount <= 0m)
        {
            throw new PaymentValidationException("Order total must be positive before payment.");
        }

        if (string.IsNullOrWhiteSpace(payment.PayPalOrderId))
        {
            if (string.IsNullOrWhiteSpace(payment.InvoiceId) || string.IsNullOrWhiteSpace(payment.CustomId))
            {
                var suffix = Guid.NewGuid().ToString("N").Substring(0, 10);
                payment.SetPayPalMetadata($"ESHOP-{order.Id}-{suffix}", $"ESHOP-ORDER-{order.Id}-{suffix}");
                await _db.SaveChangesAsync(cancellationToken);
            }

            var createRequest = new PayPalCreateOrderRequest
            {
                Intent = "AUTHORIZE",
                PurchaseUnits = new List<PayPalPurchaseUnitRequest>
                {
                    new()
                    {
                        ReferenceId = "default",
                        Amount = new PayPalMoney { CurrencyCode = currency, Value = FormatAmount(amount) },
                        Description = $"eShop order {order.Id}",
                        CustomId = payment.CustomId,
                        InvoiceId = payment.InvoiceId
                    }
                }
            };

            var created = await _payPal.CreateOrderAsync(createRequest, $"create-order-{payment.InvoiceId}", cancellationToken);
            if (string.IsNullOrWhiteSpace(created.Id))
            {
                throw new PayPalApiException(500, "INVALID_RESPONSE", "PayPal did not return an order id.");
            }

            payment.SetPayPalOrder(created.Id!);
            await _db.SaveChangesAsync(cancellationToken);
        }

        var cardRequest = vaultId is not null
            ? new PayPalCardRequest { VaultId = vaultId }
            : new PayPalCardRequest
            {
                Name = normalizedCard!.Name,
                Number = normalizedCard.Number,
                Expiry = normalizedCard.Expiry,
                SecurityCode = normalizedCard.SecurityCode,
                BillingAddress = normalizedCard.BillingAddress
            };

        var authorizeRequest = new PayPalAuthorizeOrderRequest
        {
            PaymentSource = new PayPalPaymentSourceRequest { Card = cardRequest }
        };

        var authorized = await _payPal.AuthorizeOrderAsync(payment.PayPalOrderId!, authorizeRequest, $"authorize-order-{payment.PayPalOrderId}", cancellationToken);

        if (string.Equals(authorized.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
            (authorized.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            throw new PaymentConflictException("PayPal requires shopper browser approval for this card payment. Browser approval is not supported by this API.");
        }

        var authorization = authorized.PurchaseUnits?
            .SelectMany(u => u.Payments?.Authorizations ?? new List<PayPalAuthorization>())
            .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Id));

        if (authorization is null)
        {
            throw new PaymentConflictException($"PayPal did not return an authorization for order {orderId} (PayPal order status: {authorized.Status ?? "unknown"}).");
        }

        if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentConflictException($"PayPal authorization for order {orderId} was not successful (status: {authorization.Status}).");
        }

        var authorizedAmount = ParseMoney(authorization.Amount?.Value, amount);
        var expiresAt = ParseDate(authorization.ExpirationTime);
        payment.MarkAuthorized(authorization.Id!, authorization.Status ?? "CREATED", expiresAt, authorizedAmount);
        order.MarkAuthorized();
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Authorized payment for order {OrderId}: authorization {AuthorizationId} amount {Amount} {Currency} status {Status}",
            order.Id, authorization.Id, authorizedAmount, currency, authorization.Status);
        return new PayOrderResult(order, false);
    }

    public async Task<FulfilOrderResult> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }

        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
        {
            return new FulfilOrderResult(order, true, false);
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            throw new PaymentConflictException($"Order {orderId} was cancelled and cannot be fulfilled.");
        }

        var payment = order.Payment;
        if (payment is null || string.IsNullOrWhiteSpace(payment.AuthorizationId))
        {
            throw new PaymentConflictException($"Order {orderId} has no authorization to capture. Pay for the order before fulfilling it.");
        }

        var currency = string.IsNullOrWhiteSpace(payment.Currency) ? RequireCurrency() : payment.Currency;
        var amount = NormalizeAmount(order.Total());
        var authorizationId = payment.AuthorizationId!;
        var reauthorized = false;

        if (payment.AuthorizationExpiresAt.HasValue && payment.AuthorizationExpiresAt.Value <= DateTimeOffset.UtcNow)
        {
            authorizationId = await ReauthorizeAsync(payment, authorizationId, currency, amount, order.Id, cancellationToken);
            reauthorized = true;
            await _db.SaveChangesAsync(cancellationToken);
        }

        var captureRequest = new PayPalCaptureRequest
        {
            Amount = new PayPalMoney { CurrencyCode = currency, Value = FormatAmount(amount) },
            InvoiceId = payment.InvoiceId,
            FinalCapture = true
        };

        PayPalCaptureResponse captured;
        try
        {
            captured = await _payPal.CaptureAuthorizationAsync(authorizationId, captureRequest, $"capture-order-{order.Id}-{authorizationId}", cancellationToken);
        }
        catch (PayPalApiException ex) when (IsExpiredOrReauthorizationError(ex) && !reauthorized)
        {
            authorizationId = await ReauthorizeAsync(payment, authorizationId, currency, amount, order.Id, cancellationToken);
            reauthorized = true;
            await _db.SaveChangesAsync(cancellationToken);

            try
            {
                captured = await _payPal.CaptureAuthorizationAsync(authorizationId, captureRequest, $"capture-order-{order.Id}-{authorizationId}-retry", cancellationToken);
            }
            catch (PayPalApiException retryEx) when (IsExpiredOrReauthorizationError(retryEx))
            {
                throw BuildActionRequiredException(order.Id, authorizationId, retryEx);
            }
        }

        var details = captured;
        if ((captured.Amount is null || captured.SellerReceivableBreakdown?.PayPalFee is null || captured.SellerReceivableBreakdown?.NetAmount is null) &&
            !string.IsNullOrWhiteSpace(captured.Id))
        {
            try
            {
                var fetched = await _payPal.GetCaptureAsync(captured.Id!, cancellationToken);
                if (fetched is not null && (fetched.SellerReceivableBreakdown is not null || captured.SellerReceivableBreakdown is null))
                {
                    details = fetched;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not fetch full capture details for order {OrderId} capture {CaptureId}", order.Id, captured.Id);
            }
        }

        var captureStatus = details.Status ?? captured.Status ?? "COMPLETED";
        if (captureStatus is "DECLINED" or "FAILED" or "DENIED")
        {
            throw new PaymentConflictException($"PayPal capture for order {orderId} failed with status {captureStatus}.");
        }

        if (string.IsNullOrWhiteSpace(details.Id) && string.IsNullOrWhiteSpace(captured.Id))
        {
            throw new PayPalApiException(500, "INVALID_RESPONSE", "PayPal did not return a capture id.");
        }

        var captureId = details.Id ?? captured.Id!;
        var capturedAmount = ParseMoney(details.Amount?.Value ?? captured.Amount?.Value, amount);
        var payPalFee = ParseMoneyOrNull(details.SellerReceivableBreakdown?.PayPalFee?.Value ?? captured.SellerReceivableBreakdown?.PayPalFee?.Value);
        var netAmount = ParseMoneyOrNull(details.SellerReceivableBreakdown?.NetAmount?.Value ?? captured.SellerReceivableBreakdown?.NetAmount?.Value);

        payment.MarkCaptured(captureId, captureStatus, capturedAmount, payPalFee, netAmount, ParseDate(details.CreateTime) ?? DateTimeOffset.UtcNow);
        order.MarkFulfilled();
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Captured payment for order {OrderId}: capture {CaptureId} amount {Amount} fee {Fee} net {Net} {Currency}",
            order.Id, captureId, capturedAmount, payPalFee, netAmount, currency);
        return new FulfilOrderResult(order, false, reauthorized);
    }

    public async Task<CancelOrderResult> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            return new CancelOrderResult(order, true);
        }

        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded ||
            (order.Payment is not null && !string.IsNullOrWhiteSpace(order.Payment.CaptureId)))
        {
            throw new PaymentConflictException($"Order {orderId} has already been fulfilled or captured and cannot be cancelled.");
        }

        var payment = order.Payment;
        if (payment is not null && !string.IsNullOrWhiteSpace(payment.AuthorizationId) && payment.Status != PaymentStatus.Voided)
        {
            try
            {
                var voided = await _payPal.VoidAuthorizationAsync(payment.AuthorizationId!, $"void-authorization-{payment.AuthorizationId}", cancellationToken);
                payment.MarkVoided(voided?.Status);
                _logger.LogInformation("Voided authorization {AuthorizationId} for order {OrderId}", payment.AuthorizationId, order.Id);
            }
            catch (PayPalApiException ex) when (IsAlreadyVoidedError(ex))
            {
                payment.MarkVoided("VOIDED");
            }
            catch (PayPalApiException ex) when (IsAlreadyCapturedError(ex))
            {
                throw new PaymentConflictException($"Order {orderId} has already been captured and cannot be cancelled. Use the refunds endpoint instead.");
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentConflictException($"PayPal could not release the authorization for order {orderId}: {ex.ErrorName}: {ex.Message}");
            }
        }
        else if (payment is not null)
        {
            payment.MarkVoided();
        }

        order.MarkCancelled();
        await _db.SaveChangesAsync(cancellationToken);
        return new CancelOrderResult(order, false);
    }

    public async Task<RefundOrderResult> RefundOrderAsync(int orderId, string callerId, bool isAdministrator, decimal? requestedAmount, string? idempotencyKey, string? noteToPayer, CancellationToken cancellationToken = default)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || (!isAdministrator && !string.Equals(order.BuyerId, callerId, StringComparison.Ordinal)))
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }

        var payment = order.Payment;
        if (payment is null || string.IsNullOrWhiteSpace(payment.CaptureId))
        {
            throw new PaymentConflictException($"Order {orderId} has not been captured and cannot be refunded.");
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentValidationException("An idempotency key is required for refunds (send idempotencyKey in the body or an Idempotency-Key header).");
        }

        var existing = payment.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existing is not null)
        {
            var (totalExisting, remainingExisting) = CalculateRefundTotals(payment);
            return new RefundOrderResult(order, existing, true, totalExisting, remainingExisting);
        }

        var capturedAmount = payment.CapturedAmount ?? NormalizeAmount(order.Total());
        var (alreadyRefunded, remaining) = CalculateRefundTotals(payment);
        if (remaining <= 0m)
        {
            throw new PaymentConflictException($"Order {orderId} has already been fully refunded.");
        }

        var refundAmount = requestedAmount.HasValue ? NormalizeAmount(requestedAmount.Value) : remaining;
        if (refundAmount <= 0m)
        {
            throw new PaymentValidationException("Refund amount must be positive.");
        }
        if (refundAmount > remaining)
        {
            throw new PaymentValidationException($"Refund amount {FormatAmount(refundAmount)} exceeds the remaining refundable amount {FormatAmount(remaining)}.");
        }

        var currency = string.IsNullOrWhiteSpace(payment.Currency) ? RequireCurrency() : payment.Currency;
        var keyHash = HashKey(idempotencyKey);
        var refundRequest = new PayPalRefundRequest
        {
            Amount = new PayPalMoney { CurrencyCode = currency, Value = FormatAmount(refundAmount) },
            InvoiceId = payment.InvoiceId,
            CustomId = $"ESHOP-REFUND-{order.Id}-{keyHash.Substring(0, 16)}",
            NoteToPayer = string.IsNullOrWhiteSpace(noteToPayer) ? null : noteToPayer.Trim()
        };

        var refundResponse = await _payPal.RefundCaptureAsync(payment.CaptureId!, refundRequest, $"refund-capture-{payment.CaptureId}-{keyHash}", cancellationToken);
        if (string.IsNullOrWhiteSpace(refundResponse.Id))
        {
            throw new PayPalApiException(500, "INVALID_RESPONSE", "PayPal did not return a refund id.");
        }

        var actualRefundAmount = ParseMoney(refundResponse.Amount?.Value, refundAmount);
        var refundStatus = string.IsNullOrWhiteSpace(refundResponse.Status) ? "COMPLETED" : refundResponse.Status!;
        var refundFee = ParseMoneyOrNull(refundResponse.SellerPayableBreakdown?.PayPalFee?.Value);

        var refund = new PaymentRefund(payment.Id, refundResponse.Id!, idempotencyKey, actualRefundAmount, currency, refundStatus, refundFee, ParseDate(refundResponse.CreateTime) ?? DateTimeOffset.UtcNow);
        payment.AddRefund(refund);
        _db.PaymentRefunds.Add(refund);

        var totalRefunded = NormalizeAmount(alreadyRefunded + actualRefundAmount);
        var fullyRefunded = totalRefunded >= capturedAmount;
        payment.MarkRefunded(fullyRefunded);
        order.MarkRefundStatus(fullyRefunded);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Refunded order {OrderId}: refund {RefundId} amount {Amount} {Currency} status {Status}, total refunded {TotalRefunded}",
            order.Id, refund.PayPalRefundId, refund.Amount, currency, refund.Status, totalRefunded);
        return new RefundOrderResult(order, refund, false, totalRefunded, NormalizeAmount(capturedAmount - totalRefunded));
    }

    public async Task<IReadOnlyList<Order>> GetOrdersForBuyerAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        return await _db.Orders
            .Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems)
            .Include(o => o.Payment).ThenInclude(p => p!.Refunds)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Order>> GetAllOrdersAsync(CancellationToken cancellationToken = default)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
            .Include(o => o.Payment).ThenInclude(p => p!.Refunds)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken);
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
            .Include(o => o.Payment).ThenInclude(p => p!.Refunds)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<string> ReauthorizeAsync(OrderPayment payment, string authorizationId, string currency, decimal amount, int orderId, CancellationToken cancellationToken)
    {
        PayPalAuthorization response;
        try
        {
            response = await _payPal.ReauthorizeAsync(
                authorizationId,
                new PayPalReauthorizeRequest { Amount = new PayPalMoney { CurrencyCode = currency, Value = FormatAmount(amount) } },
                $"reauthorize-order-{orderId}-{authorizationId}",
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw BuildActionRequiredException(orderId, authorizationId, ex);
        }
        catch (Exception ex)
        {
            throw new PaymentOperatorActionRequiredException(
                $"Authorization {authorizationId} for order {orderId} has expired and PayPal renewal failed: {ex.Message}. Action required: cancel order {orderId} and ask the shopper to pay again with a new authorization.", ex);
        }

        var newAuthorizationId = string.IsNullOrWhiteSpace(response.Id) ? authorizationId : response.Id!;
        var status = string.IsNullOrWhiteSpace(response.Status) ? "CREATED" : response.Status!;
        if (status is "DENIED" or "VOIDED")
        {
            throw new PaymentOperatorActionRequiredException(
                $"Authorization {authorizationId} for order {orderId} could not be renewed (PayPal returned status {status}). Action required: cancel order {orderId} and ask the shopper to pay again with a new authorization.");
        }

        var expiresAt = ParseDate(response.ExpirationTime);
        var reauthorizedAmount = ParseMoney(response.Amount?.Value, amount);
        payment.UpdateAuthorization(newAuthorizationId, status, expiresAt, reauthorizedAmount);
        _logger.LogInformation("Reauthorized payment for order {OrderId}: authorization {AuthorizationId} status {Status}", orderId, newAuthorizationId, status);
        return newAuthorizationId;
    }

    private static PaymentOperatorActionRequiredException BuildActionRequiredException(int orderId, string authorizationId, PayPalApiException ex)
    {
        return new PaymentOperatorActionRequiredException(
            $"Authorization {authorizationId} for order {orderId} has expired and can no longer be renewed ({ex.ErrorName}: {ex.Message}). Action required: cancel order {orderId} and ask the shopper to place and pay for a new order so a new authorization is created.", ex);
    }

    private static bool IsExpiredOrReauthorizationError(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message} {string.Join(" ", ex.Issues)}".ToUpperInvariant();
        return text.Contains("EXPIRED") ||
               text.Contains("REAUTHORIZ") ||
               text.Contains("MAXIMUM_NUMBER_OF_REAUTHORIZATIONS") ||
               text.Contains("CANNOT_REAUTHORIZE");
    }

    private static bool IsAlreadyVoidedError(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message} {string.Join(" ", ex.Issues)}".ToUpperInvariant();
        return text.Contains("ALREADY_VOIDED") || text.Contains("AUTHORIZATION_VOIDED") || text.Contains("ALREADY_VOID");
    }

    private static bool IsAlreadyCapturedError(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message} {string.Join(" ", ex.Issues)}".ToUpperInvariant();
        return text.Contains("ALREADY_CAPTURED") || text.Contains("AUTHORIZATION_CAPTURED") || text.Contains("FULLY_CAPTURED");
    }

    private (decimal TotalRefunded, decimal Remaining) CalculateRefundTotals(OrderPayment payment)
    {
        var captured = payment.CapturedAmount ?? 0m;
        var refunded = payment.Refunds
            .Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            .Sum(r => r.Amount);
        refunded = NormalizeAmount(refunded);
        return (refunded, NormalizeAmount(captured - refunded));
    }

    private string RequireCurrency()
    {
        if (string.IsNullOrWhiteSpace(_options.Currency))
        {
            throw new InvalidOperationException("PayPal:Currency is not configured.");
        }
        return _options.Currency.Trim().ToUpperInvariant();
    }

    private static decimal NormalizeAmount(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static string FormatAmount(decimal value) => NormalizeAmount(value).ToString("0.00", CultureInfo.InvariantCulture);

    private static decimal ParseMoney(string? value, decimal fallback)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return NormalizeAmount(parsed);
        }
        return NormalizeAmount(fallback);
    }

    private static decimal? ParseMoneyOrNull(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return NormalizeAmount(parsed);
        }
        return null;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private static string HashKey(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
