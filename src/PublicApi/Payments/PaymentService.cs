using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using OrderStatus = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.OrderStatus;
using Address = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;
using EOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using POrder = PayPalServerSdk.Models.Order;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Order placement and the money flow: authorize, capture, void, refund. PayPal's records settle every repeat.</summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxAuthorizationAge = TimeSpan.FromDays(30);
    private static readonly Regex KeyPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly Converge _converge;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalGateway paypal, Converge converge, IOptions<PayPalOptions> options, ILogger<PaymentService> log)
    {
        _db = db; _paypal = paypal; _converge = converge; _options = options.Value; _log = log;
    }

    // ===================== Orders =====================

    public async Task<OrderDto> PlaceOrderAsync(string user, PlaceOrderRequest request)
    {
        if (request.Items is not { Count: > 0 })
            throw new PaymentProblem(422, "empty_order", "An order needs at least one item.");
        if (request.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentProblem(422, "invalid_quantity", "Quantities must be between 1 and 1000.");

        var wanted = request.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync();
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentProblem(422, "unknown_catalog_item", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrWhiteSpace(c.PictureUri) ? "/images/none.png" : c.PictureUri),
            c.Price, wanted[c.Id])).ToList();
        var a = request.ShipToAddress;
        var address = new Address(a?.Street ?? "n/a", a?.City ?? "n/a", a?.State ?? "", a?.Country ?? "n/a", a?.ZipCode ?? "n/a");
        var order = new EOrder(user, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync();
        return ToDto(order, null);
    }

    public async Task<IReadOnlyList<OrderDto>> MyOrdersAsync(string user)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == user).OrderByDescending(o => o.Id).ToListAsync();
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId);
        return orders.Select(o => ToDto(o, payments.GetValueOrDefault(o.Id))).ToList();
    }

    private async Task<EOrder> LoadOrderAsync(int orderId, string? owner)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId);
        // An order that is not the caller's is indistinguishable from one that does not exist.
        if (order is null || (owner is not null && order.BuyerId != owner))
            throw new PaymentProblem(404, "order_not_found", "Order not found.");
        return order;
    }

    private async Task<OrderDto> ViewAsync(int orderId)
    {
        _db.ChangeTracker.Clear();
        var order = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).FirstAsync(o => o.Id == orderId);
        var payment = await _db.Payments.AsNoTracking().Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId);
        return ToDto(order, payment);
    }

    // ===================== Pay (authorize) =====================

    public async Task<OrderDto> PayAsync(string user, int orderId, PayRequest request)
    {
        var order = await LoadOrderAsync(orderId, user);
        if (order.Status != OrderStatus.AwaitingPayment && order.Status != OrderStatus.Authorized)
            throw new PaymentProblem(409, "order_not_payable", $"Order is {order.Status} and can no longer be paid.");

        var hasCard = request.Card is not null;
        var hasSaved = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
        if (hasCard == hasSaved)
            throw new PaymentProblem(422, "payment_source_required", "Provide either card details or a paymentMethodId, not both and not neither.");

        CardRequest card;
        if (hasSaved)
        {
            var saved = await _db.SavedPaymentMethods.AsNoTracking()
                .FirstOrDefaultAsync(m => m.OwnerId == user && m.PayPalTokenId == request.PaymentMethodId);
            if (saved is null) throw new PaymentProblem(404, "payment_method_not_found", "Saved card not found.");
            card = new CardRequest { VaultId = saved.PayPalTokenId };
        }
        else
        {
            card = ToCardRequest(ValidateCard(request.Card!));
        }

        var expected = Math.Round(order.Total(), 2);
        if (expected <= 0) throw new PaymentProblem(422, "nothing_to_pay", "The order total is zero.");
        var currency = _options.Currency;

        await _converge.Once($"pay-{orderId}", () => FindAuthorizationAsync(orderId), () => AuthorizeAsync(orderId, user, expected, currency, card));
        return await ViewAsync(orderId);
    }

    private async Task<Payment?> FindAuthorizationAsync(int orderId)
    {
        _db.ChangeTracker.Clear();
        var p = await _db.Payments.FirstOrDefaultAsync(x => x.OrderId == orderId);
        if (p is null) return null;
        if (IsLive(p.AuthorizationStatus) && p.AuthorizationId is not null) return p;
        if (p.PayPalOrderId is null) return null;
        // A previous attempt may have been authorized at PayPal without us recording it (dropped call, restart).
        var existing = await _paypal.GetOrderAsync(p.PayPalOrderId);
        var auth = FirstAuthorization(existing);
        if (auth is null || !IsLive(auth.Status?.Value) || !AmountMatches(auth.Amount, p.ExpectedAmount, p.Currency)) return null;
        await RecordAuthorizationAsync(p, auth, null);
        return p;
    }

    private async Task<Payment> AuthorizeAsync(int orderId, string user, decimal expected, string currency, CardRequest card)
    {
        _db.ChangeTracker.Clear();
        var payment = await _db.Payments.FirstOrDefaultAsync(x => x.OrderId == orderId);
        if (payment is null)
        {
            payment = new Payment { OrderId = orderId, BuyerId = user, Currency = currency, ExpectedAmount = expected };
            _db.Payments.Add(payment);
            await _db.SaveChangesAsync();
        }
        else if (payment.ExpectedAmount != expected || payment.Currency != currency)
        {
            throw new PaymentProblem(409, "amount_changed", "The order total no longer matches the payment record.");
        }

        var attempt = payment.AuthAttempt;
        if (payment.PayPalOrderId is null)
        {
            var created = await _paypal.CreateOrderAsync($"co-{payment.Reference}-{attempt}", orderId.ToString(CultureInfo.InvariantCulture), currency, expected);
            if (created.Id is null) throw new PaymentProblem(502, "paypal_bad_response", "PayPal did not return an order id.");
            ThrowIfPayerAction(created.Status, created.Links);
            payment.PayPalOrderId = created.Id;
            payment.PayPalOrderStatus = created.Status?.Value;
            await _db.SaveChangesAsync();
        }

        OrderAuthorizeResponse response;
        try
        {
            response = await _paypal.AuthorizeOrderAsync(payment.PayPalOrderId!, $"au-{payment.Reference}-{attempt}", card);
        }
        catch (PayPalException ex) when (ex.IsClientRefusal)
        {
            // Already authorized (a repeat) or genuinely refused? PayPal's record decides.
            var existing = await TryGetOrderAsync(payment.PayPalOrderId!);
            var auth = existing is null ? null : FirstAuthorization(existing);
            if (auth is not null && IsLive(auth.Status?.Value) && AmountMatches(auth.Amount, expected, currency))
            {
                await RecordAuthorizationAsync(payment, auth, null);
                return payment;
            }
            await ResetAfterDeclineAsync(payment);
            throw;
        }

        ThrowIfPayerAction(response.Status, response.Links, response.PaymentSource?.Card?.AuthenticationResult);
        var authorization = response.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (authorization is null || !IsLive(authorization.Status?.Value))
        {
            await ResetAfterDeclineAsync(payment);
            throw new PaymentProblem(402, "payment_declined", "The card was not authorized.");
        }

        var held = PayPalGateway.Parse(authorization.Amount?.Value);
        if (held != expected || !string.Equals(authorization.Amount?.CurrencyCode, currency, StringComparison.OrdinalIgnoreCase))
        {
            _log.LogError("Authorized amount mismatch for order {OrderId}; voiding authorization {AuthId}", orderId, authorization.Id);
            if (authorization.Id is not null)
            {
                try { await _paypal.VoidAsync(authorization.Id, $"vm-{payment.Reference}-{attempt}"); } catch (PayPalException) { }
            }
            await ResetAfterDeclineAsync(payment);
            throw new PaymentProblem(502, "amount_mismatch", "PayPal held a different amount than the order total; the hold was released.");
        }

        var card0 = response.PaymentSource?.Card;
        await RecordAuthorizationAsync(payment, authorization, card0 is null ? null : $"{card0.Brand?.Value ?? "Card"} ending {card0.LastDigits}");
        return payment;
    }

    private async Task<POrder?> TryGetOrderAsync(string id)
    {
        try { return await _paypal.GetOrderAsync(id); } catch (PayPalException) { return null; }
    }

    private async Task ResetAfterDeclineAsync(Payment p)
    {
        p.AuthAttempt++;
        p.PayPalOrderId = null;
        p.PayPalOrderStatus = null;
        await _db.SaveChangesAsync();
    }

    private async Task RecordAuthorizationAsync(Payment p, AuthorizationWithAdditionalData a, string? cardDescription)
    {
        _log.LogInformation("Order {OrderId}: PayPal authorization {AuthId} status {Status}", p.OrderId, a.Id, a.Status?.Value);
        p.AuthorizationId = a.Id;
        p.AuthorizationStatus = a.Status?.Value;
        p.AuthorizedAmount = PayPalGateway.Parse(a.Amount?.Value);
        p.AuthorizedAt ??= ParseTime(a.CreateTime) ?? DateTimeOffset.UtcNow;
        p.AuthorizationExpiresAt = ParseTime(a.ExpirationTime);
        if (cardDescription is not null) p.CardDescription = cardDescription;
        var order = await _db.Orders.FirstAsync(o => o.Id == p.OrderId);
        if (order.Status == OrderStatus.AwaitingPayment) order.SetStatus(OrderStatus.Authorized);
        await _db.SaveChangesAsync();
    }

    private static AuthorizationWithAdditionalData? FirstAuthorization(POrder o) =>
        o.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();

    private static bool AmountMatches(Money? m, decimal expected, string currency) =>
        PayPalGateway.Parse(m?.Value) == expected && string.Equals(m?.CurrencyCode, currency, StringComparison.OrdinalIgnoreCase);

    private static bool IsLive(string? status) =>
        status is not null && status != "DENIED" && status != "VOIDED";

    private static void ThrowIfPayerAction(PayPalServerSdk.Models.Enums.OrderStatus? status, IReadOnlyList<LinkDescription>? links, AuthenticationResponse? auth = null)
    {
        var action = status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired
                     || links?.Any(l => l.Rel is not null && l.Rel.Contains("payer-action", StringComparison.OrdinalIgnoreCase)) == true;
        if (action)
            throw new PaymentProblem(422, "payer_approval_required",
                "PayPal requires the shopper to approve this payment in a browser. Browser approval is not supported by this API.");
    }

    // ===================== Fulfil (capture) =====================

    public async Task<OrderDto> FulfilAsync(int orderId)
    {
        var order = await LoadOrderAsync(orderId, null);
        if (order.Status is OrderStatus.Cancelled)
            throw new PaymentProblem(409, "order_cancelled", "The order was cancelled and cannot be fulfilled.");
        await _converge.Once($"fulfil-{orderId}", () => FindCaptureAsync(orderId), () => CaptureAsync(orderId));
        return await ViewAsync(orderId);
    }

    private async Task<Payment?> FindCaptureAsync(int orderId)
    {
        _db.ChangeTracker.Clear();
        var p = await _db.Payments.FirstOrDefaultAsync(x => x.OrderId == orderId);
        if (p is null) return null;
        if (p.CaptureId is not null) return p;
        if (p.AuthorizationId is null) return null;
        var auth = await _paypal.GetAuthorizationAsync(p.AuthorizationId);
        if (auth.Status?.Value is not ("CAPTURED" or "PARTIALLY_CAPTURED")) return null;
        // Captured at PayPal but never recorded here (dropped response / restart): adopt PayPal's capture.
        var po = await _paypal.GetOrderAsync(p.PayPalOrderId!);
        var capture = po.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault();
        if (capture?.Id is null) return null;
        var detail = await _paypal.GetCaptureAsync(capture.Id);
        await RecordCaptureAsync(p, detail);
        return p;
    }

    private async Task<Payment> CaptureAsync(int orderId)
    {
        _db.ChangeTracker.Clear();
        var p = await _db.Payments.FirstOrDefaultAsync(x => x.OrderId == orderId);
        if (p?.AuthorizationId is null)
            throw new PaymentProblem(409, "not_authorized", "The order has no authorized payment to capture.");

        var live = await _paypal.GetAuthorizationAsync(p.AuthorizationId);
        var status = live.Status?.Value;
        if (status is "VOIDED" or "DENIED")
            throw new PaymentProblem(409, "authorization_not_usable",
                $"Authorization {p.AuthorizationId} is {status}. Cancel the order; the shopper must pay again.");

        var now = DateTimeOffset.UtcNow;
        var originalAt = p.AuthorizedAt ?? ParseTime(live.CreateTime) ?? now;
        var reauthorized = false;
        if (now - originalAt > HonorPeriod)
        {
            await ReauthorizeAsync(p, originalAt, now);
            reauthorized = true;
        }

        CapturedPayment captured;
        try
        {
            captured = await _paypal.CaptureAsync(p.AuthorizationId!, $"cp-{p.Reference}", p.Currency, p.ExpectedAmount);
        }
        catch (PayPalException ex) when (ex.IsClientRefusal && !reauthorized && ex.Status is 409 or 422)
        {
            // The hold may have lapsed earlier than the clock says: renew once and try again.
            await ReauthorizeAsync(p, originalAt, now);
            captured = await _paypal.CaptureAsync(p.AuthorizationId!, $"cp-{p.Reference}", p.Currency, p.ExpectedAmount);
        }
        await RecordCaptureAsync(p, captured);
        return p;
    }

    private async Task ReauthorizeAsync(Payment p, DateTimeOffset originalAt, DateTimeOffset now)
    {
        if (now - originalAt >= MaxAuthorizationAge)
            throw new PaymentProblem(409, "authorization_not_renewable",
                $"The authorization {p.AuthorizationId} for order {p.OrderId} is older than 30 days and can no longer be renewed. " +
                "Cancel the order and ask the shopper to pay again.");
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(p.AuthorizationId!, $"ra-{p.Reference}-{p.ReauthorizationCount}");
            p.ReauthorizationCount++;
            p.AuthorizationId = renewed.Id ?? p.AuthorizationId;
            p.AuthorizationStatus = renewed.Status?.Value ?? p.AuthorizationStatus;
            p.AuthorizationExpiresAt = ParseTime(renewed.ExpirationTime) ?? p.AuthorizationExpiresAt;
            await _db.SaveChangesAsync();
        }
        catch (PayPalException ex) when (ex.IsClientRefusal)
        {
            throw new PaymentProblem(409, "authorization_not_renewable",
                $"The authorization {p.AuthorizationId} for order {p.OrderId} expired and PayPal refused to renew it " +
                $"({ex.Issue ?? ex.Name ?? "no reason given"}, PayPal debug id {ex.DebugId ?? "n/a"}). " +
                "Cancel the order and ask the shopper to pay again.");
        }
    }

    private async Task RecordCaptureAsync(Payment p, CapturedPayment c)
    {
        var breakdown = c.SellerReceivableBreakdown;
        if (breakdown is null && c.Id is not null)
        {
            try { breakdown = (await _paypal.GetCaptureAsync(c.Id)).SellerReceivableBreakdown; } catch (PayPalException) { }
        }
        _log.LogInformation("Order {OrderId}: PayPal capture {CaptureId} status {Status}", p.OrderId, c.Id, c.Status?.Value);
        p.CaptureId = c.Id;
        p.CaptureStatus = c.Status?.Value;
        p.CapturedAmount = PayPalGateway.Parse(c.Amount?.Value);
        p.PayPalFee = PayPalGateway.Parse(breakdown?.PaypalFee?.Value);
        p.NetAmount = PayPalGateway.Parse(breakdown?.NetAmount?.Value);
        p.CapturedAt = ParseTime(c.CreateTime) ?? DateTimeOffset.UtcNow;
        p.AuthorizationStatus = "CAPTURED";
        var order = await _db.Orders.FirstAsync(o => o.Id == p.OrderId);
        if (order.Status is OrderStatus.AwaitingPayment or OrderStatus.Authorized) order.SetStatus(OrderStatus.Fulfilled);
        await _db.SaveChangesAsync();
    }

    // ===================== Cancel (void) =====================

    public async Task<OrderDto> CancelAsync(int orderId)
    {
        await LoadOrderAsync(orderId, null);
        await _converge.Once($"cancel-{orderId}", () => FindCancelledAsync(orderId), () => VoidAsync(orderId));
        return await ViewAsync(orderId);
    }

    private async Task<Payment?> FindCancelledAsync(int orderId)
    {
        _db.ChangeTracker.Clear();
        var order = await _db.Orders.FirstAsync(o => o.Id == orderId);
        var p = await _db.Payments.FirstOrDefaultAsync(x => x.OrderId == orderId);
        if (order.Status == OrderStatus.Cancelled) return p ?? new Payment { OrderId = orderId };
        if (p?.AuthorizationId is null || p.CaptureId is not null) return null;
        var auth = await _paypal.GetAuthorizationAsync(p.AuthorizationId);
        if (auth.Status?.Value != "VOIDED") return null;
        p.AuthorizationStatus = "VOIDED";
        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync();
        return p;
    }

    private async Task<Payment> VoidAsync(int orderId)
    {
        _db.ChangeTracker.Clear();
        var order = await _db.Orders.FirstAsync(o => o.Id == orderId);
        var p = await _db.Payments.FirstOrDefaultAsync(x => x.OrderId == orderId);
        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded || p?.CaptureId is not null)
            throw new PaymentProblem(409, "already_fulfilled", "The order was fulfilled; money has moved. Use a refund instead of a cancel.");

        if (p?.AuthorizationId is not null && IsLive(p.AuthorizationStatus))
        {
            await _paypal.VoidAsync(p.AuthorizationId, $"vd-{p.Reference}");
            p.AuthorizationStatus = "VOIDED";
        }
        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync();
        return p ?? new Payment { OrderId = orderId };
    }

    // ===================== Refunds =====================

    public async Task<(OrderDto Order, RefundDto Refund)> RefundAsync(string user, int orderId, RefundRequestDto request)
    {
        await LoadOrderAsync(orderId, user);
        var key = request.IdempotencyKey?.Trim();
        if (key is null || !KeyPattern.IsMatch(key))
            throw new PaymentProblem(422, "idempotency_key_required", "idempotencyKey is required: 1-64 characters from A-Z a-z 0-9 _ -.");
        if (request.Amount is { } a && (a <= 0 || a != Math.Round(a, 2)))
            throw new PaymentProblem(422, "invalid_amount", "Refund amount must be positive with at most 2 decimals.");

        // One lock per order so concurrent refunds under different keys cannot jointly exceed the capture.
        var refund = await _converge.Once($"refund-{orderId}", () => FindRefundAsync(orderId, key, request.Amount), () => RefundWriteAsync(orderId, key, request.Amount));
        return (await ViewAsync(orderId), ToRefundDto(refund));
    }

    private async Task<PaymentRefund?> FindRefundAsync(int orderId, string key, decimal? amount)
    {
        _db.ChangeTracker.Clear();
        var p = await _db.Payments.Include(x => x.Refunds).FirstOrDefaultAsync(x => x.OrderId == orderId);
        var existing = p?.Refunds.FirstOrDefault(r => r.CallerKey == key);
        if (existing is null) return null;
        if (amount is { } a && a != existing.Amount)
            throw new PaymentProblem(409, "idempotency_key_reused", "That idempotencyKey was already used for a different refund amount.");
        return existing;
    }

    private async Task<PaymentRefund> RefundWriteAsync(int orderId, string key, decimal? requested)
    {
        _db.ChangeTracker.Clear();
        var p = await _db.Payments.Include(x => x.Refunds).FirstOrDefaultAsync(x => x.OrderId == orderId);
        if (p?.CaptureId is null || p.CapturedAmount is null)
            throw new PaymentProblem(409, "not_captured", "The order has not been fulfilled, so there is nothing to refund. Cancel it instead.");

        var refunded = p.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
        var remaining = p.CapturedAmount.Value - refunded;
        var amount = requested ?? remaining;
        if (remaining <= 0 || amount > remaining || amount <= 0)
            throw new PaymentProblem(422, "refund_exceeds_captured",
                $"Only {remaining.ToString("0.00", CultureInfo.InvariantCulture)} {p.Currency} of the captured payment is still refundable.");

        var refund = await _paypal.RefundAsync(p.CaptureId, $"rf-{p.Reference}-{key}", key, p.Currency, amount);
        if (refund.Id is null) throw new PaymentProblem(502, "paypal_bad_response", "PayPal did not return a refund id.");
        var row = new PaymentRefund
        {
            PaymentId = p.Id, CallerKey = key, PayPalRefundId = refund.Id, Status = refund.Status?.Value ?? "PENDING",
            Amount = PayPalGateway.Parse(refund.Amount?.Value) ?? amount
        };
        _db.PaymentRefunds.Add(row);
        var order = await _db.Orders.FirstAsync(o => o.Id == orderId);
        var totalRefunded = refunded + (row.Status is "FAILED" or "CANCELLED" ? 0 : row.Amount);
        order.SetStatus(totalRefunded >= p.CapturedAmount.Value ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        await _db.SaveChangesAsync();
        return row;
    }

    // ===================== helpers =====================

    private static CardInput ValidateCard(CardInput c)
    {
        var digits = new string((c.Number ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length is < 12 or > 19) throw new PaymentProblem(422, "invalid_card", "Card number is invalid.");
        if (string.IsNullOrWhiteSpace(c.SecurityCode)) throw new PaymentProblem(422, "invalid_card", "securityCode is required.");
        c.Number = digits;
        c.Expiry = NormalizeExpiry(c.Expiry);
        return c;
    }

    public static string NormalizeExpiry(string? raw)
    {
        var s = (raw ?? "").Trim();
        var m = Regex.Match(s, @"^(\d{4})-(\d{2})$");
        if (m.Success) return s;
        m = Regex.Match(s, @"^(\d{1,2})\s*/\s*(\d{2}|\d{4})$");
        if (m.Success)
        {
            var year = m.Groups[2].Value.Length == 2 ? "20" + m.Groups[2].Value : m.Groups[2].Value;
            return $"{year}-{int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture):00}";
        }
        throw new PaymentProblem(422, "invalid_card", "expiry must look like 2030-12 or 12/30.");
    }

    internal static CardRequest ToCardRequest(CardInput c) => new()
    {
        Name = c.Name,
        Number = c.Number,
        Expiry = c.Expiry,
        SecurityCode = c.SecurityCode,
        BillingAddress = ToAddress(c.BillingAddress)
    };

    internal static PayPalServerSdk.Models.Address? ToAddress(BillingAddressDto? b) =>
        b is null || string.IsNullOrWhiteSpace(b.CountryCode) ? null : new PayPalServerSdk.Models.Address
        {
            AddressLine1 = b.AddressLine1, AddressLine2 = b.AddressLine2, AdminArea2 = b.City, AdminArea1 = b.State,
            PostalCode = b.PostalCode, CountryCode = b.CountryCode
        };

    internal static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private OrderDto ToDto(EOrder o, Payment? p) => new(
        o.Id, o.Status.ToString(), o.OrderDate, Math.Round(o.Total(), 2), p?.Currency ?? _options.Currency,
        o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        p is null ? null : ToPaymentDto(p));

    internal static PaymentDto ToPaymentDto(Payment p)
    {
        var refunded = p.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
        var refundable = p.CapturedAmount is { } c ? Math.Max(0, c - refunded) : 0;
        return new PaymentDto(p.Currency, p.ExpectedAmount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount,
            p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, refunded, refundable, p.CardDescription,
            p.Refunds.OrderBy(r => r.Id).Select(ToRefundDto).ToList());
    }

    private static RefundDto ToRefundDto(PaymentRefund r) => new(r.PayPalRefundId, r.Status, r.Amount, r.CallerKey, r.CreatedAt);
}
