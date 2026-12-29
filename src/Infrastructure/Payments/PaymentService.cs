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

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public record OrderLineInput(int CatalogItemId, int Quantity);
public record PayInput(CardDetails? Card, string? PaymentMethodId);
public record OrderWithPayment(Order Order, OrderPayment? Payment);
public record ReconciliationRow(TransactionRow Transaction, int? OrderId);
public record MissingAtPayPal(int OrderId, string Reference, string Kind);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool IsComplete, int WindowsCovered, int WindowsTotal,
    DateTimeOffset? CoveredUntil, IReadOnlyList<ReconciliationRow> PayPalTransactions,
    IReadOnlyList<ReconciliationRow> UnknownToEShop, IReadOnlyList<MissingAtPayPal> MissingAtPayPal);

/// <summary>
/// Orchestrates order payment against PayPal. PayPal owns the money state; this class keeps the ids and statuses
/// needed to act on it later, and answers a repeated request with what is already there.
/// </summary>
public class PaymentService
{
    private const int MaxReconciliationPages = 200;
    private const int MaxReconciliationWindows = 24;
    private const int WindowDays = 30;

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly PayPalSettings _settings;
    private readonly IUriComposer _uriComposer;
    private readonly PaymentLocks _locks;
    private readonly ILogger<PaymentService> _logger;
    private readonly TimeProvider _clock;

