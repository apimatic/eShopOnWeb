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
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();
    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
    };
    private static readonly HashSet<string> ThreeDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BHD", "JOD", "KWD", "OMR", "TND"
    };
    private static readonly Regex CustomerIdPattern = new("^[0-9a-zA-Z_-]+$", RegexOptions.Compiled);
    private static readonly Regex OrderReferencePattern = new(@"^eshop-order-(\d+)", RegexOptions.Compiled);
    private static readonly string RunReference = Guid.NewGuid().ToString("N")[..12];

    private readonly IRepository<Order> _orderRepository;
    private readonly IRepository<PaymentRefund> _refundRepository;
    private readonly IRepository<PaymentMethod> _paymentMethodRepository;
    private readonly IRepository<CatalogItem> _itemRepository;
    private readonly IUriComposer _uriComposer;
    private readonly IPayPalClient _payPalClient;
    private readonly PayPalSettings _settings;

    public PaymentService(IRepository<Order> orderRepository,
        IRepository<PaymentRefund> refundRepository,
        IRepository<PaymentMethod> paymentMethodRepository,
        IRepository<CatalogItem> itemRepository,
        IUriComposer uriComposer,
        IPayPalClient payPalClient,
        PayPalSettings settings)
    {
        _orderRepository = orderRepository;
        _refundRepository = refundRepository;
        _paymentMethodRepository = paymentMethodRepository;
        _itemRepository = itemRepository;
        _uriComposer = uriComposer;
        _payPalClient = payPalClient;
        _settings = settings;
    }

    public async Task<Order> CreateOrderAsync(string buyerId, IReadOnlyList<OrderItemInput> items,
        Address? shippingAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required to place an order.");
        }
        if (items is null || items.Count == 0)
        {
            throw new PaymentOperationException(400, "At least one catalog item is required.");
        }

        var quantities = new Dictionary<int, int>();
        foreach (var item in items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new PaymentOperationException(400, "Each order item must have a valid catalogItemId.");
            }
            if (item.Quantity <= 0)
            {
                throw new PaymentOperationException(400, "Each order item must have a positive quantity.");
            }
            quantities[item.CatalogItemId] = quantities.TryGetValue(item.CatalogItemId, out var existing)
                ? existing + item.Quantity
                : item.Quantity;
        }

        var catalogIds = quantities.Keys.ToArray();
        var catalogItems = await _itemRepository.ListAsync(new CatalogItemsSpecification(catalogIds),
            cancellationToken);
        var missing = catalogIds.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missing.Count > 0)
        {
            throw new PaymentOperationException(400,
                $"Unknown catalog item id(s): {string.Join(", ", missing)}.");
        }

        var orderItems = quantities.Select(pair =>
        {
            var catalogItem = catalogItems.First(c => c.Id == pair.Key);
            var pictureUri = _uriComposer.ComposePicUri(catalogItem.PictureUri ?? string.Empty);
            if (string.IsNullOrWhiteSpace(pictureUri))
            {
                pictureUri = "images/products/default.png";
            }
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            return new OrderItem(itemOrdered, catalogItem.Price, pair.Value);
        }).ToList();

        var order = new Order(buyerId, BuildShippingAddress(shippingAddress), orderItems);
        order.SetCurrency(ConfiguredCurrency);
        await _orderRepository.AddAsync(order, cancellationToken);
        return order;
    }

    public async Task<OrderPaymentView> PayOrderAsync(string buyerId, int orderId, PayOrderInput input,
        CancellationToken cancellationToken = default)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await GetOrderAsync(orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (order.PaymentStatus is PaymentStatus.Authorized or PaymentStatus.Captured
                or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                return await MapOrderViewAsync(order, cancellationToken);
            }
            if (order.PaymentStatus == PaymentStatus.Cancelled
                || order.FulfilmentStatus == FulfilmentStatus.Cancelled)
            {
                throw new PaymentOperationException(409, "Order has been cancelled and cannot be paid.");
            }
            if (order.PaymentStatus != PaymentStatus.AwaitingPayment)
            {
                throw new PaymentOperationException(409,
                    $"Order is in payment state {order.PaymentStatus} and cannot be paid.");
            }

            var currency = order.Currency ?? ConfiguredCurrency;
            var total = order.Total();
            if (total <= 0)
            {
                throw new PaymentOperationException(400, "Order total must be positive.");
            }

            PayPalCardPaymentRequest card;
            if (input.PaymentMethodId.HasValue)
            {
                var paymentMethod = await _paymentMethodRepository.FirstOrDefaultAsync(
                    new PaymentMethodByIdAndOwnerSpec(input.PaymentMethodId.Value, buyerId), cancellationToken);
                if (paymentMethod is null || string.IsNullOrWhiteSpace(paymentMethod.PayPalTokenId))
                {
                    throw new PaymentOperationException(404, "Saved payment method not found.");
                }
                card = new PayPalCardPaymentRequest
                {
                    VaultId = paymentMethod.PayPalTokenId,
                    StoredCredential = new PayPalStoredCredential
                    {
                        PaymentInitiator = "CUSTOMER",
                        PaymentType = "ONE_TIME",
                        Usage = "SUBSEQUENT"
                    }
                };
            }
            else if (input.Card is not null)
            {
                card = BuildCardPaymentRequest(input.Card);
            }
            else
            {
                throw new PaymentOperationException(400,
                    "Provide either card details or a saved paymentMethodId.");
            }

            var payPalOrderId = order.PayPalOrderId;
            if (string.IsNullOrWhiteSpace(payPalOrderId))
            {
                if (string.IsNullOrWhiteSpace(order.PaymentReference))
                {
                    order.SetPaymentReference(BuildOrderReference(order.Id));
                }
                var createRequest = new PayPalCreateOrderRequest
                {
                    Intent = "AUTHORIZE",
                    PurchaseUnits = new List<PayPalPurchaseUnitRequest>
                    {
                        new()
                        {
                            ReferenceId = "default",
                            Amount = new PayPalMoney
                            {
                                CurrencyCode = currency,
                                Value = FormatMoney(total, currency)
                            },
                            CustomId = order.PaymentReference,
                            InvoiceId = order.PaymentReference,
                            Description = $"eShopOnWeb order {order.Id}"
                        }
                    }
                };

                PayPalOrderResponse created;
                try
                {
                    created = await _payPalClient.CreateOrderAsync(createRequest,
                        MakeRequestId($"eshop-order-{order.Id}-create-{order.PaymentReference}"),
                        cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    order.ClearPendingPayPalOrder();
                    await _orderRepository.UpdateAsync(order, cancellationToken);
                    throw new PaymentOperationException(422,
                        $"Could not create PayPal order for order {order.Id}: {ex.Message}");
                }

                if (string.IsNullOrWhiteSpace(created.Id))
                {
                    throw new PaymentOperationException(422, "PayPal did not return an order id.");
                }

                payPalOrderId = created.Id;
                order.SetPayPalOrderId(payPalOrderId);
                await _orderRepository.UpdateAsync(order, cancellationToken);
            }

            PayPalOrderResponse authorized;
            try
            {
                authorized = await _payPalClient.AuthorizeOrderAsync(payPalOrderId,
                    new PayPalAuthorizeOrderRequest
                    {
                        PaymentSource = new PayPalOrderPaymentSourceRequest { Card = card }
                    },
                    MakeRequestId($"eshop-order-{order.Id}-authorize-{order.PaymentReference}"),
                    cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                if (string.Equals(ex.ErrorName, "ORDER_ALREADY_AUTHORIZED", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ex.ErrorName, "ORDER_ALREADY_CAPTURED", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        authorized = await _payPalClient.GetOrderAsync(payPalOrderId, cancellationToken);
                    }
                    catch (PayPalApiException fetchEx)
                    {
                        throw new PaymentOperationException(422,
                            $"PayPal authorization failed for order {order.Id}: {fetchEx.Message}");
                    }
                }
                else if (LooksLikeChallenge(ex))
                {
                    order.ClearPendingPayPalOrder();
                    await _orderRepository.UpdateAsync(order, cancellationToken);
                    throw new PaymentOperationException(422,
                        $"PayPal requires shopper approval in a browser for order {order.Id}. " +
                        $"No browser approval round-trip is supported; use a card that authorizes directly. PayPal: {ex.Message}");
                }
                else
                {
                    if (ex.StatusCode is >= 400 and < 500)
                    {
                        order.ClearPendingPayPalOrder();
                        await _orderRepository.UpdateAsync(order, cancellationToken);
                    }
                    throw new PaymentOperationException(422,
                        $"PayPal authorization failed for order {order.Id}: {ex.Message}");
                }
            }

            if (string.Equals(authorized.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase)
                || (authorized.Links?.Any(l =>
                    string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false))
            {
                throw new PaymentOperationException(422,
                    $"PayPal requires shopper approval in a browser for order {order.Id}. " +
                    "No browser approval round-trip is supported.");
            }

            var authorization = authorized.PurchaseUnits?
                .SelectMany(pu => pu.Payments?.Authorizations ?? new List<PayPalAuthorization>())
                .FirstOrDefault();
            if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
            {
                throw new PaymentOperationException(422,
                    $"PayPal did not return an authorization for order {order.Id}.");
            }
            if (string.Equals(authorization.Status, "DENIED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(authorization.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(422,
                    $"PayPal authorization for order {order.Id} has status {authorization.Status}.");
            }

            var now = DateTimeOffset.UtcNow;
            order.MarkAuthorized(authorization.Id, authorization.Status ?? "CREATED",
                ParseDate(authorization.ExpirationTime), currency, now);
            await _orderRepository.UpdateAsync(order, cancellationToken);
            return await MapOrderViewAsync(order, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OrderPaymentView> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await GetOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (order.FulfilmentStatus == FulfilmentStatus.Fulfilled
                && order.PaymentStatus is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded
                    or PaymentStatus.Refunded)
            {
                return await MapOrderViewAsync(order, cancellationToken);
            }
            if (order.FulfilmentStatus == FulfilmentStatus.Cancelled
                || order.PaymentStatus == PaymentStatus.Cancelled)
            {
                throw new PaymentOperationException(409, "Order has been cancelled and cannot be fulfilled.");
            }
            if (order.PaymentStatus != PaymentStatus.Authorized
                || string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
            {
                throw new PaymentOperationException(409,
                    "Order has no active authorization to capture. Pay for the order before fulfilling it.");
            }

            var currency = order.Currency ?? ConfiguredCurrency;
            var amount = order.Total();
            var now = DateTimeOffset.UtcNow;

            if (IsAuthorizationStale(order, now))
            {
                await ReauthorizeAsync(order, amount, currency, cancellationToken);
            }

            PayPalCapture capture;
            try
            {
                capture = await _payPalClient.CaptureAuthorizationAsync(order.PayPalAuthorizationId!,
                    BuildCaptureRequest(order, amount, currency),
                    MakeRequestId($"eshop-order-{order.Id}-capture"), cancellationToken);
            }
            catch (PayPalApiException ex) when (LooksLikeStaleAuthorization(ex))
            {
                await ReauthorizeAsync(order, amount, currency, cancellationToken);
                try
                {
                    capture = await _payPalClient.CaptureAuthorizationAsync(order.PayPalAuthorizationId!,
                        BuildCaptureRequest(order, amount, currency),
                        MakeRequestId($"eshop-order-{order.Id}-capture-{order.PayPalAuthorizationId}"),
                        cancellationToken);
                }
                catch (PayPalApiException retryEx)
                {
                    throw new PaymentOperationException(422,
                        $"PayPal capture failed for order {order.Id} after reauthorization: {retryEx.Message}");
                }
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentOperationException(422,
                    $"PayPal capture failed for order {order.Id}: {ex.Message}");
            }

            if (capture is null || string.IsNullOrWhiteSpace(capture.Id))
            {
                throw new PaymentOperationException(422, "PayPal did not return a capture id.");
            }
            if (string.Equals(capture.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(capture.Status, "DECLINED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(422,
                    $"PayPal capture for order {order.Id} returned status {capture.Status}.");
            }

            var capturedAmount = ParseMoney(capture.Amount) ?? amount;
            var fee = ParseMoney(capture.SellerReceivableBreakdown?.PaypalFee);
            var net = ParseMoney(capture.SellerReceivableBreakdown?.NetAmount);
            order.MarkCaptured(capture.Id, capture.Status ?? "COMPLETED", capturedAmount, fee, net, now);
            await _orderRepository.UpdateAsync(order, cancellationToken);
            return await MapOrderViewAsync(order, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OrderPaymentView> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await GetOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            if (order.PaymentStatus == PaymentStatus.Cancelled
                || order.FulfilmentStatus == FulfilmentStatus.Cancelled)
            {
                return await MapOrderViewAsync(order, cancellationToken);
            }
            if (order.FulfilmentStatus == FulfilmentStatus.Fulfilled
                || order.PaymentStatus is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded
                    or PaymentStatus.Refunded
                || !string.IsNullOrWhiteSpace(order.PayPalCaptureId))
            {
                throw new PaymentOperationException(409,
                    "Order has already been fulfilled/captured and cannot be cancelled. Use refunds instead.");
            }

            if (order.PaymentStatus == PaymentStatus.Authorized
                && !string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
            {
                try
                {
                    await _payPalClient.VoidAuthorizationAsync(order.PayPalAuthorizationId!,
                        MakeRequestId($"eshop-order-{order.Id}-void"), cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    var currentStatus = await TryGetAuthorizationStatusAsync(order.PayPalAuthorizationId!,
                        cancellationToken);
                    if (string.Equals(currentStatus, "CAPTURED", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(currentStatus, "PARTIALLY_CAPTURED", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new PaymentOperationException(409,
                            $"Order {order.Id} authorization is already {currentStatus} and cannot be voided.");
                    }
                    if (ex.StatusCode != 404
                        && !string.Equals(currentStatus, "VOIDED", StringComparison.OrdinalIgnoreCase)
                        && !LooksLikeExpiredOrVoided(ex))
                    {
                        throw new PaymentOperationException(422,
                            $"PayPal void failed for order {order.Id}: {ex.Message}");
                    }
                }
            }

            order.MarkCancelled(DateTimeOffset.UtcNow);
            await _orderRepository.UpdateAsync(order, cancellationToken);
            return await MapOrderViewAsync(order, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<RefundResult> RefundOrderAsync(string buyerId, int orderId, decimal? amount,
        string idempotencyKey, string? note, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400, "An idempotency key is required for refunds.");
        }
        idempotencyKey = idempotencyKey.Trim();
        if (idempotencyKey.Length > 200)
        {
            throw new PaymentOperationException(400, "The idempotency key must be 200 characters or fewer.");
        }

        var gate = GetOrderLock(orderId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await GetOrderAsync(orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw new PaymentOperationException(404, "Order not found.");
            }

            var refunds = await _refundRepository.ListAsync(new PaymentRefundsByOrderSpec(order.Id),
                cancellationToken);
            var existing = refunds.FirstOrDefault(r =>
                string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (existing is not null)
            {
                return new RefundResult
                {
                    Refund = MapRefund(existing),
                    Order = MapOrderView(order, refunds)
                };
            }

            if (order.PaymentStatus is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded
                    or PaymentStatus.Refunded)
                || string.IsNullOrWhiteSpace(order.PayPalCaptureId)
                || !order.CapturedAmount.HasValue)
            {
                throw new PaymentOperationException(409,
                    "Only fulfilled orders with a captured payment can be refunded.");
            }

            var currency = order.Currency ?? ConfiguredCurrency;
            var countedRefunds = refunds
                .Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var alreadyRefunded = countedRefunds.Sum(r => r.Amount);
            var remaining = RoundCurrency(order.CapturedAmount.Value - alreadyRefunded, currency);
            if (remaining <= 0)
            {
                throw new PaymentOperationException(409, "The captured payment has already been fully refunded.");
            }

            var requested = amount.HasValue ? RoundCurrency(amount.Value, currency) : remaining;
            if (requested <= 0)
            {
                throw new PaymentOperationException(400, "Refund amount must be positive.");
            }
            if (requested > remaining)
            {
                throw new PaymentOperationException(409,
                    $"Refund amount {FormatMoney(requested, currency)} {currency} exceeds the remaining refundable amount {FormatMoney(remaining, currency)} {currency}.");
            }

            PayPalRefundResponse response;
            try
            {
                response = await _payPalClient.RefundCaptureAsync(order.PayPalCaptureId,
                    new PayPalRefundRequest
                    {
                        Amount = new PayPalMoney
                        {
                            CurrencyCode = currency,
                            Value = FormatMoney(requested, currency)
                        },
                        CustomId = order.PaymentReference ?? BuildOrderReference(order.Id),
                        NoteToPayer = note
                    },
                    MakeRequestId($"eshop-order-{order.Id}-refund-{idempotencyKey}"), cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw new PaymentOperationException(422,
                    $"PayPal refund failed for order {order.Id}: {ex.Message}");
            }

            if (response is null || string.IsNullOrWhiteSpace(response.Id))
            {
                throw new PaymentOperationException(422, "PayPal did not return a refund id.");
            }
            if (string.Equals(response.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(response.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                throw new PaymentOperationException(422,
                    $"PayPal refund for order {order.Id} returned status {response.Status}.");
            }

            var refundedAmount = ParseMoney(response.Amount) ?? requested;
            var refund = new PaymentRefund(order.Id, response.Id, refundedAmount, currency,
                response.Status ?? "COMPLETED", idempotencyKey, note, DateTimeOffset.UtcNow);
            await _refundRepository.AddAsync(refund, cancellationToken);

            var totalRefunded = alreadyRefunded + refundedAmount;
            order.UpdatePaymentStatusForRefunds(totalRefunded, DateTimeOffset.UtcNow);
            await _orderRepository.UpdateAsync(order, cancellationToken);

            var updatedRefunds = await _refundRepository.ListAsync(new PaymentRefundsByOrderSpec(order.Id),
                cancellationToken);
            return new RefundResult
            {
                Refund = MapRefund(refund),
                Order = MapOrderView(order, updatedRefunds)
            };
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<OrderPaymentView>> GetMyOrdersAsync(string buyerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.");
        }

        var orders = await _orderRepository.ListAsync(new CustomerOrdersWithItemsSpecification(buyerId),
            cancellationToken);
        var views = new List<OrderPaymentView>();
        foreach (var order in orders.OrderByDescending(o => o.OrderDate))
        {
            views.Add(await MapOrderViewAsync(order, cancellationToken));
        }
        return views;
    }

    public async Task<SavedPaymentMethodView> SavePaymentMethodAsync(string ownerId, CardInput card,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.");
        }
        if (card is null)
        {
            throw new PaymentOperationException(400, "Card details are required.");
        }

        var normalizedNumber = NormalizeCardNumber(card.Number);
        var normalizedExpiry = NormalizeExpiry(card.Expiry);
        var normalizedSecurityCode = NormalizeSecurityCode(card.SecurityCode);

        var request = new PayPalCreatePaymentTokenRequest
        {
            Customer = new PayPalCustomerRef
            {
                MerchantCustomerId = BuildCustomerId(ownerId)
            },
            PaymentSource = new PayPalPaymentTokenSourceRequest
            {
                Card = new PayPalCardVaultRequest
                {
                    Name = card.Name,
                    Number = normalizedNumber,
                    Expiry = normalizedExpiry,
                    SecurityCode = normalizedSecurityCode,
                    BillingAddress = MapBillingAddress(card.BillingAddress)
                }
            }
        };

        PayPalPaymentTokenResponse response;
        try
        {
            response = await _payPalClient.CreatePaymentTokenAsync(request,
                MakeRequestId($"eshop-payment-method-{Guid.NewGuid():N}"), cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(422, $"Could not save card with PayPal: {ex.Message}");
        }

        if (response is null || string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(422, "PayPal did not return a saved payment token id.");
        }

        var responseCard = response.PaymentSource?.Card;
        var last4 = responseCard?.LastDigits;
        if (string.IsNullOrWhiteSpace(last4))
        {
            last4 = normalizedNumber[^4..];
        }
        var brand = responseCard?.Brand;
        if (string.IsNullOrWhiteSpace(brand))
        {
            brand = "UNKNOWN";
        }
        var expiry = responseCard?.Expiry;
        if (string.IsNullOrWhiteSpace(expiry))
        {
            expiry = normalizedExpiry;
        }

        var paymentMethod = new PaymentMethod(ownerId, response.Id, brand, last4, expiry,
            card.Name ?? responseCard?.Name, response.Customer?.Id, DateTimeOffset.UtcNow);
        await _paymentMethodRepository.AddAsync(paymentMethod, cancellationToken);
        return MapPaymentMethod(paymentMethod);
    }

    public async Task<IReadOnlyList<SavedPaymentMethodView>> GetPaymentMethodsAsync(string ownerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.");
        }

        var methods = await _paymentMethodRepository.ListAsync(new PaymentMethodsByOwnerSpec(ownerId),
            cancellationToken);
        return methods.Select(MapPaymentMethod).ToList();
    }

    public async Task DeletePaymentMethodAsync(string ownerId, int paymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            throw new PaymentOperationException(401, "An authenticated shopper is required.");
        }

        var paymentMethod = await _paymentMethodRepository.FirstOrDefaultAsync(
            new PaymentMethodByIdAndOwnerSpec(paymentMethodId, ownerId), cancellationToken);
        if (paymentMethod is null)
        {
            throw new PaymentOperationException(404, "Saved payment method not found.");
        }

        try
        {
            await _payPalClient.DeletePaymentTokenAsync(paymentMethod.PayPalTokenId, cancellationToken);
        }
        catch (PayPalApiException ex) when (ex.StatusCode != 404)
        {
            throw new PaymentOperationException(422,
                $"Could not remove saved card from PayPal: {ex.Message}");
        }

        await _paymentMethodRepository.DeleteAsync(paymentMethod, cancellationToken);
    }

    public async Task<ReconciliationReport> GetReconciliationAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        if (fromUtc > toUtc)
        {
            throw new PaymentOperationException(400, "'from' must be earlier than or equal to 'to'.");
        }

        PayPalTransactionSearchResult searchResult;
        try
        {
            searchResult = await _payPalClient.SearchTransactionsAsync(fromUtc, toUtc, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(502,
                $"Could not retrieve PayPal transactions for reconciliation: {ex.Message}");
        }

        var orders = await _orderRepository.ListAsync(new AllOrdersSpec(), cancellationToken);
        var refunds = await _refundRepository.ListAsync(new AllPaymentRefundsSpec(), cancellationToken);

        var ordersById = orders.ToDictionary(o => o.Id);
        var refundsByOrder = refunds.GroupBy(r => r.OrderId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var orderIdByPayPalReference = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            AddReference(orderIdByPayPalReference, order.PayPalOrderId, order.Id);
            AddReference(orderIdByPayPalReference, order.PayPalAuthorizationId, order.Id);
            AddReference(orderIdByPayPalReference, order.PayPalCaptureId, order.Id);
        }
        foreach (var refund in refunds)
        {
            AddReference(orderIdByPayPalReference, refund.PayPalRefundId, refund.OrderId);
        }

        var report = new ReconciliationReport
        {
            From = fromUtc,
            To = toUtc
        };
        var matchedOrderIds = new HashSet<int>();

        foreach (var detail in searchResult.Transactions)
        {
            var info = detail.TransactionInfo;
            if (info is null)
            {
                continue;
            }

            var transaction = new ReconciliationTransaction
            {
                TransactionId = info.TransactionId,
                TransactionStatus = info.TransactionStatus,
                TransactionEventCode = info.TransactionEventCode,
                TransactionInitiationDate = info.TransactionInitiationDate,
                Amount = ParseMoney(info.TransactionAmount),
                Currency = info.TransactionAmount?.CurrencyCode ?? info.FeeAmount?.CurrencyCode,
                Fee = ParseMoney(info.FeeAmount),
                InvoiceId = info.InvoiceId,
                CustomId = info.CustomField,
                PayPalReferenceId = info.PaypalReferenceId,
                PayPalReferenceIdType = info.PaypalReferenceIdType
            };

            var orderId = ParseOrderIdFromReference(info.CustomField)
                ?? ParseOrderIdFromReference(info.InvoiceId)
                ?? LookupOrderId(orderIdByPayPalReference, info.TransactionId)
                ?? LookupOrderId(orderIdByPayPalReference, info.PaypalReferenceId);

            if (orderId.HasValue && ordersById.TryGetValue(orderId.Value, out var matchedOrder))
            {
                matchedOrderIds.Add(matchedOrder.Id);
                transaction.MatchStatus = "Matched";
                transaction.OrderId = matchedOrder.Id;
                transaction.OrderPaymentStatus = matchedOrder.PaymentStatus.ToString();
                transaction.OrderFulfilmentStatus = matchedOrder.FulfilmentStatus.ToString();
            }
            else
            {
                transaction.MatchStatus = "PayPalOnly";
                report.UnmatchedPayPalTransactions.Add(transaction);
            }
            report.Transactions.Add(transaction);
        }

        foreach (var order in orders.OrderBy(o => o.OrderDate))
        {
            var orderRefunds = refundsByOrder.TryGetValue(order.Id, out var list) ? list : new List<PaymentRefund>();
            var inRange = InRange(order.OrderDate, fromUtc, toUtc)
                || InRange(order.AuthorizedAt, fromUtc, toUtc)
                || InRange(order.CapturedAt, fromUtc, toUtc)
                || InRange(order.FulfilledAt, fromUtc, toUtc)
                || InRange(order.CancelledAt, fromUtc, toUtc)
                || orderRefunds.Any(r => InRange(r.CreatedAt, fromUtc, toUtc))
                || matchedOrderIds.Contains(order.Id);
            if (!inRange)
            {
                continue;
            }

            var matched = matchedOrderIds.Contains(order.Id);
            var reconciliationOrder = new ReconciliationOrder
            {
                OrderId = order.Id,
                OrderDate = order.OrderDate,
                Total = order.Total(),
                Currency = order.Currency ?? ConfiguredCurrency,
                PaymentStatus = order.PaymentStatus.ToString(),
                FulfilmentStatus = order.FulfilmentStatus.ToString(),
                PayPalOrderId = order.PayPalOrderId,
                PayPalAuthorizationId = order.PayPalAuthorizationId,
                PayPalCaptureId = order.PayPalCaptureId,
                MatchStatus = matched ? "Matched" : "EshopOnly"
            };
            report.Orders.Add(reconciliationOrder);
            if (!matched)
            {
                report.UnmatchedEshopOrders.Add(reconciliationOrder);
            }
        }

        report.PayPalTransactionCount = report.Transactions.Count;
        report.EshopOrderCount = report.Orders.Count;
        return report;
    }

    private async Task<Order?> GetOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _orderRepository.FirstOrDefaultAsync(new OrderWithItemsByIdSpec(orderId), cancellationToken);
    }

    private async Task<OrderPaymentView> MapOrderViewAsync(Order order, CancellationToken cancellationToken)
    {
        var refunds = await _refundRepository.ListAsync(new PaymentRefundsByOrderSpec(order.Id),
            cancellationToken);
        return MapOrderView(order, refunds);
    }

    private OrderPaymentView MapOrderView(Order order, IReadOnlyList<PaymentRefund> refunds)
    {
        var refundedAmount = refunds
            .Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            .Sum(r => r.Amount);

        return new OrderPaymentView
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = order.Currency ?? _settings.Currency,
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            PayPalOrderId = order.PayPalOrderId,
            PayPalAuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizedAt = order.AuthorizedAt,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            PayPalCaptureId = order.PayPalCaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            CapturedAt = order.CapturedAt,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            RefundedAmount = refundedAmount,
            Refunds = refunds.Select(MapRefund).ToList(),
            Items = order.OrderItems.Select(item => new OrderItemView
            {
                CatalogItemId = item.ItemOrdered.CatalogItemId,
                ProductName = item.ItemOrdered.ProductName,
                UnitPrice = item.UnitPrice,
                Units = item.Units
            }).ToList()
        };
    }

    private static RefundView MapRefund(PaymentRefund refund)
    {
        return new RefundView
        {
            RefundId = refund.Id,
            OrderId = refund.OrderId,
            PayPalRefundId = refund.PayPalRefundId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            Note = refund.Note,
            CreatedAt = refund.CreatedAt
        };
    }

    private static SavedPaymentMethodView MapPaymentMethod(PaymentMethod paymentMethod)
    {
        return new SavedPaymentMethodView
        {
            PaymentMethodId = paymentMethod.Id,
            Brand = paymentMethod.Brand ?? paymentMethod.Alias ?? "UNKNOWN",
            Last4 = paymentMethod.Last4 ?? string.Empty,
            Expiry = paymentMethod.Expiry ?? string.Empty,
            CardholderName = paymentMethod.CardholderName,
            CreatedAt = paymentMethod.CreatedAt
        };
    }

    private async Task ReauthorizeAsync(Order order, decimal amount, string currency,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            throw new PaymentOperationException(409,
                $"Order {order.Id} has no authorization that can be renewed.");
        }

        PayPalAuthorization renewed;
        try
        {
            renewed = await _payPalClient.ReauthorizePaymentAsync(order.PayPalAuthorizationId!,
                new PayPalReauthorizeRequest
                {
                    Amount = new PayPalMoney
                    {
                        CurrencyCode = currency,
                        Value = FormatMoney(amount, currency)
                    }
                },
                MakeRequestId($"eshop-order-{order.Id}-reauthorize-{order.PayPalAuthorizationId}-{order.AuthorizedAt?.UtcTicks}"),
                cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw new PaymentOperationException(409,
                $"Authorization for order {order.Id} has expired and can no longer be renewed. " +
                $"Operator action: cancel the order (POST /api/orders/{order.Id}/cancel) to release any remaining hold, " +
                $"then ask the shopper to pay again. PayPal: {ex.Message}");
        }

        if (renewed is null || string.IsNullOrWhiteSpace(renewed.Id)
            || string.Equals(renewed.Status, "DENIED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(renewed.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentOperationException(409,
                $"Authorization for order {order.Id} can no longer be renewed. " +
                $"Operator action: cancel the order (POST /api/orders/{order.Id}/cancel) and ask the shopper to pay again.");
        }

        order.MarkReauthorized(renewed.Id, renewed.Status ?? "CREATED",
            ParseDate(renewed.ExpirationTime), DateTimeOffset.UtcNow);
        await _orderRepository.UpdateAsync(order, cancellationToken);
    }

    private PayPalCaptureAuthorizationRequest BuildCaptureRequest(Order order, decimal amount, string currency)
    {
        return new PayPalCaptureAuthorizationRequest
        {
            Amount = new PayPalMoney
            {
                CurrencyCode = currency,
                Value = FormatMoney(amount, currency)
            },
            FinalCapture = true
        };
    }

    private async Task<string?> TryGetAuthorizationStatusAsync(string authorizationId,
        CancellationToken cancellationToken)
    {
        try
        {
            var authorization = await _payPalClient.GetAuthorizationAsync(authorizationId, cancellationToken);
            return authorization?.Status;
        }
        catch (PayPalApiException)
        {
            return null;
        }
    }

    private static bool IsAuthorizationStale(Order order, DateTimeOffset now)
    {
        if (order.AuthorizationExpiresAt.HasValue && now >= order.AuthorizationExpiresAt.Value)
        {
            return true;
        }
        if (order.AuthorizedAt.HasValue && now >= order.AuthorizedAt.Value.AddDays(3))
        {
            return true;
        }
        return false;
    }

    private static bool LooksLikeStaleAuthorization(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message}";
        return text.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("REAUTHORIZ", StringComparison.OrdinalIgnoreCase)
            || text.Contains("HONOR PERIOD", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeExpiredOrVoided(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message}";
        return text.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("VOIDED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeChallenge(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message}";
        return text.Contains("PAYER_ACTION", StringComparison.OrdinalIgnoreCase)
            || text.Contains("3DS", StringComparison.OrdinalIgnoreCase)
            || text.Contains("CHALLENGE", StringComparison.OrdinalIgnoreCase)
            || text.Contains("APPROVAL", StringComparison.OrdinalIgnoreCase);
    }

    private static PayPalCardPaymentRequest BuildCardPaymentRequest(CardInput card)
    {
        return new PayPalCardPaymentRequest
        {
            Name = card.Name,
            Number = NormalizeCardNumber(card.Number),
            Expiry = NormalizeExpiry(card.Expiry),
            SecurityCode = NormalizeSecurityCode(card.SecurityCode),
            BillingAddress = MapBillingAddress(card.BillingAddress)
        };
    }

    private static string NormalizeCardNumber(string? number)
    {
        if (string.IsNullOrWhiteSpace(number))
        {
            throw new PaymentOperationException(400, "Card number is required.");
        }
        var digits = new string(number.Where(char.IsDigit).ToArray());
        if (digits.Length is < 13 or > 19)
        {
            throw new PaymentOperationException(400, "Card number is invalid.");
        }
        return digits;
    }

    private static string NormalizeSecurityCode(string? securityCode)
    {
        if (string.IsNullOrWhiteSpace(securityCode))
        {
            throw new PaymentOperationException(400, "Card security code is required.");
        }
        var digits = new string(securityCode.Where(char.IsDigit).ToArray());
        if (digits.Length is < 3 or > 4)
        {
            throw new PaymentOperationException(400, "Card security code is invalid.");
        }
        return digits;
    }

    private static string NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            throw new PaymentOperationException(400, "Card expiry is required.");
        }

        var value = expiry.Trim();
        int year;
        int month;
        var match = Regex.Match(value, @"^(\d{4})-(\d{1,2})$");
        if (match.Success)
        {
            year = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            month = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        else
        {
            match = Regex.Match(value, @"^(\d{1,2})[/-](\d{4})$");
            if (match.Success)
            {
                month = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                year = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            }
            else
            {
                match = Regex.Match(value, @"^(\d{1,2})[/-](\d{2})$");
                if (!match.Success)
                {
                    throw new PaymentOperationException(400, "Card expiry must use a YYYY-MM or MM/YYYY format.");
                }
                month = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                year = 2000 + int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            }
        }

        if (month is < 1 or > 12)
        {
            throw new PaymentOperationException(400, "Card expiry month is invalid.");
        }
        var now = DateTimeOffset.UtcNow;
        if (year < now.Year || (year == now.Year && month < now.Month))
        {
            throw new PaymentOperationException(400, "Card expiry must be in the future.");
        }
        return $"{year:D4}-{month:D2}";
    }

    private static PayPalBillingAddress? MapBillingAddress(BillingAddressInput? input)
    {
        if (input is null)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(input.AddressLine1)
            && string.IsNullOrWhiteSpace(input.AddressLine2)
            && string.IsNullOrWhiteSpace(input.City)
            && string.IsNullOrWhiteSpace(input.State)
            && string.IsNullOrWhiteSpace(input.PostalCode)
            && string.IsNullOrWhiteSpace(input.CountryCode))
        {
            return null;
        }

        return new PayPalBillingAddress
        {
            AddressLine1 = input.AddressLine1,
            AddressLine2 = input.AddressLine2,
            AdminArea2 = input.City,
            AdminArea1 = input.State,
            PostalCode = input.PostalCode,
            CountryCode = string.IsNullOrWhiteSpace(input.CountryCode) ? "US" : input.CountryCode
        };
    }

    private static Address BuildShippingAddress(Address? shippingAddress)
    {
        if (shippingAddress is null)
        {
            return new Address("1 Main St", "San Jose", "CA", "US", "95131");
        }
        return new Address(
            string.IsNullOrWhiteSpace(shippingAddress.Street) ? "1 Main St" : shippingAddress.Street,
            string.IsNullOrWhiteSpace(shippingAddress.City) ? "San Jose" : shippingAddress.City,
            string.IsNullOrWhiteSpace(shippingAddress.State) ? "CA" : shippingAddress.State,
            string.IsNullOrWhiteSpace(shippingAddress.Country) ? "US" : shippingAddress.Country,
            string.IsNullOrWhiteSpace(shippingAddress.ZipCode) ? "95131" : shippingAddress.ZipCode);
    }

    private static string BuildCustomerId(string ownerId)
    {
        var value = ownerId.Trim();
        if (value.Length is >= 1 and <= 64 && CustomerIdPattern.IsMatch(value))
        {
            return value;
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        return hash[..32];
    }

    private static string BuildOrderReference(int orderId)
    {
        return $"eshop-order-{orderId}-{RunReference}-{Guid.NewGuid():N}";
    }

    private static int? ParseOrderIdFromReference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var match = OrderReferencePattern.Match(value.Trim());
        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out var orderId))
        {
            return orderId;
        }
        return null;
    }

    private static void AddReference(Dictionary<string, int> lookup, string? reference, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(reference))
        {
            lookup[reference] = orderId;
        }
    }

    private static int? LookupOrderId(Dictionary<string, int> lookup, string? reference)
    {
        if (!string.IsNullOrWhiteSpace(reference) && lookup.TryGetValue(reference, out var orderId))
        {
            return orderId;
        }
        return null;
    }

    private static bool InRange(DateTimeOffset? value, DateTimeOffset from, DateTimeOffset to)
    {
        return value.HasValue && value.Value.ToUniversalTime() >= from && value.Value.ToUniversalTime() <= to;
    }

    private static bool InRange(DateTimeOffset value, DateTimeOffset from, DateTimeOffset to)
    {
        return value.ToUniversalTime() >= from && value.ToUniversalTime() <= to;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static decimal? ParseMoney(PayPalMoney? money)
    {
        if (money is null || string.IsNullOrWhiteSpace(money.Value))
        {
            return null;
        }
        return decimal.TryParse(money.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private string ConfiguredCurrency
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_settings.Currency))
            {
                throw new PaymentOperationException(500, "PayPal:Currency is not configured.");
            }
            return _settings.Currency.Trim().ToUpperInvariant();
        }
    }

    private static int GetCurrencyDecimals(string currency)
    {
        if (ZeroDecimalCurrencies.Contains(currency))
        {
            return 0;
        }
        if (ThreeDecimalCurrencies.Contains(currency))
        {
            return 3;
        }
        return 2;
    }

    private static decimal RoundCurrency(decimal amount, string currency)
    {
        return Math.Round(amount, GetCurrencyDecimals(currency), MidpointRounding.AwayFromZero);
    }

    private static string FormatMoney(decimal amount, string currency)
    {
        var decimals = GetCurrencyDecimals(currency);
        var rounded = RoundCurrency(amount, currency);
        var format = decimals switch
        {
            0 => "0",
            3 => "0.000",
            _ => "0.00"
        };
        return rounded.ToString(format, CultureInfo.InvariantCulture);
    }

    private static string MakeRequestId(string raw)
    {
        var value = $"{RunReference}-{raw}";
        if (value.Length <= 108)
        {
            return value;
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        return $"{value[..50]}-{hash[..40]}";
    }

    private static SemaphoreSlim GetOrderLock(int orderId)
    {
        return OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
    }
}
