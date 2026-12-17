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
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PaymentService : IPaymentService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> OrderLocks = new();

    private readonly CatalogContext _db;
    private readonly IPayPalClient _payPal;
    private readonly IOptions<PayPalOptions> _options;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, IPayPalClient payPal, IOptions<PayPalOptions> options, ILogger<PaymentService> logger)
    {
        _db = db;
        _payPal = payPal;
        _options = options;
        _logger = logger;
    }

    private static SemaphoreSlim GetLock(string key)
    {
        return OrderLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
    }

    private string GetCurrency()
    {
        var currency = _options.Value.Currency?.Trim();
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new ApiException(500, "PayPal currency is not configured (PayPal:Currency).", "CONFIGURATION_ERROR");
        }

        return currency.ToUpperInvariant();
    }

    private string? TryGetCurrency()
    {
        var currency = _options.Value.Currency?.Trim();
        return string.IsNullOrWhiteSpace(currency) ? null : currency.ToUpperInvariant();
    }

    private static decimal RoundMoney(decimal value)
    {
        return decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    }

    private static string FormatMoney(decimal value)
    {
        return RoundMoney(value).ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static string NormalizeExpiry(string expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry))
        {
            return expiry;
        }

        var trimmed = expiry.Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^\d{4}-\d{2}$"))
        {
            return trimmed;
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^\d{2}/\d{4}$"))
        {
            var parts = trimmed.Split('/');
            return parts[1] + "-" + parts[0];
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^\d{2}/\d{2}$"))
        {
            var parts = trimmed.Split('/');
            return "20" + parts[1] + "-" + parts[0];
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^\d{4}/\d{2}$"))
        {
            var parts = trimmed.Split('/');
            return parts[0] + "-" + parts[1];
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^\d{1,2}/\d{4}$"))
        {
            var parts = trimmed.Split('/');
            return parts[1] + "-" + parts[0].PadLeft(2, '0');
        }

        return trimmed;
    }

    private static void ValidateCard(CardDetailsInput? card)
    {
        if (card is null)
        {
            throw new ApiException(400, "Card details are required.", "CARD_REQUIRED");
        }

        var number = new string((card.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length < 13 || number.Length > 19)
        {
            throw new ApiException(400, "A valid card number is required.", "INVALID_CARD_NUMBER");
        }

        if (string.IsNullOrWhiteSpace(card.Expiry))
        {
            throw new ApiException(400, "Card expiry is required.", "INVALID_CARD_EXPIRY");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        if (!System.Text.RegularExpressions.Regex.IsMatch(expiry, @"^\d{4}-\d{2}$"))
        {
            throw new ApiException(400, "Card expiry must be in YYYY-MM format.", "INVALID_CARD_EXPIRY");
        }

        var securityCode = card.SecurityCode ?? string.Empty;
        if (!System.Text.RegularExpressions.Regex.IsMatch(securityCode, @"^\d{3,4}$"))
        {
            throw new ApiException(400, "A valid card security code is required.", "INVALID_SECURITY_CODE");
        }

        if (string.IsNullOrWhiteSpace(card.Name))
        {
            throw new ApiException(400, "Cardholder name is required.", "INVALID_CARDHOLDER_NAME");
        }

        card.Number = number;
        card.Expiry = expiry;
    }

    private static IDictionary<string, object?> BuildCardPaymentSource(CardDetailsInput card)
    {
        var address = card.BillingAddress;
        var billingAddress = new Dictionary<string, object?>
        {
            ["country_code"] = string.IsNullOrWhiteSpace(address?.CountryCode) ? "US" : address!.CountryCode!.Trim().ToUpperInvariant(),
            ["address_line_1"] = string.IsNullOrWhiteSpace(address?.AddressLine1) ? "1 Main St" : address!.AddressLine1,
            ["admin_area_2"] = string.IsNullOrWhiteSpace(address?.City) ? "San Jose" : address!.City,
            ["admin_area_1"] = string.IsNullOrWhiteSpace(address?.State) ? "CA" : address!.State,
            ["postal_code"] = string.IsNullOrWhiteSpace(address?.PostalCode) ? "95131" : address!.PostalCode
        };
        if (!string.IsNullOrWhiteSpace(address?.AddressLine2))
        {
            billingAddress["address_line_2"] = address!.AddressLine2;
        }

        return new Dictionary<string, object?>
        {
            ["card"] = new Dictionary<string, object?>
            {
                ["name"] = card.Name,
                ["number"] = card.Number,
                ["expiry"] = card.Expiry,
                ["security_code"] = card.SecurityCode,
                ["billing_address"] = billingAddress
            }
        };
    }

    private static string BuildCustomerId(string shopperId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(shopperId));
        return "eshop-" + Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    private static string BuildRefundRequestId(int orderId, string scope, string idempotencyKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{scope}:{idempotencyKey}"));
        return $"esweb-refund-{orderId}-{Convert.ToHexString(hash).ToLowerInvariant()[..32]}";
    }

    private static ApiException MapPayPalException(PayPalApiException ex, string operation)
    {
        var issue = string.IsNullOrWhiteSpace(ex.IssueSummary) ? string.Empty : $" ({ex.IssueSummary})";
        var debug = string.IsNullOrWhiteSpace(ex.DebugId) ? string.Empty : $" [PayPal debug_id: {ex.DebugId}]";
        var status = ex.StatusCode is >= 400 and < 500 ? 422 : 502;
        var code = string.IsNullOrWhiteSpace(ex.ErrorName) ? "PAYPAL_ERROR" : ex.ErrorName!;
        return new ApiException(status, $"PayPal could not {operation}: {ex.Message}{issue}{debug}", code, ex.DebugId);
    }

    private static bool IsExpiredAuthorizationError(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message} {ex.IssueSummary}";
        return text.Contains("EXPIR", StringComparison.OrdinalIgnoreCase)
            || text.Contains("REAUTH", StringComparison.OrdinalIgnoreCase)
            || text.Contains("STALE", StringComparison.OrdinalIgnoreCase)
            || text.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyVoidedError(PayPalApiException ex)
    {
        var text = $"{ex.ErrorName} {ex.Message} {ex.IssueSummary}";
        return text.Contains("ALREADY_VOIDED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ALREADY VOIDED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<OrderPayment?> LoadPaymentAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
    }

    private async Task<List<PaymentRefund>> LoadRefundsAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Refunds.Where(r => r.OrderId == orderId).OrderBy(r => r.Id).ToListAsync(cancellationToken);
    }

    public async Task<OrderResult> CreateOrderAsync(string shopperId, IReadOnlyList<OrderItemInput> items, ShippingAddressInput? shippingAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            throw new ApiException(401, "The caller identity is missing.", "IDENTITY_MISSING");
        }

        if (items is null || items.Count == 0)
        {
            throw new ApiException(400, "At least one order item is required.", "ORDER_ITEMS_REQUIRED");
        }

        var mergedItems = new Dictionary<int, int>();
        foreach (var item in items)
        {
            if (item.CatalogItemId <= 0)
            {
                throw new ApiException(400, "Each order item must reference a valid catalogItemId.", "INVALID_CATALOG_ITEM");
            }
            if (item.Quantity <= 0)
            {
                throw new ApiException(400, "Each order item quantity must be greater than zero.", "INVALID_QUANTITY");
            }

            mergedItems[item.CatalogItemId] = mergedItems.TryGetValue(item.CatalogItemId, out var existing)
                ? existing + item.Quantity
                : item.Quantity;
        }

        var catalogIds = mergedItems.Keys.ToList();
        var catalogItems = await _db.CatalogItems.Where(c => catalogIds.Contains(c.Id)).ToListAsync(cancellationToken);
        var missing = catalogIds.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missing.Count > 0)
        {
            throw new ApiException(400, $"Catalog item(s) not found: {string.Join(", ", missing)}.", "CATALOG_ITEM_NOT_FOUND");
        }

        var orderItems = new List<OrderItem>();
        foreach (var catalogItem in catalogItems)
        {
            var quantity = mergedItems[catalogItem.Id];
            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "images\\products\\default.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, quantity));
        }

        var address = new Address(
            string.IsNullOrWhiteSpace(shippingAddress?.Street) ? "1 Main St" : shippingAddress!.Street,
            string.IsNullOrWhiteSpace(shippingAddress?.City) ? "San Jose" : shippingAddress!.City,
            string.IsNullOrWhiteSpace(shippingAddress?.State) ? "CA" : shippingAddress!.State,
            string.IsNullOrWhiteSpace(shippingAddress?.Country) ? "US" : shippingAddress!.Country,
            string.IsNullOrWhiteSpace(shippingAddress?.ZipCode) ? "95131" : shippingAddress!.ZipCode);

        var currency = GetCurrency();
        var order = new Order(shopperId, address, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        var payment = new OrderPayment
        {
            OrderId = order.Id,
            Currency = currency,
            AttemptToken = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync(cancellationToken);

        return MapOrder(order, payment, new List<PaymentRefund>());
    }

    public async Task<OrderResult> PayOrderAsync(string shopperId, int orderId, CardDetailsInput? card, int? paymentMethodId, CancellationToken cancellationToken = default)
    {
        var gate = GetLock($"order:{orderId}");
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, shopperId, StringComparison.Ordinal))
            {
                throw new ApiException(404, "Order not found.", "ORDER_NOT_FOUND");
            }

            var payment = await LoadPaymentAsync(orderId, cancellationToken);
            if (payment is null)
            {
                payment = new OrderPayment
                {
                    OrderId = orderId,
                    Currency = GetCurrency(),
                    AttemptToken = Guid.NewGuid().ToString("N"),
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                _db.Payments.Add(payment);
                await _db.SaveChangesAsync(cancellationToken);
            }

            var refunds = await LoadRefundsAsync(orderId, cancellationToken);

            if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
            {
                throw new ApiException(409, "Order is cancelled and cannot be paid.", "ORDER_CANCELLED");
            }

            if (!string.IsNullOrWhiteSpace(payment.AuthorizationId) || order.PaymentStatus != OrderPaymentStatus.AwaitingPayment)
            {
                return MapOrder(order, payment, refunds);
            }

            IDictionary<string, object?> paymentSource;
            int? usedPaymentMethodId = null;
            if (paymentMethodId.HasValue)
            {
                var saved = await _db.SavedPaymentMethods
                    .FirstOrDefaultAsync(m => m.Id == paymentMethodId.Value && m.ShopperId == shopperId, cancellationToken);
                if (saved is null)
                {
                    throw new ApiException(404, "Saved payment method not found.", "PAYMENT_METHOD_NOT_FOUND");
                }

                usedPaymentMethodId = saved.Id;
                paymentSource = new Dictionary<string, object?>
                {
                    ["card"] = new Dictionary<string, object?>
                    {
                        ["vault_id"] = saved.PayPalPaymentTokenId
                    }
                };
            }
            else
            {
                ValidateCard(card);
                paymentSource = BuildCardPaymentSource(card!);
            }

            var currency = string.IsNullOrWhiteSpace(payment.Currency) ? GetCurrency() : payment.Currency;
            var total = order.Total();
            if (total <= 0)
            {
                throw new ApiException(400, "Order total must be greater than zero.", "INVALID_ORDER_TOTAL");
            }
            var totalMoney = FormatMoney(total);

            if (string.IsNullOrWhiteSpace(payment.PayPalOrderId))
            {
                var attempt = string.IsNullOrWhiteSpace(payment.AttemptToken)
                    ? Guid.NewGuid().ToString("N")
                    : payment.AttemptToken;
                payment.AttemptToken = attempt;
                var invoiceId = $"ESWEB-{order.Id}-{attempt[..Math.Min(8, attempt.Length)]}";
                var createRequestId = $"esweb-create-{order.Id}-{attempt}";

                PayPalOrderResult payPalOrder;
                try
                {
                    payPalOrder = await _payPal.CreateOrderAsync(totalMoney, currency, order.Id, invoiceId, createRequestId, cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    throw MapPayPalException(ex, $"create a PayPal order for order {order.Id}");
                }

                payment.PayPalOrderId = payPalOrder.Id;
                payment.MerchantReference = invoiceId;
                payment.Currency = currency;
                payment.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
            }

            PayPalAuthorizationResult authorization;
            try
            {
                var authorizeRequestId = $"esweb-auth-{order.Id}-{payment.AttemptToken}";
                authorization = await _payPal.AuthorizeOrderAsync(payment.PayPalOrderId!, paymentSource, authorizeRequestId, cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                if (ex.StatusCode is >= 400 and < 500)
                {
                    payment.PayPalOrderId = null;
                    payment.AttemptToken = Guid.NewGuid().ToString("N");
                    payment.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(cancellationToken);
                }

                throw MapPayPalException(ex, $"authorize payment for order {order.Id}");
            }

            if (authorization.PayerActionRequired)
            {
                payment.PayPalOrderId = null;
                payment.AttemptToken = Guid.NewGuid().ToString("N");
                payment.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
                throw new ApiException(422,
                    "PayPal requires the shopper to approve the payment in a browser (PAYER_ACTION_REQUIRED). Browser approval flows are not supported.",
                    "PAYER_ACTION_REQUIRED");
            }

            if (string.IsNullOrWhiteSpace(authorization.AuthorizationId))
            {
                throw new ApiException(502, "PayPal authorization response did not include an authorization id.", "INVALID_AUTHORIZE_RESPONSE");
            }

            if (string.Equals(authorization.AuthorizationStatus, "DENIED", StringComparison.OrdinalIgnoreCase))
            {
                throw new ApiException(422, "PayPal denied the authorization for this order.", "AUTHORIZATION_DENIED");
            }

            payment.AuthorizationId = authorization.AuthorizationId;
            payment.AuthorizationStatus = authorization.AuthorizationStatus ?? "CREATED";
            payment.AuthorizationExpiresAt = authorization.ExpirationTime;
            payment.SavedPaymentMethodId = usedPaymentMethodId ?? payment.SavedPaymentMethodId;
            payment.UpdatedAt = DateTimeOffset.UtcNow;
            order.MarkAuthorized();
            await _db.SaveChangesAsync(cancellationToken);

            return MapOrder(order, payment, refunds);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OrderResult> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = GetLock($"order:{orderId}");
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new ApiException(404, "Order not found.", "ORDER_NOT_FOUND");
            }

            var payment = await LoadPaymentAsync(orderId, cancellationToken);
            var refunds = await LoadRefundsAsync(orderId, cancellationToken);
            if (payment is null)
            {
                throw new ApiException(409, "Order has no payment record and cannot be fulfilled.", "PAYMENT_NOT_FOUND");
            }

            if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
            {
                throw new ApiException(409, "Order is cancelled and cannot be fulfilled.", "ORDER_CANCELLED");
            }

            if (!string.IsNullOrWhiteSpace(payment.CaptureId) ||
                order.PaymentStatus is OrderPaymentStatus.Fulfilled or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
            {
                return MapOrder(order, payment, refunds);
            }

            if (string.IsNullOrWhiteSpace(payment.AuthorizationId) || order.PaymentStatus == OrderPaymentStatus.AwaitingPayment)
            {
                throw new ApiException(409, "Order has not been authorized. Pay the order before fulfilment.", "ORDER_NOT_AUTHORIZED");
            }

            var currency = string.IsNullOrWhiteSpace(payment.Currency) ? GetCurrency() : payment.Currency;
            var totalMoney = FormatMoney(order.Total());
            var idempotencyScope = !string.IsNullOrWhiteSpace(payment.MerchantReference)
                ? payment.MerchantReference!
                : $"{order.Id}-{payment.AttemptToken}";
            var reauthorized = false;

            async Task ReauthorizeAsync()
            {
                try
                {
                    var requestId = $"esweb-reauth-{idempotencyScope}-{payment.AuthorizationId}";
                    var reauthorization = await _payPal.ReauthorizeAuthorizationAsync(payment.AuthorizationId!, totalMoney, currency, requestId, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(reauthorization.AuthorizationId))
                    {
                        payment.AuthorizationId = reauthorization.AuthorizationId;
                    }
                    payment.AuthorizationStatus = reauthorization.AuthorizationStatus ?? "CREATED";
                    payment.AuthorizationExpiresAt = reauthorization.ExpirationTime;
                    payment.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(cancellationToken);
                    reauthorized = true;
                }
                catch (PayPalApiException ex)
                {
                    var issue = string.IsNullOrWhiteSpace(ex.IssueSummary) ? string.Empty : $" ({ex.IssueSummary})";
                    var debug = string.IsNullOrWhiteSpace(ex.DebugId) ? string.Empty : $" [PayPal debug_id: {ex.DebugId}]";
                    throw new ApiException(409,
                        $"Order {order.Id} authorization {payment.AuthorizationId} is stale and PayPal could not renew it: {ex.Message}{issue}. " +
                        $"The authorization can no longer be renewed, so the order cannot be fulfilled. " +
                        $"Cancel the order and create a new order so the shopper can pay again.{debug}",
                        "AUTHORIZATION_NOT_RENEWABLE",
                        ex.DebugId);
                }
            }

            if (payment.AuthorizationExpiresAt.HasValue && payment.AuthorizationExpiresAt.Value <= DateTimeOffset.UtcNow)
            {
                await ReauthorizeAsync();
            }

            PayPalCaptureResult capture;
            var captureInvoiceId = !string.IsNullOrWhiteSpace(payment.MerchantReference)
                ? payment.MerchantReference!
                : $"ESWEB-{order.Id}";
            try
            {
                var captureRequestId = reauthorized
                    ? $"esweb-capture-{idempotencyScope}-r"
                    : $"esweb-capture-{idempotencyScope}";
                capture = await _payPal.CaptureAuthorizationAsync(payment.AuthorizationId!, totalMoney, currency, captureInvoiceId, captureRequestId, cancellationToken);
            }
            catch (PayPalApiException ex) when (!reauthorized && IsExpiredAuthorizationError(ex))
            {
                await ReauthorizeAsync();
                try
                {
                    capture = await _payPal.CaptureAuthorizationAsync(payment.AuthorizationId!, totalMoney, currency, captureInvoiceId, $"esweb-capture-{idempotencyScope}-r", cancellationToken);
                }
                catch (PayPalApiException retryEx)
                {
                    throw MapPayPalException(retryEx, $"capture payment for order {order.Id}");
                }
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException(ex, $"capture payment for order {order.Id}");
            }

            if (string.Equals(capture.Status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(capture.Status, "DECLINED", StringComparison.OrdinalIgnoreCase))
            {
                throw new ApiException(409, $"PayPal capture for order {order.Id} failed with status {capture.Status}.", "CAPTURE_FAILED");
            }

            payment.CaptureId = capture.Id;
            payment.CaptureStatus = capture.Status ?? "COMPLETED";
            if (!string.IsNullOrWhiteSpace(payment.AuthorizationStatus) &&
                !string.Equals(payment.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                payment.AuthorizationStatus = "CAPTURED";
            }
            payment.CapturedAmount = RoundMoney(capture.CapturedAmount ?? order.Total());
            payment.PaypalFee = capture.PaypalFee.HasValue ? RoundMoney(capture.PaypalFee.Value) : null;
            payment.NetAmount = capture.NetAmount.HasValue ? RoundMoney(capture.NetAmount.Value) : null;
            payment.Currency = string.IsNullOrWhiteSpace(capture.Currency) ? currency : capture.Currency!;
            payment.UpdatedAt = DateTimeOffset.UtcNow;
            order.MarkFulfilled();
            await _db.SaveChangesAsync(cancellationToken);

            return MapOrder(order, payment, refunds);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OrderResult> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var gate = GetLock($"order:{orderId}");
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null)
            {
                throw new ApiException(404, "Order not found.", "ORDER_NOT_FOUND");
            }

            var payment = await LoadPaymentAsync(orderId, cancellationToken);
            var refunds = await LoadRefundsAsync(orderId, cancellationToken);

            if (order.PaymentStatus == OrderPaymentStatus.Cancelled)
            {
                return MapOrder(order, payment, refunds);
            }

            if (!string.IsNullOrWhiteSpace(payment?.CaptureId) ||
                order.PaymentStatus is OrderPaymentStatus.Fulfilled or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded)
            {
                throw new ApiException(409, "Cannot cancel an order after fulfilment. Use the refunds endpoint instead.", "ORDER_ALREADY_FULFILLED");
            }

            if (payment is null || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                order.MarkCancelled();
                if (payment is not null)
                {
                    payment.UpdatedAt = DateTimeOffset.UtcNow;
                }
                await _db.SaveChangesAsync(cancellationToken);
                return MapOrder(order, payment, refunds);
            }

            if (string.Equals(payment.AuthorizationStatus, "VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                order.MarkCancelled();
                payment.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
                return MapOrder(order, payment, refunds);
            }

            string? voidStatus;
            var voidScope = !string.IsNullOrWhiteSpace(payment.MerchantReference)
                ? payment.MerchantReference!
                : $"{order.Id}-{payment.AttemptToken}";
            try
            {
                voidStatus = await _payPal.VoidAuthorizationAsync(payment.AuthorizationId, $"esweb-void-{voidScope}", cancellationToken);
            }
            catch (PayPalApiException ex) when (IsAlreadyVoidedError(ex))
            {
                voidStatus = "VOIDED";
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException(ex, $"void the authorization for order {order.Id}");
            }

            payment.AuthorizationStatus = voidStatus ?? "VOIDED";
            payment.UpdatedAt = DateTimeOffset.UtcNow;
            order.MarkCancelled();
            await _db.SaveChangesAsync(cancellationToken);

            return MapOrder(order, payment, refunds);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OrderRefundResult> RefundOrderAsync(string shopperId, int orderId, decimal? amount, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ApiException(400, "An idempotency key is required for refunds.", "IDEMPOTENCY_KEY_REQUIRED");
        }

        var key = idempotencyKey.Trim();
        var gate = GetLock($"order:{orderId}");
        await gate.WaitAsync(cancellationToken);
        try
        {
            var order = await LoadOrderAsync(orderId, cancellationToken);
            if (order is null || !string.Equals(order.BuyerId, shopperId, StringComparison.Ordinal))
            {
                throw new ApiException(404, "Order not found.", "ORDER_NOT_FOUND");
            }

            var payment = await LoadPaymentAsync(orderId, cancellationToken);
            var refunds = await LoadRefundsAsync(orderId, cancellationToken);

            var existing = refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, key, StringComparison.Ordinal));
            if (existing is not null)
            {
                return MapRefundResult(order, payment, existing, refunds);
            }

            if (payment is null || string.IsNullOrWhiteSpace(payment.CaptureId) ||
                order.PaymentStatus is not (OrderPaymentStatus.Fulfilled or OrderPaymentStatus.PartiallyRefunded or OrderPaymentStatus.Refunded))
            {
                throw new ApiException(409, "Order has not been fulfilled and captured; only captured payments can be refunded.", "ORDER_NOT_CAPTURED");
            }

            var captured = RoundMoney(payment.CapturedAmount ?? order.Total());
            if (captured <= 0)
            {
                throw new ApiException(409, "Order has no captured payment to refund.", "NO_CAPTURED_PAYMENT");
            }

            var refunded = RoundMoney(refunds
                .Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
                .Sum(r => r.Amount));
            payment.RefundedAmount = refunded;

            var remaining = RoundMoney(captured - refunded);
            if (remaining <= 0)
            {
                throw new ApiException(409, "Order has already been fully refunded.", "ORDER_FULLY_REFUNDED");
            }

            decimal requested;
            string? amountToSend;
            if (amount.HasValue)
            {
                requested = RoundMoney(amount.Value);
                if (requested <= 0)
                {
                    throw new ApiException(400, "Refund amount must be greater than zero.", "INVALID_REFUND_AMOUNT");
                }
                if (requested > remaining)
                {
                    throw new ApiException(400,
                        $"Refund amount {FormatMoney(requested)} exceeds the remaining refundable amount {FormatMoney(remaining)} of the captured {FormatMoney(captured)}.",
                        "REFUND_EXCEEDS_CAPTURED");
                }
                amountToSend = FormatMoney(requested);
            }
            else
            {
                requested = remaining;
                amountToSend = null;
            }

            var currency = string.IsNullOrWhiteSpace(payment.Currency) ? GetCurrency() : payment.Currency;
            var refundScope = !string.IsNullOrWhiteSpace(payment.MerchantReference)
                ? payment.MerchantReference!
                : $"{payment.CaptureId}";
            var requestId = BuildRefundRequestId(order.Id, refundScope, key);

            PayPalRefundResult refundResult;
            try
            {
                refundResult = await _payPal.RefundCaptureAsync(payment.CaptureId, amountToSend, currency, requestId, cancellationToken);
            }
            catch (PayPalApiException ex)
            {
                throw MapPayPalException(ex, $"refund order {order.Id}");
            }

            var refundStatus = refundResult.Status ?? "COMPLETED";
            if (string.Equals(refundStatus, "FAILED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(refundStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                throw new ApiException(422, $"PayPal refund failed with status {refundStatus}.", "REFUND_FAILED");
            }

            var refundedAmount = RoundMoney(refundResult.Amount ?? requested);
            var refund = new PaymentRefund
            {
                OrderId = order.Id,
                OrderPaymentId = payment.Id,
                IdempotencyKey = key,
                PayPalRefundId = refundResult.Id,
                Amount = refundedAmount,
                Currency = string.IsNullOrWhiteSpace(refundResult.Currency) ? currency : refundResult.Currency!,
                Status = refundStatus,
                PaypalFee = refundResult.PaypalFee.HasValue ? RoundMoney(refundResult.PaypalFee.Value) : null,
                NetAmount = refundResult.NetAmount.HasValue ? RoundMoney(refundResult.NetAmount.Value) : null,
                CreatedAt = DateTimeOffset.UtcNow
            };
            _db.Refunds.Add(refund);

            var newTotal = RoundMoney(refunded + refundedAmount);
            if (refundResult.TotalRefundedAmount.HasValue)
            {
                newTotal = Math.Max(newTotal, RoundMoney(refundResult.TotalRefundedAmount.Value));
            }
            payment.RefundedAmount = Math.Min(captured, newTotal);
            payment.UpdatedAt = DateTimeOffset.UtcNow;
            order.MarkRefunded(payment.RefundedAmount, captured);
            await _db.SaveChangesAsync(cancellationToken);

            refunds.Add(refund);
            return MapRefundResult(order, payment, refund, refunds);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<OrderResult>> GetMyOrdersAsync(string shopperId, CancellationToken cancellationToken = default)
    {
        var orders = await _db.Orders
            .Where(o => o.BuyerId == shopperId)
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.Where(p => orderIds.Contains(p.OrderId)).ToListAsync(cancellationToken);
        var refunds = await _db.Refunds.Where(r => orderIds.Contains(r.OrderId)).ToListAsync(cancellationToken);
        var paymentByOrder = payments.ToDictionary(p => p.OrderId);
        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.OrderBy(r => r.Id).ToList());

        return orders.Select(o =>
            MapOrder(
                o,
                paymentByOrder.TryGetValue(o.Id, out var payment) ? payment : null,
                refundsByOrder.TryGetValue(o.Id, out var orderRefunds) ? orderRefunds : new List<PaymentRefund>())).ToList();
    }

    public async Task<SavedPaymentMethodInfo> SavePaymentMethodAsync(string shopperId, CardDetailsInput card, CancellationToken cancellationToken = default)
    {
        ValidateCard(card);
        var customerId = BuildCustomerId(shopperId);

        PayPalSetupTokenResult setupToken;
        try
        {
            setupToken = await _payPal.CreateSetupTokenAsync(card, customerId, $"esweb-setup-{Guid.NewGuid():N}", cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "save the payment method");
        }

        if (string.Equals(setupToken.Status, "PAYER_ACTION_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiException(422,
                "PayPal requires the shopper to approve saving this card in a browser (PAYER_ACTION_REQUIRED). Browser approval flows are not supported.",
                "PAYER_ACTION_REQUIRED");
        }

        if (!string.IsNullOrWhiteSpace(setupToken.Status) &&
            !string.Equals(setupToken.Status, "APPROVED", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(setupToken.Status, "VAULTED", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(setupToken.Status, "TOKENIZED", StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiException(422, $"PayPal did not approve the setup token (status {setupToken.Status}).", "SETUP_TOKEN_NOT_APPROVED");
        }

        PayPalPaymentTokenResult paymentToken;
        try
        {
            paymentToken = await _payPal.CreatePaymentTokenAsync(setupToken.Id, customerId, $"esweb-token-{Guid.NewGuid():N}", cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, "create the saved payment method");
        }

        var digits = new string(card.Number.Where(char.IsDigit).ToArray());
        var last4 = string.IsNullOrWhiteSpace(paymentToken.LastDigits)
            ? digits[^Math.Min(4, digits.Length)..]
            : paymentToken.LastDigits!;

        var saved = new SavedPaymentMethod
        {
            ShopperId = shopperId,
            PayPalPaymentTokenId = paymentToken.Id,
            Brand = string.IsNullOrWhiteSpace(paymentToken.Brand) ? "UNKNOWN" : paymentToken.Brand!,
            Last4 = last4,
            Expiry = string.IsNullOrWhiteSpace(paymentToken.Expiry) ? card.Expiry : paymentToken.Expiry!,
            CardholderName = string.IsNullOrWhiteSpace(paymentToken.CardholderName) ? card.Name : paymentToken.CardholderName!,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.SavedPaymentMethods.Add(saved);
        await _db.SaveChangesAsync(cancellationToken);

        return MapSavedPaymentMethod(saved);
    }

    public async Task<IReadOnlyList<SavedPaymentMethodInfo>> GetPaymentMethodsAsync(string shopperId, CancellationToken cancellationToken = default)
    {
        var methods = await _db.SavedPaymentMethods
            .Where(m => m.ShopperId == shopperId)
            .OrderBy(m => m.Id)
            .ToListAsync(cancellationToken);
        return methods.Select(MapSavedPaymentMethod).ToList();
    }

    public async Task DeletePaymentMethodAsync(string shopperId, int paymentMethodId, CancellationToken cancellationToken = default)
    {
        var method = await _db.SavedPaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.ShopperId == shopperId, cancellationToken);
        if (method is null)
        {
            throw new ApiException(404, "Saved payment method not found.", "PAYMENT_METHOD_NOT_FOUND");
        }

        try
        {
            await _payPal.DeletePaymentTokenAsync(method.PayPalPaymentTokenId, cancellationToken);
        }
        catch (PayPalApiException ex)
        {
            throw MapPayPalException(ex, $"delete saved payment method {paymentMethodId}");
        }

        _db.SavedPaymentMethods.Remove(method);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<ReconciliationResult> GetReconciliationAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (to <= from)
        {
            throw new ApiException(400, "The reconciliation 'to' date-time must be after 'from'.", "INVALID_DATE_RANGE");
        }

        var transactions = new List<PayPalTransactionInfo>();
        var seenTransactions = new HashSet<string>(StringComparer.Ordinal);
        var windowStart = from;
        const int pageSize = 500;

        while (windowStart < to)
        {
            var windowEnd = windowStart.AddDays(31);
            if (windowEnd > to)
            {
                windowEnd = to;
            }

            var page = 1;
            while (true)
            {
                PayPalTransactionPage pageResult;
                try
                {
                    pageResult = await _payPal.SearchTransactionsAsync(windowStart, windowEnd, page, pageSize, cancellationToken);
                }
                catch (PayPalApiException ex)
                {
                    throw MapPayPalException(ex, "search PayPal transactions for reconciliation");
                }

                foreach (var transaction in pageResult.Transactions)
                {
                    var key = $"{transaction.TransactionId}|{transaction.PayPalReferenceId}|{transaction.EventCode}|{transaction.Status}|{transaction.TransactionDate}|{transaction.Amount}";
                    if (seenTransactions.Add(key))
                    {
                        transactions.Add(transaction);
                    }
                }

                if (pageResult.TotalPages > 0)
                {
                    if (page >= pageResult.TotalPages)
                    {
                        break;
                    }
                }
                else if (pageResult.TotalItems > 0)
                {
                    var totalPages = (pageResult.TotalItems + pageSize - 1) / pageSize;
                    if (page >= totalPages)
                    {
                        break;
                    }
                }
                else if (pageResult.Transactions.Count < pageSize)
                {
                    break;
                }

                page++;
                if (page > 10000)
                {
                    break;
                }
            }

            windowStart = windowEnd;
        }

        var orders = await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .OrderBy(o => o.Id)
            .ToListAsync(cancellationToken);
        var payments = await _db.Payments.ToListAsync(cancellationToken);
        var refunds = await _db.Refunds.ToListAsync(cancellationToken);
        var paymentByOrder = payments.GroupBy(p => p.OrderId).ToDictionary(g => g.Key, g => g.First());
        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());

        var orderResults = orders.Select(o => MapOrder(
            o,
            paymentByOrder.TryGetValue(o.Id, out var payment) ? payment : null,
            refundsByOrder.TryGetValue(o.Id, out var orderRefunds) ? orderRefunds : new List<PaymentRefund>())).ToList();

        var result = new ReconciliationResult
        {
            From = from,
            To = to,
            PayPalTransactions = transactions,
            EshopOrders = orderResults
        };

        var matchedOrderIds = new HashSet<int>();
        foreach (var transaction in transactions)
        {
            var matchedOrder = FindMatchingOrder(transaction, orders, paymentByOrder, refundsByOrder);
            if (matchedOrder is null)
            {
                result.UnmatchedPayPalTransactions.Add(transaction);
                continue;
            }

            matchedOrderIds.Add(matchedOrder.Id);
            result.Matched.Add(new ReconciliationMatch
            {
                OrderId = matchedOrder.Id,
                PayPalTransactionId = transaction.TransactionId,
                PayPalReferenceId = transaction.PayPalReferenceId,
                TransactionAmount = transaction.Amount,
                OrderTotal = matchedOrder.Total(),
                Status = transaction.Status
            });
        }

        foreach (var order in orders)
        {
            var orderResult = orderResults.First(o => o.OrderId == order.Id);
            if (!IsOrderRelevantToRange(order, orderResult, refundsByOrder.TryGetValue(order.Id, out var orderRefunds) ? orderRefunds : new List<PaymentRefund>(), from, to))
            {
                continue;
            }

            if (!matchedOrderIds.Contains(order.Id))
            {
                result.UnmatchedEshopOrders.Add(orderResult);
            }
        }

        return result;
    }

    private static bool IsOrderRelevantToRange(Order order, OrderResult orderResult, List<PaymentRefund> refunds, DateTimeOffset from, DateTimeOffset to)
    {
        bool InRange(DateTimeOffset value) => value >= from && value <= to;

        if (InRange(order.OrderDate) || InRange(orderResult.OrderDate))
        {
            return true;
        }
        if (order.FulfilledAt.HasValue && InRange(order.FulfilledAt.Value))
        {
            return true;
        }
        if (order.CancelledAt.HasValue && InRange(order.CancelledAt.Value))
        {
            return true;
        }
        if (refunds.Any(r => InRange(r.CreatedAt)))
        {
            return true;
        }
        return false;
    }

    private static Order? FindMatchingOrder(
        PayPalTransactionInfo transaction,
        List<Order> orders,
        Dictionary<int, OrderPayment> paymentByOrder,
        Dictionary<int, List<PaymentRefund>> refundsByOrder)
    {
        foreach (var order in orders)
        {
            paymentByOrder.TryGetValue(order.Id, out var payment);
            refundsByOrder.TryGetValue(order.Id, out var refunds);

            var ids = new List<string>();
            if (payment is not null)
            {
                if (!string.IsNullOrWhiteSpace(payment.PayPalOrderId)) ids.Add(payment.PayPalOrderId!);
                if (!string.IsNullOrWhiteSpace(payment.AuthorizationId)) ids.Add(payment.AuthorizationId!);
                if (!string.IsNullOrWhiteSpace(payment.CaptureId)) ids.Add(payment.CaptureId!);
            }
            if (refunds is not null)
            {
                ids.AddRange(refunds.Where(r => !string.IsNullOrWhiteSpace(r.PayPalRefundId)).Select(r => r.PayPalRefundId!));
            }

            if (ids.Any(id =>
                    string.Equals(id, transaction.TransactionId, StringComparison.Ordinal) ||
                    string.Equals(id, transaction.PayPalReferenceId, StringComparison.Ordinal)))
            {
                return order;
            }

            if (!string.IsNullOrWhiteSpace(transaction.CustomId) &&
                (string.Equals(transaction.CustomId, payment?.MerchantReference, StringComparison.Ordinal) ||
                 string.Equals(transaction.CustomId, $"order-{order.Id}", StringComparison.Ordinal)))
            {
                return order;
            }

            if (!string.IsNullOrWhiteSpace(transaction.InvoiceId) &&
                string.Equals(transaction.InvoiceId, payment?.MerchantReference, StringComparison.OrdinalIgnoreCase))
            {
                return order;
            }
        }

        return null;
    }

    private OrderResult MapOrder(Order order, OrderPayment? payment, List<PaymentRefund> refunds)
    {
        var status = order.PaymentStatus.ToString();
        return new OrderResult
        {
            OrderId = order.Id,
            Status = status,
            PaymentStatus = status,
            Total = RoundMoney(order.Total()),
            Currency = !string.IsNullOrWhiteSpace(payment?.Currency) ? payment!.Currency : TryGetCurrency() ?? string.Empty,
            OrderDate = order.OrderDate,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            Items = order.OrderItems.Select(i => new OrderItemInfo
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Quantity = i.Units
            }).ToList(),
            PayPalOrderId = payment?.PayPalOrderId,
            AuthorizationId = payment?.AuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            AuthorizationExpiresAt = payment?.AuthorizationExpiresAt,
            CaptureId = payment?.CaptureId,
            CaptureStatus = payment?.CaptureStatus,
            CapturedAmount = payment?.CapturedAmount,
            PaypalFee = payment?.PaypalFee,
            NetAmount = payment?.NetAmount,
            RefundedAmount = payment is not null ? RoundMoney(payment.RefundedAmount) : 0m,
            SavedPaymentMethodId = payment?.SavedPaymentMethodId,
            Refunds = refunds.Select(MapRefundInfo).ToList()
        };
    }

    private static RefundInfo MapRefundInfo(PaymentRefund refund)
    {
        return new RefundInfo
        {
            RefundId = refund.Id,
            OrderId = refund.OrderId,
            PayPalRefundId = refund.PayPalRefundId,
            Amount = RoundMoney(refund.Amount),
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            PaypalFee = refund.PaypalFee,
            NetAmount = refund.NetAmount,
            CreatedAt = refund.CreatedAt
        };
    }

    private static OrderRefundResult MapRefundResult(Order order, OrderPayment? payment, PaymentRefund refund, List<PaymentRefund> allRefunds)
    {
        var captured = payment?.CapturedAmount.HasValue == true ? RoundMoney(payment.CapturedAmount!.Value) : RoundMoney(order.Total());
        var totalRefunded = payment is not null
            ? RoundMoney(payment.RefundedAmount)
            : RoundMoney(allRefunds.Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase) &&
                                               !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase)).Sum(r => r.Amount));

        return new OrderRefundResult
        {
            RefundId = refund.Id,
            OrderId = refund.OrderId,
            PayPalRefundId = refund.PayPalRefundId,
            Amount = RoundMoney(refund.Amount),
            Currency = refund.Currency,
            Status = refund.Status,
            TotalRefunded = totalRefunded,
            CapturedAmount = captured,
            RemainingRefundable = Math.Max(0, RoundMoney(captured - totalRefunded)),
            IdempotencyKey = refund.IdempotencyKey
        };
    }

    private static SavedPaymentMethodInfo MapSavedPaymentMethod(SavedPaymentMethod saved)
    {
        return new SavedPaymentMethodInfo
        {
            PaymentMethodId = saved.Id,
            Brand = saved.Brand,
            Last4 = saved.Last4,
            Expiry = saved.Expiry,
            CardholderName = saved.CardholderName,
            CreatedAt = saved.CreatedAt
        };
    }
}
