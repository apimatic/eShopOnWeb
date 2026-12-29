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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk.Models;
using Order = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// Order payment lifecycle: authorize (hold) -> fulfil (capture) | cancel (void) -> refund.
/// Every write is serialised per order inside this process and settled against PayPal's own record by a deterministic
/// PayPal-Request-Id, so a double click, a retry or a dropped connection converges on one provider write.
/// </summary>
public class PaymentService
{
    private static readonly TimeSpan PayBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FulfilBudget = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);

    private readonly CatalogContext _db;
    private readonly PayPalApi _api;
    private readonly SavedCardService _cards;
    private readonly KeyedLock _locks;
    private readonly PayPalOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(CatalogContext db, PayPalApi api, SavedCardService cards, KeyedLock locks,
        IOptions<PayPalOptions> options, ILogger<PaymentService> log, TimeProvider? clock = null)
    {
        _db = db; _api = api; _cards = cards; _locks = locks; _options = options.Value; _log = log;
        _clock = clock ?? TimeProvider.System;
    }

    private string Currency => _options.Currency!.Trim().ToUpperInvariant();

    // ---- reads ---------------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct = default)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var refunds = (await _db.PaymentRefunds.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync(ct))
            .ToLookup(r => r.OrderId);
        return orders.Select(o => View(o, payments.GetValueOrDefault(o.Id), refunds[o.Id].ToList())).ToList();
    }

    public async Task<OrderView> GetOrderAsync(string buyerId, int orderId, CancellationToken ct = default)
    {
        var order = await LoadOrder(orderId, buyerId, ct);
        return await ViewOf(order, ct);
    }

    // ---- pay (authorize) -----------------------------------------------------------------------------------------

    public async Task<OrderView> PayAsync(string buyerId, int orderId, PayCommand cmd)
    {
        using var cts = new CancellationTokenSource(PayBudget);   // a write runs on its own budget, never the caller's abort token
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync("order:" + orderId, ct);

        var order = await LoadOrder(orderId, buyerId, ct);
        if (order.Status == OrderStatus.Authorized) return await ViewOf(order, ct);   // double click: the hold already exists
        if (order.Status != OrderStatus.AwaitingPayment)
            throw new PaymentException(PaymentErrorKind.Conflict, $"Order {orderId} is {order.Status} and cannot be paid.");
        if ((cmd.Card is null) == string.IsNullOrWhiteSpace(cmd.PaymentMethodId))
            throw new PaymentException(PaymentErrorKind.BadRequest, "Provide either card details or the id of one of your saved cards.");

        var total = PayPalMoney.Round(order.Total(), Currency);
        if (total <= 0) throw new PaymentException(PaymentErrorKind.Unprocessable, "The order total must be greater than zero.");
        var money = PayPalMoney.ToMoney(total, Currency);

        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment is null)
        {
            payment = new OrderPayment { OrderId = orderId, BuyerId = buyerId, Currency = Currency, Amount = total };
            _db.OrderPayments.Add(payment);
            await _db.SaveChangesAsync(ct);
        }
        payment.Amount = total; payment.Currency = Currency;

        var attempt = payment.AttemptCount + 1;
        var stamp = order.OrderDate.ToUnixTimeSeconds();   // keeps keys unique even if order ids are ever reused (fresh database)
        var createKey = $"eshop-{orderId}-{stamp}-create-{attempt}";
        var authKey = $"eshop-{orderId}-{stamp}-authorize-{attempt}";
        var invoiceId = $"eshop-order-{orderId}";

        try
        {
            PayPalServerSdk.Models.Order? created = null;
            AuthorizationWithAdditionalData? auth = null;
            CardResponse? cardInfo = null;

            if (payment.PayPalOrderId is not null)
            {
                // an earlier attempt of this same intent created the PayPal order but we never recorded an authorization
                created = await _api.GetOrder(payment.PayPalOrderId, ct);
                auth = FirstAuthorization(created.PurchaseUnits);
                cardInfo = created.PaymentSource?.Card;
            }
            else
            {
                CardRequest source;
                string? savedId = null;
                if (cmd.Card is not null)
                {
                    var v = CardValidator.Validate(cmd.Card);
                    source = new CardRequest
                    {
                        Name = v.Name, Number = v.Number, Expiry = v.Expiry, SecurityCode = v.SecurityCode,
                        BillingAddress = CardValidator.ToAddress(cmd.Card.BillingAddress)
                    };
                }
                else
                {
                    var saved = await _cards.ResolveForPaymentAsync(buyerId, cmd.PaymentMethodId!.Trim(), ct);
                    savedId = saved.VaultTokenId;
                    source = new CardRequest { VaultId = saved.VaultTokenId };
                }

                created = await CreateWithSettle(createKey, invoiceId, money, source, ct);
                payment.PayPalOrderId = created.Id;
                payment.PaymentMethodId = savedId;
                payment.UpdatedAt = _clock.GetUtcNow();
                await _db.SaveChangesAsync(ct);   // remember the PayPal order so a retry resumes instead of paying twice
                cardInfo = created.PaymentSource?.Card;
                ThrowIfPayerAction(created.Status, created.Links, cardInfo);
                auth = FirstAuthorization(created.PurchaseUnits);
            }

            if (auth is null)
            {
                OrderAuthorizeResponse authorized = await AuthorizeWithSettle(authKey, created!.Id!, ct);
                cardInfo = authorized.PaymentSource?.Card ?? cardInfo;
                ThrowIfPayerAction(authorized.Status, authorized.Links, cardInfo);
                auth = FirstAuthorization(authorized.PurchaseUnits);
            }
            if (auth is null || string.IsNullOrEmpty(auth.Id))
                throw new PaymentException(PaymentErrorKind.PaymentDeclined, "PayPal did not authorize the payment.");

            var status = auth.Status?.Value;
            if (auth.Status == PayPalServerSdk.Models.Enums.AuthorizationStatus.Denied)
                throw new PaymentException(PaymentErrorKind.PaymentDeclined, "PayPal denied the authorization.");

            // the hold must equal the order total to the cent: if not, release it and refuse
            if (!PayPalMoney.SameAmount(auth.Amount, total, Currency))
            {
                _log.LogError("Authorization {AuthorizationId} amount mismatch for order {OrderId}; voiding", auth.Id, orderId);
                try { await _api.Void($"eshop-{orderId}-void-{auth.Id}", auth.Id!, ct); } catch (PayPalCallException) { }
                throw new PaymentException(PaymentErrorKind.UpstreamFailure, "PayPal held an amount different from the order total; the hold was released.");
            }

            payment.AuthorizationId = auth.Id;
            payment.AuthorizationStatus = status;
            payment.AuthorizedAmount = PayPalMoney.Parse(auth.Amount);
            payment.AuthorizedAt = Parse(auth.CreateTime) ?? _clock.GetUtcNow();
            payment.AuthorizationExpiresAt = Parse(auth.ExpirationTime);
            payment.CardBrand = cardInfo?.Brand?.Value ?? payment.CardBrand;
            payment.CardLast4 = cardInfo?.LastDigits ?? payment.CardLast4;
            payment.UpdatedAt = _clock.GetUtcNow();
            order.SetStatus(OrderStatus.Authorized);
            await _db.SaveChangesAsync(ct);
            _log.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId}", orderId, payment.PayPalOrderId, auth.Id);
        }
        catch (PayPalCallException ex)
        {
            await RecordFailedAttempt(payment, ex, ct);
            throw PaymentErrors.From(ex);
        }
        catch (PaymentException ex) when (ex.Kind is PaymentErrorKind.PaymentDeclined or PaymentErrorKind.PayerActionRequired)
        {
            payment.AttemptCount++; payment.PayPalOrderId = null; payment.UpdatedAt = _clock.GetUtcNow();
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        return await ViewOf(order, ct);
    }

    private async Task RecordFailedAttempt(OrderPayment payment, PayPalCallException ex, CancellationToken ct)
    {
        if (ex.OutcomeUnknown) return;   // keep the same key: the next identical request settles against PayPal's record
        payment.AttemptCount++; payment.PayPalOrderId = null; payment.UpdatedAt = _clock.GetUtcNow();
        try { await _db.SaveChangesAsync(CancellationToken.None); } catch (Exception e) { _log.LogError(e, "Could not record failed attempt"); }
    }

    private async Task<PayPalServerSdk.Models.Order> CreateWithSettle(string key, string invoiceId, Money money, CardRequest source, CancellationToken ct)
    {
        try { return await _api.CreateAuthorizeOrder(key, invoiceId, money, source, ct); }
        catch (PayPalCallException ex) when (ex.OutcomeUnknown)
        {
            _log.LogWarning("CreateOrder outcome unknown; re-sending under the same PayPal-Request-Id");
            return await _api.CreateAuthorizeOrder(key, invoiceId, money, source, ct);
        }
    }

    private async Task<OrderAuthorizeResponse> AuthorizeWithSettle(string key, string payPalOrderId, CancellationToken ct)
    {
        try { return await _api.AuthorizeOrder(key, payPalOrderId, ct); }
        catch (PayPalCallException ex) when (ex.OutcomeUnknown)
        {
            _log.LogWarning("AuthorizeOrder outcome unknown; re-sending under the same PayPal-Request-Id");
            return await _api.AuthorizeOrder(key, payPalOrderId, ct);
        }
    }

    private static void ThrowIfPayerAction(PayPalServerSdk.Models.Enums.OrderStatus? status, IReadOnlyList<LinkDescription>? links, CardResponse? card)
    {
        var action = status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired
                     || (links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false);
        var three = card?.AuthenticationResult?.ThreeDSecure?.AuthenticationStatus;
        if (!action && three is not null && three != PayPalServerSdk.Models.Enums.PaResStatus.Y && three != PayPalServerSdk.Models.Enums.PaResStatus.A)
            action = true;
        if (action)
            throw new PaymentException(PaymentErrorKind.PayerActionRequired,
                "PayPal requires the shopper to approve this card payment in a browser (3-D Secure / payer action). That flow is not supported; the order was not authorized.");
    }

    private static AuthorizationWithAdditionalData? FirstAuthorization(IReadOnlyList<PurchaseUnit>? units) =>
        units?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();

    // ---- fulfil (capture) ----------------------------------------------------------------------------------------

    public async Task<OrderView> FulfilAsync(int orderId)
    {
        using var cts = new CancellationTokenSource(FulfilBudget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync("order:" + orderId, ct);
        var order = await LoadOrder(orderId, null, ct);
        if (order.Status is OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
            return await ViewOf(order, ct);   // repeat: already fulfilled
        if (order.Status != OrderStatus.Authorized)
            throw new PaymentException(PaymentErrorKind.Conflict, $"Order {orderId} is {order.Status}; only an authorized order can be fulfilled.");
        var payment = await _db.OrderPayments.FirstAsync(p => p.OrderId == orderId, ct);
        if (string.IsNullOrEmpty(payment.AuthorizationId))
            throw new PaymentException(PaymentErrorKind.Conflict, "The order has no PayPal authorization to capture.");

        try
        {
            var capture = await CaptureAuthorized(order, payment, ct);
            if (capture.Status is "DECLINED" or "FAILED")
                throw new PaymentException(PaymentErrorKind.PaymentDeclined, $"PayPal could not capture the payment (capture status {capture.Status}); the order stays authorized.");
            ApplyCapture(payment, capture);
            order.SetStatus(OrderStatus.Fulfilled);
            await _db.SaveChangesAsync(CancellationToken.None);
            _log.LogInformation("Order {OrderId} fulfilled: capture {CaptureId} {Status} fee {Fee} net {Net}", orderId, payment.CaptureId, payment.CaptureStatus, payment.PayPalFee, payment.NetAmount);
        }
        catch (PayPalCallException ex) { throw PaymentErrors.From(ex); }
        return await ViewOf(order, ct);
    }

    private sealed record CaptureData(string? Id, string? Status, Money? Amount, SellerReceivableBreakdown? Breakdown);

    private static CaptureData Of(CapturedPayment c) => new(c.Id, c.Status?.Value, c.Amount, c.SellerReceivableBreakdown);
    private static CaptureData Of(OrdersCapture c) => new(c.Id, c.Status?.Value, c.Amount, c.SellerReceivableBreakdown);

    private async Task<CaptureData> CaptureAuthorized(Order order, OrderPayment payment, CancellationToken ct)
    {
        var money = PayPalMoney.ToMoney(payment.Amount, payment.Currency);
        var authId = payment.AuthorizationId!;

        // authoritative state first: was it already captured / voided / is it past its expiry?
        var auth = await _api.GetAuthorization(authId, ct);
        var authStatus = auth.Status;
        payment.AuthorizationStatus = authStatus?.Value ?? payment.AuthorizationStatus;
        payment.AuthorizationExpiresAt = Parse(auth.ExpirationTime) ?? payment.AuthorizationExpiresAt;
        if (authStatus == PayPalServerSdk.Models.Enums.AuthorizationStatus.Captured
            || authStatus == PayPalServerSdk.Models.Enums.AuthorizationStatus.PartiallyCaptured)
            return await FindCapture(payment, ct) ?? throw new PaymentException(PaymentErrorKind.UpstreamFailure,
                "PayPal reports the authorization as captured but the capture could not be located.");
        if (authStatus == PayPalServerSdk.Models.Enums.AuthorizationStatus.Voided || authStatus == PayPalServerSdk.Models.Enums.AuthorizationStatus.Denied)
            throw new PaymentException(PaymentErrorKind.AuthorizationExpired,
                $"The PayPal authorization {authId} is {authStatus.Value} and cannot be captured. Cancel the order and ask the shopper to pay again.");

        var now = _clock.GetUtcNow();
        var expires = payment.AuthorizationExpiresAt;
        if (expires is not null && expires <= now)
            throw Unrenewable(payment, "the authorization has expired", null);

        var key = $"eshop-{payment.OrderId}-capture-{authId}";
        try { return await CaptureSettled(key, authId, money, payment, ct); }
        catch (PayPalCallException ex) when (!ex.OutcomeUnknown && ex.HttpStatus is 400 or 403 or 422 && IsStale(payment, now))
        {
            // The 3-day honor period has passed and PayPal refused the capture: renew the authorization, then capture again.
            _log.LogWarning("Capture refused on stale authorization {AuthorizationId} ({Issue}); reauthorizing", authId, ex.Describe());
            PaymentAuthorization renewed;
            try { renewed = await _api.Reauthorize($"eshop-{payment.OrderId}-reauth-{authId}", authId, money, ct); }
            catch (PayPalCallException rex) { throw Unrenewable(payment, "PayPal refused to reauthorize it", rex); }
            payment.AuthorizationId = renewed.Id ?? authId;
            payment.AuthorizationStatus = renewed.Status?.Value;
            payment.AuthorizedAt = Parse(renewed.CreateTime) ?? now;
            payment.AuthorizationExpiresAt = Parse(renewed.ExpirationTime) ?? payment.AuthorizationExpiresAt;
            payment.ReauthorizationCount++;
            payment.UpdatedAt = now;
            await _db.SaveChangesAsync(CancellationToken.None);
            var key2 = $"eshop-{payment.OrderId}-capture-{payment.AuthorizationId}";
            try { return await CaptureSettled(key2, payment.AuthorizationId!, money, payment, ct); }
            catch (PayPalCallException cex) when (!cex.OutcomeUnknown && cex.HttpStatus is 400 or 403 or 422)
            { throw Unrenewable(payment, "it could not be captured even after reauthorization", cex); }
        }
    }

    private bool IsStale(OrderPayment p, DateTimeOffset now) => p.AuthorizedAt is { } a && now - a >= HonorPeriod;

    private PaymentException Unrenewable(OrderPayment p, string why, PayPalCallException? cause) =>
        new(PaymentErrorKind.AuthorizationExpired,
            $"The PayPal authorization for order {p.OrderId} can no longer be collected: {why}"
            + (cause is null ? "" : $" (PayPal: {cause.Describe()})")
            + $". It was authorized {p.AuthorizedAt:u}" + (p.AuthorizationExpiresAt is null ? "" : $" and expires {p.AuthorizationExpiresAt:u}")
            + ". Operator action: cancel this order (POST /api/orders/" + p.OrderId + "/cancel) and ask the shopper to place and pay for it again.",
            cause?.Info?.DebugId, cause);

    private async Task<CaptureData> CaptureSettled(string key, string authId, Money money, OrderPayment payment, CancellationToken ct)
    {
        try { return Of(await _api.Capture(key, authId, money, ct)); }
        catch (PayPalCallException ex) when (ex.OutcomeUnknown)
        {
            _log.LogWarning("Capture outcome unknown; re-sending under the same key");
            try { return Of(await _api.Capture(key, authId, money, ct)); }
            catch (PayPalCallException ex2) when (ex2.OutcomeUnknown || ex2.HttpStatus == 409)
            {
                var landed = await FindCaptureAfterUnknown(authId, payment, ct);
                return landed ?? throw ex2;
            }
        }
        catch (PayPalCallException ex) when (ex.HttpStatus == 409 || ex.HasIssue("ALREADY_CAPTURED"))
        {
            return await FindCaptureAfterUnknown(authId, payment, ct) ?? throw ex;   // already captured: that capture is the success
        }
    }

    private async Task<CaptureData?> FindCaptureAfterUnknown(string authId, OrderPayment payment, CancellationToken ct)
    {
        var auth = await _api.GetAuthorization(authId, ct);
        if (auth.Status == PayPalServerSdk.Models.Enums.AuthorizationStatus.Captured
            || auth.Status == PayPalServerSdk.Models.Enums.AuthorizationStatus.PartiallyCaptured)
            return await FindCapture(payment, ct);
        return null;
    }

    private async Task<CaptureData?> FindCapture(OrderPayment payment, CancellationToken ct)
    {
        if (payment.PayPalOrderId is null) return null;
        var o = await _api.GetOrder(payment.PayPalOrderId, ct);
        var c = o.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.LastOrDefault();
        return c is null ? null : Of(c);
    }

    private void ApplyCapture(OrderPayment payment, CaptureData c)
    {
        payment.CaptureId = c.Id;
        payment.CaptureStatus = c.Status;
        payment.CapturedAmount = PayPalMoney.Parse(c.Amount) ?? payment.Amount;
        payment.PayPalFee = PayPalMoney.Parse(c.Breakdown?.PaypalFee);
        payment.NetAmount = PayPalMoney.Parse(c.Breakdown?.NetAmount);
        payment.CapturedAt = _clock.GetUtcNow();
        payment.AuthorizationStatus = "CAPTURED";
        payment.UpdatedAt = payment.CapturedAt.Value;
    }

    // ---- cancel (void) -------------------------------------------------------------------------------------------

    public async Task<OrderView> CancelAsync(int orderId)
    {
        using var cts = new CancellationTokenSource(PayBudget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync("order:" + orderId, ct);
        var order = await LoadOrder(orderId, null, ct);
        if (order.Status == OrderStatus.Cancelled) return await ViewOf(order, ct);   // repeat
        if (order.Status is not (OrderStatus.AwaitingPayment or OrderStatus.Authorized))
            throw new PaymentException(PaymentErrorKind.Conflict, $"Order {orderId} is {order.Status}; only an unfulfilled order can be cancelled (use a refund after fulfilment).");

        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (order.Status == OrderStatus.Authorized && payment?.AuthorizationId is { } authId)
        {
            try
            {
                var auth = await _api.GetAuthorization(authId, ct);
                if (auth.Status == PayPalServerSdk.Models.Enums.AuthorizationStatus.Captured
                    || auth.Status == PayPalServerSdk.Models.Enums.AuthorizationStatus.PartiallyCaptured)
                    throw new PaymentException(PaymentErrorKind.Conflict, "The payment has already been captured; refund it instead of cancelling.");
                if (auth.Status != PayPalServerSdk.Models.Enums.AuthorizationStatus.Voided)
                    await VoidSettled($"eshop-{orderId}-void-{authId}", authId, ct);
                payment.AuthorizationStatus = "VOIDED";
                payment.VoidStatus = "VOIDED";
                payment.UpdatedAt = _clock.GetUtcNow();
            }
            catch (PayPalCallException ex) { throw PaymentErrors.From(ex); }
        }
        order.SetStatus(OrderStatus.Cancelled);
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} cancelled", orderId);
        return await ViewOf(order, ct);
    }

    private async Task VoidSettled(string key, string authId, CancellationToken ct)
    {
        try { await _api.Void(key, authId, ct); }
        catch (PayPalCallException ex) when (ex.OutcomeUnknown || ex.HttpStatus is 409 or 422)
        {
            // settle against PayPal's record: if it is voided the void happened
            var auth = await _api.GetAuthorization(authId, ct);
            if (auth.Status == PayPalServerSdk.Models.Enums.AuthorizationStatus.Voided) return;
            if (ex.OutcomeUnknown) { await _api.Void(key, authId, ct); return; }
            throw;
        }
    }

    // ---- refunds -------------------------------------------------------------------------------------------------

    public async Task<RefundResult> RefundAsync(string buyerId, int orderId, decimal? amount, string? idempotencyKey)
    {
        var key = (idempotencyKey ?? "").Trim();
        if (key.Length is < 1 or > 128) throw new PaymentException(PaymentErrorKind.BadRequest, "An idempotency key (1-128 characters) is required for refunds.");
        if (amount is <= 0) throw new PaymentException(PaymentErrorKind.BadRequest, "The refund amount must be greater than zero.");

        using var cts = new CancellationTokenSource(PayBudget);
        var ct = cts.Token;
        using var _ = await _locks.AcquireAsync("order:" + orderId, ct);
        var order = await LoadOrder(orderId, buyerId, ct);
        var payment = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId, ct);
        if (payment?.CaptureId is null || order.Status is not (OrderStatus.Fulfilled or OrderStatus.PartiallyRefunded or OrderStatus.Refunded))
            throw new PaymentException(PaymentErrorKind.Conflict, "Only a fulfilled (captured) order can be refunded; cancel an unfulfilled order instead.");

        var refunds = await _db.PaymentRefunds.Where(r => r.OrderId == orderId).ToListAsync(ct);
        var requested = amount is null ? (decimal?)null : PayPalMoney.Round(amount.Value, payment.Currency);

        var replay = refunds.FirstOrDefault(r => r.IdempotencyKey == key);
        if (replay is not null)
        {
            if (requested is not null && requested != replay.Amount)
                throw new PaymentException(PaymentErrorKind.Unprocessable, "This idempotency key was already used for a refund of a different amount.");
            return Result(payment, order, replay, refunds, true);
        }

        var captured = payment.CapturedAmount ?? payment.Amount;
        var refunded = refunds.Where(Counts).Sum(r => r.Amount);
        var remaining = captured - refunded;
        var toRefund = requested ?? remaining;
        if (toRefund <= 0) throw new PaymentException(PaymentErrorKind.Unprocessable, "The order has nothing left to refund.");
        if (toRefund > remaining)
            throw new PaymentException(PaymentErrorKind.Unprocessable, $"The refund of {toRefund} exceeds the refundable balance of {remaining} ({captured} captured, {refunded} already refunded).");
        if (payment.CaptureStatus is not ("COMPLETED" or "PARTIALLY_REFUNDED"))
            throw new PaymentException(PaymentErrorKind.Conflict, $"The capture is {payment.CaptureStatus}; it cannot be refunded yet.");

        var customId = $"eshop-{payment.CaptureId}-refund-{key}";
        if (customId.Length > 100) customId = $"eshop-{payment.CaptureId}-refund-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        var money = PayPalMoney.ToMoney(toRefund, payment.Currency);

        PayPalServerSdk.Models.Refund refund;
        try
        {
            try { refund = await _api.Refund(customId, payment.CaptureId, money, customId, ct); }
            catch (PayPalCallException ex) when (ex.OutcomeUnknown)
            {
                _log.LogWarning("Refund outcome unknown; looking for it in PayPal's record, then re-sending under the same key");
                var landed = await FindRefundByCustomId(payment, customId, ct);
                refund = landed ?? await _api.Refund(customId, payment.CaptureId, money, customId, ct);
            }
        }
        catch (PayPalCallException ex) { throw PaymentErrors.From(ex); }

        if (string.IsNullOrEmpty(refund.Id)) throw new PaymentException(PaymentErrorKind.UpstreamFailure, "PayPal did not return a refund id.");
        var row = new PaymentRefund
        {
            OrderId = orderId, BuyerId = order.BuyerId, IdempotencyKey = key, PayPalRefundId = refund.Id,
            Status = refund.Status?.Value ?? "PENDING", Amount = PayPalMoney.Parse(refund.Amount) ?? toRefund, Currency = payment.Currency
        };
        _db.PaymentRefunds.Add(row);
        refunds.Add(row);
        var totalRefunded = refunds.Where(Counts).Sum(r => r.Amount);
        order.SetStatus(totalRefunded >= captured ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded);
        payment.UpdatedAt = _clock.GetUtcNow();
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("Order {OrderId} refund {RefundId} {Status} amount {Amount}", orderId, row.PayPalRefundId, row.Status, row.Amount);
        return Result(payment, order, row, refunds, false);
    }

    private async Task<PayPalServerSdk.Models.Refund?> FindRefundByCustomId(OrderPayment payment, string customId, CancellationToken ct)
    {
        if (payment.PayPalOrderId is null) return null;
        var o = await _api.GetOrder(payment.PayPalOrderId, ct);
        return o.PurchaseUnits?.FirstOrDefault()?.Payments?.Refunds?.FirstOrDefault(r => r.CustomId == customId);
    }

    private static bool Counts(PaymentRefund r) => r.Status is not ("FAILED" or "CANCELLED");

    private RefundResult Result(OrderPayment p, Order o, PaymentRefund r, List<PaymentRefund> all, bool replayed)
    {
        var refunded = all.Where(Counts).Sum(x => x.Amount);
        return new RefundResult(r.PayPalRefundId, r.Status, r.Amount, r.Currency, r.IdempotencyKey, refunded,
            (p.CapturedAmount ?? p.Amount) - refunded, o.Status.ToString(), replayed);
    }

    // ---- helpers -------------------------------------------------------------------------------------------------

    private async Task<Order> LoadOrder(int orderId, string? buyerId, CancellationToken ct)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null || (buyerId is not null && order.BuyerId != buyerId))
            throw new PaymentException(PaymentErrorKind.NotFound, $"Order {orderId} was not found.");
        return order;
    }

    private async Task<OrderView> ViewOf(Order order, CancellationToken ct)
    {
        var payment = await _db.OrderPayments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == order.Id, ct);
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => r.OrderId == order.Id).ToListAsync(ct);
        return View(order, payment, refunds);
    }

    public static OrderView View(Order o, OrderPayment? p, List<PaymentRefund> refunds)
    {
        PaymentView? pv = null;
        if (p is not null)
        {
            var refunded = refunds.Where(Counts).Sum(r => r.Amount);
            pv = new PaymentView(p.Currency, p.Amount, p.PayPalOrderId, p.CardBrand, p.CardLast4,
                p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount, p.AuthorizationExpiresAt,
                p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, refunded,
                p.CaptureId is null ? null : (p.CapturedAmount ?? p.Amount) - refunded,
                refunds.OrderBy(r => r.Id).Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.Currency, r.IdempotencyKey, r.CreatedAt)).ToList());
        }
        return new OrderView(o.Id, o.Status.ToString(), o.OrderDate, p?.Currency ?? "", o.Total(),
            o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), pv);
    }

    private static DateTimeOffset? Parse(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
