using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;
using EshopAddress = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;
using EshopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using PayPalError = PayPalServerSdk.Models.Error;
using PayPalMoney = PayPalServerSdk.Models.Money;
using PayPalOrder = PayPalServerSdk.Models.Order;
using PayPalRefund = PayPalServerSdk.Models.Refund;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// The single boundary between eShop orders and PayPal. All provider calls, state transitions,
/// idempotency claims and unknown-outcome recovery live here.
/// </summary>
public class PayPalPaymentService : IPaymentService
{
    private const int SearchPageSize = 500;
    private const int SearchPageCap = 1000;
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(10);

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalPaymentService> _logger;
    private readonly TimeProvider _clock;

    public PayPalPaymentService(
        CatalogContext db,
        PayPalServerSdkClient paypal,
        IOptions<PayPalOptions> options,
        ILogger<PayPalPaymentService> logger,
        TimeProvider clock)
    {
        _db = db;
        _paypal = paypal;
        _options = options.Value;
        _logger = logger;
        _clock = clock;
    }

    public async Task<PaymentView> CreateOrderAsync(string buyerId, CreateOrderInput input, CancellationToken cancellationToken = default)
    {
        if (input?.Items is null || input.Items.Count == 0)
        {
            throw new PaymentValidationException("At least one order item is required.");
        }

        if (input.Items.Any(i => i.Quantity <= 0))
        {
            throw new PaymentValidationException("Every order item quantity must be greater than zero.");
        }

        var catalogIds = input.Items.Select(i => i.CatalogItemId).Distinct().ToArray();
        var catalogItems = await _db.CatalogItems
            .Where(c => catalogIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        if (catalogItems.Count != catalogIds.Length)
        {
            throw new PaymentValidationException("One or more catalog items do not exist.");
        }

        var orderItems = new List<OrderItem>();
        foreach (var line in input.Items)
        {
            var catalogItem = catalogItems.First(c => c.Id == line.CatalogItemId);
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, catalogItem.PictureUri ?? string.Empty);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, line.Quantity));
        }

        var order = new EshopOrder(buyerId, ToEshopAddress(input.ShippingAddress), orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        var payment = new OrderPayment(order.Id, buyerId, order.Total(), _options.Currency);
        _db.OrderPayments.Add(payment);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Created order {OrderId} for {BuyerId}; awaiting payment of {Amount} {Currency}.",
            order.Id, buyerId, payment.Amount, payment.Currency);

        return ToPaymentView(payment);
    }

    public async Task<PaymentView> PayAsync(string buyerId, int orderId, PayOrderInput input, CancellationToken cancellationToken = default)
    {
        if (input is null || (input.Card is null && input.PaymentMethodId is null))
        {
            throw new PaymentValidationException("Provide either card details or a saved paymentMethodId.");
        }

        if (input.Card is not null && input.PaymentMethodId is not null)
        {
            throw new PaymentValidationException("Provide either card details or a saved paymentMethodId, not both.");
        }

        var order = await _db.Orders
            .Include(o => o.OrderItems)
            .FirstOrDefaultAsync(o => o.Id == orderId && o.BuyerId == buyerId, cancellationToken);

        if (order is null)
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }

        var payment = await _db.OrderPayments
            .Include(p => p.Refunds)
            .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);

        if (payment is null)
        {
            throw new PaymentNotFoundException($"Order {orderId} has no payment record.");
        }

        if (payment.Status is PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            return ToPaymentView(payment);
        }

        if (payment.Status == PaymentStatus.Cancelled)
        {
            throw new PaymentConflictException($"Order {orderId} is cancelled and can no longer be paid.");
        }

        var card = await BuildCardSourceAsync(buyerId, input, cancellationToken);
        var claimKey = $"pay:{orderId}";

        if (!await TryClaimAsync(claimKey, cancellationToken))
        {
            await _db.Entry(payment).ReloadAsync(cancellationToken);
            if (payment.Status is PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                return ToPaymentView(payment);
            }

            throw new PaymentConflictException("A payment for this order is already in progress.");
        }

        string? paypalOrderId = payment.PayPalOrderId;
        var claimHeld = true;
        try
        {
            if (string.IsNullOrWhiteSpace(paypalOrderId))
            {
                var createRequest = new CreateOrderRequest
                {
                    PayPalRequestId = $"eshop-pay-{orderId}-{RequestSuffix(payment)}",
                    Body = new OrderRequest
                    {
                        Intent = CheckoutPaymentIntent.Authorize,
                        PurchaseUnits =
                        [
                            new PurchaseUnitRequest
                            {
                                Amount = new AmountWithBreakdown
                                {
                                    CurrencyCode = _options.Currency,
                                    Value = FormatAmount(payment.Amount)
                                },
                                CustomId = orderId.ToString(CultureInfo.InvariantCulture),
                                Description = $"eShop order {orderId}"
                            }
                        ]
                    }
                };

                PayPalOrder paypalOrder;
                try
                {
                    paypalOrder = await _paypal.Orders.CreateOrder(createRequest, cancellationToken: cancellationToken);
                }
                catch (ApiException<CreateOrderError> ex)
                {
                    ex.Error.TryGetError(out var error);
                    throw Translate(ex.StatusCode, error, ex, "create PayPal order");
                }
                catch (SdkConnectionException)
                {
                    // Same PayPal-Request-Id makes this safe to retry: PayPal returns the same order.
                    paypalOrder = await _paypal.Orders.CreateOrder(createRequest, cancellationToken: cancellationToken);
                }

                if (string.IsNullOrWhiteSpace(paypalOrder.Id))
                {
                    throw new PaymentProviderException(HttpStatusCode.BadGateway, "PayPal did not return an order id.");
                }

                paypalOrderId = paypalOrder.Id;
                payment.SetPayPalOrderId(paypalOrder.Id);
                await _db.SaveChangesAsync(cancellationToken);
            }

            var authorizeRequest = new AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = $"eshop-authorize-{orderId}-{RequestSuffix(payment)}",
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card }
                }
            };

            OrderAuthorizeResponse authorization;
            try
            {
                authorization = await _paypal.Orders.AuthorizeOrder(authorizeRequest, cancellationToken: cancellationToken);
            }
            catch (ApiException<AuthorizeOrderError> ex)
            {
                ex.Error.TryGetError(out var error);
                if (IsPayerActionRequired(error))
                {
                    throw new PaymentConflictException(
                        "PayPal requires the shopper to approve this payment in a browser (3DS/SCA). " +
                        "This API does not support an approval round-trip; use a card that does not require it.");
                }

                if (ContainsIssue(error, "ALREADY_AUTHORIZED") || ContainsIssue(error, "ORDER_ALREADY"))
                {
                    var recovered = await TryRecoverAuthorizationAsync(payment, paypalOrderId, cancellationToken);
                    if (recovered is not null)
                    {
                        claimHeld = false;
                        return recovered;
                    }
                }

                throw Translate(ex.StatusCode, error, ex, "authorize payment");
            }

            if (authorization.Status == OrderStatus.PayerActionRequired)
            {
                throw new PaymentConflictException(
                    "PayPal requires the shopper to approve this payment in a browser (3DS/SCA). " +
                    "This API does not support an approval round-trip; use a card that does not require it.");
            }

            var auth = authorization.PurchaseUnits?
                .SelectMany(unit => unit.Payments?.Authorizations ?? [])
                .FirstOrDefault();

            if (auth?.Id is null)
            {
                throw new PaymentProviderException(HttpStatusCode.BadGateway, "PayPal did not return an authorization for the order.");
            }

            payment.MarkAuthorized(paypalOrderId!, auth.Id, auth.Status?.Value, ParseDate(auth.ExpirationTime));
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Authorized order {OrderId}: PayPal order {PayPalOrderId}, authorization {AuthorizationId}, status {Status}.",
                orderId, paypalOrderId, auth.Id, auth.Status?.Value);

            claimHeld = false;
            return ToPaymentView(payment);
        }
        catch (SdkTimeoutException ex)
        {
            var recovered = await TryRecoverAuthorizationAsync(payment, paypalOrderId, cancellationToken);
            if (recovered is not null)
            {
                claimHeld = false;
                return recovered;
            }

            _logger.LogError(ex, "Timed out authorizing order {OrderId}.", orderId);
            throw new PaymentProviderException(
                HttpStatusCode.BadGateway,
                "PayPal did not confirm the authorization in time. No payment was recorded; retry the payment or reconcile before fulfilling.",
                ex);
        }
        catch (SdkConnectionException ex)
        {
            var recovered = await TryRecoverAuthorizationAsync(payment, paypalOrderId, cancellationToken);
            if (recovered is not null)
            {
                claimHeld = false;
                return recovered;
            }

            _logger.LogError(ex, "Unknown outcome authorizing order {OrderId}.", orderId);
            throw new PaymentProviderException(
                HttpStatusCode.BadGateway,
                "PayPal did not confirm the authorization. No payment was recorded; retry the payment or reconcile before fulfilling.",
                ex);
        }
        finally
        {
            if (claimHeld)
            {
                await ReleaseClaimAsync(claimKey, CancellationToken.None);
            }
        }
    }

    public async Task<PaymentView> FulfilAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var payment = await LoadPaymentByOrderAsync(orderId, cancellationToken);

        if (payment.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            return ToPaymentView(payment);
        }

        if (payment.Status == PaymentStatus.Cancelled)
        {
            throw new PaymentConflictException($"Order {orderId} was cancelled and cannot be fulfilled.");
        }

        if (payment.Status != PaymentStatus.Authorized || payment.AuthorizationId is null)
        {
            throw new PaymentConflictException($"Order {orderId} has not been authorized; pay for it before fulfilling.");
        }

        var claimKey = $"fulfil:{orderId}";
        if (!await TryClaimAsync(claimKey, cancellationToken))
        {
            await _db.Entry(payment).ReloadAsync(cancellationToken);
            if (payment.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
            {
                return ToPaymentView(payment);
            }

            throw new PaymentConflictException("Fulfilment for this order is already in progress.");
        }

        var claimHeld = true;
        try
        {
            if (payment.AuthorizationExpiresAt is { } expiresAt && expiresAt <= _clock.GetUtcNow())
            {
                await RenewAuthorizationAsync(payment, cancellationToken);
            }

            var view = await CaptureAsync(payment, cancellationToken);
            claimHeld = false;
            return view;
        }
        finally
        {
            if (claimHeld)
            {
                await ReleaseClaimAsync(claimKey, CancellationToken.None);
            }
        }
    }

    public async Task<PaymentView> CancelAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var payment = await LoadPaymentByOrderAsync(orderId, cancellationToken);

        if (payment.Status == PaymentStatus.Cancelled)
        {
            return ToPaymentView(payment);
        }

        if (payment.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            throw new PaymentConflictException($"Order {orderId} has already been captured; use a refund instead of cancel.");
        }

        var claimKey = $"cancel:{orderId}";
        if (!await TryClaimAsync(claimKey, cancellationToken))
        {
            await _db.Entry(payment).ReloadAsync(cancellationToken);
            if (payment.Status == PaymentStatus.Cancelled)
            {
                return ToPaymentView(payment);
            }

            throw new PaymentConflictException("Cancellation for this order is already in progress.");
        }

        var claimHeld = true;
        try
        {
            if (payment.Status == PaymentStatus.AwaitingPayment)
            {
                payment.MarkCancelled(null);
                await _db.SaveChangesAsync(cancellationToken);
                _logger.LogInformation("Cancelled unpaid order {OrderId}.", orderId);
                claimHeld = false;
                return ToPaymentView(payment);
            }

            if (payment.AuthorizationId is null)
            {
                throw new PaymentConflictException($"Order {orderId} has no PayPal authorization to release.");
            }

            try
            {
                var response = await _paypal.Payments.VoidPayment(
                    new VoidPaymentRequest
                    {
                        AuthorizationId = payment.AuthorizationId,
                        PayPalRequestId = $"eshop-cancel-{orderId}-{RequestSuffix(payment)}"
                    },
                    cancellationToken: cancellationToken);

                payment.MarkCancelled(response.Status?.Value);
                await _db.SaveChangesAsync(cancellationToken);
                _logger.LogInformation("Voided authorization {AuthorizationId} for order {OrderId}.", payment.AuthorizationId, orderId);
                claimHeld = false;
                return ToPaymentView(payment);
            }
            catch (ApiException<VoidPaymentError> ex)
            {
                ex.Error.TryGetError(out var error);
                if (IsAlreadyVoided(error))
                {
                    payment.MarkCancelled("VOIDED");
                    await _db.SaveChangesAsync(cancellationToken);
                    claimHeld = false;
                    return ToPaymentView(payment);
                }

                if (IsAlreadyCaptured(error))
                {
                    var recovered = await TryRecoverCaptureAsync(payment, cancellationToken);
                    if (recovered is not null)
                    {
                        throw new PaymentConflictException($"Order {orderId} has already been captured; use a refund instead of cancel.");
                    }
                }

                throw Translate(ex.StatusCode, error, ex, "cancel payment");
            }
            catch (ResponseDeserializationException ex) when (ex.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.OK)
            {
                // PayPal's void endpoint returns an empty success body in some responses.
                payment.MarkCancelled("VOIDED");
                await _db.SaveChangesAsync(cancellationToken);
                _logger.LogInformation("Voided authorization {AuthorizationId} for order {OrderId}.", payment.AuthorizationId, orderId);
                claimHeld = false;
                return ToPaymentView(payment);
            }
            catch (SdkConnectionException ex)
            {
                var authorization = await TryGetAuthorizationAsync(payment.AuthorizationId, cancellationToken);
                if (authorization?.Status == AuthorizationStatus.Voided)
                {
                    payment.MarkCancelled("VOIDED");
                    await _db.SaveChangesAsync(cancellationToken);
                    claimHeld = false;
                    return ToPaymentView(payment);
                }

                if (authorization?.Status is not null &&
                    (authorization.Status == AuthorizationStatus.Captured || authorization.Status == AuthorizationStatus.PartiallyCaptured))
                {
                    throw new PaymentConflictException($"Order {orderId} has already been captured; use a refund instead of cancel.");
                }

                _logger.LogError(ex, "Unknown outcome cancelling order {OrderId}.", orderId);
                throw new PaymentProviderException(
                    HttpStatusCode.BadGateway,
                    "PayPal did not confirm the cancellation. The hold may still be active; retry cancellation or reconcile.",
                    ex);
            }
        }
        finally
        {
            if (claimHeld)
            {
                await ReleaseClaimAsync(claimKey, CancellationToken.None);
            }
        }
    }

    public async Task<RefundView> RefundAsync(int orderId, RefundInput input, CancellationToken cancellationToken = default)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.IdempotencyKey))
        {
            throw new PaymentValidationException("An idempotencyKey is required for a refund.");
        }

        var idempotencyKey = input.IdempotencyKey.Trim();
        if (idempotencyKey.Length > 128)
        {
            throw new PaymentValidationException("The idempotencyKey must be 128 characters or fewer.");
        }

        var payment = await LoadPaymentByOrderAsync(orderId, cancellationToken);
        if (payment.CaptureId is null || payment.CapturedAmount is null)
        {
            throw new PaymentConflictException($"Order {orderId} has no captured payment to refund.");
        }

        var existing = await _db.PaymentRefunds
            .FirstOrDefaultAsync(r => r.OrderPaymentId == payment.Id && r.IdempotencyKey == idempotencyKey, cancellationToken);

        if (existing is not null)
        {
            if (existing.Status is "COMPLETED" or "PENDING")
            {
                return ToRefundView(existing);
            }

            if (existing.Status == "FAILED")
            {
                throw new PaymentConflictException(
                    "The refund under this idempotency key previously failed; retry with a new idempotency key.");
            }
        }

        var lockKey = $"refund-lock:{orderId}";
        if (!await TryClaimAsync(lockKey, cancellationToken))
        {
            throw new PaymentConflictException("A refund for this order is already in progress.");
        }

        try
        {
            await _db.Entry(payment).ReloadAsync(cancellationToken);

            var amount = existing?.Amount ?? input.Amount ?? (payment.CapturedAmount.Value - payment.RefundedAmount);
            if (amount <= 0)
            {
                throw new PaymentValidationException("The refund amount must be greater than zero.");
            }

            if (payment.RefundedAmount + amount > payment.CapturedAmount.Value)
            {
                throw new PaymentValidationException(
                    $"The refund amount exceeds the refundable balance. Captured {FormatAmount(payment.CapturedAmount.Value)} {payment.Currency}, " +
                    $"already refunded {FormatAmount(payment.RefundedAmount)} {payment.Currency}.");
            }

            PaymentRefund refund;
            if (existing is null)
            {
                refund = new PaymentRefund(payment.Id, idempotencyKey, amount, payment.Currency);
                _db.PaymentRefunds.Add(refund);
                try
                {
                    await _db.SaveChangesAsync(cancellationToken);
                }
                catch (Exception ex) when (IsDuplicateKey(ex))
                {
                    _db.Entry(refund).State = EntityState.Detached;
                    existing = await _db.PaymentRefunds
                        .FirstOrDefaultAsync(r => r.OrderPaymentId == payment.Id && r.IdempotencyKey == idempotencyKey, cancellationToken);

                    if (existing is not null && existing.Status is "COMPLETED" or "PENDING")
                    {
                        return ToRefundView(existing);
                    }

                    throw new PaymentConflictException("A refund with this idempotency key is already in progress.");
                }
            }
            else
            {
                refund = existing;
            }

            PayPalRefund result;
            try
            {
                result = await _paypal.Payments.RefundCapturedPayment(
                    new RefundCapturedPaymentRequest
                    {
                        CaptureId = payment.CaptureId,
                        PayPalRequestId = RefundRequestId(payment, idempotencyKey),
                        Body = new RefundRequest
                        {
                            Amount = ToPayPalMoney(amount),
                            CustomId = idempotencyKey
                        }
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<RefundCapturedPaymentError> ex)
            {
                ex.Error.TryGetError(out var error);
                if (ContainsIssue(error, "DUPLICATE_REQUEST"))
                {
                    refund.MarkUnknown();
                    await _db.SaveChangesAsync(cancellationToken);
                    throw new PaymentProviderException(
                        HttpStatusCode.Conflict,
                        "PayPal reports this refund idempotency key was already used. Reconcile the order before retrying.",
                        ex);
                }

                refund.MarkFailed();
                await _db.SaveChangesAsync(cancellationToken);
                throw Translate(ex.StatusCode, error, ex, "refund payment");
            }
            catch (SdkConnectionException ex)
            {
                refund.MarkUnknown();
                await _db.SaveChangesAsync(cancellationToken);
                _logger.LogError(ex, "Unknown outcome refunding order {OrderId} under key {IdempotencyKey}.", orderId, idempotencyKey);
                throw new PaymentProviderException(
                    HttpStatusCode.BadGateway,
                    "PayPal did not confirm the refund. Retry the same request with the same idempotency key to settle it.",
                    ex);
            }

            var refundedAmount = ParseMoney(result.Amount) ?? amount;
            refund.Complete(result.Id, result.Status?.Value ?? "COMPLETED", refundedAmount);
            payment.ApplyRefund(refundedAmount);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Refunded {Amount} {Currency} on order {OrderId}; PayPal refund {RefundId}, status {Status}.",
                refundedAmount, payment.Currency, orderId, result.Id, result.Status?.Value);

            return ToRefundView(refund);
        }
        finally
        {
            await ReleaseClaimAsync(lockKey, CancellationToken.None);
        }
    }

    public async Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        var orders = await _db.Orders
            .Include(o => o.OrderItems)
            .ThenInclude(i => i.ItemOrdered)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments
            .Include(p => p.Refunds)
            .Where(p => orderIds.Contains(p.OrderId))
            .ToListAsync(cancellationToken);

        var byOrder = payments.ToDictionary(p => p.OrderId);

        return orders.Select(order =>
        {
            byOrder.TryGetValue(order.Id, out var payment);
            return new OrderView(
                order.Id,
                order.OrderDate,
                order.Total(),
                payment?.Currency ?? _options.Currency,
                payment?.Status.ToString() ?? PaymentStatus.AwaitingPayment.ToString(),
                order.OrderItems
                    .Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.Units, i.UnitPrice))
                    .ToList(),
                payment?.CapturedAmount,
                payment?.RefundedAmount ?? 0m);
        }).ToList();
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        if (to <= from)
        {
            throw new PaymentValidationException("The 'to' date-time must be after the 'from' date-time.");
        }

        var transactions = new List<TransactionInformation>();
        var pagesRead = 0;
        var truncated = false;

        var windowStart = from;
        while (windowStart < to && !truncated)
        {
            var windowEnd = windowStart.AddDays(31) < to ? windowStart.AddDays(31) : to;
            var page = 1;
            var totalPages = 1;

            while (page <= totalPages)
            {
                var request = new SearchTransactionsRequest
                {
                    StartDate = ToPayPalDate(windowStart),
                    EndDate = ToPayPalDate(windowEnd),
                    Fields = "transaction_info",
                    BalanceAffectingRecordsOnly = "Y",
                    Page = page,
                    PageSize = SearchPageSize
                };

                SearchResponse response;
                try
                {
                    response = await _paypal.TransactionSearch.SearchTransactions(request, cancellationToken: cancellationToken);
                }
                catch (ApiException<RawError> ex)
                {
                    PayPalError? parsed = null;
                    try
                    {
                        parsed = ex.Error.ReadAsJson<PayPalError>();
                    }
                    catch
                    {
                        // The raw body is not the expected error shape; the status is still useful.
                    }

                    var issue = parsed?.Details?.FirstOrDefault()?.Issue;
                    _logger.LogWarning(
                        "PayPal transaction search rejected ({Status} {Name} {Issue}), debug_id {DebugId}.",
                        (int)ex.StatusCode, parsed?.Name, issue, parsed?.DebugId);

                    throw new PaymentProviderException(
                        HttpStatusCode.BadGateway,
                        $"PayPal transaction reporting rejected the reconciliation request: {parsed?.Name ?? "provider error"} ({issue ?? ex.StatusCode.ToString()}).",
                        ex);
                }
                catch (SdkConnectionException ex)
                {
                    _logger.LogError(ex, "PayPal transaction reporting is unavailable.");
                    throw new PaymentProviderException(
                        HttpStatusCode.BadGateway,
                        "PayPal transaction reporting is unavailable; retry reconciliation.",
                        ex);
                }

                pagesRead++;
                if (response.TransactionDetails is not null)
                {
                    transactions.AddRange(response.TransactionDetails
                        .Where(d => d.TransactionInfo is not null)
                        .Select(d => d.TransactionInfo!));
                }

                totalPages = response.TotalPages ?? 0;
                if (totalPages == 0)
                {
                    break;
                }

                if (pagesRead >= SearchPageCap)
                {
                    truncated = true;
                    break;
                }

                page++;
            }

            windowStart = windowEnd;
        }

        var payments = await _db.OrderPayments
            .Include(p => p.Refunds)
            .ToListAsync(cancellationToken);

        var matchedOrderIds = new HashSet<int>();
        var matchedProviderIds = new HashSet<string>(StringComparer.Ordinal);
        var paypalViews = new List<ReconciliationTransactionView>();

        foreach (var transaction in transactions)
        {
            var match = MatchTransaction(transaction, payments);
            if (match.OrderId is { } orderId)
            {
                matchedOrderIds.Add(orderId);
            }

            if (transaction.TransactionId is not null)
            {
                matchedProviderIds.Add(transaction.TransactionId);
            }

            paypalViews.Add(new ReconciliationTransactionView(
                transaction.TransactionId,
                transaction.PaypalReferenceId,
                transaction.TransactionEventCode,
                transaction.TransactionStatus,
                transaction.TransactionInitiationDate,
                ParseSearchAmount(transaction.TransactionAmount),
                transaction.TransactionAmount?.CurrencyCode ?? _options.Currency,
                transaction.InvoiceId,
                transaction.CustomField,
                match.OrderId,
                match.OrderId.HasValue ? "Matched" : "PayPalOnly",
                match.Entity));
        }

        var eshopOnly = new List<ReconciliationTransactionView>();
        foreach (var payment in payments)
        {
            var paymentInRange = InRange(payment.CreatedAt, from, to) || InRange(payment.UpdatedAt, from, to);
            if (!paymentInRange)
            {
                continue;
            }

            if (payment.CaptureId is not null && !matchedProviderIds.Contains(payment.CaptureId))
            {
                eshopOnly.Add(new ReconciliationTransactionView(
                    payment.CaptureId,
                    null,
                    null,
                    payment.CaptureStatus,
                    payment.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                    payment.CapturedAmount ?? payment.Amount,
                    payment.Currency,
                    $"ESHOP-{payment.OrderId}",
                    payment.OrderId.ToString(CultureInfo.InvariantCulture),
                    payment.OrderId,
                    "EShopOnly",
                    "Capture"));
            }

            foreach (var refund in payment.Refunds.Where(r => InRange(r.CreatedAt, from, to)))
            {
                if (refund.PayPalRefundId is not null && matchedProviderIds.Contains(refund.PayPalRefundId))
                {
                    continue;
                }

                eshopOnly.Add(new ReconciliationTransactionView(
                    refund.PayPalRefundId,
                    null,
                    null,
                    refund.Status,
                    refund.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
                    refund.Amount,
                    refund.Currency,
                    $"ESHOP-{payment.OrderId}",
                    refund.IdempotencyKey,
                    payment.OrderId,
                    "EShopOnly",
                    "Refund"));
            }
        }

        var eShopRecordsInRange = payments.Any(p =>
            InRange(p.CreatedAt, from, to) ||
            InRange(p.UpdatedAt, from, to) ||
            p.Refunds.Any(r => InRange(r.CreatedAt, from, to)));

        var note = transactions.Count == 0 && eShopRecordsInRange
            ? "PayPal transaction reporting can lag live activity by up to three hours; an empty range shortly after payment is expected."
            : null;

        return new ReconciliationReport(
            from,
            to,
            paypalViews,
            eshopOnly,
            paypalViews.Count(v => v.MatchStatus == "Matched"),
            paypalViews.Count(v => v.MatchStatus == "PayPalOnly"),
            eshopOnly.Count,
            pagesRead,
            truncated,
            note);
    }

    public async Task<SavedCardView> SaveCardAsync(string buyerId, CardInput card, CancellationToken cancellationToken = default)
    {
        if (card is null)
        {
            throw new PaymentValidationException("Card details are required.");
        }

        var number = NormalizeCardNumber(card.Number);
        ValidateCard(number, card.Expiry, card.SecurityCode);

        var last4 = number[^4..];
        var claimKey = $"savecard:{buyerId}:{last4}:{card.Expiry}";

        var existing = await _db.SavedPaymentMethods
            .FirstOrDefaultAsync(s => s.BuyerId == buyerId && s.Last4 == last4 && s.Expiry == card.Expiry, cancellationToken);

        if (existing is not null)
        {
            return ToSavedCardView(existing);
        }

        if (!await TryClaimAsync(claimKey, cancellationToken))
        {
            existing = await _db.SavedPaymentMethods
                .FirstOrDefaultAsync(s => s.BuyerId == buyerId && s.Last4 == last4 && s.Expiry == card.Expiry, cancellationToken);

            if (existing is not null)
            {
                return ToSavedCardView(existing);
            }

            throw new PaymentConflictException("Saving this card is already in progress.");
        }

        try
        {
            PaymentTokenResponse response;
            try
            {
                response = await _paypal.Vault.CreatePaymentToken(
                    new CreatePaymentTokenRequest
                    {
                        PayPalRequestId = $"{claimKey}-{Guid.NewGuid():N}",
                        Body = new PaymentTokenRequest
                        {
                            Customer = new Customer { MerchantCustomerId = ToPayPalCustomerId(buyerId) },
                            PaymentSource = new PaymentTokenRequestPaymentSource
                            {
                                Card = new PaymentTokenRequestCard
                                {
                                    Name = card.Name,
                                    Number = number,
                                    Expiry = card.Expiry,
                                    SecurityCode = card.SecurityCode,
                                    BillingAddress = ToPayPalAddress(card.BillingAddress)
                                }
                            }
                        }
                    },
                    cancellationToken: cancellationToken);
            }
            catch (ApiException<CreatePaymentTokenError> ex)
            {
                ex.Error.TryGetErrorPaymentMethodTokens(out var error);

                // A transient provider failure or an already-vaulted instrument can be settled by
                // reading the customer's tokens before reporting a failure.
                var recovered = await TryRecoverSavedCardAsync(buyerId, last4, card.Expiry, cancellationToken);
                if (recovered is not null)
                {
                    return recovered;
                }

                throw TranslatePaymentMethod(ex.StatusCode, error, ex, "save card");
            }
            catch (SdkConnectionException ex)
            {
                var recovered = await TryRecoverSavedCardAsync(buyerId, last4, card.Expiry, cancellationToken);
                if (recovered is not null)
                {
                    return recovered;
                }

                _logger.LogError(ex, "Unknown outcome saving a card for {BuyerId}.", buyerId);
                throw new PaymentProviderException(
                    HttpStatusCode.BadGateway,
                    "PayPal did not confirm the saved card. Retry the request or list saved cards before retrying.",
                    ex);
            }

            if (string.IsNullOrWhiteSpace(response.Id))
            {
                throw new PaymentProviderException(HttpStatusCode.BadGateway, "PayPal did not return a payment token id.");
            }

            var saved = new SavedPaymentMethod(
                buyerId,
                response.Id,
                response.PaymentSource?.Card?.Brand?.Value,
                response.PaymentSource?.Card?.LastDigits ?? last4,
                response.PaymentSource?.Card?.Expiry ?? card.Expiry,
                response.PaymentSource?.Card?.Name ?? card.Name);

            _db.SavedPaymentMethods.Add(saved);
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Saved card {PaymentMethodId} for {BuyerId}.", saved.Id, buyerId);
            return ToSavedCardView(saved);
        }
        finally
        {
            await ReleaseClaimAsync(claimKey, CancellationToken.None);
        }
    }

    public async Task<IReadOnlyList<SavedCardView>> GetSavedCardsAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        var cards = await _db.SavedPaymentMethods
            .Where(s => s.BuyerId == buyerId)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(cancellationToken);

        return cards.Select(ToSavedCardView).ToList();
    }

    public async Task DeleteCardAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default)
    {
        var saved = await _db.SavedPaymentMethods
            .FirstOrDefaultAsync(s => s.Id == paymentMethodId && s.BuyerId == buyerId, cancellationToken);

        if (saved is null)
        {
            throw new PaymentNotFoundException($"Saved payment method {paymentMethodId} was not found.");
        }

        try
        {
            await _paypal.Vault.DeletePaymentToken(
                new DeletePaymentTokenRequest { Id = saved.PayPalPaymentTokenId },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<DeletePaymentTokenError> ex)
        {
            ex.Error.TryGetErrorPaymentMethodTokens(out var error);
            if (ex.StatusCode != HttpStatusCode.NotFound)
            {
                throw TranslatePaymentMethod(ex.StatusCode, error, ex, "delete saved card");
            }
        }
        catch (SdkTimeoutException ex)
        {
            await SettleDeleteCardAsync(saved, ex, cancellationToken);
        }
        catch (SdkConnectionException ex)
        {
            await SettleDeleteCardAsync(saved, ex, cancellationToken);
        }

        _db.SavedPaymentMethods.Remove(saved);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Deleted saved card {PaymentMethodId} for {BuyerId}.", paymentMethodId, buyerId);
    }

    private async Task SettleDeleteCardAsync(SavedPaymentMethod saved, Exception failure, CancellationToken cancellationToken)
    {
        try
        {
            await _paypal.Vault.GetPaymentToken(
                new GetPaymentTokenRequest { Id = saved.PayPalPaymentTokenId },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<GetPaymentTokenError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // The token is already gone at PayPal, so the delete can be treated as complete.
            return;
        }
        catch (Exception readBack)
        {
            _logger.LogWarning(readBack, "Could not read back vault token {TokenId} after a delete failure.", saved.PayPalPaymentTokenId);
        }

        _logger.LogError(failure, "Unknown outcome deleting vault token {TokenId}.", saved.PayPalPaymentTokenId);
        throw new PaymentProviderException(
            HttpStatusCode.BadGateway,
            "PayPal did not confirm the saved card deletion. Retry deletion before assuming the card is gone.",
            failure);
    }

    private async Task<CardRequest> BuildCardSourceAsync(string buyerId, PayOrderInput input, CancellationToken cancellationToken)
    {
        if (input.PaymentMethodId is { } paymentMethodId)
        {
            var saved = await _db.SavedPaymentMethods
                .FirstOrDefaultAsync(s => s.Id == paymentMethodId && s.BuyerId == buyerId, cancellationToken);

            if (saved is null)
            {
                throw new PaymentNotFoundException($"Saved payment method {paymentMethodId} was not found.");
            }

            return new CardRequest
            {
                VaultId = saved.PayPalPaymentTokenId,
                StoredCredential = new CardStoredCredential
                {
                    PaymentInitiator = PaymentInitiator.Customer,
                    PaymentType = StoredPaymentSourcePaymentType.OneTime,
                    Usage = StoredPaymentSourceUsageType.Subsequent
                }
            };
        }

        var card = input.Card!;
        var number = NormalizeCardNumber(card.Number);
        ValidateCard(number, card.Expiry, card.SecurityCode);

        return new CardRequest
        {
            Name = card.Name,
            Number = number,
            Expiry = card.Expiry,
            SecurityCode = card.SecurityCode,
            BillingAddress = ToPayPalAddress(card.BillingAddress)
        };
    }

    private async Task<PaymentView> CaptureAsync(OrderPayment payment, CancellationToken cancellationToken)
    {
        if (payment.AuthorizationId is null)
        {
            throw new PaymentConflictException($"Order {payment.OrderId} has no PayPal authorization to capture.");
        }

        var request = new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = payment.AuthorizationId,
            PayPalRequestId = $"eshop-capture-{payment.OrderId}-{RequestSuffix(payment)}",
            Prefer = "return=representation",
            Body = new CaptureRequest
            {
                Amount = ToPayPalMoney(payment.Amount),
                FinalCapture = true
            }
        };

        CapturedPayment captured;
        try
        {
            captured = await _paypal.Payments.CaptureAuthorizedPayment(request, cancellationToken: cancellationToken);
        }
        catch (ApiException<CaptureAuthorizedPaymentError> ex)
        {
            ex.Error.TryGetError(out var error);

            if (IsAlreadyCaptured(error))
            {
                var recovered = await TryRecoverCaptureAsync(payment, cancellationToken);
                if (recovered is not null)
                {
                    return recovered;
                }
            }

            if (IsExpiredAuthorization(error))
            {
                await RenewAuthorizationAsync(payment, cancellationToken);
                request = request with { AuthorizationId = payment.AuthorizationId! };
                captured = await _paypal.Payments.CaptureAuthorizedPayment(request, cancellationToken: cancellationToken);
            }
            else
            {
                throw Translate(ex.StatusCode, error, ex, "capture payment");
            }
        }
        catch (SdkTimeoutException ex)
        {
            var recovered = await TryRecoverCaptureAsync(payment, cancellationToken);
            if (recovered is not null)
            {
                return recovered;
            }

            _logger.LogError(ex, "Timed out capturing order {OrderId}.", payment.OrderId);
            throw new PaymentProviderException(
                HttpStatusCode.BadGateway,
                "PayPal did not confirm the capture in time. The order remains authorized; retry fulfilment or reconcile before refunding.",
                ex);
        }
        catch (SdkConnectionException ex)
        {
            var recovered = await TryRecoverCaptureAsync(payment, cancellationToken);
            if (recovered is not null)
            {
                return recovered;
            }

            _logger.LogError(ex, "Unknown outcome capturing order {OrderId}.", payment.OrderId);
            throw new PaymentProviderException(
                HttpStatusCode.BadGateway,
                "PayPal did not confirm the capture. The order remains authorized; retry fulfilment or reconcile before refunding.",
                ex);
        }

        if (string.IsNullOrWhiteSpace(captured.Id))
        {
            throw new PaymentProviderException(HttpStatusCode.BadGateway, "PayPal did not return a capture id.");
        }

        var amount = ParseMoney(captured.Amount) ?? payment.Amount;
        var gross = ParseMoney(captured.SellerReceivableBreakdown?.GrossAmount) ?? amount;
        var fee = ParseMoney(captured.SellerReceivableBreakdown?.PaypalFee);
        var net = ParseMoney(captured.SellerReceivableBreakdown?.NetAmount);

        payment.MarkCaptured(captured.Id, captured.Status?.Value, gross, fee, net);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Captured order {OrderId}: capture {CaptureId}, gross {Gross}, fee {Fee}, net {Net} {Currency}.",
            payment.OrderId, captured.Id, gross, fee, net, payment.Currency);

        return ToPaymentView(payment);
    }

    private async Task RenewAuthorizationAsync(OrderPayment payment, CancellationToken cancellationToken)
    {
        if (payment.AuthorizationId is null)
        {
            throw new PaymentConflictException($"Order {payment.OrderId} has no PayPal authorization to renew.");
        }

        try
        {
            var response = await _paypal.Payments.ReauthorizePayment(
                new ReauthorizePaymentRequest
                {
                    AuthorizationId = payment.AuthorizationId,
                    PayPalRequestId = $"eshop-reauthorize-{payment.OrderId}-{RequestSuffix(payment)}",
                    Body = new ReauthorizeRequest { Amount = ToPayPalMoney(payment.Amount) }
                },
                cancellationToken: cancellationToken);

            if (string.IsNullOrWhiteSpace(response.Id))
            {
                throw new PaymentProviderException(HttpStatusCode.BadGateway, "PayPal did not return a renewed authorization id.");
            }

            payment.MarkAuthorizationRenewed(response.Id, response.Status?.Value, ParseDate(response.ExpirationTime));
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Renewed authorization for order {OrderId}: {AuthorizationId} ({Status}).",
                payment.OrderId, response.Id, response.Status?.Value);
        }
        catch (ApiException<ReauthorizePaymentError> ex)
        {
            ex.Error.TryGetError(out var error);
            var issue = FirstIssue(error) ?? "provider rejected reauthorization";
            _logger.LogWarning(
                "PayPal reauthorization failed for order {OrderId}: {Issue} (debug_id {DebugId}).",
                payment.OrderId, issue, error?.DebugId);

            throw new PaymentConflictException(
                $"The PayPal authorization for order {payment.OrderId} expired and could not be renewed ({issue}). " +
                "The hold is no longer capturable; cancel the order and ask the shopper to pay again.");
        }
        catch (SdkConnectionException ex)
        {
            var authorization = await TryGetAuthorizationAsync(payment.AuthorizationId, cancellationToken);
            if (authorization?.Id is not null &&
                authorization.Status is not null &&
                (authorization.Status == AuthorizationStatus.Created || authorization.Status == AuthorizationStatus.Pending))
            {
                payment.MarkAuthorizationRenewed(authorization.Id, authorization.Status.Value, ParseDate(authorization.ExpirationTime));
                await _db.SaveChangesAsync(cancellationToken);
                return;
            }

            if (authorization?.Status is not null &&
                (authorization.Status == AuthorizationStatus.Captured || authorization.Status == AuthorizationStatus.PartiallyCaptured))
            {
                throw new PaymentConflictException($"Order {payment.OrderId} has already been captured.");
            }

            _logger.LogError(ex, "Unknown outcome renewing authorization for order {OrderId}.", payment.OrderId);
            throw new PaymentProviderException(
                HttpStatusCode.BadGateway,
                "PayPal did not confirm the renewed authorization. Retry fulfilment or reconcile before refunding.",
                ex);
        }
    }

    private async Task<PaymentView?> TryRecoverAuthorizationAsync(OrderPayment payment, string? paypalOrderId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(paypalOrderId))
        {
            return null;
        }

        try
        {
            var order = await _paypal.Orders.GetOrder(
                new GetOrderRequest { Id = paypalOrderId },
                cancellationToken: cancellationToken);

            var authorization = order.PurchaseUnits?
                .SelectMany(unit => unit.Payments?.Authorizations ?? [])
                .FirstOrDefault();

            if (authorization?.Id is null)
            {
                return null;
            }

            payment.MarkAuthorized(paypalOrderId, authorization.Id, authorization.Status?.Value, ParseDate(authorization.ExpirationTime));
            await _db.SaveChangesAsync(cancellationToken);
            return ToPaymentView(payment);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read back PayPal order {PayPalOrderId} after an authorization failure.", paypalOrderId);
            return null;
        }
    }

    private async Task<PaymentView?> TryRecoverCaptureAsync(OrderPayment payment, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payment.PayPalOrderId))
        {
            return null;
        }

        try
        {
            var order = await _paypal.Orders.GetOrder(
                new GetOrderRequest { Id = payment.PayPalOrderId },
                cancellationToken: cancellationToken);

            var capture = order.PurchaseUnits?
                .SelectMany(unit => unit.Payments?.Captures ?? [])
                .FirstOrDefault();

            if (capture?.Id is null)
            {
                return null;
            }

            var amount = ParseMoney(capture.Amount) ?? payment.Amount;
            var gross = ParseMoney(capture.SellerReceivableBreakdown?.GrossAmount) ?? amount;
            var fee = ParseMoney(capture.SellerReceivableBreakdown?.PaypalFee);
            var net = ParseMoney(capture.SellerReceivableBreakdown?.NetAmount);

            payment.MarkCaptured(capture.Id, capture.Status?.Value, gross, fee, net);
            await _db.SaveChangesAsync(cancellationToken);
            return ToPaymentView(payment);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read back capture for PayPal order {PayPalOrderId}.", payment.PayPalOrderId);
            return null;
        }
    }

    private async Task<PaymentAuthorization?> TryGetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        try
        {
            return await _paypal.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId },
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read back authorization {AuthorizationId}.", authorizationId);
            return null;
        }
    }

    private async Task<SavedCardView?> TryRecoverSavedCardAsync(string buyerId, string last4, string expiry, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _paypal.Vault.ListCustomerPaymentTokens(
                new ListCustomerPaymentTokensRequest
                {
                    CustomerId = ToPayPalCustomerId(buyerId),
                    PageSize = 5,
                    Page = 1,
                    TotalRequired = true
                },
                cancellationToken: cancellationToken);

            var token = response.PaymentTokens?
                .FirstOrDefault(t => t.PaymentSource?.Card?.LastDigits == last4 && t.PaymentSource?.Card?.Expiry == expiry);

            if (token?.Id is null)
            {
                return null;
            }

            var saved = new SavedPaymentMethod(
                buyerId,
                token.Id,
                token.PaymentSource?.Card?.Brand?.Value,
                token.PaymentSource?.Card?.LastDigits ?? last4,
                token.PaymentSource?.Card?.Expiry ?? expiry,
                token.PaymentSource?.Card?.Name);

            _db.SavedPaymentMethods.Add(saved);
            await _db.SaveChangesAsync(cancellationToken);
            return ToSavedCardView(saved);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not recover saved card for {BuyerId} after a connection failure.", buyerId);
            return null;
        }
    }

    private async Task<OrderPayment> LoadPaymentByOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var payment = await _db.OrderPayments
            .Include(p => p.Refunds)
            .FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);

        if (payment is null)
        {
            throw new PaymentNotFoundException($"Order {orderId} was not found.");
        }

        return payment;
    }

    private async Task<bool> TryClaimAsync(string key, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new PaymentOperationClaim
            {
                Key = key,
                Status = "InProgress",
                CreatedAt = _clock.GetUtcNow()
            };

            _db.PaymentOperationClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;

                var existing = await _db.PaymentOperationClaims
                    .FirstOrDefaultAsync(c => c.Key == key, cancellationToken);

                if (existing is not null && existing.CreatedAt < _clock.GetUtcNow() - ClaimLease)
                {
                    _db.PaymentOperationClaims.Remove(existing);
                    await _db.SaveChangesAsync(cancellationToken);
                    continue;
                }

                return false;
            }
        }

        return false;
    }

    private async Task ReleaseClaimAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            var claim = await _db.PaymentOperationClaims
                .FirstOrDefaultAsync(c => c.Key == key, cancellationToken);

            if (claim is not null)
            {
                _db.PaymentOperationClaims.Remove(claim);
                await _db.SaveChangesAsync(cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release payment claim {ClaimKey}.", key);
        }
    }

    private static bool IsDuplicateKey(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is DbUpdateException)
            {
                continue;
            }

            var message = current.Message;
            if (message.Contains("same key", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("already been added", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("PRIMARY KEY", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static (int? OrderId, string? Entity) MatchTransaction(TransactionInformation transaction, IReadOnlyList<OrderPayment> payments)
    {
        foreach (var payment in payments)
        {
            if (transaction.TransactionId is not null)
            {
                if (string.Equals(transaction.TransactionId, payment.CaptureId, StringComparison.Ordinal))
                {
                    return (payment.OrderId, "Capture");
                }

                if (string.Equals(transaction.TransactionId, payment.AuthorizationId, StringComparison.Ordinal))
                {
                    return (payment.OrderId, "Authorization");
                }

                if (payment.Refunds.Any(r => string.Equals(r.PayPalRefundId, transaction.TransactionId, StringComparison.Ordinal)))
                {
                    return (payment.OrderId, "Refund");
                }
            }

            var invoiceId = $"ESHOP-{payment.OrderId}";
            if (string.Equals(transaction.InvoiceId, invoiceId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(transaction.CustomField, payment.OrderId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                return (payment.OrderId, "Order");
            }
        }

        return (null, null);
    }

    private static bool InRange(DateTimeOffset value, DateTimeOffset from, DateTimeOffset to) =>
        value >= from && value <= to;

    private static bool IsPayerActionRequired(PayPalError? error) =>
        ContainsIssue(error, "PAYER_ACTION") || ContainsIssue(error, "3DS") || ContainsIssue(error, "SCA");

    private static bool IsExpiredAuthorization(PayPalError? error) =>
        ContainsIssue(error, "EXPIRED") || ContainsIssue(error, "VOIDED") || ContainsIssue(error, "HONOR");

    private static bool IsAlreadyCaptured(PayPalError? error) =>
        ContainsIssue(error, "ALREADY_CAPTURED") || ContainsIssue(error, "CAPTURED");

    private static bool IsAlreadyVoided(PayPalError? error) =>
        ContainsIssue(error, "ALREADY_VOIDED") || ContainsIssue(error, "VOIDED");

    private static bool ContainsIssue(PayPalError? error, string fragment) =>
        error?.Details?.Any(d => d.Issue.Contains(fragment, StringComparison.OrdinalIgnoreCase)) == true;

    private static string? FirstIssue(PayPalError? error) =>
        error?.Details?.FirstOrDefault()?.Issue;

    private static string? FirstIssue(ErrorPaymentMethodTokens? error) =>
        error?.Details?.FirstOrDefault()?.Issue;

    private PaymentException Translate(HttpStatusCode status, PayPalError? error, Exception inner, string operation)
    {
        var issue = FirstIssue(error);
        _logger.LogWarning(
            "PayPal {Operation} failed with {Status} {Name} ({Issue}), debug_id {DebugId}.",
            operation, (int)status, error?.Name, issue, error?.DebugId);

        var mapped = status switch
        {
            HttpStatusCode.BadRequest => HttpStatusCode.BadRequest,
            HttpStatusCode.NotFound => HttpStatusCode.NotFound,
            HttpStatusCode.Conflict => HttpStatusCode.Conflict,
            HttpStatusCode.UnprocessableEntity => HttpStatusCode.UnprocessableEntity,
            HttpStatusCode.Unauthorized => HttpStatusCode.BadGateway,
            HttpStatusCode.Forbidden => HttpStatusCode.BadGateway,
            _ => HttpStatusCode.BadGateway
        };

        var message = $"{operation} failed: {error?.Name ?? "PayPal error"} ({issue ?? status.ToString()}).";
        return new PaymentProviderException(mapped, message, inner);
    }

    private PaymentException TranslatePaymentMethod(HttpStatusCode status, ErrorPaymentMethodTokens? error, Exception inner, string operation)
    {
        var issue = FirstIssue(error);
        _logger.LogWarning(
            "PayPal {Operation} failed with {Status} {Name} ({Issue}), debug_id {DebugId}.",
            operation, (int)status, error?.Name, issue, error?.DebugId);

        var mapped = status switch
        {
            HttpStatusCode.BadRequest => HttpStatusCode.BadRequest,
            HttpStatusCode.NotFound => HttpStatusCode.NotFound,
            HttpStatusCode.Conflict => HttpStatusCode.Conflict,
            HttpStatusCode.UnprocessableEntity => HttpStatusCode.UnprocessableEntity,
            HttpStatusCode.Unauthorized => HttpStatusCode.BadGateway,
            HttpStatusCode.Forbidden => HttpStatusCode.BadGateway,
            _ => HttpStatusCode.BadGateway
        };

        var message = $"{operation} failed: {error?.Name ?? "PayPal error"} ({issue ?? status.ToString()}).";
        return new PaymentProviderException(mapped, message, inner);
    }

    private static EshopAddress ToEshopAddress(ShippingAddressInput? input) =>
        new(
            string.IsNullOrWhiteSpace(input?.Street) ? "N/A" : input.Street,
            string.IsNullOrWhiteSpace(input?.City) ? "N/A" : input.City,
            string.IsNullOrWhiteSpace(input?.State) ? "N/A" : input.State,
            string.IsNullOrWhiteSpace(input?.Country) ? "USA" : input.Country,
            string.IsNullOrWhiteSpace(input?.ZipCode) ? "00000" : input.ZipCode);

    private static PayPalServerSdk.Models.Address? ToPayPalAddress(AddressInput? input)
    {
        if (input is null)
        {
            return null;
        }

        return new PayPalServerSdk.Models.Address
        {
            AddressLine1 = input.AddressLine1,
            AddressLine2 = input.AddressLine2,
            AdminArea1 = input.AdminArea1,
            AdminArea2 = input.AdminArea2,
            PostalCode = input.PostalCode,
            CountryCode = string.IsNullOrWhiteSpace(input.CountryCode) ? "US" : input.CountryCode.ToUpperInvariant()
        };
    }

    private static string NormalizeCardNumber(string number) =>
        new string((number ?? string.Empty).Where(char.IsDigit).ToArray());

    private static void ValidateCard(string number, string expiry, string securityCode)
    {
        if (number.Length is < 13 or > 19)
        {
            throw new PaymentValidationException("The card number must contain 13 to 19 digits.");
        }

        if (!DateTime.TryParseExact(expiry, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            throw new PaymentValidationException("The card expiry must be in YYYY-MM format.");
        }

        if (securityCode is null || securityCode.Length is < 3 or > 4 || !securityCode.All(char.IsDigit))
        {
            throw new PaymentValidationException("The card security code must contain 3 or 4 digits.");
        }
    }

    private static string FormatAmount(decimal amount) =>
        amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static string ToPayPalDate(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string RequestSuffix(OrderPayment payment) =>
        payment.CreatedAt.UtcDateTime.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);

    private static string RefundRequestId(OrderPayment payment, string idempotencyKey)
    {
        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey)))
            .ToLowerInvariant()[..32];
        return $"refund-{payment.OrderId}-{RequestSuffix(payment)}-{keyHash}";
    }

    private PayPalMoney ToPayPalMoney(decimal amount) =>
        new() { CurrencyCode = _options.Currency, Value = FormatAmount(amount) };

    private static decimal? ParseMoney(PayPalMoney? money)
    {
        if (money is null)
        {
            return null;
        }

        return decimal.TryParse(money.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static decimal ParseSearchAmount(MoneyTransactionSearch? money)
    {
        if (money is null)
        {
            return 0m;
        }

        return decimal.TryParse(money.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0m;
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static string ToPayPalCustomerId(string buyerId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buyerId))).ToLowerInvariant()[..32];

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static PaymentView ToPaymentView(OrderPayment payment) =>
        new(
            payment.OrderId,
            payment.Status.ToString(),
            payment.Amount,
            payment.Currency,
            payment.PayPalOrderId,
            payment.AuthorizationId,
            payment.AuthorizationStatus,
            payment.AuthorizationExpiresAt,
            payment.CaptureId,
            payment.CaptureStatus,
            payment.CapturedAmount,
            payment.PayPalFee,
            payment.NetAmount,
            payment.RefundedAmount,
            payment.Refunds
                .OrderBy(r => r.CreatedAt)
                .Select(ToRefundView)
                .ToList());

    private static RefundView ToRefundView(PaymentRefund refund) =>
        new(
            refund.RefundId,
            refund.PayPalRefundId,
            refund.Amount,
            refund.Currency,
            refund.Status,
            refund.CreatedAt);

    private static SavedCardView ToSavedCardView(SavedPaymentMethod saved) =>
        new(
            saved.Id,
            saved.Brand ?? "CARD",
            saved.Last4 ?? string.Empty,
            saved.Expiry ?? string.Empty,
            saved.CardholderName,
            saved.CreatedAt);
}
