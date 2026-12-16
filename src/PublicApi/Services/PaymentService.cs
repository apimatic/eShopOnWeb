using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Configuration;
using Microsoft.eShopWeb.PublicApi.Exceptions;
using Microsoft.eShopWeb.PublicApi.Models;
using Microsoft.eShopWeb.PublicApi.Services.PayPal;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Services;

public interface IPaymentService
{
    Task<OrderDto> CreateOrderAsync(string buyerId, CreateOrderRequest request, CancellationToken cancellationToken);
    Task<OrderDto> PayOrderAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken cancellationToken);
    Task<OrderDto> FulfilOrderAsync(int orderId, CancellationToken cancellationToken);
    Task<OrderDto> CancelOrderAsync(int orderId, CancellationToken cancellationToken);
    Task<RefundOrderResponse> RefundOrderAsync(
        string callerId,
        bool isAdmin,
        int orderId,
        RefundOrderRequest request,
        string? headerIdempotencyKey,
        CancellationToken cancellationToken);
    Task<OrderListResponse> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken);
    Task<SavePaymentMethodResponse> SavePaymentMethodAsync(string ownerId, SavePaymentMethodRequest request, CancellationToken cancellationToken);
    Task<ListPaymentMethodsResponse> GetPaymentMethodsAsync(string ownerId, CancellationToken cancellationToken);
    Task DeletePaymentMethodAsync(string ownerId, string paymentMethodId, CancellationToken cancellationToken);
    Task<ReconciliationResponse> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}

public class PaymentService : IPaymentService
{
    private readonly CatalogContext _db;
    private readonly IPayPalClient _payPal;
    private readonly IOptionsMonitor<PayPalOptions> _options;
    private readonly IUriComposer _uriComposer;
    private readonly IOrderOperationLock _orderLock;
    private readonly IAppLogger<PaymentService> _logger;

    public PaymentService(
        CatalogContext db,
        IPayPalClient payPal,
        IOptionsMonitor<PayPalOptions> options,
        IUriComposer uriComposer,
        IOrderOperationLock orderLock,
        IAppLogger<PaymentService> logger)
    {
        _db = db;
        _payPal = payPal;
        _options = options;
        _uriComposer = uriComposer;
        _orderLock = orderLock;
        _logger = logger;
    }

    public async Task<OrderDto> CreateOrderAsync(string buyerId, CreateOrderRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new ApiException(401, "The caller identity is missing from the token.");
        }

        if (request is null)
        {
            throw ApiException.BadRequest("An order request with items is required.");
        }

        var requestedItems = new List<CreateOrderItemRequest>();
        if (request?.Items is { Count: > 0 })
        {
            requestedItems.AddRange(request.Items);
        }

        if (request?.OrderItems is { Count: > 0 })
        {
            requestedItems.AddRange(request.OrderItems);
        }

        if (request?.OrderItemsSnake is { Count: > 0 })
        {
            requestedItems.AddRange(request.OrderItemsSnake);
        }

        if (requestedItems.Count == 0)
        {
            throw ApiException.BadRequest("At least one order item is required.");
        }

        var normalizedItems = new List<(int CatalogItemId, int Quantity)>();
        foreach (var item in requestedItems)
        {
            if (item is null)
            {
                continue;
            }

            var quantity = FirstPositive(item.Quantity, item.Units, item.Qty);
            var catalogItemId = FirstPositive(item.CatalogItemId, item.CatalogItemIdSnake, item.ProductId, item.ProductIdSnake, item.Id);
            if (catalogItemId <= 0)
            {
                throw ApiException.BadRequest("catalogItemId must be a positive integer.");
            }

            if (quantity <= 0)
            {
                throw ApiException.BadRequest("quantity must be greater than zero.");
            }

            normalizedItems.Add((catalogItemId, quantity));
        }

        if (normalizedItems.Count == 0)
        {
            throw ApiException.BadRequest("At least one valid order item is required.");
        }

        var catalogItemIds = normalizedItems.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalogItems = await _db.CatalogItems
            .Where(c => catalogItemIds.Contains(c.Id))
            .ToListAsync(cancellationToken);
        var catalogLookup = catalogItems.ToDictionary(c => c.Id);

