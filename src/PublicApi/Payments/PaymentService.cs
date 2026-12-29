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

/// <summary>Order payment lifecycle and saved cards, on top of <see cref="IPayPalGateway"/>.</summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthAge = TimeSpan.FromDays(29);
    private static readonly TimeSpan ReportingLag = TimeSpan.FromHours(3);
    private static readonly HashSet<string> NonTwoDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
        { "JPY", "HUF", "TWD", "KRW", "CLP", "VND", "ISK", "BHD", "KWD", "JOD", "OMR", "TND" };
    private static readonly Regex KeyPattern = new("^[A-Za-z0-9._:-]{1,64}$", RegexOptions.Compiled);
    private static readonly Regex InvoicePattern = new(@"^ESHOP-(?:RF-)?(\d+)-([0-9a-f]{8})", RegexOptions.Compiled);

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly Converge _converge;
    private readonly PayPalSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, IPayPalGateway paypal, Converge converge, PayPalSettings settings,
        TimeProvider time, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _converge = converge;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    private string Currency => _settings.Currency.Trim().ToUpperInvariant();
    private static string Invoice(int orderId, string nonce, int attempt) => $"ESHOP-{orderId}-{nonce}-{attempt}";
    private static string Money(decimal v) => v.ToString("F2", CultureInfo.InvariantCulture);
    private static string Hash(string s, int len = 24) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant()[..len];
    private static bool IsOneOf(string? v, params string[] options) => v is not null && options.Contains(v, StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ orders

    public async Task<OrderView> CreateOrderAsync(string buyerId, CreateOrderPayload request, CancellationToken ct)
    {
        if (request.Items is null || request.Items.Count == 0)
            throw new PaymentException(400, "An order needs at least one item.");
        if (request.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "Each quantity must be between 1 and 1000.");
        if (NonTwoDecimalCurrencies.Contains(Currency))
            throw new PaymentException(500, "The configured currency is not supported (only 2-decimal currencies are).");

        var wanted = request.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(400, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var lines = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrWhiteSpace(c.PictureUri) ? "n/a" : c.PictureUri),
            decimal.Round(c.Price, 2, MidpointRounding.AwayFromZero), wanted[c.Id])).ToList();

        var a = request.ShipToAddress;
        var address = new Address(a?.Street ?? "n/a", a?.City ?? "n/a", a?.State ?? "n/a", a?.Country ?? "n/a", a?.ZipCode ?? "n/a");
        var order = new Order(buyerId, address, lines);
        if (order.Total() <= 0)
            throw new PaymentException(400, "The order total must be greater than zero.");
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return ToView(order, null);
    }

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => ToView(o, payments.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    private async Task<Order> LoadOrderAsync(int orderId, string? ownerOrNullForAdmin, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Another shopper's order is indistinguishable from a missing one.
        if (order is null || (ownerOrNullForAdmin is not null && order.BuyerId != ownerOrNullForAdmin))
            throw new PaymentException(404, "Order not found.");
        return order;
    }

    private async Task<OrderView> ViewAsync(int orderId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var order = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).FirstAsync(o => o.Id == orderId, ct);
        var payment = await _db.Payments.AsNoTracking().Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        return ToView(order, payment);
    }

    private OrderView ToView(Order o, Payment? p) => new(o.Id, o.BuyerId, o.Status.ToString(), o.OrderDate, o.Total(), Currency,
        o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        p is null ? null : new PaymentView(p.PayPalOrderId, p.Currency, p.Amount,
            new AuthorizationView(p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAt, p.AuthorizationExpiresAt, p.ReauthorizationCount),
            new CaptureView(p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.CapturedAt),
            p.VoidStatus, CountedRefunds(p).Sum(r => r.Amount),
            p.Refunds.OrderBy(r => r.Id).Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.CallerKey, r.CreatedAt)).ToList()));

    private static IEnumerable<PaymentRefund> CountedRefunds(Payment p) =>
        p.Refunds.Where(r => r.PayPalRefundId is not null && !IsOneOf(r.Status, "FAILED", "CANCELLED"));

    // --------------------------------------------------------------------- pay

    public async Task<OrderView> PayAsync(string buyerId, int orderId, PayOrderPayload request, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, buyerId, ct);
        if (order.Status is not (OrderStatus.AwaitingPayment or OrderStatus.Authorized))
            throw new PaymentException(409, $"The order is {order.Status} and cannot be paid.");
        if ((request.Card is null) == string.IsNullOrWhiteSpace(request.PaymentMethodId))
            throw new PaymentException(400, "Provide either 'card' (one-off payment) or 'paymentMethodId' (saved card), not both and not neither.");

        CardInput? card = null;
        string? vaultId = null;
        if (request.Card is not null)
        {
            card = ToCardInput(request.Card);
        }
        else
        {
            vaultId = await _db.SavedPaymentMethods.AsNoTracking()
                .Where(s => s.OwnerId == buyerId && !s.IsDeleted && s.PayPalVaultId == request.PaymentMethodId)
                .Select(s => s.PayPalVaultId).FirstOrDefaultAsync(ct)
                ?? throw new PaymentException(404, "Saved card not found.");
        }

        var total = order.Total();
        var currency = Currency;

        await _converge.Once<Payment>($"pay-{orderId}",
            async c =>
            {
                var p = await _db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.OrderId == orderId, c);
                if (p is null) return null;
                if (p.AuthorizationId is not null) return p;
                if (p.PayPalOrderId is null) return null;
                // An earlier attempt may have authorized without us hearing back.
                var found = await _paypal.FindAuthorizationAsync(p.PayPalOrderId, c);
                if (found is null) return null;
                var tracked = await _db.Payments.FirstAsync(x => x.OrderId == orderId, c);
                ApplyAuthorization(tracked, found);
                await _db.SaveChangesAsync(c);
                return tracked;
            },
            async c =>
            {
                _db.ChangeTracker.Clear();
                var p = await _db.Payments.FirstOrDefaultAsync(x => x.OrderId == orderId, c);
                if (p is null)
                {
                    p = new Payment { OrderId = orderId, BuyerId = buyerId, Currency = currency, Amount = total };
                    _db.Payments.Add(p);
                    await _db.SaveChangesAsync(c);
                }
                var attempt = p.AuthorizeAttempts;
                if (p.PayPalOrderId is null)
                {
                    p.PayPalOrderId = await _paypal.CreateOrderAsync($"eshop-ord-{orderId}-{p.InvoiceNonce}-{attempt}",
                        orderId.ToString(CultureInfo.InvariantCulture), Invoice(orderId, p.InvoiceNonce, attempt), Money(total), currency, c);
                    await _db.SaveChangesAsync(c);
                }

                AuthInfo auth;
                try
                {
                    auth = await _paypal.AuthorizeAsync(p.PayPalOrderId, $"eshop-auth-{orderId}-{p.InvoiceNonce}-{attempt}", card, vaultId, c);
                }
                catch (PaymentException ex) when (ex.FromProvider && ex.Code != "UNKNOWN_OUTCOME" && ex.HttpStatus == 422)
                {
                    // PayPal definitively refused (e.g. a declined card): the next attempt starts a fresh PayPal order.
                    p.AuthorizeAttempts++;
                    p.PayPalOrderId = null;
                    await _db.SaveChangesAsync(c);
                    throw;
                }

                if (IsOneOf(auth.Status, "DENIED", "VOIDED"))
                {
                    p.AuthorizeAttempts++;
                    p.PayPalOrderId = null;
                    await _db.SaveChangesAsync(c);
                    throw new PaymentException(422, "PayPal denied the authorization.", "AUTHORIZATION_DENIED");
                }
                if (auth.Amount is { } held && held != total)
                {
                    _logger.LogError("Order {OrderId}: PayPal authorized {Held} but the order total is {Total}; voiding", orderId, held, total);
                    await _paypal.VoidAsync(auth.Id, $"eshop-void-mismatch-{orderId}-{p.InvoiceNonce}-{attempt}", c);
                    p.AuthorizeAttempts++;
                    p.PayPalOrderId = null;
                    await _db.SaveChangesAsync(c);
                    throw new PaymentException(502, "PayPal authorized a different amount than the order total; the hold was released.", "AMOUNT_MISMATCH");
                }
                ApplyAuthorization(p, auth);
                await _db.SaveChangesAsync(c);
                _logger.LogInformation("Order {OrderId}: authorized {Amount} {Currency} (authorization {AuthId})", orderId, total, currency, auth.Id);
                return p;
            }, CancellationToken.None);

        _db.ChangeTracker.Clear();
        var fresh = await _db.Orders.FirstAsync(o => o.Id == orderId, ct);
        if (fresh.Status == OrderStatus.AwaitingPayment)
        {
            fresh.SetStatus(OrderStatus.Authorized);
            await _db.SaveChangesAsync(ct);
        }
        return await ViewAsync(orderId, ct);
    }

    private void ApplyAuthorization(Payment p, AuthInfo a)
    {
        p.AuthorizationId = a.Id;
        p.AuthorizationStatus = a.Status;
        p.AuthorizedAt = a.CreatedAt ?? _time.GetUtcNow();
        p.AuthorizationExpiresAt = a.ExpiresAt;
    }

    private static CardInput ToCardInput(CardPayload c)
    {
        var number = new string((c.Number ?? "").Where(char.IsDigit).ToArray());
        if (number.Length is < 12 or > 19) throw new PaymentException(400, "Card number is missing or malformed.");
        if (string.IsNullOrWhiteSpace(c.SecurityCode)) throw new PaymentException(400, "Card security code is required.");
        var expiry = NormalizeExpiry(c.Expiry);
        var b = c.BillingAddress;
        var billing = b is null ? null
            : new CardBillingAddress(b.AddressLine1, b.AddressLine2, b.City, b.State, b.PostalCode,
                string.IsNullOrWhiteSpace(b.CountryCode) ? "US" : b.CountryCode.Trim().ToUpperInvariant());
        return new CardInput(number, expiry, c.SecurityCode.Trim(), c.Name, billing);
    }

    private static string NormalizeExpiry(string? e)
    {
        e = e?.Trim() ?? "";
        var m = Regex.Match(e, @"^(?<y>\d{4})-(?<m>\d{1,2})$");
        if (m.Success) return $"{m.Groups["y"].Value}-{int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture):00}";
        m = Regex.Match(e, @"^(?<m>\d{1,2})\s*/\s*(?<y>\d{2}|\d{4})$");
        if (m.Success)
        {
            var y = m.Groups["y"].Value.Length == 2 ? "20" + m.Groups["y"].Value : m.Groups["y"].Value;
            return $"{y}-{int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture):00}";
        }
        throw new PaymentException(400, "Card expiry must look like YYYY-MM or MM/YY.");
    }

    // ------------------------------------------------------------------ fulfil

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        switch (order.Status)
        {
            case OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded:
                return await ViewAsync(orderId, ct); // already captured: same success
            case OrderStatus.Cancelled:
                throw new PaymentException(409, "The order was cancelled and cannot be fulfilled.");
            case OrderStatus.AwaitingPayment:
                throw new PaymentException(409, "The order has no authorized payment yet.");
        }

        await _converge.Once<Payment>($"cap-{orderId}",
            async c =>
            {
                var p = await _db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.OrderId == orderId, c);
                if (p?.CaptureId is not null) return p;
                if (p?.PayPalOrderId is null) return null;
                var found = await _paypal.FindCaptureAsync(p.PayPalOrderId, c);
                if (found is null) return null;
                var tracked = await _db.Payments.FirstAsync(x => x.OrderId == orderId, c);
                await RecordCaptureAsync(tracked, found, c);
                return tracked;
            },
            async c =>
            {
                _db.ChangeTracker.Clear();
                var p = await _db.Payments.FirstOrDefaultAsync(x => x.OrderId == orderId, c)
                    ?? throw new PaymentException(409, "The order has no payment record.");
                if (p.AuthorizationId is null) throw new PaymentException(409, "The order has no authorized payment.");
                var capture = await CaptureWithRenewalAsync(p, c);
                await RecordCaptureAsync(p, capture, c);
                return p;
            }, CancellationToken.None);

        _db.ChangeTracker.Clear();
        var fresh = await _db.Orders.FirstAsync(o => o.Id == orderId, ct);
        if (fresh.Status == OrderStatus.Authorized)
        {
            fresh.SetStatus(OrderStatus.Fulfilled);
            await _db.SaveChangesAsync(ct);
        }
        return await ViewAsync(orderId, ct);
    }

    private static PaymentException CannotRenew(string reason) => new(409,
        "The payment authorization has expired and can no longer be renewed (" + reason + "). The held funds are gone: " +
        "cancel this order and ask the customer to place and pay for a new one.", "AUTHORIZATION_EXPIRED");

    private async Task<CaptureInfo> CaptureWithRenewalAsync(Payment p, CancellationToken ct)
    {
        var orderId = p.OrderId;
        var auth = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, ct);
        if (IsOneOf(auth.Status, "VOIDED", "DENIED"))
            throw new PaymentException(409, $"The authorization is {auth.Status}; the payment cannot be captured.", "AUTHORIZATION_" + auth.Status!.ToUpperInvariant());
        if (IsOneOf(auth.Status, "CAPTURED", "PARTIALLY_CAPTURED") && p.PayPalOrderId is not null)
        {
            var existing = await _paypal.FindCaptureAsync(p.PayPalOrderId, ct);
            if (existing is not null) return existing;
            throw new PaymentException(409, "The authorization was already captured outside this application.", "ALREADY_CAPTURED");
        }

        var now = _time.GetUtcNow();
        var created = auth.CreatedAt ?? p.AuthorizedAt ?? now;
        var age = now - created;
        if (age >= MaxReauthAge)
            throw CannotRenew($"it is {(int)age.TotalDays} days old and PayPal only renews within {(int)MaxReauthAge.TotalDays} days");

        var stale = age > HonorPeriod || (auth.ExpiresAt is { } exp && exp <= now);
        if (stale) await RenewAsync(p, ct);

        try
        {
            return await _paypal.CaptureAsync(p.AuthorizationId!, $"eshop-cap-{orderId}-{p.InvoiceNonce}-{p.ReauthorizationCount}", ct);
        }
        catch (PaymentException ex) when (!stale && ex.FromProvider && ex.HttpStatus == 422
                                          && ex.Code?.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) == true)
        {
            await RenewAsync(p, ct);
            return await _paypal.CaptureAsync(p.AuthorizationId!, $"eshop-cap-{orderId}-{p.InvoiceNonce}-{p.ReauthorizationCount}", ct);
        }
    }

    private async Task RenewAsync(Payment p, CancellationToken ct)
    {
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(p.AuthorizationId!, $"eshop-reauth-{p.OrderId}-{p.InvoiceNonce}-{p.ReauthorizationCount}",
                Money(p.Amount), p.Currency, ct);
            p.AuthorizationId = renewed.Id;
            p.AuthorizationStatus = renewed.Status;
            p.AuthorizationExpiresAt = renewed.ExpiresAt;
            p.AuthorizedAt = renewed.CreatedAt ?? _time.GetUtcNow();
            p.ReauthorizationCount++;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId}: authorization renewed (authorization {AuthId})", p.OrderId, p.AuthorizationId);
        }
        catch (PaymentException ex) when (ex.FromProvider && ex.HttpStatus == 422)
        {
            throw new PaymentException(409,
                "The payment authorization has expired and PayPal refused to renew it (" + ex.Message + "). " +
                "Cancel this order and ask the customer to place and pay for a new one.", "AUTHORIZATION_EXPIRED", ex.DebugId, true, ex);
        }
    }

    private async Task RecordCaptureAsync(Payment p, CaptureInfo capture, CancellationToken ct)
    {
        if (IsOneOf(capture.Status, "DECLINED", "FAILED"))
            throw new PaymentException(422, $"PayPal could not capture the payment ({capture.Status}).", "CAPTURE_" + capture.Status);
        var c = capture;
        if (c.Fee is null || c.Net is null)
        {
            // The capture response can be thin; the stored capture is authoritative for the fee breakdown.
            c = await _paypal.GetCaptureAsync(capture.Id, ct);
        }
        p.CaptureId = capture.Id;
        p.CaptureStatus = c.Status ?? capture.Status;
        p.CapturedAmount = c.Amount ?? capture.Amount ?? p.Amount;
        p.PayPalFee = c.Fee;
        p.NetAmount = c.Net;
        p.CapturedAt ??= _time.GetUtcNow();
        if (p.AuthorizationStatus is "CREATED" or "PENDING") p.AuthorizationStatus = "CAPTURED";
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId}: captured {Amount} (capture {CaptureId}, fee {Fee}, net {Net})",
            p.OrderId, p.CapturedAmount, p.CaptureId, p.PayPalFee, p.NetAmount);
    }

    // ------------------------------------------------------------------ cancel

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        switch (order.Status)
        {
            case OrderStatus.Cancelled:
                return await ViewAsync(orderId, ct);
            case OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded:
                throw new PaymentException(409, "The order was already fulfilled; refund it instead of cancelling.");
        }

        await _converge.Once<Payment>($"void-{orderId}",
            async c =>
            {
                var p = await _db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.OrderId == orderId, c);
                if (p is null) return new Payment { OrderId = orderId, VoidStatus = "NOT_AUTHORIZED" }; // nothing held: no money moved
                if (IsOneOf(p.VoidStatus, "VOIDED")) return p;
                if (p.AuthorizationId is null && p.PayPalOrderId is not null)
                {
                    var found = await _paypal.FindAuthorizationAsync(p.PayPalOrderId, c);
                    if (found is not null)
                    {
                        var tracked = await _db.Payments.FirstAsync(x => x.OrderId == orderId, c);
                        ApplyAuthorization(tracked, found);
                        await _db.SaveChangesAsync(c);
                        p = tracked;
                    }
                }
                if (p.AuthorizationId is null) return new Payment { OrderId = orderId, VoidStatus = "NOT_AUTHORIZED" };
                if (p.CaptureId is not null) throw new PaymentException(409, "The payment was already captured; refund it instead of cancelling.");
                var auth = await _paypal.GetAuthorizationAsync(p.AuthorizationId, c);
                if (!IsOneOf(auth.Status, "VOIDED")) return null;
                var t2 = await _db.Payments.FirstAsync(x => x.OrderId == orderId, c);
                t2.AuthorizationStatus = "VOIDED";
                t2.VoidStatus = "VOIDED";
                await _db.SaveChangesAsync(c);
                return t2;
            },
            async c =>
            {
                _db.ChangeTracker.Clear();
                var p = await _db.Payments.FirstAsync(x => x.OrderId == orderId, c);
                var v = await _paypal.VoidAsync(p.AuthorizationId!, $"eshop-void-{orderId}-{p.InvoiceNonce}", c);
                p.AuthorizationStatus = v.Status ?? "VOIDED";
                p.VoidStatus = "VOIDED";
                await _db.SaveChangesAsync(c);
                _logger.LogInformation("Order {OrderId}: authorization {AuthId} voided", orderId, p.AuthorizationId);
                return p;
            }, CancellationToken.None);

        _db.ChangeTracker.Clear();
        var fresh = await _db.Orders.FirstAsync(o => o.Id == orderId, ct);
        fresh.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync(ct);
        return await ViewAsync(orderId, ct);
    }

    // ------------------------------------------------------------------ refund

    public async Task<RefundResult> RefundAsync(string buyerId, int orderId, RefundPayload request, CancellationToken ct)
    {
        var key = request.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || !KeyPattern.IsMatch(key))
            throw new PaymentException(400, "An idempotency key (1-64 chars of letters, digits, . _ : -) is required.");
        if (request.Amount is { } a0 && a0 <= 0)
            throw new PaymentException(400, "The refund amount must be greater than zero.");
        if (request.Amount is { } a1 && decimal.Round(a1, 2) != a1)
            throw new PaymentException(400, "The refund amount can have at most 2 decimals.");

        var order = await LoadOrderAsync(orderId, buyerId, ct);
        if (order.Status is OrderStatus.AwaitingPayment or OrderStatus.Authorized or OrderStatus.Cancelled)
            throw new PaymentException(409, "Only a fulfilled (captured) order can be refunded; cancel an unfulfilled one instead.");

        var currency = Currency;
        // All refunds of one order take turns, so the remaining-amount check cannot race; the key makes a repeat the same refund.
        var row = await _converge.Once<PaymentRefund>($"refund-{orderId}",
            async c =>
            {
                var existing = await _db.PaymentRefunds.AsNoTracking().FirstOrDefaultAsync(r => r.OrderId == orderId && r.CallerKey == key, c);
                if (existing?.PayPalRefundId is not null) return existing;
                var p = await _db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.OrderId == orderId, c);
                if (p?.PayPalOrderId is null) return null;
                var found = await _paypal.FindRefundAsync(p.PayPalOrderId, RefundInvoice(orderId, p.InvoiceNonce, key), c);
                if (found is null) return null;
                return await SaveRefundAsync(p.Id, orderId, key, found, p.Currency, c);
            },
            async c =>
            {
                _db.ChangeTracker.Clear();
                var p = await _db.Payments.Include(x => x.Refunds).FirstAsync(x => x.OrderId == orderId, c);
                if (p.CaptureId is null || p.CapturedAmount is null) throw new PaymentException(409, "The order has no captured payment to refund.");
                var remaining = p.CapturedAmount.Value - CountedRefunds(p).Sum(r => r.Amount);
                var amount = request.Amount ?? remaining;
                if (amount <= 0) throw new PaymentException(409, "The captured payment has already been refunded in full.");
                if (amount > remaining)
                    throw new PaymentException(422, $"Cannot refund {Money(amount)} {p.Currency}: only {Money(remaining)} {p.Currency} of the captured {Money(p.CapturedAmount.Value)} remains refundable.", "REFUND_EXCEEDS_CAPTURE");
                var info = await _paypal.RefundAsync(p.CaptureId, RefundRequestId(orderId, p.InvoiceNonce, key), RefundInvoice(orderId, p.InvoiceNonce, key), Money(amount), p.Currency, c);
                var paymentId = p.Id;
                _db.ChangeTracker.Clear();
                return await SaveRefundAsync(paymentId, orderId, key, info, currency, c);
            }, CancellationToken.None);

        _db.ChangeTracker.Clear();
        var payment = await _db.Payments.AsNoTracking().Include(x => x.Refunds).FirstAsync(x => x.OrderId == orderId, ct);
        var refunded = CountedRefunds(payment).Sum(r => r.Amount);
        var captured = payment.CapturedAmount ?? 0m;
        var newStatus = refunded <= 0 ? OrderStatus.Fulfilled : refunded >= captured ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded;
        var fresh = await _db.Orders.FirstAsync(o => o.Id == orderId, ct);
        if (fresh.Status != newStatus)
        {
            fresh.SetStatus(newStatus);
            await _db.SaveChangesAsync(ct);
        }
        return new RefundResult(row.PayPalRefundId, row.Status, row.Amount, currency, refunded, captured - refunded, newStatus.ToString());
    }

    private static string RefundRequestId(int orderId, string nonce, string key) => $"eshop-rf-{orderId}-{nonce}-{Hash(key)}";
    private static string RefundInvoice(int orderId, string nonce, string key) => $"ESHOP-RF-{orderId}-{nonce}-{Hash(key, 12)}";

    private async Task<PaymentRefund> SaveRefundAsync(int paymentId, int orderId, string key, RefundInfo info, string currency, CancellationToken ct)
    {
        var row = await _db.PaymentRefunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.CallerKey == key, ct);
        if (row is null)
        {
            row = new PaymentRefund { PaymentId = paymentId, OrderId = orderId, CallerKey = key, CreatedAt = _time.GetUtcNow(), Currency = currency };
            _db.PaymentRefunds.Add(row);
        }
        row.PayPalRefundId = info.Id;
        row.Status = info.Status;
        row.Amount = info.Amount ?? row.Amount;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId}: refund {RefundId} {Amount} {Currency} ({Status})", orderId, info.Id, row.Amount, currency, info.Status);
        return row;
    }

    // ------------------------------------------------------------- saved cards

    private static string CustomerIdFor(string owner) => "eshop" + Hash(owner, 24);

    private static SavedCardView ToView(SavedPaymentMethod s) => new(s.PayPalVaultId, s.Brand, s.LastDigits, s.Expiry,
        $"{(string.IsNullOrEmpty(s.Brand) ? "Card" : Pretty(s.Brand))} ending {s.LastDigits}{(s.Expiry is null ? "" : $" (exp {s.Expiry})")}", s.CreatedAt);

    private static string Pretty(string brand) => char.ToUpperInvariant(brand[0]) + brand[1..].ToLowerInvariant();

    public async Task<SavedCardView> SaveCardAsync(string ownerId, SavePaymentMethodPayload request, CancellationToken ct)
    {
        if (request.Card is null) throw new PaymentException(400, "'card' is required.");
        var card = ToCardInput(request.Card);

        // Callers saving the same card take turns (keyed hash of shopper+card, never stored). A repeat arriving right
        // after a save is the same intent and gets that saved card back; a later, deliberate save vaults again.
        // The PayPal request id is fresh per save: PayPal replays a reused id (even for a token deleted since).
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_settings.ClientSecret));
        var fingerprint = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{ownerId}|{card.Number}|{card.Expiry}"))).ToLowerInvariant()[..40];
        var last4 = card.Number[^4..];
        var window = TimeSpan.FromSeconds(30);

        var saved = await _converge.Once<SavedPaymentMethod>($"save-{fingerprint}",
            async c =>
            {
                var since = _time.GetUtcNow() - window;
                var recent = await _db.SavedPaymentMethods.AsNoTracking()
                    .Where(s => s.OwnerId == ownerId && !s.IsDeleted && s.LastDigits == last4 && s.Expiry == card.Expiry)
                    .OrderByDescending(s => s.Id).FirstOrDefaultAsync(c);
                return recent is not null && recent.CreatedAt >= since ? recent : null;
            },
            async c =>
            {
                var vaulted = await _paypal.VaultCardAsync(CustomerIdFor(ownerId), "eshop-st-" + Guid.NewGuid().ToString("N"), card, c);
                _db.ChangeTracker.Clear();
                var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.OwnerId == ownerId && s.PayPalVaultId == vaulted.VaultId, c);
                if (row is null)
                {
                    row = new SavedPaymentMethod
                    {
                        OwnerId = ownerId,
                        PayPalVaultId = vaulted.VaultId,
                        Brand = vaulted.Brand,
                        LastDigits = vaulted.LastDigits ?? last4,
                        Expiry = vaulted.Expiry ?? card.Expiry,
                        CreatedAt = _time.GetUtcNow()
                    };
                    _db.SavedPaymentMethods.Add(row);
                    await _db.SaveChangesAsync(c);
                }
                return row;
            }, CancellationToken.None);
        return ToView(saved);
    }

    public async Task<IReadOnlyList<SavedCardView>> ListCardsAsync(string ownerId, CancellationToken ct)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking().Where(s => s.OwnerId == ownerId && !s.IsDeleted)
            .OrderBy(s => s.Id).ToListAsync(ct);
        return rows.Select(ToView).ToList();
    }

    public async Task DeleteCardAsync(string ownerId, string paymentMethodId, CancellationToken ct)
    {
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.OwnerId == ownerId && !s.IsDeleted && s.PayPalVaultId == paymentMethodId, ct)
            ?? throw new PaymentException(404, "Saved card not found.");
        await _paypal.DeleteVaultedCardAsync(row.PayPalVaultId, ct);
        row.IsDeleted = true;
        await _db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------- reconciliation

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (from >= to) throw new PaymentException(400, "'from' must be earlier than 'to'.");
        const int MaxWindows = 120, MaxPages = 200;
        var windowLen = TimeSpan.FromDays(30); // PayPal allows at most 31 days per search

        var windows = new List<(DateTimeOffset s, DateTimeOffset e)>();
        for (var s = from; s < to; s = s.Add(windowLen).AddSeconds(1))
        {
            var e = s.Add(windowLen) < to ? s.Add(windowLen) : to;
            windows.Add((s, e));
        }
        var failures = new List<ReconPageFailure>();
        var txns = new Dictionary<string, TransactionInfo>();
        var completedWindows = 0;

        foreach (var (s, e) in windows.Take(MaxWindows))
        {
            var windowOk = true;
            var page = 1;
            var total = 1;
            while (page <= total)
            {
                if (page > MaxPages)
                {
                    failures.Add(new ReconPageFailure(s, e, page, "page ceiling reached"));
                    windowOk = false;
                    break;
                }
                try
                {
                    var result = await _paypal.SearchTransactionsAsync(s, e, page, ct);
                    total = Math.Max(total, result.TotalPages);
                    foreach (var t in result.Items) txns[t.TransactionId + "|" + t.EventCode] = t;
                }
                catch (PaymentException ex)
                {
                    failures.Add(new ReconPageFailure(s, e, page, ex.Message));
                    windowOk = false;
                    break;
                }
                page++;
            }
            if (windowOk) completedWindows++;
        }
        var isComplete = failures.Count == 0 && completedWindows == windows.Count;

        // eShop's own record
        var captures = await _db.Payments.AsNoTracking().Where(p => p.CaptureId != null).ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => r.PayPalRefundId != null).ToListAsync(ct);
        var orderByPayPalId = new Dictionary<string, int>();
        foreach (var p in captures) orderByPayPalId[p.CaptureId!] = p.OrderId;
        foreach (var r in refunds) orderByPayPalId[r.PayPalRefundId!] = r.OrderId;
        // Invoice ids carry the order id and the payment's nonce, so only this database's payments match.
        var knownInvoices = (await _db.Payments.AsNoTracking().Select(p => new { p.OrderId, p.InvoiceNonce }).ToListAsync(ct))
            .Select(p => (p.OrderId, p.InvoiceNonce)).ToHashSet();

        var recon = new List<ReconTransaction>();
        foreach (var t in txns.Values.OrderBy(t => t.InitiatedAt))
        {
            int? orderId = null;
            if (orderByPayPalId.TryGetValue(t.TransactionId, out var o1)) orderId = o1;
            else if (t.ReferenceId is not null && orderByPayPalId.TryGetValue(t.ReferenceId, out var o2)) orderId = o2;
            else if (t.InvoiceId is not null && InvoicePattern.Match(t.InvoiceId) is { Success: true } m
                     && int.TryParse(m.Groups[1].Value, out var id) && knownInvoices.Contains((id, m.Groups[2].Value))) orderId = id;
            recon.Add(new ReconTransaction(t.TransactionId, t.ReferenceId, t.EventCode, t.Status, t.InvoiceId, t.Amount, t.Currency, t.Fee,
                t.InitiatedAt, orderId, orderId is not null));
        }

        var seenIds = txns.Values.SelectMany(t => new[] { t.TransactionId, t.ReferenceId }).Where(x => x is not null).ToHashSet();
        var now = _time.GetUtcNow();
        var eshopOnly = new List<ReconEShopEntry>();
        foreach (var p in captures.Where(p => p.CapturedAt is { } at && at >= from && at <= to && !seenIds.Contains(p.CaptureId)))
            eshopOnly.Add(new ReconEShopEntry(p.OrderId, "capture", p.CaptureId!, p.CapturedAmount ?? p.Amount, p.CapturedAt!.Value,
                now - p.CapturedAt!.Value < ReportingLag));
        foreach (var r in refunds.Where(r => r.CreatedAt >= from && r.CreatedAt <= to && !seenIds.Contains(r.PayPalRefundId)))
            eshopOnly.Add(new ReconEShopEntry(r.OrderId, "refund", r.PayPalRefundId!, r.Amount, r.CreatedAt, now - r.CreatedAt < ReportingLag));

        return new ReconciliationReport(from, to, isComplete, windows.Count, completedWindows, recon.Count, recon.Count(r => r.Matched),
            recon, recon.Where(r => !r.Matched).ToList(), eshopOnly, failures);
    }
}
