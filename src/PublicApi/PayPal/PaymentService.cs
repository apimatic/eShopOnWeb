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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>
/// Order payments and saved cards. PayPal's own record is the source of truth; local rows are copies of PayPal state.
/// Every write against one order (or one shopper's saved cards) takes its turn in-process, uses a deterministic
/// PayPal request id as its key, and on an unknown outcome re-reads PayPal before answering.
/// </summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxAuthorizationAge = TimeSpan.FromDays(29);
    private const int MaxReconciliationWindows = 40;
    private const int MaxPagesPerWindow = 200;
    private static readonly TimeSpan WindowLength = TimeSpan.FromDays(30);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedLocks _locks;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;
    private readonly PayPalSettings _settings;

    public PaymentService(CatalogContext db, PayPalGateway paypal, KeyedLocks locks, IUriComposer uriComposer,
        IOptions<PayPalSettings> settings, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _locks = locks;
        _uriComposer = uriComposer;
        _settings = settings.Value;
        _logger = logger;
    }

    // ================================================================ orders

    public async Task<int> CreateOrderAsync(string user, CreateOrderBody body, CancellationToken ct)
    {
        if (body.Items is null || body.Items.Count == 0)
            throw new PaymentApiException(400, "An order needs at least one item.");
        if (body.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentApiException(400, "Item quantities must be between 1 and 1000.");
        var a = body.ShipToAddress;
        if (a is null || string.IsNullOrWhiteSpace(a.Street) || string.IsNullOrWhiteSpace(a.City) ||
            string.IsNullOrWhiteSpace(a.Country) || string.IsNullOrWhiteSpace(a.ZipCode))
            throw new PaymentApiException(400, "shipToAddress with street, city, country and zipCode is required.");

        var wanted = body.Items.GroupBy(i => i.CatalogItemId).Select(g => (Id: g.Key, Qty: g.Sum(x => x.Quantity))).ToList();
        var ids = wanted.Select(w => w.Id).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var missing = ids.Where(id => !catalog.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            throw new PaymentApiException(404, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = wanted.Select(w =>
        {
            var c = catalog[w.Id];
            var pic = string.IsNullOrWhiteSpace(c.PictureUri) ? "none" : _uriComposer.ComposePicUri(c.PictureUri);
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, pic), c.Price, w.Qty);
        }).ToList();

        var order = new Order(user, new Address(a.Street!, a.City!, a.State ?? string.Empty, a.Country!, a.ZipCode!), items);
        if (order.Total() <= 0m)
            throw new PaymentApiException(422, "The order total must be greater than zero.");
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        await EnsurePaymentAsync(order, ct);
        return order.Id;
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string user, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == user)
            .OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId))
            .ToDictionaryAsync(p => p.OrderId, ct);
        return orders.Select(o => ToView(o, payments.GetValueOrDefault(o.Id))).ToList();
    }

    // ================================================================ pay (authorize)

    public async Task<OrderView> PayAsync(string user, int orderId, PayBody body, CancellationToken ct)
    {
        if ((body.Card is null) == string.IsNullOrWhiteSpace(body.PaymentMethodId))
            throw new PaymentApiException(400, "Provide either card details or paymentMethodId (exactly one).");
        if (body.Card is not null) ValidateCard(body.Card);

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, payment) = await LoadOwnedAsync(user, orderId, ct);

        switch (payment.Status)
        {
            case PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                return ToView(order, payment); // a repeat / double click: the success already stands
            case PaymentStatus.Voided:
                throw new PaymentApiException(409, "This order was cancelled and can no longer be paid.");
        }

        string? vaultId = null;
        if (!string.IsNullOrWhiteSpace(body.PaymentMethodId))
        {
            var pm = await _db.PaymentMethods.FirstOrDefaultAsync(m => m.Id == body.PaymentMethodId && m.OwnerId == user && m.DeletedAt == null, ct)
                     ?? throw new PaymentApiException(404, "Saved card not found.");
            vaultId = pm.VaultTokenId;
            payment.PaymentMethodId = pm.Id;
        }
        else
        {
            payment.PaymentMethodId = null;
        }

        var total = order.Total();
        payment.OrderTotal = total;
        payment.Currency = _paypal.Currency;
        var tag = $"{payment.Reference}-{payment.Attempt}";

        // 1. PayPal order (keyed: a repeat inside PayPal's retention window returns the same one)
        if (payment.PayPalOrderId is null)
        {
            PayPalOrderCreated created;
            try
            {
                created = await _paypal.CreateOrderAsync(total, $"eshop-pay-{tag}", orderId.ToString(CultureInfo.InvariantCulture), ct);
            }
            catch (PayPalException ex) { throw Translate(ex); }
            if (created.PayerActionRequired) throw await FailPaymentAsync(payment, "the payment provider asked for shopper approval in a browser, which is not supported", ct);
            payment.PayPalOrderId = created.Id;
            payment.PayPalOrderStatus = created.Status;
            await SaveAsync(payment, ct);
        }

        // 2. authorize (hold, not capture)
        PayPalAuthorizeResult result;
        try
        {
            result = await _paypal.AuthorizeOrderAsync(payment.PayPalOrderId, $"eshop-auth-{tag}", body.Card, vaultId, ct);
        }
        catch (PayPalException ex) when (ex.IsAmbiguous || ex.Kind == PayPalFailureKind.Rejected)
        {
            // Settle against PayPal's own record: it may have authorized despite the dropped answer / "already authorized" refusal.
            var snap = await TryGetOrderAsync(payment.PayPalOrderId, ct);
            var auth = snap?.Authorizations.FirstOrDefault();
            if (auth is not null) result = new PayPalAuthorizeResult(snap!.Id, snap.Status, false, auth);
            else if (ex.IsAmbiguous) throw new PaymentApiException(502, "The payment provider did not answer; the outcome is unknown. Repeat the request: it is safe and will not charge twice.");
            else throw await FailPaymentAsync(payment, ex.Message, ct);
        }
        catch (PayPalException ex) { throw Translate(ex); }

        if (result.PayerActionRequired)
            throw await FailPaymentAsync(payment, "the payment provider asked for shopper approval in a browser, which is not supported", ct);
        if (result.Authorization is not { } authz || string.Equals(authz.Status, "DENIED", StringComparison.OrdinalIgnoreCase))
            throw await FailPaymentAsync(payment, "the card payment was not authorized", ct);

        if (authz.Amount is { } held && held != total)
        {
            _logger.LogError("Order {OrderId}: PayPal held {Held} but the order total is {Total}; releasing the hold", orderId, held, total);
            try { await _paypal.VoidAsync(authz.Id, $"eshop-void-{tag}", ct); } catch (PayPalException e) { _logger.LogError(e, "Releasing mismatched hold failed"); }
            throw await FailPaymentAsync(payment, "the authorized amount did not match the order total", ct);
        }

        payment.AuthorizationId = authz.Id;
        payment.AuthorizationStatus = authz.Status;
        payment.AuthorizedAmount = authz.Amount ?? total;
        payment.AuthorizedAt = authz.CreatedAt ?? DateTimeOffset.UtcNow;
        payment.AuthorizationExpiresAt = authz.ExpiresAt;
        payment.PayPalOrderStatus = result.OrderStatus;
        payment.Status = PaymentStatus.Authorized;
        payment.FailureReason = null;
        await SaveAsync(payment, ct);
        _logger.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrderId} authorization={AuthorizationId} amount={Amount}",
            orderId, payment.PayPalOrderId, payment.AuthorizationId, payment.AuthorizedAmount);
        return ToView(order, payment);
    }

    // ================================================================ fulfil (capture)

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, payment) = await LoadAnyAsync(orderId, ct);

        switch (payment.Status)
        {
            case PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                return ToView(order, payment); // already fulfilled: same success
            case PaymentStatus.Voided:
                throw new PaymentApiException(409, "This order was cancelled and cannot be fulfilled.");
            case PaymentStatus.AwaitingPayment:
                throw new PaymentApiException(409, "This order has not been paid (no authorization exists), so it cannot be fulfilled.");
        }

        var amount = payment.AuthorizedAmount ?? payment.OrderTotal;
        var authId = payment.AuthorizationId!;
        var now = DateTimeOffset.UtcNow;

        PayPalAuthorization auth;
        try { auth = await _paypal.GetAuthorizationAsync(authId, ct); }
        catch (PayPalException ex) { throw Translate(ex); }

        // A previous capture whose answer was lost: adopt it instead of capturing again.
        if (auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
        {
            var adopted = await FindExistingCaptureAsync(payment, ct);
            if (adopted is not null) return await RecordCaptureAsync(order, payment, adopted, ct);
            throw new PaymentApiException(409, $"PayPal reports authorization {authId} as {auth.Status} but no capture could be found; check it in the PayPal dashboard.");
        }
        if (auth.Status is "VOIDED" or "DENIED" or "EXPIRED")
            throw NotRenewable(payment, auth, $"the authorization is {auth.Status}");

        var created = auth.CreatedAt ?? payment.AuthorizedAt ?? now;
        var reauthorized = false;
        if (auth.ExpiresAt is { } exp && exp <= now) throw NotRenewable(payment, auth, "the authorization has expired");
        if (now - created >= HonorPeriod)
        {
            await ReauthorizeAsync(payment, amount, created, now, ct);
            authId = payment.AuthorizationId!;
            reauthorized = true;
        }

        PayPalCapture capture;
        try
        {
            capture = await _paypal.CaptureAsync(authId, amount, $"eshop-capture-{payment.Reference}", $"eshop-{payment.Reference}", ct);
        }
        catch (PayPalException ex) when (ex.IsAmbiguous)
        {
            var adopted = await FindExistingCaptureAsync(payment, ct);
            if (adopted is null) throw new PaymentApiException(502, "The payment provider did not answer; the capture outcome is unknown. Repeat the request: it is safe and will not capture twice.");
            capture = adopted;
        }
        catch (PayPalException ex) when (ex.Kind == PayPalFailureKind.Rejected)
        {
            var adopted = await FindExistingCaptureAsync(payment, ct);
            if (adopted is not null) capture = adopted;
            else if (!reauthorized)
            {
                // The authorization may have gone stale in a way the timestamps did not show: renew once, retry once.
                await ReauthorizeAsync(payment, amount, created, now, ct);
                try { capture = await _paypal.CaptureAsync(payment.AuthorizationId!, amount, $"eshop-capture-{payment.Reference}-r", $"eshop-{payment.Reference}", ct); }
                catch (PayPalException ex2) { throw Translate(ex2); }
            }
            else throw Translate(ex);
        }
        catch (PayPalException ex) { throw Translate(ex); }

        return await RecordCaptureAsync(order, payment, capture, ct);
    }

    private async Task ReauthorizeAsync(Payment payment, decimal amount, DateTimeOffset created, DateTimeOffset now, CancellationToken ct)
    {
        var oldId = payment.AuthorizationId!;
        if (now - created >= MaxAuthorizationAge)
            throw NotRenewable(payment, null, "the authorization is older than 29 days");
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(oldId, amount, $"eshop-reauth-{payment.Reference}-{oldId}", ct);
            payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizedAt = renewed.CreatedAt ?? now;
            payment.AuthorizationExpiresAt = renewed.ExpiresAt;
            await SaveAsync(payment, ct);
            _logger.LogInformation("Order {OrderId}: authorization {Old} renewed as {New}", payment.OrderId, oldId, renewed.Id);
        }
        catch (PayPalException ex) when (ex.Kind is PayPalFailureKind.Rejected or PayPalFailureKind.NotFound)
        {
            throw NotRenewable(payment, null, $"PayPal refused to renew it ({ex.Message})");
        }
        catch (PayPalException ex) when (ex.IsAmbiguous)
        {
            // Did the renewal land? PayPal's order shows the newest authorization.
            var snap = await TryGetOrderAsync(payment.PayPalOrderId!, ct);
            var newer = snap?.Authorizations.Where(a => a.Id != oldId && (a.Status is "CREATED" or "PENDING"))
                .OrderByDescending(a => a.CreatedAt).FirstOrDefault();
            if (newer is null) throw new PaymentApiException(502, "The payment provider did not answer while renewing the authorization; repeat the request.");
            payment.AuthorizationId = newer.Id;
            payment.AuthorizationStatus = newer.Status;
            payment.AuthorizedAt = newer.CreatedAt ?? now;
            payment.AuthorizationExpiresAt = newer.ExpiresAt;
            await SaveAsync(payment, ct);
        }
        catch (PayPalException ex) { throw Translate(ex); }
    }

    private static PaymentApiException NotRenewable(Payment payment, PayPalAuthorization? auth, string reason) =>
        new(409,
            $"Order {payment.OrderId} cannot be fulfilled: authorization {payment.AuthorizationId} (authorized {payment.AuthorizedAt:u}, " +
            $"expires {(auth?.ExpiresAt ?? payment.AuthorizationExpiresAt)?.ToString("u") ?? "unknown"}) can no longer be renewed: {reason}. " +
            $"No money was taken. Action: cancel the order (POST /api/orders/{payment.OrderId}/cancel) and ask the shopper to place and pay a new order.",
            "AUTHORIZATION_NOT_RENEWABLE");

    private async Task<PayPalCapture?> FindExistingCaptureAsync(Payment payment, CancellationToken ct)
    {
        if (payment.PayPalOrderId is null) return null;
        var snap = await TryGetOrderAsync(payment.PayPalOrderId, ct);
        return snap?.Captures.FirstOrDefault(c => c.Status is not ("DECLINED" or "FAILED"));
    }

    private async Task<OrderView> RecordCaptureAsync(Order order, Payment payment, PayPalCapture capture, CancellationToken ct)
    {
        var fee = capture.Fee;
        var net = capture.Net;
        if (fee is null || net is null)
        {
            try
            {
                var full = await _paypal.GetCaptureAsync(capture.Id, ct);
                fee ??= full.Fee;
                net ??= full.Net;
                capture = capture with { Status = full.Status ?? capture.Status, Amount = capture.Amount ?? full.Amount };
            }
            catch (PayPalException ex)
            {
                _logger.LogWarning(ex, "Order {OrderId}: could not read fee/net for capture {CaptureId}", payment.OrderId, capture.Id);
            }
        }
        payment.CaptureId = capture.Id;
        payment.CaptureStatus = capture.Status;
        payment.CapturedAmount = capture.Amount ?? payment.AuthorizedAmount;
        payment.PayPalFee = fee;   // exactly what PayPal reported; never computed locally
        payment.NetAmount = net;
        payment.CapturedAt ??= DateTimeOffset.UtcNow;
        payment.AuthorizationStatus = "CAPTURED";
        payment.Status = PaymentStatus.Captured;
        await SaveAsync(payment, ct);
        _logger.LogInformation("Order {OrderId} fulfilled: capture={CaptureId} amount={Amount} fee={Fee} net={Net}",
            payment.OrderId, payment.CaptureId, payment.CapturedAmount, payment.PayPalFee, payment.NetAmount);
        return ToView(order, payment);
    }

    // ================================================================ cancel (void)

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, payment) = await LoadAnyAsync(orderId, ct);

        switch (payment.Status)
        {
            case PaymentStatus.Voided:
                return ToView(order, payment);
            case PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                throw new PaymentApiException(409, "This order was already fulfilled and its money taken; use the refunds endpoint instead.");
            case PaymentStatus.AwaitingPayment:
                payment.Status = PaymentStatus.Voided; // nothing was ever held
                await SaveAsync(payment, ct);
                return ToView(order, payment);
        }

        try
        {
            await _paypal.VoidAsync(payment.AuthorizationId!, $"eshop-void-{payment.Reference}", ct);
        }
        catch (PayPalException ex)
        {
            // Settle against PayPal's record: an already-voided hold is the success.
            PayPalAuthorization? auth = null;
            try { auth = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct); } catch (PayPalException) { }
            if (auth?.Status == "VOIDED") { /* done */ }
            else if (auth?.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                throw new PaymentApiException(409, "The money has already been captured; use the refunds endpoint instead.");
            else throw Translate(ex);
        }

        payment.Status = PaymentStatus.Voided;
        payment.AuthorizationStatus = "VOIDED";
        await SaveAsync(payment, ct);
        _logger.LogInformation("Order {OrderId} cancelled: authorization {AuthorizationId} voided", orderId, payment.AuthorizationId);
        return ToView(order, payment);
    }

    // ================================================================ refunds

    public async Task<(RefundView Refund, OrderView Order)> RefundAsync(string user, int orderId, RefundBody body, CancellationToken ct)
    {
        var key = body.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 100)
            throw new PaymentApiException(400, "idempotencyKey is required (1-100 characters).");
        if (body.Amount is { } a0 && (a0 <= 0m || decimal.Round(a0, 2) != a0))
            throw new PaymentApiException(400, "amount must be positive with at most two decimals.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, payment) = await LoadOwnedAsync(user, orderId, ct);

        var existing = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        if (existing is not null)
        {
            if (body.Amount is { } requested && requested != existing.Amount)
                throw new PaymentApiException(409, "This idempotencyKey was already used for a refund of a different amount.", "IDEMPOTENCY_KEY_REUSED");
            return (ToRefundView(existing, payment.Currency), ToView(order, payment));
        }

        if (payment.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded) || payment.CaptureId is null)
            throw new PaymentApiException(409, payment.Status == PaymentStatus.Refunded
                ? "This order has already been fully refunded."
                : "Only a fulfilled (captured) order can be refunded; use cancel before fulfilment.");

        var captured = payment.CapturedAmount ?? 0m;
        var refunded = payment.Refunds.Where(CountsAsRefunded).Sum(r => r.Amount);
        var remaining = captured - refunded;
        var amount = body.Amount ?? remaining;
        if (amount <= 0m)
            throw new PaymentApiException(409, "Nothing is left to refund on this order.");
        if (amount > remaining)
            throw new PaymentApiException(422, $"Cannot refund {Fmt(amount)}: only {Fmt(remaining)} of the {Fmt(captured)} captured is still refundable.");

        var requestId = $"eshop-refund-{payment.Reference}-{Sha256Hex(key)[..32]}";
        PayPalRefundInfo refund;
        try
        {
            refund = await _paypal.RefundAsync(payment.CaptureId, amount, requestId, requestId, ct);
        }
        catch (PayPalException ex) when (ex.IsAmbiguous || ex.Kind == PayPalFailureKind.Rejected)
        {
            var snap = await TryGetOrderAsync(payment.PayPalOrderId!, ct);
            var found = snap?.Refunds.FirstOrDefault(r => r.CustomId == requestId);   // match on the key, never the first row
            if (found is null)
            {
                if (ex.IsAmbiguous) throw new PaymentApiException(502, "The payment provider did not answer; the refund outcome is unknown. Repeat the request with the same idempotencyKey: it will not refund twice.");
                throw Translate(ex);
            }
            refund = found with { Amount = found.Amount ?? amount };
        }
        catch (PayPalException ex) { throw Translate(ex); }

        var row = new PaymentRefund
        {
            PaymentId = payment.Id,
            IdempotencyKey = key,
            Amount = refund.Amount ?? amount,
            PayPalRefundId = refund.Id,
            PayPalStatus = refund.Status
        };
        payment.Refunds.Add(row);
        var total = payment.Refunds.Where(CountsAsRefunded).Sum(r => r.Amount);
        payment.Status = total >= captured ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        await SaveAsync(payment, ct);
        _logger.LogInformation("Order {OrderId} refund {RefundId} amount={Amount} status={Status}", orderId, refund.Id, row.Amount, refund.Status);
        return (ToRefundView(row, payment.Currency), ToView(order, payment));
    }

    private static string Fmt(decimal d) => d.ToString("F2", CultureInfo.InvariantCulture);

    private static bool CountsAsRefunded(PaymentRefund r) => r.PayPalStatus is not ("FAILED" or "CANCELLED");

    // ================================================================ saved cards

    public async Task<PaymentMethodView> SaveCardAsync(string user, CardInput card, CancellationToken ct)
    {
        ValidateCard(card);
        var digits = card.Number!;
        var last4 = digits[^4..];
        var expiry = card.Expiry!;

        using var _ = await _locks.AcquireAsync($"cards:{user}", ct);

        // A double click: the same card (last4 + expiry) saved a few seconds ago is the same save.
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-15);
        var recent = (await _db.PaymentMethods.Where(m => m.OwnerId == user && m.DeletedAt == null && m.Last4 == last4 && m.Expiry == expiry).ToListAsync(ct))
            .FirstOrDefault(m => m.CreatedAt >= cutoff);
        if (recent is not null) return ToView(recent);

        var customerId = CustomerIdFor(user);
        PayPalVaultedCard vaulted;
        var pmId = Guid.NewGuid().ToString("N");
        try
        {
            vaulted = await _paypal.CreateVaultedCardAsync(customerId, card, $"eshop-vault-{pmId}", ct);
        }
        catch (PayPalException ex) { throw Translate(ex); }

        var existing = await _db.PaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == user && m.VaultTokenId == vaulted.TokenId && m.DeletedAt == null, ct);
        if (existing is not null) return ToView(existing);

        var pm = new PaymentMethod
        {
            Id = pmId,
            OwnerId = user,
            VaultTokenId = vaulted.TokenId,
            Brand = vaulted.Brand,
            Last4 = vaulted.Last4 ?? last4,
            Expiry = vaulted.Expiry ?? expiry
        };
        _db.PaymentMethods.Add(pm);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Saved card {PaymentMethodId} (brand={Brand}, last4={Last4})", pm.Id, pm.Brand, pm.Last4);
        return ToView(pm);
    }

    public async Task<IReadOnlyList<PaymentMethodView>> ListCardsAsync(string user, CancellationToken ct)
    {
        var rows = await _db.PaymentMethods.AsNoTracking().Where(m => m.OwnerId == user && m.DeletedAt == null).ToListAsync(ct);
        return rows.OrderBy(m => m.CreatedAt).Select(ToView).ToList();
    }

    public async Task DeleteCardAsync(string user, string paymentMethodId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"cards:{user}", ct);
        var pm = await _db.PaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.OwnerId == user, ct)
                 ?? throw new PaymentApiException(404, "Saved card not found.");
        if (pm.DeletedAt is not null) return; // a repeat delete is the same success

        try
        {
            await _paypal.DeleteVaultedCardAsync(pm.VaultTokenId, ct);
        }
        catch (PayPalException ex)
        {
            bool gone;
            try { gone = !await _paypal.VaultedCardExistsAsync(pm.VaultTokenId, ct); }
            catch (PayPalException) { throw Translate(ex); }
            if (!gone) throw Translate(ex);
        }
        pm.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Deleted saved card {PaymentMethodId}", pm.Id);
    }

    // ================================================================ reconciliation

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentApiException(400, "'to' must be after 'from'.");
        var windows = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        for (var s = from; s < to; s += WindowLength)
            windows.Add((s, s + WindowLength < to ? s + WindowLength : to));
        if (windows.Count > MaxReconciliationWindows)
            throw new PaymentApiException(422, $"The range is too long: at most {MaxReconciliationWindows * 30} days (PayPal reports only the last 3 years).");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_settings.ReportBudget);

        var seen = new Dictionary<(string?, string?), PayPalTransaction>();
        var failed = new List<string>();
        var pagesRead = 0;
        var windowsRead = 0;
        foreach (var (start, end) in windows)
        {
            var windowOk = true;
            var page = 1;
            var totalPages = 1;
            while (page <= totalPages)
            {
                if (page > MaxPagesPerWindow) { failed.Add($"{start:u}..{end:u}: page cap {MaxPagesPerWindow} reached"); windowOk = false; break; }
                try
                {
                    var r = await _paypal.SearchTransactionsAsync(start, end, page, budget.Token);
                    pagesRead++;
                    totalPages = Math.Max(totalPages, r.TotalPages);
                    foreach (var t in r.Items) seen.TryAdd((t.TransactionId, t.EventCode), t);
                    page++;
                }
                catch (Exception ex) when ((ex is PayPalException || ex is OperationCanceledException) && !ct.IsCancellationRequested)
                {
                    failed.Add($"{start:u}..{end:u}: {(ex is PayPalException ? ex.Message : "time budget exhausted")}");
                    windowOk = false;
                    break;
                }
            }
            if (windowOk) windowsRead++;
        }

        var payments = (await _db.Payments.AsNoTracking().Include(p => p.Refunds).Where(p => p.AuthorizationId != null).ToListAsync(ct))
            .Where(p => InRange(p.AuthorizedAt, from, to) || InRange(p.CapturedAt, from, to) || p.Refunds.Any(r => InRange(r.CreatedAt, from, to)))
            .ToList();

        // eShop's side: every PayPal id we hold -> (payment, what it is)
        var local = new Dictionary<string, (Payment P, string Kind)>(StringComparer.Ordinal);
        foreach (var p in payments)
        {
            if (p.AuthorizationId is not null) local[p.AuthorizationId] = (p, "authorization");
            if (p.CaptureId is not null) local[p.CaptureId] = (p, "capture");
            foreach (var r in p.Refunds) local[r.PayPalRefundId] = (p, "refund");
            if (p.PayPalOrderId is not null) local.TryAdd(p.PayPalOrderId, (p, "order"));
        }

        var matched = new List<ReconciliationEntry>();
        var unmatchedEShop = new List<ReconciliationEntry>();
        var touched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in seen.Values.OrderBy(t => t.Date))
        {
            (Payment P, string Kind) hit = default;
            var found = (t.TransactionId is not null && local.TryGetValue(t.TransactionId, out hit)) ||
                        (t.ReferenceId is not null && local.TryGetValue(t.ReferenceId, out hit));
            if (found)
            {
                if (t.TransactionId is not null) touched.Add(t.TransactionId);
                if (t.ReferenceId is not null) touched.Add(t.ReferenceId);
                matched.Add(Entry("matched", t, hit.P.OrderId, hit.Kind));
            }
            else unmatchedEShop.Add(Entry("paypal-only", t, null, "PayPal has this transaction; no eShop order/payment references it"));
        }

        var now = DateTimeOffset.UtcNow;
        var unmatchedPayPal = new List<ReconciliationEntry>();
        void Expect(string id, Payment p, string kind, DateTimeOffset? when, decimal? amount)
        {
            if (touched.Contains(id)) return;
            var lag = when is { } w && now - w < TimeSpan.FromHours(3);
            unmatchedPayPal.Add(new ReconciliationEntry("eshop-only", id, null, null, null, amount, p.Currency, when, p.OrderId,
                $"eShop recorded a {kind} that PayPal did not report in this range" + (lag ? " (recent: PayPal reporting can lag up to 3 hours)" : "")));
        }
        foreach (var p in payments)
        {
            if (p.AuthorizationId is not null && InRange(p.AuthorizedAt, from, to)) Expect(p.AuthorizationId, p, "authorization", p.AuthorizedAt, p.AuthorizedAmount);
            if (p.CaptureId is not null && InRange(p.CapturedAt, from, to)) Expect(p.CaptureId, p, "capture", p.CapturedAt, p.CapturedAmount);
            foreach (var r in p.Refunds.Where(r => InRange(r.CreatedAt, from, to))) Expect(r.PayPalRefundId, p, "refund", r.CreatedAt, r.Amount);
        }

        var complete = failed.Count == 0;
        var note = "PayPal transaction reporting can lag live activity by up to 3 hours; a recent payment may not appear yet." +
                   (complete ? "" : " The report is INCOMPLETE: see failedWindows.");
        return new ReconciliationReport(from, to, complete, windowsRead, pagesRead, failed, note, matched, unmatchedEShop, unmatchedPayPal);
    }

    private static ReconciliationEntry Entry(string kind, PayPalTransaction t, int? orderId, string? note) =>
        new(kind, t.TransactionId, t.ReferenceId, t.EventCode, t.Status, t.Amount, t.Currency, t.Date, orderId, note);

    private static bool InRange(DateTimeOffset? d, DateTimeOffset from, DateTimeOffset to) => d is { } v && v >= from && v <= to;

    // ================================================================ helpers

    private async Task<(Order Order, Payment Payment)> LoadOwnedAsync(string user, int orderId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId && o.BuyerId == user, ct)
                    ?? throw new PaymentApiException(404, "Order not found.");
        return (order, await EnsurePaymentAsync(order, ct));
    }

    private async Task<(Order Order, Payment Payment)> LoadAnyAsync(int orderId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct)
                    ?? throw new PaymentApiException(404, "Order not found.");
        return (order, await EnsurePaymentAsync(order, ct));
    }

    private async Task<Payment> EnsurePaymentAsync(Order order, CancellationToken ct)
    {
        var payment = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == order.Id, ct);
        if (payment is not null) return payment;
        payment = new Payment { OrderId = order.Id, OwnerId = order.BuyerId, Currency = _paypal.Currency, OrderTotal = order.Total() };
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync(ct);
        return payment;
    }

    private async Task SaveAsync(Payment payment, CancellationToken ct)
    {
        payment.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private async Task<PayPalOrderSnapshot?> TryGetOrderAsync(string paypalOrderId, CancellationToken ct)
    {
        try { return await _paypal.GetOrderAsync(paypalOrderId, ct); }
        catch (PayPalException ex) { _logger.LogWarning(ex, "Could not read PayPal order {PayPalOrderId}", paypalOrderId); return null; }
    }

    /// <summary>A definitive failure: remember it, move to a fresh attempt (fresh PayPal request ids), tell the caller.</summary>
    private async Task<PaymentApiException> FailPaymentAsync(Payment payment, string reason, CancellationToken ct)
    {
        payment.FailureReason = reason.Length > 480 ? reason[..480] : reason;
        payment.Attempt++;
        payment.PayPalOrderId = null;
        payment.PayPalOrderStatus = null;
        payment.Status = PaymentStatus.AwaitingPayment;
        await SaveAsync(payment, ct);
        return new PaymentApiException(422, $"Payment was not authorized: {reason}.", "PAYMENT_NOT_AUTHORIZED");
    }

    public static PaymentApiException Translate(PayPalException ex) => ex.Kind switch
    {
        PayPalFailureKind.Rejected => new PaymentApiException(422, ex.Message, "PAYPAL_REJECTED"),
        PayPalFailureKind.NotFound => new PaymentApiException(422, ex.Message, "PAYPAL_NOT_FOUND"),
        PayPalFailureKind.Misconfigured => new PaymentApiException(502, ex.Message, "PAYPAL_CONFIGURATION"),
        PayPalFailureKind.UnknownOutcome => new PaymentApiException(502, "The payment provider did not give a usable answer; the outcome is unknown. Repeat the request: it is safe.", "PAYPAL_UNKNOWN_OUTCOME"),
        _ => new PaymentApiException(503, ex.Message, "PAYPAL_UNAVAILABLE")
    };

    private static readonly Regex ExpiryRx = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);

    private static void ValidateCard(CardInput c)
    {
        var digits = c.Number is null ? "" : new string(c.Number.Where(char.IsDigit).ToArray());
        if (digits.Length is < 13 or > 19) throw new PaymentApiException(400, "card.number must be 13-19 digits.");
        if (c.Expiry is null || !ExpiryRx.IsMatch(c.Expiry.Trim())) throw new PaymentApiException(400, "card.expiry must be YYYY-MM.");
        if (c.SecurityCode is null || !Regex.IsMatch(c.SecurityCode, @"^\d{3,4}$")) throw new PaymentApiException(400, "card.securityCode must be 3-4 digits.");
        if (string.IsNullOrWhiteSpace(c.Name)) throw new PaymentApiException(400, "card.name is required.");
        c.Number = digits;
        c.Expiry = c.Expiry.Trim();
    }

    private static string CustomerIdFor(string user) => "eshop-" + Sha256Hex(user)[..24];

    private static string Sha256Hex(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static PaymentMethodView ToView(PaymentMethod m)
    {
        var brand = string.IsNullOrWhiteSpace(m.Brand) ? "Card" : m.Brand!;
        return new PaymentMethodView(m.Id, m.Brand, m.Last4, m.Expiry, $"{brand} ending {m.Last4}, expires {m.Expiry}", m.CreatedAt);
    }

    private static RefundView ToRefundView(PaymentRefund r, string currency) =>
        new(r.PayPalRefundId, r.PayPalStatus, r.Amount, currency, r.CreatedAt);

    private OrderView ToView(Order o, Payment? p)
    {
        var refunds = p?.Refunds.Where(CountsAsRefunded).ToList() ?? new List<PaymentRefund>();
        var status = p?.Status ?? PaymentStatus.AwaitingPayment;
        var orderStatus = status switch
        {
            PaymentStatus.AwaitingPayment => "AwaitingPayment",
            PaymentStatus.Authorized => "PaidAwaitingFulfilment",
            PaymentStatus.Captured => "Fulfilled",
            PaymentStatus.PartiallyRefunded => "PartiallyRefunded",
            PaymentStatus.Refunded => "Refunded",
            _ => "Cancelled"
        };
        var view = new PaymentView(status.ToString(), p?.Currency ?? _paypal.Currency, p?.OrderTotal ?? o.Total(),
            p?.PayPalOrderId, p?.AuthorizationId, p?.AuthorizationStatus, p?.AuthorizedAmount, p?.AuthorizationExpiresAt,
            p?.CaptureId, p?.CaptureStatus, p?.CapturedAmount, p?.PayPalFee, p?.NetAmount,
            refunds.Sum(r => r.Amount), p?.PaymentMethodId, p?.FailureReason,
            (p?.Refunds ?? new List<PaymentRefund>()).Select(r => ToRefundView(r, p!.Currency)).ToList());
        return new OrderView(o.Id, o.OrderDate, o.Total(), view.Currency, orderStatus,
            o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), view);
    }
}
