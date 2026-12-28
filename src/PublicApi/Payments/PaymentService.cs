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
using PayPalServerSdk;
using Sdk = PayPalServerSdk.Models;
using SdkEnums = PayPalServerSdk.Models.Enums;
using OrdersReq = PayPalServerSdk.Requests.Orders;
using PaymentsReq = PayPalServerSdk.Requests.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Order placement and the money movement: authorize, capture (fulfil), void (cancel), refund.</summary>
public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxRenewAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalRunner _paypal;
    private readonly KeyedTurns _turns;
    private readonly PayPalSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalServerSdkClient client, PayPalRunner paypal, KeyedTurns turns,
        PayPalSettings settings, TimeProvider clock, ILogger<PaymentService> log)
    {
        _db = db; _client = client; _paypal = paypal; _turns = turns; _settings = settings; _clock = clock; _log = log;
    }

    // ───────────────────────── place order ─────────────────────────

    public async Task<int> PlaceOrderAsync(string buyerId, PlaceOrderRequest request, CancellationToken ct)
    {
        if (request.Items == null || request.Items.Count == 0)
            throw new PaymentException(400, "An order needs at least one item.");
        if (request.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "Quantities must be between 1 and 1000.");

        var lines = request.Items.GroupBy(i => i.CatalogItemId).Select(g => (Id: g.Key, Units: g.Sum(x => x.Quantity))).ToList();
        var ids = lines.Select(l => l.Id).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = lines.Select(l =>
        {
            var c = catalog.First(x => x.Id == l.Id);
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "none" : c.PictureUri), c.Price, l.Units);
        }).ToList();

        var s = request.ShipToAddress;
        var address = new Address(
            string.IsNullOrWhiteSpace(s?.Street) ? "Not provided" : s!.Street!,
            string.IsNullOrWhiteSpace(s?.City) ? "Not provided" : s!.City!,
            s?.State ?? string.Empty,
            string.IsNullOrWhiteSpace(s?.Country) ? "Not provided" : s!.Country!,
            string.IsNullOrWhiteSpace(s?.ZipCode) ? "00000" : s!.ZipCode!);

        var order = new Order(buyerId, address, items);
        var total = order.Total();
        if (total <= 0 || decimal.Round(total, 2) != total)
            throw new PaymentException(422, "The order total must be a positive amount in whole cents.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _db.Payments.Add(new Payment
        {
            OrderId = order.Id, BuyerId = buyerId, Currency = _settings.CurrencyCode, Amount = total,
            State = PaymentStates.AwaitingPayment
        });
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Order {OrderId} placed, total {Total} {Currency}", order.Id, total, _settings.CurrencyCode);
        return order.Id;
    }

    // ───────────────────────── pay (authorize) ─────────────────────────

    public async Task<PaymentView> PayAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken ct)
    {
        var hasCard = request.Card != null;
        var hasSaved = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
        if (hasCard == hasSaved)
            throw new PaymentException(400, "Provide either card details or a paymentMethodId, not both and not neither.");

        var payment = await LoadPayment(orderId, buyerId, ct);
        using var turn = await _turns.Wait($"order:{orderId}", ct);
        await _db.Entry(payment).ReloadAsync(ct);

        if (payment.State == PaymentStates.Voided) throw new PaymentException(409, "This order was cancelled.");
        if (payment.State != PaymentStates.AwaitingPayment) return await ViewAsync(payment, ct); // already authorized (or beyond): a repeat is the same success

        Sdk.CardRequest card;
        string sourceFingerprint;
        string? brand = null, last4 = null;
        if (hasSaved)
        {
            // Invariant: a saved card must be one THIS caller stored and has not deleted.
            var pm = await _db.PaymentMethods.FirstOrDefaultAsync(m => m.Id == request.PaymentMethodId && m.BuyerId == buyerId && !m.Deleted, ct)
                     ?? throw new PaymentException(404, "Saved payment method not found.");
            card = new Sdk.CardRequest { VaultId = pm.VaultTokenId };
            sourceFingerprint = "pm:" + pm.Id;
            payment.PaymentMethodId = pm.Id; brand = pm.Brand; last4 = pm.Last4;
        }
        else
        {
            var c = CardValidation.Validate(request.Card!);
            var digits = CardValidation.Digits(c.Number);
            card = new Sdk.CardRequest
            {
                Number = digits, Expiry = c.Expiry, SecurityCode = c.SecurityCode, Name = c.Name,
                BillingAddress = CardValidation.ToSdk(c.BillingAddress)
            };
            last4 = digits[^4..];
            sourceFingerprint = $"card:{last4}:{c.Expiry}";
            payment.PaymentMethodId = null;
        }

        await EnsurePayPalOrder(payment, ct);

        var key = $"eshop-auth-{payment.Reference}-{payment.AuthAttempt}-{Hash(sourceFingerprint, 16)}";
        Sdk.OrderAuthorizeResponse? response = null;
        Sdk.AuthorizationWithAdditionalData? auth;
        try
        {
            response = await _paypal.Write("AuthorizeOrder", t => _client.Orders.AuthorizeOrder(new OrdersReq.AuthorizeOrderRequest
            {
                Id = payment.PayPalOrderId!,
                PayPalRequestId = key,
                Prefer = "return=representation",
                Body = new Sdk.OrderAuthorizeRequest { PaymentSource = new Sdk.OrderAuthorizeRequestPaymentSource { Card = card } }
            }, cancellationToken: t));
            auth = response.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        }
        catch (PayPalFailure f)
        {
            // Settle against PayPal's own record: it may have authorized before the answer was lost / refused.
            auth = await FindAuthorization(payment, ct);
            if (auth == null)
            {
                if (!f.OutcomeUnknown && f.PayPalStatus is >= 400 and < 500)
                {
                    payment.AuthAttempt++;      // a definite refusal: a retry must carry a fresh request id
                    await SaveAsync(payment, ct);
                    throw new PaymentException(402, "The card was not accepted: " + (f.Detail ?? f.Message), f);
                }
                throw;
            }
        }

        if (response != null && response.Status == SdkEnums.OrderStatus.PayerActionRequired)
            throw new PaymentException(501, "PayPal requires the shopper to approve this payment in a browser; that is not supported by this API.");

        if (auth == null || auth.Id == null || auth.Status == SdkEnums.AuthorizationStatus.Denied)
        {
            payment.AuthAttempt++;
            await SaveAsync(payment, ct);
            throw new PaymentException(402, "The card was declined.");
        }

        var cardResp = response?.PaymentSource?.Card;
        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status?.Value ?? "CREATED";
        payment.AuthorizationCreatedAt = ParseTime(auth.CreateTime) ?? _clock.GetUtcNow();
        payment.AuthorizationExpiresAt = ParseTime(auth.ExpirationTime);
        payment.PayPalOrderStatus = response?.Status?.Value ?? payment.PayPalOrderStatus;
        payment.CardBrand = cardResp?.Brand?.Value ?? brand;
        payment.CardLast4 = cardResp?.LastDigits ?? last4;
        payment.State = PaymentStates.Authorized;
        await SaveAsync(payment, ct);
        _log.LogInformation("Order {OrderId} authorized (authorization {AuthorizationId})", orderId, auth.Id);
        return await ViewAsync(payment, ct);
    }

    private async Task EnsurePayPalOrder(Payment payment, CancellationToken ct)
    {
        if (payment.PayPalOrderId != null) return;
        var value = Format(payment.Amount);
        var created = await _paypal.Write("CreateOrder", t => _client.Orders.CreateOrder(new OrdersReq.CreateOrderRequest
        {
            PayPalRequestId = $"eshop-create-{payment.Reference}",
            Prefer = "return=representation",
            Body = new Sdk.OrderRequest
            {
                Intent = SdkEnums.CheckoutPaymentIntent.Authorize,
                PurchaseUnits = new List<Sdk.PurchaseUnitRequest>
                {
                    new()
                    {
                        Amount = new Sdk.AmountWithBreakdown { CurrencyCode = payment.Currency, Value = value },
                        // invoice_id is deliberately not sent: PayPal rejects a merchant invoice id it has seen before.
                        CustomId = CustomId(payment)
                    }
                }
            }
        }, cancellationToken: t));
        if (string.IsNullOrEmpty(created.Id)) throw new PaymentException(502, "PayPal did not return an order id.");
        payment.PayPalOrderId = created.Id;
        payment.PayPalOrderStatus = created.Status?.Value;
        await SaveAsync(payment, ct);
    }

    private async Task<Sdk.AuthorizationWithAdditionalData?> FindAuthorization(Payment payment, CancellationToken ct)
    {
        if (payment.PayPalOrderId == null) return null;
        try
        {
            var o = await _paypal.Read("GetOrder", t => _client.Orders.GetOrder(new OrdersReq.GetOrderRequest { Id = payment.PayPalOrderId }, cancellationToken: t), ct);
            return o.PurchaseUnits?.SelectMany(p => p.Payments?.Authorizations ?? Array.Empty<Sdk.AuthorizationWithAdditionalData>())
                .FirstOrDefault(a => a.Id != null && a.Status != SdkEnums.AuthorizationStatus.Denied);
        }
        catch (PayPalFailure) { return null; }
    }

    // ───────────────────────── fulfil (capture) ─────────────────────────

    public async Task<PaymentView> FulfilAsync(int orderId, CancellationToken ct)
    {
        var payment = await LoadPayment(orderId, null, ct);
        using var turn = await _turns.Wait($"order:{orderId}", ct);
        await _db.Entry(payment).ReloadAsync(ct);

        switch (payment.State)
        {
            case PaymentStates.Captured: case PaymentStates.PartiallyRefunded: case PaymentStates.Refunded:
                return await ViewAsync(payment, ct); // already fulfilled: the repeat is the same success
            case PaymentStates.Voided: throw new PaymentException(409, "The order was cancelled and cannot be fulfilled.");
            case PaymentStates.AwaitingPayment: throw new PaymentException(409, "The order has not been paid (no authorization to capture).");
        }

        var now = _clock.GetUtcNow();
        var reauths = 0;
        Sdk.PaymentAuthorization current;
        var currentAuthId = payment.AuthorizationId!;
        try
        {
            current = await _paypal.Read("GetAuthorizedPayment", t => _client.Payments.GetAuthorizedPayment(new PaymentsReq.GetAuthorizedPaymentRequest { AuthorizationId = currentAuthId }, cancellationToken: t), ct);
        }
        catch (PayPalFailure f) when (f.PayPalStatus == 404) { throw Unrenewable(payment, "PayPal no longer knows this authorization", f); }

        if (current.Status == SdkEnums.AuthorizationStatus.Voided || current.Status == SdkEnums.AuthorizationStatus.Denied)
            throw Unrenewable(payment, $"the authorization is {current.Status?.Value}", null);
        if (current.Status == SdkEnums.AuthorizationStatus.Captured || current.Status == SdkEnums.AuthorizationStatus.PartiallyCaptured)
        {
            var found = await FindCapture(payment, ct);
            if (found != null) { await ApplyCapture(payment, found, ct); return await ViewAsync(payment, ct); }
        }

        var exp = ParseTime(current.ExpirationTime) ?? payment.AuthorizationExpiresAt;
        payment.AuthorizationExpiresAt = exp;
        var stale = exp.HasValue ? now >= exp.Value : now - (payment.AuthorizationCreatedAt ?? now) >= HonorPeriod;
        if (stale)
        {
            await Reauthorize(payment, now, ct);
            reauths = 1;
        }

        for (var attempt = 0; ; attempt++)
        {
            var authId = payment.AuthorizationId!;
            var key = $"eshop-cap-{payment.Reference}-{authId}-{reauths}";
            try
            {
                var cap = await _paypal.Write("CaptureAuthorizedPayment", t => _client.Payments.CaptureAuthorizedPayment(new PaymentsReq.CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = authId,
                    PayPalRequestId = key,
                    Prefer = "return=representation",
                    Body = new Sdk.CaptureRequest
                    {
                        Amount = new Sdk.Money { CurrencyCode = payment.Currency, Value = Format(payment.Amount) },
                        FinalCapture = true
                    }
                }, cancellationToken: t));
                await ApplyCapture(payment, cap, ct);
                _log.LogInformation("Order {OrderId} captured (capture {CaptureId})", orderId, cap.Id);
                return await ViewAsync(payment, ct);
            }
            catch (PayPalFailure f)
            {
                var landed = await FindCapture(payment, ct);       // it may have landed before the answer was lost
                if (landed != null) { await ApplyCapture(payment, landed, ct); return await ViewAsync(payment, ct); }

                var refused = !f.OutcomeUnknown && f.PayPalStatus is >= 400 and < 500;
                var age = now - (payment.AuthorizationCreatedAt ?? now);
                if (refused && reauths == 0 && attempt == 0 && age >= HonorPeriod)
                {
                    await Reauthorize(payment, now, ct);   // refused on an authorization past its honor period: renew once, capture once more
                    reauths = 1;
                    continue;
                }
                if (refused) throw new PaymentException(409, $"PayPal refused to capture authorization {authId} for order {orderId} (HTTP {f.PayPalStatus}, PayPal debug id {f.DebugId ?? "n/a"}). {f.Detail}", f);
                throw;
            }
        }
    }

    private async Task Reauthorize(Payment payment, DateTimeOffset now, CancellationToken ct)
    {
        var created = payment.AuthorizationCreatedAt ?? now;
        if (now - created >= MaxRenewAge)
            throw Unrenewable(payment, $"it was authorized on {created:u} and PayPal only renews an authorization within 29 days of the original", null);
        var authId = payment.AuthorizationId!;
        try
        {
            var re = await _paypal.Write("ReauthorizePayment", t => _client.Payments.ReauthorizePayment(new PaymentsReq.ReauthorizePaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = $"eshop-reauth-{payment.Reference}-{authId}",
                Prefer = "return=representation",
                Body = new Sdk.ReauthorizeRequest { Amount = new Sdk.Money { CurrencyCode = payment.Currency, Value = Format(payment.Amount) } }
            }, cancellationToken: t));
            if (!string.IsNullOrEmpty(re.Id)) payment.AuthorizationId = re.Id;
            payment.AuthorizationStatus = re.Status?.Value ?? payment.AuthorizationStatus;
            payment.AuthorizationExpiresAt = ParseTime(re.ExpirationTime) ?? payment.AuthorizationExpiresAt;
            await SaveAsync(payment, ct);
            _log.LogWarning("Order {OrderId}: authorization renewed ({AuthorizationId})", payment.OrderId, payment.AuthorizationId);
        }
        catch (PayPalFailure f) when (!f.OutcomeUnknown && f.PayPalStatus is >= 400 and < 500)
        {
            throw Unrenewable(payment, $"PayPal refused to renew it (HTTP {f.PayPalStatus}, PayPal debug id {f.DebugId ?? "n/a"}) {f.Detail}", f);
        }
    }

    private static PaymentException Unrenewable(Payment p, string why, Exception? inner) =>
        new(409, $"The PayPal authorization for order {p.OrderId} can no longer be captured: {why}. " +
                 $"The held funds are gone or expired. Cancel the order (POST /api/orders/{p.OrderId}/cancel) and ask the shopper to place and pay a new order.", inner);

    private async Task<Sdk.OrdersCapture?> FindCapture(Payment payment, CancellationToken ct)
    {
        if (payment.PayPalOrderId == null) return null;
        try
        {
            var o = await _paypal.Read("GetOrder", t => _client.Orders.GetOrder(new OrdersReq.GetOrderRequest { Id = payment.PayPalOrderId }, cancellationToken: t), ct);
            return o.PurchaseUnits?.SelectMany(p => p.Payments?.Captures ?? Array.Empty<Sdk.OrdersCapture>())
                .FirstOrDefault(c => c.Id != null && c.Status != SdkEnums.CaptureStatus.Declined && c.Status != SdkEnums.CaptureStatus.Failed);
        }
        catch (PayPalFailure) { return null; }
    }

    private Task ApplyCapture(Payment payment, Sdk.OrdersCapture c, CancellationToken ct) =>
        ApplyCaptureCore(payment, c.Id, c.Status?.Value, c.Amount, c.SellerReceivableBreakdown, ct);

    private Task ApplyCapture(Payment payment, Sdk.CapturedPayment c, CancellationToken ct) =>
        ApplyCaptureCore(payment, c.Id, c.Status?.Value, c.Amount, c.SellerReceivableBreakdown, ct);

    private async Task ApplyCaptureCore(Payment payment, string? id, string? status, Sdk.Money? amount, Sdk.SellerReceivableBreakdown? breakdown, CancellationToken ct)
    {
        if (id == null) throw new PaymentException(502, "PayPal did not return a capture id.");
        if (status == "DECLINED" || status == "FAILED")
            throw new PaymentException(409, $"PayPal declined the capture (status {status}). The authorization is still held; retry or cancel.");
        if (breakdown == null)
        {
            // The capture response may omit the breakdown; the capture resource has the authoritative numbers.
            try
            {
                var full = await _paypal.Read("GetCapturedPayment", t => _client.Payments.GetCapturedPayment(new PaymentsReq.GetCapturedPaymentRequest { CaptureId = id }, cancellationToken: t), ct);
                breakdown = full.SellerReceivableBreakdown; amount ??= full.Amount; status ??= full.Status?.Value;
            }
            catch (PayPalFailure) { /* fee/net stay empty until a later read */ }
        }
        payment.CaptureId = id;
        payment.CaptureStatus = status;
        payment.CapturedAmount = ParseMoney(breakdown?.GrossAmount) ?? ParseMoney(amount) ?? payment.Amount;
        payment.PayPalFee = ParseMoney(breakdown?.PaypalFee);
        payment.NetAmount = ParseMoney(breakdown?.NetAmount);
        payment.CapturedAt ??= _clock.GetUtcNow();
        payment.State = PaymentStates.Captured;
        await SaveAsync(payment, ct);
    }

    // ───────────────────────── cancel (void) ─────────────────────────

    public async Task<PaymentView> CancelAsync(int orderId, CancellationToken ct)
    {
        var payment = await LoadPayment(orderId, null, ct);
        using var turn = await _turns.Wait($"order:{orderId}", ct);
        await _db.Entry(payment).ReloadAsync(ct);

        switch (payment.State)
        {
            case PaymentStates.Voided: return await ViewAsync(payment, ct);
            case PaymentStates.Captured: case PaymentStates.PartiallyRefunded: case PaymentStates.Refunded:
                throw new PaymentException(409, "The order was already fulfilled; use the refunds endpoint instead.");
            case PaymentStates.AwaitingPayment:
                payment.State = PaymentStates.Voided; // nothing was authorized: no money ever moved
                await SaveAsync(payment, ct);
                return await ViewAsync(payment, ct);
        }

        var authId = payment.AuthorizationId!;
        try
        {
            var voided = await _paypal.Write("VoidPayment", t => _client.Payments.VoidPayment(new PaymentsReq.VoidPaymentRequest
            {
                AuthorizationId = authId,
                PayPalRequestId = $"eshop-void-{payment.Reference}",
                Prefer = "return=representation"
            }, cancellationToken: t));
            payment.AuthorizationStatus = voided?.Status?.Value ?? "VOIDED";
        }
        catch (PayPalFailure f)
        {
            // Settle against PayPal's record: already voided (or expired/gone) means the hold is released.
            Sdk.PaymentAuthorization? now = null;
            try { now = await _paypal.Read("GetAuthorizedPayment", t => _client.Payments.GetAuthorizedPayment(new PaymentsReq.GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: t), ct); }
            catch (PayPalFailure) { }
            if (now?.Status == SdkEnums.AuthorizationStatus.Voided) payment.AuthorizationStatus = "VOIDED";
            else if (now?.Status == SdkEnums.AuthorizationStatus.Captured || now?.Status == SdkEnums.AuthorizationStatus.PartiallyCaptured)
                throw new PaymentException(409, "PayPal reports this authorization as already captured; it cannot be voided.", f);
            else if (f.PayPalStatus == 404 || (ParseTime(now?.ExpirationTime) is { } e && e <= _clock.GetUtcNow()))
                payment.AuthorizationStatus = "EXPIRED"; // the hold has lapsed by itself
            else throw;
        }
        payment.State = PaymentStates.Voided;
        await SaveAsync(payment, ct);
        _log.LogInformation("Order {OrderId} cancelled; authorization released", orderId);
        return await ViewAsync(payment, ct);
    }

    // ───────────────────────── refunds ─────────────────────────

    public async Task<RefundView> RefundAsync(string buyerId, int orderId, RefundOrderRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 100)
            throw new PaymentException(400, "idempotencyKey is required (max 100 characters).");
        if (request.Amount is { } a && (a <= 0 || decimal.Round(a, 2) != a))
            throw new PaymentException(400, "amount must be positive and in whole cents.");

        var payment = await LoadPayment(orderId, buyerId, ct);
        using var turn = await _turns.Wait($"order:{orderId}", ct);
        await _db.Entry(payment).ReloadAsync(ct);

        var callerKey = request.IdempotencyKey.Trim();
        var existing = await _db.PaymentRefunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.CallerKey == callerKey, ct);
        if (existing != null)
        {
            if (request.Amount.HasValue && request.Amount.Value != existing.Amount)
                throw new PaymentException(409, "This idempotency key was already used for a refund of a different amount.");
            return ToView(existing); // the same intent repeated: same success, no second refund
        }

        if (payment.CaptureId == null || payment.State is not (PaymentStates.Captured or PaymentStates.PartiallyRefunded))
            throw new PaymentException(409, payment.State == PaymentStates.Refunded ? "The order is already fully refunded." : "Only a fulfilled (captured) order can be refunded.");

        var captured = payment.CapturedAmount ?? payment.Amount;
        var spent = await _db.PaymentRefunds.Where(r => r.OrderId == orderId && r.Status != "FAILED" && r.Status != "CANCELLED").Select(r => r.Amount).ToListAsync(ct);
        var remaining = captured - spent.Sum();
        var amount = request.Amount ?? remaining;
        if (amount <= 0) throw new PaymentException(409, "Nothing is left to refund.");
        if (amount > remaining)
            throw new PaymentException(422, $"The refund ({Format(amount)}) exceeds what is still refundable ({Format(remaining)} of {Format(captured)} captured).");

        var hash = Hash(callerKey, 32);
        var customId = $"ESHOP-{orderId}-{payment.Reference}-{hash}";
        Sdk.Refund? refund;
        try
        {
            refund = await _paypal.Write("RefundCapturedPayment", t => _client.Payments.RefundCapturedPayment(new PaymentsReq.RefundCapturedPaymentRequest
            {
                CaptureId = payment.CaptureId!,
                PayPalRequestId = $"eshop-refund-{payment.Reference}-{hash}",
                Prefer = "return=representation",
                Body = new Sdk.RefundRequest
                {
                    Amount = new Sdk.Money { CurrencyCode = payment.Currency, Value = Format(amount) },
                    CustomId = customId
                }
            }, cancellationToken: t));
        }
        catch (PayPalFailure f)
        {
            refund = await FindRefund(payment, customId, ct);   // did it land before the answer was lost?
            if (refund == null)
            {
                if (!f.OutcomeUnknown && f.PayPalStatus is >= 400 and < 500)
                    throw new PaymentException(409, $"PayPal refused the refund (HTTP {f.PayPalStatus}). {f.Detail}", f);
                throw;
            }
        }

        var row = new PaymentRefund
        {
            OrderId = orderId, CallerKey = callerKey, PayPalRefundId = refund.Id, Status = refund.Status?.Value,
            Amount = ParseMoney(refund.Amount) ?? amount, Currency = payment.Currency, CreatedAt = _clock.GetUtcNow()
        };
        _db.PaymentRefunds.Add(row);
        payment.RefundedAmount = spent.Sum() + row.Amount;
        payment.State = payment.RefundedAmount >= captured ? PaymentStates.Refunded : PaymentStates.PartiallyRefunded;
        await SaveAsync(payment, ct);
        _log.LogInformation("Order {OrderId} refunded {Amount} (refund {RefundId})", orderId, row.Amount, row.PayPalRefundId);
        return ToView(row);
    }

    private async Task<Sdk.Refund?> FindRefund(Payment payment, string customId, CancellationToken ct)
    {
        if (payment.PayPalOrderId == null) return null;
        try
        {
            var o = await _paypal.Read("GetOrder", t => _client.Orders.GetOrder(new OrdersReq.GetOrderRequest { Id = payment.PayPalOrderId }, cancellationToken: t), ct);
            return o.PurchaseUnits?.SelectMany(p => p.Payments?.Refunds ?? Array.Empty<Sdk.Refund>()).FirstOrDefault(r => r.CustomId == customId);
        }
        catch (PayPalFailure) { return null; }
    }

    // ───────────────────────── reads ─────────────────────────

    public async Task<List<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).AsNoTracking().ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var refunds = (await _db.PaymentRefunds.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync(ct)).ToLookup(r => r.OrderId);
        return orders.Select(o => new OrderView(o.Id, o.OrderDate, o.Total(),
            o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            payments.TryGetValue(o.Id, out var p)
                ? ToView(p, refunds[o.Id])
                : new PaymentView("NoPayment", _settings.CurrencyCode, o.Total(), null, null, null, null, null, null, null, null, null, 0, null, null, Array.Empty<RefundView>())))
            .ToList();
    }

    // ───────────────────────── helpers ─────────────────────────

    private async Task<Payment> LoadPayment(int orderId, string? buyerId, CancellationToken ct)
    {
        // Another shopper's order is indistinguishable from a missing one.
        var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId && (buyerId == null || p.BuyerId == buyerId), ct);
        return payment ?? throw new PaymentException(404, "Order not found.");
    }

    private async Task<PaymentView> ViewAsync(Payment p, CancellationToken ct)
    {
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => r.OrderId == p.OrderId).ToListAsync(ct);
        return ToView(p, refunds);
    }

    private static PaymentView ToView(Payment p, IEnumerable<PaymentRefund> refunds) => new(
        p.State, p.Currency, p.Amount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
        p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.RefundedAmount, p.CardBrand, p.CardLast4,
        refunds.Select(ToView).ToList());

    private static RefundView ToView(PaymentRefund r) => new(r.PayPalRefundId, r.Status, r.Amount, r.Currency, r.CallerKey, r.CreatedAt);

    private async Task SaveAsync(Payment p, CancellationToken ct)
    {
        p.UpdatedAt = _clock.GetUtcNow();
        await _db.SaveChangesAsync(ct);
    }

    internal static string CustomId(Payment p) => $"ESHOP-{p.OrderId}-{p.Reference}";
    internal static string Format(decimal v) => v.ToString("F2", CultureInfo.InvariantCulture);
    internal static decimal? ParseMoney(Sdk.Money? m) =>
        m?.Value != null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    internal static DateTimeOffset? ParseTime(string? s) =>
        s != null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
    internal static string Hash(string s, int len) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant()[..len];
}
