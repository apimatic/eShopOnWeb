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
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using EShopAddress = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;
using EShopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using EShopOrderStatus = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.OrderStatus;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record OrderLineInput(int CatalogItemId, int Quantity);
public sealed record AddressInput(string? Street, string? City, string? State, string? Country, string? ZipCode);

public sealed record RefundView(string? RefundId, string? Status, decimal Amount, DateTimeOffset CreatedAt);

public sealed record PaymentView(
    string Status, string Currency, decimal Amount,
    string? AuthorizationId, string? AuthorizationStatus, decimal? AuthorizedAmount, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, string? PaymentMethodId, IReadOnlyList<RefundView> Refunds);

public sealed record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Quantity);

public sealed record OrderView(int OrderId, string Status, DateTimeOffset OrderDate, decimal Total, string Currency,
    IReadOnlyList<OrderLineView> Items, PaymentView? Payment);

public sealed class OrderPaymentService
{
    // PayPal honours an authorization for 3 days; it may be renewed up to day 29; from day 30 a new one is needed.
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan LastReauthorizeAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _gateway;
    private readonly PaymentMethodService _methods;
    private readonly KeyedLocks _locks;
    private readonly IUriComposer _uri;
    private readonly PayPalSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<OrderPaymentService> _log;

    public OrderPaymentService(CatalogContext db, PayPalGateway gateway, PaymentMethodService methods, KeyedLocks locks,
        IUriComposer uri, IOptions<PayPalSettings> settings, ILogger<OrderPaymentService> log, TimeProvider? clock = null)
    {
        _db = db; _gateway = gateway; _methods = methods; _locks = locks; _uri = uri; _settings = settings.Value; _log = log;
        _clock = clock ?? TimeProvider.System;
    }

    private string Cur => _settings.Currency;
    private DateTimeOffset Now => _clock.GetUtcNow();
    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    private Task<IDisposable> Turn(int orderId, CancellationToken ct) => _locks.AcquireAsync("order:" + orderId, ct);

    // ---- place order -----------------------------------------------------------------------------------------

    public async Task<OrderView> PlaceOrderAsync(string buyer, IReadOnlyList<OrderLineInput>? lines, AddressInput? address, CancellationToken ct)
    {
        if (lines is null or { Count: 0 }) throw PaymentException.Invalid("items must contain at least one catalog item.");
        if (lines.Any(l => l.Quantity <= 0 || l.Quantity > 1000)) throw PaymentException.Invalid("quantity must be between 1 and 1000.");
        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLineInput(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = merged.Select(l => l.CatalogItemId).ToList();
        var catalog = await _db.CatalogItems.AsNoTracking().Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
        var missing = ids.Where(i => !catalog.ContainsKey(i)).ToList();
        if (missing.Count > 0) throw PaymentException.Invalid("Unknown catalog item id(s): " + string.Join(", ", missing));

        var items = merged.Select(l =>
        {
            var c = catalog[l.CatalogItemId];
            var ordered = new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "n/a" : _uri.ComposePicUri(c.PictureUri));
            return new OrderItem(ordered, Money.Round(c.Price, Cur), l.Quantity);
        }).ToList();

        var ship = new EShopAddress(address?.Street ?? "n/a", address?.City ?? "n/a", address?.State ?? "", address?.Country ?? "n/a", address?.ZipCode ?? "n/a");
        var order = new EShopOrder(buyer, ship, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Placed order {OrderId} total {Total} {Currency}", order.Id, order.Total(), Cur);
        return ToView(order, null);
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyer, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyer).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        return orders.Select(o => ToView(o, payments.GetValueOrDefault(o.Id))).ToList();
    }

    // ---- pay (authorize) -------------------------------------------------------------------------------------

