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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using Order = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using PayPalOrder = PayPalServerSdk.Models.Order;
using Address = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Order payment lifecycle: place → authorize → fulfil (capture) | cancel (void) → refund, plus saved cards.
/// Every write is "find, then write, then find again on doubt" against PayPal's own record and the order's row,
/// serialized per order inside this process. No claim rows or markers are stored.
/// </summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PayPalSettings _settings;
    private readonly KeyedLocks _locks;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, PayPalSettings settings, KeyedLocks locks, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _settings = settings;
        _locks = locks;
        _logger = logger;
    }

    // =========================================================================================
    // Orders
    // =========================================================================================

    public async Task<OrderView> PlaceOrderAsync(string buyerId, IReadOnlyList<NewOrderItem>? items, NewOrderAddress? address, CancellationToken ct)
    {
        if (items is null || items.Count == 0) throw Bad("An order needs at least one item.");
        if (items.Any(i => i.Quantity <= 0 || i.Quantity > 1000)) throw Bad("Quantities must be between 1 and 1000.");

        var wanted = items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0) throw new PaymentException(HttpStatusCode.NotFound, $"Catalog item(s) not found: {string.Join(", ", missing)}.");

        var orderItems = catalog.Select(c => new OrderItem(new CatalogItemOrdered(c.Id, c.Name, c.PictureUri ?? string.Empty), c.Price, wanted[c.Id])).ToList();
        string Pick(string? v) => string.IsNullOrWhiteSpace(v) ? "Not provided" : v.Trim();
        var ship = new Address(Pick(address?.Street), Pick(address?.City), address?.State?.Trim() ?? string.Empty, Pick(address?.Country), Pick(address?.ZipCode));
        var order = new Order(buyerId, ship, orderItems);

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        var payment = NewPayment(order);
        _db.OrderPayments.Add(payment);
        await _db.SaveChangesAsync(ct);
        return ToView(order, payment, []);
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var orderIds = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Where(p => orderIds.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var refunds = (await _db.OrderRefunds.Where(r => orderIds.Contains(r.OrderId)).ToListAsync(ct)).ToLookup(r => r.OrderId);
        var views = new List<OrderView>();
        foreach (var o in orders)
        {
            if (!payments.TryGetValue(o.Id, out var p)) p = NewPayment(o);
            views.Add(ToView(o, p, refunds[o.Id].ToList()));
        }
        return views;
    }

    // =========================================================================================
    // Pay (authorize)
    // =========================================================================================

    public async Task<OrderView> PayAsync(string buyerId, int orderId, CardInput? card, string? paymentMethodId, CancellationToken ct)
    {
        var (order, _) = await LoadAsync(orderId, buyerId, ct);

        // Decide the payment source and validate it before touching PayPal.
        CardRequest cardRequest;
        string? brand = null, last = null;
        var hasCard = card is { HasAny: true };
        if (!string.IsNullOrWhiteSpace(paymentMethodId))
        {
            if (hasCard) throw Bad("Provide either card details or a paymentMethodId, not both.");
            if (!Guid.TryParse(paymentMethodId, out var pmId)) throw new PaymentException(HttpStatusCode.NotFound, "Saved card not found.");
            var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == pmId && m.BuyerId == buyerId, ct)
                ?? throw new PaymentException(HttpStatusCode.NotFound, "Saved card not found.");
            cardRequest = new CardRequest { VaultId = saved.VaultId };
            brand = saved.Brand; last = saved.LastDigits;
        }
        else if (hasCard)
        {
            var (number, expiry) = card!.Normalize();
            cardRequest = new CardRequest { Number = number, Expiry = expiry, SecurityCode = card.SecurityCode, Name = card.Name };
            last = number[^4..];
        }
        else throw Bad("Provide card details or a paymentMethodId.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var p = await ReloadPaymentAsync(order, ct);

        switch (p.State)
        {
            case PaymentState.Cancelled: throw Conflict("The order has been cancelled.");
            case PaymentState.AwaitingPayment: break;
            default: return await ViewAsync(order, p, ct); // already authorized (or later): a repeat is the same success
        }

        // Find: a previous attempt may have authorized without us recording it (dropped call, restart).
        if (p.PayPalOrderId is not null && await TryAdoptAuthorizationAsync(p, ct)) return await ViewAsync(order, p, ct);

        p.AuthAttempts++;
        await _db.SaveChangesAsync(ct);

        try
        {
            if (p.PayPalOrderId is null)
            {
                var created = await _paypal.CreateOrderAsync(p.CurrencyCode, p.Amount, CustomRef(orderId), $"eshop-create-{orderId}-{p.AuthAttempts}", ct);
                p.PayPalOrderId = created.Id ?? throw new PayPalException("PayPal returned no order id.", null, null, null, false);
                await _db.SaveChangesAsync(ct);
            }

            OrderAuthorizeResponse auth;
            try
            {
                auth = await _paypal.AuthorizeOrderAsync(p.PayPalOrderId, cardRequest, $"eshop-auth-{orderId}-{p.AuthAttempts}", ct);
            }
            catch (PayPalException ex) when (ex.OutcomeUnknown || ex.ProviderStatus is 409 or 422)
            {
                // Doubt: ask PayPal what it holds before declaring failure.
                if (await TryAdoptAuthorizationAsync(p, ct)) return await ViewAsync(order, p, ct);
                throw;
            }

            if (auth.Status == OrderStatus.PayerActionRequired)
                throw new PaymentException(HttpStatusCode.UnprocessableEntity, "PayPal requires the shopper to approve this card payment in a browser (payer action required); this API does not support that flow.");

            var authorization = auth.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            if (authorization?.Id is null)
                throw new PaymentException(HttpStatusCode.UnprocessableEntity, $"PayPal did not authorize the payment (order status {auth.Status}).");

            if (!AmountMatches(authorization.Amount, p.Amount, p.CurrencyCode))
            {
                await TryVoidQuietly(authorization.Id, orderId, ct);
                throw new PaymentException(HttpStatusCode.BadGateway, "PayPal held an amount different from the order total; the hold was released.");
            }

            var cardOut = auth.PaymentSource?.Card;
            p.CardBrand = cardOut?.Brand?.ToString() ?? brand;
            p.CardLastDigits = cardOut?.LastDigits ?? last;
            ApplyAuthorization(p, authorization.Id, authorization.Status?.ToString(), authorization.CreateTime, authorization.ExpirationTime);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrderId} authorization={AuthorizationId}", orderId, p.PayPalOrderId, p.AuthorizationId);
            return await ViewAsync(order, p, ct);
        }
        catch (PayPalException ex)
        {
            // A definitive refusal leaves a PayPal order that cannot be paid again; start fresh next time.
            if (!ex.OutcomeUnknown && ex.ProviderStatus is 400 or 422) { p.PayPalOrderId = null; await _db.SaveChangesAsync(ct); }
            throw;
        }
    }

    private async Task<bool> TryAdoptAuthorizationAsync(OrderPayment p, CancellationToken ct)
    {
        PayPalOrder existing;
        try { existing = await _paypal.GetOrderAsync(p.PayPalOrderId!, ct); }
        catch (PayPalException ex) when (ex.ProviderStatus == 404) { return false; }
        var a = existing.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? [])
            .FirstOrDefault(x => x.Id is not null && x.Status != AuthorizationStatus.Voided && x.Status != AuthorizationStatus.Denied);
        if (a is null) return false;
        ApplyAuthorization(p, a.Id!, a.Status?.ToString(), a.CreateTime, a.ExpirationTime);
        await _db.SaveChangesAsync(ct);
        return true;
    }

    private static void ApplyAuthorization(OrderPayment p, string id, string? status, string? created, string? expires)
    {
        p.AuthorizationId = id;
        p.AuthorizationStatus = status;
        p.AuthorizedAt = Parse(created) ?? p.AuthorizedAt ?? DateTimeOffset.UtcNow;
        p.AuthorizationExpiresAt = Parse(expires);
        p.State = PaymentState.Authorized;
    }

    // =========================================================================================
    // Fulfil (capture)
    // =========================================================================================

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        var (order, _) = await LoadAsync(orderId, null, ct);
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var p = await ReloadPaymentAsync(order, ct);

        if (p.State is PaymentState.Fulfilled or PaymentState.PartiallyRefunded or PaymentState.Refunded) return await ViewAsync(order, p, ct);
        if (p.State != PaymentState.Authorized || p.AuthorizationId is null)
            throw Conflict($"Order {orderId} is {p.State}; only an authorized order can be fulfilled.");

        // Invoice ids are unique per merchant at PayPal: tie it to this payment (the PayPal order id) too.
        var invoiceId = $"{CustomRef(orderId)}-{p.PayPalOrderId}";

        // Find: capture already taken (dropped call / crash after capture)?
        if (await TryAdoptCaptureAsync(p, invoiceId, ct)) return await ViewAsync(order, p, ct);

        var auth = await _paypal.GetAuthorizationAsync(p.AuthorizationId, ct);
        if (auth.Status == AuthorizationStatus.Captured)
            throw Conflict($"PayPal shows authorization {p.AuthorizationId} as already captured but no matching capture could be located; check PayPal for order {orderId}.");
        if (auth.Status == AuthorizationStatus.Voided || auth.Status == AuthorizationStatus.Denied)
            throw Conflict($"The authorization for order {orderId} is {auth.Status}; it cannot be captured. Ask the shopper to pay again or cancel the order.");

        ApplyAuthorization(p, auth.Id ?? p.AuthorizationId, auth.Status?.ToString(), auth.CreateTime, auth.ExpirationTime);
        if (IsStale(auth)) await RenewAsync(p, ct);

        CapturedPayment captured;
        try
        {
            captured = await CaptureAsync(p, invoiceId, ct);
        }
        catch (PayPalException ex) when (!ex.OutcomeUnknown && IsExpiryIssue(ex))
        {
            await RenewAsync(p, ct);
            captured = await CaptureAsync(p, invoiceId, ct);
        }
        catch (PayPalException ex) when (ex.OutcomeUnknown || ex.ProviderStatus is 409 or 422)
        {
            if (await TryAdoptCaptureAsync(p, invoiceId, ct)) return await ViewAsync(order, p, ct);
            throw;
        }

        await ApplyCaptureAsync(p, captured.Id!, ct);
        _logger.LogInformation("Order {OrderId} fulfilled: capture={CaptureId} status={Status}", orderId, p.CaptureId, p.CaptureStatus);
        return await ViewAsync(order, p, ct);
    }

    private async Task<CapturedPayment> CaptureAsync(OrderPayment p, string invoiceId, CancellationToken ct)
    {
        var c = await _paypal.CaptureAsync(p.AuthorizationId!, p.Amount, p.CurrencyCode, invoiceId, $"eshop-capture-{p.OrderId}-{p.AuthorizationId}", ct);
        if (c.Id is null) throw new PayPalException("PayPal returned no capture id.", null, null, null, true);
        return c;
    }

    private async Task<bool> TryAdoptCaptureAsync(OrderPayment p, string invoiceId, CancellationToken ct)
    {
        if (p.PayPalOrderId is null) return false;
        PayPalOrder o;
        try { o = await _paypal.GetOrderAsync(p.PayPalOrderId, ct); }
        catch (PayPalException ex) when (ex.ProviderStatus == 404) { return false; }
        var cap = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? []).FirstOrDefault(c => c.Id is not null && c.InvoiceId == invoiceId);
        if (cap?.Id is null) return false;
        await ApplyCaptureAsync(p, cap.Id, ct);
        return true;
    }

    private async Task ApplyCaptureAsync(OrderPayment p, string captureId, CancellationToken ct)
    {
        // The write response is minimal; the settled amounts/fee/net come from PayPal's record of the capture.
        var cap = await _paypal.GetCaptureAsync(captureId, ct);
        if (cap.Status == CaptureStatus.Declined || cap.Status == CaptureStatus.Failed)
            throw new PaymentException(HttpStatusCode.UnprocessableEntity, $"PayPal reported the capture as {cap.Status}; the order stays authorized.");
        p.CaptureId = captureId;
        p.CaptureStatus = cap.Status?.ToString();
        p.CapturedAmount = ParseMoney(cap.Amount) ?? ParseMoney(cap.SellerReceivableBreakdown?.GrossAmount);
        p.PayPalFee = ParseMoney(cap.SellerReceivableBreakdown?.PaypalFee);
        p.NetAmount = ParseMoney(cap.SellerReceivableBreakdown?.NetAmount);
        p.CapturedAt = Parse(cap.CreateTime) ?? DateTimeOffset.UtcNow;
        p.AuthorizationStatus = AuthorizationStatus.Captured.ToString();
        p.State = PaymentState.Fulfilled;
        await _db.SaveChangesAsync(ct);
    }

    private static bool IsStale(PaymentAuthorization a)
    {
        var now = DateTimeOffset.UtcNow;
        var expires = Parse(a.ExpirationTime);
        if (expires is not null && expires <= now) return true;
        var created = Parse(a.CreateTime);
        return created is not null && now - created >= HonorPeriod;
    }

    private static bool IsExpiryIssue(PayPalException ex) =>
        ex.Issue?.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) == true;

    private async Task RenewAsync(OrderPayment p, CancellationToken ct)
    {
        var age = p.AuthorizedAt is { } at ? DateTimeOffset.UtcNow - at : TimeSpan.Zero;
        if (age > MaxReauthAge)
            throw Conflict($"The authorization for order {p.OrderId} is {(int)age.TotalDays} days old and can no longer be renewed (PayPal allows renewing for 29 days). Cancel the order and ask the shopper to pay again.");
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(p.AuthorizationId!, p.Amount, p.CurrencyCode, $"eshop-reauth-{p.OrderId}-{p.AuthorizationId}", ct);
            if (renewed.Id is null) throw new PayPalException("PayPal returned no authorization id.", null, null, null, true);
            _logger.LogWarning("Order {OrderId} authorization renewed: {Old} -> {New}", p.OrderId, p.AuthorizationId, renewed.Id);
            ApplyAuthorization(p, renewed.Id, renewed.Status?.ToString(), renewed.CreateTime, renewed.ExpirationTime);
            p.AuthorizedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        catch (PayPalException ex)
        {
            throw Conflict($"The authorization for order {p.OrderId} has gone stale and PayPal would not renew it ({ex.Issue ?? ex.Message}). Cancel the order and ask the shopper to pay again.", ex);
        }
    }

    // =========================================================================================
    // Cancel (void)
    // =========================================================================================

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        var (order, _) = await LoadAsync(orderId, null, ct);
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var p = await ReloadPaymentAsync(order, ct);

        if (p.State == PaymentState.Cancelled) return await ViewAsync(order, p, ct);
        if (p.State is PaymentState.Fulfilled or PaymentState.PartiallyRefunded or PaymentState.Refunded)
            throw Conflict($"Order {orderId} is already fulfilled; refund it instead of cancelling.");

        if (p.State == PaymentState.Authorized && p.AuthorizationId is not null)
        {
            try
            {
                await _paypal.VoidAsync(p.AuthorizationId, $"eshop-void-{orderId}-{p.AuthorizationId}", ct);
            }
            catch (PayPalException ex)
            {
                // Doubt (dropped call, 409/422 on a repeat): PayPal's record decides.
                var a = await _paypal.GetAuthorizationAsync(p.AuthorizationId, ct);
                if (a.Status == AuthorizationStatus.Captured) throw Conflict($"Order {orderId} has already been captured at PayPal; refund it instead.", ex);
                if (a.Status != AuthorizationStatus.Voided) throw;
            }
            p.AuthorizationStatus = AuthorizationStatus.Voided.ToString();
        }
        p.State = PaymentState.Cancelled;
        p.CancelledAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} cancelled", orderId);
        return await ViewAsync(order, p, ct);
    }

    // =========================================================================================
    // Refunds
    // =========================================================================================

    public async Task<RefundResult> RefundAsync(string buyerId, int orderId, decimal? amount, string? idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 200) throw Bad("An idempotency key (1-200 chars) is required.");
        if (amount is not null && (amount <= 0 || decimal.Round(amount.Value, 2) != amount)) throw Bad("Refund amount must be positive with at most two decimals.");
        var (order, _) = await LoadAsync(orderId, buyerId, ct);

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var p = await ReloadPaymentAsync(order, ct);

        // Find: the same key already refunded -> that refund is the answer.
        var existing = await _db.OrderRefunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.IdempotencyKey == idempotencyKey, ct);
        if (existing is not null) return new RefundResult(orderId, existing.PayPalRefundId, existing.Status, existing.Amount, true, await PaymentViewAsync(p, ct));

        if (p.State is not (PaymentState.Fulfilled or PaymentState.PartiallyRefunded) || p.CaptureId is null)
            throw Conflict($"Order {orderId} is {p.State}; only a fulfilled order can be refunded.");

        var refunded = await RefundedTotalAsync(orderId, ct);
        var captured = p.CapturedAmount ?? p.Amount;
        var remaining = captured - refunded;
        if (remaining <= 0) throw Conflict("The captured payment is already fully refunded.");
        var toRefund = amount ?? remaining;
        if (toRefund > remaining) throw new PaymentException(HttpStatusCode.UnprocessableEntity, $"Refund of {toRefund:F2} exceeds the refundable balance of {remaining:F2}.");

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey))).ToLowerInvariant()[..32];
        var customId = $"{CustomRef(orderId)}-{digest}";
        Refund refund;
        try
        {
            refund = await _paypal.RefundAsync(p.CaptureId, toRefund, p.CurrencyCode, customId, $"eshop-refund-{orderId}-{digest}", ct);
        }
        catch (PayPalException ex) when (ex.OutcomeUnknown || ex.ProviderStatus is 409 or 422)
        {
            var found = await FindRefundAsync(p, customId, ct);
            if (found is null) throw;
            refund = found;
        }
        if (refund.Id is null) throw new PaymentException(HttpStatusCode.BadGateway, "PayPal returned no refund id.");

        var row = new OrderRefund
        {
            OrderId = orderId,
            IdempotencyKey = idempotencyKey,
            PayPalRefundId = refund.Id,
            Status = refund.Status?.ToString() ?? "PENDING",
            Amount = ParseMoney(refund.Amount) ?? toRefund,
        };
        _db.OrderRefunds.Add(row);
        p.State = captured - (refunded + row.Amount) <= 0 ? PaymentState.Refunded : PaymentState.PartiallyRefunded;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} refunded {Amount} refund={RefundId}", orderId, row.Amount, row.PayPalRefundId);
        return new RefundResult(orderId, row.PayPalRefundId, row.Status, row.Amount, false, await PaymentViewAsync(p, ct));
    }

    private async Task<Refund?> FindRefundAsync(OrderPayment p, string customId, CancellationToken ct)
    {
        if (p.PayPalOrderId is null) return null;
        var o = await _paypal.GetOrderAsync(p.PayPalOrderId, ct);
        return o.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? []).FirstOrDefault(r => r.CustomId == customId && r.Id is not null);
    }

    private async Task<decimal> RefundedTotalAsync(int orderId, CancellationToken ct)
    {
        var rows = await _db.OrderRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);
        return rows.Where(IsEffective).Sum(r => r.Amount);
    }

    private static bool IsEffective(OrderRefund r) =>
        !r.Status.Equals("FAILED", StringComparison.OrdinalIgnoreCase) && !r.Status.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase);

    // =========================================================================================
    // Saved cards
    // =========================================================================================

    public async Task<SavedCardView> SaveCardAsync(string buyerId, CardInput? card, string? idempotencyKey, CancellationToken ct)
    {
        if (card is null || !card.HasAny) throw Bad("Card details are required.");
        var (number, expiry) = card.Normalize();

        // The request id is derived (keyed) from the shopper and the card, so it reveals nothing about the number
        // and a double-click within PayPal's window is answered with the same token.
        var requestId = "eshop-pm-" + KeyedDigest($"{buyerId}|{idempotencyKey}|{(string.IsNullOrWhiteSpace(idempotencyKey) ? number + expiry : "")}")[..40];
        using var _ = await _locks.AcquireAsync($"buyer-cards:{buyerId}", ct);

        var token = await _paypal.CreatePaymentTokenAsync(new PaymentTokenRequestCard
        {
            Name = card.Name,
            Number = number,
            Expiry = expiry,
            SecurityCode = card.SecurityCode,
        }, CustomerRef(buyerId), requestId, ct);

        if (token.Id is null) throw new PaymentException(HttpStatusCode.BadGateway, "PayPal returned no payment token.");
        var tokenCard = token.PaymentSource?.Card;
        if (tokenCard?.VerificationStatus == CardVerificationStatus.Failed)
        {
            await DeleteQuietly(token.Id, ct);
            throw new PaymentException(HttpStatusCode.UnprocessableEntity, "PayPal could not verify the card.");
        }

        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.VaultId == token.Id && m.BuyerId == buyerId, ct);
        if (row is null)
        {
            row = new SavedPaymentMethod
            {
                BuyerId = buyerId,
                VaultId = token.Id,
                Brand = tokenCard?.Brand?.ToString(),
                LastDigits = tokenCard?.LastDigits ?? number[^4..],
                Expiry = tokenCard?.Expiry ?? expiry,
                CardholderName = tokenCard?.Name ?? card.Name,
            };
            _db.SavedPaymentMethods.Add(row);
            await _db.SaveChangesAsync(ct);
        }
        return ToView(row);
    }

    public async Task<IReadOnlyList<SavedCardView>> ListCardsAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(m => m.BuyerId == buyerId).OrderBy(m => m.CreatedAt).ToListAsync(ct)).Select(ToView).ToList();

    public async Task DeleteCardAsync(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        if (!Guid.TryParse(paymentMethodId, out var id)) throw new PaymentException(HttpStatusCode.NotFound, "Saved card not found.");
        using var _ = await _locks.AcquireAsync($"buyer-cards:{buyerId}", ct);
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == id && m.BuyerId == buyerId, ct)
            ?? throw new PaymentException(HttpStatusCode.NotFound, "Saved card not found.");
        try { await _paypal.DeletePaymentTokenAsync(row.VaultId, ct); }
        catch (PayPalException ex) when (ex.ProviderStatus == 404) { /* already gone at PayPal: the goal is met */ }
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    private async Task DeleteQuietly(string vaultId, CancellationToken ct)
    {
        try { await _paypal.DeletePaymentTokenAsync(vaultId, ct); } catch (PayPalException) { }
    }

    // =========================================================================================
    // helpers
    // =========================================================================================

    private OrderPayment NewPayment(Order o) => new()
    {
        OrderId = o.Id,
        BuyerId = o.BuyerId,
        CurrencyCode = _settings.Currency,
        Amount = decimal.Round(o.Total(), 2),
    };

    private async Task<(Order Order, OrderPayment Payment)> LoadAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Not yours and not existing look the same to the caller.
        if (order is null || (buyerId is not null && order.BuyerId != buyerId)) throw new PaymentException(HttpStatusCode.NotFound, $"Order {orderId} not found.");
        var p = await EnsurePaymentAsync(order, ct);
        return (order, p);
    }

    private async Task<OrderPayment> EnsurePaymentAsync(Order order, CancellationToken ct)
    {
        var p = await _db.OrderPayments.FirstOrDefaultAsync(x => x.OrderId == order.Id, ct);
        if (p is not null) return p;
        p = NewPayment(order);
        _db.OrderPayments.Add(p);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            _db.Entry(p).State = EntityState.Detached;
            p = await _db.OrderPayments.FirstAsync(x => x.OrderId == order.Id, ct);
        }
        return p;
    }

    private async Task<OrderPayment> ReloadPaymentAsync(Order order, CancellationToken ct)
    {
        var p = await EnsurePaymentAsync(order, ct);
        await _db.Entry(p).ReloadAsync(ct);
        return p;
    }

    private async Task<OrderView> ViewAsync(Order order, OrderPayment p, CancellationToken ct) =>
        ToView(order, p, await _db.OrderRefunds.Where(r => r.OrderId == order.Id).ToListAsync(ct));

    private async Task<PaymentView> PaymentViewAsync(OrderPayment p, CancellationToken ct) =>
        ToPaymentView(p, await _db.OrderRefunds.Where(r => r.OrderId == p.OrderId).ToListAsync(ct));

    private static OrderView ToView(Order o, OrderPayment p, IReadOnlyList<OrderRefund> refunds) =>
        new(o.Id, o.OrderDate, p.CurrencyCode, p.Amount, p.State,
            o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            ToPaymentView(p, refunds));

    private static PaymentView ToPaymentView(OrderPayment p, IReadOnlyList<OrderRefund> refunds)
    {
        var effective = refunds.Where(IsEffective).Sum(r => r.Amount);
        var refundable = p.CapturedAmount is { } c && (p.State is PaymentState.Fulfilled or PaymentState.PartiallyRefunded) ? Math.Max(0, c - effective) : 0;
        return new PaymentView(p.State, p.Amount, p.CurrencyCode, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
            p.CardBrand, p.CardLastDigits, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, effective, refundable,
            refunds.Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt)).ToList());
    }

    private static SavedCardView ToView(SavedPaymentMethod m) => new(m.Id.ToString(), m.Brand, m.LastDigits, m.Expiry, m.CardholderName, m.CreatedAt);

    private async Task TryVoidQuietly(string authorizationId, int orderId, CancellationToken ct)
    {
        try { await _paypal.VoidAsync(authorizationId, $"eshop-void-{orderId}-{authorizationId}", ct); }
        catch (PayPalException ex) { _logger.LogError(ex, "Could not release mismatched hold {AuthorizationId} for order {OrderId}", authorizationId, orderId); }
    }

    private static bool AmountMatches(Money? m, decimal expected, string currency) =>
        m is not null && m.CurrencyCode == currency && ParseMoney(m) == decimal.Round(expected, 2);

    public static string CustomRef(int orderId) => $"ESHOP-{orderId}";

    private string CustomerRef(string buyerId) => "eshop" + KeyedDigest("customer|" + buyerId)[..30];

    private string KeyedDigest(string value)
    {
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(_settings.ClientSecret));
        return Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private static decimal? ParseMoney(Money? m) =>
        m is not null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? Parse(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static PaymentException Bad(string m) => new(HttpStatusCode.BadRequest, m);
    private static PaymentException Conflict(string m, Exception? inner = null) => new(HttpStatusCode.Conflict, m, inner);
}
