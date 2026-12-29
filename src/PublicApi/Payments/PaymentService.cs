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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.Vault;
using PpEnums = PayPalServerSdk.Models.Enums;
using ShopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Card details for a one-off payment. Passed to PayPal and never stored or logged.</summary>
public sealed class CardInput
{
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }

    public override string ToString() => "CardInput(redacted)";

    public string NormalizedNumber => (Number ?? string.Empty).Replace(" ", string.Empty).Replace("-", string.Empty);

    /// <summary>Validates shape and returns the expiry as YYYY-MM.</summary>
    public string Validate()
    {
        if (!Regex.IsMatch(NormalizedNumber, @"^\d{12,19}$")) throw new PaymentException(400, "card.number must be 12 to 19 digits.");
        if (!Regex.IsMatch(SecurityCode ?? string.Empty, @"^\d{3,4}$")) throw new PaymentException(400, "card.securityCode must be 3 or 4 digits.");
        if (string.IsNullOrWhiteSpace(Name)) throw new PaymentException(400, "card.name is required.");
        return NormalizeExpiry(Expiry);
    }

    public static string NormalizeExpiry(string? expiry)
    {
        var e = (expiry ?? string.Empty).Trim();
        var m = Regex.Match(e, @"^(?<y>\d{4})-(?<m>0[1-9]|1[0-2])$");
        if (m.Success) return $"{m.Groups["y"].Value}-{m.Groups["m"].Value}";
        m = Regex.Match(e, @"^(?<m>0[1-9]|1[0-2])\s*/\s*(?<y>\d{4})$");
        if (m.Success) return $"{m.Groups["y"].Value}-{m.Groups["m"].Value}";
        m = Regex.Match(e, @"^(?<m>0[1-9]|1[0-2])\s*/\s*(?<y>\d{2})$");
        if (m.Success) return $"20{m.Groups["y"].Value}-{m.Groups["m"].Value}";
        throw new PaymentException(400, "card.expiry must be YYYY-MM (or MM/YY, MM/YYYY).");
    }
}