    public async Task<OrderView> PayAsync(string buyer, int orderId, string? savedPaymentMethodId, CardInput? card, CancellationToken ct)
    {
        if ((savedPaymentMethodId is null) == (card is null))
            throw PaymentException.Invalid("Provide either 'paymentMethodId' (a saved card) or 'card' (a one-off card), not both and not neither.");
        card?.Validate();

        using var turn = await Turn(orderId, ct);
        var order = await LoadOrder(orderId, buyer, ct);
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

        if (payment?.AuthorizationId is not null && order.Status != EShopOrderStatus.AwaitingPayment)
        {
            if (order.Status == EShopOrderStatus.Authorized) return ToView(order, payment); // repeat: the success
            throw PaymentException.Conflict($"Order is {order.Status}; it can no longer be paid.");
        }
        if (order.Status != EShopOrderStatus.AwaitingPayment) throw PaymentException.Conflict($"Order is {order.Status}; it cannot be paid.");

        var total = Money.Round(order.Total(), Cur);
        if (total <= 0) throw PaymentException.Invalid("Order total must be positive.");
        var amountWire = Money.ToWire(total, Cur);

        // The card is resolved before any PayPal order is created: a bad/foreign saved card costs nothing.
        CardRequest cardRequest;
        string instrument;
        if (savedPaymentMethodId is not null)
        {
            var saved = await _methods.RequireUsableAsync(buyer, savedPaymentMethodId, ct);
            cardRequest = new CardRequest { VaultId = saved.PaymentMethodId };
            instrument = "vault:" + saved.PaymentMethodId;
        }
        else
        {
            cardRequest = new CardRequest { Name = card!.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode, BillingAddress = card.ToAddress() };
            instrument = "card:" + _methods.Hmac(card.Number + "|" + card.Expiry);
        }

        if (payment is null)
        {
            payment = new OrderPayment { OrderId = orderId, Currency = Cur, Amount = total };
            _db.OrderPayments.Add(payment);
        }

        if (payment.PayPalOrderId is null)
        {
            var created = await WithOneResend(() => _gateway.CreateOrder($"eshop-{payment.Reference}-create", amountWire, $"eshop-{payment.Reference}",
                $"eshop-{payment.Reference}", $"eShopOnWeb order {orderId}"));
            payment.PayPalOrderId = created.Id;
            await _db.SaveChangesAsync(ct);
        }

        // find first: PayPal may already hold an authorization for this order (a dropped call, a restart)
        var auth = await FindAuthorization(payment.PayPalOrderId!);
        if (auth is null)
        {
            var requestId = $"eshop-{payment.Reference}-authorize-{Hash(instrument)[..24]}";
            OrderAuthorizeResponse response;
            try
            {
                response = await _gateway.AuthorizeOrder(payment.PayPalOrderId!, requestId, cardRequest);
            }
            catch (PaymentException ex) when (ex.WarrantsFind)
            {
                auth = await FindAuthorization(payment.PayPalOrderId!);
                if (auth is null) throw;
                response = null!;
            }
            if (auth is null)
            {
                if (response.Status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired || response.Links?.Any(l => l.Rel is "payer-action" or "approve") == true && response.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations is not { Count: > 0 })
                    throw new PaymentException(422, "PayPal requires the shopper to approve this payment in a browser; that flow is not supported.", FailureKind.Rejected, "PAYER_ACTION_REQUIRED");
                var first = response.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
                if (first is null) throw new PaymentException(502, "PayPal did not return an authorization for the order.", FailureKind.Unknown, "NO_AUTHORIZATION");
                auth = first;
            }
        }

        if (auth.Status == AuthorizationStatus.Denied || auth.Status == AuthorizationStatus.Voided)
            throw new PaymentException(422, "The payment was declined.", FailureKind.Rejected, "AUTHORIZATION_DENIED");

        var heldOk = auth.Amount is { } held && held.CurrencyCode == Cur && Money.TryParse(held.Value, out var heldAmount)
                     && Money.ToMinor(heldAmount, Cur) == Money.ToMinor(total, Cur);
        if (!heldOk)
        {
            _log.LogError("Authorization {AuthorizationId} for order {OrderId} does not match the order total; voiding it", auth.Id, orderId);
            try { await _gateway.Void(auth.Id!, $"eshop-{payment.Reference}-void"); } catch (PaymentException ex) { _log.LogError("Void after mismatch failed: {Message}", ex.Message); }
            throw new PaymentException(502, "PayPal authorized a different amount than the order total; the hold was released.", FailureKind.Provider, "AMOUNT_MISMATCH");
        }

        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status?.Value;
        payment.AuthorizedAmount = total;
        payment.AuthorizedAt ??= Now;
        payment.AuthorizationExpiresAt = ParseTime(auth.ExpirationTime);
        payment.PaymentMethodId = savedPaymentMethodId;
        order.MarkAuthorized();
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Authorized order {OrderId}: authorization {AuthorizationId}", orderId, auth.Id);
        return ToView(order, payment);
    }

