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
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();
    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "HUF", "JPY", "KMF", "KRW", "MGA",
        "PYG", "RWF", "TWD", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
    };

    private readonly IRepository<Order> _orderRepository;
    private readonly IRepository<CatalogItem> _catalogItemRepository;
    private readonly IRepository<Payment> _paymentRepository;
    private readonly IRepository<PaymentRefund> _paymentRefundRepository;
    private readonly IRepository<PaymentMethod> _paymentMethodRepository;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalOptions _payPalOptions;
    private readonly IAppLogger<PaymentService> _logger;

    public PaymentService(IRepository<Order> orderRepository,
        IRepository<CatalogItem> catalogItemRepository,
        IRepository<Payment> paymentRepository,
        IRepository<PaymentRefund> paymentRefundRepository,
        IRepository<PaymentMethod> paymentMethodRepository,
        IPayPalClient payPalClient,
        PayPalOptions payPalOptions,
        IAppLogger<PaymentService> logger)
    {
        _orderRepository = orderRepository;
        _catalogItemRepository = catalogItemRepository;
        _paymentRepository = paymentRepository;
        _paymentRefundRepository = paymentRefundRepository;
        _paymentMethodRepository = paymentMethodRepository;
        _payPalClient = payPalClient;
        _payPalOptions = payPalOptions;
        _logger = logger;
    }

    public async Task<OrderSummary> CreateOrderAsync(string username, CreateOrderInput input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ForbiddenException("A signed-in shopper identity is required.");
        }
        if (input?.Items == null || input.Items.Count == 0)
        {
            throw new ValidationException("At least one catalog item is required to place an order.");
        }

        var groupedItems = new Dictionary<int, int>();
        foreach (var item in input.Items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new ValidationException("catalogItemId must be a positive integer.");
            }
            if (item.Quantity <= 0)
            {
                throw new ValidationException("quantity must be a positive integer.");
            }
            groupedItems[item.CatalogItemId] = groupedItems.TryGetValue(item.CatalogItemId, out var existing)
                ? checked(existing + item.Quantity)
                : item.Quantity;
        }

        var catalogItemIds = groupedItems.Keys.ToArray();
        var catalogItems = (await _catalogItemRepository.ListAsync(
                new CatalogItemsSpecification(catalogItemIds), cancellationToken))
            .ToDictionary(c => c.Id);

        var missingIds = catalogItemIds.Where(id => !catalogItems.ContainsKey(id)).ToList();
        if (missingIds.Count > 0)
        {
            throw new ValidationException($"Catalog item(s) not found: {string.Join(", ", missingIds)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var entry in groupedItems)
        {
            var catalogItem = catalogItems[entry.Key];
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, entry.Value));
        }

        var address = BuildAddress(input.ShipToAddress);
        var order = new Order(username, address, orderItems);
        order = await _orderRepository.AddAsync(order, cancellationToken);

        var currency = GetConfiguredCurrency();
        var total = NormalizeAmount(order.Total(), currency);
        if (total <= 0m)
        {
            throw new ValidationException("Order total must be greater than zero.");
        }

        var payment = Payment.CreateAwaiting(order.Id, total, currency);
        payment = await _paymentRepository.AddAsync(payment, cancellationToken);

        _logger.LogInformation("Created order {OrderId} for {Buyer} totaling {Amount} {Currency}.",
            order.Id, username, total, currency);

        return BuildOrderSummary(order, payment, Array.Empty<PaymentRefund>());
    }

    public async Task<OrderSummary> PayOrderAsync(string username, int orderId, PayOrderInput input,
        CancellationToken cancellationToken = default)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await _orderRepository.FirstOrDefaultAsync(
                new OrderByIdWithItemsSpecification(orderId), cancellationToken);
            if (order == null || !string.Equals(order.BuyerId, username, StringComparison.Ordinal))
            {
                throw new NotFoundException($"Order {orderId} was not found.");
            }

            var payment = await GetOrCreatePaymentAsync(order, cancellationToken);
            var refunds = await _paymentRefundRepository.ListAsync(
                new PaymentRefundsByPaymentIdSpecification(payment.Id), cancellationToken);

            if (payment.Status is PaymentStatus.Authorized or PaymentStatus.Captured
                or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                return BuildOrderSummary(order, payment, refunds);
            }
            if (payment.Status == PaymentStatus.Cancelled)
            {
                throw new ConflictException($"Order {orderId} has been cancelled and can no longer be paid.");
            }
            if (order.FulfillmentStatus != FulfillmentStatus.NotFulfilled)
            {
                throw new ConflictException($"Order {orderId} is no longer awaiting payment.");
            }

            PayPalCardDetails? card = null;
            string? vaultId = null;
            string? storedCredentialUsage = null;

            if (input?.PaymentMethodId.HasValue == true)
            {
                var method = await _paymentMethodRepository.FirstOrDefaultAsync(
                    new PaymentMethodByIdAndOwnerSpecification(input.PaymentMethodId.Value, username),
                    cancellationToken);
                if (method == null)
                {
                    throw new NotFoundException($"Payment method {input.PaymentMethodId.Value} was not found.");
                }
                if (string.IsNullOrWhiteSpace(method.CardId))
                {
                    throw new ConflictException("The saved payment method is no longer usable.");
                }
                vaultId = method.CardId;
                storedCredentialUsage = "SUBSEQUENT";
            }
            else if (input?.Card != null)
            {
                card = input.Card;
                NormalizeAndValidateCard(card);
            }
            else
            {
                throw new ValidationException("Either card details or paymentMethodId is required.");
            }

            var currency = payment.Currency;
            var amount = FormatAmount(payment.Amount, currency);
            var requestId = MakeRequestId("eshop-authorize", Guid.NewGuid().ToString("N"));
            var invoiceId = $"ESHOP-{orderId}-{Guid.NewGuid():N}";
            var customId = $"eshop-order-{orderId}-{Guid.NewGuid():N}";

            try
            {
                var result = await _payPalClient.CreateOrderAsync(
                    amount,
                    currency,
                    customId,
                    invoiceId,
                    card,
                    vaultId,
                    storedCredentialUsage,
                    requestId,
                    cancellationToken);

                if (result.Authorization == null)
                {
                    var detail = string.IsNullOrWhiteSpace(result.ApprovalLink)
                        ? $"PayPal returned order status {result.Status} without an authorization."
                        : $"PayPal returned order status {result.Status} and requires payer approval at {result.ApprovalLink}. Direct card authorization did not complete.";
                    throw new PaymentOperationException(
                        $"Order {orderId} could not be authorized. {detail}", 409);
                }

                var authorization = result.Authorization;
                payment.MarkAuthorized(result.OrderId, authorization.Id, authorization.Status,
                    authorization.ExpirationTime, DateTimeOffset.UtcNow, invoiceId, customId);
                await _paymentRepository.UpdateAsync(payment, cancellationToken);

                _logger.LogInformation("Authorized PayPal order {PayPalOrderId} for order {OrderId} with authorization {AuthorizationId}.",
                    result.OrderId, orderId, authorization.Id);

                return BuildOrderSummary(order, payment, refunds);
            }
            catch (PayPalApiException ex)
            {
                throw TranslatePayPalException(ex, $"authorize payment for order {orderId}");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OrderSummary> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await _orderRepository.FirstOrDefaultAsync(
                new OrderByIdWithItemsSpecification(orderId), cancellationToken);
            if (order == null)
            {
                throw new NotFoundException($"Order {orderId} was not found.");
            }

            var payment = await _paymentRepository.FirstOrDefaultAsync(
                new PaymentByOrderIdSpecification(orderId), cancellationToken);
            if (payment == null)
            {
                throw new ConflictException($"Order {orderId} has no payment record and cannot be fulfilled.");
            }

            var refunds = await _paymentRefundRepository.ListAsync(
                new PaymentRefundsByPaymentIdSpecification(payment.Id), cancellationToken);

            if (order.FulfillmentStatus == FulfillmentStatus.Fulfilled
                && payment.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                return BuildOrderSummary(order, payment, refunds);
            }
            if (order.FulfillmentStatus == FulfillmentStatus.Cancelled || payment.Status == PaymentStatus.Cancelled)
            {
                throw new ConflictException($"Order {orderId} has been cancelled and cannot be fulfilled.");
            }
            if (payment.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                if (order.FulfillmentStatus != FulfillmentStatus.Fulfilled)
                {
                    order.MarkFulfilled(DateTimeOffset.UtcNow);
                    await _orderRepository.UpdateAsync(order, cancellationToken);
                }
                return BuildOrderSummary(order, payment, refunds);
            }
            if (payment.Status != PaymentStatus.Authorized || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                throw new ConflictException(
                    $"Order {orderId} is not authorized (payment status: {payment.Status}) and cannot be fulfilled.");
            }

            var currency = payment.Currency;
            var amount = FormatAmount(payment.Amount, currency);
            var authorizationId = payment.AuthorizationId!;
            var reauthorized = false;

            try
            {
                PayPalAuthorizationInfo authorization;
                try
                {
                    authorization = await _payPalClient.GetAuthorizationAsync(authorizationId, cancellationToken);
                }
                catch (PayPalApiException ex) when (IsExpiredIssue(ex) || ex.PayPalStatusCode == HttpStatusCode.NotFound)
                {
                    authorizationId = await RenewAuthorizationAsync(payment, authorizationId, amount, currency,
                        cancellationToken);
                    reauthorized = true;
                    authorization = new PayPalAuthorizationInfo
                    {
                        Id = authorizationId,
                        Status = payment.AuthorizationStatus ?? "CREATED",
                        ExpirationTime = payment.AuthorizationExpiresAt
                    };
                }

                if (IsVoidedOrUnusable(authorization.Status))
                {
                    throw new PaymentOperationException(
                        $"PayPal authorization {authorizationId} for order {orderId} is {authorization.Status} and cannot be captured. " +
                        "The order was not fulfilled; cancel the order and ask the shopper to pay again, or issue a refund if funds were captured.", 409);
                }

                if (IsStale(authorization, payment))
                {
                    authorizationId = await RenewAuthorizationAsync(payment, authorizationId, amount, currency,
                        cancellationToken);
                    reauthorized = true;
                }
                else
                {
                    payment.UpdateAuthorization(authorization.Id, authorization.Status,
                        authorization.ExpirationTime ?? payment.AuthorizationExpiresAt,
                        payment.AuthorizedAt ?? DateTimeOffset.UtcNow);
                    await _paymentRepository.UpdateAsync(payment, cancellationToken);
                }

                PayPalCaptureInfo capture;
                while (true)
                {
                    try
                    {
                        capture = await _payPalClient.CaptureAuthorizationAsync(
                            authorizationId, amount, currency,
                            MakeRequestId("eshop-capture", authorizationId), cancellationToken);
                        break;
                    }
                    catch (PayPalApiException ex) when (IsExpiredIssue(ex) && !reauthorized)
                    {
                        authorizationId = await RenewAuthorizationAsync(payment, authorizationId, amount, currency,
                            cancellationToken);
                        reauthorized = true;
                    }
                }

                if (!string.Equals(capture.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(capture.Status, "PENDING", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PaymentOperationException(
                        $"PayPal capture {capture.Id} for order {orderId} returned status {capture.Status}. The order was not fulfilled.", 409);
                }

                var capturedAmount = NormalizeAmount(capture.GrossAmount ?? capture.Amount, currency);
                var now = DateTimeOffset.UtcNow;
                payment.MarkCaptured(capture.Id, capture.Status, capturedAmount, capture.PayPalFee,
                    capture.NetAmount, now);
                order.MarkFulfilled(now);
                await _paymentRepository.UpdateAsync(payment, cancellationToken);
                await _orderRepository.UpdateAsync(order, cancellationToken);

                _logger.LogInformation(
                    "Captured PayPal capture {CaptureId} for order {OrderId}: gross {Gross}, fee {Fee}, net {Net}.",
                    capture.Id, orderId, capturedAmount, capture.PayPalFee, capture.NetAmount);

                return BuildOrderSummary(order, payment, refunds);
            }
            catch (PaymentOperationException)
            {
                throw;
            }
            catch (PayPalApiException ex)
            {
                throw TranslatePayPalException(ex, $"capture payment for order {orderId}");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OrderSummary> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await _orderRepository.FirstOrDefaultAsync(
                new OrderByIdWithItemsSpecification(orderId), cancellationToken);
            if (order == null)
            {
                throw new NotFoundException($"Order {orderId} was not found.");
            }

            var payment = await _paymentRepository.FirstOrDefaultAsync(
                new PaymentByOrderIdSpecification(orderId), cancellationToken);
            var refunds = payment == null
                ? Array.Empty<PaymentRefund>()
                : (await _paymentRefundRepository.ListAsync(
                    new PaymentRefundsByPaymentIdSpecification(payment.Id), cancellationToken)).ToArray();

            if (order.FulfillmentStatus == FulfillmentStatus.Cancelled
                || payment?.Status == PaymentStatus.Cancelled)
            {
                return BuildOrderSummary(order, payment, refunds);
            }
            if (order.FulfillmentStatus == FulfillmentStatus.Fulfilled
                || payment?.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                throw new ConflictException(
                    $"Order {orderId} has already been fulfilled or captured and cannot be cancelled. Use the refunds endpoint instead.");
            }

            if (payment != null && payment.Status == PaymentStatus.Authorized
                && !string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                try
                {
                    await _payPalClient.VoidAuthorizationAsync(
                        payment.AuthorizationId!,
                        MakeRequestId("eshop-void", payment.AuthorizationId!),
                        cancellationToken);
                }
                catch (PayPalApiException ex) when (ex.HasIssue("AUTHORIZATION_ALREADY_VOIDED")
                    || ex.PayPalStatusCode == HttpStatusCode.NotFound)
                {
                    _logger.LogWarning("PayPal authorization {AuthorizationId} for order {OrderId} was already voided.",
                        payment.AuthorizationId, orderId);
                }
                catch (PayPalApiException ex)
                {
                    throw TranslatePayPalException(ex, $"cancel order {orderId}");
                }
            }

            var now = DateTimeOffset.UtcNow;
            if (payment != null)
            {
                payment.MarkCancelled(now);
                await _paymentRepository.UpdateAsync(payment, cancellationToken);
            }
            order.MarkCancelled(now);
            await _orderRepository.UpdateAsync(order, cancellationToken);

            _logger.LogInformation("Cancelled order {OrderId}.", orderId);
            return BuildOrderSummary(order, payment, refunds);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<RefundResult> RefundOrderAsync(string username, int orderId, RefundOrderInput input,
        CancellationToken cancellationToken = default)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await _orderRepository.FirstOrDefaultAsync(
                new OrderByIdWithItemsSpecification(orderId), cancellationToken);
            if (order == null || !string.Equals(order.BuyerId, username, StringComparison.Ordinal))
            {
                throw new NotFoundException($"Order {orderId} was not found.");
            }

            var payment = await _paymentRepository.FirstOrDefaultAsync(
                new PaymentByOrderIdSpecification(orderId), cancellationToken);
            if (payment == null)
            {
                throw new ConflictException($"Order {orderId} has no payment record.");
            }

            var refunds = await _paymentRefundRepository.ListAsync(
                new PaymentRefundsByPaymentIdSpecification(payment.Id), cancellationToken);

            var idempotencyKey = input?.IdempotencyKey?.Trim();
            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                throw new ValidationException("An idempotency key is required for refunds.");
            }
            if (idempotencyKey.Length > 200)
            {
                throw new ValidationException("The idempotency key must be 200 characters or fewer.");
            }

            var existing = refunds.FirstOrDefault(r =>
                string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (existing != null)
            {
                return BuildRefundResult(existing, payment);
            }

            if (payment.Status != PaymentStatus.Captured && payment.Status != PaymentStatus.PartiallyRefunded)
            {
                throw new ConflictException(
                    $"Order {orderId} payment is {payment.Status}; only captured payments can be refunded.");
            }
            if (string.IsNullOrWhiteSpace(payment.CaptureId))
            {
                throw new ConflictException($"Order {orderId} has no PayPal capture id to refund.");
            }

            var currency = payment.Currency;
            var captured = NormalizeAmount(payment.CapturedAmount ?? payment.Amount, currency);
            var remaining = Math.Round(captured - payment.RefundedAmount, 2, MidpointRounding.AwayFromZero);
            if (remaining <= 0m)
            {
                throw new ConflictException($"Order {orderId} has already been fully refunded.");
            }

            decimal requestedAmount;
            if (input?.Amount.HasValue == true)
            {
                requestedAmount = NormalizeAmount(input.Amount.Value, currency);
                if (requestedAmount <= 0m)
                {
                    throw new ValidationException("Refund amount must be greater than zero.");
                }
                if (requestedAmount > remaining + 0.0001m)
                {
                    throw new ValidationException(
                        $"Refund amount {FormatAmount(requestedAmount, currency)} {currency} exceeds the remaining refundable amount " +
                        $"{FormatAmount(remaining, currency)} {currency}.");
                }
            }
            else
            {
                requestedAmount = remaining;
            }

            try
            {
                var result = await _payPalClient.RefundCaptureAsync(
                    payment.CaptureId!,
                    FormatAmount(requestedAmount, currency),
                    currency,
                    MakeRequestId("eshop-refund", $"{payment.CaptureId}|{idempotencyKey}"),
                    payment.PayPalCustomId ?? $"eshop-order-{orderId}",
                    input?.Reason,
                    cancellationToken);

                var actualAmount = result.Amount > 0m
                    ? NormalizeAmount(result.Amount, currency)
                    : requestedAmount;
                if (actualAmount > remaining + 0.0001m)
                {
                    actualAmount = remaining;
                }

                var refundEntity = new PaymentRefund(
                    payment.Id,
                    orderId,
                    result.Id,
                    actualAmount,
                    currency,
                    idempotencyKey,
                    string.IsNullOrWhiteSpace(result.Status) ? "COMPLETED" : result.Status,
                    input?.Reason);
                refundEntity = await _paymentRefundRepository.AddAsync(refundEntity, cancellationToken);

                payment.ApplyRefund(actualAmount, DateTimeOffset.UtcNow);
                await _paymentRepository.UpdateAsync(payment, cancellationToken);

                _logger.LogInformation(
                    "Refunded {Amount} {Currency} on order {OrderId} (PayPal refund {RefundId}, status {Status}).",
                    actualAmount, currency, orderId, result.Id, result.Status);

                return BuildRefundResult(refundEntity, payment);
            }
            catch (PayPalApiException ex)
            {
                throw TranslatePayPalException(ex, $"refund payment for order {orderId}");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<OrderSummary>> GetMyOrdersAsync(string username,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ForbiddenException("A signed-in shopper identity is required.");
        }

        var orders = await _orderRepository.ListAsync(
            new OrdersByBuyerWithItemsSpecification(username), cancellationToken);
        var payments = await _paymentRepository.ListAsync(cancellationToken);
        var refunds = await _paymentRefundRepository.ListAsync(cancellationToken);

        var paymentsByOrder = payments
            .GroupBy(p => p.OrderId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.Id).First());
        var refundsByPayment = refunds
            .GroupBy(r => r.PaymentId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PaymentRefund>)g.OrderBy(r => r.CreatedAt).ToList());

        var result = new List<OrderSummary>();
        foreach (var order in orders)
        {
            paymentsByOrder.TryGetValue(order.Id, out var payment);
            IReadOnlyList<PaymentRefund> orderRefunds = Array.Empty<PaymentRefund>();
            if (payment != null)
            {
                refundsByPayment.TryGetValue(payment.Id, out orderRefunds);
            }
            result.Add(BuildOrderSummary(order, payment, orderRefunds ?? Array.Empty<PaymentRefund>()));
        }
        return result;
    }

    public async Task<SavedCardSummary> SavePaymentMethodAsync(string username, PayPalCardDetails card,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ForbiddenException("A signed-in shopper identity is required.");
        }
        if (card == null)
        {
            throw new ValidationException("Card details are required.");
        }

        NormalizeAndValidateCard(card);

        try
        {
            var token = await _payPalClient.CreatePaymentTokenAsync(
                card,
                MakeRequestId("eshop-vault", Guid.NewGuid().ToString("N")),
                cancellationToken);

            var last4 = token.Last4 ?? card.Number[^Math.Min(4, card.Number.Length)..];
            var brand = token.Brand;
            var expiry = token.Expiry ?? card.Expiry;
            var cardholderName = token.CardholderName ?? card.Name;
            var alias = BuildCardAlias(brand, last4);

            var paymentMethod = PaymentMethod.Create(username, token.Id, last4, brand, expiry,
                cardholderName, alias);
            paymentMethod = await _paymentMethodRepository.AddAsync(paymentMethod, cancellationToken);

            _logger.LogInformation("Saved PayPal payment token {PaymentMethodId} for {Owner} ({Brand} ending {Last4}).",
                paymentMethod.Id, username, brand, last4);

            return BuildSavedCardSummary(paymentMethod);
        }
        catch (PayPalApiException ex)
        {
            throw TranslatePayPalException(ex, "save the card with PayPal");
        }
    }

    public async Task<IReadOnlyList<SavedCardSummary>> GetPaymentMethodsAsync(string username,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ForbiddenException("A signed-in shopper identity is required.");
        }

        var methods = await _paymentMethodRepository.ListAsync(
            new PaymentMethodsByOwnerSpecification(username), cancellationToken);
        return methods.Select(BuildSavedCardSummary).ToList();
    }

    public async Task<bool> DeletePaymentMethodAsync(string username, int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ForbiddenException("A signed-in shopper identity is required.");
        }

        var method = await _paymentMethodRepository.FirstOrDefaultAsync(
            new PaymentMethodByIdAndOwnerSpecification(paymentMethodId, username), cancellationToken);
        if (method == null)
        {
            throw new NotFoundException($"Payment method {paymentMethodId} was not found.");
        }

        if (!string.IsNullOrWhiteSpace(method.CardId))
        {
            try
            {
                await _payPalClient.DeletePaymentTokenAsync(
                    method.CardId!,
                    MakeRequestId("eshop-vault-delete", method.CardId!),
                    cancellationToken);
            }
            catch (PayPalApiException ex) when (ex.PayPalStatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogWarning("PayPal payment token for payment method {PaymentMethodId} was already removed.",
                    paymentMethodId);
            }
            catch (PayPalApiException ex)
            {
                _logger.LogWarning(
                    "PayPal payment token deletion for payment method {PaymentMethodId} failed ({Issue}); removing locally so it cannot be used.",
                    paymentMethodId, ex.Issue ?? ex.ErrorName);
            }
        }

        method.MarkDeleted();
        await _paymentMethodRepository.UpdateAsync(method, cancellationToken);
        _logger.LogInformation("Deleted payment method {PaymentMethodId} for {Owner}.", paymentMethodId, username);
        return true;
    }

    public async Task<ReconciliationResult> GetReconciliationAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (to <= from)
        {
            throw new ValidationException("'to' must be later than 'from'.");
        }

        var searchResult = await _payPalClient.SearchTransactionsAsync(from, to, cancellationToken);
        var orders = await _orderRepository.ListAsync(new AllOrdersWithItemsSpecification(), cancellationToken);
        var payments = await _paymentRepository.ListAsync(cancellationToken);
        var refunds = await _paymentRefundRepository.ListAsync(cancellationToken);

        var ordersById = orders.ToDictionary(o => o.Id);
        var paymentsByOrderId = payments
            .GroupBy(p => p.OrderId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.Id).First());
        var refundsByOrderId = refunds
            .GroupBy(r => r.OrderId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var payPalIdToOrderId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var payment in payments)
        {
            AddId(payPalIdToOrderId, payment.PayPalOrderId, payment.OrderId);
            AddId(payPalIdToOrderId, payment.PayPalInvoiceId, payment.OrderId);
            AddId(payPalIdToOrderId, payment.PayPalCustomId, payment.OrderId);
            AddId(payPalIdToOrderId, payment.AuthorizationId, payment.OrderId);
            AddId(payPalIdToOrderId, payment.CaptureId, payment.OrderId);
        }
        foreach (var refund in refunds)
        {
            AddId(payPalIdToOrderId, refund.PayPalRefundId, refund.OrderId);
        }

        var matchedTransactionIdsByOrder = new Dictionary<int, List<string>>();
        var reportTransactions = new List<ReconciliationTransaction>();

        foreach (var transaction in searchResult.Transactions)
        {
            int? matchedOrderId = null;
            var candidateIds = new[]
            {
                transaction.TransactionId,
                transaction.PayPalReferenceId,
                transaction.CustomField,
                transaction.InvoiceId
            };

            foreach (var candidate in candidateIds)
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                if (payPalIdToOrderId.TryGetValue(candidate, out var mappedOrderId)
                    && ordersById.ContainsKey(mappedOrderId))
                {
                    matchedOrderId = mappedOrderId;
                    break;
                }
            }

            var item = new ReconciliationTransaction
            {
                TransactionId = transaction.TransactionId,
                EventCode = transaction.EventCode,
                Status = transaction.Status,
                Amount = transaction.Amount,
                Currency = transaction.Currency,
                FeeAmount = transaction.FeeAmount,
                FeeCurrency = transaction.FeeCurrency,
                TransactionDate = transaction.InitiationDate ?? transaction.UpdatedDate,
                InvoiceId = transaction.InvoiceId,
                CustomField = transaction.CustomField,
                PayPalReferenceId = transaction.PayPalReferenceId,
                PayPalReferenceIdType = transaction.PayPalReferenceIdType,
                InstrumentType = transaction.InstrumentType,
                InstrumentSubType = transaction.InstrumentSubType,
                MatchedOrderId = matchedOrderId,
                MatchStatus = matchedOrderId.HasValue ? "Matched" : "PayPalOnly"
            };
            reportTransactions.Add(item);

            if (matchedOrderId.HasValue)
            {
                if (!matchedTransactionIdsByOrder.TryGetValue(matchedOrderId.Value, out var list))
                {
                    list = new List<string>();
                    matchedTransactionIdsByOrder[matchedOrderId.Value] = list;
                }
                list.Add(transaction.TransactionId);
            }
        }

        var reportOrders = new List<ReconciliationOrder>();
        foreach (var order in orders)
        {
            paymentsByOrderId.TryGetValue(order.Id, out var payment);
            refundsByOrderId.TryGetValue(order.Id, out var orderRefunds);
            orderRefunds ??= new List<PaymentRefund>();
            matchedTransactionIdsByOrder.TryGetValue(order.Id, out var matchedIds);

            var hasMatchedTransactions = matchedIds != null && matchedIds.Count > 0;
            if (!hasMatchedTransactions)
            {
                if (!HasPaymentActivity(payment, orderRefunds))
                {
                    continue;
                }
                if (!IsInRange(order, payment, orderRefunds, from, to))
                {
                    continue;
                }
            }

            reportOrders.Add(new ReconciliationOrder
            {
                OrderId = order.Id,
                BuyerId = order.BuyerId,
                OrderDate = order.OrderDate,
                PaymentStatus = payment?.Status.ToString() ?? PaymentStatus.AwaitingPayment.ToString(),
                FulfillmentStatus = order.FulfillmentStatus.ToString(),
                Amount = payment?.Amount ?? order.Total(),
                Currency = payment?.Currency ?? string.Empty,
                PayPalOrderId = payment?.PayPalOrderId,
                AuthorizationId = payment?.AuthorizationId,
                CaptureId = payment?.CaptureId,
                CapturedAmount = payment?.CapturedAmount,
                PayPalFee = payment?.PayPalFee,
                NetAmount = payment?.NetAmount,
                RefundedAmount = payment?.RefundedAmount ?? 0m,
                MatchStatus = hasMatchedTransactions ? "Matched" : "EshopOnly",
                MatchedTransactionIds = matchedIds ?? new List<string>()
            });
        }

        reportTransactions = reportTransactions
            .OrderBy(t => t.TransactionDate ?? DateTimeOffset.MinValue)
            .ThenBy(t => t.TransactionId)
            .ToList();
        reportOrders = reportOrders.OrderBy(o => o.OrderId).ToList();

        return new ReconciliationResult
        {
            From = from,
            To = to,
            Summary = new ReconciliationSummary
            {
                PayPalTransactionCount = reportTransactions.Count,
                EshopOrderCount = reportOrders.Count,
                MatchedCount = reportTransactions.Count(t => t.MatchStatus == "Matched"),
                PayPalOnlyCount = reportTransactions.Count(t => t.MatchStatus == "PayPalOnly"),
                EshopOnlyCount = reportOrders.Count(o => o.MatchStatus == "EshopOnly")
            },
            Transactions = reportTransactions,
            Orders = reportOrders
        };
    }

    private async Task<Payment> GetOrCreatePaymentAsync(Order order, CancellationToken cancellationToken)
    {
        var payment = await _paymentRepository.FirstOrDefaultAsync(
            new PaymentByOrderIdSpecification(order.Id), cancellationToken);
        if (payment != null)
        {
            return payment;
        }

        var currency = GetConfiguredCurrency();
        var total = NormalizeAmount(order.Total(), currency);
        payment = Payment.CreateAwaiting(order.Id, total, currency);
        return await _paymentRepository.AddAsync(payment, cancellationToken);
    }

    private async Task<string> RenewAuthorizationAsync(Payment payment, string authorizationId,
        string amount, string currency, CancellationToken cancellationToken)
    {
        try
        {
            var reauthorized = await _payPalClient.ReauthorizeAsync(
                authorizationId, amount, currency,
                MakeRequestId("eshop-reauthorize", authorizationId),
                cancellationToken);

            var newAuthorizationId = string.IsNullOrWhiteSpace(reauthorized.Id)
                ? authorizationId
                : reauthorized.Id;

            PayPalAuthorizationInfo? details = null;
            if (string.IsNullOrWhiteSpace(reauthorized.Status) || reauthorized.ExpirationTime == null)
            {
                try
                {
                    details = await _payPalClient.GetAuthorizationAsync(newAuthorizationId, cancellationToken);
                }
                catch (PayPalApiException)
                {
                    details = null;
                }
            }

            var status = details?.Status ?? reauthorized.Status;
            if (string.IsNullOrWhiteSpace(status)) status = "CREATED";
            var expiresAt = details?.ExpirationTime ?? reauthorized.ExpirationTime;

            payment.UpdateAuthorization(newAuthorizationId, status, expiresAt, DateTimeOffset.UtcNow);
            await _paymentRepository.UpdateAsync(payment, cancellationToken);

            _logger.LogInformation(
                "Reauthorized PayPal authorization {OldAuthorizationId} as {NewAuthorizationId} for order {OrderId}.",
                authorizationId, newAuthorizationId, payment.OrderId);

            return newAuthorizationId;
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(
                $"PayPal authorization {authorizationId} for order {payment.OrderId} has expired and could not be renewed " +
                $"automatically (PayPal: {ex.Issue ?? ex.ErrorName}: {ex.Description ?? ex.ErrorName}). " +
                "The order cannot be fulfilled with this authorization. Cancel the order and ask the shopper to pay again, " +
                "or contact PayPal support if funds may already be held.", 409);
        }
    }

    private static bool IsStale(PayPalAuthorizationInfo authorization, Payment payment)
    {
        if (!string.IsNullOrWhiteSpace(authorization.Status)
            && authorization.Status.Equals("EXPIRED", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var now = DateTimeOffset.UtcNow;
        var effectiveExpiry = authorization.ExpirationTime ?? payment.AuthorizationExpiresAt;
        return effectiveExpiry.HasValue && effectiveExpiry.Value <= now;
    }

    private static bool IsVoidedOrUnusable(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return false;
        return status.Equals("VOIDED", StringComparison.OrdinalIgnoreCase)
            || status.Equals("CAPTURED", StringComparison.OrdinalIgnoreCase)
            || status.Equals("DENIED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExpiredIssue(PayPalApiException ex)
    {
        return ex.HasIssue("AUTHORIZATION_EXPIRED", "ORDER_EXPIRED", "AUTHORIZATION_VOIDED",
            "AUTHORIZATION_ALREADY_CAPTURED", "AUTHORIZATION_EXPIRED_OR_VOIDED");
    }

    private static PaymentOperationException TranslatePayPalException(PayPalApiException ex, string action)
    {
        var issue = ex.Issue ?? ex.ErrorName;
        var description = ex.Description ?? ex.ErrorName;

        if (ex.HasIssue("INSTRUMENT_DECLINED", "CARD_DECLINED", "DECLINED", "INVALID_CARD_NUMBER",
                "INVALID_EXPIRY_DATE", "INVALID_SECURITY_CODE", "CVV2_FAILURE", "AVS_CHECK_FAILED",
                "PAYER_ACTION_REQUIRED", "3DS_AUTHENTICATION_REQUIRED", "PAYMENT_SOURCE_CANNOT_BE_USED",
                "CARD_EXPIRED", "UNPROCESSABLE_ENTITY"))
        {
            return new PaymentOperationException(
                $"PayPal could not {action}: {issue}: {description}.", 422);
        }
        if (ex.PayPalStatusCode == HttpStatusCode.NotFound)
        {
            return new PaymentOperationException(
                $"PayPal could not {action}: the referenced PayPal resource was not found ({issue}).", 404);
        }
        if (ex.PayPalStatusCode == HttpStatusCode.Unauthorized || ex.PayPalStatusCode == HttpStatusCode.Forbidden)
        {
            return new PaymentOperationException(
                $"PayPal rejected the configured credentials while trying to {action}. " +
                "Check PayPal:ClientId, PayPal:ClientSecret, and the merchant account's enabled capabilities.", 502);
        }
        return new PaymentOperationException(
            $"PayPal failed to {action}: {issue}: {description}.", 502);
    }

    private OrderSummary BuildOrderSummary(Order order, Payment? payment,
        IReadOnlyList<PaymentRefund>? refunds)
    {
        refunds ??= Array.Empty<PaymentRefund>();
        var currency = payment?.Currency ?? string.Empty;
        var total = payment?.Amount
            ?? (string.IsNullOrWhiteSpace(currency) ? order.Total() : NormalizeAmount(order.Total(), currency));
        var captured = payment?.CapturedAmount
            ?? (payment?.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded
                ? total
                : null);
        var refunded = payment?.RefundedAmount ?? 0m;
        var refundable = captured.HasValue
            ? Math.Max(0m, Math.Round(captured.Value - refunded, 2, MidpointRounding.AwayFromZero))
            : 0m;

        return new OrderSummary
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            OrderDate = order.OrderDate,
            Total = total,
            Currency = currency,
            PaymentStatus = payment?.Status.ToString() ?? PaymentStatus.AwaitingPayment.ToString(),
            FulfillmentStatus = order.FulfillmentStatus.ToString(),
            PayPalOrderId = payment?.PayPalOrderId,
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            AuthorizationExpiresAt = payment?.AuthorizationExpiresAt,
            CaptureId = payment?.CaptureId,
            CaptureStatus = payment?.CaptureStatus,
            CapturedAmount = payment?.CapturedAmount,
            PayPalFee = payment?.PayPalFee,
            NetAmount = payment?.NetAmount,
            RefundedAmount = refunded,
            RefundableAmount = refundable,
            Items = order.OrderItems.Select(oi => new OrderItemSummary
            {
                CatalogItemId = oi.ItemOrdered.CatalogItemId,
                ProductName = oi.ItemOrdered.ProductName,
                UnitPrice = oi.UnitPrice,
                Quantity = oi.Units
            }).ToList(),
            Refunds = refunds.Select(r => new RefundSummary
            {
                RefundId = r.Id,
                PayPalRefundId = r.PayPalRefundId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                Reason = r.Reason,
                CreatedAt = r.CreatedAt
            }).ToList()
        };
    }

    private static RefundResult BuildRefundResult(PaymentRefund refund, Payment payment)
    {
        var captured = payment.CapturedAmount ?? payment.Amount;
        return new RefundResult
        {
            RefundId = refund.Id,
            PayPalRefundId = refund.PayPalRefundId,
            OrderId = refund.OrderId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            PaymentStatus = payment.Status.ToString(),
            RefundedTotal = payment.RefundedAmount,
            RemainingRefundable = Math.Max(0m,
                Math.Round(captured - payment.RefundedAmount, 2, MidpointRounding.AwayFromZero)),
            CreatedAt = refund.CreatedAt
        };
    }

    private static SavedCardSummary BuildSavedCardSummary(PaymentMethod method)
    {
        return new SavedCardSummary
        {
            PaymentMethodId = method.Id,
            Brand = method.Brand,
            Last4 = method.Last4,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            Alias = method.Alias,
            CreatedAt = method.CreatedAt
        };
    }

    private static Address BuildAddress(AddressInput? input)
    {
        static string ValueOrFallback(string? value) =>
            string.IsNullOrWhiteSpace(value) ? "N/A" : value.Trim();

        return new Address(
            ValueOrFallback(input?.Street),
            ValueOrFallback(input?.City),
            string.IsNullOrWhiteSpace(input?.State) ? string.Empty : input.State.Trim(),
            ValueOrFallback(input?.Country),
            ValueOrFallback(input?.ZipCode));
    }

    private static void NormalizeAndValidateCard(PayPalCardDetails card)
    {
        var number = new string((card.Number ?? string.Empty)
            .Where(char.IsDigit)
            .ToArray());
        if (number.Length < 13 || number.Length > 19)
        {
            throw new ValidationException("Card number must contain between 13 and 19 digits.");
        }
        card.Number = number;

        card.Name = (card.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(card.Name))
        {
            throw new ValidationException("Cardholder name is required.");
        }

        card.Expiry = NormalizeExpiry(card.Expiry);

        var securityCode = (card.SecurityCode ?? string.Empty).Trim();
        if (securityCode.Length < 3 || securityCode.Length > 4 || !securityCode.All(char.IsDigit))
        {
            throw new ValidationException("Card security code must be 3 or 4 digits.");
        }
        card.SecurityCode = securityCode;

        if (card.BillingAddress != null)
        {
            card.BillingAddress.CountryCode = card.BillingAddress.CountryCode?.Trim().ToUpperInvariant();
            card.BillingAddress.AddressLine1 = card.BillingAddress.AddressLine1?.Trim();
            card.BillingAddress.AddressLine2 = card.BillingAddress.AddressLine2?.Trim();
            card.BillingAddress.AdminArea1 = card.BillingAddress.AdminArea1?.Trim();
            card.BillingAddress.AdminArea2 = card.BillingAddress.AdminArea2?.Trim();
            card.BillingAddress.PostalCode = card.BillingAddress.PostalCode?.Trim();
        }
    }

    private static string NormalizeExpiry(string? expiry)
    {
        var value = (expiry ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ValidationException("Card expiry is required (YYYY-MM).");
        }

        if (value.Contains('/'))
        {
            var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2
                && int.TryParse(parts[0], out var month)
                && int.TryParse(parts[1], out var year))
            {
                if (year < 100) year += 2000;
                if (month >= 1 && month <= 12 && year >= 2000 && year <= 9999)
                {
                    return $"{year:D4}-{month:D2}";
                }
            }
        }
        else if (value.Length == 6 && value.All(char.IsDigit)
            && int.TryParse(value[..4], out var compactYear)
            && int.TryParse(value[4..], out var compactMonth))
        {
            if (compactMonth >= 1 && compactMonth <= 12)
            {
                return $"{compactYear:D4}-{compactMonth:D2}";
            }
        }
        else if (value.Length == 7 && value[4] == '-'
            && int.TryParse(value[..4], out var isoYear)
            && int.TryParse(value[5..], out var isoMonth))
        {
            if (isoMonth >= 1 && isoMonth <= 12 && isoYear >= 2000 && isoYear <= 9999)
            {
                return $"{isoYear:D4}-{isoMonth:D2}";
            }
        }

        throw new ValidationException("Card expiry must be in YYYY-MM format.");
    }

    private static string BuildCardAlias(string? brand, string? last4)
    {
        var normalizedBrand = string.IsNullOrWhiteSpace(brand) ? "Card" : brand.Trim();
        var suffix = string.IsNullOrWhiteSpace(last4) ? string.Empty : $" ending {last4}";
        return $"{normalizedBrand}{suffix}";
    }

    private string GetConfiguredCurrency()
    {
        if (string.IsNullOrWhiteSpace(_payPalOptions.Currency))
        {
            throw new PaymentOperationException(
                "PayPal:Currency is not configured. Set it in the PayPal configuration section.", 500);
        }
        return _payPalOptions.Currency.Trim().ToUpperInvariant();
    }

    private static decimal NormalizeAmount(decimal amount, string currency)
    {
        var decimals = ZeroDecimalCurrencies.Contains(currency) ? 0 : 2;
        return Math.Round(amount, decimals, MidpointRounding.AwayFromZero);
    }

    private static string FormatAmount(decimal amount, string currency)
    {
        var normalized = NormalizeAmount(amount, currency);
        return ZeroDecimalCurrencies.Contains(currency)
            ? normalized.ToString("0", CultureInfo.InvariantCulture)
            : normalized.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static SemaphoreSlim GetOrderLock(int orderId) =>
        OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));

    private static string MakeRequestId(string prefix, int orderId, string? suffix = null)
    {
        var raw = string.IsNullOrWhiteSpace(suffix)
            ? $"{prefix}-{orderId}"
            : $"{prefix}-{orderId}-{HashSuffix(suffix)}";
        return raw.Length <= 100 ? raw : raw[..100];
    }

    private static string MakeRequestId(string prefix, string suffix)
    {
        var raw = $"{prefix}-{HashSuffix(suffix)}";
        return raw.Length <= 100 ? raw : raw[..100];
    }

    private static string HashSuffix(string value)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..32];
    }

    private static void AddId(Dictionary<string, int> map, string? id, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            map[id] = orderId;
        }
    }

    private static bool HasPaymentActivity(Payment? payment, List<PaymentRefund> refunds)
    {
        if (payment == null) return false;
        return payment.Status != PaymentStatus.AwaitingPayment
            || payment.AuthorizedAt.HasValue
            || payment.CapturedAt.HasValue
            || payment.CancelledAt.HasValue
            || !string.IsNullOrWhiteSpace(payment.PayPalOrderId)
            || !string.IsNullOrWhiteSpace(payment.CaptureId)
            || payment.RefundedAmount > 0m
            || refunds.Count > 0;
    }

    private static bool IsInRange(Order order, Payment? payment, List<PaymentRefund> refunds,
        DateTimeOffset from, DateTimeOffset to)
    {
        static bool InRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to) =>
            value.HasValue && value.Value >= from && value.Value <= to;

        if (InRange(order.OrderDate, from, to)) return true;
        if (payment != null && (InRange(payment.AuthorizedAt, from, to)
            || InRange(payment.CapturedAt, from, to)
            || InRange(payment.CancelledAt, from, to)))
        {
            return true;
        }
        return refunds.Any(r => InRange(r.CreatedAt, from, to));
    }
}