        var orderItems = new List<OrderItem>();
        foreach (var (catalogItemId, quantity) in normalizedItems)
        {
            if (!catalogLookup.TryGetValue(catalogItemId, out var catalogItem))
            {
                throw ApiException.BadRequest($"Catalog item {catalogItemId} was not found.");
            }

            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images/products/placeholder.png"
                : _uriComposer.ComposePicUri(catalogItem.PictureUri);
            var orderedItem = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(orderedItem, catalogItem.Price, quantity));
        }

        var address = BuildAddress(
            request.ShippingAddress
            ?? request.ShippingAddressSnake
            ?? request.ShipToAddress
            ?? request.ShipToAddressSnake);
        var currency = _options.CurrentValue.RequireCurrency();
        var order = new Order(buyerId, address, orderItems);
        order.SetCurrency(currency);

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Created order {OrderId} for shopper with {ItemCount} line(s), total {Total} {Currency}.",
            order.Id,
            orderItems.Count,
            order.Total(),
            currency);

        return MapToDto(order, new List<PaymentRefund>());
    }

    public async Task<OrderDto> PayOrderAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken cancellationToken)
    {
        await using var orderGuard = await _orderLock.AcquireAsync(orderId, cancellationToken);
        var order = await GetOrderWithItemsAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw ApiException.NotFound($"Order {orderId} was not found.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Authorized)
        {
            return MapToDto(order, await GetRefundsAsync(order.Id, cancellationToken));
        }

        if (order.PaymentStatus != OrderPaymentStatus.AwaitingPayment)
        {
            throw ApiException.Conflict(
                $"Order {orderId} cannot be paid because its payment state is {order.PaymentStatus}.");
        }

        var currency = !string.IsNullOrWhiteSpace(order.Currency)
            ? order.Currency!
            : _options.CurrentValue.RequireCurrency();
        var amount = order.Total();
        if (amount <= 0)
        {
            throw ApiException.BadRequest($"Order {orderId} total must be greater than zero.");
        }

        PayPalCardPayment cardPayment;
        var savedCardIdentifier = FirstNonEmpty(
            request?.PaymentMethodId,
            request?.PaymentMethodIdSnake,
            request?.SavedCardId,
            request?.SavedCardIdSnake,
            request?.PaymentMethod);
        if (!string.IsNullOrWhiteSpace(savedCardIdentifier))
        {
            var savedCard = await FindOwnedPaymentMethodAsync(buyerId, savedCardIdentifier!, cancellationToken);
            if (savedCard is null || string.IsNullOrWhiteSpace(savedCard.CardId))
            {
                throw ApiException.NotFound($"Saved payment method '{savedCardIdentifier}' was not found.");
            }

            cardPayment = new PayPalCardPayment
            {
                VaultId = savedCard.CardId
            };
        }
        else
        {
            if (request is null)
            {
                throw ApiException.BadRequest("Card details or a saved paymentMethodId are required.");
            }

            var resolved = CardInputResolver.Resolve(request, request.Card ?? request.CardDetails ?? request.CardDetailsSnake);
            cardPayment = new PayPalCardPayment
            {
                Name = resolved.Name,
                Number = resolved.Number,
                Expiry = resolved.Expiry,
                SecurityCode = resolved.SecurityCode,
                BillingAddress = new PayPalBillingAddress
                {
                    AddressLine1 = resolved.BillingAddress.AddressLine1,
                    AddressLine2 = resolved.BillingAddress.AddressLine2,
                    City = resolved.BillingAddress.City,
                    State = resolved.BillingAddress.State,
                    PostalCode = resolved.BillingAddress.PostalCode,
                    CountryCode = resolved.BillingAddress.CountryCode
                }
            };
        }

        if (string.IsNullOrWhiteSpace(order.PayPalInvoiceId))
        {
            order.SetPayPalInvoiceId($"ESW-{order.Id}-{Guid.NewGuid():N}".ToUpperInvariant());
            await _db.SaveChangesAsync(cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            var payPalOrder = await _payPal.CreateOrderAsync(
                order.Id,
                order.PayPalInvoiceId!,
                amount,
                currency,
                BuildPayPalRequestId(order, "create"),
                cancellationToken);
            order.SetPayPalOrder(payPalOrder.Id, currency);
            await _db.SaveChangesAsync(cancellationToken);
        }

        var authorization = await _payPal.AuthorizeOrderAsync(
            order.PayPalOrderId!,
            cardPayment,
            BuildPayPalRequestId(order, "authorize"),
            cancellationToken);

        var expectedAmount = decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
        var authorizedAmount = decimal.Round(authorization.Amount, 2, MidpointRounding.AwayFromZero);
        if (authorization.Amount > 0 && authorizedAmount != expectedAmount)
        {
            try
            {
                await _payPal.VoidAuthorizationAsync(
                    authorization.Id,
                    BuildPayPalRequestId(order, "void-amount-mismatch"),
                    cancellationToken);
            }
            catch (Exception)
            {
                // Best-effort release of the mismatched hold.
            }

            throw new ApiException(
                502,
                $"PayPal authorized {authorization.Amount:0.00} {authorization.Currency} for order {order.Id}, " +
                $"but the order total is {expectedAmount:0.00} {currency}. The authorization was voided.");
        }

        order.SetAuthorized(authorization.Id, authorization.Status, authorization.ExpirationTime, currency);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Authorized order {OrderId}: PayPal order {PayPalOrderId}, authorization {AuthorizationId}, status {Status}, amount {Amount} {Currency}.",
            order.Id,
            order.PayPalOrderId,
            authorization.Id,
            authorization.Status,
            authorization.Amount,
            currency);

        return MapToDto(order, await GetRefundsAsync(order.Id, cancellationToken));
    }

    public async Task<OrderDto> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        await using var orderGuard = await _orderLock.AcquireAsync(orderId, cancellationToken);
        var order = await GetOrderWithItemsAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw ApiException.NotFound($"Order {orderId} was not found.");
        }

        if (order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled ||
            order.PaymentStatus is OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded)
        {
            return MapToDto(order, await GetRefundsAsync(order.Id, cancellationToken));
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled ||
            order.FulfilmentStatus == OrderFulfilmentStatus.Cancelled)
        {
            throw ApiException.Conflict($"Order {orderId} was cancelled and cannot be fulfilled.");
        }

        if (order.PaymentStatus != OrderPaymentStatus.Authorized || string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            throw ApiException.Conflict(
                $"Order {orderId} cannot be fulfilled because it is not authorized (current payment state: {order.PaymentStatus}).");
        }

        var currency = !string.IsNullOrWhiteSpace(order.Currency)
            ? order.Currency!
            : _options.CurrentValue.RequireCurrency();
        var amount = order.Total();
        var authorizationId = order.AuthorizationId!;

        var renewAttempted = await RefreshAuthorizationForFulfilmentAsync(order, amount, currency, cancellationToken);

        try
        {
            var capture = await CaptureAuthorizationAsync(order, authorizationId, amount, currency, cancellationToken);
            return await FinalizeCaptureAsync(order, capture, currency, cancellationToken);
        }
        catch (PayPalApiException ex) when (IsAuthorizationExpiredIssue(ex))
        {
            if (renewAttempted)
            {
                throw AuthorizationCannotBeRenewed(order, ex);
            }

            await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
            try
            {
                var capture = await CaptureAuthorizationAsync(order, authorizationId, amount, currency, cancellationToken);
                return await FinalizeCaptureAsync(order, capture, currency, cancellationToken);
            }
            catch (PayPalApiException retryEx) when (IsAuthorizationExpiredIssue(retryEx))
            {
                throw AuthorizationCannotBeRenewed(order, retryEx);
            }
        }
    }

    public async Task<OrderDto> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        await using var orderGuard = await _orderLock.AcquireAsync(orderId, cancellationToken);
        var order = await GetOrderWithItemsAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw ApiException.NotFound($"Order {orderId} was not found.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
        {
            return MapToDto(order, await GetRefundsAsync(order.Id, cancellationToken));
        }

        if (order.PaymentStatus is OrderPaymentStatus.Captured
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded ||
            order.FulfilmentStatus == OrderFulfilmentStatus.Fulfilled)
        {
            throw ApiException.Conflict(
                $"Order {orderId} cannot be cancelled after fulfilment/capture. Use the refunds endpoint to return the payment.");
        }

        if (order.PaymentStatus == OrderPaymentStatus.Authorized && !string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            try
            {
                var voidResult = await _payPal.VoidAuthorizationAsync(
                    order.AuthorizationId!,
                    BuildPayPalRequestId(order, "void"),
                    cancellationToken);
                order.UpdateAuthorization(
                    string.IsNullOrWhiteSpace(voidResult.Status) ? "VOIDED" : voidResult.Status,
                    null);
            }
            catch (PayPalApiException ex) when (ex.PayPalStatusCode == 404 ||
                                                ex.HasIssueContaining("ALREADY_VOIDED") ||
                                                ex.HasIssue("AUTHORIZATION_VOIDED"))
            {
                order.UpdateAuthorization("VOIDED", null);
            }
            catch (PayPalApiException ex) when (ex.HasIssueContaining("CAPTURED"))
            {
                throw new ApiException(
                    409,
                    $"Order {order.Id} cannot be cancelled because PayPal reports the payment was already captured. " +
                    "Use the refunds endpoint instead.",
                    "ALREADY_CAPTURED",
                    ex);
            }
        }

        order.SetCancelled();
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Cancelled order {OrderId}; payment state {PaymentStatus}, authorization {AuthorizationId} status {AuthorizationStatus}.",
            order.Id,
            order.PaymentStatus,
            order.AuthorizationId,
            order.AuthorizationStatus);

        return MapToDto(order, await GetRefundsAsync(order.Id, cancellationToken));
    }

    public async Task<RefundOrderResponse> RefundOrderAsync(
        string callerId,
        bool isAdmin,
        int orderId,
        RefundOrderRequest request,
        string? headerIdempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var orderGuard = await _orderLock.AcquireAsync(orderId, cancellationToken);
        var order = await GetOrderWithItemsAsync(orderId, cancellationToken);
        if (order is null || (!isAdmin && !string.Equals(order.BuyerId, callerId, StringComparison.Ordinal)))
        {
            throw ApiException.NotFound($"Order {orderId} was not found.");
        }

        if (order.PaymentStatus is OrderPaymentStatus.AwaitingPayment
                or OrderPaymentStatus.Authorized
                or OrderPaymentStatus.Cancelled)
        {
            throw ApiException.Conflict(
                $"Order {orderId} cannot be refunded before fulfilment/capture (current payment state: {order.PaymentStatus}).");
        }

        if (string.IsNullOrWhiteSpace(order.CaptureId) || !order.CapturedAmount.HasValue)
        {
            throw ApiException.Conflict($"Order {orderId} does not have a captured PayPal payment to refund.");
        }

        var idempotencyKey = FirstNonEmpty(
            request?.IdempotencyKey,
            request?.IdempotencyKeySnake,
            request?.Key,
            request?.RequestId,
            headerIdempotencyKey);
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw ApiException.BadRequest("An idempotencyKey (body or Idempotency-Key header) is required for refunds.");
        }

        var existingRefund = await _db.PaymentRefunds
            .FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, cancellationToken);
        if (existingRefund is not null)
        {
            return BuildRefundResponse(order, existingRefund, true);
        }

        var currency = !string.IsNullOrWhiteSpace(order.Currency)
            ? order.Currency!
            : _options.CurrentValue.RequireCurrency();
        var capturedAmount = order.CapturedAmount.Value;
        var remaining = decimal.Round(capturedAmount - order.RefundedAmount, 2, MidpointRounding.AwayFromZero);
        if (remaining <= 0)
        {
            throw ApiException.Conflict($"Order {orderId} has already been fully refunded.");
        }

        var requestedAmount = ParseRequestedRefundAmount(request?.Amount);
        decimal refundAmount;
        if (requestedAmount.HasValue)
        {
            refundAmount = decimal.Round(requestedAmount.Value, 2, MidpointRounding.AwayFromZero);
            if (refundAmount <= 0)
            {
                throw ApiException.BadRequest("Refund amount must be greater than zero.");
            }

            if (refundAmount > remaining)
            {
                throw ApiException.Unprocessable(
                    $"Refund amount {refundAmount:0.00} exceeds the remaining refundable amount {remaining:0.00} " +
                    $"for order {orderId} (captured {capturedAmount:0.00}, already refunded {order.RefundedAmount:0.00}).");
            }
        }
        else
        {
            refundAmount = remaining;
        }

        var note = FirstNonEmpty(request?.NoteToPayer, request?.NoteToPayerSnake);
        if (!string.IsNullOrEmpty(note) && note.Length > 255)
        {
            note = note[..255];
        }

        var payPalRequestId = BuildPayPalRefundRequestId(order, idempotencyKey!);
        var invoiceId = string.IsNullOrWhiteSpace(order.PayPalInvoiceId)
            ? order.Id.ToString(CultureInfo.InvariantCulture)
            : order.PayPalInvoiceId!;
        var result = await _payPal.RefundCaptureAsync(
            order.CaptureId!,
            refundAmount,
            currency,
            invoiceId,
            invoiceId,
            string.IsNullOrWhiteSpace(note) ? null : note,
            payPalRequestId,
            cancellationToken);

        var storedAmount = result.Amount > 0 ? result.Amount : refundAmount;
        var refund = new PaymentRefund(
            order.Id,
            result.Id,
            idempotencyKey!,
            storedAmount,
            string.IsNullOrWhiteSpace(result.Currency) ? currency : result.Currency,
            result.Status);

        _db.PaymentRefunds.Add(refund);
        order.ApplyRefund(storedAmount);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Refunded order {OrderId}: refund {RefundId}, amount {Amount} {Currency}, status {Status}, total refunded {Refunded}.",
            order.Id,
            refund.RefundId,
            refund.Amount,
            refund.Currency,
            refund.Status,
            order.RefundedAmount);

        return BuildRefundResponse(order, refund, false);
    }

    public async Task<OrderListResponse> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        var orders = await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == buyerId)
            .ToListAsync(cancellationToken);

        orders = orders.OrderByDescending(o => o.OrderDate).ToList();

        var orderIds = orders.Select(o => o.Id).ToList();
        var refunds = orderIds.Count == 0
            ? new List<PaymentRefund>()
            : await _db.PaymentRefunds
                .Where(r => orderIds.Contains(r.OrderId))
                .ToListAsync(cancellationToken);
        var refundsByOrder = refunds
            .GroupBy(r => r.OrderId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.CreatedAt).ToList());

        var response = new OrderListResponse();
        foreach (var order in orders)
        {
            refundsByOrder.TryGetValue(order.Id, out var orderRefunds);
            response.Orders.Add(MapToDto(order, orderRefunds ?? new List<PaymentRefund>()));
        }

        return response;
    }

    public async Task<SavePaymentMethodResponse> SavePaymentMethodAsync(
        string ownerId,
        SavePaymentMethodRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new ApiException(401, "The caller identity is missing from the token.");
        }

        if (request is null)
        {
            throw ApiException.BadRequest("Card details are required.");
        }

        var resolved = CardInputResolver.Resolve(request, request.Card ?? request.CardDetails ?? request.CardDetailsSnake);
        var customerKey = BuildPayPalCustomerKey(ownerId);
        var result = await _payPal.VaultCardAsync(
            customerKey,
            new PayPalCardToVault
            {
                Name = resolved.Name,
                Number = resolved.Number,
                Expiry = resolved.Expiry,
                SecurityCode = resolved.SecurityCode,
                BillingAddress = new PayPalBillingAddress
                {
                    AddressLine1 = resolved.BillingAddress.AddressLine1,
                    AddressLine2 = resolved.BillingAddress.AddressLine2,
                    City = resolved.BillingAddress.City,
                    State = resolved.BillingAddress.State,
                    PostalCode = resolved.BillingAddress.PostalCode,
                    CountryCode = resolved.BillingAddress.CountryCode
                }
            },
            $"vault-{Guid.NewGuid():N}",
            cancellationToken);

        var paymentMethod = new PaymentMethod(
            ownerId,
            result.TokenId,
            result.Brand,
            result.Last4,
            result.Expiry,
            result.Name ?? resolved.Name,
            result.CustomerId);

        _db.PaymentMethods.Add(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Saved payment method {PaymentMethodId} for shopper (brand {Brand}, last4 {Last4}).",
            paymentMethod.Id,
            paymentMethod.Brand,
            paymentMethod.Last4);

        return new SavePaymentMethodResponse
        {
            PaymentMethodId = paymentMethod.Id,
            Brand = paymentMethod.Brand ?? string.Empty,
            Last4 = paymentMethod.Last4 ?? string.Empty,
            Expiry = paymentMethod.Expiry ?? string.Empty,
            CardholderName = paymentMethod.CardholderName,
            CreatedAt = paymentMethod.CreatedAt
        };
    }

    public async Task<ListPaymentMethodsResponse> GetPaymentMethodsAsync(string ownerId, CancellationToken cancellationToken)
    {
        var paymentMethods = await _db.PaymentMethods
            .Where(p => p.OwnerId == ownerId)
            .ToListAsync(cancellationToken);

        var response = new ListPaymentMethodsResponse();
        foreach (var paymentMethod in paymentMethods.OrderBy(p => p.CreatedAt))
        {
            response.PaymentMethods.Add(MapPaymentMethod(paymentMethod));
        }

        return response;
    }

    public async Task DeletePaymentMethodAsync(string ownerId, string paymentMethodId, CancellationToken cancellationToken)
    {
        var paymentMethod = await FindOwnedPaymentMethodAsync(ownerId, paymentMethodId, cancellationToken);
        if (paymentMethod is null || string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            throw ApiException.NotFound("Saved payment method was not found.");
        }

        try
        {
            await _payPal.DeletePaymentTokenAsync(paymentMethod.CardId!, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.PayPalStatusCode == 404)
        {
            // The token is already gone at PayPal; removing our record is sufficient.
        }

        _db.PaymentMethods.Remove(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Deleted payment method {PaymentMethodId} for shopper.",
            paymentMethod.Id);
    }

    public async Task<ReconciliationResponse> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        if (to < from)
        {
            throw ApiException.BadRequest("'to' must be greater than or equal to 'from'.");
        }

        var orders = await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .ToListAsync(cancellationToken);
        var refunds = await _db.PaymentRefunds.ToListAsync(cancellationToken);
        var payPalTransactions = await _payPal.SearchTransactionsAsync(from, to, cancellationToken);

        var refundsByOrder = refunds
            .GroupBy(r => r.OrderId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var idToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            MapOrderIdentifier(idToOrder, order.PayPalOrderId, order.Id);
            MapOrderIdentifier(idToOrder, order.PayPalInvoiceId, order.Id);
            MapOrderIdentifier(idToOrder, order.AuthorizationId, order.Id);
            MapOrderIdentifier(idToOrder, order.CaptureId, order.Id);
            if (refundsByOrder.TryGetValue(order.Id, out var orderRefunds))
            {
                foreach (var refund in orderRefunds)
                {
                    MapOrderIdentifier(idToOrder, refund.RefundId, order.Id);
                }
            }
        }

        int? MatchOrder(PayPalTransaction transaction)
        {
            foreach (var candidate in new[]
                     {
                         transaction.TransactionId,
                         transaction.PayPalReferenceId,
                         transaction.InvoiceId,
                         transaction.CustomField
                     })
            {
                if (!string.IsNullOrWhiteSpace(candidate) && idToOrder.TryGetValue(candidate!, out var orderId))
                {
                    return orderId;
                }
            }

            return null;
        }

        var transactionDtos = new List<PayPalTransactionDto>();
        var matchedByOrder = new Dictionary<int, List<PayPalTransactionDto>>();
        foreach (var transaction in payPalTransactions)
        {
            var matchedOrderId = MatchOrder(transaction);
            var dto = new PayPalTransactionDto
            {
                TransactionId = transaction.TransactionId,
                PayPalReferenceId = transaction.PayPalReferenceId,
                ReferenceIdType = transaction.ReferenceIdType,
                EventCode = transaction.EventCode,
                Status = transaction.Status,
                Amount = transaction.Amount,
                Fee = transaction.Fee,
                Currency = transaction.Currency,
                InitiationDate = transaction.InitiationDate,
                InvoiceId = transaction.InvoiceId,
                CustomField = transaction.CustomField,
                Subject = transaction.Subject,
                Note = transaction.Note,
                MatchedOrderId = matchedOrderId,
                MatchStatus = matchedOrderId.HasValue ? "Matched" : "UnmatchedPayPal"
            };

            transactionDtos.Add(dto);
            if (matchedOrderId.HasValue)
            {
                if (!matchedByOrder.TryGetValue(matchedOrderId.Value, out var list))
                {
                    list = new List<PayPalTransactionDto>();
                    matchedByOrder[matchedOrderId.Value] = list;
                }

                list.Add(dto);
            }
        }

        var response = new ReconciliationResponse
        {
            From = from,
            To = to,
            PayPalTransactions = transactionDtos,
            UnmatchedPayPalTransactions = transactionDtos
                .Where(t => !t.MatchedOrderId.HasValue)
                .ToList()
        };

        foreach (var order in orders.Where(o => matchedByOrder.ContainsKey(o.Id)))
        {
            response.Matched.Add(new MatchedOrderReconciliationDto
            {
                OrderId = order.Id,
                OrderTotal = order.Total(),
                Currency = order.Currency ?? string.Empty,
                PaymentStatus = order.PaymentStatus.ToString(),
                FulfilmentStatus = order.FulfilmentStatus.ToString(),
                Transactions = matchedByOrder[order.Id]
            });
        }

        foreach (var order in orders.Where(o => IsOrderInRange(o, from, to) && HasPaymentActivity(o)))
        {
            if (matchedByOrder.ContainsKey(order.Id))
            {
                continue;
            }

            response.UnmatchedEshopOrders.Add(new UnmatchedEshopOrderDto
            {
                OrderId = order.Id,
                BuyerId = order.BuyerId,
                OrderTotal = order.Total(),
                Currency = order.Currency ?? string.Empty,
                PaymentStatus = order.PaymentStatus.ToString(),
                FulfilmentStatus = order.FulfilmentStatus.ToString(),
                OrderDate = order.OrderDate,
                PayPalOrderId = order.PayPalOrderId,
                PayPalInvoiceId = order.PayPalInvoiceId,
                AuthorizationId = order.AuthorizationId,
                CaptureId = order.CaptureId
            });
        }

        response.Summary = new ReconciliationSummaryDto
        {
            PayPalTransactionCount = response.PayPalTransactions.Count,
            MatchedTransactionCount = response.PayPalTransactions.Count(t => t.MatchedOrderId.HasValue),
            UnmatchedPayPalTransactionCount = response.UnmatchedPayPalTransactions.Count,
            MatchedOrderCount = response.Matched.Count,
            UnmatchedEshopOrderCount = response.UnmatchedEshopOrders.Count
        };

        _logger.LogInformation(
            "Reconciliation {From:o} to {To:o}: {PayPalCount} PayPal transaction(s), {MatchedCount} matched, {UnmatchedPayPal} unmatched PayPal, {UnmatchedEshop} unmatched eShop order(s).",
            from,
            to,
            response.Summary.PayPalTransactionCount,
            response.Summary.MatchedTransactionCount,
            response.Summary.UnmatchedPayPalTransactionCount,
            response.Summary.UnmatchedEshopOrderCount);

        return response;
    }

    private async Task<Order?> GetOrderWithItemsAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<List<PaymentRefund>> GetRefundsAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.PaymentRefunds
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    private async Task<bool> RefreshAuthorizationForFulfilmentAsync(
        Order order,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        var authorizationId = order.AuthorizationId!;
        PayPalAuthorizationResult authorization;
        try
        {
            authorization = await _payPal.GetAuthorizationAsync(authorizationId, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.PayPalStatusCode == 404)
        {
            throw new ApiException(
                409,
                $"Order {order.Id} cannot be fulfilled because PayPal authorization {authorizationId} was not found. " +
                "Operator action: ask the shopper to authorize the order again before fulfilment.",
                "AUTHORIZATION_NOT_FOUND",
                ex);
        }

        order.UpdateAuthorization(authorization.Status, authorization.ExpirationTime);
        await _db.SaveChangesAsync(cancellationToken);

        if (string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiException(
                409,
                $"Order {order.Id} cannot be fulfilled because PayPal authorization {authorizationId} is {authorization.Status}. " +
                "Operator action: ask the shopper to authorize the order again before fulfilment.",
                "AUTHORIZATION_INACTIVE");
        }

        if (string.Equals(authorization.Status, "CAPTURED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(authorization.Status, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiException(
                409,
                $"Order {order.Id} cannot be fulfilled because PayPal authorization {authorizationId} is already {authorization.Status}.",
                "AUTHORIZATION_ALREADY_CAPTURED");
        }

        var stale = order.AuthorizationExpiresAt.HasValue &&
                    order.AuthorizationExpiresAt.Value <= DateTimeOffset.UtcNow;
        if (stale)
        {
            await RenewAuthorizationAsync(order, amount, currency, cancellationToken);
            return true;
        }

        return false;
    }

    private async Task RenewAuthorizationAsync(
        Order order,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        var authorizationId = order.AuthorizationId!;
        var expiryKey = order.AuthorizationExpiresAt?.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
                        ?? "stale";
        var requestId = BuildPayPalRequestId(order, "reauthorize", expiryKey);

        try
        {
            var reauthorized = await _payPal.ReauthorizeAsync(
                authorizationId,
                amount,
                currency,
                requestId,
                cancellationToken);
            order.UpdateAuthorization(reauthorized.Status, reauthorized.ExpirationTime);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Renewed stale PayPal authorization for order {OrderId}: authorization {AuthorizationId}, status {Status}, new expiry {ExpiresAt}.",
                order.Id,
                reauthorized.Id,
                reauthorized.Status,
                reauthorized.ExpirationTime);
        }
        catch (PayPalApiException ex) when (ex.HasIssue("REAUTHORIZATION_TOO_SOON"))
        {
            _logger.LogWarning(
                "PayPal declined reauthorization for order {OrderId} as too soon; attempting capture with the current authorization.",
                order.Id);
        }
        catch (PayPalApiException ex)
        {
            throw AuthorizationCannotBeRenewed(order, ex);
        }
    }

    private Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        Order order,
        string authorizationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        var reference = order.Id.ToString(CultureInfo.InvariantCulture);
        var invoiceId = string.IsNullOrWhiteSpace(order.PayPalInvoiceId) ? reference : order.PayPalInvoiceId!;
        return _payPal.CaptureAuthorizationAsync(
            authorizationId,
            amount,
            currency,
            invoiceId,
            invoiceId,
            BuildPayPalRequestId(order, "capture"),
            cancellationToken);
    }

    private async Task<OrderDto> FinalizeCaptureAsync(
        Order order,
        PayPalCaptureResult capture,
        string fallbackCurrency,
        CancellationToken cancellationToken)
    {
        var currency = string.IsNullOrWhiteSpace(capture.Currency) ? fallbackCurrency : capture.Currency;
        order.SetCaptured(
            capture.Id,
            capture.Status,
            capture.CapturedAmount,
            capture.Fee,
            capture.NetAmount,
            currency);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Captured order {OrderId}: capture {CaptureId}, status {Status}, captured {CapturedAmount}, fee {PayPalFee}, net {NetAmount} {Currency}.",
            order.Id,
            capture.Id,
            capture.Status,
            capture.CapturedAmount,
            capture.Fee,
            capture.NetAmount,
            currency);

        return MapToDto(order, await GetRefundsAsync(order.Id, cancellationToken));
    }

    private static bool IsAuthorizationExpiredIssue(PayPalApiException exception)
    {
        return exception.Issues.Any(issue =>
            issue.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) ||
            issue.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase) ||
            issue.Contains("MAX_CAPTURE_ATTEMPTS", StringComparison.OrdinalIgnoreCase) ||
            issue.Contains("REAUTHORIZ", StringComparison.OrdinalIgnoreCase));
    }

    private static ApiException AuthorizationCannotBeRenewed(Order order, PayPalApiException exception)
    {
        return new ApiException(
            409,
            $"Order {order.Id} cannot be fulfilled because PayPal authorization {order.AuthorizationId} is stale and can no longer be renewed. " +
            "Operator action: ask the shopper to authorize the order again (cancel this order and place/pay a new order), then fulfil it. " +
            $"PayPal said: {exception.Message}",
            "AUTHORIZATION_NOT_RENEWABLE",
            exception);
    }

    private async Task<PaymentMethod?> FindOwnedPaymentMethodAsync(
        string ownerId,
        string paymentMethodIdentifier,
        CancellationToken cancellationToken)
    {
        var identifier = paymentMethodIdentifier.Trim();
        if (int.TryParse(identifier, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericId))
        {
            var byId = await _db.PaymentMethods
                .FirstOrDefaultAsync(p => p.OwnerId == ownerId && p.Id == numericId, cancellationToken);
            if (byId is not null)
            {
                return byId;
            }
        }

        return await _db.PaymentMethods
            .FirstOrDefaultAsync(p => p.OwnerId == ownerId && p.CardId == identifier, cancellationToken);
    }

    private static PaymentMethodDto MapPaymentMethod(PaymentMethod paymentMethod)
    {
        return new PaymentMethodDto
        {
            PaymentMethodId = paymentMethod.Id,
            Brand = paymentMethod.Brand ?? string.Empty,
            Last4 = paymentMethod.Last4 ?? string.Empty,
            Expiry = paymentMethod.Expiry ?? string.Empty,
            CardholderName = paymentMethod.CardholderName,
            CreatedAt = paymentMethod.CreatedAt
        };
    }

    private static OrderDto MapToDto(Order order, IReadOnlyCollection<PaymentRefund> refunds)
    {
        var total = order.Total();
        var remaining = order.CapturedAmount.HasValue
            ? Math.Max(0m, decimal.Round(order.CapturedAmount.Value - order.RefundedAmount, 2, MidpointRounding.AwayFromZero))
            : (decimal?)null;

        var dto = new OrderDto
        {
            OrderId = order.Id,
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            Total = total,
            OrderTotal = total,
            Currency = order.Currency ?? string.Empty,
            OrderDate = order.OrderDate,
            PayPalOrderId = order.PayPalOrderId,
            PayPalInvoiceId = order.PayPalInvoiceId,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizedAt = order.AuthorizedAt,
            AuthorizedAmount = string.IsNullOrWhiteSpace(order.AuthorizationId) ? null : total,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            Fee = order.PayPalFee,
            NetAmount = order.NetAmount,
            NetProceeds = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = remaining,
            CapturedAt = order.CapturedAt,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt
        };

        foreach (var item in order.OrderItems)
        {
            dto.Items.Add(new OrderItemDto
            {
                CatalogItemId = item.ItemOrdered.CatalogItemId,
                ProductName = item.ItemOrdered.ProductName,
                PictureUri = item.ItemOrdered.PictureUri,
                UnitPrice = item.UnitPrice,
                Units = item.Units,
                Quantity = item.Units,
                LineTotal = item.UnitPrice * item.Units
            });
        }

        foreach (var refund in refunds.OrderBy(r => r.CreatedAt))
        {
            dto.Refunds.Add(new RefundDto
            {
                RefundId = refund.RefundId,
                Amount = refund.Amount,
                Currency = refund.Currency,
                Status = refund.Status,
                IdempotencyKey = refund.IdempotencyKey,
                CreatedAt = refund.CreatedAt
            });
        }

        return dto;
    }

    private static RefundOrderResponse BuildRefundResponse(Order order, PaymentRefund refund, bool idempotentReplay)
    {
        var captured = order.CapturedAmount ?? 0m;
        var remaining = Math.Max(0m, decimal.Round(captured - order.RefundedAmount, 2, MidpointRounding.AwayFromZero));
        return new RefundOrderResponse
        {
            RefundId = refund.RefundId,
            OrderId = order.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            PaymentStatus = order.PaymentStatus.ToString(),
            CapturedAmount = captured,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = remaining,
            IdempotentReplay = idempotentReplay
        };
    }

    private static Address BuildAddress(ShippingAddressRequest? address)
    {
        var street = FirstNonEmpty(address?.Street, address?.AddressLine1, address?.AddressLine1Snake) ?? "123 Main St";
        var city = FirstNonEmpty(address?.City) ?? "Seattle";
        var state = FirstNonEmpty(address?.State) ?? "WA";
        var country = FirstNonEmpty(address?.Country, address?.CountryCode, address?.CountryCodeSnake) ?? "US";
        var zip = FirstNonEmpty(address?.ZipCode, address?.ZipCodeSnake, address?.PostalCode, address?.PostalCodeSnake) ?? "98101";
        return new Address(street, city, state, country, zip);
    }

    private static decimal? ParseRequestedRefundAmount(JsonElement? element)
    {
        if (!element.HasValue)
        {
            return null;
        }

        var value = element.Value;
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }

            throw ApiException.BadRequest("Refund amount must be a valid decimal value.");
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("value", out var nestedValue))
            {
                return ParseRequestedRefundAmount(nestedValue);
            }

            if (value.TryGetProperty("amount", out var nestedAmount))
            {
                return ParseRequestedRefundAmount(nestedAmount);
            }
        }

        throw ApiException.BadRequest("Refund amount must be a number, a numeric string, or an object with a 'value'.");
    }

    private static string BuildPayPalRefundRequestId(Order order, string idempotencyKey)
    {
        var orderKey = string.IsNullOrWhiteSpace(order.PayPalInvoiceId)
            ? order.Id.ToString(CultureInfo.InvariantCulture)
            : order.PayPalInvoiceId!;
        var suffix = Sha256Hex(idempotencyKey)[..32];
        return $"refund-{orderKey}-{suffix}";
    }

    private static string BuildPayPalRequestId(Order order, string operation, string? suffix = null)
    {
        var orderKey = string.IsNullOrWhiteSpace(order.PayPalInvoiceId)
            ? order.Id.ToString(CultureInfo.InvariantCulture)
            : order.PayPalInvoiceId!;
        return string.IsNullOrWhiteSpace(suffix)
            ? $"order-{orderKey}-{operation}"
            : $"order-{orderKey}-{operation}-{suffix}";
    }

    private static string BuildPayPalCustomerKey(string ownerId)
    {
        var hash = Sha256Hex(ownerId.Trim().ToLowerInvariant());
        return "esw" + hash[..33];
    }

    private static string Sha256Hex(string value)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
        var builder = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes)
        {
            builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    private static void MapOrderIdentifier(Dictionary<string, int> map, string? identifier, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(identifier))
        {
            map[identifier!] = orderId;
        }
    }

    private static bool IsOrderInRange(Order order, DateTimeOffset from, DateTimeOffset to)
    {
        if (order.OrderDate >= from && order.OrderDate <= to)
        {
            return true;
        }

        if (order.AuthorizedAt.HasValue && order.AuthorizedAt.Value >= from && order.AuthorizedAt.Value <= to)
        {
            return true;
        }

        if (order.CapturedAt.HasValue && order.CapturedAt.Value >= from && order.CapturedAt.Value <= to)
        {
            return true;
        }

        if (order.CancelledAt.HasValue && order.CancelledAt.Value >= from && order.CancelledAt.Value <= to)
        {
            return true;
        }

        return false;
    }

    private static bool HasPaymentActivity(Order order)
    {
        return order.PaymentStatus != OrderPaymentStatus.AwaitingPayment ||
               !string.IsNullOrWhiteSpace(order.PayPalOrderId) ||
               !string.IsNullOrWhiteSpace(order.AuthorizationId) ||
               !string.IsNullOrWhiteSpace(order.CaptureId);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static int FirstPositive(params int[] values)
    {
        foreach (var value in values)
        {
            if (value > 0)
            {
                return value;
            }
        }

        return 0;
    }
}
