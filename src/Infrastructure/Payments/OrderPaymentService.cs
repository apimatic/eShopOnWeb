using System;
using System.Collections.Generic;
using System.Linq;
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
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using Order = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using OrderStatus = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.OrderStatus;
using Address = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;
using PpOrder = PayPalServerSdk.Models.Order;
using PpAddress = PayPalServerSdk.Models.Address;
using static Microsoft.eShopWeb.Infrastructure.Payments.PayPalCalls;
using static Microsoft.eShopWeb.Infrastructure.Payments.Readers;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class OrderPaymentService : IOrderPaymentService
{
    private const string Representation = "return=representation";
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalSettings _settings;
    private readonly KeyedLocks _locks;
    private readonly IUriComposer _uri;
    private readonly ILogger<OrderPaymentService> _log;

    public OrderPaymentService(CatalogContext db, PayPalServerSdkClient paypal, PayPalSettings settings,
        KeyedLocks locks, IUriComposer uri, ILogger<OrderPaymentService> log)
    {
        _db = db; _paypal = paypal; _settings = settings; _locks = locks; _uri = uri; _log = log;
    }

    private string Currency => _settings.Currency.Trim().ToUpperInvariant();

    // ---------------------------------------------------------------- orders

    public async Task<OrderView> CreateOrderAsync(string buyerId, CreateOrderInput input)
    {
        if (input.Items is null || input.Items.Count == 0)
            throw new PaymentException(400, "no_items", "An order needs at least one item.");
        if (input.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "bad_quantity", "Quantities must be between 1 and 1000.");

        var wanted = input.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync();
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(400, "unknown_item", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "none" : _uri.ComposePicUri(c.PictureUri)),
            c.Price, wanted[c.Id])).ToList();

        var a = input.ShipToAddress;
        var address = new Address(a?.Street ?? "N/A", a?.City ?? "N/A", a?.State ?? "N/A", a?.Country ?? "N/A", a?.ZipCode ?? "N/A");
        var order = new Order(buyerId, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync();
        _log.LogInformation("Order {OrderId} created, total {Total} {Currency}", order.Id, order.Total(), Currency);
        return ToView(order, null);
    }

    public async Task<List<OrderView>> MyOrdersAsync(string buyerId)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderBy(o => o.Id).ToListAsync();
        var ids = orders.Select(o => o.Id).ToList();
        var pays = await _db.OrderPayments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync();
        return orders.Select(o => ToView(o, pays.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    // ---------------------------------------------------------------- pay (authorize)

    public Task<OrderView> PayAsync(int orderId, string buyerId, PayInput input) =>
        _locks.RunAsync($"order-{orderId}", async () =>
        {
            var order = await LoadAsync(orderId, buyerId);
            var pay = await GetPaymentAsync(orderId);

            // A repeat (double click) answers with what is already held.
            if (order.Status != OrderStatus.AwaitingPayment)
            {
                if (order.Status == OrderStatus.Cancelled)
                    throw new PaymentException(409, "order_cancelled", "This order was cancelled.");
                return ToView(order, pay);
            }

            var hasCard = input.Card is not null && !string.IsNullOrWhiteSpace(input.Card.Number);
            var hasSaved = !string.IsNullOrWhiteSpace(input.PaymentMethodId);
            if (hasCard == hasSaved)
                throw new PaymentException(400, "payment_source", "Provide either card details or a paymentMethodId, not both and not neither.");

            string? vaultId = null;
            if (hasSaved)
            {
                var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.PaymentMethodId == input.PaymentMethodId);
                if (saved is null)
                    throw new PaymentException(404, "payment_method_not_found", "No such saved card for this shopper.");
                vaultId = saved.PaymentMethodId;
            }

            var total = order.Total();
            if (total <= 0)
                throw new PaymentException(422, "nothing_to_pay", "The order total is zero.");

            if (pay is null)
            {
                pay = new OrderPayment { OrderId = orderId, Currency = Currency, AuthorizedAmount = total };
                _db.OrderPayments.Add(pay);
            }
            pay.AuthorizedAmount = total;
            pay.PaymentMethodId = vaultId;
            await _db.SaveChangesAsync();

            var key = $"eshop-pay-{orderId}-{pay.PayAttempt}";
            var amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Amount(total) };

            try
            {
                PpOrder pp;
                if (pay.PayPalOrderId is not null)
                {
                    var existingId = pay.PayPalOrderId;
                    pp = await Call<PpOrder, GetOrderError>(_log, "GetOrder",
                        () => _paypal.Orders.GetOrder(new GetOrderRequest { Id = existingId }), R);
                }
                else
                {
                    var card = BuildCard(input.Card, vaultId);
                    pp = await Replayable<PpOrder, CreateOrderError>(_log, "CreateOrder", () => _paypal.Orders.CreateOrder(new CreateOrderRequest
                    {
                        PayPalRequestId = key,
                        Prefer = Representation,
                        Body = new OrderRequest
                        {
                            Intent = PayPalServerSdk.Models.Enums.CheckoutPaymentIntent.Authorize,
                            PurchaseUnits = new[]
                            {
                                new PurchaseUnitRequest { Amount = amount, InvoiceId = key, ReferenceId = $"order-{orderId}", CustomId = $"order-{orderId}" }
                            },
                            PaymentSource = new PaymentSource { Card = card }
                        }
                    }), R);
                    pay.PayPalOrderId = pp.Id;
                    pay.PayPalOrderStatus = pp.Status?.Value;
                    await _db.SaveChangesAsync();
                }

                var auth = FindAuthorization(pp);
                if (auth is null)
                {
                    if (pp.Status?.Is("PAYER_ACTION_REQUIRED") == true) throw PayerAction();
                    var card = BuildCard(input.Card, vaultId);
                    var ppOrderId = pay.PayPalOrderId!;
                    var res = await Replayable<OrderAuthorizeResponse, AuthorizeOrderError>(_log, "AuthorizeOrder",
                        () => _paypal.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                        {
                            Id = ppOrderId,
                            PayPalRequestId = $"eshop-payauth-{orderId}-{pay.PayAttempt}",
                            Prefer = Representation,
                            Body = new OrderAuthorizeRequest
                            {
                                PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card }
                            }
                        }), R);
                    if (res.Status?.Is("PAYER_ACTION_REQUIRED") == true) throw PayerAction();
                    auth = res.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>())
                        .FirstOrDefault(a => a.Status?.Is("DENIED") != true);
                    if (auth is null)
                        throw new PaymentException(422, "authorization_declined", "PayPal did not authorize the payment (declined).");
                }
                if (auth.Status?.Is("DENIED") == true)
                    throw new PaymentException(422, "authorization_declined", "PayPal did not authorize the payment (declined).");

                var held = ParseAmount(auth.Amount?.Value);
                if (held is not null && held != decimal.Round(total, 2, MidpointRounding.AwayFromZero))
                    _log.LogError("Order {OrderId}: PayPal holds {Held} but the order total is {Total}", orderId, held, total);

                pay.AuthorizationId = auth.Id;
                pay.AuthorizationStatus = auth.Status?.Value;
                pay.AuthorizedAt = ParseTime(auth.CreateTime) ?? DateTimeOffset.UtcNow;
                pay.AuthorizationExpiresAt = ParseTime(auth.ExpirationTime);
                pay.PayPalOrderStatus = "APPROVED";
                order.SetStatus(OrderStatus.Authorized);
                await _db.SaveChangesAsync();
                _log.LogInformation("Order {OrderId} authorized: paypalOrder={PpOrder} authorization={Auth}", orderId, pay.PayPalOrderId, pay.AuthorizationId);
                return ToView(order, pay);
            }
            catch (PaymentException ex) when (ex.Code != "payer_action_required" && ex.Code != "outcome_unknown"
                                              && ex.StatusCode is 400 or 422)
            {
                // A definite refusal: the next attempt (maybe another card) must not replay this one.
                pay.PayAttempt++;
                pay.PayPalOrderId = null;
                await _db.SaveChangesAsync();
                throw;
            }
        });

    private static PaymentException PayerAction() => new(422, "payer_action_required",
        "PayPal requires the shopper to approve this payment in a browser (payer action required). That approval round-trip is not supported by this integration.");

    private static CardRequest BuildCard(CardDetailsDto? card, string? vaultId)
    {
        if (vaultId is not null)
            return new CardRequest { VaultId = vaultId };
        var b = card!.BillingAddress;
        return new CardRequest
        {
            Name = card.Name,
            Number = card.Number,
            Expiry = card.Expiry,
            SecurityCode = card.SecurityCode,
            BillingAddress = new PpAddress
            {
                AddressLine1 = b?.AddressLine1,
                AddressLine2 = b?.AddressLine2,
                AdminArea2 = b?.City,
                AdminArea1 = b?.State,
                PostalCode = b?.PostalCode,
                CountryCode = string.IsNullOrWhiteSpace(b?.CountryCode) ? "US" : b!.CountryCode!
            }
        };
    }

    private static AuthorizationWithAdditionalData? FindAuthorization(PpOrder o) =>
        o.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>())
            .FirstOrDefault(a => a.Status?.Is("DENIED") != true && a.Status?.Is("VOIDED") != true);

    // ---------------------------------------------------------------- fulfil (capture)

    public Task<OrderView> FulfilAsync(int orderId) =>
        _locks.RunAsync($"order-{orderId}", async () =>
        {
            var order = await LoadAsync(orderId, null);
            var pay = await GetPaymentAsync(orderId);
            if (order.Status is OrderStatus.Captured or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
                return ToView(order, pay);
            if (order.Status != OrderStatus.Authorized || pay?.AuthorizationId is null)
                throw new PaymentException(409, "not_authorized", $"The order is {order.Status}; only an authorized order can be fulfilled.");

            var authId = pay.AuthorizationId;
            var auth = await Call<PaymentAuthorization, GetAuthorizedPaymentError>(_log, "GetAuthorizedPayment",
                () => _paypal.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authId }), R);
            pay.AuthorizationStatus = auth.Status?.Value;
            pay.AuthorizationExpiresAt = ParseTime(auth.ExpirationTime) ?? pay.AuthorizationExpiresAt;

            if (auth.Status?.Is("VOIDED") == true || auth.Status?.Is("DENIED") == true)
                throw new PaymentException(409, "authorization_not_usable",
                    $"The authorization is {auth.Status.Value}; the shopper's funds are not held. Cancel this order and ask the shopper to order again.");

            CapturedPayment? capture;
            if (auth.Status?.Is("CAPTURED") == true)
            {
                capture = await FindCaptureAsync(pay);
            }
            else
            {
                if (pay.AuthorizationExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow)
                    await RenewAsync(order, pay);
                try
                {
                    capture = await CaptureAsync(order, pay);
                }
                catch (PaymentException ex) when (ex.StatusCode is 409 or 422 && pay.ReauthorizationCount == 0
                                                  && DateTimeOffset.UtcNow - (pay.AuthorizedAt ?? DateTimeOffset.UtcNow) > HonorPeriod)
                {
                    // The hold lapsed before its stated expiry: renew once, then capture.
                    await RenewAsync(order, pay);
                    capture = await CaptureAsync(order, pay);
                }
                catch (PaymentException ex) when (ex.Code == "outcome_unknown")
                {
                    capture = await FindCaptureAsync(pay);
                    if (capture is null) throw;
                }
            }

            if (capture is null)
                throw new PaymentException(502, "capture_not_found", "PayPal reports the authorization as captured but the capture could not be found.");
            await ApplyCaptureAsync(order, pay, capture);
            return ToView(order, pay);
        });

    private async Task<CapturedPayment> CaptureAsync(Order order, OrderPayment pay)
    {
        var total = order.Total();
        var authId = pay.AuthorizationId!;
        var rid = $"eshop-capture-{order.Id}-{pay.ReauthorizationCount}";
        return await Replayable<CapturedPayment, CaptureAuthorizedPaymentError>(_log, "CaptureAuthorizedPayment",
            () => _paypal.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = rid,
                Prefer = Representation,
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = pay.Currency, Value = Amount(total) },
                    InvoiceId = rid,
                    FinalCapture = true
                }
            }), R);
    }

    private async Task<CapturedPayment?> FindCaptureAsync(OrderPayment pay)
    {
        if (pay.PayPalOrderId is null) return null;
        var ppId = pay.PayPalOrderId;
        var pp = await Call<PpOrder, GetOrderError>(_log, "GetOrder",
            () => _paypal.Orders.GetOrder(new GetOrderRequest { Id = ppId }), R);
        var cap = pp.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? Array.Empty<OrdersCapture>())
            .FirstOrDefault(c => c.Status?.Is("DECLINED") != true && c.Status?.Is("FAILED") != true);
        if (cap?.Id is null) return null;
        var capId = cap.Id;
        return await Call<CapturedPayment, GetCapturedPaymentError>(_log, "GetCapturedPayment",
            () => _paypal.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = capId }), R);
    }

    private async Task ApplyCaptureAsync(Order order, OrderPayment pay, CapturedPayment capture)
    {
        if (capture.SellerReceivableBreakdown is null && capture.Id is not null)
        {
            var capId = capture.Id;
            capture = await Call<CapturedPayment, GetCapturedPaymentError>(_log, "GetCapturedPayment",
                () => _paypal.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = capId }), R);
        }
        var b = capture.SellerReceivableBreakdown;
        pay.CaptureId = capture.Id;
        pay.CaptureStatus = capture.Status?.Value;
        pay.CapturedAt = ParseTime(capture.CreateTime) ?? DateTimeOffset.UtcNow;
        pay.CapturedAmount = ParseAmount(b?.GrossAmount.Value) ?? ParseAmount(capture.Amount?.Value);
        pay.PayPalFee = ParseAmount(b?.PaypalFee?.Value);
        pay.NetAmount = ParseAmount(b?.NetAmount?.Value);
        pay.AuthorizationStatus = "CAPTURED";
        order.SetStatus(OrderStatus.Captured);
        await _db.SaveChangesAsync();
        _log.LogInformation("Order {OrderId} captured: capture={Capture} status={Status} amount={Amount} fee={Fee} net={Net}",
            order.Id, pay.CaptureId, pay.CaptureStatus, pay.CapturedAmount, pay.PayPalFee, pay.NetAmount);
    }

    private async Task RenewAsync(Order order, OrderPayment pay)
    {
        var age = DateTimeOffset.UtcNow - (pay.AuthorizedAt ?? DateTimeOffset.UtcNow);
        if (age > MaxReauthAge)
            throw new PaymentException(409, "authorization_expired",
                $"The authorization is {(int)age.TotalDays} days old and can no longer be renewed (PayPal allows renewal for 29 days). " +
                "Action: cancel this order (POST /api/orders/{id}/cancel) and ask the shopper to place and pay for a new order.");
        var n = pay.ReauthorizationCount + 1;
        var authId = pay.AuthorizationId!;
        try
        {
            var res = await Replayable<PaymentAuthorization, ReauthorizePaymentError>(_log, "ReauthorizePayment",
                () => _paypal.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
                {
                    AuthorizationId = authId,
                    PayPalRequestId = $"eshop-reauth-{order.Id}-{authId}-{n}",
                    Prefer = Representation,
                    Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = pay.Currency, Value = Amount(order.Total()) } }
                }), R);
            pay.AuthorizationId = res.Id ?? pay.AuthorizationId;
            pay.AuthorizationStatus = res.Status?.Value ?? pay.AuthorizationStatus;
            pay.AuthorizationExpiresAt = ParseTime(res.ExpirationTime) ?? pay.AuthorizationExpiresAt;
            pay.ReauthorizationCount = n;
            await _db.SaveChangesAsync();
            _log.LogWarning("Order {OrderId}: authorization was stale and has been renewed (renewal #{N})", order.Id, n);
        }
        catch (PaymentException ex) when (ex.Code != "outcome_unknown" && ex.StatusCode != 502)
        {
            throw new PaymentException(409, "authorization_cannot_be_renewed",
                $"The authorization is stale and PayPal would not renew it: {ex.Message} " +
                "Action: cancel this order (POST /api/orders/{id}/cancel) and ask the shopper to place and pay for a new order.", ex.DebugId, ex);
        }
    }

    // ---------------------------------------------------------------- cancel (void)

    public Task<OrderView> CancelAsync(int orderId) =>
        _locks.RunAsync($"order-{orderId}", async () =>
        {
            var order = await LoadAsync(orderId, null);
            var pay = await GetPaymentAsync(orderId);
            if (order.Status == OrderStatus.Cancelled) return ToView(order, pay);
            if (order.Status == OrderStatus.AwaitingPayment)
            {
                order.SetStatus(OrderStatus.Cancelled);
                await _db.SaveChangesAsync();
                return ToView(order, pay);
            }
            if (order.Status != OrderStatus.Authorized || pay?.AuthorizationId is null)
                throw new PaymentException(409, "already_fulfilled",
                    "The order is already fulfilled; use the refunds endpoint to return the money.");

            var authId = pay.AuthorizationId;
            try
            {
                await Replayable<PaymentAuthorization, VoidPaymentError>(_log, "VoidPayment",
                    () => _paypal.Payments.VoidPayment(new VoidPaymentRequest
                    {
                        AuthorizationId = authId,
                        PayPalRequestId = $"eshop-void-{orderId}-{pay.ReauthorizationCount}",
                        Prefer = Representation
                    }), R);
            }
            catch (PaymentException)
            {
                // A refusal may mean "already voided" (a repeat) or "no longer there" - ask PayPal.
                var auth = await Call<PaymentAuthorization, GetAuthorizedPaymentError>(_log, "GetAuthorizedPayment",
                    () => _paypal.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authId }), R);
                if (auth.Status?.Is("CAPTURED") == true || auth.Status?.Is("PARTIALLY_CAPTURED") == true)
                    throw new PaymentException(409, "already_fulfilled", "The money has already been captured; use the refunds endpoint.");
                var expired = ParseTime(auth.ExpirationTime) is { } e && e <= DateTimeOffset.UtcNow;
                if (auth.Status?.Is("VOIDED") != true && !expired) throw;
            }
            pay.Voided = true;
            pay.AuthorizationStatus = "VOIDED";
            order.SetStatus(OrderStatus.Cancelled);
            await _db.SaveChangesAsync();
            _log.LogInformation("Order {OrderId} cancelled; authorization {Auth} released", orderId, pay.AuthorizationId);
            return ToView(order, pay);
        });

    // ---------------------------------------------------------------- refunds

    public Task<(OrderView Order, RefundView Refund)> RefundAsync(int orderId, string buyerId, RefundInput input) =>
        _locks.RunAsync($"order-{orderId}", async () =>
        {
            var key = input.IdempotencyKey?.Trim();
            if (string.IsNullOrEmpty(key) || key.Length > 64 || !key.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))
                throw new PaymentException(400, "bad_idempotency_key", "idempotencyKey is required (1-64 chars: letters, digits, - _ .).");
            if (input.Amount is { } a && a <= 0)
                throw new PaymentException(400, "bad_amount", "The refund amount must be positive.");

            var order = await LoadAsync(orderId, buyerId);
            var pay = await GetPaymentAsync(orderId);
            if (pay?.CaptureId is null || pay.CapturedAmount is null)
                throw new PaymentException(409, "not_captured", "Only a fulfilled (captured) order can be refunded.");

            var existing = pay.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
            decimal? requested = input.Amount is { } ra ? decimal.Round(ra, 2, MidpointRounding.AwayFromZero) : null;
            if (existing is not null)
            {
                if (requested is not null && requested != existing.Amount)
                    throw new PaymentException(409, "idempotency_key_reused", "This idempotency key was already used for a different refund amount.");
                if (existing.RefundId is not null)
                    return (ToView(order, pay), ToRefundView(existing));
                // The earlier call died before we saw its answer: replay it (same PayPal request id).
            }
            else
            {
                var held = pay.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
                var remaining = pay.CapturedAmount.Value - held;
                var amt = requested ?? remaining;
                if (amt <= 0 || amt > remaining)
                    throw new PaymentException(422, "refund_exceeds_capture",
                        $"Only {remaining:0.00} {pay.Currency} of the {pay.CapturedAmount:0.00} captured is still refundable.");
                existing = new PaymentRefund { OrderPaymentId = pay.Id, IdempotencyKey = key, Amount = amt, CreatedAt = DateTimeOffset.UtcNow };
                pay.Refunds.Add(existing);
                await _db.SaveChangesAsync();
            }

            var amount = existing.Amount;
            var captureId = pay.CaptureId;
            var reason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason!.Length > 255 ? input.Reason[..255] : input.Reason;
            Refund res;
            try
            {
                res = await Replayable<Refund, RefundCapturedPaymentError>(_log, "RefundCapturedPayment",
                    () => _paypal.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
                    {
                        CaptureId = captureId,
                        PayPalRequestId = $"eshop-refund-{orderId}-{key}",
                        Prefer = Representation,
                        Body = new RefundRequest
                        {
                            Amount = new Money { CurrencyCode = pay.Currency, Value = Amount(amount) },
                            NoteToPayer = reason
                        }
                    }), R);
            }
            catch (PaymentException ex) when (ex.Code != "outcome_unknown" && ex.StatusCode != 502)
            {
                _db.PaymentRefunds.Remove(existing); // definite refusal: nothing was refunded
                pay.Refunds.Remove(existing);
                await _db.SaveChangesAsync();
                throw;
            }

            existing.RefundId = res.Id;
            existing.Status = res.Status?.Value ?? "COMPLETED";
            var total = pay.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
            order.SetStatus(total >= pay.CapturedAmount ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
            await _db.SaveChangesAsync();
            _log.LogInformation("Order {OrderId} refund {Refund} {Status} amount {Amount}", orderId, res.Id, existing.Status, amount);
            return (ToView(order, pay), ToRefundView(existing));
        });

    // ---------------------------------------------------------------- helpers

    private async Task<Order> LoadAsync(int orderId, string? buyerId)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId);
        // A shopper never learns another shopper's order exists.
        if (order is null || (buyerId is not null && order.BuyerId != buyerId))
            throw new PaymentException(404, "order_not_found", "Order not found.");
        return order;
    }

    private Task<OrderPayment?> GetPaymentAsync(int orderId) =>
        _db.OrderPayments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId);

    private static RefundView ToRefundView(PaymentRefund r) => new(r.RefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt);

    private OrderView ToView(Order o, OrderPayment? p)
    {
        PaymentView? pv = null;
        if (p is not null)
        {
            var refunds = p.Refunds.OrderBy(r => r.Id).ToList();
            pv = new PaymentView(p.PaymentMethodId, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount,
                p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
                refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED") && r.RefundId is not null).Sum(r => r.Amount),
                refunds.Select(ToRefundView).ToList());
        }
        return new OrderView(o.Id, o.Status.ToString(), o.Total(), p?.Currency ?? Currency, o.OrderDate,
            o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), pv);
    }
}
