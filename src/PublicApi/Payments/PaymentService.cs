using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using PayPalOrder = PayPalServerSdk.Models.Order;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentService
{
    private const string RepresentationPrefer = "return=representation";
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalCaller _paypal;
    private readonly PayPalSettings _settings;
    private readonly KeyedLock _locks;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalServerSdkClient client, PayPalCaller paypal, PayPalSettings settings, KeyedLock locks, ILogger<PaymentService> logger)
    {
        _db = db; _client = client; _paypal = paypal; _settings = settings; _locks = locks; _logger = logger;
    }

    // ---------------------------------------------------------------- helpers

    private Money Money(decimal v) => new() { CurrencyCode = _settings.Currency, Value = _settings.Money(v) };

    private static decimal? Parse(string? s) =>
        decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static FaultInfo? ErrFault(Error? e) => FaultInfo.From(e);

    public static object ToView(OrderPayment p) => new
    {
        orderId = p.OrderId,
        status = p.Status,
        amount = p.Amount,
        currency = p.Currency,
        failureReason = p.FailureReason,
        authorization = p.AuthorizationId == null ? null : new { id = p.AuthorizationId, status = p.AuthorizationStatus, expiresAt = p.AuthorizationExpiresAt, payPalOrderId = p.PayPalOrderId },
        capture = p.CaptureId == null ? null : new { id = p.CaptureId, status = p.CaptureStatus, capturedAmount = p.CapturedAmount, payPalFee = p.PayPalFee, netAmount = p.NetAmount, capturedAt = p.CapturedAt },
        refunds = p.Refunds.OrderBy(r => r.Id).Select(r => new { refundId = r.PayPalRefundId, amount = r.Amount, status = r.Status, createdAt = r.CreatedAt }),
        refundedTotal = p.Refunds.Where(r => IsCounted(r)).Sum(r => r.Amount)
    };

    private static bool IsCounted(PaymentRefund r) => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                                                       && !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase);

    private Task<OrderPayment?> LoadAsync(int orderId, string? buyerId, CancellationToken ct) =>
        _db.OrderPayments.Include(p => p.Refunds)
            .FirstOrDefaultAsync(p => p.OrderId == orderId && (buyerId == null || p.BuyerId == buyerId), ct);

    private async Task<OrderPayment> RequireAsync(int orderId, string? buyerId, CancellationToken ct) =>
        await LoadAsync(orderId, buyerId, ct) ?? throw new PaymentException(404, $"Order {orderId} was not found.");

    private static AuthorizationWithAdditionalData? FirstAuth(IReadOnlyList<PurchaseUnit>? units) =>
        units?.Select(u => u.Payments?.Authorizations?.FirstOrDefault()).FirstOrDefault(a => a != null);

    private static OrdersCapture? FirstCapture(IReadOnlyList<PurchaseUnit>? units) =>
        units?.SelectMany(u => u.Payments?.Captures ?? new List<OrdersCapture>()).FirstOrDefault();

    private async Task<PayPalOrder?> GetPayPalOrder(string id, CancellationToken ct) =>
        await _paypal.Run<PayPalOrder, GetOrderError>("GetOrder", e => e.TryGetError(out var x) ? ErrFault(x) : null,
            c => _client.Orders.GetOrder(new GetOrderRequest { Id = id }, cancellationToken: c));

    // ---------------------------------------------------------------- pay (authorize)

    public async Task<object> PayAsync(string buyerId, int orderId, CardDetails? card, string? paymentMethodId, CancellationToken ct)
    {
        if ((card == null) == string.IsNullOrWhiteSpace(paymentMethodId))
            throw new PaymentException(400, "Provide either card details or a paymentMethodId (exactly one).");
        card?.Validate();

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var pay = await RequireAsync(orderId, buyerId, ct);

        if (pay.Status != PaymentStatuses.AwaitingPayment)
        {
            if (pay.Status == PaymentStatuses.Cancelled) throw new PaymentException(409, "This order was cancelled and can no longer be paid.");
            return ToView(pay);   // a double click / repeat: already authorized (or beyond) - same success
        }

        string? vaultId = null;
        if (!string.IsNullOrWhiteSpace(paymentMethodId))
        {
            vaultId = await _db.SavedCards
                .Where(c => c.BuyerId == buyerId && c.VaultId == paymentMethodId && c.DeletedAt == null)
                .Select(c => c.VaultId).FirstOrDefaultAsync(ct)
                ?? throw new PaymentException(404, "Saved card not found.");
        }

        var order = await _db.Orders.Include(o => o.OrderItems).FirstAsync(o => o.Id == orderId, ct);
        var total = order.Total();
        if (total != pay.Amount) throw new PaymentException(409, "The order total changed; refusing to authorize a different amount.");

        // 1. PayPal order (hold, not capture). Request id is stable per (order, attempt) so a replay finds the same order.
        if (string.IsNullOrEmpty(pay.PayPalOrderId))
        {
            PayPalOrder created;
            try
            {
                created = await _paypal.Run<PayPalOrder, CreateOrderError>("CreateOrder", e => e.TryGetError(out var x) ? ErrFault(x) : null, c =>
                    _client.Orders.CreateOrder(new CreateOrderRequest
                    {
                        PayPalRequestId = $"co-{pay.Ref}-{pay.Attempt}",
                        Body = new OrderRequest
                        {
                            Intent = CheckoutPaymentIntent.Authorize,
                            PurchaseUnits = new[]
                            {
                                new PurchaseUnitRequest
                                {
                                    ReferenceId = $"order-{orderId}",
                                    InvoiceId = $"ESHOP-{pay.Ref}-{pay.Attempt}",
                                    CustomId = orderId.ToString(CultureInfo.InvariantCulture),
                                    Amount = new AmountWithBreakdown { CurrencyCode = _settings.Currency, Value = _settings.Money(total) }
                                }
                            }
                        }
                    }, cancellationToken: c));
            }
            catch (PayPalCallException ex) { throw Translate(ex, "start the payment"); }
            if (string.IsNullOrEmpty(created.Id)) throw new PaymentException(502, "PayPal returned no order id.");
            if (created.Status == OrderStatus.PayerActionRequired) throw PayerAction(orderId);
            pay.PayPalOrderId = created.Id;
            await _db.SaveChangesAsync(ct);
        }

        // 2. Authorize with the card (one-off) or the vaulted card.
        var cardRequest = vaultId != null
            ? new CardRequest { VaultId = vaultId }
            : new CardRequest
            {
                Name = card!.Name,
                Number = card.CleanNumber,
                Expiry = card.NormalizedExpiry(),
                SecurityCode = card.SecurityCode,
                BillingAddress = (card.BillingAddress ?? new BillingAddressInput()).ToSdk()
            };

        AuthorizationWithAdditionalData? auth = null;
        try
        {
            var resp = await _paypal.Run<OrderAuthorizeResponse, AuthorizeOrderError>("AuthorizeOrder", e => e.TryGetError(out var x) ? ErrFault(x) : null, c =>
                _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                {
                    Id = pay.PayPalOrderId!,
                    PayPalRequestId = $"au-{pay.Ref}-{pay.Attempt}",
                    Prefer = RepresentationPrefer,
                    Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest } }
                }, cancellationToken: c));
            if (resp.Status == OrderStatus.PayerActionRequired) throw PayerAction(orderId);
            auth = FirstAuth(resp.PurchaseUnits);
        }
        catch (PayPalCallException ex) when (ex.Answered && ex.StatusInt is >= 400 and < 500 && ex.StatusInt != 408 && ex.StatusInt != 429)
        {
            // PayPal definitively refused (declined card, invalid data...). Start a fresh attempt next time.
            pay.Attempt++;
            pay.PayPalOrderId = null;
            pay.FailureReason = ex.Fault?.Issues.FirstOrDefault() ?? ex.Fault?.Name ?? "DECLINED";
            await _db.SaveChangesAsync(ct);
            throw new PaymentException(ex.StatusInt == 422 ? 422 : 400,
                $"PayPal refused the payment ({pay.FailureReason}). Check the card details and try again. (debug_id {ex.Fault?.DebugId})", ex);
        }
        catch (PayPalCallException ex)
        {
            // Unknown outcome: ask PayPal what it holds for this order before reporting anything.
            _logger.LogWarning("Authorize outcome unknown for order {OrderId}; reconciling with PayPal", orderId);
            try
            {
                var existing = await GetPayPalOrder(pay.PayPalOrderId!, ct);
                if (existing?.Status == OrderStatus.PayerActionRequired) throw PayerAction(orderId);
                auth = FirstAuth(existing?.PurchaseUnits);
            }
            catch (PayPalCallException) { /* fall through */ }
            if (auth == null)
                throw new PaymentException(502, "The payment outcome could not be confirmed with PayPal. Please retry; you will not be charged twice.", ex);
        }

        if (auth == null || string.IsNullOrEmpty(auth.Id))
            throw new PaymentException(502, "PayPal did not return an authorization for this order.");

        if (auth.Status == AuthorizationStatus.Denied)
        {
            pay.Attempt++; pay.PayPalOrderId = null; pay.FailureReason = "AUTHORIZATION_DENIED";
            await _db.SaveChangesAsync(ct);
            throw new PaymentException(422, "PayPal denied the authorization.");
        }

        // The hold must equal the order total to the cent; otherwise release it.
        var held = Parse(auth.Amount?.Value);
        if (held != total || auth.Amount?.CurrencyCode != _settings.Currency)
        {
            _logger.LogError("Authorization {Auth} amount mismatch for order {OrderId}; voiding", auth.Id, orderId);
            try { await VoidAsync(auth.Id!, pay.Ref, "mm", ct); } catch (Exception e) { _logger.LogError(e, "Void after mismatch failed"); }
            pay.Attempt++; pay.PayPalOrderId = null; pay.FailureReason = "AMOUNT_MISMATCH";
            await _db.SaveChangesAsync(ct);
            throw new PaymentException(502, "PayPal held a different amount than the order total; the hold was released.");
        }

        pay.AuthorizationId = auth.Id;
        pay.AuthorizationStatus = auth.Status?.Value ?? "CREATED";
        pay.AuthorizationCreatedAt = ParseTime(auth.CreateTime) ?? DateTimeOffset.UtcNow;
        pay.AuthorizationExpiresAt = ParseTime(auth.ExpirationTime);
        pay.AuthorizedAt = DateTimeOffset.UtcNow;
        pay.Status = PaymentStatuses.Authorized;
        pay.FailureReason = null;
        await _db.SaveChangesAsync(ct);
        return ToView(pay);
    }

    private PaymentException PayerAction(int orderId) =>
        new(409, $"PayPal requires the shopper to approve this payment in a browser (payer action required) for order {orderId}; this API does not support that flow.");

    private PaymentException Translate(PayPalCallException ex, string what)
    {
        if (ex.Answered && ex.StatusInt is >= 400 and < 500 && ex.StatusInt is not (401 or 403 or 429))
            return new PaymentException(ex.StatusInt == 404 ? 404 : ex.StatusInt == 409 ? 409 : 422,
                $"PayPal rejected the request to {what}: {ex.Fault?.Issues.FirstOrDefault() ?? ex.Fault?.Name ?? "error"} (debug_id {ex.Fault?.DebugId}).", ex);
        return new PaymentException(502, $"PayPal is unavailable or could not {what} right now. Please retry.", ex);
    }

    // ---------------------------------------------------------------- void / cancel

    private async Task VoidAsync(string authId, string orderRef, string tag, CancellationToken ct)
    {
        try
        {
            await _paypal.Run<PaymentAuthorization, VoidPaymentError>("VoidPayment", e => e.TryGetError(out var x) ? ErrFault(x) : null, c =>
                _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authId, PayPalRequestId = $"vd-{orderRef}-{tag}" }, cancellationToken: c));
        }
        catch (PayPalCallException)
        {
            // Settle against PayPal's record: already voided counts as success for every caller.
            var cur = await _paypal.Run<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment", e => e.TryGetError(out var x) ? ErrFault(x) : null, c =>
                _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authId }, cancellationToken: c));
            if (cur.Status != AuthorizationStatus.Voided) throw;
        }
    }

    public async Task<object> CancelAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var pay = await RequireAsync(orderId, null, ct);
        if (pay.Status == PaymentStatuses.Cancelled) return ToView(pay);
        if (pay.Status == PaymentStatuses.AwaitingPayment)
        {
            pay.Status = PaymentStatuses.Cancelled;
            await _db.SaveChangesAsync(ct);
            return ToView(pay);
        }
        if (pay.Status != PaymentStatuses.Authorized)
            throw new PaymentException(409, $"Order {orderId} is {pay.Status}; only an unfulfilled order can be cancelled. Use a refund instead.");

        try { await VoidAsync(pay.AuthorizationId!, pay.Ref, "c", ct); }
        catch (PayPalCallException ex) { throw Translate(ex, "release the held funds"); }
        pay.Status = PaymentStatuses.Cancelled;
        pay.AuthorizationStatus = AuthorizationStatus.Voided.Value;
        await _db.SaveChangesAsync(ct);
        return ToView(pay);
    }

    // ---------------------------------------------------------------- fulfil (capture)

    public async Task<object> FulfilAsync(int orderId, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var pay = await RequireAsync(orderId, null, ct);
        if (pay.Status is PaymentStatuses.Fulfilled or PaymentStatuses.PartiallyRefunded or PaymentStatuses.Refunded) return ToView(pay);
        if (pay.Status != PaymentStatuses.Authorized)
            throw new PaymentException(409, $"Order {orderId} is {pay.Status}; only an authorized order can be fulfilled.");

        try
        {
            // What does PayPal currently say about the hold?
            var cur = await _paypal.Run<PaymentAuthorization, GetAuthorizedPaymentError>("GetAuthorizedPayment", e => e.TryGetError(out var x) ? ErrFault(x) : null, c =>
                _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = pay.AuthorizationId! }, cancellationToken: c));

            if (cur.Status == AuthorizationStatus.Captured || cur.Status == AuthorizationStatus.PartiallyCaptured)
            {
                await RecoverCaptureAsync(pay, ct);   // an earlier attempt captured but we never recorded it
                return ToView(pay);
            }
            if (cur.Status == AuthorizationStatus.Voided)
                throw new PaymentException(409, $"The authorization {pay.AuthorizationId} was voided at PayPal; the shopper must pay again via /pay (cancel this order first).");

            var created = ParseTime(cur.CreateTime) ?? pay.AuthorizationCreatedAt;
            var expires = ParseTime(cur.ExpirationTime) ?? pay.AuthorizationExpiresAt;
            // PayPal honours an authorization for 3 days; after that it must be renewed before capture.
            var stale = (expires.HasValue && expires.Value <= DateTimeOffset.UtcNow)
                        || (created.HasValue && DateTimeOffset.UtcNow - created.Value > TimeSpan.FromDays(3));
            if (stale) await ReauthorizeAsync(pay, ct);

            CapturedPayment cap;
            try { cap = await CaptureAsync(pay, ct); }
            catch (PayPalCallException ex) when (ex.Answered && ex.HasIssue("AUTHORIZATION_EXPIRED", "AUTH_EXPIRED", "EXPIRED_AUTHORIZATION", "AUTHORIZATION_VOIDED_OR_EXPIRED") || (ex.Answered && (ex.Fault?.Issues.Any(i => i.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)) ?? false)))
            {
                await ReauthorizeAsync(pay, ct);   // once, then try the capture again
                cap = await CaptureAsync(pay, ct);
            }
            await ApplyCaptureAsync(pay, cap, ct);
        }
        catch (PayPalCallException ex)
        {
            if (!ex.Answered) throw new PaymentException(502, "PayPal did not confirm the capture. Retry fulfilment: the capture is idempotent and will not take the money twice.", ex);
            throw Translate(ex, "capture the payment");
        }
        return ToView(pay);
    }

    private async Task ReauthorizeAsync(OrderPayment pay, CancellationToken ct)
    {
        var n = pay.ReauthCount + 1;
        try
        {
            var re = await _paypal.Run<PaymentAuthorization, ReauthorizePaymentError>("ReauthorizePayment", e => e.TryGetError(out var x) ? ErrFault(x) : null, c =>
                _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
                {
                    AuthorizationId = pay.AuthorizationId!,
                    PayPalRequestId = $"re-{pay.Ref}-{n}",
                    Prefer = RepresentationPrefer,
                    Body = new ReauthorizeRequest { Amount = Money(pay.Amount) }
                }, cancellationToken: c));
            pay.ReauthCount = n;
            if (!string.IsNullOrEmpty(re.Id)) pay.AuthorizationId = re.Id;
            pay.AuthorizationStatus = re.Status?.Value ?? pay.AuthorizationStatus;
            pay.AuthorizationCreatedAt = ParseTime(re.CreateTime) ?? DateTimeOffset.UtcNow;
            pay.AuthorizationExpiresAt = ParseTime(re.ExpirationTime);
            await _db.SaveChangesAsync(ct);
        }
        catch (PayPalCallException ex) when (ex.Answered)
        {
            throw new PaymentException(409,
                $"The authorization {pay.AuthorizationId} (created {pay.AuthorizationCreatedAt:u}) is stale and PayPal cannot renew it " +
                $"({ex.Fault?.Issues.FirstOrDefault() ?? ex.Fault?.Name ?? "refused"}, debug_id {ex.Fault?.DebugId}). " +
                "Operator action: cancel this order (POST /api/orders/{id}/cancel) and ask the shopper to pay again via /pay. Nothing was captured.", ex);
        }
    }

    private Task<CapturedPayment> CaptureAsync(OrderPayment pay, CancellationToken ct) =>
        _paypal.Run<CapturedPayment, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", e => e.TryGetError(out var x) ? ErrFault(x) : null, c =>
            _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = pay.AuthorizationId!,
                PayPalRequestId = $"cap-{pay.Ref}-{pay.ReauthCount}",
                Prefer = RepresentationPrefer,
                Body = new CaptureRequest { Amount = Money(pay.Amount), FinalCapture = true, InvoiceId = $"ESHOP-{pay.Ref}-{pay.Attempt}" }
            }, cancellationToken: c));

    private async Task RecoverCaptureAsync(OrderPayment pay, CancellationToken ct)
    {
        var po = await GetPayPalOrder(pay.PayPalOrderId!, ct);
        var cap = FirstCapture(po?.PurchaseUnits) ?? throw new PaymentException(502, "PayPal reports the authorization captured but no capture could be found.");
        var full = await _paypal.Run<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment", e => e.TryGetError(out var x) ? ErrFault(x) : null, c =>
            _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = cap.Id! }, cancellationToken: c));
        await ApplyCaptureAsync(pay, full, ct);
    }

    private async Task ApplyCaptureAsync(OrderPayment pay, CapturedPayment cap, CancellationToken ct)
    {
        if (cap.Status == CaptureStatus.Declined || cap.Status == CaptureStatus.Failed)
            throw new PaymentException(422, $"PayPal {cap.Status!.Value.ToLowerInvariant()} the capture ({cap.StatusDetails?.Reason?.Value}).");
        if (cap.SellerReceivableBreakdown == null && !string.IsNullOrEmpty(cap.Id))
        {
            cap = await _paypal.Run<CapturedPayment, GetCapturedPaymentError>("GetCapturedPayment", e => e.TryGetError(out var x) ? ErrFault(x) : null, c =>
                _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = cap.Id! }, cancellationToken: c));
        }
        pay.CaptureId = cap.Id;
        pay.CaptureStatus = cap.Status?.Value;
        pay.CapturedAmount = Parse(cap.Amount?.Value) ?? Parse(cap.SellerReceivableBreakdown?.GrossAmount.Value);
        pay.PayPalFee = Parse(cap.SellerReceivableBreakdown?.PaypalFee?.Value);
        pay.NetAmount = Parse(cap.SellerReceivableBreakdown?.NetAmount?.Value);
        pay.CapturedAt = ParseTime(cap.CreateTime) ?? DateTimeOffset.UtcNow;
        pay.AuthorizationStatus = AuthorizationStatus.Captured.Value;
        pay.Status = PaymentStatuses.Fulfilled;
        await _db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- refunds

    public async Task<object> RefundAsync(string buyerId, int orderId, decimal? amount, string? idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new PaymentException(400, "An idempotency key (1-128 chars) is required for refunds.");
        if (amount.HasValue && (amount <= 0 || decimal.Round(amount.Value, 2) != amount))
            throw new PaymentException(400, "Refund amount must be positive with at most two decimals.");

        using var _ = await _locks.AcquireAsync($"order:{orderId}", ct);
        var pay = await RequireAsync(orderId, buyerId, ct);
        var keyHash = Hash($"{pay.Ref}|{idempotencyKey}");

        var existing = pay.Refunds.FirstOrDefault(r => r.KeyHash == keyHash);
        if (existing != null)
        {
            if (amount.HasValue && amount.Value != existing.Amount)
                throw new PaymentException(409, "This idempotency key was already used for a refund of a different amount.");
            return RefundView(existing, pay);
        }

        if (pay.CaptureId == null || pay.Status is not (PaymentStatuses.Fulfilled or PaymentStatuses.PartiallyRefunded))
            throw new PaymentException(409, $"Order {orderId} is {pay.Status}; only a fulfilled (captured) order can be refunded.");

        var captured = pay.CapturedAmount ?? pay.Amount;
        var remaining = captured - pay.Refunds.Where(IsCounted).Sum(r => r.Amount);
        var toRefund = amount ?? remaining;
        if (toRefund <= 0) throw new PaymentException(409, "Nothing left to refund on this order.");
        if (toRefund > remaining)
            throw new PaymentException(422, $"Refund of {toRefund:F2} exceeds the refundable balance of {remaining:F2}.");

        var reqId = $"rf-{pay.Ref}-{keyHash[..32]}";
        Refund refund;
        try
        {
            refund = await DoRefund(pay, toRefund, reqId, keyHash, ct);
        }
        catch (PayPalCallException ex) when (!ex.Answered)
        {
            // Unknown outcome: replaying the SAME request id makes PayPal return the original refund if it landed.
            try { refund = await DoRefund(pay, toRefund, reqId, keyHash, ct); }
            catch (PayPalCallException ex2) { throw Translate(ex2, "refund the payment"); }
        }
        catch (PayPalCallException ex) { throw Translate(ex, "refund the payment"); }

        if (string.IsNullOrEmpty(refund.Id)) throw new PaymentException(502, "PayPal returned no refund id.");
        var row = new PaymentRefund
        {
            OrderPaymentId = pay.Id,
            KeyHash = keyHash,
            Amount = Parse(refund.Amount?.Value) ?? toRefund,
            PayPalRefundId = refund.Id!,
            Status = refund.Status?.Value ?? "COMPLETED"
        };
        pay.Refunds.Add(row);
        var refundedSum = pay.Refunds.Where(IsCounted).Sum(r => r.Amount);
        pay.Status = refundedSum >= captured ? PaymentStatuses.Refunded : PaymentStatuses.PartiallyRefunded;
        await _db.SaveChangesAsync(ct);
        return RefundView(row, pay);
    }

    private Task<Refund> DoRefund(OrderPayment pay, decimal amount, string reqId, string keyHash, CancellationToken ct) =>
        _paypal.Run<Refund, RefundCapturedPaymentError>("RefundCapturedPayment", e => e.TryGetError(out var x) ? ErrFault(x) : null, c =>
            _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = pay.CaptureId!,
                PayPalRequestId = reqId,
                Body = new RefundRequest { Amount = Money(amount), CustomId = keyHash[..32], InvoiceId = $"ESHOP-{pay.Ref}-{pay.Attempt}" }
            }, cancellationToken: c));

    private static object RefundView(PaymentRefund r, OrderPayment p) => new
    {
        refundId = r.PayPalRefundId,
        orderId = p.OrderId,
        amount = r.Amount,
        currency = p.Currency,
        status = r.Status,
        orderStatus = p.Status
    };
}