    public PaymentService(CatalogContext db, IPayPalGateway paypal, IOptions<PayPalSettings> settings, IUriComposer uriComposer,
        PaymentLocks locks, ILogger<PaymentService> logger, TimeProvider? clock = null)
    {
        _db = db;
        _paypal = paypal;
        _settings = settings.Value;
        _uriComposer = uriComposer;
        _locks = locks;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public string Currency => _settings.CurrencyCode;

    // ============================================================== Orders

    public async Task<Order> PlaceOrderAsync(string buyerId, IReadOnlyList<OrderLineInput> lines, Address? shipTo, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0)
            throw new PaymentException(400, "empty_order", "An order needs at least one item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 1000))
            throw new PaymentException(400, "invalid_quantity", "Quantities must be between 1 and 1000.");

        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLineInput(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = merged.Select(m => m.CatalogItemId).ToList();
        var items = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var missing = ids.Except(items.Select(i => i.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(422, "unknown_catalog_item", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = merged.Select(m =>
        {
            var item = items.First(i => i.Id == m.CatalogItemId);
            var pic = string.IsNullOrWhiteSpace(item.PictureUri) ? "none" : _uriComposer.ComposePicUri(item.PictureUri);
            return new OrderItem(new CatalogItemOrdered(item.Id, item.Name, pic), item.Price, m.Quantity);
        }).ToList();

        var order = new Order(buyerId, shipTo ?? new Address("Not provided", "Not provided", "", "Not provided", "00000"), orderItems);
        if (PayPalMoney.Round(order.Total(), Currency) <= 0)
            throw new PaymentException(422, "zero_total", "The order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return order;
    }

    public async Task<IReadOnlyList<OrderWithPayment>> GetMyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToListAsync(ct);
        return orders.Select(o => new OrderWithPayment(o, payments.FirstOrDefault(p => p.OrderId == o.Id))).ToList();
    }

    public decimal TotalOf(Order order) => PayPalMoney.Round(order.Total(), Currency);

    private async Task<(Order Order, OrderPayment? Payment)> LoadAsync(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        // Somebody else's order is indistinguishable from a missing one.
        if (order is null || (buyerId is not null && order.BuyerId != buyerId))
            throw new PaymentException(404, "order_not_found", "Order not found.");
        var payment = await _db.OrderPayments.Include(p => p.Refunds).FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        return (order, payment);
    }

    // ================================================================ Pay

    public async Task<OrderWithPayment> PayAsync(string buyerId, int orderId, PayInput input, CancellationToken ct)
    {
        if ((input.Card is null) == (input.PaymentMethodId is null))
            throw new PaymentException(400, "invalid_payment_source", "Provide either card details or a paymentMethodId, not both and not neither.");
        if (input.Card is not null) ValidateCard(input.Card);

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, payment) = await LoadAsync(orderId, buyerId, ct);

        if (order.Status == OrderStatus.Cancelled)
            throw new PaymentException(409, "order_cancelled", "The order was cancelled.");
        if (order.Status != OrderStatus.AwaitingPayment)
            return new OrderWithPayment(order, payment); // a repeat: already authorized (or beyond) - never authorize twice

        string? vaultId = null;
        if (input.PaymentMethodId is not null)
        {
            var saved = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PublicId == input.PaymentMethodId && s.BuyerId == buyerId, ct);
            if (saved is null)
                throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
            vaultId = saved.VaultTokenId;
        }

        var total = TotalOf(order);
        if (payment is null)
        {
            payment = new OrderPayment { OrderId = orderId, Currency = Currency, Amount = total };
            _db.OrderPayments.Add(payment);
        }

        try
        {
            // A previous attempt may have reached PayPal without us hearing back: look before sending anything new.
            if (payment.PayPalOrderId is not null && payment.AuthorizationId is null)
            {
                var found = await FindHeldAuthorizationAsync(payment.PayPalOrderId, total, ct);
                if (found is not null)
                {
                    await RecordAuthorizationAsync(order, payment, found, null, null, ct);
                    return new OrderWithPayment(order, payment);
                }
            }

            payment.PayPalOrderId ??= await _paypal.CreateOrderAsync(total, Currency, orderId.ToString(CultureInfo.InvariantCulture),
                $"eshop-ord-{payment.RequestKey}-{payment.Attempt}");
            await _db.SaveChangesAsync(ct);

            AuthorizeOutcome outcome;
            try
            {
                outcome = await _paypal.AuthorizeOrderAsync(payment.PayPalOrderId, input.Card, vaultId, $"eshop-auth-{payment.RequestKey}-{payment.Attempt}");
            }
            catch (PayPalException ex) when (ex.Kind == PayPalFailureKind.Unknown)
            {
                var found = await FindHeldAuthorizationAsync(payment.PayPalOrderId, total, ct);
                if (found is null) throw;
                outcome = new AuthorizeOutcome("COMPLETED", false, found, null, null);
            }

            if (outcome.ChallengeRequired)
                throw ChallengeRequired();

            if (outcome.Authorization is null || !IsHeld(outcome.Authorization.Status))
                throw new PaymentException(422, "authorization_declined",
                    $"PayPal did not place a hold on the card (order status {outcome.OrderStatus}, authorization status {outcome.Authorization?.Status ?? "none"}).");

            await RecordAuthorizationAsync(order, payment, outcome.Authorization, outcome.CardBrand, outcome.CardLastDigits, ct);
            _logger.LogInformation("Order {OrderId} authorized: paypalOrder={PayPalOrderId} authorization={AuthorizationId}",
                orderId, payment.PayPalOrderId, payment.AuthorizationId);
            return new OrderWithPayment(order, payment);
        }
        catch (PayPalException ex) when (ex.Kind != PayPalFailureKind.Unknown)
        {
            await ResetAttemptAsync(payment);
            if (ex.Kind == PayPalFailureKind.Rejected && ex.HasIssue("PAYER_ACTION_REQUIRED", "3D_SECURE", "THREE_D", "AUTHENTICATION_REQUIRED"))
                throw ChallengeRequired(ex.DebugId);
            throw Map(ex, "authorize the order");
        }
        catch (PaymentException)
        {
            await ResetAttemptAsync(payment);
            throw;
        }
        catch (PayPalException ex)
        {
            throw Map(ex, "authorize the order");
        }
    }

    private static PaymentException ChallengeRequired(string? debugId = null) => new(422, "payer_action_required",
        "PayPal requires the shopper to approve this card in a browser (3-D Secure challenge). This API does not support browser approval; use a different card.", debugId);

    private async Task ResetAttemptAsync(OrderPayment payment)
    {
        // A definite failure: the next try is a new act with fresh PayPal request ids and a new PayPal order.
        if (payment.AuthorizationId is not null) return;
        payment.Attempt++;
        payment.PayPalOrderId = null;
        payment.UpdatedAt = _clock.GetUtcNow();
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static bool IsHeld(string status) => status is "CREATED" or "PENDING";

    private async Task<PayPalAuthorization?> FindHeldAuthorizationAsync(string payPalOrderId, decimal total, CancellationToken ct)
    {
        var snap = await _paypal.GetOrderAsync(payPalOrderId, ct);
        return snap.Authorizations.FirstOrDefault(a => IsHeld(a.Status) && a.Amount == total);
    }

    private async Task RecordAuthorizationAsync(Order order, OrderPayment payment, PayPalAuthorization auth, string? brand, string? last4, CancellationToken ct)
    {
        payment.AuthorizationId = auth.Id;
        payment.AuthorizationStatus = auth.Status;
        payment.AuthorizedAt = auth.CreatedAt ?? _clock.GetUtcNow();
        payment.AuthorizationExpiresAt = auth.ExpiresAt;
        payment.CardBrand = brand ?? payment.CardBrand;
        payment.CardLastDigits = last4 ?? payment.CardLastDigits;
        payment.UpdatedAt = _clock.GetUtcNow();
        order.SetStatus(OrderStatus.Authorized);
        await _db.SaveChangesAsync(ct);
    }

    // ============================================================== Fulfil

    public async Task<OrderWithPayment> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, payment) = await LoadAsync(orderId, null, ct);

        switch (order.Status)
        {
            case OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded:
                return new OrderWithPayment(order, payment); // already fulfilled: the money was taken once
            case OrderStatus.Cancelled:
                throw new PaymentException(409, "order_cancelled", "The order was cancelled and cannot be fulfilled.");
            case OrderStatus.AwaitingPayment:
                throw new PaymentException(409, "order_not_paid", "The order has no authorized payment to capture.");
        }
        if (payment is null)
            throw new PaymentException(409, "order_not_paid", "The order has no authorized payment to capture.");
        var total = payment.Amount;

        try
        {
            // 1. What does PayPal say about the hold right now?
            var auth = await _paypal.GetAuthorizationAsync(payment.AuthorizationId!, ct);
            payment.AuthorizationStatus = auth.Status;
            payment.AuthorizationExpiresAt = auth.ExpiresAt ?? payment.AuthorizationExpiresAt;

            if (auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
            {
                // An earlier capture reached PayPal but we never recorded it.
                var snap = await _paypal.GetOrderAsync(payment.PayPalOrderId!, ct);
                var existing = snap.Captures.FirstOrDefault(c => (c.Status is "COMPLETED" or "PENDING") && c.Amount == total);
                if (existing is not null)
                    return await RecordCaptureAsync(order, payment, existing, ct);
                throw new PaymentException(409, "authorization_already_captured", "The authorization was already captured for a different amount; reconcile it in the PayPal dashboard.");
            }
            if (auth.Status is "VOIDED" or "DENIED")
                throw new PaymentException(409, "authorization_not_usable", $"The authorization is {auth.Status.ToLowerInvariant()} at PayPal; the shopper must pay the order again.");

            // 2. Stale hold: renew it instead of failing.
            var now = _clock.GetUtcNow();
            var authorizedAt = auth.CreatedAt ?? payment.AuthorizedAt ?? now;
            var ageDays = (now - authorizedAt).TotalDays;
            string? renewalFailure = null;
            if (ageDays > _settings.MaxAuthorizationAgeDays)
                throw Expired(ageDays, $"it is past the {_settings.MaxAuthorizationAgeDays}-day limit and can no longer be renewed", null);
            if (ageDays > _settings.HonorPeriodDays)
                renewalFailure = await TryReauthorizeAsync(payment, total, ct);

            // 3. Take the money.
            PayPalCapture capture;
            try
            {
                capture = await CaptureOnceAsync(payment, total, $"eshop-cap-{payment.RequestKey}-{payment.ReauthorizationCount}", ct);
            }
            catch (PayPalException ex) when (ex.Kind == PayPalFailureKind.Rejected && renewalFailure is null && payment.ReauthorizationCount == 0
                                              && ex.HasIssue("EXPIRED", "AUTHORIZATION_VOIDED", "AUTHORIZATION_EXPIRED"))
            {
                renewalFailure = await TryReauthorizeAsync(payment, total, ct);
                if (renewalFailure is not null) throw Expired(ageDays, "PayPal says the authorization has expired", renewalFailure);
                capture = await CaptureOnceAsync(payment, total, $"eshop-cap-{payment.RequestKey}-{payment.ReauthorizationCount}", ct);
            }
            catch (PayPalException ex) when (ex.Kind == PayPalFailureKind.Rejected && renewalFailure is not null
                                              && ex.HasIssue("EXPIRED", "AUTHORIZATION"))
            {
                throw Expired(ageDays, "PayPal refused to capture it", renewalFailure);
            }

            if (capture.Status is "DECLINED" or "FAILED")
                throw new PaymentException(422, "capture_declined", $"PayPal did not take the money (capture status {capture.Status}).");

            return await RecordCaptureAsync(order, payment, capture, ct);
        }
        catch (PayPalException ex)
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            throw Map(ex, "capture the payment");
        }
    }

    private static PaymentException Expired(double ageDays, string why, string? renewalFailure) => new(409, "authorization_expired",
        $"The hold on the shopper's card is {ageDays:F0} days old and could not be captured: {why}." +
        (renewalFailure is null ? "" : $" Renewal failed: {renewalFailure}.") +
        " Action: cancel this order and ask the shopper to place and pay a new one.");

    /// <summary>Returns null on success, otherwise a short operator-readable reason.</summary>
    private async Task<string?> TryReauthorizeAsync(OrderPayment payment, decimal total, CancellationToken ct)
    {
        try
        {
            var renewed = await _paypal.ReauthorizeAsync(payment.AuthorizationId!, total, payment.Currency,
                $"eshop-reauth-{payment.RequestKey}-{payment.ReauthorizationCount + 1}", ct);
            payment.ReauthorizationCount++;
            payment.AuthorizationId = string.IsNullOrEmpty(renewed.Id) ? payment.AuthorizationId : renewed.Id;
            payment.AuthorizationStatus = renewed.Status;
            payment.AuthorizedAt = renewed.CreatedAt ?? _clock.GetUtcNow();
            payment.AuthorizationExpiresAt = renewed.ExpiresAt;
            await _db.SaveChangesAsync(ct);
            _logger.LogWarning("Order {OrderId} authorization renewed (count {Count})", payment.OrderId, payment.ReauthorizationCount);
            return null;
        }
        catch (PayPalException ex) when (ex.Kind is PayPalFailureKind.Rejected)
        {
            _logger.LogWarning("Order {OrderId} reauthorization refused: {Name} {Issues} debugId={DebugId}",
                payment.OrderId, ex.Name, string.Join(",", ex.Issues), ex.DebugId);
            return $"PayPal refused the renewal ({ex.Name ?? "error"}{(ex.Issues.Count > 0 ? ": " + string.Join(", ", ex.Issues) : "")}; debug id {ex.DebugId})";
        }
    }

    private async Task<PayPalCapture> CaptureOnceAsync(OrderPayment payment, decimal total, string requestId, CancellationToken ct)
    {
        try
        {
            var capture = await _paypal.CaptureAsync(payment.AuthorizationId!, total, payment.Currency, requestId, ct);
            if (capture.Fee is null || capture.Net is null)
            {
                var full = await _paypal.GetCaptureAsync(capture.Id, ct);
                capture = capture with { Fee = full.Fee ?? capture.Fee, Net = full.Net ?? capture.Net, Amount = full.Amount ?? capture.Amount };
            }
            return capture;
        }
        catch (PayPalException ex) when (ex.Kind == PayPalFailureKind.Unknown)
        {
            var snap = await _paypal.GetOrderAsync(payment.PayPalOrderId!, ct);
            var found = snap.Captures.FirstOrDefault(c => (c.Status is "COMPLETED" or "PENDING") && c.Amount == total);
            if (found is null) throw;
            return found.Fee is null ? await _paypal.GetCaptureAsync(found.Id, ct) : found;
        }
    }

    private async Task<OrderWithPayment> RecordCaptureAsync(Order order, OrderPayment payment, PayPalCapture capture, CancellationToken ct)
    {
        payment.CaptureId = capture.Id;
        payment.CaptureStatus = capture.Status;
        payment.CapturedAmount = capture.Amount ?? payment.Amount;
        payment.PayPalFee = capture.Fee;
        payment.NetAmount = capture.Net;
        payment.CapturedAt = _clock.GetUtcNow();
        payment.AuthorizationStatus = "CAPTURED";
        payment.UpdatedAt = _clock.GetUtcNow();
        order.SetStatus(OrderStatus.Fulfilled);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} fulfilled: capture={CaptureId} status={Status}", order.Id, capture.Id, capture.Status);
        return new OrderWithPayment(order, payment);
    }

    // ================================================================ Cancel

    public async Task<OrderWithPayment> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, payment) = await LoadAsync(orderId, null, ct);