/// <summary>Pay, fulfil, cancel and refund orders through PayPal. Every operation on one order takes turns in-process.</summary>
public class PaymentService
{
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalCaller _call;
    private readonly PayPalSettings _settings;
    private readonly KeyedLock _locks;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalServerSdkClient paypal, PayPalCaller call, PayPalSettings settings,
        KeyedLock locks, ILogger<PaymentService> logger)
    {
        _db = db; _paypal = paypal; _call = call; _settings = settings; _locks = locks; _logger = logger;
    }

    private string Currency => _settings.Currency!;
    private static string Fmt(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture);
    private static decimal Parse(string? v) => decimal.Parse(v ?? "0", NumberStyles.Number, CultureInfo.InvariantCulture);
    private Money MoneyOf(decimal v) => new Money { CurrencyCode = Currency, Value = Fmt(v) };
    private static string Key(int orderId) => $"order:{orderId}";

    /// <summary>Reference that is unique per order even when order ids restart (fresh database) or several deployments share a PayPal account.</summary>
    public static string OrderRef(ShopOrder o) => $"{o.Id}-{o.OrderDate.ToUnixTimeMilliseconds()}";

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    // ------------------------------------------------------------------ reads

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string userId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == userId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => OrderView.From(o, payments.FirstOrDefault(p => p.OrderId == o.Id), Currency)).ToList();
    }

    public async Task<OrderView> ViewAsync(int orderId, string? userId, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, userId, ct);
        var payment = await LoadPaymentAsync(orderId, ct);
        return OrderView.From(order, payment, Currency);
    }

    private async Task<ShopOrder> LoadOrderAsync(int orderId, string? userId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // a foreign order is indistinguishable from a missing one
        if (order == null || (userId != null && order.BuyerId != userId))
            throw new PaymentException(404, $"Order {orderId} was not found.");
        return order;
    }

    private Task<Payment?> LoadPaymentAsync(int orderId, CancellationToken ct) =>
        _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

    // ------------------------------------------------------------------ pay (authorize)

    public Task<OrderView> PayAsync(int orderId, string userId, CardInput? card, string? paymentMethodId, CancellationToken ct) =>
        _locks.RunAsync(Key(orderId), async () =>
        {
            var order = await LoadOrderAsync(orderId, userId, ct);
            var existing = await LoadPaymentAsync(orderId, ct);

            // A repeat (double click, retry): the hold is already there, so that is the success.
            if (order.Status == OrderStatus.Cancelled)
                throw new PaymentException(409, $"Order {orderId} was cancelled and cannot be paid.");
            if (existing?.AuthorizationId != null)
                return OrderView.From(order, existing, Currency);
            if (order.Status != OrderStatus.AwaitingPayment)
                throw new PaymentException(409, $"Order {orderId} is {order.Status} and cannot be paid.");

            var hasCard = card != null;
            var hasSaved = !string.IsNullOrWhiteSpace(paymentMethodId);
            if (hasCard == hasSaved)
                throw new PaymentException(400, "Provide either card details or paymentMethodId, not both and not neither.");

            string? expiry = null;
            SavedPaymentMethod? saved = null;
            if (hasCard) expiry = card!.Validate();
            else
            {
                saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
                    s => s.UserId == userId && s.PayPalTokenId == paymentMethodId && s.DeletedAt == null, ct);
                if (saved == null) throw new PaymentException(404, "Saved payment method was not found.");
                await EnsureTokenLiveAsync(saved, ct);
            }

            var total = order.Total();
            if (total <= 0) throw new PaymentException(422, "The order total must be positive.");

            // New attempt number => new PayPal request id and invoice id, so a declined card can be retried
            // without PayPal replaying the earlier answer or refusing a duplicate invoice id.
            var attempt = order.BeginPaymentAttempt();
            await _db.SaveChangesAsync(ct);

            var cardRequest = hasCard
                ? new CardRequest { Name = card!.Name!.Trim(), Number = card.NormalizedNumber, Expiry = expiry, SecurityCode = card.SecurityCode }
                : new CardRequest { VaultId = saved!.PayPalTokenId };

            var amountText = Fmt(total);
            var created = await _call.WriteAsync("CreateOrder", c => _paypal.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = $"co-{OrderRef(order)}-{attempt}",
                Prefer = "return=representation",
                Body = new OrderRequest
                {
                    Intent = PpEnums.CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = amountText },
                            InvoiceId = $"eshop-{OrderRef(order)}-{attempt}",
                            CustomId = $"eshop-{OrderRef(order)}",
                            Description = $"eShopOnWeb order {orderId}"
                        }
                    ],
                    PaymentSource = new PaymentSource { Card = cardRequest }
                }
            }, cancellationToken: c));

            ThrowIfChallenge(created.Status, created.Links, "CreateOrder", orderId);
            var auth = FirstAuthorization(created.PurchaseUnits);
            var cardInfo = created.PaymentSource?.Card;

            if (auth == null)
            {
                var authorized = await _call.WriteAsync("AuthorizeOrder", c => _paypal.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                {
                    Id = created.Id!,
                    PayPalRequestId = $"au-{OrderRef(order)}-{attempt}",
                    Prefer = "return=representation",
                    Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest } }
                }, cancellationToken: c));
                ThrowIfChallenge(authorized.Status, authorized.Links, "AuthorizeOrder", orderId);
                auth = FirstAuthorization(authorized.PurchaseUnits);
                cardInfo = authorized.PaymentSource?.Card ?? cardInfo;
            }

            if (auth == null || auth.Id == null)
                throw new PaymentException(422, "PayPal did not place a hold on the card.");

            if (auth.Status == PpEnums.AuthorizationStatus.Denied)
                throw new PaymentException(422, "The card was declined by PayPal; the order stays unpaid.");

            // The hold must be exactly the order total; if not, release it and refuse.
            if (auth.Amount == null || auth.Amount.CurrencyCode != Currency || Parse(auth.Amount.Value) != Math.Round(total, 2))
            {
                _logger.LogError("Order {OrderId}: PayPal held {Held} {Cur} instead of {Expected}; voiding authorization {Auth}",
                    orderId, auth.Amount?.Value, auth.Amount?.CurrencyCode, amountText, auth.Id);
                await TryVoidAsync(order, auth.Id);
                throw new PaymentException(502, "PayPal held a different amount than the order total; the hold was released.");
            }

            var payment = existing ?? new Payment { OrderId = orderId };
            payment.Currency = Currency;
            payment.PayPalOrderId = created.Id!;
            payment.AuthorizationId = auth.Id;
            payment.AuthorizationStatus = auth.Status?.Value;
            payment.AuthorizedAmount = Math.Round(total, 2);
            payment.AuthorizedAt = DateTimeOffset.UtcNow;
            payment.AuthorizationExpiresAt = ParseTime(auth.ExpirationTime);
            payment.PaymentMethodId = saved?.PayPalTokenId;
            payment.CardBrand = saved?.Brand ?? cardInfo?.Brand?.Value;
            payment.CardLastDigits = saved?.LastDigits ?? cardInfo?.LastDigits;
            if (existing == null) _db.Payments.Add(payment);
            order.SetStatus(OrderStatus.Authorized);
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrder} authorization={Auth} status={Status}",
                orderId, payment.PayPalOrderId, payment.AuthorizationId, payment.AuthorizationStatus);
            return OrderView.From(order, payment, Currency);
        });

    private static AuthorizationWithAdditionalData? FirstAuthorization(IReadOnlyList<PurchaseUnit>? units) =>
        units?.SelectMany(u => u.Payments?.Authorizations ?? Array.Empty<AuthorizationWithAdditionalData>()).FirstOrDefault();

    private void ThrowIfChallenge(PpEnums.OrderStatus? status, IReadOnlyList<LinkDescription>? links, string op, int orderId)
    {
        var challenge = status == PpEnums.OrderStatus.PayerActionRequired
            || (links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false);
        if (!challenge) return;
        _logger.LogWarning("Order {OrderId}: PayPal {Op} requires payer action in a browser; not supported", orderId, op);
        throw new PaymentException(422, "PayPal requires the shopper to approve this card payment in a browser (payer action required). This API does not support that round-trip; the order stays unpaid.", "PAYER_ACTION_REQUIRED");
    }

    private async Task EnsureTokenLiveAsync(SavedPaymentMethod saved, CancellationToken ct)
    {
        try
        {
            await _call.ReadAsync("GetPaymentToken", c => _paypal.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = saved.PayPalTokenId }, cancellationToken: c), ct);
        }
        catch (PayPalApiException ex) when (ex.ProviderStatus == 404)
        {
            saved.DeletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            throw new PaymentException(404, "Saved payment method no longer exists at PayPal.", inner: ex);
        }
    }

    private async Task TryVoidAsync(ShopOrder order, string authId)
    {
        try
        {
            await _call.WriteAsync("VoidPayment", c => _paypal.Payments.VoidPayment(new VoidPaymentRequest
            { AuthorizationId = authId, PayPalRequestId = $"vo-{OrderRef(order)}-{authId}", Prefer = "return=representation" }, cancellationToken: c));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Order {OrderId}: could not void authorization {Auth} after a mismatch; release it manually", order.Id, authId);
        }
    }

    // ------------------------------------------------------------------ fulfil (capture)

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken ct) =>
        _locks.RunAsync(Key(orderId), async () =>
        {
            var order = await LoadOrderAsync(orderId, null, ct);
            var payment = await LoadPaymentAsync(orderId, ct);

            if (payment?.CaptureId != null && (order.Status == OrderStatus.Fulfilled || order.Status == OrderStatus.PartiallyRefunded || order.Status == OrderStatus.Refunded))
                return OrderView.From(order, payment, Currency); // already fulfilled: that is the success
            if (order.Status != OrderStatus.Authorized || payment?.AuthorizationId == null)
                throw new PaymentException(409, $"Order {orderId} is {order.Status}; only an authorized (paid) order can be fulfilled.");

            var total = order.Total();
            var renewed = false;

            // Renew first when we already know the hold has gone stale.
            if (payment.AuthorizationExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow)
            {
                await RenewAsync(order, payment, ct);
                renewed = true;
            }

            CapturedPayment? captured = null;
            while (captured == null)
            {
                var authId = payment.AuthorizationId!;
                try
                {
                    captured = await _call.WriteAsync("CaptureAuthorizedPayment", c => _paypal.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
                    {
                        AuthorizationId = authId,
                        PayPalRequestId = $"ca-{OrderRef(order)}-{authId}",
                        Prefer = "return=representation",
                        Body = new CaptureRequest { Amount = MoneyOf(total), FinalCapture = true }
                    }, cancellationToken: c));
                }
                catch (PayPalApiException ex) when (ex.ProviderStatus is 409 or 422 or 404 or (>= 200 and < 300))
                {
                    // Settle against PayPal's record: was it captured anyway, or has the hold gone stale?
                    var state = await _call.ReadAsync("GetAuthorizedPayment",
                        c => _paypal.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: c), ct);

                    if (state.Status == PpEnums.AuthorizationStatus.Captured || state.Status == PpEnums.AuthorizationStatus.PartiallyCaptured)
                    {
                        captured = await FindExistingCaptureAsync(payment, ct)
                            ?? throw new PaymentException(409, $"PayPal reports authorization {authId} as captured but its capture could not be found; check the PayPal dashboard for order {orderId}.", inner: ex);
                        break;
                    }
                    var expiry = ParseTime(state.ExpirationTime);
                    var stale = (expiry.HasValue && expiry.Value <= DateTimeOffset.UtcNow) || ex.Issues.Any(i => i.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase));
                    if (stale && !renewed)
                    {
                        await RenewAsync(order, payment, ct);
                        renewed = true;
                        continue;
                    }
                    if (state.Status == PpEnums.AuthorizationStatus.Voided)
                        throw new PaymentException(409, $"The authorization {authId} for order {orderId} was voided and its funds released. The shopper must pay again before this order can be fulfilled.", "AUTHORIZATION_VOIDED", ex);
                    throw;
                }
            }

            if (captured.Status == PpEnums.CaptureStatus.Declined || captured.Status == PpEnums.CaptureStatus.Failed)
                throw new PaymentException(422, $"PayPal could not capture the payment for order {orderId} (capture status {captured.Status.Value}).");

            ApplyCapture(payment, captured);
            // Fee and net can be missing while a capture is still PENDING; ask PayPal once more.
            if (payment.PayPalFee == null && payment.CaptureId != null)
            {
                try
                {
                    var captureId = payment.CaptureId;
                    var fresh = await _call.ReadAsync("GetCapturedPayment",
                        c => _paypal.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: c), ct);
                    ApplyCapture(payment, fresh);
                }
                catch (PaymentException ex) { _logger.LogWarning(ex, "Order {OrderId}: capture fee/net not available yet", orderId); }
            }

            payment.AuthorizationStatus = PpEnums.AuthorizationStatus.Captured.Value;
            order.SetStatus(OrderStatus.Fulfilled);
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation("Order {OrderId} fulfilled: capture={Capture} status={Status} amount={Amount} fee={Fee} net={Net}",
                orderId, payment.CaptureId, payment.CaptureStatus, payment.CapturedAmount, payment.PayPalFee, payment.NetAmount);
            return OrderView.From(order, payment, Currency);
        });

    private static void ApplyCapture(Payment payment, CapturedPayment captured)
    {
        payment.CaptureId = captured.Id ?? payment.CaptureId;
        payment.CaptureStatus = captured.Status?.Value ?? payment.CaptureStatus;
        if (captured.Amount != null) payment.CapturedAmount = Parse(captured.Amount.Value);
        var breakdown = captured.SellerReceivableBreakdown;
        if (breakdown != null)
        {
            if (breakdown.PaypalFee != null) payment.PayPalFee = Parse(breakdown.PaypalFee.Value);
            if (breakdown.NetAmount != null) payment.NetAmount = Parse(breakdown.NetAmount.Value);
        }
        payment.CapturedAt ??= DateTimeOffset.UtcNow;
    }

    private async Task<CapturedPayment?> FindExistingCaptureAsync(Payment payment, CancellationToken ct)
    {
        var order = await _call.ReadAsync("GetOrder", c => _paypal.Orders.GetOrder(new GetOrderRequest { Id = payment.PayPalOrderId }, cancellationToken: c), ct);
        var capture = order.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? Array.Empty<OrdersCapture>()).FirstOrDefault();
        if (capture?.Id == null) return null;
        var captureId = capture.Id;
        return await _call.ReadAsync("GetCapturedPayment", c => _paypal.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: c), ct);
    }

    /// <summary>Renews a stale hold. If PayPal will not renew it, fail in terms an operator can act on.</summary>
    private async Task RenewAsync(ShopOrder order, Payment payment, CancellationToken ct)
    {
        var oldId = payment.AuthorizationId!;
        _logger.LogWarning("Order {OrderId}: authorization {Auth} is stale (expires {Expiry}); trying to renew it", order.Id, oldId, payment.AuthorizationExpiresAt);
        try
        {
            var renewed = await _call.WriteAsync("ReauthorizePayment", c => _paypal.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = oldId,
                PayPalRequestId = $"ra-{OrderRef(order)}-{oldId}",
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = MoneyOf(order.Total()) }
            }, cancellationToken: c));

            if (renewed.Id != null) payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status?.Value ?? payment.AuthorizationStatus;
            payment.AuthorizationExpiresAt = ParseTime(renewed.ExpirationTime) ?? payment.AuthorizationExpiresAt;
            payment.AuthorizedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        catch (PayPalApiException ex)
        {
            var age = DateTimeOffset.UtcNow - (payment.AuthorizedAt ?? DateTimeOffset.UtcNow);
            throw new PaymentException(409,
                $"The payment authorization {oldId} for order {order.Id} is stale (authorized {(int)age.TotalDays} day(s) ago, expiry {payment.AuthorizationExpiresAt:u}) and PayPal refused to renew it ({ex.Code ?? $"HTTP {ex.ProviderStatus}"}). " +
                $"The held funds can no longer be captured. Cancel the order (POST /api/orders/{order.Id}/cancel) or ask the shopper to pay again; do not retry fulfilment.",
                "AUTHORIZATION_NOT_RENEWABLE", ex);
        }
    }

    // ------------------------------------------------------------------ cancel (void)

    public Task<OrderView> CancelAsync(int orderId, CancellationToken ct) =>
        _locks.RunAsync(Key(orderId), async () =>
        {
            var order = await LoadOrderAsync(orderId, null, ct);
            var payment = await LoadPaymentAsync(orderId, ct);

            if (order.Status == OrderStatus.Cancelled) return OrderView.From(order, payment, Currency); // repeat: already done
            if (order.Status != OrderStatus.AwaitingPayment && order.Status != OrderStatus.Authorized)
                throw new PaymentException(409, $"Order {orderId} is {order.Status}; it can no longer be cancelled. Use POST /api/orders/{orderId}/refunds to return it.");

            if (order.Status == OrderStatus.Authorized && payment?.AuthorizationId != null)
            {
                var authId = payment.AuthorizationId;
                try
                {
                    var voided = await _call.WriteAsync("VoidPayment", c => _paypal.Payments.VoidPayment(new VoidPaymentRequest
                    { AuthorizationId = authId, PayPalRequestId = $"vo-{OrderRef(order)}-{authId}", Prefer = "return=representation" }, cancellationToken: c));
                    payment.AuthorizationStatus = voided.Status?.Value ?? PpEnums.AuthorizationStatus.Voided.Value;
                }
                catch (PayPalApiException ex) when (ex.ProviderStatus is 409 or 422 or 404 or (>= 200 and < 300))
                {
                    var state = await _call.ReadAsync("GetAuthorizedPayment",
                        c => _paypal.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: c), ct);
                    if (state.Status == PpEnums.AuthorizationStatus.Voided)
                        payment.AuthorizationStatus = state.Status.Value; // already voided: the success
                    else if (state.Status == PpEnums.AuthorizationStatus.Captured || state.Status == PpEnums.AuthorizationStatus.PartiallyCaptured)
                        throw new PaymentException(409, $"Authorization {authId} was already captured at PayPal; the order cannot be cancelled, refund it instead.", inner: ex);
                    else if (ParseTime(state.ExpirationTime) is { } e && e <= DateTimeOffset.UtcNow)
                        payment.AuthorizationStatus = "EXPIRED"; // an expired hold is already released
                    else throw;
                }
                payment.VoidedAt = DateTimeOffset.UtcNow;
            }

            order.SetStatus(OrderStatus.Cancelled);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} cancelled (authorization {Auth})", orderId, payment?.AuthorizationId);
            return OrderView.From(order, payment, Currency);
        });

    // ------------------------------------------------------------------ refunds

    public record RefundOutcome(string? RefundId, string? Status, decimal Amount, OrderView Order);

    public Task<RefundOutcome> RefundAsync(int orderId, string userId, string? idempotencyKey, decimal? amount, CancellationToken ct) =>
        _locks.RunAsync(Key(orderId), async () =>
        {
            if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
                throw new PaymentException(400, "idempotencyKey is required (1 to 128 characters).");
            if (amount is <= 0 || (amount.HasValue && decimal.Round(amount.Value, 2) != amount.Value))
                throw new PaymentException(400, "amount must be positive with at most two decimals (omit it to refund what is left).");

            var order = await LoadOrderAsync(orderId, userId, ct);
            var payment = await LoadPaymentAsync(orderId, ct);
            if (payment?.CaptureId == null || payment.CapturedAmount == null)
                throw new PaymentException(409, $"Order {orderId} has no captured payment to refund (status {order.Status}).");

            var key = idempotencyKey.Trim();
            var existing = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
            if (existing?.PayPalRefundId != null) // same key: the same refund, never a second one
                return new RefundOutcome(existing.PayPalRefundId, existing.Status, existing.Amount, OrderView.From(order, payment, Currency));

            var refunded = OrderView.RefundedSum(payment);
            var remaining = payment.CapturedAmount.Value - refunded;
            // A local row without a PayPal id is an interrupted attempt: re-send it with its own amount.
            var toRefund = existing?.Amount ?? amount ?? remaining;
            if (remaining <= 0) throw new PaymentException(409, $"Order {orderId} is already fully refunded.");
            if (toRefund > remaining)
                throw new PaymentException(422, $"Refund of {Fmt(toRefund)} {Currency} exceeds the refundable balance of {Fmt(remaining)} {Currency}.");

            var row = existing;
            if (row == null)
            {
                row = new PaymentRefund { PaymentId = payment.Id, OrderId = orderId, IdempotencyKey = key, Amount = toRefund, Status = "REQUESTED" };
                payment.Refunds.Add(row);
                await _db.SaveChangesAsync(ct);
            }

            var captureId = payment.CaptureId;
            var requestId = $"rf-{OrderRef(order)}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant()}";
            Refund refund;
            try
            {
                refund = await _call.WriteAsync("RefundCapturedPayment", c => _paypal.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
                {
                    CaptureId = captureId,
                    PayPalRequestId = requestId,
                    Prefer = "return=representation",
                    Body = new RefundRequest { Amount = MoneyOf(toRefund), CustomId = $"eshop-{OrderRef(order)}" }
                }, cancellationToken: c));
            }
            catch (PayPalApiException ex) when (ex.ProviderStatus is 400 or 409 or 422 or 404)
            {
                // nothing was refunded: drop the interrupted-attempt row so the key can be used again
                payment.Refunds.Remove(row);
                _db.PaymentRefunds.Remove(row);
                await _db.SaveChangesAsync(ct);
                throw;
            }

            if (refund.Status == PpEnums.RefundStatus.Failed || refund.Status == PpEnums.RefundStatus.Cancelled)
            {
                payment.Refunds.Remove(row);
                _db.PaymentRefunds.Remove(row);
                await _db.SaveChangesAsync(ct);
                throw new PaymentException(422, $"PayPal could not complete the refund (status {refund.Status.Value}).");
            }

            row.PayPalRefundId = refund.Id;
            row.Status = refund.Status?.Value;
            row.Amount = refund.Amount != null ? Parse(refund.Amount.Value) : toRefund;
            var totalRefunded = OrderView.RefundedSum(payment);
            order.SetStatus(totalRefunded >= payment.CapturedAmount.Value ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation("Order {OrderId} refund {Refund} of {Amount} {Cur} status={Status}", orderId, row.PayPalRefundId, row.Amount, Currency, row.Status);
            return new RefundOutcome(row.PayPalRefundId, row.Status, row.Amount, OrderView.From(order, payment, Currency));
        });
}
