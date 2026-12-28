using System;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLine(int CatalogItemId, int Quantity);
public record ShipToInput(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record PayWith(CardInput? Card, string? PaymentMethodId);

public record AuthorizationView(string? Id, string? Status, decimal? Amount, DateTimeOffset? ExpiresAt, int Reauthorizations);
public record CaptureView(string? Id, string? Status, decimal? Amount, decimal? PayPalFee, decimal? NetAmount, DateTimeOffset? CapturedAt);
public record RefundView(string RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);
public record OrderPaymentView(int OrderId, string State, string Currency, decimal Total, DateTimeOffset OrderDate, string? PayPalOrderId,
    AuthorizationView? Authorization, CaptureView? Capture, decimal RefundedAmount, IReadOnlyList<RefundView> Refunds, string? LastError,
    IReadOnlyList<OrderItemView> Items);
public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record SavedCardView(string PaymentMethodId, string Brand, string Last4, string? Expiry, string? Name, DateTimeOffset CreatedAt)
{
    public string Description => $"{Brand} ending {Last4}" + (string.IsNullOrEmpty(Expiry) ? "" : $", expires {Expiry}");
}

/// <summary>Application logic for orders, payments and saved cards. All PayPal contact goes through <see cref="PayPalGateway"/>.</summary>
public class PaymentService
{
    // PayPal keeps an authorization honoured for 3 days; reauthorization is allowed from day 4 until day 29 (Payments.ReauthorizePayment remarks).
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxAuthorizationAge = TimeSpan.FromDays(29);
    // A write must not be cut by the caller hanging up once PayPal may be acting; it runs on this budget instead.
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(90);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedGate _gate;
    private readonly IUriComposer _uri;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalGateway paypal, KeyedGate gate, IUriComposer uri, ILogger<PaymentService> log)
    {
        _db = db; _paypal = paypal; _gate = gate; _uri = uri; _log = log;
    }

    private static CancellationTokenSource WriteScope() => new(WriteBudget);

    // ================================================================== orders

    public async Task<int> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLine> lines, ShipToInput? ship, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0) throw new PaymentApiException(400, "An order needs at least one item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000)) throw new PaymentApiException(400, "Quantities must be between 1 and 1000.");

        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLine(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = merged.Select(m => m.CatalogItemId).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0) throw new PaymentApiException(404, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = merged.Select(m =>
        {
            var c = catalog.First(x => x.Id == m.CatalogItemId);
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, _uri.ComposePicUri(c.PictureUri)), c.Price, m.Quantity);
        }).ToList();

        var address = new Address(
            Or(ship?.Street), Or(ship?.City), ship?.State ?? "", Or(ship?.Country), Or(ship?.ZipCode));
        var order = new Order(buyerId, address, items);
        var total = Round(order.Total());
        if (total <= 0m) throw new PaymentApiException(400, "The order total must be greater than zero.");

        // Order and its payment record are saved together in one SaveChanges (one transaction on a relational store).
        _db.PaymentRecords.Add(new PaymentRecord
        {
            Order = order, BuyerId = buyerId, Currency = _paypal.Currency, Amount = total, State = PaymentStates.AwaitingPayment,
        });
        await _db.SaveChangesAsync(ct);
        return order.Id;

        static string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "Not provided" : v.Trim();
    }

    private static decimal Round(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    private async Task<(Order Order, PaymentRecord Payment)> LoadAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var payment = await _db.PaymentRecords.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        // Someone else's order is indistinguishable from a missing one.
        if (payment is null || (buyerId is not null && payment.BuyerId != buyerId))
            throw new PaymentApiException(404, $"Order {orderId} was not found.");
        var order = await _db.Orders.Include(o => o.OrderItems).FirstAsync(o => o.Id == orderId, ct);
        return (order, payment);
    }

    public async Task<IReadOnlyList<OrderPaymentView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.PaymentRecords.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        return orders.Select(o => payments.TryGetValue(o.Id, out var p) ? View(o, p) : ViewWithoutPayment(o)).ToList();
    }

    public async Task<OrderPaymentView> GetOrderAsync(string buyerId, int orderId, CancellationToken ct)
    {
        var (o, p) = await LoadAsync(orderId, buyerId, ct);
        return View(o, p);
    }

    private OrderPaymentView ViewWithoutPayment(Order o) => new(o.Id, "NoPayment", _paypal.Currency, o.Total(), o.OrderDate, null, null, null, 0m, [], null, Items(o));

    private static IReadOnlyList<OrderItemView> Items(Order o) =>
        o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList();

    private static OrderPaymentView View(Order o, PaymentRecord p)
    {
        var refunds = p.Refunds.Where(r => IsLiveRefund(r)).OrderBy(r => r.Id)
            .Select(r => new RefundView(r.RefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt)).ToList();
        return new OrderPaymentView(o.Id, p.State, p.Currency, p.Amount, o.OrderDate, p.PayPalOrderId,
            p.AuthorizationId is null ? null : new AuthorizationView(p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount, p.AuthorizationExpiresAt, p.ReauthorizationCount),
            p.CaptureId is null ? null : new CaptureView(p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.CapturedAt),
            p.Refunds.Where(IsLiveRefund).Sum(r => r.Amount), refunds, p.LastError, Items(o));
    }

    private static bool IsLiveRefund(PaymentRefund r) => r.Status is not ("FAILED" or "CANCELLED");

    // ================================================================== pay (authorize)

    public async Task<OrderPaymentView> PayAsync(string buyerId, int orderId, PayWith how, CancellationToken ct)
    {
        if ((how.Card is null) == (how.PaymentMethodId is null))
            throw new PaymentApiException(400, "Provide either card details or a paymentMethodId, not both and not neither.");

        using var gate = await _gate.EnterAsync($"order:{orderId}", ct);
        var (order, p) = await LoadAsync(orderId, buyerId, ct);

        // Already authorized or beyond: a repeat is the same intent, answer with what is held.
        if (p.State is PaymentStates.Authorized or PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded)
            return View(order, p);
        if (p.State == PaymentStates.Cancelled)
            throw new PaymentApiException(409, "This order was cancelled and can no longer be paid.");

        string? vaultId = null;
        if (how.PaymentMethodId is not null)
        {
            // Ownership: the id must be one this shopper saved (and not deleted since).
            var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PayPalTokenId == how.PaymentMethodId && s.BuyerId == buyerId, ct);
            if (saved is null) throw new PaymentApiException(404, "Saved card not found.");
            vaultId = saved.PayPalTokenId;
        }

        // From here PayPal may be acting; do not abandon the write because the caller disconnected.
        using var scope = WriteScope();
        var wct = scope.Token;
        var amount = Round(order.Total());
        if (amount != p.Amount) throw new PaymentApiException(409, "The order total changed since it was placed.");

        AuthorizationResult auth;
        try
        {
            auth = await _paypal.AuthorizeAsync(
                requestKey: $"pay-{orderId}-{p.KeyNonce}-{p.Attempt}", invoiceId: $"ESHOP-{orderId}-{p.KeyNonce}-{p.Attempt}", customId: orderId.ToString(CultureInfo.InvariantCulture),
                amount, how.Card, vaultId, wct);
        }
        catch (PayPalException ex) when (!ex.OutcomeUnknown)
        {
            // A definitive refusal: record it and move to the next attempt number so a retry uses a fresh PayPal request id.
            p.State = PaymentStates.PaymentFailed;
            p.LastError = Trim(ex.Message);
            p.Attempt++;
            Touch(p);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        if (auth.Amount != amount || !string.Equals(auth.Currency, p.Currency, StringComparison.OrdinalIgnoreCase))
        {
            _log.LogError("Order {OrderId}: PayPal authorized {Got} {Cur} but the order total is {Want} {WantCur}; voiding", orderId, auth.Amount, auth.Currency, amount, p.Currency);
            try { await _paypal.VoidAsync($"void-{orderId}-{p.KeyNonce}-{p.Attempt}", auth.AuthorizationId, wct); } catch (PayPalException vex) { _log.LogError(vex, "Voiding mismatched authorization {Auth} failed", auth.AuthorizationId); }
            p.State = PaymentStates.PaymentFailed; p.LastError = "PayPal authorized a different amount than the order total; the hold was released.";
            p.Attempt++; Touch(p);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentApiException(502, p.LastError);
        }

        p.State = PaymentStates.Authorized;
        p.PayPalOrderId = auth.PayPalOrderId;
        p.AuthorizationId = auth.AuthorizationId;
        p.AuthorizationStatus = auth.Status;
        p.AuthorizedAmount = auth.Amount;
        p.AuthorizedAt = DateTimeOffset.UtcNow;
        p.AuthorizationExpiresAt = auth.ExpiresAt;
        p.LastError = null;
        Touch(p);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {Auth}", orderId, auth.PayPalOrderId, auth.AuthorizationId);
        return View(order, p);
    }

    // ================================================================== fulfil (capture)

    public async Task<OrderPaymentView> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var gate = await _gate.EnterAsync($"order:{orderId}", ct);
        var (order, p) = await LoadAsync(orderId, null, ct);

        if (p.CaptureId is not null) return View(order, p);    // fulfilled before: that is the success
        if (p.State != PaymentStates.Authorized || p.AuthorizationId is null)
            throw new PaymentApiException(409, $"Order {orderId} is {p.State}; only an authorized order can be fulfilled.");

        using var scope = WriteScope();
        var wct = scope.Token;
        var now = DateTimeOffset.UtcNow;

        // Past the honor period: renew first so the capture does not depend on PayPal still honouring the old hold.
        var stale = now - (p.AuthorizedAt ?? p.CreatedAt) >= HonorPeriod || (p.AuthorizationExpiresAt is { } exp && exp <= now);
        var reauthFailure = default(PayPalException);
        if (stale) reauthFailure = await TryReauthorizeAsync(p, wct);

        CaptureResult cap;
        try
        {
            cap = await CaptureAsync(p, wct);
        }
        catch (PayPalException ex) when (!ex.OutcomeUnknown && ex.IsClientError && !stale && reauthFailure is null)
        {
            // The capture was refused; if the hold has gone stale on PayPal's side, renew it and capture once more.
            var renewFailure = await TryReauthorizeAsync(p, wct);
            if (renewFailure is not null) throw Unrenewable(p, ex, renewFailure);
            cap = await CaptureAsync(p, wct);
        }
        catch (PayPalException ex) when (!ex.OutcomeUnknown && (stale || reauthFailure is not null))
        {
            throw Unrenewable(p, ex, reauthFailure);
        }

        p.CaptureId = cap.CaptureId;
        p.CaptureStatus = cap.Status;
        p.CapturedAmount = cap.Amount;
        p.PayPalFee = cap.Fee;
        p.NetAmount = cap.Net;
        p.CapturedAt = DateTimeOffset.UtcNow;
        p.State = PaymentStates.Captured;
        p.AuthorizationStatus = "CAPTURED";
        p.LastError = null;
        Touch(p);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} fulfilled: capture {Capture} {Status}, fee {Fee}, net {Net}", orderId, cap.CaptureId, cap.Status, cap.Fee, cap.Net);
        return View(order, p);
    }

    private Task<CaptureResult> CaptureAsync(PaymentRecord p, CancellationToken ct) =>
        _paypal.CaptureAsync($"capture-{p.OrderId}-{p.KeyNonce}", p.AuthorizationId!, p.AuthorizedAmount ?? p.Amount, ct);

    /// <summary>Renews the hold; returns the failure instead of throwing so the caller decides what it means.</summary>
    private async Task<PayPalException?> TryReauthorizeAsync(PaymentRecord p, CancellationToken ct)
    {
        try
        {
            var age = DateTimeOffset.UtcNow - (p.AuthorizedAt ?? p.CreatedAt);
            if (age > MaxAuthorizationAge)
                return new PayPalException(422, $"the authorization is {(int)age.TotalDays} days old and PayPal only renews authorizations up to 29 days", issue: "AUTHORIZATION_TOO_OLD");

            var info = await _paypal.ReauthorizeAsync($"reauth-{p.OrderId}-{p.KeyNonce}-{p.ReauthorizationCount + 1}", p.AuthorizationId!, ct);
            if (info.Id.Length > 0) p.AuthorizationId = info.Id;
            p.AuthorizationStatus = info.Status;
            p.AuthorizationExpiresAt = info.ExpiresAt;
            if (info.Amount is { } a) p.AuthorizedAmount = a;
            p.AuthorizedAt = DateTimeOffset.UtcNow;
            p.ReauthorizationCount++;
            Touch(p);
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogInformation("Order {OrderId}: authorization renewed as {Auth}", p.OrderId, p.AuthorizationId);
            return null;
        }
        catch (PayPalException ex)
        {
            _log.LogWarning("Order {OrderId}: reauthorization failed: {Message}", p.OrderId, ex.Message);
            return ex;
        }
    }

    private PaymentApiException Unrenewable(PaymentRecord p, PayPalException captureFailure, PayPalException? renewFailure)
    {
        var why = renewFailure?.Message ?? "renewal was not possible";
        var msg = $"Order {p.OrderId} cannot be fulfilled: its PayPal authorization {p.AuthorizationId} (held since {p.AuthorizedAt:u}, expiry {(p.AuthorizationExpiresAt?.ToString("u") ?? "unknown")}) " +
                  $"is no longer capturable (PayPal said: {captureFailure.Message}) and could not be renewed ({why}). " +
                  "Cancel the order and ask the shopper to place and pay for it again." +
                  (captureFailure.DebugId is null ? "" : $" PayPal debug id: {captureFailure.DebugId}.");
        p.LastError = Trim(msg);
        Touch(p);
        _db.SaveChanges();
        return new PaymentApiException(409, msg);
    }

    // ================================================================== cancel (void)

    public async Task<OrderPaymentView> CancelAsync(int orderId, CancellationToken ct)
    {
        using var gate = await _gate.EnterAsync($"order:{orderId}", ct);
        var (order, p) = await LoadAsync(orderId, null, ct);

        if (p.State == PaymentStates.Cancelled) return View(order, p);
        if (p.CaptureId is not null || p.State is PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded)
            throw new PaymentApiException(409, $"Order {orderId} was already fulfilled and its money taken; use a refund instead of cancelling.");

        if (p.State == PaymentStates.Authorized && p.AuthorizationId is not null)
        {
            using var scope = WriteScope();
            var wct = scope.Token;
            // Find first: PayPal's own record settles a repeat or a previously dropped call.
            var current = await _paypal.GetAuthorizationAsync(p.AuthorizationId, wct);
            if (current.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                throw new PaymentApiException(409, $"Order {orderId}'s authorization has already been captured at PayPal; reconcile it before cancelling.");
            if (current.Status != "VOIDED")
            {
                var voided = await _paypal.VoidAsync($"void-{orderId}-{p.KeyNonce}", p.AuthorizationId, wct);
                if (voided.Status != "VOIDED") throw new PaymentApiException(502, "PayPal did not confirm the release of the held funds.");
            }
            p.AuthorizationStatus = "VOIDED";
        }

        p.State = PaymentStates.Cancelled;
        p.LastError = null;
        Touch(p);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} cancelled (hold released)", orderId);
        return View(order, p);
    }

    // ================================================================== refunds

    public async Task<(RefundView Refund, OrderPaymentView Order)> RefundAsync(string buyerId, int orderId, string idempotencyKey, decimal? amount, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 64)
            throw new PaymentApiException(400, "idempotencyKey is required (1-64 characters).");
        idempotencyKey = idempotencyKey.Trim();
        if (amount is { } a0 && (a0 <= 0m || Round(a0) != a0))
            throw new PaymentApiException(400, "amount must be positive with at most two decimals.");

        using var gate = await _gate.EnterAsync($"order:{orderId}", ct);
        var (order, p) = await LoadAsync(orderId, buyerId, ct);

        // Same key = same refund: answer with the one we hold, never a second one.
        var existing = p.Refunds.FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);
        if (existing is not null)
        {
            if (amount is { } ea && ea != existing.Amount)
                throw new PaymentApiException(409, "This idempotencyKey was already used for a refund of a different amount.");
            return (ToView(existing), View(order, p));
        }

        if (p.CaptureId is null || p.CapturedAmount is null)
            throw new PaymentApiException(409, "The order has not been fulfilled yet, so there is nothing to refund; cancel it instead.");

        var refunded = p.Refunds.Where(IsLiveRefund).Sum(r => r.Amount);
        var remaining = p.CapturedAmount.Value - refunded;
        var toRefund = amount ?? remaining;
        if (toRefund <= 0m) throw new PaymentApiException(409, "The captured payment is already fully refunded.");
        if (toRefund > remaining)
            throw new PaymentApiException(422, $"Cannot refund {toRefund.ToString("F2", CultureInfo.InvariantCulture)}: only {remaining.ToString("F2", CultureInfo.InvariantCulture)} of the captured {p.CapturedAmount.Value.ToString("F2", CultureInfo.InvariantCulture)} remains refundable.");

        using var scope = WriteScope();
        var wct = scope.Token;
        // PayPal holds the same request id for 45 days, so a dropped call replayed under this key returns the same refund.
        var requestKey = $"refund-{orderId}-{p.KeyNonce}-{Hash(idempotencyKey)}";
        var result = await _paypal.RefundAsync(requestKey, p.CaptureId, toRefund == p.CapturedAmount.Value && refunded == 0m ? null : toRefund,
            $"{orderId}:{idempotencyKey}".Length <= 127 ? $"{orderId}:{idempotencyKey}" : $"{orderId}:{Hash(idempotencyKey)}", wct);

        var row = new PaymentRefund
        {
            PaymentRecordId = p.Id, OrderId = orderId, IdempotencyKey = idempotencyKey,
            RefundId = result.RefundId, Status = result.Status, Amount = result.Amount, Currency = p.Currency,
        };
        p.Refunds.Add(row);
        var totalRefunded = p.Refunds.Where(IsLiveRefund).Sum(r => r.Amount);
        p.State = totalRefunded >= p.CapturedAmount.Value ? PaymentStates.Refunded : PaymentStates.PartiallyRefunded;
        Touch(p);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId}: refund {RefundId} {Status} for {Amount}", orderId, result.RefundId, result.Status, result.Amount);
        return (ToView(row), View(order, p));
    }

    private static RefundView ToView(PaymentRefund r) => new(r.RefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt);

    // ================================================================== saved cards

    public async Task<SavedCardView> SaveCardAsync(string buyerId, CardInput card, CancellationToken ct)
    {
        using var gate = await _gate.EnterAsync($"buyer:{buyerId}", ct);

        var customer = await _db.ShopperVaultCustomers.FirstOrDefaultAsync(c => c.BuyerId == buyerId, ct);
        if (customer is null)
        {
            customer = new ShopperVaultCustomer { BuyerId = buyerId, MerchantCustomerId = "eshop-" + Hash(buyerId, 16) + "-" + Guid.NewGuid().ToString("N")[..8] };
            _db.ShopperVaultCustomers.Add(customer);
            await _db.SaveChangesAsync(CancellationToken.None);
        }

        // Find: the same card (brand-agnostic last4 + expiry) already saved by this shopper is the success of a repeat.
        var last4 = new string(card.Number.Where(char.IsDigit).ToArray());
        last4 = last4.Length >= 4 ? last4[^4..] : last4;
        var dup = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.BuyerId == buyerId && s.Last4 == last4 && s.Expiry == card.Expiry, ct);
        if (dup is not null) return ToView(dup);

        using var scope = WriteScope();
        // The key names this shopper and this card; the epoch makes a re-save after a delete a new request rather than a replay of the deleted token.
        var requestKey = $"vault-{customer.MerchantCustomerId}-{customer.KeyNonce}-{customer.DeletionEpoch}-{Hash(last4 + "|" + card.Expiry + "|" + card.Name)}";
        var vaulted = await _paypal.SaveCardAsync(requestKey, card, customer.MerchantCustomerId, customer.PayPalCustomerId, scope.Token);

        if (customer.PayPalCustomerId is null && vaulted.CustomerId is not null) customer.PayPalCustomerId = vaulted.CustomerId;
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PayPalTokenId == vaulted.TokenId, CancellationToken.None);
        if (row is not null && row.BuyerId != buyerId) throw new PaymentApiException(409, "PayPal returned a card token that belongs to another shopper.");
        if (row is null)
        {
            row = new SavedPaymentMethod
            {
                BuyerId = buyerId, PayPalTokenId = vaulted.TokenId, Brand = vaulted.Brand, Last4 = vaulted.Last4,
                Expiry = vaulted.Expiry, CardholderName = vaulted.Name,
            };
            _db.SavedPaymentMethods.Add(row);
        }
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Shopper saved a card: token {Token}", vaulted.TokenId);
        return ToView(row);
    }

    public async Task<IReadOnlyList<SavedCardView>> ListCardsAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(s => s.BuyerId == buyerId).OrderBy(s => s.Id).ToListAsync(ct)).Select(ToView).ToList();

    public async Task DeleteCardAsync(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        using var gate = await _gate.EnterAsync($"buyer:{buyerId}", ct);
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PayPalTokenId == paymentMethodId && s.BuyerId == buyerId, ct);
        if (row is null) throw new PaymentApiException(404, "Saved card not found.");

        using var scope = WriteScope();
        try
        {
            await _paypal.DeleteCardAsync(row.PayPalTokenId, scope.Token);
        }
        catch (PayPalException ex) when ((ex.Issue ?? "").Contains("NOT_FOUND") || (ex.Issue ?? "").Contains("INVALID_RESOURCE_ID"))
        {
            // Already gone at PayPal: that is the outcome the shopper asked for.
        }

        _db.SavedPaymentMethods.Remove(row);
        var customer = await _db.ShopperVaultCustomers.FirstOrDefaultAsync(c => c.BuyerId == buyerId, CancellationToken.None);
        if (customer is not null) customer.DeletionEpoch++;
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Shopper deleted saved card token {Token}", paymentMethodId);
    }

    private static SavedCardView ToView(SavedPaymentMethod s) => new(s.PayPalTokenId, s.Brand, s.Last4, s.Expiry, s.CardholderName, s.CreatedAt);

    // ================================================================== reconciliation

    public const int MaxPagesPerWindow = 100;
    public static readonly TimeSpan SearchWindow = TimeSpan.FromDays(31);

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentApiException(400, "'to' must be later than 'from'.");
        if (to - from > TimeSpan.FromDays(366)) throw new PaymentApiException(400, "The range may not exceed 366 days.");

        var rows = new List<TransactionRow>();
        var pagesFetched = 0; var complete = true; var windows = 0; var totalItems = 0;
        for (var start = from; start < to; start += SearchWindow)
        {
            windows++;
            var end = start + SearchWindow < to ? start + SearchWindow : to;
            var page = 1; var totalPages = 1;
            while (page <= totalPages)
            {
                if (page > MaxPagesPerWindow) { complete = false; break; }
                var r = await _paypal.SearchTransactionsAsync(start, end, page, ct);
                pagesFetched++;
                rows.AddRange(r.Rows);
                totalPages = r.TotalPages;
                if (page == 1) totalItems += r.TotalItems;
                page++;
            }
        }

        // PayPal id -> eShop order, for every id PayPal could report about our payments.
        var payments = await _db.PaymentRecords.Include(x => x.Refunds).ToListAsync(ct);
        var byPayPalId = new Dictionary<string, (int OrderId, string Kind)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in payments)
        {
            void Add(string? id, string kind) { if (!string.IsNullOrEmpty(id)) byPayPalId[id] = (p.OrderId, kind); }
            Add(p.AuthorizationId, "authorization"); Add(p.CaptureId, "capture"); Add(p.PayPalOrderId, "order");
            foreach (var rf in p.Refunds) Add(rf.RefundId, "refund");
        }

        var matched = new List<ReconciledTransaction>(); var paypalOnly = new List<ReconciledTransaction>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in rows)
        {
            int? orderId = null; string? kind = null;
            foreach (var id in new[] { t.TransactionId, t.ReferenceId })
                if (id is not null && byPayPalId.TryGetValue(id, out var hit)) { orderId = hit.OrderId; kind = hit.Kind; if (t.TransactionId is not null) seen.Add(t.TransactionId); if (t.ReferenceId is not null) seen.Add(t.ReferenceId); break; }
            if (orderId is null && TryOrderFromInvoice(t.InvoiceId ?? t.CustomField, out var inv, out var nonce) && payments.Any(p => p.OrderId == inv && p.KeyNonce == nonce))
            { orderId = inv; kind = "invoice"; }

            var line = new ReconciledTransaction(t, orderId, kind);
            (orderId is null ? paypalOnly : matched).Add(line);
        }

        // eShop payments that should be in the range but PayPal did not list.
        var eshopOnly = payments
            .Where(p => p.AuthorizationId is not null && p.AuthorizedAt is { } at && at >= from && at < to)
            .Where(p => !(p.AuthorizationId is not null && seen.Contains(p.AuthorizationId)) &&
                        !(p.CaptureId is not null && seen.Contains(p.CaptureId)) &&
                        !p.Refunds.Any(r => seen.Contains(r.RefundId)))
            .Select(p => new EshopOnlyPayment(p.OrderId, p.State, p.Currency, p.CapturedAmount ?? p.AuthorizedAmount ?? p.Amount, p.AuthorizationId, p.CaptureId))
            .ToList();

        return new ReconciliationReport(from, to, complete, windows, pagesFetched, totalItems, rows.Count, matched, paypalOnly, eshopOnly,
            complete ? null : $"Stopped after {MaxPagesPerWindow} pages in a {SearchWindow.TotalDays:0}-day window; narrow the range.");
    }

    // Invoice ids are ESHOP-{orderId}-{nonce}-{attempt}; the nonce ties a PayPal record to THIS database's order (the merchant account may hold other apps' ESHOP-* ids).
    private static bool TryOrderFromInvoice(string? v, out int orderId, out string nonce)
    {
        orderId = 0; nonce = "";
        if (v is null) return false;
        var parts = v.Split('-');
        if (parts.Length < 4 || parts[0] != "ESHOP" || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out orderId)) return false;
        nonce = parts[2];
        return true;
    }

    // ================================================================== helpers

    private static void Touch(PaymentRecord p) => p.UpdatedAt = DateTimeOffset.UtcNow;
    private static string Trim(string s) => s.Length > 900 ? s[..900] : s;

    internal static string Hash(string s, int len = 32)
    {
        var h = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
        return h[..len];
    }
}

public record ReconciledTransaction(TransactionRow Transaction, int? OrderId, string? MatchedBy);
public record EshopOnlyPayment(int OrderId, string State, string Currency, decimal Amount, string? AuthorizationId, string? CaptureId);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, int Windows, int PagesFetched, int TotalItems, int TransactionsRead,
    IReadOnlyList<ReconciledTransaction> Matched, IReadOnlyList<ReconciledTransaction> PayPalOnly, IReadOnlyList<EshopOnlyPayment> EshopOnly, string? Note);
