using System;
using System.Collections.Generic;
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
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthAge = TimeSpan.FromDays(29);
    private const int MaxReconciliationPages = 200;
    private const int MaxReconciliationWindows = 24;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _pp;
    private readonly KeyedLock _locks;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalGateway pp, KeyedLock locks, ILogger<PaymentService> log)
    {
        _db = db; _pp = pp; _locks = locks; _log = log;
    }

    // Writes run on the call budget alone so a hung-up caller never cuts a write PayPal may be carrying out.
    private static CancellationTokenSource WriteBudget() => new(PayPalGateway.CallBudget);

    private static string Hash(string s, int len) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant()[..len];

    // ======================================================================================================
    // Orders
    // ======================================================================================================

    public async Task<OrderDto> CreateOrderAsync(string owner, IReadOnlyList<OrderLineRequest>? lines, AddressDto? address, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0) throw PaymentException.Invalid("items must contain at least one line.");
        if (lines.Any(l => l.Quantity is < 1 or > 1000)) throw PaymentException.Invalid("quantity must be between 1 and 1000.");
        var wanted = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0) throw PaymentException.Invalid($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = catalog.OrderBy(c => c.Id).Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name.Length > 50 ? c.Name[..50] : c.Name, string.IsNullOrEmpty(c.PictureUri) ? "placeholder.png" : c.PictureUri),
            c.Price, wanted[c.Id])).ToList();
        var ship = new Address(address?.Street ?? "Unspecified", address?.City ?? "Unspecified", address?.State ?? "",
            address?.Country ?? "Unspecified", address?.ZipCode ?? "00000");
        var order = new Order(owner, ship, items);
        var total = order.Total();
        if (total <= 0) throw PaymentException.Invalid("The order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _db.Payments.Add(new Payment { OrderId = order.Id, OwnerId = owner, Amount = total, Currency = _pp.Currency, Status = PaymentStatus.AwaitingPayment });
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} placed, total {Total} {Currency}", order.Id, total, _pp.Currency);
        return await LoadOrderDtoAsync(order.Id, ct);
    }

    public async Task<IReadOnlyList<OrderDto>> MyOrdersAsync(string owner, CancellationToken ct)
    {
        var ids = await _db.Orders.AsNoTracking().Where(o => o.BuyerId == owner).OrderByDescending(o => o.Id).Select(o => o.Id).ToListAsync(ct);
        var result = new List<OrderDto>();
        foreach (var id in ids) result.Add(await LoadOrderDtoAsync(id, ct));
        return result;
    }

    private async Task<OrderDto> LoadOrderDtoAsync(int orderId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var o = await _db.Orders.Include(x => x.OrderItems).AsNoTracking().FirstAsync(x => x.Id == orderId, ct);
        var p = await _db.Payments.Include(x => x.Refunds).AsNoTracking().FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
        return new OrderDto(o.Id, o.OrderDate, o.Total(), p?.Currency ?? _pp.Currency,
            o.OrderItems.Select(i => new OrderLineDto(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            p is null ? null : ToDto(p));
    }

    private static PaymentDto ToDto(Payment p) => new(p.Status.ToString(), p.Amount, p.Currency, p.CardBrand, p.CardLast4, p.PayPalOrderId,
        p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
        p.RefundedAmount, p.Refunds.OrderBy(r => r.Id).Select(ToDto).ToList());
    private static RefundDto ToDto(PaymentRefund r) => new(r.PayPalRefundId ?? $"re_{r.Id}", r.PayPalRefundId, r.IdempotencyKey, r.Amount, r.Status, r.CreatedAt);

    /// <summary>owner == null means an operator acting on any order.</summary>
    private async Task<Payment> LoadPaymentAsync(int orderId, string? owner, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var p = await _db.Payments.Include(x => x.Refunds).FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
        if (p is null || (owner is not null && !string.Equals(p.OwnerId, owner, StringComparison.Ordinal)))
            throw PaymentException.NotFound("The order");
        return p;
    }

    // ======================================================================================================
    // Pay (authorize)
    // ======================================================================================================

    public async Task<OrderDto> PayAsync(string owner, int orderId, CardDetails? card, string? paymentMethodId, CancellationToken ct)
    {
        if ((card is null) == string.IsNullOrWhiteSpace(paymentMethodId))
            throw PaymentException.Invalid("Provide either card details or paymentMethodId.");
        var cardInput = card?.Validate();

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var pay = await LoadPaymentAsync(orderId, owner, ct);
        switch (pay.Status)
        {
            case PaymentStatus.Authorized:
            case PaymentStatus.Captured:
            case PaymentStatus.PartiallyRefunded:
            case PaymentStatus.Refunded:
                return await LoadOrderDtoAsync(orderId, ct);   // a repeat is the same intent: already paid
            case PaymentStatus.Voided:
                throw PaymentException.Conflict("ORDER_CANCELLED", "The order was cancelled and can no longer be paid.");
        }

        string? vaultId = null;
        if (cardInput is null)
        {
            var pm = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PaymentMethodId == paymentMethodId && s.OwnerId == owner && !s.Deleted, ct)
                     ?? throw PaymentException.NotFound("The saved card");
            vaultId = pm.PayPalTokenId;
            pay.CardBrand = pm.Brand; pay.CardLast4 = pm.Last4;
        }

        var order = await _db.Orders.Include(o => o.OrderItems).AsNoTracking().FirstAsync(o => o.Id == orderId, ct);
        var total = order.Total();
        pay.Amount = total; pay.Currency = _pp.Currency;
        if (pay.Status == PaymentStatus.AuthorizationExpired) { pay.Status = PaymentStatus.AwaitingPayment; pay.Attempt++; pay.PayPalOrderId = null; }

        using var cts = WriteBudget();
        var attempt = pay.Attempt;
        try
        {
            if (pay.PayPalOrderId is null)
            {
                pay.PayPalOrderId = await _pp.CreateOrderAsync($"eshop-{orderId}", total, $"order:{orderId}:attempt:{attempt}", cts.Token);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            AuthorizeResult r;
            try
            {
                r = await _pp.AuthorizeOrderAsync(pay.PayPalOrderId, cardInput, vaultId, $"authorize:{orderId}:attempt:{attempt}", cts.Token);
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown)
            {
                // The write may have landed. PayPal's own record answers: an authorization on the order is the success.
                var found = await _pp.GetOrderAsync(pay.PayPalOrderId, cts.Token);
                if (found.AuthorizationId is null) throw;
                r = found;
            }
            await ApplyAuthorizationAsync(pay, r, total, cardInput, cts.Token);
        }
        catch (PaymentException ex) when (ex.StatusCode == 422 && pay.Status == PaymentStatus.AwaitingPayment)
        {
            // A declined attempt must not be replayed by PayPal for hours: the next try gets a fresh request id.
            pay.Attempt++; pay.PayPalOrderId = null;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        return await LoadOrderDtoAsync(orderId, ct);
    }

    private async Task ApplyAuthorizationAsync(Payment pay, AuthorizeResult r, decimal total, CardInput? card, CancellationToken ct)
    {
        if (r.PayerActionRequired)
            throw new PaymentException(422, "PAYER_ACTION_REQUIRED", "PayPal requires the shopper to approve this payment in a browser; that flow is not supported.");
        if (r.AuthorizationId is null || r.AuthorizationStatus is null or "DENIED")
            throw new PaymentException(422, "AUTHORIZATION_DENIED", $"PayPal did not authorize the payment (status {r.AuthorizationStatus ?? r.OrderStatus}).");
        if (r.HeldAmount != total || !string.Equals(r.HeldCurrency, pay.Currency, StringComparison.OrdinalIgnoreCase))
        {
            _log.LogError("Held amount {Held} {HeldCurrency} differs from order total {Total}; voiding {Auth}", r.HeldAmount, r.HeldCurrency, total, r.AuthorizationId);
            await _pp.VoidAsync(r.AuthorizationId, $"void:{pay.OrderId}:mismatch", ct);
            throw new PaymentException(422, "AMOUNT_MISMATCH", "The authorized amount did not match the order total; the hold was released.");
        }
        pay.Status = PaymentStatus.Authorized;
        pay.AuthorizationId = r.AuthorizationId;
        pay.AuthorizationStatus = r.AuthorizationStatus;
        pay.AuthorizedAt = r.CreatedAt ?? DateTimeOffset.UtcNow;
        pay.AuthorizationExpiresAt = r.ExpiresAt;
        pay.PayPalOrderId ??= r.PayPalOrderId;
        if (card is not null) { pay.CardBrand = r.Brand; pay.CardLast4 = r.Last4 ?? card.Number[^4..]; }
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrder} authorization={Auth}", pay.OrderId, pay.PayPalOrderId, pay.AuthorizationId);
    }

    // ======================================================================================================
    // Fulfil (capture)
    // ======================================================================================================

    private const string ExpiredMessage =
        "The payment authorization has expired and can no longer be renewed (PayPal allows renewal only up to 29 days after the original hold). " +
        "The order stays unfulfilled: ask the shopper to pay again with POST /api/orders/{orderId}/pay, or cancel the order.";

    public async Task<OrderDto> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var pay = await LoadPaymentAsync(orderId, null, ct);
        switch (pay.Status)
        {
            case PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                return await LoadOrderDtoAsync(orderId, ct);   // repeat of a fulfilment: done
            case PaymentStatus.Authorized: break;
            case PaymentStatus.AuthorizationExpired:
                throw PaymentException.Conflict("AUTHORIZATION_EXPIRED", ExpiredMessage);
            case PaymentStatus.Voided:
                throw PaymentException.Conflict("ORDER_CANCELLED", "The order was cancelled and cannot be fulfilled.");
            default:
                throw PaymentException.Conflict("NOT_PAID", "The order has not been paid yet; there is nothing to capture.");
        }

        using var cts = WriteBudget();
        await EnsureFreshAuthorizationAsync(pay, cts.Token);

        CaptureInfo cap;
        try { cap = await CaptureWithRecoveryAsync(pay, cts.Token); }
        catch (PaymentException ex) when (IsExpiry(ex))
        {
            await RenewAsync(pay, cts.Token);
            cap = await CaptureWithRecoveryAsync(pay, cts.Token);
        }
        if (cap.Fee is null || cap.Net is null)
            cap = await _pp.GetCaptureAsync(cap.Id, cts.Token);   // PayPal's record carries the fee/net split

        pay.Status = PaymentStatus.Captured;
        pay.CaptureId = cap.Id; pay.CaptureStatus = cap.Status; pay.CapturedAmount = cap.Amount ?? pay.Amount;
        pay.PayPalFee = cap.Fee; pay.NetAmount = cap.Net; pay.CapturedAt = DateTimeOffset.UtcNow;
        pay.AuthorizationStatus = "CAPTURED";
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} captured: capture={Capture} amount={Amount} fee={Fee} net={Net}", orderId, cap.Id, cap.Amount, cap.Fee, cap.Net);
        return await LoadOrderDtoAsync(orderId, ct);
    }

    private static bool IsExpiry(PaymentException ex) =>
        ex.Code.Contains("EXPIRE", StringComparison.OrdinalIgnoreCase) || ex.Code.Contains("REAUTHOR", StringComparison.OrdinalIgnoreCase);

    private async Task<CaptureInfo> CaptureWithRecoveryAsync(Payment pay, CancellationToken ct)
    {
        var key = $"capture:{pay.OrderId}";
        try { return await _pp.CaptureAsync(pay.AuthorizationId!, pay.Amount, key, ct); }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            // Same request id: PayPal replays the capture it already made instead of making a second one.
            return await _pp.CaptureAsync(pay.AuthorizationId!, pay.Amount, key, ct);
        }
    }

    private async Task EnsureFreshAuthorizationAsync(Payment pay, CancellationToken ct)
    {
        var info = await _pp.GetAuthorizationAsync(pay.AuthorizationId!, ct);
        if (info.Status is "VOIDED" or "DENIED")
        {
            pay.Status = PaymentStatus.AuthorizationExpired; pay.AuthorizationStatus = info.Status;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw PaymentException.Conflict("AUTHORIZATION_EXPIRED", $"The hold is no longer valid at PayPal (status {info.Status}). " + ExpiredMessage);
        }
        if (info.Status is "CAPTURED" or "PARTIALLY_CAPTURED") return;   // a capture already happened; the capture call replays it
        var now = DateTimeOffset.UtcNow;
        var created = pay.AuthorizedAt ?? info.CreatedAt ?? now;
        if (info.ExpiresAt is { } exp) pay.AuthorizationExpiresAt = exp;
        var stale = now >= created + HonorPeriod || (info.ExpiresAt is { } e && e <= now);
        if (stale) await RenewAsync(pay, ct);
    }

    private async Task RenewAsync(Payment pay, CancellationToken ct)
    {
        var created = pay.AuthorizedAt ?? DateTimeOffset.UtcNow;
        if (DateTimeOffset.UtcNow >= created + MaxReauthAge) { await MarkExpiredAsync(pay); throw PaymentException.Conflict("AUTHORIZATION_EXPIRED", ExpiredMessage); }
        try
        {
            var key = $"reauth:{pay.AuthorizationId}:{pay.AuthorizationExpiresAt?.UtcTicks ?? 0}";
            var re = await _pp.ReauthorizeAsync(pay.AuthorizationId!, pay.Amount, key, ct);
            pay.AuthorizationId = re.Id;
            pay.AuthorizationStatus = re.Status;
            pay.AuthorizationExpiresAt = re.ExpiresAt ?? pay.AuthorizationExpiresAt;
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogWarning("Order {OrderId}: authorization {Auth} reauthorized, new expiry {Expiry}", pay.OrderId, re.Id, re.ExpiresAt);
        }
        catch (PaymentException ex) when (ex.StatusCode is 409 or 422)
        {
            await MarkExpiredAsync(pay);
            throw PaymentException.Conflict("AUTHORIZATION_EXPIRED", $"PayPal refused to renew the authorization ({ex.Code}). " + ExpiredMessage);
        }
    }

    private async Task MarkExpiredAsync(Payment pay)
    {
        pay.Status = PaymentStatus.AuthorizationExpired;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ======================================================================================================
    // Cancel (void)
    // ======================================================================================================

    public async Task<OrderDto> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var pay = await LoadPaymentAsync(orderId, null, ct);
        switch (pay.Status)
        {
            case PaymentStatus.Voided: return await LoadOrderDtoAsync(orderId, ct);
            case PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                throw PaymentException.Conflict("ALREADY_FULFILLED", "The order was already fulfilled; use the refunds endpoint instead of cancelling.");
            case PaymentStatus.Authorized:
                using (var cts = WriteBudget())
                {
                    try { await _pp.VoidAsync(pay.AuthorizationId!, $"void:{orderId}", cts.Token); }
                    catch (PaymentException ex)
                    {
                        // A refused or unanswered void is settled by PayPal's record: voided already means done.
                        var info = await _pp.GetAuthorizationAsync(pay.AuthorizationId!, cts.Token);
                        if (info.Status != "VOIDED") throw;
                        _log.LogInformation("Void of {Auth} answered {Code} but PayPal reports it voided", pay.AuthorizationId, ex.Code);
                    }
                }
                pay.AuthorizationStatus = "VOIDED";
                break;
        }
        pay.Status = PaymentStatus.Voided;
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} cancelled", orderId);
        return await LoadOrderDtoAsync(orderId, ct);
    }

    // ======================================================================================================
    // Refunds
    // ======================================================================================================

    public async Task<(RefundDto Refund, OrderDto Order)> RefundAsync(string owner, int orderId, string? key, decimal? amount, CancellationToken ct)
    {
        key = key?.Trim();
        if (string.IsNullOrEmpty(key) || !Regex.IsMatch(key, @"^[A-Za-z0-9._:\-]{1,64}$"))
            throw PaymentException.Invalid("idempotencyKey is required (1-64 chars of letters, digits, . _ : -).");
        if (amount is not null && (amount <= 0 || decimal.Round(amount.Value, 2) != amount))
            throw PaymentException.Invalid("amount must be positive with at most 2 decimals.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var pay = await LoadPaymentAsync(orderId, owner, ct);

        var existing = pay.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        if (existing is not null)
        {
            if (amount is not null && amount != existing.Amount)
                throw PaymentException.Conflict("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a refund of a different amount.");
            return (ToDto(existing), await LoadOrderDtoAsync(orderId, ct));
        }
        if (pay.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded))
            throw PaymentException.Conflict("NOT_REFUNDABLE", pay.Status == PaymentStatus.Refunded
                ? "The captured payment is already fully refunded."
                : "Only a fulfilled (captured) order can be refunded; cancel an unfulfilled order instead.");

        var captured = pay.CapturedAmount ?? pay.Amount;
        var remaining = captured - pay.RefundedAmount;
        var refundAmount = amount ?? remaining;
        if (refundAmount <= 0 || refundAmount > remaining)
            throw new PaymentException(422, "REFUND_EXCEEDS_CAPTURE", $"Refund of {refundAmount:F2} exceeds the refundable balance of {remaining:F2} (captured {captured:F2}).");

        using var cts = WriteBudget();
        var requestId = $"refund:{orderId}:{Hash(key, 32)}";
        var customId = $"eshop-{orderId}-{Hash(key, 12)}";
        RefundInfo info;
        try { info = await _pp.RefundAsync(pay.CaptureId!, refundAmount, customId, requestId, cts.Token); }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            info = await _pp.RefundAsync(pay.CaptureId!, refundAmount, customId, requestId, cts.Token);   // same request id: replayed, not repeated
        }
        if (info.Status is "FAILED" or "CANCELLED")
            throw new PaymentException(422, "REFUND_" + info.Status, $"PayPal could not complete the refund (status {info.Status}).");

        var row = new PaymentRefund { PaymentId = pay.Id, IdempotencyKey = key, PayPalRefundId = info.Id, Status = info.Status, Amount = info.Amount ?? refundAmount };
        pay.Refunds.Add(row);
        pay.RefundedAmount += row.Amount;
        pay.Status = pay.RefundedAmount >= captured ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} refunded {Amount}: refund={Refund}", orderId, row.Amount, info.Id);
        return (ToDto(row), await LoadOrderDtoAsync(orderId, ct));
    }

    // ======================================================================================================
    // Saved cards
    // ======================================================================================================

    private static string MerchantCustomerId(string owner) => "eshop_" + Hash(owner, 24);
    private static PaymentMethodDto ToDto(SavedPaymentMethod s) => new(s.PaymentMethodId, s.Brand, s.Last4, s.Expiry,
        $"{s.Brand ?? "Card"} ending in {s.Last4}" + (s.Expiry is null ? "" : $", expires {s.Expiry}"), s.CreatedAt);

    public async Task<PaymentMethodDto> SaveCardAsync(string owner, CardDetails? card, CancellationToken ct)
    {
        if (card is null) throw PaymentException.Invalid("card is required.");
        var input = card.Validate();
        var last4 = input.Number[^4..];

        using var _ = await _locks.AcquireAsync($"pm:{owner}", ct);
        var live = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.OwnerId == owner && !s.Deleted && s.Last4 == last4 && s.Expiry == input.Expiry, ct);
        if (live is not null) return ToDto(live);   // saving the same card again is the same intent

        var generation = await _db.SavedPaymentMethods.CountAsync(s => s.OwnerId == owner && s.Deleted && s.Last4 == last4 && s.Expiry == input.Expiry, ct);
        var requestId = Hash($"pm:{owner}:{last4}:{input.Expiry}:g{generation}", 64);
        using var cts = WriteBudget();
        TokenInfo token;
        try { token = (await _pp.CreatePaymentTokenAsync(input, MerchantCustomerId(owner), requestId, cts.Token)).Token; }
        catch (PaymentException ex) when (ex.OutcomeUnknown)
        {
            token = (await _pp.CreatePaymentTokenAsync(input, MerchantCustomerId(owner), requestId, cts.Token)).Token;   // replays the same token
        }
        if (string.IsNullOrEmpty(token.Id)) throw new PaymentException(502, "PAYPAL_UNREADABLE_RESPONSE", "PayPal did not return a saved card id.", null, true);

        var row = new SavedPaymentMethod
        {
            OwnerId = owner, PayPalTokenId = token.Id, Brand = token.Brand, Last4 = token.Last4 is { Length: 4 } l ? l : last4,
            Expiry = token.Expiry ?? input.Expiry
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Saved card {PaymentMethodId} ({Brand} ending {Last4})", row.PaymentMethodId, row.Brand, row.Last4);
        return ToDto(row);
    }

    public async Task<IReadOnlyList<PaymentMethodDto>> ListCardsAsync(string owner, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.AsNoTracking().Where(s => s.OwnerId == owner && !s.Deleted).OrderBy(s => s.Id).ToListAsync(ct)).Select(ToDto).ToList();

    public async Task DeleteCardAsync(string owner, string paymentMethodId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"pm:{owner}", ct);
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PaymentMethodId == paymentMethodId && s.OwnerId == owner && !s.Deleted, ct)
                  ?? throw PaymentException.NotFound("The saved card");
        using var cts = WriteBudget();
        await _pp.DeletePaymentTokenAsync(row.PayPalTokenId, cts.Token);
        row.Deleted = true;
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Deleted saved card {PaymentMethodId}", paymentMethodId);
    }

    // ======================================================================================================
    // Reconciliation
    // ======================================================================================================

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw PaymentException.Invalid("'to' must be after 'from'.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(3));   // one deadline for the whole multi-page report

        var transactions = new List<PayPalTransaction>();
        var seen = new HashSet<string>();
        int pages = 0, windows = 0; string? refreshed = null, note = null; bool complete = true;
        var windowStart = from;
        while (windowStart < to && complete)
        {
            if (windows >= MaxReconciliationWindows) { complete = false; note = $"Range too long: only the first {MaxReconciliationWindows} 31-day windows were read."; break; }
            var windowEnd = windowStart.AddDays(31) < to ? windowStart.AddDays(31) : to;
            windows++;
            var page = 1;
            while (true)
            {
                if (pages >= MaxReconciliationPages) { complete = false; note = $"Stopped after {MaxReconciliationPages} pages; narrow the range."; break; }
                SearchPage sp;
                try { sp = await _pp.SearchTransactionsAsync(windowStart, windowEnd, page, cts.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { complete = false; note = "Deadline reached before every page was read."; break; }
                pages++;
                refreshed = sp.LastRefreshed ?? refreshed;
                foreach (var t in sp.Items) if (t.TransactionId is null || seen.Add(t.TransactionId)) transactions.Add(t);
                if (sp.Page >= sp.TotalPages || sp.Items.Count == 0) break;
                page = sp.Page + 1;
            }
            windowStart = windowEnd;
        }
        note ??= "PayPal reporting can lag live activity by up to 3 hours; recent payments may not be listed yet.";

        var payments = await _db.Payments.Include(p => p.Refunds).AsNoTracking().ToListAsync(ct);
        var byTxn = new Dictionary<string, (int Order, string Kind)>();
        foreach (var p in payments)
        {
            if (p.CaptureId is not null) byTxn[p.CaptureId] = (p.OrderId, "capture");
            foreach (var r in p.Refunds) if (r.PayPalRefundId is not null) byTxn[r.PayPalRefundId] = (p.OrderId, "refund");
        }
        var matched = new List<ReconciliationEntry>(); var paypalOnly = new List<ReconciliationEntry>();
        var matchedIds = new HashSet<string>();
        foreach (var t in transactions)
        {
            ReconciliationEntry E(int? order, string? kind, string? n) => new(t.TransactionId, t.ReferenceId, t.Status, t.Amount, t.Currency, t.InitiatedAt, order, kind, n);
            if (t.TransactionId is not null && byTxn.TryGetValue(t.TransactionId, out var hit)) { matched.Add(E(hit.Order, hit.Kind, null)); matchedIds.Add(t.TransactionId); }
            else if (t.ReferenceId is not null && byTxn.TryGetValue(t.ReferenceId, out var refHit)) { matched.Add(E(refHit.Order, refHit.Kind, "matched through PayPal reference id")); matchedIds.Add(t.ReferenceId); }
            else paypalOnly.Add(E(null, null, "PayPal has this transaction; no eShop order carries its id"));
        }
        var eshopOnly = new List<ReconciliationEntry>();
        foreach (var p in payments)
        {
            if (p.CaptureId is not null && p.CapturedAt is { } at && at >= from && at <= to && !matchedIds.Contains(p.CaptureId))
                eshopOnly.Add(new(p.CaptureId, null, p.CaptureStatus, p.CapturedAmount, p.Currency, at.ToString("o"), p.OrderId, "capture", "eShop captured this payment; PayPal's report does not list it (reporting lags up to 3 hours)"));
            foreach (var r in p.Refunds)
                if (r.PayPalRefundId is not null && r.CreatedAt >= from && r.CreatedAt <= to && !matchedIds.Contains(r.PayPalRefundId))
                    eshopOnly.Add(new(r.PayPalRefundId, null, r.Status, r.Amount, p.Currency, r.CreatedAt.ToString("o"), p.OrderId, "refund", "eShop refunded this; PayPal's report does not list it"));
        }
        return new ReconciliationReport(from, to, complete, pages, windows, note, refreshed, matched, paypalOnly, eshopOnly);
    }
}
