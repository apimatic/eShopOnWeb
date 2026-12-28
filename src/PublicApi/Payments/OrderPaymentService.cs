using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record OrderLineRequest(int CatalogItemId, int Quantity);
public sealed record ShipToAddressRequest(string? Street, string? City, string? State, string? Country, string? ZipCode);
public sealed record PlaceOrderRequest(IReadOnlyList<OrderLineRequest>? Items, ShipToAddressRequest? ShipToAddress);
public sealed record PayOrderRequest(string? PaymentMethodId, CardInput? Card);
public sealed record RefundOrderRequest(string? IdempotencyKey, decimal? Amount);

public sealed record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Quantity);
public sealed record RefundView(string RefundId, string Status, decimal Amount, DateTimeOffset CreatedAt);
public sealed record PaymentView(
    string? CardBrand, string? CardLastDigits,
    string? AuthorizationId, string? AuthorizationStatus, decimal? AuthorizedAmount, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, decimal RefundableAmount, IReadOnlyList<RefundView> Refunds);
public sealed record OrderView(int OrderId, string Status, decimal Total, string Currency, DateTimeOffset OrderDate,
    IReadOnlyList<OrderLineView> Items, PaymentView? Payment);
public sealed record RefundResult(string RefundId, string Status, decimal Amount, decimal RefundedTotal, decimal RefundableAmount, OrderView Order);

