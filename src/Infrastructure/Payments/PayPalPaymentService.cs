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
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.Payments;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Core.Models;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;
using EShopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using PayPalOrder = PayPalServerSdk.Models.Order;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed class PayPalPaymentService : IPaymentService
{
    private const int MaxReconciliationPagesPerChunk = 200;
    private const int ReconciliationPageSize = 100;

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalPaymentService> _logger;

    public PayPalPaymentService(
        CatalogContext db,
        PayPalServerSdkClient client,
        IOptions<PayPalOptions> options,
        ILogger<PayPalPaymentService> logger)
    {
        _db = db;
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<SavedCardView> SaveCardAsync(string buyerId, CardDetails card, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        if (card is null)
            throw new PaymentOperationException(400, "Card details are required.");

        var number = NormalizeCardNumber(card.Number);
        var expiry = NormalizeExpiry(card.Expiry);
        var securityCode = NormalizeSecurityCode(card.SecurityCode);

        var body = new PaymentTokenRequest
        {
            Customer = new Customer { MerchantCustomerId = CustomerIdFor(buyerId) },
            PaymentSource = new PaymentTokenRequestPaymentSource
            {
                Card = new PaymentTokenRequestCard
                {
                    Name = string.IsNullOrWhiteSpace(card.Name) ? "Card Holder" : card.Name.Trim(),
                    Number = number,
                    Expiry = expiry,
                    SecurityCode = securityCode,
                    BillingAddress = ToPayPalAddress(card.BillingAddress)
                }
            }
        };

        PaymentTokenResponse response;
        try
        {
            response = await ExecutePayPal(
                ct => _client.Vault.CreatePaymentToken(
                    new CreatePaymentTokenRequest
                    {
                        Body = body,
                        PayPalRequestId = "vault-" + Guid.NewGuid().ToString("N")
                    },
                    cancellationToken: ct),
                cancellationToken);
        }
        catch (ApiException<CreatePaymentTokenError> ex)
        {
            if (ex.Error.TryGetErrorPaymentMethodTokens(out var err))
            {
                var mapped = MapProviderError(ex.StatusCode, err.Name, err.Message, err.DebugId,
                    err.Details?.Select(d => d.Issue).ToArray(), "save card");
                _logger.LogWarning("PayPal vault rejection for shopper: {Name} {DebugId}", err.Name, err.DebugId);
                throw mapped;
            }
            throw MapRawFallback(ex.StatusCode, "save card");
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PaymentOperationException((int)ex.StatusCode >= 500 ? 502 : (int)ex.StatusCode,
                "PayPal returned a response that could not be processed.", "PAYPAL_RESPONSE_INVALID");
        }
        catch (SdkTimeoutException)
        {
            throw new PaymentOperationException(504, "PayPal did not answer while saving the card.", "PAYPAL_TIMEOUT");
        }
        catch (SdkConnectionException)
        {
            var settled = await TrySettleSavedCardAsync(buyerId, number, expiry, cancellationToken);
            if (settled is not null)
                return settled;
            throw new PaymentOperationException(502, "PayPal could not be reached while saving the card.", "PAYPAL_UNREACHABLE");
        }
        catch (AuthSchemeException)
        {
            throw new PaymentOperationException(502, "PayPal credentials are not accepted.", "PAYPAL_AUTH_FAILED");
        }

        var tokenId = response.Id;
        if (string.IsNullOrWhiteSpace(tokenId))
            throw new PaymentOperationException(502, "PayPal did not return a saved card identifier.", "PAYPAL_RESPONSE_INVALID");

        var cardInfo = response.PaymentSource?.Card;
        var entity = new SavedPaymentMethod
        {
            BuyerId = buyerId,
            PayPalPaymentTokenId = tokenId,
            Brand = cardInfo?.Brand?.Value,
            LastDigits = cardInfo?.LastDigits ?? number[^4..],
            Expiry = cardInfo?.Expiry ?? expiry,
            CardholderName = cardInfo?.Name ?? (string.IsNullOrWhiteSpace(card.Name) ? null : card.Name.Trim()),
            CardType = cardInfo?.Type?.Value,
            CreatedAt = DateTimeOffset.UtcNow
        };

        _db.SavedPaymentMethods.Add(entity);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Saved PayPal card token for shopper; paymentMethodId={PaymentMethodId} lastDigits={LastDigits}",
            entity.Id, entity.LastDigits);
        return ToSavedCardView(entity);
    }

    public async Task<IReadOnlyList<SavedCardView>> GetSavedCardsAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        var cards = await _db.SavedPaymentMethods
            .Where(m => m.BuyerId == buyerId)
            .OrderBy(m => m.Id)
            .ToListAsync(cancellationToken);
        return cards.Select(ToSavedCardView).ToList();
    }

    public async Task DeleteSavedCardAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken = default)
    {
        var card = await _db.SavedPaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId, cancellationToken);
        if (card is null)
            throw new PaymentOperationException(404, "Saved payment method not found.");

        try
        {
            await ExecutePayPal(
                ct => _client.Vault.DeletePaymentToken(
                    new DeletePaymentTokenRequest { Id = card.PayPalPaymentTokenId },
                    cancellationToken: ct),
                cancellationToken);
        }
        catch (ApiException<DeletePaymentTokenError> ex)
        {
            if (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // Already removed at PayPal; remove locally too.
            }
            else if (ex.Error.TryGetErrorPaymentMethodTokens(out var err))
            {
                throw MapProviderError(ex.StatusCode, err.Name, err.Message, err.DebugId,
                    err.Details?.Select(d => d.Issue).ToArray(), "delete saved card");
            }
            else
            {
                throw MapRawFallback(ex.StatusCode, "delete saved card");
            }
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PaymentOperationException((int)ex.StatusCode >= 500 ? 502 : (int)ex.StatusCode,
                "PayPal returned a response that could not be processed.", "PAYPAL_RESPONSE_INVALID");
        }
        catch (SdkTimeoutException)
        {
            throw new PaymentOperationException(504, "PayPal did not answer while deleting the saved card.", "PAYPAL_TIMEOUT");
        }
        catch (SdkConnectionException)
        {
            throw new PaymentOperationException(502, "PayPal could not be reached while deleting the saved card.", "PAYPAL_UNREACHABLE");
        }
        catch (AuthSchemeException)
        {
            throw new PaymentOperationException(502, "PayPal credentials are not accepted.", "PAYPAL_AUTH_FAILED");
        }

        _db.SavedPaymentMethods.Remove(card);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Deleted saved card {PaymentMethodId} for shopper", paymentMethodId);
    }

    public async Task<OrderView> PlaceOrderAsync(
        string buyerId,
        IReadOnlyList<PlaceOrderItem> items,
        PlaceOrderAddress? address,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(buyerId))
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        if (items is null || items.Count == 0)
            throw new PaymentOperationException(400, "At least one catalog item is required.");

        var requested = items
            .GroupBy(i => i.CatalogItemId)
            .Select(g => new { CatalogItemId = g.Key, Quantity = g.Sum(x => x.Quantity) })
            .ToList();
        if (requested.Any(i => i.Quantity <= 0))
            throw new PaymentOperationException(400, "Item quantity must be greater than zero.");

        var ids = requested.Select(i => i.CatalogItemId).ToList();
        var catalogItems = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(cancellationToken);
        var missing = ids.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missing.Count > 0)
            throw new PaymentOperationException(400, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = new List<OrderItem>();
        foreach (var line in requested)
        {
            var catalogItem = catalogItems.First(c => c.Id == line.CatalogItemId);
            var picture = string.IsNullOrWhiteSpace(catalogItem.PictureUri)
                ? "eCatalog-item-default.png"
                : catalogItem.PictureUri;
            var itemOrdered = new CatalogItemOrdered(catalogItem.Id, catalogItem.Name, picture);
            orderItems.Add(new OrderItem(itemOrdered, catalogItem.Price, line.Quantity));
        }

        var shipping = new Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address(
            string.IsNullOrWhiteSpace(address?.Street) ? "123 Main St." : address!.Street,
            string.IsNullOrWhiteSpace(address?.City) ? "Kent" : address!.City,
            string.IsNullOrWhiteSpace(address?.State) ? "OH" : address!.State,
            string.IsNullOrWhiteSpace(address?.Country) ? "United States" : address!.Country,
            string.IsNullOrWhiteSpace(address?.ZipCode) ? "44240" : address!.ZipCode);

        var order = new EShopOrder(buyerId, shipping, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Placed order {OrderId} for shopper, total={Total} {Currency}",
            order.Id, FormatAmount(order.Total()), _options.Currency);
        return ToOrderView(order, null, new List<RefundRecord>());
    }

    public async Task<IReadOnlyList<OrderView>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        var orders = await _db.Orders
            .Include(o => o.OrderItems)
            .Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync(cancellationToken);
        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments
            .Where(p => orderIds.Contains(p.OrderId))
            .ToListAsync(cancellationToken);
        var refunds = await _db.RefundRecords
            .Where(r => orderIds.Contains(r.OrderId))
            .ToListAsync(cancellationToken);
        var paymentMap = payments.ToDictionary(p => p.OrderId);
        var refundMap = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());
        return orders.Select(o =>
            ToOrderView(o,
                paymentMap.TryGetValue(o.Id, out var p) ? p : null,
                refundMap.TryGetValue(o.Id, out var r) ? r : new List<RefundRecord>())).ToList();
    }

    public async Task<OrderView> PayOrderAsync(
        string buyerId,
        int orderId,
        PayOrderCommand command,
        CancellationToken cancellationToken = default)
    {
        var order = await _db.Orders
            .Include(o => o.OrderItems)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order is null || order.BuyerId != buyerId)
            throw new PaymentOperationException(404, "Order not found.");

        var existingPayment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
        if (existingPayment is not null)
        {
            if (existingPayment.Status is PaymentStatuses.Authorized or PaymentStatuses.Captured
                or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
            {
                var existingRefunds = await _db.RefundRecords.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken);
                return ToOrderView(order, existingPayment, existingRefunds);
            }
            if (existingPayment.Status == PaymentStatuses.Cancelled)
                throw new PaymentOperationException(409, "Order payment has been cancelled.");
            if (existingPayment.Status == PaymentStatuses.Authorizing)
                throw new PaymentOperationException(409, "Payment authorization is already in progress.");
        }

        CardRequest cardRequest;
        SavedPaymentMethod? savedCard = null;
        if (command.PaymentMethodId.HasValue)
        {
            savedCard = await _db.SavedPaymentMethods
                .FirstOrDefaultAsync(m => m.Id == command.PaymentMethodId.Value && m.BuyerId == buyerId, cancellationToken);
            if (savedCard is null)
                throw new PaymentOperationException(404, "Saved payment method not found.");
            cardRequest = new CardRequest { VaultId = savedCard.PayPalPaymentTokenId };
        }
        else if (command.Card is not null)
        {
            var number = NormalizeCardNumber(command.Card.Number);
            var expiry = NormalizeExpiry(command.Card.Expiry);
            var securityCode = NormalizeSecurityCode(command.Card.SecurityCode);
            cardRequest = new CardRequest
            {
                Name = string.IsNullOrWhiteSpace(command.Card.Name) ? "Card Holder" : command.Card.Name.Trim(),
                Number = number,
                Expiry = expiry,
                SecurityCode = securityCode,
                BillingAddress = ToPayPalAddress(command.Card.BillingAddress)
            };
        }
        else
        {
            throw new PaymentOperationException(400, "Provide card details or a saved paymentMethodId.");
        }

        var amount = order.Total();
        if (amount <= 0)
            throw new PaymentOperationException(400, "Order total must be greater than zero.");
        var currency = _options.Currency;
        var invoiceId = InvoiceIdFor(order.Id);

        // Claim: insert the payment row before calling PayPal so a concurrent double-click is rejected by the primary key.
        var payment = new OrderPayment
        {
            OrderId = orderId,
            BuyerId = buyerId,
            Status = PaymentStatuses.Authorizing,
            Amount = amount,
            Currency = currency,
            InvoiceId = invoiceId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _db.OrderPayments.Add(payment);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _db.Entry(payment).State = EntityState.Detached;
            var raced = await _db.OrderPayments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (raced is not null && raced.Status is PaymentStatuses.Authorized or PaymentStatuses.Captured
                or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
            {
                var refunds = await _db.RefundRecords.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken);
                return ToOrderView(order, raced, refunds);
            }
            throw new PaymentOperationException(409, "Payment authorization is already in progress.");
        }
        catch (InvalidOperationException)
        {
            _db.Entry(payment).State = EntityState.Detached;
            var raced = await _db.OrderPayments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
            if (raced is not null && raced.Status is PaymentStatuses.Authorized or PaymentStatuses.Captured
                or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
            {
                var refunds = await _db.RefundRecords.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken);
                return ToOrderView(order, raced, refunds);
            }
            throw new PaymentOperationException(409, "Payment authorization is already in progress.");
        }

        PayPalOrder paypalOrder = null!;
        string? paypalOrderId = null;
        string? authorizationId = null;
        try
        {
            var purchaseUnit = new PurchaseUnitRequest
            {
                ReferenceId = orderId.ToString(CultureInfo.InvariantCulture),
                InvoiceId = invoiceId,
                CustomId = invoiceId,
                Description = $"eShopOnWeb order {orderId}",
                Amount = new AmountWithBreakdown
                {
                    CurrencyCode = currency,
                    Value = FormatAmount(amount)
                }
            };

            var orderRequest = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits = [purchaseUnit],
                PaymentSource = new PaymentSource { Card = cardRequest }
            };

            var createRequest = new CreateOrderRequest
            {
                Body = orderRequest,
                Prefer = "return=representation",
                PayPalRequestId = $"pay-{orderId}-{Guid.NewGuid():N}"
            };

            paypalOrder = await ExecutePayPal(
                ct => _client.Orders.CreateOrder(createRequest, cancellationToken: ct),
                cancellationToken);
            paypalOrderId = paypalOrder.Id;
            if (string.IsNullOrWhiteSpace(paypalOrderId))
                throw new PaymentOperationException(502, "PayPal did not return an order id.", "PAYPAL_RESPONSE_INVALID");

            if (IsPayerActionRequired(paypalOrder.Status))
            {
                throw new PaymentOperationException(422,
                    "PayPal requires the shopper to approve this payment in a browser; direct card authorization was not completed.",
                    "PAYER_ACTION_REQUIRED");
            }

            var authorization = ExtractAuthorization(paypalOrder);
            if (authorization is null)
            {
                OrderAuthorizeResponse authResponse;
                try
                {
                    authResponse = await ExecutePayPal(
                        ct => _client.Orders.AuthorizeOrder(
                            new AuthorizeOrderRequest
                            {
                                Id = paypalOrderId!,
                                Prefer = "return=representation",
                                PayPalRequestId = $"auth-{orderId}-{Guid.NewGuid():N}"
                            },
                            cancellationToken: ct),
                        cancellationToken);
                }
                catch (ApiException<AuthorizeOrderError> ex)
                {
                    if (ex.Error.TryGetError(out var err))
                    {
                        if (LooksLikePayerAction(err))
                            throw new PaymentOperationException(422,
                                "PayPal requires the shopper to approve this payment in a browser; direct card authorization was not completed.",
                                "PAYER_ACTION_REQUIRED");
                        throw MapProviderError(ex.StatusCode, err.Name, err.Message, err.DebugId,
                            err.Details?.Select(d => d.Issue).ToArray(), "authorize payment");
                    }
                    throw MapRawFallback(ex.StatusCode, "authorize payment");
                }

                if (IsPayerActionRequired(authResponse.Status))
                {
                    throw new PaymentOperationException(422,
                        "PayPal requires the shopper to approve this payment in a browser; direct card authorization was not completed.",
                        "PAYER_ACTION_REQUIRED");
                }

                authorization = ExtractAuthorization(authResponse);
                if (authorization is null && IsApprovedOrCompleted(authResponse.Status))
                {
                    // The single-step create may already have authorized; re-read the order.
                    var reread = await ExecutePayPal(
                        ct => _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId! }, cancellationToken: ct),
                        cancellationToken);
                    authorization = ExtractAuthorization(reread);
                    paypalOrder = reread;
                }
            }

            if (authorization is null || string.IsNullOrWhiteSpace(authorization.Id))
                throw new PaymentOperationException(502, "PayPal did not return an authorization for the payment.", "PAYPAL_RESPONSE_INVALID");

            authorizationId = authorization.Id;
            payment.PayPalOrderId = paypalOrderId;
            payment.PayPalOrderStatus = (paypalOrder.Status ?? OrderStatus.Created).Value;
            payment.AuthorizationId = authorizationId;
            payment.AuthorizationStatus = (authorization.Status ?? AuthorizationStatus.Created).Value;
            payment.AuthorizationExpiresAt = ParsePayPalDate(authorization.ExpirationTime);
            payment.Status = PaymentStatuses.Authorized;
            payment.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Authorized order {OrderId}: paypalOrderId={PayPalOrderId} authorizationId={AuthorizationId} amount={Amount} {Currency}",
                orderId, paypalOrderId, authorizationId, FormatAmount(amount), currency);
            return ToOrderView(order, payment, new List<RefundRecord>());
        }
        catch (ApiException<CreateOrderError> ex)
        {
            await ReleasePaymentClaimAsync(payment, cancellationToken);
            if (ex.Error.TryGetError(out var err))
            {
                if (LooksLikePayerAction(err))
                    throw new PaymentOperationException(422,
                        "PayPal requires the shopper to approve this payment in a browser; direct card authorization was not completed.",
                        "PAYER_ACTION_REQUIRED");
                throw MapProviderError(ex.StatusCode, err.Name, err.Message, err.DebugId,
                    err.Details?.Select(d => d.Issue).ToArray(), "create payment");
            }
            throw MapRawFallback(ex.StatusCode, "create payment");
        }
        catch (ResponseDeserializationException ex)
        {
            if (ex.StatusCode is System.Net.HttpStatusCode.OK or System.Net.HttpStatusCode.Created)
            {
                await SettleUnknownPayAsync(order, payment, paypalOrderId, authorizationId, cancellationToken);
                return await ReloadOrderViewAsync(orderId, cancellationToken);
            }
            await ReleasePaymentClaimAsync(payment, cancellationToken);
            throw new PaymentOperationException((int)ex.StatusCode >= 500 ? 502 : (int)ex.StatusCode,
                "PayPal returned a response that could not be processed.", "PAYPAL_RESPONSE_INVALID");
        }
        catch (SdkTimeoutException)
        {
            await SettleUnknownPayAsync(order, payment, paypalOrderId, authorizationId, cancellationToken);
            return await ReloadOrderViewAsync(orderId, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            await SettleUnknownPayAsync(order, payment, paypalOrderId, authorizationId, cancellationToken);
            return await ReloadOrderViewAsync(orderId, cancellationToken);
        }
        catch (AuthSchemeException)
        {
            await ReleasePaymentClaimAsync(payment, cancellationToken);
            throw new PaymentOperationException(502, "PayPal credentials are not accepted.", "PAYPAL_AUTH_FAILED");
        }
        catch (PaymentOperationException)
        {
            await ReleasePaymentClaimAsync(payment, cancellationToken);
            throw;
        }
    }

    public async Task<OrderView> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order is null)
            throw new PaymentOperationException(404, "Order not found.");
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
        if (payment is null)
            throw new PaymentOperationException(409, "Order has not been paid.");
        if (payment.Status is PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
            return ToOrderView(order, payment, await _db.RefundRecords.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken));
        if (payment.Status == PaymentStatuses.Cancelled)
            throw new PaymentOperationException(409, "A cancelled order cannot be fulfilled.");
        if (payment.Status != PaymentStatuses.Authorized || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            throw new PaymentOperationException(409, "Order is not in an authorized state.");

        var claimKey = $"fulfil:{orderId}";
        if (!await TryClaimAsync(claimKey, "fulfil", orderId, cancellationToken))
        {
            payment = await _db.OrderPayments.AsNoTracking().FirstAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment.Status is PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
                return ToOrderView(order, payment, await _db.RefundRecords.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken));
            throw new PaymentOperationException(409, "Fulfilment is already in progress.");
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            var renewed = false;
            if (payment.AuthorizationExpiresAt.HasValue && payment.AuthorizationExpiresAt.Value <= now)
            {
                await RenewAuthorizationAsync(payment, orderId, cancellationToken);
                renewed = true;
            }

            CapturedPayment captured;
            try
            {
                captured = await CaptureAsync(payment, orderId, cancellationToken);
            }
            catch (AuthorizationStaleException)
            {
                if (renewed)
                    throw new PaymentOperationException(409,
                        "The authorization has expired and could not be renewed. The shopper must authorize a new payment before fulfilment.",
                        "AUTHORIZATION_CANNOT_BE_RENEWED");
                await RenewAuthorizationAsync(payment, orderId, cancellationToken);
                try
                {
                    captured = await CaptureAsync(payment, orderId, cancellationToken);
                }
                catch (AuthorizationStaleException)
                {
                    throw new PaymentOperationException(409,
                        "The authorization has expired and could not be renewed. The shopper must authorize a new payment before fulfilment.",
                        "AUTHORIZATION_CANNOT_BE_RENEWED");
                }
            }

            if (string.IsNullOrWhiteSpace(captured.Id))
                throw new PaymentOperationException(502, "PayPal did not return a capture id.", "PAYPAL_RESPONSE_INVALID");
            if (captured.Status == CaptureStatus.Declined || captured.Status == CaptureStatus.Failed)
                throw new PaymentOperationException(422, $"PayPal declined the capture ({captured.Status?.Value}).", "CAPTURE_DECLINED");

            payment.CaptureId = captured.Id;
            payment.CaptureStatus = (captured.Status ?? CaptureStatus.Completed).Value;
            payment.AuthorizationStatus = AuthorizationStatus.Captured.Value;
            payment.CapturedAmount = ParseMoney(captured.Amount?.Value) ?? payment.Amount;
            var breakdown = captured.SellerReceivableBreakdown;
            payment.FeeAmount = ParseMoney(breakdown?.PaypalFee?.Value);
            payment.NetAmount = ParseMoney(breakdown?.NetAmount?.Value);
            if (payment.NetAmount is null && payment.FeeAmount is not null && payment.CapturedAmount is not null)
                payment.NetAmount = payment.CapturedAmount - payment.FeeAmount;
            payment.Status = PaymentStatuses.Captured;
            payment.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            await CompleteClaimAsync(claimKey, cancellationToken);

            _logger.LogInformation(
                "Captured order {OrderId}: captureId={CaptureId} amount={Amount} fee={Fee} net={Net} {Currency}",
                orderId, payment.CaptureId, payment.CapturedAmount, payment.FeeAmount, payment.NetAmount, payment.Currency);
            return ToOrderView(order, payment, await _db.RefundRecords.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken));
        }
        catch (ApiException<CaptureAuthorizedPaymentError> ex)
        {
            await ReleaseClaimAsync(claimKey, cancellationToken);
            if (ex.Error.TryGetError(out var err))
                throw MapProviderError(ex.StatusCode, err.Name, err.Message, err.DebugId,
                    err.Details?.Select(d => d.Issue).ToArray(), "capture payment");
            if (ex.Error.TryGetNoContent(out var noContent))
                throw new PaymentOperationException(502, $"PayPal could not capture the payment (HTTP {(int)noContent.StatusCode}).", "PAYPAL_ERROR");
            throw MapRawFallback(ex.StatusCode, "capture payment");
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseClaimAsync(claimKey, cancellationToken);
            throw new PaymentOperationException((int)ex.StatusCode >= 500 ? 502 : (int)ex.StatusCode,
                "PayPal returned a response that could not be processed.", "PAYPAL_RESPONSE_INVALID");
        }
        catch (SdkTimeoutException)
        {
            await SettleUnknownFulfilAsync(order, payment, claimKey, cancellationToken);
            return await ReloadOrderViewAsync(orderId, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            await SettleUnknownFulfilAsync(order, payment, claimKey, cancellationToken);
            return await ReloadOrderViewAsync(orderId, cancellationToken);
        }
        catch (AuthSchemeException)
        {
            await ReleaseClaimAsync(claimKey, cancellationToken);
            throw new PaymentOperationException(502, "PayPal credentials are not accepted.", "PAYPAL_AUTH_FAILED");
        }
        catch (PaymentOperationException)
        {
            await ReleaseClaimAsync(claimKey, cancellationToken);
            throw;
        }
    }

    public async Task<OrderView> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order is null)
            throw new PaymentOperationException(404, "Order not found.");

        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
        if (payment is null)
        {
            var claimKeyNoPayment = $"cancel:{orderId}";
            if (!await TryClaimAsync(claimKeyNoPayment, "cancel", orderId, cancellationToken))
                throw new PaymentOperationException(409, "Cancellation is already in progress.");
            payment = new OrderPayment
            {
                OrderId = orderId,
                BuyerId = order.BuyerId,
                Status = PaymentStatuses.Cancelled,
                Amount = order.Total(),
                Currency = _options.Currency,
                InvoiceId = InvoiceIdFor(orderId),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _db.OrderPayments.Add(payment);
            await _db.SaveChangesAsync(cancellationToken);
            await CompleteClaimAsync(claimKeyNoPayment, cancellationToken);
            return ToOrderView(order, payment, new List<RefundRecord>());
        }

        if (payment.Status == PaymentStatuses.Cancelled)
            return ToOrderView(order, payment, await _db.RefundRecords.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken));
        if (payment.Status is PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
            throw new PaymentOperationException(409, "A fulfilled order cannot be cancelled; use the refunds endpoint.");
        if (payment.Status != PaymentStatuses.Authorized || string.IsNullOrWhiteSpace(payment.AuthorizationId))
            throw new PaymentOperationException(409, "Order has no authorized payment to cancel.");

        var claimKey = $"cancel:{orderId}";
        if (!await TryClaimAsync(claimKey, "cancel", orderId, cancellationToken))
        {
            payment = await _db.OrderPayments.AsNoTracking().FirstAsync(p => p.OrderId == orderId, cancellationToken);
            if (payment.Status == PaymentStatuses.Cancelled)
                return ToOrderView(order, payment, await _db.RefundRecords.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken));
            throw new PaymentOperationException(409, "Cancellation is already in progress.");
        }

        try
        {
            PaymentAuthorization voided;
            try
            {
                voided = await ExecutePayPal(
                    ct => _client.Payments.VoidPayment(
                        new VoidPaymentRequest
                        {
                            AuthorizationId = payment.AuthorizationId!,
                            Prefer = "return=representation",
                            PayPalRequestId = $"void-{payment.AuthorizationId}"
                        },
                        cancellationToken: ct),
                    cancellationToken);
            }
            catch (ApiException<VoidPaymentError> ex)
            {
                await ReleaseClaimAsync(claimKey, cancellationToken);
                if (ex.Error.TryGetError(out var err))
                {
                    if (err.Details?.Any(d => d.Issue.Contains("ALREADY_CAPTURED", StringComparison.OrdinalIgnoreCase) ||
                                              d.Issue.Contains("CAPTURED", StringComparison.OrdinalIgnoreCase)) == true)
                        throw new PaymentOperationException(409, "The payment has already been captured and cannot be cancelled; use the refunds endpoint.", "ALREADY_CAPTURED");
                    throw MapProviderError(ex.StatusCode, err.Name, err.Message, err.DebugId,
                        err.Details?.Select(d => d.Issue).ToArray(), "cancel payment");
                }
                if (ex.Error.TryGetNoContent(out var noContent))
                    throw new PaymentOperationException(502, $"PayPal could not cancel the payment (HTTP {(int)noContent.StatusCode}).", "PAYPAL_ERROR");
                throw MapRawFallback(ex.StatusCode, "cancel payment");
            }

            payment.AuthorizationStatus = (voided.Status ?? AuthorizationStatus.Voided).Value;
            payment.Status = PaymentStatuses.Cancelled;
            payment.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            await CompleteClaimAsync(claimKey, cancellationToken);
            _logger.LogInformation("Cancelled order {OrderId}: authorizationId={AuthorizationId} status={Status}",
                orderId, payment.AuthorizationId, payment.AuthorizationStatus);
            return ToOrderView(order, payment, await _db.RefundRecords.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken));
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseClaimAsync(claimKey, cancellationToken);
            throw new PaymentOperationException((int)ex.StatusCode >= 500 ? 502 : (int)ex.StatusCode,
                "PayPal returned a response that could not be processed.", "PAYPAL_RESPONSE_INVALID");
        }
        catch (SdkTimeoutException)
        {
            await SettleUnknownCancelAsync(payment, claimKey, cancellationToken);
            return await ReloadOrderViewAsync(orderId, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            await SettleUnknownCancelAsync(payment, claimKey, cancellationToken);
            return await ReloadOrderViewAsync(orderId, cancellationToken);
        }
        catch (AuthSchemeException)
        {
            await ReleaseClaimAsync(claimKey, cancellationToken);
            throw new PaymentOperationException(502, "PayPal credentials are not accepted.", "PAYPAL_AUTH_FAILED");
        }
        catch (PaymentOperationException)
        {
            throw;
        }
    }

    public async Task<RefundResult> RefundOrderAsync(
        int orderId,
        string callerId,
        bool isAdmin,
        decimal? amount,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new PaymentOperationException(400, "An idempotency key is required for refunds.", "IDEMPOTENCY_KEY_REQUIRED");

        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order is null || (!isAdmin && order.BuyerId != callerId))
            throw new PaymentOperationException(404, "Order not found.");

        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
        if (payment is null || payment.Status is not (PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded)
            || string.IsNullOrWhiteSpace(payment.CaptureId))
            throw new PaymentOperationException(409, "Only a fulfilled (captured) payment can be refunded.");

        var captured = payment.CapturedAmount ?? payment.Amount;
        var remaining = captured - payment.RefundedAmount;
        if (remaining <= 0)
            throw new PaymentOperationException(409, "The captured payment has already been fully refunded.");

        var refundAmount = amount ?? remaining;
        if (refundAmount <= 0)
            throw new PaymentOperationException(400, "Refund amount must be greater than zero.");
        if (refundAmount > remaining)
            throw new PaymentOperationException(422,
                $"Refund amount {FormatAmount(refundAmount)} exceeds the remaining refundable amount {FormatAmount(remaining)}.",
                "REFUND_EXCEEDS_CAPTURED");

        var claimKey = $"refund:{orderId}:{idempotencyKey}";
        var existingRefund = await _db.RefundRecords.FirstOrDefaultAsync(r => r.ClaimKey == claimKey, cancellationToken);
        if (existingRefund is not null)
        {
            if (!string.IsNullOrWhiteSpace(existingRefund.PayPalRefundId) && existingRefund.Status != "Unknown")
            {
                return BuildRefundResult(orderId, existingRefund, payment);
            }
            if (existingRefund.Status != "Unknown")
                throw new PaymentOperationException(409, "A refund with this idempotency key is already in progress.");
            existingRefund.Status = "Pending";
            existingRefund.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            if (!await TryClaimAsync(claimKey, "refund", orderId, cancellationToken))
            {
                var raced = await _db.RefundRecords.AsNoTracking().FirstOrDefaultAsync(r => r.ClaimKey == claimKey, cancellationToken);
                if (raced is not null && !string.IsNullOrWhiteSpace(raced.PayPalRefundId))
                {
                    var racedPayment = await _db.OrderPayments.AsNoTracking().FirstAsync(p => p.OrderId == orderId, cancellationToken);
                    return BuildRefundResult(orderId, raced, racedPayment);
                }
                throw new PaymentOperationException(409, "A refund with this idempotency key is already in progress.");
            }

            existingRefund = new RefundRecord
            {
                ClaimKey = claimKey,
                OrderId = orderId,
                IdempotencyKey = idempotencyKey,
                PayPalRequestId = "refund-" + Guid.NewGuid().ToString("N"),
                Amount = refundAmount,
                Currency = payment.Currency,
                Status = "Pending",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _db.RefundRecords.Add(existingRefund);
            await _db.SaveChangesAsync(cancellationToken);
        }

        try
        {
            if (string.IsNullOrWhiteSpace(existingRefund.PayPalRequestId))
            {
                existingRefund.PayPalRequestId = "refund-" + Guid.NewGuid().ToString("N");
                await _db.SaveChangesAsync(cancellationToken);
            }
            var paypalRequestId = existingRefund.PayPalRequestId;
            var refund = await ExecutePayPal(
                ct => _client.Payments.RefundCapturedPayment(
                    new RefundCapturedPaymentRequest
                    {
                        CaptureId = payment.CaptureId!,
                        Prefer = "return=representation",
                        PayPalRequestId = paypalRequestId,
                        Body = new RefundRequest
                        {
                            Amount = ToMoney(refundAmount),
                            InvoiceId = payment.InvoiceId ?? InvoiceIdFor(orderId)
                        }
                    },
                    cancellationToken: ct),
                cancellationToken);

            if (string.IsNullOrWhiteSpace(refund.Id))
                throw new PaymentOperationException(502, "PayPal did not return a refund id.", "PAYPAL_RESPONSE_INVALID");

            existingRefund.PayPalRefundId = refund.Id;
            existingRefund.Amount = ParseMoney(refund.Amount?.Value) ?? refundAmount;
            existingRefund.Status = (refund.Status ?? RefundStatus.Pending).Value;
            existingRefund.UpdatedAt = DateTimeOffset.UtcNow;

            payment.RefundedAmount += existingRefund.Amount;
            payment.Status = payment.RefundedAmount >= captured - 0.0001m
                ? PaymentStatuses.Refunded
                : PaymentStatuses.PartiallyRefunded;
            payment.CaptureStatus = payment.Status == PaymentStatuses.Refunded
                ? CaptureStatus.Refunded.Value
                : CaptureStatus.PartiallyRefunded.Value;
            payment.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            await CompleteClaimAsync(claimKey, cancellationToken);

            _logger.LogInformation(
                "Refunded order {OrderId}: refundId={RefundId} amount={Amount} {Currency} totalRefunded={Refunded}",
                orderId, existingRefund.PayPalRefundId, existingRefund.Amount, existingRefund.Currency, payment.RefundedAmount);
            return BuildRefundResult(orderId, existingRefund, payment);
        }
        catch (ApiException<RefundCapturedPaymentError> ex)
        {
            await ReleaseRefundClaimAsync(claimKey, existingRefund, cancellationToken);
            if (ex.Error.TryGetError(out var err))
                throw MapProviderError(ex.StatusCode, err.Name, err.Message, err.DebugId,
                    err.Details?.Select(d => d.Issue).ToArray(), "refund payment");
            if (ex.Error.TryGetNoContent(out var noContent))
                throw new PaymentOperationException(502, $"PayPal could not refund the payment (HTTP {(int)noContent.StatusCode}).", "PAYPAL_ERROR");
            throw MapRawFallback(ex.StatusCode, "refund payment");
        }
        catch (ResponseDeserializationException ex)
        {
            if (ex.StatusCode is System.Net.HttpStatusCode.OK or System.Net.HttpStatusCode.Created)
            {
                existingRefund.Status = "Unknown";
                existingRefund.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
                throw new PaymentOperationException(502, "PayPal refund outcome is unknown; retry with the same idempotency key.", "REFUND_OUTCOME_UNKNOWN");
            }
            await ReleaseRefundClaimAsync(claimKey, existingRefund, cancellationToken);
            throw new PaymentOperationException((int)ex.StatusCode >= 500 ? 502 : (int)ex.StatusCode,
                "PayPal returned a response that could not be processed.", "PAYPAL_RESPONSE_INVALID");
        }
        catch (SdkTimeoutException)
        {
            existingRefund.Status = "Unknown";
            existingRefund.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(502, "PayPal refund outcome is unknown; retry with the same idempotency key.", "REFUND_OUTCOME_UNKNOWN");
        }
        catch (SdkConnectionException)
        {
            existingRefund.Status = "Unknown";
            existingRefund.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            throw new PaymentOperationException(502, "PayPal refund outcome is unknown; retry with the same idempotency key.", "REFUND_OUTCOME_UNKNOWN");
        }
        catch (AuthSchemeException)
        {
            await ReleaseRefundClaimAsync(claimKey, existingRefund, cancellationToken);
            throw new PaymentOperationException(502, "PayPal credentials are not accepted.", "PAYPAL_AUTH_FAILED");
        }
        catch (PaymentOperationException)
        {
            await ReleaseRefundClaimAsync(claimKey, existingRefund, cancellationToken);
            throw;
        }
    }

    public async Task<ReconciliationReport> ReconcileAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        if (from > to)
            throw new PaymentOperationException(400, "'from' must be on or before 'to'.");

        var report = new ReconciliationReport { From = from, To = to };
        var paypalTransactions = new List<ReconciliationPayPalTransaction>();
        var start = from;
        while (start <= to)
        {
            var chunkEnd = start.AddDays(31);
            if (chunkEnd > to)
                chunkEnd = to;

            var page = 1;
            var chunkPages = 0;
            while (true)
            {
                var request = new SearchTransactionsRequest
                {
                    StartDate = FormatRfc3339(start),
                    EndDate = FormatRfc3339(chunkEnd),
                    Fields = "transaction_info",
                    BalanceAffectingRecordsOnly = "Y",
                    PageSize = ReconciliationPageSize,
                    Page = page
                };

                SearchResponse response;
                try
                {
                    response = await ExecutePayPal(
                        ct => _client.TransactionSearch.SearchTransactions(request, cancellationToken: ct),
                        cancellationToken,
                        TimeSpan.FromSeconds(60));
                }
                catch (ApiException<RawError> ex)
                {
                    var message = "PayPal could not return transactions.";
                    var rawText = string.Empty;
                    try
                    {
                        rawText = ex.Error.ReadAsString();
                        var parsed = ex.Error.ReadAsJson<Error>();
                        if (parsed is not null)
                            message = $"{parsed.Name}: {parsed.Message}";
                        else if (!string.IsNullOrWhiteSpace(rawText))
                            message = rawText;
                    }
                    catch
                    {
                        if (!string.IsNullOrWhiteSpace(rawText))
                            message = rawText;
                    }
                    var combined = message + " " + rawText;
                    if (combined.Contains("start date", StringComparison.OrdinalIgnoreCase) &&
                        combined.Contains("not available", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogWarning(
                            "PayPal transaction reporting has no data for requested start date {StartDate}; treating chunk as empty.",
                            FormatRfc3339(start));
                        break;
                    }
                    throw MapRawFallback(ex.StatusCode, "reconciliation", message);
                }
                catch (ResponseDeserializationException ex)
                {
                    throw new PaymentOperationException((int)ex.StatusCode >= 500 ? 502 : (int)ex.StatusCode,
                        "PayPal returned a transaction report that could not be processed.", "PAYPAL_RESPONSE_INVALID");
                }
                catch (SdkTimeoutException)
                {
                    throw new PaymentOperationException(504, "PayPal did not answer during reconciliation.", "PAYPAL_TIMEOUT");
                }
                catch (SdkConnectionException)
                {
                    throw new PaymentOperationException(502, "PayPal could not be reached during reconciliation.", "PAYPAL_UNREACHABLE");
                }
                catch (AuthSchemeException)
                {
                    throw new PaymentOperationException(502, "PayPal credentials are not accepted.", "PAYPAL_AUTH_FAILED");
                }

                report.PagesFetched++;
                chunkPages++;
                var details = response.TransactionDetails ?? [];
                foreach (var detail in details)
                {
                    var info = detail.TransactionInfo;
                    if (info is null)
                        continue;
                    paypalTransactions.Add(new ReconciliationPayPalTransaction
                    {
                        TransactionId = info.TransactionId,
                        ReferenceId = info.PaypalReferenceId,
                        ReferenceIdType = info.PaypalReferenceIdType?.Value,
                        EventCode = info.TransactionEventCode,
                        Status = info.TransactionStatus,
                        InitiationDate = info.TransactionInitiationDate,
                        Amount = ParseMoney(info.TransactionAmount?.Value),
                        Fee = ParseMoney(info.FeeAmount?.Value),
                        Currency = info.TransactionAmount?.CurrencyCode,
                        InvoiceId = info.InvoiceId,
                        CustomField = info.CustomField
                    });
                }

                var totalPages = response.TotalPages;
                if (totalPages.HasValue)
                {
                    if (page >= totalPages.Value)
                        break;
                }
                else if (details.Count < ReconciliationPageSize)
                {
                    break;
                }

                if (chunkPages >= MaxReconciliationPagesPerChunk)
                {
                    report.Truncated = true;
                    break;
                }
                page++;
            }

            if (chunkEnd >= to)
                break;
            start = chunkEnd.AddSeconds(1);
        }

        var allOrders = await _db.Orders.Include(o => o.OrderItems).ToListAsync(cancellationToken);
        var allPayments = await _db.OrderPayments.ToListAsync(cancellationToken);
        var allRefunds = await _db.RefundRecords.ToListAsync(cancellationToken);
        var paymentByOrder = allPayments.ToDictionary(p => p.OrderId);
        var orderById = allOrders.ToDictionary(o => o.Id);

        var eshopOrders = new List<ReconciliationEShopOrder>();
        foreach (var order in allOrders)
        {
            paymentByOrder.TryGetValue(order.Id, out var payment);
            var paymentInRange = payment is not null && payment.UpdatedAt >= from && payment.UpdatedAt <= to;
            var orderInRange = order.OrderDate >= from && order.OrderDate <= to;
            if (!orderInRange && !paymentInRange)
                continue;
            if (payment is null)
                continue;
            if (payment.Status is not (PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded))
                continue;
            eshopOrders.Add(new ReconciliationEShopOrder
            {
                OrderId = order.Id,
                BuyerId = order.BuyerId,
                Status = payment.Status,
                Amount = payment.CapturedAmount ?? payment.Amount,
                Currency = payment.Currency,
                PayPalOrderId = payment.PayPalOrderId,
                AuthorizationId = payment.AuthorizationId,
                CaptureId = payment.CaptureId,
                OrderDate = order.OrderDate,
                UpdatedAt = payment.UpdatedAt
            });
        }

        var idToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var payment in allPayments)
        {
            if (!string.IsNullOrWhiteSpace(payment.PayPalOrderId))
                idToOrder[payment.PayPalOrderId!] = payment.OrderId;
            if (!string.IsNullOrWhiteSpace(payment.AuthorizationId))
                idToOrder[payment.AuthorizationId!] = payment.OrderId;
            if (!string.IsNullOrWhiteSpace(payment.CaptureId))
                idToOrder[payment.CaptureId!] = payment.OrderId;
        }
        foreach (var refund in allRefunds)
        {
            if (!string.IsNullOrWhiteSpace(refund.PayPalRefundId))
                idToOrder[refund.PayPalRefundId!] = refund.OrderId;
        }

        var matchedOrderIds = new HashSet<int>();
        foreach (var tx in paypalTransactions)
        {
            int? matched = null;
            if (!string.IsNullOrWhiteSpace(tx.TransactionId) && idToOrder.TryGetValue(tx.TransactionId!, out var byTx))
                matched = byTx;
            else if (!string.IsNullOrWhiteSpace(tx.ReferenceId) && idToOrder.TryGetValue(tx.ReferenceId!, out var byRef))
                matched = byRef;
            else if (TryParseInvoiceOrderId(tx.InvoiceId, out var invoiceOrderId) && orderById.ContainsKey(invoiceOrderId))
                matched = invoiceOrderId;
            else if (TryParseInvoiceOrderId(tx.CustomField, out var customOrderId) && orderById.ContainsKey(customOrderId))
                matched = customOrderId;

            tx.MatchedOrderId = matched;
            tx.MatchStatus = matched.HasValue ? "Matched" : "PayPalOnly";
            if (matched.HasValue)
                matchedOrderIds.Add(matched.Value);
        }

        foreach (var e in eshopOrders)
            e.MatchStatus = matchedOrderIds.Contains(e.OrderId) ? "Matched" : "EShopOnly";

        report.PayPalTransactions = paypalTransactions;
        report.EShopOrders = eshopOrders;
        report.PayPalOnly = paypalTransactions.Where(t => t.MatchedOrderId is null).ToList();
        report.EShopOnly = eshopOrders.Where(o => o.MatchStatus == "EShopOnly").ToList();
        return report;
    }

    private async Task RenewAuthorizationAsync(OrderPayment payment, int orderId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payment.AuthorizationId))
            throw new PaymentOperationException(409,
                "The payment has no authorization to renew. The shopper must authorize a new payment before fulfilment.",
                "AUTHORIZATION_CANNOT_BE_RENEWED");
        try
        {
            var renewed = await ExecutePayPal(
                ct => _client.Payments.ReauthorizePayment(
                    new ReauthorizePaymentRequest
                    {
                        AuthorizationId = payment.AuthorizationId!,
                        Prefer = "return=representation",
                        PayPalRequestId = $"reauthorize-{payment.AuthorizationId}",
                        Body = new ReauthorizeRequest { Amount = ToMoney(payment.Amount) }
                    },
                    cancellationToken: ct),
                cancellationToken);

            if (!string.IsNullOrWhiteSpace(renewed.Id))
                payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = (renewed.Status ?? AuthorizationStatus.Created).Value;
            payment.AuthorizationExpiresAt = ParsePayPalDate(renewed.ExpirationTime);
            payment.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Renewed authorization for order {OrderId}: authorizationId={AuthorizationId} expires={Expires}",
                orderId, payment.AuthorizationId, payment.AuthorizationExpiresAt);
        }
        catch (ApiException<ReauthorizePaymentError> ex)
        {
            if (ex.Error.TryGetError(out var err))
            {
                var detail = err.Details is null ? string.Empty : string.Join("; ", err.Details.Select(d => d.Issue));
                throw new PaymentOperationException(409,
                    $"The authorization for order {orderId} has expired and could not be renewed ({err.Name}{(string.IsNullOrWhiteSpace(detail) ? string.Empty : ": " + detail)}). The shopper must authorize a new payment before fulfilment.",
                    "AUTHORIZATION_CANNOT_BE_RENEWED");
            }
            if (ex.Error.TryGetNoContent(out var noContent))
                throw new PaymentOperationException(502,
                    $"PayPal could not renew the authorization for order {orderId} (HTTP {(int)noContent.StatusCode}). Retry fulfilment or collect a new payment.",
                    "PAYPAL_ERROR");
            throw MapRawFallback(ex.StatusCode, "renew authorization");
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PaymentOperationException((int)ex.StatusCode >= 500 ? 502 : (int)ex.StatusCode,
                $"PayPal returned an unreadable response while renewing the authorization for order {orderId}. Collect a new payment before fulfilment.",
                "AUTHORIZATION_CANNOT_BE_RENEWED");
        }
        catch (SdkTimeoutException)
        {
            throw new PaymentOperationException(504,
                $"PayPal timed out while renewing the authorization for order {orderId}. Retry fulfilment.",
                "PAYPAL_TIMEOUT");
        }
        catch (SdkConnectionException)
        {
            throw new PaymentOperationException(502,
                $"PayPal could not be reached while renewing the authorization for order {orderId}. Retry fulfilment.",
                "PAYPAL_UNREACHABLE");
        }
        catch (AuthSchemeException)
        {
            throw new PaymentOperationException(502, "PayPal credentials are not accepted.", "PAYPAL_AUTH_FAILED");
        }
    }

    private async Task<CapturedPayment> CaptureAsync(OrderPayment payment, int orderId, CancellationToken cancellationToken)
    {
        try
        {
            return await ExecutePayPal(
                ct => _client.Payments.CaptureAuthorizedPayment(
                    new CaptureAuthorizedPaymentRequest
                    {
                        AuthorizationId = payment.AuthorizationId!,
                        Prefer = "return=representation",
                        PayPalRequestId = $"capture-{payment.AuthorizationId}",
                        Body = new CaptureRequest
                        {
                            Amount = ToMoney(payment.Amount),
                            InvoiceId = payment.InvoiceId ?? InvoiceIdFor(orderId),
                            FinalCapture = true
                        }
                    },
                    cancellationToken: ct),
                cancellationToken);
        }
        catch (ApiException<CaptureAuthorizedPaymentError> ex)
        {
            if (ex.Error.TryGetError(out var err))
            {
                if (LooksLikeStaleAuthorization(err))
                    throw new AuthorizationStaleException(err.Message);
                throw MapProviderError(ex.StatusCode, err.Name, err.Message, err.DebugId,
                    err.Details?.Select(d => d.Issue).ToArray(), "capture payment");
            }
            if (ex.Error.TryGetNoContent(out var noContent))
                throw new PaymentOperationException(502, $"PayPal could not capture the payment (HTTP {(int)noContent.StatusCode}).", "PAYPAL_ERROR");
            throw MapRawFallback(ex.StatusCode, "capture payment");
        }
    }

    private async Task SettleUnknownPayAsync(
        EShopOrder order,
        OrderPayment payment,
        string? paypalOrderId,
        string? authorizationId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(authorizationId))
            {
                var auth = await ExecutePayPal(
                    ct => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId! }, cancellationToken: ct),
                    cancellationToken);
                if (auth.Id is not null && auth.Status is not null && auth.Status != AuthorizationStatus.Denied)
                {
                    payment.PayPalOrderId = paypalOrderId;
                    payment.AuthorizationId = auth.Id;
                    payment.AuthorizationStatus = auth.Status.Value;
                    payment.AuthorizationExpiresAt = ParsePayPalDate(auth.ExpirationTime);
                    payment.Status = PaymentStatuses.Authorized;
                    payment.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(cancellationToken);
                    return;
                }
            }
            if (!string.IsNullOrWhiteSpace(paypalOrderId))
            {
                var paypalOrder = await ExecutePayPal(
                    ct => _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId! }, cancellationToken: ct),
                    cancellationToken);
                var auth = ExtractAuthorization(paypalOrder);
                if (auth?.Id is not null)
                {
                    payment.PayPalOrderId = paypalOrderId;
                    payment.PayPalOrderStatus = (paypalOrder.Status ?? OrderStatus.Created).Value;
                    payment.AuthorizationId = auth.Id;
                    payment.AuthorizationStatus = (auth.Status ?? AuthorizationStatus.Created).Value;
                    payment.AuthorizationExpiresAt = ParsePayPalDate(auth.ExpirationTime);
                    payment.Status = PaymentStatuses.Authorized;
                    payment.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(cancellationToken);
                    return;
                }
                payment.PayPalOrderId = paypalOrderId;
                payment.PayPalOrderStatus = (paypalOrder.Status ?? OrderStatus.Created).Value;
                await _db.SaveChangesAsync(cancellationToken);
            }
            throw new PaymentOperationException(502, "Payment outcome is unknown; check the order payment state before retrying.", "PAYMENT_OUTCOME_UNKNOWN");
        }
        catch (PaymentOperationException)
        {
            throw;
        }
        catch (SdkException)
        {
            throw new PaymentOperationException(502, "Payment outcome is unknown; check the order payment state before retrying.", "PAYMENT_OUTCOME_UNKNOWN");
        }
    }

    private async Task SettleUnknownFulfilAsync(EShopOrder order, OrderPayment payment, string claimKey, CancellationToken cancellationToken)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                var auth = await ExecutePayPal(
                    ct => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = payment.AuthorizationId! }, cancellationToken: ct),
                    cancellationToken);
                if (auth.Status == AuthorizationStatus.Captured)
                {
                    if (string.IsNullOrWhiteSpace(payment.CaptureId) && !string.IsNullOrWhiteSpace(payment.PayPalOrderId))
                    {
                        var paypalOrder = await ExecutePayPal(
                            ct => _client.Orders.GetOrder(new GetOrderRequest { Id = payment.PayPalOrderId! }, cancellationToken: ct),
                            cancellationToken);
                        var capture = paypalOrder.PurchaseUnits?
                            .SelectMany(u => u.Payments?.Captures ?? [])
                            .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Id));
                        if (capture is not null)
                        {
                            payment.CaptureId = capture.Id;
                            payment.CaptureStatus = (capture.Status ?? CaptureStatus.Completed).Value;
                            payment.AuthorizationStatus = AuthorizationStatus.Captured.Value;
                            payment.CapturedAmount = ParseMoney(capture.Amount?.Value) ?? payment.Amount;
                            var breakdown = capture.SellerReceivableBreakdown;
                            payment.FeeAmount = ParseMoney(breakdown?.PaypalFee?.Value);
                            payment.NetAmount = ParseMoney(breakdown?.NetAmount?.Value);
                            if (payment.NetAmount is null && payment.FeeAmount is not null && payment.CapturedAmount is not null)
                                payment.NetAmount = payment.CapturedAmount - payment.FeeAmount;
                            payment.Status = PaymentStatuses.Captured;
                            payment.UpdatedAt = DateTimeOffset.UtcNow;
                            await _db.SaveChangesAsync(cancellationToken);
                            await CompleteClaimAsync(claimKey, cancellationToken);
                            return;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(payment.CaptureId))
                    {
                        var captured = await ExecutePayPal(
                            ct => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = payment.CaptureId! }, cancellationToken: ct),
                            cancellationToken);
                        ApplyCapturedPayment(payment, captured);
                        await _db.SaveChangesAsync(cancellationToken);
                        await CompleteClaimAsync(claimKey, cancellationToken);
                        return;
                    }
                }
                if (auth.Status is not null && (auth.Status == AuthorizationStatus.Created || auth.Status == AuthorizationStatus.Pending))
                {
                    await ReleaseClaimAsync(claimKey, cancellationToken);
                    throw new PaymentOperationException(502, "The capture did not complete at PayPal; retry fulfilment.", "CAPTURE_NOT_COMPLETED");
                }
                if (auth.Status is not null && (auth.Status == AuthorizationStatus.Voided || auth.Status == AuthorizationStatus.Denied))
                {
                    await ReleaseClaimAsync(claimKey, cancellationToken);
                    throw new PaymentOperationException(409, "The authorization is no longer capturable. The shopper must authorize a new payment.", "AUTHORIZATION_CANNOT_BE_CAPTURED");
                }
            }
            throw new PaymentOperationException(502, "Fulfilment outcome is unknown; check the order payment state before retrying.", "FULFIL_OUTCOME_UNKNOWN");
        }
        catch (PaymentOperationException)
        {
            throw;
        }
        catch (SdkException)
        {
            throw new PaymentOperationException(502, "Fulfilment outcome is unknown; check the order payment state before retrying.", "FULFIL_OUTCOME_UNKNOWN");
        }
    }

    private async Task SettleUnknownCancelAsync(OrderPayment payment, string claimKey, CancellationToken cancellationToken)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(payment.AuthorizationId))
            {
                var auth = await ExecutePayPal(
                    ct => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = payment.AuthorizationId! }, cancellationToken: ct),
                    cancellationToken);
                payment.AuthorizationStatus = (auth.Status ?? AuthorizationStatus.Voided).Value;
                if (auth.Status == AuthorizationStatus.Voided)
                {
                    payment.Status = PaymentStatuses.Cancelled;
                    payment.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(cancellationToken);
                    await CompleteClaimAsync(claimKey, cancellationToken);
                    return;
                }
                if (auth.Status == AuthorizationStatus.Captured)
                {
                    await ReleaseClaimAsync(claimKey, cancellationToken);
                    throw new PaymentOperationException(409, "The payment was captured and cannot be cancelled; use the refunds endpoint.", "ALREADY_CAPTURED");
                }
                if (auth.Status is not null && (auth.Status == AuthorizationStatus.Created || auth.Status == AuthorizationStatus.Pending))
                {
                    await ReleaseClaimAsync(claimKey, cancellationToken);
                    throw new PaymentOperationException(502, "Cancellation did not complete at PayPal; retry cancellation.", "CANCEL_NOT_COMPLETED");
                }
            }
            throw new PaymentOperationException(502, "Cancellation outcome is unknown; check the order payment state before retrying.", "CANCEL_OUTCOME_UNKNOWN");
        }
        catch (PaymentOperationException)
        {
            throw;
        }
        catch (SdkException)
        {
            throw new PaymentOperationException(502, "Cancellation outcome is unknown; check the order payment state before retrying.", "CANCEL_OUTCOME_UNKNOWN");
        }
    }

    private async Task<SavedCardView?> TrySettleSavedCardAsync(
        string buyerId,
        string number,
        string expiry,
        CancellationToken cancellationToken)
    {
        try
        {
            var customerId = CustomerIdFor(buyerId);
            for (var page = 1; page <= 10; page++)
            {
                var list = await ExecutePayPal(
                    ct => _client.Vault.ListCustomerPaymentTokens(
                        new ListCustomerPaymentTokensRequest
                        {
                            CustomerId = customerId,
                            Page = page,
                            PageSize = 5,
                            TotalRequired = true
                        },
                        cancellationToken: ct),
                    cancellationToken);
                var tokens = list.PaymentTokens ?? [];
                foreach (var token in tokens)
                {
                    if (string.IsNullOrWhiteSpace(token.Id))
                        continue;
                    var exists = await _db.SavedPaymentMethods.AnyAsync(m => m.PayPalPaymentTokenId == token.Id, cancellationToken);
                    if (exists)
                        continue;
                    var card = token.PaymentSource?.Card;
                    var last4 = card?.LastDigits ?? number[^4..];
                    if (card is not null && card.LastDigits is not null && card.LastDigits != number[^4..])
                        continue;
                    var entity = new SavedPaymentMethod
                    {
                        BuyerId = buyerId,
                        PayPalPaymentTokenId = token.Id,
                        Brand = card?.Brand?.Value,
                        LastDigits = last4,
                        Expiry = card?.Expiry ?? expiry,
                        CardholderName = card?.Name,
                        CardType = card?.Type?.Value,
                        CreatedAt = DateTimeOffset.UtcNow
                    };
                    _db.SavedPaymentMethods.Add(entity);
                    await _db.SaveChangesAsync(cancellationToken);
                    return ToSavedCardView(entity);
                }
                if (list.TotalPages.HasValue && page >= list.TotalPages.Value)
                    break;
                if (tokens.Count < 5)
                    break;
            }
        }
        catch (SdkException)
        {
            // Settlement failed; caller still receives a clear unreachable/unknown error.
        }
        return null;
    }

    private void ApplyCapturedPayment(OrderPayment payment, CapturedPayment captured)
    {
        if (!string.IsNullOrWhiteSpace(captured.Id))
            payment.CaptureId = captured.Id;
        payment.CaptureStatus = (captured.Status ?? CaptureStatus.Completed).Value;
        payment.AuthorizationStatus = AuthorizationStatus.Captured.Value;
        payment.CapturedAmount = ParseMoney(captured.Amount?.Value) ?? payment.Amount;
        var breakdown = captured.SellerReceivableBreakdown;
        payment.FeeAmount = ParseMoney(breakdown?.PaypalFee?.Value);
        payment.NetAmount = ParseMoney(breakdown?.NetAmount?.Value);
        if (payment.NetAmount is null && payment.FeeAmount is not null && payment.CapturedAmount is not null)
            payment.NetAmount = payment.CapturedAmount - payment.FeeAmount;
        payment.Status = PaymentStatuses.Captured;
        payment.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private async Task ReleasePaymentClaimAsync(OrderPayment payment, CancellationToken cancellationToken)
    {
        try
        {
            _db.Entry(payment).State = EntityState.Deleted;
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // Best-effort release; the original provider error is what the caller needs.
        }
    }

    private async Task<bool> TryClaimAsync(string claimKey, string operation, int orderId, CancellationToken cancellationToken)
    {
        var claim = new PaymentOperationClaim
        {
            ClaimKey = claimKey,
            Operation = operation,
            OrderId = orderId,
            Status = ClaimStatuses.InProgress,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.PaymentOperationClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch (InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task CompleteClaimAsync(string claimKey, CancellationToken cancellationToken)
    {
        var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.ClaimKey == claimKey, cancellationToken);
        if (claim is null)
            return;
        claim.Status = ClaimStatuses.Completed;
        claim.CompletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseClaimAsync(string claimKey, CancellationToken cancellationToken)
    {
        var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.ClaimKey == claimKey, cancellationToken);
        if (claim is null)
            return;
        _db.PaymentOperationClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseRefundClaimAsync(string claimKey, RefundRecord record, CancellationToken cancellationToken)
    {
        var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.ClaimKey == claimKey, cancellationToken);
        if (claim is not null)
            _db.PaymentOperationClaims.Remove(claim);
        var tracked = _db.RefundRecords.Local.FirstOrDefault(r => r.ClaimKey == claimKey);
        if (tracked is not null)
            _db.RefundRecords.Remove(tracked);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task<OrderView> ReloadOrderViewAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstAsync(o => o.Id == orderId, cancellationToken);
        var payment = await _db.OrderPayments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == orderId, cancellationToken);
        var refunds = await _db.RefundRecords.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken);
        return ToOrderView(order, payment, refunds);
    }

    private async Task<T> ExecutePayPal<T>(
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken,
        TimeSpan? totalBudget = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(totalBudget ?? TimeSpan.FromSeconds(30));
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PaymentOperationException(504, "PayPal request exceeded the total timeout budget.", "PAYPAL_TIMEOUT");
        }
    }

    private async Task ExecutePayPal(
        Func<CancellationToken, Task> call,
        CancellationToken cancellationToken,
        TimeSpan? totalBudget = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(totalBudget ?? TimeSpan.FromSeconds(30));
        try
        {
            await call(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PaymentOperationException(504, "PayPal request exceeded the total timeout budget.", "PAYPAL_TIMEOUT");
        }
    }

    private static AuthorizationWithAdditionalData? ExtractAuthorization(PayPalOrder order)
    {
        return order.PurchaseUnits?
            .SelectMany(u => u.Payments?.Authorizations ?? [])
            .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Id));
    }

    private static AuthorizationWithAdditionalData? ExtractAuthorization(OrderAuthorizeResponse response)
    {
        return response.PurchaseUnits?
            .SelectMany(u => u.Payments?.Authorizations ?? [])
            .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Id));
    }

    private static bool IsPayerActionRequired(OrderStatus? status) =>
        status is not null && status == OrderStatus.PayerActionRequired;

    private static bool IsApprovedOrCompleted(OrderStatus? status) =>
        status is not null && (status == OrderStatus.Approved || status == OrderStatus.Completed);

    private static bool LooksLikePayerAction(Error error)
    {
        if (error.Name.Contains("PAYER_ACTION", StringComparison.OrdinalIgnoreCase))
            return true;
        if (error.Message.Contains("PAYER_ACTION", StringComparison.OrdinalIgnoreCase) ||
            error.Message.Contains("APPROVAL", StringComparison.OrdinalIgnoreCase) ||
            error.Message.Contains("3DS", StringComparison.OrdinalIgnoreCase))
            return true;
        if (error.Details is null)
            return false;
        return error.Details.Any(d =>
            d.Issue.Contains("PAYER_ACTION", StringComparison.OrdinalIgnoreCase) ||
            d.Issue.Contains("APPROVAL", StringComparison.OrdinalIgnoreCase) ||
            d.Issue.Contains("3DS", StringComparison.OrdinalIgnoreCase) ||
            (d.Issue.Contains("AUTHENTICATION", StringComparison.OrdinalIgnoreCase) && d.Issue.Contains("REQUIRED", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool LooksLikeStaleAuthorization(Error error)
    {
        if (error.Name.Contains("AUTHORIZATION", StringComparison.OrdinalIgnoreCase) &&
            (error.Name.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) || error.Name.Contains("VOIDED", StringComparison.OrdinalIgnoreCase)))
            return true;
        if ((error.Message.Contains("expired", StringComparison.OrdinalIgnoreCase) ||
             error.Message.Contains("voided", StringComparison.OrdinalIgnoreCase)) &&
            error.Message.Contains("authorization", StringComparison.OrdinalIgnoreCase))
            return true;
        if (error.Details is null)
            return false;
        return error.Details.Any(d =>
            d.Issue.Contains("AUTHORIZATION_EXPIRED", StringComparison.OrdinalIgnoreCase) ||
            d.Issue.Contains("AUTHORIZATION_VOIDED", StringComparison.OrdinalIgnoreCase) ||
            d.Issue.Contains("EXPIRED_AUTHORIZATION", StringComparison.OrdinalIgnoreCase) ||
            (d.Issue.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) && d.Issue.Contains("AUTH", StringComparison.OrdinalIgnoreCase)));
    }

    private PaymentOperationException MapProviderError(
        System.Net.HttpStatusCode statusCode,
        string? name,
        string? message,
        string? debugId,
        IReadOnlyCollection<string>? issues,
        string action)
    {
        var issueText = issues is { Count: > 0 } ? $" [{string.Join(", ", issues)}]" : string.Empty;
        var detail = $"{name ?? "PayPalError"}: {message ?? "request rejected"}{issueText}";
        _logger.LogWarning("PayPal {Action} failed: status={Status} error={Error} debugId={DebugId}",
            action, (int)statusCode, detail, debugId);
        var mappedStatus = MapProviderStatus(statusCode);
        return new PaymentOperationException(mappedStatus, $"PayPal could not {action}: {detail}", "PAYPAL_ERROR");
    }

    private PaymentOperationException MapRawFallback(System.Net.HttpStatusCode statusCode, string action, string? message = null)
    {
        _logger.LogWarning("PayPal {Action} failed: status={Status}", action, (int)statusCode);
        var mappedStatus = MapProviderStatus(statusCode);
        return new PaymentOperationException(mappedStatus,
            message ?? $"PayPal could not {action} (HTTP {(int)statusCode}).", "PAYPAL_ERROR");
    }

    private static int MapProviderStatus(System.Net.HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        if (code is 400 or 422 or 404 or 409)
            return code;
        if (code is 401 or 403)
            return 502;
        if (code == 429)
            return 503;
        if (code >= 500)
            return 502;
        return 502;
    }

    private static string FormatAmount(decimal amount) =>
        amount.ToString("0.00", CultureInfo.InvariantCulture);

    private Money ToMoney(decimal amount) =>
        new() { CurrencyCode = _options.Currency, Value = FormatAmount(amount) };

    private static decimal? ParseMoney(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var result) ? result : null;

    private static DateTimeOffset? ParsePayPalDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var result)
            ? result
            : null;

    private static string FormatRfc3339(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static string NormalizeCardNumber(string? number)
    {
        var digits = new string((number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length is < 13 or > 19)
            throw new PaymentOperationException(400, "Card number must contain 13 to 19 digits.");
        return digits;
    }

    private static string NormalizeSecurityCode(string? code)
    {
        var digits = new string((code ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length is < 3 or > 4)
            throw new PaymentOperationException(400, "Card security code must contain 3 or 4 digits.");
        return digits;
    }

    private static string NormalizeExpiry(string? expiry)
    {
        var text = (expiry ?? string.Empty).Trim();
        int year;
        int month;
        if (text.Length == 7 && text[4] == '-' &&
            int.TryParse(text[..4], out year) && int.TryParse(text[5..], out month))
        {
            // YYYY-MM
        }
        else if (text.Contains('/') || text.Contains('-'))
        {
            var parts = text.Split(['/', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !int.TryParse(parts[0], out month) || !int.TryParse(parts[1], out year))
                throw new PaymentOperationException(400, "Card expiry must be YYYY-MM or MM/YY(YY).");
            if (year < 100)
                year += 2000;
        }
        else
        {
            throw new PaymentOperationException(400, "Card expiry must be YYYY-MM or MM/YY(YY).");
        }

        if (month is < 1 or > 12 || year is < 2000 or > 2099)
            throw new PaymentOperationException(400, "Card expiry is not a valid year and month.");

        var now = DateTimeOffset.UtcNow;
        if (year < now.Year || (year == now.Year && month < now.Month))
            throw new PaymentOperationException(400, "Card expiry must be in the future.");

        return $"{year:D4}-{month:D2}";
    }

    private static PayPalServerSdk.Models.Address ToPayPalAddress(CardAddress? address)
    {
        return new PayPalServerSdk.Models.Address
        {
            AddressLine1 = string.IsNullOrWhiteSpace(address?.AddressLine1) ? "123 Main St." : address!.AddressLine1,
            AddressLine2 = address?.AddressLine2,
            AdminArea1 = string.IsNullOrWhiteSpace(address?.AdminArea1) ? "OH" : address!.AdminArea1,
            AdminArea2 = string.IsNullOrWhiteSpace(address?.AdminArea2) ? "Kent" : address!.AdminArea2,
            PostalCode = string.IsNullOrWhiteSpace(address?.PostalCode) ? "44240" : address!.PostalCode,
            CountryCode = string.IsNullOrWhiteSpace(address?.CountryCode) ? "US" : address!.CountryCode!.ToUpperInvariant()
        };
    }

    private static string CustomerIdFor(string buyerId)
    {
        var hash = Sha256Hex(buyerId);
        return "cust_" + hash[..24];
    }

    private static string Sha256Hex(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string InvoiceIdFor(int orderId) => $"ES-{orderId}-{Guid.NewGuid():N}";

    private static bool TryParseInvoiceOrderId(string? value, out int orderId)
    {
        orderId = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var text = value.Trim();
        if (text.StartsWith("ES-", StringComparison.OrdinalIgnoreCase))
            text = text[3..];
        var dash = text.IndexOf('-');
        if (dash >= 0)
            text = text[..dash];
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out orderId);
    }

    private static SavedCardView ToSavedCardView(SavedPaymentMethod entity) => new()
    {
        PaymentMethodId = entity.Id,
        Brand = entity.Brand,
        LastDigits = entity.LastDigits,
        Expiry = entity.Expiry,
        CardholderName = entity.CardholderName,
        CardType = entity.CardType,
        CreatedAt = entity.CreatedAt
    };

    private OrderView ToOrderView(EShopOrder order, OrderPayment? payment, IReadOnlyCollection<RefundRecord> refunds)
    {
        var view = new OrderView
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = payment?.Currency ?? _options.Currency,
            Status = payment?.Status ?? PaymentStatuses.AwaitingPayment,
            Items = order.OrderItems.Select(i => new OrderLineView
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Units = i.Units
            }).ToList()
        };
        if (payment is not null)
        {
            var captured = payment.CapturedAmount ?? payment.Amount;
            var remaining = payment.Status is PaymentStatuses.Captured or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded
                ? Math.Max(0, captured - payment.RefundedAmount)
                : (decimal?)null;
            view.Payment = new PaymentView
            {
                Status = payment.Status,
                Amount = payment.Amount,
                Currency = payment.Currency,
                PayPalOrderId = payment.PayPalOrderId,
                PayPalOrderStatus = payment.PayPalOrderStatus,
                AuthorizationId = payment.AuthorizationId,
                AuthorizationStatus = payment.AuthorizationStatus,
                AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
                CaptureId = payment.CaptureId,
                CaptureStatus = payment.CaptureStatus,
                CapturedAmount = payment.CapturedAmount,
                FeeAmount = payment.FeeAmount,
                NetAmount = payment.NetAmount,
                RefundedAmount = payment.RefundedAmount,
                RemainingRefundableAmount = remaining,
                Refunds = refunds.OrderBy(r => r.CreatedAt).Select(r => new RefundView
                {
                    RefundId = r.PayPalRefundId ?? string.Empty,
                    Amount = r.Amount,
                    Currency = r.Currency,
                    Status = r.Status,
                    IdempotencyKey = r.IdempotencyKey,
                    CreatedAt = r.CreatedAt
                }).ToList()
            };
        }
        return view;
    }

    private static RefundResult BuildRefundResult(int orderId, RefundRecord refund, OrderPayment payment)
    {
        var captured = payment.CapturedAmount ?? payment.Amount;
        return new RefundResult
        {
            OrderId = orderId,
            RefundId = refund.PayPalRefundId ?? string.Empty,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            RefundedTotal = payment.RefundedAmount,
            RemainingRefundableAmount = Math.Max(0, captured - payment.RefundedAmount),
            Payment = new PaymentView
            {
                Status = payment.Status,
                Amount = payment.Amount,
                Currency = payment.Currency,
                PayPalOrderId = payment.PayPalOrderId,
                PayPalOrderStatus = payment.PayPalOrderStatus,
                AuthorizationId = payment.AuthorizationId,
                AuthorizationStatus = payment.AuthorizationStatus,
                AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
                CaptureId = payment.CaptureId,
                CaptureStatus = payment.CaptureStatus,
                CapturedAmount = payment.CapturedAmount,
                FeeAmount = payment.FeeAmount,
                NetAmount = payment.NetAmount,
                RefundedAmount = payment.RefundedAmount,
                RemainingRefundableAmount = Math.Max(0, captured - payment.RefundedAmount)
            }
        };
    }

    private sealed class AuthorizationStaleException : Exception
    {
        public AuthorizationStaleException(string message) : base(message) { }
    }
}
