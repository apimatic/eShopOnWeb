using System;
using System.Collections.Concurrent;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();
    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "JPY", "TWD", "HUF", "KRW"
    };

    private readonly CatalogContext _context;
    private readonly PayPalClient _paypal;
    private readonly IOptions<PayPalOptions> _options;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext context,
        PayPalClient paypal,
        IOptions<PayPalOptions> options,
        IUriComposer uriComposer,
        ILogger<PaymentService> logger)
    {
        _context = context;
        _paypal = paypal;
        _options = options;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    public async Task<Order> CreateOrderAsync(string buyerId,
        IReadOnlyList<CreateOrderItem> items,
        Address? shippingAddress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new ValidationException("A signed-in shopper is required to place an order.");
        }
        if (items is null || items.Count == 0)
        {
            throw new ValidationException("At least one catalog item is required.");
        }
        if (items.Any(i => i.CatalogItemId <= 0 || i.Quantity <= 0))
        {
            throw new ValidationException("Each order item must have a positive catalogItemId and quantity.");
        }

        var quantities = items
            .GroupBy(i => i.CatalogItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var catalogItemIds = quantities.Keys.ToList();
        var catalogItems = await _context.CatalogItems
            .Where(ci => catalogItemIds.Contains(ci.Id))
            .ToListAsync(cancellationToken);

        var missingId = catalogItemIds.FirstOrDefault(id => catalogItems.All(ci => ci.Id != id));
        if (missingId != 0)
        {
            throw new ValidationException($"Catalog item {missingId} was not found.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var catalogItem in catalogItems)
        {
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : _uriComposer.ComposePicUri(catalogItem.PictureUri);
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, quantities[catalogItem.Id]));
        }

        var address = shippingAddress ?? new Address("Unknown", "Unknown", "Unknown", "US", "00000");
        var order = new Order(buyerId, address, orderItems);
        order.SetPaymentCurrency(GetCurrency());
        order.EnsurePaymentReference();

        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);
        return order;
    }

    public async Task<Order> PayOrderAsync(string buyerId,
        int orderId,
        PayOrderCommand command,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new ValidationException("A signed-in shopper is required to pay for an order.");
        }

        return await WithOrderLockAsync(orderId, async () =>
        {
            var order = await GetOrderWithItemsAsync(orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new NotFoundException($"Order {orderId} was not found.");
            }

            if (order.PaymentStatus is OrderPaymentStatus.Authorized
                or OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded)
            {
                return order;
            }

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled
                || order.PaymentStatus is OrderPaymentStatus.Voided or OrderPaymentStatus.Cancelled)
            {
                throw new ConflictException($"Order {orderId} has been cancelled and cannot be paid.");
            }

            if (command.PaymentMethodId.HasValue && command.Card is not null)
            {
                throw new ValidationException("Specify either card details or a saved payment method, not both.");
            }
            if (!command.PaymentMethodId.HasValue && command.Card is null)
            {
                throw new ValidationException("Card details or a saved paymentMethodId are required.");
            }

            int? paymentMethodId = null;
            PayPalOrderPaymentSource paymentSource;
            if (command.PaymentMethodId.HasValue)
            {
                var saved = await _context.PaymentMethods
                    .FirstOrDefaultAsync(pm => pm.Id == command.PaymentMethodId.Value && pm.OwnerId == buyerId, cancellationToken);
                if (saved is null)
                {
                    throw new NotFoundException($"Payment method {command.PaymentMethodId.Value} was not found.");
                }

                paymentMethodId = saved.Id;
                paymentSource = new PayPalOrderPaymentSource
                {
                    Card = new PayPalCardRequest
                    {
                        VaultId = saved.ProviderTokenId,
                        StoredCredential = new PayPalStoredCredential
                        {
                            PaymentInitiator = "CUSTOMER",
                            PaymentType = "ONE_TIME",
                            Usage = "SUBSEQUENT"
                        }
                    }
                };
            }
            else
            {
                var card = NormalizeCard(command.Card!);
                paymentSource = new PayPalOrderPaymentSource
                {
                    Card = new PayPalCardRequest
                    {
                        Name = card.Name,
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = card.BillingAddress
                    }
                };
            }

            var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency;
            order.SetPaymentCurrency(currency);
            order.EnsurePaymentReference();
            await _context.SaveChangesAsync(cancellationToken);

            var amount = RoundMoney(order.Total(), currency);
            if (amount <= 0m)
            {
                throw new ValidationException("Order total must be greater than zero.");
            }

            try
            {
                await EnsurePayPalOrderAsync(order, amount, currency, paymentMethodId, cancellationToken);
                if (order.PaymentStatus == OrderPaymentStatus.Authorized)
                {
                    return order;
                }

                var authorizeRequestId = $"eshop-order-{order.Id}-auth-{order.PaymentReference}-{order.PayPalOrderId}";
                var authorizeResponse = await _paypal.AuthorizeOrderAsync(order.PayPalOrderId!, paymentSource, authorizeRequestId, cancellationToken);

                if (string.Equals(authorizeResponse.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase)
                    || (authorizeResponse.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false))
                {
                    throw new PaymentProviderException(
                        "PayPal requires payer action (browser approval) for this card payment. Interactive approval is not supported by this flow.",
                        422,
                        "PAYER_ACTION_REQUIRED");
                }

                var authorization = authorizeResponse.PurchaseUnits?
                    .SelectMany(pu => pu.Payments?.Authorizations ?? new List<PayPalAuthorizationResponse>())
                    .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Id));
                if (authorization is null)
                {
                    throw new PaymentProviderException(
                        $"PayPal did not return an authorization for order {order.Id}.",
                        502,
                        authorizeResponse.Status);
                }

                var authorizationStatus = authorization.Status ?? "CREATED";
                if (authorizationStatus is "DENIED" or "VOIDED" or "FAILED")
                {
                    throw new PaymentProviderException(
                        $"PayPal did not authorize the payment (status {authorizationStatus}).",
                        422,
                        authorizationStatus);
                }

                order.MarkAuthorized(authorizeResponse.Id,
                    authorization.Id,
                    authorizationStatus,
                    authorization.CreateTime ?? DateTimeOffset.UtcNow,
                    authorization.ExpirationTime,
                    paymentMethodId);
                await _context.SaveChangesAsync(cancellationToken);
                return order;
            }
            catch (PaymentProviderException ex)
            {
                order.RecordPaymentFailure(ex.Message);
                await _context.SaveChangesAsync(cancellationToken);
                throw;
            }
        }, cancellationToken);
    }

    public async Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        return await WithOrderLockAsync(orderId, async () =>
        {
            var order = await GetOrderWithItemsAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new NotFoundException($"Order {orderId} was not found.");
            }

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled && !string.IsNullOrWhiteSpace(order.CaptureId))
            {
                return order;
            }

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled
                || order.PaymentStatus is OrderPaymentStatus.Voided or OrderPaymentStatus.Cancelled)
            {
                throw new ConflictException($"Order {orderId} has been cancelled and cannot be fulfilled.");
            }

            if (string.IsNullOrWhiteSpace(order.AuthorizationId) || order.PaymentStatus != OrderPaymentStatus.Authorized)
            {
                throw new ConflictException($"Order {orderId} must be authorized before it can be fulfilled.");
            }

            var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency;
            var amount = RoundMoney(order.Total(), currency);
            if (amount <= 0m)
            {
                throw new ValidationException("Order total must be greater than zero.");
            }

            var authorization = await _paypal.GetAuthorizationAsync(order.AuthorizationId, cancellationToken);
            var authorizationStatus = authorization.Status ?? order.AuthorizationStatus ?? "CREATED";

            if (string.Equals(authorizationStatus, "CAPTURED", StringComparison.OrdinalIgnoreCase))
            {
                var captured = await TryRecoverCaptureFromOrderAsync(order, cancellationToken);
                if (captured is not null)
                {
                    return await ApplyCaptureAsync(order, captured, cancellationToken);
                }
                throw new ConflictException(
                    $"PayPal reports authorization {order.AuthorizationId} is already captured, but capture details could not be retrieved. Reconcile order {orderId} manually.");
            }

            if (authorizationStatus is "VOIDED" or "DENIED")
            {
                order.UpdateAuthorizationStatus(authorizationStatus);
                await _context.SaveChangesAsync(cancellationToken);
                throw new ConflictException(
                    $"PayPal authorization {order.AuthorizationId} is {authorizationStatus} and can no longer be captured. Cancel order {orderId} and request a new payment from the shopper.");
            }

            order.UpdateAuthorizationStatus(authorizationStatus);
            if (authorization.ExpirationTime.HasValue)
            {
                order.UpdateAuthorization(order.AuthorizationId!, authorizationStatus, authorization.CreateTime, authorization.ExpirationTime);
            }
            await _context.SaveChangesAsync(cancellationToken);

            var now = DateTimeOffset.UtcNow;
            var expires = authorization.ExpirationTime ?? order.AuthorizationExpiresAt;
            var createdAt = authorization.CreateTime ?? order.AuthorizedAt;
            var pastExpiry = expires.HasValue && now >= expires.Value;
            var pastHonorPeriod = createdAt.HasValue && now >= createdAt.Value.AddDays(3);
            var triedReauthorize = false;

            if (pastExpiry || pastHonorPeriod)
            {
                triedReauthorize = true;
                try
                {
                    await ReauthorizeAsync(order, amount, currency, cancellationToken);
                }
                catch (PaymentProviderException ex) when (!pastExpiry)
                {
                    _logger.LogWarning(ex,
                        "PayPal reauthorization was not available for order {OrderId}; attempting capture on the existing authorization.",
                        order.Id);
                }
                catch (PaymentProviderException ex)
                {
                    throw new ConflictException(
                        $"PayPal authorization {order.AuthorizationId} for order {orderId} has expired and could not be renewed: {ex.Message}. Cancel the order and request a new payment from the shopper.");
                }
            }

            var currentAuthorizationId = order.AuthorizationId!;
            var capture = await CaptureWithRecoveryAsync(order, currentAuthorizationId, amount, currency, triedReauthorize, cancellationToken);

            if (capture.Status is "DECLINED" or "FAILED")
            {
                throw new PaymentProviderException(
                    $"PayPal capture for order {orderId} ended with status {capture.Status}.",
                    422,
                    capture.Status);
            }

            return await ApplyCaptureAsync(order, capture, cancellationToken);
        }, cancellationToken);
    }

    public async Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        return await WithOrderLockAsync(orderId, async () =>
        {
            var order = await GetOrderWithItemsAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new NotFoundException($"Order {orderId} was not found.");
            }

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled)
            {
                return order;
            }

            if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled
                || !string.IsNullOrWhiteSpace(order.CaptureId)
                || order.PaymentStatus is OrderPaymentStatus.Captured
                    or OrderPaymentStatus.PartiallyRefunded
                    or OrderPaymentStatus.Refunded)
            {
                throw new ConflictException($"Order {orderId} has already been fulfilled or captured; use a refund instead of cancelling.");
            }

            var now = DateTimeOffset.UtcNow;
            var hadAuthorization = !string.IsNullOrWhiteSpace(order.AuthorizationId)
                && order.PaymentStatus == OrderPaymentStatus.Authorized;

            if (hadAuthorization)
            {
                var requestId = $"eshop-order-{order.Id}-void-{order.PaymentReference}";
                try
                {
                    var voidResponse = await _paypal.VoidAuthorizationAsync(order.AuthorizationId!, requestId, cancellationToken);
                    if (voidResponse is not null && !string.IsNullOrWhiteSpace(voidResponse.Status))
                    {
                        order.UpdateAuthorizationStatus(voidResponse.Status);
                    }
                    else
                    {
                        order.UpdateAuthorizationStatus("VOIDED");
                    }
                }
                catch (PaymentProviderException ex) when (IsAlreadyVoidedError(ex))
                {
                    order.UpdateAuthorizationStatus("VOIDED");
                }
                catch (PaymentProviderException ex)
                {
                    try
                    {
                        var current = await _paypal.GetAuthorizationAsync(order.AuthorizationId!, cancellationToken);
                        if (string.Equals(current.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                        {
                            order.UpdateAuthorizationStatus("VOIDED");
                        }
                        else if (string.Equals(current.Status, "CAPTURED", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new ConflictException($"Order {orderId} has already been captured by PayPal; use a refund instead of cancelling.");
                        }
                        else
                        {
                            throw new ConflictException(
                                $"PayPal authorization {order.AuthorizationId} could not be voided: {ex.Message}");
                        }
                    }
                    catch (PaymentProviderException)
                    {
                        throw new ConflictException(
                            $"PayPal authorization {order.AuthorizationId} could not be voided: {ex.Message}");
                    }
                }

                order.MarkCancelled(now, hadAuthorization: true);
            }
            else
            {
                order.MarkCancelled(now, hadAuthorization: false);
            }

            await _context.SaveChangesAsync(cancellationToken);
            return order;
        }, cancellationToken);
    }

    public async Task<RefundOutcome> RefundOrderAsync(string actorId,
        bool isAdmin,
        int orderId,
        decimal? amount,
        string idempotencyKey,
        string? note,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ValidationException("An idempotency key is required for refunds.");
        }
        var key = idempotencyKey.Trim();
        if (key.Length > 255)
        {
            throw new ValidationException("Idempotency key must be 255 characters or fewer.");
        }

        return await WithOrderLockAsync(orderId, async () =>
        {
            var order = await GetOrderWithItemsAsync(orderId, cancellationToken);
            if (order is null || (!isAdmin && !string.Equals(order.BuyerId, actorId, StringComparison.Ordinal)))
            {
                throw new NotFoundException($"Order {orderId} was not found.");
            }

            var existingRefund = await _context.PaymentRefunds
                .FirstOrDefaultAsync(r => r.OrderId == order.Id && r.IdempotencyKey == key, cancellationToken);
            if (existingRefund is not null)
            {
                return new RefundOutcome(existingRefund, order);
            }

            if (string.IsNullOrWhiteSpace(order.CaptureId)
                || order.PaymentStatus is not (OrderPaymentStatus.Captured
                    or OrderPaymentStatus.PartiallyRefunded
                    or OrderPaymentStatus.Refunded))
            {
                throw new ConflictException($"Order {orderId} has no captured payment to refund.");
            }

            var captured = order.CapturedAmount ?? 0m;
            var remaining = captured - order.RefundedAmount;
            if (remaining <= 0m)
            {
                throw new ConflictException($"Order {orderId} has already been fully refunded; remaining refundable amount is 0.");
            }

            var currency = !string.IsNullOrWhiteSpace(order.CaptureCurrency)
                ? order.CaptureCurrency
                : (!string.IsNullOrWhiteSpace(order.Currency) ? order.Currency : GetCurrency());
            var requestedAmount = RoundMoney(amount ?? remaining, currency);
            if (requestedAmount <= 0m)
            {
                throw new ValidationException("Refund amount must be greater than zero.");
            }
            if (requestedAmount > remaining)
            {
                throw new ValidationException(
                    $"Refund amount {requestedAmount.ToString(CultureInfo.InvariantCulture)} exceeds remaining refundable amount {remaining.ToString(CultureInfo.InvariantCulture)}.");
            }
            if (!string.IsNullOrWhiteSpace(note) && note.Length > 255)
            {
                throw new ValidationException("Refund note must be 255 characters or fewer.");
            }

            var requestId = BuildRefundRequestId(order.Id, order.PaymentReference, key);
            var refundRequest = new PayPalRefundRequest
            {
                Amount = BuildMoney(currency, requestedAmount),
                CustomId = order.PaymentReference,
                InvoiceId = order.PaymentReference,
                NoteToPayer = string.IsNullOrWhiteSpace(note) ? null : note
            };

            var refundResponse = await _paypal.RefundCaptureAsync(order.CaptureId!, refundRequest, requestId, cancellationToken);
            if (refundResponse.Status is "FAILED" or "CANCELLED")
            {
                throw new PaymentProviderException(
                    $"PayPal refund for order {orderId} ended with status {refundResponse.Status}.",
                    422,
                    refundResponse.Status);
            }

            var refundAmount = ParseMoney(refundResponse.Amount?.Value) ?? requestedAmount;
            var refundCurrency = refundResponse.Amount?.CurrencyCode ?? currency;
            var totalRefunded = ParseMoney(refundResponse.SellerPayableBreakdown?.TotalRefundedAmount?.Value)
                ?? (order.RefundedAmount + refundAmount);
            if (totalRefunded > captured)
            {
                totalRefunded = captured;
            }

            var refund = new PaymentRefund(order.Id,
                key,
                refundResponse.Id,
                refundAmount,
                refundCurrency,
                refundResponse.Status ?? "COMPLETED",
                DateTimeOffset.UtcNow,
                string.IsNullOrWhiteSpace(note) ? null : note);

            _context.PaymentRefunds.Add(refund);
            order.RecordRefund(refundAmount, totalRefunded, null);
            await _context.SaveChangesAsync(cancellationToken);

            return new RefundOutcome(refund, order);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<Order>> GetOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new ValidationException("A signed-in shopper is required.");
        }

        return await _context.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var start = from.ToUniversalTime();
        var end = to.ToUniversalTime();
        if (end < start)
        {
            throw new ValidationException("The reconciliation 'to' date-time must be on or after 'from'.");
        }
        if (end == start)
        {
            end = start.AddSeconds(1);
        }

        var transactions = await FetchAllPayPalTransactionsAsync(start, end, cancellationToken);
        var orders = await _context.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .ToListAsync(cancellationToken);
        var refunds = await _context.PaymentRefunds.ToListAsync(cancellationToken);
        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());

        var identifierToOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            AddIdentifier(identifierToOrder, order.PayPalOrderId, order.Id);
            AddIdentifier(identifierToOrder, order.AuthorizationId, order.Id);
            AddIdentifier(identifierToOrder, order.CaptureId, order.Id);
            AddIdentifier(identifierToOrder, order.PaymentReference, order.Id);
            if (refundsByOrder.TryGetValue(order.Id, out var orderRefunds))
            {
                foreach (var refund in orderRefunds)
                {
                    AddIdentifier(identifierToOrder, refund.PayPalRefundId, order.Id);
                }
            }
        }

        var report = new ReconciliationReport { From = from, To = to };
        var matchedByOrder = new Dictionary<int, List<ReconciliationPayPalTransaction>>();
        var matchedTransactionCount = 0;

        foreach (var info in transactions)
        {
            var transaction = MapTransaction(info);
            var matchedOrderId = FindMatchingOrder(info, identifierToOrder);
            if (matchedOrderId.HasValue)
            {
                transaction.MatchedOrderId = matchedOrderId.Value;
                if (!matchedByOrder.TryGetValue(matchedOrderId.Value, out var list))
                {
                    list = new List<ReconciliationPayPalTransaction>();
                    matchedByOrder[matchedOrderId.Value] = list;
                }
                list.Add(transaction);
                matchedTransactionCount++;
            }
            else
            {
                report.UnmatchedPayPalTransactions.Add(transaction);
            }

            report.PayPalTransactions.Add(transaction);
        }

        foreach (var pair in matchedByOrder)
        {
            var order = orders.First(o => o.Id == pair.Key);
            report.Matched.Add(new ReconciliationMatchedRecord
            {
                OrderId = order.Id,
                PaymentState = order.PaymentStatus.ToString(),
                FulfilmentStatus = order.FulfilmentStatus.ToString(),
                AuthorizationId = order.AuthorizationId,
                CaptureId = order.CaptureId,
                PayPalOrderId = order.PayPalOrderId,
                PaymentReference = order.PaymentReference,
                Transactions = pair.Value
            });
        }

        foreach (var order in orders)
        {
            if (matchedByOrder.ContainsKey(order.Id))
            {
                continue;
            }
            if (order.PaymentStatus is not (OrderPaymentStatus.Authorized
                or OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded))
            {
                continue;
            }

            refundsByOrder.TryGetValue(order.Id, out var orderRefunds);
            if (!HasActivityInRange(order, orderRefunds, start, end))
            {
                continue;
            }

            report.UnmatchedOrders.Add(new ReconciliationOrderRecord
            {
                OrderId = order.Id,
                PaymentState = order.PaymentStatus.ToString(),
                FulfilmentStatus = order.FulfilmentStatus.ToString(),
                Total = order.Total(),
                Currency = string.IsNullOrWhiteSpace(order.Currency) ? GetCurrency() : order.Currency,
                PaymentReference = order.PaymentReference,
                AuthorizationId = order.AuthorizationId,
                CaptureId = order.CaptureId,
                OrderDate = order.OrderDate,
                FulfilledAt = order.FulfilledAt,
                RefundedAmount = order.RefundedAmount
            });
        }

        report.Summary = new ReconciliationSummary
        {
            PayPalTransactionCount = report.PayPalTransactions.Count,
            MatchedTransactionCount = matchedTransactionCount,
            UnmatchedPayPalTransactionCount = report.UnmatchedPayPalTransactions.Count,
            MatchedOrderCount = report.Matched.Count,
            UnmatchedOrderCount = report.UnmatchedOrders.Count
        };

        return report;
    }

    public async Task<PaymentMethod> SavePaymentMethodAsync(string ownerId,
        CardDetails card,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new ValidationException("A signed-in shopper is required to save a card.");
        }

        var normalized = NormalizeCard(card);
        var requestId = BuildVaultRequestId();
        var request = new PayPalVaultPaymentTokenRequest
        {
            Customer = new PayPalCustomerRequest
            {
                MerchantCustomerId = BuildMerchantCustomerId(ownerId)
            },
            PaymentSource = new PayPalVaultPaymentSource
            {
                Card = new PayPalVaultCardRequest
                {
                    Name = normalized.Name,
                    Number = normalized.Number,
                    Expiry = normalized.Expiry,
                    SecurityCode = normalized.SecurityCode,
                    BillingAddress = normalized.BillingAddress
                }
            }
        };

        var response = await _paypal.CreateVaultPaymentTokenAsync(request, requestId, cancellationToken);
        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentProviderException("PayPal did not return a payment token id.", 502);
        }

        var existing = await _context.PaymentMethods
            .FirstOrDefaultAsync(pm => pm.OwnerId == ownerId && pm.ProviderTokenId == response.Id, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var responseCard = response.PaymentSource?.Card;
        var (expiryMonth, expiryYear) = ParseYearMonth(responseCard?.Expiry ?? normalized.Expiry);
        var paymentMethod = new PaymentMethod(ownerId,
            response.Id,
            responseCard?.Brand,
            responseCard?.LastDigits,
            responseCard?.Name ?? normalized.Name,
            expiryMonth,
            expiryYear);

        _context.PaymentMethods.Add(paymentMethod);
        await _context.SaveChangesAsync(cancellationToken);
        return paymentMethod;
    }

    public async Task<IReadOnlyList<PaymentMethod>> ListPaymentMethodsAsync(string ownerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new ValidationException("A signed-in shopper is required.");
        }

        return await _context.PaymentMethods
            .Where(pm => pm.OwnerId == ownerId)
            .OrderByDescending(pm => pm.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task DeletePaymentMethodAsync(string ownerId,
        int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new ValidationException("A signed-in shopper is required.");
        }

        var paymentMethod = await _context.PaymentMethods
            .FirstOrDefaultAsync(pm => pm.Id == paymentMethodId && pm.OwnerId == ownerId, cancellationToken);
        if (paymentMethod is null)
        {
            throw new NotFoundException($"Payment method {paymentMethodId} was not found.");
        }

        try
        {
            await _paypal.DeleteVaultPaymentTokenAsync(paymentMethod.ProviderTokenId, cancellationToken);
        }
        catch (PaymentProviderException ex) when (ex.StatusCode == 404)
        {
            _logger.LogInformation("PayPal vault token for payment method {PaymentMethodId} was already absent.", paymentMethodId);
        }

        _context.PaymentMethods.Remove(paymentMethod);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task<Order?> GetOrderWithItemsAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task EnsurePayPalOrderAsync(Order order,
        decimal amount,
        string currency,
        int? paymentMethodId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            PayPalOrderResponse? existing = null;
            try
            {
                existing = await _paypal.GetOrderAsync(order.PayPalOrderId!, cancellationToken);
            }
            catch (PaymentProviderException ex) when (ex.StatusCode == 404)
            {
                existing = null;
            }

            if (existing is not null)
            {
                var authorization = existing.PurchaseUnits?
                    .SelectMany(pu => pu.Payments?.Authorizations ?? new List<PayPalAuthorizationResponse>())
                    .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Id));
                if (authorization is not null)
                {
                    order.MarkAuthorized(existing.Id,
                        authorization.Id,
                        authorization.Status ?? "CREATED",
                        authorization.CreateTime ?? DateTimeOffset.UtcNow,
                        authorization.ExpirationTime,
                        paymentMethodId);
                    await _context.SaveChangesAsync(cancellationToken);
                    return;
                }

                if (string.Equals(existing.Status, "CREATED", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(existing.Status, "APPROVED", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            var retryRequestId = $"eshop-order-{order.Id}-create-{order.PaymentReference}-{Guid.NewGuid():N}";
            await CreatePayPalOrderAsync(order, amount, currency, retryRequestId, cancellationToken);
            return;
        }

        var requestId = $"eshop-order-{order.Id}-create-{order.PaymentReference}";
        await CreatePayPalOrderAsync(order, amount, currency, requestId, cancellationToken);
    }

    private async Task CreatePayPalOrderAsync(Order order,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        var request = new PayPalOrderRequest
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new List<PayPalPurchaseUnitRequest>
            {
                new()
                {
                    ReferenceId = "default",
                    Amount = BuildMoney(currency, amount),
                    Description = $"eShopOnWeb order {order.Id}",
                    CustomId = order.PaymentReference,
                    InvoiceId = order.PaymentReference
                }
            }
        };

        var response = await _paypal.CreateOrderAsync(request, requestId, cancellationToken);
        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentProviderException("PayPal did not return an order id.", 502);
        }

        order.RecordPayPalOrder(response.Id);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task ReauthorizeAsync(Order order,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        var requestId = $"eshop-order-{order.Id}-reauthorize-{order.PaymentReference}";
        var response = await _paypal.ReauthorizeAsync(order.AuthorizationId!,
            new PayPalReauthorizeRequest { Amount = BuildMoney(currency, amount) },
            requestId,
            cancellationToken);

        var newAuthorizationId = string.IsNullOrWhiteSpace(response.Id) ? order.AuthorizationId! : response.Id;
        order.UpdateAuthorization(newAuthorizationId,
            response.Status ?? "CREATED",
            response.CreateTime ?? DateTimeOffset.UtcNow,
            response.ExpirationTime);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task<PayPalCaptureResponse> CaptureWithRecoveryAsync(Order order,
        string authorizationId,
        decimal amount,
        string currency,
        bool alreadyTriedReauthorize,
        CancellationToken cancellationToken)
    {
        var requestId = $"eshop-order-{order.Id}-capture-{order.PaymentReference}";
        try
        {
            return await _paypal.CaptureAuthorizationAsync(authorizationId,
                new PayPalCaptureRequest
                {
                    Amount = BuildMoney(currency, amount),
                    FinalCapture = true,
                    InvoiceId = order.PaymentReference
                },
                requestId,
                cancellationToken);
        }
        catch (PaymentProviderException ex) when (IsAuthorizationStaleError(ex) && !alreadyTriedReauthorize)
        {
            try
            {
                await ReauthorizeAsync(order, amount, currency, cancellationToken);
            }
            catch (PaymentProviderException rex)
            {
                throw new ConflictException(
                    $"PayPal authorization {authorizationId} for order {order.Id} is stale and could not be renewed: {rex.Message}. Cancel the order and request a new payment from the shopper.");
            }

            return await _paypal.CaptureAuthorizationAsync(order.AuthorizationId!,
                new PayPalCaptureRequest
                {
                    Amount = BuildMoney(currency, amount),
                    FinalCapture = true,
                    InvoiceId = order.PaymentReference
                },
                requestId + "-renewed",
                cancellationToken);
        }
        catch (PaymentProviderException ex) when (IsAuthorizationStaleError(ex))
        {
            throw new ConflictException(
                $"PayPal authorization {authorizationId} for order {order.Id} is stale and could not be renewed: {ex.Message}. Cancel the order and request a new payment from the shopper.");
        }
        catch (PaymentProviderException ex) when (IsAuthorizationVoidedError(ex))
        {
            order.UpdateAuthorizationStatus("VOIDED");
            await _context.SaveChangesAsync(cancellationToken);
            throw new ConflictException(
                $"PayPal authorization {authorizationId} for order {order.Id} was voided and can no longer be captured. Cancel the order and request a new payment from the shopper.");
        }
    }

    private async Task<PayPalCaptureResponse?> TryRecoverCaptureFromOrderAsync(Order order, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            return null;
        }

        try
        {
            var paypalOrder = await _paypal.GetOrderAsync(order.PayPalOrderId, cancellationToken);
            return paypalOrder.PurchaseUnits?
                .SelectMany(pu => pu.Payments?.Captures ?? new List<PayPalCaptureResponse>())
                .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Id));
        }
        catch (PaymentProviderException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Order> ApplyCaptureAsync(Order order,
        PayPalCaptureResponse capture,
        CancellationToken cancellationToken)
    {
        var captureDetails = capture;
        if (captureDetails.SellerReceivableBreakdown is null && !string.IsNullOrWhiteSpace(captureDetails.Id))
        {
            try
            {
                captureDetails = await _paypal.GetCaptureAsync(captureDetails.Id, cancellationToken);
            }
            catch (PaymentProviderException ex) when (ex.StatusCode == 404)
            {
                // Keep the original capture response if the follow-up lookup is unavailable.
            }
        }

        var currency = captureDetails.Amount?.CurrencyCode
            ?? (!string.IsNullOrWhiteSpace(order.Currency) ? order.Currency : GetCurrency());
        var capturedAmount = ParseMoney(captureDetails.Amount?.Value) ?? RoundMoney(order.Total(), currency);
        var fee = ParseMoney(captureDetails.SellerReceivableBreakdown?.PaypalFee?.Value);
        var net = ParseMoney(captureDetails.SellerReceivableBreakdown?.NetAmount?.Value);

        order.MarkFulfilled(captureDetails.Id,
            captureDetails.Status ?? "COMPLETED",
            capturedAmount,
            currency,
            fee,
            net,
            DateTimeOffset.UtcNow);
        order.UpdateAuthorizationStatus("CAPTURED");
        await _context.SaveChangesAsync(cancellationToken);
        return order;
    }

    private async Task<List<PayPalTransactionInfo>> FetchAllPayPalTransactionsAsync(DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken)
    {
        const int pageSize = 500;
        var results = new List<PayPalTransactionInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursor = start;

        while (cursor <= end)
        {
            var windowEnd = cursor.AddDays(30);
            if (windowEnd > end)
            {
                windowEnd = end;
            }

            var page = 1;
            while (true)
            {
                var response = await _paypal.SearchTransactionsAsync(cursor, windowEnd, page, pageSize, cancellationToken);
                var details = response.TransactionDetails ?? new List<PayPalTransactionDetail>();
                foreach (var detail in details)
                {
                    var info = detail.TransactionInfo;
                    if (info is null)
                    {
                        continue;
                    }
                    var key = $"{info.TransactionId}|{info.PaypalReferenceId}|{info.TransactionEventCode}|{info.TransactionInitiationDate:O}|{info.TransactionAmount?.Value}|{info.TransactionStatus}";
                    if (seen.Add(key))
                    {
                        results.Add(info);
                    }
                }

                var totalPages = response.TotalPages ?? 0;
                if (details.Count == 0 || totalPages <= page)
                {
                    break;
                }
                page++;
            }

            if (windowEnd >= end)
            {
                break;
            }
            cursor = windowEnd.AddSeconds(1);
        }

        return results;
    }

    private static ReconciliationPayPalTransaction MapTransaction(PayPalTransactionInfo info)
    {
        return new ReconciliationPayPalTransaction
        {
            TransactionId = info.TransactionId ?? string.Empty,
            PayPalReferenceId = info.PaypalReferenceId,
            PayPalReferenceIdType = info.PaypalReferenceIdType,
            EventCode = info.TransactionEventCode,
            Status = info.TransactionStatus,
            Amount = ParseMoney(info.TransactionAmount?.Value),
            Currency = info.TransactionAmount?.CurrencyCode,
            FeeAmount = ParseMoney(info.FeeAmount?.Value),
            FeeCurrency = info.FeeAmount?.CurrencyCode,
            TransactionDate = info.TransactionInitiationDate?.ToString("O", CultureInfo.InvariantCulture),
            InvoiceId = info.InvoiceId,
            CustomId = info.CustomField,
            InstrumentType = info.InstrumentType,
            InstrumentSubType = info.InstrumentSubType
        };
    }

    private static void AddIdentifier(Dictionary<string, int> map, string? identifier, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(identifier))
        {
            map[identifier] = orderId;
        }
    }

    private static int? FindMatchingOrder(PayPalTransactionInfo info, Dictionary<string, int> identifierToOrder)
    {
        var candidates = new[]
        {
            info.TransactionId,
            info.PaypalReferenceId,
            info.InvoiceId,
            info.CustomField
        };

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && identifierToOrder.TryGetValue(candidate, out var orderId))
            {
                return orderId;
            }
        }

        return null;
    }

    private static bool HasActivityInRange(Order order,
        List<PaymentRefund>? refunds,
        DateTimeOffset from,
        DateTimeOffset to)
    {
        if (InRange(order.OrderDate, from, to)
            || InRange(order.AuthorizedAt, from, to)
            || InRange(order.FulfilledAt, from, to)
            || InRange(order.CancelledAt, from, to))
        {
            return true;
        }

        return refunds is not null && refunds.Any(r => InRange(r.CreatedAt, from, to));
    }

    private static bool InRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to)
    {
        return value.HasValue && value.Value >= from && value.Value <= to;
    }

    private string GetCurrency()
    {
        var currency = _options.Value.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new ValidationException("PayPal:Currency is not configured.");
        }
        var normalized = currency.Trim().ToUpperInvariant();
        if (normalized.Length != 3)
        {
            throw new ValidationException("PayPal:Currency must be a three-letter ISO-4217 currency code.");
        }
        return normalized;
    }

    private static PayPalMoney BuildMoney(string currency, decimal amount)
    {
        return new PayPalMoney
        {
            CurrencyCode = currency,
            Value = FormatMoney(amount, currency)
        };
    }

    private static decimal RoundMoney(decimal amount, string currency)
    {
        var decimals = ZeroDecimalCurrencies.Contains(currency) ? 0 : 2;
        return Math.Round(amount, decimals, MidpointRounding.AwayFromZero);
    }

    private static string FormatMoney(decimal amount, string currency)
    {
        var decimals = ZeroDecimalCurrencies.Contains(currency) ? 0 : 2;
        var rounded = RoundMoney(amount, currency);
        return rounded.ToString(decimals == 0 ? "0" : "F2", CultureInfo.InvariantCulture);
    }

    private static decimal? ParseMoney(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static NormalizedCard NormalizeCard(CardDetails card)
    {
        if (card is null)
        {
            throw new ValidationException("Card details are required.");
        }

        var name = (card.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ValidationException("Cardholder name is required.");
        }
        if (name.Length > 300)
        {
            throw new ValidationException("Cardholder name must be 300 characters or fewer.");
        }

        var number = new string((card.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length < 13 || number.Length > 19)
        {
            throw new ValidationException("Card number must contain 13 to 19 digits.");
        }

        var securityCode = (card.SecurityCode ?? string.Empty).Trim();
        if (securityCode.Length is < 3 or > 4 || !securityCode.All(char.IsDigit))
        {
            throw new ValidationException("Card security code must be 3 or 4 digits.");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        var billingAddress = MapBillingAddress(card.BillingAddress);
        return new NormalizedCard(number, expiry, securityCode, name, billingAddress);
    }

    private static string NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            throw new ValidationException("Card expiry is required.");
        }

        var value = expiry.Trim();
        int month;
        int year;

        if (value.Length == 7 && (value[4] == '-' || value[4] == '/'))
        {
            if (!int.TryParse(value[..4], out year) || !int.TryParse(value[5..], out month))
            {
                throw new ValidationException("Card expiry must use a YYYY-MM or MM/YY format.");
            }
        }
        else if (value.Length == 6 && value.All(char.IsDigit))
        {
            if (!int.TryParse(value[..4], out year) || !int.TryParse(value[4..], out month))
            {
                throw new ValidationException("Card expiry must use a YYYY-MM or MM/YY format.");
            }
        }
        else
        {
            var parts = value.Split(new[] { '-', '/', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2
                || !int.TryParse(parts[0], out var first)
                || !int.TryParse(parts[1], out var second))
            {
                throw new ValidationException("Card expiry must use a YYYY-MM or MM/YY format.");
            }

            if (parts[0].Length == 4)
            {
                year = first;
                month = second;
            }
            else
            {
                month = first;
                year = second;
                if (year < 100)
                {
                    year += 2000;
                }
            }
        }

        if (year < 100)
        {
            year += 2000;
        }
        if (month is < 1 or > 12)
        {
            throw new ValidationException("Card expiry month must be between 01 and 12.");
        }
        if (year is < 1900 or > 9999)
        {
            throw new ValidationException("Card expiry year is invalid.");
        }

        var now = DateTimeOffset.UtcNow;
        if (year < now.Year || (year == now.Year && month < now.Month))
        {
            throw new ValidationException("Card expiry must be in the future.");
        }

        return $"{year:D4}-{month:D2}";
    }

    private static PayPalBillingAddress? MapBillingAddress(BillingAddressDetails? address)
    {
        if (address is null)
        {
            return null;
        }

        var line1 = Clean(address.AddressLine1);
        var line2 = Clean(address.AddressLine2);
        var city = Clean(address.City);
        var state = Clean(address.State);
        var postalCode = Clean(address.PostalCode);
        var country = Clean(address.CountryCode) ?? "US";

        if (line1 is null && line2 is null && city is null && state is null && postalCode is null
            && string.IsNullOrWhiteSpace(address.CountryCode))
        {
            return null;
        }

        country = country.ToUpperInvariant();
        if (country.Length != 2)
        {
            throw new ValidationException("Billing address countryCode must be a two-letter ISO code.");
        }

        return new PayPalBillingAddress
        {
            AddressLine1 = line1,
            AddressLine2 = line2,
            AdminArea1 = state,
            AdminArea2 = city,
            PostalCode = postalCode,
            CountryCode = country
        };
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static (int? Month, int? Year) ParseYearMonth(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return (null, null);
        }
        var parts = value.Split('-');
        if (parts.Length == 2
            && int.TryParse(parts[0], out var year)
            && int.TryParse(parts[1], out var month))
        {
            return (month, year);
        }
        return (null, null);
    }

    private static string BuildMerchantCustomerId(string ownerId)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ownerId))).ToLowerInvariant();
        return hash[..20];
    }

    private static string BuildVaultRequestId()
    {
        return $"vault-{Guid.NewGuid():N}";
    }

    private static string BuildRefundRequestId(int orderId, string paymentReference, string idempotencyKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey))).ToLowerInvariant();
        return $"eshop-order-{orderId}-refund-{paymentReference}-{hash[..24]}";
    }

    private static bool IsAuthorizationStaleError(PaymentProviderException ex)
    {
        var text = $"{ex.Issue} {ex.ErrorName} {ex.Message}";
        return text.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("HONOR", StringComparison.OrdinalIgnoreCase)
            || text.Contains("REAUTHORIZ", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAuthorizationVoidedError(PaymentProviderException ex)
    {
        var text = $"{ex.Issue} {ex.ErrorName} {ex.Message}";
        return text.Contains("VOIDED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyVoidedError(PaymentProviderException ex)
    {
        var text = $"{ex.Issue} {ex.ErrorName} {ex.Message}";
        return text.Contains("ALREADY_VOIDED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase)
            || ex.StatusCode == 404;
    }

    private static async Task<T> WithOrderLockAsync<T>(int orderId,
        Func<Task<T>> action,
        CancellationToken cancellationToken)
    {
        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            semaphore.Release();
        }
    }

    private sealed record NormalizedCard(
        string Number,
        string Expiry,
        string SecurityCode,
        string Name,
        PayPalBillingAddress? BillingAddress);
}
