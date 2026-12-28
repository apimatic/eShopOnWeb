using System;
using System.Collections.Concurrent;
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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record OrderLineInput(int CatalogItemId, int Quantity);
public sealed record PayInput(CardInput? Card, string? PaymentMethodId);

/// <summary>Singleton holding the in-process turn-taking state shared by all scoped <see cref="PaymentService"/>s.</summary>
public sealed class PaymentLocks
{
    public Converge Converge { get; } = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _orders = new();
    public SemaphoreSlim ForOrder(int orderId) => _orders.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
}

/// <summary>
/// Orchestrates the order payment lifecycle: authorize -> capture (fulfil) / void (cancel) -> refund,
/// and saved cards. PayPal is reached only through <see cref="IPayPalGateway"/>.
/// </summary>
public class PaymentService
{
    private static readonly TimeSpan RenewalWindow = TimeSpan.FromDays(29);
    private static readonly Regex KeyPattern = new("^[A-Za-z0-9_.:-]{1,64}$", RegexOptions.Compiled);

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly PaymentLocks _locks;
    private readonly ILogger<PaymentService> _logger;
    private readonly string _currency;
    private readonly TimeProvider _time;

    public PaymentService(CatalogContext db, IPayPalGateway paypal, PaymentLocks locks, IOptions<PayPalSettings> settings,
        ILogger<PaymentService> logger, TimeProvider? time = null)
    {
        _db = db;
        _paypal = paypal;
        _locks = locks;
        _logger = logger;
        _currency = settings.Value.Currency!.Trim().ToUpperInvariant();
        _time = time ?? TimeProvider.System;
    }

    // ============================================================================ orders