public sealed class OrderPaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private const int MaxQuantity = 1000;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _gateway;
    private readonly SavedCardService _cards;
    private readonly PayPalSettings _settings;
    private readonly KeyedLock _locks;
    private readonly IUriComposer _uriComposer;
    private readonly TimeProvider _clock;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, PayPalGateway gateway, SavedCardService cards, PayPalSettings settings, KeyedLock locks,
        IUriComposer uriComposer, TimeProvider clock, ILogger<OrderPaymentService> logger)
    {
        _db = db; _gateway = gateway; _cards = cards; _settings = settings; _locks = locks;
        _uriComposer = uriComposer; _clock = clock; _logger = logger;
    }

    // ───────────────────────── place / list ─────────────────────────

    public async Task<OrderView> PlaceOrderAsync(string buyerId, PlaceOrderRequest request, CancellationToken ct)
    {
        if (request.Items is null || request.Items.Count == 0) throw PaymentException.BadRequest("An order needs at least one item.");
        var lines = request.Items.GroupBy(i => i.CatalogItemId).Select(g => (Id: g.Key, Quantity: g.Sum(x => x.Quantity))).ToList();
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > MaxQuantity)) throw PaymentException.BadRequest($"Quantities must be between 1 and {MaxQuantity}.");

        var ids = lines.Select(l => l.Id).ToList();
        var catalog = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
        var missing = ids.Where(id => !catalog.ContainsKey(id)).ToList();
        if (missing.Count > 0) throw PaymentException.BadRequest($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = lines.Select(l =>
        {
            var c = catalog[l.Id];
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(c.PictureUri)), c.Price, l.Quantity);
        }).ToList();

        var a = request.ShipToAddress;
        var address = new Address(Or(a?.Street), Or(a?.City), a?.State ?? "", Or(a?.Country), Or(a?.ZipCode));
        var order = new Order(buyerId, address, items);
        if (order.Total() <= 0m) throw PaymentException.BadRequest("The order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return ToView(order, null);

        static string Or(string? s) => string.IsNullOrWhiteSpace(s) ? "N/A" : s.Trim();
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderBy(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = (await _db.OrderPayments.AsNoTracking().Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct))
            .ToDictionary(p => p.OrderId);
        return orders.Select(o => ToView(o, payments.GetValueOrDefault(o.Id))).ToList();
    }

    // ───────────────────────── pay (authorize) ─────────────────────────

    public Task<OrderView> PayAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken ct)
    {
        var useSaved = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
        if (useSaved == (request.Card is not null))
            throw PaymentException.BadRequest("Provide either card details or a paymentMethodId (a saved card), not both and not neither.");
        if (!useSaved) SavedCardService.ValidateCard(request.Card, requireSecurityCode: true);

        return _locks.RunAsync(OrderKey(orderId), async () =>
        {
            var (order, payment) = await LoadAsync(orderId, buyerId, ct);

            // Settles a repeat: the hold exists, so every caller gets the same success.
            if (payment?.AuthorizationId is not null && order.Status != OrderStatus.AwaitingPayment) return ToView(order, payment);
            if (order.Status != OrderStatus.AwaitingPayment)
                throw PaymentException.Conflict("order_not_payable", $"Order {orderId} is {order.Status} and cannot be paid.");

            SavedCard? saved = null;
            if (useSaved) saved = await _cards.RequireUsableAsync(buyerId, request.PaymentMethodId!, ct);

            payment ??= NewPayment(order, buyerId);
            if (payment.Id == 0) _db.OrderPayments.Add(payment);

            // A previous attempt may have left an authorization on PayPal (dropped call, restart): that is the answer.
            if (payment.ProcessorOrderId is not null && await _gateway.FindAuthorizationAsync(payment.ProcessorOrderId, ct) is { } already)
            {
                Apply(payment, order, already, payment.CardBrand, payment.CardLastDigits);
                await _db.SaveChangesAsync(ct);
                return ToView(order, payment);
            }

            if (payment.ProcessorOrderId is null)
            {
                payment.ProcessorOrderId = await _gateway.CreateOrderAsync(payment.Amount, InvoiceId(orderId, payment),
                    RequestKey(buyerId, orderId, "create", payment.Nonce), ct);
                await _db.SaveChangesAsync(ct);
            }

            AuthorizeOutcome outcome;
            try
            {
                outcome = await Converge.OnceAsync<AuthorizeOutcome>(
                    find: async () => await _gateway.FindAuthorizationAsync(payment.ProcessorOrderId!, ct) is { } f ? new AuthorizeOutcome(f, null, null) : null,
                    write: () => _gateway.AuthorizeAsync(payment.ProcessorOrderId!, request.Card, saved?.VaultId,
                        RequestKey(buyerId, orderId, "authorize", payment.Nonce), ct));
            }
            catch (PaymentException ex) when (ex.ProviderRefusal)
            {
                // Declined or refused: the next attempt starts a fresh PayPal order under a fresh key.
                payment.AttemptNumber++;
                payment.Nonce = NewNonce();
                payment.ProcessorOrderId = null;
                await _db.SaveChangesAsync(ct);
                throw;
            }

            if (outcome.Authorization.Amount != payment.Amount)
            {
                // Never keep a hold that differs from the order total.
                _logger.LogError("Authorized amount {Authorized} differs from order total {Total} for order {OrderId}; voiding.", outcome.Authorization.Amount, payment.Amount, orderId);
                await _gateway.VoidAsync(outcome.Authorization.Id, RequestKey(buyerId, orderId, "void-mismatch", payment.Nonce), ct);
                payment.AttemptNumber++;
                payment.Nonce = NewNonce();
                payment.ProcessorOrderId = null;
                await _db.SaveChangesAsync(ct);
                throw PaymentException.Conflict("amount_mismatch", "The authorized amount did not match the order total; the hold was released.");
            }

            payment.SavedCardId = saved?.PaymentMethodId;
            Apply(payment, order, outcome.Authorization, outcome.CardBrand ?? saved?.Brand, outcome.CardLastDigits ?? saved?.LastDigits ?? LastFour(request.Card?.Number));
            await _db.SaveChangesAsync(ct);
            return ToView(order, payment);
        }, ct);
    }

    private void Apply(OrderPayment payment, Order order, AuthorizationInfo auth, string? brand, string? lastDigits)
    {
        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status;
        payment.AuthorizedAmount = auth.Amount;
        payment.AuthorizedAt = auth.CreatedAt ?? _clock.GetUtcNow();
        payment.AuthorizationExpiresAt = auth.ExpiresAt;
        payment.CardBrand ??= brand;
        payment.CardLastDigits ??= lastDigits;
        order.SetStatus(OrderStatus.Authorized);
    }

    // ───────────────────────── fulfil (capture) ─────────────────────────

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken ct) => _locks.RunAsync(OrderKey(orderId), async () =>
    {
        var (order, payment) = await LoadAsync(orderId, buyerId: null, ct);
        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded && payment?.CaptureId is not null)
            return ToView(order, payment);   // a repeat: already fulfilled
        if (order.Status != OrderStatus.Authorized || payment?.AuthorizationId is null)
            throw PaymentException.Conflict("order_not_fulfillable", $"Order {orderId} is {order.Status}; only an authorized order can be fulfilled.");

        var invoiceId = InvoiceId(orderId, payment) + "-cap";
        var buyer = payment.BuyerId;

        // Already captured on PayPal's side (dropped call, restart)? Then that is the success.
        var live = await _gateway.GetAuthorizationAsync(payment.AuthorizationId, ct);
        CaptureInfo? capture = null;
        if (live.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
            capture = await _gateway.FindCaptureAsync(payment.ProcessorOrderId!, invoiceId, ct);

        if (capture is null)
        {
            if (live.Status == "VOIDED")
                throw PaymentException.Conflict("authorization_voided", $"The authorization for order {orderId} was voided on PayPal; the funds are no longer held. Cancel the order or ask the shopper to pay again.");

            payment.AuthorizationStatus = live.Status;
            payment.AuthorizationExpiresAt = live.ExpiresAt ?? payment.AuthorizationExpiresAt;
            var now = _clock.GetUtcNow();

            if (live.ExpiresAt is { } expires && now >= expires)
            {
                payment.AuthorizationStatus = "EXPIRED";
                await _db.SaveChangesAsync(ct);
                throw PaymentException.Conflict("authorization_expired",
                    $"The authorization for order {orderId} expired on {expires:u} and can no longer be renewed (an authorization can only be re-authorized within its 29-day authorization period). " +
                    "No money was taken. Cancel this order and ask the shopper to place a new order and pay again.");
            }

            string? renewalNote = null;
            var anchor = payment.AuthorizedAt ?? live.CreatedAt ?? now;
            if (now - anchor >= HonorPeriod)
            {
                // Past the honor period: renew the hold before taking the money.
                try
                {
                    var renewed = await _gateway.ReauthorizeAsync(payment.AuthorizationId, payment.Amount,
                        RequestKey(buyer, orderId, "reauth", $"{payment.Nonce}-{payment.ReauthorizationCount + 1}"), ct);
                    payment.AuthorizationId = renewed.Id;
                    payment.AuthorizationStatus = renewed.Status;
                    payment.AuthorizationExpiresAt = renewed.ExpiresAt ?? payment.AuthorizationExpiresAt;
                    payment.AuthorizedAt = now;
                    payment.ReauthorizationCount++;
                    await _db.SaveChangesAsync(ct);
                }
                catch (PaymentException ex) when (ex.ProviderRefusal)
                {
                    renewalNote = $" The authorization was past its honor period and could not be renewed ({ex.Message}).";
                    _logger.LogWarning("Reauthorization of order {OrderId} refused: {Code}.", orderId, ex.Code);
                }
            }

            try
            {
                capture = await Converge.OnceAsync<CaptureInfo>(
                    find: async () => payment.CaptureId is null && (await _gateway.GetAuthorizationAsync(payment.AuthorizationId, ct)).Status is "CAPTURED" or "PARTIALLY_CAPTURED"
                        ? await _gateway.FindCaptureAsync(payment.ProcessorOrderId!, invoiceId, ct) : null,
                    write: () => _gateway.CaptureAsync(payment.AuthorizationId, payment.Amount, invoiceId, RequestKey(buyer, orderId, "capture", payment.Nonce), ct));
            }
            catch (PaymentException ex) when (ex.ProviderRefusal)
            {
                throw new PaymentException(ex.HttpStatus, ex.Code,
                    $"Capture for order {orderId} was refused; no money was taken, the order stays authorized. {ex.Message}{renewalNote}", ex.DebugId, ex.Issues, providerRefusal: true, inner: ex);
            }
        }

        if (capture.Status is "DECLINED" or "FAILED")
            throw PaymentException.Conflict("capture_failed", $"PayPal reported the capture for order {orderId} as {capture.Status}; no money was taken.");

        // Fee and net are PayPal's own figures; if the capture response lacked them, read them back.
        if (capture.Fee is null || capture.Net is null) capture = await _gateway.GetCaptureAsync(capture.Id, capture, ct);

        payment.CaptureId = capture.Id;
        payment.CaptureStatus = capture.Status;
        payment.CapturedAmount = capture.Amount > 0 ? capture.Amount : payment.Amount;
        payment.ProcessorFee = capture.Fee;
        payment.NetAmount = capture.Net;
        payment.CapturedAt = _clock.GetUtcNow();
        payment.AuthorizationStatus = "CAPTURED";
        order.SetStatus(OrderStatus.Fulfilled);
        await _db.SaveChangesAsync(ct);
        return ToView(order, payment);
    }, ct);

    // ───────────────────────── cancel (void) ─────────────────────────

    public Task<OrderView> CancelAsync(int orderId, CancellationToken ct) => _locks.RunAsync(OrderKey(orderId), async () =>
    {
        var (order, payment) = await LoadAsync(orderId, buyerId: null, ct);
        if (order.Status == OrderStatus.Cancelled) return ToView(order, payment);
        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            throw PaymentException.Conflict("order_already_fulfilled", $"Order {orderId} is {order.Status}; the money was already taken. Refund it instead of cancelling.");

        if (order.Status == OrderStatus.Authorized && payment?.AuthorizationId is not null)
        {
            var live = await _gateway.GetAuthorizationAsync(payment.AuthorizationId, ct);
            if (live.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                throw PaymentException.Conflict("order_already_captured", $"The authorization for order {orderId} was already captured; refund it instead of cancelling.");

            if (live.Status != "VOIDED")
            {
                var expired = live.ExpiresAt is { } e && _clock.GetUtcNow() >= e;
                try
                {
                    var voided = await Converge.OnceAsync<AuthorizationInfo>(
                        find: async () => (await _gateway.GetAuthorizationAsync(payment.AuthorizationId, ct)) is { Status: "VOIDED" } v ? v : null,
                        write: () => _gateway.VoidAsync(payment.AuthorizationId, RequestKey(payment.BuyerId, orderId, "void", $"{payment.Nonce}-{payment.ReauthorizationCount}"), ct));
                    payment.AuthorizationStatus = voided.Status;
                }
                catch (PaymentException ex) when (ex.ProviderRefusal && expired)
                {
                    payment.AuthorizationStatus = "EXPIRED";   // an expired hold has already released the funds
                    _logger.LogInformation("Authorization of order {OrderId} had expired; marked cancelled without a void.", orderId);
                }
            }
            else
            {
                payment.AuthorizationStatus = "VOIDED";
            }
            payment.VoidedAt = _clock.GetUtcNow();
        }

        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync(ct);
        return ToView(order, payment);
    }, ct);

    // ───────────────────────── refunds ─────────────────────────

    public Task<RefundResult> RefundAsync(string buyerId, int orderId, RefundOrderRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200)
            throw PaymentException.BadRequest("idempotencyKey is required (at most 200 characters).");
        if (request.Amount is { } a && (a <= 0m || decimal.Round(a, 2) != a))
            throw PaymentException.BadRequest("amount must be positive with at most two decimals; omit it to refund everything still refundable.");

        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.IdempotencyKey))).ToLowerInvariant();

        return _locks.RunAsync(OrderKey(orderId), async () =>
        {
            var (order, payment) = await LoadAsync(orderId, buyerId, ct);
            if (payment?.CaptureId is null || order.Status is OrderStatus.AwaitingPayment or OrderStatus.Authorized or OrderStatus.Cancelled)
                throw PaymentException.Conflict("order_not_refundable", $"Order {orderId} is {order.Status}; only a fulfilled order can be refunded.");

            // Same key: the same refund, never a second one.
            var repeat = payment.Refunds.FirstOrDefault(r => r.KeyHash == keyHash);
            if (repeat is not null) return ToResult(order, payment, repeat);

            var refundable = payment.RefundableAmount();
            var amount = request.Amount ?? refundable;
            if (refundable <= 0m) throw PaymentException.Conflict("nothing_to_refund", $"Order {orderId} is already fully refunded.");
            if (amount > refundable)
                throw PaymentException.Conflict("refund_exceeds_captured", $"Only {refundable:0.00} {payment.Currency} remains refundable on order {orderId} (captured {payment.CapturedAmount:0.00}, already refunded {payment.RefundedAmount():0.00}).");

            var customId = keyHash[..32];
            var refund = await Converge.OnceAsync<RefundInfo>(
                find: () => _gateway.FindRefundAsync(payment.ProcessorOrderId!, customId, ct),
                write: () => _gateway.RefundAsync(payment.CaptureId, amount, customId, "eshop-refund-" + RefundKey(payment, keyHash), ct));

            var row = new PaymentRefund
            {
                OrderPaymentId = payment.Id, KeyHash = keyHash, ProcessorRefundId = refund.Id, Status = refund.Status,
                Amount = refund.Amount > 0 ? refund.Amount : amount, CreatedAt = _clock.GetUtcNow(),
            };
            payment.Refunds.Add(row);
            order.SetStatus(payment.RefundableAmount() <= 0m ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
            await _db.SaveChangesAsync(ct);
            return ToResult(order, payment, row);
        }, ct);
    }

    private RefundResult ToResult(Order order, OrderPayment payment, PaymentRefund r) =>
        new(r.ProcessorRefundId, r.Status, r.Amount, payment.RefundedAmount(), payment.RefundableAmount(), ToView(order, payment));

    // ───────────────────────── helpers ─────────────────────────

    /// <summary>Loads fresh state inside the order's lock. <paramref name="buyerId"/> null means an operator acting on any order.</summary>
    private async Task<(Order Order, OrderPayment? Payment)> LoadAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId && (buyerId == null || o.BuyerId == buyerId), ct)
                    ?? throw PaymentException.NotFound($"Order {orderId}");
        var payment = await _db.OrderPayments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        return (order, payment);
    }

    private OrderPayment NewPayment(Order order, string buyerId) => new()
    {
        OrderId = order.Id, BuyerId = buyerId, Currency = _settings.CurrencyCode, Amount = decimal.Round(order.Total(), 2), Nonce = NewNonce(),
    };

    private static string RefundKey(OrderPayment p, string keyHash) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{p.Nonce}|{p.OrderId}|{keyHash}"))).ToLowerInvariant()[..40];

    private static string OrderKey(int orderId) => "order:" + orderId;

    /// <summary>Keeps invoice ids and request keys unique per attempt even if order ids restart (restored or reset database).</summary>
    private static string NewNonce() => Guid.NewGuid().ToString("N")[..10];

    private static string InvoiceId(int orderId, OrderPayment p) => $"eshop-{orderId}-{p.AttemptNumber}-{p.Nonce}";

    private static string RequestKey(string buyerId, int orderId, string step, string token)
    {
        var who = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buyerId.ToLowerInvariant())))[..8].ToLowerInvariant();
        return $"eshop-{who}-o{orderId}-{step}-{token}";
    }

    private static string? LastFour(string? number)
    {
        var d = new string((number ?? "").Where(char.IsDigit).ToArray());
        return d.Length >= 4 ? d[^4..] : null;
    }

    private OrderView ToView(Order order, OrderPayment? p) => new(
        order.Id, order.Status.ToString(), decimal.Round(order.Total(), 2), p?.Currency ?? _settings.CurrencyCode, order.OrderDate,
        order.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        p is null ? null : new PaymentView(
            p.CardBrand, p.CardLastDigits, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount, p.AuthorizationExpiresAt,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.ProcessorFee, p.NetAmount, p.RefundedAmount(), p.RefundableAmount(),
            p.Refunds.OrderBy(r => r.Id).Select(r => new RefundView(r.ProcessorRefundId, r.Status, r.Amount, r.CreatedAt)).ToList()));
}
