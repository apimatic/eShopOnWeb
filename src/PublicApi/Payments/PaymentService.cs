using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using Order = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using Address = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;
using VaultCustomer = Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate.VaultCustomer;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Orchestrates payments and saved cards. All operations on one eShop order (pay, fulfil, cancel, refund) share
/// one in-process turn; PayPal's own records (found by the keys we send) settle repeats and dropped calls.
/// </summary>
public class PaymentService
{
    private static readonly Address PlaceholderAddress = new("N/A", "N/A", "N/A", "N/A", "00000");
    private const int MaxReauthorizeDays = 29; // PayPal: no renewal 30+ days after the original authorization
    private const int MaxLinesPerOrder = 50;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly KeyedGate _gate;
    private readonly PayPalOptions _options;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, KeyedGate gate, IOptions<PayPalOptions> options,
        ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _gate = gate;
        _options = options.Value;
        _logger = logger;
    }

    // ====================================================================================================
    // Orders
    // ====================================================================================================

    public async Task<PlaceOrderResponse> PlaceOrderAsync(string user, PlaceOrderRequest request, CancellationToken ct)
    {
        if (request.Items is null || request.Items.Count == 0)
            throw PaymentException.BadRequest("An order needs at least one item.");
        if (request.Items.Count > MaxLinesPerOrder)
            throw PaymentException.BadRequest($"An order can have at most {MaxLinesPerOrder} lines.");
        if (request.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw PaymentException.BadRequest("Quantities must be between 1 and 1000.");

        var quantities = request.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = quantities.Keys.ToList();
        var catalog = await _db.CatalogItems.AsNoTracking().Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw PaymentException.BadRequest($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var lines = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "n/a" : c.PictureUri),
            c.Price, quantities[c.Id])).ToList();

        var ship = request.ShipToAddress is { } a
            ? new Address(a.Street ?? "N/A", a.City ?? "N/A", a.State ?? "N/A", a.Country ?? "N/A", a.ZipCode ?? "00000")
            : PlaceholderAddress;

        var order = new Order(user, ship, lines);
        var total = Math.Round(order.Total(), 2);
        if (total <= 0) throw PaymentException.BadRequest("The order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        await EnsurePaymentAsync(order.Id, user, total, ct);
        return new PlaceOrderResponse(Guid.NewGuid(), order.Id, total, _paypal.Currency, PaymentState.AwaitingPayment);
    }

    public async Task<List<OrderView>> MyOrdersAsync(string user, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems)
            .Where(o => o.BuyerId == user).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var views = new List<OrderView>();
        foreach (var o in orders)
        {
            var payment = payments.TryGetValue(o.Id, out var p) ? p : new Payment
            {
                OrderId = o.Id, BuyerId = user, Amount = Math.Round(o.Total(), 2), Currency = _paypal.Currency,
            };
            views.Add(new OrderView(o.Id, o.OrderDate, Math.Round(o.Total(), 2),
                o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
                ToView(payment)));
        }
        return views;
    }

    // ====================================================================================================
    // Pay: authorize (hold) the order total
    // ====================================================================================================

    public async Task<PaymentActionResponse> PayAsync(string user, int orderId, PayRequest request, CancellationToken ct)
    {
        var hasMethod = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
        if (hasMethod == (request.Card is not null))
            throw PaymentException.BadRequest("Provide either card details or a paymentMethodId, not both and not neither.");

        await LoadOrderAsync(orderId, user, admin: false, ct);

        CardRequest card;
        SavedPaymentMethod? saved = null;
        if (hasMethod)
        {
            var vaultId = request.PaymentMethodId!.Trim();
            saved = await _db.SavedPaymentMethods.AsNoTracking()
                .FirstOrDefaultAsync(m => m.UserName == user && m.VaultId == vaultId && !m.Deleted, ct)
                ?? throw PaymentException.NotFound("Saved card");
            card = new CardRequest { VaultId = saved.VaultId };
        }
        else
        {
            var c = request.Card!;
            card = new CardRequest
            {
                Number = Digits(c.Number, 12, 19, "card number"),
                Expiry = NormalizeExpiry(c.Expiry),
                SecurityCode = string.IsNullOrWhiteSpace(c.SecurityCode) ? null : Digits(c.SecurityCode, 3, 4, "security code"),
                Name = c.Name,
                BillingAddress = ToBilling(c.BillingAddress),
            };
        }

        return await _gate.RunAsync(OrderGate(orderId), async () =>
        {
            var payment = await LoadPaymentFreshAsync(orderId, ct);
            if (payment.State != PaymentState.AwaitingPayment)
            {
                if (payment.State == PaymentState.Cancelled)
                    throw PaymentException.Conflict("order_cancelled", "This order was cancelled and can no longer be paid.");
                return new PaymentActionResponse(orderId, ToView(payment)); // already authorized: the repeat gets the success
            }

            try
            {
                if (payment.PayPalOrderId is null)
                {
                    var attempt = payment.Attempt;
                    var created = await Settle(() => _paypal.CreateOrder($"eshop-{payment.Reference}-create-{attempt}",
                        $"eshop-{orderId}", payment.Amount, ct));
                    payment.PayPalOrderId = created.Id ?? throw new PaymentException(HttpStatusCode.BadGateway, "paypal_unexpected", "PayPal returned no order id.");
                    await SaveAsync(payment, ct);
                }

                // Find: a hold may already exist (an earlier request whose answer was lost).
                var authorization = FirstAuthorization(await _paypal.GetOrder(payment.PayPalOrderId, ct));
                CardResponse? cardResponse = null;
                if (authorization is null)
                {
                    var paypalOrderId = payment.PayPalOrderId;
                    var attempt = payment.Attempt;
                    OrderAuthorizeResponse? response = null;
                    try
                    {
                        response = await Settle(() => _paypal.AuthorizeOrder(paypalOrderId, $"eshop-{payment.Reference}-auth-{attempt}", card, ct));
                    }
                    catch (PayPalException ex) when (ex.OutcomeUnknown)
                    {
                        authorization = FirstAuthorization(await _paypal.GetOrder(paypalOrderId, ct));
                        if (authorization is null) throw;
                    }

                    if (response is not null)
                    {
                        if (response.Status == OrderStatus.PayerActionRequired || response.Links?.Any(l => l.Rel == "approve" || l.Rel == "payer-action") == true)
                            throw PaymentException.Conflict("payer_approval_required",
                                "PayPal requires the shopper to approve this payment in a browser, which this API does not support.");
                        authorization = response.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
                        cardResponse = response.PaymentSource?.Card;
                    }
                }

                if (authorization?.Id is null)
                    throw new PaymentException(HttpStatusCode.BadGateway, "paypal_unexpected", "PayPal did not return an authorization.");
                if (authorization.Status == AuthorizationStatus.Denied)
                    throw new PayPalException("The payment was denied.", 422, "DENIED");
                if (PayPalGateway.Parse(authorization.Amount) is { } held && held != payment.Amount)
                {
                    try { await _paypal.Void(authorization.Id, $"eshop-{payment.Reference}-void", ct); } catch (PayPalException) { /* best effort */ }
                    throw PaymentException.Conflict("amount_mismatch",
                        $"PayPal held {PayPalGateway.Format(held)} but the order total is {PayPalGateway.Format(payment.Amount)}; the hold was released. Please retry.");
                }

                payment.AuthorizationId = authorization.Id;
                payment.AuthorizationStatus = authorization.Status?.Value ?? "CREATED";
                payment.AuthorizationExpiresAt = ParseTime(authorization.ExpirationTime);
                payment.AuthorizedAt = ParseTime(authorization.CreateTime) ?? DateTimeOffset.UtcNow;
                payment.PaymentSource = cardResponse is { } cr
                    ? Describe(cr.Brand?.Value, cr.LastDigits)
                    : saved is not null ? Describe(saved.Brand, saved.LastDigits) : Describe(null, LastFour(card.Number));
                payment.State = PaymentState.Authorized;
                await SaveAsync(payment, ct);
                _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId}",
                    orderId, payment.PayPalOrderId, payment.AuthorizationId);
                return new PaymentActionResponse(orderId, ToView(payment));
            }
            catch (PayPalException ex) when (ex.IsRejection)
            {
                // A declined attempt: the next attempt (e.g. another card) starts on a fresh PayPal order.
                payment.Attempt++;
                payment.PayPalOrderId = null;
                await SaveAsync(payment, ct);
                var declined = ex.Issue is { } i && (i.Contains("DECLINE") || i.Contains("INSTRUMENT") || i.Contains("DENIED") || i.Contains("CARD"));
                throw new PaymentException(declined ? HttpStatusCode.PaymentRequired : HttpStatusCode.UnprocessableEntity,
                    declined ? "payment_declined" : (ex.Issue?.ToLowerInvariant() ?? "paypal_rejected"),
                    $"PayPal did not authorize the payment{(ex.Issue is null ? "" : $" ({ex.Issue})")}. {ex.Message}", ex);
            }
            catch (PayPalException ex)
            {
                throw PaymentException.FromPayPal(ex, "the authorization");
            }
        });
    }

    // ====================================================================================================
    // Fulfil: capture the held money (renewing a stale hold)
    // ====================================================================================================

    public Task<PaymentActionResponse> FulfilAsync(int orderId, CancellationToken ct) =>
        _gate.RunAsync(OrderGate(orderId), async () =>
        {
            await LoadOrderAsync(orderId, null, admin: true, ct);
            var payment = await LoadPaymentFreshAsync(orderId, ct);

            if (payment.State is PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded)
                return new PaymentActionResponse(orderId, ToView(payment)); // a repeat of a completed fulfilment
            if (payment.State != PaymentState.Authorized || payment.AuthorizationId is null)
                throw PaymentException.Conflict("not_authorized",
                    $"The order cannot be fulfilled: its payment is '{payment.State}', not 'Authorized'.");

            try
            {
                var auth = await _paypal.GetAuthorization(payment.AuthorizationId, ct);
                if (auth.Status == AuthorizationStatus.Captured)
                {
                    await AdoptCaptureAsync(payment, ct);
                    if (payment.State == PaymentState.Captured) return new PaymentActionResponse(orderId, ToView(payment));
                }
                if (auth.Status == AuthorizationStatus.Voided)
                    throw PaymentException.Conflict("authorization_voided",
                        "The authorization was voided at PayPal; cancel the order and ask the shopper to pay again.");

                var renewed = false;
                var expiry = ParseTime(auth.ExpirationTime) ?? payment.AuthorizationExpiresAt;
                if (expiry is { } e && e <= DateTimeOffset.UtcNow)
                {
                    await RenewAsync(payment, ct);
                    renewed = true;
                }

                CapturedPayment capture;
                try
                {
                    capture = await CaptureAsync(payment, ct);
                }
                catch (PayPalException ex) when (ex.IsRejection && !renewed)
                {
                    _logger.LogInformation("Capture for order {OrderId} was refused ({Issue}); trying to renew the authorization", orderId, ex.Issue);
                    await RenewAsync(payment, ct);
                    capture = await CaptureAsync(payment, ct);
                }
                catch (PayPalException ex) when (ex.OutcomeUnknown)
                {
                    await AdoptCaptureAsync(payment, ct);
                    if (payment.State != PaymentState.Captured) throw;
                    return new PaymentActionResponse(orderId, ToView(payment));
                }

                await RecordCaptureAsync(payment, capture.Id, capture.Status, capture.Amount, capture.SellerReceivableBreakdown, ct);
                return new PaymentActionResponse(orderId, ToView(payment));
            }
            catch (PayPalException ex) when (ex.IsRejection)
            {
                throw new PaymentException(HttpStatusCode.UnprocessableEntity, ex.Issue?.ToLowerInvariant() ?? "capture_rejected",
                    $"PayPal refused the capture{(ex.Issue is null ? "" : $" ({ex.Issue})")}: {ex.Message}", ex);
            }
            catch (PayPalException ex)
            {
                throw PaymentException.FromPayPal(ex, "the capture");
            }
        });

    private Task<CapturedPayment> CaptureAsync(Payment payment, CancellationToken ct)
    {
        var authId = payment.AuthorizationId!;
        var requestId = $"eshop-{payment.Reference}-capture-{payment.Reauthorizations}";
        return Settle(() => _paypal.Capture(authId, requestId, payment.Amount, ct));
    }

    /// <summary>Re-authorizes a stale hold. Fails in operator-actionable terms when it can no longer be renewed.</summary>
    private async Task RenewAsync(Payment payment, CancellationToken ct)
    {
        var age = DateTimeOffset.UtcNow - (payment.AuthorizedAt ?? payment.CreatedAt);
        if (age.TotalDays >= MaxReauthorizeDays)
            throw PaymentException.Conflict("authorization_not_renewable",
                $"The PayPal authorization for this order was made on {payment.AuthorizedAt:yyyy-MM-dd} and has expired; PayPal cannot renew an authorization " +
                $"older than {MaxReauthorizeDays} days. Cancel this order (POST /api/orders/{payment.OrderId}/cancel) and ask the shopper to pay again.");
        try
        {
            var authId = payment.AuthorizationId!;
            var requestId = $"eshop-{payment.Reference}-reauth-{payment.Reauthorizations + 1}";
            var renewed = await Settle(() => _paypal.Reauthorize(authId, requestId, payment.Amount, ct));
            payment.AuthorizationId = renewed.Id ?? payment.AuthorizationId;
            payment.AuthorizationStatus = renewed.Status?.Value ?? payment.AuthorizationStatus;
            payment.AuthorizationExpiresAt = ParseTime(renewed.ExpirationTime) ?? payment.AuthorizationExpiresAt;
            payment.Reauthorizations++;
            await SaveAsync(payment, ct);
        }
        catch (PayPalException ex) when (ex.IsRejection)
        {
            throw PaymentException.Conflict("authorization_not_renewable",
                $"The PayPal authorization for this order has expired and PayPal refused to renew it ({ex.Issue ?? ex.Message}). " +
                $"Cancel this order (POST /api/orders/{payment.OrderId}/cancel) and ask the shopper to pay again.");
        }
    }

    /// <summary>Looks at PayPal's own record for a capture of this order and, if there is one, stores it.</summary>
    private async Task AdoptCaptureAsync(Payment payment, CancellationToken ct)
    {
        var order = await _paypal.GetOrder(payment.PayPalOrderId!, ct);
        var capture = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?
            .FirstOrDefault(c => c.Status != CaptureStatus.Declined && c.Status != CaptureStatus.Failed && c.Id is not null);
        if (capture is null) return;
        await RecordCaptureAsync(payment, capture.Id, capture.Status, capture.Amount, capture.SellerReceivableBreakdown, ct);
    }

    private async Task RecordCaptureAsync(Payment payment, string? captureId, CaptureStatus? status, Money? amount,
        SellerReceivableBreakdown? breakdown, CancellationToken ct)
    {
        if (captureId is null) throw new PaymentException(HttpStatusCode.BadGateway, "paypal_unexpected", "PayPal returned no capture id.");
        if (status == CaptureStatus.Declined || status == CaptureStatus.Failed)
            throw PaymentException.Unprocessable("capture_declined", $"PayPal reported the capture as {status}.");

        var fee = PayPalGateway.Parse(breakdown?.PaypalFee);
        var net = PayPalGateway.Parse(breakdown?.NetAmount);
        if (fee is null || net is null)
        {
            try
            {
                var full = await _paypal.GetCapture(captureId, ct);
                fee ??= PayPalGateway.Parse(full.SellerReceivableBreakdown?.PaypalFee);
                net ??= PayPalGateway.Parse(full.SellerReceivableBreakdown?.NetAmount);
            }
            catch (PayPalException ex)
            {
                _logger.LogWarning("Could not read fee/net for capture {CaptureId}: {Message}", captureId, ex.Message);
            }
        }

        payment.CaptureId = captureId;
        payment.CaptureStatus = status?.Value ?? "COMPLETED";
        payment.CapturedAmount = PayPalGateway.Parse(amount) ?? payment.Amount;
        payment.PayPalFee = fee;
        payment.NetAmount = net;
        payment.CapturedAt = DateTimeOffset.UtcNow;
        payment.AuthorizationStatus = AuthorizationStatus.Captured.Value;
        payment.State = PaymentState.Captured;
        await SaveAsync(payment, ct);
        _logger.LogInformation("Order {OrderId} captured: capture {CaptureId}, amount {Amount}, gross {Gross}, fee {Fee}, net {Net}", payment.OrderId, captureId, amount?.Value, breakdown?.GrossAmount?.Value, fee, net);
    }

    // ====================================================================================================
    // Cancel: release the hold before fulfilment
    // ====================================================================================================

    public Task<PaymentActionResponse> CancelAsync(int orderId, CancellationToken ct) =>
        _gate.RunAsync(OrderGate(orderId), async () =>
        {
            await LoadOrderAsync(orderId, null, admin: true, ct);
            var payment = await LoadPaymentFreshAsync(orderId, ct);

            switch (payment.State)
            {
                case PaymentState.Cancelled:
                    return new PaymentActionResponse(orderId, ToView(payment));
                case PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded:
                    throw PaymentException.Conflict("already_fulfilled", "The order was already fulfilled and its payment captured; use the refunds endpoint instead.");
                case PaymentState.AwaitingPayment:
                    payment.State = PaymentState.Cancelled; // nothing was held: no money moved
                    await SaveAsync(payment, ct);
                    return new PaymentActionResponse(orderId, ToView(payment));
            }

            try
            {
                var authId = payment.AuthorizationId!;
                try
                {
                    var voided = await Settle(() => _paypal.Void(authId, $"eshop-{payment.Reference}-void", ct));
                    payment.AuthorizationStatus = voided.Status?.Value ?? AuthorizationStatus.Voided.Value;
                }
                catch (PayPalException ex) when (ex.IsRejection || ex.OutcomeUnknown)
                {
                    var current = await _paypal.GetAuthorization(authId, ct);
                    if (current.Status == AuthorizationStatus.Captured || current.Status == AuthorizationStatus.PartiallyCaptured)
                        throw PaymentException.Conflict("already_captured", "PayPal reports the authorization as already captured; use the refunds endpoint instead.");
                    if (current.Status != AuthorizationStatus.Voided) throw;
                    payment.AuthorizationStatus = AuthorizationStatus.Voided.Value;
                }
                payment.State = PaymentState.Cancelled;
                await SaveAsync(payment, ct);
                _logger.LogInformation("Order {OrderId} cancelled: authorization {AuthorizationId} voided", orderId, authId);
                return new PaymentActionResponse(orderId, ToView(payment));
            }
            catch (PayPalException ex)
            {
                throw PaymentException.FromPayPal(ex, "releasing the hold");
            }
        });

    // ====================================================================================================
    // Refunds
    // ====================================================================================================

    public async Task<RefundResponse> RefundAsync(string user, int orderId, RefundOrderRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200)
            throw PaymentException.BadRequest("idempotencyKey is required (at most 200 characters).");
        if (request.Amount is { } a && (a <= 0 || decimal.Round(a, 2) != a))
            throw PaymentException.BadRequest("amount must be positive and expressed to the cent.");

        await LoadOrderAsync(orderId, user, admin: false, ct);
        var token = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{orderId}|{request.IdempotencyKey}")))[..32].ToLowerInvariant();

        return await _gate.RunAsync(OrderGate(orderId), async () =>
        {
            var payment = await LoadPaymentFreshAsync(orderId, ct);

            var requestId = $"eshop-{payment.Reference}-refund-{token}";
            var existing = payment.Refunds.FirstOrDefault(r => r.KeyToken == token);
            if (existing is not null)
            {
                if (request.Amount is { } want && want != existing.Amount)
                    throw PaymentException.Unprocessable("idempotency_key_reused", "This idempotency key was already used for a refund of a different amount.");
                return ToRefundResponse(payment, existing);
            }

            if (payment.State is not (PaymentState.Captured or PaymentState.PartiallyRefunded) || payment.CaptureId is null)
                throw PaymentException.Conflict("not_refundable", $"The order's payment is '{payment.State}'; only a captured payment can be refunded.");

            var refunded = payment.Refunds.Where(CountsAsRefunded).Sum(r => r.Amount);
            var remaining = (payment.CapturedAmount ?? payment.Amount) - refunded;
            var amount = request.Amount ?? remaining;
            if (remaining <= 0)
                throw PaymentException.Unprocessable("nothing_to_refund", "The captured payment has already been refunded in full.");
            if (amount > remaining)
                throw PaymentException.Unprocessable("refund_exceeds_captured", $"Only {PayPalGateway.Format(remaining)} {payment.Currency} remains refundable.");

            try
            {
                var captureId = payment.CaptureId;
                Refund? refund = await FindRefundAsync(payment, requestId, ct); // done before (answer lost)?
                if (refund is null)
                {
                    try
                    {
                        refund = await Settle(() => _paypal.Refund(captureId, requestId, requestId, amount, ct));
                    }
                    catch (PayPalException ex) when (ex.IsRejection || ex.OutcomeUnknown)
                    {
                        refund = await FindRefundAsync(payment, requestId, ct);
                        if (refund is null) throw;
                    }
                }

                var row = new PaymentRefund
                {
                    PaymentId = payment.Id,
                    RefundId = refund.Id ?? throw new PaymentException(HttpStatusCode.BadGateway, "paypal_unexpected", "PayPal returned no refund id."),
                    KeyToken = token,
                    Amount = PayPalGateway.Parse(refund.Amount) ?? amount,
                    Status = refund.Status?.Value ?? "COMPLETED",
                };
                payment.Refunds.Add(row);
                var total = payment.Refunds.Where(CountsAsRefunded).Sum(r => r.Amount);
                payment.State = total >= (payment.CapturedAmount ?? payment.Amount) ? PaymentState.Refunded : PaymentState.PartiallyRefunded;
                await SaveAsync(payment, ct);
                _logger.LogInformation("Order {OrderId} refund {RefundId} of {Amount}", orderId, row.RefundId, row.Amount);
                return ToRefundResponse(payment, row);
            }
            catch (PayPalException ex) when (ex.IsRejection)
            {
                throw new PaymentException(HttpStatusCode.UnprocessableEntity, ex.Issue?.ToLowerInvariant() ?? "refund_rejected",
                    $"PayPal refused the refund{(ex.Issue is null ? "" : $" ({ex.Issue})")}: {ex.Message}", ex);
            }
            catch (PayPalException ex)
            {
                throw PaymentException.FromPayPal(ex, "the refund");
            }
        });
    }

    private async Task<Refund?> FindRefundAsync(Payment payment, string customId, CancellationToken ct)
    {
        var order = await _paypal.GetOrder(payment.PayPalOrderId!, ct);
        return order.PurchaseUnits?.FirstOrDefault()?.Payments?.Refunds?.FirstOrDefault(r => r.CustomId == customId);
    }

    private static bool CountsAsRefunded(PaymentRefund r) => r.Status is not ("FAILED" or "CANCELLED");

    private static RefundResponse ToRefundResponse(Payment p, PaymentRefund r) =>
        new(r.RefundId, p.OrderId, r.Amount, r.Status, p.Refunds.Where(CountsAsRefunded).Sum(x => x.Amount), p.State);

    // ====================================================================================================
    // Saved cards
    // ====================================================================================================

    public async Task<PaymentMethodView> SaveCardAsync(string user, SaveCardRequest request, CancellationToken ct)
    {
        var number = Digits(request.Number, 12, 19, "card number");
        var expiry = NormalizeExpiry(request.Expiry);
        var securityCode = string.IsNullOrWhiteSpace(request.SecurityCode) ? null : Digits(request.SecurityCode, 3, 4, "security code");

        return await _gate.RunAsync($"vault:{user}", async () =>
        {
            var customerId = await GetOrCreateVaultCustomerAsync(user, ct);
            // Deterministic per user+card (a repeat or dropped call finds the same token) and one-way: keyed hash.
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_options.ClientSecret!));
            var generation = await _db.SavedPaymentMethods.CountAsync(m => m.UserName == user && m.Deleted, ct); // a re-save after a delete is a new token
            var requestId = "eshop-vault-" + Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{customerId}|{number}|{expiry}|{generation}")))[..32].ToLowerInvariant();

            try
            {
                var tokenCard = new PaymentTokenRequestCard
                {
                    Number = number,
                    Expiry = expiry,
                    SecurityCode = securityCode,
                    Name = request.Name,
                    BillingAddress = ToBilling(request.BillingAddress),
                };
                var token = await Settle(() => _paypal.CreatePaymentToken(customerId, requestId, tokenCard, ct));

                var vaultId = token.Id ?? throw new PaymentException(HttpStatusCode.BadGateway, "paypal_unexpected", "PayPal returned no payment token id.");
                var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.UserName == user && m.VaultId == vaultId, ct);
                var cardInfo = token.PaymentSource?.Card;
                if (row is null)
                {
                    row = new SavedPaymentMethod { UserName = user, VaultId = vaultId };
                    _db.SavedPaymentMethods.Add(row);
                }
                row.Deleted = false;
                row.Brand = cardInfo?.Brand?.Value ?? row.Brand;
                row.LastDigits = cardInfo?.LastDigits ?? number[^4..];
                row.Expiry = cardInfo?.Expiry ?? expiry;
                await _db.SaveChangesAsync(ct);
                return ToView(row);
            }
            catch (PayPalException ex)
            {
                throw PaymentException.FromPayPal(ex, "saving the card");
            }
        });
    }

    public async Task<List<PaymentMethodView>> ListCardsAsync(string user, CancellationToken ct)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.UserName == user && !m.Deleted)
            .OrderBy(m => m.Id).ToListAsync(ct);
        return rows.Select(ToView).ToList();
    }

    public Task<bool> DeleteCardAsync(string user, string paymentMethodId, CancellationToken ct) =>
        _gate.RunAsync($"vault:{user}", async () =>
        {
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.UserName == user && m.VaultId == paymentMethodId && !m.Deleted, ct)
                ?? throw PaymentException.NotFound("Saved card");
            try
            {
                try
                {
                    await _paypal.DeletePaymentToken(row.VaultId, ct);
                }
                catch (PayPalException ex) when (ex.ProviderStatus == 404)
                {
                    // already gone at PayPal: the delete is done
                }
            }
            catch (PayPalException ex)
            {
                throw PaymentException.FromPayPal(ex, "removing the card");
            }
            row.Deleted = true;
            await _db.SaveChangesAsync(ct);
            return true;
        });

    private async Task<string> GetOrCreateVaultCustomerAsync(string user, CancellationToken ct)
    {
        var existing = await _db.VaultCustomers.AsNoTracking().FirstOrDefaultAsync(v => v.UserName == user, ct);
        if (existing is not null) return existing.CustomerId;
        try
        {
            var created = new VaultCustomer { UserName = user, CustomerId = Guid.NewGuid().ToString("N")[..22] };
            _db.VaultCustomers.Add(created);
            await _db.SaveChangesAsync(ct);
            return created.CustomerId;
        }
        catch (DbUpdateException)
        {
            // another instance created it first
            _db.ChangeTracker.Clear();
            return (await _db.VaultCustomers.AsNoTracking().FirstAsync(v => v.UserName == user, ct)).CustomerId;
        }
    }

    // ====================================================================================================
    // Reconciliation
    // ====================================================================================================

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw PaymentException.BadRequest("'to' must be after 'from'.");
        if (to - from > TimeSpan.FromDays(366)) throw PaymentException.BadRequest("The range may not exceed 366 days.");

        const int MaxPagesPerWindow = 200;
        const int PageSize = 500;
        var windowSpan = TimeSpan.FromDays(30); // PayPal allows at most 31 days per search
        var transactions = new Dictionary<string, ReconciliationEntry>();
        DateTimeOffset? refreshed = null;
        var complete = true;
        var windows = 0;
        var pages = 0;

        try
        {
            for (var start = from; start < to; start += windowSpan)
            {
                var end = start + windowSpan < to ? start + windowSpan : to;
                windows++;
                var page = 1;
                while (true)
                {
                    var result = await _paypal.SearchTransactions(Rfc3339(start), Rfc3339(end), page, PageSize, ct);
                    pages++;
                    refreshed = ParseTime(result.LastRefreshedDatetime) ?? refreshed;
                    foreach (var t in result.TransactionDetails ?? new List<TransactionDetails>())
                    {
                        var info = t.TransactionInfo;
                        if (info?.TransactionId is not { } id) continue;
                        decimal? amount = decimal.TryParse(info.TransactionAmount?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
                        transactions[id] = new ReconciliationEntry(id, info.TransactionStatus, amount, info.TransactionAmount?.CurrencyCode,
                            ParseTime(info.TransactionInitiationDate), info.TransactionEventCode, null, null);
                    }
                    var totalPages = result.TotalPages ?? 1;
                    if (page >= totalPages || (result.TransactionDetails?.Count ?? 0) == 0) break;
                    if (page >= MaxPagesPerWindow) { complete = false; break; }
                    page++;
                }
            }
        }
        catch (PayPalException ex)
        {
            throw PaymentException.FromPayPal(ex, "the transaction search");
        }

        // eShop's side: captures and refunds in the range.
        var captured = await _db.Payments.AsNoTracking().Where(p => p.CaptureId != null && p.CapturedAt >= from && p.CapturedAt < to).ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => r.CreatedAt >= from && r.CreatedAt < to).ToListAsync(ct);
        var refundPaymentIds = refunds.Select(r => r.PaymentId).Distinct().ToList();
        var refundPayments = await _db.Payments.AsNoTracking().Where(p => refundPaymentIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);

        var known = new Dictionary<string, (int OrderId, string Kind, decimal Amount, string Currency, DateTimeOffset? Date)>();
        foreach (var p in captured) known[p.CaptureId!] = (p.OrderId, "capture", p.CapturedAmount ?? p.Amount, p.Currency, p.CapturedAt);
        foreach (var r in refunds)
            if (refundPayments.TryGetValue(r.PaymentId, out var rp)) known[r.RefundId] = (rp.OrderId, "refund", r.Amount, rp.Currency, r.CreatedAt);

        var matched = new List<ReconciliationEntry>();
        var paypalOnly = new List<ReconciliationEntry>();
        foreach (var t in transactions.Values)
        {
            if (known.TryGetValue(t.TransactionId, out var k)) matched.Add(t with { OrderId = k.OrderId, Kind = k.Kind });
            else paypalOnly.Add(t);
        }
        var eshopOnly = known.Where(kv => !transactions.ContainsKey(kv.Key))
            .Select(kv => new ReconciliationEntry(kv.Key, null, kv.Value.Amount, kv.Value.Currency, kv.Value.Date, null, kv.Value.OrderId, kv.Value.Kind)).ToList();

        string? note = transactions.Count == 0
            ? "PayPal returned no transactions for this range. PayPal's reporting lags live activity (up to a few hours), so recent payments may not appear yet."
            : null;
        if (!complete) note = (note is null ? "" : note + " ") + "The page safety cap was reached: the PayPal side of this report is incomplete.";
        return new ReconciliationReport(from, to, complete, windows, pages, transactions.Count, refreshed, note, matched, paypalOnly, eshopOnly);
    }

    private static string Rfc3339(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // ====================================================================================================
    // helpers
    // ====================================================================================================

    private static string OrderGate(int orderId) => $"order:{orderId}";

    /// <summary>Runs a PayPal write; on an unknown outcome repeats it once under the same request id (PayPal dedupes by it).</summary>
    private static async Task<T> Settle<T>(Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        catch (PayPalException ex) when (ex.OutcomeUnknown)
        {
            return await write();
        }
    }

    private async Task<Order> LoadOrderAsync(int orderId, string? user, bool admin, CancellationToken ct)
    {
        var order = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null || (!admin && order.BuyerId != user))
            throw PaymentException.NotFound("Order"); // never reveal another shopper's order
        return order;
    }

    private async Task<Payment> LoadPaymentFreshAsync(int orderId, CancellationToken ct)
    {
        var tracked = _db.ChangeTracker.Entries<Payment>().FirstOrDefault(e => e.Entity.OrderId == orderId);
        if (tracked is not null) await tracked.ReloadAsync(ct);
        var payment = await _db.Payments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment is null)
        {
            var order = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).FirstAsync(o => o.Id == orderId, ct);
            payment = await EnsurePaymentAsync(orderId, order.BuyerId, Math.Round(order.Total(), 2), ct);
        }
        else
        {
            foreach (var r in payment.Refunds) await _db.Entry(r).ReloadAsync(ct);
        }
        return payment;
    }

    private async Task<Payment> EnsurePaymentAsync(int orderId, string buyer, decimal total, CancellationToken ct)
    {
        var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment is not null) return payment;
        payment = new Payment { OrderId = orderId, BuyerId = buyer, Amount = total, Currency = _paypal.Currency, Reference = Guid.NewGuid().ToString("N") };
        _db.Payments.Add(payment);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(payment).State = EntityState.Detached;
            payment = await _db.Payments.FirstAsync(p => p.OrderId == orderId, ct);
        }
        return payment;
    }

    private async Task SaveAsync(Payment payment, CancellationToken ct)
    {
        payment.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private static AuthorizationWithAdditionalData? FirstAuthorization(PayPalServerSdk.Models.Order order) =>
        order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?
            .FirstOrDefault(a => a.Id is not null && a.Status != AuthorizationStatus.Denied && a.Status != AuthorizationStatus.Voided);

    private static PaymentView ToView(Payment p) => new(
        p.State, p.Amount, p.Currency, p.PaymentSource, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
        p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
        p.Refunds.Where(CountsAsRefunded).Sum(r => r.Amount),
        p.Refunds.OrderBy(r => r.Id).Select(r => new RefundView(r.RefundId, r.Amount, r.Status, r.CreatedAt)).ToList());

    private static PaymentMethodView ToView(SavedPaymentMethod m) =>
        new(m.VaultId, m.Brand, m.LastDigits, m.Expiry, Describe(m.Brand, m.LastDigits) + (m.Expiry is null ? "" : $", expires {m.Expiry}"));

    private static string Describe(string? brand, string? last4) =>
        $"{(string.IsNullOrEmpty(brand) ? "Card" : brand)} ending {last4 ?? "????"}";

    private static string? LastFour(string? number) => number is { Length: >= 4 } ? number[^4..] : null;

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static string Digits(string? value, int min, int max, string what)
    {
        var d = new string((value ?? "").Where(char.IsDigit).ToArray());
        if (d.Length < min || d.Length > max) throw PaymentException.BadRequest($"The {what} is not valid.");
        return d;
    }

    /// <summary>Accepts YYYY-MM, MM/YY, MM/YYYY; PayPal wants YYYY-MM.</summary>
    private static string NormalizeExpiry(string? expiry)
    {
        var parts = (expiry ?? "").Trim().Split('/', '-');
        if (parts.Length == 2 && int.TryParse(parts[0], out var a) && int.TryParse(parts[1], out var b))
        {
            int year, month;
            if (parts[0].Length == 4) { year = a; month = b; }
            else { month = a; year = b < 100 ? 2000 + b : b; }
            if (month is >= 1 and <= 12 && year is >= 2000 and <= 2100) return $"{year:D4}-{month:D2}";
        }
        throw PaymentException.BadRequest("The card expiry is not valid; use YYYY-MM or MM/YY.");
    }

    private static PayPalServerSdk.Models.Address? ToBilling(BillingAddressRequest? b) =>
        b is null ? null : new PayPalServerSdk.Models.Address
        {
            AddressLine1 = b.AddressLine1, AddressLine2 = b.AddressLine2, AdminArea1 = b.AdminArea1, AdminArea2 = b.AdminArea2,
            PostalCode = b.PostalCode, CountryCode = b.CountryCode ?? "US",
        };
}
