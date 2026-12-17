using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class OrderPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly CatalogContext _context;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalSettings _settings;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(
        CatalogContext context,
        IPayPalClient payPalClient,
        IOptions<PayPalSettings> settings,
        ILogger<OrderPaymentService> logger)
    {
        _context = context;
        _payPalClient = payPalClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<OrderDto> CreateOrderAsync(string shopperId, CreateOrderInput input, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        }

        if (input.Items == null || input.Items.Count == 0)
        {
            throw new PaymentOperationException(400, "At least one catalog item is required.");
        }

        var groupedItems = input.Items
            .GroupBy(i => i.CatalogItemId)
            .Select(g => new CreateOrderItemInput
            {
                CatalogItemId = g.Key,
                Quantity = g.Sum(x => x.Quantity)
            })
            .ToList();

        if (groupedItems.Any(i => i.CatalogItemId <= 0))
        {
            throw new PaymentOperationException(400, "Catalog item ids must be positive integers.");
        }

        if (groupedItems.Any(i => i.Quantity <= 0))
        {
            throw new PaymentOperationException(400, "Item quantities must be greater than zero.");
        }

        var itemIds = groupedItems.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalogItems = await _context.CatalogItems
            .Where(c => itemIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var missing = itemIds.Except(catalogItems.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentOperationException(400, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var requested in groupedItems)
        {
            var catalogItem = catalogItems.First(c => c.Id == requested.CatalogItemId);
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, requested.Quantity));
        }

        var address = BuildAddress(input.ShippingAddress);
        var order = new Order(shopperId, address, orderItems);
        order.SetCurrency(GetCurrency());

        _context.Orders.Add(order);
        await _context.SaveChangesAsync(cancellationToken);
        return ToOrderDto(order);
    }

    public async Task<OrderDto> PayOrderAsync(string shopperId, int orderId, PayOrderInput input, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        }

        using var orderLock = await LockOrderAsync(orderId, cancellationToken);
        var order = await LoadOrderForShopperAsync(orderId, shopperId, cancellationToken);
        if (order == null)
        {
            throw new PaymentOperationException(404, "Order not found.");
        }

        if (order.PaymentStatus is OrderPaymentStatus.Authorized
            or OrderPaymentStatus.Fulfilled
            or OrderPaymentStatus.PartiallyRefunded
            or OrderPaymentStatus.Refunded)
        {
            return ToOrderDto(order);
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            throw new PaymentOperationException(409, "This order has been cancelled and cannot be paid.", "ORDER_CANCELLED");
        }

        if (input.PaymentMethodId.HasValue && input.Card != null)
        {
            throw new PaymentOperationException(400, "Provide either card details or a saved payment method, not both.");
        }

        PayPalPaymentSourceRequest paymentSource;
        int? savedPaymentMethodId = null;

        if (input.PaymentMethodId.HasValue)
        {
            var method = await _context.PaymentMethods
                .FirstOrDefaultAsync(m => m.Id == input.PaymentMethodId.Value && m.ShopperId == shopperId, cancellationToken);
            if (method == null)
            {
                throw new PaymentOperationException(404, "Saved payment method not found.");
            }

            paymentSource = new PayPalPaymentSourceRequest
            {
                Card = new PayPalCardRequest
                {
                    VaultId = method.ProviderTokenId,
                    StoredCredential = new PayPalStoredCredential
                    {
                        PaymentInitiator = "CUSTOMER",
                        PaymentType = "ONE_TIME",
                        Usage = "SUBSEQUENT"
                    }
                }
            };
            savedPaymentMethodId = method.Id;
        }
        else if (input.Card != null)
        {
            var card = CardValidator.Normalize(input.Card);
            paymentSource = new PayPalPaymentSourceRequest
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
        else
        {
            throw new PaymentOperationException(400, "Card details or a saved payment method id is required.");
        }

        var total = MoneyHelper.Round(order.Total());
        if (total <= 0m)
        {
            throw new PaymentOperationException(400, "Order total must be greater than zero.");
        }

        var currency = GetCurrency();
        order.SetCurrency(currency);

        if (string.IsNullOrWhiteSpace(order.PaymentIdempotencyKey))
        {
            order.SetPaymentIdempotencyKey(RequestIdHelper.Build("pay", order.Id, Guid.NewGuid().ToString("N")));
            await _context.SaveChangesAsync(cancellationToken);
        }

        var requestId = order.PaymentIdempotencyKey!;
        var createRequest = new PayPalCreateOrderRequest
        {
            Intent = "AUTHORIZE",
            PurchaseUnits = new List<PayPalPurchaseUnitRequest>
            {
                new()
                {
                    ReferenceId = order.PaymentReference,
                    InvoiceId = order.PaymentReference,
                    CustomId = order.PaymentReference,
                    Description = $"eShop order {order.Id}",
                    Amount = MoneyHelper.ToMoney(currency, total)
                }
            },
            PaymentSource = paymentSource
        };

        PayPalOrderResponse orderResponse;
        try
        {
            orderResponse = await _payPalClient.CreateOrderAsync(createRequest, requestId, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            await ClearPaymentKeyOnDefinitiveFailureAsync(order, ex, cancellationToken);
            throw PayPalErrorMapper.Map(ex, "authorize payment");
        }
        catch (Exception ex) when (ex is not PaymentOperationException)
        {
            _logger.LogWarning(ex, "PayPal create order request failed for order {OrderId}.", order.Id);
            throw new PaymentOperationException(502, "PayPal could not be reached while authorizing the payment. Please retry.", "PAYPAL_UNAVAILABLE");
        }

        if (IsPayerActionRequired(orderResponse))
        {
            order.ClearPaymentIdempotencyKey();
            order.SetPaymentFailure("PAYER_ACTION_REQUIRED");
            await _context.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(
                422,
                "PayPal requires shopper approval in a browser (payer action) to complete this card payment. This API does not support an approval round-trip.",
                "PAYER_ACTION_REQUIRED");
        }

        var authorization = ExtractAuthorization(orderResponse);

        if (authorization == null)
        {
            if (string.IsNullOrWhiteSpace(orderResponse.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return an order id.", "MISSING_PAYPAL_ORDER");
            }

            PayPalOrderResponse fullOrder = orderResponse;
            try
            {
                fullOrder = await _payPalClient.GetOrderAsync(orderResponse.Id, cancellationToken);
                authorization = ExtractAuthorization(fullOrder);
            }
            catch (PayPalApiException)
            {
                // Fall through to authorization if the order was approved.
            }

            if (IsPayerActionRequired(fullOrder))
            {
                order.ClearPaymentIdempotencyKey();
                order.SetPaymentFailure("PAYER_ACTION_REQUIRED");
                await _context.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(
                    422,
                    "PayPal requires shopper approval in a browser (payer action) to complete this card payment. This API does not support an approval round-trip.",
                    "PAYER_ACTION_REQUIRED");
            }

            if (authorization == null && string.Equals(fullOrder.Status, "APPROVED", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    authorization = await _payPalClient.AuthorizeOrderAsync(
                        fullOrder.Id,
                        RequestIdHelper.Build("auth", order.Id, Guid.NewGuid().ToString("N")),
                        cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    await ClearPaymentKeyOnDefinitiveFailureAsync(order, ex, cancellationToken);
                    if (string.Equals(ex.ErrorName, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new PaymentOperationException(
                            422,
                            "PayPal requires shopper approval in a browser (payer action) to complete this card payment. This API does not support an approval round-trip.",
                            "PAYER_ACTION_REQUIRED");
                    }
                    throw PayPalErrorMapper.Map(ex, "authorize payment");
                }
            }
        }

        if (authorization == null || string.IsNullOrWhiteSpace(authorization.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return an authorization for the order.", "MISSING_AUTHORIZATION");
        }

        if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            order.ClearPaymentIdempotencyKey();
            order.SetPaymentFailure("DENIED");
            await _context.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(422, "PayPal denied the payment authorization.", "AUTHORIZATION_DENIED");
        }

        var authorizedAmount = MoneyHelper.Parse(authorization.Amount?.Value);
        if (authorizedAmount.HasValue && MoneyHelper.Round(authorizedAmount.Value) != total)
        {
            throw new PaymentOperationException(
                502,
                $"PayPal authorized {MoneyHelper.Format(authorizedAmount.Value)} but the order total is {MoneyHelper.Format(total)}.",
                "AUTHORIZATION_AMOUNT_MISMATCH");
        }

        var now = DateTimeOffset.UtcNow;
        var authorizedAt = MoneyHelper.ParseDate(authorization.CreateTime)
            ?? MoneyHelper.ParseDate(orderResponse.CreateTime)
            ?? now;
        var expiresAt = MoneyHelper.ParseDate(authorization.ExpirationTime);

        order.MarkAuthorized(
            orderResponse.Id,
            authorization.Id,
            authorization.Status ?? "CREATED",
            authorizedAt,
            expiresAt,
            authorizedAt.AddDays(3),
            currency,
            savedPaymentMethodId);

        await _context.SaveChangesAsync(cancellationToken);
        return ToOrderDto(order);
    }

    public async Task<OrderDto> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var orderLock = await LockOrderAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentOperationException(404, "Order not found.");
        }

        if (order.PaymentStatus is OrderPaymentStatus.Fulfilled
            or OrderPaymentStatus.PartiallyRefunded
            or OrderPaymentStatus.Refunded)
        {
            return ToOrderDto(order);
        }

        if (order.PaymentStatus != OrderPaymentStatus.Authorized)
        {
            throw new PaymentOperationException(
                409,
                $"Order {order.Id} is not authorized and cannot be fulfilled. Current status: {order.PaymentStatus}.",
                "ORDER_NOT_AUTHORIZED");
        }

        if (string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            throw new PaymentOperationException(409, $"Order {order.Id} has no PayPal authorization id and cannot be fulfilled.", "MISSING_AUTHORIZATION");
        }

        var currency = order.PaymentCurrency ?? GetCurrency();
        var total = MoneyHelper.Round(order.Total());
        var now = DateTimeOffset.UtcNow;

        if (IsAuthorizationStale(order, now))
        {
            await RenewAuthorizationAsync(order, total, currency, cancellationToken);
        }

        var renewedInThisCall = false;
        PayPalCapture capture;
        try
        {
            capture = await _payPalClient.CaptureAuthorizationAsync(
                order.AuthorizationId!,
                new PayPalCaptureRequest
                {
                    Amount = MoneyHelper.ToMoney(currency, total),
                    FinalCapture = true,
                    InvoiceId = order.PaymentReference,
                    CustomId = order.PaymentReference,
                    NoteToPayer = $"Fulfilment for order {order.Id}"
                },
                RequestIdHelper.Build("cap", order.Id, order.AuthorizationId),
                cancellationToken);
        }
        catch (PayPalApiException ex) when (IsExpiredAuthorizationError(ex) && !renewedInThisCall)
        {
            await RenewAuthorizationAsync(order, total, currency, cancellationToken);
            renewedInThisCall = true;
            try
            {
                capture = await _payPalClient.CaptureAuthorizationAsync(
                    order.AuthorizationId!,
                    new PayPalCaptureRequest
                    {
                        Amount = MoneyHelper.ToMoney(currency, total),
                        FinalCapture = true,
                        InvoiceId = order.PaymentReference,
                        CustomId = order.PaymentReference,
                        NoteToPayer = $"Fulfilment for order {order.Id}"
                    },
                    RequestIdHelper.Build("cap", order.Id, order.AuthorizationId),
                    cancellationToken);
            }
            catch (PayPalApiException retryEx)
            {
                if (IsExpiredAuthorizationError(retryEx))
                {
                    throw new PaymentOperationException(
                        409,
                        $"Unable to fulfil order {order.Id}: the payment authorization expired and could not be renewed or captured ({retryEx.SafeSummary()}). Collect a new payment from the shopper or cancel the order.",
                        "AUTHORIZATION_RENEWAL_FAILED");
                }
                throw PayPalErrorMapper.Map(retryEx, "capture payment");
            }
        }
        catch (PayPalApiException ex)
        {
            if (IsExpiredAuthorizationError(ex))
            {
                throw new PaymentOperationException(
                    409,
                    $"Unable to fulfil order {order.Id}: the payment authorization expired and could not be renewed or captured ({ex.SafeSummary()}). Collect a new payment from the shopper or cancel the order.",
                    "AUTHORIZATION_RENEWAL_FAILED");
            }
            throw PayPalErrorMapper.Map(ex, "capture payment");
        }

        if (string.IsNullOrWhiteSpace(capture.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a capture id.", "MISSING_CAPTURE");
        }

        if (!string.IsNullOrWhiteSpace(capture.Status)
            && !string.Equals(capture.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(502, $"PayPal capture did not complete (status {capture.Status}).", "CAPTURE_NOT_COMPLETED");
        }

        var breakdown = capture.SellerReceivableBreakdown;
        if (breakdown == null)
        {
            try
            {
                var fullCapture = await _payPalClient.GetCaptureAsync(capture.Id, cancellationToken);
                breakdown = fullCapture.SellerReceivableBreakdown;
                capture.Amount ??= fullCapture.Amount;
            }
            catch (PayPalApiException ex)
            {
                _logger.LogWarning("PayPal capture details lookup failed for order {OrderId}: {ErrorName} debug_id={DebugId}", order.Id, ex.ErrorName, ex.DebugId);
            }
        }

        var capturedAmount = MoneyHelper.Parse(breakdown?.GrossAmount?.Value)
            ?? MoneyHelper.Parse(capture.Amount?.Value)
            ?? total;
        capturedAmount = MoneyHelper.Round(capturedAmount);
        var fee = MoneyHelper.Parse(breakdown?.PaypalFee?.Value);
        var net = MoneyHelper.Parse(breakdown?.NetAmount?.Value);

        order.MarkFulfilled(
            capture.Id,
            capture.Status ?? "COMPLETED",
            capturedAmount,
            fee.HasValue ? MoneyHelper.Round(fee.Value) : null,
            net.HasValue ? MoneyHelper.Round(net.Value) : null,
            DateTimeOffset.UtcNow);

        await _context.SaveChangesAsync(cancellationToken);
        return ToOrderDto(order);
    }

    public async Task<OrderDto> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var orderLock = await LockOrderAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order == null)
        {
            throw new PaymentOperationException(404, "Order not found.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            return ToOrderDto(order);
        }

        if (order.PaymentStatus is OrderPaymentStatus.Fulfilled
            or OrderPaymentStatus.PartiallyRefunded
            or OrderPaymentStatus.Refunded)
        {
            throw new PaymentOperationException(
                409,
                $"Order {order.Id} has already been fulfilled and cannot be cancelled. Use the refunds endpoint instead.",
                "ORDER_ALREADY_FULFILLED");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Authorized)
        {
            if (string.IsNullOrWhiteSpace(order.AuthorizationId))
            {
                throw new PaymentOperationException(409, $"Order {order.Id} has no PayPal authorization id to void.", "MISSING_AUTHORIZATION");
            }

            try
            {
                var voidResponse = await _payPalClient.VoidAuthorizationAsync(
                    order.AuthorizationId!,
                    RequestIdHelper.Build("void", order.Id, order.AuthorizationId),
                    cancellationToken);

                if (voidResponse != null
                    && !string.IsNullOrWhiteSpace(voidResponse.Status)
                    && !string.Equals(voidResponse.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PaymentOperationException(
                        502,
                        $"PayPal returned authorization status {voidResponse.Status} while voiding order {order.Id}.",
                        "VOID_UNEXPECTED_STATUS");
                }
            }
            catch (PayPalApiException ex) when (IsAlreadyVoidedOrExpired(ex))
            {
                // The hold is already released or expired; the order can be cancelled safely.
            }
            catch (PayPalApiException ex) when (IsAlreadyCapturedError(ex))
            {
                throw new PaymentOperationException(
                    409,
                    $"Order {order.Id} has already been captured and cannot be cancelled. Use the refunds endpoint instead.",
                    "ORDER_ALREADY_CAPTURED");
            }
            catch (PayPalApiException ex)
            {
                throw PayPalErrorMapper.Map(ex, "void authorization");
            }
        }

        order.MarkCancelled(DateTimeOffset.UtcNow);
        await _context.SaveChangesAsync(cancellationToken);
        return ToOrderDto(order);
    }

    public async Task<RefundResult> RefundOrderAsync(string shopperId, int orderId, RefundInput input, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        }

        var idempotencyKey = input.IdempotencyKey?.Trim();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "An idempotencyKey is required for refunds.");
        }

        using var orderLock = await LockOrderAsync(orderId, cancellationToken);
        var order = await LoadOrderForShopperAsync(orderId, shopperId, cancellationToken);
        if (order == null)
        {
            throw new PaymentOperationException(404, "Order not found.");
        }

        var existing = order.Refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (existing != null)
        {
            return new RefundResult
            {
                Refund = ToRefundDto(existing, order),
                Created = false
            };
        }

        if (order.PaymentStatus is not (OrderPaymentStatus.Fulfilled or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
            || string.IsNullOrWhiteSpace(order.CaptureId))
        {
            throw new PaymentOperationException(
                409,
                $"Order {order.Id} has not been fulfilled with a captured payment; refunds are only available after capture.",
                "ORDER_NOT_CAPTURED");
        }

        var remaining = MoneyHelper.Round(order.RemainingRefundableAmount());
        if (remaining <= 0m)
        {
            throw new PaymentOperationException(409, $"Order {order.Id} has already been fully refunded.", "ORDER_FULLY_REFUNDED");
        }

        var requestedAmount = input.Amount.HasValue ? MoneyHelper.Round(input.Amount.Value) : remaining;
        if (requestedAmount <= 0m)
        {
            throw new PaymentOperationException(400, "Refund amount must be greater than zero.");
        }

        if (requestedAmount > remaining)
        {
            throw new PaymentOperationException(
                400,
                $"Refund amount {MoneyHelper.Format(requestedAmount)} exceeds the remaining refundable amount of {MoneyHelper.Format(remaining)}.",
                "REFUND_EXCEEDS_CAPTURED_AMOUNT");
        }

        var currency = order.PaymentCurrency ?? GetCurrency();
        var refundRequest = new PayPalRefundRequest
        {
            Amount = MoneyHelper.ToMoney(currency, requestedAmount),
            InvoiceId = order.PaymentReference,
            CustomId = order.PaymentReference,
            NoteToPayer = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason!.Trim()
        };

        PayPalRefundResponse response;
        try
        {
            response = await _payPalClient.RefundCaptureAsync(
                order.CaptureId!,
                refundRequest,
                RequestIdHelper.Build("rf", order.Id, idempotencyKey),
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            var combined = $"{ex.ErrorName} {ex.Message} {string.Join(" ", ex.Issues)}";
            if (combined.Contains("ALREADY_REFUNDED", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("REFUND_EXCEEDS", StringComparison.OrdinalIgnoreCase)
                || (combined.Contains("EXCEEDS", StringComparison.OrdinalIgnoreCase) && combined.Contains("REFUND", StringComparison.OrdinalIgnoreCase)))
            {
                throw new PaymentOperationException(
                    409,
                    $"PayPal could not refund order {order.Id} because the refundable amount has been exhausted ({ex.SafeSummary()}).",
                    "REFUND_EXCEEDS_CAPTURED_AMOUNT");
            }
            throw PayPalErrorMapper.Map(ex, "refund payment");
        }

        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a refund id.", "MISSING_REFUND");
        }

        if (string.Equals(response.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(response.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(502, $"PayPal refund failed with status {response.Status}.", "REFUND_FAILED");
        }

        var actualAmount = MoneyHelper.Parse(response.Amount?.Value) ?? requestedAmount;
        actualAmount = MoneyHelper.Round(actualAmount);
        if (actualAmount <= 0m)
        {
            actualAmount = requestedAmount;
        }

        var fee = MoneyHelper.Parse(response.SellerPayableBreakdown?.PaypalFee?.Value);
        var net = MoneyHelper.Parse(response.SellerPayableBreakdown?.NetAmount?.Value);

        var refund = order.AddRefund(
            response.Id,
            actualAmount,
            response.Status ?? "COMPLETED",
            idempotencyKey!,
            string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason!.Trim(),
            fee.HasValue ? MoneyHelper.Round(fee.Value) : null,
            net.HasValue ? MoneyHelper.Round(net.Value) : null,
            DateTimeOffset.UtcNow);

        await _context.SaveChangesAsync(cancellationToken);
        return new RefundResult
        {
            Refund = ToRefundDto(refund, order),
            Created = true
        };
    }

    public async Task<List<OrderDto>> GetMyOrdersAsync(string shopperId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        }

        var orders = await _context.Orders
            .Where(o => o.BuyerId == shopperId)
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Refunds)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        return orders.Select(ToOrderDto).ToList();
    }

    public async Task<ReconciliationReportDto> GetReconciliationAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        if (toUtc < fromUtc)
        {
            throw new PaymentOperationException(400, "The 'to' date-time must be on or after the 'from' date-time.");
        }

        var transactions = new List<PayPalTransactionDetail>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var windowStart = fromUtc;
        while (true)
        {
            var windowEnd = windowStart.AddDays(31);
            if (windowEnd > toUtc)
            {
                windowEnd = toUtc;
            }
            if (windowEnd < windowStart)
            {
                windowEnd = windowStart;
            }

            var page = 1;
            var safety = 0;
            while (true)
            {
                PayPalTransactionSearchResponse response;
                try
                {
                    response = await _payPalClient.SearchTransactionsAsync(windowStart, windowEnd, page, 500, cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    throw PayPalErrorMapper.Map(ex, "transaction search");
                }

                var details = response.TransactionDetails ?? new List<PayPalTransactionDetail>();
                foreach (var detail in details)
                {
                    var info = detail.TransactionInfo;
                    if (info == null)
                    {
                        continue;
                    }

                    var key = string.Join("|", new[]
                    {
                        info.TransactionId,
                        info.TransactionEventCode,
                        info.TransactionInitiationDate,
                        info.InvoiceId,
                        info.CustomField,
                        info.PaypalReferenceId,
                        info.TransactionAmount?.CurrencyCode,
                        info.TransactionAmount?.Value
                    });
                    if (seen.Add(key))
                    {
                        transactions.Add(detail);
                    }
                }

                if (details.Count == 0)
                {
                    break;
                }

                if (response.TotalPages > 0)
                {
                    if (page >= response.TotalPages)
                    {
                        break;
                    }
                }
                else if (details.Count < 500)
                {
                    break;
                }

                page++;
                if (++safety > 10000)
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
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Refunds)
            .ToListAsync(cancellationToken);

        var index = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            AddIndexKey(index, order.PaymentReference, order);
            AddIndexKey(index, order.PayPalOrderId, order);
            AddIndexKey(index, order.AuthorizationId, order);
            AddIndexKey(index, order.CaptureId, order);
            foreach (var refund in order.Refunds)
            {
                AddIndexKey(index, refund.PayPalRefundId, order);
            }
        }

        var matchedOrderIds = new HashSet<int>();
        var matchesByOrder = new Dictionary<int, List<string>>();
        var transactionDtos = new List<ReconciliationTransactionDto>();

        foreach (var detail in transactions)
        {
            var info = detail.TransactionInfo!;
            var matchedOrder = MatchOrder(info, index);
            if (matchedOrder != null)
            {
                matchedOrderIds.Add(matchedOrder.Id);
                if (!matchesByOrder.TryGetValue(matchedOrder.Id, out var list))
                {
                    list = new List<string>();
                    matchesByOrder[matchedOrder.Id] = list;
                }
                var transactionIdentifier = !string.IsNullOrWhiteSpace(info.TransactionId)
                    ? info.TransactionId!
                    : info.PaypalReferenceId ?? info.InvoiceId ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(transactionIdentifier))
                {
                    list.Add(transactionIdentifier);
                }
            }

            transactionDtos.Add(new ReconciliationTransactionDto
            {
                TransactionId = info.TransactionId,
                PaypalReferenceId = info.PaypalReferenceId,
                PaypalReferenceIdType = info.PaypalReferenceIdType,
                EventCode = info.TransactionEventCode,
                Status = info.TransactionStatus,
                InitiationDate = info.TransactionInitiationDate,
                UpdatedDate = info.TransactionUpdatedDate,
                Amount = MoneyHelper.Parse(info.TransactionAmount?.Value),
                FeeAmount = MoneyHelper.Parse(info.FeeAmount?.Value),
                Currency = info.TransactionAmount?.CurrencyCode,
                InvoiceId = info.InvoiceId,
                CustomField = info.CustomField,
                InstrumentType = info.InstrumentType,
                MatchedOrderId = matchedOrder?.Id,
                MatchStatus = matchedOrder != null ? "matched" : "unmatched_paypal_only"
            });
        }

        var includedOrders = orders
            .Where(o => matchedOrderIds.Contains(o.Id) || HasActivityInRange(o, fromUtc, toUtc))
            .OrderBy(o => o.OrderDate)
            .ToList();

        var orderDtos = includedOrders.Select(order =>
        {
            matchesByOrder.TryGetValue(order.Id, out var matchedTransactions);
            matchedTransactions ??= new List<string>();
            return new ReconciliationOrderDto
            {
                OrderId = order.Id,
                PaymentReference = order.PaymentReference,
                OrderDate = order.OrderDate,
                Status = order.PaymentStatus.ToString(),
                PaymentStatus = order.PaymentStatus.ToString(),
                Total = MoneyHelper.Round(order.Total()),
                Currency = order.PaymentCurrency ?? string.Empty,
                PaypalOrderId = order.PayPalOrderId,
                AuthorizationId = order.AuthorizationId,
                CaptureId = order.CaptureId,
                RefundIds = order.Refunds.Select(r => r.PayPalRefundId).ToList(),
                MatchedTransactionIds = matchedTransactions,
                MatchStatus = matchedTransactions.Count > 0 ? "matched" : "unmatched_eshop_only"
            };
        }).ToList();

        var unmatchedPaypal = transactionDtos.Where(t => t.MatchedOrderId == null).ToList();
        var unmatchedEshop = orderDtos
            .Where(o => !string.Equals(o.PaymentStatus, OrderPaymentStatus.AwaitingPayment.ToString(), StringComparison.OrdinalIgnoreCase)
                        && o.MatchedTransactionIds.Count == 0)
            .ToList();

        return new ReconciliationReportDto
        {
            From = fromUtc,
            To = toUtc,
            Currency = GetCurrency(),
            Transactions = transactionDtos,
            Orders = orderDtos,
            UnmatchedPaypalTransactions = unmatchedPaypal,
            UnmatchedEshopOrders = unmatchedEshop,
            Summary = new ReconciliationSummaryDto
            {
                TotalPaypalTransactions = transactionDtos.Count,
                MatchedTransactions = transactionDtos.Count(t => t.MatchedOrderId != null),
                UnmatchedPaypalTransactions = unmatchedPaypal.Count,
                TotalEshopOrders = orderDtos.Count,
                MatchedEshopOrders = orderDtos.Count(o => o.MatchedTransactionIds.Count > 0),
                UnmatchedEshopOrders = unmatchedEshop.Count
            }
        };
    }

    private async Task RenewAuthorizationAsync(Order order, decimal total, string currency, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            throw new PaymentOperationException(409, $"Order {order.Id} has no PayPal authorization id to renew.", "MISSING_AUTHORIZATION");
        }

        try
        {
            var reauthorization = await _payPalClient.ReauthorizeAsync(
                order.AuthorizationId!,
                new PayPalReauthorizeRequest
                {
                    Amount = MoneyHelper.ToMoney(currency, total)
                },
                RequestIdHelper.Build("reauth", order.Id, order.AuthorizationId),
                cancellationToken);

            if (string.IsNullOrWhiteSpace(reauthorization.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return an authorization id when renewing the authorization.", "MISSING_AUTHORIZATION");
            }

            var reauthorizedAt = MoneyHelper.ParseDate(reauthorization.CreateTime) ?? DateTimeOffset.UtcNow;
            order.MarkReauthorized(
                reauthorization.Id,
                reauthorization.Status ?? "CREATED",
                reauthorizedAt,
                MoneyHelper.ParseDate(reauthorization.ExpirationTime),
                reauthorizedAt.AddDays(3));

            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            _logger.LogWarning(
                "PayPal reauthorization failed for order {OrderId} authorization {AuthorizationId}: {StatusCode} {ErrorName} debug_id={DebugId} issues={Issues}",
                order.Id,
                order.AuthorizationId,
                ex.StatusCode,
                ex.ErrorName,
                ex.DebugId,
                string.Join(",", ex.Issues));

            throw new PaymentOperationException(
                409,
                $"Unable to fulfil order {order.Id}: the payment authorization expired and PayPal rejected renewal ({ex.SafeSummary()}). The order cannot be fulfilled with the current payment; collect a new payment from the shopper or cancel the order.",
                "AUTHORIZATION_RENEWAL_FAILED");
        }
    }

    private async Task ClearPaymentKeyOnDefinitiveFailureAsync(Order order, PayPalApiException exception, CancellationToken cancellationToken)
    {
        var status = (int)exception.StatusCode;
        if (status >= 400 && status < 500)
        {
            order.ClearPaymentIdempotencyKey();
            order.SetPaymentFailure(exception.ErrorName ?? "PAYMENT_FAILED");
            try
            {
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch
            {
                // Preserve the original PayPal error.
            }
        }
    }

    private static bool IsAuthorizationStale(Order order, DateTimeOffset now)
    {
        if (order.AuthorizationExpiresAt.HasValue && now >= order.AuthorizationExpiresAt.Value)
        {
            return true;
        }

        if (order.AuthorizationHonorPeriodExpiresAt.HasValue && now >= order.AuthorizationHonorPeriodExpiresAt.Value)
        {
            return true;
        }

        if (order.AuthorizedAt.HasValue && now >= order.AuthorizedAt.Value.AddDays(3))
        {
            return true;
        }

        return false;
    }

    private static bool IsPayerActionRequired(PayPalOrderResponse order)
    {
        if (string.Equals(order.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return order.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static bool IsExpiredAuthorizationError(PayPalApiException exception)
    {
        var combined = $"{exception.ErrorName} {exception.Message} {string.Join(" ", exception.Issues)}";
        return combined.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)
               || combined.Contains("HONOR", StringComparison.OrdinalIgnoreCase)
               || combined.Contains("REAUTHORIZ", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyVoidedOrExpired(PayPalApiException exception)
    {
        var combined = $"{exception.ErrorName} {exception.Message} {string.Join(" ", exception.Issues)}";
        return combined.Contains("VOIDED", StringComparison.OrdinalIgnoreCase)
               || combined.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyCapturedError(PayPalApiException exception)
    {
        var combined = $"{exception.ErrorName} {exception.Message} {string.Join(" ", exception.Issues)}";
        return combined.Contains("CAPTURED", StringComparison.OrdinalIgnoreCase);
    }

    private static PayPalAuthorization? ExtractAuthorization(PayPalOrderResponse order)
    {
        return order.PurchaseUnits?
            .SelectMany(pu => pu.Payments?.Authorizations ?? Enumerable.Empty<PayPalAuthorization>())
            .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Id));
    }

    private string GetCurrency()
    {
        var currency = _settings.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new PaymentOperationException(500, "PayPal currency is not configured. Configure PayPal:Currency.", "PAYPAL_CONFIGURATION_MISSING");
        }
        return currency!;
    }

    private static Address BuildAddress(ShippingAddressInput? input)
    {
        return new Address(
            string.IsNullOrWhiteSpace(input?.Street) ? "123 Main St." : input!.Street!.Trim(),
            string.IsNullOrWhiteSpace(input?.City) ? "Kent" : input!.City!.Trim(),
            string.IsNullOrWhiteSpace(input?.State) ? "OH" : input!.State!.Trim(),
            string.IsNullOrWhiteSpace(input?.Country) ? "United States" : input!.Country!.Trim(),
            string.IsNullOrWhiteSpace(input?.ZipCode) ? "44240" : input!.ZipCode!.Trim());
    }

    private async Task<Order?> LoadOrderForShopperAsync(int orderId, string shopperId, CancellationToken cancellationToken)
    {
        return await _context.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Refunds)
            .FirstOrDefaultAsync(o => o.Id == orderId && o.BuyerId == shopperId, cancellationToken);
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _context.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Include(o => o.Refunds)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private static async Task<IDisposable> LockOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new SemaphoreReleaser(semaphore);
    }

    private static void AddIndexKey(Dictionary<string, Order> index, string? key, Order order)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            index.TryAdd(key!, order);
        }
    }

    private static Order? MatchOrder(PayPalTransactionInfo info, Dictionary<string, Order> index)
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
            if (!string.IsNullOrWhiteSpace(candidate) && index.TryGetValue(candidate!, out var order))
            {
                return order;
            }
        }

        return null;
    }

    private static bool HasActivityInRange(Order order, DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        static bool InRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to)
            => value.HasValue && value.Value.ToUniversalTime() >= from && value.Value.ToUniversalTime() <= to;

        if (InRange(order.OrderDate, fromUtc, toUtc)
            || InRange(order.AuthorizedAt, fromUtc, toUtc)
            || InRange(order.FulfilledAt, fromUtc, toUtc)
            || InRange(order.CancelledAt, fromUtc, toUtc))
        {
            return true;
        }

        return order.Refunds.Any(r => InRange(r.CreatedAt, fromUtc, toUtc));
    }

    private static OrderDto ToOrderDto(Order order)
    {
        var status = order.PaymentStatus.ToString();
        return new OrderDto
        {
            OrderId = order.Id,
            PaymentReference = order.PaymentReference,
            OrderDate = order.OrderDate,
            Status = status,
            PaymentStatus = status,
            Total = MoneyHelper.Round(order.Total()),
            Currency = order.PaymentCurrency ?? string.Empty,
            ShippingAddress = new ShippingAddressDto
            {
                Street = order.ShipToAddress.Street,
                City = order.ShipToAddress.City,
                State = order.ShipToAddress.State,
                Country = order.ShipToAddress.Country,
                ZipCode = order.ShipToAddress.ZipCode
            },
            Items = order.OrderItems.Select(i => new OrderItemDto
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Units = i.Units,
                LineTotal = MoneyHelper.Round(i.UnitPrice * i.Units)
            }).ToList(),
            PaypalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizedAt = order.AuthorizedAt,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizationHonorPeriodExpiresAt = order.AuthorizationHonorPeriodExpiresAt,
            AuthorizationReauthorized = order.AuthorizationReauthorized,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PaypalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = order.RemainingRefundableAmount(),
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            PaymentMethodId = order.PaymentMethodId,
            PaymentFailureReason = order.PaymentFailureReason,
            Refunds = order.Refunds.Select(r => ToRefundDto(r, order)).ToList()
        };
    }

    private static RefundDto ToRefundDto(OrderRefund refund, Order order)
    {
        return new RefundDto
        {
            RefundId = refund.PayPalRefundId,
            OrderId = order.Id,
            Amount = refund.Amount,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            Reason = refund.Reason,
            PaypalFee = refund.PayPalFee,
            NetAmount = refund.NetAmount,
            CreatedAt = refund.CreatedAt,
            RefundedTotal = order.RefundedAmount,
            RemainingRefundableAmount = order.RemainingRefundableAmount()
        };
    }

    private sealed class SemaphoreReleaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private bool _disposed;

        public SemaphoreReleaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _semaphore.Release();
        }
    }
}




