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
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using EshopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using EshopOrderStatus = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.OrderStatus;
using SdkOrder = PayPalServerSdk.Models.Order;
using SdkAddress = PayPalServerSdk.Models.Address;
using EshopAddress = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalSettings _settings;
    private readonly PayPalCaller _caller;
    private readonly Converge _converge;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalServerSdkClient paypal, PayPalSettings settings, PayPalCaller caller,
        Converge converge, IUriComposer uriComposer, ILogger<PaymentService> logger)
    {
        _db = db; _paypal = paypal; _settings = settings; _caller = caller;
        _converge = converge; _uriComposer = uriComposer; _logger = logger;
    }

    // ---------------------------------------------------------------- orders

    public async Task<int> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLineInput> lines, CancellationToken ct)
    {
        if (lines.Count == 0) throw new PaymentRuleException(HttpStatusCode.BadRequest, "An order needs at least one item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 100))
            throw new PaymentRuleException(HttpStatusCode.BadRequest, "Quantity must be between 1 and 100.");

        var wanted = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = wanted.Keys.ToList();
        var items = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        if (items.Count != ids.Count)
            throw new PaymentRuleException(HttpStatusCode.UnprocessableEntity,
                "Unknown catalog item id(s): " + string.Join(", ", ids.Except(items.Select(i => i.Id))));

        var orderItems = items.Select(i => new OrderItem(
            new CatalogItemOrdered(i.Id, i.Name, _uriComposer.ComposePicUri(i.PictureUri)), i.Price, wanted[i.Id])).ToList();
        var order = new EshopOrder(buyerId, new EshopAddress("N/A", "N/A", "N/A", "N/A", "N/A"), orderItems);
        order.SetStatus(EshopOrderStatus.AwaitingPayment);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return order.Id;
    }

    public async Task<List<OrderDto>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems)
            .Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds)
            .Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o =>
        {
            var p = payments.FirstOrDefault(x => x.OrderId == o.Id);
            return new OrderDto
            {
                OrderId = o.Id,
                Status = o.Status.ToString(),
                OrderDate = o.OrderDate,
                Total = _settings.Round(o.Total()),
                Currency = p?.Currency ?? _settings.CurrencyCode,
                Items = o.OrderItems.Select(i => new OrderLineDto
                {
                    CatalogItemId = i.ItemOrdered.CatalogItemId,
                    ProductName = i.ItemOrdered.ProductName,
                    UnitPrice = i.UnitPrice,
                    Units = i.Units
                }).ToList(),
                Payment = p is { AuthorizationId: not null } ? ToDto(p, o.Status) : null
            };
        }).ToList();
    }

    // ---------------------------------------------------------------- pay (authorize)

    public async Task<PaymentDto> PayAsync(string buyerId, int orderId, CardInput? card, int? paymentMethodId)
    {
        using var budget = PayPalServiceCollectionExtensions.Budget();
        var ct = budget.Token;

        await LoadOrderAsync(orderId, buyerId, ct);
        SavedPaymentMethod? saved = null;
        if (paymentMethodId is not null)
        {
            saved = await _db.SavedPaymentMethods.AsNoTracking().FirstOrDefaultAsync(
                m => m.Id == paymentMethodId && m.OwnerId == buyerId && m.DeletedAt == null, ct)
                ?? throw new PaymentRuleException(HttpStatusCode.NotFound, "Saved card not found.");
        }
        else if (card is null || !card.IsComplete)
        {
            throw new PaymentRuleException(HttpStatusCode.BadRequest, "Provide card details (number, expiry, securityCode) or a paymentMethodId.");
        }

        return await _converge.Once($"pay-{orderId}",
            c => FindAuthorizationAsync(orderId, c),
            c => AuthorizeAsync(orderId, buyerId, card, saved, c),
            ct);
    }

    private async Task<PaymentDto?> FindAuthorizationAsync(int orderId, CancellationToken ct)
    {
        var payment = await _db.Payments.AsNoTracking().Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment is null) return null;
        var status = await _db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.Status).FirstAsync(ct);
        if (payment.AuthorizationId is not null) return ToDto(payment, status);

        // An earlier attempt created the PayPal order and then lost the answer: ask PayPal what it holds.
        if (payment.PayPalOrderId is not null)
        {
            try
            {
                var existing = await _caller.Run("GetOrder", () => _paypal.Orders.GetOrder(
                    new GetOrderRequest { Id = payment.PayPalOrderId }, cancellationToken: ct));
                var auth = existing.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
                if (auth?.Id is not null && !IsDenied(auth.Status))
                {
                    var tracked = await _db.Payments.Include(p => p.Refunds).FirstAsync(p => p.OrderId == orderId, ct);
                    var order = await _db.Orders.FirstAsync(o => o.Id == orderId, ct);
                    RecordAuthorization(tracked, auth.Id, auth.Status, auth.ExpirationTime, auth.UpdateTime ?? auth.CreateTime);
                    order.SetStatus(EshopOrderStatus.Authorized);
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return ToDto(tracked, order.Status);
                }
            }
            catch (PayPalGatewayException) { /* nothing provable: fall through to a fresh write */ }
        }
        return null;
    }

    private async Task<PaymentDto> AuthorizeAsync(int orderId, string buyerId, CardInput? card, SavedPaymentMethod? saved, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, buyerId, ct, track: true);
        if (order.Status != EshopOrderStatus.AwaitingPayment)
            throw new PaymentRuleException(HttpStatusCode.Conflict, $"Order is {order.Status}; it can only be paid while awaiting payment.");

        var payment = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment is null)
        {
            payment = new Payment { OrderId = orderId, Reference = $"eshop-{orderId}-{Guid.NewGuid():N}"[..22], Currency = _settings.CurrencyCode, Amount = _settings.Round(order.Total()) };
            _db.Payments.Add(payment);
        }
        if (payment.Amount <= 0) throw new PaymentRuleException(HttpStatusCode.UnprocessableEntity, "Order total must be greater than zero.");
        var amount = _settings.Format(payment.Amount);
        var keyBase = $"{payment.Reference}-a{payment.Attempts}";

        var created = await _caller.Run<SdkOrder, CreateOrderError>("CreateOrder", () => _paypal.Orders.CreateOrder(new CreateOrderRequest
        {
            PayPalRequestId = keyBase + "-create",
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest
                    {
                        ReferenceId = $"order-{orderId}",
                        InvoiceId = keyBase,
                        CustomId = payment.Reference,
                        Amount = new AmountWithBreakdown { CurrencyCode = payment.Currency, Value = amount }
                    }
                ]
            }
        }, cancellationToken: ct), PayPalCaller.Describe);
        payment.PayPalOrderId = created.Id;
        await _db.SaveChangesAsync(ct);   // lets a later request find the PayPal order after an unknown outcome

        var cardRequest = saved is not null
            ? new CardRequest { VaultId = saved.PayPalTokenId }
            : new CardRequest
            {
                Name = card!.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = string.IsNullOrWhiteSpace(card.BillingCountryCode) ? null : new SdkAddress
                {
                    CountryCode = card.BillingCountryCode!,
                    PostalCode = card.BillingPostalCode,
                    AddressLine1 = card.BillingAddressLine1,
                    AdminArea2 = card.BillingCity,
                    AdminArea1 = card.BillingState
                }
            };

        OrderAuthorizeResponse authorized;
        try
        {
            authorized = await _caller.Run<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", () => _paypal.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = created.Id!,
                PayPalRequestId = keyBase + "-auth",
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest }
                }
            }, cancellationToken: ct), PayPalCaller.Describe);
        }
        catch (PayPalGatewayException ex) when (!ex.Unknown && ex.Status is HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotFound)
        {
            // a recorded decline: the next attempt must not replay this one's request ids
            await ResetAttemptAsync(payment);
            throw;
        }

        if (authorized.Status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired
            || authorized.Links?.Any(l => l.Rel is "payer-action" or "approve") == true)
        {
            await ResetAttemptAsync(payment);
            throw new PaymentRuleException(HttpStatusCode.UnprocessableEntity,
                "PayPal requires the shopper to approve this card payment in a browser; that is not supported.");
        }

        var auth = authorized.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (auth?.Id is null || IsDenied(auth.Status))
        {
            await ResetAttemptAsync(payment);
            throw new PaymentRuleException(HttpStatusCode.UnprocessableEntity, "PayPal did not authorize the card payment (declined).");
        }
        if (auth.Amount is null || ParseMoney(auth.Amount) != payment.Amount || auth.Amount.CurrencyCode != payment.Currency)
        {
            _logger.LogError("Authorization {AuthId} for order {OrderId} does not match the order total; voiding", auth.Id, orderId);
            try
            {
                await _caller.Run<PaymentAuthorization, VoidPaymentError>("VoidPayment",
                    () => _paypal.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = auth.Id! }, cancellationToken: ct), null);
            }
            catch (PayPalGatewayException) { }
            throw new PaymentRuleException(HttpStatusCode.Conflict, "PayPal's authorized amount did not match the order total; the hold was released.");
        }

        RecordAuthorization(payment, auth.Id, auth.Status, auth.ExpirationTime, auth.UpdateTime ?? auth.CreateTime);
        order.SetStatus(EshopOrderStatus.Authorized);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthId}", orderId, payment.PayPalOrderId, auth.Id);
        return ToDto(payment, order.Status);
    }

    private async Task ResetAttemptAsync(Payment payment)
    {
        payment.Attempts++;
        payment.PayPalOrderId = null;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static bool IsDenied(AuthorizationStatus? s) => s is not null && (s == AuthorizationStatus.Denied || s == AuthorizationStatus.Voided);

    private static void RecordAuthorization(Payment p, string id, AuthorizationStatus? status, string? expires, string? at)
    {
        p.AuthorizationId = id;
        p.AuthorizationStatus = status?.Value;
        p.AuthorizationExpiresAt = ParseTime(expires);
        p.AuthorizedAt = ParseTime(at) ?? DateTimeOffset.UtcNow;
    }

    // ---------------------------------------------------------------- fulfil (capture)

    public async Task<PaymentDto> FulfilAsync(int orderId)
    {
        using var budget = PayPalServiceCollectionExtensions.Budget();
        var ct = budget.Token;
        if (!await _db.Orders.AnyAsync(o => o.Id == orderId, ct))
            throw new PaymentRuleException(HttpStatusCode.NotFound, "Order not found.");

        return await _converge.Once($"fulfil-{orderId}", c => FindCaptureAsync(orderId, c), c => CaptureAsync(orderId, c), ct);
    }

    private async Task<PaymentDto?> FindCaptureAsync(int orderId, CancellationToken ct)
    {
        var payment = await _db.Payments.AsNoTracking().Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment is null) return null;
        var status = await _db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.Status).FirstAsync(ct);
        if (payment.CaptureId is not null) return ToDto(payment, status);
        if (payment.PayPalOrderId is null || payment.AuthorizationId is null || status != EshopOrderStatus.Authorized) return null;

        // a capture whose answer was lost: PayPal still holds it against the order
        try
        {
            var existing = await _caller.Run("GetOrder", () => _paypal.Orders.GetOrder(
                new GetOrderRequest { Id = payment.PayPalOrderId }, cancellationToken: ct));
            var capture = existing.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault(c => c.Id is not null);
            if (capture is null) return null;
            var tracked = await _db.Payments.Include(p => p.Refunds).FirstAsync(p => p.OrderId == orderId, ct);
            var order = await _db.Orders.FirstAsync(o => o.Id == orderId, ct);
            await RecordCaptureAsync(tracked, capture.Id!, capture.Status?.Value, capture.Amount, capture.SellerReceivableBreakdown, ct);
            order.SetStatus(EshopOrderStatus.Fulfilled);
            await _db.SaveChangesAsync(CancellationToken.None);
            return ToDto(tracked, order.Status);
        }
        catch (PayPalGatewayException)
        {
            return null;
        }
    }

    private async Task<PaymentDto> CaptureAsync(int orderId, CancellationToken ct)
    {
        var order = await _db.Orders.FirstAsync(o => o.Id == orderId, ct);
        var payment = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment?.AuthorizationId is null || order.Status != EshopOrderStatus.Authorized)
            throw new PaymentRuleException(HttpStatusCode.Conflict, $"Order is {order.Status}; only an order with an authorized payment can be fulfilled.");

        var auth = await _caller.Run<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment",
            () => _paypal.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = payment.AuthorizationId }, cancellationToken: ct), null);
        if (auth.Status == AuthorizationStatus.Voided || auth.Status == AuthorizationStatus.Denied)
            throw ExpiredAuthorization(payment, $"PayPal reports the authorization as {auth.Status}");

        var expires = ParseTime(auth.ExpirationTime) ?? payment.AuthorizationExpiresAt;
        var lastAuth = ParseTime(auth.UpdateTime) ?? ParseTime(auth.CreateTime) ?? payment.AuthorizedAt;
        var stale = (lastAuth is not null && DateTimeOffset.UtcNow - lastAuth > HonorPeriod)
                    || (expires is not null && expires < DateTimeOffset.UtcNow);
        string? renewFailure = null;
        if (stale)
        {
            try
            {
                var renewed = await _caller.Run<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment",
                    () => _paypal.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
                    {
                        AuthorizationId = payment.AuthorizationId,
                        PayPalRequestId = $"{payment.Reference}-reauth-{payment.AuthorizationId}-{lastAuth?.ToUnixTimeSeconds()}",
                        Prefer = "return=representation",
                        Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = payment.Currency, Value = _settings.Format(payment.Amount) } }
                    }, cancellationToken: ct), PayPalCaller.Describe);
                payment.AuthorizationStatus = renewed.Status?.Value ?? payment.AuthorizationStatus;
                payment.AuthorizationExpiresAt = ParseTime(renewed.ExpirationTime) ?? payment.AuthorizationExpiresAt;
                payment.AuthorizedAt = ParseTime(renewed.UpdateTime) ?? DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Authorization for order {OrderId} reauthorized", orderId);
            }
            catch (PayPalGatewayException ex)
            {
                renewFailure = ex.Message;   // the capture may still succeed inside PayPal's tolerance
            }
        }

        CapturedPayment captured;
        try
        {
            captured = await _caller.Run<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", () => _paypal.Payments.CaptureAuthorizedPayment(
                new CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = payment.AuthorizationId,
                    PayPalRequestId = $"{payment.Reference}-capture",
                    Prefer = "return=representation",
                    Body = new CaptureRequest
                    {
                        Amount = new Money { CurrencyCode = payment.Currency, Value = _settings.Format(payment.Amount) },
                        FinalCapture = true
                    }
                }, cancellationToken: ct), PayPalCaller.Describe);
        }
        catch (PayPalGatewayException ex) when (!ex.Unknown && ex.Status is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            throw ExpiredAuthorization(payment, renewFailure is null ? ex.Message : $"renewal failed ({renewFailure}) and capture was refused ({ex.Message})");
        }

        await RecordCaptureAsync(payment, captured.Id!, captured.Status?.Value, captured.Amount, captured.SellerReceivableBreakdown, ct);
        payment.AuthorizationStatus = "CAPTURED";
        order.SetStatus(EshopOrderStatus.Fulfilled);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} captured: capture {CaptureId}", orderId, captured.Id);
        return ToDto(payment, order.Status);
    }

    private static PaymentRuleException ExpiredAuthorization(Payment payment, string why) =>
        new(HttpStatusCode.Conflict,
            $"The payment authorization ({payment.AuthorizationId}) has expired and cannot be renewed: {why}. " +
            "Cancel this order (POST /api/orders/{orderId}/cancel) and ask the shopper to place and pay for a new order.");

    private async Task RecordCaptureAsync(Payment payment, string captureId, string? status, Money? amount,
        SellerReceivableBreakdown? breakdown, CancellationToken ct)
    {
        if (breakdown?.PaypalFee is null || breakdown.NetAmount is null)
        {
            try
            {
                var again = await _caller.Run<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment", () => _paypal.Payments.GetCapturedPayment(
                    new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct), null);
                breakdown = again.SellerReceivableBreakdown ?? breakdown;
                status = again.Status?.Value ?? status;
            }
            catch (PayPalGatewayException) { }
        }
        payment.CaptureId = captureId;
        payment.CaptureStatus = status;
        payment.CapturedAmount = ParseMoney(amount) ?? payment.Amount;
        payment.PayPalFee = ParseMoney(breakdown?.PaypalFee);
        payment.NetAmount = ParseMoney(breakdown?.NetAmount);
        payment.FeePending = payment.PayPalFee is null || payment.NetAmount is null;
        payment.CapturedAt = DateTimeOffset.UtcNow;
    }

    // ---------------------------------------------------------------- cancel (void)

    public async Task<PaymentDto> CancelAsync(int orderId)
    {
        using var budget = PayPalServiceCollectionExtensions.Budget();
        var ct = budget.Token;
        if (!await _db.Orders.AnyAsync(o => o.Id == orderId, ct))
            throw new PaymentRuleException(HttpStatusCode.NotFound, "Order not found.");

        return await _converge.Once($"cancel-{orderId}",
            async c =>
            {
                var o = await _db.Orders.AsNoTracking().FirstAsync(x => x.Id == orderId, c);
                if (o.Status != EshopOrderStatus.Cancelled) return null;
                var p = await _db.Payments.AsNoTracking().Include(x => x.Refunds).FirstOrDefaultAsync(x => x.OrderId == orderId, c);
                return p is null ? CancelledDto(orderId) : ToDto(p, o.Status);
            },
            c => VoidAsync(orderId, c),
            ct);
    }

    private PaymentDto CancelledDto(int orderId, decimal amount = 0) => new()
    {
        OrderId = orderId, OrderStatus = EshopOrderStatus.Cancelled.ToString(), Currency = _settings.CurrencyCode, Amount = amount
    };

    private async Task<PaymentDto> VoidAsync(int orderId, CancellationToken ct)
    {
        var order = await _db.Orders.FirstAsync(o => o.Id == orderId, ct);
        var payment = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (order.Status is EshopOrderStatus.Fulfilled or EshopOrderStatus.PartiallyRefunded or EshopOrderStatus.Refunded)
            throw new PaymentRuleException(HttpStatusCode.Conflict, "The order is already fulfilled; use a refund instead.");

        if (payment?.AuthorizationId is null || order.Status != EshopOrderStatus.Authorized)
        {
            // nothing was held: no money moved
            order.SetStatus(EshopOrderStatus.Cancelled);
            await _db.SaveChangesAsync(CancellationToken.None);
            return payment is null ? CancelledDto(orderId) : ToDto(payment, order.Status);
        }

        try
        {
            await _caller.Run<PaymentAuthorization, VoidPaymentError>("VoidPayment", () => _paypal.Payments.VoidPayment(
                new VoidPaymentRequest { AuthorizationId = payment.AuthorizationId, PayPalRequestId = $"{payment.Reference}-void" },
                cancellationToken: ct), null);
        }
        catch (PayPalGatewayException ex) when (ex.Unknown || ex.Status is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            // an empty/unreadable success body, a dropped call, or "already voided": ask PayPal what is true
            var now = await _caller.Run<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment", () => _paypal.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = payment.AuthorizationId }, cancellationToken: ct), null);
            if (now.Status != AuthorizationStatus.Voided) throw;
        }

        payment.AuthorizationStatus = "VOIDED";
        order.SetStatus(EshopOrderStatus.Cancelled);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} cancelled; authorization {AuthId} voided", orderId, payment.AuthorizationId);
        return ToDto(payment, order.Status);
    }

    // ---------------------------------------------------------------- refunds

    public async Task<(string RefundId, PaymentDto Payment)> RefundAsync(string buyerId, int orderId, string idempotencyKey, decimal? amount)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new PaymentRuleException(HttpStatusCode.BadRequest, "An idempotency key (1-128 chars) is required.");
        if (amount is not null && amount <= 0)
            throw new PaymentRuleException(HttpStatusCode.BadRequest, "Refund amount must be greater than zero.");
        if (amount is not null && _settings.Round(amount.Value) != amount.Value)
            throw new PaymentRuleException(HttpStatusCode.BadRequest, "Refund amount has more decimals than the currency allows.");

        using var budget = PayPalServiceCollectionExtensions.Budget();
        var ct = budget.Token;
        await LoadOrderAsync(orderId, buyerId, ct);
        var reference = await _db.Payments.AsNoTracking().Where(p => p.OrderId == orderId).Select(p => p.Reference).FirstOrDefaultAsync(ct)
            ?? throw new PaymentRuleException(HttpStatusCode.Conflict, "Nothing has been captured for this order yet; cancel it instead.");
        var token = RefundToken(reference, idempotencyKey);

        var refund = await _converge.Once($"refund-{orderId}",
            c => FindRefundAsync(orderId, idempotencyKey, token, amount, c),
            c => RefundCoreAsync(orderId, idempotencyKey, token, amount, c),
            ct);

        var payment = await _db.Payments.AsNoTracking().Include(p => p.Refunds).FirstAsync(p => p.OrderId == orderId, ct);
        var status = await _db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.Status).FirstAsync(ct);
        return (refund.RefundId, ToDto(payment, status));
    }

    private static string RefundToken(string reference, string key) =>
        $"{reference}-rf-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant()}";

    private async Task<PaymentRefund?> FindRefundAsync(int orderId, string key, string token, decimal? amount, CancellationToken ct)
    {
        var payment = await _db.Payments.AsNoTracking().Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment is null) return null;
        var local = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        if (local is not null)
        {
            if (amount is not null && amount != local.Amount)
                throw new PaymentRuleException(HttpStatusCode.Conflict, "This idempotency key was already used with a different amount.");
            return local;
        }
        if (payment.PayPalOrderId is null || payment.CaptureId is null) return null;

        // a refund whose answer was lost: PayPal holds it against the order, carrying our custom id
        try
        {
            var existing = await _caller.Run("GetOrder", () => _paypal.Orders.GetOrder(
                new GetOrderRequest { Id = payment.PayPalOrderId }, cancellationToken: ct));
            var found = existing.PurchaseUnits?.FirstOrDefault()?.Payments?.Refunds?.FirstOrDefault(r => r.CustomId == token && r.Id is not null);
            if (found is null) return null;
            var tracked = await _db.Payments.Include(p => p.Refunds).FirstAsync(p => p.OrderId == orderId, ct);
            var row = new PaymentRefund
            {
                IdempotencyKey = key, RefundId = found.Id!, Status = found.Status?.Value ?? "", CreatedAt = DateTimeOffset.UtcNow,
                Amount = ParseMoney(found.Amount) ?? amount ?? 0
            };
            tracked.Refunds.Add(row);
            await UpdateOrderAfterRefundAsync(tracked);
            await _db.SaveChangesAsync(CancellationToken.None);
            return row;
        }
        catch (PayPalGatewayException)
        {
            return null;
        }
    }

    private async Task<PaymentRefund> RefundCoreAsync(int orderId, string key, string token, decimal? amount, CancellationToken ct)
    {
        var payment = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment?.CaptureId is null)
            throw new PaymentRuleException(HttpStatusCode.Conflict, "Nothing has been captured for this order yet; cancel it instead.");

        var captured = payment.CapturedAmount ?? payment.Amount;
        var refunded = payment.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
        var remaining = captured - refunded;
        var toRefund = amount ?? remaining;
        if (toRefund <= 0 || toRefund > remaining)
            throw new PaymentRuleException(HttpStatusCode.UnprocessableEntity,
                $"Refund amount exceeds what is still refundable ({_settings.Format(remaining)} {payment.Currency}).");

        var refund = await _caller.Run<Refund, RefundCapturedPaymentError>("RefundCapturedPayment", () => _paypal.Payments.RefundCapturedPayment(
            new RefundCapturedPaymentRequest
            {
                CaptureId = payment.CaptureId,
                PayPalRequestId = token,
                Prefer = "return=representation",
                Body = new RefundRequest
                {
                    Amount = new Money { CurrencyCode = payment.Currency, Value = _settings.Format(toRefund) },
                    CustomId = token
                }
            }, cancellationToken: ct), PayPalCaller.Describe);

        var row = new PaymentRefund
        {
            IdempotencyKey = key,
            RefundId = refund.Id!,
            Status = refund.Status?.Value ?? "PENDING",
            Amount = ParseMoney(refund.Amount) ?? toRefund,
            CreatedAt = DateTimeOffset.UtcNow
        };
        payment.Refunds.Add(row);
        await UpdateOrderAfterRefundAsync(payment);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} refund {RefundId} of {Amount} recorded", orderId, row.RefundId, row.Amount);
        return row;
    }

    private async Task UpdateOrderAfterRefundAsync(Payment payment)
    {
        var order = await _db.Orders.FirstAsync(o => o.Id == payment.OrderId);
        var total = payment.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
        order.SetStatus(total >= (payment.CapturedAmount ?? payment.Amount) ? EshopOrderStatus.Refunded : EshopOrderStatus.PartiallyRefunded);
    }

    // ---------------------------------------------------------------- shared

    private async Task<EshopOrder> LoadOrderAsync(int orderId, string buyerId, CancellationToken ct, bool track = false)
    {
        IQueryable<EshopOrder> q = _db.Orders.Include(o => o.OrderItems);
        if (!track) q = q.AsNoTracking();
        var order = await q.FirstOrDefaultAsync(o => o.Id == orderId && o.BuyerId == buyerId, ct);
        // another shopper's order is indistinguishable from a missing one
        return order ?? throw new PaymentRuleException(HttpStatusCode.NotFound, "Order not found.");
    }

    private static PaymentDto ToDto(Payment p, EshopOrderStatus status) => new()
    {
        OrderId = p.OrderId,
        OrderStatus = status.ToString(),
        Currency = p.Currency,
        Amount = p.Amount,
        AuthorizationId = p.AuthorizationId,
        AuthorizationStatus = p.AuthorizationStatus,
        AuthorizationExpiresAt = p.AuthorizationExpiresAt,
        CaptureId = p.CaptureId,
        CaptureStatus = p.CaptureStatus,
        CapturedAmount = p.CapturedAmount,
        PayPalFee = p.PayPalFee,
        NetAmount = p.NetAmount,
        FeePending = p.FeePending,
        RefundedAmount = p.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount),
        Refunds = p.Refunds.OrderBy(r => r.Id).Select(r => new RefundDto
        {
            RefundId = r.RefundId, Status = r.Status, Amount = r.Amount, CreatedAt = r.CreatedAt
        }).ToList()
    };

    internal static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    internal static decimal? ParseMoney(Money? m) =>
        m?.Value is { } v && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
}
