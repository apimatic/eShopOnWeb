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

namespace Microsoft.eShopWeb.PublicApi.Payments;

public interface IPaymentService
{
    Task<OrderDto> CreateOrderAsync(string buyer, CreateOrderRequestDto request, CancellationToken ct);
    Task<OrderDto> PayAsync(string buyer, int orderId, PayRequestDto request, CancellationToken ct);
    Task<OrderDto> FulfilAsync(int orderId, CancellationToken ct);
    Task<OrderDto> CancelAsync(int orderId, CancellationToken ct);
    Task<RefundResultDto> RefundAsync(string buyer, int orderId, RefundRequestDto request, string? headerKey, CancellationToken ct);
    Task<IReadOnlyList<OrderDto>> MyOrdersAsync(string buyer, CancellationToken ct);
    Task<ReconciliationReportDto> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
    Task<PaymentMethodDto> SavePaymentMethodAsync(string buyer, SavePaymentMethodRequestDto request, CancellationToken ct);
    Task<IReadOnlyList<PaymentMethodDto>> ListPaymentMethodsAsync(string buyer, CancellationToken ct);
    Task DeletePaymentMethodAsync(string buyer, string paymentMethodId, CancellationToken ct);
}

/// <summary>
/// Payment orchestration. Every PayPal write follows one order: claim (a primary-key insert the store refuses
/// to repeat) -> PayPal call (with a deterministic PayPal-Request-Id) -> record the result.
/// </summary>
public class PaymentService : IPaymentService
{
    /// <summary>PayPal honours an authorization for 3 days; capturing later should follow a reauthorization.</summary>
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> RefundGates = new();
    private static readonly Regex IdempotencyKeyPattern = new(@"^[A-Za-z0-9_.:\-]{1,64}$", RegexOptions.Compiled);

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, IPayPalGateway paypal, ILogger<PaymentService> logger)
    {
        _db = db;
        _paypal = paypal;
        _logger = logger;
    }

    // ================================================================ orders

    public async Task<OrderDto> CreateOrderAsync(string buyer, CreateOrderRequestDto request, CancellationToken ct)
    {
        if (request.Items is not { Count: > 0 })
            throw Bad("invalid_order", "An order needs at least one item.");
        if (request.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw Bad("invalid_order", "Quantities must be between 1 and 1000.");

        var wanted = request.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw Bad("unknown_catalog_item", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, Truncate(c.Name, 50), string.IsNullOrEmpty(c.PictureUri) ? "n/a" : c.PictureUri),
            c.Price, wanted[c.Id])).ToList();
        var a = request.ShipToAddress;
        var address = new Address(a?.AddressLine1 ?? "n/a", a?.City ?? "n/a", a?.State ?? "n/a", a?.CountryCode ?? "n/a", a?.PostalCode ?? "n/a");
        var order = new Order(buyer, address, items);
        if (order.Total() <= 0m) throw Bad("invalid_order", "The order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return ToDto(order, null);
    }

    public async Task<IReadOnlyList<OrderDto>> MyOrdersAsync(string buyer, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyer).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => ToDto(o, payments.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    // ================================================================= pay

    public async Task<OrderDto> PayAsync(string buyer, int orderId, PayRequestDto request, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, buyer, ct);
        var payment = await LoadPaymentAsync(orderId, ct);
        if (order.Status == OrderStatuses.Authorized) return ToDto(order, payment);        // a double click after success
        if (order.Status != OrderStatuses.AwaitingPayment)
            throw Conflict("order_not_payable", $"The order is {order.Status} and cannot be paid.");

        var cardDetails = request.Card ?? (request.HasAny ? request : null);
        var hasSaved = !string.IsNullOrWhiteSpace(request.PaymentMethodId);
        if (hasSaved == (cardDetails != null))
            throw Bad("invalid_payment_source", "Send either card details or a paymentMethodId, not both and not neither.");

        CardInput? card = cardDetails?.ToInput();
        SavedPaymentMethod? saved = null;
        if (hasSaved)
        {
            // a saved card must be the signed-in shopper's own and not deleted
            saved = await _db.SavedPaymentMethods.AsNoTracking()
                .FirstOrDefaultAsync(m => m.Id == request.PaymentMethodId && m.BuyerId == buyer && !m.Deleted, ct)
                ?? throw NotFound("payment_method_not_found", "No such saved card.");
        }

        var claimKey = $"order:{orderId}:authorize";
        var existing = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Key == claimKey, ct);
        PaymentOperationClaim claim;
        if (existing == null)
        {
            if (payment == null)
                payment = new OrderPayment { OrderId = orderId, BuyerId = buyer, CurrencyCode = _paypal.Currency, Amount = order.Total(), Reference = $"eshop-order-{orderId}-{Guid.NewGuid():N}"[..28] };
            var requestId = NewRequestId();
            var claimed = await TryClaimAsync(claimKey, requestId, ct, payment.Id == 0 ? new object[] { payment } : Array.Empty<object>());
            if (claimed == null) return await AfterLostRaceAsync(buyer, orderId, claimKey, ct);
            claim = claimed;
        }
        else if (existing.State == "Done")
        {
            return ToDto(order, payment);
        }
        else if (existing.State == "Unknown")
        {
            claim = existing;          // resume: settle what the earlier, interrupted attempt did
        }
        else
        {
            throw Conflict("payment_in_progress", "A payment for this order is already being processed.");
        }
        if (payment == null) throw new InvalidOperationException("Payment record missing for a live claim.");

        payment.SavedPaymentMethodId = saved?.Id;
        payment.CardBrand = saved?.Brand;
        payment.CardLast4 = saved?.Last4 ?? (card != null && card.Number.Length >= 4 ? card.Number[^4..] : null);
        payment.State = PaymentStates.Authorizing;
        payment.LastError = null;
        await _db.SaveChangesAsync(ct);

        var resume = claim.State == "Unknown";
        AuthorizationInfo? auth = null;
        try
        {
            payment.PayPalOrderId ??= await _paypal.CreateOrderAsync(payment.Reference, payment.Amount,
                claim.PayPalRequestId + "-o", ct);
            payment.PayPalOrderStatus = "CREATED";
            await _db.SaveChangesAsync(ct);

            if (resume) auth = await _paypal.FindOrderAuthorizationAsync(payment.PayPalOrderId!, ct);
            if (auth == null)
            {
                var result = await _paypal.AuthorizeOrderAsync(payment.PayPalOrderId!, claim.PayPalRequestId + "-a", card, saved?.PayPalVaultId, ct);
                payment.PayPalOrderStatus = result.PayPalOrderStatus;
                if (result.PayerActionRequired)
                {
                    await ReleaseAuthorizeAsync(payment, claim, "PayPal asked for shopper approval in a browser.", ct);
                    throw new PaymentException(422, "payer_action_required",
                        "PayPal requires the shopper to approve this card payment in a browser. That is not supported by this API; no money was held.");
                }
                auth = result.Authorization;
            }
        }
        catch (PaymentException ex) when (ex.Outcome == PaymentOutcome.Unknown)
        {
            // the write may have landed: settle by asking PayPal for the order's authorization before giving up
            try
            {
                if (payment.PayPalOrderId != null)
                    auth = await _paypal.FindOrderAuthorizationAsync(payment.PayPalOrderId, ct);
            }
            catch (PaymentException) { /* still unknown */ }

            if (auth == null)
            {
                claim.State = "Unknown";
                payment.LastError = ex.Message;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }
        catch (PaymentException ex) when (ex.Code != "payer_action_required")
        {
            await ReleaseAuthorizeAsync(payment, claim, ex.Message, ct);
            throw;
        }

        if (auth == null || auth.Id.Length == 0 || !string.Equals(auth.Status, "CREATED", StringComparison.OrdinalIgnoreCase))
        {
            await ReleaseAuthorizeAsync(payment, claim, $"PayPal did not hold the funds (status {auth?.Status ?? "none"}).", ct);
            throw new PaymentException(402, "authorization_not_granted", "PayPal did not authorize the payment.");
        }

        // the hold must equal the order total to the cent
        if (auth.Amount != payment.Amount || !string.Equals(auth.Currency, payment.CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("Order {OrderId}: PayPal held {HeldAmount} {HeldCurrency}, expected {Amount} {Currency}; voiding.",
                orderId, auth.Amount, auth.Currency, payment.Amount, payment.CurrencyCode);
            try { await _paypal.VoidAsync(auth.Id, claim.PayPalRequestId + "-v", ct); }
            catch (PaymentException vex) { _logger.LogError("Could not void the mismatching authorization {AuthId}: {Message}", auth.Id, vex.Message); }
            await ReleaseAuthorizeAsync(payment, claim, "The held amount did not match the order total.", ct);
            throw new PaymentException(502, "amount_mismatch", "The amount PayPal held did not match the order total; the hold was released.");
        }

        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status;
        payment.AuthorizedAmount = auth.Amount;
        payment.AuthorizedAt = auth.CreatedAt ?? DateTimeOffset.UtcNow;
        payment.AuthorizationExpiresAt = auth.ExpiresAt;
        payment.State = PaymentStates.Authorized;
        order.SetStatus(OrderStatuses.Authorized);
        claim.State = "Done";
        claim.Result = auth.Id;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} authorized (authorization {AuthId}).", orderId, auth.Id);
        return ToDto(order, payment);
    }

    private async Task ReleaseAuthorizeAsync(OrderPayment payment, PaymentOperationClaim claim, string reason, CancellationToken ct)
    {
        // PayPal definitively refused: the shopper may try again (a different card, say) under a fresh attempt number
        payment.State = PaymentStates.None;
        payment.LastError = reason;
        payment.AuthorizeAttempt++;
        payment.PayPalOrderId = null;
        payment.PayPalOrderStatus = null;
        _db.PaymentOperationClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<OrderDto> AfterLostRaceAsync(string buyer, int orderId, string claimKey, CancellationToken ct)
    {
        var winner = await _db.PaymentOperationClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == claimKey, ct);
        if (winner?.State == "Done")
        {
            var order = await LoadOrderAsync(orderId, buyer, ct);
            return ToDto(order, await LoadPaymentAsync(orderId, ct));
        }
        throw Conflict("payment_in_progress", "A payment for this order is already being processed.");
    }

    // ============================================================== fulfil

    public async Task<OrderDto> FulfilAsync(int orderId, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        var payment = await LoadPaymentAsync(orderId, ct);
        if (order.Status is OrderStatuses.Fulfilled or OrderStatuses.PartiallyRefunded or OrderStatuses.Refunded)
            return ToDto(order, payment);
        if (order.Status != OrderStatuses.Authorized || payment?.AuthorizationId == null)
            throw Conflict("order_not_fulfillable", $"The order is {order.Status}; only an authorized order can be fulfilled.");

        var claimKey = $"order:{orderId}:capture";
        var existing = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Key == claimKey, ct);
        PaymentOperationClaim claim;
        if (existing == null)
        {
            claim = await TryClaimAsync(claimKey, NewRequestId(), ct)
                ?? throw Conflict("fulfilment_in_progress", "This order is already being fulfilled.");
        }
        else if (existing.State == "Done") return ToDto(order, payment);
        else if (existing.State == "Unknown") claim = existing;
        else throw Conflict("fulfilment_in_progress", "This order is already being fulfilled.");

        payment.State = PaymentStates.Capturing;
        await _db.SaveChangesAsync(ct);

        CaptureInfo? capture = null;
        try
        {
            capture = await CaptureWithRenewalAsync(order, payment, claim.PayPalRequestId!, ct);
        }
        catch (PaymentException ex) when (ex.Outcome == PaymentOutcome.Unknown)
        {
            try { capture = payment.PayPalOrderId == null ? null : await _paypal.FindOrderCaptureAsync(payment.PayPalOrderId, ct); }
            catch (PaymentException) { }
            if (capture == null)
            {
                claim.State = "Unknown";
                payment.State = PaymentStates.Authorized;
                payment.LastError = ex.Message;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning("Fulfilment of order {OrderId} refused: {Code}", orderId, ex.Code);
            payment.State = ex.Code == "authorization_expired" ? PaymentStates.AuthorizationExpired : PaymentStates.Authorized;
            payment.LastError = ex.Message;
            _db.PaymentOperationClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        if (string.Equals(capture.Status, "DECLINED", StringComparison.OrdinalIgnoreCase) || string.Equals(capture.Status, "FAILED", StringComparison.OrdinalIgnoreCase))
        {
            payment.State = PaymentStates.Authorized;
            payment.LastError = $"PayPal capture {capture.Status}.";
            _db.PaymentOperationClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentException(502, "capture_failed", $"PayPal did not take the payment (capture {capture.Status}).");
        }

        payment.CaptureId = capture.Id;
        payment.CaptureStatus = capture.Status;
        payment.CapturedAmount = capture.Gross ?? payment.AuthorizedAmount;
        payment.PayPalFee = capture.Fee;
        payment.NetAmount = capture.Net;
        payment.CapturedAt = capture.CreatedAt ?? DateTimeOffset.UtcNow;
        payment.AuthorizationStatus = "CAPTURED";
        payment.State = PaymentStates.Captured;
        order.SetStatus(OrderStatuses.Fulfilled);
        claim.State = "Done";
        claim.Result = capture.Id;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} fulfilled (capture {CaptureId}).", orderId, capture.Id);
        return ToDto(order, payment);
    }

    private async Task<CaptureInfo> CaptureWithRenewalAsync(Order order, OrderPayment payment, string captureRequestId, CancellationToken ct)
    {
        var authId = payment.AuthorizationId!;
        var auth = await _paypal.GetAuthorizationAsync(authId, ct);
        payment.AuthorizationStatus = auth.Status;
        payment.AuthorizationExpiresAt = auth.ExpiresAt ?? payment.AuthorizationExpiresAt;

        if (auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
        {
            // an earlier, interrupted capture did land
            var done = payment.PayPalOrderId == null ? null : await _paypal.FindOrderCaptureAsync(payment.PayPalOrderId, ct);
            if (done != null) return done;
            throw Conflict("already_captured", "PayPal reports the authorization as already captured, but the capture could not be found.");
        }
        if (auth.Status is "VOIDED" or "DENIED" or "EXPIRED")
            throw Expired(order, payment, auth, $"PayPal reports the authorization as {auth.Status}.");

        var now = DateTimeOffset.UtcNow;
        var hardExpiry = auth.ExpiresAt ?? payment.AuthorizationExpiresAt;
        if (hardExpiry != null && hardExpiry <= now)
            throw Expired(order, payment, auth, "The authorization passed its PayPal expiry time.");

        var honorEnds = (payment.LastReauthorizedAt ?? payment.AuthorizedAt ?? now) + HonorPeriod;
        var reauthorized = false;
        if (now >= honorEnds && payment.ReauthorizeCount == 0)
            reauthorized = await TryReauthorizeAsync(payment, ct);       // stale: renew first, best effort

        try
        {
            return await _paypal.CaptureAsync(authId, payment.AuthorizedAmount ?? payment.Amount, captureRequestId, ct);
        }
        catch (PaymentException ex) when (ex.Outcome == PaymentOutcome.Refused && !reauthorized && payment.ReauthorizeCount == 0
                                          && ex.ProviderStatus is 400 or 422 or 409)
        {
            // PayPal refused the capture of a hold that went stale: renew it once, then capture again
            if (await TryReauthorizeAsync(payment, ct))
            {
                try { return await _paypal.CaptureAsync(authId, payment.AuthorizedAmount ?? payment.Amount, captureRequestId, ct); }
                catch (PaymentException ex2) when (ex2.Outcome == PaymentOutcome.Refused)
                {
                    throw Expired(order, payment, auth, $"Capture was refused even after renewal: {ex2.Message}", ex2.DebugId);
                }
            }
            throw Expired(order, payment, auth, $"Capture was refused and the authorization could not be renewed: {ex.Message}", ex.DebugId);
        }
    }

    private async Task<bool> TryReauthorizeAsync(OrderPayment payment, CancellationToken ct)
    {
        var claimKey = $"order:{payment.OrderId}:reauth:{payment.AuthorizationId}";
        // a second renewal of the same authorization is refused locally (PayPal allows one reauthorization)
        var claim = await TryClaimAsync(claimKey, NewRequestId(), ct);
        if (claim == null) return false;
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(payment.AuthorizationId!, claim.PayPalRequestId!, ct);
            payment.ReauthorizeCount++;
            payment.LastReauthorizedAt = DateTimeOffset.UtcNow;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizationExpiresAt = renewed.ExpiresAt ?? payment.AuthorizationExpiresAt;
            payment.AuthorizedAmount = renewed.Amount ?? payment.AuthorizedAmount;
            claim.State = "Done";
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId}: authorization {AuthId} reauthorized.", payment.OrderId, payment.AuthorizationId);
            return true;
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning("Order {OrderId}: reauthorization not possible: {Code} {Message}", payment.OrderId, ex.Code, ex.Message);
            if (ex.Outcome == PaymentOutcome.Unknown) claim.State = "Unknown";   // keep the claim: never renew blindly twice
            await _db.SaveChangesAsync(CancellationToken.None);
            return false;
        }
    }

    private static PaymentException Expired(Order order, OrderPayment payment, AuthorizationInfo auth, string reason, string? debugId = null)
        => new(409, "authorization_expired",
            $"The PayPal authorization {payment.AuthorizationId} for order {order.Id} (held {payment.AuthorizedAt:u}, " +
            $"PayPal expiry {(auth.ExpiresAt ?? payment.AuthorizationExpiresAt):u}) can no longer be captured or renewed. {reason} " +
            $"Operator action: cancel the order (POST /api/orders/{order.Id}/cancel) and ask the shopper to place and pay a new order." +
            (debugId == null ? "" : $" PayPal debug id: {debugId}."), PaymentOutcome.Refused, debugId);

    // ================================================================ cancel

    public async Task<OrderDto> CancelAsync(int orderId, CancellationToken ct)
    {
        var order = await LoadOrderAsync(orderId, null, ct);
        var payment = await LoadPaymentAsync(orderId, ct);
        if (order.Status == OrderStatuses.Cancelled) return ToDto(order, payment);
        if (order.Status == OrderStatuses.AwaitingPayment)
        {
            // nothing was held (a refused or abandoned attempt leaves no hold): no money ever moved
            order.SetStatus(OrderStatuses.Cancelled);
            await _db.SaveChangesAsync(ct);
            return ToDto(order, payment);
        }
        if (order.Status != OrderStatuses.Authorized || payment?.AuthorizationId == null)
            throw Conflict("order_not_cancellable", $"The order is {order.Status}; after fulfilment use a refund instead.");

        var claimKey = $"order:{orderId}:void";
        var existing = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Key == claimKey, ct);
        PaymentOperationClaim claim;
        if (existing == null)
            claim = await TryClaimAsync(claimKey, NewRequestId(), ct) ?? throw Conflict("cancel_in_progress", "This order is already being cancelled.");
        else if (existing.State == "Done") return ToDto(order, payment);
        else if (existing.State == "Unknown") claim = existing;
        else throw Conflict("cancel_in_progress", "This order is already being cancelled.");

        payment.State = PaymentStates.Voiding;
        await _db.SaveChangesAsync(ct);
        try
        {
            await _paypal.VoidAsync(payment.AuthorizationId, claim.PayPalRequestId!, ct);
        }
        catch (PaymentException ex)
        {
            // settle: what does PayPal say about the hold?
            AuthorizationInfo? now = null;
            try { now = await _paypal.GetAuthorizationAsync(payment.AuthorizationId, ct); } catch (PaymentException) { }

            if (now?.Status == "VOIDED") { /* the void did land */ }
            else if (now?.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
            {
                payment.State = PaymentStates.Captured;
                _db.PaymentOperationClaims.Remove(claim);
                await _db.SaveChangesAsync(CancellationToken.None);
                throw Conflict("already_captured", "The payment was already captured; refund it instead.");
            }
            else if (ex.Outcome == PaymentOutcome.Refused && (payment.State == PaymentStates.AuthorizationExpired || IsLapsed(payment, now)))
            {
                _logger.LogWarning("Order {OrderId}: void refused for a lapsed authorization; cancelling locally.", orderId);
            }
            else
            {
                if (ex.Outcome == PaymentOutcome.Unknown) claim.State = "Unknown";
                else _db.PaymentOperationClaims.Remove(claim);
                payment.State = PaymentStates.Authorized;
                payment.LastError = ex.Message;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }
        payment.State = PaymentStates.Voided;
        payment.AuthorizationStatus = "VOIDED";
        order.SetStatus(OrderStatuses.Cancelled);
        claim.State = "Done";
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} cancelled; authorization {AuthId} voided.", orderId, payment.AuthorizationId);
        return ToDto(order, payment);
    }

    private static bool IsLapsed(OrderPayment p, AuthorizationInfo? now)
        => (now?.ExpiresAt ?? p.AuthorizationExpiresAt) is { } e && e <= DateTimeOffset.UtcNow;

    // =============================================================== refund

    public async Task<RefundResultDto> RefundAsync(string buyer, int orderId, RefundRequestDto request, string? headerKey, CancellationToken ct)
    {
        var key = (request.IdempotencyKey ?? headerKey)?.Trim();
        if (string.IsNullOrEmpty(key) || !IdempotencyKeyPattern.IsMatch(key))
            throw Bad("invalid_idempotency_key", "An idempotency key (body 'idempotencyKey' or the Idempotency-Key header) of 1-64 letters, digits or _ . : - is required.");
        if (request.Amount is { } a0 && (a0 <= 0 || a0 != Math.Round(a0, 2)))
            throw Bad("invalid_amount", "The refund amount must be positive with at most two decimals.");

        var order = await LoadOrderAsync(orderId, buyer, ct);
        var gate = RefundGates.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        PaymentOperationClaim claim;
        PaymentRefund refund;
        OrderPayment payment;

        await gate.WaitAsync(ct);
        try
        {
            payment = await LoadPaymentAsync(orderId, ct) ?? throw Conflict("order_not_refundable", "The order has no captured payment.");
            if (payment.CaptureId == null || payment.CapturedAmount == null || payment.CaptureStatus is not ("COMPLETED" or "PARTIALLY_REFUNDED"))
                throw Conflict("order_not_refundable", "Only a fulfilled order with a completed capture can be refunded.");

            var claimKey = $"order:{orderId}:refund:{key}";
            var existing = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Key == claimKey, ct);
            if (existing != null)
            {
                refund = payment.Refunds.First(r => r.IdempotencyKey == key);
                if (request.Amount != null && request.Amount != refund.Amount)
                    throw Conflict("idempotency_key_reused", "This idempotency key was already used for a different refund amount.");
                if (existing.State == "Done") return ToRefundResult(order, payment, refund);
                if (existing.State == "Claimed") throw Conflict("refund_in_progress", "This refund is already being processed.");
                claim = existing;            // Unknown: settle by replaying under the same PayPal-Request-Id below
            }
            else
            {
                var reserved = payment.Refunds.Where(r => r.CountsAgainstCapture).Sum(r => r.Amount);
                var remaining = payment.CapturedAmount.Value - reserved;
                var amount = request.Amount ?? remaining;
                if (amount <= 0) throw new PaymentException(422, "nothing_to_refund", "The captured amount has already been refunded.");
                if (amount > remaining)
                    throw new PaymentException(422, "refund_exceeds_capture",
                        $"Only {remaining:0.00} {payment.CurrencyCode} of the {payment.CapturedAmount:0.00} captured is still refundable.");

                var requestId = NewRequestId();
                refund = new PaymentRefund { OrderPaymentId = payment.Id, IdempotencyKey = key, Amount = amount, Status = "Reserved" };
                payment.Refunds.Add(refund);
                var claimed = await TryClaimAsync(claimKey, requestId, ct, refund);
                if (claimed == null)
                {
                    payment.Refunds.Remove(refund);
                    throw Conflict("refund_in_progress", "This refund is already being processed.");
                }
                claim = claimed;
            }
        }
        finally { gate.Release(); }

        RefundInfo? info = null;
        for (var attempt = 1; attempt <= 2 && info == null; attempt++)
        {
            try
            {
                info = await _paypal.RefundAsync(payment.CaptureId!, refund.Amount, claim.PayPalRequestId!, ct);
            }
            catch (PaymentException ex) when (ex.Outcome == PaymentOutcome.Unknown && attempt == 1)
            {
                // the write may have landed: replay once under the same PayPal-Request-Id (PayPal returns the original refund)
                _logger.LogWarning("Order {OrderId}: refund outcome unknown, replaying with the same request id.", orderId);
            }
            catch (PaymentException ex) when (ex.Outcome == PaymentOutcome.Unknown)
            {
                refund.Status = "Unknown";
                claim.State = "Unknown";
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            catch (PaymentException)
            {
                // refused: free the reservation and the key
                payment.Refunds.Remove(refund);
                _db.PaymentRefunds.Remove(refund);
                _db.PaymentOperationClaims.Remove(claim);
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }

        refund.PayPalRefundId = info!.Id;
        refund.Status = info.Status.ToUpperInvariant();
        claim.State = "Done";
        claim.Result = info.Id;
        var refunded = payment.Refunds.Where(r => r.CountsAgainstCapture).Sum(r => r.Amount);
        order.SetStatus(refunded >= payment.CapturedAmount ? OrderStatuses.Refunded : OrderStatuses.PartiallyRefunded);
        payment.CaptureStatus = refunded >= payment.CapturedAmount ? "REFUNDED" : "PARTIALLY_REFUNDED";
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId}: refund {RefundId} of {Amount} ({Status}).", orderId, info.Id, refund.Amount, refund.Status);
        return ToRefundResult(order, payment, refund);
    }

    private static RefundResultDto ToRefundResult(Order order, OrderPayment p, PaymentRefund r)
    {
        var refunded = p.Refunds.Where(x => x.CountsAgainstCapture).Sum(x => x.Amount);
        return new RefundResultDto(r.PayPalRefundId, r.Status, r.Amount, order.Id, order.Status, refunded, (p.CapturedAmount ?? 0) - refunded);
    }

    // ======================================================== saved cards

    public async Task<PaymentMethodDto> SavePaymentMethodAsync(string buyer, SavePaymentMethodRequestDto request, CancellationToken ct)
    {
        var details = request.Card ?? (request.HasAny ? request : null) ?? throw Bad("invalid_card", "Card details are required.");
        var card = details.ToInput();
        var key = request.IdempotencyKey?.Trim();
        if (key != null && !IdempotencyKeyPattern.IsMatch(key)) throw Bad("invalid_idempotency_key", "The idempotency key is not valid.");

        PaymentOperationClaim? claim = null;
        string requestId;
        if (key != null)
        {
            var claimKey = $"pm:{Sha(buyer)[..16]}:{key}";
            requestId = NewRequestId();
            var existing = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Key == claimKey, ct);
            if (existing == null) claim = await TryClaimAsync(claimKey, requestId, ct);
            else if (existing.State == "Unknown") claim = existing;
            else if (existing.State == "Done")
                return ToDto(await _db.SavedPaymentMethods.AsNoTracking().FirstAsync(m => m.Id == existing.Result && m.BuyerId == buyer, ct));
            if (claim == null) throw Conflict("save_in_progress", "This card is already being saved.");
        }
        else requestId = NewRequestId();

        VaultedCard vaulted;
        try
        {
            vaulted = await _paypal.VaultCardAsync(card, "shopper-" + Sha(buyer)[..24], claim?.PayPalRequestId ?? requestId, ct);
        }
        catch (PaymentException ex)
        {
            if (claim != null)
            {
                if (ex.Outcome == PaymentOutcome.Unknown) claim.State = "Unknown";   // repeat the request with the same key to settle
                else _db.PaymentOperationClaims.Remove(claim);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            throw;
        }

        var method = new SavedPaymentMethod
        {
            BuyerId = buyer, PayPalVaultId = vaulted.VaultId, Brand = vaulted.Brand, Last4 = vaulted.Last4, Expiry = vaulted.Expiry,
        };
        _db.SavedPaymentMethods.Add(method);
        if (claim != null) { claim.State = "Done"; claim.Result = method.Id; }
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Saved card {PaymentMethodId} created.", method.Id);
        return ToDto(method);
    }

    public async Task<IReadOnlyList<PaymentMethodDto>> ListPaymentMethodsAsync(string buyer, CancellationToken ct)
        => (await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.BuyerId == buyer && !m.Deleted).ToListAsync(ct))
            .OrderBy(m => m.CreatedAt).Select(ToDto).ToList();

    public async Task DeletePaymentMethodAsync(string buyer, string paymentMethodId, CancellationToken ct)
    {
        var method = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyer, ct);
        if (method == null || (method.Deleted && method.RemoteDeleted))
            throw NotFound("payment_method_not_found", "No such saved card.");

        // the card stops being listed and usable first; removal at PayPal follows (and is retried by repeating the DELETE)
        method.Deleted = true;
        await _db.SaveChangesAsync(ct);
        try
        {
            await _paypal.DeleteVaultedCardAsync(method.PayPalVaultId, ct);
        }
        catch (PaymentException ex) when (ex.Outcome == PaymentOutcome.Unknown)
        {
            // settle: is it gone at PayPal?
            bool exists;
            try { exists = await _paypal.VaultedCardExistsAsync(method.PayPalVaultId, ct); }
            catch (PaymentException) { throw ex; }
            if (exists) throw;
        }
        method.RemoteDeleted = true;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ======================================================== reconciliation

    public async Task<ReconciliationReportDto> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw Bad("invalid_range", "'to' must be after 'from'.");
        if (to - from > TimeSpan.FromDays(1100)) throw Bad("invalid_range", "The range may not exceed 1100 days; split it.");

        const int pageSize = 500, maxPagesPerWindow = 200;
        var rows = new Dictionary<string, SearchedTransaction>();
        var incomplete = new List<IncompleteWindowDto>();
        for (var start = from; start < to;)
        {
            var end = start + TimeSpan.FromDays(30) < to ? start + TimeSpan.FromDays(30) : to;   // PayPal limits one search to 31 days
            var page = 1;
            var pagesRead = 0;
            string? failure = null;
            while (true)
            {
                try
                {
                    var result = await _paypal.SearchTransactionsAsync(start, end, page, pageSize, ct);
                    pagesRead++;
                    foreach (var t in result.Items) rows[t.TransactionId] = t;
                    if (page >= result.TotalPages || result.Items.Count == 0) break;
                    if (pagesRead >= maxPagesPerWindow) { failure = $"stopped after {maxPagesPerWindow} pages of {result.TotalPages}"; break; }
                    page++;
                }
                catch (PaymentException ex)
                {
                    failure = $"PayPal search failed on page {page}: {ex.Code}";
                    break;
                }
            }
            if (failure != null) incomplete.Add(new IncompleteWindowDto(start, end, pagesRead, failure));
            start = end;
        }

        var payments = await _db.OrderPayments.Include(p => p.Refunds).AsNoTracking().ToListAsync(ct);
        var byId = new Dictionary<string, (string Kind, int OrderId, decimal Amount)>();
        foreach (var p in payments)
        {
            if (p.CaptureId != null) byId[p.CaptureId] = ("capture", p.OrderId, p.CapturedAmount ?? 0);
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId != null)) byId[r.PayPalRefundId!] = ("refund", p.OrderId, r.Amount);
        }
        var byReference = payments.Where(p => p.Reference.Length > 0).ToDictionary(p => p.Reference, p => p.OrderId);

        var matched = new List<ReconciledTransactionDto>();
        var paypalOnly = new List<ReconciledTransactionDto>();
        foreach (var t in rows.Values.OrderBy(t => t.InitiatedAt))
        {
            int? orderId = null; string? by = null; decimal? expected = null;
            if (byId.TryGetValue(t.TransactionId, out var local)) { orderId = local.OrderId; by = "transaction_id"; expected = local.Amount; }
            else if (t.CustomField is { } cf && byReference.TryGetValue(cf, out var oid))
            { orderId = oid; by = "order_reference"; }

            var mismatch = expected != null && t.Amount != null && Math.Abs(t.Amount.Value) != expected;
            var dto = new ReconciledTransactionDto(t.TransactionId, t.EventCode, t.Status, t.Amount, t.Currency, t.Fee, t.InitiatedAt, orderId, by, mismatch);
            (orderId == null ? paypalOnly : matched).Add(dto);
        }

        var seen = rows.Keys.ToHashSet();
        var eshopOnly = new List<LocalTransactionDto>();
        foreach (var p in payments)
        {
            if (p.CaptureId != null && p.CapturedAt is { } at && at >= from && at < to && !seen.Contains(p.CaptureId))
                eshopOnly.Add(new LocalTransactionDto("capture", p.CaptureId, p.OrderId, p.CapturedAmount ?? 0, at));
            foreach (var r in p.Refunds.Where(r => r.PayPalRefundId != null && r.CreatedAt >= from && r.CreatedAt < to && !seen.Contains(r.PayPalRefundId!)))
                eshopOnly.Add(new LocalTransactionDto("refund", r.PayPalRefundId!, p.OrderId, r.Amount, r.CreatedAt));
        }

        return new ReconciliationReportDto(from, to, incomplete.Count == 0, incomplete, rows.Count, matched.Count, matched, paypalOnly, eshopOnly,
            "PayPal's transaction reporting lags live activity: recent eShop-only items may simply not be reported yet.");
    }

    // ============================================================= plumbing

    private async Task<Order> LoadOrderAsync(int orderId, string? buyer, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // another shopper's order is indistinguishable from a missing one
        if (order == null || (buyer != null && order.BuyerId != buyer)) throw NotFound("order_not_found", "No such order.");
        return order;
    }

    private Task<OrderPayment?> LoadPaymentAsync(int orderId, CancellationToken ct)
        => _db.OrderPayments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

    /// <summary>Inserts the claim (plus anything that must be recorded with it) in one save. The store refuses a duplicate key.</summary>
    private async Task<PaymentOperationClaim?> TryClaimAsync(string key, string requestId, CancellationToken ct, params object[] with)
    {
        var claim = new PaymentOperationClaim { Key = key, PayPalRequestId = requestId };
        _db.PaymentOperationClaims.Add(claim);
        foreach (var w in with) if (_db.Entry(w).State == EntityState.Detached) _db.Add(w);
        try
        {
            await _db.SaveChangesAsync(ct);
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            foreach (var w in with) _db.Entry(w).State = EntityState.Detached;
            return null;
        }
    }

    private OrderDto ToDto(Order order, OrderPayment? p)
    {
        var items = order.OrderItems.Select(i => new OrderItemDto(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList();
        var currency = p?.CurrencyCode is { Length: > 0 } c ? c : _paypal.Currency;
        PaymentStateDto payment = p == null
            ? new PaymentStateDto { State = PaymentStates.None, Amount = order.Total(), Currency = currency }
            : new PaymentStateDto
            {
                State = p.State, Amount = p.Amount, Currency = p.CurrencyCode,
                Card = p.CardLast4 == null && p.CardBrand == null ? null : new CardSummaryDto(p.CardBrand, p.CardLast4),
                PayPalOrderId = p.PayPalOrderId, AuthorizationId = p.AuthorizationId, AuthorizationStatus = p.AuthorizationStatus,
                AuthorizedAmount = p.AuthorizedAmount, AuthorizationExpiresAt = p.AuthorizationExpiresAt,
                CaptureId = p.CaptureId, CaptureStatus = p.CaptureStatus, CapturedAmount = p.CapturedAmount,
                PayPalFee = p.PayPalFee, NetAmount = p.NetAmount, CapturedAt = p.CapturedAt,
                RefundedAmount = p.Refunds.Where(r => r.CountsAgainstCapture && r.PayPalRefundId != null).Sum(r => r.Amount),
                Refunds = p.Refunds.Where(r => r.PayPalRefundId != null).OrderBy(r => r.CreatedAt)
                    .Select(r => new RefundDto(r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt)).ToList(),
                LastError = p.LastError,
            };
        return new OrderDto(order.Id, order.Status, order.Total(), currency, order.OrderDate, items, payment);
    }

    private static PaymentMethodDto ToDto(SavedPaymentMethod m)
        => new(m.Id, m.Brand, m.Last4, m.Expiry, $"{Pretty(m.Brand)} ending in {m.Last4}", m.CreatedAt);

    private static string Pretty(string brand) => string.IsNullOrEmpty(brand) ? "Card" : char.ToUpperInvariant(brand[0]) + brand[1..].ToLowerInvariant().Replace('_', ' ');

    /// <summary>A fresh PayPal-Request-Id minted with each claim and stored on it: PayPal keys replays by this id alone, so it must never repeat across databases.</summary>
    private static string NewRequestId() => "eshop-" + Guid.NewGuid().ToString("N");

    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
    private static PaymentException Bad(string code, string message) => new(400, code, message);
    private static PaymentException NotFound(string code, string message) => new(404, code, message);
    private static PaymentException Conflict(string code, string message) => new(409, code, message);
}
