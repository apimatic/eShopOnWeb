using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PaymentService
{
    private const string ClaimPending = "Pending";
    private const string ClaimSucceeded = "Succeeded";
    private const string ClaimUnknown = "Unknown";

    private readonly CatalogContext _db;
    private readonly PayPalGateway _gateway;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway gateway, ILogger<PaymentService> logger)
    {
        _db = db;
        _gateway = gateway;
        _logger = logger;
    }

    public string Currency => _gateway.Currency;

    public async Task<OrderDto> CreateOrderAsync(
        string buyerId,
        CreateOrderRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "Unauthenticated", "A signed-in shopper is required.");
        }

        if (request.Items is null || request.Items.Count == 0)
        {
            throw new PaymentException(400, "EmptyOrder", "At least one catalog item is required.");
        }

        foreach (var item in request.Items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new PaymentException(400, "InvalidCatalogItem", "catalogItemId must be a positive integer.");
            }
            if (item.Quantity <= 0)
            {
                throw new PaymentException(400, "InvalidQuantity", "quantity must be greater than zero.");
            }
        }

        var ids = request.Items.Select(i => i.CatalogItemId).Distinct().ToArray();
        var catalogItems = await _db.CatalogItems
            .Where(c => ids.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var missing = ids.Where(id => catalogItems.All(c => c.Id != id)).ToArray();
        if (missing.Length > 0)
        {
            throw new PaymentException(
                400,
                "CatalogItemNotFound",
                $"Catalog item(s) not found: {string.Join(", ", missing)}.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var requested in request.Items)
        {
            var catalogItem = catalogItems.First(c => c.Id == requested.CatalogItemId);
            var productName = string.IsNullOrWhiteSpace(catalogItem.Name) ? $"Item {catalogItem.Id}" : catalogItem.Name;
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "eCatalog-item-default.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, productName, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, requested.Quantity));
        }

        var shipping = request.ShippingAddress;
        var address = new Address(
            string.IsNullOrWhiteSpace(shipping?.Street) ? "123 Main St." : shipping!.Street!,
            string.IsNullOrWhiteSpace(shipping?.City) ? "Kent" : shipping!.City!,
            string.IsNullOrWhiteSpace(shipping?.State) ? "OH" : shipping!.State!,
            string.IsNullOrWhiteSpace(shipping?.Country) ? "United States" : shipping!.Country!,
            string.IsNullOrWhiteSpace(shipping?.ZipCode) ? "44240" : shipping!.ZipCode!);

        var order = new Order(buyerId, address, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Created eShop order {OrderId} for shopper {BuyerId} with total {Total} {Currency} awaiting payment.",
            order.Id,
            buyerId,
            order.Total(),
            _gateway.Currency);

        return MapOrder(order, Array.Empty<PaymentRefund>());
    }

    public async Task<CreatePaymentMethodResponse> SaveCardAsync(
        string buyerId,
        SavePaymentMethodRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "Unauthenticated", "A signed-in shopper is required.");
        }

        var card = ResolveCard(
            request.Card,
            request.Number ?? request.CardNumber,
            request.Expiry ?? request.Expiration,
            request.SecurityCode ?? request.Cvv ?? request.Cvc,
            request.Name ?? request.CardholderName,
            request.BillingAddress);

        var requestId = $"eshop-vault-{Guid.NewGuid():N}";

        var vaulted = await _gateway.CreateVaultTokenAsync(
            card.ToSource(),
            requestId,
            cancellationToken);

        var paymentMethod = new PaymentMethod(
            buyerId,
            vaulted.Id,
            vaulted.Last4 ?? card.Number[^4..],
            vaulted.Brand,
            vaulted.Expiry ?? card.Expiry,
            vaulted.CardholderName ?? card.Name,
            vaulted.CustomerId);

        _db.PaymentMethods.Add(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Saved PayPal payment token {PaymentMethodId} for shopper {BuyerId} (brand {Brand}, last4 {Last4}).",
            paymentMethod.Id,
            buyerId,
            paymentMethod.Brand,
            paymentMethod.Last4);

        var dto = MapPaymentMethod(paymentMethod);
        return new CreatePaymentMethodResponse
        {
            PaymentMethodId = dto.PaymentMethodId,
            Brand = dto.Brand,
            Last4 = dto.Last4,
            Expiry = dto.Expiry,
            CardholderName = dto.CardholderName,
            PaymentMethod = dto
        };
    }

    public async Task<ListPaymentMethodsResponse> ListCardsAsync(
        string buyerId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "Unauthenticated", "A signed-in shopper is required.");
        }

        var cards = await _db.PaymentMethods
            .Where(m => m.BuyerId == buyerId)
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .ToListAsync(cancellationToken);

        var response = new ListPaymentMethodsResponse();
        response.PaymentMethods.AddRange(cards.Select(MapPaymentMethod));
        return response;
    }

    public async Task<DeletePaymentMethodResponse> DeleteCardAsync(
        string buyerId,
        int paymentMethodId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "Unauthenticated", "A signed-in shopper is required.");
        }

        var card = await _db.PaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId, cancellationToken);
        if (card is null)
        {
            throw new PaymentException(404, "PaymentMethodNotFound", "Saved card not found.");
        }

        if (string.IsNullOrWhiteSpace(card.CardId))
        {
            _db.PaymentMethods.Remove(card);
            await _db.SaveChangesAsync(cancellationToken);
            return new DeletePaymentMethodResponse { PaymentMethodId = paymentMethodId, Deleted = true };
        }

        try
        {
            await _gateway.DeleteVaultTokenAsync(card.CardId, cancellationToken);
        }
        catch (PaymentException ex) when (ex.ProviderStatusCode == 404)
        {
            _logger.LogInformation(
                "PayPal vault token for saved card {PaymentMethodId} was already absent; removing local record.",
                paymentMethodId);
        }

        _db.PaymentMethods.Remove(card);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation(
            "Deleted saved card {PaymentMethodId} for shopper {BuyerId}.",
            paymentMethodId,
            buyerId);

        return new DeletePaymentMethodResponse { PaymentMethodId = paymentMethodId, Deleted = true };
    }

    public async Task<List<OrderDto>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "Unauthenticated", "A signed-in shopper is required.");
        }

        var orders = await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToArray();
        var refunds = orderIds.Length == 0
            ? new List<PaymentRefund>()
            : await _db.PaymentRefunds.Where(r => orderIds.Contains(r.OrderId)).ToListAsync(cancellationToken);

        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());
        return orders
            .Select(o => MapOrder(o, refundsByOrder.TryGetValue(o.Id, out var list) ? list : new List<PaymentRefund>()))
            .ToList();
    }

    public async Task<OrderDto> PayOrderAsync(
        string buyerId,
        int orderId,
        PayOrderRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentException(401, "Unauthenticated", "A signed-in shopper is required.");
        }

        var order = await LoadOrderAsync(orderId, buyerId, cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "OrderNotFound", "Order not found.");
        }

        if (order.PaymentStatus is PaymentStatus.Authorized
            or PaymentStatus.Captured
            or PaymentStatus.PartiallyRefunded
            or PaymentStatus.Refunded)
        {
            return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
        }

        if (order.PaymentStatus == PaymentStatus.Voided)
        {
            throw new PaymentException(409, "OrderCancelled", "This order has been cancelled and cannot be paid.");
        }

        var savedId = request.PaymentMethodId ?? request.SavedPaymentMethodId;
        var hasCardDetails =
            request.Card is not null ||
            !string.IsNullOrWhiteSpace(request.Number) ||
            !string.IsNullOrWhiteSpace(request.CardNumber);

        if (savedId.HasValue && hasCardDetails)
        {
            throw new PaymentException(
                400,
                "AmbiguousPaymentSource",
                "Provide either card details or paymentMethodId, not both.");
        }
        if (!savedId.HasValue && !hasCardDetails)
        {
            throw new PaymentException(
                400,
                "PaymentSourceRequired",
                "Provide card details or a saved paymentMethodId.");
        }

        PayPalCardSource cardSource;
        int? paymentMethodId = null;
        if (savedId.HasValue)
        {
            var saved = await _db.PaymentMethods
                .FirstOrDefaultAsync(m => m.Id == savedId.Value && m.BuyerId == buyerId, cancellationToken);
            if (saved is null || string.IsNullOrWhiteSpace(saved.CardId))
            {
                throw new PaymentException(404, "PaymentMethodNotFound", "Saved card not found.");
            }
            paymentMethodId = saved.Id;
            cardSource = new PayPalCardSource(saved.CardId, null, null, null, null, null);
        }
        else
        {
            var card = ResolveCard(
                request.Card,
                request.Number ?? request.CardNumber,
                request.Expiry ?? request.Expiration,
                request.SecurityCode ?? request.Cvv ?? request.Cvc,
                request.Name ?? request.CardholderName,
                request.BillingAddress);
            cardSource = card.ToSource();
        }

        var amount = order.Total();
        if (amount <= 0)
        {
            throw new PaymentException(400, "InvalidOrderTotal", "Order total must be greater than zero.");
        }

        var claimId = $"authorize:{order.Id}";
        var claim = await AcquireClaimAsync(
            claimId,
            "authorize",
            order.Id,
            async existing =>
            {
                if (existing.Status == ClaimSucceeded)
                {
                    return ClaimDisposition.AlreadySucceeded;
                }
                if (existing.Status == ClaimPending)
                {
                    return ClaimDisposition.InProgress;
                }
                if (existing.Status == ClaimUnknown)
                {
                    var settled = await TrySettleAuthorizationFromProviderAsync(order, claimId, cancellationToken);
                    if (settled)
                    {
                        return ClaimDisposition.AlreadySucceeded;
                    }

                    var snapshot = await SafeGetOrderAsync(order.PayPalOrderId, cancellationToken);
                    if (snapshot is not null
                        && string.IsNullOrWhiteSpace(snapshot.AuthorizationId)
                        && (snapshot.Status == "CREATED" || snapshot.Status == "SAVED" || snapshot.Status == "APPROVED"))
                    {
                        return ClaimDisposition.ReleaseAndRetry;
                    }
                    return ClaimDisposition.Unknown;
                }
                return ClaimDisposition.ReleaseAndRetry;
            },
            cancellationToken);

        if (claim.Disposition == ClaimDisposition.AlreadySucceeded)
        {
            order = await LoadOrderAsync(orderId, buyerId, cancellationToken) ?? order;
            return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
        }
        if (claim.Disposition == ClaimDisposition.InProgress)
        {
            throw new PaymentException(409, "PaymentInProgress", "Payment for this order is already in progress.");
        }
        if (claim.Disposition == ClaimDisposition.Unknown)
        {
            throw new PaymentException(
                503,
                "PaymentOutcomeUnknown",
                $"The previous payment attempt for order {order.Id} has an unknown outcome. Check the order before retrying.",
                isUnknownOutcome: true);
        }
        if (claim.Claim is null)
        {
            throw new PaymentException(409, "PaymentConflict", "Could not start payment for this order.");
        }

        var activeClaim = claim.Claim;
        var fingerprint = FingerprintSource(paymentMethodId, cardSource);
        var orderKey = OrderKeyHash(order);
        var requestIdCreate = $"eshop-{order.Id}-{orderKey}-create-{fingerprint}";
        var requestIdAuthorize = $"eshop-{order.Id}-{orderKey}-auth-{fingerprint}";

        try
        {
            PayPalOrderSnapshot authorized = null!;
            if (string.IsNullOrWhiteSpace(order.PayPalOrderId))
            {
                if (string.IsNullOrWhiteSpace(order.PayPalInvoiceId))
                {
                    order.SetPayPalInvoiceId($"ESHOP-{order.Id}-{Guid.NewGuid():N}");
                    await _db.SaveChangesAsync(cancellationToken);
                }

                PayPalOrderSnapshot created;
                try
                {
                    created = await _gateway.CreateOrderAsync(
                        order.Id,
                        amount,
                        requestIdCreate,
                        order.PayPalInvoiceId!,
                        cardSource,
                        cancellationToken);
                }
                catch (PaymentException ex) when (ex.IsUnknownOutcome)
                {
                    _logger.LogWarning(
                        ex,
                        "CreateOrder for eShop order {OrderId} had an unknown outcome; retrying once with the same request id.",
                        order.Id);
                    created = await _gateway.CreateOrderAsync(
                        order.Id,
                        amount,
                        requestIdCreate,
                        order.PayPalInvoiceId!,
                        cardSource,
                        cancellationToken);
                }

                if (string.IsNullOrWhiteSpace(created.Id))
                {
                    throw new PaymentException(502, "ProviderInvalidResponse", "PayPal did not return an order id.");
                }

                order.SetPayPalOrderId(created.Id);
                await _db.SaveChangesAsync(cancellationToken);
                _logger.LogInformation(
                    "Created PayPal order {PayPalOrderId} for eShop order {OrderId} with amount {Amount} {Currency}.",
                    created.Id,
                    order.Id,
                    amount,
                    _gateway.Currency);

                if (created.RequiresPayerAction)
                {
                    order.RecordPaymentFailure("PayPal requires shopper approval in a browser.");
                    await _db.SaveChangesAsync(cancellationToken);
                    throw new PaymentException(
                        422,
                        "PayerActionRequired",
                        "PayPal requires the shopper to approve this card payment in a browser; the browser approval round-trip is not supported.");
                }

                if (!string.IsNullOrWhiteSpace(created.AuthorizationId))
                {
                    authorized = created;
                }
            }

            if (string.IsNullOrWhiteSpace(authorized?.AuthorizationId))
            {
                try
                {
                    authorized = await _gateway.AuthorizeOrderAsync(
                        order.PayPalOrderId!,
                        cardSource,
                        requestIdAuthorize,
                        cancellationToken);
                }
                catch (PaymentException ex) when (ex.IsUnknownOutcome)
                {
                    var settled = await TrySettleAuthorizationFromProviderAsync(order, activeClaim.Id, cancellationToken);
                    if (settled)
                    {
                        order = await LoadOrderAsync(orderId, buyerId, cancellationToken) ?? order;
                        return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
                    }

                    await MarkClaimUnknownAsync(activeClaim, order.PayPalOrderId, cancellationToken);
                    throw new PaymentException(
                        503,
                        "PaymentOutcomeUnknown",
                        $"Payment outcome for order {order.Id} is unknown. Check GET /api/my-orders before retrying.",
                        isUnknownOutcome: true,
                        innerException: ex);
                }
            }

            if (authorized.RequiresPayerAction)
            {
                order.RecordPaymentFailure("PayPal requires shopper approval in a browser.");
                await _db.SaveChangesAsync(cancellationToken);
                throw new PaymentException(
                    422,
                    "PayerActionRequired",
                    "PayPal requires the shopper to approve this card payment in a browser; the browser approval round-trip is not supported.");
            }

            var authorizationId = authorized.AuthorizationId;
            var authorizationStatus = authorized.AuthorizationStatus;
            var authorizationCreatedAt = authorized.AuthorizationCreatedAt;
            var authorizationExpiresAt = authorized.AuthorizationExpiresAt;

            if (string.IsNullOrWhiteSpace(authorizationId))
            {
                var refreshed = await _gateway.GetOrderAsync(order.PayPalOrderId!, cancellationToken);
                authorizationId = refreshed.AuthorizationId;
                authorizationStatus = refreshed.AuthorizationStatus;
                authorizationCreatedAt = refreshed.AuthorizationCreatedAt;
                authorizationExpiresAt = refreshed.AuthorizationExpiresAt;
            }

            if (string.IsNullOrWhiteSpace(authorizationId))
            {
                throw new PaymentException(
                    502,
                    "ProviderInvalidResponse",
                    "PayPal did not return an authorization id for the payment.");
            }

            var status = authorizationStatus ?? authorized.Status ?? "CREATED";
            if (string.Equals(status, "DENIED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentException(422, "AuthorizationDenied", "PayPal denied the card authorization.");
            }

            order.RecordAuthorization(
                order.PayPalOrderId!,
                authorizationId,
                status,
                authorizationCreatedAt ?? DateTimeOffset.UtcNow,
                authorizationExpiresAt,
                _gateway.Currency,
                paymentMethodId);

            activeClaim.Status = ClaimSucceeded;
            activeClaim.ResultReference = authorizationId;
            activeClaim.CompletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Authorized PayPal order {PayPalOrderId} for eShop order {OrderId}: authorization {AuthorizationId} status {Status}, amount {Amount} {Currency}.",
                order.PayPalOrderId,
                order.Id,
                authorizationId,
                status,
                amount,
                _gateway.Currency);

            return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
        }
        catch (PaymentException ex) when (ex.IsUnknownOutcome)
        {
            await MarkClaimUnknownAsync(activeClaim, order.PayPalOrderId, cancellationToken);
            throw;
        }
        catch (PaymentException ex)
        {
            await ReleaseClaimAsync(activeClaim, cancellationToken);
            order.RecordPaymentFailure(ex.Message);
            await _db.SaveChangesAsync(cancellationToken);
            throw;
        }
    }

    public async Task<OrderDto> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await LoadOrderAsync(orderId, null, cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "OrderNotFound", "Order not found.");
        }

        if (order.PaymentStatus is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
        }

        if (order.PaymentStatus == PaymentStatus.Voided)
        {
            throw new PaymentException(409, "OrderCancelled", "A cancelled order cannot be fulfilled.");
        }

        if (order.PaymentStatus is PaymentStatus.AwaitingPayment or PaymentStatus.Failed)
        {
            throw new PaymentException(409, "OrderNotAuthorized", "Order has not been authorized and cannot be fulfilled.");
        }

        if (string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw new PaymentException(409, "AuthorizationMissing", "Order has no PayPal authorization to capture.");
        }

        var claimId = $"capture:{order.Id}";
        var claim = await AcquireClaimAsync(
            claimId,
            "capture",
            order.Id,
            async existing =>
            {
                if (existing.Status == ClaimSucceeded) return ClaimDisposition.AlreadySucceeded;
                if (existing.Status == ClaimPending) return ClaimDisposition.InProgress;
                if (existing.Status == ClaimUnknown)
                {
                    var settled = await TrySettleCaptureFromProviderAsync(order, cancellationToken);
                    return settled ? ClaimDisposition.AlreadySucceeded : ClaimDisposition.Unknown;
                }
                return ClaimDisposition.ReleaseAndRetry;
            },
            cancellationToken);

        if (claim.Disposition == ClaimDisposition.AlreadySucceeded)
        {
            order = await LoadOrderAsync(orderId, null, cancellationToken) ?? order;
            return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
        }
        if (claim.Disposition == ClaimDisposition.InProgress)
        {
            throw new PaymentException(409, "FulfilmentInProgress", "Fulfilment for this order is already in progress.");
        }
        if (claim.Disposition == ClaimDisposition.Unknown)
        {
            throw new PaymentException(
                503,
                "CaptureOutcomeUnknown",
                $"The capture outcome for order {order.Id} is unknown. Re-check the order before retrying.",
                isUnknownOutcome: true);
        }
        if (claim.Claim is null)
        {
            throw new PaymentException(409, "FulfilmentConflict", "Could not start fulfilment for this order.");
        }

        var activeClaim = claim.Claim;
        var authorizationId = order.PayPalAuthorizationId!;
        var authorizationStatus = order.AuthorizationStatus ?? "CREATED";
        var amount = order.Total();

        try
        {
            var authSnapshot = await _gateway.GetAuthorizationAsync(authorizationId, cancellationToken);
            authorizationStatus = authSnapshot.Status ?? authorizationStatus;
            order.RecordAuthorizationStatus(authorizationStatus, authSnapshot.ExpiresAt);
            await _db.SaveChangesAsync(cancellationToken);

            if (string.Equals(authorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(authorizationStatus, "DENIED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentException(
                    409,
                    "AuthorizationUnavailable",
                    $"Authorization {authorizationId} for order {order.Id} is {authorizationStatus} and can no longer be captured. Operator action: obtain a new payment authorization from the shopper or cancel the order.");
            }

            if (string.Equals(authorizationStatus, "CAPTURED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(authorizationStatus, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
            {
                var settled = await TrySettleCaptureFromProviderAsync(order, cancellationToken);
                if (settled)
                {
                    order = await LoadOrderAsync(orderId, null, cancellationToken) ?? order;
                    return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
                }
                throw new PaymentException(
                    409,
                    "AuthorizationAlreadyCaptured",
                    $"Authorization {authorizationId} for order {order.Id} is already {authorizationStatus}; operator action: inspect the order payment state and reconcile.");
            }

            var now = DateTimeOffset.UtcNow;
            var honorPeriodEnded = authSnapshot.CreatedAt.HasValue && now > authSnapshot.CreatedAt.Value.AddDays(3);
            var expired = authSnapshot.ExpiresAt.HasValue && now >= authSnapshot.ExpiresAt.Value;
            var reauthorized = false;

            if (string.Equals(authorizationStatus, "CREATED", StringComparison.OrdinalIgnoreCase)
                && (honorPeriodEnded || expired))
            {
                _logger.LogInformation(
                    "Authorization {AuthorizationId} for order {OrderId} is stale (created {CreatedAt}, expires {ExpiresAt}); reauthorizing before capture.",
                    authorizationId,
                    order.Id,
                    authSnapshot.CreatedAt,
                    authSnapshot.ExpiresAt);
                var renewed = await ReauthorizeOrThrowOperatorActionAsync(order, authorizationId, amount, cancellationToken);
                authorizationId = renewed.Id ?? authorizationId;
                authorizationStatus = renewed.Status ?? "CREATED";
                order.RecordReauthorization(
                    authorizationId,
                    authorizationStatus,
                    renewed.CreatedAt,
                    renewed.ExpiresAt);
                await _db.SaveChangesAsync(cancellationToken);
                reauthorized = true;
            }

            PayPalCaptureResult capture;
            try
            {
                capture = await CaptureWithReauthorizeFallbackAsync(
                    order,
                    authorizationId,
                    amount,
                    authorizationStatus,
                    reauthorized,
                    cancellationToken);
            }
            catch (PaymentException ex) when (ex.IsUnknownOutcome)
            {
                var settled = await TrySettleCaptureFromProviderAsync(order, cancellationToken);
                if (settled)
                {
                    order = await LoadOrderAsync(orderId, null, cancellationToken) ?? order;
                    return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
                }

                await MarkClaimUnknownAsync(activeClaim, order.PayPalOrderId, cancellationToken);
                throw new PaymentException(
                    503,
                    "CaptureOutcomeUnknown",
                    $"Capture outcome for order {order.Id} is unknown. Re-check the order before retrying.",
                    isUnknownOutcome: true,
                    innerException: ex);
            }

            if (string.IsNullOrWhiteSpace(capture.Id))
            {
                throw new PaymentException(502, "ProviderInvalidResponse", "PayPal did not return a capture id.");
            }

            var fee = capture.PayPalFee;
            var net = capture.NetAmount;
            var currency = capture.Currency ?? order.PaymentCurrency ?? _gateway.Currency;
            if (fee is null || net is null)
            {
                var details = await _gateway.GetCaptureAsync(capture.Id, cancellationToken);
                if (details is not null)
                {
                    fee ??= details.PayPalFee;
                    net ??= details.NetAmount;
                    currency = details.Currency ?? currency;
                }
            }

            order.RecordCapture(
                capture.Id,
                capture.Status ?? "COMPLETED",
                capture.Amount ?? amount,
                fee,
                net,
                currency);

            activeClaim.Status = ClaimSucceeded;
            activeClaim.ResultReference = capture.Id;
            activeClaim.CompletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Captured PayPal payment {CaptureId} for eShop order {OrderId}: amount {CapturedAmount} {Currency}, fee {Fee}, net {Net}.",
                capture.Id,
                order.Id,
                order.CapturedAmount,
                order.PaymentCurrency,
                order.PayPalFeeAmount,
                order.NetAmount);

            return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
        }
        catch (PaymentException ex) when (ex.IsUnknownOutcome)
        {
            await MarkClaimUnknownAsync(activeClaim, order.PayPalOrderId, cancellationToken);
            throw;
        }
        catch (PaymentException)
        {
            await ReleaseClaimAsync(activeClaim, cancellationToken);
            throw;
        }
    }

    public async Task<OrderDto> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await LoadOrderAsync(orderId, null, cancellationToken);
        if (order is null)
        {
            throw new PaymentException(404, "OrderNotFound", "Order not found.");
        }

        if (order.PaymentStatus == PaymentStatus.Voided)
        {
            return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
        }

        if (order.PaymentStatus is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            throw new PaymentException(409, "OrderAlreadyFulfilled", "A fulfilled order cannot be cancelled; use the refunds endpoint.");
        }

        if (order.PaymentStatus is PaymentStatus.AwaitingPayment or PaymentStatus.Failed)
        {
            throw new PaymentException(409, "NoAuthorizationToCancel", "Order has no held authorization to cancel.");
        }

        if (string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw new PaymentException(409, "AuthorizationMissing", "Order has no PayPal authorization to void.");
        }

        var claimId = $"void:{order.Id}";
        var claim = await AcquireClaimAsync(
            claimId,
            "void",
            order.Id,
            async existing =>
            {
                if (existing.Status == ClaimSucceeded) return ClaimDisposition.AlreadySucceeded;
                if (existing.Status == ClaimPending) return ClaimDisposition.InProgress;
                if (existing.Status == ClaimUnknown)
                {
                    var settled = await TrySettleVoidFromProviderAsync(order, cancellationToken);
                    return settled ? ClaimDisposition.AlreadySucceeded : ClaimDisposition.Unknown;
                }
                return ClaimDisposition.ReleaseAndRetry;
            },
            cancellationToken);

        if (claim.Disposition == ClaimDisposition.AlreadySucceeded)
        {
            order = await LoadOrderAsync(orderId, null, cancellationToken) ?? order;
            return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
        }
        if (claim.Disposition == ClaimDisposition.InProgress)
        {
            throw new PaymentException(409, "CancellationInProgress", "Cancellation for this order is already in progress.");
        }
        if (claim.Disposition == ClaimDisposition.Unknown)
        {
            throw new PaymentException(
                503,
                "VoidOutcomeUnknown",
                $"The cancellation outcome for order {order.Id} is unknown. Re-check the order before retrying.",
                isUnknownOutcome: true);
        }
        if (claim.Claim is null)
        {
            throw new PaymentException(409, "CancellationConflict", "Could not start cancellation for this order.");
        }

        var activeClaim = claim.Claim;
        var authorizationId = order.PayPalAuthorizationId!;
        var orderKey = OrderKeyHash(order);

        try
        {
            PayPalAuthorizationSnapshot voided;
            try
            {
                voided = await _gateway.VoidAuthorizationAsync(
                    authorizationId,
                    $"eshop-{order.Id}-{orderKey}-void",
                    cancellationToken);
            }
            catch (PaymentException ex) when (ex.IsUnknownOutcome)
            {
                var settled = await TrySettleVoidFromProviderAsync(order, cancellationToken);
                if (settled)
                {
                    order = await LoadOrderAsync(orderId, null, cancellationToken) ?? order;
                    return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
                }

                await MarkClaimUnknownAsync(activeClaim, order.PayPalOrderId, cancellationToken);
                throw new PaymentException(
                    503,
                    "VoidOutcomeUnknown",
                    $"Cancellation outcome for order {order.Id} is unknown. Re-check the order before retrying.",
                    isUnknownOutcome: true,
                    innerException: ex);
            }
            catch (PaymentException ex) when (ex.ProviderStatusCode is 404 or 409)
            {
                var auth = await _gateway.GetAuthorizationAsync(authorizationId, cancellationToken);
                if (string.Equals(auth.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                {
                    voided = auth;
                }
                else
                {
                    throw;
                }
            }

            var status = voided.Status ?? "VOIDED";
            order.RecordVoid(status);
            activeClaim.Status = ClaimSucceeded;
            activeClaim.ResultReference = authorizationId;
            activeClaim.CompletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Voided authorization {AuthorizationId} for eShop order {OrderId}; status {Status}.",
                authorizationId,
                order.Id,
                status);

            return MapOrder(order, await LoadRefundsAsync(order.Id, cancellationToken));
        }
        catch (PaymentException ex) when (ex.IsUnknownOutcome)
        {
            await MarkClaimUnknownAsync(activeClaim, order.PayPalOrderId, cancellationToken);
            throw;
        }
        catch (PaymentException)
        {
            await ReleaseClaimAsync(activeClaim, cancellationToken);
            throw;
        }
    }

    public async Task<RefundOrderResponse> RefundOrderAsync(
        int orderId,
        RefundOrderRequest request,
        string? headerIdempotencyKey,
        string buyerId,
        bool isAdministrator,
        CancellationToken cancellationToken)
    {
        var order = await LoadOrderAsync(orderId, null, cancellationToken);
        if (order is null || (!isAdministrator && !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal)))
        {
            throw new PaymentException(404, "OrderNotFound", "Order not found.");
        }

        if (order.PaymentStatus is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded))
        {
            throw new PaymentException(409, "OrderNotCaptured", "Only a captured order can be refunded.");
        }

        if (string.IsNullOrWhiteSpace(order.PayPalCaptureId))
        {
            throw new PaymentException(409, "CaptureMissing", "Order has no PayPal capture to refund.");
        }

        var idempotencyKey = (request.IdempotencyKey ?? headerIdempotencyKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentException(400, "IdempotencyKeyRequired", "A caller-supplied idempotency key is required.");
        }
        if (idempotencyKey.Length > 108)
        {
            throw new PaymentException(400, "IdempotencyKeyTooLong", "Idempotency key must be 108 characters or fewer.");
        }

        var existingByKey = await _db.PaymentRefunds
            .FirstOrDefaultAsync(r => r.OrderId == order.Id && r.IdempotencyKey == idempotencyKey, cancellationToken);
        if (existingByKey is not null)
        {
            return MapRefundResponse(order, existingByKey);
        }

        var refunds = await LoadRefundsAsync(order.Id, cancellationToken);
        var captured = order.CapturedAmount ?? 0m;
        var refunded = refunds
            .Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            .Sum(r => r.Amount);
        var remaining = captured - refunded;
        if (remaining <= 0)
        {
            throw new PaymentException(409, "AlreadyRefunded", "Order has already been fully refunded.");
        }

        decimal amount;
        if (request.Amount.HasValue)
        {
            amount = decimal.Round(request.Amount.Value, 2, MidpointRounding.AwayFromZero);
            if (amount <= 0)
            {
                throw new PaymentException(400, "InvalidRefundAmount", "Refund amount must be greater than zero.");
            }
            if (amount > remaining)
            {
                throw new PaymentException(
                    400,
                    "RefundExceedsCaptured",
                    $"Refund amount {amount.ToString("0.00", CultureInfo.InvariantCulture)} exceeds the remaining refundable amount of {remaining.ToString("0.00", CultureInfo.InvariantCulture)}.");
            }
        }
        else
        {
            amount = remaining;
        }

        var claimId = $"refund:{order.Id}:{idempotencyKey}";
        var claim = await AcquireClaimAsync(
            claimId,
            "refund",
            order.Id,
            async existing =>
            {
                if (existing.Status == ClaimSucceeded)
                {
                    return ClaimDisposition.AlreadySucceeded;
                }
                if (existing.Status == ClaimPending)
                {
                    return ClaimDisposition.InProgress;
                }
                if (existing.Status == ClaimUnknown)
                {
                    var settled = await TrySettleRefundFromProviderAsync(order, idempotencyKey, cancellationToken);
                    return settled ? ClaimDisposition.AlreadySucceeded : ClaimDisposition.Unknown;
                }
                return ClaimDisposition.ReleaseAndRetry;
            },
            cancellationToken);

        if (claim.Disposition == ClaimDisposition.AlreadySucceeded)
        {
            var existingRefund = await _db.PaymentRefunds
                .FirstOrDefaultAsync(r => r.OrderId == order.Id && r.IdempotencyKey == idempotencyKey, cancellationToken);
            if (existingRefund is not null)
            {
                return MapRefundResponse(order, existingRefund);
            }
            throw new PaymentException(409, "RefundConflict", "Refund was already recorded; reload the order to view it.");
        }
        if (claim.Disposition == ClaimDisposition.InProgress)
        {
            throw new PaymentException(409, "RefundInProgress", "A refund with this idempotency key is already in progress.");
        }
        if (claim.Disposition == ClaimDisposition.Unknown)
        {
            throw new PaymentException(
                503,
                "RefundOutcomeUnknown",
                $"The refund outcome for order {order.Id} and key '{idempotencyKey}' is unknown. Check the order before retrying.",
                isUnknownOutcome: true);
        }
        if (claim.Claim is null)
        {
            throw new PaymentException(409, "RefundConflict", "Could not start refund for this order.");
        }

        var activeClaim = claim.Claim;
        var payPalRefundRequestId = $"eshop-{order.Id}-{OrderKeyHash(order)}-refund-{ShortHash(idempotencyKey)}";
        try
        {
            PayPalRefundResult result;
            try
            {
                result = await _gateway.RefundCaptureAsync(
                    order.PayPalCaptureId!,
                    amount,
                    idempotencyKey,
                    payPalRefundRequestId,
                    request.NoteToPayer,
                    cancellationToken);
            }
            catch (PaymentException ex) when (ex.IsUnknownOutcome)
            {
                var settled = await TrySettleRefundFromProviderAsync(order, idempotencyKey, cancellationToken);
                if (settled)
                {
                    var settledRefund = await _db.PaymentRefunds
                        .FirstOrDefaultAsync(r => r.OrderId == order.Id && r.IdempotencyKey == idempotencyKey, cancellationToken);
                    if (settledRefund is not null)
                    {
                        return MapRefundResponse(order, settledRefund);
                    }
                }

                try
                {
                    result = await _gateway.RefundCaptureAsync(
                        order.PayPalCaptureId!,
                        amount,
                        idempotencyKey,
                        payPalRefundRequestId,
                        request.NoteToPayer,
                        cancellationToken);
                }
                catch (PaymentException retryEx) when (retryEx.IsUnknownOutcome)
                {
                    await MarkClaimUnknownAsync(activeClaim, order.PayPalOrderId, cancellationToken);
                    throw new PaymentException(
                        503,
                        "RefundOutcomeUnknown",
                        $"Refund outcome for order {order.Id} and key '{idempotencyKey}' is unknown. Check the order before retrying.",
                        isUnknownOutcome: true,
                        innerException: retryEx);
                }
            }

            var refundId = result.Id;
            if (string.IsNullOrWhiteSpace(refundId))
            {
                var found = await FindRefundInOrderAsync(order, idempotencyKey, cancellationToken);
                if (found is not null)
                {
                    refundId = found.Id;
                }
            }
            if (string.IsNullOrWhiteSpace(refundId))
            {
                throw new PaymentException(502, "ProviderInvalidResponse", "PayPal did not return a refund id.");
            }

            var status = result.Status ?? "COMPLETED";
            var refundAmount = result.Amount ?? amount;
            var currency = result.Currency ?? order.PaymentCurrency ?? _gateway.Currency;
            var paymentRefund = new PaymentRefund(
                order.Id,
                refundId,
                refundAmount,
                currency,
                status,
                idempotencyKey);
            _db.PaymentRefunds.Add(paymentRefund);

            var newTotalRefunded = refunded + refundAmount;
            order.RecordRefund(newTotalRefunded);

            activeClaim.Status = ClaimSucceeded;
            activeClaim.ResultReference = refundId;
            activeClaim.CompletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Refunded {Amount} {Currency} on order {OrderId}: PayPal refund {RefundId} status {Status}, total refunded {TotalRefunded}.",
                refundAmount,
                currency,
                order.Id,
                refundId,
                status,
                newTotalRefunded);

            return MapRefundResponse(order, paymentRefund);
        }
        catch (PaymentException ex) when (ex.IsUnknownOutcome)
        {
            await MarkClaimUnknownAsync(activeClaim, order.PayPalOrderId, cancellationToken);
            throw;
        }
        catch (PaymentException)
        {
            await ReleaseClaimAsync(activeClaim, cancellationToken);
            throw;
        }
    }

    public async Task<ReconciliationResponse> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        if (to < from)
        {
            throw new PaymentException(400, "InvalidRange", "'to' must be greater than or equal to 'from'.");
        }

        var search = await _gateway.SearchTransactionsAsync(from, to, cancellationToken);

        var allOrders = await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .ToListAsync(cancellationToken);
        var allRefunds = await _db.PaymentRefunds.ToListAsync(cancellationToken);
        var refundsByOrder = allRefunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());

        var ordersInRange = allOrders
            .Where(o => o.OrderDate >= from && o.OrderDate <= to)
            .OrderBy(o => o.OrderDate)
            .ThenBy(o => o.Id)
            .ToList();

        var paypalIdToOrder = new Dictionary<string, (int OrderId, string Method)>(StringComparer.OrdinalIgnoreCase);
        var invoiceIdToOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var customIdToOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var order in ordersInRange)
        {
            AddPayPalId(paypalIdToOrder, order.PayPalOrderId, order.Id, "paypal_order_id");
            AddPayPalId(paypalIdToOrder, order.PayPalAuthorizationId, order.Id, "authorization_id");
            AddPayPalId(paypalIdToOrder, order.PayPalCaptureId, order.Id, "capture_id");
            if (refundsByOrder.TryGetValue(order.Id, out var orderRefunds))
            {
                foreach (var refund in orderRefunds)
                {
                    AddPayPalId(paypalIdToOrder, refund.PayPalRefundId, order.Id, "refund_id");
                }
            }
            if (!string.IsNullOrWhiteSpace(order.PayPalInvoiceId))
            {
                invoiceIdToOrder[order.PayPalInvoiceId!] = order.Id;
                customIdToOrder[order.PayPalInvoiceId!] = order.Id;
            }
        }

        var matchedTransactionIdsByOrder = ordersInRange.ToDictionary(o => o.Id, _ => new List<string>());
        var transactionDtos = new List<ReconciliationTransactionDto>();
        foreach (var tx in search.Transactions)
        {
            int? matchedOrderId = null;
            string? matchMethod = null;

            if (!string.IsNullOrWhiteSpace(tx.TransactionId)
                && paypalIdToOrder.TryGetValue(tx.TransactionId!, out var idMatch))
            {
                matchedOrderId = idMatch.OrderId;
                matchMethod = idMatch.Method;
            }
            else if (!string.IsNullOrWhiteSpace(tx.ReferenceId)
                && paypalIdToOrder.TryGetValue(tx.ReferenceId!, out var refMatch))
            {
                matchedOrderId = refMatch.OrderId;
                matchMethod = "paypal_reference_id";
            }
            else if (!string.IsNullOrWhiteSpace(tx.InvoiceId)
                && invoiceIdToOrder.TryGetValue(tx.InvoiceId!, out var invoiceOrderId))
            {
                matchedOrderId = invoiceOrderId;
                matchMethod = "invoice_id";
            }
            else if (!string.IsNullOrWhiteSpace(tx.CustomId)
                && customIdToOrder.TryGetValue(tx.CustomId!, out var customOrderId))
            {
                matchedOrderId = customOrderId;
                matchMethod = "custom_id";
            }
            else if (!string.IsNullOrWhiteSpace(tx.CustomId)
                && invoiceIdToOrder.TryGetValue(tx.CustomId!, out var customInvoiceOrderId))
            {
                matchedOrderId = customInvoiceOrderId;
                matchMethod = "invoice_id";
            }

            if (matchedOrderId.HasValue
                && !string.IsNullOrWhiteSpace(tx.TransactionId)
                && !matchedTransactionIdsByOrder[matchedOrderId.Value].Contains(tx.TransactionId!))
            {
                matchedTransactionIdsByOrder[matchedOrderId.Value].Add(tx.TransactionId!);
            }

            transactionDtos.Add(new ReconciliationTransactionDto
            {
                TransactionId = tx.TransactionId,
                Status = tx.Status,
                EventCode = tx.EventCode,
                Amount = tx.Amount,
                Currency = tx.Currency,
                Fee = tx.Fee,
                Date = tx.Date,
                InvoiceId = tx.InvoiceId,
                CustomId = tx.CustomId,
                ReferenceId = tx.ReferenceId,
                InstrumentType = tx.InstrumentType,
                MatchedOrderId = matchedOrderId,
                MatchMethod = matchMethod,
                Matched = matchedOrderId.HasValue
            });
        }

        var orderDtos = new List<ReconciliationOrderDto>();
        foreach (var order in ordersInRange)
        {
            var refundIds = refundsByOrder.TryGetValue(order.Id, out var orderRefunds)
                ? orderRefunds.Select(r => r.PayPalRefundId).ToList()
                : new List<string>();
            var matchedIds = matchedTransactionIdsByOrder[order.Id];
            orderDtos.Add(new ReconciliationOrderDto
            {
                OrderId = order.Id,
                PaymentStatus = order.PaymentStatus.ToString(),
                Total = order.Total(),
                Currency = order.PaymentCurrency ?? string.Empty,
                OrderDate = order.OrderDate,
            PayPalOrderId = order.PayPalOrderId,
            PayPalInvoiceId = order.PayPalInvoiceId,
                AuthorizationId = order.PayPalAuthorizationId,
                CaptureId = order.PayPalCaptureId,
                RefundIds = refundIds,
                MatchedTransactionIds = matchedIds,
                Matched = matchedIds.Count > 0
            });
        }

        var payPalDataAvailable = transactionDtos.Count > 0;
        var unmatchedOrders = !payPalDataAvailable
            ? new List<ReconciliationOrderDto>()
            : orderDtos
                .Where(o => !o.Matched
                    && (o.PaymentStatus == nameof(PaymentStatus.Authorized)
                        || o.PaymentStatus == nameof(PaymentStatus.Captured)
                        || o.PaymentStatus == nameof(PaymentStatus.PartiallyRefunded)
                        || o.PaymentStatus == nameof(PaymentStatus.Refunded)))
                .ToList();

        var response = new ReconciliationResponse
        {
            From = from,
            To = to,
            Complete = search.Complete,
            Truncated = search.Truncated,
            PayPalDataAvailable = payPalDataAvailable,
            PagesFetched = search.PagesFetched,
            PaypalTransactionCount = transactionDtos.Count,
            PaypalTransactions = transactionDtos,
            Orders = orderDtos,
            UnmatchedPaypalTransactions = transactionDtos.Where(t => !t.Matched).ToList(),
            UnmatchedOrders = unmatchedOrders
        };

        _logger.LogInformation(
            "Reconciliation {From}..{To}: {TransactionCount} PayPal transactions over {Pages} page(s), {OrderCount} eShop orders, {UnmatchedTransactions} unmatched PayPal, {UnmatchedOrders} unmatched eShop, complete={Complete}, truncated={Truncated}.",
            from,
            to,
            transactionDtos.Count,
            search.PagesFetched,
            orderDtos.Count,
            response.UnmatchedPaypalTransactions.Count,
            response.UnmatchedOrders.Count,
            response.Complete,
            response.Truncated);

        return response;
    }

    private async Task<PayPalAuthorizationSnapshot> ReauthorizeOrThrowOperatorActionAsync(
        Order order,
        string authorizationId,
        decimal amount,
        CancellationToken cancellationToken)
    {
        try
        {
            var orderKey = OrderKeyHash(order);
            var renewed = await _gateway.ReauthorizeAsync(
                authorizationId,
                amount,
                $"eshop-{order.Id}-{orderKey}-reauthorize",
                cancellationToken);
            if (string.IsNullOrWhiteSpace(renewed.Id))
            {
                throw new PaymentException(502, "ProviderInvalidResponse", "PayPal did not return a reauthorized payment id.");
            }
            return renewed;
        }
        catch (PaymentException ex) when (ex.IsUnknownOutcome)
        {
            throw;
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning(
                ex,
                "Reauthorization failed for order {OrderId} authorization {AuthorizationId}.",
                order.Id,
                authorizationId);
            throw new PaymentException(
                409,
                "AuthorizationCannotBeRenewed",
                $"Authorization {authorizationId} for order {order.Id} can no longer be renewed ({ex.Message}). Operator action: contact the shopper for a new payment method or cancel the order; this authorization cannot be captured.",
                ex.ProviderStatusCode,
                ex.ProviderErrorName,
                ex.DebugId,
                ex.Issues,
                innerException: ex);
        }
    }

    private async Task<PayPalCaptureResult> CaptureWithReauthorizeFallbackAsync(
        Order order,
        string authorizationId,
        decimal amount,
        string authorizationStatus,
        bool alreadyReauthorized,
        CancellationToken cancellationToken)
    {
        try
        {
            var orderKey = OrderKeyHash(order);
            return await _gateway.CaptureAuthorizationAsync(
                authorizationId,
                amount,
                order.Id,
                $"eshop-{order.Id}-{orderKey}-capture",
                cancellationToken);
        }
        catch (PaymentException ex) when (!ex.IsUnknownOutcome
            && !alreadyReauthorized
            && ex.ProviderStatusCode == 422
            && string.Equals(authorizationStatus, "CREATED", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                ex,
                "Capture for order {OrderId} authorization {AuthorizationId} was rejected; attempting reauthorization and a single retry.",
                order.Id,
                authorizationId);
            var renewed = await ReauthorizeOrThrowOperatorActionAsync(order, authorizationId, amount, cancellationToken);
            var newAuthorizationId = renewed.Id!;
            order.RecordReauthorization(
                newAuthorizationId,
                renewed.Status ?? "CREATED",
                renewed.CreatedAt,
                renewed.ExpiresAt);
            await _db.SaveChangesAsync(cancellationToken);

            var orderKey = OrderKeyHash(order);
            return await _gateway.CaptureAuthorizationAsync(
                newAuthorizationId,
                amount,
                order.Id,
                $"eshop-{order.Id}-{orderKey}-capture-retry",
                cancellationToken);
        }
    }

    private async Task<bool> TrySettleAuthorizationFromProviderAsync(
        Order order,
        string claimId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            return false;
        }

        PayPalOrderSnapshot snapshot;
        try
        {
            snapshot = await _gateway.GetOrderAsync(order.PayPalOrderId, cancellationToken);
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning(ex, "Could not re-read PayPal order {PayPalOrderId} to settle authorization outcome.", order.PayPalOrderId);
            return false;
        }

        if (string.IsNullOrWhiteSpace(snapshot.AuthorizationId))
        {
            return false;
        }

        order.RecordAuthorization(
            order.PayPalOrderId,
            snapshot.AuthorizationId,
            snapshot.AuthorizationStatus ?? snapshot.Status ?? "CREATED",
            snapshot.AuthorizationCreatedAt ?? DateTimeOffset.UtcNow,
            snapshot.AuthorizationExpiresAt,
            _gateway.Currency,
            order.PaymentMethodId);

        var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
        if (claim is not null)
        {
            claim.Status = ClaimSucceeded;
            claim.ResultReference = snapshot.AuthorizationId;
            claim.CompletedAt = DateTimeOffset.UtcNow;
        }
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Settled unknown authorization outcome for order {OrderId} from PayPal order {PayPalOrderId}: authorization {AuthorizationId}.",
            order.Id,
            order.PayPalOrderId,
            snapshot.AuthorizationId);
        return true;
    }

    private async Task<bool> TrySettleCaptureFromProviderAsync(Order order, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            return false;
        }

        PayPalOrderSnapshot snapshot;
        try
        {
            snapshot = await _gateway.GetOrderAsync(order.PayPalOrderId, cancellationToken);
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning(ex, "Could not re-read PayPal order {PayPalOrderId} to settle capture outcome.", order.PayPalOrderId);
            return false;
        }

        if (string.IsNullOrWhiteSpace(snapshot.CaptureId))
        {
            return false;
        }

        var amount = snapshot.CapturedAmount ?? order.Total();
        var fee = snapshot.PayPalFee;
        var net = snapshot.NetAmount;
        if (fee is null || net is null)
        {
            var details = await _gateway.GetCaptureAsync(snapshot.CaptureId, cancellationToken);
            if (details is not null)
            {
                fee ??= details.PayPalFee;
                net ??= details.NetAmount;
            }
        }

        order.RecordCapture(
            snapshot.CaptureId,
            snapshot.CaptureStatus ?? "COMPLETED",
            amount,
            fee,
            net,
            snapshot.Currency ?? order.PaymentCurrency ?? _gateway.Currency);

        var claimId = $"capture:{order.Id}";
        var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
        if (claim is not null)
        {
            claim.Status = ClaimSucceeded;
            claim.ResultReference = snapshot.CaptureId;
            claim.CompletedAt = DateTimeOffset.UtcNow;
        }
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Settled unknown capture outcome for order {OrderId} from PayPal order {PayPalOrderId}: capture {CaptureId}.",
            order.Id,
            order.PayPalOrderId,
            snapshot.CaptureId);
        return true;
    }

    private async Task<bool> TrySettleVoidFromProviderAsync(Order order, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            return false;
        }

        PayPalAuthorizationSnapshot auth;
        try
        {
            auth = await _gateway.GetAuthorizationAsync(order.PayPalAuthorizationId, cancellationToken);
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning(ex, "Could not re-read authorization {AuthorizationId} to settle void outcome.", order.PayPalAuthorizationId);
            return false;
        }

        if (!string.Equals(auth.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        order.RecordVoid(auth.Status ?? "VOIDED");
        var claimId = $"void:{order.Id}";
        var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
        if (claim is not null)
        {
            claim.Status = ClaimSucceeded;
            claim.ResultReference = order.PayPalAuthorizationId;
            claim.CompletedAt = DateTimeOffset.UtcNow;
        }
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Settled unknown void outcome for order {OrderId}: authorization {AuthorizationId} is VOIDED.",
            order.Id,
            order.PayPalAuthorizationId);
        return true;
    }

    private async Task<bool> TrySettleRefundFromProviderAsync(
        Order order,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var existing = await _db.PaymentRefunds
            .FirstOrDefaultAsync(r => r.OrderId == order.Id && r.IdempotencyKey == idempotencyKey, cancellationToken);
        if (existing is not null)
        {
            return true;
        }

        var found = await FindRefundInOrderAsync(order, idempotencyKey, cancellationToken);
        if (found is null)
        {
            return false;
        }

        var refunds = await LoadRefundsAsync(order.Id, cancellationToken);
        var refunded = refunds
            .Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            .Sum(r => r.Amount);

        var paymentRefund = new PaymentRefund(
            order.Id,
            found.Id!,
            found.Amount ?? 0m,
            found.Currency ?? order.PaymentCurrency ?? _gateway.Currency,
            found.Status ?? "COMPLETED",
            idempotencyKey);
        _db.PaymentRefunds.Add(paymentRefund);
        order.RecordRefund(refunded + paymentRefund.Amount);

        var claimId = $"refund:{order.Id}:{idempotencyKey}";
        var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
        if (claim is not null)
        {
            claim.Status = ClaimSucceeded;
            claim.ResultReference = found.Id;
            claim.CompletedAt = DateTimeOffset.UtcNow;
        }
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Settled unknown refund outcome for order {OrderId} key '{Key}': refund {RefundId}.",
            order.Id,
            idempotencyKey,
            found.Id);
        return true;
    }

    private async Task<PayPalRefundSnapshot?> FindRefundInOrderAsync(
        Order order,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.PayPalOrderId))
        {
            return null;
        }

        try
        {
            var snapshot = await _gateway.GetOrderAsync(order.PayPalOrderId, cancellationToken);
            return snapshot.Refunds.FirstOrDefault(r =>
                string.Equals(r.CustomId, idempotencyKey, StringComparison.Ordinal));
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not re-read PayPal order {PayPalOrderId} while settling refund key '{Key}'.",
                order.PayPalOrderId,
                idempotencyKey);
            return null;
        }
    }

    private async Task<PayPalOrderSnapshot?> SafeGetOrderAsync(string? payPalOrderId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payPalOrderId))
        {
            return null;
        }

        try
        {
            return await _gateway.GetOrderAsync(payPalOrderId, cancellationToken);
        }
        catch (PaymentException)
        {
            return null;
        }
    }

    private async Task<ClaimAcquisition> AcquireClaimAsync(
        string claimId,
        string operation,
        int orderId,
        Func<PaymentOperationClaim, Task<ClaimDisposition>> handleExisting,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new PaymentOperationClaim
            {
                Id = claimId,
                Operation = operation,
                OrderId = orderId,
                Status = ClaimPending,
                CreatedAt = DateTimeOffset.UtcNow
            };
            _db.PaymentOperationClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return new ClaimAcquisition(ClaimDisposition.Acquired, claim);
            }
            catch (Exception ex) when (IsDuplicateKeyException(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                var existing = await _db.PaymentOperationClaims
                    .FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
                if (existing is null)
                {
                    continue;
                }

                var disposition = await handleExisting(existing);
                if (disposition == ClaimDisposition.ReleaseAndRetry)
                {
                    await RemoveClaimAsync(existing, cancellationToken);
                    continue;
                }
                return new ClaimAcquisition(disposition, existing);
            }
        }

        return new ClaimAcquisition(ClaimDisposition.Unknown, null);
    }

    private async Task MarkClaimUnknownAsync(
        PaymentOperationClaim claim,
        string? resultReference,
        CancellationToken cancellationToken)
    {
        try
        {
            claim.Status = ClaimUnknown;
            claim.ResultReference = resultReference;
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not mark payment claim {ClaimId} as unknown.", claim.Id);
        }
    }

    private async Task ReleaseClaimAsync(PaymentOperationClaim claim, CancellationToken cancellationToken)
    {
        try
        {
            _db.PaymentOperationClaims.Remove(claim);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release payment claim {ClaimId}.", claim.Id);
        }
    }

    private async Task RemoveClaimAsync(PaymentOperationClaim claim, CancellationToken cancellationToken)
    {
        try
        {
            _db.PaymentOperationClaims.Remove(claim);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove stale payment claim {ClaimId}.", claim.Id);
        }
    }

    private static bool IsDuplicateKeyException(Exception ex)
    {
        if (ex is DbUpdateException)
        {
            return true;
        }
        if (ex is ArgumentException)
        {
            return true;
        }
        if (ex is InvalidOperationException && ex.Message.Contains("key", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private async Task<Order?> LoadOrderAsync(int orderId, string? buyerId, CancellationToken cancellationToken)
    {
        var query = _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .AsQueryable();
        if (buyerId is not null)
        {
            query = query.Where(o => o.BuyerId == buyerId);
        }
        return await query.FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<List<PaymentRefund>> LoadRefundsAsync(int orderId, CancellationToken cancellationToken) =>
        await _db.PaymentRefunds
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.CreatedAt)
            .ThenBy(r => r.Id)
            .ToListAsync(cancellationToken);

    private static OrderDto MapOrder(Order order, IEnumerable<PaymentRefund> refunds) =>
        new()
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = order.PaymentCurrency ?? string.Empty,
            PaymentStatus = order.PaymentStatus.ToString(),
            PayPalOrderId = order.PayPalOrderId,
            PayPalInvoiceId = order.PayPalInvoiceId,
            AuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationCreatedAt = order.AuthorizationCreatedAt,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            CaptureId = order.PayPalCaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFeeAmount,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            PaymentMethodId = order.PaymentMethodId,
            PaidAt = order.PaidAt,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            PaymentFailureReason = order.PaymentFailureReason,
            Items = order.OrderItems.Select(i => new OrderItemDto
            {
                CatalogItemId = i.ItemOrdered?.CatalogItemId ?? 0,
                ProductName = i.ItemOrdered?.ProductName ?? string.Empty,
                UnitPrice = i.UnitPrice,
                Units = i.Units,
                LineTotal = i.UnitPrice * i.Units
            }).ToList(),
            Refunds = refunds.Select(r => new RefundDto
            {
                RefundId = r.PayPalRefundId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                IdempotencyKey = r.IdempotencyKey,
                CreatedAt = r.CreatedAt
            }).ToList()
        };

    private static PaymentMethodDto MapPaymentMethod(PaymentMethod method) =>
        new()
        {
            PaymentMethodId = method.Id,
            Brand = method.Brand,
            Last4 = method.Last4,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            Alias = method.Alias,
            CreatedAt = method.CreatedAt
        };

    private static RefundOrderResponse MapRefundResponse(Order order, PaymentRefund refund) =>
        new()
        {
            RefundId = refund.PayPalRefundId,
            OrderId = order.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            RefundedAmount = order.RefundedAmount,
            PaymentStatus = order.PaymentStatus.ToString()
        };

    private static void AddPayPalId(
        Dictionary<string, (int OrderId, string Method)> map,
        string? id,
        int orderId,
        string method)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            map.TryAdd(id!, (orderId, method));
        }
    }

    private static string FingerprintSource(int? paymentMethodId, PayPalCardSource source)
    {
        var last4 = source.Number is { Length: >= 4 } ? source.Number[^4..] : source.Number ?? string.Empty;
        var basis = paymentMethodId.HasValue
            ? $"pm:{paymentMethodId.Value}"
            : $"card:{last4}:{source.Expiry}";
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(basis));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private static string OrderKeyHash(Order order)
    {
        var basis = $"{order.Id}|{order.OrderDate.UtcTicks}|{order.PayPalInvoiceId}";
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(basis));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private static string ShortHash(string value)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private sealed record ResolvedCard(
        string Number,
        string Expiry,
        string SecurityCode,
        string Name,
        PayPalAddressInput? BillingAddress)
    {
        public PayPalCardSource ToSource() => new(null, Number, Expiry, SecurityCode, Name, BillingAddress);
    }

    private static ResolvedCard ResolveCard(
        CardDetailsRequest? nested,
        string? number,
        string? expiry,
        string? securityCode,
        string? name,
        BillingAddressRequest? billingAddress)
    {
        number ??= nested?.Number ?? nested?.CardNumber;
        expiry ??= nested?.Expiry ?? nested?.Expiration;
        securityCode ??= nested?.SecurityCode ?? nested?.Cvv ?? nested?.Cvc;
        name ??= nested?.Name ?? nested?.CardholderName;
        billingAddress ??= nested?.BillingAddress;

        var digits = new string((number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length is < 13 or > 19)
        {
            throw new PaymentException(400, "InvalidCardNumber", "Card number must contain 13 to 19 digits.");
        }

        var normalizedExpiry = NormalizeExpiry(expiry);
        if (normalizedExpiry is null)
        {
            throw new PaymentException(400, "InvalidCardExpiry", "Card expiry must be a future date in YYYY-MM format.");
        }

        var code = (securityCode ?? string.Empty).Trim();
        if (code.Length is < 3 or > 4 || !code.All(char.IsDigit))
        {
            throw new PaymentException(400, "InvalidSecurityCode", "Card security code must be 3 or 4 digits.");
        }

        var cardholderName = string.IsNullOrWhiteSpace(name) ? "eShop Shopper" : name!.Trim();
        var billing = BuildBillingAddress(billingAddress);

        return new ResolvedCard(digits, normalizedExpiry, code, cardholderName, billing);
    }

    private static string? NormalizeExpiry(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim().Replace('/', '-').Replace(".", "-");
        int year;
        int month;

        if (value.Length == 7 && value[4] == '-' && int.TryParse(value[..4], out year) && int.TryParse(value[5..], out month))
        {
            // YYYY-MM
        }
        else if (value.Length == 7 && value[2] == '-' && int.TryParse(value[..2], out month) && int.TryParse(value[3..], out year))
        {
            // MM-YYYY
        }
        else if (value.Length == 5 && value[2] == '-' && int.TryParse(value[..2], out month) && int.TryParse(value[3..], out var shortYear))
        {
            // MM-YY
            year = 2000 + shortYear;
        }
        else
        {
            return null;
        }

        if (month < 1 || month > 12 || year < 2000)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        if (year < now.Year || (year == now.Year && month < now.Month))
        {
            return null;
        }

        return $"{year:0000}-{month:00}";
    }

    private static PayPalAddressInput? BuildBillingAddress(BillingAddressRequest? input)
    {
        if (input is null)
        {
            return null;
        }

        var line1 = input.AddressLine1;
        var adminArea2 = input.AdminArea2 ?? input.City;
        var adminArea1 = input.AdminArea1 ?? input.State;
        var postal = input.PostalCode ?? input.ZipCode;
        var country = input.CountryCode ?? input.Country;
        if (string.IsNullOrWhiteSpace(line1)
            && string.IsNullOrWhiteSpace(adminArea2)
            && string.IsNullOrWhiteSpace(adminArea1)
            && string.IsNullOrWhiteSpace(postal)
            && string.IsNullOrWhiteSpace(country))
        {
            return null;
        }

        string? countryCode = null;
        if (!string.IsNullOrWhiteSpace(country))
        {
            var trimmed = country.Trim();
            if (trimmed.Length == 2)
            {
                countryCode = trimmed.ToUpperInvariant();
            }
            else if (trimmed.Equals("United States", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("USA", StringComparison.OrdinalIgnoreCase))
            {
                countryCode = "US";
            }
        }

        return new PayPalAddressInput(
            line1,
            input.AddressLine2,
            adminArea1,
            adminArea2,
            postal,
            countryCode ?? "US");
    }

    private enum ClaimDisposition
    {
        Acquired,
        AlreadySucceeded,
        InProgress,
        Unknown,
        ReleaseAndRetry
    }

    private sealed record ClaimAcquisition(ClaimDisposition Disposition, PaymentOperationClaim? Claim);
}
