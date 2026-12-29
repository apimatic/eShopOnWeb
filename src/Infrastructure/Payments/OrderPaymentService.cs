using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PaypalOrder = PayPalServerSdk.Models.Order;
using ShopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using ShopAddress = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed record OrderItemInput(int CatalogItemId, int Quantity);
public sealed record ShipToInput(string? Street, string? City, string? State, string? Country, string? ZipCode);
public sealed class PayInput
{
    public string? PaymentMethodId { get; set; }
    public CardInput? Card { get; set; }
}
public sealed class RefundInput
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
}

public sealed record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public sealed record RefundView(string RefundId, string? Status, decimal Amount, string OrderPaymentStatus);
public sealed record PaymentView(
    string Status, string Currency, decimal Amount,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, string? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, IReadOnlyList<RefundView> Refunds);
public sealed record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, IReadOnlyList<OrderItemView> Items, PaymentView? Payment);

public class OrderPaymentService
{
    // PayPal honours an authorization for 3 days; it can be reauthorized from day 4 through day 29.
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalSettings _settings;
    private readonly PayPalKeyedLock _lock;
    private readonly IUriComposer _uri;
    private readonly ILogger<OrderPaymentService> _log;

    public OrderPaymentService(CatalogContext db, PayPalServerSdkClient paypal, PayPalSettings settings,
        PayPalKeyedLock @lock, IUriComposer uri, ILogger<OrderPaymentService> log)
    {
        _db = db; _paypal = paypal; _settings = settings; _lock = @lock; _uri = uri; _log = log;
    }

    public static string NewInvoiceId() => $"ESHOP-{Guid.NewGuid():N}"[..18];

    // ---------- order placement / listing (no PayPal call) ----------

