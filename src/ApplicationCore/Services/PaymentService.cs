using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Options;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();

    private readonly IRepository<Order> _orderRepository;
    private readonly IRepository<CatalogItem> _catalogRepository;
    private readonly IRepository<PaymentMethod> _paymentMethodRepository;
    private readonly IPayPalClient _payPalClient;
    private readonly IUriComposer _uriComposer;
    private readonly PayPalOptions _payPalOptions;

    public PaymentService(
        IRepository<Order> orderRepository,
        IRepository<CatalogItem> catalogRepository,
        IRepository<PaymentMethod> paymentMethodRepository,
        IPayPalClient payPalClient,
        IUriComposer uriComposer,
        PayPalOptions payPalOptions)
    {
        _orderRepository = orderRepository;
        _catalogRepository = catalogRepository;
        _paymentMethodRepository = paymentMethodRepository;
        _payPalClient = payPalClient;
        _uriComposer = uriComposer;
        _payPalOptions = payPalOptions;
    }

    public async Task<Order> CreateOrderAsync(string buyerId, CreateOrderCommand command, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        if (command?.Items == null || command.Items.Count == 0)
        {
            throw new PaymentOperationException(400, "INVALID_ORDER", "At least one catalog item is required.");
        }

        if (command.Items.Any(i => i.CatalogItemId <= 0 || i.Quantity <= 0))
        {
            throw new PaymentOperationException(400, "INVALID_ORDER_ITEM", "Each item requires a catalogItemId and a quantity greater than zero.");
        }

        var catalogIds = command.Items.Select(i => i.CatalogItemId).Distinct().ToArray();
        var catalogItems = await _catalogRepository.ListAsync(new CatalogItemsSpecification(catalogIds), cancellationToken);
        var byId = catalogItems.ToDictionary(c => c.Id);

        var missing = catalogIds.Where(id => !byId.ContainsKey(id)).ToArray();
        if (missing.Length > 0)
        {
            throw new PaymentOperationException(404, "CATALOG_ITEM_NOT_FOUND",
                $"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var item in command.Items)
        {
            var catalogItem = byId[item.CatalogItemId];
            var pictureUri = _uriComposer.ComposePicUri(catalogItem.PictureUri ?? string.Empty);
            if (string.IsNullOrWhiteSpace(pictureUri))
            {
                pictureUri = "images/products/default.png";
            }

            var ordered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(ordered, catalogItem.Price, item.Quantity));
        }

        var shippingAddress = command.ShippingAddress ?? DefaultShippingAddress();
        var order = new Order(buyerId, shippingAddress, orderItems);
        var currency = GetConfiguredCurrency();
        order.SetCurrency(currency);
        order.SetPaymentReference($"ESHOP-{Guid.NewGuid():N}");

        await _orderRepository.AddAsync(order, cancellationToken);
        return order;
    }

    public async Task<Order> PayOrderAsync(string buyerId, int orderId, PayOrderCommand command, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        var gate = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await GetOrderForOperationAsync(orderId, cancellationToken);
            if (!string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
            }

            if (order.Status == OrderStatuses.Cancelled)
            {
                throw new PaymentOperationException(409, "ORDER_CANCELLED", "The order has been cancelled and cannot be paid.");
            }

            if (!string.IsNullOrEmpty(order.AuthorizationId) &&
                (order.Status == OrderStatuses.Authorized ||
                 order.Status == OrderStatuses.Captured ||
                 order.Status == OrderStatuses.PartiallyRefunded ||
                 order.Status == OrderStatuses.Refunded))
            {
                // Idempotent: paying an already-paid order returns the existing authorization/capture state.
                return order;
            }

            var currency = GetConfiguredCurrency();
            order.SetCurrency(currency);
            var amount = RoundMoney(order.Total());
            if (amount <= 0m)
            {
                throw new PaymentOperationException(400, "INVALID_AMOUNT", "Order total must be greater than zero.");
            }

            PayPalCardDetails card;
            if (command?.PaymentMethodId.HasValue == true)
            {
                var saved = await _paymentMethodRepository.GetByIdAsync(command.PaymentMethodId.Value, cancellationToken);
                if (saved == null || !string.Equals(saved.BuyerId, buyerId, StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(saved.CardId))
                {
                    throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
                }

                card = new PayPalCardDetails { VaultId = saved.CardId };
            }
            else if (command?.Card != null)
            {
                card = BuildCardDetails(command.Card, order);
            }
            else
            {
                throw new PaymentOperationException(400, "PAYMENT_SOURCE_REQUIRED",
                    "Provide card details or a paymentMethodId for a saved card.");
            }

            var request = new PayPalAuthorizeRequest
            {
                Amount = amount,
                Currency = currency,
                InvoiceId = order.PaymentReference ?? BuildInvoiceId(order.Id),
                CustomId = order.PaymentReference ?? BuildCustomId(order.Id),
                ReferenceId = order.PaymentReference ?? BuildCustomId(order.Id),
                Card = card
            };

            try
            {
                var result = await _payPalClient.AuthorizeOrderAsync(request, $"pay-{order.PaymentReference ?? order.Id.ToString(CultureInfo.InvariantCulture)}", cancellationToken);
                if (string.IsNullOrWhiteSpace(result.AuthorizationId))
                {
                    throw new PaymentOperationException(502, "PAYPAL_AUTHORIZATION_MISSING",
                        "PayPal did not return an authorization for the order.");
                }

                var createdAt = result.CreatedAt ?? DateTimeOffset.UtcNow;
                order.MarkAuthorized(result.PayPalOrderId, result.AuthorizationId, result.AuthorizationStatus,
                    createdAt, result.ExpiresAt, currency);
                await _orderRepository.UpdateAsync(order, cancellationToken);
                return order;
            }
            catch (PayPalApiException ex)
            {
                throw TranslatePayPalFailure(ex, "AUTHORIZE");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<Order> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await GetOrderForOperationAsync(orderId, cancellationToken);

            if (order.FulfilmentStatus == FulfilmentStatuses.Fulfilled ||
                order.Status == OrderStatuses.Captured ||
                order.Status == OrderStatuses.PartiallyRefunded ||
                order.Status == OrderStatuses.Refunded)
            {
                // Idempotent: do not capture twice.
                return order;
            }

            if (order.Status == OrderStatuses.Cancelled)
            {
                throw new PaymentOperationException(409, "ORDER_CANCELLED", "The order has been cancelled and cannot be fulfilled.");
            }

            if (order.Status != OrderStatuses.Authorized || string.IsNullOrWhiteSpace(order.AuthorizationId))
            {
                throw new PaymentOperationException(409, "ORDER_NOT_AUTHORIZED",
                    "The order is not authorized. Pay for the order before fulfilling it.");
            }

            var now = DateTimeOffset.UtcNow;
            if (order.AuthorizationExpiresAt.HasValue && now >= order.AuthorizationExpiresAt.Value)
            {
                throw ExpiredAuthorizationException(orderId);
            }

            var authorizationCreatedAt = order.AuthorizationCreatedAt ?? order.AuthorizedAt ?? order.OrderDate;
            var stale = now >= authorizationCreatedAt.AddDays(3);
            var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetConfiguredCurrency() : order.Currency;
            var amount = RoundMoney(order.Total());

            if (stale)
            {
                await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
            }

            try
            {
                await CaptureOrderAsync(order, amount, currency, cancellationToken);
            }
            catch (PayPalApiException ex) when (IsExpiredAuthorization(ex) && !stale)
            {
                await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
                try
                {
                    await CaptureOrderAsync(order, amount, currency, cancellationToken);
                }
                catch (PayPalApiException retryEx) when (IsExpiredAuthorization(retryEx))
                {
                    throw ExpiredAuthorizationException(orderId);
                }
                catch (PayPalApiException retryEx)
                {
                    throw TranslatePayPalFailure(retryEx, "CAPTURE");
                }
            }
            catch (PayPalApiException ex) when (IsExpiredAuthorization(ex))
            {
                throw ExpiredAuthorizationException(orderId);
            }
            catch (PayPalApiException ex)
            {
                throw TranslatePayPalFailure(ex, "CAPTURE");
            }

            await _orderRepository.UpdateAsync(order, cancellationToken);
            return order;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<Order> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await GetOrderForOperationAsync(orderId, cancellationToken);

            if (order.Status == OrderStatuses.Cancelled)
            {
                return order;
            }

            if (order.FulfilmentStatus == FulfilmentStatuses.Fulfilled ||
                order.Status == OrderStatuses.Captured ||
                order.Status == OrderStatuses.PartiallyRefunded ||
                order.Status == OrderStatuses.Refunded)
            {
                throw new PaymentOperationException(409, "ORDER_ALREADY_FULFILLED",
                    "The order has already been fulfilled/captured and cannot be cancelled. Use the refunds endpoint instead.");
            }

            if (order.Status == OrderStatuses.Authorized && !string.IsNullOrWhiteSpace(order.AuthorizationId))
            {
                try
                {
                    await _payPalClient.VoidAuthorizationAsync(order.AuthorizationId, $"cancel-{order.PaymentReference ?? order.Id.ToString(CultureInfo.InvariantCulture)}", cancellationToken);
                }
                catch (PayPalApiException ex) when (ex.HasIssue("PREVIOUSLY_VOIDED"))
                {
                    // Already voided in PayPal; make the local state consistent.
                }
                catch (PayPalApiException ex) when (ex.HasIssue("PREVIOUSLY_CAPTURED"))
                {
                    throw new PaymentOperationException(409, "ORDER_ALREADY_CAPTURED",
                        "The authorization was already captured and can no longer be cancelled. Use the refunds endpoint instead.");
                }
                catch (PayPalApiException ex)
                {
                    throw TranslatePayPalFailure(ex, "VOID");
                }
            }

            order.MarkCancelled(DateTimeOffset.UtcNow);
            await _orderRepository.UpdateAsync(order, cancellationToken);
            return order;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<RefundResult> RefundOrderAsync(string? buyerId, bool isAdmin, int orderId, RefundOrderCommand command, CancellationToken cancellationToken = default)
    {
        if (command == null || string.IsNullOrWhiteSpace(command.IdempotencyKey))
        {
            throw new PaymentOperationException(400, "IDEMPOTENCY_KEY_REQUIRED",
                "A caller-supplied idempotencyKey is required for refunds.");
        }

        var gate = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await GetOrderForOperationAsync(orderId, cancellationToken);

            if (!isAdmin && !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
            }

            var existing = order.Refunds.FirstOrDefault(r =>
                string.Equals(r.IdempotencyKey, command.IdempotencyKey, StringComparison.Ordinal));
            if (existing != null)
            {
                return new RefundResult { Order = order, Refund = existing };
            }

            if (order.Status == OrderStatuses.Refunded)
            {
                throw new PaymentOperationException(409, "ORDER_FULLY_REFUNDED",
                    "The captured payment has already been fully refunded.");
            }

            if (string.IsNullOrWhiteSpace(order.CaptureId) ||
                (order.Status != OrderStatuses.Captured && order.Status != OrderStatuses.PartiallyRefunded))
            {
                throw new PaymentOperationException(409, "ORDER_NOT_FULFILLED",
                    "Only a fulfilled (captured) order can be refunded.");
            }

            var captured = order.CapturedAmount ?? RoundMoney(order.Total());
            var remaining = RoundMoney(captured - order.RefundedAmount);
            if (remaining <= 0m)
            {
                throw new PaymentOperationException(409, "ORDER_FULLY_REFUNDED",
                    "The captured payment has already been fully refunded.");
            }

            if (command.Amount.HasValue && command.Amount.Value <= 0m)
            {
                throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT", "Refund amount must be greater than zero.");
            }

            var amount = command.Amount.HasValue ? RoundMoney(command.Amount.Value) : remaining;
            if (amount <= 0m)
            {
                throw new PaymentOperationException(400, "INVALID_REFUND_AMOUNT", "Refund amount must be greater than zero.");
            }

            if (amount > remaining)
            {
                throw new PaymentOperationException(422, "REFUND_AMOUNT_EXCEEDED",
                    $"Refund amount {amount.ToString("F2", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount {remaining.ToString("F2", CultureInfo.InvariantCulture)}.");
            }

            var currency = string.IsNullOrWhiteSpace(order.Currency) ? GetConfiguredCurrency() : order.Currency;
            var payPalRequestId = BuildPayPalRequestId("refund", order.PaymentReference ?? order.Id.ToString(CultureInfo.InvariantCulture), command.IdempotencyKey);

            PayPalRefundResult result;
            try
            {
                result = await _payPalClient.RefundCaptureAsync(order.CaptureId, amount, currency,
                    payPalRequestId, order.PaymentReference ?? BuildCustomId(order.Id), command.Note, cancellationToken);
            }
            catch (PayPalApiException ex) when (ex.HasIssue("REFUND_AMOUNT_EXCEEDED"))
            {
                throw new PaymentOperationException(422, "REFUND_AMOUNT_EXCEEDED",
                    "PayPal rejected the refund because it exceeds the captured amount not yet refunded.");
            }
            catch (PayPalApiException ex)
            {
                throw TranslatePayPalFailure(ex, "REFUND");
            }

            if (string.Equals(result.Status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(result.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(502, "REFUND_FAILED",
                    $"PayPal reported the refund status as {result.Status}.");
            }

            var refundedAmount = result.Amount > 0m ? result.Amount : amount;
            var refund = order.AddRefund(result.RefundId, refundedAmount, currency, result.Status,
                command.IdempotencyKey, command.Note);
            var totalRefunded = result.TotalRefundedAmount ?? RoundMoney(order.RefundedAmount + refundedAmount);
            order.UpdateRefundedAmount(totalRefunded);
            order.UpdateCaptureStatus(totalRefunded >= captured ? "REFUNDED" : "PARTIALLY_REFUNDED");

            await _orderRepository.UpdateAsync(order, cancellationToken);
            return new RefundResult { Order = order, Refund = refund };
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<Order>> GetOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        var orders = await _orderRepository.ListAsync(new CustomerOrdersWithPaymentSpecification(buyerId), cancellationToken);
        return orders;
    }

    public async Task<PaymentMethod> SaveCardAsync(string buyerId, SaveCardCommand command, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        if (command?.Card == null)
        {
            throw new PaymentOperationException(400, "CARD_REQUIRED", "Card details are required.");
        }

        var card = BuildCardDetails(command.Card, null);
        var idempotencyKey = string.IsNullOrWhiteSpace(command.IdempotencyKey)
            ? $"savecard-{Guid.NewGuid():N}"
            : BuildPayPalRequestId("savecard", "0", command.IdempotencyKey);

        PayPalPaymentTokenResult token;
        try
        {
            token = await _payPalClient.CreatePaymentTokenAsync(card, idempotencyKey, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw TranslatePayPalFailure(ex, "SAVE_CARD");
        }

        if (string.IsNullOrWhiteSpace(token.TokenId))
        {
            throw new PaymentOperationException(502, "PAYPAL_TOKEN_MISSING",
                "PayPal did not return a payment token for the card.");
        }

        var paymentMethod = new PaymentMethod(buyerId, token.TokenId, token.CustomerId,
            token.Brand, token.Last4, token.Expiry, token.CardholderName ?? card.Name);
        await _paymentMethodRepository.AddAsync(paymentMethod, cancellationToken);
        return paymentMethod;
    }

    public async Task<IReadOnlyList<PaymentMethod>> GetSavedCardsAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        var cards = await _paymentMethodRepository.ListAsync(new SavedCardsForBuyerSpecification(buyerId), cancellationToken);
        return cards;
    }

    public async Task DeleteCardAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");
        }

        var paymentMethod = await _paymentMethodRepository.GetByIdAsync(paymentMethodId, cancellationToken);
        if (paymentMethod == null || !string.Equals(paymentMethod.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved payment method not found.");
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            try
            {
                await _payPalClient.DeletePaymentTokenAsync(paymentMethod.CardId, cancellationToken);
            }
            catch (PayPalApiException ex) when (ex.StatusCode == 404)
            {
                // The token is already gone at PayPal; finish removing the local record.
            }
            catch (PayPalApiException ex)
            {
                throw TranslatePayPalFailure(ex, "DELETE_CARD");
            }
        }

        await _paymentMethodRepository.DeleteAsync(paymentMethod, cancellationToken);
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (to <= from)
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "The 'to' date-time must be after the 'from' date-time.");
        }

        IReadOnlyList<PayPalTransaction> payPalTransactions;
        try
        {
            payPalTransactions = await _payPalClient.SearchTransactionsAsync(from, to, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw TranslatePayPalFailure(ex, "RECONCILIATION");
        }

        var allOrders = await _orderRepository.ListAsync(new AllOrdersWithPaymentSpecification(), cancellationToken);
        var relevantOrders = allOrders.Where(o => OrderTouchesRange(o, from, to)).ToList();

        var matched = new List<ReconciliationMatch>();
        var unmatchedPayPal = new List<PayPalTransaction>();
        var matchedOrderIds = new HashSet<int>();

        foreach (var transaction in payPalTransactions)
        {
            var order = FindMatchingOrder(transaction, allOrders);
            if (order != null)
            {
                matched.Add(new ReconciliationMatch { PayPalTransaction = transaction, Order = order });
                matchedOrderIds.Add(order.Id);
            }
            else
            {
                unmatchedPayPal.Add(transaction);
            }
        }

        var unmatchedOrders = relevantOrders
            .Where(o => HasPaymentActivity(o) && !matchedOrderIds.Contains(o.Id))
            .ToList();

        return new ReconciliationReport
        {
            From = from,
            To = to,
            PayPalTransactions = payPalTransactions,
            Matched = matched,
            UnmatchedPayPalTransactions = unmatchedPayPal,
            UnmatchedOrders = unmatchedOrders
        };
    }

    private async Task<Order> GetOrderForOperationAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await _orderRepository.FirstOrDefaultAsync(new OrderWithPaymentByIdSpec(orderId), cancellationToken);
        if (order == null)
        {
            throw new PaymentOperationException(404, "ORDER_NOT_FOUND", "Order not found.");
        }

        return order;
    }

    private async Task RenewAuthorizationAsync(Order order, decimal amount, string currency, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (order.AuthorizationExpiresAt.HasValue && now >= order.AuthorizationExpiresAt.Value)
        {
            throw ExpiredAuthorizationException(order.Id);
        }

        if (order.AuthorizationReauthorizationCount >= 1)
        {
            throw CannotRenewAuthorizationException(order.Id,
                "The PayPal authorization has already been renewed once and can no longer be renewed automatically.");
        }

        try
        {
            var key = $"reauth-{order.PaymentReference ?? order.Id.ToString(CultureInfo.InvariantCulture)}-{order.AuthorizationReauthorizationCount}";
            var result = await _payPalClient.ReauthorizeAsync(order.AuthorizationId!, amount, currency, key, cancellationToken);
            if (string.IsNullOrWhiteSpace(result.AuthorizationId))
            {
                throw new PaymentOperationException(502, "PAYPAL_REAUTHORIZATION_MISSING",
                    "PayPal did not return a renewed authorization.");
            }

            order.MarkReauthorized(result.AuthorizationId, result.AuthorizationStatus,
                result.CreatedAt ?? now, result.ExpiresAt);
        }
        catch (PayPalApiException ex) when (ex.HasIssue("REAUTHORIZATION_TOO_SOON"))
        {
            // Still inside PayPal's honor period; the existing authorization can be captured.
        }
        catch (PayPalApiException ex) when (
            ex.HasIssue("AUTHORIZATION_EXPIRED") ||
            ex.HasIssue("INVALID_RESOURCE_ID") ||
            ex.HasIssue("AUTHORIZATION_VOIDED") ||
            ex.HasIssue("PREVIOUSLY_CAPTURED") ||
            ex.HasIssue("MAX_REAUTHORIZATION_ATTEMPTS") ||
            ex.HasIssue("REAUTHORIZATION_NOT_ALLOWED") ||
            ex.HasIssue("AUTH_CURRENCY_MISMATCH"))
        {
            throw CannotRenewAuthorizationException(order.Id,
                "PayPal could not renew the authorization. The shopper must authorize a new payment or the order must be cancelled.");
        }
        catch (PayPalApiException ex)
        {
            throw TranslatePayPalFailure(ex, "REAUTHORIZE");
        }
    }

    private async Task CaptureOrderAsync(Order order, decimal amount, string currency, CancellationToken cancellationToken)
    {
        var key = $"capture-{order.PaymentReference ?? order.Id.ToString(CultureInfo.InvariantCulture)}-{order.AuthorizationId}";
        var capture = await _payPalClient.CaptureAuthorizationAsync(order.AuthorizationId!, amount, currency, key, cancellationToken);

        var capturedAmount = capture.Amount > 0m ? capture.Amount : amount;
        var fee = capture.PayPalFee;
        var net = capture.NetAmount > 0m ? capture.NetAmount : capturedAmount - fee;
        if (capture.PayPalFee == 0m && capture.NetAmount == 0m && !string.IsNullOrWhiteSpace(capture.CaptureId))
        {
            try
            {
                var details = await _payPalClient.GetCaptureAsync(capture.CaptureId, cancellationToken);
                capturedAmount = details.Amount > 0m ? details.Amount : capturedAmount;
                fee = details.PayPalFee;
                net = details.NetAmount > 0m ? details.NetAmount : capturedAmount - fee;
            }
            catch (PayPalApiException)
            {
                // Keep the values from the capture response; PayPal's fee may legitimately be zero.
            }
        }

        order.MarkCaptured(capture.CaptureId, capture.Status, capturedAmount, fee, net,
            capture.CapturedAt ?? DateTimeOffset.UtcNow);
    }

    private static bool IsExpiredAuthorization(PayPalApiException ex) =>
        ex.HasIssue("AUTHORIZATION_EXPIRED") ||
        ex.HasIssue("AUTHORIZATION_VOIDED") ||
        ex.HasIssue("CAPTURE_STATUS_NOT_VALID");

    private static PaymentOperationException ExpiredAuthorizationException(int orderId) =>
        new(409, "AUTHORIZATION_EXPIRED",
            $"The PayPal authorization for order {orderId} has expired and can no longer be renewed. " +
            "The shopper must authorize a new payment or the order must be cancelled.");

    private static PaymentOperationException CannotRenewAuthorizationException(int orderId, string detail) =>
        new(409, "AUTHORIZATION_CANNOT_BE_RENEWED",
            $"The PayPal authorization for order {orderId} cannot be renewed. {detail}");

    private static PaymentOperationException TranslatePayPalFailure(PayPalApiException ex, string operation)
    {
        var issueText = ex.Issues.Count > 0 ? string.Join(", ", ex.Issues) : ex.ErrorName ?? "UNKNOWN";
        var status = ex.StatusCode == 422 || ex.StatusCode == 409 ? 422 : 502;
        if (ex.StatusCode == 400)
        {
            status = 400;
        }

        return new PaymentOperationException(status, $"PAYPAL_{operation}_FAILED",
            $"PayPal {operation.ToLowerInvariant()} failed: {issueText}. {ex.Message}",
            new { paypalError = ex.ErrorName, issues = ex.Issues, debugId = ex.DebugId });
    }

    private string GetConfiguredCurrency()
    {
        var currency = _payPalOptions.Currency?.Trim();
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new PaymentOperationException(500, "PAYPAL_CURRENCY_NOT_CONFIGURED",
                "PayPal:Currency is not configured.");
        }

        return currency.ToUpperInvariant();
    }

    private PayPalCardDetails BuildCardDetails(CardDetailsCommand card, Order? order)
    {
        if (card == null)
        {
            throw new PaymentOperationException(400, "CARD_REQUIRED", "Card details are required.");
        }

        var number = Regex.Replace(card.Number ?? string.Empty, @"[\s\-]", string.Empty);
        if (!Regex.IsMatch(number, @"^[0-9]{13,19}$"))
        {
            throw new PaymentOperationException(400, "INVALID_CARD_NUMBER", "A valid card number is required.");
        }

        var securityCode = (card.SecurityCode ?? string.Empty).Trim();
        if (!Regex.IsMatch(securityCode, @"^[0-9]{3,4}$"))
        {
            throw new PaymentOperationException(400, "INVALID_SECURITY_CODE", "A valid card security code is required.");
        }

        var expiry = NormalizeExpiry(card);
        var name = string.IsNullOrWhiteSpace(card.Name) ? "Cardholder" : card.Name.Trim();

        return new PayPalCardDetails
        {
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            Name = name,
            BillingAddress = BuildBillingAddress(card, order)
        };
    }

    private static string NormalizeExpiry(CardDetailsCommand card)
    {
        string? raw = card.Expiry?.Trim();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            raw = raw.Replace('/', '-');
            var m = Regex.Match(raw, @"^(?<a>\d{1,2})-(?<b>\d{2,4})$");
            if (m.Success)
            {
                var month = int.Parse(m.Groups["a"].Value, CultureInfo.InvariantCulture);
                var year = int.Parse(m.Groups["b"].Value, CultureInfo.InvariantCulture);
                if (year < 100) year += 2000;
                if (month is >= 1 and <= 12)
                {
                    return $"{year:D4}-{month:D2}";
                }
            }

            m = Regex.Match(raw, @"^(?<y>\d{4})-(?<m>\d{1,2})$");
            if (m.Success)
            {
                var year = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
                var month = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
                if (month is >= 1 and <= 12)
                {
                    return $"{year:D4}-{month:D2}";
                }
            }

            m = Regex.Match(raw, @"^(?<y>\d{4})(?<m>\d{2})$");
            if (m.Success)
            {
                var year = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
                var month = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
                if (month is >= 1 and <= 12)
                {
                    return $"{year:D4}-{month:D2}";
                }
            }
        }

        if (card.ExpiryMonth is >= 1 and <= 12 && card.ExpiryYear is > 0)
        {
            var year = card.ExpiryYear.Value;
            if (year < 100) year += 2000;
            return $"{year:D4}-{card.ExpiryMonth.Value:D2}";
        }

        throw new PaymentOperationException(400, "INVALID_CARD_EXPIRY",
            "A valid card expiry in YYYY-MM (or MM/YYYY) format is required.");
    }

    private static PayPalAddress BuildBillingAddress(CardDetailsCommand card, Order? order)
    {
        var street = FirstNonEmpty(card.AddressLine1, order?.ShipToAddress?.Street, "123 Main St");
        var city = FirstNonEmpty(card.AdminArea2, order?.ShipToAddress?.City, "San Francisco");
        var state = FirstNonEmpty(card.AdminArea1, order?.ShipToAddress?.State, "CA");
        var postal = FirstNonEmpty(card.PostalCode, order?.ShipToAddress?.ZipCode, "94105");
        var country = FirstNonEmpty(card.CountryCode, order?.ShipToAddress?.Country, "US");
        country = NormalizeCountryCode(country);

        return new PayPalAddress
        {
            AddressLine1 = street,
            AdminArea1 = state,
            AdminArea2 = city,
            PostalCode = postal,
            CountryCode = country
        };
    }

    private static string NormalizeCountryCode(string country)
    {
        country = country.Trim();
        if (country.Length == 2)
        {
            return country.ToUpperInvariant();
        }

        if (country.Contains("United States", StringComparison.OrdinalIgnoreCase) ||
            country.Equals("USA", StringComparison.OrdinalIgnoreCase))
        {
            return "US";
        }

        return "US";
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))!.Trim();

    private static Address DefaultShippingAddress() =>
        new("123 Main St", "San Francisco", "CA", "US", "94105");

    private static decimal RoundMoney(decimal value) =>
        decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    private static string BuildInvoiceId(int orderId) => $"ESHOP-{orderId}";

    private static string BuildCustomId(int orderId) => $"order-{orderId}";

    private static string BuildPayPalRequestId(string prefix, string scope, string key)
    {
        var safe = new string((key ?? string.Empty)
            .Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')
            .ToArray());
        if (string.IsNullOrEmpty(safe))
        {
            safe = "key";
        }

        var combined = $"{prefix}-{scope}-{safe}";
        if (combined.Length <= 100)
        {
            return combined;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key ?? string.Empty))).ToLowerInvariant();
        return $"{prefix}-{scope}-{hash[..32]}";
    }

    private static bool OrderTouchesRange(Order order, DateTimeOffset from, DateTimeOffset to)
    {
        if (order.OrderDate >= from && order.OrderDate <= to) return true;
        if (order.AuthorizedAt >= from && order.AuthorizedAt <= to) return true;
        if (order.CapturedAt >= from && order.CapturedAt <= to) return true;
        return order.Refunds.Any(r => r.CreatedAt >= from && r.CreatedAt <= to);
    }

    private static bool HasPaymentActivity(Order order) =>
        !string.IsNullOrWhiteSpace(order.AuthorizationId) ||
        !string.IsNullOrWhiteSpace(order.CaptureId) ||
        order.Refunds.Count > 0;

    private static Order? FindMatchingOrder(PayPalTransaction transaction, IEnumerable<Order> orders)
    {
        var orderList = orders as IList<Order> ?? orders.ToList();
        var txIds = new[] { transaction.TransactionId, transaction.ReferenceId }
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (txIds.Count > 0)
        {
            var byPayPalId = orderList.FirstOrDefault(o =>
                (!string.IsNullOrWhiteSpace(o.PayPalOrderId) && txIds.Contains(o.PayPalOrderId)) ||
                (!string.IsNullOrWhiteSpace(o.AuthorizationId) && txIds.Contains(o.AuthorizationId)) ||
                (!string.IsNullOrWhiteSpace(o.CaptureId) && txIds.Contains(o.CaptureId)) ||
                o.Refunds.Any(r => txIds.Contains(r.PayPalRefundId)));
            if (byPayPalId != null)
            {
                return byPayPalId;
            }
        }

        var byReference = orderList.FirstOrDefault(o =>
            !string.IsNullOrWhiteSpace(o.PaymentReference) &&
            (string.Equals(o.PaymentReference, transaction.InvoiceId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(o.PaymentReference, transaction.CustomField, StringComparison.OrdinalIgnoreCase)));
        if (byReference != null)
        {
            return byReference;
        }

        var candidateIds = new List<int>();
        TryParseOrderReference(transaction.InvoiceId, candidateIds);
        TryParseOrderReference(transaction.CustomField, candidateIds);

        foreach (var id in candidateIds)
        {
            var match = orderList.FirstOrDefault(o =>
                o.Id == id && string.IsNullOrWhiteSpace(o.PaymentReference));
            if (match != null)
            {
                return match;
            }
        }

        return null;
    }

    private static void TryParseOrderReference(string? value, List<int> ids)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var text = value.Trim();
        foreach (var prefix in new[] { "ESHOP-", "ORDER-", "ORDER_", "order-", "order_", "eshop-" })
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                text = text[prefix.Length..];
                break;
            }
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            ids.Add(id);
        }
    }
}



