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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PaymentService
{
    private readonly CatalogContext _db;
    private readonly PayPalGateway _pp;
    private readonly KeyedLock _locks;
    private readonly PayPalOptions _opts;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalGateway pp, KeyedLock locks, IOptions<PayPalOptions> opts, ILogger<PaymentService> log)
    {
        _db = db; _pp = pp; _locks = locks; _opts = opts.Value; _log = log;
    }

    private static bool Is(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
    private static PaymentException NotFound(string what) => new(404, $"{what} not found.");

    // ---------------------------------------------------------------------------------------- orders
    public sealed record OrderLine(int CatalogItemId, int Quantity);
    public sealed record ShipTo(string? Street, string? City, string? State, string? Country, string? ZipCode);

    public async Task<OrderView> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLine> lines, ShipTo? ship, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0) throw new PaymentException(400, "An order needs at least one item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000)) throw new PaymentException(400, "Quantities must be between 1 and 1000.");
        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLine(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = merged.Select(l => l.CatalogItemId).ToList();
        var items = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var missing = ids.Except(items.Select(i => i.Id)).ToList();
        if (missing.Count > 0) throw new PaymentException(422, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = merged.Select(l =>
        {
            var ci = items.First(i => i.Id == l.CatalogItemId);
            return new OrderItem(new CatalogItemOrdered(ci.Id, ci.Name, string.IsNullOrEmpty(ci.PictureUri) ? "n/a" : ci.PictureUri), ci.Price, l.Quantity);
        }).ToList();
        static string F(string? v) => string.IsNullOrWhiteSpace(v) ? "n/a" : v.Trim();
        var address = new Address(F(ship?.Street), F(ship?.City), F(ship?.State), F(ship?.Country), F(ship?.ZipCode));
        var order = new Order(buyerId, address, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} placed, total {Total}", order.Id, order.Total());
        return ToView(order, null);
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => ToView(o, payments.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    private async Task<Order> LoadOrderAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null || (buyerId is not null && order.BuyerId != buyerId)) throw NotFound("Order"); // 404, never 403: no existence leak
        return order;
    }

    private OrderView ToView(Order o, Payment? p) => new(o.Id, o.Status.ToString(), o.OrderDate, o.Total(), _pp.Currency,
        o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        p is null ? null : ToView(p));

    private static decimal Refunded(Payment p) => p.Refunds.Where(r => !Is(r.Status, "FAILED") && !Is(r.Status, "CANCELLED")).Sum(r => r.Amount);

    private static PaymentView ToView(Payment p)
    {
        var refunded = Refunded(p);
        return new PaymentView(p.Currency, p.Amount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, refunded,
            p.CaptureId is null ? 0m : Math.Max(0m, (p.CapturedAmount ?? 0m) - refunded), p.CardBrand, p.CardLastDigits, p.PaymentMethodId,
            p.Refunds.OrderBy(r => r.Id).Select(r => new PaymentRefundView(r.RefundId, r.Status, r.Amount, r.CreatedAt)).ToList());
    }

    private Task<Payment?> FindPaymentAsync(int orderId, CancellationToken ct) =>
        _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

    // ---------------------------------------------------------------------------------------- pay
    public sealed record PayInput(CardInput? Card, string? PaymentMethodId);

    private static bool Usable(AuthorizationInfo a) => Is(a.Status, "CREATED") || Is(a.Status, "PENDING") || Is(a.Status, "PARTIALLY_CAPTURED");

    public async Task<OrderView> PayAsync(string buyerId, int orderId, PayInput input, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, buyerId, ct);
        var payment = await FindPaymentAsync(orderId, ct);
        if (order.Status is OrderStatus.Cancelled or OrderStatus.Fulfilled)
            throw new PaymentException(409, $"Order is {order.Status}; it can no longer be paid.");
        if (order.Status == OrderStatus.Authorized && payment?.AuthorizationId is not null)
            return ToView(order, payment); // double click: the hold already exists

        string? vaultId = null; SavedPaymentMethod? method = null;
        if (!string.IsNullOrWhiteSpace(input.PaymentMethodId))
        {
            method = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.PublicId == input.PaymentMethodId && m.BuyerId == buyerId, ct)
                     ?? throw NotFound("Saved card");
            vaultId = method.VaultId;
        }
        else if (input.Card is null) throw new PaymentException(400, "Provide card details or a paymentMethodId.");

        var total = order.Total();
        if (total <= 0m) throw new PaymentException(422, "Order total must be positive.");
        if (payment is null)
        {
            payment = new Payment { OrderId = orderId, BuyerId = buyerId, Currency = _pp.Currency, Amount = total };
            _db.Payments.Add(payment);
            await _db.SaveChangesAsync(ct);
        }
        payment.PaymentMethodId = method?.PublicId;

        AuthorizationInfo? auth = null; CardInfo? card = null;
        if (payment.PayPalOrderId is not null)
        {   // an earlier attempt got as far as creating the PayPal order: ask PayPal what it holds before writing again
            var found = await _pp.GetOrderAsync(payment.PayPalOrderId, ct);
            if (found.PayerActionRequired) throw await PayerActionAsync(payment);
            auth = found.Authorizations.FirstOrDefault(Usable);
        }
        if (auth is null)
        {
            if (payment.PayPalOrderId is null)
            {
                payment.PayPalOrderId = await _pp.CreateOrderAsync(total, orderId.ToString(CultureInfo.InvariantCulture),
                    $"eshop-{orderId}-{payment.PayAttempt}-{payment.Reference[..8]}", $"pay-{payment.Reference}-{payment.PayAttempt}-create");
                await _db.SaveChangesAsync(CancellationToken.None); // persist immediately so a repeat finds it
            }
            AuthorizeOutcome outcome;
            try
            {
                outcome = await _pp.AuthorizeOrderAsync(payment.PayPalOrderId, $"pay-{payment.Reference}-{payment.PayAttempt}-authorize", input.Card, vaultId);
            }
            catch (PaymentException ex)
            {
                var landed = await TryFindAuthAsync(payment.PayPalOrderId, ct);
                if (landed is null)
                {
                    if (!ex.OutcomeUnknown && ex.ProviderStatus is >= 400 and < 500)
                    {   // a terminal refusal (declined, invalid card...): the next attempt is a new intent
                        payment.PayAttempt++; payment.PayPalOrderId = null;
                        await _db.SaveChangesAsync(CancellationToken.None);
                    }
                    throw;
                }
                outcome = new AuthorizeOutcome("APPROVED", false, landed, null);
            }
            if (outcome.PayerActionRequired) throw await PayerActionAsync(payment);
            auth = outcome.Authorization;
            card = outcome.Card;
            if (auth is null || !Usable(auth))
            {
                payment.PayAttempt++; payment.PayPalOrderId = null;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw new PaymentException(422, "The card payment was not authorized by PayPal.");
            }
        }

        if (auth.Amount != total || !Is(auth.Currency, _pp.Currency))
        {   // the hold must equal the order total to the cent
            _log.LogError("Order {OrderId}: PayPal authorized {Amt} {Cur} but total is {Total}; voiding", orderId, auth.Amount, auth.Currency, total);
            try { await _pp.VoidAsync(auth.Id!, $"void-mismatch-{payment.Reference}-{auth.Id}"); } catch (PaymentException) { }
            payment.PayAttempt++; payment.PayPalOrderId = null;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentException(502, "PayPal authorized a different amount than the order total; the hold was released.");
        }

        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status;
        payment.AuthorizationExpiresAt = auth.ExpiresAt;
        payment.CardBrand = method?.Brand ?? card?.Brand;
        payment.CardLastDigits = method?.LastDigits ?? card?.LastDigits ?? input.Card?.Last4;
        order.MarkAuthorized();
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} authorized: authorization={AuthId}", orderId, auth.Id);
        return ToView(order, payment);
    }

    private async Task<AuthorizationInfo?> TryFindAuthAsync(string paypalOrderId, CancellationToken ct)
    {
        try { return (await _pp.GetOrderAsync(paypalOrderId, ct)).Authorizations.FirstOrDefault(Usable); }
        catch (PaymentException) { return null; }
    }

    private async Task<PaymentException> PayerActionAsync(Payment p)
    {
        p.PayAttempt++; p.PayPalOrderId = null;
        await _db.SaveChangesAsync(CancellationToken.None);
        return new PaymentException(422, "PayPal requires the shopper to approve this card payment in a browser (payer action). That flow is not supported by this API.");
    }

    // ---------------------------------------------------------------------------------------- fulfil
    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, null, ct);
        var p = await FindPaymentAsync(orderId, ct);
        if (order.Status == OrderStatus.Cancelled) throw new PaymentException(409, "Order is cancelled; it cannot be fulfilled.");
        if (p?.AuthorizationId is null) throw new PaymentException(409, "Order has no authorized payment yet; the shopper must pay first.");
        if (p.CaptureId is not null && order.Status == OrderStatus.Fulfilled) return ToView(order, p); // second click

        CaptureInfo? cap = null;
        if (p.CaptureId is not null) cap = await _pp.GetCaptureAsync(p.CaptureId, ct);
        else
        {
            var auth = await _pp.GetAuthorizationAsync(p.AuthorizationId, ct);
            if (Is(auth.Status, "VOIDED") || Is(auth.Status, "DENIED"))
                throw new PaymentException(409, $"The authorization {p.AuthorizationId} is {auth.Status}; nothing can be captured. Cancel this order and ask the shopper to pay again.");
            if (Is(auth.Status, "CAPTURED") || Is(auth.Status, "PARTIALLY_CAPTURED"))
                cap = await FindCaptureAsync(p, ct);
            if (cap is null)
            {
                if (auth.ExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow) await RenewAsync(p);
                try { cap = await _pp.CaptureAsync(p.AuthorizationId, p.Amount, $"eshop-{orderId}-{p.Reference[..8]}", $"cap-{p.Reference}-{p.AuthorizationId}"); }
                catch (PaymentException ex)
                {
                    cap = await FindCaptureAsync(p, ct);
                    if (cap is null)
                    {
                        if (ex.OutcomeUnknown) throw;
                        var again = await _pp.GetAuthorizationAsync(p.AuthorizationId, ct);
                        if (again.ExpiresAt is { } e2 && e2 <= DateTimeOffset.UtcNow)
                        {
                            await RenewAsync(p);
                            cap = await _pp.CaptureAsync(p.AuthorizationId, p.Amount, $"eshop-{orderId}-{p.Reference[..8]}", $"cap-{p.Reference}-{p.AuthorizationId}");
                        }
                        else throw;
                    }
                }
            }
        }
        if (cap.Id is null || Is(cap.Status, "DECLINED") || Is(cap.Status, "FAILED"))
            throw new PaymentException(422, "PayPal declined the capture.");
        if (cap.Fee is null || cap.Net is null)
            cap = await _pp.GetCaptureAsync(cap.Id, ct);

        p.CaptureId = cap.Id;
        p.CaptureStatus = cap.Status;
        p.CapturedAmount = cap.Amount ?? p.Amount;
        p.PayPalFee = cap.Fee;
        p.NetAmount = cap.Net;
        p.CapturedAt ??= DateTimeOffset.UtcNow;
        p.AuthorizationStatus = "CAPTURED";
        order.MarkFulfilled();
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} fulfilled: capture={CaptureId} gross={Gross} fee={Fee} net={Net}", orderId, cap.Id, p.CapturedAmount, cap.Fee, cap.Net);
        return ToView(order, p);
    }

    private async Task<CaptureInfo?> FindCaptureAsync(Payment p, CancellationToken ct)
    {
        if (p.PayPalOrderId is null) return null;
        try { return (await _pp.GetOrderAsync(p.PayPalOrderId, ct)).Captures.FirstOrDefault(c => c.Id is not null); }
        catch (PaymentException) { return null; }
    }

    private async Task RenewAsync(Payment p)
    {
        try
        {
            var n = await _pp.ReauthorizeAsync(p.AuthorizationId!, p.Amount, $"reauth-{p.Reference}-{p.AuthorizationId}");
            if (n.Id is not null) p.AuthorizationId = n.Id;
            p.AuthorizationStatus = n.Status;
            p.AuthorizationExpiresAt = n.ExpiresAt ?? p.AuthorizationExpiresAt;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (PaymentException ex)
        {
            throw new PaymentException(409,
                $"The authorization {p.AuthorizationId} has expired and could not be renewed ({ex.ProviderName}/{ex.ProviderIssue}, PayPal debug id {ex.DebugId}). " +
                "Cancel this order and ask the shopper to pay again.", ex)
            { ProviderStatus = ex.ProviderStatus, ProviderName = ex.ProviderName, ProviderIssue = ex.ProviderIssue, DebugId = ex.DebugId };
        }
    }

    // ---------------------------------------------------------------------------------------- cancel
    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(orderId, null, ct);
        var p = await FindPaymentAsync(orderId, ct);
        if (order.Status == OrderStatus.Cancelled) return ToView(order, p);
        if (order.Status == OrderStatus.Fulfilled || p?.CaptureId is not null)
            throw new PaymentException(409, "Order is already fulfilled; use a refund instead of cancel.");
        if (p?.AuthorizationId is not null)
        {
            try { await _pp.VoidAsync(p.AuthorizationId, $"void-{p.Reference}-{p.AuthorizationId}"); }
            catch (PaymentException)
            {
                var a = await _pp.GetAuthorizationAsync(p.AuthorizationId, ct); // settle against PayPal's record
                if (!Is(a.Status, "VOIDED")) throw;
            }
            p.AuthorizationStatus = "VOIDED";
        }
        order.MarkCancelled();
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} cancelled; hold released", orderId);
        return ToView(order, p);
    }

    // ---------------------------------------------------------------------------------------- refund
    public sealed record RefundResult(string? RefundId, string? Status, decimal Amount, decimal RefundedTotal, decimal Refundable);

    public async Task<RefundResult> RefundAsync(string buyerId, int orderId, string? key, decimal? amount, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 200) throw new PaymentException(400, "idempotencyKey is required (max 200 chars).");
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        await LoadOrderAsync(orderId, buyerId, ct);
        var p = await FindPaymentAsync(orderId, ct);
        if (p?.CaptureId is null) throw new PaymentException(409, "Nothing has been captured for this order yet; cancel it instead of refunding.");
        var digest = Hex(SHA256.HashData(Encoding.UTF8.GetBytes($"{p.Reference}:{orderId}:{key}")))[..48];

        var existing = p.Refunds.FirstOrDefault(r => r.KeyDigest == digest);
        if (existing is not null)
        {
            if (amount is not null && Math.Round(amount.Value, 2) != existing.Amount)
                throw new PaymentException(409, "This idempotencyKey was already used for a refund of a different amount.");
            return Result(p, existing);
        }
        var remaining = (p.CapturedAmount ?? 0m) - Refunded(p);
        var value = Math.Round(amount ?? remaining, 2);
        if (value <= 0m) throw new PaymentException(422, remaining <= 0m ? "The captured payment is already fully refunded." : "Refund amount must be positive.");
        if (value > remaining) throw new PaymentException(422, $"Refund of {PayPalGateway.Fmt(value)} exceeds the refundable balance of {PayPalGateway.Fmt(remaining)}.");

        RefundInfo? done = await FindRefundAsync(p, digest, ct); // a previous attempt may have landed before we recorded it
        if (done is null)
        {
            try { done = await _pp.RefundAsync(p.CaptureId, value, digest, $"refund-{digest}"); }
            catch (PaymentException)
            {
                done = await FindRefundAsync(p, digest, ct);
                if (done is null) throw;
            }
        }
        var row = new PaymentRefund { PaymentId = p.Id, KeyDigest = digest, RefundId = done.Id, Status = done.Status, Amount = done.Amount ?? value };
        p.Refunds.Add(row);
        p.CaptureStatus = Refunded(p) >= (p.CapturedAmount ?? 0m) ? "REFUNDED" : "PARTIALLY_REFUNDED";
        await _db.SaveChangesAsync(CancellationToken.None);
        return Result(p, row);
    }

    private static RefundResult Result(Payment p, PaymentRefund r) =>
        new(r.RefundId, r.Status, r.Amount, Refunded(p), Math.Max(0m, (p.CapturedAmount ?? 0m) - Refunded(p)));

    private async Task<RefundInfo?> FindRefundAsync(Payment p, string digest, CancellationToken ct)
    {
        if (p.PayPalOrderId is null) return null;
        try { return (await _pp.GetOrderAsync(p.PayPalOrderId, ct)).Refunds.FirstOrDefault(r => r.CustomId == digest); }
        catch (PaymentException) { return null; }
    }

    // ---------------------------------------------------------------------------------------- saved cards
    public async Task<SavedCardView> SaveCardAsync(string buyerId, CardInput card, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"buyer:{buyerId}", ct);
        var cust = await _db.PayPalCustomers.FirstOrDefaultAsync(c => c.BuyerId == buyerId, ct);
        if (cust is null)
        {
            cust = new PayPalCustomer { BuyerId = buyerId };
            _db.PayPalCustomers.Add(cust);
            await _db.SaveChangesAsync(ct);
        }
        // keyed hash (never the card itself); includes the random merchant customer id so PayPal request ids never collide across deployments
        var fingerprint = Hex(HMACSHA256.HashData(Encoding.UTF8.GetBytes(_opts.ClientSecret!),
            Encoding.UTF8.GetBytes($"{buyerId}|{cust.MerchantCustomerId}|{card.Number}|{card.Expiry}")));
        var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.FingerprintDigest == fingerprint, ct);
        if (existing is not null) return ToView(existing); // saving the same card twice is one card

        var v = await _pp.CreatePaymentTokenAsync(card, cust.PayPalCustomerId, cust.MerchantCustomerId, $"vault-{fingerprint[..48]}");
        if (v.TokenId is null) throw new PaymentException(502, "PayPal did not return a saved-card token.", null, true);
        if (v.PayPalCustomerId is not null && cust.PayPalCustomerId is null) cust.PayPalCustomerId = v.PayPalCustomerId;
        var row = new SavedPaymentMethod
        {
            BuyerId = buyerId, VaultId = v.TokenId, FingerprintDigest = fingerprint,
            Brand = v.Card?.Brand, LastDigits = v.Card?.LastDigits ?? card.Last4, Expiry = v.Card?.Expiry ?? card.Expiry, NameOnCard = card.Name
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Card saved: paymentMethod={Id} vaultToken={Vault}", row.PublicId, row.VaultId);
        return ToView(row);
    }

    private static SavedCardView ToView(SavedPaymentMethod m) => new(m.PublicId, m.Brand, m.LastDigits, m.Expiry, m.NameOnCard,
        $"{m.Brand ?? "Card"} ending {m.LastDigits}, expires {m.Expiry}");

    public async Task<IReadOnlyList<SavedCardView>> ListCardsAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(m => m.BuyerId == buyerId).OrderBy(m => m.Id).ToListAsync(ct)).Select(ToView).ToList();

    public async Task DeleteCardAsync(string buyerId, string publicId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"buyer:{buyerId}", ct);
        var m = await _db.SavedPaymentMethods.FirstOrDefaultAsync(x => x.PublicId == publicId && x.BuyerId == buyerId, ct) ?? throw NotFound("Saved card");
        await _pp.DeletePaymentTokenAsync(m.VaultId, ct); // row goes only after PayPal confirms, so a dropped call can be retried
        _db.SavedPaymentMethods.Remove(m);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ---------------------------------------------------------------------------------------- reconciliation
    private const int MaxWindows = 12, MaxPages = 200;

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(400, "'to' must be after 'from'.");
        var lines = new List<TransactionLine>();
        int windows = 0, pages = 0; string? reason = null, refreshed = null;
        for (var start = from; start < to && reason is null; start = start.AddDays(31))
        {
            if (windows >= MaxWindows) { reason = $"Range truncated after {MaxWindows} 31-day windows; narrow the range."; break; }
            var end = start.AddDays(31) < to ? start.AddDays(31) : to;
            windows++;
            for (int page = 1, total = 1; page <= total; page++)
            {
                if (pages >= MaxPages) { reason = $"Stopped after {MaxPages} pages; narrow the range."; break; }
                try
                {
                    var r = await _pp.SearchTransactionsAsync(start, end, page, ct);
                    pages++; total = r.TotalPages; refreshed = r.LastRefreshed ?? refreshed;
                    lines.AddRange(r.Lines);
                }
                catch (PaymentException ex)
                {
                    reason = $"PayPal search failed on window {windows} page {page}: {ex.Message}";
                    break;
                }
            }
        }

        var fromU = from.ToUniversalTime(); var toU = to.ToUniversalTime();
        var all = await _db.Payments.Include(p => p.Refunds).ToListAsync(ct);
        var inRange = all.Where(p => p.CaptureId != null &&
            ((p.CapturedAt >= fromU && p.CapturedAt <= toU) || p.Refunds.Any(r => r.CreatedAt >= fromU && r.CreatedAt <= toU))).ToList();

        var byTx = new Dictionary<string, Payment>();   // capture / refund ids -> payment
        var byRef = new Dictionary<string, Payment>();  // authorization / paypal order ids -> payment
        foreach (var p in all)
        {
            if (p.CaptureId != null) byTx[p.CaptureId] = p;
            foreach (var r in p.Refunds) if (r.RefundId != null) byTx[r.RefundId] = p;
            if (p.AuthorizationId != null) byRef[p.AuthorizationId] = p;
            if (p.PayPalOrderId != null) byRef[p.PayPalOrderId] = p;
        }

        var outLines = new List<ReconciliationLine>();
        int matched = 0, unknown = 0;
        foreach (var l in lines)
        {
            Payment? hit = null;
            if (l.TransactionId == null || !byTx.TryGetValue(l.TransactionId, out hit))
                if (l.ReferenceId == null || !(byTx.TryGetValue(l.ReferenceId, out hit) || byRef.TryGetValue(l.ReferenceId, out hit)))
                {
                    hit = null;
                    foreach (var tag in new[] { l.InvoiceId, l.CustomField })
                    {   // our invoice ids are eshop-{orderId}[-{attempt}]-{payment reference prefix}: the reference makes the match exact
                        var parts = tag?.Split('-');
                        if (parts is { Length: >= 3 } && parts[0] == "eshop" && int.TryParse(parts[1], out var oid))
                        { hit = all.FirstOrDefault(x => x.OrderId == oid && x.Reference.StartsWith(parts[^1], StringComparison.Ordinal)); if (hit != null) break; }
                    }
                }
            if (hit != null) matched++; else unknown++;
            outLines.Add(new ReconciliationLine("PayPal", hit != null ? "Matched" : "UnknownToEShop", l.TransactionId, l.ReferenceId, l.EventCode, l.Status,
                l.Amount, l.Currency, l.Fee, l.InitiatedAt, hit?.OrderId, hit != null ? null : "PayPal has this transaction but no eShop order references it."));
        }
        var ppIds = lines.SelectMany(l => new[] { l.TransactionId, l.ReferenceId }).Where(x => x != null).ToHashSet();
        int notVisible = 0;
        foreach (var p in inRange)
        {
            if (!ppIds.Contains(p.CaptureId))
            {
                notVisible++;
                outLines.Add(new ReconciliationLine("eShop", "NotVisibleAtPayPal", p.CaptureId, p.AuthorizationId, "capture", p.CaptureStatus, p.CapturedAmount,
                    p.Currency, p.PayPalFee, p.CapturedAt?.ToString("O"), p.OrderId,
                    "eShop recorded this capture but PayPal's report does not list it (PayPal reporting can lag live activity)."));
            }
            foreach (var r in p.Refunds.Where(r => r.RefundId != null && !ppIds.Contains(r.RefundId)))
            {
                notVisible++;
                outLines.Add(new ReconciliationLine("eShop", "NotVisibleAtPayPal", r.RefundId, p.CaptureId, "refund", r.Status, r.Amount,
                    p.Currency, null, r.CreatedAt.ToString("O"), p.OrderId,
                    "eShop recorded this refund but PayPal's report does not list it (PayPal reporting can lag live activity)."));
            }
        }
        return new ReconciliationReport(from, to, reason is null, reason, windows, pages, refreshed, lines.Count, matched, unknown, notVisible, outLines);
    }
}