    private async Task<AuthorizationWithAdditionalData?> FindAuthorization(string paypalOrderId)
    {
        try
        {
            var o = await _gateway.GetOrder(paypalOrderId);
            return o.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault();
        }
        catch (PaymentException ex) when (ex.WarrantsFind)
        {
            _log.LogWarning("Could not read PayPal order {PayPalOrderId} while looking for an authorization: {Message}", paypalOrderId, ex.Message);
            return null;
        }
    }

    /// <summary>Settles an ambiguous create by sending the same request id once more (PayPal replays its answer).</summary>
    private static async Task<T> WithOneResend<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (PaymentException ex) when (ex.Kind == FailureKind.Unknown) { return await call(); }
    }

    // ---- fulfil (capture) ------------------------------------------------------------------------------------

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var turn = await Turn(orderId, ct);
        var order = await LoadOrder(orderId, null, ct);
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (order.Status == EShopOrderStatus.Fulfilled && payment?.CaptureId is not null) return ToView(order, payment);
        if (order.Status != EShopOrderStatus.Authorized || payment?.AuthorizationId is null)
            throw PaymentException.Conflict($"Order is {order.Status}; only an authorized order can be fulfilled.");

        CapturedPayment? capture = null;
        var auth = await _gateway.GetAuthorization(payment.AuthorizationId);
        if (auth.Status == AuthorizationStatus.Captured || auth.Status == AuthorizationStatus.PartiallyCaptured)
            capture = await FindCapture(payment.PayPalOrderId); // captured before (dropped call): that is the success
        else if (auth.Status == AuthorizationStatus.Voided)
            throw PaymentException.Conflict("The authorization was voided; the shopper must pay again.", "AUTHORIZATION_VOIDED");

        if (capture is null)
        {
            await EnsureFresh(order, payment, auth, force: false);
            try
            {
                capture = await _gateway.Capture(payment.AuthorizationId, $"eshop-{payment.Reference}-capture", $"eshop-{payment.Reference}");
            }
            catch (PaymentException ex) when (ex.WarrantsFind)
            {
                capture = await FindCapture(payment.PayPalOrderId);
                if (capture is null && ex.Kind == FailureKind.Rejected)
                {
                    // refused: if the hold has gone stale in the meantime, renew it once and capture again
                    var current = await _gateway.GetAuthorization(payment.AuthorizationId);
                    if (IsStale(payment, current) && await EnsureFresh(order, payment, current, force: true))
                        capture = await _gateway.Capture(payment.AuthorizationId, $"eshop-{payment.Reference}-capture", $"eshop-{payment.Reference}");
                }
                if (capture is null) throw;
            }
        }

        if (capture.Status == CaptureStatus.Declined || capture.Status == CaptureStatus.Failed)
            throw new PaymentException(422, "PayPal declined the capture.", FailureKind.Rejected, "CAPTURE_DECLINED");

        var breakdown = capture.SellerReceivableBreakdown;
        if (breakdown?.PaypalFee is null || breakdown.NetAmount is null)
            breakdown = (await _gateway.GetCapture(capture.Id!)).SellerReceivableBreakdown ?? breakdown;

        payment.CaptureId = capture.Id;
        payment.CaptureStatus = capture.Status?.Value;
        payment.CapturedAmount = Money.ParseOrNull(capture.Amount?.Value);
        payment.PayPalFee = Money.ParseOrNull(breakdown?.PaypalFee?.Value);
        payment.NetAmount = Money.ParseOrNull(breakdown?.NetAmount?.Value);
        payment.CapturedAt ??= Now;
        payment.AuthorizationStatus = AuthorizationStatus.Captured.Value;
        order.MarkFulfilled();
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Fulfilled order {OrderId}: capture {CaptureId} amount {Amount} fee {Fee} net {Net}", orderId, capture.Id, payment.CapturedAmount, payment.PayPalFee, payment.NetAmount);
        return ToView(order, payment);
    }

    private async Task<CapturedPayment?> FindCapture(string? paypalOrderId)
    {
        if (paypalOrderId is null) return null;
        try
        {
            var o = await _gateway.GetOrder(paypalOrderId);
            var c = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? []).FirstOrDefault();
            return c is null ? null : await _gateway.GetCapture(c.Id!);
        }
        catch (PaymentException ex) when (ex.WarrantsFind)
        {
            _log.LogWarning("Could not look up a capture for PayPal order {PayPalOrderId}: {Message}", paypalOrderId, ex.Message);
            return null;
        }
    }

    private bool IsStale(OrderPayment payment, PaymentAuthorization auth)
    {
        var expires = ParseTime(auth.ExpirationTime) ?? payment.AuthorizationExpiresAt;
        var since = Now - (payment.AuthorizedAt ?? Now);
        return since >= HonorPeriod || (expires is not null && expires <= Now);
    }

    /// <summary>Renews a stale hold. Returns true when it was renewed; throws an operator-actionable error when it can no longer be.</summary>
    private async Task<bool> EnsureFresh(EShopOrder order, OrderPayment payment, PaymentAuthorization auth, bool force)
    {
        if (!force && !IsStale(payment, auth)) return false;
        var age = Now - (payment.AuthorizedAt ?? Now);
        if (age > LastReauthorizeAge)
            throw new PaymentException(409,
                $"The authorization for order {order.Id} is {(int)age.TotalDays} days old and can no longer be renewed (PayPal allows renewal only up to day 29). " +
                "Cancel this order (POST /api/orders/{id}/cancel) and ask the shopper to place and pay for a new order.",
                FailureKind.Request, "AUTHORIZATION_NOT_RENEWABLE");
        try
        {
            var renewed = await _gateway.Reauthorize(payment.AuthorizationId!, $"eshop-{payment.Reference}-reauth-{payment.AuthorizationId}", Money.ToWire(payment.Amount, Cur));
            var fresh = renewed.Id is not null ? await _gateway.GetAuthorization(renewed.Id) : renewed;
            payment.AuthorizationId = fresh.Id ?? payment.AuthorizationId;
            payment.AuthorizationStatus = fresh.Status?.Value;
            payment.AuthorizationExpiresAt = ParseTime(fresh.ExpirationTime);
            payment.ReauthorizationCount++;
            await _db.SaveChangesAsync();
            _log.LogWarning("Renewed stale authorization for order {OrderId}; now {AuthorizationId}", order.Id, payment.AuthorizationId);
            return true;
        }
        catch (PaymentException ex) when (ex.Kind == FailureKind.Rejected)
        {
            throw new PaymentException(409,
                $"The authorization for order {order.Id} has expired and PayPal refused to renew it ({ex.Message}). " +
                "Cancel this order and ask the shopper to place and pay for a new order.",
                FailureKind.Request, "AUTHORIZATION_NOT_RENEWABLE", ex.DebugId, ex.ProviderStatus, ex.Issues, ex);
        }
    }

    // ---- cancel (void) ---------------------------------------------------------------------------------------

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        using var turn = await Turn(orderId, ct);
        var order = await LoadOrder(orderId, null, ct);
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (order.Status == EShopOrderStatus.Cancelled) return ToView(order, payment);
        if (order.Status == EShopOrderStatus.Fulfilled) throw PaymentException.Conflict("The order is already fulfilled; refund it instead of cancelling.");

        if (payment?.AuthorizationId is not null)
        {
            var auth = await _gateway.GetAuthorization(payment.AuthorizationId);
            if (auth.Status == AuthorizationStatus.Captured || auth.Status == AuthorizationStatus.PartiallyCaptured)
                throw PaymentException.Conflict("The money was already captured at PayPal; refund the order instead.");
            if (auth.Status != AuthorizationStatus.Voided)
            {
                try { await _gateway.Void(payment.AuthorizationId, $"eshop-{payment.Reference}-void"); }
                catch (PaymentException ex) when (ex.WarrantsFind)
                {
                    var after = await _gateway.GetAuthorization(payment.AuthorizationId);
                    if (after.Status != AuthorizationStatus.Voided) throw;
                }
            }
            payment.AuthorizationStatus = AuthorizationStatus.Voided.Value;
            payment.VoidedAt = Now;
        }
        order.MarkCancelled();
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Cancelled order {OrderId}", orderId);
        return ToView(order, payment);
    }

    // ---- refund ----------------------------------------------------------------------------------------------

    public async Task<(RefundView Refund, OrderView Order)> RefundAsync(string buyer, int orderId, string? idempotencyKey, decimal? amount, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 200)
            throw PaymentException.Invalid("An idempotency key (body 'idempotencyKey' or the Idempotency-Key header, max 200 chars) is required.");
        if (amount is <= 0) throw PaymentException.Invalid("amount must be positive.");

        using var turn = await Turn(orderId, ct);
        var order = await LoadOrder(orderId, buyer, ct);
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (order.Status != EShopOrderStatus.Fulfilled || payment?.CaptureId is null)
            throw PaymentException.Conflict("Only a fulfilled (captured) order can be refunded.");

        var key = idempotencyKey.Trim();
        var already = payment.Refunds.FirstOrDefault(r => r.CallerKey == key);
        if (already is not null) return (ToRefundView(already), ToView(order, payment)); // same key: the original answer

        var captured = payment.CapturedAmount ?? payment.Amount;
        var refunded = payment.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
        var remaining = captured - refunded;
        var wanted = amount is null ? remaining : Money.Round(amount.Value, Cur);
        if (wanted <= 0 || Money.ToMinor(wanted, Cur) > Money.ToMinor(remaining, Cur))
            throw new PaymentException(422, $"Refund of {Money.ToWire(wanted, Cur)} {Cur} exceeds what is left to refund ({Money.ToWire(remaining, Cur)} {Cur} of {Money.ToWire(captured, Cur)} captured).", code: "REFUND_EXCEEDS_CAPTURE");

        var hash = Hash($"{payment.Reference}|{key}");
        var requestId = $"eshop-refund-{payment.Reference}-{hash[..32]}";
        var customId = $"eshop-{payment.Reference}-{hash[..16]}";
        Refund? result;
        try
        {
            result = await _gateway.RefundCapture(payment.CaptureId, requestId, Money.ToWire(wanted, Cur), customId);
        }
        catch (PaymentException ex) when (ex.WarrantsFind)
        {
            result = await FindRefund(payment.PayPalOrderId, customId);
            if (result is null) throw;
        }
        if (result.Status == RefundStatus.Failed || result.Status == RefundStatus.Cancelled)
            throw new PaymentException(422, "PayPal could not complete the refund.", FailureKind.Rejected, "REFUND_FAILED");

        var row = new PaymentRefund
        {
            CallerKey = key, RefundId = result.Id, Status = result.Status?.Value, CreatedAt = Now,
            Amount = Money.ParseOrNull(result.Amount?.Value) ?? wanted
        };
        payment.Refunds.Add(row);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Refunded order {OrderId}: refund {RefundId} amount {Amount}", orderId, row.RefundId, row.Amount);
        return (ToRefundView(row), ToView(order, payment));
    }

    private async Task<Refund?> FindRefund(string? paypalOrderId, string customId)
    {
        if (paypalOrderId is null) return null;
        try
        {
            var o = await _gateway.GetOrder(paypalOrderId);
            var r = o.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? []).FirstOrDefault(x => x.CustomId == customId);
            return r is null ? null : await _gateway.GetRefund(r.Id!);
        }
        catch (PaymentException ex) when (ex.WarrantsFind)
        {
            _log.LogWarning("Could not look up refund by key: {Message}", ex.Message);
            return null;
        }
    }

    // ---- helpers ---------------------------------------------------------------------------------------------

    private async Task<EShopOrder> LoadOrder(int orderId, string? buyer, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // another shopper's order looks exactly like a missing one
        if (order is null || (buyer is not null && order.BuyerId != buyer)) throw PaymentException.NotFound("Order");
        return order;
    }

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static RefundView ToRefundView(PaymentRefund r) => new(r.RefundId, r.Status, r.Amount, r.CreatedAt);

    public OrderView ToView(EShopOrder o, OrderPayment? p) => new(o.Id, o.Status.ToString(), o.OrderDate, Money.Round(o.Total(), Cur), Cur,
        o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        p is null ? null : ToPaymentView(p));

    private static PaymentView ToPaymentView(OrderPayment p)
    {
        var refunds = p.Refunds.OrderBy(r => r.CreatedAt).ToList();
        var refunded = refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
        string status = p.VoidedAt is not null ? "Voided"
            : p.CaptureId is not null
                ? (refunded <= 0 ? "Captured" : refunded >= (p.CapturedAmount ?? p.Amount) ? "Refunded" : "PartiallyRefunded")
            : p.AuthorizationId is not null ? "Authorized" : "NotPaid";
        return new PaymentView(status, p.Currency, p.Amount, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount, p.AuthorizationExpiresAt,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, refunded, p.PaymentMethodId,
            refunds.Select(ToRefundView).ToList());
    }
}
