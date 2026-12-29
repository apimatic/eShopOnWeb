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
using PayPalServerSdk.Models;
using Order = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using Address = PayPalServerSdk.Models.Address;
using ShipAddress = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Order payment lifecycle: place → authorize → capture (fulfil) / void (cancel) → refund, plus saved cards and
/// reconciliation. Per-order operations take turns on a fixed stripe of locks (nothing is kept in memory per order);
/// an optimistic concurrency token on the payment row covers other instances.
/// </summary>
public class PaymentService
{
    private static readonly TimeSpan AuthHonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan AuthMaxAge = TimeSpan.FromDays(29);
    private const int MaxReconciliationPagesPerWindow = 100;

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly PayPalSettings _settings;
    private readonly PaymentLocks _locks;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, PayPalSettings settings, PaymentLocks locks,
        ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _settings = settings;
        _locks = locks;
        _logger = logger;
    }

    // ============================================================================================ orders

    public async Task<object> PlaceOrderAsync(string buyerId, PlaceOrderRequest request, CancellationToken ct)
    {
        var ship = request.ShipTo;
        if (ship is null || string.IsNullOrWhiteSpace(ship.Street) || string.IsNullOrWhiteSpace(ship.City)
            || string.IsNullOrWhiteSpace(ship.Country) || string.IsNullOrWhiteSpace(ship.ZipCode))
            throw new PaymentException(400, "INVALID_SHIP_TO", "shipTo requires street, city, country and zipCode.");
        if (request.Items is null || request.Items.Count == 0)
            throw new PaymentException(400, "NO_ITEMS", "At least one item is required.");
        if (request.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "INVALID_QUANTITY", "Quantities must be between 1 and 1000.");

        var wanted = request.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var catalogItems = await _db.CatalogItems.Where(c => wanted.Keys.Contains(c.Id)).ToListAsync(ct);
        var missing = wanted.Keys.Except(catalogItems.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, "CATALOG_ITEM_NOT_FOUND", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = catalogItems.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "none" : c.PictureUri),
            c.Price, wanted[c.Id])).ToList();
        var order = new Order(buyerId, new ShipAddress(ship.Street!, ship.City!, ship.State ?? string.Empty, ship.Country!, ship.ZipCode!), items);

        var totalMinor = ToMinor(order.Total());
        if (totalMinor <= 0)
            throw new PaymentException(422, "INVALID_TOTAL", "The order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _db.OrderPayments.Add(NewPayment(order, totalMinor));
        await _db.SaveChangesAsync(ct);

        return new
        {
            orderId = order.Id,
            status = PaymentStatus.AwaitingPayment,
            total = totalMinor / 100m,
            currency = _settings.Currency,
        };
    }

    public async Task<IReadOnlyList<OrderDto>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).AsNoTracking()
            .Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync(ct);

        return orders.Select(o =>
        {
            payments.TryGetValue(o.Id, out var p);
            p ??= NewPayment(o, ToMinor(o.Total()));
            return new OrderDto(o.Id, o.OrderDate, o.Total(), p.Currency,
                o.OrderItems.Select(i => new OrderItemDto(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
                ToDto(p, refunds.Where(r => r.OrderId == o.Id).ToList()));
        }).ToList();
    }

    // ============================================================================================ pay (authorize)

    public Task<object> PayAsync(string buyerId, int orderId, PayOrderRequest request, CancellationToken ct) =>
        _locks.Take($"order:{orderId}", async () =>
        {
            if ((request.Card is null) == (request.PaymentMethodId is null))
                throw new PaymentException(400, "INVALID_PAYMENT_SOURCE", "Provide exactly one of 'card' or 'paymentMethodId'.");

            var p = await LoadOwnedPaymentAsync(buyerId, orderId, ct);

            if (p.Status == PaymentStatus.Authorized)
                return PaymentView(p, "Already authorized; nothing was sent to PayPal.");
            if (p.Status is PaymentStatus.Captured or PaymentStatus.Capturing or PaymentStatus.Voided or PaymentStatus.Cancelled)
                throw new PaymentException(409, "ORDER_NOT_PAYABLE", $"The order is {p.Status} and cannot be paid.");

            // Resolve the card source before any PayPal call (ownership check on saved cards).
            CardRequest card;
            if (request.PaymentMethodId is { } pmId)
            {
                var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
                    s => s.PublicId == pmId && s.BuyerId == buyerId && s.State == SavedCardState.Active, ct);
                if (saved is null) throw new PaymentException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved card not found.");
                card = new CardRequest { VaultId = saved.PayPalTokenId };
            }
            else
            {
                card = BuildAuthorizeCard(request.Card!);
            }

            // A previous authorize whose outcome we never learned: ask PayPal before doing anything else.
            if (p.Status == PaymentStatus.Authorizing && p.PayPalOrderId is not null
                && await TryAdoptAuthorizationAsync(p, ct))
                return PaymentView(p, "Authorization recovered.");

            // Reserve the in-flight state before the first PayPal call.
            if (p.Status != PaymentStatus.Authorizing)
            {
                p.Status = PaymentStatus.Authorizing;
                p.PayPalOrderId = null;
                await SaveAsync(p, ct);
            }

            try
            {
                if (p.PayPalOrderId is null)
                {
                    var created = await _paypal.CreateOrder($"eshop-co-{p.Nonce}-{p.OrderId}-{p.Attempt}", p.Currency, PayPalGateway.Minor(p.AmountMinor),
                        p.InvoiceId, p.OrderId.ToString(CultureInfo.InvariantCulture));
                    p.PayPalOrderId = created.Id;
                    p.PayPalOrderStatus = created.Status?.Value;
                    await SaveAsync(p, ct);
                    if (created.Status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired)
                        throw PayerAction(p, "create");
                }

                var auth = await _paypal.AuthorizeOrder($"eshop-au-{p.Nonce}-{p.OrderId}-{p.Attempt}", p.PayPalOrderId!, card);
                p.PayPalOrderStatus = auth.Status?.Value;
                if (auth.Status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired)
                    throw PayerAction(p, "authorize");

                var a = auth.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
                if (auth.Status != PayPalServerSdk.Models.Enums.OrderStatus.Completed || a?.Id is null
                    || a.Status != PayPalServerSdk.Models.Enums.AuthorizationStatus.Created)
                {
                    // Anything that is not a clean authorization is treated as a refusal (fail closed).
                    await FailPaymentAsync(p, a?.Status?.Value ?? auth.Status?.Value ?? "NOT_AUTHORIZED", null, ct);
                    throw new PaymentException(422, "PAYMENT_NOT_AUTHORIZED",
                        $"PayPal did not authorize the payment (status {a?.Status?.Value ?? auth.Status?.Value}).");
                }
                if (!PayPalGateway.TryMinor(a.Amount?.Value, out var held) || held != p.AmountMinor || a.Amount?.CurrencyCode != p.Currency)
                {
                    _logger.LogError("PayPal authorization {AuthorizationId} for order {OrderId} does not equal the order total; voiding", a.Id, p.OrderId);
                    try { await _paypal.Void($"eshop-void-{p.Nonce}-{p.OrderId}-mismatch", a.Id); } catch (PaymentException) { /* surfaced below */ }
                    await FailPaymentAsync(p, "AMOUNT_MISMATCH", null, ct);
                    throw new PaymentException(500, "AUTHORIZED_AMOUNT_MISMATCH", "PayPal held an amount different from the order total; it was released.");
                }
                Adopt(p, a);
                await SaveAsync(p, ct);
                _logger.LogInformation("Order {OrderId} authorized (PayPal order {PayPalOrderId}, authorization {AuthorizationId})", p.OrderId, p.PayPalOrderId, p.AuthorizationId);
                return PaymentView(p, "Authorized.");
            }
            catch (PayPalRejectedException ex)
            {
                // Maybe a repeat of an authorization that already went through.
                if (p.PayPalOrderId is not null && await TryAdoptAuthorizationAsync(p, ct))
                    return PaymentView(p, "Authorization recovered.");
                var declined = ex.PayPalStatus != 404;
                await FailPaymentAsync(p, ex.Code, ex.DebugId, ct);
                throw new PaymentException(declined ? 422 : 404, ex.Code, ex.Message, ex.DebugId, ex);
            }
            catch (PayPalOutcomeUnknownException)
            {
                // Row stays AUTHORIZING; the next pay request reads PayPal first.
                throw;
            }
        });

    private async Task<bool> TryAdoptAuthorizationAsync(OrderPayment p, CancellationToken ct)
    {
        try
        {
            var o = await _paypal.GetOrder(p.PayPalOrderId!, ct);
            var a = o.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            if (o.Status == PayPalServerSdk.Models.Enums.OrderStatus.Completed && a?.Id is not null
                && a.Status == PayPalServerSdk.Models.Enums.AuthorizationStatus.Created
                && PayPalGateway.TryMinor(a.Amount?.Value, out var held) && held == p.AmountMinor)
            {
                Adopt(p, a);
                await SaveAsync(p, ct);
                return true;
            }
        }
        catch (PayPalRejectedException) { /* order unknown to PayPal: nothing to adopt */ }
        return false;
    }

    private static void Adopt(OrderPayment p, AuthorizationWithAdditionalData a)
    {
        p.Status = PaymentStatus.Authorized;
        p.AuthorizationId = a.Id;
        p.AuthorizationStatus = a.Status?.Value;
        p.AuthorizedAt = ParseTime(a.CreateTime) ?? DateTimeOffset.UtcNow;
        p.AuthorizationExpiresAt = ParseTime(a.ExpirationTime);
        p.LastErrorCode = null;
        p.LastErrorDebugId = null;
    }

    private async Task FailPaymentAsync(OrderPayment p, string code, string? debugId, CancellationToken ct)
    {
        p.Status = PaymentStatus.PaymentFailed;
        p.Attempt++;
        p.PayPalOrderId = null;
        p.LastErrorCode = Truncate(code, 100);
        p.LastErrorDebugId = Truncate(debugId, 100);
        await SaveAsync(p, ct);
    }

    private PaymentException PayerAction(OrderPayment p, string stage)
    {
        // STOP: this build never builds a payer-approval round trip.
        p.Status = PaymentStatus.PayerActionRequired;
        p.Attempt++;
        p.LastErrorCode = "PAYER_ACTION_REQUIRED";
        _db.SaveChanges();
        _logger.LogWarning("Order {OrderId}: PayPal asked for payer approval at {Stage}; not supported", p.OrderId, stage);
        return new PaymentException(422, "PAYER_ACTION_REQUIRED",
            "PayPal requires the shopper to approve this payment in a browser, which this API does not support.");
    }

    // ============================================================================================ fulfil (capture)

    public Task<object> FulfilAsync(int orderId, CancellationToken ct) =>
        _locks.Take($"order:{orderId}", async () =>
        {
            var p = await LoadPaymentAsync(orderId, ct);
            if (p.Status == PaymentStatus.Captured)
                return PaymentView(p, "Already fulfilled; nothing was sent to PayPal.");
            if (p.Status != PaymentStatus.Authorized && p.Status != PaymentStatus.Capturing)
                throw new PaymentException(409, "ORDER_NOT_AUTHORIZED", $"The order payment is {p.Status}; only an authorized order can be fulfilled.");

            if (p.Status != PaymentStatus.Capturing)
            {
                p.Status = PaymentStatus.Capturing;
                await SaveAsync(p, ct);
            }

            try
            {
                // Learn what PayPal thinks of the hold before spending it.
                var auth = await _paypal.GetAuthorization(p.AuthorizationId!, ct);
                if (auth.Status == PayPalServerSdk.Models.Enums.AuthorizationStatus.Captured
                    || auth.Status == PayPalServerSdk.Models.Enums.AuthorizationStatus.PartiallyCaptured)
                {
                    if (await TryAdoptCaptureAsync(p, ct)) return PaymentView(p, "Capture recovered.");
                    throw new PaymentException(409, "CAPTURE_STATE_UNKNOWN", "PayPal reports the authorization captured but the capture could not be found.");
                }
                if (auth.Status == PayPalServerSdk.Models.Enums.AuthorizationStatus.Voided
                    || auth.Status == PayPalServerSdk.Models.Enums.AuthorizationStatus.Denied)
                    throw await NotRenewableAsync(p, $"PayPal reports the authorization as {auth.Status.Value}", null, ct);

                var expires = ParseTime(auth.ExpirationTime) ?? p.AuthorizationExpiresAt;
                var authorizedAt = ParseTime(auth.CreateTime) ?? p.AuthorizedAt ?? DateTimeOffset.UtcNow;
                var now = DateTimeOffset.UtcNow;
                var renewed = false;
                if (now >= authorizedAt + AuthHonorPeriod || (expires is { } e && now >= e))
                {
                    await RenewAsync(p, authorizedAt, ct);
                    renewed = true;
                }

                CapturedPayment cap;
                try
                {
                    cap = await CaptureAsync(p);
                }
                catch (PayPalRejectedException) when (!renewed)
                {
                    // A hold that went stale in a way the clock did not predict: renew once, then capture once more.
                    await RenewAsync(p, authorizedAt, ct);
                    cap = await CaptureAsync(p);
                }

                await RecordCaptureAsync(p, cap, ct);
                _logger.LogInformation("Order {OrderId} captured (capture {CaptureId}, status {Status})", p.OrderId, p.CaptureId, p.CaptureStatus);
                return PaymentView(p, "Fulfilled; payment captured.");
            }
            catch (PayPalOutcomeUnknownException)
            {
                // The capture may have landed. Read before reporting.
                if (await TryAdoptCaptureAsync(p, ct)) return PaymentView(p, "Capture recovered.");
                throw; // row stays CAPTURING; a repeat fulfil runs the same reads again
            }
            catch (PayPalRejectedException ex)
            {
                p.Status = PaymentStatus.Authorized;
                p.LastErrorCode = Truncate(ex.Code, 100);
                p.LastErrorDebugId = Truncate(ex.DebugId, 100);
                await SaveAsync(p, ct);
                throw;
            }
        });

    private Task<CapturedPayment> CaptureAsync(OrderPayment p) =>
        _paypal.Capture($"eshop-cap-{p.Nonce}-{p.OrderId}-{p.ReauthCount}", p.AuthorizationId!,
            new Money { CurrencyCode = p.Currency, Value = PayPalGateway.Minor(p.AmountMinor) }, p.InvoiceId);

    private async Task RenewAsync(OrderPayment p, DateTimeOffset authorizedAt, CancellationToken ct)
    {
        var age = DateTimeOffset.UtcNow - authorizedAt;
        if (age >= AuthMaxAge)
            throw await NotRenewableAsync(p, $"the authorization is {(int)age.TotalDays} days old (PayPal allows renewal only within 29 days)", null, ct);
        try
        {
            var renewed = await _paypal.Reauthorize($"eshop-reauth-{p.Nonce}-{p.OrderId}-{p.ReauthCount + 1}", p.AuthorizationId!,
                new Money { CurrencyCode = p.Currency, Value = PayPalGateway.Minor(p.AmountMinor) });
            p.ReauthCount++;
            p.AuthorizationId = renewed.Id ?? p.AuthorizationId;
            p.AuthorizationStatus = renewed.Status?.Value;
            p.AuthorizedAt = DateTimeOffset.UtcNow;
            p.AuthorizationExpiresAt = ParseTime(renewed.ExpirationTime) ?? p.AuthorizationExpiresAt;
            await SaveAsync(p, ct);
            _logger.LogWarning("Order {OrderId}: stale authorization renewed (renewal {N})", p.OrderId, p.ReauthCount);
        }
        catch (PayPalRejectedException ex)
        {
            throw await NotRenewableAsync(p, $"PayPal refused to renew it ({ex.Code})", ex, ct);
        }
    }

    private async Task<PaymentException> NotRenewableAsync(OrderPayment p, string reason, PayPalRejectedException? inner, CancellationToken ct)
    {
        p.Status = PaymentStatus.AuthorizationExpired;
        p.Attempt++;
        p.PayPalOrderId = null;
        p.LastErrorCode = "AUTHORIZATION_NOT_RENEWABLE";
        p.LastErrorDebugId = Truncate(inner?.DebugId, 100);
        await SaveAsync(p, ct);
        return new PaymentException(409, "AUTHORIZATION_NOT_RENEWABLE",
            $"The hold on this order can no longer be used to take payment: {reason}. No money was taken. " +
            "Cancel the order, or ask the shopper to pay again (POST /api/orders/{orderId}/pay creates a fresh authorization).",
            inner?.DebugId, inner);
    }

    private async Task<bool> TryAdoptCaptureAsync(OrderPayment p, CancellationToken ct)
    {
        if (p.PayPalOrderId is null) return false;
        try
        {
            var auth = await _paypal.GetAuthorization(p.AuthorizationId!, ct);
            if (auth.Status != PayPalServerSdk.Models.Enums.AuthorizationStatus.Captured
                && auth.Status != PayPalServerSdk.Models.Enums.AuthorizationStatus.PartiallyCaptured)
                return false;
            var o = await _paypal.GetOrder(p.PayPalOrderId, ct);
            var cap = o.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?
                .FirstOrDefault(c => PayPalGateway.TryMinor(c.Amount?.Value, out var m) && m == p.AmountMinor && c.Id is not null);
            if (cap?.Id is null) return false;
            var full = await _paypal.GetCapture(cap.Id, ct);
            await RecordCaptureAsync(p, full, ct);
            return true;
        }
        catch (PaymentException) { return false; }
    }

    private async Task RecordCaptureAsync(OrderPayment p, CapturedPayment cap, CancellationToken ct)
    {
        var breakdown = cap.SellerReceivableBreakdown;
        if (breakdown is null && cap.Id is not null)
        {
            // Not returned (e.g. capture still pending): the capture resource itself is the source of truth.
            try { cap = await _paypal.GetCapture(cap.Id, ct); breakdown = cap.SellerReceivableBreakdown; }
            catch (PaymentException) { /* keep what we have; fee/net refreshed later */ }
        }
        p.Status = PaymentStatus.Captured;
        p.CaptureId = cap.Id;
        p.CaptureStatus = cap.Status?.Value;
        p.CapturedAt ??= ParseTime(cap.CreateTime) ?? DateTimeOffset.UtcNow;
        p.CapturedMinor = PayPalGateway.TryMinor(cap.Amount?.Value, out var gross) ? gross : p.AmountMinor;
        p.PayPalFeeMinor = PayPalGateway.TryMinor(breakdown?.PaypalFee?.Value, out var fee) ? fee : null;
        p.NetMinor = PayPalGateway.TryMinor(breakdown?.NetAmount?.Value, out var net) ? net : null;
        p.AuthorizationStatus = PayPalServerSdk.Models.Enums.AuthorizationStatus.Captured.Value;
        p.LastErrorCode = null;
        p.LastErrorDebugId = null;
        await SaveAsync(p, ct);
    }

    // ============================================================================================ cancel (void)

    public Task<object> CancelAsync(int orderId, CancellationToken ct) =>
        _locks.Take($"order:{orderId}", async () =>
        {
            var p = await LoadPaymentAsync(orderId, ct);
            if (p.Status is PaymentStatus.Voided or PaymentStatus.Cancelled)
                return PaymentView(p, "Already cancelled; nothing was sent to PayPal.");
            if (p.Status is PaymentStatus.Captured or PaymentStatus.Capturing)
                throw new PaymentException(409, "ORDER_ALREADY_FULFILLED", "The order is fulfilled; refund it instead of cancelling.");
            if (p.Status == PaymentStatus.Authorizing)
                throw new PaymentException(409, "PAYMENT_IN_PROGRESS", "An authorization is in progress; retry once the pay request has resolved.");

            if (p.Status == PaymentStatus.Authorized && p.AuthorizationId is not null)
            {
                try
                {
                    await _paypal.Void($"eshop-void-{p.Nonce}-{p.OrderId}-{p.ReauthCount}", p.AuthorizationId);
                }
                catch (Exception ex) when (ex is PayPalOutcomeUnknownException or PayPalRejectedException)
                {
                    // Already voided (or the answer was lost)? The authorization itself says.
                    var cur = await _paypal.GetAuthorization(p.AuthorizationId, ct);
                    if (cur.Status != PayPalServerSdk.Models.Enums.AuthorizationStatus.Voided) throw;
                }
                p.Status = PaymentStatus.Voided;
                p.AuthorizationStatus = PayPalServerSdk.Models.Enums.AuthorizationStatus.Voided.Value;
            }
            else
            {
                p.Status = PaymentStatus.Cancelled; // no hold exists; nothing to release
            }
            await SaveAsync(p, ct);
            _logger.LogInformation("Order {OrderId} cancelled ({Status})", p.OrderId, p.Status);
            return PaymentView(p, "Cancelled; held funds released, no money moved.");
        });

    // ============================================================================================ refunds

    public Task<object> RefundAsync(string buyerId, int orderId, RefundOrderRequest request, CancellationToken ct) =>
        _locks.Take($"order:{orderId}", async () =>
        {
            if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200)
                throw new PaymentException(400, "IDEMPOTENCY_KEY_REQUIRED", "idempotencyKey is required (max 200 characters).");
            long? requested = null;
            if (request.Amount is { } amt)
            {
                var m = amt * 100m;
                if (amt <= 0 || m != decimal.Truncate(m))
                    throw new PaymentException(400, "INVALID_AMOUNT", "amount must be positive with at most two decimals.");
                requested = (long)m;
            }

            var p = await LoadOwnedPaymentAsync(buyerId, orderId, ct);
            if (p.CaptureId is null || p.Status != PaymentStatus.Captured)
                throw new PaymentException(409, "ORDER_NOT_FULFILLED", "Only a fulfilled (captured) order can be refunded.");

            var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.IdempotencyKey!))).ToLowerInvariant();
            var refunds = await _db.PaymentRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);
            var existing = refunds.FirstOrDefault(r => r.KeyHash == keyHash);
            if (existing is not null)
            {
                if (requested is { } rq && rq != existing.AmountMinor)
                    throw new PaymentException(409, "IDEMPOTENCY_KEY_REUSED", "That idempotency key was already used with a different amount.");
                if (existing.State == RefundState.Failed)
                    throw new PaymentException(409, "REFUND_PREVIOUSLY_FAILED", "A refund under this key failed; use a new key to try again.");
                if (existing.State == RefundState.Requested)
                    await ResolveRequestedRefundAsync(p, existing, request.Note, ct);
                return RefundView(p, existing);
            }

            var refunded = refunds.Where(r => r.State != RefundState.Failed).Sum(r => r.AmountMinor);
            var refundable = (p.CapturedMinor ?? p.AmountMinor) - refunded;
            var amount = requested ?? refundable;
            if (amount <= 0)
                throw new PaymentException(422, "NOTHING_TO_REFUND", "The captured payment is already fully refunded.");
            if (amount > refundable)
                throw new PaymentException(422, "REFUND_EXCEEDS_CAPTURED",
                    $"Only {PayPalGateway.Minor(refundable)} {p.Currency} is still refundable on this order.");

            var row = new PaymentRefund
            {
                OrderId = orderId,
                KeyHash = keyHash,
                CaptureId = p.CaptureId,
                AmountMinor = amount,
                Currency = p.Currency,
                State = RefundState.Requested,
                CustomId = "r-" + keyHash[..40],
            };
            _db.PaymentRefunds.Add(row); // reserves the amount before PayPal is called
            await _db.SaveChangesAsync(ct);
            await ResolveRequestedRefundAsync(p, row, request.Note, ct);
            return RefundView(p, row);
        });

    private async Task ResolveRequestedRefundAsync(OrderPayment p, PaymentRefund row, string? note, CancellationToken ct)
    {
        // The read comes first: a refund under this key may already exist at PayPal.
        if (await TryAdoptRefundAsync(p, row, ct)) return;
        try
        {
            var r = await _paypal.Refund($"eshop-ref-{p.Nonce}-{p.OrderId}-{row.KeyHash}", row.CaptureId,
                new Money { CurrencyCode = row.Currency, Value = PayPalGateway.Minor(row.AmountMinor) }, row.CustomId, Truncate(note, 255));
            ApplyRefund(row, r);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} refund {RefundId} {Status}", p.OrderId, row.PayPalRefundId, row.PayPalStatus);
        }
        catch (PayPalOutcomeUnknownException)
        {
            if (await TryAdoptRefundAsync(p, row, ct)) return;
            throw; // row stays REQUESTED (amount stays reserved); the same key resolves it later
        }
        catch (PayPalRejectedException)
        {
            row.State = RefundState.Failed;
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            throw;
        }
    }

    private async Task<bool> TryAdoptRefundAsync(OrderPayment p, PaymentRefund row, CancellationToken ct)
    {
        if (p.PayPalOrderId is null) return false;
        try
        {
            var o = await _paypal.GetOrder(p.PayPalOrderId, ct);
            var r = o.PurchaseUnits?.FirstOrDefault()?.Payments?.Refunds?.FirstOrDefault(x => x.CustomId == row.CustomId);
            if (r?.Id is null) return false;
            ApplyRefund(row, r);
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (PaymentException) { return false; }
    }

    private static void ApplyRefund(PaymentRefund row, Refund r)
    {
        row.PayPalRefundId = r.Id;
        row.PayPalStatus = r.Status?.Value;
        row.State = r.Status == PayPalServerSdk.Models.Enums.RefundStatus.Completed ? RefundState.Completed
            : r.Status == PayPalServerSdk.Models.Enums.RefundStatus.Pending ? RefundState.Pending
            : r.Status == PayPalServerSdk.Models.Enums.RefundStatus.Failed || r.Status == PayPalServerSdk.Models.Enums.RefundStatus.Cancelled ? RefundState.Failed
            : RefundState.Pending;
        row.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private object RefundView(OrderPayment p, PaymentRefund r) => new
    {
        refundId = r.PayPalRefundId,
        orderId = p.OrderId,
        status = r.PayPalStatus ?? r.State,
        amount = r.AmountMinor / 100m,
        currency = r.Currency,
    };

    // ============================================================================================ saved cards

    public async Task<object> SavePaymentMethodAsync(string buyerId, SavePaymentMethodRequest request, CancellationToken ct)
    {
        if (request.Card is null) throw new PaymentException(400, "CARD_REQUIRED", "card is required.");
        var card = BuildVaultCard(request.Card);
        var customerRef = "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buyerId))).ToLowerInvariant()[..24];

        // Saving another card is always a new act: fresh request id, no read in front of it.
        var token = await _paypal.CreatePaymentToken($"eshop-pm-{Guid.NewGuid():N}", card, customerRef);
        var entity = token.PaymentSource?.Card;
        if (token.Id is null || entity?.VerificationStatus == PayPalServerSdk.Models.Enums.CardVerificationStatus.Failed)
        {
            if (token.Id is not null) { try { await _paypal.DeletePaymentToken(token.Id); } catch (PaymentException) { } }
            throw new PaymentException(422, "CARD_NOT_VAULTED", "PayPal could not vault this card (verification failed or approval is required).");
        }

        var row = new SavedPaymentMethod
        {
            BuyerId = buyerId,
            PayPalTokenId = token.Id,
            PayPalCustomerId = token.Customer?.Id,
            Brand = entity?.Brand?.Value,
            LastDigits = entity?.LastDigits,
            Expiry = entity?.Expiry,
        };
        _db.SavedPaymentMethods.Add(row);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Saved card {PaymentMethodId} ({Brand} ending {Last4})", row.PublicId, row.Brand, row.LastDigits);
        return new { paymentMethodId = row.PublicId, brand = row.Brand, lastDigits = row.LastDigits, expiry = row.Expiry };
    }

    public async Task<IReadOnlyList<PaymentMethodDto>> ListPaymentMethodsAsync(string buyerId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.AsNoTracking()
            .Where(s => s.BuyerId == buyerId && s.State == SavedCardState.Active).OrderBy(s => s.Id).ToListAsync(ct))
        .Select(s => new PaymentMethodDto(s.PublicId, s.Brand, s.LastDigits, s.Expiry, s.CreatedAt)).ToList();

    public Task DeletePaymentMethodAsync(string buyerId, Guid paymentMethodId, CancellationToken ct) =>
        _locks.Take($"pm:{paymentMethodId}", async () =>
        {
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PublicId == paymentMethodId && s.BuyerId == buyerId, ct);
            if (row is null || row.State == SavedCardState.Deleted)
                throw new PaymentException(404, "PAYMENT_METHOD_NOT_FOUND", "Saved card not found.");

            row.State = SavedCardState.Deleting; // from now on it is unusable and unlisted
            await _db.SaveChangesAsync(ct);
            try
            {
                await _paypal.DeletePaymentToken(row.PayPalTokenId);
            }
            catch (PayPalRejectedException ex) when (ex.PayPalStatus == 404)
            {
                // already gone at PayPal
            }
            catch (PayPalOutcomeUnknownException)
            {
                try { await _paypal.GetPaymentToken(row.PayPalTokenId, ct); throw; }  // still there: unknown stands
                catch (PayPalRejectedException e404) when (e404.PayPalStatus == 404) { /* confirmed deleted */ }
            }
            row.State = SavedCardState.Deleted;
            await _db.SaveChangesAsync(ct);
            return 0;
        });

    // ============================================================================================ reconciliation

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        from = from.ToUniversalTime();
        to = to.ToUniversalTime();
        if (to <= from) throw new PaymentException(400, "INVALID_RANGE", "'to' must be after 'from'.");

        var records = new List<TransactionInformation>();
        int pages = 0, totalPagesReported = 0, totalItems = 0;
        var truncated = false;
        string? lastRefreshed = null;

        // PayPal limits one search to 31 days; walk the whole range window by window, page by page.
        for (var start = from; start < to; start = start.AddDays(31))
        {
            var end = start.AddDays(31) < to ? start.AddDays(31) : to;
            var page = 1;
            while (true)
            {
                var res = await _paypal.SearchTransactions(Iso(start), Iso(end), page, ct);
                pages++;
                lastRefreshed = res.LastRefreshedDatetime ?? lastRefreshed;
                totalItems += res.TotalItems ?? 0;
                var total = res.TotalPages ?? 1;
                totalPagesReported += total;
                records.AddRange(res.TransactionDetails?.Select(d => d.TransactionInfo).Where(t => t is not null).Select(t => t!) ?? []);
                if (page >= total) break;
                if (page >= MaxReconciliationPagesPerWindow) { truncated = true; break; }
                page++;
            }
        }

        var payments = await _db.OrderPayments.AsNoTracking().Where(p => p.CaptureId != null).ToListAsync(ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => r.PayPalRefundId != null).ToListAsync(ct);
        var captureById = payments.ToDictionary(p => p.CaptureId!, p => p);
        var refundById = refunds.GroupBy(r => r.PayPalRefundId!).ToDictionary(g => g.Key, g => g.First());

        var matched = new List<ReconciliationEntry>();
        var paypalOnly = new List<ReconciliationEntry>();
        var seen = new HashSet<string>();
        foreach (var t in records)
        {
            var id = t.TransactionId;
            int? orderId = null;
            string kind;
            if (id is not null && captureById.TryGetValue(id, out var cp)) { orderId = cp.OrderId; kind = "capture"; }
            else if (id is not null && refundById.TryGetValue(id, out var rf)) { orderId = rf.OrderId; kind = "refund"; }
            else if (t.InvoiceId is not null && payments.FirstOrDefault(p => p.InvoiceId == t.InvoiceId) is { } byInv) { orderId = byInv.OrderId; kind = "invoice"; }
            else kind = "none";
            if (id is not null && kind is "capture" or "refund") seen.Add(id!);
            var entry = new ReconciliationEntry(id, t.TransactionEventCode, t.TransactionStatus,
                decimal.TryParse(t.TransactionAmount?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var amt) ? amt : null,
                t.TransactionAmount?.CurrencyCode, t.InvoiceId, t.TransactionInitiationDate, orderId, kind);
            (orderId is null ? paypalOnly : matched).Add(entry);
        }

        var nowish = DateTimeOffset.UtcNow.AddHours(-24);
        var eshopOnly = new List<EshopOnlyEntry>();
        foreach (var p in payments.Where(p => p.CapturedAt >= from && p.CapturedAt < to && !seen.Contains(p.CaptureId!)))
            eshopOnly.Add(new EshopOnlyEntry(p.OrderId, "capture", p.CaptureId, (p.CapturedMinor ?? p.AmountMinor) / 100m, p.Currency, p.CapturedAt!.Value, p.CapturedAt > nowish));
        foreach (var r in refunds.Where(r => r.CreatedAt >= from && r.CreatedAt < to && r.State != RefundState.Failed && !seen.Contains(r.PayPalRefundId!)))
            eshopOnly.Add(new EshopOnlyEntry(r.OrderId, "refund", r.PayPalRefundId, r.AmountMinor / 100m, r.Currency, r.CreatedAt, r.CreatedAt > nowish));

        return new ReconciliationReport(from, to, matched, paypalOnly, eshopOnly, truncated, pages, totalPagesReported, totalItems, lastRefreshed);
    }

    // ============================================================================================ helpers

    private OrderPayment NewPayment(Order order, long totalMinor) => new()
    {
        OrderId = order.Id,
        BuyerId = order.BuyerId,
        Status = PaymentStatus.AwaitingPayment,
        AmountMinor = totalMinor,
        Currency = _settings.Currency,
    };

    private async Task<OrderPayment> LoadPaymentAsync(int orderId, CancellationToken ct)
    {
        var p = await _db.OrderPayments.FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
        if (p is not null) return p;
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct)
            ?? throw new PaymentException(404, "ORDER_NOT_FOUND", "Order not found.");
        // Orders created elsewhere (e.g. the storefront) get their payment row on first use.
        p = NewPayment(order, ToMinor(order.Total()));
        _db.OrderPayments.Add(p);
        await _db.SaveChangesAsync(ct);
        return p;
    }

    /// <summary>The caller's own order only; another shopper's order is indistinguishable from a missing one.</summary>
    private async Task<OrderPayment> LoadOwnedPaymentAsync(string buyerId, int orderId, CancellationToken ct)
    {
        var owned = await _db.Orders.AsNoTracking().AnyAsync(o => o.Id == orderId && o.BuyerId == buyerId, ct);
        if (!owned) throw new PaymentException(404, "ORDER_NOT_FOUND", "Order not found.");
        return await LoadPaymentAsync(orderId, ct);
    }

    private async Task SaveAsync(OrderPayment p, CancellationToken ct)
    {
        p.UpdatedAt = DateTimeOffset.UtcNow;
        p.Version = Guid.NewGuid();
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new PaymentException(409, "CONCURRENT_UPDATE", "The payment was changed by another request; retry.", null, ex);
        }
    }

    private object PaymentView(OrderPayment p, string message)
    {
        var refunds = _db.PaymentRefunds.AsNoTracking().Where(r => r.OrderId == p.OrderId).ToList();
        return new { orderId = p.OrderId, message, payment = ToDto(p, refunds) };
    }

    private static PaymentDto ToDto(OrderPayment p, IReadOnlyList<PaymentRefund> refunds)
    {
        var counted = refunds.Where(r => r.State != RefundState.Failed).ToList();
        var refunded = counted.Sum(r => r.AmountMinor);
        var refundable = p.Status == PaymentStatus.Captured ? Math.Max(0, (p.CapturedMinor ?? p.AmountMinor) - refunded) : 0;
        return new PaymentDto(p.Status, p.AmountMinor / 100m, p.Currency, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus,
            p.AuthorizationExpiresAt, p.CaptureId, p.CaptureStatus, p.CapturedMinor / 100m, p.PayPalFeeMinor / 100m, p.NetMinor / 100m,
            refunded / 100m, refundable / 100m,
            counted.Select(r => new RefundDto(r.PayPalRefundId, r.PayPalStatus ?? r.State, r.AmountMinor / 100m, r.Currency, r.CreatedAt)).ToList(),
            p.LastErrorCode);
    }

    private static long ToMinor(decimal amount)
    {
        var m = amount * 100m;
        if (m != decimal.Truncate(m))
            throw new PaymentException(422, "INVALID_TOTAL", "The order total is not a whole number of cents.");
        return (long)m;
    }

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.ToUniversalTime() : null;

    private static int? ParseInvoiceOrderId(string? invoice)
    {
        if (invoice is null || !invoice.StartsWith("ESHOP-", StringComparison.Ordinal)) return null;
        var parts = invoice.Split('-');
        return parts.Length >= 2 && int.TryParse(parts[1], out var id) ? id : null;
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];

    // ---- card input → PayPal shapes (card data is only ever held in these short-lived request objects) ----------

    private static string NormalizeCard(CardInput c, out string expiry)
    {
        var number = new string((c.Number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (number.Length is < 13 or > 19) throw new PaymentException(400, "INVALID_CARD", "Card number must have 13–19 digits.");
        var cvv = c.SecurityCode ?? string.Empty;
        if (cvv.Length is < 3 or > 4 || !cvv.All(char.IsDigit)) throw new PaymentException(400, "INVALID_CARD", "securityCode must be 3–4 digits.");
        expiry = NormalizeExpiry(c.Expiry);
        return number;
    }

    private static string NormalizeExpiry(string? e)
    {
        e = e?.Trim() ?? string.Empty;
        string? month = null, year = null;
        if (e.Length == 7 && e[4] == '-') { year = e[..4]; month = e[5..]; }
        else if (e.Contains('/'))
        {
            var parts = e.Split('/');
            if (parts.Length == 2) { month = parts[0]; year = parts[1].Length == 2 ? "20" + parts[1] : parts[1]; }
        }
        if (month is null || year is null || year.Length != 4 || !int.TryParse(month, out var mm) || mm is < 1 or > 12 || !int.TryParse(year, out _))
            throw new PaymentException(400, "INVALID_CARD", "expiry must be YYYY-MM, MM/YY or MM/YYYY.");
        return $"{year}-{mm:00}";
    }

    private static Address? Billing(BillingAddressInput? b) => b?.CountryCode is null ? null : new Address
    {
        AddressLine1 = b.Line1,
        AdminArea2 = b.City,
        AdminArea1 = b.State,
        PostalCode = b.PostalCode,
        CountryCode = b.CountryCode,
    };

    private static CardRequest BuildAuthorizeCard(CardInput c)
    {
        var number = NormalizeCard(c, out var expiry);
        return new CardRequest { Number = number, Expiry = expiry, SecurityCode = c.SecurityCode, Name = c.Name, BillingAddress = Billing(c.BillingAddress) };
    }

    private static PaymentTokenRequestCard BuildVaultCard(CardInput c)
    {
        var number = NormalizeCard(c, out var expiry);
        return new PaymentTokenRequestCard { Number = number, Expiry = expiry, SecurityCode = c.SecurityCode, Name = c.Name, BillingAddress = Billing(c.BillingAddress) };
    }
}

/// <summary>A fixed set of locks picked by key hash: constant memory however many orders are in flight.</summary>
public sealed class PaymentLocks
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> Take<T>(string key, Func<Task<T>> work)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync();
        try { return await work(); }
        finally { gate.Release(); }
    }
}
