using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentService
{
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLocks _locks;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, KeyedLocks locks, ILogger<PaymentService> logger)
    {
        _db = db; _paypal = paypal; _locks = locks; _logger = logger;
    }

    // ------------------------------------------------------------------ orders
    public async Task<int> PlaceOrderAsync(string buyerId, PlaceOrderRequest request)
    {
        if (request.Items == null || request.Items.Count == 0) throw new PaymentFlowException(400, "At least one item is required.");
        if (request.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000)) throw new PaymentFlowException(400, "Quantities must be between 1 and 1000.");

        var ids = request.Items.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id);
        var missing = ids.Where(i => !catalog.ContainsKey(i)).ToList();
        if (missing.Count > 0) throw new PaymentFlowException(422, $"Unknown catalog item(s): {string.Join(", ", missing)}.");

        // Prices always come from the catalog, never from the caller.
        var items = request.Items.GroupBy(i => i.CatalogItemId).Select(g =>
        {
            var c = catalog[g.Key];
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "n/a" : c.PictureUri),
                c.Price, g.Sum(x => x.Quantity));
        }).ToList();

        var s = request.ShipTo;
        var address = new Address(Or(s?.Street), Or(s?.City), s?.State ?? "", Or(s?.Country), Or(s?.ZipCode));
        var order = new Order(buyerId, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync();

        _db.PaymentRecords.Add(new PaymentRecord
        {
            OrderId = order.Id, BuyerId = buyerId, Currency = _paypal.Currency, Amount = Round(order.Total())
        });
        await _db.SaveChangesAsync();
        return order.Id;

        static string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "N/A" : v.Trim();
    }

    public async Task<List<OrderView>> MyOrdersAsync(string buyerId)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.Id).ToListAsync();
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.PaymentRecords.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId))
            .ToDictionaryAsync(p => p.OrderId);
        return orders.Select(o => ToView(o, payments.GetValueOrDefault(o.Id))).ToList();
    }

    private static OrderView ToView(Order o, PaymentRecord? p) => new(o.Id, o.OrderDate, Round(o.Total()),
        o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        ToView(p, o));

    private static PaymentView ToView(PaymentRecord? p, Order o)
    {
        if (p == null) return new PaymentView(nameof(PaymentStatus.AwaitingPayment), "", Round(o.Total()), null, null, null, null, null, null, null, null, null, 0, 0, null, null, null, null, new());
        var refundable = p.CapturedAmount.HasValue ? Math.Max(0, p.CapturedAmount.Value - p.RefundedAmount) : 0;
        return new PaymentView(p.Status.ToString(), p.Currency, p.Amount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus,
            p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.RefundedAmount, refundable,
            p.PaymentMethodId, p.CardBrand, p.CardLast4, p.LastError,
            p.Refunds.Select(r => new RefundView(r.RefundId, r.Status, r.Amount, r.IdempotencyKey)).ToList());
    }

    private static decimal Round(decimal d) => Math.Round(d, 2, MidpointRounding.AwayFromZero);

    /// <summary>Loads an order and its payment record. A non-owner gets 404, never a hint that the order exists.</summary>
    private async Task<(Order Order, PaymentRecord Payment)> LoadAsync(int orderId, string? ownerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order == null || (ownerId != null && order.BuyerId != ownerId)) throw new PaymentFlowException(404, "Order not found.");
        var payment = await _db.PaymentRecords.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment == null)
        {
            payment = new PaymentRecord { OrderId = order.Id, BuyerId = order.BuyerId, Currency = _paypal.Currency, Amount = Round(order.Total()) };
            _db.PaymentRecords.Add(payment);
            await _db.SaveChangesAsync(ct);
        }
        return (order, payment);
    }

    private async Task SaveAsync(PaymentRecord p, CancellationToken ct)
    {
        p.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ pay (authorize)
    public async Task<PaymentView> PayAsync(string buyerId, int orderId, PayRequest request)
    {
        using var cts = new CancellationTokenSource(WriteBudget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, p) = await LoadAsync(orderId, buyerId, ct);

        switch (p.Status)
        {
            case PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                return ToView(p, order);   // already paid: a repeat is the same success, never a second hold
            case PaymentStatus.Cancelled:
                throw new PaymentFlowException(409, "This order was cancelled.");
        }

        var total = Round(order.Total());
        if (total <= 0) throw new PaymentFlowException(422, "Order total must be greater than zero.");

        if ((request.Card == null) == (request.PaymentMethodId == null))
            throw new PaymentFlowException(400, "Provide either card details or a saved paymentMethodId.");

        CardInput? card = null; string? vaultId = null; SavedPaymentMethod? saved = null;
        if (request.PaymentMethodId != null)
        {
            // Only the caller's own saved cards are ever usable.
            saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PublicId == request.PaymentMethodId && s.BuyerId == buyerId, ct);
            if (saved == null) throw new PaymentFlowException(404, "Saved payment method not found.");
            vaultId = saved.PayPalTokenId;
        }
        else card = ValidateCard(request.Card!);

        var requestId = $"{p.InvoiceRef}-pay-{p.Attempt}";
        AuthorizationInfo auth;
        try
        {
            auth = await WithSettle(() => _paypal.AuthorizeAsync(total, $"{p.InvoiceRef}-{p.Attempt}", requestId, card, vaultId, ct));
        }
        catch (PayPalException ex) when (ex.Failure is PayPalFailure.Rejected or PayPalFailure.ChallengeRequired)
        {
            p.Attempt++;                 // a refused attempt is over: the next try uses a new PayPal request id
            p.LastError = Trim(ex.Message);
            await SaveAsync(p, CancellationToken.None);
            throw Translate(ex);
        }
        catch (PayPalException ex) { throw Translate(ex); }

        if (auth.Amount != total)
        {
            _logger.LogError("Order {OrderId}: PayPal authorized {Held} but the order total is {Total}; releasing", order.Id, auth.Amount, total);
            try { await _paypal.VoidAsync(auth.AuthorizationId, $"{p.InvoiceRef}-void-mismatch-{p.Attempt}", ct); } catch (PayPalException) { }
            p.Attempt++;
            await SaveAsync(p, CancellationToken.None);
            throw new PaymentFlowException(502, "The amount held by PayPal did not match the order total; the hold was released.");
        }

        p.Status = PaymentStatus.Authorized;
        p.PayPalOrderId = auth.PayPalOrderId;
        p.AuthorizationId = auth.AuthorizationId;
        p.AuthorizationStatus = auth.Status;
        p.AuthorizedAt = auth.CreatedAt ?? DateTimeOffset.UtcNow;
        p.AuthorizationExpiresAt = auth.ExpiresAt;
        p.PaymentMethodId = saved?.PublicId;
        p.CardBrand = saved?.Brand ?? auth.Brand;
        p.CardLast4 = saved?.Last4 ?? auth.Last4;
        p.LastError = null;
        await SaveAsync(p, CancellationToken.None);
        _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId}", order.Id, p.PayPalOrderId, p.AuthorizationId);
        return ToView(p, order);
    }

    private static readonly Regex ExpiryRx = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);

    private static CardInput ValidateCard(CardRequestDto c)
    {
        var number = new string((c.Number ?? "").Where(char.IsDigit).ToArray());
        if (number.Length is < 12 or > 19) throw new PaymentFlowException(400, "Card number is invalid.");
        if (!ExpiryRx.IsMatch(c.Expiry ?? "")) throw new PaymentFlowException(400, "Card expiry must be formatted YYYY-MM.");
        if (string.IsNullOrWhiteSpace(c.SecurityCode) || c.SecurityCode.Length is < 3 or > 4 || !c.SecurityCode.All(char.IsDigit))
            throw new PaymentFlowException(400, "Security code is invalid.");
        if (c.BillingAddress != null && string.IsNullOrWhiteSpace(c.BillingAddress.CountryCode))
            throw new PaymentFlowException(400, "Billing address needs a countryCode.");
        return new CardInput(number, c.Expiry!, c.SecurityCode!, c.Name, c.BillingAddress);
    }

    /// <summary>
    /// An unknown outcome (timeout, dropped connection) is settled by repeating the call with the SAME
    /// PayPal request id: PayPal answers with the original result instead of acting twice.
    /// </summary>
    private static async Task<T> WithSettle<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (PayPalException ex) when (ex.Failure == PayPalFailure.Unknown)
        {
            return await call();
        }
    }

    private static string Trim(string s) => s.Length <= 480 ? s : s[..480];

    private static PaymentFlowException Translate(PayPalException ex) => ex.Failure switch
    {
        PayPalFailure.Rejected => new PaymentFlowException(422, ex.Message + (ex.Issues.Count > 0 ? $" ({string.Join(", ", ex.Issues)})" : ""), ex),
        PayPalFailure.NotFound => new PaymentFlowException(404, ex.Message, ex),
        PayPalFailure.ChallengeRequired => new PaymentFlowException(422, ex.Message, ex),
        PayPalFailure.Configuration => new PaymentFlowException(502, ex.Message, ex),
        _ => new PaymentFlowException(504, "PayPal did not give a usable answer; the outcome is unknown. Repeat the request - it is safe to repeat.", ex)
    };

    // ------------------------------------------------------------------ fulfil (capture)
    public async Task<PaymentView> FulfilAsync(int orderId)
    {
        using var cts = new CancellationTokenSource(WriteBudget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, p) = await LoadAsync(orderId, null, ct);

        switch (p.Status)
        {
            case PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                await RefreshPendingCaptureAsync(p, ct);
                return ToView(p, order);
            case PaymentStatus.AwaitingPayment:
                throw new PaymentFlowException(409, "The order has not been paid (no authorization to capture).");
            case PaymentStatus.Cancelled:
                throw new PaymentFlowException(409, "The order was cancelled.");
            case PaymentStatus.AuthorizationExpired:
                throw new PaymentFlowException(409, ExpiredMessage(order.Id));
        }

        try
        {
            await RenewIfStaleAsync(order, p, ct);
            CaptureInfo cap;
            try { cap = await CaptureCurrentAsync(order, p, ct); }
            catch (PayPalException ex) when (ex.Failure == PayPalFailure.Rejected)
            {
                // The capture was refused: maybe the authorization went stale in the meantime.
                if (!await RenewIfStaleAsync(order, p, ct, force: true)) throw;
                cap = await CaptureCurrentAsync(order, p, ct);
            }

            p.CaptureId = cap.CaptureId;
            p.CaptureStatus = cap.Status;
            p.CapturedAmount = cap.Amount;
            p.PayPalFee = cap.Fee;
            p.NetAmount = cap.Net;
            p.CapturedAt = DateTimeOffset.UtcNow;
            p.AuthorizationStatus = "CAPTURED";
            p.Status = PaymentStatus.Captured;
            p.LastError = null;
            await SaveAsync(p, CancellationToken.None);
            _logger.LogInformation("Order {OrderId} captured: capture {CaptureId} status {Status} amount {Amount} fee {Fee} net {Net}",
                order.Id, cap.CaptureId, cap.Status, cap.Amount, cap.Fee, cap.Net);
            return ToView(p, order);
        }
        catch (PayPalException ex)
        {
            p.LastError = Trim(ex.Message);
            await SaveAsync(p, CancellationToken.None);
            throw Translate(ex);
        }
    }

    private Task<CaptureInfo> CaptureCurrentAsync(Order order, PaymentRecord p, CancellationToken ct) =>
        WithSettle(() => _paypal.CaptureAsync(p.AuthorizationId!, Round(order.Total()), null,
            $"{p.InvoiceRef}-cap-{p.Attempt}-{p.Renewals}", ct));

    private static string ExpiredMessage(int orderId) =>
        $"The PayPal authorization for order {orderId} has expired and cannot be renewed. " +
        $"The money was never captured. Ask the shopper to pay again with POST /api/orders/{orderId}/pay (or cancel the order).";

    /// <summary>Renews a stale authorization. Returns true if a renewal took place.</summary>
    private async Task<bool> RenewIfStaleAsync(Order order, PaymentRecord p, CancellationToken ct, bool force = false)
    {
        var now = DateTimeOffset.UtcNow;
        var auth = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, ct);
        p.AuthorizationStatus = auth.Status;
        if (auth.ExpiresAt != null) p.AuthorizationExpiresAt = auth.ExpiresAt;

        var status = auth.Status.ToUpperInvariant();
        if (status is "VOIDED" or "DENIED")
        {
            p.Status = PaymentStatus.AuthorizationExpired;
            await SaveAsync(p, CancellationToken.None);
            throw new PaymentFlowException(409, ExpiredMessage(order.Id));
        }

        var expired = auth.ExpiresAt != null && auth.ExpiresAt <= now;
        var pastHonor = (p.AuthorizedAt ?? auth.CreatedAt ?? now) + HonorPeriod <= now;
        if (!force && !expired && !pastHonor) return false;
        if (status is "CAPTURED" or "PARTIALLY_CAPTURED") return false;   // nothing to renew: the capture call settles it

        var total = Round(order.Total());
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(p.AuthorizationId!, total, $"{p.InvoiceRef}-reauth-{p.Attempt}-{p.Renewals + 1}", ct);
            ApplyAuthorization(p, renewed);
            p.Renewals++;
            await SaveAsync(p, CancellationToken.None);
            _logger.LogInformation("Order {OrderId}: authorization renewed", order.Id);
            return true;
        }
        catch (PayPalException ex) when (ex.Failure is PayPalFailure.Rejected or PayPalFailure.NotFound)
        {
            _logger.LogWarning("Order {OrderId}: reauthorization refused ({Message})", order.Id, ex.Message);
            if (!expired && !force) return false;   // within its life: just try the capture
        }

        // Expired and not renewable. A vaulted card can be authorized afresh; a one-off card cannot (it is not stored).
        var saved = p.PaymentMethodId == null ? null
            : await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PublicId == p.PaymentMethodId && s.BuyerId == p.BuyerId, ct);
        if (saved != null)
        {
            try
            {
                p.Attempt++;
                var fresh = await _paypal.AuthorizeAsync(total, $"{p.InvoiceRef}-{p.Attempt}", $"{p.InvoiceRef}-pay-{p.Attempt}", null, saved.PayPalTokenId, ct);
                ApplyAuthorization(p, fresh);
                p.PayPalOrderId = fresh.PayPalOrderId;
                p.Renewals++;
                await SaveAsync(p, CancellationToken.None);
                _logger.LogInformation("Order {OrderId}: expired authorization replaced with a new one from the saved card", order.Id);
                return true;
            }
            catch (PayPalException ex) when (ex.Failure is PayPalFailure.Rejected or PayPalFailure.ChallengeRequired)
            {
                _logger.LogWarning("Order {OrderId}: new authorization from the saved card failed ({Message})", order.Id, ex.Message);
            }
        }

        p.Status = PaymentStatus.AuthorizationExpired;
        await SaveAsync(p, CancellationToken.None);
        throw new PaymentFlowException(409, ExpiredMessage(order.Id));
    }

    private static void ApplyAuthorization(PaymentRecord p, AuthorizationInfo a)
    {
        p.AuthorizationId = a.AuthorizationId;
        p.AuthorizationStatus = a.Status;
        p.AuthorizedAt = a.CreatedAt ?? DateTimeOffset.UtcNow;
        p.AuthorizationExpiresAt = a.ExpiresAt;
    }

    private async Task RefreshPendingCaptureAsync(PaymentRecord p, CancellationToken ct)
    {
        if (p.CaptureId == null || (p.PayPalFee != null && !string.Equals(p.CaptureStatus, "PENDING", StringComparison.OrdinalIgnoreCase))) return;
        try
        {
            var cap = await _paypal.GetCaptureAsync(p.CaptureId, ct);
            p.CaptureStatus = cap.Status; p.PayPalFee = cap.Fee ?? p.PayPalFee; p.NetAmount = cap.Net ?? p.NetAmount;
            await SaveAsync(p, CancellationToken.None);
        }
        catch (PayPalException ex) { _logger.LogWarning("Could not refresh capture {CaptureId}: {Message}", p.CaptureId, ex.Message); }
    }

    // ------------------------------------------------------------------ cancel (void)
    public async Task<PaymentView> CancelAsync(int orderId)
    {
        using var cts = new CancellationTokenSource(WriteBudget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, p) = await LoadAsync(orderId, null, ct);

        switch (p.Status)
        {
            case PaymentStatus.Cancelled: return ToView(p, order);
            case PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                throw new PaymentFlowException(409, $"The payment was already captured; use POST /api/orders/{orderId}/refunds instead.");
            case PaymentStatus.Authorized:
                try { await WithSettle(async () => { await _paypal.VoidAsync(p.AuthorizationId!, $"{p.InvoiceRef}-void-{p.Attempt}-{p.Renewals}", ct); return 0; }); }
                catch (PayPalException ex) when (ex.Failure is PayPalFailure.Rejected or PayPalFailure.NotFound)
                {
                    // Already voided / expired / captured elsewhere? Let PayPal's own state decide.
                    var auth = await SafeGetAuthAsync(p, ct);
                    var s = auth?.Status.ToUpperInvariant();
                    if (s is "CAPTURED" or "PARTIALLY_CAPTURED") throw new PaymentFlowException(409, "PayPal reports the payment was already captured.", ex);
                    if (auth == null || (s != "VOIDED" && !(auth.ExpiresAt <= DateTimeOffset.UtcNow))) throw Translate(ex);
                }
                catch (PayPalException ex) { throw Translate(ex); }
                p.AuthorizationStatus = "VOIDED";
                break;
        }
        p.Status = PaymentStatus.Cancelled;
        await SaveAsync(p, CancellationToken.None);
        _logger.LogInformation("Order {OrderId} cancelled; hold released", order.Id);
        return ToView(p, order);
    }

    private async Task<AuthorizationInfo?> SafeGetAuthAsync(PaymentRecord p, CancellationToken ct)
    {
        try { return await _paypal.GetAuthorizationAsync(p.AuthorizationId!, ct); }
        catch (PayPalException) { return null; }
    }

    // ------------------------------------------------------------------ refunds
    public async Task<(RefundView Refund, PaymentView Payment)> RefundAsync(string callerId, bool isAdmin, int orderId, RefundRequestDto request)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 100)
            throw new PaymentFlowException(400, "idempotencyKey is required (max 100 characters).");
        if (request.Amount is <= 0) throw new PaymentFlowException(400, "amount must be greater than zero.");

        using var cts = new CancellationTokenSource(WriteBudget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, p) = await LoadAsync(orderId, isAdmin ? null : callerId, ct);

        var key = request.IdempotencyKey.Trim();
        var existing = p.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        if (existing != null)
        {
            // Same key = same refund. A different amount under the same key is a client error, never a second refund.
            if (request.Amount != null && Round(request.Amount.Value) != existing.Amount)
                throw new PaymentFlowException(422, "This idempotencyKey was already used for a refund of a different amount.");
            return (new RefundView(existing.RefundId, existing.Status, existing.Amount, existing.IdempotencyKey), ToView(p, order));
        }

        if (p.CaptureId == null || p.CapturedAmount == null
            || p.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded))
            throw new PaymentFlowException(409, "Only a captured, not fully refunded payment can be refunded.");

        var remaining = p.CapturedAmount.Value - p.RefundedAmount;
        var amount = request.Amount != null ? Round(request.Amount.Value) : remaining;
        if (amount <= 0 || amount > remaining)
            throw new PaymentFlowException(422, $"Refund amount must be between 0.01 and the refundable balance of {PayPalGateway.FormatAmount(remaining)} {p.Currency}.");

        var requestId = $"{p.InvoiceRef}-ref-{Hash(key)}";
        RefundInfo info;
        try { info = await WithSettle(() => _paypal.RefundAsync(p.CaptureId, amount, requestId, requestId, ct)); }
        catch (PayPalException ex) { throw Translate(ex); }

        var record = new RefundRecord { PaymentRecordId = p.Id, IdempotencyKey = key, RefundId = info.RefundId, Amount = amount, Status = info.Status };
        p.Refunds.Add(record);
        p.RefundedAmount += amount;
        p.Status = p.RefundedAmount >= p.CapturedAmount ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        await SaveAsync(p, CancellationToken.None);
        _logger.LogInformation("Order {OrderId} refunded {Amount}: refund {RefundId}", order.Id, amount, info.RefundId);
        return (new RefundView(record.RefundId, record.Status, record.Amount, key), ToView(p, order));
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32].ToLowerInvariant();

    // ------------------------------------------------------------------ saved cards
    public async Task<PaymentMethodView> SaveCardAsync(string buyerId, CardRequestDto dto, string? clientKey)
    {
        var card = ValidateCard(dto);
        using var cts = new CancellationTokenSource(WriteBudget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"buyer:{buyerId}", ct);

        var customerId = await _db.SavedPaymentMethods.Where(s => s.BuyerId == buyerId && s.PayPalCustomerId != null)
            .Select(s => s.PayPalCustomerId).FirstOrDefaultAsync(ct);
        var merchantCustomerId = "shopper-" + Hash(buyerId);
        // Without a caller key every save is a new card; with one, repeats converge on one vault record.
        var requestKey = "eshop-pm-" + Hash(buyerId + "|" + (string.IsNullOrWhiteSpace(clientKey) ? Guid.NewGuid().ToString("N") : clientKey));

        VaultedCard vaulted;
        try { vaulted = await WithSettle(() => _paypal.SaveCardAsync(card, customerId, merchantCustomerId, requestKey, ct)); }
        catch (PayPalException ex) { throw Translate(ex); }

        var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.BuyerId == buyerId && s.PayPalTokenId == vaulted.TokenId, ct);
        var row = existing ?? new SavedPaymentMethod { BuyerId = buyerId, PayPalTokenId = vaulted.TokenId };
        row.PayPalCustomerId = vaulted.CustomerId;
        row.Brand = vaulted.Brand;
        row.Last4 = vaulted.Last4 ?? (card.Number.Length >= 4 ? card.Number[^4..] : null);
        row.Expiry = vaulted.Expiry ?? card.Expiry;
        if (existing == null) _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(CancellationToken.None);
        return ToView(row);
    }

    private static PaymentMethodView ToView(SavedPaymentMethod s) => new(s.PublicId, s.Brand, s.Last4, s.Expiry, s.CreatedAt);

    public async Task<List<PaymentMethodView>> ListCardsAsync(string buyerId) =>
        (await _db.SavedPaymentMethods.Where(s => s.BuyerId == buyerId).OrderBy(s => s.Id).ToListAsync()).Select(ToView).ToList();

    public async Task DeleteCardAsync(string buyerId, Guid paymentMethodId)
    {
        using var cts = new CancellationTokenSource(WriteBudget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"buyer:{buyerId}", ct);
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PublicId == paymentMethodId && s.BuyerId == buyerId, ct);
        if (row == null) throw new PaymentFlowException(404, "Saved payment method not found.");
        try { await _paypal.DeleteCardAsync(row.PayPalTokenId, ct); }
        catch (PayPalException ex) { throw Translate(ex); }
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ------------------------------------------------------------------ reconciliation
    private const int MaxWindowDays = 31;
    private const int PageSize = 100;
    private const int MaxPages = 500;

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken requestCt)
    {
        if (to <= from) throw new PaymentFlowException(400, "'to' must be later than 'from'.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestCt);
        cts.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = cts.Token;

        var warnings = new List<string>();
        var complete = true;
        var txns = new Dictionary<string, PayPalTransaction>();
        int windows = 0, pages = 0;

        for (var start = from; start < to; start = start.AddDays(MaxWindowDays))
        {
            var end = start.AddDays(MaxWindowDays) < to ? start.AddDays(MaxWindowDays) : to;
            windows++;
            var page = 1; var total = 1;
            while (page <= total)
            {
                if (pages >= MaxPages) { complete = false; warnings.Add($"Stopped after {MaxPages} pages; narrow the date range."); break; }
                TransactionPage result;
                try { result = await _paypal.SearchTransactionsAsync(start, end, page, PageSize, ct); }
                catch (PayPalException ex)
                {
                    complete = false;
                    warnings.Add($"PayPal search failed for {start:u}..{end:u} page {page}: {ex.Message}");
                    break;
                }
                pages++;
                total = result.TotalPages;
                foreach (var t in result.Items) txns[t.TransactionId] = t;   // windows may overlap on their edge: dedupe by id
                page++;
            }
            if (pages >= MaxPages) break;
        }
        if (to > DateTimeOffset.UtcNow.AddHours(-3))
            warnings.Add("The range includes the last 3 hours; PayPal's reporting lags up to 3 hours, so very recent transactions may not be listed yet.");

        // eShop's side: every PayPal id we hold.
        var records = await _db.PaymentRecords.Include(r => r.Refunds).AsNoTracking()
            .Where(r => r.AuthorizationId != null || r.CaptureId != null).ToListAsync(ct);
        var idToOrder = new Dictionary<string, (int OrderId, string Kind, decimal Amount, DateTimeOffset? At)>();
        foreach (var r in records)
        {
            if (r.AuthorizationId != null) idToOrder[r.AuthorizationId] = (r.OrderId, "authorization", r.Amount, r.AuthorizedAt);
            if (r.CaptureId != null) idToOrder[r.CaptureId] = (r.OrderId, "capture", r.CapturedAmount ?? r.Amount, r.CapturedAt);
            foreach (var f in r.Refunds) idToOrder[f.RefundId] = (r.OrderId, "refund", f.Amount, f.CreatedAt);
        }

        var invoiceToOrder = records.ToDictionary(r => r.InvoiceRef, r => r.OrderId);
        var matched = new List<ReconciliationEntry>(); var paypalOnly = new List<ReconciliationEntry>(); var mismatches = new List<ReconciliationEntry>();
        foreach (var t in txns.Values.OrderBy(t => t.Date))
        {
            if (idToOrder.TryGetValue(t.TransactionId, out var o))
            {
                var e = new ReconciliationEntry(t.TransactionId, t.Status, t.Amount, t.Currency, t.EventCode, t.Date, t.InvoiceId, o.OrderId, o.Kind);
                matched.Add(e);
                if (Math.Abs(Math.Abs(t.Amount) - o.Amount) > 0.001m) mismatches.Add(e);
            }
            else
            {
                int? orderId = TryOrderFromInvoice(t.InvoiceId, invoiceToOrder);
                paypalOnly.Add(new ReconciliationEntry(t.TransactionId, t.Status, t.Amount, t.Currency, t.EventCode, t.Date, t.InvoiceId, orderId, null));
            }
        }

        // eShop records dated inside the range that PayPal did not list. Authorization-only holds are reported too.
        var seen = txns.Keys.ToHashSet();
        var eshopOnly = idToOrder.Where(kv => kv.Value.At != null && kv.Value.At >= from && kv.Value.At <= to && !seen.Contains(kv.Key))
            .Select(kv => new EShopOnlyEntry(kv.Value.OrderId, kv.Value.Kind, kv.Key, kv.Value.Amount, kv.Value.At)).OrderBy(e => e.At).ToList();

        return new ReconciliationReport(from, to, matched, paypalOnly, mismatches, eshopOnly, txns.Count, windows, pages, complete, warnings);
    }

    private static int? TryOrderFromInvoice(string? invoice, Dictionary<string, int> map)
    {
        // Invoice ids sent to PayPal are "<InvoiceRef>-<attempt>".
        if (invoice == null) return null;
        var cut = invoice.LastIndexOf('-');
        return cut > 0 && map.TryGetValue(invoice[..cut], out var id) ? id : null;
    }
}
