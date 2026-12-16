using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
using AppPaymentMethod = Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate.PaymentMethod;
using AppAddress = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;
using AppOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using PayPalAddress = PayPalServerSdk.Models.Address;
using PayPalPaymentAuthorization = PayPalServerSdk.Models.PaymentAuthorization;

namespace Microsoft.eShopWeb.PublicApi.Services;

public class PayPalPaymentService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> OrderLocks = new();
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private const int ReconciliationPageSize = 500;
    private const int MaxPagesPerChunk = 200;

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly CatalogContext _db;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<PayPalPaymentService> _logger;
    private readonly TimeProvider _timeProvider;

    public PayPalPaymentService(
        PayPalServerSdkClient client,
        IOptions<PayPalSettings> settings,
        CatalogContext db,
        IHttpContextAccessor httpContextAccessor,
        ILogger<PayPalPaymentService> logger,
        TimeProvider timeProvider)
    {
        _client = client;
        _settings = settings.Value;
        _db = db;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    private string Currency => (_settings.Currency ?? string.Empty).Trim().ToUpperInvariant();

    public string CurrencyCode => Currency;

    public async Task<OrderView> CreateOrderAsync(CreateOrderCommand command, CancellationToken cancellationToken)
    {
        var callerId = GetCallerId();
        if (command.Items is null || command.Items.Count == 0)
        {
            throw new PaymentOperationException(400, "At least one order item is required.");
        }

        if (command.Items.Any(i => i.Quantity <= 0))
        {
            throw new PaymentOperationException(400, "Every item quantity must be greater than zero.");
        }

        foreach (var line in command.Items)
        {
            if (line.CatalogItemId <= 0 && line.ProductId > 0)
            {
                line.CatalogItemId = line.ProductId;
            }
        }

        var requestedIds = command.Items.Select(i => i.CatalogItemId).Distinct().ToList();
        if (requestedIds.Any(id => id <= 0))
        {
            throw new PaymentOperationException(400, "Catalog item ids must be positive integers.");
        }

        var catalogItems = await _db.CatalogItems
            .AsNoTracking()
            .Where(item => requestedIds.Contains(item.Id))
            .ToListAsync(cancellationToken);
        var catalogById = catalogItems.ToDictionary(item => item.Id);

        var orderItems = new List<OrderItem>();
        foreach (var line in command.Items)
        {
            if (!catalogById.TryGetValue(line.CatalogItemId, out var catalogItem))
            {
                throw new PaymentOperationException(400, $"Catalog item {line.CatalogItemId} was not found.");
            }

            var pictureUri = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "eCatalog-item-default.png"
                : catalogItem.PictureUri;
            var orderedItem = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, pictureUri);
            orderItems.Add(new OrderItem(orderedItem, catalogItem.Price, line.Quantity));
        }

        var order = new AppOrder(callerId, BuildAppAddress(command.ShippingAddress), orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);

        order.SetPaymentReferences(
            $"ESHOP-{order.Id}-{Guid.NewGuid():N}",
            $"ESHOP-ORDER-{order.Id}-{Guid.NewGuid():N}");
        await _db.SaveChangesAsync(cancellationToken);

        return new OrderView(order, Array.Empty<RefundRecord>());
    }

    public async Task<OrderView> PayOrderAsync(int orderId, PayOrderCommand command, CancellationToken cancellationToken)
    {
        var callerId = GetCallerId();
        using var orderLock = await AcquireOrderLockAsync(orderId, cancellationToken);

        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || !string.Equals(order.BuyerId, callerId, StringComparison.Ordinal))
        {
            throw new PaymentOperationException(404, "Order not found.");
        }

        if (order.Status == OrderStatuses.Cancelled)
        {
            throw new PaymentOperationException(409, "Order is cancelled and cannot be paid.");
        }

        if (IsPaymentAlreadyAuthorizedOrBeyond(order))
        {
            return new OrderView(order, await LoadRefundsAsync(orderId, cancellationToken));
        }

        var paymentMethodId = command.PaymentMethodId ?? command.SavedPaymentMethodId ?? command.SavedCardId;
        var cardInput = command.ResolveCard();
        if (paymentMethodId.HasValue && cardInput is not null)
        {
            throw new PaymentOperationException(400, "Provide either paymentMethodId or card details, not both.");
        }

        if (!paymentMethodId.HasValue && cardInput is null)
        {
            throw new PaymentOperationException(400, "Provide either paymentMethodId or card details.");
        }

        AppPaymentMethod? savedCard = null;
        CardRequest cardRequest;
        string paymentMethodType;
        if (paymentMethodId.HasValue)
        {
            savedCard = await _db.PaymentMethods.FirstOrDefaultAsync(
                p => p.Id == paymentMethodId.Value && p.OwnerId == callerId,
                cancellationToken);
            if (savedCard is null || string.IsNullOrWhiteSpace(savedCard.CardId))
            {
                throw new PaymentOperationException(404, "Saved payment method not found.");
            }

            cardRequest = new CardRequest
            {
                VaultId = savedCard.CardId,
                StoredCredential = new CardStoredCredential
                {
                    PaymentInitiator = PaymentInitiator.Customer,
                    PaymentType = StoredPaymentSourcePaymentType.OneTime,
                    Usage = StoredPaymentSourceUsageType.Subsequent
                }
            };
            paymentMethodType = "saved_card";
        }
        else
        {
            cardRequest = BuildCardRequest(cardInput!);
            paymentMethodType = "card";
        }

        var orderTotal = order.Total();
        if (orderTotal <= 0)
        {
            throw new PaymentOperationException(400, "Order total must be greater than zero.");
        }

        var claimKey = $"pay:{orderId}";
        if (!await TryClaimAsync(claimKey, cancellationToken))
        {
            var current = await LoadOrderAsync(orderId, cancellationToken);
            if (current is not null && IsPaymentAlreadyAuthorizedOrBeyond(current))
            {
                return new OrderView(current, await LoadRefundsAsync(orderId, cancellationToken));
            }

            throw new PaymentOperationException(409, "Payment for this order is already in progress.");
        }

        try
        {
            if (string.IsNullOrWhiteSpace(order.PaymentInvoiceId) || string.IsNullOrWhiteSpace(order.PaymentCustomId))
            {
                order.SetPaymentReferences(
                    $"ESHOP-{orderId}-{Guid.NewGuid():N}",
                    $"ESHOP-ORDER-{orderId}-{Guid.NewGuid():N}");
                await _db.SaveChangesAsync(cancellationToken);
            }

            var formattedTotal = FormatAmount(orderTotal);
            var payPalOrder = await CallPayPalAsync(
                ct => _client.Orders.CreateOrder(
                    new CreateOrderRequest
                    {
                        PayPalRequestId = MakeRequestId("create", orderId, order.PaymentInvoiceId),
                        Prefer = "return=representation",
                        Body = new OrderRequest
                        {
                            Intent = CheckoutPaymentIntent.Authorize,
                            PurchaseUnits = new List<PurchaseUnitRequest>
                            {
                                new PurchaseUnitRequest
                                {
                                    ReferenceId = "default",
                                    InvoiceId = order.PaymentInvoiceId,
                                    CustomId = order.PaymentCustomId,
                                    Description = $"eShop order {orderId}",
                                    Amount = new AmountWithBreakdown
                                    {
                                        CurrencyCode = Currency,
                                        Value = formattedTotal
                                    }
                                }
                            }
                        }
                    },
                    cancellationToken: ct),
                "CreateOrder",
                cancellationToken);

            var payPalOrderId = payPalOrder.Id;
            if (string.IsNullOrWhiteSpace(payPalOrderId))
            {
                throw new PaymentOperationException(502, "PayPal did not return an order id.");
            }

            order.SetPayPalOrderId(payPalOrderId);
            await _db.SaveChangesAsync(cancellationToken);

            var authorizeResponse = await CallPayPalAsync(
                ct => _client.Orders.AuthorizeOrder(
                    new AuthorizeOrderRequest
                    {
                        Id = payPalOrderId,
                        PayPalRequestId = MakeRequestId("authorize", orderId, order.PaymentInvoiceId),
                        Prefer = "return=representation",
                        Body = new OrderAuthorizeRequest
                        {
                            PaymentSource = new OrderAuthorizeRequestPaymentSource
                            {
                                Card = cardRequest
                            }
                        }
                    },
                    cancellationToken: ct),
                "AuthorizeOrder",
                cancellationToken);

            if (authorizeResponse.Status == OrderStatus.PayerActionRequired)
            {
                throw new PaymentOperationException(
                    422,
                    "PayPal requires payer action or browser approval to complete this card payment; browser approval is not supported by this API.",
                    "PAYER_ACTION_REQUIRED");
            }

            var authorization = FindAuthorization(authorizeResponse);
            if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
            {
                var responseStatus = authorizeResponse.Status?.Value;
                throw new PaymentOperationException(
                    422,
                    $"PayPal did not return an authorization for the order{(string.IsNullOrWhiteSpace(responseStatus) ? "." : $" (status {responseStatus}).")}",
                    responseStatus ?? "AUTHORIZATION_MISSING");
            }

            var authorizationStatus = authorization.Status?.Value;
            if (authorizationStatus is "DENIED" or "VOIDED")
            {
                throw new PaymentOperationException(
                    422,
                    $"PayPal authorization was {authorizationStatus}.",
                    authorizationStatus);
            }

            var now = _timeProvider.GetUtcNow();
            order.SetPaymentAuthorized(
                authorization.Id!,
                authorizationStatus,
                ParseDateTimeOffset(authorization.ExpirationTime),
                now,
                savedCard?.Id,
                paymentMethodType);

            MarkClaimCompleted(claimKey);
            await _db.SaveChangesAsync(cancellationToken);
            return new OrderView(order, Array.Empty<RefundRecord>());
        }
        catch (Exception ex)
        {
            await ReleaseClaimAsync(claimKey, cancellationToken);
            if (ex is PaymentOperationException)
            {
                throw;
            }

            throw Translate(ex, "PayOrder");
        }
    }

    public async Task<OrderView> FulfilOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var orderLock = await AcquireOrderLockAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "Order not found.");
        }

        if (order.Status == OrderStatuses.Cancelled)
        {
            throw new PaymentOperationException(409, "Cancelled orders cannot be fulfilled.");
        }

        if (order.Status == OrderStatuses.Fulfilled && !string.IsNullOrWhiteSpace(order.CaptureId))
        {
            return new OrderView(order, await LoadRefundsAsync(orderId, cancellationToken));
        }

        if (string.IsNullOrWhiteSpace(order.AuthorizationId))
        {
            throw new PaymentOperationException(409, "Order has not been authorized. Pay for the order before fulfilling it.");
        }

        var claimKey = $"fulfil:{orderId}";
        if (!await TryClaimAsync(claimKey, cancellationToken))
        {
            var current = await LoadOrderAsync(orderId, cancellationToken);
            if (current is not null && current.Status == OrderStatuses.Fulfilled && !string.IsNullOrWhiteSpace(current.CaptureId))
            {
                return new OrderView(current, await LoadRefundsAsync(orderId, cancellationToken));
            }

            throw new PaymentOperationException(409, "Fulfilment for this order is already in progress.");
        }

        try
        {
            var orderTotal = order.Total();
            var formattedTotal = FormatAmount(orderTotal);
            var now = _timeProvider.GetUtcNow();
            var reauthorized = false;
            var authorizationId = order.AuthorizationId!;

            if (IsAuthorizationStale(order, now))
            {
                try
                {
                    await ReauthorizeOrderAsync(order, orderId, formattedTotal, cancellationToken);
                }
                catch (Exception rex) when (IsProviderRejection(rex))
                {
                    throw BuildCannotRenewException(orderId, rex);
                }

                authorizationId = order.AuthorizationId!;
                reauthorized = true;
                await _db.SaveChangesAsync(cancellationToken);
            }

            CapturedPayment captured;
            try
            {
                captured = await CaptureAuthorizedAsync(authorizationId, orderId, formattedTotal, cancellationToken);
            }
            catch (Exception cex) when (!reauthorized && IsStaleAuthorizationError(cex))
            {
                try
                {
                    await ReauthorizeOrderAsync(order, orderId, formattedTotal, cancellationToken);
                }
                catch (Exception rex) when (IsProviderRejection(rex))
                {
                    throw BuildCannotRenewException(orderId, rex);
                }

                authorizationId = order.AuthorizationId!;
                await _db.SaveChangesAsync(cancellationToken);
                captured = await CaptureAuthorizedAsync(authorizationId, orderId, formattedTotal, cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(captured.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return a capture id.");
            }

            var captureStatus = captured.Status?.Value;
            if (captureStatus is "FAILED" or "DECLINED")
            {
                throw new PaymentOperationException(422, $"PayPal capture was {captureStatus}.", captureStatus);
            }

            var capturedAmount = ParseAmount(captured.Amount?.Value, orderTotal);
            var payPalFee = ParseNullableAmount(captured.SellerReceivableBreakdown?.PaypalFee?.Value);
            var netAmount = ParseNullableAmount(captured.SellerReceivableBreakdown?.NetAmount?.Value);
            if (!netAmount.HasValue && payPalFee.HasValue)
            {
                netAmount = capturedAmount - payPalFee.Value;
            }

            order.SetPaymentCaptured(
                captured.Id!,
                captureStatus,
                capturedAmount,
                captured.Amount?.CurrencyCode ?? Currency,
                payPalFee,
                netAmount,
                _timeProvider.GetUtcNow());

            MarkClaimCompleted(claimKey);
            await _db.SaveChangesAsync(cancellationToken);
            return new OrderView(order, await LoadRefundsAsync(orderId, cancellationToken));
        }
        catch (Exception ex)
        {
            await ReleaseClaimAsync(claimKey, cancellationToken);
            if (ex is PaymentOperationException)
            {
                throw;
            }

            throw Translate(ex, "FulfilOrder");
        }
    }

    public async Task<OrderView> CancelOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        using var orderLock = await AcquireOrderLockAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "Order not found.");
        }

        if (order.Status == OrderStatuses.Fulfilled || !string.IsNullOrWhiteSpace(order.CaptureId))
        {
            throw new PaymentOperationException(409, "Fulfilled orders cannot be cancelled; use the refunds endpoint instead.");
        }

        if (order.Status == OrderStatuses.Cancelled)
        {
            return new OrderView(order, await LoadRefundsAsync(orderId, cancellationToken));
        }

        var claimKey = $"cancel:{orderId}";
        if (!await TryClaimAsync(claimKey, cancellationToken))
        {
            var current = await LoadOrderAsync(orderId, cancellationToken);
            if (current is not null && current.Status == OrderStatuses.Cancelled)
            {
                return new OrderView(current, await LoadRefundsAsync(orderId, cancellationToken));
            }

            throw new PaymentOperationException(409, "Cancellation for this order is already in progress.");
        }

        try
        {
            var now = _timeProvider.GetUtcNow();
            if (!string.IsNullOrWhiteSpace(order.AuthorizationId) && order.PaymentStatus == OrderStatuses.Authorized)
            {
                var authorizationId = order.AuthorizationId!;
                var voidResponse = await CallPayPalAsync(
                    ct => _client.Payments.VoidPayment(
                        new VoidPaymentRequest
                        {
                            AuthorizationId = authorizationId,
                            PayPalRequestId = MakeRequestId("void", orderId, authorizationId),
                            Prefer = "return=representation"
                        },
                        cancellationToken: ct),
                    "VoidPayment",
                    cancellationToken);
                order.SetPaymentVoided(voidResponse.Status?.Value ?? "VOIDED", now);
            }
            else
            {
                order.MarkCancelled(now);
            }

            MarkClaimCompleted(claimKey);
            await _db.SaveChangesAsync(cancellationToken);
            return new OrderView(order, await LoadRefundsAsync(orderId, cancellationToken));
        }
        catch (Exception ex)
        {
            await ReleaseClaimAsync(claimKey, cancellationToken);
            if (ex is PaymentOperationException)
            {
                throw;
            }

            throw Translate(ex, "CancelOrder");
        }
    }

    public async Task<RefundRecord> RefundOrderAsync(int orderId, RefundOrderCommand command, CancellationToken cancellationToken)
    {
        var key = command.IdempotencyKey?.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new PaymentOperationException(400, "idempotencyKey is required for refunds.");
        }

        if (key.Length > 200)
        {
            throw new PaymentOperationException(400, "idempotencyKey must be 200 characters or fewer.");
        }

        using var orderLock = await AcquireOrderLockAsync(orderId, cancellationToken);
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            throw new PaymentOperationException(404, "Order not found.");
        }

        if (string.IsNullOrWhiteSpace(order.CaptureId) || order.Status != OrderStatuses.Fulfilled)
        {
            throw new PaymentOperationException(409, "Only fulfilled orders with a captured payment can be refunded.");
        }

        var existing = await _db.RefundRecords
            .FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == key, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var refunds = await LoadRefundsAsync(orderId, cancellationToken);
        var refunded = refunds.Sum(r => r.Amount);
        var captured = order.CapturedAmount ?? order.Total();
        var remaining = decimal.Round(captured - refunded, 2, MidpointRounding.AwayFromZero);
        if (remaining <= 0)
        {
            throw new PaymentOperationException(409, "Order has already been fully refunded.");
        }

        var amount = command.Amount.HasValue
            ? decimal.Round(command.Amount.Value, 2, MidpointRounding.AwayFromZero)
            : remaining;
        if (amount <= 0)
        {
            throw new PaymentOperationException(400, "Refund amount must be greater than zero.");
        }

        if (amount > remaining)
        {
            throw new PaymentOperationException(
                400,
                $"Refund amount {FormatAmount(amount)} exceeds the remaining refundable amount {FormatAmount(remaining)}.");
        }

        var keyHash = Sha256Hex(key);
        var claimKey = $"refund:{orderId}:{keyHash}";
        if (!await TryClaimAsync(claimKey, cancellationToken))
        {
            var concurrent = await _db.RefundRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == key, cancellationToken);
            if (concurrent is not null)
            {
                return concurrent;
            }

            throw new PaymentOperationException(409, "A refund with this idempotency key is already in progress.");
        }

        try
        {
            var captureId = order.CaptureId!;
            var refundCurrency = order.CaptureCurrency ?? Currency;
            var refundResponse = await CallPayPalAsync(
                ct => _client.Payments.RefundCapturedPayment(
                    new RefundCapturedPaymentRequest
                    {
                        CaptureId = captureId,
                        PayPalRequestId = MakeRequestId("refund", orderId, $"{captureId}-{keyHash.Substring(0, 32)}"),
                        Prefer = "return=representation",
                        Body = new RefundRequest
                        {
                            Amount = new Money
                            {
                                CurrencyCode = refundCurrency,
                                Value = FormatAmount(amount)
                            },
                            CustomId = order.PaymentCustomId ?? OrderCustomId(orderId),
                            InvoiceId = order.PaymentInvoiceId ?? OrderInvoiceId(orderId),
                            NoteToPayer = string.IsNullOrWhiteSpace(command.Note) ? null : command.Note
                        }
                    },
                    cancellationToken: ct),
                "RefundCapturedPayment",
                cancellationToken);

            if (string.IsNullOrWhiteSpace(refundResponse.Id))
            {
                throw new PaymentOperationException(502, "PayPal did not return a refund id.");
            }

            var refundStatus = refundResponse.Status?.Value ?? "PENDING";
            if (refundStatus is "FAILED" or "CANCELLED")
            {
                throw new PaymentOperationException(422, $"PayPal refund was {refundStatus}.", refundStatus);
            }

            var fee = ParseNullableAmount(refundResponse.SellerPayableBreakdown?.PaypalFee?.Value);
            var net = ParseNullableAmount(refundResponse.SellerPayableBreakdown?.NetAmount?.Value);
            var record = new RefundRecord(
                orderId,
                key,
                refundResponse.Id!,
                amount,
                refundResponse.Amount?.CurrencyCode ?? refundCurrency,
                refundStatus,
                fee,
                net,
                command.Note);

            _db.RefundRecords.Add(record);
            var remainingAfter = decimal.Round(remaining - amount, 2, MidpointRounding.AwayFromZero);
            order.ApplyRefund(amount, remainingAfter, _timeProvider.GetUtcNow());
            MarkClaimCompleted(claimKey);
            await _db.SaveChangesAsync(cancellationToken);
            return record;
        }
        catch (Exception ex)
        {
            await ReleaseClaimAsync(claimKey, cancellationToken);
            if (ex is PaymentOperationException)
            {
                throw;
            }

            throw Translate(ex, "RefundOrder");
        }
    }

    public async Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(CancellationToken cancellationToken)
    {
        var callerId = GetCallerId();
        var orders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
            .Where(o => o.BuyerId == callerId)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken);

        var orderIds = orders.Select(o => o.Id).ToList();
        var refunds = orderIds.Count == 0
            ? new List<RefundRecord>()
            : await _db.RefundRecords
                .AsNoTracking()
                .Where(r => orderIds.Contains(r.OrderId))
                .ToListAsync(cancellationToken);

        return orders
            .Select(o => new OrderView(o, refunds.Where(r => r.OrderId == o.Id).OrderBy(r => r.Id).ToList()))
            .ToList();
    }

    public async Task<AppPaymentMethod> SaveCardAsync(CreateSavedCardCommand command, CancellationToken cancellationToken)
    {
        var callerId = GetCallerId();
        var card = command.ResolveCard();
        var number = NormalizeDigits(card.ResolvedNumber);
        if (number.Length < 13 || number.Length > 19)
        {
            throw new PaymentOperationException(400, "Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        if (expiry is null)
        {
            throw new PaymentOperationException(400, "Card expiry must be a future date in YYYY-MM format (or MM/YY).");
        }

        var cvv = NormalizeDigits(card.ResolvedCvv);
        if (cvv.Length < 3 || cvv.Length > 4)
        {
            throw new PaymentOperationException(400, "Card security code must be 3 or 4 digits.");
        }

        var name = string.IsNullOrWhiteSpace(card.ResolvedName) ? "Cardholder" : card.ResolvedName!.Trim();
        var requestId = $"eshop-vault-{Guid.NewGuid():N}";

        var response = await CallPayPalAsync(
            ct => _client.Vault.CreatePaymentToken(
                new CreatePaymentTokenRequest
                {
                    PayPalRequestId = requestId,
                    Body = new PaymentTokenRequest
                    {

                        PaymentSource = new PaymentTokenRequestPaymentSource
                        {
                            Card = new PaymentTokenRequestCard
                            {
                                Name = name,
                                Number = number,
                                Expiry = expiry,
                                SecurityCode = cvv,
                                BillingAddress = BuildPayPalAddress(card.BillingAddress)
                            }
                        }
                    }
                },
                cancellationToken: ct),
            "CreatePaymentToken",
            cancellationToken);

        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentOperationException(502, "PayPal did not return a payment method id.");
        }

        var brand = response.PaymentSource?.Card?.Brand?.Value;
        var last4 = response.PaymentSource?.Card?.LastDigits;
        if (string.IsNullOrWhiteSpace(last4))
        {
            last4 = number.Substring(number.Length - 4);
        }

        var responseExpiry = response.PaymentSource?.Card?.Expiry ?? expiry;
        var responseName = response.PaymentSource?.Card?.Name ?? name;
        var alias = $"{(string.IsNullOrWhiteSpace(brand) ? "Card" : brand)} ending {last4}";
        var paymentMethod = new AppPaymentMethod(
            callerId,
            response.Id!,
            alias,
            last4,
            brand,
            responseExpiry,
            responseName);

        _db.PaymentMethods.Add(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);
        return paymentMethod;
    }

    public async Task<IReadOnlyList<AppPaymentMethod>> ListCardsAsync(CancellationToken cancellationToken)
    {
        var callerId = GetCallerId();
        return await _db.PaymentMethods
            .AsNoTracking()
            .Where(p => p.OwnerId == callerId)
            .OrderByDescending(p => p.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task DeleteCardAsync(int paymentMethodId, CancellationToken cancellationToken)
    {
        var callerId = GetCallerId();
        var paymentMethod = await _db.PaymentMethods.FirstOrDefaultAsync(
            p => p.Id == paymentMethodId && p.OwnerId == callerId,
            cancellationToken);
        if (paymentMethod is null)
        {
            throw new PaymentOperationException(404, "Saved payment method not found.");
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod.CardId))
        {
            await DeleteVaultTokenAsync(paymentMethod.CardId!, cancellationToken);
        }

        _db.PaymentMethods.Remove(paymentMethod);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (to < from)
        {
            throw new PaymentOperationException(400, "'from' must be earlier than or equal to 'to'.");
        }

        var fromUtc = from.ToUniversalTime();
        var toUtc = to.ToUniversalTime();
        var report = new ReconciliationReport
        {
            From = fromUtc.ToString("O", CultureInfo.InvariantCulture),
            To = toUtc.ToString("O", CultureInfo.InvariantCulture)
        };

        var allTransactions = new List<TransactionDetails>();
        var pagesFetched = 0;
        var partial = false;
        var chunkStart = fromUtc;

        while (chunkStart <= toUtc)
        {
            var chunkEnd = chunkStart.AddDays(30);
            if (chunkEnd > toUtc)
            {
                chunkEnd = toUtc;
            }

            var startDate = FormatPayPalDate(chunkStart);
            var endDate = FormatPayPalDate(chunkEnd);
            var page = 1;
            while (true)
            {
                var pageNumber = page;
                SearchResponse response;
                try
                {
                    response = await CallPayPalAsync(
                        ct => _client.TransactionSearch.SearchTransactions(
                            new SearchTransactionsRequest
                            {
                                StartDate = startDate,
                                EndDate = endDate,
                                Page = pageNumber,
                                PageSize = ReconciliationPageSize,
                                Fields = "transaction_info",
                                BalanceAffectingRecordsOnly = "N"
                            },
                            cancellationToken: ct),
                        "SearchTransactions",
                        cancellationToken);
                }
                catch (PaymentOperationException ex) when (ex.StatusCode == 404)
                {
                    break;
                }

                pagesFetched++;
                var details = response.TransactionDetails;
                if (details is not null && details.Count > 0)
                {
                    allTransactions.AddRange(details);
                }

                var totalPages = response.TotalPages;
                if (totalPages.HasValue)
                {
                    if (page >= totalPages.Value)
                    {
                        break;
                    }
                }
                else if (details is null || details.Count < ReconciliationPageSize)
                {
                    break;
                }

                if (details is null || details.Count == 0)
                {
                    break;
                }

                if (page >= MaxPagesPerChunk)
                {
                    partial = true;
                    break;
                }

                page++;
            }

            if (partial || chunkEnd >= toUtc)
            {
                break;
            }

            chunkStart = chunkEnd.AddSeconds(1);
        }

        report.PagesFetched = pagesFetched;
        report.Partial = partial;

        var orders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
            .ToListAsync(cancellationToken);
        var ordersById = orders.ToDictionary(o => o.Id);
        var refunds = await _db.RefundRecords.AsNoTracking().ToListAsync(cancellationToken);
        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());

        var payPalIdsToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        var invoiceIdsToOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var customIdsToOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            AddPayPalId(payPalIdsToOrder, order.PayPalOrderId, order.Id);
            AddPayPalId(payPalIdsToOrder, order.AuthorizationId, order.Id);
            AddPayPalId(payPalIdsToOrder, order.CaptureId, order.Id);
            if (!string.IsNullOrWhiteSpace(order.PaymentInvoiceId))
            {
                invoiceIdsToOrder[order.PaymentInvoiceId!] = order.Id;
            }

            if (!string.IsNullOrWhiteSpace(order.PaymentCustomId))
            {
                customIdsToOrder[order.PaymentCustomId!] = order.Id;
            }

            if (refundsByOrder.TryGetValue(order.Id, out var orderRefunds))
            {
                foreach (var refund in orderRefunds)
                {
                    AddPayPalId(payPalIdsToOrder, refund.PayPalRefundId, order.Id);
                }
            }
        }

        var matchedOrderIds = new HashSet<int>();
        foreach (var transaction in allTransactions)
        {
            var info = transaction.TransactionInfo;
            var matchedOrderId = MatchOrder(info, ordersById, payPalIdsToOrder, invoiceIdsToOrder, customIdsToOrder);
            var item = new PayPalTransactionReportItem
            {
                TransactionId = info?.TransactionId,
                TransactionEventCode = info?.TransactionEventCode,
                TransactionStatus = info?.TransactionStatus,
                TransactionInitiationDate = info?.TransactionInitiationDate,
                Amount = ParseNullableAmount(info?.TransactionAmount?.Value),
                Currency = info?.TransactionAmount?.CurrencyCode,
                FeeAmount = ParseNullableAmount(info?.FeeAmount?.Value),
                InvoiceId = info?.InvoiceId,
                CustomField = info?.CustomField,
                PayPalReferenceId = info?.PaypalReferenceId,
                PayPalReferenceIdType = info?.PaypalReferenceIdType?.Value,
                InstrumentType = info?.InstrumentType,
                MatchedOrderId = matchedOrderId
            };

            report.PayPalTransactions.Add(item);
            if (matchedOrderId.HasValue && ordersById.TryGetValue(matchedOrderId.Value, out var matchedOrder))
            {
                matchedOrderIds.Add(matchedOrder.Id);
                report.Matched.Add(new ReconciliationMatchItem
                {
                    OrderId = matchedOrder.Id,
                    OrderStatus = matchedOrder.Status,
                    PaymentStatus = matchedOrder.PaymentStatus,
                    PayPalTransactionId = info?.TransactionId,
                    TransactionEventCode = info?.TransactionEventCode,
                    Amount = item.Amount,
                    Currency = item.Currency,
                    OrderInvoiceId = matchedOrder.PaymentInvoiceId ?? OrderInvoiceId(matchedOrder.Id),
                    OrderCaptureId = matchedOrder.CaptureId
                });
            }
            else
            {
                report.PayPalOnly.Add(item);
            }
        }

        if (allTransactions.Count > 0)
        {
            foreach (var order in orders)
            {
                if (matchedOrderIds.Contains(order.Id) || !IsOrderInRange(order, refundsByOrder, fromUtc, toUtc))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(order.PayPalOrderId)
                    && string.IsNullOrWhiteSpace(order.AuthorizationId)
                    && string.IsNullOrWhiteSpace(order.CaptureId)
                    && order.PaymentStatus == OrderStatuses.AwaitingPayment)
                {
                    continue;
                }

                report.EshopOnly.Add(new EshopOrderReportItem
                {
                    OrderId = order.Id,
                    BuyerId = order.BuyerId,
                    Status = order.Status,
                    PaymentStatus = order.PaymentStatus,
                    Total = order.Total(),
                    Currency = order.CaptureCurrency ?? Currency,
                    OrderDate = order.OrderDate.ToString("O", CultureInfo.InvariantCulture),
                    PayPalOrderId = order.PayPalOrderId,
                    AuthorizationId = order.AuthorizationId,
                    CaptureId = order.CaptureId
                });
            }
        }

        return report;
    }

    private async Task<CapturedPayment> CaptureAuthorizedAsync(
        string authorizationId,
        int orderId,
        string formattedTotal,
        CancellationToken cancellationToken)
    {
        return await CallPayPalAsync(
            ct => _client.Payments.CaptureAuthorizedPayment(
                new CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = MakeRequestId("capture", orderId, authorizationId),
                    Prefer = "return=representation",
                    Body = new CaptureRequest
                    {
                        Amount = new Money
                        {
                            CurrencyCode = Currency,
                            Value = formattedTotal
                        },
                        FinalCapture = true
                    }
                },
                cancellationToken: ct),
            "CaptureAuthorizedPayment",
            cancellationToken);
    }

    private async Task ReauthorizeOrderAsync(
        AppOrder order,
        int orderId,
        string formattedTotal,
        CancellationToken cancellationToken)
    {
        var authorizationId = order.AuthorizationId!;
        var response = await CallPayPalAsync(
            ct => _client.Payments.ReauthorizePayment(
                new ReauthorizePaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = MakeRequestId("reauthorize", orderId, authorizationId),
                    Prefer = "return=representation",
                    Body = new ReauthorizeRequest
                    {
                        Amount = new Money
                        {
                            CurrencyCode = Currency,
                            Value = formattedTotal
                        }
                    }
                },
                cancellationToken: ct),
            "ReauthorizePayment",
            cancellationToken);

        var newAuthorizationId = string.IsNullOrWhiteSpace(response.Id) ? authorizationId : response.Id!;
        var status = response.Status?.Value;
        if (status is "DENIED" or "VOIDED")
        {
            throw new PaymentOperationException(422, $"PayPal reauthorization was {status}.", status);
        }

        order.SetPaymentReauthorized(
            newAuthorizationId,
            status,
            ParseDateTimeOffset(response.ExpirationTime),
            _timeProvider.GetUtcNow());
    }

    private async Task DeleteVaultTokenAsync(string vaultId, CancellationToken cancellationToken)
    {
        try
        {
            await CallPayPalAsync(
                ct => _client.Vault.DeletePaymentToken(
                    new DeletePaymentTokenRequest { Id = vaultId },
                    cancellationToken: ct),
                "DeletePaymentToken",
                cancellationToken);
        }
        catch (PaymentOperationException ex) when (ex.StatusCode == 404)
        {
            return;
        }
        catch (PaymentOperationException ex) when (ex.Code is "PAYPAL_CONNECTION_FAILED" or "PAYPAL_TIMEOUT")
        {
            try
            {
                await CallPayPalAsync(
                    ct => _client.Vault.GetPaymentToken(
                        new GetPaymentTokenRequest { Id = vaultId },
                        cancellationToken: ct),
                    "GetPaymentToken",
                    cancellationToken);
            }
            catch (PaymentOperationException gex) when (gex.StatusCode == 404)
            {
                return;
            }
            catch (Exception gex)
            {
                throw Translate(gex, "GetPaymentToken");
            }

            throw new PaymentOperationException(
                502,
                "Could not confirm deletion of the saved payment method at PayPal; retry the delete.",
                "PAYPAL_DELETE_UNKNOWN",
                null,
                ex);
        }
    }

    private async Task<T> CallPayPalAsync<T>(
        Func<CancellationToken, Task<T>> call,
        string operation,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} transport failure; re-sending with the same request id to settle outcome", operation);
            try
            {
                return await call(cts.Token);
            }
            catch (SdkConnectionException ex2)
            {
                throw Translate(ex2, operation);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new PaymentOperationException(504, $"PayPal {operation} timed out.", "PAYPAL_TIMEOUT", null, ex);
            }
            catch (Exception ex2)
            {
                throw Translate(ex2, operation);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PaymentOperationException(504, $"PayPal {operation} timed out.", "PAYPAL_TIMEOUT");
        }
        catch (Exception ex)
        {
            throw Translate(ex, operation);
        }
    }

    private async Task CallPayPalAsync(
        Func<CancellationToken, Task> call,
        string operation,
        CancellationToken cancellationToken)
    {
        await CallPayPalAsync(
            async ct =>
            {
                await call(ct);
                return true;
            },
            operation,
            cancellationToken);
    }

    private PaymentOperationException Translate(Exception ex, string operation)
    {
        if (ex is PaymentOperationException paymentException)
        {
            return paymentException;
        }

        if (ex is AuthSchemeException authException)
        {
            _logger.LogError(authException, "PayPal authentication failed during {Operation}", operation);
            return new PaymentOperationException(
                502,
                "PayPal authentication failed. Verify the PayPal credentials configured for this deployment.",
                "PAYPAL_AUTH_FAILED",
                null,
                authException);
        }

        if (ex is ResponseDeserializationException deserializationException)
        {
            var status = (int)deserializationException.StatusCode;
            _logger.LogWarning(deserializationException, "PayPal returned an unreadable response during {Operation} (status {Status})", operation, status);
            if (status is >= 200 and < 300)
            {
                return new PaymentOperationException(
                    502,
                    "PayPal returned a response that could not be processed.",
                    "PAYPAL_UNREADABLE_RESPONSE",
                    null,
                    deserializationException);
            }

            return new PaymentOperationException(
                status is >= 400 and < 500 ? status : 502,
                "PayPal rejected the request but the error details could not be read.",
                "PAYPAL_ERROR_UNREADABLE",
                null,
                deserializationException);
        }

        if (ex is SdkConnectionException connectionException)
        {
            var isTimeout = connectionException is SdkTimeoutException;
            _logger.LogWarning(connectionException, "PayPal {Operation} connection failure", operation);
            return new PaymentOperationException(
                isTimeout ? 504 : 502,
                "Could not complete the PayPal request; the outcome may be unknown.",
                isTimeout ? "PAYPAL_TIMEOUT" : "PAYPAL_CONNECTION_FAILED",
                null,
                connectionException);
        }

        if (ex is ApiException apiException)
        {
            var info = TryExtractProviderError(ex);
            var status = info?.StatusCode ?? (int)apiException.StatusCode;
            if (status is 401 or 403)
            {
                _logger.LogError(ex, "PayPal rejected merchant credentials during {Operation} (status {Status}, code {Code}, debugId {DebugId})", operation, status, info?.Name, info?.DebugId);
                return new PaymentOperationException(
                    502,
                    "PayPal rejected the merchant credentials configured for this deployment.",
                    info?.Name ?? "PAYPAL_AUTH_FAILED",
                    info?.DebugId,
                    ex);
            }

            if (status == 429)
            {
                _logger.LogWarning(ex, "PayPal rate limit reached during {Operation} (debugId {DebugId})", operation, info?.DebugId);
                return new PaymentOperationException(
                    503,
                    "PayPal rate limit reached; please retry later.",
                    info?.Name ?? "PAYPAL_RATE_LIMITED",
                    info?.DebugId,
                    ex);
            }

            var message = string.IsNullOrWhiteSpace(info?.Message)
                ? $"PayPal rejected the {operation} request."
                : info!.Message!;
            if (info?.Issues is { Count: > 0 })
            {
                var issueText = string.Join(", ", info.Issues.Where(i => !string.IsNullOrWhiteSpace(i)));
                if (!string.IsNullOrWhiteSpace(issueText)
                    && !message.Contains(issueText, StringComparison.OrdinalIgnoreCase))
                {
                    message = $"{message} ({issueText})";
                }
            }

            var callerStatus = status is >= 400 and < 500 ? status : 502;
            _logger.LogWarning(ex, "PayPal {Operation} failed with status {Status}, code {Code}, debugId {DebugId}", operation, status, info?.Name, info?.DebugId);
            return new PaymentOperationException(callerStatus, message, info?.Name, info?.DebugId, ex);
        }

        _logger.LogError(ex, "Unexpected error during PayPal operation {Operation}", operation);
        return new PaymentOperationException(
            500,
            "An unexpected error occurred while processing the payment.",
            "INTERNAL_ERROR",
            null,
            ex);
    }

    private ProviderErrorInfo? TryExtractProviderError(Exception ex)
    {
        switch (ex)
        {
            case ApiException<CreateOrderError> e:
                return e.Error.TryGetError(out var createError)
                    ? FromProviderError(createError, (int)e.StatusCode)
                    : FromApiError(e.Error, (int)e.StatusCode);
            case ApiException<AuthorizeOrderError> e:
                return e.Error.TryGetError(out var authorizeError)
                    ? FromProviderError(authorizeError, (int)e.StatusCode)
                    : FromApiError(e.Error, (int)e.StatusCode);
            case ApiException<CaptureAuthorizedPaymentError> e:
                if (e.Error.TryGetError(out var captureError))
                {
                    return FromProviderError(captureError, (int)e.StatusCode);
                }

                if (e.Error.TryGetNoContent(out var captureNoContent))
                {
                    return ParseRawError(captureNoContent, (int)e.StatusCode);
                }

                return FromApiError(e.Error, (int)e.StatusCode);
            case ApiException<ReauthorizePaymentError> e:
                if (e.Error.TryGetError(out var reauthorizeError))
                {
                    return FromProviderError(reauthorizeError, (int)e.StatusCode);
                }

                if (e.Error.TryGetNoContent(out var reauthorizeNoContent))
                {
                    return ParseRawError(reauthorizeNoContent, (int)e.StatusCode);
                }

                return FromApiError(e.Error, (int)e.StatusCode);
            case ApiException<VoidPaymentError> e:
                if (e.Error.TryGetError(out var voidError))
                {
                    return FromProviderError(voidError, (int)e.StatusCode);
                }

                if (e.Error.TryGetNoContent(out var voidNoContent))
                {
                    return ParseRawError(voidNoContent, (int)e.StatusCode);
                }

                return FromApiError(e.Error, (int)e.StatusCode);
            case ApiException<RefundCapturedPaymentError> e:
                if (e.Error.TryGetError(out var refundError))
                {
                    return FromProviderError(refundError, (int)e.StatusCode);
                }

                if (e.Error.TryGetNoContent(out var refundNoContent))
                {
                    return ParseRawError(refundNoContent, (int)e.StatusCode);
                }

                return FromApiError(e.Error, (int)e.StatusCode);
            case ApiException<CreatePaymentTokenError> e:
                return e.Error.TryGetErrorPaymentMethodTokens(out var createTokenError)
                    ? FromTokenError(createTokenError, (int)e.StatusCode)
                    : FromApiError(e.Error, (int)e.StatusCode);
            case ApiException<DeletePaymentTokenError> e:
                return e.Error.TryGetErrorPaymentMethodTokens(out var deleteTokenError)
                    ? FromTokenError(deleteTokenError, (int)e.StatusCode)
                    : FromApiError(e.Error, (int)e.StatusCode);
            case ApiException<GetPaymentTokenError> e:
                return e.Error.TryGetErrorPaymentMethodTokens(out var getTokenError)
                    ? FromTokenError(getTokenError, (int)e.StatusCode)
                    : FromApiError(e.Error, (int)e.StatusCode);
            case ApiException<RawError> e:
                return ParseRawError(e.Error, (int)e.StatusCode);
            default:
                return null;
        }
    }

    private static ProviderErrorInfo FromProviderError(Error error, int status)
    {
        return new ProviderErrorInfo
        {
            StatusCode = status,
            Name = error.Name,
            Message = error.Message,
            DebugId = error.DebugId,
            Issues = error.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrWhiteSpace(i)).ToList() ?? new List<string>()
        };
    }

    private static ProviderErrorInfo FromTokenError(ErrorPaymentMethodTokens error, int status)
    {
        return new ProviderErrorInfo
        {
            StatusCode = status,
            Name = error.Name,
            Message = error.Message,
            DebugId = error.DebugId,
            Issues = error.Details?.Select(d => d.Issue).Where(i => !string.IsNullOrWhiteSpace(i)).ToList() ?? new List<string>()
        };
    }

    private static ProviderErrorInfo? FromApiError(ApiError error, int status)
    {
        return error.TryGetRawError(out var raw) ? ParseRawError(raw, status) : null;
    }

    private static ProviderErrorInfo? ParseRawError(RawError? raw, int status)
    {
        if (raw is null)
        {
            return null;
        }

        var info = new ProviderErrorInfo { StatusCode = status };
        try
        {
            using var document = JsonDocument.Parse(raw.ReadAsString());
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                info.Name = GetJsonString(root, "name");
                info.Message = GetJsonString(root, "message");
                info.DebugId = GetJsonString(root, "debug_id");
                if (root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var detail in details.EnumerateArray())
                    {
                        var issue = detail.ValueKind == JsonValueKind.Object ? GetJsonString(detail, "issue") : null;
                        if (!string.IsNullOrWhiteSpace(issue))
                        {
                            info.Issues.Add(issue!);
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            info.Message = raw.ReadAsString();
        }

        return info;
    }

    private static string? GetJsonString(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    private static bool IsStaleAuthorizationError(Exception ex)
    {
        ProviderErrorInfo? info = ex switch
        {
            PaymentOperationException paymentException => new ProviderErrorInfo
            {
                StatusCode = paymentException.StatusCode,
                Name = paymentException.Code,
                Message = paymentException.Message
            },
            _ => null
        };

        if (info is null)
        {
            return false;
        }

        if (info.StatusCode is not (400 or 404 or 409 or 422))
        {
            return false;
        }

        var text = string.Join(" ", new[] { info.Name, info.Message }.Concat(info.Issues)).ToUpperInvariant();
        return text.Contains("EXPIRED", StringComparison.Ordinal)
            || text.Contains("HONOR", StringComparison.Ordinal)
            || text.Contains("STALE", StringComparison.Ordinal)
            || text.Contains("REAUTHORIZ", StringComparison.Ordinal)
            || text.Contains("AUTHORIZATION_VOIDED", StringComparison.Ordinal);
    }

    private static bool IsProviderRejection(Exception ex)
    {
        if (ex is PaymentOperationException paymentException)
        {
            return paymentException.StatusCode is 400 or 404 or 409 or 422;
        }

        if (ex is ApiException apiException)
        {
            var status = (int)apiException.StatusCode;
            return status is 400 or 404 or 409 or 422;
        }

        return false;
    }

    private static PaymentOperationException BuildCannotRenewException(int orderId, Exception innerException)
    {
        var info = innerException is PaymentOperationException paymentException
            ? new ProviderErrorInfo
            {
                StatusCode = paymentException.StatusCode,
                Name = paymentException.Code,
                Message = paymentException.Message,
                DebugId = paymentException.DebugId
            }
            : new ProviderErrorInfo();

        var reason = !string.IsNullOrWhiteSpace(info.Name)
            ? $" ({info.Name})"
            : (!string.IsNullOrWhiteSpace(info.Message) ? $" ({info.Message})" : string.Empty);
        return new PaymentOperationException(
            409,
            $"The payment authorization for order {orderId} can no longer be renewed by PayPal{reason}. The order cannot be captured; cancel the order and have the shopper place and pay a new order.",
            info.Name ?? "AUTHORIZATION_CANNOT_BE_RENEWED",
            info.DebugId,
            innerException);
    }

    private static bool IsAuthorizationStale(AppOrder order, DateTimeOffset now)
    {
        if (order.AuthorizationExpiresAt.HasValue && order.AuthorizationExpiresAt.Value <= now)
        {
            return true;
        }

        if (order.AuthorizedAt.HasValue && now >= order.AuthorizedAt.Value.AddDays(3))
        {
            return true;
        }

        return false;
    }

    private static bool IsPaymentAlreadyAuthorizedOrBeyond(AppOrder order)
    {
        return order.PaymentStatus == OrderStatuses.Authorized
            || order.PaymentStatus == OrderStatuses.Captured
            || order.PaymentStatus == OrderStatuses.PartiallyRefunded
            || order.PaymentStatus == OrderStatuses.Refunded
            || order.Status == OrderStatuses.Fulfilled;
    }

    private static AuthorizationWithAdditionalData? FindAuthorization(OrderAuthorizeResponse response)
    {
        if (response.PurchaseUnits is null)
        {
            return null;
        }

        foreach (var purchaseUnit in response.PurchaseUnits)
        {
            if (purchaseUnit?.Payments?.Authorizations is null)
            {
                continue;
            }

            foreach (var authorization in purchaseUnit.Payments.Authorizations)
            {
                if (authorization is not null)
                {
                    return authorization;
                }
            }
        }

        return null;
    }

    private static int? MatchOrder(
        TransactionInformation? info,
        IReadOnlyDictionary<int, AppOrder> ordersById,
        IReadOnlyDictionary<string, int> payPalIdsToOrder,
        IReadOnlyDictionary<string, int> invoiceIdsToOrder,
        IReadOnlyDictionary<string, int> customIdsToOrder)
    {
        if (info is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(info.InvoiceId)
            && invoiceIdsToOrder.TryGetValue(info.InvoiceId!, out var invoiceOrderId))
        {
            return invoiceOrderId;
        }

        if (!string.IsNullOrWhiteSpace(info.CustomField)
            && customIdsToOrder.TryGetValue(info.CustomField!, out var customOrderId))
        {
            return customOrderId;
        }

        if (!string.IsNullOrWhiteSpace(info.TransactionId)
            && payPalIdsToOrder.TryGetValue(info.TransactionId!, out var transactionOrderId))
        {
            return transactionOrderId;
        }

        if (!string.IsNullOrWhiteSpace(info.PaypalReferenceId)
            && payPalIdsToOrder.TryGetValue(info.PaypalReferenceId!, out var referenceOrderId))
        {
            return referenceOrderId;
        }

        return null;
    }
    private static void AddPayPalId(IDictionary<string, int> map, string? payPalId, int orderId)
    {
        if (!string.IsNullOrWhiteSpace(payPalId))
        {
            map[payPalId!] = orderId;
        }
    }

    private static bool IsOrderInRange(
        AppOrder order,
        IReadOnlyDictionary<int, List<RefundRecord>> refundsByOrder,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc)
    {
        if (IsInRange(order.OrderDate, fromUtc, toUtc)
            || IsInRange(order.FulfilledAt, fromUtc, toUtc)
            || IsInRange(order.CancelledAt, fromUtc, toUtc))
        {
            return true;
        }

        if (refundsByOrder.TryGetValue(order.Id, out var refunds)
            && refunds.Any(r => IsInRange(r.CreatedAt, fromUtc, toUtc)))
        {
            return true;
        }

        return false;
    }

    private static bool IsInRange(DateTimeOffset? value, DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        return value.HasValue
            && value.Value.ToUniversalTime() >= fromUtc
            && value.Value.ToUniversalTime() <= toUtc;
    }

    private static string FormatPayPalDate(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    private async Task<AppOrder?> LoadOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .Include(o => o.OrderItems)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
    }

    private async Task<List<RefundRecord>> LoadRefundsAsync(int orderId, CancellationToken cancellationToken)
    {
        return await _db.RefundRecords
            .AsNoTracking()
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);
    }

    private string GetCallerId()
    {
        var user = _httpContextAccessor.HttpContext?.User;
        var callerId = user?.FindFirst(ClaimTypes.Name)?.Value
            ?? user?.FindFirst("unique_name")?.Value
            ?? user?.FindFirst("name")?.Value
            ?? user?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(callerId))
        {
            throw new PaymentOperationException(401, "Authentication is required.");
        }

        return callerId!;
    }

    private static async Task<IDisposable> AcquireOrderLockAsync(int orderId, CancellationToken cancellationToken)
    {
        var semaphore = OrderLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new SemaphoreReleaser(semaphore);
    }

    private async Task<bool> TryClaimAsync(string key, CancellationToken cancellationToken)
    {
        var claim = new PaymentOperationClaim
        {
            Key = key,
            Status = PaymentClaimStatuses.InProgress,
            CreatedAt = _timeProvider.GetUtcNow()
        };
        _db.PaymentOperationClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException || ex is ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.PaymentOperationClaims
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
            if (existing is not null)
            {
                return false;
            }

            throw;
        }
    }

    private void MarkClaimCompleted(string key)
    {
        var claim = _db.PaymentOperationClaims.Local.FirstOrDefault(c => c.Key == key);
        if (claim is null)
        {
            claim = _db.PaymentOperationClaims.Find(key);
        }

        if (claim is not null)
        {
            claim.Status = PaymentClaimStatuses.Completed;
            claim.CompletedAt = _timeProvider.GetUtcNow();
        }
    }

    private async Task ReleaseClaimAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            var claim = _db.PaymentOperationClaims.Local.FirstOrDefault(c => c.Key == key);
            if (claim is null)
            {
                claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
            }

            if (claim is not null)
            {
                _db.PaymentOperationClaims.Remove(claim);
                await _db.SaveChangesAsync(cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release payment claim {ClaimKey}", key);
        }
    }

    private static CardRequest BuildCardRequest(PaymentCardInput card)
    {
        var number = NormalizeDigits(card.ResolvedNumber);
        if (number.Length < 13 || number.Length > 19)
        {
            throw new PaymentOperationException(400, "Card number must contain 13 to 19 digits.");
        }

        var expiry = NormalizeExpiry(card.Expiry);
        if (expiry is null)
        {
            throw new PaymentOperationException(400, "Card expiry must be a future date in YYYY-MM format (or MM/YY).");
        }

        var cvv = NormalizeDigits(card.ResolvedCvv);
        if (cvv.Length < 3 || cvv.Length > 4)
        {
            throw new PaymentOperationException(400, "Card security code must be 3 or 4 digits.");
        }

        var name = string.IsNullOrWhiteSpace(card.ResolvedName) ? "Cardholder" : card.ResolvedName!.Trim();
        return new CardRequest
        {
            Name = name,
            Number = number,
            Expiry = expiry,
            SecurityCode = cvv,
            BillingAddress = BuildPayPalAddress(card.BillingAddress)
        };
    }

    private static PayPalAddress BuildPayPalAddress(PaymentAddressInput? input)
    {
        var street = FirstNonEmpty(input?.Street, input?.AddressLine1) ?? "1 Main St";
        var city = FirstNonEmpty(input?.City, input?.AdminArea2) ?? "Redmond";
        var state = FirstNonEmpty(input?.State, input?.AdminArea1) ?? "WA";
        var zip = FirstNonEmpty(input?.ZipCode, input?.PostalCode) ?? "98052";
        return new PayPalAddress
        {
            AddressLine1 = street,
            AdminArea2 = city,
            AdminArea1 = state,
            PostalCode = zip,
            CountryCode = NormalizeCountry(FirstNonEmpty(input?.Country, input?.CountryCode))
        };
    }

    private static AppAddress BuildAppAddress(PaymentAddressInput? input)
    {
        var street = FirstNonEmpty(input?.Street, input?.AddressLine1) ?? "1 Main St";
        var city = FirstNonEmpty(input?.City, input?.AdminArea2) ?? "Redmond";
        var state = FirstNonEmpty(input?.State, input?.AdminArea1) ?? "WA";
        var country = FirstNonEmpty(input?.Country, input?.CountryCode) ?? "US";
        var zip = FirstNonEmpty(input?.ZipCode, input?.PostalCode) ?? "98052";
        return new AppAddress(street, city, state, country, zip);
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

    private static string NormalizeCountry(string? country)
    {
        if (string.IsNullOrWhiteSpace(country))
        {
            return "US";
        }

        var trimmed = country.Trim();
        if (trimmed.Length == 2)
        {
            return trimmed.ToUpperInvariant();
        }

        return trimmed.ToLowerInvariant() switch
        {
            "united states" or "united states of america" or "usa" => "US",
            "united kingdom" or "uk" or "great britain" => "GB",
            "canada" => "CA",
            "australia" => "AU",
            "germany" => "DE",
            "france" => "FR",
            _ => "US"
        };
    }

    private static string NormalizeDigits(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return new string(value.Where(char.IsDigit).ToArray());
    }

    private static string? NormalizeExpiry(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        string? monthPart = null;
        string? yearPart = null;
        if (trimmed.Contains('-'))
        {
            var parts = trimmed.Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
            {
                return null;
            }

            if (parts[0].Length == 4)
            {
                yearPart = parts[0];
                monthPart = parts[1];
            }
            else
            {
                monthPart = parts[0];
                yearPart = parts[1];
            }
        }
        else if (trimmed.Contains('/'))
        {
            var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
            {
                return null;
            }

            if (parts[0].Length == 4)
            {
                yearPart = parts[0];
                monthPart = parts[1];
            }
            else
            {
                monthPart = parts[0];
                yearPart = parts[1];
            }
        }
        else
        {
            return null;
        }

        if (!int.TryParse(monthPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var month)
            || month < 1 || month > 12)
        {
            return null;
        }

        if (yearPart!.Length == 2)
        {
            yearPart = "20" + yearPart;
        }

        if (yearPart.Length != 4
            || !int.TryParse(yearPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year))
        {
            return null;
        }

        return $"{year:D4}-{month:D2}";
    }

    private static DateTimeOffset? ParseDateTimeOffset(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces,
            out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }

    private static decimal ParseAmount(string? value, decimal fallback)
    {
        return ParseNullableAmount(value) ?? fallback;
    }

    private static decimal? ParseNullableAmount(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static string FormatAmount(decimal amount)
    {
        return decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static string OrderInvoiceId(int orderId) => $"ESHOP-{orderId}";

    private static string OrderCustomId(int orderId) => $"ESHOP-ORDER-{orderId}";

    private static string MakeRequestId(string operation, int orderId, string? extra = null)
    {
        var raw = string.IsNullOrWhiteSpace(extra)
            ? $"eshop-{operation}-{orderId}"
            : $"eshop-{operation}-{orderId}-{extra}";
        if (raw.Length <= 108)
        {
            return raw;
        }

        var hash = Sha256Hex(raw);
        var prefix = $"eshop-{operation}-{orderId}-";
        return prefix.Length + hash.Length <= 108 ? prefix + hash : hash.Substring(0, 108);
    }

    private static string Sha256Hex(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private sealed class ProviderErrorInfo
    {
        public int StatusCode { get; set; }
        public string? Name { get; set; }
        public string? Message { get; set; }
        public string? DebugId { get; set; }
        public List<string> Issues { get; set; } = new();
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








