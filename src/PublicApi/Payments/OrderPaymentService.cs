using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record RefundView(string? RefundId, string Status, decimal Amount, DateTimeOffset CreatedAt);

public sealed record PaymentView(
    string Status,
    decimal Amount,
    string Currency,
    string? PaymentMethodBrand,
    string? PaymentMethodLast4,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    decimal RefundedAmount,
    IReadOnlyList<RefundView> Refunds,
    string? LastError);

public sealed record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public sealed record OrderView(int OrderId, DateTimeOffset OrderDate, decimal Total, IReadOnlyList<OrderItemView> Items, PaymentView Payment);

/// <summary>Pay / fulfil / cancel / refund. Every PayPal write follows: claim in our store -> SDK call -> record the result.</summary>
public sealed class OrderPaymentService
{
    // PayPal documents a 3 day honor period for an authorization; past it we try to renew before capturing.
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly PaymentMethodService _methods;
    private readonly PayPalOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, IPayPalGateway paypal, PaymentMethodService methods, PayPalOptions options, ILogger<OrderPaymentService> logger, TimeProvider? clock = null)
    {
        _db = db;
        _paypal = paypal;
        _methods = methods;
        _options = options;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
    }

    // ------------------------------------------------------------------------------------------ reads

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string? userName, CancellationToken ct)
    {
        var user = OwnerHelper.RequireUser(userName);
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == user).OrderBy(o => o.Id).ToListAsync(ct);
        var result = new List<OrderView>();
        foreach (var o in orders)
        {
            result.Add(await BuildViewAsync(o, ct));
        }

        return result;
    }

    public async Task<OrderView> GetViewAsync(int orderId, CancellationToken ct)
    {
        var order = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).FirstAsync(o => o.Id == orderId, ct);
        return await BuildViewAsync(order, ct);
    }

    private async Task<OrderView> BuildViewAsync(Order o, CancellationToken ct)
    {
        var p = await _db.OrderPayments.AsNoTracking().FirstOrDefaultAsync(x => x.OrderId == o.Id, ct)
                ?? new OrderPayment { OrderId = o.Id, BuyerId = o.BuyerId, Amount = o.Total(), Currency = _options.Currency };
        var refunds = await _db.RefundRecords.AsNoTracking().Where(r => r.OrderId == o.Id).OrderBy(r => r.Slot).ToListAsync(ct);
        var payment = new PaymentView(
            p.Status, p.Amount, p.Currency, p.CardBrand, p.CardLast4,
            p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
            p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
            refunds.Where(r => r.Status is not RefundRecord.Initiated).Sum(r => r.Amount),
            refunds.Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.CreatedAt)).ToList(),
            p.LastError);
        return new OrderView(o.Id, o.OrderDate,
            o.Total(),
            o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            payment);
    }

    // ------------------------------------------------------------------------------------------ pay

    public async Task<OrderView> PayAsync(string? userName, int orderId, string? paymentMethodId, CardInput? card, CancellationToken ct)
    {
        var user = OwnerHelper.RequireUser(userName);
        var (order, pay) = await LoadAsync(orderId, user, ct);

        if (pay.Status is PaymentStatus.Cancelled)
        {
            throw PaymentException.Conflict("This order was cancelled.");
        }

        if (pay.Status is PaymentStatus.Authorized or PaymentStatus.Capturing or PaymentStatus.Captured or PaymentStatus.PartiallyRefunded
            or PaymentStatus.Refunded or PaymentStatus.Voiding)
        {
            return await GetViewAsync(orderId, ct); // double-click: already authorized, never twice
        }

        if (pay.Status is PaymentStatus.Authorizing)
        {
            throw PaymentException.Conflict("A payment for this order is already in progress.");
        }

        var hasMethod = !string.IsNullOrWhiteSpace(paymentMethodId);
        if (hasMethod == (card is not null))
        {
            throw PaymentException.BadRequest("Provide either card details or a paymentMethodId, not both and not neither.");
        }

        string? vaultId = null;
        string? brand = null, last4 = null;
        if (hasMethod)
        {
            var method = await _methods.FindOwnedAsync(user, paymentMethodId!, ct) ?? throw PaymentException.NotFound("Saved card not found.");
            vaultId = method.VaultId;
            brand = method.Brand;
            last4 = method.Last4;
        }
        else
        {
            CardValidator.Validate(card);
        }

        var total = order.Total();
        try
        {
            PayPalMoney.Format(total, _options.Currency);
        }
        catch (ArgumentException)
        {
            throw PaymentException.BadRequest("The order total cannot be charged in the configured currency.");
        }

        var resume = pay.Status == PaymentStatus.Unknown; // claim already exists, same attempt number
        if (!resume)
        {
            if (!await TryClaimAsync(orderId, PaymentClaim.Authorize, ct))
            {
                var current = await GetViewAsync(orderId, ct);
                if (current.Payment.Status is PaymentStatus.Authorized or PaymentStatus.Captured)
                {
                    return current;
                }

                throw PaymentException.Conflict("A payment for this order is already in progress.");
            }

            pay.AuthorizeAttempts++;
            pay.PayPalOrderId = null;
        }

        pay.Status = PaymentStatus.Authorizing;
        pay.Amount = total;
        pay.Currency = _options.Currency;
        pay.PaymentMethodId = hasMethod ? paymentMethodId : null;
        pay.LastError = null;
        Touch(pay);
        await _db.SaveChangesAsync(ct);

        AuthorizationInfo? auth = null;
        try
        {
            // An unknown earlier outcome: ask PayPal first, the authorization may have landed.
            if (resume && pay.PayPalOrderId is not null)
            {
                auth = await _paypal.FindAuthorizationAsync(pay.PayPalOrderId, ct);
            }

            if (auth?.AuthorizationId is null)
            {
                var attempt = pay.AuthorizeAttempts;
                if (pay.PayPalOrderId is null)
                {
                    pay.PayPalOrderId = await WithReplayAsync(() => _paypal.CreateOrderAsync(total, _options.Currency, $"eshop-order-{orderId}-{pay.Nonce}", $"eshop-{orderId}-{pay.Nonce}-create-{attempt}", ct));
                    await _db.SaveChangesAsync(ct);
                }

                auth = await AuthorizeWithSettleAsync(pay.PayPalOrderId, card, vaultId, $"eshop-{orderId}-{pay.Nonce}-auth-{attempt}", ct);
            }
        }
        catch (PayPalConnectionException ex)
        {
            // unknown outcome: keep the claim and the Unknown state; the next pay call settles it first
            pay.Status = PaymentStatus.Unknown;
            pay.LastError = "PayPal did not answer; the outcome is unknown.";
            Touch(pay);
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogError("Authorization outcome unknown for order {OrderId}", orderId);
            throw new PaymentException(502, "outcome_unknown", "PayPal did not answer, so it is not known whether the card was held. Repeat the pay request to settle it; you will not be charged twice.", null, ex);
        }
        catch (PayPalException ex)
        {
            await FailAuthorizationAsync(pay, ex.Message);
            throw PaymentException.FromPayPal(ex, "The payment was not authorized.");
        }

        if (auth.PayerActionRequired)
        {
            await FailAuthorizationAsync(pay, "PayPal requires payer action (browser approval).");
            throw PaymentException.PayerActionRequired();
        }

        if (auth.AuthorizationId is null || auth.Status != "CREATED")
        {
            // A captured authorization means money moved when only a hold was asked for: keep the claim so nothing else touches this order.
            var moved = auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED";
            if (moved)
            {
                _logger.LogError("Order {OrderId}: PayPal reports authorization {AuthorizationId} as {Status} at authorize time", orderId, auth.AuthorizationId, auth.Status);
            }

            await FailAuthorizationAsync(pay, $"Authorization not granted (status {auth.Status ?? "none"}).", keepClaim: moved);
            throw new PaymentException(422, "authorization_not_granted", $"PayPal did not grant the authorization (status {auth.Status ?? "none"}).");
        }

        if (auth.Amount != total || !string.Equals(auth.Currency, _options.Currency, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("Authorization amount mismatch for order {OrderId}: expected {Expected}", orderId, total);
            try
            {
                await _paypal.VoidAsync(auth.AuthorizationId, $"eshop-{orderId}-{pay.Nonce}-void-mismatch-{pay.AuthorizeAttempts}", ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not void mismatched authorization for order {OrderId}", orderId);
            }

            await FailAuthorizationAsync(pay, "PayPal held a different amount than the order total.");
            throw new PaymentException(502, "amount_mismatch", "PayPal held a different amount than the order total; the hold was released.");
        }

        pay.Status = PaymentStatus.Authorized;
        pay.AuthorizationId = auth.AuthorizationId;
        pay.AuthorizationStatus = auth.Status;
        pay.AuthorizedAt = _clock.GetUtcNow();
        pay.AuthorizationExpiresAt = auth.ExpiresAt;
        pay.CardBrand = auth.CardBrand ?? brand ?? pay.CardBrand;
        pay.CardLast4 = auth.CardLast4 ?? last4 ?? pay.CardLast4;
        pay.LastError = null;
        Touch(pay);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Order {OrderId} authorized: authorization {AuthorizationId}", orderId, pay.AuthorizationId);
        return await GetViewAsync(orderId, ct);
    }

    private async Task<AuthorizationInfo> AuthorizeWithSettleAsync(string payPalOrderId, CardInput? card, string? vaultId, string requestId, CancellationToken ct)
    {
        try
        {
            return await _paypal.AuthorizeOrderAsync(payPalOrderId, card, vaultId, requestId, ct);
        }
        catch (PayPalConnectionException)
        {
            // the authorize may have landed: re-read the PayPal order before giving up
            var found = await _paypal.FindAuthorizationAsync(payPalOrderId, ct);
            if (found is not null)
            {
                return found;
            }

            return await _paypal.AuthorizeOrderAsync(payPalOrderId, card, vaultId, requestId, ct); // same request id: replay, never a second hold
        }
    }

    private async Task FailAuthorizationAsync(OrderPayment pay, string error, bool keepClaim = false)
    {
        pay.Status = PaymentStatus.AwaitingPayment;
        pay.LastError = Truncate(error, 900);
        Touch(pay);
        await _db.SaveChangesAsync(CancellationToken.None);
        if (!keepClaim)
        {
            await ReleaseClaimAsync(pay.OrderId, PaymentClaim.Authorize);
        }
    }

    // ------------------------------------------------------------------------------------------ fulfil

    public async Task<OrderView> FulfilAsync(int orderId, CancellationToken ct)
    {
        var (order, pay) = await LoadAsync(orderId, null, ct);
        if (pay.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded)
        {
            return await GetViewAsync(orderId, ct);
        }

        var resume = pay.Status == PaymentStatus.Capturing;
        if (pay.Status != PaymentStatus.Authorized && !resume)
        {
            throw PaymentException.Conflict($"The order cannot be fulfilled in payment state '{pay.Status}'.");
        }

        if (pay.AuthorizationId is null)
        {
            throw PaymentException.Conflict("The order has no authorization to capture.");
        }

        if (!resume)
        {
            if (!await TryClaimAsync(orderId, PaymentClaim.Settle, ct))
            {
                throw PaymentException.Conflict("This order is already being fulfilled or cancelled.");
            }

            pay.SettleAttempts++;
        }

        pay.Status = PaymentStatus.Capturing;
        Touch(pay);
        await _db.SaveChangesAsync(ct);

        try
        {
            await RenewIfStaleAsync(pay, ct);
            var attempt = pay.SettleAttempts;
            var capture = await WithReplayAsync(() => _paypal.CaptureAsync(pay.AuthorizationId!, pay.Amount, pay.Currency, $"eshop-{orderId}-{pay.Nonce}-capture-{attempt}", ct));

            if (capture.CaptureId is null)
            {
                throw new PaymentException(502, "capture_unreadable", "PayPal accepted the capture but returned no capture id.");
            }

            var fee = capture.Fee;
            var net = capture.Net;
            if (fee is null || net is null)
            {
                try
                {
                    var again = await _paypal.GetCaptureAsync(capture.CaptureId, ct);
                    fee ??= again.Fee;
                    net ??= again.Net;
                }
                catch (Exception ex) when (ex is PayPalException or PayPalConnectionException)
                {
                    _logger.LogWarning("Could not re-read capture {CaptureId} for fee/net", capture.CaptureId);
                }
            }

            pay.CaptureId = capture.CaptureId;
            pay.CaptureStatus = capture.Status;
            pay.CapturedAmount = capture.Amount ?? pay.Amount;
            pay.PayPalFee = fee;
            pay.NetAmount = net;
            pay.CapturedAt = _clock.GetUtcNow();
            pay.Status = PaymentStatus.Captured;
            pay.LastError = null;
            Touch(pay);
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} captured: capture {CaptureId} status {Status}", orderId, capture.CaptureId, capture.Status);
        }
        catch (PayPalConnectionException ex)
        {
            // Outcome unknown. Stay in Capturing with the claim held: repeating fulfil replays the same request id.
            pay.LastError = "PayPal did not answer; capture outcome unknown.";
            Touch(pay);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new PaymentException(502, "outcome_unknown", "PayPal did not answer, so it is not known whether the money was taken. Repeat the fulfil request to settle it; the customer will not be charged twice.", null, ex);
        }
        catch (PayPalException ex)
        {
            await RevertSettleAsync(pay, PaymentStatus.Authorized, ex.Message);
            throw PaymentException.FromPayPal(ex, "The payment could not be captured.");
        }
        catch (PaymentException ex)
        {
            if (ex.Code != "outcome_unknown")
            {
                await RevertSettleAsync(pay, PaymentStatus.Authorized, ex.Message);
            }

            throw;
        }

        return await GetViewAsync(orderId, ct);
    }

    /// <summary>Renews a stale authorization; one that cannot be renewed fails with an operator-actionable message.</summary>
    private async Task RenewIfStaleAsync(OrderPayment pay, CancellationToken ct)
    {
        var info = await _paypal.GetAuthorizationAsync(pay.AuthorizationId!, ct);
        if (info.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
        {
            return; // resumed after an unknown capture outcome; the replayed capture returns the original
        }

        var now = _clock.GetUtcNow();
        var expiry = info.ExpiresAt ?? pay.AuthorizationExpiresAt;
        var expired = expiry is not null && expiry <= now;
        var past = (pay.AuthorizedAt ?? now) + HonorPeriod <= now;
        var unusable = info.Status is "VOIDED" or "DENIED";
        if (!expired && !past && !unusable)
        {
            pay.AuthorizationExpiresAt = expiry;
            return;
        }

        try
        {
            var renewed = await _paypal.ReauthorizeAsync(pay.AuthorizationId!, pay.Amount, pay.Currency,
                $"eshop-{pay.OrderId}-{pay.Nonce}-reauth-{pay.ReauthorizationCount + 1}", ct);
            if (renewed.AuthorizationId is not null)
            {
                pay.AuthorizationId = renewed.AuthorizationId;
            }

            pay.AuthorizationStatus = renewed.Status;
            pay.AuthorizationExpiresAt = renewed.ExpiresAt ?? expiry;
            pay.AuthorizedAt = now;
            pay.ReauthorizationCount++;
            Touch(pay);
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} authorization renewed", pay.OrderId);
        }
        catch (PayPalException ex) when (expired || unusable)
        {
            throw new PaymentException(409, "authorization_expired",
                "The authorization has expired and PayPal could not renew it" + (ex.DebugId is null ? "" : $" (PayPal debug id {ex.DebugId})") +
                $": {ex.Message} The held funds are no longer guaranteed. Cancel this order and ask the shopper to place a new one and pay again.", ex.DebugId, ex);
        }
        catch (PayPalException ex)
        {
            // honor period elapsed but the authorization has not expired: try to capture with what we have
            _logger.LogWarning("Renewal declined for order {OrderId} ({Name}); capturing the existing authorization", pay.OrderId, ex.PayPalName);
        }
    }

    // ------------------------------------------------------------------------------------------ cancel

    public async Task<OrderView> CancelAsync(int orderId, CancellationToken ct)
    {
        var (_, pay) = await LoadAsync(orderId, null, ct);
        if (pay.Status == PaymentStatus.Cancelled)
        {
            return await GetViewAsync(orderId, ct);
        }

        if (pay.Status == PaymentStatus.AwaitingPayment)
        {
            if (!await TryClaimAsync(orderId, PaymentClaim.Authorize, ct))
            {
                throw PaymentException.Conflict("A payment for this order is in progress.");
            }

            pay.Status = PaymentStatus.Cancelled;
            Touch(pay);
            await _db.SaveChangesAsync(ct);
            return await GetViewAsync(orderId, ct);
        }

        var resume = pay.Status == PaymentStatus.Voiding;
        if (pay.Status != PaymentStatus.Authorized && !resume)
        {
            throw PaymentException.Conflict(pay.Status is PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded
                ? "The order is already fulfilled; use a refund instead."
                : $"The order cannot be cancelled in payment state '{pay.Status}'.");
        }

        if (!resume)
        {
            if (!await TryClaimAsync(orderId, PaymentClaim.Settle, ct))
            {
                throw PaymentException.Conflict("This order is already being fulfilled or cancelled.");
            }

            pay.SettleAttempts++;
        }

        pay.Status = PaymentStatus.Voiding;
        Touch(pay);
        await _db.SaveChangesAsync(ct);

        try
        {
            var attempt = pay.SettleAttempts;
            var voided = await WithReplayAsync(() => _paypal.VoidAsync(pay.AuthorizationId!, $"eshop-{orderId}-{pay.Nonce}-void-{attempt}", ct));
            pay.AuthorizationStatus = voided.Status ?? "VOIDED";
            pay.Status = PaymentStatus.Cancelled;
            pay.LastError = null;
            Touch(pay);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (PayPalConnectionException ex)
        {
            throw new PaymentException(502, "outcome_unknown", "PayPal did not answer, so it is not known whether the hold was released. Repeat the cancel request to settle it.", null, ex);
        }
        catch (PayPalException ex)
        {
            await RevertSettleAsync(pay, PaymentStatus.Authorized, ex.Message);
            throw PaymentException.FromPayPal(ex, "The hold could not be released.");
        }

        return await GetViewAsync(orderId, ct);
    }

    // ------------------------------------------------------------------------------------------ refunds

    public async Task<(OrderView View, string? RefundId)> RefundAsync(string? userName, int orderId, decimal? amount, string? idempotencyKey, CancellationToken ct)
    {
        var user = OwnerHelper.RequireUser(userName);
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
        {
            throw PaymentException.BadRequest("An idempotency key (1-128 characters) is required.");
        }

        var (_, pay0) = await LoadAsync(orderId, user, ct);
        if (pay0.CaptureId is null || pay0.Status is not (PaymentStatus.Captured or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded))
        {
            throw PaymentException.Conflict("Only a fulfilled (captured) order can be refunded.");
        }

        var hash = PaymentMethodService.Hash(idempotencyKey.Trim());
        _db.ChangeTracker.Clear();

        for (var attempt = 0; attempt < 6; attempt++)
        {
            var existing = await _db.RefundRecords.FirstOrDefaultAsync(r => r.OrderId == orderId && r.KeyHash == hash, ct);
            if (existing is not null)
            {
                if (amount is not null && amount != existing.Amount)
                {
                    throw PaymentException.Conflict("This idempotency key was already used for a different refund amount.");
                }

                return await FinishRefundAsync(orderId, existing, ct);
            }

            var pay = await _db.OrderPayments.FirstAsync(p => p.OrderId == orderId, ct);
            var captured = pay.CapturedAmount ?? pay.Amount;
            var records = await _db.RefundRecords.AsNoTracking().Where(r => r.OrderId == orderId).ToListAsync(ct);
            var remaining = captured - records.Sum(r => r.Amount);
            var value = amount ?? remaining;
            if (value <= 0)
            {
                throw PaymentException.BadRequest(amount is null ? "Nothing is left to refund." : "Refund amount must be greater than zero.");
            }

            if (value > remaining)
            {
                throw PaymentException.BadRequest($"Refund amount exceeds what can still be refunded ({remaining.ToString(System.Globalization.CultureInfo.InvariantCulture)}).");
            }

            try
            {
                PayPalMoney.Format(value, pay.Currency);
            }
            catch (ArgumentException)
            {
                throw PaymentException.BadRequest("Refund amount has too many decimals for the currency.");
            }

            var slot = records.Count + 1;
            var record = new RefundRecord { OrderId = orderId, KeyHash = hash, Slot = slot, Amount = value, Currency = pay.Currency };
            _db.RefundSlots.Add(new RefundSlot { OrderId = orderId, Slot = slot });
            _db.RefundRecords.Add(record);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (StoreClaims.IsDuplicate(ex))
            {
                _db.ChangeTracker.Clear(); // lost the key or slot race: re-evaluate from the stored state
                continue;
            }

            return await FinishRefundAsync(orderId, record, ct);
        }

        throw PaymentException.Conflict("Too many concurrent refunds on this order; try again.");
    }

    private async Task<(OrderView, string?)> FinishRefundAsync(int orderId, RefundRecord record, CancellationToken ct)
    {
        if (record.PayPalRefundId is null || record.Status == RefundRecord.Initiated)
        {
            var pay = await _db.OrderPayments.FirstAsync(p => p.OrderId == orderId, ct);
            try
            {
                // Same request id on every replay: PayPal returns the original refund instead of creating another.
                var info = await WithReplayAsync(() => _paypal.RefundAsync(pay.CaptureId!, record.Amount, record.Currency,
                    $"eshop-{orderId}-{pay.Nonce}-refund-{record.KeyHash[..32]}", $"eshop-order-{orderId}-{pay.Nonce}", ct));
                if (info.Status is "FAILED" or "CANCELLED")
                {
                    await DropRefundAsync(record);
                    throw new PaymentException(422, "refund_failed", $"PayPal reported the refund as {info.Status}.");
                }

                record.PayPalRefundId = info.RefundId;
                record.Status = info.Status ?? "COMPLETED";
            }
            catch (PayPalException ex)
            {
                await DropRefundAsync(record);
                throw PaymentException.FromPayPal(ex, "The refund was not made.");
            }
            catch (PayPalConnectionException ex)
            {
                throw new PaymentException(502, "outcome_unknown", "PayPal did not answer, so it is not known whether the refund was made. Repeat the request with the same idempotency key to settle it.", null, ex);
            }

            var total = await _db.RefundRecords.Where(r => r.OrderId == orderId).SumAsync(r => r.Amount, ct);
            pay.Status = total >= (pay.CapturedAmount ?? pay.Amount) ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
            Touch(pay);
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} refunded {Amount}: refund {RefundId}", orderId, record.Amount, record.PayPalRefundId);
        }

        _db.ChangeTracker.Clear();
        return (await GetViewAsync(orderId, ct), record.PayPalRefundId);
    }

    private async Task DropRefundAsync(RefundRecord record)
    {
        _db.RefundRecords.Remove(record);
        var slot = await _db.RefundSlots.FirstOrDefaultAsync(s => s.OrderId == record.OrderId && s.Slot == record.Slot);
        if (slot is not null)
        {
            _db.RefundSlots.Remove(slot);
        }

        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ------------------------------------------------------------------------------------------ helpers

    /// <summary>Loads the order and its payment (created lazily for orders made before payments existed). userName null = operator.</summary>
    private async Task<(Order Order, OrderPayment Payment)> LoadAsync(int orderId, string? userName, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null || (userName is not null && !string.Equals(order.BuyerId, userName, StringComparison.Ordinal)))
        {
            throw PaymentException.NotFound("Order not found.");
        }

        var pay = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (pay is null)
        {
            pay = new OrderPayment { OrderId = orderId, BuyerId = order.BuyerId, Amount = order.Total(), Currency = _options.Currency };
            _db.OrderPayments.Add(pay);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (StoreClaims.IsDuplicate(ex))
            {
                _db.Entry(pay).State = EntityState.Detached;
                pay = await _db.OrderPayments.FirstAsync(p => p.OrderId == orderId, ct);
            }
        }

        return (order, pay);
    }

    /// <summary>Inserts the claim row; false when the store refuses it because it already exists.</summary>
    private async Task<bool> TryClaimAsync(int orderId, string kind, CancellationToken ct)
    {
        var claim = new PaymentClaim { OrderId = orderId, Kind = kind };
        try
        {
            _db.PaymentClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (StoreClaims.IsDuplicate(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task ReleaseClaimAsync(int orderId, string kind)
    {
        var claim = await _db.PaymentClaims.FirstOrDefaultAsync(c => c.OrderId == orderId && c.Kind == kind);
        if (claim is not null)
        {
            _db.PaymentClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task RevertSettleAsync(OrderPayment pay, string status, string error)
    {
        pay.Status = status;
        pay.LastError = Truncate(error, 900);
        Touch(pay);
        await _db.SaveChangesAsync(CancellationToken.None);
        await ReleaseClaimAsync(pay.OrderId, PaymentClaim.Settle);
    }

    /// <summary>Runs a PayPal write; on a connection failure replays it once with the SAME request id (PayPal dedupes it).</summary>
    private static async Task<T> WithReplayAsync<T>(Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        catch (PayPalConnectionException)
        {
            return await write();
        }
    }

    private void Touch(OrderPayment pay) => pay.UpdatedAt = _clock.GetUtcNow();
    private static string Truncate(string v, int max) => v.Length <= max ? v : v[..max];
}
