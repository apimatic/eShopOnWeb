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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using EshopPayment = Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate.Payment;
using EshopPaymentMethod = Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate.PaymentMethod;
using EshopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using SdkMoney = PayPalServerSdk.Models.Money;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Order payment lifecycle (authorize -> capture / void -> refund) and saved cards.
/// Every shopper operation takes the caller (owner) explicitly and only touches that caller's data.
/// </summary>
public class PaymentService
{
    // Total budget of one request (all PayPal calls and DB work in it). options.Timeout bounds only one attempt.
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    // Authorization honour period; a hold older than this is renewed before it is captured.
    private static readonly TimeSpan HonourPeriod = TimeSpan.FromDays(3);
    // A hold can be reauthorized up to day 29; after that a new authorization is the only way.
    private static readonly TimeSpan MaxRenewAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PayPalSettings _settings;
    private readonly KeyedLock _locks;
    private readonly IUriComposer _uriComposer;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, IOptions<PayPalSettings> settings, KeyedLock locks,
        IUriComposer uriComposer, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _settings = settings.Value;
        _locks = locks;
        _uriComposer = uriComposer;
        _logger = logger;
    }

    private string Currency => _settings.Currency!.Trim().ToUpperInvariant();

    // ===================================================================================================
    // Orders
    // ===================================================================================================

    public async Task<OrderInfo> PlaceOrderAsync(string owner, PlaceOrderRequest request)
    {
        if (request.Items is not { Count: > 0 })
            throw new PaymentException(400, "EMPTY_ORDER", "An order needs at least one item.");
        if (request.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "INVALID_QUANTITY", "Quantity must be between 1 and 1000.");

        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;

        // Same catalog item twice -> one line.
        var wanted = request.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalogItems = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Where(id => catalogItems.All(c => c.Id != id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, "UNKNOWN_CATALOG_ITEM", $"Unknown catalog item id(s): {string.Join(",", missing)}.");

        // Prices come from the catalog, never from the caller.
        var lines = catalogItems.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(c.PictureUri)), c.Price, wanted[c.Id])).ToList();

        // The existing Order requires a ship-to address; the request may carry one, otherwise a placeholder.
        var a = request.ShipToAddress;
        var address = new Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address(
            string.IsNullOrWhiteSpace(a?.Street) ? "Not provided" : a.Street!,
            string.IsNullOrWhiteSpace(a?.City) ? "Not provided" : a.City!,
            a?.State ?? "",
            string.IsNullOrWhiteSpace(a?.Country) ? "Not provided" : a.Country!,
            string.IsNullOrWhiteSpace(a?.ZipCode) ? "00000" : a.ZipCode!);

        var order = new EshopOrder(owner, address, lines);
        var total = Round(order.Total());
        if (total <= 0)
            throw new PaymentException(400, "INVALID_TOTAL", "The order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        var payment = new EshopPayment(order.Id, owner, total, Currency);
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync(ct);

        return ToInfo(order, payment);
    }

    public async Task<IReadOnlyList<OrderInfo>> MyOrdersAsync(string owner, CancellationToken requestAborted)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == owner)
            .OrderByDescending(o => o.Id).ToListAsync(requestAborted);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(requestAborted);
        return orders.Where(o => payments.Any(p => p.OrderId == o.Id))
            .Select(o => ToInfo(o, payments.First(p => p.OrderId == o.Id))).ToList();
    }

    // ===================================================================================================
    // Pay (authorize)
    // ===================================================================================================

    public async Task<OrderInfo> PayAsync(string owner, int orderId, PayOrderRequest request)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;

        var hasCard = request.Card is not null;
        var hasSaved = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
        if (hasCard == hasSaved)
            throw new PaymentException(400, "INVALID_PAYMENT_SOURCE", "Provide either card details or a saved paymentMethodId, not both and not neither.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, payment) = await LoadOwnedAsync(owner, orderId, ct);

        // Double-click / repeat: the hold already exists, that is the success.
        if (payment.Status != PaymentStatus.AwaitingPayment)
        {
            if (payment.Status is PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
                return ToInfo(order, payment);
            throw new PaymentException(409, "ORDER_NOT_PAYABLE", $"The order is {payment.Status} and can no longer be paid.");
        }

        if (request.Amount is { } claimed && ToMinor(claimed) != ToMinor(payment.Amount))
            throw new PaymentException(400, "AMOUNT_MISMATCH", "The amount does not equal the order total.");

        CardRequest source;
        if (hasSaved)
        {
            var method = await _db.PaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == owner && m.VaultId == request.PaymentMethodId, ct)
                ?? throw new PaymentException(404, "PAYMENT_METHOD_NOT_FOUND", "No such saved card.");
            try { await _paypal.GetPaymentToken(method.VaultId, ct); }
            catch (PayPalFailure f) when (f.NotFound)
            {
                _db.PaymentMethods.Remove(method);
                await _db.SaveChangesAsync(ct);
                throw new PaymentException(404, "PAYMENT_METHOD_NOT_FOUND", "No such saved card.");
            }
            catch (PayPalFailure f) { throw Translate(f); }

            source = new CardRequest
            {
                VaultId = method.VaultId,
                StoredCredential = new CardStoredCredential
                {
                    PaymentInitiator = PaymentInitiator.Customer,
                    PaymentType = StoredPaymentSourcePaymentType.OneTime,
                    Usage = StoredPaymentSourceUsageType.Subsequent
                }
            };
            payment.PaymentMethodId = method.VaultId;
            payment.CardBrand = method.Brand;
            payment.CardLastDigits = method.LastDigits;
        }
        else
        {
            var card = request.Card!;
            if (string.IsNullOrWhiteSpace(card.Number) || string.IsNullOrWhiteSpace(card.Expiry))
                throw new PaymentException(400, "INVALID_CARD", "Card number and expiry are required.");
            source = new CardRequest
            {
                Name = card.Name,
                Number = Digits(card.Number),
                Expiry = NormalizeExpiry(card.Expiry),
                SecurityCode = card.SecurityCode
            };
        }

        try
        {
            string paypalOrderId;
            OrderStatus? paypalStatus;
            AuthorizationWithAdditionalData? auth = null;
            CardResponse? cardResponse = null;

            if (payment.PayPalOrderId is { } existing)
            {
                // A previous attempt got as far as creating the PayPal order: continue from PayPal's record.
                var found = await _paypal.GetOrder(existing, ct);
                paypalOrderId = existing;
                paypalStatus = found.Status;
                auth = found.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            }
            else
            {
                var created = await _paypal.CreateOrder(new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            ReferenceId = $"order-{order.Id}",
                            CustomId = $"eshop-order-{order.Id}",
                            Amount = new AmountWithBreakdown { CurrencyCode = payment.Currency, Value = MoneyString(payment.Amount) }
                        }
                    ],
                    PaymentSource = new PaymentSource { Card = source }
                }, RequestId(owner, order.Id, "create", payment.PayAttempts), ct);

                paypalOrderId = created.Id ?? throw new PaymentException(502, "PAYPAL_BAD_RESPONSE", "PayPal returned no order id.");
                paypalStatus = created.Status;
                payment.PayPalOrderId = paypalOrderId;
                payment.PayPalOrderStatus = created.Status?.Value;
                await _db.SaveChangesAsync(ct);
                auth = created.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
                cardResponse = created.PaymentSource?.Card;
            }

            if (paypalStatus == OrderStatus.PayerActionRequired)
                throw await PayerActionRequiredAsync(payment);

            if (auth?.Id is null)
            {
                var authorized = await _paypal.AuthorizeOrder(paypalOrderId, RequestId(owner, order.Id, "authorize", payment.PayAttempts), ct);
                if (authorized.Status == OrderStatus.PayerActionRequired)
                    throw await PayerActionRequiredAsync(payment);
                auth = authorized.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
                cardResponse ??= authorized.PaymentSource?.Card;
            }

            if (auth?.Id is null || auth.Status == AuthorizationStatus.Denied)
            {
                payment.PayAttempts++;
                payment.PayPalOrderId = null; // PayPal order is dead: next attempt starts a new one
                payment.StatusDetail = "Authorization was not granted.";
                await _db.SaveChangesAsync(CancellationToken.None);
                throw new PaymentException(402, "PAYMENT_DECLINED", "The payment was declined.");
            }

            if (ToMinor(ParseMoney(auth.Amount) ?? payment.Amount) != ToMinor(payment.Amount))
                throw new PaymentException(502, "AMOUNT_MISMATCH", "PayPal held a different amount than the order total.");

            payment.AuthorizationId = auth.Id;
            payment.AuthorizationStatus = auth.Status?.Value;
            payment.AuthorizedAt = ParseTime(auth.CreateTime) ?? DateTimeOffset.UtcNow;
            payment.AuthorizationExpiresAt = ParseTime(auth.ExpirationTime);
            payment.Status = PaymentStatus.Authorized;
            payment.StatusDetail = null;
            if (cardResponse is not null)
            {
                payment.CardBrand ??= cardResponse.Brand?.Value;
                payment.CardLastDigits ??= cardResponse.LastDigits;
            }
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorized (authorization {AuthorizationId})", order.Id, payment.AuthorizationId);
            return ToInfo(order, payment);
        }
        catch (PayPalFailure f)
        {
            if (!f.Ambiguous && f.Status is >= 400 and < 500)
            {
                // Rejected (declined card, validation): the next attempt must be a new PayPal request.
                payment.PayAttempts++;
                payment.PayPalOrderId = null;
                payment.StatusDetail = "Last payment attempt was rejected.";
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            throw Translate(f);
        }
    }

    private async Task<PaymentException> PayerActionRequiredAsync(EshopPayment payment)
    {
        payment.PayAttempts++;
        payment.PayPalOrderId = null;
        payment.StatusDetail = "PayPal requires the shopper to approve this payment in a browser; not supported.";
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogWarning("Order {OrderId}: PayPal answered PAYER_ACTION_REQUIRED (browser approval); not supported", payment.OrderId);
        return new PaymentException(409, "PAYER_ACTION_REQUIRED",
            "PayPal requires the shopper to approve this payment in a browser (e.g. 3-D Secure). That round-trip is not supported.");
    }

    // ===================================================================================================
    // Fulfil (capture)
    // ===================================================================================================

    public async Task<OrderInfo> FulfilAsync(int orderId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, payment) = await LoadAsync(orderId, ct);

        switch (payment.Status)
        {
            case PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded:
                return ToInfo(order, payment); // already fulfilled: the capture is the success
            case PaymentStatus.Authorized:
                break;
            case PaymentStatus.AuthorizationExpired:
                throw ExpiredException();
            default:
                throw new PaymentException(409, "ORDER_NOT_FULFILLABLE", $"The order is {payment.Status}; only an authorized order can be fulfilled.");
        }

        try
        {
            // Settle a capture that may have landed before (dropped response / restart).
            if (await TryAdoptExistingCaptureAsync(payment, ct)) return ToInfo(order, payment);

            await RenewIfStaleAsync(payment, ct);

            CapturedPayment captured;
            try
            {
                captured = await _paypal.Capture(payment.AuthorizationId!, CaptureRequestId(order, payment), ct);
            }
            catch (PayPalFailure f) when (!f.Ambiguous && f.HasIssue("EXPIRED", "AUTHORIZATION"))
            {
                // Stale hold detected by PayPal itself: renew once, then capture the renewed hold.
                await ReauthorizeOrExpireAsync(payment, ct, force: true);
                captured = await _paypal.Capture(payment.AuthorizationId!, CaptureRequestId(order, payment), ct);
            }
            catch (PayPalFailure f) when (f.Ambiguous)
            {
                if (await TryAdoptExistingCaptureAsync(payment, ct)) return ToInfo(order, payment);
                // Not found: resend with the SAME request id; PayPal answers with the original result if it had landed.
                captured = await _paypal.Capture(payment.AuthorizationId!, CaptureRequestId(order, payment), ct);
            }

            await ApplyCaptureAsync(payment, captured, ct);
            _logger.LogInformation("Order {OrderId} captured (capture {CaptureId})", order.Id, payment.CaptureId);
            return ToInfo(order, payment);
        }
        catch (PayPalFailure f)
        {
            throw !f.Ambiguous && f.Status is 400 or 403 or 404 or 409 or 422
                ? new PaymentException(409, "CAPTURE_REFUSED",
                    "PayPal refused to capture this authorization. If it has expired or been voided, ask the shopper to pay the order again.",
                    f.DebugId, f)
                : Translate(f);
        }
    }

    private static string CaptureRequestId(EshopOrder order, EshopPayment payment) =>
        RequestId(order.BuyerId, order.Id, "capture:" + payment.AuthorizationId, 0);

    private async Task<bool> TryAdoptExistingCaptureAsync(EshopPayment payment, CancellationToken ct)
    {
        try
        {
            var auth = await _paypal.GetAuthorization(payment.AuthorizationId!, ct);
            if (auth.Status != AuthorizationStatus.Captured && auth.Status != AuthorizationStatus.PartiallyCaptured) return false;
            var order = await _paypal.GetOrder(payment.PayPalOrderId!, ct);
            var cap = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault(c => c.Id is not null);
            if (cap?.Id is null) return false;
            var full = await _paypal.GetCapture(cap.Id, ct);
            await ApplyCaptureAsync(payment, full, ct);
            return true;
        }
        catch (PayPalFailure) { return false; }
    }

    private async Task RenewIfStaleAsync(EshopPayment payment, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var age = now - (payment.AuthorizedAt ?? now);
        var expired = payment.AuthorizationExpiresAt is { } exp && now >= exp;
        if (age < HonourPeriod && !expired) return;
        await ReauthorizeOrExpireAsync(payment, ct, force: expired);
    }

    /// <summary>Renews a stale hold. If renewal is impossible the operator gets an actionable message.</summary>
    private async Task ReauthorizeOrExpireAsync(EshopPayment payment, CancellationToken ct, bool force)
    {
        var now = DateTimeOffset.UtcNow;
        var age = now - (payment.AuthorizedAt ?? now);
        if (age > MaxRenewAge)
        {
            await MarkExpiredAsync(payment, "Authorization is older than 29 days and can no longer be renewed.");
            throw ExpiredException();
        }

        try
        {
            var renewed = await _paypal.Reauthorize(payment.AuthorizationId!,
                new SdkMoney { CurrencyCode = payment.Currency, Value = MoneyString(payment.Amount) },
                RequestId("reauth", payment.OrderId, payment.AuthorizationId!, 0), ct);
            if (renewed.Id is not null) payment.AuthorizationId = renewed.Id;
            payment.AuthorizationStatus = renewed.Status?.Value ?? payment.AuthorizationStatus;
            payment.AuthorizedAt = now;
            payment.AuthorizationExpiresAt = ParseTime(renewed.ExpirationTime) ?? payment.AuthorizationExpiresAt;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId}: stale authorization renewed", payment.OrderId);
        }
        catch (PayPalFailure f) when (!f.Ambiguous)
        {
            if (force)
            {
                await MarkExpiredAsync(payment, "PayPal could not renew the authorization.");
                throw ExpiredException(f.DebugId);
            }
            // The honour period is advisory: renewal may be unsupported for this instrument; PayPal's capture decides.
            _logger.LogWarning("Order {OrderId}: reauthorization refused ({Status}); trying capture on the existing hold", payment.OrderId, f.Status);
        }
    }

    private async Task MarkExpiredAsync(EshopPayment payment, string detail)
    {
        payment.Status = PaymentStatus.AuthorizationExpired;
        payment.StatusDetail = detail;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static PaymentException ExpiredException(string? debugId = null) => new(409, "AUTHORIZATION_EXPIRED",
        "The authorization expired and can no longer be renewed. The money was not captured: ask the shopper to pay the order again (POST /api/orders/{id}/pay).",
        debugId);

    private async Task ApplyCaptureAsync(EshopPayment payment, CapturedPayment captured, CancellationToken ct)
    {
        if (captured.Id is null) throw new PaymentException(502, "PAYPAL_BAD_RESPONSE", "PayPal returned no capture id.");
        if (captured.Status == CaptureStatus.Declined || captured.Status == CaptureStatus.Failed)
            throw new PaymentException(402, "CAPTURE_DECLINED", "PayPal declined the capture.");

        // Fee and net proceeds are PayPal's own numbers; re-read when the capture answer omitted them.
        var breakdown = captured.SellerReceivableBreakdown;
        if (breakdown?.PaypalFee is null || breakdown.NetAmount is null)
        {
            try { breakdown = (await _paypal.GetCapture(captured.Id, ct)).SellerReceivableBreakdown ?? breakdown; }
            catch (PayPalFailure) { /* keep what we have; the capture itself succeeded */ }
        }

        payment.CaptureId = captured.Id;
        payment.CaptureStatus = captured.Status?.Value;
        payment.CapturedAmount = ParseMoney(captured.Amount) ?? payment.Amount;
        payment.PayPalFee = ParseMoney(breakdown?.PaypalFee);
        payment.NetAmount = ParseMoney(breakdown?.NetAmount);
        payment.CapturedAt = DateTimeOffset.UtcNow;
        payment.AuthorizationStatus = AuthorizationStatus.Captured.Value;
        payment.Status = PaymentStatus.Captured;
        payment.StatusDetail = null;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ===================================================================================================
    // Cancel (void)
    // ===================================================================================================

    public async Task<OrderInfo> CancelAsync(int orderId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, payment) = await LoadAsync(orderId, ct);

        switch (payment.Status)
        {
            case PaymentStatus.Voided:
                return ToInfo(order, payment);
            case PaymentStatus.AwaitingPayment or PaymentStatus.AuthorizationExpired:
                payment.Status = PaymentStatus.Voided;
                payment.StatusDetail = "Cancelled before any money was held.";
                await _db.SaveChangesAsync(ct);
                return ToInfo(order, payment);
            case PaymentStatus.Authorized:
                break;
            default:
                throw new PaymentException(409, "ORDER_NOT_CANCELLABLE", "The order was already fulfilled; refund it instead (POST /api/orders/{id}/refunds).");
        }

        try
        {
            try
            {
                await _paypal.Void(payment.AuthorizationId!, RequestId("void", order.Id, payment.AuthorizationId!, 0), ct);
            }
            catch (PayPalFailure f) when (f.Ambiguous)
            {
                // PayPal answers a void with an empty body; judge it by what PayPal holds.
                var current = await _paypal.GetAuthorization(payment.AuthorizationId!, ct);
                if (current.Status != AuthorizationStatus.Voided) throw;
            }
            payment.Status = PaymentStatus.Voided;
            payment.AuthorizationStatus = AuthorizationStatus.Voided.Value;
            payment.StatusDetail = "Cancelled: the held funds were released.";
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} cancelled, authorization voided", order.Id);
            return ToInfo(order, payment);
        }
        catch (PayPalFailure f) { throw Translate(f); }
    }

    // ===================================================================================================
    // Refunds
    // ===================================================================================================

    public async Task<(OrderInfo Order, RefundInfo Refund)> RefundAsync(string owner, int orderId, RefundOrderRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Trim().Length > 64)
            throw new PaymentException(400, "IDEMPOTENCY_KEY_REQUIRED", "idempotencyKey is required (1-64 characters).");
        if (request.Amount is <= 0)
            throw new PaymentException(400, "INVALID_AMOUNT", "The refund amount must be greater than zero.");
        if (request.Amount is { } rounded && decimal.Round(rounded, 2) != rounded)
            throw new PaymentException(400, "INVALID_AMOUNT", "The refund amount has more than 2 decimals.");

        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, payment) = await LoadOwnedAsync(owner, orderId, ct);
        var key = request.IdempotencyKey.Trim();

        // Same key again: the stored refund is the answer; it never refunds twice.
        var prior = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        if (prior is not null)
        {
            if (request.Amount is { } a && ToMinor(a) != ToMinor(prior.Amount))
                throw new PaymentException(409, "IDEMPOTENCY_KEY_REUSED", "This idempotencyKey was already used for a refund of a different amount.");
            return (ToInfo(order, payment), ToRefundInfo(prior));
        }

        if (payment.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded) || payment.CaptureId is null)
            throw new PaymentException(409, "ORDER_NOT_REFUNDABLE", payment.Status == PaymentStatus.Refunded
                ? "The order is already fully refunded."
                : "Only a fulfilled (captured) order can be refunded; cancel it instead if it was not fulfilled.");

        var captured = payment.CapturedAmount ?? payment.Amount;
        var remaining = ToMinor(captured) - ToMinor(payment.RefundedTotal());
        var wanted = request.Amount is { } req ? ToMinor(req) : remaining;
        if (wanted <= 0 || wanted > remaining)
            throw new PaymentException(409, "REFUND_EXCEEDS_CAPTURE",
                $"Only {FromMinor(remaining).ToString("0.00", CultureInfo.InvariantCulture)} {payment.Currency} is still refundable.");

        var amount = new SdkMoney { CurrencyCode = payment.Currency, Value = MoneyString(FromMinor(wanted)) };
        var requestId = RequestId(order.BuyerId, order.Id, "refund:" + payment.CaptureId + ":" + key, 0);
        try
        {
            Refund result;
            try { result = await _paypal.RefundCapture(payment.CaptureId, amount, requestId, ct); }
            catch (PayPalFailure f) when (f.Ambiguous)
            {
                // Same request id: PayPal answers with the original refund if it had landed.
                result = await _paypal.RefundCapture(payment.CaptureId, amount, requestId, ct);
            }

            if (result.Id is null) throw new PaymentException(502, "PAYPAL_BAD_RESPONSE", "PayPal returned no refund id.");
            var row = new PaymentRefund(key, result.Id, result.Status?.Value ?? "PENDING", FromMinor(wanted));
            payment.AddRefund(row);
            payment.Status = ToMinor(payment.RefundedTotal()) >= ToMinor(captured) ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} refund {RefundId} recorded", order.Id, row.RefundId);
            return (ToInfo(order, payment), ToRefundInfo(row));
        }
        catch (PayPalFailure f)
        {
            throw !f.Ambiguous && f.Status is 400 or 403 or 409 or 422
                ? new PaymentException(409, "REFUND_REFUSED", "PayPal refused the refund.", f.DebugId, f)
                : Translate(f);
        }
    }

    // ===================================================================================================
    // Saved cards
    // ===================================================================================================

    public async Task<PaymentMethodInfo> SaveCardAsync(string owner, SaveCardRequest request)
    {
        var card = request.Card;
        if (card is null || string.IsNullOrWhiteSpace(card.Number) || string.IsNullOrWhiteSpace(card.Expiry))
            throw new PaymentException(400, "INVALID_CARD", "Card number and expiry are required.");

        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"cards:{owner}", ct);

        var customerId = CustomerId(owner);
        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : RequestId(owner, 0, "vault:" + request.IdempotencyKey, 0);
        try
        {
            var token = await _paypal.CreatePaymentToken(new PaymentTokenRequest
            {
                Customer = new Customer { MerchantCustomerId = customerId },
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Card = new PaymentTokenRequestCard
                    {
                        Name = card.Name,
                        Number = Digits(card.Number),
                        Expiry = NormalizeExpiry(card.Expiry),
                        SecurityCode = card.SecurityCode
                    }
                }
            }, key, ct);

            if (token.Id is null) throw new PaymentException(502, "PAYPAL_BAD_RESPONSE", "PayPal returned no payment token.");

            var existing = await _db.PaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == owner && m.VaultId == token.Id, ct);
            if (existing is null)
            {
                var c = token.PaymentSource?.Card;
                existing = new EshopPaymentMethod(owner, token.Id, token.Customer?.Id ?? customerId,
                    c?.Brand?.Value, c?.LastDigits ?? LastFour(card.Number), c?.Expiry ?? NormalizeExpiry(card.Expiry), c?.Name ?? card.Name);
                _db.PaymentMethods.Add(existing);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            return ToInfo(existing);
        }
        catch (PayPalFailure f) { throw Translate(f); }
    }

    public async Task<IReadOnlyList<PaymentMethodInfo>> ListCardsAsync(string owner, CancellationToken requestAborted)
    {
        var rows = await _db.PaymentMethods.Where(m => m.OwnerId == owner).OrderBy(m => m.Id).ToListAsync(requestAborted);
        return rows.Select(ToInfo).ToList();
    }

    public async Task DeleteCardAsync(string owner, string paymentMethodId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync($"cards:{owner}", ct);
        var row = await _db.PaymentMethods.FirstOrDefaultAsync(m => m.OwnerId == owner && m.VaultId == paymentMethodId, ct)
            ?? throw new PaymentException(404, "PAYMENT_METHOD_NOT_FOUND", "No such saved card.");
        try
        {
            await _paypal.DeletePaymentToken(row.VaultId, ct);
        }
        catch (PayPalFailure f) when (f.NotFound) { /* already gone at PayPal: the goal is reached */ }
        catch (PayPalFailure f) { throw Translate(f); }
        _db.PaymentMethods.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ===================================================================================================
    // Reconciliation
    // ===================================================================================================

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken requestAborted)
    {
        if (from >= to) throw new PaymentException(400, "INVALID_RANGE", "'from' must be earlier than 'to'.");
        from = from.ToUniversalTime();
        to = to.ToUniversalTime();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = cts.Token;

        var report = new ReconciliationReport { From = from, To = to, Complete = true };
        var rows = new List<ReconRow>();
        const int pageSize = 500;
        const int maxPagesPerWindow = 200;

        // PayPal allows at most 31 days per search: walk the range in 30-day windows, every page of each.
        for (var start = from; start < to; start = start.AddDays(30))
        {
            var end = start.AddDays(30) < to ? start.AddDays(30) : to;
            report.Windows++;
            var page = 1;
            var totalPages = 1;
            while (page <= totalPages)
            {
                if (page > maxPagesPerWindow)
                {
                    report.Complete = false;
                    report.Warning = $"A window had more than {maxPagesPerWindow} pages; the report is partial.";
                    break;
                }
                try
                {
                    var result = await _paypal.SearchTransactions(Rfc3339(start), Rfc3339(end), page, pageSize, ct);
                    report.PagesFetched++;
                    totalPages = result.TotalPages ?? 1;
                    report.LastRefreshed = result.LastRefreshedDatetime ?? report.LastRefreshed;
                    foreach (var d in result.TransactionDetails ?? [])
                        if (d.TransactionInfo is { } t) rows.Add(new ReconRow(t));
                }
                catch (PayPalFailure f)
                {
                    report.Complete = false;
                    report.Warning = $"PayPal transaction search failed (status {f.Status}, debug id {f.DebugId}); the report is partial.";
                    goto doneFetching;
                }
                page++;
            }
        }
        doneFetching:
        report.PayPalTransactionCount = rows.Count;

        // eShop's side: payments with a capture/refund PayPal might list.
        var ids = rows.Select(r => r.TransactionId).Where(s => s != null).Select(s => s!).Distinct().ToList();
        var payments = new List<EshopPayment>();
        foreach (var chunk in ids.Chunk(500))
        {
            var part = await _db.Payments.Include(p => p.Refunds)
                .Where(p => (p.CaptureId != null && chunk.Contains(p.CaptureId)) || p.Refunds.Any(r => chunk.Contains(r.RefundId)))
                .ToListAsync(ct);
            payments.AddRange(part.Where(p => payments.All(x => x.Id != p.Id)));
        }
        var seen = new HashSet<string>();
        foreach (var r in rows)
        {
            var byCapture = payments.FirstOrDefault(p => r.TransactionId != null && p.CaptureId == r.TransactionId);
            var byRefund = payments.FirstOrDefault(p => r.TransactionId != null && p.Refunds.Any(x => x.RefundId == r.TransactionId));
            // Only PayPal's own ids tie a transaction to an eShop payment. custom_id (eshop-order-N) is informational:
            // order numbers can repeat across deployments/databases sharing one PayPal account.
            var hit = byCapture ?? byRefund;
            var matchedBy = byCapture is not null ? "capture" : byRefund is not null ? "refund" : null;

            var entry = new ReconciliationEntry(r.TransactionId, r.EventCode, r.Status, r.Amount, r.Currency, r.InitiatedAt, r.InvoiceId, r.CustomField,
                hit?.OrderId, matchedBy);
            if (hit is null) report.PayPalOnly.Add(entry);
            else
            {
                report.Matched.Add(entry);
                if (r.TransactionId != null) seen.Add(r.TransactionId);
            }
        }

        // eShop says money moved in the range but PayPal's report has no such transaction.
        var inRange = await _db.Payments.Include(p => p.Refunds)
            .Where(p => p.CaptureId != null && p.CapturedAt >= from && p.CapturedAt <= to).ToListAsync(ct);
        foreach (var p in inRange)
        {
            if (!seen.Contains(p.CaptureId!))
                report.EshopOnly.Add(new EshopOnlyEntry(p.OrderId, "capture", p.CaptureId!, p.CapturedAmount ?? p.Amount, p.Currency, p.CapturedAt));
            foreach (var rf in p.Refunds.Where(rf => rf.CreatedAt >= from && rf.CreatedAt <= to && !seen.Contains(rf.RefundId)))
                report.EshopOnly.Add(new EshopOnlyEntry(p.OrderId, "refund", rf.RefundId, rf.Amount, p.Currency, rf.CreatedAt));
        }
        return report;
    }

    // ===================================================================================================
    // Helpers
    // ===================================================================================================

    private async Task<(EshopOrder, EshopPayment)> LoadOwnedAsync(string owner, int orderId, CancellationToken ct)
    {
        var (order, payment) = await LoadCoreAsync(orderId, ct);
        // Someone else's order looks exactly like a missing one.
        if (order is null || payment is null || order.BuyerId != owner)
            throw new PaymentException(404, "ORDER_NOT_FOUND", "No such order.");
        return (order, payment);
    }

    private async Task<(EshopOrder, EshopPayment)> LoadAsync(int orderId, CancellationToken ct)
    {
        var (order, payment) = await LoadCoreAsync(orderId, ct);
        if (order is null || payment is null)
            throw new PaymentException(404, "ORDER_NOT_FOUND", "No such order.");
        return (order, payment);
    }

    private async Task<(EshopOrder?, EshopPayment?)> LoadCoreAsync(int orderId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        var payment = order is null ? null : await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        return (order, payment);
    }

    private PaymentException Translate(PayPalFailure f)
    {
        if (f.Ambiguous)
            return new PaymentException(504, "PAYPAL_OUTCOME_UNKNOWN",
                "PayPal did not give a usable answer; the operation may or may not have happened. Repeat the same request: it is safe and will converge on PayPal's record.",
                f.DebugId, f);
        var paying = f.Operation is "CreateOrder" or "AuthorizeOrder";
        return f.Status switch
        {
            401 or 403 => new PaymentException(502, "PAYMENT_PROVIDER_UNAVAILABLE", "The payment provider refused the merchant credentials or permissions.", f.DebugId, f),
            429 => new PaymentException(503, "PAYMENT_PROVIDER_BUSY", "The payment provider is busy; try again shortly.", f.DebugId, f),
            404 => new PaymentException(404, "PAYPAL_NOT_FOUND", "PayPal does not know the referenced payment object.", f.DebugId, f),
            400 or 422 => new PaymentException(paying ? 402 : 422, paying ? "PAYMENT_DECLINED" : "PAYMENT_REJECTED",
                "PayPal rejected the request" + (f.Issues.Count > 0 ? $" ({string.Join(", ", f.Issues.Take(3))})." : "."), f.DebugId, f),
            _ => new PaymentException(502, "PAYMENT_PROVIDER_ERROR", "The payment provider failed to process the request.", f.DebugId, f)
        };
    }

    private static OrderInfo ToInfo(EshopOrder order, EshopPayment p) => new(
        order.Id, order.OrderDate, p.Amount, p.Currency,
        order.OrderItems.Select(i => new OrderLineInfo(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
        new PaymentInfo(p.Status.ToString(), p.Amount, p.Currency, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus,
            p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.RefundedTotal(),
            p.CardBrand, p.CardLastDigits, p.StatusDetail, p.Refunds.Select(ToRefundInfo).ToList()));

    private static RefundInfo ToRefundInfo(PaymentRefund r) => new(r.RefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt);
    private static PaymentMethodInfo ToInfo(EshopPaymentMethod m) => new(m.VaultId, m.Brand, m.LastDigits, m.Expiry, m.CardholderName);

    private static decimal Round(decimal v) => decimal.Round(v, 2, MidpointRounding.AwayFromZero);
    private static long ToMinor(decimal v) => (long)decimal.Round(v * 100m, 0, MidpointRounding.AwayFromZero);
    private static decimal FromMinor(long minor) => minor / 100m;
    private static string MoneyString(decimal v) => Round(v).ToString("0.00", CultureInfo.InvariantCulture);
    private static decimal? ParseMoney(SdkMoney? m) =>
        m is not null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
    private static string Rfc3339(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private static string Digits(string s) => new(s.Where(char.IsDigit).ToArray());
    private static string? LastFour(string? n) => n is null ? null : Digits(n) is { Length: >= 4 } d ? d[^4..] : null;

    private static int? OrderIdFrom(string? custom) =>
        custom is not null && custom.StartsWith("eshop-order-", StringComparison.Ordinal)
        && int.TryParse(custom.AsSpan("eshop-order-".Length), out var id) ? id : null;

    private static string NormalizeExpiry(string expiry)
    {
        var e = expiry.Trim();
        if (e.Length == 7 && e[4] == '-') return e; // YYYY-MM
        var parts = e.Split('/', '-');
        if (parts.Length == 2 && int.TryParse(parts[0], out var mm) && int.TryParse(parts[1], out var yy))
        {
            if (yy < 100) yy += 2000;
            return $"{yy:0000}-{mm:00}";
        }
        throw new PaymentException(400, "INVALID_CARD", "Card expiry must look like YYYY-MM or MM/YY.");
    }

    /// <summary>Stable id for one intent (who asked for what). Always 1-108 chars as PayPal requires.</summary>
    private static string RequestId(string who, int orderId, string what, int attempt) =>
        "esw-" + Hash($"{who}|{orderId}|{what}|{attempt}")[..40];

    private static string CustomerId(string owner) => "esw" + Hash("customer|" + owner)[..24];
    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
}

internal sealed class ReconRow
{
    public ReconRow(TransactionInformation t)
    {
        TransactionId = t.TransactionId;
        EventCode = t.TransactionEventCode;
        Status = t.TransactionStatus;
        Amount = t.TransactionAmount?.Value;
        Currency = t.TransactionAmount?.CurrencyCode;
        InitiatedAt = t.TransactionInitiationDate;
        InvoiceId = t.InvoiceId;
        CustomField = t.CustomField;
    }
    public string? TransactionId { get; }
    public string? EventCode { get; }
    public string? Status { get; }
    public string? Amount { get; }
    public string? Currency { get; }
    public string? InitiatedAt { get; }
    public string? InvoiceId { get; }
    public string? CustomField { get; }
}
