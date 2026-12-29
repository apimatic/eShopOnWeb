using System;
using System.Collections.Generic;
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

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Order placement and the money movement around it: authorize (pay) -> capture (fulfil) / void (cancel) -> refund.
/// Every state-changing call runs under a per-order turn, reads the stored state first, and sends each PayPal
/// write once; a repeat is answered from the stored record.
/// </summary>
public sealed class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(90);
    private static readonly string[] NoDecimalCurrencies = ["JPY", "HUF", "TWD"];

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PayPalSettings _settings;
    private readonly Turns _turns;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalGateway paypal, PayPalSettings settings, Turns turns, ILogger<PaymentService> log)
    {
        _db = db;
        _paypal = paypal;
        _settings = settings;
        _turns = turns;
        _log = log;
    }

    // ------------------------------------------------------------------ place order

    public async Task<OrderView> CreateOrderAsync(string buyerId, CreateOrderBody? body, CancellationToken ct)
    {
        if (body?.Items is null || body.Items.Count == 0) throw PaymentException.Invalid("items must contain at least one line.");
        var ship = body.ShipToAddress;
        if (ship is null || string.IsNullOrWhiteSpace(ship.Street) || string.IsNullOrWhiteSpace(ship.City)
            || string.IsNullOrWhiteSpace(ship.Country) || string.IsNullOrWhiteSpace(ship.ZipCode))
            throw PaymentException.Invalid("shipToAddress needs street, city, country and zipCode.");

        var lines = new Dictionary<int, int>();
        foreach (var l in body.Items)
        {
            if (l.Quantity is < 1 or > 1000) throw PaymentException.Invalid("quantity must be between 1 and 1000.");
            lines[l.CatalogItemId] = lines.GetValueOrDefault(l.CatalogItemId) + l.Quantity;
        }

        var ids = lines.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0) throw PaymentException.Invalid($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name.Length > 50 ? c.Name[..50] : c.Name, string.IsNullOrEmpty(c.PictureUri) ? "-" : c.PictureUri),
            c.Price, lines[c.Id])).ToList();
        var order = new Order(buyerId, new Address(ship.Street!, ship.City!, ship.State ?? "", ship.Country!, ship.ZipCode!), items);
        EnsurePayable(order.Total());

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        var payment = NewPayment(order, buyerId);
        _db.OrderPayments.Add(payment);
        await _db.SaveChangesAsync(ct);
        return ToView(order, payment);
    }

    // ------------------------------------------------------------------ pay = authorize (hold, no capture)

    public Task<OrderView> PayAsync(string buyerId, int orderId, PayBody? body)
        => _turns.TakeAsync(Key(orderId), async () =>
        {
            using var cts = new CancellationTokenSource(WriteBudget);
            var ct = cts.Token;
            var (order, pay) = await LoadAsync(orderId, buyerId, ct);

            // A repeat (double click, retried request): already holding or past the hold -> the stored state is the answer.
            if (pay.Status is PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
                return ToView(order, pay);
            if (pay.Status == PaymentStatus.Voided) throw PaymentException.Conflict("This order was cancelled and cannot be paid.");

            if (body is null || (body.Card is null) == (body.SavedPaymentMethodId is null))
                throw PaymentException.Invalid("Provide either card details or savedPaymentMethodId.");

            var total = order.Total();
            EnsurePayable(total);
            pay.Amount = total;
            pay.Currency = _settings.Currency;

            CardInput? card = null;
            string? vaultId = null;
            SavedPaymentMethod? saved = null;
            if (body.SavedPaymentMethodId is { } smId)
            {
                saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.Id == smId && s.OwnerId == buyerId && s.DeletedAt == null, ct)
                    ?? throw PaymentException.NotFound("Saved payment method");
                vaultId = saved.VaultId;
            }
            else
            {
                card = CardValidation.Validate(body.Card);
            }

            AuthorizationResult result;
            try
            {
                result = await _paypal.AuthorizeCardAsync(order.Id, pay.RequestSalt, pay.Attempt, PayPalGateway.FormatMoney(total), pay.Currency, card, vaultId, ct);
            }
            catch (PaymentException ex)
            {
                if (!ex.OutcomeUnknown)
                {
                    // Definitive refusal: the next attempt must carry a fresh PayPal-Request-Id.
                    pay.Attempt++;
                    pay.LastError = Trim(ex.Message);
                    Touch(pay);
                    await _db.SaveChangesAsync(CancellationToken.None);
                }
                throw;
            }

            pay.PayPalOrderId = result.PayPalOrderId;
            pay.PayPalOrderStatus = result.OrderStatus;
            if (result.ChallengeRequired)
            {
                pay.Status = PaymentStatus.ChallengeRequired;
                pay.Attempt++;
                pay.LastError = "PayPal requires the shopper to approve this payment in a browser.";
                Touch(pay);
                await _db.SaveChangesAsync(CancellationToken.None);
                _log.LogWarning("Order {OrderId}: PayPal requested payer approval; no approval flow is supported.", orderId);
                throw PaymentException.Invalid("PayPal requires the shopper to approve this payment in a browser (payer-action challenge). This API does not support an approval round-trip.");
            }

            if (result.AuthorizationId is null || !string.Equals(result.AuthorizationStatus, "CREATED", StringComparison.OrdinalIgnoreCase))
            {
                pay.Attempt++;
                pay.LastError = Trim($"PayPal did not grant the authorization (status {result.AuthorizationStatus ?? "none"}).");
                Touch(pay);
                await _db.SaveChangesAsync(CancellationToken.None);
                throw PaymentException.Invalid(pay.LastError);
            }

            if (result.Amount is { } held && held != total)
                _log.LogError("Order {OrderId}: PayPal holds {Held} but the order total is {Total}.", orderId, held, total);

            pay.Status = PaymentStatus.Authorized;
            pay.AuthorizationId = result.AuthorizationId;
            pay.AuthorizationStatus = result.AuthorizationStatus;
            pay.AuthorizedAt = result.CreatedAt ?? DateTimeOffset.UtcNow;
            pay.AuthorizationExpiresAt = result.ExpiresAt;
            pay.SavedPaymentMethodId = saved?.Id;
            pay.CardBrand = result.Brand ?? saved?.Brand;
            pay.CardLastDigits = result.LastDigits ?? saved?.LastDigits;
            pay.LastError = null;
            Touch(pay);
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrder} authorization={Auth}", orderId, pay.PayPalOrderId, pay.AuthorizationId);
            return ToView(order, pay);
        });

    // ------------------------------------------------------------------ fulfil = capture (operator)

    public Task<OrderView> FulfilAsync(int orderId)
        => _turns.TakeAsync(Key(orderId), async () =>
        {
            using var cts = new CancellationTokenSource(WriteBudget);
            var ct = cts.Token;
            var (order, pay) = await LoadAsync(orderId, null, ct);

            if (pay.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
                return ToView(order, pay);
            if (pay.Status != PaymentStatus.Authorized || pay.AuthorizationId is null)
                throw PaymentException.Conflict($"Order {orderId} is '{pay.Status}'; only an order with an authorized payment can be fulfilled.");

            var money = PayPalGateway.FormatMoney(pay.Amount);
            var now = DateTimeOffset.UtcNow;

            var state = await _paypal.GetAuthorizationAsync(pay.AuthorizationId, ct);
            if (state.Status is "CAPTURED" or "PARTIALLY_CAPTURED" && pay.PayPalOrderId is not null)
            {
                // A capture happened that we never recorded (dropped connection): adopt it.
                var found = await _paypal.FindCaptureAsync(pay.PayPalOrderId, pay.Amount, ct);
                if (found is not null) return await RecordCaptureAsync(order, pay, found, ct);
            }
            if (state.Status is "VOIDED" or "DENIED")
                throw PaymentException.Conflict($"PayPal reports authorization {pay.AuthorizationId} as {state.Status}; it cannot be captured. Cancel this order and ask the shopper to pay again.");

            var expires = state.ExpiresAt ?? pay.AuthorizationExpiresAt;
            var created = state.CreatedAt ?? pay.AuthorizedAt ?? pay.CreatedAt;
            if (expires is { } exp && exp <= now)
                throw PaymentException.Conflict($"Authorization {pay.AuthorizationId} expired at {exp:u} and can no longer be renewed. Cancel the order and re-collect payment from the shopper (or create a new order).");

            var reauthorized = false;
            if (now - created >= HonorPeriod)
            {
                await ReauthorizeAsync(pay, money, ct);
                reauthorized = true;
            }

            CaptureResult capture;
            try
            {
                capture = await CaptureWithRecoveryAsync(pay, money, ct);
            }
            catch (PaymentException ex) when (!reauthorized && !ex.OutcomeUnknown && ex.StatusCode is 409 or 422)
            {
                // The hold may have gone stale in a way the dates did not show: renew once and try again.
                await ReauthorizeAsync(pay, money, ct);
                capture = await CaptureWithRecoveryAsync(pay, money, ct);
            }

            return await RecordCaptureAsync(order, pay, capture, ct);
        });

    private async Task ReauthorizeAsync(OrderPayment pay, string money, CancellationToken ct)
    {
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(pay.AuthorizationId!, $"eshop-reauth-{pay.RequestSalt}-{pay.ReauthorizationCount}", money, pay.Currency, ct);
            pay.AuthorizationId = renewed.Id;
            pay.AuthorizationStatus = renewed.Status ?? pay.AuthorizationStatus;
            pay.AuthorizedAt = DateTimeOffset.UtcNow;
            pay.AuthorizationExpiresAt = renewed.ExpiresAt ?? pay.AuthorizationExpiresAt;
            pay.ReauthorizationCount++;
            Touch(pay);
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogInformation("Order {OrderId}: authorization renewed -> {Auth}", pay.OrderId, pay.AuthorizationId);
        }
        catch (PaymentException ex) when (!ex.OutcomeUnknown)
        {
            throw PaymentException.Conflict(
                $"Authorization {pay.AuthorizationId} is stale and PayPal would not renew it ({ex.Message}{(ex.DebugId is null ? "" : " debug_id " + ex.DebugId)}). " +
                "Cancel this order and re-collect payment from the shopper (or create a new order).");
        }
    }

    private async Task<CaptureResult> CaptureWithRecoveryAsync(OrderPayment pay, string money, CancellationToken ct)
    {
        try
        {
            return await _paypal.CaptureAsync(pay.AuthorizationId!, $"eshop-capture-{pay.RequestSalt}-{pay.ReauthorizationCount}", money, pay.Currency, ct);
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown && pay.PayPalOrderId is not null)
        {
            var found = await _paypal.FindCaptureAsync(pay.PayPalOrderId, pay.Amount, ct);
            return found ?? throw ex;
        }
    }

    private async Task<OrderView> RecordCaptureAsync(Order order, OrderPayment pay, CaptureResult capture, CancellationToken ct)
    {
        if (capture.Status is "DECLINED" or "FAILED")
            throw PaymentException.Conflict($"PayPal declined the capture (status {capture.Status}).");

        if ((capture.Fee is null || capture.Net is null) && pay.PayPalOrderId is not null)
        {
            // The capture response may omit the breakdown; PayPal's order record carries it.
            var detail = await _paypal.GetCaptureFromOrderAsync(pay.PayPalOrderId, capture.Id, ct);
            if (detail is not null) capture = capture with { Fee = detail.Fee, Net = detail.Net, Status = detail.Status ?? capture.Status };
        }

        pay.Status = PaymentStatus.Captured;
        pay.AuthorizationStatus = "CAPTURED";
        pay.CaptureId = capture.Id;
        pay.CaptureStatus = capture.Status;
        pay.CapturedAmount = capture.Amount ?? pay.Amount;
        pay.PayPalFee = capture.Fee;
        pay.NetAmount = capture.Net;
        pay.CapturedAt = DateTimeOffset.UtcNow;
        pay.LastError = null;
        Touch(pay);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} captured: capture={Capture} status={Status}", pay.OrderId, pay.CaptureId, pay.CaptureStatus);
        return ToView(order, pay);
    }

    // ------------------------------------------------------------------ cancel = void (operator)

    public Task<OrderView> CancelAsync(int orderId)
        => _turns.TakeAsync(Key(orderId), async () =>
        {
            using var cts = new CancellationTokenSource(WriteBudget);
            var ct = cts.Token;
            var (order, pay) = await LoadAsync(orderId, null, ct);

            switch (pay.Status)
            {
                case PaymentStatus.Voided:
                    return ToView(order, pay);
                case PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                    throw PaymentException.Conflict("The order is already fulfilled and its money was taken; use the refunds endpoint instead.");
                case PaymentStatus.Authorized:
                    await _paypal.VoidAsync(pay.AuthorizationId!, $"eshop-void-{pay.RequestSalt}-{pay.ReauthorizationCount}", ct);
                    pay.AuthorizationStatus = "VOIDED";
                    break;
            }

            pay.Status = PaymentStatus.Voided;
            Touch(pay);
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogInformation("Order {OrderId} cancelled; authorization released.", orderId);
            return ToView(order, pay);
        });

    // ------------------------------------------------------------------ refunds

    public Task<(OrderView Order, RefundView Refund)> RefundAsync(string buyerId, int orderId, RefundBody? body)
        => _turns.TakeAsync(Key(orderId), async () =>
        {
            using var cts = new CancellationTokenSource(WriteBudget);
            var ct = cts.Token;
            var key = body?.IdempotencyKey?.Trim();
            if (string.IsNullOrEmpty(key) || key.Length > 100) throw PaymentException.Invalid("idempotencyKey is required (1-100 characters).");

            var (order, pay) = await LoadAsync(orderId, buyerId, ct);

            var existing = pay.Refunds.FirstOrDefault(r => r.CallerKey == key);
            if (existing is not null)
            {
                if (body!.Amount is { } a && a != existing.Amount)
                    throw PaymentException.Conflict("This idempotencyKey was already used for a different refund amount.");
                if (existing.Status is "Sending" or "Unknown")
                    existing = await SendRefundAsync(order, pay, existing, ct);
                return (ToView(order, pay), ToRefundView(existing));
            }

            if (pay.CaptureId is null || pay.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded))
                throw PaymentException.Conflict(pay.Status == PaymentStatus.Refunded
                    ? "The captured payment is already fully refunded."
                    : "Only a fulfilled (captured) order can be refunded.");

            var captured = pay.CapturedAmount ?? pay.Amount;
            var remaining = captured - RefundedTotal(pay);
            var amount = body!.Amount ?? remaining;
            if (amount <= 0 || decimal.Round(amount, 2) != amount)
                throw PaymentException.Invalid("amount must be a positive amount with at most 2 decimals.");
            if (amount > remaining)
                throw PaymentException.Invalid($"amount exceeds what is still refundable ({PayPalGateway.FormatMoney(remaining)} {pay.Currency}).");

            var row = new OrderRefund { OrderPaymentId = pay.Id, OrderId = orderId, CallerKey = key, Amount = amount, Currency = pay.Currency, Status = "Sending" };
            pay.Refunds.Add(row);
            _db.OrderRefunds.Add(row);
            await _db.SaveChangesAsync(ct);   // the unique (OrderId, CallerKey) index is the cross-process guard

            row = await SendRefundAsync(order, pay, row, ct);
            return (ToView(order, pay), ToRefundView(row));
        });

    private async Task<OrderRefund> SendRefundAsync(Order order, OrderPayment pay, OrderRefund row, CancellationToken ct)
    {
        var customId = $"eshop-refund-{row.Id}";
        RefundResult? result = null;

        if (row.Status == "Unknown" && pay.PayPalOrderId is not null)
            result = await _paypal.FindRefundAsync(pay.PayPalOrderId, customId, ct);   // did the earlier send land?

        if (result is null)
        {
            var requestId = $"eshop-refund-{pay.RequestSalt}-{Hash(row.CallerKey)}-{row.Id}";
            try
            {
                result = await _paypal.RefundAsync(pay.CaptureId!, requestId, PayPalGateway.FormatMoney(row.Amount), row.Currency, customId, ct);
            }
            catch (PaymentException ex) when (ex.OutcomeUnknown)
            {
                row.Status = "Unknown";
                await _db.SaveChangesAsync(CancellationToken.None);
                result = pay.PayPalOrderId is null ? null : await _paypal.FindRefundAsync(pay.PayPalOrderId, customId, ct);
                if (result is null) throw;
            }
            catch (PaymentException)
            {
                // Definitive refusal: nothing was refunded, so the key is free again.
                pay.Refunds.Remove(row);
                _db.OrderRefunds.Remove(row);
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }

        row.PayPalRefundId = result.Id;
        row.Status = result.Status ?? "COMPLETED";
        row.PayPalFeeRefunded = result.Fee;
        row.NetRefunded = result.Net;
        var refunded = RefundedTotal(pay);
        pay.Status = refunded >= (pay.CapturedAmount ?? pay.Amount) ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        Touch(pay);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} refund {Refund} recorded ({Status}).", row.OrderId, row.PayPalRefundId, row.Status);
        return row;
    }

    // ------------------------------------------------------------------ my orders

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        return orders.Select(o => ToView(o, payments.TryGetValue(o.Id, out var p) ? p : NewPayment(o, buyerId))).ToList();
    }

    // ------------------------------------------------------------------ helpers

    private static string Key(int orderId) => $"order:{orderId}";

    private async Task<(Order Order, OrderPayment Payment)> LoadAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null || (buyerId is not null && order.BuyerId != buyerId)) throw PaymentException.NotFound("Order");
        var pay = await _db.OrderPayments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (pay is null)
        {
            pay = NewPayment(order, order.BuyerId);
            _db.OrderPayments.Add(pay);
            await _db.SaveChangesAsync(ct);
        }
        return (order, pay);
    }

    private OrderPayment NewPayment(Order order, string buyerId) => new()
    {
        OrderId = order.Id,
        BuyerId = buyerId,
        Currency = _settings.Currency,
        Amount = order.Total(),
        Status = PaymentStatus.AwaitingPayment,
    };

    /// <summary>The amount PayPal holds must equal the total to the cent: reject what cannot be expressed exactly.</summary>
    private void EnsurePayable(decimal total)
    {
        if (total <= 0) throw PaymentException.Invalid("The order total must be greater than zero.");
        if (decimal.Round(total, 2) != total) throw PaymentException.Invalid("The order total has a fraction of a cent and cannot be charged exactly.");
        if (NoDecimalCurrencies.Contains(_settings.Currency)) throw PaymentException.Invalid($"Currency {_settings.Currency} is not supported (no minor unit).");
    }

    private static decimal RefundedTotal(OrderPayment pay)
        => pay.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);

    private static void Touch(OrderPayment pay) => pay.UpdatedAt = DateTimeOffset.UtcNow;

    private static string Trim(string s) => s.Length > 480 ? s[..480] : s;

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant();

    private static RefundView ToRefundView(OrderRefund r) => new(r.Id, r.CallerKey, r.Amount, r.Currency, r.Status, r.PayPalRefundId, r.CreatedAt);

    private static OrderView ToView(Order order, OrderPayment p)
    {
        var state = p.Status switch
        {
            PaymentStatus.AwaitingPayment or PaymentStatus.ChallengeRequired => "AwaitingPayment",
            PaymentStatus.Authorized => "Paid",
            PaymentStatus.Voided => "Cancelled",
            PaymentStatus.Refunded => "Refunded",
            PaymentStatus.PartiallyRefunded => "PartiallyRefunded",
            _ => "Fulfilled",
        };
        var payment = new PaymentView(p.Status, p.Currency, p.Amount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, RefundedTotal(p), p.CardBrand, p.CardLastDigits, p.LastError,
            p.Refunds.OrderBy(r => r.Id).Select(ToRefundView).ToList());
        return new OrderView(order.Id, order.OrderDate, order.Total(), state,
            order.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), payment);
    }
}