    public async Task<int> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderItemInput>? items, ShipToInput? ship)
    {
        if (items is null || items.Count == 0) throw PaymentException.BadRequest("An order needs at least one item.");
        if (items.Any(i => i.Quantity < 1 || i.Quantity > 1000)) throw PaymentException.BadRequest("Quantities must be between 1 and 1000.");
        if (ship is null || string.IsNullOrWhiteSpace(ship.Street) || string.IsNullOrWhiteSpace(ship.City)
            || string.IsNullOrWhiteSpace(ship.Country) || string.IsNullOrWhiteSpace(ship.ZipCode))
            throw PaymentException.BadRequest("shipToAddress needs street, city, country and zipCode.");

        var ids = items.Select(i => i.CatalogItemId).Distinct().ToArray();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync();
        var lines = new List<OrderItem>();
        foreach (var group in items.GroupBy(i => i.CatalogItemId))
        {
            var item = catalog.FirstOrDefault(c => c.Id == group.Key)
                ?? throw PaymentException.BadRequest($"Catalog item {group.Key} does not exist.");
            if (decimal.Round(item.Price, 2) != item.Price)
                throw PaymentException.BadRequest($"Catalog item {item.Id} has a price that is not a whole number of cents.");
            var ordered = new CatalogItemOrdered(item.Id, item.Name, _uri.ComposePicUri(item.PictureUri));
            lines.Add(new OrderItem(ordered, item.Price, group.Sum(g => g.Quantity)));
        }

        var order = new ShopOrder(buyerId, new ShopAddress(ship.Street!, ship.City!, ship.State ?? "", ship.Country!, ship.ZipCode!), lines);
        var total = order.Total();
        if (total <= 0) throw PaymentException.BadRequest("The order total must be greater than zero.");

        _db.Orders.Add(order);
        _db.OrderPayments.Add(new OrderPayment
        {
            Order = order, Status = PaymentStatus.AwaitingPayment, Amount = total, InvoiceId = NewInvoiceId(), Currency = _settings.Currency!.Trim().ToUpperInvariant()
        });
        await _db.SaveChangesAsync();
        return order.Id;
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId)
    {
        var orders = await _db.Orders.AsNoTracking().Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems).ThenInclude(i => i.ItemOrdered).OrderBy(o => o.Id).ToListAsync();
        var ids = orders.Select(o => o.Id).ToArray();
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToListAsync();
        var refunds = await _db.RefundRecords.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync();
        return orders.Select(o => ToView(o, payments.FirstOrDefault(p => p.OrderId == o.Id), refunds.Where(r => r.OrderId == o.Id).ToList())).ToList();
    }

    private static OrderView ToView(ShopOrder o, OrderPayment? p, List<RefundRecord> refunds)
    {
        PaymentView? pv = null;
        if (p is not null)
        {
            var rv = refunds.Select(r => new RefundView(r.PayPalRefundId ?? "", r.Status, r.Amount, p.Status)).ToList();
            pv = new PaymentView(p.Status, p.Currency, p.Amount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus,
                p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
                refunds.Where(CountsAsRefunded).Sum(r => r.Amount), rv);
        }
        return new OrderView(o.Id, o.OrderDate, o.Total(),
            o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), pv);
    }

    private static bool CountsAsRefunded(RefundRecord r) =>
        !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase) && !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase);

    public async Task<OrderView> GetViewAsync(int orderId)
    {
        var o = await _db.Orders.AsNoTracking().Include(x => x.OrderItems).ThenInclude(i => i.ItemOrdered).FirstAsync(x => x.Id == orderId);
        var p = await _db.OrderPayments.AsNoTracking().FirstOrDefaultAsync(x => x.OrderId == orderId);
        var r = await _db.RefundRecords.AsNoTracking().Where(x => x.OrderId == orderId).ToListAsync();
        return ToView(o, p, r);
    }

    private async Task<OrderPayment> LoadPaymentAsync(int orderId, string? buyerId)
    {
        // buyerId == null: operator access. Another shopper's order is indistinguishable from a missing one.
        var q = _db.OrderPayments.Include(p => p.Order).Where(p => p.OrderId == orderId);
        if (buyerId is not null) q = q.Where(p => p.Order.BuyerId == buyerId);
        var p = await q.FirstOrDefaultAsync() ?? throw PaymentException.NotFound("Order");
        await _db.Entry(p).ReloadAsync(); // always act on the stored state
        return p;
    }

    private static PaymentException PayerAction() =>
        new(422, "payer_action_required",
            "PayPal requires the shopper to approve this payment in a browser (payer action); this API does not support that flow.");

    // ---------- pay (authorize) ----------

    public async Task<OrderView> PayAsync(string buyerId, int orderId, PayInput input)
    {
        if ((input.PaymentMethodId is null) == (input.Card is null))
            throw PaymentException.BadRequest("Provide either paymentMethodId or card details, not both and not neither.");

        // Resolve the card source first: a saved card must be this shopper's own.
        string? vaultId = null;
        if (input.PaymentMethodId is not null)
        {
            var pm = await _db.SavedPaymentMethods.AsNoTracking().FirstOrDefaultAsync(m => m.Id == input.PaymentMethodId && m.BuyerId == buyerId)
                ?? throw PaymentException.NotFound("Saved card");
            vaultId = pm.VaultId;
        }
        else input.Card!.Validate();

        await LoadPaymentAsync(orderId, buyerId); // ownership check: 404 otherwise

        await _lock.RunAsync($"order:{orderId}", async () =>
        {
            var p = await LoadPaymentAsync(orderId, buyerId);
            if (p.Status != PaymentStatus.AwaitingPayment)
            {
                if (p.AuthorizationId is not null && p.Status != PaymentStatus.Cancelled) return true; // already authorized: the success again
                throw PaymentException.Conflict("not_payable", $"Order {orderId} is {p.Status} and cannot be paid.");
            }

            try
            {
                PaypalOrder created;
                if (p.PayPalOrderId is not null)
                {
                    // An earlier attempt created the PayPal order but never recorded its authorization: find it.
                    created = await PayPalCall.Run<PaypalOrder, GetOrderError>(
                        () => _paypal.Orders.GetOrder(new GetOrderRequest { Id = p.PayPalOrderId }), e => e.TryGetError(out var x) ? x : null);
                }
                else
                {
                    var card = vaultId is not null
                        ? new CardRequest { VaultId = vaultId }
                        : new CardRequest { Name = input.Card!.Name, Number = input.Card.Number, Expiry = input.Card.Expiry, SecurityCode = input.Card.SecurityCode };
                    var req = new CreateOrderRequest
                    {
                        PayPalRequestId = $"eshop-pay-{p.InvoiceId}",
                        Prefer = "return=representation",
                        Body = new OrderRequest
                        {
                            Intent = CheckoutPaymentIntent.Authorize,
                            PurchaseUnits =
                            [
                                new PurchaseUnitRequest
                                {
                                    ReferenceId = $"order-{orderId}",
                                    InvoiceId = p.InvoiceId,
                                    CustomId = orderId.ToString(),
                                    Amount = new AmountWithBreakdown { CurrencyCode = p.Currency, Value = PayPalCall.Money(p.Amount) },
                                }
                            ],
                            PaymentSource = new PaymentSource { Card = card },
                        }
                    };
                    created = await PayPalCall.Replay(() => PayPalCall.Run<PaypalOrder, CreateOrderError>(
                        () => _paypal.Orders.CreateOrder(req), e => e.TryGetError(out var x) ? x : null));
                }

                if (created.Id is not null) { p.PayPalOrderId = created.Id; await _db.SaveChangesAsync(); }

                if (created.Status == OrderStatus.PayerActionRequired || created.Links?.Any(l => l.Rel == "payer-action") == true)
                    throw PayerAction();

                var auth = FindAuthorization(created.PurchaseUnits);
                if (auth is null && created.Id is not null)
                {
                    var authReq = new AuthorizeOrderRequest
                    {
                        Id = created.Id,
                        PayPalRequestId = $"eshop-auth-{p.InvoiceId}",
                        Prefer = "return=representation",
                    };
                    var authorized = await PayPalCall.Replay(() => PayPalCall.Run<OrderAuthorizeResponse, AuthorizeOrderError>(
                        () => _paypal.Orders.AuthorizeOrder(authReq), e => e.TryGetError(out var x) ? x : null));
                    if (authorized.Status == OrderStatus.PayerActionRequired) throw PayerAction();
                    auth = FindAuthorization(authorized.PurchaseUnits);
                }

                if (auth?.Id is null) throw new PaymentException(402, "authorization_declined", "PayPal did not authorize the payment.");
                var held = PayPalCall.ParseMoney(auth.Amount?.Value);
                if (held != p.Amount || !string.Equals(auth.Amount?.CurrencyCode, p.Currency, StringComparison.OrdinalIgnoreCase))
                {
                    await TryVoidAsync(auth.Id, $"eshop-void-mismatch-{p.InvoiceId}");
                    throw new PaymentException(502, "amount_mismatch", "PayPal held a different amount than the order total; the hold was released.");
                }

                p.AuthorizationId = auth.Id;
                p.AuthorizationStatus = auth.Status?.Value;
                p.AuthorizationExpiresAt = auth.ExpirationTime;
                p.AuthorizedAt = DateTimeOffset.UtcNow;
                p.PaymentMethodId = input.PaymentMethodId;
                p.Status = PaymentStatus.Authorized;
                await _db.SaveChangesAsync();
                _log.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId}", orderId, p.PayPalOrderId, p.AuthorizationId);
                return true;
            }
            catch (PayPalRefusedException ex)
            {
                // A definite refusal: the next try (possibly with other card details) must be a new PayPal request.
                await NewAttemptAsync(p);
                _log.LogWarning("Pay refused for order {OrderId}: {Failure}", orderId, ex.Failure);
                var mapped = PayPalCall.ToPayment(ex, "authorize this payment");
                throw ex.Failure.Status is 400 or 422 ? new PaymentException(402, "payment_declined", mapped.Message, ex) : mapped;
            }
            catch (PaymentException ex) when (ex.Code is "payer_action_required" or "amount_mismatch" or "authorization_declined")
            {
                await NewAttemptAsync(p);
                throw;
            }
        });

        return await GetViewAsync(orderId);
    }

    private async Task NewAttemptAsync(OrderPayment p)
    {
        p.PayAttempt++; p.PayPalOrderId = null; p.InvoiceId = NewInvoiceId();
        await _db.SaveChangesAsync();
    }

    private static AuthorizationWithAdditionalData? FindAuthorization(IReadOnlyList<PurchaseUnit>? units) =>
        units?.SelectMany(u => u.Payments?.Authorizations ?? [])
            .FirstOrDefault(a => a.Status != AuthorizationStatus.Denied && a.Status != AuthorizationStatus.Voided);

    private async Task TryVoidAsync(string authorizationId, string requestId)
    {
        try
        {
            await PayPalCall.Run<PaymentAuthorization, VoidPaymentError>(
                () => _paypal.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }),
                e => e.TryGetError(out var x) ? x : null);
        }
        catch (Exception ex) when (ex is PayPalRefusedException or PayPalUnknownOutcomeException)
        {
            _log.LogError(ex, "Could not void authorization {AuthorizationId}", authorizationId);
        }
    }

    // ---------- fulfil (reauthorize if stale, then capture) ----------

    public async Task<OrderView> FulfilAsync(int orderId)
    {
        await _lock.RunAsync($"order:{orderId}", async () =>
        {
            var p = await LoadPaymentAsync(orderId, null);
            if (p.CaptureId is not null && p.Status is PaymentStatus.Fulfilled or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded) return true;
            if (p.Status != PaymentStatus.Authorized || p.AuthorizationId is null)
                throw PaymentException.Conflict("not_fulfillable", $"Order {orderId} is {p.Status}; only an authorized order can be fulfilled.");

            try
            {
                // Find: has this authorization already been captured (crash after PayPal acted)?
                var current = await PayPalCall.Run<PaymentAuthorization, GetAuthorizedPaymentError>(
                    () => _paypal.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = p.AuthorizationId }),
                    e => e.TryGetError(out var x) ? x : null);

                if (current.Status == AuthorizationStatus.Captured || current.Status == AuthorizationStatus.PartiallyCaptured)
                {
                    var existing = await FindCaptureAsync(p);
                    if (existing is not null) { await RecordCaptureAsync(p, existing); return true; }
                }
                if (current.Status == AuthorizationStatus.Voided || current.Status == AuthorizationStatus.Denied)
                    throw new PaymentException(409, "authorization_unusable",
                        $"The authorization {p.AuthorizationId} for order {orderId} is {current.Status.Value}. A new payment is required: ask the shopper to pay again.");

                var age = DateTimeOffset.UtcNow - (p.AuthorizedAt ?? DateTimeOffset.UtcNow);
                if (age > HonorPeriod)
                {
                    if (age > MaxReauthAge)
                        throw new PaymentException(409, "authorization_not_renewable",
                            $"The authorization {p.AuthorizationId} for order {orderId} is {(int)age.TotalDays} days old and can no longer be renewed (PayPal allows renewal only up to day 29). " +
                            "Cancel this order (void the old hold) and ask the shopper to pay again with a new authorization.");
                    await ReauthorizeAsync(p, (int)age.TotalDays);
                }

                var capReq = new CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = p.AuthorizationId,
                    PayPalRequestId = $"eshop-cap-{p.InvoiceId}",
                    Prefer = "return=representation",
                    Body = new CaptureRequest
                    {
                        Amount = new Money { CurrencyCode = p.Currency, Value = PayPalCall.Money(p.Amount) },
                        FinalCapture = true,
                    }
                };
                var cap = await PayPalCall.Replay(() => PayPalCall.Run<CapturedPayment, CaptureAuthorizedPaymentError>(
                    () => _paypal.Payments.CaptureAuthorizedPayment(capReq), e => e.TryGetError(out var x) ? x : null));
                await RecordCaptureAsync(p, cap);
                _log.LogInformation("Order {OrderId} captured: capture {CaptureId}", orderId, p.CaptureId);
                return true;
            }
            catch (PayPalRefusedException ex)
            {
                _log.LogWarning("Fulfil refused for order {OrderId}: {Failure}", orderId, ex.Failure);
                var m = PayPalCall.ToPayment(ex, "capture this payment");
                var hint = ex.Failure.Status is 400 or 409 or 422
                    ? " If the authorization has expired it cannot be captured: cancel the order and ask the shopper to pay again." : "";
                throw new PaymentException(m.StatusCode, m.Code, m.Message + hint, ex);
            }
        });
        return await GetViewAsync(orderId);
    }

    private async Task ReauthorizeAsync(OrderPayment p, int ageDays)
    {
        try
        {
            var req = new ReauthorizePaymentRequest
            {
                AuthorizationId = p.AuthorizationId!,
                PayPalRequestId = $"eshop-reauth-{p.InvoiceId}-{p.AuthorizationId}",
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = p.Currency, Value = PayPalCall.Money(p.Amount) } },
            };
            var re = await PayPalCall.Replay(() => PayPalCall.Run<PaymentAuthorization, ReauthorizePaymentError>(
                () => _paypal.Payments.ReauthorizePayment(req), e => e.TryGetError(out var x) ? x : null));
            if (!string.IsNullOrEmpty(re.Id)) p.AuthorizationId = re.Id;
            p.AuthorizationStatus = re.Status?.Value;
            p.AuthorizationExpiresAt = re.ExpirationTime;
            p.AuthorizedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync();
        }
        catch (PayPalRefusedException ex)
        {
            throw new PaymentException(409, "authorization_not_renewable",
                $"The authorization {p.AuthorizationId} for order {p.OrderId} is {ageDays} days old and PayPal refused to renew it ({ex.Failure}). " +
                "Cancel this order (void the old hold) and ask the shopper to pay again with a new authorization.", ex);
        }
    }

    private async Task<CapturedPayment?> FindCaptureAsync(OrderPayment p)
    {
        if (p.PayPalOrderId is null) return null;
        var o = await PayPalCall.Run<PaypalOrder, GetOrderError>(
            () => _paypal.Orders.GetOrder(new GetOrderRequest { Id = p.PayPalOrderId }), e => e.TryGetError(out var x) ? x : null);
        var c = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? []).FirstOrDefault(x => x.Id is not null);
        if (c?.Id is null) return null;
        return await PayPalCall.Run<CapturedPayment, GetCapturedPaymentError>(
            () => _paypal.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = c.Id }), e => e.TryGetError(out var x) ? x : null);
    }

    private async Task RecordCaptureAsync(OrderPayment p, CapturedPayment cap)
    {
        // Fee and net are PayPal's numbers; if the capture response did not carry them, read the capture back.
        if (cap.SellerReceivableBreakdown?.PaypalFee is null && cap.Id is not null)
        {
            var id = cap.Id;
            cap = await PayPalCall.Run<CapturedPayment, GetCapturedPaymentError>(
                () => _paypal.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = id }), e => e.TryGetError(out var x) ? x : null);
        }
        p.CaptureId = cap.Id;
        p.CaptureStatus = cap.Status?.Value;
        p.CapturedAmount = PayPalCall.ParseMoney(cap.Amount?.Value) ?? p.Amount;
        p.PayPalFee = PayPalCall.ParseMoney(cap.SellerReceivableBreakdown?.PaypalFee?.Value);
        p.NetAmount = PayPalCall.ParseMoney(cap.SellerReceivableBreakdown?.NetAmount?.Value);
        p.CapturedAt = DateTimeOffset.UtcNow;
        p.AuthorizationStatus = AuthorizationStatus.Captured.Value;
        p.Status = PaymentStatus.Fulfilled;
        await _db.SaveChangesAsync();
    }

    // ---------- cancel (void) ----------

    public async Task<OrderView> CancelAsync(int orderId)
    {
        await _lock.RunAsync($"order:{orderId}", async () =>
        {
            var p = await LoadPaymentAsync(orderId, null);
            if (p.Status == PaymentStatus.Cancelled) return true;
            if (p.Status == PaymentStatus.AwaitingPayment)
            {
                p.Status = PaymentStatus.Cancelled; await _db.SaveChangesAsync(); return true;
            }
            if (p.Status != PaymentStatus.Authorized || p.AuthorizationId is null)
                throw PaymentException.Conflict("not_cancellable", $"Order {orderId} is {p.Status}; after fulfilment use a refund instead.");

            try
            {
                PaymentAuthorization voided;
                try
                {
                    var req = new VoidPaymentRequest { AuthorizationId = p.AuthorizationId, PayPalRequestId = $"eshop-void-{p.InvoiceId}" };
                    voided = await PayPalCall.Run<PaymentAuthorization, VoidPaymentError>(
                        () => _paypal.Payments.VoidPayment(req), e => e.TryGetError(out var x) ? x : null);
                }
                catch (Exception ex) when (ex is PayPalUnknownOutcomeException || ex is PayPalRefusedException { Failure.Status: 409 or 422 or 404 })
                {
                    // PayPal answers a void with an empty 204, an unknown outcome, or a refusal because it is already voided:
                    // settle all of them the same way, by reading the authorization back.
                    var cur = await PayPalCall.Run<PaymentAuthorization, GetAuthorizedPaymentError>(
                        () => _paypal.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = p.AuthorizationId }),
                        e => e.TryGetError(out var x) ? x : null);
                    if (cur.Status != AuthorizationStatus.Voided)
                    {
                        if (ex is PayPalRefusedException) throw;
                        throw new PaymentException(502, "unknown_outcome", "PayPal did not confirm the void; repeat the request to settle it.", ex);
                    }
                    voided = cur;
                }
                p.VoidStatus = voided.Status?.Value ?? AuthorizationStatus.Voided.Value;
                p.AuthorizationStatus = AuthorizationStatus.Voided.Value;
                p.Status = PaymentStatus.Cancelled;
                await _db.SaveChangesAsync();
                _log.LogInformation("Order {OrderId} cancelled; authorization {AuthorizationId} voided", orderId, p.AuthorizationId);
                return true;
            }
            catch (PayPalRefusedException ex) { throw PayPalCall.ToPayment(ex, "release the hold"); }
        });
        return await GetViewAsync(orderId);
    }

    // ---------- refunds ----------

    public async Task<RefundView> RefundAsync(string buyerId, int orderId, RefundInput input)
    {
        if (string.IsNullOrWhiteSpace(input.IdempotencyKey) || input.IdempotencyKey.Length > 200)
            throw PaymentException.BadRequest("idempotencyKey is required (up to 200 characters).");
        if (input.Amount is { } a && (a <= 0 || decimal.Round(a, 2) != a))
            throw PaymentException.BadRequest("Refund amount must be positive and in whole cents.");

        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input.IdempotencyKey))).ToLowerInvariant();
        await LoadPaymentAsync(orderId, buyerId); // ownership

        return await _lock.RunAsync($"order:{orderId}", async () =>
        {
            var p = await LoadPaymentAsync(orderId, buyerId);
            var records = await _db.RefundRecords.Where(r => r.OrderId == orderId).ToListAsync();

            var same = records.FirstOrDefault(r => r.KeyHash == keyHash);
            if (same is not null)
            {
                if (input.Amount is { } req && req != same.Amount)
                    throw PaymentException.Conflict("idempotency_key_reused", "This idempotencyKey was already used for a refund of a different amount.");
                return new RefundView(same.PayPalRefundId ?? "", same.Status, same.Amount, p.Status); // the success again
            }

            if (p.CaptureId is null || p.Status is not (PaymentStatus.Fulfilled or PaymentStatus.PartiallyRefunded))
                throw PaymentException.Conflict("not_refundable", $"Order {orderId} is {p.Status}; only a fulfilled order with money captured can be refunded.");

            var captured = p.CapturedAmount ?? p.Amount;
            var remaining = captured - records.Where(CountsAsRefunded).Sum(r => r.Amount);
            var amount = input.Amount ?? remaining;
            if (amount <= 0 || amount > remaining)
                throw new PaymentException(422, "refund_exceeds_captured", $"Cannot refund {amount:0.00}: only {Math.Max(remaining, 0):0.00} of the {captured:0.00} captured remains refundable.");

            var requestId = $"eshop-refund-{p.InvoiceId}-{keyHash[..32]}";
            Refund refund;
            try
            {
                var req = new RefundCapturedPaymentRequest
                {
                    CaptureId = p.CaptureId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new RefundRequest
                    {
                        Amount = new Money { CurrencyCode = p.Currency, Value = PayPalCall.Money(amount) },
                        CustomId = requestId,
                    }
                };
                refund = await PayPalCall.Replay(() => PayPalCall.Run<Refund, RefundCapturedPaymentError>(
                    () => _paypal.Payments.RefundCapturedPayment(req), e => e.TryGetError(out var x) ? x : null));
            }
            catch (PayPalRefusedException ex) { throw PayPalCall.ToPayment(ex, "refund this payment"); }

            if (string.IsNullOrEmpty(refund.Id)) throw new PaymentException(502, "paypal_no_refund_id", "PayPal did not return a refund id.");
            var record = new RefundRecord
            {
                OrderId = orderId, KeyHash = keyHash, PayPalRefundId = refund.Id, Status = refund.Status?.Value,
                Amount = PayPalCall.ParseMoney(refund.Amount?.Value) ?? amount,
            };
            _db.RefundRecords.Add(record);
            records.Add(record);
            p.Status = captured - records.Where(CountsAsRefunded).Sum(r => r.Amount) <= 0 ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
            await _db.SaveChangesAsync();
            _log.LogInformation("Order {OrderId} refund {RefundId} for {Amount}", orderId, refund.Id, record.Amount);
            return new RefundView(refund.Id, record.Status, record.Amount, p.Status);
        });
    }
}