    public async Task<Order> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLineInput> lines, Address? shipTo, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0) throw new PaymentRuleException(400, "An order needs at least one item.");
        if (lines.Any(l => l.Quantity <= 0)) throw new PaymentRuleException(400, "Quantities must be positive.");

        var merged = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = merged.Keys.ToList();
        var items = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var missing = ids.Except(items.Select(i => i.Id)).ToList();
        if (missing.Count > 0) throw new PaymentRuleException(404, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = items.Select(i => new OrderItem(
            new CatalogItemOrdered(i.Id, i.Name, string.IsNullOrEmpty(i.PictureUri) ? "none" : i.PictureUri), i.Price, merged[i.Id])).ToList();
        var order = new Order(buyerId, shipTo ?? new Address("N/A", "N/A", "N/A", "N/A", "N/A"), orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return order;
    }

    public async Task<List<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => ToView(o, payments.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    public async Task<OrderView> GetOrderViewAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var order = await LoadOrderAsync(orderId, buyerId, ct);
        var payment = await LoadPaymentAsync(orderId, ct);
        return ToView(order, payment);
    }

    // ============================================================================ pay (authorize)

    public async Task<OrderView> PayAsync(string buyerId, int orderId, PayInput input, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, buyerId, ct);
        if (input.Card is null == (input.PaymentMethodId is null))
            throw new PaymentRuleException(400, "Provide either card details or a paymentMethodId, not both and not neither.");

        string? vaultId = null;
        if (input.PaymentMethodId is not null)
        {
            var saved = await _db.SavedPaymentMethods.AsNoTracking()
                .FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.VaultTokenId == input.PaymentMethodId, ct);
            vaultId = saved?.VaultTokenId ?? throw new PaymentRuleException(404, "Saved payment method not found.");
        }
        else
        {
            ValidateCard(input.Card!);
        }

        var existing = await LoadPaymentAsync(orderId, ct);
        if (existing?.AuthorizationId is not null) return ToView(order, existing);   // already paid: same success
        if (order.Status != OrderStatus.AwaitingPayment)
            throw new PaymentRuleException(409, $"Order is {order.Status}; only an order awaiting payment can be paid.");

        await _locks.Converge.Once($"pay:{orderId}",
            async c =>
            {
                _db.ChangeTracker.Clear();
                var p = await LoadPaymentAsync(orderId, c);
                if (p is null) return null;
                if (p.AuthorizationId is null && p.PayPalOrderId is not null)
                {
                    var found = await _paypal.FindAuthorizationAsync(p.PayPalOrderId, c);
                    if (found is not null)
                    {
                        ApplyAuthorization(p, found);
                        (await LoadOrderAsync(orderId, null, c)).SetStatus(OrderStatus.Authorized);
                        await _db.SaveChangesAsync(c);
                    }
                }
                return p.AuthorizationId is null ? null : p;
            },
            async c =>
            {
                _db.ChangeTracker.Clear();
                var o = await LoadOrderAsync(orderId, null, c);
                var p = await LoadPaymentAsync(orderId, c) ?? await CreatePaymentRowAsync(o, c);
                var total = o.Total();
                var attempt = p.AttemptCount;
                var requestId = $"eshop-order-{orderId}-{attempt}";

                try
                {
                    if (p.PayPalOrderId is null)
                    {
                        p.PayPalOrderId = await _paypal.CreateOrderAsync(requestId + "-c", total, _currency, $"eshop-order-{orderId}", c);
                        await _db.SaveChangesAsync(c);
                    }
                    var auth = await _paypal.AuthorizeAsync(requestId + "-a", p.PayPalOrderId, input.Card, vaultId, c);
                    ApplyAuthorization(p, auth);
                    o.SetStatus(OrderStatus.Authorized);
                    await _db.SaveChangesAsync(c);
                    _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrder}, authorization {Authorization} ({Status})",
                        orderId, p.PayPalOrderId, auth.AuthorizationId, auth.Status);
                }
                catch (PayPalException ex) when (ex.Failure is PayPalFailure.Rejected or PayPalFailure.ShopperActionRequired)
                {
                    // A definite refusal: the next attempt is a new intent and gets a new PayPal key.
                    p.AttemptCount++;
                    p.PayPalOrderId = null;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    throw;
                }
                return p;
            }, ct);

        return await GetOrderViewAsync(orderId, buyerId, ct);
    }

    private async Task<Payment> CreatePaymentRowAsync(Order order, CancellationToken ct)
    {
        var p = new Payment { OrderId = order.Id, BuyerId = order.BuyerId, Currency = _currency, Amount = order.Total() };
        _db.Payments.Add(p);
        try
        {
            await _db.SaveChangesAsync(ct);
            return p;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return await LoadPaymentAsync(order.Id, ct) ?? throw new InvalidOperationException("Payment row could not be created.");
        }
    }

    private static void ApplyAuthorization(Payment p, AuthorizationInfo a)
    {
        p.PayPalOrderId = a.PayPalOrderId;
        p.AuthorizationId = a.AuthorizationId;
        p.AuthorizationStatus = a.Status;
        p.AuthorizationCreatedAt = a.CreatedAt;
        p.AuthorizationExpiresAt = a.ExpiresAt;
        if (a.Brand is not null) p.PaymentMethodBrand = a.Brand;
        if (a.LastDigits is not null) p.PaymentMethodLastDigits = a.LastDigits;
    }

    // ============================================================================ fulfil (capture)

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        var payment = await LoadPaymentAsync(orderId, ct);
        if (payment?.AuthorizationId is null) throw new PaymentRuleException(409, "The order has not been paid; there is no authorization to capture.");
        if (payment.CaptureId is not null) return ToView(order, payment);
        if (order.Status == OrderStatus.Cancelled) throw new PaymentRuleException(409, "The order was cancelled; its authorization was released.");

        await _locks.Converge.Once($"capture:{orderId}",
            async c =>
            {
                _db.ChangeTracker.Clear();
                var p = await LoadPaymentAsync(orderId, c);
                if (p is null) return null;
                if (p.CaptureId is null && p.PayPalOrderId is not null)
                {
                    var found = await _paypal.FindCaptureAsync(p.PayPalOrderId, c);
                    if (found is not null) await ApplyCaptureAsync(orderId, p, found, c);
                }
                return p.CaptureId is null ? null : p;
            },
            async c =>
            {
                _db.ChangeTracker.Clear();
                var o = await LoadOrderAsync(orderId, null, c);
                var p = (await LoadPaymentAsync(orderId, c))!;
                if (o.Status == OrderStatus.Cancelled) throw new PaymentRuleException(409, "The order was cancelled; its authorization was released.");

                var state = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, c);
                if (state is null) throw NotRenewable(p, "PayPal no longer knows this authorization");
                if (state.Value.Status == "VOIDED") throw new PaymentRuleException(409, "The authorization was voided; the shopper must pay again.");
                p.AuthorizationStatus = state.Value.Status;
                p.AuthorizationExpiresAt = state.Value.ExpiresAt ?? p.AuthorizationExpiresAt;

                var renewed = false;
                if (p.AuthorizationExpiresAt is { } exp && exp <= _time.GetUtcNow())
                {
                    await RenewAsync(orderId, p, c);
                    renewed = true;
                }

                CaptureInfo cap;
                try
                {
                    cap = await _paypal.CaptureAsync($"eshop-order-{orderId}-capture-{p.AuthorizationId}", p.AuthorizationId!, p.Amount, p.Currency, c);
                }
                catch (PayPalException ex) when (!renewed && ex.Failure == PayPalFailure.Rejected
                                                 && ex.Issues.Any(i => i.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)))
                {
                    await RenewAsync(orderId, p, c);
                    cap = await _paypal.CaptureAsync($"eshop-order-{orderId}-capture-{p.AuthorizationId}", p.AuthorizationId!, p.Amount, p.Currency, c);
                }
                await ApplyCaptureAsync(orderId, p, cap, c);
                _logger.LogInformation("Order {OrderId} captured: capture {Capture} gross {Gross} fee {Fee} net {Net}",
                    orderId, cap.CaptureId, cap.Gross, cap.Fee, cap.Net);
                return p;
            }, ct);

        return await GetOrderViewAsync(orderId, null, ct);
    }

    private async Task RenewAsync(int orderId, Payment p, CancellationToken ct)
    {
        var created = p.AuthorizationCreatedAt;
        if (created is { } c0 && _time.GetUtcNow() - c0 > RenewalWindow + TimeSpan.FromDays(1))
            throw NotRenewable(p, "it is older than PayPal's renewal window");
        try
        {
            var key = $"eshop-order-{orderId}-reauth-{p.AuthorizationExpiresAt?.ToUnixTimeSeconds()}";
            var r = await _paypal.ReauthorizeAsync(key, p.AuthorizationId!, p.Amount, p.Currency, ct);
            p.AuthorizationId = r.AuthorizationId;
            p.AuthorizationStatus = r.Status;
            p.AuthorizationExpiresAt = r.ExpiresAt ?? p.AuthorizationExpiresAt;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId}: authorization renewed ({Authorization})", orderId, r.AuthorizationId);
        }
        catch (PayPalException ex) when (ex.Failure is PayPalFailure.Rejected or PayPalFailure.NotFound)
        {
            throw NotRenewable(p, ex.Message);
        }
    }

    private static PaymentRuleException NotRenewable(Payment p, string why) => new(409,
        $"The authorization on order {p.OrderId} expired{(p.AuthorizationExpiresAt is { } e ? $" on {e:u}" : "")} and cannot be renewed ({why}). " +
        "Cancel this order (POST /api/orders/{orderId}/cancel) and ask the shopper to place and pay a new order.");

    private async Task ApplyCaptureAsync(int orderId, Payment p, CaptureInfo cap, CancellationToken ct)
    {
        p.CaptureId = cap.CaptureId;
        p.CaptureStatus = cap.Status;
        p.CapturedAmount = cap.Gross;
        p.PayPalFee = cap.Fee;
        p.NetAmount = cap.Net;
        p.CapturedAt = cap.At ?? _time.GetUtcNow();
        p.AuthorizationStatus = "CAPTURED";
        var o = await LoadOrderAsync(orderId, null, ct);
        o.SetStatus(OrderStatus.Fulfilled);
        await _db.SaveChangesAsync(ct);
    }

    // ============================================================================ cancel (void)

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        if (order.Status == OrderStatus.Cancelled) return await GetOrderViewAsync(orderId, null, ct);
        var payment = await LoadPaymentAsync(orderId, ct);
        if (payment?.CaptureId is not null || order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            throw new PaymentRuleException(409, "The order is already fulfilled; use a refund instead of a cancellation.");

        await _locks.Converge.Once($"void:{orderId}",
            async c =>
            {
                _db.ChangeTracker.Clear();
                var o = await LoadOrderAsync(orderId, null, c);
                return o.Status == OrderStatus.Cancelled ? o : null;
            },
            async c =>
            {
                _db.ChangeTracker.Clear();
                var o = await LoadOrderAsync(orderId, null, c);
                var p = await LoadPaymentAsync(orderId, c);
                if (p?.CaptureId is not null) throw new PaymentRuleException(409, "The order is already fulfilled; use a refund instead of a cancellation.");
                if (p?.AuthorizationId is not null)
                {
                    var state = await _paypal.GetAuthorizationAsync(p.AuthorizationId, c);
                    if (state is not null && state.Value.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                        throw new PaymentRuleException(409, "PayPal reports this authorization as captured; use a refund instead of a cancellation.");
                    if (state is not null && state.Value.Status != "VOIDED")
                        await _paypal.VoidAsync($"eshop-order-{orderId}-void-{p.AuthorizationId}", p.AuthorizationId, c);
                    p.AuthorizationStatus = "VOIDED";
                }
                o.SetStatus(OrderStatus.Cancelled);
                await _db.SaveChangesAsync(c);
                _logger.LogInformation("Order {OrderId} cancelled; held funds released", orderId);
                return o;
            }, ct);

        return await GetOrderViewAsync(orderId, null, ct);
    }

    // ============================================================================ refunds

    public async Task<RefundResult> RefundAsync(string buyerId, int orderId, decimal? amount, string idempotencyKey, CancellationToken ct)
    {
        if (!KeyPattern.IsMatch(idempotencyKey ?? ""))
            throw new PaymentRuleException(400, "idempotencyKey is required (1-64 characters: letters, digits, '_', '.', ':', '-').");
        if (amount is <= 0) throw new PaymentRuleException(400, "amount must be positive.");
        if (amount is { } a0 && decimal.Round(a0, 2) != a0) throw new PaymentRuleException(400, "amount cannot have more than 2 decimals.");

        var order = await LoadOrderAsync(orderId, buyerId, ct);
        var payment0 = await LoadPaymentAsync(orderId, ct);
        if (payment0?.CaptureId is null) throw new PaymentRuleException(409, "The order has not been fulfilled (captured); there is nothing to refund. Cancel it instead.");

        var customId = "eshop-refund-" + Hash(orderId + ":" + idempotencyKey)[..40];
        var refund = await _locks.Converge.Once($"refund:{orderId}:{idempotencyKey}",
            async c =>
            {
                _db.ChangeTracker.Clear();
                var p = await LoadPaymentAsync(orderId, c);
                var local = p!.Refunds.FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);
                if (local is not null) return local;
                if (p.PayPalOrderId is null) return null;
                var found = await _paypal.FindRefundAsync(p.PayPalOrderId, customId, c);
                return found is null ? null : await SaveRefundAsync(orderId, p, idempotencyKey, found, c);
            },
            async c =>
            {
                // distinct keys on one order must not each pass the "remaining" check at the same time
                var gate = _locks.ForOrder(orderId);
                await gate.WaitAsync(c);
                try
                {
                    _db.ChangeTracker.Clear();
                    var p = (await LoadPaymentAsync(orderId, c))!;
                    var remaining = Remaining(p);
                    var requested = amount ?? remaining;
                    if (requested <= 0) throw new PaymentRuleException(422, "The captured amount has already been refunded in full.");
                    if (requested > remaining)
                        throw new PaymentRuleException(422, $"Refund of {requested:0.00} exceeds the refundable amount {remaining:0.00} ({p.Currency}).");
                    var info = await _paypal.RefundAsync($"eshop-refund-{orderId}-{customId[^24..]}", p.CaptureId!, customId, requested, p.Currency, c);
                    _logger.LogInformation("Order {OrderId} refund {Refund} of {Amount} ({Status})", orderId, info.RefundId, info.Amount, info.Status);
                    return await SaveRefundAsync(orderId, p, idempotencyKey, info, c);
                }
                finally
                {
                    gate.Release();
                }
            }, ct);

        return new RefundResult(refund.PayPalRefundId ?? "", refund.Status, refund.Amount, payment0.Currency, orderId);
    }

    private static decimal Remaining(Payment p) =>
        (p.CapturedAmount ?? 0m) - p.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);

    private async Task<PaymentRefund> SaveRefundAsync(int orderId, Payment p, string key, RefundInfo info, CancellationToken ct)
    {
        var row = new PaymentRefund
        {
            PaymentId = p.Id, IdempotencyKey = key, PayPalRefundId = info.RefundId, Status = info.Status,
            Amount = info.Amount, CreatedAt = _time.GetUtcNow()
        };
        p.Refunds.Add(row);
        var o = await LoadOrderAsync(orderId, null, ct);
        o.SetStatus(Remaining(p) <= 0 ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        await _db.SaveChangesAsync(ct);
        return row;
    }

    // ============================================================================ saved cards

    public async Task<SavedCardView> SaveCardAsync(string buyerId, CardInput card, string? clientKey, CancellationToken ct)
    {
        ValidateCard(card);
        if (clientKey is not null && !KeyPattern.IsMatch(clientKey))
            throw new PaymentRuleException(400, "idempotencyKey must be 1-64 characters: letters, digits, '_', '.', ':', '-'.");
        var key = clientKey ?? Guid.NewGuid().ToString("N");
        var row = await _locks.Converge.Once($"vault:{buyerId}:{key}",
            async c => await _db.SavedPaymentMethods.AsNoTracking().FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.ClientKey == key, c),
            async c =>
            {
                var v = await _paypal.VaultCardAsync($"eshop-vault-{Hash(buyerId)[..16]}-{Hash(key)[..24]}", card, c);
                var m = new SavedPaymentMethod
                {
                    BuyerId = buyerId, ClientKey = key, VaultTokenId = v.TokenId, Brand = v.Brand ?? DetectBrand(card.Number),
                    LastDigits = v.LastDigits ?? card.Number[^4..], Expiry = v.Expiry ?? card.Expiry, NameOnCard = v.Name ?? card.Name,
                    CreatedAt = _time.GetUtcNow()
                };
                _db.SavedPaymentMethods.Add(m);
                await _db.SaveChangesAsync(c);
                return m;
            }, ct);
        return ToView(row);
    }

    public async Task<List<SavedCardView>> ListCardsAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.BuyerId == buyerId).OrderBy(m => m.Id).ToListAsync(ct)).Select(ToView).ToList();

    public async Task DeleteCardAsync(string buyerId, string paymentMethodId, CancellationToken ct)
    {
        var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.VaultTokenId == paymentMethodId, ct)
                  ?? throw new PaymentRuleException(404, "Saved payment method not found.");
        await _paypal.DeleteVaultTokenAsync(row.VaultTokenId, ct);
        _db.SavedPaymentMethods.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    // ============================================================================ helpers

    private async Task<Order> LoadOrderAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null || (buyerId is not null && order.BuyerId != buyerId)) throw new PaymentRuleException(404, "Order not found.");
        return order;
    }

    private Task<Payment?> LoadPaymentAsync(int orderId, CancellationToken ct) =>
        _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

    private static void ValidateCard(CardInput c)
    {
        if (string.IsNullOrWhiteSpace(c.Name)) throw new PaymentRuleException(400, "Card holder name is required.");
        if (!Regex.IsMatch(c.Number ?? "", "^[0-9]{13,19}$")) throw new PaymentRuleException(400, "Card number must be 13-19 digits without spaces.");
        if (!Regex.IsMatch(c.Expiry ?? "", "^[0-9]{4}-(0[1-9]|1[0-2])$")) throw new PaymentRuleException(400, "Card expiry must be formatted YYYY-MM.");
        if (c.SecurityCode is not null && !Regex.IsMatch(c.SecurityCode, "^[0-9]{3,4}$")) throw new PaymentRuleException(400, "Security code must be 3-4 digits.");
        if (c.BillingAddress is not null && !Regex.IsMatch(c.BillingAddress.CountryCode ?? "", "^[A-Za-z]{2}$"))
            throw new PaymentRuleException(400, "Billing address country code must be a 2-letter ISO code.");
    }

    private static string DetectBrand(string number) => number[0] switch { '4' => "VISA", '5' => "MASTERCARD", '3' => "AMEX", '6' => "DISCOVER", _ => "UNKNOWN" };

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    public static SavedCardView ToView(SavedPaymentMethod m) =>
        new(m.VaultTokenId, m.Brand, m.LastDigits, m.Expiry, m.NameOnCard, $"{m.Brand ?? "Card"} ending in {m.LastDigits}");

    public static OrderView ToView(Order o, Payment? p) => new(
        o.Id, o.Status.ToString(), o.OrderDate, o.Total(),
        o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        p is null ? null : new PaymentView(
            p.Currency, p.Amount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.CapturedAt,
            p.CapturedAmount is { } cap ? cap - p.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount) : null,
            p.PaymentMethodBrand, p.PaymentMethodLastDigits,
            p.Refunds.OrderBy(r => r.Id).Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt)).ToList()));
}

public sealed record SavedCardView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? NameOnCard, string Description);
public sealed record RefundResult(string RefundId, string Status, decimal Amount, string Currency, int OrderId);
public sealed record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public sealed record RefundView(string? RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);
public sealed record PaymentView(string Currency, decimal Amount, string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt, string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee,
    decimal? NetAmount, DateTimeOffset? CapturedAt, decimal? RefundableAmount, string? CardBrand, string? CardLastDigits, IReadOnlyList<RefundView> Refunds);
public sealed record OrderView(int OrderId, string Status, DateTimeOffset OrderDate, decimal Total, IReadOnlyList<OrderItemView> Items, PaymentView? Payment);