        switch (order.Status)
        {
            case OrderStatus.Cancelled:
                return new OrderWithPayment(order, payment);
            case OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded:
                throw new PaymentException(409, "order_already_fulfilled", "The order was already fulfilled; the money has moved. Use a refund instead.");
            case OrderStatus.AwaitingPayment:
                order.SetStatus(OrderStatus.Cancelled);
                await _db.SaveChangesAsync(ct);
                return new OrderWithPayment(order, payment);
        }

        try
        {
            var current = await _paypal.GetAuthorizationAsync(payment!.AuthorizationId!, ct);
            if (current.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
                throw new PaymentException(409, "order_already_captured", "PayPal reports the payment was already captured; use a refund instead.");
            if (current.Status != "VOIDED")
                await _paypal.VoidAsync(payment.AuthorizationId!, $"eshop-void-{payment.RequestKey}");
        }
        catch (PayPalException ex)
        {
            throw Map(ex, "release the hold");
        }

        payment.AuthorizationStatus = "VOIDED";
        payment.VoidedAt = _clock.GetUtcNow();
        payment.UpdatedAt = _clock.GetUtcNow();
        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} cancelled, authorization {AuthorizationId} voided", orderId, payment.AuthorizationId);
        return new OrderWithPayment(order, payment);
    }

    // ================================================================ Refund

    public async Task<(PaymentRefund Refund, OrderWithPayment State)> RefundAsync(string buyerId, int orderId, string key, decimal? amount, CancellationToken ct)
    {
        key = (key ?? "").Trim();
        if (key.Length is < 1 or > 64 || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':'))
            throw new PaymentException(400, "invalid_idempotency_key", "idempotencyKey is required: 1-64 characters from [A-Za-z0-9-_.:].");
        if (amount is <= 0)
            throw new PaymentException(400, "invalid_amount", "The refund amount must be greater than zero.");
        if (amount is { } a0 && PayPalMoney.Round(a0, Currency) != a0)
            throw new PaymentException(400, "invalid_amount", $"The refund amount has more decimals than {Currency} allows.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var (order, payment) = await LoadAsync(orderId, buyerId, ct);
        if (payment?.CaptureId is null || order.Status is not (OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded))
            throw new PaymentException(409, "order_not_refundable", "Only a fulfilled (captured) order can be refunded; cancel an unfulfilled one instead.");

        var row = payment.Refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        if (row is not null && amount is { } asked && asked != row.Amount)
            throw new PaymentException(409, "idempotency_key_reused", "This idempotency key was already used for a refund of a different amount.");

        if (row is null)
        {
            var refunded = payment.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
            var remaining = (payment.CapturedAmount ?? 0m) - refunded;
            if (remaining <= 0)
                throw new PaymentException(409, "nothing_to_refund", "The captured payment has already been refunded in full.");
            var want = amount ?? remaining;
            if (want > remaining)
                throw new PaymentException(422, "refund_exceeds_captured",
                    $"At most {remaining.ToString("F" + PayPalMoney.Exponent(Currency), CultureInfo.InvariantCulture)} {Currency} can still be refunded.");
            row = new PaymentRefund { OrderPaymentId = payment.Id, IdempotencyKey = key, Amount = want, Status = "REQUESTED" };
            payment.Refunds.Add(row);
            await _db.SaveChangesAsync(ct); // reserves the amount before PayPal is asked
        }

        if (row.PayPalRefundId is not null)
            return (row, new OrderWithPayment(order, payment)); // a repeat under the same key

        var requestId = "eshop-ref-" + Hash($"{payment.RequestKey}:{key}");
        try
        {
            PayPalRefundInfo info;
            try
            {
                info = await _paypal.RefundAsync(payment.CaptureId!, row.Amount, payment.Currency, requestId, requestId);
            }
            catch (PayPalException ex) when (ex.Kind == PayPalFailureKind.Unknown)
            {
                var snap = await _paypal.GetOrderAsync(payment.PayPalOrderId!, ct);
                var found = snap.Refunds.FirstOrDefault(r => r.CustomId == requestId && r.Amount == row.Amount);
                if (found is null) throw;
                info = found;
            }

            row.PayPalRefundId = info.Id;
            row.Status = info.Status;
            if (info.Status is "FAILED" or "CANCELLED")
            {
                await _db.SaveChangesAsync(ct);
                throw new PaymentException(422, "refund_failed", $"PayPal could not complete the refund (status {info.Status}).");
            }
        }
        catch (PayPalException ex)
        {
            if (ex.Kind != PayPalFailureKind.Unknown)
            {
                row.Status = "FAILED";
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            throw Map(ex, "refund the payment");
        }

        var totalRefunded = payment.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
        order.SetStatus(totalRefunded >= (payment.CapturedAmount ?? 0m) ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        payment.UpdatedAt = _clock.GetUtcNow();
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} refund {RefundId} amount {Amount}", orderId, row.PayPalRefundId, row.Amount);
        return (row, new OrderWithPayment(order, payment));
    }

    // =========================================================== Saved cards

    public async Task<SavedPaymentMethod> SaveCardAsync(string buyerId, CardDetails card, CancellationToken ct)
    {
        ValidateCard(card);
        VaultedCard vaulted;
        try
        {
            vaulted = await _paypal.CreateVaultTokenAsync(card, "eshop" + Hash(buyerId)[..24]);
        }
        catch (PayPalException ex)
        {
            throw Map(ex, "save the card");
        }
        if (vaulted.VerificationFailed)
        {
            // Do not keep a card PayPal could not verify.
            try { await _paypal.DeleteVaultTokenAsync(vaulted.TokenId); } catch (PayPalException) { }
            throw new PaymentException(422, "card_verification_failed", "PayPal could not verify this card.");
        }

        var method = new SavedPaymentMethod
        {
            BuyerId = buyerId,
            VaultTokenId = vaulted.TokenId,
            Brand = vaulted.Brand,
            LastDigits = vaulted.LastDigits ?? card.Number[^4..],
            Expiry = vaulted.Expiry ?? $"{card.ExpiryYear:D4}-{card.ExpiryMonth:D2}",
            NameOnCard = card.NameOnCard
        };
        _db.SavedPaymentMethods.Add(method);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Saved card {PaymentMethodId} (brand {Brand})", method.PublicId, method.Brand);
        return method;
    }

    public Task<List<SavedPaymentMethod>> ListCardsAsync(string buyerId, CancellationToken ct) =>
        _db.SavedPaymentMethods.Where(s => s.BuyerId == buyerId).OrderBy(s => s.Id).ToListAsync(ct);

    public async Task DeleteCardAsync(string buyerId, string publicId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"pm:{publicId}", ct);
        var method = await _db.SavedPaymentMethods.FirstOrDefaultAsync(s => s.PublicId == publicId && s.BuyerId == buyerId, ct)
                     ?? throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
        try
        {
            await _paypal.DeleteVaultTokenAsync(method.VaultTokenId);
        }
        catch (PayPalException ex) when (ex.Kind == PayPalFailureKind.Rejected && ex.HttpStatus == 404)
        {
            // already gone at PayPal
        }
        catch (PayPalException ex)
        {
            throw Map(ex, "delete the card");
        }
        _db.SavedPaymentMethods.Remove(method);
        await _db.SaveChangesAsync(ct);
    }

    // ========================================================= Reconciliation

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from) throw new PaymentException(400, "invalid_range", "'to' must be after 'from'.");
        from = from.ToUniversalTime();
        to = to.ToUniversalTime();

        var windows = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        for (var s = from; s < to; s = s.AddDays(WindowDays))
            windows.Add((s, s.AddDays(WindowDays) < to ? s.AddDays(WindowDays) : to));
        var windowsTotal = windows.Count;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.OperationBudgetSeconds));

        var rows = new List<TransactionRow>();
        var covered = 0;
        DateTimeOffset? coveredUntil = null;
        var complete = true;
        var pagesRead = 0;
        try
        {
            foreach (var w in windows.Take(MaxReconciliationWindows))
            {
                var page = 1;
                var exhausted = false;
                while (!exhausted)
                {
                    if (++pagesRead > MaxReconciliationPages) { complete = false; break; }
                    var result = await _paypal.SearchTransactionsAsync(w.Start, w.End, page, 500, cts.Token);
                    rows.AddRange(result.Rows);
                    if (page >= result.TotalPages || result.Rows.Count == 0) exhausted = true;
                    page++;
                }
                if (!exhausted) break;
                covered++;
                coveredUntil = w.End;
            }
            if (covered < windowsTotal) complete = false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            complete = false; // the time budget ran out: report what was covered
        }
        catch (PayPalException ex)
        {
            throw Map(ex, "search PayPal transactions");
        }

        // eShop's side: every PayPal id this application has stored.
        var payments = await _db.OrderPayments.Include(p => p.Refunds).ToListAsync(ct);
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        void Add(string? id, int orderId) { if (!string.IsNullOrEmpty(id)) index[id] = orderId; }
        foreach (var p in payments)
        {
            Add(p.PayPalOrderId, p.OrderId);
            Add(p.AuthorizationId, p.OrderId);
            Add(p.CaptureId, p.OrderId);
            foreach (var r in p.Refunds) Add(r.PayPalRefundId, p.OrderId);
        }

        var report = new List<ReconciliationRow>();
        foreach (var t in rows)
        {
            int? orderId = null;
            foreach (var cand in new[] { t.TransactionId, t.ReferenceId })
                if (cand is not null && index.TryGetValue(cand, out var hit)) { orderId = hit; break; }
            if (orderId is null && int.TryParse(t.CustomField, out var custom) && payments.Any(p => p.OrderId == custom))
                orderId = custom;
            report.Add(new ReconciliationRow(t, orderId));
        }

        var seenIds = new HashSet<string>(rows.SelectMany(r => new[] { r.TransactionId, r.ReferenceId }).Where(i => i is not null)!);
        var missing = new List<MissingAtPayPal>();
        foreach (var p in payments)
        {
            // Only payments eShop made inside the covered range can be expected at PayPal.
            var at = p.CapturedAt ?? p.AuthorizedAt ?? p.CreatedAt;
            if (at < from || at >= (coveredUntil ?? from)) continue;
            foreach (var (id, kind) in new[] { (p.CaptureId, "capture"), (p.AuthorizationId, "authorization") })
                if (!string.IsNullOrEmpty(id) && !seenIds.Contains(id)) { missing.Add(new MissingAtPayPal(p.OrderId, id, kind)); break; }
        }

        return new ReconciliationReport(from, to, complete, covered, windowsTotal, coveredUntil, report,
            report.Where(r => r.OrderId is null).ToList(), missing);
    }

    // ================================================================ helpers

    private static void ValidateCard(CardDetails c)
    {
        var digits = c.Number ?? "";
        var year = DateTime.UtcNow.Year;
        if (digits.Length is < 12 or > 19 || !digits.All(char.IsAsciiDigit))
            throw new PaymentException(400, "invalid_card", "The card number must be 12-19 digits.");
        if (c.ExpiryMonth is < 1 or > 12 || c.ExpiryYear < year || c.ExpiryYear > year + 30)
            throw new PaymentException(400, "invalid_card", "The card expiry is not valid.");
        if (c.SecurityCode is null || c.SecurityCode.Length is < 3 or > 4 || !c.SecurityCode.All(char.IsAsciiDigit))
            throw new PaymentException(400, "invalid_card", "The security code must be 3-4 digits.");
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static PaymentException Map(PayPalException ex, string doing)
    {
        var detail = ex.Issues.Count > 0 ? $" ({string.Join(", ", ex.Issues)})" : "";
        return ex.Kind switch
        {
            PayPalFailureKind.Rejected when ex.HttpStatus == 409 =>
                new PaymentException(409, "paypal_conflict", $"PayPal could not {doing} in the order's current state{detail}.", ex.DebugId, ex),
            PayPalFailureKind.Rejected =>
                new PaymentException(422, "paypal_rejected", $"PayPal refused to {doing}{detail}.", ex.DebugId, ex),
            PayPalFailureKind.Unknown =>
                new PaymentException(504, "outcome_unknown", $"No usable answer from PayPal while trying to {doing}; the outcome is unknown. Repeat the same request to settle it.", ex.DebugId, ex),
            PayPalFailureKind.Credentials =>
                new PaymentException(502, "paypal_unavailable", "The payment provider is unavailable (configuration).", ex.DebugId, ex),
            _ => new PaymentException(502, "paypal_unavailable", $"The payment provider failed while trying to {doing}.", ex.DebugId, ex)
        };
    }
}
