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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Orders, payments and saved cards. All PayPal access goes through <see cref="IPayPalGateway"/>.</summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly PayPalOptions _options;
    private readonly IUriComposer _uriComposer;
    private readonly KeyedLocks _locks;
    private readonly IAppLogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, IPayPalGateway paypal, IOptions<PayPalOptions> options, IUriComposer uriComposer,
        KeyedLocks locks, IAppLogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _options = options.Value;
        _uriComposer = uriComposer;
        _locks = locks;
        _logger = logger;
    }

    private static string NewInvoiceId(int orderId) => $"ESHOP-{orderId}-{Guid.NewGuid().ToString("N")[..8]}";

    private static string Hash(string value, int length = 40) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..length];

    // ---- orders --------------------------------------------------------------------------------------------

    public async Task<OrderView> PlaceOrderAsync(string user, PlaceOrderInput input, CancellationToken ct)
    {
        var lines = input.Items ?? [];
        if (lines.Count == 0) throw Bad("order_empty", "An order needs at least one item.");
        if (lines.Any(l => l.Quantity is < 1 or > 1000)) throw Bad("invalid_quantity", "Quantities must be between 1 and 1000.");

        var wanted = lines.GroupBy(l => l.CatalogItemId).Select(g => (Id: g.Key, Qty: g.Sum(x => x.Quantity))).ToList();
        var ids = wanted.Select(w => w.Id).ToList();
        var items = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var missing = ids.Except(items.Select(i => i.Id)).ToList();
        if (missing.Count > 0) throw Bad("unknown_catalog_item", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = wanted.Select(w =>
        {
            var item = items.First(i => i.Id == w.Id);
            var ordered = new CatalogItemOrdered(item.Id, item.Name, _uriComposer.ComposePicUri(item.PictureUri));
            return new OrderItem(ordered, item.Price, w.Qty);
        }).ToList();

        var order = new Order(user, new Address("N/A", "N/A", "N/A", "N/A", "N/A"), orderItems);
        var total = order.Total();
        if (total <= 0 || decimal.Round(total, 2) != total) throw Bad("invalid_total", "The order total is not a positive amount in whole cents.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _db.OrderPayments.Add(new OrderPayment { OrderId = order.Id, InvoiceId = NewInvoiceId(order.Id), Currency = _options.Currency, OrderTotal = total });
        await _db.SaveChangesAsync(ct);
        return await ViewAsync(order.Id, ct);
    }

    public async Task<List<OrderView>> MyOrdersAsync(string user, CancellationToken ct)
    {
        var ids = await _db.Orders.Where(o => o.BuyerId == user).OrderByDescending(o => o.Id).Select(o => o.Id).ToListAsync(ct);
        var result = new List<OrderView>();
        foreach (var id in ids) result.Add(await ViewAsync(id, ct));
        return result;
    }

    // ---- pay (authorize) -----------------------------------------------------------------------------------

    public async Task<OrderView> PayAsync(string user, int orderId, PayInput input, CancellationToken ct)
    {
        if ((input.Card is null) == (input.PaymentMethodId is null))
            throw Bad("payment_source", "Provide either card details or paymentMethodId, not both and not neither.");
        var card = input.Card is null ? null : ValidateCard(input.Card);

        using var turn = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(user, orderId, isOperator: false, ct);
        var payment = await GetOrCreatePaymentAsync(order, ct);

        if (payment.State != PaymentState.AwaitingPayment)
        {
            if (payment.State == PaymentState.Cancelled) throw new PaymentException(409, "order_cancelled", "This order has been cancelled.");
            return await ViewAsync(orderId, ct);   // a repeat of a pay that already took: same success
        }

        string? vaultId = null;
        if (input.PaymentMethodId is { } pmId)
        {
            var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == pmId && m.OwnerId == user, ct)
                        ?? throw new PaymentException(404, "payment_method_not_found", "No such saved card.");
            vaultId = saved.PayPalTokenId;
            payment.SavedPaymentMethodId = saved.Id;
        }

        var total = order.Total();
        if (payment.PayPalOrderId is null)
        {
            var created = await _paypal.CreateOrderAsync($"co-{payment.InvoiceId}", payment.InvoiceId, total, ct);
            payment.PayPalOrderId = created.Id;
            await _db.SaveChangesAsync(ct);
        }

        AuthorizeResult result;
        try
        {
            result = await _paypal.AuthorizeOrderAsync($"au-{payment.InvoiceId}-{payment.PayAttempt}", payment.PayPalOrderId, card, vaultId, ct);
        }
        catch (PaymentException ex)
        {
            // A refusal or an unknown outcome: the hold may exist anyway. PayPal's own record settles it.
            var landed = await TryFindAuthorizationAsync(payment, ct);
            if (landed is null)
            {
                if (!ex.OutcomeUnknown) { payment.PayAttempt++; await _db.SaveChangesAsync(ct); }
                throw;
            }
            result = new AuthorizeResult("COMPLETED", landed, false);
        }

        if (result.ChallengeRequired)
        {
            payment.PayAttempt++;
            await _db.SaveChangesAsync(ct);
            throw new PaymentException(422, "payer_action_required",
                "PayPal requires the shopper to approve this card payment in a browser (3-D Secure); this API does not support that flow.");
        }
        var auth = result.Authorization;
        if (auth is null || auth.Status.Equals("DENIED", StringComparison.OrdinalIgnoreCase))
        {
            payment.PayAttempt++;
            await _db.SaveChangesAsync(ct);
            throw new PaymentException(422, "authorization_declined", "The card payment was not authorized.");
        }

        ApplyAuthorization(payment, auth, total);
        payment.State = PaymentState.Authorized;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} authorized (authorization {AuthorizationId}, {Status})", orderId, auth.Id, auth.Status);
        return await ViewAsync(orderId, ct);
    }

    private async Task<AuthorizationInfo?> TryFindAuthorizationAsync(OrderPayment payment, CancellationToken ct)
    {
        try
        {
            var found = await _paypal.FindAuthorizationForOrderAsync(payment.PayPalOrderId!, ct);
            return found is { Status: not "DENIED" and not "VOIDED" } ? found : null;
        }
        catch (PaymentException) { return null; }
    }

    private static void ApplyAuthorization(OrderPayment p, AuthorizationInfo auth, decimal fallbackAmount)
    {
        p.AuthorizationId = auth.Id;
        p.AuthorizationStatus = auth.Status;
        p.AuthorizedAmount = auth.Amount ?? fallbackAmount;
        p.AuthorizedAt = auth.CreatedAt ?? DateTimeOffset.UtcNow;
        p.AuthorizationExpiresAt = auth.ExpiresAt;
    }

    // ---- fulfil (capture) ----------------------------------------------------------------------------------

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var turn = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(null, orderId, isOperator: true, ct);
        var payment = await GetOrCreatePaymentAsync(order, ct);

        switch (payment.State)
        {
            case PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded:
                return await ViewAsync(orderId, ct);   // already fulfilled: the success for a repeat
            case PaymentState.Cancelled:
                throw new PaymentException(409, "order_cancelled", "This order was cancelled and cannot be fulfilled.");
            case PaymentState.AwaitingPayment:
                throw new PaymentException(409, "order_not_paid", "This order has no payment authorization to capture yet.");
        }

        var total = order.Total();
        var age = DateTimeOffset.UtcNow - (payment.AuthorizedAt ?? DateTimeOffset.UtcNow);
        var expired = payment.AuthorizationExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow;
        if (age >= HonorPeriod || expired)
            await RenewAuthorizationAsync(order, payment, total, ct);

        CaptureInfo capture;
        try
        {
            capture = await CaptureAsync(payment, orderId, total, ct);
        }
        catch (PaymentException ex) when (!ex.OutcomeUnknown && (ex.PayPalIssues ?? string.Empty).Contains("EXPIRED", StringComparison.OrdinalIgnoreCase))
        {
            await RenewAuthorizationAsync(order, payment, total, ct);   // stale by PayPal's clock: renew once and retry
            capture = await CaptureAsync(payment, orderId, total, ct);
        }

        payment.CaptureId = capture.Id;
        payment.CaptureStatus = capture.Status;
        payment.CapturedAmount = capture.Amount ?? total;
        payment.PayPalFee = capture.Fee;
        payment.NetAmount = capture.Net;
        payment.CapturedAt = DateTimeOffset.UtcNow;
        payment.AuthorizationStatus = "CAPTURED";
        payment.State = PaymentState.Captured;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} fulfilled (capture {CaptureId}, {Status})", orderId, capture.Id, capture.Status);
        return await ViewAsync(orderId, ct);
    }

    private async Task<CaptureInfo> CaptureAsync(OrderPayment payment, int orderId, decimal total, CancellationToken ct)
    {
        try
        {
            return await _paypal.CaptureAsync($"cp-{payment.InvoiceId}-{payment.AuthorizationId}", payment.AuthorizationId!, payment.InvoiceId, total, ct);
        }
        catch (PaymentException)
        {
            // Refused or unknown: if PayPal already holds the capture, that is the success.
            CaptureInfo? landed = null;
            try { landed = await _paypal.FindCaptureForOrderAsync(payment.PayPalOrderId!, payment.InvoiceId, ct); }
            catch (PaymentException) { /* fall through to the original error */ }
            if (landed is not null) return landed;
            throw;
        }
    }

    /// <summary>Renews a stale hold: reauthorize; failing that, authorize the saved card afresh; failing that, say so plainly.</summary>
    private async Task RenewAuthorizationAsync(Order order, OrderPayment payment, decimal total, CancellationToken ct)
    {
        var oldId = payment.AuthorizationId!;
        var next = payment.AuthorizationGeneration + 1;
        try
        {
            var current = await _paypal.GetAuthorizationAsync(oldId, ct);
            if (current is { Status: "CAPTURED" or "PARTIALLY_CAPTURED" }) return;   // nothing to renew; capture will settle it
            var renewed = await _paypal.ReauthorizeAsync($"ra-{payment.InvoiceId}-{payment.AuthorizationGeneration}", oldId, total, ct);
            if (!string.IsNullOrEmpty(renewed.Id) && renewed.Id != oldId) payment.AuthorizationId = renewed.Id;
            payment.AuthorizationGeneration = next;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizedAt = DateTimeOffset.UtcNow;
            payment.AuthorizationExpiresAt = renewed.ExpiresAt;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorization renewed by reauthorization", order.Id);
            return;
        }
        catch (PaymentException ex) when (!ex.OutcomeUnknown && ex.PayPalStatus is not (401 or 403))
        {
            _logger.LogWarning("Order {OrderId} authorization could not be reauthorized: {Issues}", order.Id, ex.PayPalIssues ?? "n/a");
        }

        // Reauthorization is refused. A saved card can be authorized afresh; a one-off card cannot (we never kept it).
        var saved = payment.SavedPaymentMethodId is { } id
            ? await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == id, ct)
            : null;
        if (saved is null)
            throw new PaymentException(409, "authorization_expired",
                "The payment authorization has expired and cannot be renewed (reauthorization was refused and the card was not saved). " +
                "Cancel this order and ask the shopper to place and pay for a new one.");

        try
        {
            var created = await _paypal.CreateOrderAsync($"co-{payment.InvoiceId}-g{next}", $"{payment.InvoiceId}-g{next}", total, ct);
            var result = await _paypal.AuthorizeOrderAsync($"au-{payment.InvoiceId}-g{next}", created.Id, null, saved.PayPalTokenId, ct);
            if (result.ChallengeRequired || result.Authorization is null || result.Authorization.Status == "DENIED")
                throw new PaymentException(409, "authorization_expired",
                    "The payment authorization has expired and the saved card could not be authorized again. Ask the shopper to pay again.");
            payment.PayPalOrderId = created.Id;
            ApplyAuthorization(payment, result.Authorization, total);
            payment.AuthorizationGeneration = next;
            await _db.SaveChangesAsync(ct);
            try { await _paypal.VoidAsync($"vd-{payment.InvoiceId}-{oldId}", oldId, ct); } catch (PaymentException) { /* best effort */ }
            _logger.LogInformation("Order {OrderId} authorization renewed with a new authorization on the saved card", order.Id);
        }
        catch (PaymentException ex) when (ex.Code != "authorization_expired")
        {
            throw new PaymentException(409, "authorization_expired",
                "The payment authorization has expired, reauthorization was refused and authorizing the saved card again failed. Ask the shopper to pay again.",
                inner: ex);
        }
    }

    // ---- cancel (void) -------------------------------------------------------------------------------------

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        using var turn = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(null, orderId, isOperator: true, ct);
        var payment = await GetOrCreatePaymentAsync(order, ct);

        switch (payment.State)
        {
            case PaymentState.Cancelled:
                return await ViewAsync(orderId, ct);
            case PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded:
                throw new PaymentException(409, "order_already_fulfilled", "The order was already fulfilled; refund it instead of cancelling.");
            case PaymentState.Authorized:
                try
                {
                    var voided = await _paypal.VoidAsync($"vd-{payment.InvoiceId}-{payment.AuthorizationId}", payment.AuthorizationId!, ct);
                    payment.AuthorizationStatus = voided.Status;
                }
                catch (PaymentException)
                {
                    var current = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
                    if (current is null || current.Status != "VOIDED") throw;   // not voided: a real failure
                    payment.AuthorizationStatus = current.Status;
                }
                break;
        }
        payment.State = PaymentState.Cancelled;
        if (payment.AuthorizationStatus is null or "CREATED" or "PENDING") payment.AuthorizationStatus = "VOIDED";
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} cancelled", orderId);
        return await ViewAsync(orderId, ct);
    }

    // ---- refunds -------------------------------------------------------------------------------------------

    public async Task<(RefundView Refund, PaymentView Payment)> RefundAsync(string user, int orderId, RefundInput input, string? headerKey, CancellationToken ct)
    {
        var key = (string.IsNullOrWhiteSpace(headerKey) ? input.IdempotencyKey : headerKey)?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 128)
            throw Bad("idempotency_key_required", "Provide an idempotency key (Idempotency-Key header or idempotencyKey field, up to 128 characters).");
        if (input.Amount is { } a && (a <= 0 || decimal.Round(a, 2) != a))
            throw Bad("invalid_amount", "Refund amount must be positive and in whole cents.");

        using var turn = await _locks.AcquireAsync($"order:{orderId}", ct);
        var order = await LoadOrderAsync(user, orderId, isOperator: false, ct);
        var payment = await GetOrCreatePaymentAsync(order, ct);

        var refunds = await _db.PaymentRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);
        var existing = refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        if (existing is not null)
        {
            if (input.Amount is { } ea && ea != existing.Amount)
                throw new PaymentException(409, "idempotency_key_reused", "This idempotency key was already used for a different refund amount.");
            return (ToView(existing), (await ViewAsync(orderId, ct)).Payment);   // the same refund, not a second one
        }

        if (payment.CaptureId is null || payment.State is not (PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded))
            throw new PaymentException(409, "order_not_fulfilled", "Only a fulfilled (captured) order can be refunded.");

        var captured = payment.CapturedAmount ?? 0m;
        var refundable = captured - refunds.Where(CountsAsRefunded).Sum(r => r.Amount);
        var amount = input.Amount ?? refundable;
        if (amount <= 0 || amount > refundable)
            throw new PaymentException(422, "refund_exceeds_captured", $"At most {refundable.ToString("0.00", CultureInfo.InvariantCulture)} {payment.Currency} can still be refunded on this order.");

        var requestKey = Hash($"rf|{payment.InvoiceId}|{key}");
        RefundInfo info;
        try
        {
            info = await _paypal.RefundAsync($"rf-{requestKey}", payment.CaptureId, amount, requestKey, ct);
        }
        catch (PaymentException)
        {
            RefundInfo? landed = null;
            try { landed = await _paypal.FindRefundByCustomIdAsync(payment.PayPalOrderId!, requestKey, ct); }
            catch (PaymentException) { /* fall through */ }
            if (landed is null) throw;
            info = landed;
        }

        var refund = new PaymentRefund { OrderId = orderId, IdempotencyKey = key, RefundId = info.Id, Status = info.Status, Amount = info.Amount ?? amount };
        _db.PaymentRefunds.Add(refund);
        refunds.Add(refund);
        var totalRefunded = refunds.Where(CountsAsRefunded).Sum(r => r.Amount);
        payment.State = totalRefunded >= captured ? PaymentState.Refunded : PaymentState.PartiallyRefunded;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} refund {RefundId} ({Status})", orderId, info.Id, info.Status);
        return (ToView(refund), (await ViewAsync(orderId, ct)).Payment);
    }

    private static bool CountsAsRefunded(PaymentRefund r) => r.Status is not ("FAILED" or "CANCELLED");
    private static RefundView ToView(PaymentRefund r) => new(r.RefundId, r.Status, r.Amount, r.IdempotencyKey);

    // ---- saved cards ---------------------------------------------------------------------------------------

    public async Task<PaymentMethodView> SaveCardAsync(string user, SaveCardInput input, string? clientKey, CancellationToken ct)
    {
        if (input.Card is null) throw Bad("card_required", "Card details are required.");
        var card = ValidateCard(input.Card);
        clientKey = string.IsNullOrWhiteSpace(clientKey) ? null : clientKey.Trim();
        if (clientKey is { Length: > 128 }) throw Bad("invalid_idempotency_key", "Idempotency key is too long.");

        using var turn = await _locks.AcquireAsync($"pm:{user}", ct);
        if (clientKey is not null)
        {
            var again = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == user && m.ClientRequestId == clientKey, ct);
            if (again is not null) return ToView(again);   // a repeat of a save that already took
        }

        var requestId = clientKey is null ? Guid.NewGuid().ToString("N") : $"pt-{Hash($"{user}|{clientKey}")}";
        var vaulted = await _paypal.VaultCardAsync(requestId, MerchantCustomerId(user), card, ct);
        var row = new SavedPaymentMethod
        {
            OwnerId = user,
            PayPalTokenId = vaulted.TokenId,
            ClientRequestId = clientKey,
            Brand = vaulted.Brand,
            LastDigits = vaulted.LastDigits,
            Expiry = vaulted.Expiry,
        };
        _db.SavedPaymentMethods.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch
        {
            try { await _paypal.DeleteVaultedCardAsync(vaulted.TokenId, CancellationToken.None); } catch (PaymentException) { }
            throw;
        }
        _logger.LogInformation("Saved card {PaymentMethodId} ({Brand} ending {Last4})", row.Id, row.Brand, row.LastDigits);
        return ToView(row);
    }

    public async Task<List<PaymentMethodView>> ListCardsAsync(string user, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(m => m.OwnerId == user).OrderBy(m => m.CreatedAt).ToListAsync(ct)).Select(ToView).ToList();

    public async Task DeleteCardAsync(string user, Guid id, CancellationToken ct)
    {
        using var turn = await _locks.AcquireAsync($"pm:{user}", ct);
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == id && m.OwnerId == user, ct)
                  ?? throw new PaymentException(404, "payment_method_not_found", "No such saved card.");
        await _paypal.DeleteVaultedCardAsync(row.PayPalTokenId, ct);
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Deleted saved card {PaymentMethodId}", id);
    }

    private static PaymentMethodView ToView(SavedPaymentMethod m) =>
        new(m.Id, m.Brand, m.LastDigits, m.Expiry, $"{m.Brand} ending in {m.LastDigits}" + (m.Expiry is null ? "" : $", expires {m.Expiry}"));

    private static string MerchantCustomerId(string user) => $"eshop-{Hash(user, 24)}";

    // ---- shared --------------------------------------------------------------------------------------------

    private static PaymentException Bad(string code, string message) => new(400, code, message);

    private static CardInput ValidateCard(CardDto c)
    {
        var digits = new string((c.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length is < 12 or > 19) throw Bad("invalid_card", "Card number is not valid.");
        var cvv = (c.SecurityCode ?? string.Empty).Trim();
        if (cvv.Length is < 3 or > 4 || !cvv.All(char.IsDigit)) throw Bad("invalid_card", "Card security code is not valid.");
        var expiry = NormalizeExpiry(c.Expiry) ?? throw Bad("invalid_card", "Card expiry must be YYYY-MM (or MM/YY, MM/YYYY).");
        BillingAddressInput? addr = null;
        if (c.BillingAddress is { } a)
        {
            if (string.IsNullOrWhiteSpace(a.CountryCode)) throw Bad("invalid_card", "Billing address needs a countryCode.");
            addr = new BillingAddressInput(a.AddressLine1, a.AddressLine2, a.City, a.State, a.PostalCode, a.CountryCode.Trim().ToUpperInvariant());
        }
        return new CardInput(digits, expiry, cvv, c.Name, addr);
    }

    private static string? NormalizeExpiry(string? e)
    {
        if (string.IsNullOrWhiteSpace(e)) return null;
        e = e.Trim();
        string[] formats = ["yyyy-MM", "MM/yy", "MM/yyyy", "M/yy", "M/yyyy"];
        return DateTime.TryParseExact(e, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("yyyy-MM", CultureInfo.InvariantCulture) : null;
    }

    private async Task<Order> LoadOrderAsync(string? user, int orderId, bool isOperator, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Someone else's order is indistinguishable from a missing one.
        if (order is null || (!isOperator && order.BuyerId != user))
            throw new PaymentException(404, "order_not_found", "No such order.");
        return order;
    }

    private async Task<OrderPayment> GetOrCreatePaymentAsync(Order order, CancellationToken ct)
    {
        var p = await _db.OrderPayments.FirstOrDefaultAsync(x => x.OrderId == order.Id, ct);
        if (p is not null) return p;
        p = new OrderPayment { OrderId = order.Id, InvoiceId = NewInvoiceId(order.Id), Currency = _options.Currency, OrderTotal = order.Total() };
        _db.OrderPayments.Add(p);
        await _db.SaveChangesAsync(ct);
        return p;
    }

    private async Task<OrderView> ViewAsync(int orderId, CancellationToken ct)
    {
        var order = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).FirstAsync(o => o.Id == orderId, ct);
        var p = await _db.OrderPayments.AsNoTracking().FirstOrDefaultAsync(x => x.OrderId == orderId, ct)
                ?? new OrderPayment { OrderId = orderId, InvoiceId = string.Empty, Currency = _options.Currency, OrderTotal = order.Total() };
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => r.OrderId == orderId).OrderBy(r => r.Id).ToListAsync(ct);
        var refunded = refunds.Where(CountsAsRefunded).Sum(r => r.Amount);
        var refundable = p.CapturedAmount is { } c ? c - refunded : 0m;
        var payment = new PaymentView(p.State, p.Currency, p.PayPalOrderId, p.SavedPaymentMethodId,
            p.AuthorizationId is null ? null : new AuthorizationView(p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount, p.AuthorizedAt, p.AuthorizationExpiresAt),
            p.CaptureId is null ? null : new CaptureView(p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.CapturedAt),
            refunds.Select(ToView).ToList(), refunded, refundable);
        return new OrderView(order.Id, order.BuyerId, order.OrderDate, order.Total(),
            order.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), payment);
    }
}
